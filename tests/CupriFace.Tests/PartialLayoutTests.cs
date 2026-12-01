using CupriFace.Components;
using CupriFace.Diagnostics;
using SkiaSharp;
using Xunit;
using Xunit.Abstractions;

namespace CupriFace.Tests;

/// <summary>
/// After a refresh that only rewrote text, the frame lays out the boxes holding that text again —
/// not the tree — when that provably changes nothing around them. Every test holds the result to
/// the same standard as <see cref="RefreshPatchTests"/>: the geometry and every pixel equal those of
/// a document made from nothing with the same model. The cases that must FALL BACK to a full
/// layout matter as much as the ones that take the short way.
/// </summary>
public class PartialLayoutTests(ITestOutputHelper output)
{
    private const int W = 420, H = 320;

    private sealed class Model
    {
        public string Title { get; set; } = "Inbox";
        public string Count { get; set; } = "10";
        public string Chip { get; set; } = "new";
        public string Note { get; set; } = "short";
        public string Tag { get; set; } = "new";
        public List<string> Rows { get; set; } = ["alpha", "beta", "gamma"];
    }

    private const string Html = """
        <body>
          <h1 class="title">{{Title}}</h1>
          <div class="row"><span class="label">Unread</span><span class="count">{{Count}}</span><cupri-button>Open</cupri-button></div>
          <p class="para">You have <b>{{Chip}}</b> messages waiting in the inbox today.</p>
          <div class="note">{{Note}}</div>
          <div class="tags"><span class="tag">{{Tag}}</span> <span class="tag">fixed</span></div>
          <ul><li data-repeat="Rows">{{.}}</li></ul>
        </body>
        """;

    private const string Css = """
        body { margin: 12px; font-size: 15px; background: #ffffff; }
        .title { color: #223344; }
        .row { display: flex; align-items: center; gap: 8px; }
        .count { background: #dde6ff; padding: 2px 6px; }
        .note { width: 120px; background: #f4f4f4; }
        .tag { display: inline-flex; align-items: center; padding: 2px 8px; background: #e8f0e0; }
        """;

    private static CupriDocument Load(Model model)
    {
        var doc = CupriDocument.Load(Html, Css).UseComponents(ComponentRegistry.Default());
        doc.Bind(model);
        using (doc.RenderToImage(W, H, SKColors.White)) { }
        return doc;
    }

    /// <summary>Change the model, refresh, draw one frame; then hold the document to a fresh one.
    /// Returns whether that frame laid out partly.</summary>
    private bool After(Action<Model> change, string what)
    {
        var model = new Model();
        using var doc = Load(model);
        change(model);
        doc.Refresh();
        Assert.True(doc.LastRebuild.Patched, $"{what}: expected the refresh to patch");
        using (doc.RenderToImage(W, H, SKColors.White)) { }
        var partly = doc.LastFrame.LaidOutPartly;
        output.WriteLine($"{what}: laid out {(partly ? "partly" : "in full")}");

        using var fresh = Load(model);
        Assert.Equal(fresh.DumpTree(maxDepth: 30), doc.DumpTree(maxDepth: 30));
        using var a = doc.RenderToImage(W, H, SKColors.White);
        using var b = fresh.RenderToImage(W, H, SKColors.White);
        var diff = ImageDiff.Compare(a, b, 0);
        Assert.True(diff.IsIdentical, $"{what}: not what a new document shows — {diff}");
        return partly;
    }

    [Fact]
    public void A_heading_whose_text_changed_on_one_line_is_laid_out_alone() =>
        Assert.True(After(m => m.Title = "Inbox (3)", "a block heading"));

    [Fact]
    public void Text_inside_a_paragraph_lays_out_the_paragraph() =>
        Assert.True(After(m => m.Chip = "old", "a word inside <b> in a paragraph"));

    [Fact]
    public void A_list_row_is_laid_out_alone() =>
        Assert.True(After(m => m.Rows = ["alpha", "BETA", "gamma"], "one repeated row"));

    [Fact]
    public void Text_that_wraps_to_another_line_lays_out_the_tree() =>
        Assert.False(After(m => m.Note = "a note now long enough to wrap onto a second line", "a note that wraps"));

    /// <summary>A flex row sizes its items by their content, so a count that gets wider moves the
    /// button beside it. The box laid out again is the ROW (the span holding the text is an inline
    /// passthrough), which is as wide as the page whatever it holds: the button moves inside it,
    /// and nothing outside it can tell.</summary>
    [Fact]
    public void A_wider_count_in_a_flex_row_lays_out_the_row_and_moves_what_is_beside_it() =>
        Assert.True(After(m => m.Count = "1,234", "a wider count in a flex row"));

    /// <summary>The same count in a chip that shrinks to its content: the chip itself gets wider,
    /// so what holds it must be laid out again — the whole tree.</summary>
    [Fact]
    public void Text_in_a_shrink_to_fit_chip_that_gets_wider_lays_out_the_tree() =>
        Assert.False(After(m => m.Tag = "a great deal longer", "a wider tag in an inline-flex chip"));
    [Fact]
    public void Text_in_a_flex_row_that_keeps_its_width_is_laid_out_alone() =>
        Assert.True(After(m => m.Count = "11", "a same-width count in a flex row"));

    [Fact]
    public void Several_changes_at_once_are_each_held_to_the_rule() =>
        After(m => { m.Title = "Inbox (9)"; m.Chip = "nine"; m.Count = "12"; }, "three at once");

    /// <summary>Anything else that touched layout between the patch and the frame — here the
    /// window changing size — means the whole tree, as before.</summary>
    [Fact]
    public void A_resize_after_the_patch_lays_out_the_tree()
    {
        var model = new Model();
        using var doc = Load(model);
        model.Title = "Inbox (2)";
        doc.Refresh();
        using (doc.RenderToImage(W - 40, H, SKColors.White)) { }
        Assert.False(doc.LastFrame.LaidOutPartly);
    }
}
