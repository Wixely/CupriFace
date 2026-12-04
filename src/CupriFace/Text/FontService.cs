using System.Text;
using CupriFace.Style;
using SkiaSharp;
using SkiaSharp.HarfBuzz;

namespace CupriFace.Text;

/// <summary>Where a family's typeface came from. Under <see cref="FontPolicy.RegisteredOnly"/> only
/// the first ever occurs.</summary>
public enum FontSource
{
    /// <summary>A face the app registered — the same bytes on every machine.</summary>
    Registered,
    /// <summary>The platform's font for that family name — whatever this machine has installed.</summary>
    Platform,
    /// <summary>Skia's default face, because the platform had nothing by that name.</summary>
    Default,
}

/// <summary>
/// What a document may resolve a family to. <see cref="Platform"/> is the everyday setting: a
/// registered face wins, and anything else falls to what the machine has, which is what an app on a
/// desktop expects. <see cref="RegisteredOnly"/> is the setting for output that must not depend on
/// the machine — a test image, a rendered frame: a family with no registered face is an error naming
/// the family, and glyph fallback for missing characters searches the registered faces rather than
/// the platform's. Nothing about the machine's FONTS can reach the output; the layout is then the
/// same on every platform, and the pixels the same on every machine of one platform (Skia's glyph
/// rasteriser differs between Windows, Linux and macOS, so pixels differ across those).
/// </summary>
public enum FontPolicy { Platform, RegisteredOnly }

/// <summary>One family the document asked for, and what answered.</summary>
public sealed record FontResolution(string Family, int Weight, FontSlant Slant, string ResolvedFamily, FontSource Source);

/// <summary>Thrown under <see cref="FontPolicy.RegisteredOnly"/> for a family no registered face
/// covers. The message names the family, because "the text looks slightly different on the build
/// server" is the alternative.</summary>
public sealed class FontNotRegisteredException(string family)
    : InvalidOperationException($"No registered font covers the family \"{family}\", and the font policy is RegisteredOnly. Register a face for it (an @font-face rule, LoadFont, or CupriApp.Fonts), or use FontPolicy.Platform.")
{
    public string Family { get; } = family;
}

/// <summary>
/// Caches typefaces and fonts by (family, weight, size). DESIGN.md §7.5 — text is
/// shaped/measured once and reused; recreating <see cref="SKFont"/> per frame would
/// allocate and re-rasterise. Not thread-safe (single UI thread for now).
///
/// <b>Fallback-face selection</b> (DESIGN risk #5): a run whose characters the primary family lacks
/// (emoji, CJK, symbols) is split off and rendered in a fallback face found via
/// <see cref="SKFontManager.MatchCharacter(string, SKFontStyle, string[], int)"/> — otherwise those
/// glyphs render as tofu. See <see cref="SplitRuns"/>.
/// </summary>
public sealed class FontService : IDisposable
{
    // Every cache keys on the SLANT too: italic is a different face with different metrics, so sharing
    // an entry with the upright face would measure and draw the wrong thing.
    private readonly Dictionary<(string, int, FontSlant), SKTypeface> _typefaces = new();
    private readonly Dictionary<(string, int, int, FontSlant), SKFont> _fonts = new();
    private readonly Dictionary<(string, int, FontSlant), SKShaper> _shapers = new();
    private readonly Dictionary<(SKTypeface, int, bool), SKFont> _fontsByTypeface = new();
    private readonly Dictionary<SKTypeface, SKShaper> _shapersByTypeface = new();
    private readonly Dictionary<SKTypeface, SKFont> _probes = new();      // cached font per typeface for glyph checks
    private readonly Dictionary<int, SKTypeface?> _fallbackByCodepoint = new(); // fallback face per missing codepoint
    // + tabularNums: the same string measures two widths depending on it, so it is part of the key.
    private readonly Dictionary<(string, int, int, FontSlant, string, bool), float> _measure = new();
    private readonly Dictionary<(string, int, FontSlant), FontResolution> _resolutions = new();

    internal static SKFontStyleSlant Slant(FontSlant s) => s switch
    {
        FontSlant.Italic => SKFontStyleSlant.Italic,
        FontSlant.Oblique => SKFontStyleSlant.Oblique,
        _ => SKFontStyleSlant.Upright,
    };

