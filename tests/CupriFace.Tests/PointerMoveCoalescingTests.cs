using CupriFace.Hosting;
using CupriFace.Interaction;
using Xunit;

namespace CupriFace.Tests;

/// <summary>
/// <see cref="CupriApp.CoalescePointerMoves"/>: several moves between two frames reach the document
/// as one. The windows' event pumps need a real window, so what is executed here is the two pieces
/// they are built from — <see cref="PointerMoveCoalescer"/> in front of <see cref="DocumentInput"/>,
/// and <see cref="TouchInput.Sample"/> — and the claim each has to keep: the document ends up
/// exactly where it would have with every move delivered, for less work.
/// </summary>
public class PointerMoveCoalescingTests
{
    private sealed class Model { public int Volume { get; set; } = 50; }

    private const string SliderHtml = "<body><cupri-slider min=\"0\" max=\"100\" value=\"{{Volume}}\"></cupri-slider></body>";

    private static (float X, float Y) SliderCentre(TestDoc t)
    {
        var tree = t.Doc.BuildAccessibilityTree(t.Width, t.Height);
        var n = Find(tree, "slider") ?? throw new Xunit.Sdk.XunitException("no slider in tree");
        return (n.Bounds.X + n.Bounds.W / 2, n.Bounds.Y + n.Bounds.H / 2);
    }

    private static CupriFace.Accessibility.AccessibilityNode? Find(CupriFace.Accessibility.AccessibilityNode n, string role)
    {
        if (n.Role == role) return n;
        foreach (var c in n.Children) if (Find(c, role) is { } hit) return hit;
        return null;
    }

    /// <summary>A slider dragged through five moves in one frame: coalesced, the document is
    /// asked once instead of five times — each of which is a rebuild on a slider — and lands on
    /// the same value with the same tree.</summary>
    [Fact]
    public void A_dragged_slider_ends_in_the_same_place_from_one_move_as_from_five()
    {
        (int Volume, string Tree, int Delivered) Drag(bool coalesce)
        {
            var m = new Model();
            using var t = new TestDoc(SliderHtml, "", m, components: true);
            var (x, y) = SliderCentre(t);
            var delivered = 0;
            var moves = new PointerMoveCoalescer((mx, my) => { delivered++; DocumentInput.PointerMove(t.Doc, mx, my); })
            { Enabled = coalesce };

            DocumentInput.PointerDown(t.Doc, x, y, 1);
            for (var i = 1; i <= 5; i++) moves.Move(x + 12 * i, y);    // one frame's worth
            moves.Flush();                                              // the frame
            DocumentInput.PointerUp(t.Doc, x + 60, y);
            t.Layout();
            return (m.Volume, t.Doc.DumpTree(), delivered);
        }

        var every = Drag(coalesce: false);
        var one = Drag(coalesce: true);

        Assert.Equal(5, every.Delivered);
        Assert.Equal(1, one.Delivered);
        Assert.NotEqual(50, one.Volume);                 // it did drag
        Assert.Equal(every.Volume, one.Volume);
        Assert.Equal(every.Tree, one.Tree);
    }

    [Fact]
    public void Off_delivers_every_move_as_it_arrives()
    {
        var seen = new List<(float, float)>();
        var moves = new PointerMoveCoalescer((x, y) => seen.Add((x, y)));

        moves.Move(1, 1);
        moves.Move(2, 2);

        Assert.Equal([(1f, 1f), (2f, 2f)], seen);
        moves.Flush();                                   // nothing held, nothing more delivered
        Assert.Equal(2, seen.Count);
    }

    [Fact]
    public void On_holds_only_the_newest_and_delivers_it_once()
    {
        var seen = new List<(float, float)>();
        var moves = new PointerMoveCoalescer((x, y) => seen.Add((x, y))) { Enabled = true };

        moves.Move(1, 1);
        moves.Move(2, 2);
        moves.Move(3, 3);
        Assert.Empty(seen);                              // held until something needs it

        moves.Flush();
        moves.Flush();                                   // a second flush has nothing to give
        Assert.Equal([(3f, 3f)], seen);
        Assert.Equal(2, moves.Coalesced);
    }

    private const string ScrollCss = ".box{height:100px;overflow:auto;} .pad{height:4000px;}";
    private const string ScrollHtml = """<body><div class="box"><div class="pad">content</div></div></body>""";

    /// <summary>The Android batch: a finger sampled every 4 ms, delivered once per ~16 ms frame.
    /// Coalesced, each batch is three <see cref="TouchInput.Sample"/>s and one
    /// <see cref="TouchInput.Move"/> — and the scroll and the fling that follows it come out the
    /// same as when every sample was a move, because the velocity is read from the same
    /// samples. The finger slows down on purpose, so a velocity taken from the wrong samples
    /// would show.</summary>
    [Fact]
    public void A_fling_from_coalesced_batches_matches_one_from_every_sample()
    {
        float Run(bool coalesce)
        {
            using var t = new TestDoc(ScrollHtml, ScrollCss);
            var touch = new TouchInput(t.Doc);
            var y = 90f;
            var time = 0.0;
            touch.Down(200, y, time);

            var batch = new List<(float Y, double T)>();
            for (var i = 1; i <= 48; i++)
            {
                time += 0.004;
                y -= 3.2f - i * 0.05f;                   // decelerating upward drag
                batch.Add((y, time));
                if (batch.Count < 4) continue;
                if (coalesce)
                {
                    for (var s = 0; s < batch.Count - 1; s++) touch.Sample(200, batch[s].Y, batch[s].T);
                    touch.Move(200, batch[^1].Y, batch[^1].T);
                }
                else
                    foreach (var (sy, st) in batch) touch.Move(200, sy, st);
                batch.Clear();
            }
            touch.Up(200, y, time);
            Assert.True(t.Doc.FlingActive, "the drag should have ended in a fling");

            var now = time;
            for (var i = 0; i < 100_000 && t.Doc.FlingActive; i++) t.Doc.Animate(now += 1.0 / 120);
            return t.Find(n => n.IsScrollable)!.ScrollY;
        }

        var every = Run(coalesce: false);
        var coalesced = Run(coalesce: true);
        Assert.True(every > 150, $"the gesture should travel well past the drag itself, got {every:F1}");
        Assert.Equal(every, coalesced, 0.5f);
    }

    /// <summary>A sample only means something to a gesture that measures velocity. Before the finger
    /// leaves the slop it is still a candidate tap, and a sample must not turn it into a scroll.</summary>
    [Fact]
    public void A_sample_moves_nothing_and_does_not_start_a_scroll()
    {
        using var t = new TestDoc(ScrollHtml, ScrollCss);
        var touch = new TouchInput(t.Doc);
        touch.Down(200, 90, 0.0);
        touch.Sample(200, 20, 0.01);                     // far past the slop, but only a sample
        touch.Up(200, 90, 0.02);

        Assert.Equal(0f, t.Find(n => n.IsScrollable)!.ScrollY);
        Assert.False(t.Doc.FlingActive);
    }
}
