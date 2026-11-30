using CupriFace.Components;
using CupriFace.Diagnostics;
using SkiaSharp;
using Xunit;
using Xunit.Abstractions;

namespace CupriFace.Tests;

/// <summary>
/// A <see cref="CupriDocument.Refresh"/> that only changed values is answered by writing them into
/// the document as it stands: the same DOM, the same expanded components, the same render tree,
/// with new text in a text node or a new class on an element.
///
/// <para>Each test is held to the same thing: <b>what is on screen afterwards is what a document
/// made from scratch with the same model shows</b>, pixel for pixel — and, where the claim is that
/// nothing was rebuilt, that the render tree is the very object it was. The cases a patch must
/// REFUSE matter as much as the ones it takes, because a refused patch is a rebuild and a wrongly
/// taken one is a page that silently stops following its model.</para>
/// </summary>
public class RefreshPatchTests(ITestOutputHelper output)
{
    private const int W = 520, H = 420;

    private sealed class Row { public string Name { get; set; } = ""; public int Hits { get; set; } }

    private sealed class Model
    {
        public string Title { get; set; } = "Uptime";
        public int Seconds { get; set; } = 1;
        public string State { get; set; } = "ok";
        public string Shown { get; set; } = "block";
        public string Label { get; set; } = "Save";
        public int Level { get; set; } = 3;
        public string Note { get; set; } = "";
        public List<Row> Rows { get; set; } = [new() { Name = "alpha", Hits = 1 }, new() { Name = "beta", Hits = 2 }, new() { Name = "gamma", Hits = 3 }];
    }

    private const string Html = """
        <body>
          <h1 class="title {{State}}">{{Title}}</h1>
          <p class="clock">up for {{Seconds}}s — <b>{{State}}</b></p>
          <div class="panel" style="display:{{Shown}}"><span>inside the panel: {{Seconds}}</span></div>
          <ul><li data-repeat="Rows" class="row"><span>{{Name}}</span> <i>{{Hits}}</i> hits</li></ul>
          <cupri-button>{{Label}}</cupri-button>
          <cupri-progress value="{{Level}}" max="10"></cupri-progress>
          <cupri-textfield value="{{Note}}" placeholder="note"></cupri-textfield>
        </body>
        """;

    private const string Css = """
        body { margin: 12px; font-size: 15px; background: #ffffff; }
        .title { color: #223344; }
        .title.bad { color: #cc2200; background: #ffeeee; }
        .clock { color: #555555; }
        .panel { padding: 8px; background: #eef3ff; }
        .row { display: flex; align-items: center; gap: 8px; padding: 4px 0; }
        """;

    private static CupriDocument Load(Model model)
    {
        var doc = CupriDocument.Load(Html, Css).UseComponents(ComponentRegistry.Default());
        doc.Bind(model);
        using (doc.RenderToImage(W, H, SKColors.White)) { }
        return doc;
    }

    /// <summary>The document must show what one made from nothing with this model shows.</summary>
    private void SameAsFresh(CupriDocument doc, Model model, string after)
    {
        using var fresh = Load(model);
        using (doc.RenderToImage(W, H, SKColors.White)) { }
        using var a = doc.RenderToImage(W, H, SKColors.White);
        using var b = fresh.RenderToImage(W, H, SKColors.White);
        var diff = ImageDiff.Compare(a, b, 0);
        Assert.True(diff.IsIdentical, $"after {after}, the picture is not the one a new document shows: {diff}");
    }

    [Fact]
    public void A_refresh_that_changed_nothing_makes_nothing_and_damages_nothing()
    {
        var model = new Model();
        using var doc = Load(model);
        using var bitmap = new SKBitmap(new SKImageInfo(W, H, SKColorType.Rgba8888, SKAlphaType.Premul));
        using var canvas = new SKCanvas(bitmap);
        doc.RenderIncremental(canvas, W, H, SKColors.White);
        var root = doc.Root;

        var before = GC.GetAllocatedBytesForCurrentThread();
        doc.Refresh();
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.True(doc.LastRebuild.Patched);
        Assert.Equal(0, doc.LastRebuild.ValuesWritten);
        Assert.Same(root, doc.Root);
        Assert.Null(doc.RenderIncremental(canvas, W, H, SKColors.White));    // nothing to draw
        output.WriteLine($"an unchanged refresh allocated {allocated} bytes");
        Assert.True(allocated < 16 * 1024, $"an unchanged refresh allocated {allocated} bytes");
    }

    [Fact]
    public void A_changed_text_value_is_written_into_the_tree_that_is_there()
    {
        var model = new Model();
        using var doc = Load(model);
        var root = doc.Root;

        for (var tick = 2; tick <= 12; tick++)       // 9 to 10 changes the width of the number
        {
            model.Seconds = tick;
            doc.Refresh();
            Assert.True(doc.LastRebuild.Patched, $"tick {tick} was a rebuild");
            Assert.Equal(2, doc.LastRebuild.ValuesWritten);              // the clock, and the copy in the panel
        }
        Assert.Same(root, doc.Root);
        Assert.Contains("up for 12s", doc.DumpTree(maxDepth: 6));
        SameAsFresh(doc, model, "eleven ticks of a bound number");
    }

