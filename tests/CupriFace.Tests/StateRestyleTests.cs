using CupriFace.Interaction;
using SkiaSharp;
using Xunit;

namespace CupriFace.Tests;

/// <summary>
/// A change of :hover, :active or :focus restyles the document only when some rule can tell.
///
/// <para>Every state change used to re-resolve every node and discard the layout. Whether one is
/// needed is a question about the stylesheet — is any rule watching THIS element for THIS state —
/// and getting it wrong in either direction shows: a restyle too many is a wasted frame, a restyle
/// too few is a hover that never lights. The render tree's root is replaced by a restyle and by
/// nothing else these tests do, so its identity is the witness.</para>
/// </summary>
public class StateRestyleTests
{
    private static readonly SKColor Red = new(0xff, 0, 0), Grey = new(0x11, 0x11, 0x11);

    private static SKColor Bg(TestDoc t, string cls) => t.FindClass(cls).Style.Background;

    private static (float X, float Y) At(TestDoc t, string cls) => TestDoc.Center(t.FindClass(cls));

    [Fact]
    public void A_rule_on_an_ancestor_still_reacts_when_the_pointer_enters_a_child()
    {
        // The rule styles .title; the state it names is on .card. The element whose hover changes
        // is the one that has to be watched, not the one that ends up restyled.
        using var t = new TestDoc(
            "<body><div class='card'><div class='title'>t</div></div><div class='out'>o</div></body>",
            "body{margin:0} .card{height:60px} .title{height:20px;background:#111111} .out{height:60px} " +
            ".card:hover .title{background:#ff0000}");
        var (x, y) = At(t, "title");
        t.Move(x, y);
        Assert.Equal(Red, Bg(t, "title"));
        (x, y) = At(t, "out");
        t.Move(x, y);
        Assert.Equal(Grey, Bg(t, "title"));
    }

    [Fact]
    public void Moving_between_children_of_a_hovered_element_restyles_nothing()
    {
        using var t = new TestDoc(
            "<body><div class='card'><div class='a'>a</div><div class='b'>b</div></div></body>",
            "body{margin:0} .card{background:#111111} .a,.b{height:30px} .card:hover{background:#ff0000}");
        var (x, y) = At(t, "a");
        t.Move(x, y);
        Assert.Equal(Red, Bg(t, "card"));

        var root = t.Root;
        (x, y) = At(t, "b");
        Assert.False(t.Doc.DispatchPointerMove(x, y), "the card was hovered before and after");
        Assert.Same(root, t.Root);
        Assert.Equal(Red, Bg(t, "card"));
    }

    [Fact]
    public void A_state_inside_a_functional_pseudo_class_always_restyles()
    {
        // `:not(:hover)` turns the test inside out — an element is matched for NOT being hovered —
        // so which elements a change affects cannot be read off the compound. Everything counts.
        using var t = new TestDoc(
            "<body><div class='a'>a</div><div class='b'>b</div></body>",
            "body{margin:0} .a,.b{height:30px;background:#ff0000} .a:not(:hover){background:#111111}");
        Assert.Equal(Grey, Bg(t, "a"));
        var (x, y) = At(t, "a");
        t.Move(x, y);
        Assert.Equal(Red, Bg(t, "a"));
        (x, y) = At(t, "b");
        t.Move(x, y);
        Assert.Equal(Grey, Bg(t, "a"));
    }

    [Fact]
    public void A_press_restyles_only_what_has_an_active_style()
    {
        using var t = new TestDoc(
            "<body><div class='plain'>p</div><div class='btn'>b</div></body>",
            "body{margin:0} .plain{height:40px} .btn{height:40px;background:#111111} .btn:active{background:#ff0000}");

        var root = t.Root;
        var (x, y) = At(t, "plain");
        t.Doc.DispatchClick(x, y);          // a mouse press: :active from here until the release
        t.Doc.DispatchPointerUp(x, y);
        Assert.Same(root, t.Root);

        (x, y) = At(t, "btn");
        t.Doc.DispatchClick(x, y);
        t.Layout();
        Assert.Equal(Red, Bg(t, "btn"));
        t.Doc.DispatchPointerUp(x, y);
        t.Layout();
        Assert.Equal(Grey, Bg(t, "btn"));
    }

    [Fact]
    public void Keyboard_focus_restyles_only_what_has_a_focus_style()
    {
        using var t = new TestDoc(
            "<body><div class='one'>1</div><div class='two'>2</div><div class='styled'>3</div></body>",
            "body{margin:0} .one,.two,.styled{height:30px;background:#111111} .styled:focus{background:#ff0000}");
        t.Doc.OnClick(".one", _ => { });
        t.Doc.OnClick(".two", _ => { });
        t.Doc.OnClick(".styled", _ => { });

        t.Key(EditKey.Tab);                 // .one — focused, and no rule says anything about it
        Assert.True(t.FindClass("one").Element!.HasAttribute("data-focus"));
        var root = t.Root;
        t.Doc.MoveFocus(NavigationDirection.Down);
        // MoveFocus rebuilds, so the root is new either way; what matters is the frame after it.
        root = t.Root;
        t.Layout();
        Assert.Same(root, t.Root);
        Assert.True(t.FindClass("two").Element!.HasAttribute("data-focus"));
        Assert.False(t.FindClass("one").Element!.HasAttribute("data-focus"));

        t.Key(EditKey.Tab);                 // .styled
        Assert.Equal(Red, Bg(t, "styled"));
        t.Key(EditKey.ShiftTab);
        Assert.Equal(Grey, Bg(t, "styled"));
    }

