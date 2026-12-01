using SkiaSharp;
using Xunit;

namespace CupriFace.Tests;

/// <summary>
/// A rebuild replaces every element, so :hover has to be put back under a pointer that has not
/// moved. It is carried over by position and checked against the new tree at its first layout —
/// which is what lets a rebuild resolve styles once rather than twice. These pin the three
/// outcomes: the guess was right, the guess was wrong, and there was nothing to guess.
/// </summary>
public class HoverAcrossRebuildTests
{
    private sealed class Model
    {
        public string Banner { get; set; } = "none";
        public string Label { get; set; } = "one";
    }

    private const string Html = """
        <body>
          <div class='banner' style='display:{{Banner}}'>banner</div>
          <div class='row a'>{{Label}}</div>
          <div class='row b'>two</div>
        </body>
        """;

    private const string Css = """
        body { margin: 0; }
        .banner { height: 40px; }
        .row { height: 40px; background: #111111; }
        .row:hover { background: #ff0000; }
        """;

    private static SKColor Bg(TestDoc t, string cls) => t.FindClass(cls).Style.Background;

    [Fact]
    public void Hover_survives_a_rebuild_under_a_still_pointer()
    {
        var model = new Model();
        using var t = new TestDoc(Html, Css, model);
        t.Layout();
        t.HoverClass("a");
        Assert.Equal(new SKColor(0xff, 0, 0), Bg(t, "a"));

        model.Label = "changed";
        t.Doc.Refresh();
        // Before any layout: the carried hover is already in the styles the rebuild resolved.
        Assert.Equal(new SKColor(0xff, 0, 0), Bg(t, "a"));
        var root = t.Root;
        t.Layout();
        Assert.Same(root, t.Root); // the check agreed, so nothing was restyled
        Assert.Equal(new SKColor(0xff, 0, 0), Bg(t, "a"));
        Assert.Equal(new SKColor(0x11, 0x11, 0x11), Bg(t, "b"));
    }

    [Fact]
    public void A_rebuild_that_moves_something_else_under_the_pointer_moves_the_hover()
    {
        var model = new Model();
        using var t = new TestDoc(Html, Css, model);
        t.Layout();
        t.HoverClass("b"); // y = 60: row b while the banner is hidden

        model.Banner = "block"; // everything shifts down 40px: the pointer is now over row a
        t.Doc.Refresh();
        t.Layout();
        Assert.Equal(new SKColor(0xff, 0, 0), Bg(t, "a"));
        Assert.Equal(new SKColor(0x11, 0x11, 0x11), Bg(t, "b"));
    }

    [Fact]
    public void A_pointer_over_nothing_stays_over_nothing()
    {
        var model = new Model();
        using var t = new TestDoc(Html, Css, model);
        t.Layout();
        t.Move(200, 250); // below both rows
        t.Doc.Refresh();
        var root = t.Root;
        t.Layout();
        Assert.Same(root, t.Root);
        Assert.Equal(new SKColor(0x11, 0x11, 0x11), Bg(t, "a"));
    }
}
