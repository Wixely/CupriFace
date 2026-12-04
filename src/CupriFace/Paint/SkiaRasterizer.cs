using CupriFace.Style;
using CupriFace.Text;
using SkiaSharp;
using SkiaSharp.HarfBuzz;

namespace CupriFace.Paint;

/// <summary>
/// Plays an immutable <see cref="DisplayList"/> onto an <see cref="SKCanvas"/>. This is
/// the "render thread" side of the commit-snapshot seam: it reads only the snapshot and
/// the font cache, never the live render tree.
/// </summary>
public sealed class SkiaRasterizer : IDisposable
{
    private readonly FontService _fonts;
    public SkiaRasterizer(FontService fonts) => _fonts = fonts;

    /// <summary>Release the shaped text this rasteriser is keeping. Native objects, so released
    /// deliberately rather than left for a finalizer to find.</summary>
    public void Dispose()
    {
        DropShaped();
        DropShadowCache();
    }

    /// <summary>Whether a blurred outset <c>box-shadow</c> drawn under a ROTATION or SKEW is
    /// blurred once into a cached image and then drawn as that image, instead of being blurred again
    /// on every frame. On by default (#334).
    ///
    /// <para>Why it matters: Skia's GPU backend draws a blurred rounded rectangle analytically, in a
    /// shader, only while the transform keeps rectangles axis-aligned. A rotated or skewed one falls
    /// back to rasterising and blurring a mask on the CPU, per shadow, per frame — forty wobbling
    /// tiles with shadows pegged a core on a phone whose engine time was 2 ms. Blurring once and
    /// letting the GPU draw the result rotated is a textured quad. An axis-aligned shadow already
    /// takes the analytic path and is never routed here.</para>
    ///
    /// <para>What changes on screen: the cached shadow is sampled bilinearly at the scale it was
    /// rendered for, so under a large zoom-in it is a little softer than one blurred at that scale.
    /// For a shadow, which is soft by definition, that is hard to see; on a Pixel 10 Pro Fold it took
    /// the frame lab's heavy scene from every refresh missed to a locked 120 fps.</para>
    ///
    /// <para>Set through <c>CupriDocument.CacheTransformedShadows</c>; a <see cref="DisplayList"/>
    /// carries the document's choice, as it does <see cref="SurfaceMipmaps"/>.</para></summary>
    public bool CacheTransformedShadows { get; set; } = true;

    // Shadow images by everything that decides their pixels. Bounded and cleared wholesale when
    // full: a scene's shadows are a handful of distinct shapes, and a page that churns through
    // hundreds of sizes gains nothing from keeping them.
    private readonly record struct ShadowKey(float W, float H, CornerRadii Radius, float Sigma, uint Color, int Scale);
    private readonly Dictionary<ShadowKey, SKImage> _shadowImages = new();
    private const int ShadowCacheLimit = 128;

    /// <summary>How many shadow images the cache holds — for tests and diagnostics.</summary>
    internal int CachedShadowCount => _shadowImages.Count;

    private void DropShadowCache()
    {
        foreach (var img in _shadowImages.Values) img.Dispose();
        _shadowImages.Clear();
    }

