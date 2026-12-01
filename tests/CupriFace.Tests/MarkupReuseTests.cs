using System.Text.RegularExpressions;
using AngleSharp.Dom;
using CupriFace.Components;
using CupriFace.Demo;
using CupriFace.Diagnostics;
using CupriFace.Interaction;
using SkiaSharp;
using Xunit;
using Xunit.Abstractions;

namespace CupriFace.Tests;

/// <summary>
/// <see cref="CupriDocument.ReuseUnchangedMarkup"/>: a rebuild keeps the parts of the document that
/// have not changed, moving last time's elements — components already expanded — into the new one.
///
/// <para>The claim is that <b>the document a rebuild ends with is the same either way</b>, and
/// these hold it to that the only way that means anything: two documents of the same application,
/// one keeping and one not, driven through the same clicks, keys, pointer moves and refreshes, with
/// the whole DOM and the rendered pixels compared after every step. The applications are the
/// samples, because what breaks this is a control doing something nobody thought of, and the
/// Showcase has every control there is.</para>
/// </summary>
public partial class MarkupReuseTests(ITestOutputHelper output)
{
    private const int W = 940, H = 720;

    /// <summary>One document and the DOM its last rebuild left, read when asked — so after
    /// everything a rebuild does to the DOM once it is bound and expanded.</summary>
    private sealed class Subject : IDisposable
    {
        public readonly CupriDocument Doc;
        private IDocument? _dom;

        public Subject(CupriApp app, bool reuse)
        {
            Doc = app.CreateDocument();
            Doc.ReuseUnchangedMarkup = reuse;
            Doc.OnRebuilt(dom => _dom = dom);
            Doc.Refresh();
            Frame();
        }

        public void Frame() { using var _ = Doc.RenderToImage(W, H, SKColors.White); }

        public SKImage Image() => Doc.RenderToImage(W, H, SKColors.White);

        /// <summary>The DOM with the two things that differ between any two runs taken out: the
        /// counter behind a generated anchor id, which only has to be unique, and the Showcase's
        /// diagnostics page, which binds this process's memory figures as they are at that
        /// instant.</summary>
        public string Dom()
        {
            var html = _dom!.DocumentElement.OuterHtml;
            if (_dom.QuerySelector("[data-bind-value='PrivateMb']")?.Closest(".section") is { } live)
                html = html.Replace(live.OuterHtml, "<!-- diagnostics -->");
            return AnchorId().Replace(html, "cupri-anchor-N");
        }

        public void Dispose() => Doc.Dispose();
    }

    [GeneratedRegex(@"cupri-anchor-\d+")]
    private static partial Regex AnchorId();

    private int _compared;

    /// <param name="picture">Compare the rendered pixels as well as the DOM. Every eighth step
    /// when not asked for: two renders and a subtraction per step is most of what this costs,
    /// and a picture that differs comes from a DOM that does, which is compared every time.</param>
    private void Same(Subject kept, Subject made, string after, bool picture = false)
    {
        var a = kept.Dom();
        var b = made.Dom();
        if (a != b)
        {
            var at = 0;
            while (at < a.Length && at < b.Length && a[at] == b[at]) at++;
            var from = Math.Max(0, at - 160);
            Assert.Fail($"the DOM differs after {after}, at character {at}:\n  kept: …{a[from..Math.Min(a.Length, at + 160)]}\n  made: …{b[from..Math.Min(b.Length, at + 160)]}");
        }
        if (!picture && ++_compared % 8 != 0) return;
        using var ia = kept.Image();
        using var ib = made.Image();
        var diff = ImageDiff.Compare(ia, ib, 0);
        Assert.True(diff.IsIdentical, $"the picture differs after {after}: {diff}");
    }