    [Fact]
    public void A_rebuild_keeps_the_focus_style_without_resolving_twice()
    {
        var model = new Model();
        using var t = new TestDoc(
            "<body><div class='styled'>{{Label}}</div></body>",
            "body{margin:0} .styled{height:30px;background:#111111} .styled:focus{background:#ff0000}", model);
        t.Doc.OnClick(".styled", _ => { });
        t.Key(EditKey.Tab);
        Assert.Equal(Red, Bg(t, "styled"));

        model.Label = "changed";
        t.Doc.Refresh();
        // Already there in the styles the rebuild resolved — the mark was carried, not re-applied
        // by the next frame with a second pass over the document.
        Assert.Equal(Red, Bg(t, "styled"));
        var root = t.Root;
        t.Layout();
        Assert.Same(root, t.Root);
        Assert.Equal(Red, Bg(t, "styled"));
    }

    // ---- restyling in place: the nodes stay, and the layout stays when only paint changed ----
    // Each of these is a hover whose rule does MORE than recolour, which is where keeping the old
    // nodes or the old layout would show as a page that did not respond.

    [Fact]
    public void A_hover_that_resizes_moves_what_follows_it()
    {
        using var t = new TestDoc(
            "<body><div class='grow'>g</div><div class='after'>a</div></body>",
            "body{margin:0} .grow{height:30px} .grow:hover{height:70px} .after{height:20px}");
        var after = t.FindClass("after");
        Assert.Equal(30f, after.Y, 0.5);
        t.HoverClass("grow");
        Assert.Same(after, t.FindClass("after"));          // the same node…
        Assert.Equal(70f, after.Y, 0.5);                   // …laid out again
        Assert.Equal(70f, t.FindClass("grow").Height, 0.5);
    }

    [Fact]
    public void A_hover_that_reveals_a_subtree_builds_it()
    {
        // display:none builds no children at all, so showing one changes the SHAPE of the tree —
        // which a restyle in place cannot do, and must notice it cannot.
        using var t = new TestDoc(
            "<body><div class='menu'>menu<div class='sub'><span class='item'>item</span></div></div></body>",
            "body{margin:0} .menu{height:30px} .sub{display:none} .menu:hover .sub{display:block}");
        Assert.Null(t.Find(n => n.Element?.ClassList.Contains("item") == true));
        var (x, y) = At(t, "menu");
        t.Move(x, y);
        var item = t.Find(n => n.Element?.ClassList.Contains("item") == true);
        Assert.NotNull(item);
        Assert.True(t.FindClass("sub").Height > 0);
        t.Move(300, 250);
        Assert.Null(t.Find(n => n.Element?.ClassList.Contains("item") == true));
    }

    [Fact]
    public void A_hover_that_gives_generated_content_adds_the_box()
    {
        using var t = new TestDoc(
            "<body><div class='tip'>label</div></body>",
            "body{margin:0} .tip{height:30px} .tip:hover::after{content:'!!'}");
        Assert.Null(t.Find(n => n.Text == "!!"));
        t.HoverClass("tip");
        Assert.NotNull(t.Find(n => n.Text == "!!"));
    }

    [Fact]
    public void A_hover_background_on_an_inline_element_is_painted()
    {
        // The one place layout reads a paint property: an inline element's box is worked out
        // along its lines only when it draws one. Recolouring a block is paint; giving a link a
        // background it did not have is this.
        using var t = new TestDoc(
            "<body><p>Before <a class='link'>a link in a line</a> after.</p></body>",
            "body{margin:0;font-size:20px} p{margin:0} .link{color:#000000;text-decoration:none} .link:hover{background:#ff0000}",
            width: 400, height: 80);
        using (var before = t.Render()) Assert.Equal(0, CountRed(before));
        // Wherever the link's words landed on the line: sweep along it until the hover takes.
        for (var x = 5; x < 400 && t.FindClass("link").Style.Background != Red; x += 10) t.Move(x, 12);
        Assert.Equal(Red, t.FindClass("link").Style.Background);
        using var hovered = t.Render();
        Assert.True(CountRed(hovered) > 200, "the link's hover background should be drawn behind it");
    }

    [Fact]
    public void A_scrolled_list_keeps_its_place_through_a_hover()
    {
        // Offsets live on nodes. With the nodes kept there is nothing to carry, and nothing to lose.
        using var t = new TestDoc(
            "<body><div class='sc'><div class='row'>one</div><div class='row hot'>two</div><div class='tall'></div></div></body>",
            "body{margin:0} .sc{height:100px;overflow:scroll} .row{height:40px} .tall{height:600px} .hot:hover{background:#ff0000}");
        var (x, y) = At(t, "sc");
        t.Doc.DispatchWheel(x, y, 30f);
        t.Layout();
        Assert.Equal(30f, t.FindClass("sc").ScrollY, 0.5);
        t.Move(50, 30);                                    // row "two", at 40..80 less the 30 scrolled
        Assert.Equal(Red, Bg(t, "hot"));
        Assert.Equal(30f, t.FindClass("sc").ScrollY, 0.5);
    }

    private static int CountRed(SKBitmap bitmap)
    {
        var n = 0;
        for (var y = 0; y < bitmap.Height; y++)
            for (var x = 0; x < bitmap.Width; x++)
            {
                var c = bitmap.GetPixel(x, y);
                if (c.Red > 200 && c.Green < 60 && c.Blue < 60) n++;
            }
        return n;
    }

    private sealed class Model { public string Label { get; set; } = "one"; }
}
