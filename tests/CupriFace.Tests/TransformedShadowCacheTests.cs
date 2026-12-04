using SkiaSharp;
using Xunit;
using Xunit.Abstractions;

namespace CupriFace.Tests;

/// <summary>
/// #334: forty rotating tiles with blurred shadows pegged a phone's core while the engine's own time
/// was 2 ms. A GPU blurs a rounded rectangle analytically only while it stays axis-aligned; rotated,
/// Skia blurs a mask on the CPU for every shadow on every frame. <c>CacheTransformedShadows</c>
/// blurs such a shadow once and draws the image. These pin what it may and may not change.
/// </summary>
public class TransformedShadowCacheTests(ITestOutputHelper output)
{
    private const string Css = """
        body { margin: 0; background: #ffffff; }
        .tile { position: absolute; left: 60px; top: 50px; width: 120px; height: 80px; border-radius: 14px;
                background: #3a6ea5; box-shadow: 0 8px 18px rgba(0,0,0,0.45); }
        """;

    private static (byte[] Pixels, int Cached) Render(string transform, bool cache)
    {
        using var doc = CupriDocument.Load("<body><div class='tile'></div></body>",
                                           Css + $" .tile {{ transform: {transform}; }}");
        doc.CacheTransformedShadows = cache;
        doc.Refresh();
        using (doc.RenderToImage(260, 200)) { }
        using var img = doc.RenderToImage(260, 200, SKColors.White);
        using var bmp = SKBitmap.FromImage(img);
        return (bmp.Bytes, doc.CachedShadowCount);
    }

    private static int Differing(byte[] a, byte[] b, int tolerance)
    {
        var n = 0;
        for (var i = 0; i < a.Length; i += 4)
            if (Math.Abs(a[i] - b[i]) > tolerance || Math.Abs(a[i + 1] - b[i + 1]) > tolerance
                || Math.Abs(a[i + 2] - b[i + 2]) > tolerance) n++;
        return n;
    }

    [Fact]
    public void It_is_on_by_default_and_can_be_turned_off()
    {
        using var doc = CupriDocument.Load("<body></body>", "");
        Assert.True(doc.CacheTransformedShadows);
        Assert.Equal(0, Render("rotate(12deg)", cache: false).Cached);
    }

    [Fact]
    public void A_rotated_shadow_is_cached_and_looks_the_same()
    {
        var live = Render("rotate(12deg)", cache: false);
        var cached = Render("rotate(12deg)", cache: true);
        Assert.Equal(1, cached.Cached);

        // Bilinear sampling of a soft edge against an exact blur: a few levels here and there, never
        // a visible difference. 24 of 255 is well under what an eye resolves on a shadow.
        var off = Differing(live.Pixels, cached.Pixels, tolerance: 24);
        output.WriteLine($"pixels off by more than 24: {off} of {live.Pixels.Length / 4}");
        Assert.True(off < live.Pixels.Length / 4 / 200, $"{off} pixels differ visibly");
    }

    [Fact]
    public void An_axis_aligned_shadow_never_takes_the_cached_path()
    {
        // Already drawn analytically on a GPU; routing it through an image would only cost memory.
        var live = Render("translateX(10px)", cache: false);
        var withSwitch = Render("translateX(10px)", cache: true);
        Assert.Equal(0, withSwitch.Cached);
        Assert.Equal(0, Differing(live.Pixels, withSwitch.Pixels, tolerance: 0));
    }

    [Fact]
    public void One_image_serves_every_angle()
    {
        // The point for a wobbling scene: the shadow is blurred in its own space, so turning the
        // tile does not make a new image.
        var model = new Angle { Deg = 5 };
        using var doc = CupriDocument.Load("<body><div class='tile' style='transform: rotate({{Deg}}deg)'></div></body>", Css);
        doc.CacheTransformedShadows = true;
        doc.Bind(model);
        doc.Refresh();
        using (doc.RenderToImage(260, 200)) { }
        foreach (var deg in new[] { 17, -23, 41 })
        {
            model.Deg = deg;
            doc.Refresh();
            using (doc.RenderToImage(260, 200)) { }
        }
        Assert.Equal(1, doc.CachedShadowCount);
    }

    private sealed class Angle { public int Deg { get; set; } }
}
