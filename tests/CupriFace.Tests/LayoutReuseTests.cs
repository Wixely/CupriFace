using CupriFace.Diagnostics;
using CupriFace.Interaction;
using CupriFace.Paint;
using SkiaSharp;
using Xunit;

namespace CupriFace.Tests;

/// <summary>
/// A frame lays the tree out only when something layout reads has changed.
///
/// <para>Two ways to get this wrong, and they fail differently. Lay out when nothing changed and
/// every frame of a spinner or a flick pays for the whole document again — invisible, except on a
/// phone's battery. Skip a layout that was needed and the page is simply wrong: a box that did not
/// grow, a popup left behind. So each case that skips is paired with the proof that what it drew
/// is what a full layout draws, and each thing layout depends on has a case showing it is still
/// noticed.</para>
/// </summary>
public class LayoutReuseTests
{
    private const int W = 360, H = 240;

    private static bool LaidOut(TestDoc t)
    {
        t.Layout();
        return t.Doc.LastFrame.LaidOut;
    }

    private static SKBitmap Shot(CupriDocument doc)
    {
        using var img = doc.RenderToImage(W, H, SKColors.White);
        return SKBitmap.FromImage(img);
    }

    // ---- frames that keep their layout ------------------------------------------------------

    [Fact]
    public void An_unchanged_frame_does_not_lay_out_again()
    {
        using var t = new TestDoc("<body><p>hello</p></body>", "", width: W, height: H);
        Assert.False(LaidOut(t), "nothing changed since the frame the constructor drew");
    }

    private const string SpinCss = """
        body { margin: 0; }
        .box { width: 60px; height: 60px; margin: 40px; background: #3366cc; animation: spin 2s linear infinite; }
        @keyframes spin { from { transform: rotate(0deg); opacity: 1; } to { transform: rotate(360deg); opacity: 0.4; } }
        .after { height: 20px; background: #cc3333; }
        """;
    private const string SpinHtml = "<body><div class='box'></div><div class='after'></div></body>";

    [Fact]
    public void A_transform_and_opacity_animation_ticks_without_laying_out_and_draws_the_same()
    {
        using var t = new TestDoc(SpinHtml, SpinCss, width: W, height: H);
        t.Doc.Animate(0.1);
        t.Layout();

        Assert.True(t.Doc.Animate(0.7));
        using var reused = Shot(t.Doc);
        Assert.False(t.Doc.LastFrame.LaidOut, "a rotation and a fade move no box");

        // The same moment on a document that has never had a layout to reuse.
        using var fresh = new TestDoc(SpinHtml, SpinCss, width: W, height: H);
        fresh.Doc.Animate(0.7);
        using var expected = Shot(fresh.Doc);
        Assert.True(ImageDiff.Compare(expected, reused, 0).IsIdentical, "reusing the layout must not change a pixel");
    }

    [Fact]
    public void A_fling_coasts_without_laying_out_and_draws_the_same()
    {
        const string html = "<body><div class='sc'><div class='a'>a</div><div class='b'>b</div><div class='c'>c</div></div></body>";
        const string css = "body{margin:0} .sc{height:120px;overflow:scroll} .a,.b,.c{height:200px} .a{background:#aa3333} .b{background:#33aa33} .c{background:#3333aa}";
        using var t = new TestDoc(html, css, width: W, height: H);
        Assert.True(t.Doc.StartFling("/0", 900f));
        t.Doc.Animate(0.0);                       // stamps the fling's clock
        t.Layout();

        Assert.True(t.Doc.Animate(0.1));
        var scrolled = t.FindClass("sc").ScrollY;
        Assert.True(scrolled > 10, $"the fling should have moved the list, was {scrolled}");
        using var reused = Shot(t.Doc);
        Assert.False(t.Doc.LastFrame.LaidOut, "an offset is applied at paint time");

        using var fresh = new TestDoc(html, css, width: W, height: H);
        fresh.FindClass("sc").ScrollY = scrolled;
        using var expected = Shot(fresh.Doc);
        Assert.True(ImageDiff.Compare(expected, reused, 0).IsIdentical, "reusing the layout must not change a pixel");
    }

    // ---- frames that must not ----------------------------------------------------------------

    [Fact]
    public void An_animated_size_lays_out_every_frame_and_on_the_frame_it_ends()
    {
        const string css = """
            body { margin: 0; }
            .bar { height: 20px; background: #3366cc; animation: grow 1s linear 1 forwards; }
            @keyframes grow { from { width: 20px; } to { width: 220px; } }
            """;
        using var t = new TestDoc("<body><div class='bar'></div></body>", css, width: W, height: H);
        t.Doc.Animate(0.25); Assert.True(LaidOut(t));
        Assert.Equal(70f, t.FindClass("bar").Width, 1.0);
        t.Doc.Animate(0.75); Assert.True(LaidOut(t));
        Assert.Equal(170f, t.FindClass("bar").Width, 1.0);
        t.Doc.Animate(1.5); Assert.True(LaidOut(t));
        Assert.Equal(220f, t.FindClass("bar").Width, 1.0);

        // …and then it is over, and holding still costs nothing.
        t.Doc.Animate(1.6);
        Assert.False(LaidOut(t));
        Assert.Equal(220f, t.FindClass("bar").Width, 1.0);
    }