    /// <summary>Draw an outset shadow from the cache if the transform warrants it; false to let
    /// the caller draw it the ordinary way.</summary>
    private bool DrawCachedShadow(SKCanvas canvas, SKRect rect, CornerRadii radius, float sigma, SKColor color)
    {
        if (!CacheTransformedShadows || sigma <= 0.01f || rect.Width <= 0 || rect.Height <= 0) return false;
        var m = canvas.TotalMatrix;
        if (MathF.Abs(m.SkewX) < 1e-4f && MathF.Abs(m.SkewY) < 1e-4f) return false;   // axis-aligned: analytic path

        // The device pixels per local unit, so the image is rendered at the resolution it is shown
        // at; quantised to a quarter so a gently zooming scene does not render a new image a frame.
        var scale = MathF.Max(MathF.Sqrt(m.ScaleX * m.ScaleX + m.SkewY * m.SkewY),
                              MathF.Sqrt(m.SkewX * m.SkewX + m.ScaleY * m.ScaleY));
        var q = Math.Clamp((int)MathF.Ceiling(scale * 4f), 1, 64);
        var s = q / 4f;
        var pad = MathF.Ceiling(sigma * 3f);
        var key = new ShadowKey(rect.Width, rect.Height, radius, sigma, (uint)color, q);
        if (!_shadowImages.TryGetValue(key, out var img))
        {
            var pw = (int)MathF.Ceiling((rect.Width + pad * 2f) * s);
            var ph = (int)MathF.Ceiling((rect.Height + pad * 2f) * s);
            if (pw <= 0 || ph <= 0 || (long)pw * ph > 4096L * 4096L) return false;   // absurd: draw it live
            using var surface = SKSurface.Create(new SKImageInfo(pw, ph, SKColorType.Rgba8888, SKAlphaType.Premul));
            if (surface is null) return false;
            var c = surface.Canvas;
            c.Clear(SKColors.Transparent);
            c.Scale(s);
            using var blur = SKMaskFilter.CreateBlur(SKBlurStyle.Normal, sigma);
            using var paint = new SKPaint { Color = color, IsAntialias = true, MaskFilter = blur };
            DrawRect(c, paint, pad, pad, rect.Width, rect.Height, radius);
            img = surface.Snapshot();
            if (_shadowImages.Count >= ShadowCacheLimit) DropShadowCache();
            _shadowImages[key] = img;
        }
        canvas.DrawImage(img, new SKRect(rect.Left - pad, rect.Top - pad, rect.Right + pad, rect.Bottom + pad),
                         new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.None));
        return true;
    }

    private static readonly SKSamplingOptions _imageSampling = new(SKFilterMode.Linear, SKMipmapMode.Linear);

    private static readonly SKSamplingOptions _surfaceSamplingPlain = new(SKFilterMode.Linear, SKMipmapMode.None);

    /// <summary>Whether a LIVE surface — a video, a Lottie, a GL viewport — is drawn through
    /// mipmaps, as a still image is. On by default, which is the smoothest result for a clip shown
    /// much smaller than it was encoded.
    ///
    /// <para>What it costs is what makes it a choice: a live surface is a different image every
    /// frame, and a mipmapped draw builds the whole chain for each new image it meets — a pyramid
    /// on the CPU, a <c>glGenerateMipmap</c> on a GPU — per frame, where a still image pays once and
    /// keeps it. Off, a frame is sampled bilinearly from its own pixels: indistinguishable down to
    /// about half size, and progressively less smooth below that.</para>
    ///
    /// <para>Set through <c>CupriDocument.SurfaceMipmaps</c>; a <see cref="DisplayList"/> carries
    /// the document's choice, so a render thread's own rasteriser draws it the same way.</para></summary>
    public bool SurfaceMipmaps { get; set; } = true;

    // Destination rect for an image inside its box per object-fit (always drawing the whole image;
    // the caller clips to the box, so Cover's overflow is cropped).
    private static SKRect FitRect(DrawImage di)
    {
        float bw = di.W, bh = di.H;
        float iw = di.SourceW > 0 ? di.SourceW : di.Image.Width, ih = di.SourceH > 0 ? di.SourceH : di.Image.Height;
        if (iw <= 0 || ih <= 0 || di.Fit == ObjectFit.Fill) return new SKRect(di.X, di.Y, di.X + bw, di.Y + bh);
        var scale = di.Fit switch
        {
            ObjectFit.Cover => MathF.Max(bw / iw, bh / ih),
            ObjectFit.None => 1f,
            _ => MathF.Min(bw / iw, bh / ih), // Contain
        };
        float dw = iw * scale, dh = ih * scale;
        float x = di.X + (bw - dw) / 2f, y = di.Y + (bh - dh) / 2f; // centre in the box
        return new SKRect(x, y, x + dw, y + dh);
    }

    // Build a Skia gradient shader over the box (g.X,g.Y,g.W,g.H) from a CSS gradient.
    private static SKShader BuildGradient(GradientRect g) => BuildGradient(g.Gradient, g.X, g.Y, g.W, g.H);

    private static SKShader BuildGradient(Gradient grad, float gX, float gY, float gW, float gH)
    {
        if (grad.Kind == GradientKind.Radial)
        {
            var (rcx, rcy, rx, ry) = RadialGeometry(grad.Radial, gX, gY, gW, gH);
            // Stop positions are fractions of the gradient ray, which runs from the centre to the
            // ending shape — so a px stop divides by the horizontal radius, the space the circle
            // below is built in.
            var (rc, rp) = ResolveStops(grad.Stops, rx);
            var center = new SKPoint(rcx, rcy);
            if (MathF.Abs(rx - ry) < 0.01f)
                return SKShader.CreateRadialGradient(center, rx, rc, rp, SKShaderTileMode.Clamp);
            // An ellipse is a circle of the horizontal radius with the shader's own space scaled on
            // y about the centre — Skia takes a local matrix rather than a second radius.
            return SKShader.CreateRadialGradient(center, rx, rc, rp, SKShaderTileMode.Clamp,
                SKMatrix.CreateScale(1f, ry / rx, rcx, rcy));
        }

        // Linear: the CSS gradient line through the centre at the angle (0=up, clockwise); its length
        // covers the box so the end stops sit on the far edges.
        var rad = grad.AngleDeg * MathF.PI / 180f;
        float dx = MathF.Sin(rad), dy = -MathF.Cos(rad);
        var len = MathF.Abs(gW * dx) + MathF.Abs(gH * dy);
        float cx = gX + gW / 2f, cy = gY + gH / 2f;
        var start = new SKPoint(cx - dx * len / 2f, cy - dy * len / 2f);
        var end = new SKPoint(cx + dx * len / 2f, cy + dy * len / 2f);
        var (colors, positions) = ResolveStops(grad.Stops, len);
        return SKShader.CreateLinearGradient(start, end, colors, positions, SKShaderTileMode.Clamp);
    }

    /// <summary>
    /// A radial gradient's centre and radii in the box (gX, gY, gW, gH), from its prelude (#278).
    ///
    /// <para>The centre and the size are one calculation, not two: every extent keyword measures
    /// FROM the centre, so moving it changes the radius as well. That is why the old constants were
    /// self-consistent and still wrong — half the box diagonal is the farthest corner, but only
    /// from the middle.</para>
    ///
    /// <para>A corner extent keeps the aspect ratio of the matching side extent and scales it until
    /// the ellipse passes through that corner, which is what CSS specifies.</para>
    /// </summary>
    private static (float Cx, float Cy, float Rx, float Ry) RadialGeometry(RadialSpec spec, float gX, float gY, float gW, float gH)
    {
        var cx = gX + (spec.CenterX.IsAuto ? gW / 2f : spec.CenterX.Resolve(gW));
        var cy = gY + (spec.CenterY.IsAuto ? gH / 2f : spec.CenterY.Resolve(gH));

        float rx, ry;
        if (!spec.RadiusX.IsAuto)
        {
            rx = spec.RadiusX.Resolve(gW);
            ry = spec.RadiusY.IsAuto ? rx : spec.RadiusY.Resolve(gH);
        }
        else
        {
            // Distances from the centre to each side. Absolute, so a centre outside the box still
            // gives a sane shape rather than a negative radius.
            float dl = MathF.Abs(cx - gX), dr = MathF.Abs(gX + gW - cx);
            float dt = MathF.Abs(cy - gY), db = MathF.Abs(gY + gH - cy);
            var circle = spec.Shape == RadialShape.Circle;
            var far = spec.Extent is RadialExtent.FarthestSide or RadialExtent.FarthestCorner;
            var corner = spec.Extent is RadialExtent.ClosestCorner or RadialExtent.FarthestCorner;

            if (circle)
            {
                if (!corner)
                    rx = ry = far ? MathF.Max(MathF.Max(dl, dr), MathF.Max(dt, db))
                                  : MathF.Min(MathF.Min(dl, dr), MathF.Min(dt, db));
                else
                {
                    var best = far ? 0f : float.MaxValue;
                    foreach (var (ddx, ddy) in Corners(dl, dr, dt, db))
                    {
                        var d = MathF.Sqrt(ddx * ddx + ddy * ddy);
                        best = far ? MathF.Max(best, d) : MathF.Min(best, d);
                    }
                    rx = ry = best;
                }
            }
            else
            {
                // The side ellipse, which a corner extent then scales up or down about the centre.
                rx = far ? MathF.Max(dl, dr) : MathF.Min(dl, dr);
                ry = far ? MathF.Max(dt, db) : MathF.Min(dt, db);
                if (corner && rx > 0.01f && ry > 0.01f)
                {
                    var best = far ? 0f : float.MaxValue;
                    foreach (var (ddx, ddy) in Corners(dl, dr, dt, db))
                    {
                        var k = MathF.Sqrt(ddx * ddx / (rx * rx) + ddy * ddy / (ry * ry));
                        best = far ? MathF.Max(best, k) : MathF.Min(best, k);
                    }
                    rx *= best; ry *= best;
                }
            }
        }
        return (cx, cy, MathF.Max(1f, rx), MathF.Max(1f, ry));
    }

    // The four corners as (|dx|, |dy|) from the centre.
    private static (float X, float Y)[] Corners(float dl, float dr, float dt, float db) =>
        [(dl, dt), (dr, dt), (dl, db), (dr, db)];

    /// <summary>
    /// The stops as fractions of the gradient line, the way CSS fixes them up: a px position is
    /// divided by the line's length (<paramref name="lineLength"/>, which under
    /// <c>background-size</c> is the TILE's — #273), the first and last default to 0 and 1, a run
    /// of unpositioned stops is spread evenly between its positioned neighbours, and a stop that
    /// would sit before the one above it is pulled up to it (a hard edge, not a reversal).
    /// </summary>
    private static (SKColor[] Colors, float[]? Positions) ResolveStops(IReadOnlyList<GradientStop> stops, float lineLength)
    {
        var n = stops.Count;
        var colors = new SKColor[n];
        var pos = new float[n];
        var any = false;
        for (var i = 0; i < n; i++)
        {
            colors[i] = stops[i].Color;
            var s = stops[i];
            if (!float.IsNaN(s.Position)) { pos[i] = s.Position; any = true; }
            else if (!float.IsNaN(s.PositionPx)) { pos[i] = lineLength > 0 ? s.PositionPx / lineLength : 0f; any = true; }
            else pos[i] = float.NaN;
        }
        if (!any) return CarryHueIntoTransparentStops(colors, null);

        if (float.IsNaN(pos[0])) pos[0] = 0f;
        if (float.IsNaN(pos[n - 1])) pos[n - 1] = 1f;
        for (var i = 1; i < n - 1; i++)
        {
            if (!float.IsNaN(pos[i])) continue;
            var j = i;
            while (float.IsNaN(pos[j])) j++;        // the next positioned stop; the last always is
            var from = pos[i - 1]; var to = pos[j];
            var run = j - i + 1;
            for (var k = i; k < j; k++) pos[k] = from + (to - from) * (k - i + 1) / run;
            i = j;
        }
        var floor = 0f;
        for (var i = 0; i < n; i++)
        {
            pos[i] = Math.Clamp(pos[i], 0f, 1f);
            if (pos[i] < floor) pos[i] = floor; else floor = pos[i];
        }
        return CarryHueIntoTransparentStops(colors, pos);
    }

    /// <summary>
    /// Give every fully transparent stop the hue of the stop beside it (#283).
    ///
    /// <para>CSS interpolates gradient stops in PREMULTIPLIED alpha, which is what makes the
    /// <c>transparent</c> keyword usable: it means "this colour at zero alpha", and a fade out
    /// keeps its hue all the way. Skia interpolates straight RGBA here, and <c>transparent</c> is
    /// <c>rgba(0, 0, 0, 0)</c> — so a warm glow fading out was dragged towards BLACK on its way,
    /// coming out darker and desaturated. 124 gradients across 45 of 165 corpus compositions fade
    /// to transparent; it is how every glow, vignette, scrim and soft edge is built, and it reads
    /// as "a bit flat" rather than as a defect, which is why it lasted.</para>
    ///
    /// <para>At zero alpha a stop contributes no colour of its own under premultiplied
    /// interpolation, so taking its neighbour's hue is not an approximation of that behaviour — it
    /// is exactly equal to it, and it needs nothing from the interpolator. <b>The remaining
    /// difference is a stop with PARTIAL alpha whose hue differs from its neighbour's</b>, which
    /// straight interpolation still shades slightly differently. SkiaSharp 3.116 exposed no
    /// premultiplied-interpolation flag to fix that with — there was no gradient-flags overload at
    /// all. The engine is on SkiaSharp 4 now; using its gradient interpolation options for this is
    /// not done yet.</para>
    /// </summary>
    private static (SKColor[] Colors, float[]? Positions) CarryHueIntoTransparentStops(SKColor[] colors, float[]? pos)
    {
        var n = colors.Length;
        var expand = false;
        for (var i = 0; i < n && !expand; i++)
            if (colors[i].Alpha == 0 && Donor(colors, i, -1) is { } p && Donor(colors, i, +1) is { } q
                && !SameRgb(p, q)) expand = true;

        if (!expand)
        {
            // The ordinary shape: the transparent stops are at one end, or between stops of the
            // same hue. Each simply borrows the nearest colour, in place.
            for (var i = 0; i < n; i++)
            {
                if (colors[i].Alpha != 0) continue;
                var donor = Donor(colors, i, -1) ?? Donor(colors, i, +1);
                if (donor is { } c) colors[i] = c.WithAlpha(0);
            }
            return (colors, pos);
        }

        // A transparent stop BETWEEN two different colours is two stops in premultiplied terms:
        // the left segment fades out of the colour before it, the right fades into the colour
        // after. One stop can only hold one colour, so it is split into a coincident pair — which
        // is what makes `red, transparent, blue` two clean fades rather than one through purple.
        pos ??= EvenPositions(n);
        var outColors = new List<SKColor>(n + 2);
        var outPos = new List<float>(n + 2);
        for (var i = 0; i < n; i++)
        {
            if (colors[i].Alpha != 0) { outColors.Add(colors[i]); outPos.Add(pos[i]); continue; }
            var before = Donor(colors, i, -1);
            var after = Donor(colors, i, +1);
            if (before is { } b && after is { } a && !SameRgb(b, a))
            {
                outColors.Add(b.WithAlpha(0)); outPos.Add(pos[i]);
                outColors.Add(a.WithAlpha(0)); outPos.Add(pos[i]);
            }
            else
            {
                outColors.Add((before ?? after ?? colors[i]).WithAlpha(0));
                outPos.Add(pos[i]);
            }
        }
        return ([.. outColors], [.. outPos]);
    }

    /// <summary>The nearest stop in <paramref name="step"/>'s direction that has a colour of its
    /// own, or null if there is none that way.</summary>
    private static SKColor? Donor(SKColor[] colors, int from, int step)
    {
        for (var i = from + step; i >= 0 && i < colors.Length; i += step)
            if (colors[i].Alpha != 0) return colors[i];
        return null;
    }

    private static bool SameRgb(SKColor a, SKColor b) => a.Red == b.Red && a.Green == b.Green && a.Blue == b.Blue;

    private static float[] EvenPositions(int n)
    {
        var p = new float[n];
        for (var i = 0; i < n; i++) p[i] = n == 1 ? 0f : (float)i / (n - 1);
        return p;
    }

    // Append a chart line to <paramref name="path"/> (already moved to point 0): straight segments, or a
    // smooth Catmull-Rom spline (each segment's cubic control points come from the neighbouring points).
    private static void AppendChartPath(SKPath path, IReadOnlyList<float> p, bool curved)
    {
        var n = p.Count / 2;
        if (!curved)
        {
            for (var i = 1; i < n; i++) path.LineTo(p[i * 2], p[i * 2 + 1]);
            return;
        }
        for (var i = 0; i < n - 1; i++)
        {
            int i0 = Math.Max(0, i - 1), i2 = i + 1, i3 = Math.Min(n - 1, i + 2);
            float p0x = p[i0 * 2], p0y = p[i0 * 2 + 1], p1x = p[i * 2], p1y = p[i * 2 + 1];
            float p2x = p[i2 * 2], p2y = p[i2 * 2 + 1], p3x = p[i3 * 2], p3y = p[i3 * 2 + 1];
            path.CubicTo(p1x + (p2x - p0x) / 6f, p1y + (p2y - p0y) / 6f,
                         p2x - (p3x - p1x) / 6f, p2y - (p3y - p1y) / 6f, p2x, p2y);
        }
    }

    // SaveLayer bounded to (x,y,w,h) — the element's box — so the offscreen is that size, not the whole
    // canvas. A non-positive width falls back to an unbounded layer (the whole clip), for a full-viewport
    // backdrop filter.
    private static void SaveLayer(SKCanvas canvas, SKPaint paint, float x, float y, float w, float h)
    {
        if (w > 0 && h > 0) canvas.SaveLayer(new SKRect(x, y, x + w, y + h), paint);
        else canvas.SaveLayer(paint);
    }

    public void Paint(SKCanvas canvas, DisplayList list)
    {
        SurfaceMipmaps = list.SurfaceMipmaps;
        CacheTransformedShadows = list.CacheTransformedShadows;
        Paint(canvas, list.Commands);
    }

    /// <summary>Rasterise a command sequence — the full list, or a culled subset (the surface
    /// fast path replays only what intersects its damage; see <c>DamageDiff.CullTo</c>).</summary>
    public void Paint(SKCanvas canvas, IReadOnlyList<PaintCommand> commands) =>
        Paint(canvas, commands, 0, commands.Count);

    // The commands in [from, to). A range rather than the whole list because a shader group is
    // rasterised by recursing into the span between its push and its pop.
    private void Paint(SKCanvas canvas, IReadOnlyList<PaintCommand> commands, int from, int to)
    {
        using var fill = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Fill };
        using var stroke = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Fill };
        using var textPaint = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Fill };

        for (var index = from; index < to; index++)
        {
            var cmd = commands[index];
            switch (cmd)
            {
                case ShaderRect sr:
                {
                    using var shader = sr.Call.Shader.ToShader(sr.Call, null, sr.X, sr.Y);
                    if (shader is null) break;
                    fill.Shader = shader;
                    DrawRect(canvas, fill, sr.X, sr.Y, sr.W, sr.H, sr.Radius);
                    fill.Shader = null;
                    break;
                }

                case PushShader ps:
                {
                    // filter: shader(). Skia has no reachable "run this SkSL over a layer" in the
                    // pinned SkiaSharp (the runtime-shader image filter is not bound), so the group
                    // is recorded as a picture and handed to the shader as a child it can sample
                    // anywhere. A picture rather than an offscreen surface: it is rasterised at the
                    // resolution the frame is actually drawn at, on whichever backend that is, and
                    // nothing has to be read back from a GPU.
                    var close = MatchingPop(commands, index, to);
                    var box = new SKRect(ps.X, ps.Y, ps.X + ps.W, ps.Y + ps.H);
                    using var rec = new SKPictureRecorder();
                    Paint(rec.BeginRecording(box), commands, index + 1, close);
                    using var pic = rec.EndRecording();
                    // A picture shader puts its tile's corner at the origin, which is exactly the
                    // shader's own coordinate space: iChannel0.eval(p) is the pixel at p.
                    using var content = SKShader.CreatePicture(pic, SKShaderTileMode.Decal, SKShaderTileMode.Decal,
                        SKMatrix.Identity, box);
                    using var shader = ps.Call.Shader.ToShader(ps.Call, content, ps.X, ps.Y);
                    if (shader is not null)
                    {
                        fill.Shader = shader;
                        canvas.DrawRect(box, fill);
                        fill.Shader = null;
                    }
                    else canvas.DrawPicture(pic); // could not bind: show the element, unshaded
                    index = close;                // the loop steps over the PopShader
                    break;
                }

                case PopShader:
                    break; // consumed by its PushShader; a stray one has nothing to close

                case FillRect r:
                    fill.Color = r.Color;
                    DrawRect(canvas, fill, r.X, r.Y, r.W, r.H, r.Radius);
                    break;

                case GradientRect { Tile: null } g:
                {
                    using var shader = BuildGradient(g);
                    fill.Shader = shader;
                    DrawRect(canvas, fill, g.X, g.Y, g.W, g.H, g.Radius);
                    fill.Shader = null; // reset for the next FillRect
                    break;
                }

                case GradientRect { Tile: { } tile } g:
                {
                    // The tile is recorded once at its own size and laid across the box as a picture
                    // shader: Repeat on an axis that tiles, Decal (transparent past the edge) on one
                    // that does not. One fill whatever the tile count — a 4px dot grid over a full
                    // frame is not a hundred thousand draws.
                    using var rec = new SKPictureRecorder();
                    var c = rec.BeginRecording(SKRect.Create(0, 0, tile.W, tile.H));
                    using (var p = new SKPaint { IsAntialias = true })
                    using (var sh = BuildGradient(g.Gradient, 0, 0, tile.W, tile.H))
                    {
                        p.Shader = sh;
                        c.DrawRect(SKRect.Create(0, 0, tile.W, tile.H), p);
                    }
                    using var pic = rec.EndRecording();
                    DrawTiled(canvas, fill, pic, g.X, g.Y, g.W, g.H, g.Radius, tile);
                    break;
                }

                case TiledImage ti:
                {
                    using var rec = new SKPictureRecorder();
                    var c = rec.BeginRecording(SKRect.Create(0, 0, ti.Tile.W, ti.Tile.H));
                    c.DrawImage(ti.Image, SKRect.Create(0, 0, ti.Tile.W, ti.Tile.H), _imageSampling);
                    using var pic = rec.EndRecording();
                    DrawTiled(canvas, fill, pic, ti.X, ti.Y, ti.W, ti.H, ti.Radius, ti.Tile);
                    break;
                }

                case ShadowRect sh:
                {
                    // CSS blur-radius ≈ 2σ; a mask-filter blur softens the shadow edge.
                    var sigma = sh.Blur * 0.5f;
                    // Disposed here, like the paint: the paint holds its own reference for as long as
                    // it needs one. Left to the finalizer this was a native object per shadow per
                    // frame, and a finalizer running inside SkiaSharp's handle table is what kills a
                    // NativeAOT page in a browser (see ShaderRegistry).
                    using var blur = sigma > 0.01f ? SKMaskFilter.CreateBlur(SKBlurStyle.Normal, sigma) : null;
                    using var shPaint = new SKPaint { Color = sh.Color, IsAntialias = true, MaskFilter = blur };
                    if (!sh.Inset)
                    {
                        // Outset: the box grown by spread, offset, drawn behind the element's background.
                        var rr = new SKRect(sh.X + sh.Dx - sh.Spread, sh.Y + sh.Dy - sh.Spread,
                                            sh.X + sh.W + sh.Dx + sh.Spread, sh.Y + sh.H + sh.Dy + sh.Spread);
                        if (!DrawCachedShadow(canvas, rr, sh.Radius.Deflate(-sh.Spread), sigma, sh.Color))
                            DrawRect(canvas, shPaint, rr.Left, rr.Top, rr.Width, rr.Height, sh.Radius.Deflate(-sh.Spread));
                    }
                    else
                    {
                        // Inset: clip to the box, then fill (outer ∖ inner) with even-odd so the blurred
                        // inner edge falls inside the box (inner = the box offset by Dx/Dy, inset by spread).
                        canvas.Save();
                        ClipRounded(canvas, new SKRect(sh.X, sh.Y, sh.X + sh.W, sh.Y + sh.H), sh.Radius);
                        var pad = sh.Blur * 2f + MathF.Abs(sh.Spread) + MathF.Max(MathF.Abs(sh.Dx), MathF.Abs(sh.Dy)) + 24f;
                        using var path = new SKPath { FillType = SKPathFillType.EvenOdd };
                        path.AddRect(new SKRect(sh.X - pad, sh.Y - pad, sh.X + sh.W + pad, sh.Y + sh.H + pad));
                        var inner = new SKRect(sh.X + sh.Dx + sh.Spread, sh.Y + sh.Dy + sh.Spread,
                                              sh.X + sh.W + sh.Dx - sh.Spread, sh.Y + sh.H + sh.Dy - sh.Spread);
                        using var innerRR = sh.Radius.Deflate(sh.Spread).ToRoundRect(inner);
                        path.AddRoundRect(innerRR);
                        canvas.DrawPath(path, shPaint);
                        canvas.Restore();
                    }
                    break;
                }

                case BorderRect b:
                    stroke.Color = b.Color;
                    DrawBorder(canvas, stroke, b);
                    break;

                case TextRun t:
                    DrawText(canvas, textPaint, t);
                    break;

                case PushClip c:
                    canvas.Save();
                    ClipRounded(canvas, new SKRect(c.X, c.Y, c.X + c.W, c.Y + c.H), c.Radius);
                    break;

                case PushClipShape c:
                {
                    canvas.Save();
                    using var path = c.Shape.ToPath(c.X, c.Y, c.W, c.H);
                    canvas.ClipPath(path, SKClipOperation.Intersect, antialias: true);
                    break;
                }

                case PopClip:
                    canvas.Restore();
                    break;

                case PushTransform t:
                {
                    canvas.Save();
                    var m = t.Matrix;
                    canvas.Concat(in m);
                    break;
                }

                case PopTransform:
                    canvas.Restore();
                    break;

                case PushOpacity o:
                    // SaveLayer with an alpha-only paint composites the whole subtree as a group.
                    using (var layer = new SKPaint { Color = new SKColor(0, 0, 0, (byte)(o.Alpha * 255f)) })
                        SaveLayer(canvas, layer, o.X, o.Y, o.W, o.H);
                    break;

                case PopOpacity:
                    canvas.Restore();
                    break;

                case PushFilter f:
                    // SaveLayer with an image filter applies the CSS filter chain to the whole subtree
                    // when the layer is composited on the matching PopFilter/Restore. Bounding the layer
                    // to the element's box (not the whole canvas) is what keeps filters cheap.
                    using (var imf = BuildFilter(f.Ops))
                    using (var layer = new SKPaint { ImageFilter = imf })
                        SaveLayer(canvas, layer, f.X, f.Y, f.W, f.H);
                    break;

                case PopFilter:
                    canvas.Restore();
                    break;

                case Polyline pl when pl.Points.Count >= 4:
                {
                    using var path = new SKPath();
                    path.MoveTo(pl.Points[0], pl.Points[1]);
                    AppendChartPath(path, pl.Points, pl.Curved);

                    if (pl.Fill.Alpha > 0) // area under the line, closed down to the baseline
                    {
                        using var area = new SKPath();
                        area.MoveTo(pl.Points[0], pl.BaseY);
                        area.LineTo(pl.Points[0], pl.Points[1]);
                        AppendChartPath(area, pl.Points, pl.Curved);
                        area.LineTo(pl.Points[^2], pl.BaseY);
                        area.Close();
                        fill.Color = pl.Fill;
                        canvas.DrawPath(area, fill);
                    }
                    if (pl.Width > 0)
                    {
                        stroke.Style = SKPaintStyle.Stroke;
                        stroke.StrokeWidth = pl.Width;
                        stroke.StrokeJoin = SKStrokeJoin.Round;
                        stroke.StrokeCap = SKStrokeCap.Round;
                        stroke.Color = pl.Stroke;
                        canvas.DrawPath(path, stroke);
                        stroke.Style = SKPaintStyle.Fill; // reset for the next border/grip
                    }
                    break;
                }

                case ResizeGrip g:
                {
                    stroke.Style = SKPaintStyle.Stroke;
                    stroke.StrokeWidth = 1.5f;
                    stroke.StrokeCap = SKStrokeCap.Round;
                    stroke.Color = g.Color;
                    float gx2 = g.X + g.Size, gy2 = g.Y + g.Size; // three ticks parallel to the corner diagonal
                    foreach (var f in stackalloc[] { 0.30f, 0.62f, 0.94f })
                        canvas.DrawLine(gx2 - g.Size * f, gy2, gx2, gy2 - g.Size * f, stroke);
                    stroke.Style = SKPaintStyle.Fill;
                    stroke.StrokeCap = SKStrokeCap.Butt;
                    break;
                }

                case DrawImage di:
                {
                    canvas.Save();
                    var box = new SKRect(di.X, di.Y, di.X + di.W, di.Y + di.H);
                    if (!di.Radius.IsZero) ClipRounded(canvas, box, di.Radius);
                    else canvas.ClipRect(box);
                    canvas.DrawImage(di.Image, FitRect(di), _imageSampling);
                    canvas.Restore();
                    break;
                }

                case DrawSurface ds:
                {
                    // Resolve NOW: the producer may have swapped frames since the list was built
                    // (that's the point — the list needn't rebuild per frame). A torn-down source
                    // (null frame) simply paints nothing; the element's background shows.
                    if (ds.Source.CurrentFrame is not { } liveFrame) break;
                    canvas.Save();
                    var sbox = new SKRect(ds.X, ds.Y, ds.X + ds.W, ds.Y + ds.H);
                    if (!ds.Radius.IsZero) ClipRounded(canvas, sbox, ds.Radius);
                    else canvas.ClipRect(sbox);
                    canvas.DrawImage(liveFrame, FitRect(new DrawImage(ds.X, ds.Y, ds.W, ds.H, liveFrame, ds.Fit, ds.Radius)),
                        SurfaceMipmaps ? _imageSampling : _surfaceSamplingPlain);
                    canvas.Restore();
                    break;
                }

                case ClearHole ch:
                {
                    // BlendMode.Src REPLACES what's below with transparent pixels — an underlaid
                    // host element (the web video) shows through; later commands paint on top.
                    using var punch = new SKPaint { Color = SKColors.Transparent, BlendMode = SKBlendMode.Src, IsAntialias = true };
                    var hole = new SKRect(ch.X, ch.Y, ch.X + ch.W, ch.Y + ch.H);
                    if (!ch.Radius.IsZero) { using var hrr = ch.Radius.ToRoundRect(hole); canvas.DrawRoundRect(hrr, punch); }
                    else canvas.DrawRect(hole, punch);
                    break;
                }

                case FillPath p:
                    using (var path = SKPath.ParseSvgPathData(p.PathData))
                    {
                        if (path is null || p.ViewBox <= 0) break;
                        fill.Color = p.Color;
                        canvas.Save();
                        canvas.Translate(p.X, p.Y);
                        canvas.Scale(p.Width / p.ViewBox, p.Height / p.ViewBox);
                        canvas.DrawPath(path, fill);
                        canvas.Restore();
                    }
                    break;

                case VectorPath v:
                    DrawVectorPath(canvas, v);
                    break;
            }
        }
    }

    /// <summary>
    /// One shape of a vector drawing, mapped from its viewBox into the box on screen.
    ///
    /// <para>The viewBox is fitted with <b>one uniform scale</b> and centred, which is SVG's default
    /// <c>preserveAspectRatio</c> (<c>xMidYMid meet</c>) — scaling the axes independently is what
    /// makes a squashed logo, and it is the thing most naive SVG drawing gets wrong.</para>
    ///
    /// <para>Stroke width is scaled with the drawing rather than kept in screen pixels, because it is
    /// authored in viewBox units: a 2-unit stroke on a 24-unit icon has to stay a twelfth of it at
    /// any size.</para>
    /// </summary>
    private static void DrawVectorPath(SKCanvas canvas, VectorPath v)
    {
        if (v.ViewBox.Width <= 0 || v.ViewBox.Height <= 0 || v.Width <= 0 || v.Height <= 0) return;
        if (v.Shape.Hidden) return;
        using var path = SKPath.ParseSvgPathData(v.Shape.PathData);
        if (path is null) return;
        path.FillType = v.Shape.EvenOdd ? SKPathFillType.EvenOdd : SKPathFillType.Winding;

        var scale = MathF.Min(v.Width / v.ViewBox.Width, v.Height / v.ViewBox.Height);
        var dx = (v.Width - v.ViewBox.Width * scale) / 2f;
        var dy = (v.Height - v.ViewBox.Height * scale) / 2f;

        canvas.Save();
        canvas.Translate(v.X + dx, v.Y + dy);
        canvas.Scale(scale);
        canvas.Translate(-v.ViewBox.Left, -v.ViewBox.Top);
        if (!v.Shape.Transform.IsIdentity) canvas.Concat(v.Shape.Transform);

        var o = Math.Clamp(v.Shape.Opacity, 0f, 1f);
        if (v.Shape.Fill.Alpha > 0)
        {
            using var fillPaint = new SKPaint
            {
                IsAntialias = true,
                Style = SKPaintStyle.Fill,
                Color = v.Shape.Fill.WithAlpha((byte)(v.Shape.Fill.Alpha * o)),
            };
            canvas.DrawPath(path, fillPaint);
        }

        if (v.Shape.Stroke.Alpha > 0 && v.Shape.StrokeWidth > 0)
        {
            using var strokePaint = new SKPaint
            {
                IsAntialias = true,
                Style = SKPaintStyle.Stroke,
                StrokeWidth = v.Shape.StrokeWidth,
                Color = v.Shape.Stroke.WithAlpha((byte)(v.Shape.Stroke.Alpha * o)),
                StrokeCap = v.Shape.Cap,
                StrokeJoin = v.Shape.Join,
            };
            // A progress ring is a dashed circle whose offset animates, so the dash pattern is worth
            // carrying even in a first slice.
            if (v.Shape.DashArray is { Length: > 0 } dashes)
                strokePaint.PathEffect = SKPathEffect.CreateDash(dashes, v.Shape.DashOffset);
            canvas.DrawPath(path, strokePaint);
            strokePaint.PathEffect?.Dispose();
        }

        canvas.Restore();
    }

    private static void DrawRect(SKCanvas canvas, SKPaint paint, float x, float y, float w, float h, CornerRadii radius)
    {
        var rect = new SKRect(x, y, x + w, y + h);
        if (radius.IsZero) { canvas.DrawRect(rect, paint); return; }
        // One radius for every corner is the common case and Skia has a cheaper call for it; four
        // different ones (a card rounded only at the top, an ellipse from a percentage) need the
        // eight-number shape, which also scales the radii down for us when they would overlap.
        if (radius.Uniform is { } r) canvas.DrawRoundRect(rect, r, r, paint);
        else { using var rr = radius.ToRoundRect(rect); canvas.DrawRoundRect(rr, paint); }
    }

    /// <summary>Lay a recorded tile across the (rounded) box: the picture becomes a shader anchored at
    /// the tile's origin, repeating on the axes that tile and fading to nothing (Decal) on the ones
    /// that do not, so a <c>no-repeat</c> axis shows the tile once and the box's own colour beside it.</summary>
    private static void DrawTiled(SKCanvas canvas, SKPaint fill, SKPicture pic,
                                  float x, float y, float w, float h, CornerRadii radius, BackgroundTile tile)
    {
        var mx = tile.RepeatX ? SKShaderTileMode.Repeat : SKShaderTileMode.Decal;
        var my = tile.RepeatY ? SKShaderTileMode.Repeat : SKShaderTileMode.Decal;
        using var shader = SKShader.CreatePicture(pic, mx, my, SKMatrix.CreateTranslation(tile.X, tile.Y),
            SKRect.Create(0, 0, tile.W, tile.H));
        fill.Shader = shader;
        DrawRect(canvas, fill, x, y, w, h, radius);
        fill.Shader = null;
    }

    // The PopShader that closes the PushShader at index open, or the end of the range if the
    // list runs out first.
    private static int MatchingPop(IReadOnlyList<PaintCommand> commands, int open, int to)
    {
        var depth = 0;
        for (var i = open; i < to; i++)
        {
            if (commands[i] is PushShader) depth++;
            else if (commands[i] is PopShader && --depth == 0) return i;
        }
        return to;
    }

    /// <summary>Clip to a (possibly per-corner) rounded box.</summary>
    private static void ClipRounded(SKCanvas canvas, SKRect rect, CornerRadii radius)
    {
        // Square corners are the common clip by far — every plain `overflow: hidden` and every
        // scroller — and they are a rectangle. Sending them through a rounded-rect object was a
        // native allocation per clip per frame, never disposed, to describe four right angles.
        if (radius.IsZero) { canvas.ClipRect(rect, SKClipOperation.Intersect, antialias: true); return; }
        if (radius.Uniform is { } r) { using var uniform = new SKRoundRect(rect, r); canvas.ClipRoundRect(uniform, antialias: true); }
        else { using var rr = radius.ToRoundRect(rect); canvas.ClipRoundRect(rr, antialias: true); }
    }

    // Build one SKImageFilter from a CSS filter chain: colour-matrix ops (brightness…invert) fold into
    // a single colour filter; blur and drop-shadow are image filters composed in declaration order.
    private static SKImageFilter? BuildFilter(IReadOnlyList<FilterOp> ops)
    {
        SKImageFilter? img = null;
        SKColorFilter? color = null;
        foreach (var op in ops)
        {
            switch (op.Kind)
            {
                // Each step wraps the one before it, and the wrapper holds its own reference to
                // what it wraps — so the link just superseded is released here rather than left for
                // the finalizer, which is where every intermediate of every chain used to go.
                case FilterKind.Blur:
                    if (op.A > 0) Replace(ref img, SKImageFilter.CreateBlur(op.A, op.A, img)); // CSS radius ≈ Gaussian σ
                    break;
                case FilterKind.DropShadow:
                    Replace(ref img, SKImageFilter.CreateDropShadow(op.A, op.B, MathF.Max(0, op.C), MathF.Max(0, op.C), op.Color, img));
                    break;
                default:
                    var m = ColorMatrix(op);
                    if (m is not null)
                    {
                        var cf = SKColorFilter.CreateColorMatrix(m);
                        if (color is null) color = cf;
                        else
                        {
                            var composed = SKColorFilter.CreateCompose(cf, color);
                            cf.Dispose();
                            color.Dispose();
                            color = composed;
                        }
                    }
                    break;
            }
        }
        if (color is not null)
        {
            Replace(ref img, SKImageFilter.CreateColorFilter(color, img)); // apply colour after blur/shadow
            color.Dispose();
        }
        return img;

        static void Replace(ref SKImageFilter? current, SKImageFilter next)
        {
            current?.Dispose();
            current = next;
        }
    }

    // A 4×5 row-major colour matrix for one colour-adjust filter (offset column in 0..255).
    private static float[]? ColorMatrix(FilterOp op)
    {
        float a = op.A;
        switch (op.Kind)
        {
            case FilterKind.Brightness:
                return [a, 0, 0, 0, 0,  0, a, 0, 0, 0,  0, 0, a, 0, 0,  0, 0, 0, 1, 0];
            case FilterKind.Contrast:
            {
                // Offset column is normalised [0,1] (Skia scales RGBA to [0,1] before the matrix).
                float t = 0.5f - 0.5f * a;
                return [a, 0, 0, 0, t,  0, a, 0, 0, t,  0, 0, a, 0, t,  0, 0, 0, 1, 0];
            }
            case FilterKind.Invert:
            {
                float s = 1f - 2f * a, o = a; // offset in [0,1]
                return [s, 0, 0, 0, o,  0, s, 0, 0, o,  0, 0, s, 0, o,  0, 0, 0, 1, 0];
            }
            case FilterKind.Opacity:
                return [1, 0, 0, 0, 0,  0, 1, 0, 0, 0,  0, 0, 1, 0, 0,  0, 0, 0, a, 0];
            case FilterKind.Grayscale:
            {
                // Lerp identity → luminance by amount a.
                float g = Math.Clamp(a, 0f, 1f);
                float rr = 0.2126f, gg = 0.7152f, bb = 0.0722f;
                return
                [
                    1 - g + g * rr, g * gg, g * bb, 0, 0,
                    g * rr, 1 - g + g * gg, g * bb, 0, 0,
                    g * rr, g * gg, 1 - g + g * bb, 0, 0,
                    0, 0, 0, 1, 0,
                ];
            }
            case FilterKind.Sepia:
            {
                float s = Math.Clamp(a, 0f, 1f);
                return
                [
                    1 - s + s * 0.393f, s * 0.769f, s * 0.189f, 0, 0,
                    s * 0.349f, 1 - s + s * 0.686f, s * 0.168f, 0, 0,
                    s * 0.272f, s * 0.534f, 1 - s + s * 0.131f, 0, 0,
                    0, 0, 0, 1, 0,
                ];
            }
            case FilterKind.Saturate:
            {
                // Standard saturation matrix (a=1 → identity, 0 → greyscale, >1 → oversaturated).
                float rw = 0.3086f, gw = 0.6094f, bw = 0.0820f, inv = 1f - a;
                return
                [
                    inv * rw + a, inv * gw, inv * bw, 0, 0,
                    inv * rw, inv * gw + a, inv * bw, 0, 0,
                    inv * rw, inv * gw, inv * bw + a, 0, 0,
                    0, 0, 0, 1, 0,
                ];
            }
            default: return null;
        }
    }

    private static void DrawBorder(SKCanvas canvas, SKPaint paint, BorderRect b)
    {
        // The stroked path draws one rounded rectangle in one colour, so it needs the four widths
        // AND the four colours to agree. A box with a single coloured edge takes the per-edge path.
        var uniform = b.Top > 0 && Approximately(b.Top, b.Right) && Approximately(b.Top, b.Bottom)
                      && Approximately(b.Top, b.Left) && b.UniformColor;
        if (uniform)
        {
            // Stroke centred on the border-box edge, inset by half width.
            paint.Style = SKPaintStyle.Stroke;
            paint.StrokeWidth = b.Top;
            var inset = b.Top / 2f;
            var rect = new SKRect(b.X + inset, b.Y + inset, b.X + b.W - inset, b.Y + b.H - inset);
            var r = b.Radius.Deflate(inset);

            // dashed/dotted → a dash path effect on the stroke (dotted = round-capped zero-length dashes).
            SKPathEffect? dash = null;
            if (b.Style == BorderLineStyle.Dashed) { paint.StrokeCap = SKStrokeCap.Butt; dash = SKPathEffect.CreateDash([b.Top * 2.5f, b.Top * 2.5f], 0f); }
            else if (b.Style == BorderLineStyle.Dotted) { paint.StrokeCap = SKStrokeCap.Round; dash = SKPathEffect.CreateDash([0.1f, b.Top * 2f], 0f); }
            paint.PathEffect = dash;

            DrawRect(canvas, paint, rect.Left, rect.Top, rect.Width, rect.Height, r);

            paint.PathEffect = null; dash?.Dispose();
            paint.StrokeCap = SKStrokeCap.Butt;
            paint.Style = SKPaintStyle.Fill;
            return;
        }

        // Non-uniform: draw each present edge as a filled rectangle, in its OWN colour.
        if (b.Top > 0) { paint.Color = b.ColorOf(0); canvas.DrawRect(new SKRect(b.X, b.Y, b.X + b.W, b.Y + b.Top), paint); }
        if (b.Bottom > 0) { paint.Color = b.ColorOf(2); canvas.DrawRect(new SKRect(b.X, b.Y + b.H - b.Bottom, b.X + b.W, b.Y + b.H), paint); }
        if (b.Left > 0) { paint.Color = b.ColorOf(3); canvas.DrawRect(new SKRect(b.X, b.Y, b.X + b.Left, b.Y + b.H), paint); }
        if (b.Right > 0) { paint.Color = b.ColorOf(1); canvas.DrawRect(new SKRect(b.X + b.W - b.Right, b.Y, b.X + b.W, b.Y + b.H), paint); }
    }

    // ---- shaped text, kept ------------------------------------------------------------------
    // A line of text used to be shaped from scratch every time it was drawn: its bidi runs found,
    // its fallback faces chosen, HarfBuzz run over it, the glyphs copied out and a text blob built —
    // and the blob thrown away after one draw. For every line on screen, on every frame. Shaping a
    // line depends on its text and its font and on nothing else, so the result is kept, keyed by
    // exactly those, and a frame that draws the same words again draws the same blobs.
    //
    // (Keeping the blob also keeps Skia's own caches warm: they are keyed by a blob's identity,
    // and a new blob every frame never hit them.)
    //
    // Two generations rather than an LRU: when the young one fills, the old one is released and
    // the young one takes its place. Anything still being drawn is promoted back on its next
    // draw, so what survives is what is on screen, and text that keeps changing (a clock, a log)
    // cannot grow it without bound. Dropped whole when a font is registered — every shape taken
    // before is then a shape in what may be the wrong face.
    private readonly record struct ShapedKey(string Family, int Weight, float Size, FontSlant Slant, string Text);

    private sealed class ShapedLine
    {
        public SKFontMetrics Metrics;
        public (SKTextBlob Blob, float Dx)[] Runs = [];
    }

    private const int ShapedGeneration = 1024;
    private Dictionary<ShapedKey, ShapedLine> _shaped = new(), _shapedOld = new();
    private int _shapedFonts = -1;

    private void DropShaped()
    {
        foreach (var line in _shaped.Values) Release(line);
        foreach (var line in _shapedOld.Values) Release(line);
        _shaped.Clear();
        _shapedOld.Clear();
    }

    private static void Release(ShapedLine line)
    {
        foreach (var (blob, _) in line.Runs) blob.Dispose();
    }

    /// <summary>The line, shaped — from the cache or into it. Null when it could not be shaped
    /// (the shaper threw), which the caller answers by drawing it the unshaped way.</summary>
    private ShapedLine? Shaped(TextRun t)
    {
        if (_shapedFonts != _fonts.Generation) { DropShaped(); _shapedFonts = _fonts.Generation; }
        var key = new ShapedKey(t.Family, t.Weight, t.Size, t.Slant, t.Text);
        if (_shaped.TryGetValue(key, out var line)) return line;
        if (!_shapedOld.Remove(key, out line))
        {
            line = Shape(t);
            if (line is null) return null;
        }
        if (_shaped.Count >= ShapedGeneration)
        {
            foreach (var old in _shapedOld.Values) Release(old);
            _shapedOld.Clear();
            (_shaped, _shapedOld) = (_shapedOld, _shaped);
        }
        _shaped[key] = line;
        return line;
    }

    // What DrawText/DrawRun below do for an untracked line, with the drawing taken out: the same
    // bidi runs, the same fallback split, the same shaper — positioned from x = 0, so the blobs
    // can be drawn wherever the line turns out to be.
    private ShapedLine? Shape(TextRun t)
    {
        var primary = _fonts.GetFont(t.Family, t.Weight, t.Size, t.Slant);
        var blobs = new List<(SKTextBlob, float)>(1);
        var bidi = Bidi.Reorder(t.Text);
        var single = bidi.Count == 1 && !bidi[0].Rtl;
        var cursor = 0f;
        foreach (var run in bidi)
        {
            var x = cursor;
            var parts = _fonts.SplitRuns(run.Text, t.Family, t.Weight, t.Slant);
            for (var i = 0; i < parts.Count; i++)
            {
                var (segment, tf) = parts[i];
                var font = _fonts.GetFont(tf, primary.Size, t.Weight);
                SKShaper.Result shaped;
                try { shaped = _fonts.GetShaper(tf).Shape(segment, font); }
                catch
                {
                    foreach (var (made, _) in blobs) made.Dispose();
                    return null;
                }
                var count = shaped.Codepoints.Length;
                if (count > 0)
                {
                    var glyphs = new ushort[count];
                    for (var g = 0; g < count; g++) glyphs[g] = (ushort)shaped.Codepoints[g];
                    using var builder = new SKTextBlobBuilder();
                    builder.AddPositionedRun(glyphs, font, shaped.Points);
                    if (builder.Build() is { } blob) blobs.Add((blob, x));
                }
                if (i < parts.Count - 1) x += shaped.Width;
            }
            if (!single) cursor += _fonts.MeasureText(t.Family, t.Weight, t.Size, run.Text, t.Slant, 0f);
        }
        return new ShapedLine { Metrics = primary.Metrics, Runs = blobs.ToArray() };
    }

    private void DrawText(SKCanvas canvas, SKPaint paint, TextRun t)
    {
        // Letter-spacing and tabular digits re-position glyphs against the line's own x, so they
        // keep the path below. Everything else — which is nearly everything — draws from the cache.
        if (t.LetterSpacing == 0f && !t.TabularNums && Shaped(t) is { } line)
        {
            paint.Color = t.Color;
            var offset = t.Align switch
            {
                TextAlign.Center => (t.ContainerWidth - t.LineWidth) / 2f,
                TextAlign.Right => t.ContainerWidth - t.LineWidth,
                _ => 0f,
            };
            var capHeight = line.Metrics.CapHeight > 0 ? line.Metrics.CapHeight : t.Size * 0.7f;
            var left = t.X + MathF.Max(0, offset);
            var lineBaseline = t.Y + t.LineHeight / 2f + capHeight / 2f;
            foreach (var (blob, dx) in line.Runs) canvas.DrawText(blob, left + dx, lineBaseline, paint);
            if (t.Decorations != TextDecorations.None)
                DrawDecorations(canvas, paint, t, line.Metrics, left, lineBaseline);
            return;
        }

        var font = _fonts.GetFont(t.Family, t.Weight, t.Size, t.Slant);
        paint.Color = t.Color;

        var alignOffset = t.Align switch
        {
            TextAlign.Center => (t.ContainerWidth - t.LineWidth) / 2f,
            TextAlign.Right => t.ContainerWidth - t.LineWidth,
            _ => 0f,
        };

        // Baseline: centre the *cap height* within the line box (reads as centred, since
        // descender space isn't counted). Falls back to ~0.7em when the font omits cap height.
        var metrics = font.Metrics;
        var cap = metrics.CapHeight > 0 ? metrics.CapHeight : t.Size * 0.7f;
        var x = t.X + MathF.Max(0, alignOffset);
        var baseline = t.Y + t.LineHeight / 2f + cap / 2f;

        // Reorder into visual runs (bidi), then shape each run in its own direction.
        var runs = Bidi.Reorder(t.Text);
        if (runs.Count == 1 && !runs[0].Rtl)
        {
            DrawRun(canvas, paint, font, t.Family, t.Weight, t.Slant, t.Text, x, baseline, t.LetterSpacing,
                    t.TabularNums);
        }
        else
        {
            var cursor = x;
            foreach (var run in runs)
            {
                DrawRun(canvas, paint, font, t.Family, t.Weight, t.Slant, run.Text, cursor, baseline,
                    t.LetterSpacing, t.TabularNums);
                cursor += _fonts.MeasureText(t.Family, t.Weight, t.Size, run.Text, t.Slant, t.LetterSpacing);
            }
        }

        if (t.Decorations != TextDecorations.None) DrawDecorations(canvas, paint, t, metrics, x, baseline);
    }

    // Underline / line-through / overline across the run, in the text colour. Uses the face's own
    // metrics where it publishes them (position + thickness vary a lot between faces) and falls back
    // to conventional fractions of the em otherwise.
    private static void DrawDecorations(SKCanvas canvas, SKPaint paint, TextRun t,
        SKFontMetrics metrics, float x, float baseline)
    {
        var thickness = metrics.UnderlineThickness is > 0 ? metrics.UnderlineThickness!.Value : MathF.Max(1f, t.Size / 14f);
        var x2 = x + t.LineWidth;
        var wasStroke = paint.Style;
        paint.Style = SKPaintStyle.Fill;

        void Line(float y) => canvas.DrawRect(SKRect.Create(x, y - thickness / 2f, x2 - x, thickness), paint);

        if (t.Decorations.HasFlag(TextDecorations.Underline))
            Line(baseline + (metrics.UnderlinePosition is > 0 ? metrics.UnderlinePosition!.Value : t.Size * 0.12f));
        if (t.Decorations.HasFlag(TextDecorations.LineThrough))
        {
            // Strike through the middle of the x-height, not the baseline.
            var xh = metrics.XHeight > 0 ? metrics.XHeight : t.Size * 0.5f;
            Line(baseline - xh / 2f);
        }
        if (t.Decorations.HasFlag(TextDecorations.Overline))
            Line(baseline - (metrics.CapHeight > 0 ? metrics.CapHeight : t.Size * 0.7f) - thickness);
        paint.Style = wasStroke;
    }

    private void DrawRun(SKCanvas canvas, SKPaint paint, SKFont primaryFont, string family, int weight,
                         FontSlant slant, string text, float x, float baseline, float letterSpacing = 0f,
                         bool tabularNums = false)
    {
        // Split into fallback-face runs so glyphs the primary lacks (emoji/CJK/symbols) draw in a
        // face that has them instead of tofu. Each sub-run is HarfBuzz-shaped in its own typeface.
        // (The overwhelmingly common case is one run in the primary face — then we shape once, no
        // extra measuring.)
        var runs = _fonts.SplitRuns(text, family, weight, slant);
        for (var i = 0; i < runs.Count; i++)
        {
            var (segment, tf) = runs[i];
            var font = _fonts.GetFont(tf, primaryFont.Size, weight);
            var shaper = _fonts.GetShaper(tf);
            // The untracked path is left exactly as it was — every document that sets no
            // letter-spacing takes the same single DrawShapedText call it always has, and none of
            // the positioning below can affect it.
            if (letterSpacing == 0f && !tabularNums)
            {
                try { canvas.DrawShapedText(shaper, segment, x, baseline, font, paint); }
                catch { canvas.DrawText(segment, x, baseline, font, paint); }
            }
            else if (!DrawTracked(canvas, paint, shaper, font, segment, x, baseline, letterSpacing, tabularNums))
            {
                canvas.DrawText(segment, x, baseline, font, paint);   // shaping unavailable
            }

            if (i < runs.Count - 1) // advance to the next run only when one follows
            {
                try
                {
                    var shaped = shaper.Shape(segment, font);
                    x += shaped.Width;
                    // The padding the digits took has to move the next run along too, or a fallback
                    // face after a number would be drawn back over it.
                    if (tabularNums) { _fonts.TabularShifts(shaped, segment, shaper, font, out var extra); x += extra; }
                }
                catch { x += font.MeasureText(segment); }
                x += letterSpacing * FontService.ClusterCount(segment);
            }
        }
    }

    /// <summary>
    /// One shaped run, redrawn with tracking between clusters. Returns false when the run could not
    /// be shaped, so the caller can fall back.
    ///
    /// <para>Shaped once and then re-positioned, rather than drawn a letter at a time: drawing each
    /// cluster separately would lose the kerning and ligatures HarfBuzz just worked out. The spacing
    /// is applied per CLUSTER, so a ligature moves as one and a combining mark stays on its
    /// letter — which is why the shaper's own cluster map is what drives it.</para>
    /// </summary>
    private bool DrawTracked(SKCanvas canvas, SKPaint paint, SKShaper shaper, SKFont font,
                             string segment, float x, float baseline, float letterSpacing,
                             bool tabularNums = false)
    {
        SKShaper.Result shaped;
        try { shaped = shaper.Shape(segment, font); }
        catch { return false; }
        if (shaped.Codepoints.Length == 0) return true;   // nothing to draw, but not a failure

        // The same per-glyph shifts the MEASUREMENT used, from the same method. Tracking and tabular
        // digits compose here rather than fighting: one is a constant extra per cluster, the other a
        // variable one per digit, and both are just an x-offset on an already-shaped run.
        var tabular = tabularNums ? _fonts.TabularShifts(shaped, segment, shaper, font, out _) : null;

        var glyphs = new ushort[shaped.Codepoints.Length];
        var positions = new SKPoint[shaped.Codepoints.Length];
        var lastCluster = uint.MaxValue;
        var ordinal = -1;
        for (var g = 0; g < glyphs.Length; g++)
        {
            if (shaped.Clusters[g] != lastCluster) { ordinal++; lastCluster = shaped.Clusters[g]; }
            glyphs[g] = (ushort)shaped.Codepoints[g];
            positions[g] = new SKPoint(x + shaped.Points[g].X + letterSpacing * ordinal
                                         + (tabular is null ? 0f : tabular[g]),
                                       baseline + shaped.Points[g].Y);
        }

        using var builder = new SKTextBlobBuilder();
        builder.AddPositionedRun(glyphs, font, positions);
        using var blob = builder.Build();
        if (blob is not null) canvas.DrawText(blob, 0, 0, paint);
        return true;
    }

    private static bool Approximately(float a, float b) => MathF.Abs(a - b) < 0.01f;
}
