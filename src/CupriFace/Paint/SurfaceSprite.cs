using SkiaSharp;

namespace CupriFace.Paint;

/// <summary>
/// A live surface whose paint rectangle can move without changing layout. Place its element at
/// the origin of the desired coordinate space; Bounds is an offset from that element's content box.
/// The element still controls clipping, transforms and stacking order. Update on the render thread,
/// through CupriDocument.Post when called from another thread, and notify Surfaces.NotifyFrame.
/// An empty rectangle or a null Source hides the sprite. Source owns the images.
/// </summary>
public sealed class SurfaceSprite : ISurfaceSource
{
    public ISurfaceSource? Source { get; set; }
    public SKRect Bounds { get; set; }
    public SKImage? CurrentFrame => Bounds.IsEmpty ? null : Source?.CurrentFrame;
    public (int W, int H)? NaturalSize => (1, 1);
    public bool Ticking => false;
}