    // ---- registered (embedded) fonts ---------------------------------------
    // A host can supply font DATA instead of relying on platform fonts — essential in the browser,
    // where the wasm libSkiaSharp ships exactly ONE embedded face ("Noto Mono"), so without this every
    // family — including sans-serif — silently renders monospaced. Registered faces are consulted
    // before the platform, and the first registered family becomes the target of the generic families
    // ("sans-serif" etc.). "monospace" is left to the platform on purpose (Noto Mono on wasm,
    // Consolas/Menlo/DejaVu on desktops, via GenericCandidates where the platform does not know the
    // name itself) — except under RegisteredOnly, where nothing is.
    //
    // Keyed by WEIGHT BUCKET (100–900), not by a bold bit: a design system ships Light, Regular,
    // Medium, SemiBold and Bold, and CSS's nearest-weight rule picks between them. A face declared
    // for a weight RANGE is registered at every bucket in it.
    private readonly Dictionary<(string Family, int Weight, bool Italic), SKTypeface> _registeredFaces = new();
    private readonly HashSet<SKTypeface> _registeredTypefaces = new();  // distinct, for disposal
    private string? _registeredDefault; // family the generic sans aliases resolve to
    private FontPolicy _policy;

    /// <summary>See <see cref="FontPolicy"/>. Changing it re-resolves every family on next use.</summary>
    public FontPolicy Policy
    {
        get => _policy;
        set { if (_policy != value) { _policy = value; InvalidateResolution(); } }
    }

    /// <summary>
    /// Unwraps WOFF 2 to SFNT, when something has supplied a decoder. Null by default, because the
    /// decoder is the optional <c>CupriFace.Woff2</c> package: WOFF 2 needs Brotli plus a
    /// <c>glyf</c>/<c>loca</c> transform to undo, which is a page of format code and, in a browser,
    /// a native archive to link. Most apps ship TTF and should not pay for either.
    ///
    /// <para>Static, and deliberately: every path that registers a font funnels through
    /// <see cref="RegisterFont(byte[], string?, int?, int?, FontSlant?)"/> — <c>LoadFont</c>,
    /// <c>LoadFonts</c>, an <c>@font-face</c> rule, and anything that fetches a face at runtime —
    /// and they do not share a <see cref="FontService"/> instance. Installing once covers all of
    /// them. Call <c>UseWoff2()</c> from the package rather than setting this by hand.</para>
    /// </summary>
    public static Func<byte[], byte[]>? Woff2Decoder { get; set; }

    /// <summary>Register a font from raw TTF/OTF/TTC or WOFF 1 bytes (e.g. an embedded resource).
    /// Family, weight and slant are read from the font itself; register each style you need
    /// (Regular, Bold, …). WOFF 2 needs <see cref="Woff2Decoder"/> installed — see the optional
    /// <c>CupriFace.Woff2</c> package.</summary>
    public void RegisterFont(byte[] data) => RegisterFont(data, null, null, null, null);

    /// <summary>Register a font under DECLARED metadata, the way an <c>@font-face</c> rule does: the
    /// family the cascade will match, the weight (or range) and slant it answers for. Nulls fall back
    /// to what the font says about itself.</summary>
    public SKTypeface RegisterFont(byte[] data, string? family, int? weightMin, int? weightMax, FontSlant? slant)
    {
        byte[] sfnt;
        if (Woff.IsWoff2(data))
            sfnt = (Woff2Decoder ?? throw new NotSupportedException(
                "WOFF 2 needs a decoder: reference the optional CupriFace.Woff2 package and call " +
                "UseWoff2(). Or convert the font to TTF/OTF or WOFF 1."))(data);
        else
            sfnt = Woff.IsWoff1(data) ? Woff.ToSfnt(data) : data;

        using var skData = SKData.CreateCopy(sfnt);
        var tf = SKTypeface.FromData(skData)
                 ?? throw new ArgumentException("Not a readable font.", nameof(data));

        var fam = (family ?? tf.FamilyName).ToLowerInvariant();
        var italic = slant.HasValue ? slant.Value != FontSlant.Normal : tf.FontStyle.Slant != SKFontStyleSlant.Upright;
        var lo = Bucket(weightMin ?? tf.FontStyle.Weight);
        var hi = Bucket(weightMax ?? weightMin ?? tf.FontStyle.Weight);
        if (hi < lo) (lo, hi) = (hi, lo);
        for (var w = lo; w <= hi; w += 100) _registeredFaces[(fam, w, italic)] = tf;
        _registeredTypefaces.Add(tf);
        _registeredDefault ??= fam;
        InvalidateResolution();
        return tf;
    }

