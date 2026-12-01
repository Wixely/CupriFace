using CupriFace.Dom;
using Xunit;

namespace CupriFace.Tests;

/// <summary>
/// A grid whose cells hold text that wraps at one width and not at another must size its rows
/// for the width it is laid out at NOW — not for whichever width it was laid out at first. A
/// button whose label wrapped to two lines kept the one-line height after a resize, and its
/// second line painted over the border.
/// </summary>
public class GridResizeTests
{
    private const string Html = """
        <div class="actions">
          <button class="btn">Previous</button><button class="btn">Next</button>
          <button class="btn">Mini-player</button><button class="btn">Retry current</button>
          <button class="btn">Back to browsing</button><button class="btn">Pop out</button>
        </div>
        """;

    private const string Css = """
        body { padding: 16px; }
        .actions { display: grid; grid-template-columns: repeat(auto-fit, minmax(160px, 1fr)); gap: 12px; }
        .btn { display: flex; align-items: center; justify-content: center; font-size: 24px;
               padding: 12px 20px; border: 2px solid #c07a3a; }
        """;

    [Theory]
    [InlineData(1024, 768, 412, 915)]
    [InlineData(412, 915, 1024, 768)]
    public void Rows_fit_wrapped_labels_after_a_resize(int w1, int h1, int w2, int h2)
    {
        using var fresh = CupriDocument.Load(Html, Css);
        fresh.Refresh();
        using (fresh.RenderToImage(w2, h2)) { }
        var expected = Heights(fresh);

        using var doc = CupriDocument.Load(Html, Css);
        doc.Refresh();
        using (doc.RenderToImage(w1, h1)) { }
        using (doc.RenderToImage(w2, h2)) { }

        Assert.Equal(expected, Heights(doc));
    }

    // The first layout of a fresh document is the one that was wrong: the grid measured each item
    // before its padding was known, so the label fit on one line in a cell 40px too wide.
    [Fact]
    public void The_first_layout_already_wraps_the_long_label()
    {
        using var doc = CupriDocument.Load(Html, Css);
        doc.Refresh();
        using (doc.RenderToImage(412, 915)) { }

        var h = Heights(doc);
        Assert.True(h[4] > h[0] + 20, $"\"Back to browsing\" is {h[4]}px tall, \"Previous\" {h[0]}px");
        Assert.Equal(h[4], h[5]);   // its row partner stretches to match
    }

    private static float[] Heights(CupriDocument doc) => Buttons(doc.Root).Select(b => b.Height).ToArray();

    private static IEnumerable<RenderNode> Buttons(RenderNode n)
    {
        if (n.Tag == "button") yield return n;
        foreach (var c in n.Children)
            foreach (var b in Buttons(c)) yield return b;
    }
}
