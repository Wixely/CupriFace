using CupriFace.Components;
using CupriFace.Diagnostics;
using CupriFace.Dom;
using CupriFace.Interaction;
using SkiaSharp;
using Xunit;

namespace CupriFace.Tests;

/// <summary>
/// The rebuild after an input — a handled click, a key that activated something, a shortcut — is
/// answered in place when all it changed is values, as a <see cref="CupriDocument.Refresh"/> is
/// (<see cref="RefreshPatchTests"/>). Held to the same standard: a second document that is never
/// patched (<see cref="CupriDocument.ReuseUnchangedMarkup"/> off) is driven through the same input,
/// and the two must agree on the DOM and on every pixel.
/// </summary>
public class InputPatchTests
{
    private const int W = 420, H = 300;

    private sealed class Model
    {
        public int Count { get; set; }
        public string Note { get; set; } = "";
    }

    private const string Html = """
        <body>
          <p class="count">clicked {{Count}} times</p>
          <div class="inc" data-inc="1">add one</div>
          <cupri-textfield value="{{Note}}" placeholder="note"></cupri-textfield>
        </body>
        """;

    private const string Css = """
        body { margin: 12px; font-size: 15px; background: #ffffff; }
        .inc { display: inline-flex; align-items: center; padding: 8px 14px; background: #dde6ff; }
        .inc[data-active] { background: #88a0ee; }
        """;

    private sealed class Pair : IDisposable
    {
        public readonly Model KeptModel = new(), MadeModel = new();
        public readonly CupriDocument Kept, Made;

        public Pair(Action<CupriDocument, Model>? configure = null)
        {
            Kept = Make(KeptModel, reuse: true, configure);
            Made = Make(MadeModel, reuse: false, configure);
        }

        private static CupriDocument Make(Model model, bool reuse, Action<CupriDocument, Model>? configure)
        {
            var doc = CupriDocument.Load(Html, Css).UseComponents(ComponentRegistry.Default());
            doc.ReuseUnchangedMarkup = reuse;
            doc.OnClick(".inc", _ => model.Count++);
            configure?.Invoke(doc, model);
            doc.Bind(model);
            using (doc.RenderToImage(W, H, SKColors.White)) { }
            return doc;
        }

        public void Both(Action<CupriDocument> input) { input(Kept); input(Made); }

        public void AssertAlike(string after)
        {
            using (Kept.RenderToImage(W, H, SKColors.White)) { }
            using (Made.RenderToImage(W, H, SKColors.White)) { }
            Assert.Equal(Made.DumpTree(maxDepth: 20), Kept.DumpTree(maxDepth: 20));
            using var a = Kept.RenderToImage(W, H, SKColors.White);
            using var b = Made.RenderToImage(W, H, SKColors.White);
            var diff = ImageDiff.Compare(a, b, 0);
            Assert.True(diff.IsIdentical, $"after {after} the patched document does not look like the rebuilt one: {diff}");
        }

        public void Dispose() { Kept.Dispose(); Made.Dispose(); }
    }

    private static (float X, float Y) Centre(CupriDocument doc, string cls)
    {
        RenderNode? Find(RenderNode n)
        {
            if (n.Element?.ClassList.Contains(cls) == true) return n;
            foreach (var c in n.Children) if (Find(c) is { } hit) return hit;
            return null;
        }
        var box = HitTesting.AbsoluteBox(Find(doc.Root!) ?? throw new Xunit.Sdk.XunitException($"no .{cls}"));
        return (box.X + box.W / 2, box.Y + box.H / 2);
    }

    [Fact]
    public void A_click_whose_handler_changed_a_value_is_written_in_place()
    {
        using var p = new Pair();
        var root = p.Kept.Root;
        var (x, y) = Centre(p.Kept, "inc");

        p.Both(d => d.DispatchClick(x, y));

        Assert.Equal(1, p.KeptModel.Count);
        Assert.True(p.Kept.LastRebuild.Patched, "the click's rebuild should have been a patch");
        Assert.Equal(1, p.Kept.LastRebuild.ValuesWritten);
        Assert.Same(root, p.Kept.Root);                        // the very tree it was
        Assert.False(p.Made.LastRebuild.Patched);
        p.AssertAlike("the press");

        p.Both(d => d.DispatchPointerUp(x, y));
        p.AssertAlike("the release");
    }

    /// <summary>The press is still held when its handler's rebuild runs. A rebuild drops the
    /// press mark with the old DOM; a patch keeps the DOM, so it has to drop the mark itself, or
    /// the button would look pressed in one document and not in the other.</summary>
    [Fact]
    public void A_patched_click_leaves_the_press_mark_as_a_rebuild_does()
    {
        using var p = new Pair();
        var (x, y) = Centre(p.Kept, "inc");
        p.Both(d => d.DispatchClick(x, y));

        Assert.True(p.Kept.LastRebuild.Patched);
        p.AssertAlike("a press on a control with an :active style");
    }

    [Fact]
    public void A_click_that_moves_text_focus_is_still_a_rebuild()
    {
        using var p = new Pair();
        var tree = p.Kept.BuildAccessibilityTree(W, H);
        var field = Find(tree, "textbox") ?? throw new Xunit.Sdk.XunitException("no textbox");
        var (x, y) = (field.Bounds.X + field.Bounds.W / 2, field.Bounds.Y + field.Bounds.H / 2);

        p.Both(d => d.DispatchClick(x, y));

        Assert.False(p.Kept.LastRebuild.Patched);
        p.AssertAlike("a click into a text field");
    }

    [Fact]
    public void A_shortcut_that_changed_a_value_is_written_in_place()
    {
        using var p = new Pair((doc, model) => doc.OnShortcut(KeyMods.Ctrl, "k", () => model.Count += 10));

        p.Both(d => d.DispatchKey("k", EditKey.None, KeyMods.Ctrl));

        Assert.Equal(10, p.KeptModel.Count);
        Assert.True(p.Kept.LastRebuild.Patched);
        p.AssertAlike("a shortcut");
    }

    /// <summary>Inline errors are made by the rebuild from the values it binds; an input that
    /// might make a field valid or invalid is never patched while errors are showing.</summary>
    [Fact]
    public void Nothing_is_patched_after_an_input_while_validation_is_showing()
    {
        using var p = new Pair();
        p.Both(d => d.ValidateAll());
        var (x, y) = Centre(p.Kept, "inc");

        p.Both(d => d.DispatchClick(x, y));

        Assert.False(p.Kept.LastRebuild.Patched);
        p.AssertAlike("a click with validation showing");
    }

    private static CupriFace.Accessibility.AccessibilityNode? Find(CupriFace.Accessibility.AccessibilityNode n, string role)
    {
        if (n.Role == role) return n;
        foreach (var c in n.Children) if (Find(c, role) is { } hit) return hit;
        return null;
    }
}