    /// <summary>Every family the document has asked for so far, and what answered. Under
    /// <see cref="FontPolicy.RegisteredOnly"/> every entry is <see cref="FontSource.Registered"/>;
    /// under <see cref="FontPolicy.Platform"/> this is the list of what would differ on another
    /// machine.</summary>
    public IReadOnlyList<FontResolution> Resolutions => _resolutions.Values.ToList();

    /// <summary>The registered families, for diagnostics.</summary>
    public IReadOnlyList<string> RegisteredFamilies => _registeredFaces.Keys.Select(k => k.Family).Distinct().ToList();

    private void InvalidateResolution()
    {
        _typefaces.Clear(); _fonts.Clear(); _shapers.Clear(); _measure.Clear(); _resolutions.Clear();
        _fallbackByCodepoint.Clear();
        Generation++;
    }

    /// <summary>Moves on whenever the answer to "which face draws this family" may have changed —
    /// a font registered, the policy switched. Every measurement taken before is suspect after, so
    /// a layout computed under an older generation has to be done again.</summary>
    internal int Generation { get; private set; }

    private static int Bucket(int weight) => Math.Clamp((int)Math.Round(weight / 100.0) * 100, 100, 900);

    private static bool IsGenericSans(string lowerFamily) =>
        lowerFamily is "sans-serif" or "serif" or "system-ui" or "ui-sans-serif" or "-apple-system";

    private SKTypeface? Registered(string lowerFamily, int weight, FontSlant slant)
    {
        if (_registeredFaces.Count == 0) return null;
        var family = IsGenericSans(lowerFamily) && !HasFamily(lowerFamily) ? _registeredDefault : lowerFamily;
        if (family is null) return null;
        var italic = slant != FontSlant.Normal;
        // The style first: an italic request with no italic face takes the upright one rather than
        // nothing, and vice versa — a wrong slant beats a wrong family.
        return Nearest(family, weight, italic) ?? Nearest(family, weight, !italic);
    }

    private bool HasFamily(string lowerFamily)
    {
        foreach (var k in _registeredFaces.Keys) if (k.Family == lowerFamily) return true;
        return false;
    }

    // CSS font-matching for weight: at or below 400 prefer lighter faces going down, then heavier
    // going up; at or above 500 prefer heavier going up, then lighter going down — except that 400
    // and 500 try each other first, so Regular and Medium stand in for one another before Bold does.
    private SKTypeface? Nearest(string family, int weight, bool italic)
    {
        var want = Bucket(weight);
        if (_registeredFaces.TryGetValue((family, want, italic), out var exact)) return exact;
        if (want is 400 or 500 && _registeredFaces.TryGetValue((family, 900 - want, italic), out var twin)) return twin;
        var down = want <= 400;
        for (var pass = 0; pass < 2; pass++)
        {
            var step = down ? -100 : 100;
            for (var w = want + step; w is >= 100 and <= 900; w += step)
                if (_registeredFaces.TryGetValue((family, w, italic), out var tf)) return tf;
            down = !down;
        }
        return null;
    }