    [Fact]
    public void A_changed_class_restyles_in_place()
    {
        var model = new Model();
        using var doc = Load(model);
        var root = doc.Root;

        model.State = "bad";                          // a class on the heading, and text in the paragraph
        doc.Refresh();

        Assert.True(doc.LastRebuild.Patched);
        Assert.Equal(2, doc.LastRebuild.ValuesWritten);
        Assert.Same(root, doc.Root);
        SameAsFresh(doc, model, "a bound class changed");

        model.State = "ok";
        doc.Refresh();
        Assert.True(doc.LastRebuild.Patched);
        SameAsFresh(doc, model, "the class changed back");
    }

    [Fact]
    public void A_value_in_a_list_row_is_patched_while_the_list_keeps_its_rows()
    {
        var model = new Model();
        using var doc = Load(model);

        model.Rows[1].Hits = 250;
        model.Rows[2].Name = "gamma ray";
        doc.Refresh();
        Assert.True(doc.LastRebuild.Patched);
        SameAsFresh(doc, model, "two values in two rows");

        // A row more is a different document, not a different value.
        model.Rows.Add(new Row { Name = "delta", Hits = 4 });
        doc.Refresh();
        Assert.False(doc.LastRebuild.Patched);
        SameAsFresh(doc, model, "a row added");
    }

    /// <summary>What a component makes of the text between its tags, or of an attribute, is the
    /// component's to say — only expanding it again answers that.</summary>
    [Theory]
    [InlineData("label")]
    [InlineData("level")]
    [InlineData("note")]
    public void A_value_a_component_reads_is_a_rebuild(string which)
    {
        var model = new Model();
        using var doc = Load(model);

        switch (which)
        {
            case "label": model.Label = "Save all"; break;        // text between a button's tags
            case "level": model.Level = 8; break;                 // an attribute of a progress bar
            default: model.Note = "typed elsewhere"; break;       // a text field's value
        }
        doc.Refresh();

        Assert.False(doc.LastRebuild.Patched);
        SameAsFresh(doc, model, $"a change to the {which}");
    }

    [Fact]
    public void Showing_or_hiding_something_is_a_rebuild()
    {
        var model = new Model();
        using var doc = Load(model);

        model.Shown = "none";
        doc.Refresh();
        Assert.False(doc.LastRebuild.Patched);
        SameAsFresh(doc, model, "the panel hidden");

        // Hidden, its text is still bound and still in the DOM: written there, shown by nothing.
        model.Seconds = 77;
        doc.Refresh();
        Assert.True(doc.LastRebuild.Patched);
        SameAsFresh(doc, model, "a value changed while the panel was hidden");

        model.Shown = "block";
        doc.Refresh();
        Assert.False(doc.LastRebuild.Patched);
        Assert.Contains("inside the panel: 77", doc.DumpTree(maxDepth: 6));
        SameAsFresh(doc, model, "the panel shown again");
    }

    /// <summary>Text that becomes empty, or stops being empty, changes which nodes exist — and a
    /// space gained or lost at either end changes whether the words beside it touch.</summary>
    [Theory]
    [InlineData("")]
    [InlineData("Uptime ")]
    [InlineData(" Uptime")]
    public void Text_that_changes_the_shape_of_the_tree_is_a_rebuild(string title)
    {
        var model = new Model();
        using var doc = Load(model);

        model.Title = title;
        doc.Refresh();

        Assert.False(doc.LastRebuild.Patched);
        SameAsFresh(doc, model, $"the title became '{title}'");
    }

    /// <summary>The engine's own state is not in the model. While any of it is in play — a field
    /// being typed into, a press held — a refresh is a rebuild, because a rebuild is what puts
    /// that state on screen.</summary>
    [Fact]
    public void A_refresh_in_the_middle_of_an_edit_is_a_rebuild()
    {
        var model = new Model();
        using var doc = Load(model);
        var field = TestDoc.Find(doc.Root, n => n.Element?.LocalName == "cupri-textfield")!;
        var (x, y) = TestDoc.Center(field);
        doc.DispatchClick(x, y);
        doc.DispatchKey("h", Interaction.EditKey.None);
        doc.DispatchKey("i", Interaction.EditKey.None);

        model.Seconds = 5;
        doc.Refresh();

        Assert.False(doc.LastRebuild.Patched);
        Assert.Contains("up for 5s", doc.DumpTree(maxDepth: 6));
    }

    [Fact]
    public void Turning_reuse_off_turns_patching_off()
    {
        var model = new Model();
        using var doc = Load(model);
        doc.ReuseUnchangedMarkup = false;

        model.Seconds = 9;
        doc.Refresh();

        Assert.False(doc.LastRebuild.Patched);
        SameAsFresh(doc, model, "a tick with reuse off");
    }
}