    /// <summary>Every page of the Showcase, clicked all over. A click on a control changes the
    /// model, opens a popup, moves focus or starts an edit, and each of those is a rebuild that
    /// has to decide what it may keep.</summary>
    [Theory]
    [InlineData("controls")]
    [InlineData("components")]
    [InlineData("charts")]
    [InlineData("images")]
    [InlineData("overlays")]
    [InlineData("layout")]
    [InlineData("keyboard")]
    [InlineData("settings")]
    [InlineData("motion")]
    [InlineData("markdown")]
    [InlineData("styling")]
    public void A_page_of_the_Showcase_is_the_same_document_whether_or_not_it_keeps_what_did_not_change(string section)
    {
        using var kept = new Subject(new ShowcaseApp(section), reuse: true);
        using var made = new Subject(new ShowcaseApp(section), reuse: false);
        Same(kept, made, "loading", picture: true);

        void Both(string what, Action<CupriDocument> act)
        {
            act(kept.Doc); act(made.Doc);
            kept.Frame(); made.Frame();
            Same(kept, made, what);
        }

        int carried = 0, reached = 0;
        void Count() { carried += kept.Doc.LastRebuild.VisibleCarried; reached += kept.Doc.LastRebuild.VisibleCarried + kept.Doc.LastRebuild.VisibleMade; }

        Both("a refresh with nothing changed", d => d.Refresh());
        Count();
        // The content area, on a grid: whatever is under each point gets a move and a click.
        for (var y = 90; y < H - 20; y += 70)
        {
            for (var x = 250; x < W - 20; x += 115)
            {
                var (px, py) = (x, y);
                Both($"a pointer move to {px},{py}", d => d.DispatchPointerMove(px, py));
                Both($"a click at {px},{py}", d => d.DispatchClick(px, py));
                Count();
            }
        }
        Both("typing", d => { d.DispatchKey("a", EditKey.None); d.DispatchKey("b", EditKey.None); });
        Both("Tab", d => d.DispatchKey(null, EditKey.Tab));
        Both("Enter", d => d.DispatchKey(null, EditKey.Enter));
        Both("Escape", d => d.DispatchKey(null, EditKey.Escape));
        Both("a wheel", d => d.DispatchWheel(600, 400, -3));
        Both("another refresh", d => d.Refresh());
        Both("validation of every field", d => d.ValidateAll());
        Both("the refresh after it", d => d.Refresh());
        Count();
        Same(kept, made, "all of that", picture: true);

        output.WriteLine($"{section}: {carried} of {reached} visible units reached were kept");
        Assert.True(carried > 0, "nothing was ever kept, so nothing was tested");
    }

    [Fact]
    public void The_phone_sample_is_the_same_document_too()
    {
        using var kept = new Subject(new MobileApp(), reuse: true);
        using var made = new Subject(new MobileApp(), reuse: false);
        Same(kept, made, "loading");
        for (var y = 40; y < H; y += 60)
        {
            foreach (var x in new[] { 60, 200, 340 })
            {
                kept.Doc.DispatchClick(x, y); made.Doc.DispatchClick(x, y);
                kept.Frame(); made.Frame();
                Same(kept, made, $"a click at {x},{y}");
                kept.Doc.Refresh(); made.Doc.Refresh();
                kept.Frame(); made.Frame();
                Same(kept, made, $"the refresh after the click at {x},{y}");
            }
        }
    }

    // ---- what is and is not kept -----------------------------------------------------------------

    private sealed class Item { public string Name { get; set; } = ""; public int Qty { get; set; } }

    private sealed class Model
    {
        public string Title { get; set; } = "Orders";
        public string Note { get; set; } = "";
        public List<Item> Items { get; set; } = [.. Enumerable.Range(0, 20).Select(i => new Item { Name = $"item {i}", Qty = i })];
    }

    private const string ListPage = """
        <body>
          <h1>{{Title}}</h1>
          <div class="list">
            <div class="row" data-repeat="Items">
              <span class="name">{{Name}}</span><cupri-badge>{{Qty}}</cupri-badge><cupri-button>Edit</cupri-button>
            </div>
          </div>
          <cupri-textfield value="{{Note}}" placeholder="note"></cupri-textfield>
        </body>
        """;

    private static CupriDocument Page(string html, object model, ComponentRegistry? registry = null)
    {
        var doc = CupriDocument.Load(html, "body{margin:0}").UseComponents(registry ?? ComponentRegistry.Default());
        doc.Bind(model);
        using (doc.RenderToImage(600, 800)) { }
        return doc;
    }