    public SKTypeface GetTypeface(string family, int weight, FontSlant slant = FontSlant.Normal)
    {
        var key = (family.ToLowerInvariant(), weight, slant);
        if (_typefaces.TryGetValue(key, out var tf)) return tf;

        // Registered (embedded) faces win; then the platform. A family with no italic face: ask the
        // platform to synthesise/substitute rather than silently rendering upright.
        FontSource source;
        tf = Registered(key.Item1, weight, slant);
        if (tf is not null) source = FontSource.Registered;
        else if (_policy == FontPolicy.RegisteredOnly) throw new FontNotRegisteredException(family);
        else
        {
            var style = new SKFontStyle(weight, (int)SKFontStyleWidth.Normal, Slant(slant));
            tf = SKTypeface.FromFamilyName(family, style);
            // Skia answers an unknown family with its default face rather than null; say which.
            source = tf is not null && string.Equals(tf.FamilyName, family, StringComparison.OrdinalIgnoreCase)
                ? FontSource.Platform : FontSource.Default;
            tf ??= SKTypeface.Default;
            // A CSS generic family the platform does not know by name. Windows knows none of them:
            // `monospace`, `serif` and `cursive` all came back as Segoe UI, so monospace text was
            // proportional and serif text sans — and SkiaSharp 4 stopped mapping `monospace` on macOS
            // too. Linux's fontconfig maps them itself, which is why it was never seen there. So try
            // the faces each platform actually has for the generic, in order, and take the first that
            // exists. `sans-serif` and `system-ui` are not listed: the default face IS sans.
            if (source == FontSource.Default && GenericCandidates(key.Item1) is { } candidates)
                foreach (var name in candidates)
                    if (SKTypeface.FromFamilyName(name, style) is { } concrete
                        && string.Equals(concrete.FamilyName, name, StringComparison.OrdinalIgnoreCase))
                    {
                        tf = concrete;
                        source = FontSource.Platform;
                        break;
                    }
            // …and from SkiaSharp 4 that default is the UPRIGHT, REGULAR face whatever style was asked
            // for: `sans-serif` (which Windows does not know by that name) in italic came back as the
            // very same Segoe UI typeface as upright, so every italic run in the default family drew
            // upright. Ask again for the family it fell back to, by its real name, with the style —
            // which finds Segoe UI Italic, and a real bold face rather than a synthesised one.
            if (source == FontSource.Default && !MatchesStyle(tf, weight, slant)
                && SKTypeface.FromFamilyName(tf.FamilyName, style) is { } styled && MatchesStyle(styled, weight, slant))
                tf = styled;
        }
        _typefaces[key] = tf;
        _resolutions[key] = new FontResolution(family, weight, slant, tf.FamilyName, source);
        return tf;
    }

    // Real faces for a CSS generic family, most specific first, across Windows, macOS and Linux. Only
    // consulted when the platform does not know the generic name itself.
    private static string[]? GenericCandidates(string lowerFamily) => lowerFamily switch
    {
        "monospace" or "ui-monospace" =>
            ["Consolas", "Cascadia Mono", "Menlo", "SF Mono", "Monaco", "DejaVu Sans Mono",
             "Liberation Mono", "Noto Sans Mono", "Courier New", "Courier"],
        "serif" or "ui-serif" =>
            ["Times New Roman", "Times", "Georgia", "DejaVu Serif", "Liberation Serif", "Noto Serif"],
        _ => null,
    };

    // Close enough to what was asked that asking again could not do better: the right slant, and a
    // weight on the same side of the bold threshold (a face is not required to have every weight).
    private static bool MatchesStyle(SKTypeface tf, int weight, FontSlant slant) =>
        (tf.FontStyle.Slant != SKFontStyleSlant.Upright) == (slant != FontSlant.Normal)
        && (tf.FontStyle.Weight >= 600) == (weight >= 600);

    public SKFont GetFont(ComputedStyle s) => GetFont(s.FontFamily, s.FontWeight, s.FontSize, s.FontStyle);

    public SKFont GetFont(string family, int weight, float size, FontSlant slant = FontSlant.Normal)
    {
        var key = (family.ToLowerInvariant(), weight, (int)MathF.Round(size * 4), slant); // 0.25px buckets
        if (_fonts.TryGetValue(key, out var f)) return f;
        var tf = GetTypeface(family, weight, slant);
        f = new SKFont(tf, size)
        {
            Edging = SKFontEdging.SubpixelAntialias, Subpixel = true,
            Embolden = NeedsSyntheticBold(tf, weight),
        };
        _fonts[key] = f;
        return f;
    }

