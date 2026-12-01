using System.Text.RegularExpressions;

namespace CupriFace.Style;

/// <summary>A media condition (min/max width and height). Null bounds are unconstrained.
/// Height matters on phones: landscape is WIDE but SHORT, so a width-only breakpoint written for
/// desktop windows would also fire there — `(min-width:…) and (min-height:…)` tells them apart.</summary>
public readonly struct MediaCondition
{
    public readonly float? MinWidth, MaxWidth, MinHeight, MaxHeight;
    public MediaCondition(float? min, float? max, float? minH = null, float? maxH = null)
    { MinWidth = min; MaxWidth = max; MinHeight = minH; MaxHeight = maxH; }
    public bool Matches(float width, float height) =>
        (MinWidth is not { } mn || width >= mn) && (MaxWidth is not { } mx || width <= mx)
        && (MinHeight is not { } mnh || height >= mnh) && (MaxHeight is not { } mxh || height <= mxh);
}

/// <summary>One parsed CSS rule: a single selector plus its declarations.</summary>
public sealed class CssRule
{
    public required string Selector { get; init; }
    public required int Specificity { get; init; }
    public int Order { get; set; }
    public required Dictionary<string, string> Declarations { get; init; }
    public MediaCondition? Media { get; init; }

    /// <summary>The selector compiled ONCE by AngleSharp's selector engine (rules are parsed once and
    /// cached across rebuilds). Null = the engine couldn't parse it — the rule never matches.</summary>
    public AngleSharp.Css.Dom.ISelector? Compiled;

    /// <summary>Bucket key for match candidacy: the rightmost compound's class (preferred), id, or tag.
    /// An element is only tested against rules bucketed under its own tag/classes/id (plus the keyless
    /// bucket), so rules for components not on the page cost nothing. All null = test on every element.</summary>
    public string? KeyClass, KeyId, KeyTag;

    /// <summary>For a rule written against <c>::before</c>/<c>::after</c>: which side, and the
    /// compiled selector of the elements that OWN the generated child (interaction state removed —
    /// see <see cref="PseudoElements.OwnerQuery"/>). <see cref="Selector"/> and
    /// <see cref="Compiled"/> are then the rewritten form that matches the generated element
    /// itself. Null on every ordinary rule.</summary>
    public string? Pseudo;
    public AngleSharp.Css.Dom.ISelector? PseudoOwner;

    /// <summary>Every declaration in this rule changes how an element is PAINTED and nothing about
    /// where it is — a hover colour, a focus ring, a pressed shadow. Whether such a rule matches
    /// cannot alter a layout, which is what lets a restyle that only gained or lost rules like it
    /// keep the geometry it has. Worked out once, on first asking.</summary>
    internal bool PaintOnly => _paintOnly ??= ComputePaintOnly();
    private bool? _paintOnly;

    private bool ComputePaintOnly()
    {
        foreach (var name in Declarations.Keys)
            if (!PaintOnlyProperties.Contains(name)) return false;   // a --token is not in it either
        return true;
    }

    // Deliberately short, and a property is added only when it is certain that nothing in layout
    // reads what it sets. Everything not named here — including every property not yet thought of —
    // is assumed to move boxes. (`background` and the border colours are here although layout DOES
    // ask whether an inline element paints at all; the restyle checks that one question itself.)
    private static readonly HashSet<string> PaintOnlyProperties = new(StringComparer.OrdinalIgnoreCase)
    {
        "color", "background", "background-color", "opacity", "box-shadow",
        "transform", "filter", "cursor", "visibility",
        "outline", "outline-color", "outline-width", "outline-offset", "outline-style",
        "border-color", "border-top-color", "border-right-color", "border-bottom-color", "border-left-color",
        "text-decoration", "text-decoration-line", "text-decoration-color",
        "transition", "transition-property", "transition-duration", "transition-delay", "transition-timing-function",
    };
}

/// <summary>
/// Minimal CSS parser. Splits a stylesheet into <see cref="CssRule"/>s; selector
/// *matching* is delegated to AngleSharp's selector engine at resolve time. Handles
/// comments, comma-grouped selectors, and <c>prop: value;</c> declarations.
/// </summary>
public static partial class CssParser
{
    [GeneratedRegex(@"/\*.*?\*/", RegexOptions.Singleline)]
    private static partial Regex CommentRegex();

    /// <summary>CSS with its comments removed.
    ///
    /// <para>Public to the assembly because the keyframes parser needs the SAME answer. It used to
    /// work on the raw text, so a <c>/* comment */</c> between two stops was swallowed into the next
    /// stop's selector — <c>"/* one */ 60%"</c> parses as no percentage at all, and the stop was
    /// silently dropped. The animation then interpolated between whatever stops were left and
    /// extrapolated past the end: with two comments a bar declared to finish at 545px settled at
    /// 714px and held there (#184). Comments are legal anywhere, and the stops of a keyframes block
    /// are exactly where an author wants to write them.</para></summary>
    internal static string StripComments(string css) => CommentRegex().Replace(css, string.Empty);

