using CupriFace.Hosting;
using CupriFace.Paint;
using SkiaSharp;
using Xunit;
using Xunit.Abstractions;

namespace CupriFace.Tests;

/// <summary>
/// <c>CupriApp.SleepWhenIdle</c>: the arithmetic every host shares, and the signal that wakes a host
/// which has stopped looking.
///
/// <para>What these cannot reach is the same thing <see cref="AndroidHostWakeTests"/> cannot: whether
/// a real window's wait actually ends. The harness renders unconditionally, so a host that slept
/// through a wake would pass every test here. That half was checked by running it — a probe posting
/// from another thread into a sleeping GL window and a sleeping SDL window, and reading how long the
/// work waited (0.3 ms, against 1 to 9 ms for the loop that never stops).</para>
/// </summary>
public class IdleSleepTests(ITestOutputHelper output)
{
    [Fact]
    public void An_app_that_has_not_asked_never_sleeps()
    {
        Assert.False(new PlainApp().SleepWhenIdle);     // the default is the loop as it always was
        Assert.Equal(0, IdleWait.Seconds(sleepWhenIdle: false, busy: false));
    }

    [Fact]
    public void A_busy_host_does_not_sleep_and_an_idle_one_sleeps_no_longer_than_the_heartbeat()
    {
        Assert.Equal(0, IdleWait.Seconds(true, busy: true));
        Assert.Equal(IdleWait.HeartbeatSeconds, IdleWait.Seconds(true, busy: false));
        // Never "for ever": a wake the engine forgot to ask for must cost a delay, not the window.
        Assert.Equal(IdleWait.HeartbeatSeconds, IdleWait.Seconds(true, false, double.PositiveInfinity));
    }

    [Fact]
    public void A_deadline_sooner_than_the_heartbeat_shortens_the_sleep_and_one_that_is_due_cancels_it()
    {
        Assert.Equal(0.1, IdleWait.Seconds(true, false, untilNextDeadline: 0.1), 6);
        Assert.Equal(0, IdleWait.Seconds(true, false, untilNextDeadline: 0));
        Assert.Equal(0, IdleWait.Seconds(true, false, untilNextDeadline: -3));       // overdue
        Assert.Equal(0, IdleWait.Seconds(true, false, untilNextDeadline: 0.002));    // not worth entering
        Assert.Equal(0, IdleWait.Seconds(true, false, untilNextDeadline: double.NaN));
    }

    // ---- what wakes a sleeping host ----------------------------------------------------------

    private sealed class PlainApp : CupriApp
    {
        public override string Html => "<body><div style=\"padding:20px\">hello</div></body>";
        public override string Css => "body{margin:0}";
    }

    private sealed class Source(bool ticking) : ISurfaceSource
    {
        public SKImage? CurrentFrame => null;
        public (int W, int H)? NaturalSize => (32, 32);
        public bool Ticking => ticking;
    }

    [Fact]
    public void Posted_work_asks_for_a_frame()
    {
        using var doc = new PlainApp().CreateDocument();
        var asked = 0;
        doc.FrameRequested += () => asked++;

        doc.Post(() => { });

        Assert.Equal(1, asked);
    }

    [Fact]
    public void A_surface_arriving_or_leaving_asks_for_a_frame()
    {
        using var doc = new PlainApp().CreateDocument();
        var asked = 0;
        doc.FrameRequested += () => asked++;

        doc.Surfaces.Register("cam", new Source(ticking: false));
        Assert.Equal(1, asked);
        doc.Surfaces.NotifyFrame();          // a paused source publishing its seek frame
        Assert.Equal(2, asked);
        doc.Surfaces.Unregister("cam");
        Assert.Equal(3, asked);
    }

    /// <summary>A producer that is running already keeps every host drawing, at the host's own
    /// pace. If each of its frames also woke the host, the producer would be setting the frame
    /// rate — on Android, past the app's ceiling.</summary>
    [Fact]
    public void A_ticking_surface_does_not_ask_for_a_frame_per_frame()
    {
        using var doc = new PlainApp().CreateDocument();
        doc.Surfaces.Register("cam", new Source(ticking: true));
        var asked = 0;
        doc.FrameRequested += () => asked++;

        for (var i = 0; i < 5; i++) doc.Surfaces.NotifyFrame();

        Assert.Equal(0, asked);
        Assert.True(doc.ConsumeImageArrived(), "the frames are still reported to a host that polls");
        output.WriteLine("5 frames from a ticking surface: 0 wakes, 1 arrival for the poll");
    }
}