    /// <summary>
    /// Whether a bold request has to be SYNTHESISED on this face: the cascade asked for a bold
    /// weight and the face that answered is not one.
    ///
    /// <para>Google Fonts answers a modern browser's request for <c>Inter:wght@400;700</c> with ONE
    /// file — a variable face carrying a <c>wght</c> axis — declared twice. Registered that way the
    /// engine resolved <c>font-weight: 700</c> to the same bytes as 400 and drew the two identically,
    /// so every bold name, title and kicker set in a face from that service came out regular (#263).
    /// SkiaSharp 3.116 had no way to set a variation axis. SkiaSharp 4, which the engine now builds
    /// against, has one (<c>SKFontArguments</c>), but instancing a variable face per weight is not
    /// done yet — so for now a face
    /// that is lighter than asked is thickened the way a browser's <c>font-synthesis: weight</c>
    /// thickens a family with no bold file. The threshold is the browsers' (600), and the test is on
    /// the FACE's own weight rather than the registration's: a static Bold file declared at 700 says
    /// 700 of itself and is left alone; a variable file's default instance says 400 and is not.</para>
    /// </summary>
    public static bool NeedsSyntheticBold(SKTypeface tf, int weight) =>
        weight >= 600 && tf.FontStyle.Weight < 600;

    /// <summary>A HarfBuzz shaper for the (family, weight, slant), cached per typeface.</summary>
    public SKShaper GetShaper(string family, int weight, FontSlant slant = FontSlant.Normal)
    {
        var key = (family.ToLowerInvariant(), weight, slant);
        if (_shapers.TryGetValue(key, out var sh)) return sh;
        sh = new SKShaper(GetTypeface(family, weight, slant));
        _shapers[key] = sh;
        return sh;
    }

    /// <summary>A font for a specific typeface + size (used for fallback runs), cached. The weight
    /// is the one the cascade ASKED for, so a run drawn in a face that cannot answer it bold is
    /// thickened the same way the primary face is (<see cref="NeedsSyntheticBold"/>).</summary>
    public SKFont GetFont(SKTypeface typeface, float size, int weight = 400)
    {
        var embolden = NeedsSyntheticBold(typeface, weight);
        var key = (typeface, (int)MathF.Round(size * 4), embolden);
        if (_fontsByTypeface.TryGetValue(key, out var f)) return f;
        f = new SKFont(typeface, size) { Edging = SKFontEdging.SubpixelAntialias, Subpixel = true, Embolden = embolden };
        _fontsByTypeface[key] = f;
        return f;
    }

    /// <summary>A HarfBuzz shaper for a specific typeface (fallback runs), cached.</summary>
    public SKShaper GetShaper(SKTypeface typeface)
    {
        if (_shapersByTypeface.TryGetValue(typeface, out var sh)) return sh;
        sh = new SKShaper(typeface);
        _shapersByTypeface[typeface] = sh;
        return sh;
    }

    /// <summary>Split <paramref name="text"/> into runs by which typeface can render each character:
    /// the primary family, or a fallback face for glyphs it lacks (found once per codepoint and
    /// cached). Runs concatenate back to the original text. Codepoint-aware (surrogate pairs stay
    /// together), so emoji and astral characters route to an emoji/symbol font.</summary>
    public List<(string Text, SKTypeface Typeface)> SplitRuns(string text, string family, int weight,
        FontSlant slant = FontSlant.Normal)
    {
        var primary = GetTypeface(family, weight, slant);
        var runs = new List<(string, SKTypeface)>();
        if (string.IsNullOrEmpty(text)) return runs;

        var sb = new StringBuilder();
        SKTypeface? current = null;
        for (var i = 0; i < text.Length;)
        {
            var high = char.IsHighSurrogate(text[i]) && i + 1 < text.Length;
            var cp = high ? char.ConvertToUtf32(text[i], text[i + 1]) : text[i];
            var len = high ? 2 : 1;
            var tf = TypefaceForCodepoint(primary, family, weight, slant, cp);
            if (current is null) current = tf;
            else if (!ReferenceEquals(tf, current)) { runs.Add((sb.ToString(), current)); sb.Clear(); current = tf; }
            sb.Append(text, i, len);
            i += len;
        }
        if (sb.Length > 0) runs.Add((sb.ToString(), current!));
        return runs;
    }