    [Fact]
    public void A_fling_under_an_anchored_popup_still_lays_out_so_the_popup_follows()
    {
        // The one place a scroll offset reaches layout: a popup positioned from where its anchor
        // is on screen. (AnchoredScrollTests covers the wheel; this is the same promise for the
        // frames that no longer lay out by default.)
        const string html =
            "<body><div class='scroller' style='height:200px;overflow:scroll'>" +
              "<div style='height:80px'></div>" +
              "<div id='a' style='height:24px;width:60px'>A</div>" +
              "<div class='tip' style='position:fixed;width:40px;height:20px' data-cupri-anchor='a' data-cupri-placement='bottom'>t</div>" +
              "<div style='height:900px'></div>" +
            "</div></body>";
        using var t = new TestDoc(html, "body{margin:0}", width: W, height: H);
        var y0 = HitTesting.AbsoluteBox(t.FindClass("tip")).Y;

        Assert.True(t.Doc.StartFling("/0", 600f));
        t.Doc.Animate(0.0);
        t.Layout();
        Assert.True(t.Doc.Animate(0.05));
        Assert.True(LaidOut(t), "an anchored popup is positioned from a scrolled box");
        var moved = t.FindClass("scroller").ScrollY;
        Assert.True(moved > 5);
        Assert.Equal(y0 - moved, HitTesting.AbsoluteBox(t.FindClass("tip")).Y, 2.0);
    }

    [Fact]
    public void A_font_registered_after_the_first_frame_is_measured_with()
    {
        using var t = new TestDoc("<body><p>hello</p></body>", "", width: W, height: H);
        Assert.False(LaidOut(t));
        // Any registration changes what a family may resolve to; whether THIS text moves is not
        // the point — the layout that measured it can no longer vouch for itself.
        using var typeface = SKTypeface.Default;
        using var stream = typeface.OpenStream();
        var bytes = new byte[stream.Length];
        stream.Read(bytes, bytes.Length);
        t.Doc.LoadFont(bytes);
        Assert.True(LaidOut(t));
    }

    private sealed class FakeSurface : ISurfaceSource
    {
        public SKImage? CurrentFrame { get; set; }
        public (int W, int H)? NaturalSize { get; set; }
        public bool Ticking { get; set; }
    }

    [Fact]
    public void A_surface_whose_natural_size_arrives_is_laid_out_again_and_its_frames_are_not()
    {
        // A video's size comes with its first frame, after the element has already been laid out
        // without one. Nothing else announces it: no rebuild, no dispatch.
        using var t = new TestDoc(
            "<body><div class='v' data-cupri-surface='s'></div></body>", "body{margin:0} .v{width:120px}", width: W, height: H);
        var surface = new FakeSurface();
        t.Doc.Surfaces.Register("s", surface);
        t.Layout();
        var before = t.FindClass("v").Height;

        surface.NaturalSize = (240, 120);
        t.Doc.Surfaces.NotifyFrame();
        Assert.True(LaidOut(t));
        Assert.Equal(60f, t.FindClass("v").Height, 0.5);   // 120 wide at 2:1
        Assert.NotEqual(before, t.FindClass("v").Height);

        // A frame of the same size is just a frame.
        t.Doc.Surfaces.NotifyFrame();
        Assert.False(LaidOut(t));
    }

    private const string ListHtml =
        "<body><div class='sc'><div class='a'>a</div><div class='b'>b</div><div class='c'>c</div></div><div class='box'>x</div></body>";
    private const string ListCss =
        "body{margin:0} .sc{height:120px;overflow:scroll} .a,.b,.c{height:200px} .a{background:#aa3333} .b{background:#33aa33} .c{background:#3333aa} .box{height:20px}";

    [Fact]
    public void A_wheel_and_a_finger_scroll_without_laying_out_and_draw_the_same()
    {
        using var t = new TestDoc(ListHtml, ListCss, width: W, height: H);
        Assert.True(t.Doc.DispatchWheel(50, 50, 70f));
        using var wheeled = Shot(t.Doc);
        Assert.False(t.Doc.LastFrame.LaidOut, "an offset is applied at paint time");
        Assert.Equal(70f, t.FindClass("sc").ScrollY, 0.5);

        t.Touch.Swipe(50, 80, dy: -60);                    // the content follows the finger up
        var scrolled = t.FindClass("sc").ScrollY;
        Assert.True(scrolled > 100, $"the swipe should have scrolled further, was {scrolled}");
        using var swiped = Shot(t.Doc);

        using var fresh = new TestDoc(ListHtml, ListCss, width: W, height: H);
        fresh.FindClass("sc").ScrollY = 70f;
        using (var expected = Shot(fresh.Doc))
            Assert.True(ImageDiff.Compare(expected, wheeled, 0).IsIdentical, "the wheel frame must match a fresh layout");
        fresh.FindClass("sc").ScrollY = scrolled;
        using (var expected = Shot(fresh.Doc))
            Assert.True(ImageDiff.Compare(expected, swiped, 0).IsIdentical, "the swipe frame must match a fresh layout");
    }

    [Fact]
    public void Input_that_is_not_known_to_be_paint_only_still_lays_out()
    {
        // Deliberately the dull case. A dispatch that reports a change and has not said what kind
        // takes the old path — here a click, which did nothing but focus a row.
        using var t = new TestDoc(ListHtml, ListCss, width: W, height: H);
        t.Doc.OnClick(".box", _ => { });
        var (x, y) = TestDoc.Center(t.FindClass("box"));
        Assert.True(t.Doc.DispatchClick(x, y));
        Assert.True(LaidOut(t));
    }
}
