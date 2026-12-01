using SkiaSharp;

namespace CupriFace.Paint;

/// <summary>
/// Damage-clipped rendering for a host whose own canvas does NOT keep its pixels — a GL window's
/// back buffer, which is undefined after every swap.
///
/// <para>Such a host had one way to draw: clear, and rasterise the whole document again, for a
/// caret, a hover, one turn of a spinner. On a phone that is every glyph, shadow and gradient on
/// screen at three times the density, per frame. <see cref="CupriDocument.RenderIncremental"/>
/// already knows how to repaint only what changed, but it needs somewhere that remembers the
/// rest.</para>
///
/// <para>This is that somewhere: a surface the size of the window, kept between frames — a GPU
/// render target when the host has a context, so nothing is uploaded — into which the document
/// repaints its damage, and which is then copied to the host's canvas as a single image. A frame
/// that changed nothing rasterises nothing and is only the copy.</para>
///
/// <para>What it costs is one window-sized surface. One instance serves one document on one
/// target; the document's damage tracking has a single memory of what was last presented, so two
/// retained consumers of the same document would each invalidate the other's.</para>
/// </summary>
public sealed class RetainedFrame : IDisposable
{
    private SKSurface? _surface;
    private GRContext? _gpu;
    private int _width, _height;
    private float _scale;
    private CupriDocument? _document;
    private readonly SKPaint _copy = new() { BlendMode = SKBlendMode.Src };

    /// <summary>What <see cref="Draw"/> repainted, in device pixels — empty for a frame identical
    /// to the last, the whole surface for the first frame at a size.</summary>
    public SKRectI LastDamage { get; private set; }

    /// <summary>Whether the surface is a GPU render target (as opposed to pixels in memory).</summary>
    public bool OnGpu => _surface is not null && _gpu is not null;

    /// <summary>
    /// Bring the kept surface up to date with <paramref name="document"/> and copy it to
    /// <paramref name="target"/>, replacing whatever is there.
    /// </summary>
    /// <param name="target">The host's canvas, with no transform applied: the copy is 1:1 in device
    /// pixels.</param>
    /// <param name="gpu">The context <paramref name="target"/> draws with, or null for a raster
    /// canvas.</param>
    /// <param name="deviceWidth">The target's size in device pixels.</param>
    /// <param name="deviceHeight">The target's size in device pixels.</param>
    /// <param name="logicalWidth">The size the document is laid out at.</param>
    /// <param name="logicalHeight">The size the document is laid out at.</param>
    /// <param name="scale">Device pixels per logical pixel.</param>
    /// <param name="background">What is behind the document; transparent for an overlay.</param>
    /// <returns>False when no surface could be made, in which case NOTHING was drawn and the
    /// caller should render the document directly, as it would have without this.</returns>
    public bool Draw(CupriDocument document, SKCanvas target, GRContext? gpu, int deviceWidth, int deviceHeight,
                     float logicalWidth, float logicalHeight, float scale, SKColor background)
    {
        if (deviceWidth <= 0 || deviceHeight <= 0) return false;
        if (scale <= 0 || !float.IsFinite(scale)) scale = 1f;

        var fresh = _surface is null || !ReferenceEquals(_gpu, gpu) || !ReferenceEquals(_document, document)
                    || _width != deviceWidth || _height != deviceHeight;
        if (fresh)
        {
            _surface?.Dispose();
            var info = new SKImageInfo(deviceWidth, deviceHeight, SKColorType.Rgba8888, SKAlphaType.Premul);
            _surface = gpu is not null ? SKSurface.Create(gpu, budgeted: true, info) : SKSurface.Create(info);
            _gpu = gpu; _document = document; _width = deviceWidth; _height = deviceHeight;
            if (_surface is null) return false;
        }
        if (fresh || scale != _scale)
        {
            // Nothing on the surface is the last frame any more: a new surface holds whatever the
            // driver left in it, and at a new scale the same commands land on different pixels.
            // The clear covers what the document will not — it repaints its own area, which is
            // narrower than the window while something is docked beside it.
            _scale = scale;
            _surface!.Canvas.Clear(background);
            document.InvalidateRetainedFrame();
        }

        var canvas = _surface!.Canvas;
        canvas.Save();
        if (scale != 1f) canvas.Scale(scale);
        var damage = document.RenderIncremental(canvas, logicalWidth, logicalHeight, background);
        canvas.Restore();
        LastDamage = damage is { } logical
            ? CupriDocument.ScaleDamageToDevice(logical, scale, deviceWidth, deviceHeight)
            : SKRectI.Empty;

        // Src, not SrcOver: the surface IS the frame, transparency included — a hole punched for a
        // video underneath has to arrive as a hole.
        target.DrawSurface(_surface, 0, 0, _copy);
        return true;
    }

    /// <summary>The surface no longer holds the last frame (the context that owned it is gone).
    /// The next <see cref="Draw"/> starts again.</summary>
    public void Invalidate()
    {
        _surface?.Dispose();
        _surface = null;
        _document?.InvalidateRetainedFrame();
    }

    public void Dispose()
    {
        _surface?.Dispose();
        _surface = null;
        _copy.Dispose();
    }
}