    // The face to render one codepoint: the primary if it has the glyph (ASCII fast-pathed), else a
    // fallback that does (cached per codepoint); the primary if nothing matches (graceful tofu).
    // Under RegisteredOnly the search is confined to the registered faces: a platform emoji font is
    // exactly the kind of per-machine difference that policy exists to exclude.
    private SKTypeface TypefaceForCodepoint(SKTypeface primary, string family, int weight, FontSlant slant, int cp)
    {
        if (cp < 0x80 || HasGlyph(primary, cp)) return primary;
        if (_fallbackByCodepoint.TryGetValue(cp, out var cached)) return cached ?? primary;
        SKTypeface? fb = null;
        if (_policy == FontPolicy.RegisteredOnly)
        {
            foreach (var tf in _registeredTypefaces)
                if (!ReferenceEquals(tf, primary) && HasGlyph(tf, cp)) { fb = tf; break; }
        }
        else
        {
            try { fb = SKFontManager.Default.MatchCharacter(family, new SKFontStyle(weight, (int)SKFontStyleWidth.Normal, Slant(slant)), null, cp); }
            catch { /* no font manager match → tofu in the primary */ }
        }
        _fallbackByCodepoint[cp] = fb;
        // Nothing on this machine can draw this character, so it will paint as a .notdef box. That
        // is the right thing to DO — a missing glyph must not take the app down — but it is the
        // wrong thing to do silently, because tofu in a screenshot is easily read as a font-size or
        // encoding problem. Announced on the same pattern as StyleResolver.UnsupportedProperty, and
        // only once per codepoint: the cache above means this line is reached once and then never
        // again for that character.
        if (fb is null) GlyphMissing?.Invoke(cp);
        return fb ?? primary;
    }

    /// <summary>Development-time hook: a codepoint no available face could draw. Set by
    /// <c>CupriDoctor</c> around a trial render; null the rest of the time, so this costs a null
    /// check on a path that already only runs once per unseen character.</summary>
    /// <summary>Per THREAD, for the same reason <see cref="Style.StyleResolver.UnsupportedProperty"/>
    /// is: one field for the whole process meant a render on another thread could plant a finding in
    /// a check of a different document, or take one away (#185).</summary>
    [ThreadStatic] internal static Action<int>? GlyphMissing;

    private bool HasGlyph(SKTypeface tf, int cp)
    {
        if (!_probes.TryGetValue(tf, out var probe)) { probe = new SKFont(tf, 16f); _probes[tf] = probe; }
        return probe.ContainsGlyph(cp);
    }

    /// <summary>
    /// Measure text width using HarfBuzz shaping (correct advances/kerning/ligatures) across
    /// fallback-face runs, falling back to Skia's simple measurement if the native shaper is
    /// unavailable.
    /// </summary>
    public float MeasureText(string family, int weight, float size, string text,
                            FontSlant slant = FontSlant.Normal, float letterSpacing = 0f,
                            bool tabularNums = false)
    {
        if (string.IsNullOrEmpty(text)) return 0f;
        // Tracking is added after every cluster, INCLUDING the last, which is what browsers do and
        // what makes a trailing space of tracking part of the box. Measured separately from the
        // shaped width so the shaping cache stays keyed on the font and the text alone.
        if (letterSpacing != 0f)
            return MeasureText(family, weight, size, text, slant, 0f, tabularNums)
                 + letterSpacing * ClusterCount(text);

        // Cache by (font, text): during animation the same words are re-measured every frame, and each
        // miss runs run-splitting + HarfBuzz shaping (the layout pass's dominant cost + allocation).
        // Measurements are deterministic and fonts don't change at runtime, so the cache never invalidates.
        // The flag is part of the key: the same string measures two different widths depending on
        // it, and sharing one entry would hand a tabular measurement to a prose run or the reverse.
        var key = (family, weight, (int)MathF.Round(size * 4), slant, text, tabularNums);
        if (_measure.TryGetValue(key, out var cached)) return cached;

        var total = 0f;
        foreach (var (segment, tf) in SplitRuns(text, family, weight, slant))
        {
            var font = GetFont(tf, size, weight);
            try
            {
                var shaper = GetShaper(tf);
                var shaped = shaper.Shape(segment, font);
                total += shaped.Width;
                // The SAME call the painter makes, so the two cannot disagree about the width.
                if (tabularNums) { TabularShifts(shaped, segment, shaper, font, out var extra); total += extra; }
            }
            catch { total += font.MeasureText(segment); }
        }
        _measure[key] = total;
        return total;
    }

