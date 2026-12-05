using CupriFace.Interaction;
using CupriFace.Paint;
using SkiaSharp;
using Xunit;

namespace CupriFace.Tests;

public sealed class SurfaceSpriteTests
{
    private sealed class Source(SKImage image) : ISurfaceSource
    {
        public SKImage? CurrentFrame => image;
        public (int W, int H)? NaturalSize => (image.Width, image.Height);
        public bool Ticking => false;
        public bool HostComposited { get; set; }
    }

    private static SKImage Image(SKColor color)
    {
        using var surface = SKSurface.Create(new SKImageInfo(8, 8));
        surface.Canvas.Clear(color);
        return surface.Snapshot();
    }

    [Fact]
    public void MoveHideAndChangeSourceWithoutRefreshOnRetainedCanvas()
    {
        using var red = Image(SKColors.Red);
        using var blue = Image(SKColors.Blue);
        using var doc = CupriDocument.Load("<body><div data-cupri-surface='sprite'></div></body>",
            "body { margin:0; background:black; } div { position:absolute; left:0; top:0; width:1px; height:1px; }");
        var sprite = new SurfaceSprite { Source = new Source(red) };
        doc.Surfaces.Register("sprite", sprite);
        using var surface = SKSurface.Create(new SKImageInfo(100, 60));
        doc.RenderIncremental(surface.Canvas, 100, 60, SKColors.Black);
        var version = doc.ContentVersion;
        sprite.Bounds = SKRect.Create(5, 5, 12, 12);
        Assert.NotNull(doc.RenderIncremental(surface.Canvas, 100, 60, SKColors.Black));
        using (var result = surface.Snapshot())
        using (var pixels = SKBitmap.FromImage(result))
            Assert.Equal(SKColors.Red, pixels.GetPixel(10, 10));

        sprite.Bounds = SKRect.Create(50, 20, 20, 20);
        doc.RenderIncremental(surface.Canvas, 100, 60, SKColors.Black);
        using (var result = surface.Snapshot())
        using (var pixels = SKBitmap.FromImage(result))
        {
            Assert.Equal(SKColors.Black, pixels.GetPixel(10, 10));
            Assert.Equal(SKColors.Red, pixels.GetPixel(55, 25));
        }
        sprite.Source = new Source(blue);
        doc.RenderIncremental(surface.Canvas, 100, 60, SKColors.Black);
        using (var result = surface.Snapshot())
        using (var pixels = SKBitmap.FromImage(result))
            Assert.Equal(SKColors.Blue, pixels.GetPixel(55, 25));
        sprite.Bounds = SKRect.Empty;
        doc.RenderIncremental(surface.Canvas, 100, 60, SKColors.Black);
        using (var result = surface.Snapshot())
        using (var pixels = SKBitmap.FromImage(result))
            Assert.Equal(SKColors.Black, pixels.GetPixel(55, 25));
        Assert.Null(doc.RenderIncremental(surface.Canvas, 100, 60, SKColors.Black));
        Assert.Equal(version, doc.ContentVersion);
    }

