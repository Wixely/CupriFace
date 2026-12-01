using SkiaSharp;
using Xunit;

namespace CupriFace.Tests;

/// <summary>
/// <c>CupriDocument.ImageMemoryBudget</c>: by default every image the document has shown stays
/// decoded; with a budget, the ones longest off screen are let go. What matters is that letting go
/// is invisible — an image that comes back is simply there again — and that nothing on screen is
/// ever a candidate.
/// </summary>
public class ImageBudgetTests
{
    private sealed class Model { public string Src { get; set; } = ""; }

    private static string Solid(SKColor colour)
    {
        using var surface = SKSurface.Create(new SKImageInfo(100, 100));
        surface.Canvas.Clear(colour);
        using var image = surface.Snapshot();
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        return "data:image/png;base64," + Convert.ToBase64String(data.ToArray());
    }

    private const string Html = "<body><cupri-image src='{{Src}}' style='width:100px;height:100px'></cupri-image></body>";

    private static SKColor Shown(TestDoc t)
    {
        t.Doc.Refresh();
        using var bitmap = t.Render();
        return bitmap.GetPixel(50, 50);
    }

    [Fact]
    public void An_image_released_for_the_budget_comes_back_when_it_is_shown_again()
    {
        SKColor red = new(200, 30, 30), green = new(30, 160, 30), blue = new(30, 30, 200);
        string a = Solid(red), b = Solid(green), c = Solid(blue);
        var model = new Model { Src = a };
        using var t = new TestDoc(Html, "body{margin:0}", model, width: 200, height: 120, components: true);
        t.Doc.ImageMemoryBudget = 50_000;     // one 100x100 image is 40,000 bytes: room for one

        Assert.Equal(red, Shown(t));
        model.Src = b;
        Assert.Equal(green, Shown(t));
        model.Src = c;
        Assert.Equal(blue, Shown(t));
        // Long enough for the released ones to be disposed, not merely dropped — which is when a
        // stale reference to one would show.
        for (var i = 0; i < 8; i++) Assert.Equal(blue, Shown(t));

        model.Src = a;
        Assert.Equal(red, Shown(t));
        model.Src = b;
        Assert.Equal(green, Shown(t));
    }

    [Fact]
    public void What_is_on_screen_is_kept_however_small_the_budget()
    {
        var red = new SKColor(200, 30, 30);
        var model = new Model { Src = Solid(red) };
        using var t = new TestDoc(Html, "body{margin:0}", model, width: 200, height: 120, components: true);
        t.Doc.ImageMemoryBudget = 1;
        for (var i = 0; i < 8; i++) Assert.Equal(red, Shown(t));
    }
}