    /// <summary>
    /// Where each glyph of a shaped run must move, and how much wider the run becomes, to put every
    /// digit on the widest digit's advance.
    ///
    /// <para><b>This is the only place that arithmetic exists, and that is the point.</b> Measuring
    /// and painting have to agree exactly — a run measured one width and drawn another is text that
    /// overflows its box, clips, or sits off-centre, and the two code paths are a hundred lines
    /// apart. So both call this, and neither can drift.</para>
    ///
    /// <para>Each digit is CENTRED in its slot rather than left-aligned: a 1 given a 0's advance and
    /// pushed left leaves a visible gap after it, which is what "monospaced digits" done carelessly
    /// looks like. Non-digits are untouched, so <c>15:00:32</c> keeps its colons tight.</para>
    ///
    /// <para>Returns null when there is nothing to do — no digits in the run, or the font already
    /// gives them equal advances (many UI faces do). That null is the fast path: every string in the
    /// document asks this question and almost none of them need an answer.</para>
    ///
    /// <para><b>Both sides of the comparison come from the same shaper</b> (#335). The widest digit
    /// used to be measured by Skia (<c>SKFont.MeasureText</c>) and each glyph's advance by HarfBuzz,
    /// and nothing makes those two agree: under SkiaSharp 4 on macOS, and on Android, a face whose
    /// digits are all one width still came out padded, so every digit got a gap. And a shaped run's
    /// cluster values are UTF-8 BYTE offsets, not string indexes — after a <c>·</c> (two bytes) every
    /// lookup landed one character late, so letters were padded as if they were digits ("eng i ne")
    /// and digits were missed. Neither shows on an ASCII-only string in a desktop face, which is why
    /// the desktop tests passed.</para>
    /// </summary>
    /// <param name="shaped">The shaped run, whose cluster map says which glyph came from which char.</param>
    /// <param name="segment">The source text of that run.</param>
    /// <param name="shaper">The shaper that produced <paramref name="shaped"/> — the digit advances are
    /// measured with it, so they compare like with like.</param>
    /// <param name="font">The face it was shaped in.</param>
    /// <param name="extraWidth">How much wider the run is once the digits are padded.</param>
    internal float[]? TabularShifts(SKShaper.Result shaped, string segment, SKShaper shaper, SKFont font,
                                    out float extraWidth)
    {
        extraWidth = 0f;
        var n = shaped.Codepoints.Length;
        if (n == 0) return null;

        var widest = MaxDigitAdvance(shaper, font);
        if (widest <= 0) return null;
        var charAt = Utf8OffsetsToChars(segment);

        // Cluster starts in visual order, so a cluster's own advance is the gap to the next one.
        // Derived from the shaped positions rather than measured separately: this is what the run
        // ACTUALLY laid out as, kerning and all.
        float[]? shifts = null;
        var running = 0f;
        for (var g = 0; g < n; g++)
        {
            var cluster = (int)shaped.Clusters[g];
            var index = charAt is null ? cluster : cluster >= 0 && cluster < charAt.Length ? charAt[cluster] : -1;
            var isDigit = index >= 0 && index < segment.Length && char.IsAsciiDigit(segment[index]);
            var advance = (g + 1 < n ? shaped.Points[g + 1].X : shaped.Width) - shaped.Points[g].X;
            var pad = isDigit && advance > 0 ? widest - advance : 0f;
            // A HUNDREDTH OF A DIGIT, not an absolute hundredth of a pixel, and the difference is
            // not academic: on macOS the generic monospace face reports digit advances that differ
            // by 0.0195px at 40pt -- rounding, invisible, and nothing anyone wants padded. An
            // absolute floor also scales the wrong way, getting stricter as the text gets smaller.
            // Relative to the widest digit, a face that is tabular to within a rounding error takes
            // the null fast path at every size, and Georgia's genuine 0.7px gaps still pad.
            if (pad > widest * 0.01f)
            {
                shifts ??= new float[n];
                shifts[g] = running + pad / 2f;     // centred in the slot
                running += pad;
            }
            else if (shifts is not null) shifts[g] = running;
        }
        if (shifts is null) return null;
        extraWidth = running;
        return shifts;
    }

