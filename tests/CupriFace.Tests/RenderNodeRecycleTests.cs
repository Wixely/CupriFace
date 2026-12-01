using System.Reflection;
using CupriFace.Components;
using CupriFace.Diagnostics;
using CupriFace.Dom;
using SkiaSharp;
using Xunit;

namespace CupriFace.Tests;

/// <summary>
/// A rebuild recycles the render nodes of DOM nodes it kept (StyleResolver.BuildTree), resetting
/// each to what a new node is. These hold that promise: every field is reset, and a tree built
/// with recycling is the tree built without it.
/// </summary>
public class RenderNodeRecycleTests
{
    // What survives a reset on purpose: the DOM node the render node was made for, and the
    // children list object (emptied).
    private static readonly HashSet<string> Kept = ["Element", "TextSource", "Children"];

    /// <summary>Every field set to something a new node does not have, then reset: each must be
    /// what a new node has. A field added to RenderNode and forgotten in ResetForReuse fails here,
    /// by name.</summary>
    [Fact]
    public void A_reset_node_is_a_new_node_in_every_field()
    {
        var fields = typeof(RenderNode).GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
            .Where(f => !f.IsInitOnly && !Kept.Contains(f.Name)).ToList();
        Assert.True(fields.Count > 40, $"only {fields.Count} fields found — is the reflection wrong?");

        var node = new RenderNode();
        node.Children.Add(new RenderNode());
        foreach (var f in fields) f.SetValue(node, NotDefault(f.FieldType));
        typeof(RenderNode).GetMethod("ResetForReuse", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(node, null);

        var fresh = new RenderNode();
        foreach (var f in fields)
            Assert.True(Equals(f.GetValue(fresh), f.GetValue(node)),
                $"RenderNode.{f.Name} survives ResetForReuse: list it there");
        Assert.Empty(node.Children);
    }

    private static object? NotDefault(Type t)
    {
        if (t == typeof(string)) return "x";
        if (t == typeof(float)) return 7f;
        if (t == typeof(float?)) return 7f;
        if (t == typeof(int)) return 7;
        if (t == typeof(bool)) return true;
        if (t == typeof(RenderNode)) return new RenderNode();
        if (t == typeof(Style.ComputedStyle)) return new Style.ComputedStyle();
        if (t == typeof(List<TextLine>)) return new List<TextLine>();
        if (t == typeof(List<InlineRect>)) return new List<InlineRect>();
        if (t.IsValueType) return Activator.CreateInstance(t);   // a struct we do not know: its default
        return null;
    }

    private sealed class Row { public string Name { get; set; } = ""; public int Count { get; set; } }
    private sealed class Model
    {
        public string Title { get; set; } = "Inbox";
        public List<Row> Rows { get; set; } = Enumerable.Range(0, 30).Select(i => new Row { Name = $"row {i}", Count = i }).ToList();
    }

    private const string Html = """
        <body><h1>{{Title}}</h1><div class="list">
          <div class="row" data-repeat="Rows"><span class="name">{{Name}}</span><cupri-badge>{{Count}}</cupri-badge><cupri-button>Open</cupri-button></div>
        </div></body>
        """;
    private const string Css = ".row{display:flex;align-items:center;gap:8px;padding:4px} .row:nth-child(2n){background:#f4f6fa} .row:first-child{font-weight:bold}";

    /// <summary>A list that changes shape under recycled nodes — a row in at the top moves every
    /// kept row down one, so :nth-child and :first-child match differently on nodes that are
    /// recycled — still comes out as a fresh build does.</summary>
    [Fact]
    public void A_rebuilt_list_with_recycled_rows_is_the_list_a_fresh_build_makes()
    {
        var kept = new Model(); var made = new Model();
        using var a = Load(kept, reuse: true);
        using var b = Load(made, reuse: false);

        foreach (var m in new[] { kept, made })
        {
            m.Rows.Insert(0, new Row { Name = "new", Count = 99 });
            m.Rows[7].Count++;
            m.Title = "Inbox (1)";
        }
        a.Refresh(); b.Refresh();
        Assert.True(a.LastRebuild.VisibleCarried > 0, "nothing was carried, so nothing was recycled");

        using (a.RenderToImage(400, 900, SKColors.White)) { }
        using (b.RenderToImage(400, 900, SKColors.White)) { }
        Assert.Equal(b.DumpTree(maxDepth: 30), a.DumpTree(maxDepth: 30));
        using var ia = a.RenderToImage(400, 900, SKColors.White);
        using var ib = b.RenderToImage(400, 900, SKColors.White);
        Assert.True(ImageDiff.Compare(ia, ib, 0).IsIdentical);
    }

    /// <summary>The rows a rebuild carried over keep their layout: the frame after it skips them,
    /// and still comes out as a fresh build does.</summary>
    [Fact]
    public void Kept_rows_keep_their_layout_and_the_page_is_the_same()
    {
        var kept = new Model(); var made = new Model();
        using var a = Load(kept, reuse: true);
        using var b = Load(made, reuse: false);

        foreach (var m in new[] { kept, made }) m.Rows[7].Count++;   // a badge: a rebuild, one row made
        a.Refresh(); b.Refresh();
        Assert.False(a.LastRebuild.Patched);

        using (a.RenderToImage(400, 900, SKColors.White)) { }
        using (b.RenderToImage(400, 900, SKColors.White)) { }
        Assert.True(a.LastFrame.LayoutsKept >= 20, $"only {a.LastFrame.LayoutsKept} subtrees kept their layout");
        Assert.Equal(0, b.LastFrame.LayoutsKept);
        Assert.Equal(b.DumpTree(maxDepth: 30), a.DumpTree(maxDepth: 30));
        using var ia = a.RenderToImage(400, 900, SKColors.White);
        using var ib = b.RenderToImage(400, 900, SKColors.White);
        Assert.True(ImageDiff.Compare(ia, ib, 0).IsIdentical);
    }

    /// <summary>A window of a different size is a different layout: nothing kept is used.</summary>
    [Fact]
    public void A_resize_after_the_rebuild_keeps_no_layout()
    {
        var model = new Model();
        using var a = Load(model, reuse: true);
        model.Rows[3].Count++;
        a.Refresh();
        using (a.RenderToImage(360, 900, SKColors.White)) { }
        Assert.Equal(0, a.LastFrame.LayoutsKept);
    }

    private static CupriDocument Load(Model model, bool reuse)
    {
        var doc = CupriDocument.Load(Html, Css).UseComponents(ComponentRegistry.Default());
        doc.ReuseUnchangedMarkup = reuse;
        doc.Bind(model);
        using (doc.RenderToImage(400, 900, SKColors.White)) { }
        return doc;
    }
}