    public static List<CssRule> Parse(string? css)
    {
        var rules = new List<CssRule>();
        if (string.IsNullOrWhiteSpace(css)) return rules;
        ParseInto(StripComments(css), rules, media: null);
        return rules;
    }

    private static void ParseInto(string css, List<CssRule> rules, MediaCondition? media)
    {
        var i = 0;
        while (i < css.Length)
        {
            var open = css.IndexOf('{', i);
            if (open < 0) break;
            var close = MatchBrace(css, open);
            if (close < 0) break;

            // Everything up to the '{' is the header — EXCEPT any statement at-rules sitting in
            // front of it. `@import`, `@charset`, `@layer x;`, `@namespace` end at a semicolon and
            // have no block of their own, so they rode into the next rule's selector: the header
            // then began with '@', the whole rule was skipped as an at-rule, and the author lost
            // the first rule of their stylesheet (#289). Exactly one rule, whichever it was, which
            // is why it read as one rule mysteriously not applying rather than as a parse failure.
            // A font `@import` at the top of a sheet is the ordinary way to pull a web font in CSS,
            // and it cost 18 of 165 corpus compositions their first rule — one of them its entire
            // background, size and clipping, because the rule it ate was the composition root.
            var headerStart = i + AfterStatements(css[i..open]);
            var header = css[headerStart..open].Trim();
            var body = css[(open + 1)..close];
            i = close + 1;

            if (header.StartsWith("@media", StringComparison.OrdinalIgnoreCase))
            {
                ParseInto(body, rules, ParseMedia(header)); // nested rules inherit the condition
                continue;
            }
            if (header.Length == 0 || header.StartsWith('@'))
                continue; // @keyframes handled elsewhere; skip other at-rules

            var decls = ParseDeclarations(body);
            if (decls.Count == 0) continue;

            foreach (var selRaw in header.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            {
                // Interaction pseudo-classes are matched via marker attributes toggled at runtime.
                var sel = selRaw.Replace(":hover", "[data-hover]").Replace(":active", "[data-active]")
                                // Before ":focus", which is a prefix of it — replacing the shorter
                                // one first would leave ":focus-visible" as "[data-focus]-visible".
                                .Replace(":focus-visible", "[data-focus]")
                                .Replace(":focus", "[data-focus]")
                                // Files being dragged over a .cupri-drop target. CSS has no standard
                                // pseudo for this (only a -moz- prefixed one), but an author reaching
                                // for it is reaching for :hover's neighbour, so it is spelled like one.
                                .Replace(":drop-over", "[data-drop-over]");
                // A pseudo-element rule is rewritten to match the element that stands in for it
                // (#261). The specificity is the author's selector's plus one type, which is what
                // a pseudo-element counts for; the bucket key becomes the stand-in's tag, so the
                // rule is only ever tested on generated elements.
                var pseudo = PseudoElements.Split(sel);
                var specificity = pseudo is { } p0 ? Specificity(p0.Base) + 1 : Specificity(sel);
                if (pseudo is { } p1) sel = PseudoElements.SelectorFor(p1.Base, p1.Side);
                var rule = new CssRule
                {
                    Selector = sel,
                    Specificity = specificity,
                    Order = rules.Count,
                    Declarations = decls,
                    Media = media,
                    Compiled = SelectorParser.ParseSelector(sel),
                    Pseudo = pseudo?.Side,
                    PseudoOwner = pseudo is { } p2 ? SelectorParser.ParseSelector(PseudoElements.OwnerQuery(p2.Base)) : null,
                };
                (rule.KeyClass, rule.KeyId, rule.KeyTag) = RightmostKey(sel);
                rules.Add(rule);
            }
        }
    }

    /// <summary>Where the real header starts in the text before a '{': just past the last
    /// statement-level <c>;</c>, which is the terminator of a blockless at-rule. Semicolons inside
    /// a string or a <c>url(…)</c> do not count — <c>@import url("a;b.css")</c> and a data URI both
    /// carry one — and a selector cannot contain one at all, so the LAST top-level semicolon is
    /// always the last at-statement's end.</summary>
    private static int AfterStatements(string before)
    {
        var depth = 0;
        var quote = '\0';
        var last = -1;
        for (var i = 0; i < before.Length; i++)
        {
            var ch = before[i];
            if (quote != '\0') { if (ch == quote) quote = '\0'; continue; }
            if (ch is '"' or '\'') quote = ch;
            else if (ch == '(') depth++;
            else if (ch == ')') { if (depth > 0) depth--; }
            else if (ch == ';' && depth == 0) last = i;
        }
        return last + 1;
    }

    private static int MatchBrace(string s, int open)
    {
        var depth = 0;
        for (var i = open; i < s.Length; i++)
        {
            if (s[i] == '{') depth++;
            else if (s[i] == '}' && --depth == 0) return i;
        }
        return -1;
    }

    private static MediaCondition ParseMedia(string header)
    {
        float? Feature(string name)
        {
            var m = Regex.Match(header, name + @"\s*:\s*([\d.]+)px", RegexOptions.IgnoreCase);
            return m.Success && CssNumber.TryParse(m.Groups[1].Value, out var value) ? value : null;
        }
        return new MediaCondition(Feature("min-width"), Feature("max-width"),
                                  Feature("min-height"), Feature("max-height"));
    }

    private static readonly AngleSharp.Css.Parser.CssSelectorParser SelectorParser = new();

    // The bucket key for a (comma-free) selector: the RIGHTMOST compound's class (preferred — most
    // selective), else its id, else its tag. Tokens inside parentheses (`:not(.x)`) or attribute
    // brackets don't identify the subject and are ignored, as are pseudo names. A compound with none
    // of the three (attribute-only / universal) returns all-null → the rule is tested on every element.
    private static (string? Class, string? Id, string? Tag) RightmostKey(string sel)
    {
        string? cls = null, id = null, tag = null;
        int paren = 0, bracket = 0;
        var i = 0;
        var tagPos = true; // a bare ident here would be a type selector (start / after a combinator)
        while (i < sel.Length)
        {
            var c = sel[i];
            if (c == '(') { paren++; i++; continue; }
            if (c == ')') { paren = Math.Max(0, paren - 1); i++; continue; }
            if (paren > 0) { i++; continue; }
            if (c == '[') { bracket++; i++; continue; }
            if (c == ']') { bracket = Math.Max(0, bracket - 1); tagPos = false; i++; continue; }
            if (bracket > 0) { i++; continue; }

            if (char.IsWhiteSpace(c) || c is '>' or '+' or '~')
            {
                cls = id = tag = null; // a combinator: what follows is a NEW rightmost compound
                tagPos = true;
                i++;
                continue;
            }
            if (c is '.' or '#')
            {
                var start = ++i;
                while (i < sel.Length && (char.IsLetterOrDigit(sel[i]) || sel[i] is '-' or '_')) i++;
                if (i > start) { if (c == '.') cls = sel[start..i]; else id = sel[start..i]; }
                tagPos = false;
                continue;
            }
            if (c == ':') // pseudo-class/element: skip the name; a following `(` is handled above
            {
                while (i < sel.Length && sel[i] == ':') i++;
                while (i < sel.Length && (char.IsLetterOrDigit(sel[i]) || sel[i] is '-' or '_')) i++;
                tagPos = false;
                continue;
            }
            if (char.IsLetter(c))
            {
                var start = i;
                while (i < sel.Length && (char.IsLetterOrDigit(sel[i]) || sel[i] is '-' or '_')) i++;
                if (tagPos) tag = sel[start..i].ToLowerInvariant();
                tagPos = false;
                continue;
            }
            tagPos = false; // '*' or anything unrecognised
            i++;
        }
        // Prefer the most selective key; only ONE is used, so a rule lands in exactly one bucket.
        return cls is not null ? (cls, null, null) : id is not null ? (null, id, null) : (null, null, tag);
    }

    public static Dictionary<string, string> ParseDeclarations(string body)
    {
        var decls = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var part in SplitDeclarations(body))
        {
            var colon = part.IndexOf(':');
            if (colon <= 0) continue;
            var prop = part[..colon].Trim();
            var val = part[(colon + 1)..].Trim();
            if (prop.Length > 0 && val.Length > 0)
                decls[prop] = val;
        }
        return decls;
    }