    /// <summary>The widest advance among the ten digits in this face, cached — what a tabular digit
    /// occupies. Keyed on the typeface and the size because an advance is in pixels. Shaped, not
    /// measured by Skia: it is compared against shaped advances, and the two need not agree.</summary>
    private float MaxDigitAdvance(SKShaper shaper, SKFont font)
    {
        if (font.Typeface is not { } tf) return 0f;
        var key = (tf, (int)MathF.Round(font.Size * 4));
        if (_maxDigit.TryGetValue(key, out var cached)) return cached;
        var widest = 0f;
        for (var d = '0'; d <= '9'; d++)
        {
            float w;
            try { w = shaper.Shape(d.ToString(), font).Width; }
            catch { w = font.MeasureText(d.ToString()); }
            widest = MathF.Max(widest, w);
        }
        _maxDigit[key] = widest;
        return widest;
    }

    /// <summary>For each UTF-8 byte offset of <paramref name="text"/>, the UTF-16 index of the char
    /// it belongs to — what a shaped run's cluster values are, turned back into string indexes. Null
    /// for ASCII text, where the two are the same and nothing needs allocating.</summary>
    private static int[]? Utf8OffsetsToChars(string text)
    {
        var ascii = true;
        foreach (var c in text) if (c > 0x7F) { ascii = false; break; }
        if (ascii) return null;
        var map = new int[System.Text.Encoding.UTF8.GetByteCount(text)];
        var b = 0;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            int bytes;
            if (char.IsHighSurrogate(c) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
            {
                bytes = 4;
                for (var k = 0; k < bytes && b + k < map.Length; k++) map[b + k] = i;
                b += bytes;
                i++;
                continue;
            }
            bytes = c <= 0x7F ? 1 : c <= 0x7FF ? 2 : 3;
            for (var k = 0; k < bytes && b + k < map.Length; k++) map[b + k] = i;
            b += bytes;
        }
        return map;
    }

    // Keyed on the typeface OBJECT, as the shaper cache beside it is: SkiaSharp exposes no
    // stable id here, and the faces are long-lived and shared.
    private readonly Dictionary<(SKTypeface, int), float> _maxDigit = new();

    public float MeasureText(ComputedStyle s, string text) =>
        MeasureText(s.FontFamily, s.FontWeight, s.FontSize, text, s.FontStyle, s.LetterSpacing,
                    s.TabularNums);

    /// <summary>Grapheme clusters in <paramref name="text"/> — what tracking is added after.
    ///
    /// <para>Clusters rather than chars: a surrogate pair is one letter, and a combining mark is part
    /// of the letter before it. Counting UTF-16 units would space an emoji twice and push an accent
    /// off the vowel it sits on.</para></summary>
    internal static int ClusterCount(string text)
    {
        var n = 0;
        var e = System.Globalization.StringInfo.GetTextElementEnumerator(text);
        while (e.MoveNext()) n++;
        return n;
    }

    /// <summary>Line height in px for a style (font-size × line-height multiple).</summary>
    /// <summary>The line box, in px: an absolute <c>line-height</c> as given, otherwise the ratio
    /// against this element's own font size.</summary>
    public static float LineHeightPx(ComputedStyle s) => s.LineHeightPx ?? s.FontSize * s.LineHeight;

    public void Dispose()
    {
        foreach (var sh in _shapers.Values) sh.Dispose();
        foreach (var sh in _shapersByTypeface.Values) sh.Dispose();
        foreach (var f in _fonts.Values) f.Dispose();
        foreach (var f in _fontsByTypeface.Values) f.Dispose();
        foreach (var p in _probes.Values) p.Dispose();
        foreach (var t in _registeredTypefaces) t.Dispose();
        // The resolution cache may hold registered faces — skip those (just disposed above).
        foreach (var t in _typefaces.Values) if (!_registeredTypefaces.Contains(t)) t.Dispose();
        _shapers.Clear(); _shapersByTypeface.Clear();
        _fonts.Clear(); _fontsByTypeface.Clear(); _probes.Clear();
        _typefaces.Clear(); _measure.Clear(); _registeredFaces.Clear(); _registeredTypefaces.Clear(); _resolutions.Clear();
    }
}