    [Fact]
    public void One_changed_row_is_made_and_the_others_are_moved()
    {
        var model = new Model();
        using var doc = Page(ListPage, model);

        // The quantity is shown by a badge, and what a badge makes of its text is the badge's to
        // say: this is a rebuild, not a value written in place.
        model.Items[7].Qty = 700;
        doc.Refresh();
        Assert.False(doc.LastRebuild.Patched);
        // The list is bound to the row that changed, so the list is made — and every row in it
        // but that one is moved over.
        Assert.Equal(2, doc.LastRebuild.VisibleMade);
        Assert.True(doc.LastRebuild.VisibleCarried >= 19, $"only {doc.LastRebuild.VisibleCarried} units were kept");
        Assert.Contains("700", doc.DumpTree(maxDepth: 12));
    }

    /// <summary>A row is found by what it binds, not by where it is, so a row put at the top of a
    /// list does not make every row after it.</summary>
    [Fact]
    public void A_row_inserted_at_the_top_moves_every_other_row()
    {
        var model = new Model();
        using var doc = Page(ListPage, model);

        model.Items.Insert(0, new Item { Name = "first", Qty = -1 });
        doc.Refresh();

        Assert.Equal(2, doc.LastRebuild.VisibleMade);                 // the list, and the new row
        Assert.True(doc.LastRebuild.VisibleCarried >= 20, $"only {doc.LastRebuild.VisibleCarried} units were kept");
        var tree = doc.DumpTree(maxDepth: 12);
        Assert.True(tree.IndexOf("first", StringComparison.Ordinal) < tree.IndexOf("item 0", StringComparison.Ordinal));
    }

    private sealed class ClockComponent : ComponentBase
    {
        public static int Tick;
        public override string Tag => "test-clock";
        public override string DefaultCss => "";
        public override void Expand(IElement el) => el.TextContent = $"tick {Tick}";
    }

    private sealed class StableClock : ComponentBase, IStableExpansion
    {
        public override string Tag => "test-stable";
        public override string DefaultCss => "";
        public override void Expand(IElement el) => el.TextContent = $"tick {ClockComponent.Tick}";
    }

    /// <summary>A component from outside the engine may read anything when it expands, so what
    /// holds one is expanded on every rebuild, as it always was — until the component says its
    /// expansion depends on its element alone. The second half of this test is that promise being
    /// broken, to show what the declaration means: the markup stops following the thing read.</summary>
    [Fact]
    public void A_component_is_expanded_every_time_unless_it_declares_its_expansion_stable()
    {
        const string html = """
            <body><div class="card"><p>one</p><p>two</p><p>three</p><test-clock></test-clock></div>
                  <div class="card"><p>one</p><p>two</p><p>three</p><test-stable></test-stable></div></body>
            """;
        var registry = ComponentRegistry.Default().Add(new ClockComponent()).Add(new StableClock());
        Assert.False(registry.ExpansionIsStable("test-clock"));
        Assert.True(registry.ExpansionIsStable("test-stable"));
        Assert.True(registry.ExpansionIsStable("cupri-button"));
        Assert.False(registry.ExpansionIsStable("cupri-datepicker"));    // reads today's date
        Assert.True(registry.ExpansionIsStable("div"));

        ClockComponent.Tick = 1;
        using var doc = Page(html, new Model(), registry);
        ClockComponent.Tick = 2;
        doc.Refresh();
        ClockComponent.Tick = 3;
        doc.Refresh();
        using (doc.RenderToImage(600, 800)) { }

        var tree = doc.DumpTree(maxDepth: 8);
        output.WriteLine(tree);
        var texts = Texts(doc.Root);
        Assert.Contains("tick 3", texts);                                 // expanded this rebuild
        Assert.DoesNotContain("tick 2", texts);
        Assert.Contains("tick 1", texts);                                 // kept from the first
    }

    [Fact]
    public void Turning_it_off_expands_everything_visible_on_every_rebuild()
    {
        var model = new Model();
        using var doc = Page(ListPage, model);
        doc.ReuseUnchangedMarkup = false;
        doc.Refresh();
        doc.Refresh();
        Assert.Equal(0, doc.LastRebuild.VisibleCarried);
        Assert.True(doc.LastRebuild.VisibleMade > 20);
    }

    private static List<string> Texts(Dom.RenderNode node)
    {
        var all = new List<string>();
        void Walk(Dom.RenderNode n) { if (n.Text is { } t) all.Add(t); foreach (var c in n.Children) Walk(c); }
        Walk(node);
        return all;
    }
}
