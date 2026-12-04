using CupriFace.Style;
using SkiaSharp;

namespace CupriFace.Paint;

/// <summary>
/// An immutable list of absolute-positioned paint commands — the commit-snapshot
/// boundary from DESIGN.md §7.2. The UI thread *builds* a DisplayList from the laid-out
/// render tree; a render thread *rasterises* it, never touching live tree state. For M0
/// the two run on one thread, but the seam is the immutable snapshot below.
/// </summary>
public sealed class DisplayList
{
    private readonly List<PaintCommand> _commands = new();
    public IReadOnlyList<PaintCommand> Commands => _commands;
    internal void Add(PaintCommand cmd) => _commands.Add(cmd);
    internal void Insert(int index, PaintCommand cmd) => _commands.Insert(index, cmd);
    public int Count => _commands.Count;

    /// <summary>The document's <c>SurfaceMipmaps</c> when this list was built — how its
    /// <see cref="DrawSurface"/> commands are to be sampled. Carried here because a list may be
    /// rasterised by something other than the document that built it (a render thread).</summary>
    public bool SurfaceMipmaps { get; internal set; } = true;

    /// <summary>The document's <c>CacheTransformedShadows</c> when this list was built.</summary>
    public bool CacheTransformedShadows { get; internal set; } = true;
}

public abstract record PaintCommand;

public sealed record FillRect(float X, float Y, float W, float H, CornerRadii Radius, SKColor Color) : PaintCommand;

/// <summary>A CSS <c>box-shadow</c> layer for the (rounded) box (X,Y,W,H,Radius): an outset drop shadow
/// behind the box, or an <paramref name="Inset"/> inner shadow clipped inside it. Offset by (Dx,Dy),
/// softened by <paramref name="Blur"/>, grown/shrunk by <paramref name="Spread"/>.</summary>
public sealed record ShadowRect(float X, float Y, float W, float H, CornerRadii Radius,
    float Dx, float Dy, float Blur, float Spread, SKColor Color, bool Inset) : PaintCommand;

/// <summary>One tile of a background's image layer, in absolute coordinates, and whether it repeats
/// along each axis (#267). The gradient or image is drawn into the tile and the tile is laid across
/// the box; a non-repeating axis leaves the rest of the box untouched.</summary>
public readonly record struct BackgroundTile(float X, float Y, float W, float H, bool RepeatX, bool RepeatY);

/// <summary>Fill the (rounded) box (X,Y,W,H,Radius) with a CSS gradient (linear/radial). With a
/// <paramref name="Tile"/>, the gradient spans the tile rather than the box and is repeated or
/// drawn once per the tile; without one it spans the box, which is CSS's initial value.</summary>
public sealed record GradientRect(float X, float Y, float W, float H, CornerRadii Radius, Gradient Gradient,
    BackgroundTile? Tile = null) : PaintCommand;

/// <summary>A raster <c>background-image</c>: the image scaled into the tile and laid across the
/// (rounded) box per the tile's repeat flags (#267).</summary>
public sealed record TiledImage(float X, float Y, float W, float H, CornerRadii Radius, SKImage Image,
    BackgroundTile Tile) : PaintCommand;

/// <param name="Color">The TOP edge's colour, and the whole box's when the four agree — which is
/// the ordinary case and the one the stroked fast path in the rasteriser needs.</param>
/// <param name="RightColor">Null when every edge shares <paramref name="Color"/>. A one-sided
/// border is four widths and four colours: the edge that draws has one, and the three that do not
/// are absent rather than transparent.</param>
public sealed record BorderRect(
    float X, float Y, float W, float H, CornerRadii Radius,
    float Top, float Right, float Bottom, float Left, SKColor Color,
    BorderLineStyle Style = BorderLineStyle.Solid,
    SKColor? RightColor = null, SKColor? BottomColor = null, SKColor? LeftColor = null) : PaintCommand
{
    /// <summary>Every edge the same colour — so the rasteriser can stroke one rounded rectangle
    /// instead of filling four sides.</summary>
    public bool UniformColor => RightColor is null && BottomColor is null && LeftColor is null;

    public SKColor ColorOf(int side) => side switch
    {
        0 => Color,
        1 => RightColor ?? Color,
        2 => BottomColor ?? Color,
        _ => LeftColor ?? Color,
    };
}

public sealed record TextRun(
    float X, float Y, float ContainerWidth, float LineWidth, float LineHeight,
    string Text, string Family, int Weight, float Size, SKColor Color, TextAlign Align,
    FontSlant Slant = FontSlant.Normal, TextDecorations Decorations = TextDecorations.None,
    float LetterSpacing = 0f, bool TabularNums = false) : PaintCommand;

public sealed record PushClip(float X, float Y, float W, float H, CornerRadii Radius) : PaintCommand;

/// <summary>Clip to a <c>clip-path</c> basic shape in the border box (X,Y,W,H) (#268). Popped by
/// <see cref="PopClip"/>, like the rounded-box clip.</summary>
public sealed record PushClipShape(float X, float Y, float W, float H, ClipShape Shape) : PaintCommand;

public sealed record PopClip : PaintCommand;

/// <summary>Concatenate a transform for the wrapped subtree: the element's CSS transform, already
/// composed about its origin in absolute coordinates and projected to the plane — the perspective
/// terms are what make a tilted face (#269) one matrix like a rotated one. Built by
/// <see cref="Style.Transform3D"/>, which hit-testing shares.</summary>
public sealed record PushTransform(SKMatrix Matrix) : PaintCommand;

public sealed record PopTransform : PaintCommand;