    [Fact]
    public void FullRenderReusesCommandsAndDrainsPostedChanges()
    {
        using var red = Image(SKColors.Red);
        using var doc = CupriDocument.Load("<body><div data-cupri-surface='sprite'></div></body>",
            "body { margin:0; background:black; } div { position:absolute; left:0; top:0; width:1px; height:1px; }");
        var sprite = new SurfaceSprite { Source = new Source(red), Bounds = SKRect.Create(5, 5, 12, 12) };
        doc.Surfaces.Register("sprite", sprite);
        using var surface = SKSurface.Create(new SKImageInfo(100, 60));
        for (var i = 0; i < 10; i++) doc.Render(surface.Canvas, 100, 60);
        var version = doc.ContentVersion;
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 100; i++)
        {
            sprite.Bounds = SKRect.Create(5 + i % 20, 5, 12, 12);
            doc.Render(surface.Canvas, 100, 60);
        }
        Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - before, 0, 100_000);
        doc.Post(() => sprite.Bounds = SKRect.Create(50, 20, 20, 20));
        doc.Render(surface.Canvas, 100, 60);
        using var result = surface.Snapshot();
        using var pixels = SKBitmap.FromImage(result);
        Assert.Equal(SKColors.Black, pixels.GetPixel(10, 10));
        Assert.Equal(SKColors.Red, pixels.GetPixel(55, 25));
        Assert.Equal(version, doc.ContentVersion);
    }

    [Fact]
    public void PaintOnlyPointerHandlerKeepsCaptureWithoutRefreshingBindings()
    {
        using var doc = CupriDocument.Load("<body><div data-paint=''></div></body>",
            "body { margin:0; } div { width:100px; height:60px; }");
        using (doc.RenderToImage(100, 60)) { }
        var phases = new List<PointerPhase>();
        doc.OnPointer("data-paint", e => { phases.Add(e.Phase); return true; }, refresh: false);
        var version = doc.ContentVersion;
        Assert.True(doc.DispatchPointer(0, PointerPhase.Down, 20, 20));
        Assert.True(doc.DispatchPointer(0, PointerPhase.Move, 150, 100));
        Assert.True(doc.DispatchPointer(0, PointerPhase.Up, 150, 100));
        Assert.Equal(new[] { PointerPhase.Down, PointerPhase.Move, PointerPhase.Up }, phases);
        Assert.Equal(version, doc.ContentVersion);
    }

    [Fact]
    public void SpriteRespectsAncestorClippingAndLaterContent()
    {
        using var red = Image(SKColors.Red);
        using var doc = CupriDocument.Load("<body><div class='clip'><div class='sprite' data-cupri-surface='sprite'></div><div class='hud'></div></div></body>",
            "body { margin:0; background:black; } .clip { position:relative; width:30px; height:30px; overflow:hidden; } " +
            ".sprite { position:absolute; left:0; top:0; width:1px; height:1px; } " +
            ".hud { position:absolute; left:22px; top:12px; width:4px; height:4px; background:white; }");
        var sprite = new SurfaceSprite { Source = new Source(red), Bounds = SKRect.Create(20, 10, 20, 20) };
        doc.Surfaces.Register("sprite", sprite);
        using var result = doc.RenderToImage(60, 60);
        using var pixels = SKBitmap.FromImage(result);
        Assert.Equal(SKColors.Red, pixels.GetPixel(21, 11));
        Assert.Equal(SKColors.White, pixels.GetPixel(23, 13));
        Assert.Equal(SKColors.Black, pixels.GetPixel(35, 15));
    }

    [Fact]
    public void FullRenderObservesRegistryReplacementAndUnderlayChanges()
    {
        using var red = Image(SKColors.Red);
        using var blue = Image(SKColors.Blue);
        using var doc = CupriDocument.Load("<body><div data-cupri-surface='image'></div></body>",
            "body { margin:0; } div { width:20px; height:20px; }");
        doc.Surfaces.Register("image", new Source(red));
        using (doc.RenderToImage(40, 40)) { }
        var source = new Source(blue) { HostComposited = true };
        doc.Surfaces.Register("image", source);
        using (var result = doc.RenderToImage(40, 40))
        using (var pixels = SKBitmap.FromImage(result))
            Assert.Equal(0, pixels.GetPixel(10, 10).Alpha);
        source.HostComposited = false;
        using (var result = doc.RenderToImage(40, 40))
        using (var pixels = SKBitmap.FromImage(result))
            Assert.Equal(SKColors.Blue, pixels.GetPixel(10, 10));
    }

    [Fact]
    public void RetainedDamageTracksBothPositionsInsideATransform()
    {
        using var red = Image(SKColors.Red);
        using var doc = CupriDocument.Load("<body><div class='parent'><div data-cupri-surface='sprite'></div></div></body>",
            "body { margin:0; background:black; } .parent { position:absolute; width:80px; height:40px; transform:translateX(20px); } " +
            "[data-cupri-surface] { position:absolute; width:1px; height:1px; }");
        var sprite = new SurfaceSprite { Source = new Source(red), Bounds = SKRect.Create(5, 5, 8, 8) };
        doc.Surfaces.Register("sprite", sprite);
        using var surface = SKSurface.Create(new SKImageInfo(120, 60));
        doc.RenderIncremental(surface.Canvas, 120, 60, SKColors.Black);
        sprite.Bounds = SKRect.Create(45, 5, 8, 8);
        doc.RenderIncremental(surface.Canvas, 120, 60, SKColors.Black);
        using var result = surface.Snapshot();
        using var pixels = SKBitmap.FromImage(result);
        Assert.Equal(SKColors.Black, pixels.GetPixel(28, 8));
        Assert.Equal(SKColors.Red, pixels.GetPixel(68, 8));
    }
}
