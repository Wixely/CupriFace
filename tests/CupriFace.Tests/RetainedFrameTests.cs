using CupriFace.Diagnostics;
using CupriFace.Paint;
using SkiaSharp;
using Xunit;

namespace CupriFace.Tests;

/// <summary>
/// <see cref="RetainedFrame"/>: damage-clipped rendering for a host whose canvas forgets its pixels.
/// The target here is cleared to a colour nothing draws before every frame, which is what a GL back
/// buffer after a swap amounts to — so anything the retained surface failed to bring forward shows.
/// A raster surface stands in for the GPU one; the logic is the same and only the allocation differs
/// (the desktop GL window is where the GPU half was watched running).
/// </summary>
public class RetainedFrameTests
{
    private const int W = 320, H = 200;
    private static readonly SKColor Garbage = new(255, 0, 255);

    private const string Html =
        "<body><div class='hv'>hover</div><p>Text that is nowhere near the box, and must survive it changing.</p></body>";
    private const string Css =
        "body{margin:0;background:#ffffff} .hv{width:90px;height:34px;margin:16px;background:#eef1f5;border-radius:8px} " +
        ".hv:hover{background:#B87333} p{margin:16px}";

    private static SKBitmap Target(int w, int h)
    {
        var bitmap = new SKBitmap(new SKImageInfo(w, h, SKColorType.Rgba8888, SKAlphaType.Premul));
        bitmap.Erase(Garbage);
        return bitmap;
    }

    private static SKBitmap Full(CupriDocument doc, int w, int h, float scale, SKColor background)
    {
        var bitmap = new SKBitmap(new SKImageInfo(w, h, SKColorType.Rgba8888, SKAlphaType.Premul));
        using var canvas = new SKCanvas(bitmap);
        canvas.Clear(background);
        canvas.Scale(scale);
        doc.Render(canvas, w / scale, h / scale);
        return bitmap;
    }

    private static SKBitmap Frame(RetainedFrame retained, CupriDocument doc, int w, int h, float scale, SKColor background)
    {
        var bitmap = Target(w, h);
        using var canvas = new SKCanvas(bitmap);
        Assert.True(retained.Draw(doc, canvas, gpu: null, w, h, w / scale, h / scale, scale, background));
        return bitmap;
    }

    private static void AssertSame(SKBitmap expected, SKBitmap actual, string what)
    {
        var diff = ImageDiff.Compare(expected, actual);   // AA at a clip edge may differ by a few levels
        Assert.True(diff.IsIdentical, $"{what}: {diff}");
    }

    [Theory]
    [InlineData(1f)]
    [InlineData(2f)]
    [InlineData(1.5f)]
    public void Every_frame_matches_a_full_render_while_only_the_damage_is_repainted(float scale)
    {
        int w = (int)(W * scale), h = (int)(H * scale);
        using var t = new TestDoc(Html, Css, width: W, height: H);
        using var retained = new RetainedFrame();

        using (var first = Frame(retained, t.Doc, w, h, scale, SKColors.White))
        using (var expected = Full(t.Doc, w, h, scale, SKColors.White))
            AssertSame(expected, first, "first frame");
        Assert.Equal(new SKRectI(0, 0, w, h), retained.LastDamage);

        // Nothing changed: nothing is repainted, and the whole frame is still delivered.
        using (var idle = Frame(retained, t.Doc, w, h, scale, SKColors.White))
        using (var expected = Full(t.Doc, w, h, scale, SKColors.White))
            AssertSame(expected, idle, "unchanged frame");
        Assert.True(retained.LastDamage.IsEmpty);

        var (x, y) = TestDoc.Center(t.FindClass("hv"));
        t.Doc.DispatchPointerMove(x, y);
        using (var hovered = Frame(retained, t.Doc, w, h, scale, SKColors.White))
        using (var expected = Full(t.Doc, w, h, scale, SKColors.White))
            AssertSame(expected, hovered, "hovered frame");
        var damage = retained.LastDamage;
        Assert.False(damage.IsEmpty);
        Assert.True(damage.Width * damage.Height < 0.25f * w * h, $"a hover should repaint the box, not the page: {damage}");
    }

    [Fact]
    public void A_resize_starts_again()
    {
        using var t = new TestDoc(Html, Css, width: W, height: H);
        using var retained = new RetainedFrame();
        using (Frame(retained, t.Doc, W, H, 1f, SKColors.White)) { }

        using var resized = Frame(retained, t.Doc, W + 80, H + 40, 1f, SKColors.White);
        using var expected = Full(t.Doc, W + 80, H + 40, 1f, SKColors.White);
        AssertSame(expected, resized, "after a resize");
        Assert.Equal(new SKRectI(0, 0, W + 80, H + 40), retained.LastDamage);
    }

    [Fact]
    public void A_transparent_frame_arrives_transparent()
    {
        // The copy replaces the target rather than blending onto it: an overlay's empty areas —
        // and the hole punched for a video underneath — must come through as alpha 0, whatever the
        // back buffer happened to hold.
        using var t = new TestDoc("<body><div class='b'></div></body>",
            "body{margin:0} .b{width:40px;height:40px;background:#3366cc}", width: W, height: H);
        using var retained = new RetainedFrame();
        using var frame = Frame(retained, t.Doc, W, H, 1f, SKColors.Transparent);
        Assert.Equal(new SKColor(0x33, 0x66, 0xcc), frame.GetPixel(20, 20));
        Assert.Equal(0, frame.GetPixel(200, 150).Alpha);
    }

    [Fact]
    public void Invalidating_repaints_everything_once()
    {
        using var t = new TestDoc(Html, Css, width: W, height: H);
        using var retained = new RetainedFrame();
        using (Frame(retained, t.Doc, W, H, 1f, SKColors.White)) { }
        retained.Invalidate();
        using var again = Frame(retained, t.Doc, W, H, 1f, SKColors.White);
        using var expected = Full(t.Doc, W, H, 1f, SKColors.White);
        AssertSame(expected, again, "after losing the surface");
        Assert.Equal(new SKRectI(0, 0, W, H), retained.LastDamage);
    }
}