    /// <summary>The declarations of a block, split on the semicolons BETWEEN them — not on one
    /// inside parentheses or a string. A plain split cut <c>url(data:image/png;base64,…)</c> at
    /// its media type, so an inline image as a background never loaded (#267).</summary>
    private static IEnumerable<string> SplitDeclarations(string body)
    {
        var depth = 0;
        var quote = '\0';
        var start = 0;
        for (var i = 0; i < body.Length; i++)
        {
            var ch = body[i];
            if (quote != '\0') { if (ch == quote) quote = '\0'; continue; }
            if (ch is '"' or '\'') quote = ch;
            else if (ch == '(') depth++;
            else if (ch == ')') { if (depth > 0) depth--; }
            else if (ch == ';' && depth == 0)
            {
                var t = body[start..i].Trim();
                if (t.Length > 0) yield return t;
                start = i + 1;
            }
        }
        var last = body[start..].Trim();
        if (last.Length > 0) yield return last;
    }

    /// <summary>Rough CSS specificity: (#id, .class/[attr]/:pseudo, type) packed into one int.</summary>
    private static int Specificity(string selector)
    {
        int ids = 0, classes = 0, types = 0;
        foreach (var token in selector.Split(new[] { ' ', '>', '+', '~' }, StringSplitOptions.RemoveEmptyEntries))
        {
            var t = token;
            for (var k = 0; k < t.Length; k++)
            {
                switch (t[k])
                {
                    case '#': ids++; break;
                    case '.' or '[' or ':': classes++; break;
                }
            }
            // a leading letter (not . # [ : * ) means a type selector
            if (char.IsLetter(t[0])) types++;
        }
        return ids * 10000 + classes * 100 + types;
    }
}
