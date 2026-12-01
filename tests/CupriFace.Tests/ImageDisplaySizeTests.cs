using CupriFace.Components;
using CupriFace.Diagnostics;
using CupriFace.Paint;
using SkiaSharp;
using Xunit;
using Xunit.Abstractions;

namespace CupriFace.Tests;

/// <summary>
/// <see cref="CupriDocument.DecodeImagesAtDisplaySize"/>: an image shown smaller than it is, is
/// drawn from a decode near the size it fills — never from fewer pixels than it covers, and
/// looking the same as the full decode drawn into the same box.
/// </summary>
public class ImageDisplaySizeTests(ITestOutputHelper output)
{
    private const int W = 400, H = 300;

    /// <summary>A smooth picture, so resampling it two ways agrees closely — a test about which
    /// pixels are kept, not about the resampler.</summary>
    private static string Picture(int w, int h, SKEncodedImageFormat format)
    {
        using var bmp = new SKBitmap(w, h);
        using (var canvas = new SKCanvas(bmp))
        using (var paint = new SKPaint())
        {
            paint.Shader = SKShader.CreateLinearGradient(new SKPoint(0, 0), new SKPoint(w, h),
                [new SKColor(0x20, 0x60, 0xC0), new SKColor(0xF0, 0xA0, 0x30)], SKShaderTileMode.Clamp);
            canvas.DrawRect(0, 0, w, h, paint);
        }
        using var data = bmp.Encode(format, 92);
        var mime = format == SKEncodedImageFormat.Png ? "image/png" : "image/jpeg";
        return $"data:{mime};base64,{Convert.ToBase64String(data.ToArray())}";
    }

    private static CupriDocument Load(string src, string fit, bool atDisplaySize, float deviceScale = 1f)
    {
        var html = $"""<body><cupri-image src="{src}" fit="{fit}" style="width:100px;height:75px"></cupri-image></body>""";
        var doc = CupriDocument.Load(html, "body{margin:10px;background:#fff}").UseComponents(ComponentRegistry.Default());
        doc.DecodeImagesAtDisplaySize = atDisplaySize;
        doc.Surfaces.DeviceScale = deviceScale;
        doc.Refresh();
        using (doc.RenderToImage(W, H, SKColors.White)) { }
        return doc;
    }

    private static DrawImage Drawn(CupriDocument doc) =>
        doc.BuildFrame(W, H).Commands.OfType<DrawImage>().Single();

    [Theory]
    [InlineData(SKEncodedImageFormat.Jpeg)]   // decodes straight to the smaller size
    [InlineData(SKEncodedImageFormat.Png)]    // decodes in full once, then scales down
    public void A_large_image_in_a_small_box_is_drawn_from_a_decode_that_just_covers_it(SKEncodedImageFormat format)
    {
        using var doc = Load(Picture(2000, 1500, format), "contain", atDisplaySize: true);
        var di = Drawn(doc);

        output.WriteLine($"{format}: drawn from {di.Image.Width}x{di.Image.Height} (source {di.SourceW}x{di.SourceH})");
        Assert.Equal((2000, 1500), (di.SourceW, di.SourceH));
        Assert.True(di.Image.Width >= 100 && di.Image.Height >= 75, "never fewer pixels than it fills");
        Assert.True(di.Image.Width <= 200 && di.Image.Height <= 150, "at most a halving above what it fills");
    }

    [Fact]
    public void Off_draws_the_full_decode_as_before()
    {
        using var doc = Load(Picture(2000, 1500, SKEncodedImageFormat.Jpeg), "contain", atDisplaySize: false);
        var di = Drawn(doc);
        Assert.Equal((2000, 1500), (di.Image.Width, di.Image.Height));
    }

    [Fact]
    public void A_dense_screen_gets_a_decode_with_the_pixels_it_has()
    {
        using var doc = Load(Picture(2000, 1500, SKEncodedImageFormat.Jpeg), "contain", atDisplaySize: true, deviceScale: 3f);
        var di = Drawn(doc);
        Assert.True(di.Image.Width >= 300 && di.Image.Height >= 225, $"{di.Image.Width}x{di.Image.Height} is softer than a 3x screen");
    }

    [Fact]
    public void Object_fit_none_draws_the_image_at_its_own_size()
    {
        using var doc = Load(Picture(800, 600, SKEncodedImageFormat.Jpeg), "none", atDisplaySize: true);
        Assert.Equal(800, Drawn(doc).Image.Width);
    }

    /// <summary>Cover crops: the image is drawn larger than its box in one direction, and the
    /// decode has to cover all of what is drawn, not just the box.</summary>
    [Fact]
    public void A_cover_fitted_image_is_decoded_for_the_size_it_is_drawn_not_the_box()
    {
        using var doc = Load(Picture(2400, 600, SKEncodedImageFormat.Jpeg), "cover", atDisplaySize: true);
        var di = Drawn(doc);
        // 75px tall in a 100x75 box: drawn 300 wide, of which 100 show.
        Assert.True(di.Image.Height >= 75 && di.Image.Width >= 300, $"{di.Image.Width}x{di.Image.Height}");
    }

    [Theory]
    [InlineData("contain")]
    [InlineData("cover")]
    [InlineData("fill")]
    public void It_looks_the_same_as_the_full_decode(string fit)
    {
        var src = Picture(2000, 1500, SKEncodedImageFormat.Png);
        using var full = Load(src, fit, atDisplaySize: false);
        using var small = Load(src, fit, atDisplaySize: true);
        using var a = full.RenderToImage(W, H, SKColors.White);
        using var b = small.RenderToImage(W, H, SKColors.White);
        var diff = ImageDiff.Compare(a, b);
        output.WriteLine($"{fit}: {diff}");
        Assert.False(diff.SizeChanged);
        Assert.True(diff.ChangedFraction < 0.002, $"{fit}: {diff}");
    }

    [Fact]
    public void An_image_shown_at_its_own_size_is_not_decoded_again()
    {
        var html = $"""<body><cupri-image src="{Picture(200, 150, SKEncodedImageFormat.Jpeg)}" style="width:200px;height:150px"></cupri-image></body>""";
        using var doc = CupriDocument.Load(html, "body{margin:0}").UseComponents(ComponentRegistry.Default());
        doc.DecodeImagesAtDisplaySize = true;
        doc.Refresh();
        using (doc.RenderToImage(W, H, SKColors.White)) { }
        Assert.True(Drawn(doc).Image.IsLazyGenerated, "the original, not a copy of it");
    }

    [Fact]
    public void The_budget_counts_the_small_decode_not_the_full_one()
    {
        using var doc = Load(Picture(2000, 1500, SKEncodedImageFormat.Jpeg), "contain", atDisplaySize: true);
        doc.ImageMemoryBudget = 1;                    // over budget with anything at all…
        for (var i = 0; i < 6; i++) using (doc.RenderToImage(W, H, SKColors.White)) { }
        Assert.True(Drawn(doc).Image.Width < 2000);   // …and the image on screen is still the small one
    }
}