/// <summary>Composite the wrapped subtree as a group at <paramref name="Alpha"/> (0..1). Bounds
/// (X,Y,W,H) size the offscreen layer — the element's box; W ≤ 0 means "use the whole clip".</summary>
public sealed record PushOpacity(float Alpha, float X, float Y, float W, float H) : PaintCommand;

public sealed record PopOpacity : PaintCommand;

/// <summary>Composite the wrapped subtree through a CSS <c>filter</c> chain (blur / colour-matrix /
/// drop-shadow). The rasteriser builds the Skia filter from these ops at paint time. Bounds (X,Y,W,H)
/// size the offscreen layer — the element's box grown by the filter's spread; W ≤ 0 means "whole clip"
/// (a full-viewport backdrop). Bounding this is critical: an unbounded SaveLayer allocates a
/// whole-canvas offscreen per filter, which is very slow on the CPU rasteriser.</summary>
public sealed record PushFilter(IReadOnlyList<FilterOp> Ops, float X, float Y, float W, float H) : PaintCommand;

public sealed record PopFilter : PaintCommand;

/// <summary>Fill the (rounded) box with a registered SkSL shader — <c>background-image:
/// shader(name)</c>. The shader's coordinates start at the box's top-left corner.</summary>
public sealed record ShaderRect(float X, float Y, float W, float H, CornerRadii Radius, ShaderCall Call) : PaintCommand;

/// <summary>
/// <c>filter: shader(name)</c>: everything up to the matching <see cref="PopShader"/> is recorded
/// rather than drawn, and handed to the shader as <c>iChannel0</c>; the shader's output is what
/// lands in the box (X,Y,W,H).
///
/// <para>Unlike a <see cref="PushFilter"/> layer, the commands inside are not independent of each
/// other's position: a shader may read its input anywhere, so a pixel of the result can depend on
/// content far from it. Damage tracking therefore treats the group as one thing — a change inside
/// it repaints the whole box, and a culled replay keeps all of it or none.</para>
/// </summary>
public sealed record PushShader(float X, float Y, float W, float H, ShaderCall Call) : PaintCommand;

public sealed record PopShader : PaintCommand;

/// <summary>Fill an SVG path (authored in a <paramref name="ViewBox"/>-square) scaled into the box.</summary>
public sealed record FillPath(
    float X, float Y, float Width, float Height, float ViewBox, string PathData, SKColor Color) : PaintCommand;

/// <summary>
/// One shape of a vector drawing, mapped from its viewBox into the box on screen.
///
/// <para>The general form of <see cref="FillPath"/>, which fills a square viewBox in one colour and
/// is all <c>&lt;cupri-icon&gt;</c> ever needed. This carries what an SVG shape actually has: a real
/// viewBox rectangle, a fill AND a stroke, a dash pattern (a progress ring is a dashed circle whose
/// offset animates), a fill rule, and the shape's own transform.</para>
/// </summary>
public sealed record VectorPath(
    float X, float Y, float Width, float Height,
    SKRect ViewBox, VectorShape Shape) : PaintCommand;

/// <summary>A chart line: an optional filled area (down to <paramref name="BaseY"/>) under a stroked
/// polyline. <paramref name="Points"/> is absolute [x0,y0,x1,y1,…]. Width 0 skips the stroke; a
/// transparent <paramref name="Fill"/> skips the area. <paramref name="Curved"/> smooths the path
/// (Catmull-Rom spline) instead of straight segments. Used by the line/sparkline/rolling charts.</summary>
public sealed record Polyline(
    IReadOnlyList<float> Points, float Width, SKColor Stroke, SKColor Fill, float BaseY, bool Curved = false) : PaintCommand;

/// <summary>How an image is fitted into its box (CSS <c>object-fit</c>).</summary>
public enum ObjectFit { Contain, Cover, Fill, None }

/// <summary>A resize grip (corner grab handle) in a control's bottom-right corner (CSS <c>resize</c>).</summary>
public sealed record ResizeGrip(float X, float Y, float Size, SKColor Color) : PaintCommand;

/// <summary>Draw a decoded raster image into the box, fitted per <paramref name="Fit"/>, clipped to
/// the (optionally rounded) box.</summary>
public sealed record DrawImage(
    float X, float Y, float W, float H, SKImage Image, ObjectFit Fit, CornerRadii Radius,
    int SourceW = 0, int SourceH = 0) : PaintCommand
{
    // SourceW/H: the size of the image this one was decoded from, when it is a smaller decode of it
    // (ImageStore.DecodeAtDisplaySize) — what object-fit is worked out from, so the fit does not
    // shift by the rounding of a halved size. 0 = the image's own size.
}

/// <summary>Punch a transparent hole (alpha 0, overriding everything painted below) — for a
/// host-composited surface (the web host's underlaid <c>&lt;video&gt;</c> shows through it, while
/// engine content painted AFTER this still composites on top). The host must present with
/// per-pixel alpha for the hole to matter.</summary>
public sealed record ClearHole(float X, float Y, float W, float H, CornerRadii Radius) : PaintCommand;

/// <summary>Draw a LIVE surface's current frame (video, future 3D viewports), resolved from the
/// source AT RASTER TIME — not captured at build time like <see cref="DrawImage"/>. That's the
/// surface fast path's foundation: a new video frame changes NOTHING in the display list (the
/// source reference and geometry are identical), so the engine can re-raster the retained list
/// clipped to this box instead of re-deriving the whole page. The record compares by source
/// REFERENCE (players persist across rebuilds), keeping the damage diff exact.</summary>
public sealed record DrawSurface(
    float X, float Y, float W, float H, ISurfaceSource Source, ObjectFit Fit, CornerRadii Radius) : PaintCommand;
