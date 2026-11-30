using CupriFace.Web;
using SkiaSharp;
using Xunit;
using Xunit.Abstractions;

namespace CupriFace.Tests;

/// <summary>
/// The shared web host core, driven headlessly through a recording bridge.
///
/// The browser gate covers touch and IME. It does NOT cover video, the straight-alpha present path,
/// the clipboard, the cursor, the favicon or navigation — and the shared-core refactor (#79) rewrote
/// all of them, the video backend most invasively of all (its state went from static to instance).
/// A gate that would have passed either way is not verification.
///
/// <see cref="WebHostCore"/> and <see cref="IWebBridge"/> are both public and the core has no
/// browser dependency of its own, so the whole host runs here against a fake page — which is faster
/// and more deterministic than driving a real one, and runs on every CI rather than only where a
/// browser is installed.
/// </summary>
[Collection("webhostcore")]      // static host state: these must not interleave
public class WebHostCoreTests(ITestOutputHelper output)
{
    /// <summary>A page that records instead of drawing.</summary>
    private sealed class RecordingBridge : IWebBridge
    {
        public readonly List<string> Calls = [];
        public HostKind Host { get; init; } = HostKind.WebInterpreted;   // what a real Mono bridge says
        public int Presents;
        public nint LastPixels;
        public int LastByteCount, LastWidth, LastHeight;
        public string? Cursor, Favicon, Navigated, ClipboardText, Aria;
        public readonly List<(int Id, string Src)> Opened = [];
        public readonly List<(int Id, double W, double H, bool Visible)> Rects = [];
        public (bool Focused, bool Numeric, bool Multiline, double X, double Y)? TextInput;

        public int LastDamageX, LastDamageY, LastDamageW, LastDamageH;
        public void Present(nint pixels, int byteCount, int width, int height, int dx, int dy, int dw, int dh)
        {
            Presents++; LastPixels = pixels; LastByteCount = byteCount; LastWidth = width; LastHeight = height;
            LastDamageX = dx; LastDamageY = dy; LastDamageW = dw; LastDamageH = dh;
            Calls.Add($"present {width}x{height} damage {dw}x{dh}");
        }
        public void SetCursor(string c) { Cursor = c; Calls.Add($"cursor {c}"); }
        public void Navigate(string href) { Navigated = href; Calls.Add($"navigate {href}"); }
        public void SetFavicon(string uri) { Favicon = uri; Calls.Add("favicon"); }
        public void ClipboardWrite(string text) { ClipboardText = text; Calls.Add("clipboardWrite"); }
        public void ClipboardPaste() => Calls.Add("clipboardPaste");
        /// <summary>What a page does with a read request: remember it. A test answers it by hand,
        /// which is the point — the answer is asynchronous in a browser and the engine must cope with
        /// it arriving later, or not at all.</summary>
        public readonly List<(int FileId, int Token, long Offset, int Length)> DropReads = [];
        public void DropReadRange(int fileId, int token, double offset, int length)
        { DropReads.Add((fileId, token, (long)offset, length)); Calls.Add($"dropRead {fileId} {token} @{offset}+{length}"); }
        public void PublishAria(string html) { Aria = html; Calls.Add("aria"); }
        public void SetTextInput(bool f, bool n, bool m, double x, double y)
        { TextInput = (f, n, m, x, y); Calls.Add($"textInput {f} {x},{y}"); }
        public void WindowCommand(int c) => Calls.Add($"windowCommand {c}");
        public void VideoOpen(int id, string src) { Opened.Add((id, src)); Calls.Add($"videoOpen {id} {src}"); }
        public void VideoOpenBytes(int id, byte[] b) { Opened.Add((id, $"bytes:{b.Length}")); Calls.Add($"videoOpenBytes {id} {b.Length}"); }
        public void VideoClose(int id) => Calls.Add($"videoClose {id}");
        public void VideoPlay(int id) => Calls.Add($"videoPlay {id}");
        public void VideoPause(int id) => Calls.Add($"videoPause {id}");
        public void VideoMuted(int id, bool m) => Calls.Add($"videoMuted {id} {m}");
        public void VideoVolume(int id, double v) => Calls.Add($"videoVolume {id} {v}");
        public void VideoLoop(int id, bool l) => Calls.Add($"videoLoop {id} {l}");
        public void VideoSeek(int id, double s) => Calls.Add($"videoSeek {id} {s}");
        public void UnderlayOpenCanvas(int id, string key) => Calls.Add($"underlayOpenCanvas {id} {key}");
        public void UnderlayClose(int id) => Calls.Add($"underlayClose {id}");
        public void UnderlayRect(int id, double x, double y, double w, double h,
                                 double ct, double cr, double cb, double cl, bool visible, string fit,
                                 double a, double b, double c, double d, double e, double f)
        { Rects.Add((id, w, h, visible)); Calls.Add($"underlayRect {id} {w}x{h} visible={visible}"); }
    }

    /// <summary>A remote source, so Open takes the URL path and hands it to the page directly. The
    /// URL is never fetched here — the page would do that, and the page is a recording fake.</summary>
    private sealed class VideoApp : CupriApp
    {
        public override string Html => """
            <body><div style="padding:8px">
              <cupri-video src="https://example.invalid/clip.webm" muted loop
                           style="width:160px;height:90px"></cupri-video>
            </div></body>
            """;
        public override string Css => "body{margin:0}";
    }

    /// <summary>A local source, which resolves through the same pipeline images use and reaches the
    /// page as BYTES — the other half of Open, and the half an app's embedded clip takes.</summary>
    private sealed class EmbeddedVideoApp : CupriApp
    {
        public override string Html => $$"""
            <body><div style="padding:8px">
              <cupri-video src="{{FixturePath}}" muted style="width:160px;height:90px"></cupri-video>
            </div></body>
            """;
        public override string Css => "body{margin:0}";
        internal static string FixturePath =
            Path.Combine(AppContext.BaseDirectory, "fixtures", "demo.webm").Replace("\\", "/");
    }

    /// <summary>An editable field with known content, for the paths that need a real selection.</summary>
    private sealed class FieldApp : CupriApp
    {
        private sealed class M { public string Name { get; set; } = "hello"; }
        private readonly M _m = new();
        public override object Model => _m;
        public override string Html =>
            "<body><cupri-textfield value=\"{{Name}}\"></cupri-textfield></body>";
        public override string Css => "body{margin:0}";
    }

    private sealed class PlainApp : CupriApp
    {
        public override string Html => "<body><div style=\"padding:20px\">hello</div></body>";
        public override string Css => "body{margin:0;background:#fff}";
    }

    private sealed class ToggleModel { public bool Dark { get; set; } }

    /// <summary>A switch whose knob slides — the transition is the point: a toggle animates, and the
    /// settled frame after it is pixel-identical to the last animated one.</summary>
    private sealed class ToggleApp : CupriApp
    {
        public readonly ToggleModel M = new();
        public override object Model => M;
        public override string Html => "<body><cupri-switch checked=\"{{Dark}}\">Dark mode</cupri-switch></body>";
        public override string Css => "body{margin:0;background:#fff}";
    }

    /// <summary>Fits an authored design to whatever canvas it gets, which is what puts a real app on
    /// a fractional scale — and what #99 measured. Scale is settable per instance so one test can
    /// walk the reporter's table.</summary>
    private sealed class ScaledApp(float scale) : CupriApp
    {
        public override string Html =>
            "<body style=\"margin:0\">" +
            "<h1 style=\"margin:0;padding:8px\">Heading</h1>" +
            "<div class='hand' style=\"height:60px\">hover me</div>" +
            "<p style=\"padding:8px\">tail</p></body>";
        public override string Css => "body{background:#fff}.hand{background:#e8eef7}.hand:hover{background:#b9c8de}";
        public override PresentInfo Present(float w, float h) => new(w / scale, h / scale, scale);
    }

    /// <summary>Animates for ever, so a test measures the DRIVE rather than a document that settles
    /// and stops asking. A spinner is the realistic shape of this: something is always moving.</summary>
    private sealed class AnimatingApp : CupriApp
    {
        public float? Fps;
        public override float MaxFrameRate => Fps ?? base.MaxFrameRate;
        public override string Html => "<body style=\"margin:0\"><div class='spin'>x</div></body>";
        public override string Css =>
            "body{background:#fff}" +
            "@keyframes spin{from{opacity:0.2}to{opacity:1}}" +
            ".spin{animation:spin 1s linear infinite;width:50px;height:50px;background:#333}";
    }

    /// <summary>Records the size it was asked to present into, so a test can assert what SPACE the
    /// app was addressed in — the whole question in #218.</summary>
    private sealed class ProbeApp(float scale = 1f) : CupriApp
    {
        public float LastW, LastH;
        public float? Cap;
        public float? Fps;
        public override float MaxDevicePixelRatio => Cap ?? base.MaxDevicePixelRatio;
        public override float MaxFrameRate => Fps ?? base.MaxFrameRate;
        public override string Html => "<body style=\"margin:0\"><p style=\"padding:8px\">text</p></body>";
        public override string Css => "body{background:#fff}";
        public override PresentInfo Present(float w, float h)
        {
            LastW = w; LastH = h;
            return new(w / scale, h / scale, scale);
        }
    }

    /// <summary>The canvas is sized in DEVICE pixels; the app is asked in CSS pixels. Before #218 the
    /// buffer was sized in CSS pixels and the compositor stretched it, so text was soft on every
    /// HiDPI display and softer the more the page was zoomed — browser zoom raises
    /// <c>devicePixelRatio</c> while <c>clientWidth</c> stays put.
    ///
    /// <para>The assertion that matters is the pair: the app must still be addressed at 300x200 (or
    /// its layout changes under it, and <c>@media</c> sees the wrong width), while the buffer that
    /// reaches the page is the full 600x400.</para>
    /// </summary>
    [Fact]
    public void A_HiDPI_canvas_is_painted_at_device_pixels_and_laid_out_at_CSS_pixels()
    {
        var app = new ProbeApp();
        var js = Boot(app);

        Assert.True(WebHostCore.Tick(600, 400, 2f, 16), "the first tick must paint");

        Assert.Equal(300f, app.LastW);          // CSS pixels — the app's space, unchanged by the panel
        Assert.Equal(200f, app.LastH);
        Assert.Equal(600, js.LastWidth);        // device pixels — the buffer the page gets
        Assert.Equal(400, js.LastHeight);
        Assert.Equal(600 * 400 * 4, js.LastByteCount);
    }

    /// <summary>D and P compose to T, and are not applied twice. An app that zooms itself 2x on a 2x
    /// panel paints at 4x — and is still asked to present into the CSS size of its canvas, because
    /// its own zoom changes the viewport it lays out at, not the size of the window.</summary>
    [Fact]
    public void The_app_scale_and_the_device_ratio_compose_rather_than_collide()
    {
        var app = new ProbeApp(2f);
        var js = Boot(app);

        Assert.True(WebHostCore.Tick(600, 400, 2f, 16));

        Assert.Equal(300f, app.LastW);          // still the CSS client size, NOT divided by its own scale
        Assert.Equal(600, js.LastWidth);        // still the device buffer
    }

    /// <summary>A window dragged to a monitor with a different scale factor changes
    /// <c>devicePixelRatio</c> without changing the canvas's CSS box — and, if the page keeps its
    /// backing store in step, without changing the pixel count either. A host that only watched the
    /// pixel count would keep painting at the old ratio until something else dirtied it.</summary>
    [Fact]
    public void A_changed_device_ratio_repaints_even_when_the_pixel_size_does_not()
    {
        var app = new ProbeApp();
        var js = Boot(app);

        Assert.True(WebHostCore.Tick(600, 400, 2f, 16));
        Assert.False(WebHostCore.Tick(600, 400, 2f, 32), "nothing changed, so nothing should repaint");

        Assert.True(WebHostCore.Tick(600, 400, 1f, 48), "the ratio changed, so it must repaint");
        Assert.Equal(600f, app.LastW);          // same buffer, half the ratio → twice the CSS size
    }

    /// <summary>A nonsense ratio is a bad reading, not a display. Zero would divide the client size
    /// to infinity and lay the document out at nothing.</summary>
    [Theory]
    [InlineData(0f)]
    [InlineData(-1f)]
    [InlineData(float.NaN)]
    public void A_nonsense_device_ratio_falls_back_to_one(float dpr)
    {
        var app = new ProbeApp();
        var js = Boot(app);

        Assert.True(WebHostCore.Tick(600, 400, dpr, 16));

        Assert.Equal(600f, app.LastW);
        Assert.Equal(600, js.LastWidth);
    }

    /// <summary>Ctrl+wheel is the zoom chord in every browser, and both web hosts swallowed it: the
    /// page called preventDefault unconditionally and passed the notch on as a plain wheel, so it
    /// neither zoomed the app nor zoomed the browser — it scrolled (#219). The host answers whether
    /// it took the event, which is the only way the page can decide about preventDefault; a page
    /// listener cannot un-cancel after the fact.</summary>
    [Fact]
    public void Ctrl_wheel_zooms_the_document_rather_than_scrolling_it()
    {
        var js = Boot(new ProbeApp());
        WebHostCore.Tick(300, 200, 1f, 16);
        var doc = WebHostCore.Document;
        doc.PageZoomEnabled = true;
        var before = doc.Zoom;

        Assert.True(WebHostCore.Wheel(10, 10, -120, ctrl: true), "the host must claim the chord");
        Assert.True(doc.Zoom > before, "Ctrl+wheel up must zoom in");

        var zoomedIn = doc.Zoom;
        Assert.True(WebHostCore.Wheel(10, 10, 120, ctrl: true));
        Assert.True(doc.Zoom < zoomedIn, "Ctrl+wheel down must zoom out");
    }

    /// <summary>A plain wheel still scrolls, and is still ours — the page must keep cancelling it, or
    /// the browser scrolls the document out from under a canvas that just handled the gesture.</summary>
    [Fact]
    public void A_plain_wheel_is_still_claimed_and_does_not_zoom()
    {
        var js = Boot(new ProbeApp());
        WebHostCore.Tick(300, 200, 1f, 16);
        var doc = WebHostCore.Document;
        doc.PageZoomEnabled = true;
        var before = doc.Zoom;

        Assert.True(WebHostCore.Wheel(10, 10, -120, ctrl: false), "a plain wheel is the host's");
        Assert.Equal(before, doc.Zoom);
    }

    /// <summary>An app that has turned page zoom off is not asking for the chord either. Refusing it
    /// hands the gesture back to the browser, which then zooms the page — the behaviour a user gets
    /// everywhere else — instead of the host eating it and doing nothing.</summary>
    [Fact]
    public void An_app_without_page_zoom_hands_the_chord_back_to_the_browser()
    {
        var js = Boot(new ProbeApp());
        WebHostCore.Tick(300, 200, 1f, 16);
        var doc = WebHostCore.Document;
        doc.PageZoomEnabled = false;

        Assert.False(WebHostCore.Wheel(10, 10, -120, ctrl: true),
            "an unhandled chord must not be claimed, or the page cancels it for nothing");
    }

    /// <summary>The ratio is capped, and 2 is the default. Uncapped, a phone reporting 2.625 asks
    /// for 6.9x the pixels of a 1x buffer — which the browser gate measured as the Mono host's fling
    /// stopping dead, because an interpreted engine could not paint a phone-scale canvas fast enough
    /// for momentum to run. Nobody can see the difference between 2x and 2.625x at arm's length;
    /// everybody can see the animation not happening.</summary>
    [Fact]
    public void The_device_ratio_is_capped_so_a_dense_phone_does_not_cost_seven_times_the_pixels()
    {
        var app = new ProbeApp();
        var js = Boot(app);

        Assert.Equal(2f, WebHostCore.MaxDevicePixelRatio);

        // The page sizes the backing store with the same cap, so this is what it would send.
        Assert.True(WebHostCore.Tick(824, 1678, 2.625f, 16));
        Assert.Equal(412f, app.LastW);          // still the CSS size the app lays out at
        Assert.Equal(839f, app.LastH);
    }

    /// <summary>An app that wants more can have it — a poster or a screenshot tool is not spending
    /// its frame budget on momentum.</summary>
    [Fact]
    public void An_app_can_raise_or_lower_the_ceiling()
    {
        var app = new ProbeApp { Cap = 3f };
        var js = Boot(app);
        Assert.Equal(3f, WebHostCore.MaxDevicePixelRatio);

        var low = new ProbeApp { Cap = 1f };
        Boot(low);
        Assert.Equal(1f, WebHostCore.MaxDevicePixelRatio);
    }

    /// <summary>A nonsense ceiling is a bad value, not an instruction: 0 would size the canvas to
    /// nothing. Clamped the same way a nonsense ratio is.</summary>
    [Fact]
    public void A_nonsense_ceiling_is_clamped_rather_than_obeyed()
    {
        Boot(new ProbeApp { Cap = 0f });
        Assert.Equal(1f, WebHostCore.MaxDevicePixelRatio);
    }

    /// <summary>The cap is applied on the way in as well as in the page, so a stale or hand-written
    /// page cannot ask for a scale the app refused.</summary>
    [Fact]
    public void A_page_asking_for_more_than_the_ceiling_is_clamped_by_the_host()
    {
        var app = new ProbeApp();
        var js = Boot(app);

        // A page that ignored the cap: full-ratio buffer, full-ratio claim.
        Assert.True(WebHostCore.Tick(1082, 2202, 2.625f, 16));

        // The host paints at 2, so it addresses the app as though the buffer were a 2x one.
        Assert.Equal(1082f / 2f, app.LastW);
        Assert.Equal(2202f / 2f, app.LastH);
    }

    /// <summary>An ANIMATING document repaints at the app's ceiling, not at whatever rate the host
    /// is asked to tick. The web hosts used to carry a hard-coded ~30 fps gate that neither other
    /// host had and no caller could change; on NativeAOT, whose painted frames measure ~7.5 ms, that
    /// held it to about a quarter of what it could draw.</summary>
    [Fact]
    public void A_continuous_animation_repaints_at_the_apps_ceiling()
    {
        var app = new AnimatingApp { Fps = 100f };          // 100 fps => one frame per 10 ms
        var js = Boot(app);

        Assert.True(WebHostCore.Tick(300, 200, 1f, 0), "the first frame must paint");
        var after = js.Presents;

        // Twenty ticks one millisecond apart: 20 ms of wall clock, so two frames are due.
        for (var t = 1; t <= 20; t++) WebHostCore.Tick(300, 200, 1f, t);
        var painted = js.Presents - after;

        Assert.InRange(painted, 1, 3);
    }

    /// <summary>The same document, uncapped, paints every tick it is offered. This is the half that
    /// matters for the fast host: the ceiling must be a CHOICE, not a floor built into the loop.</summary>
    [Fact]
    public void An_uncapped_app_paints_every_frame_it_is_offered()
    {
        var app = new AnimatingApp { Fps = 0f };             // 0 => no ceiling
        var js = Boot(app);

        Assert.True(WebHostCore.Tick(300, 200, 1f, 0));
        var after = js.Presents;

        for (var t = 1; t <= 20; t++) WebHostCore.Tick(300, 200, 1f, t);

        Assert.True(js.Presents - after >= 15,
            $"uncapped should paint nearly every tick, painted {js.Presents - after} of 20");
    }

    /// <summary>INPUT IS NEVER THROTTLED. A ceiling that made a click wait for the frame budget
    /// would be a ceiling that makes the app feel broken; only the animation drive is gated.</summary>
    [Fact]
    public void Input_repaints_immediately_however_low_the_ceiling()
    {
        var app = new AnimatingApp { Fps = 1f };             // one frame per second: brutal
        var js = Boot(app);

        Assert.True(WebHostCore.Tick(300, 200, 1f, 0));
        var after = js.Presents;

        // Well inside the 1000 ms budget, so the animation drive is certainly gated.
        WebHostCore.MarkDirty();
        Assert.True(WebHostCore.Tick(300, 200, 1f, 5), "a dirty document must paint regardless of the ceiling");
        Assert.Equal(after + 1, js.Presents);
    }

    // ---- the GPU renderer -----------------------------------------------------------------------
    // WebGlTarget needs a browser; everything the host does AROUND it does not. A CPU surface stands
    // in for the canvas, and can be "lost" the way a WebGL context is: emptied, and marked fresh.

    private sealed class FakeGpu : IWebGpuTarget
    {
        public SKSurface? Surface;
        public bool Available = true;
        public int Ends;
        public string? Failure { get; set; }
        public string Name => "fake GPU";
        public Exception? ThrowOnBegin;
        private int _w, _h;
        private bool _fresh = true;

        public SKSurface? Begin(int width, int height, out bool fresh)
        {
            fresh = false;
            if (ThrowOnBegin is { } ex) throw ex;
            if (!Available || Failure is not null) return null;
            if (Surface is null || width != _w || height != _h)
            {
                Surface?.Dispose();
                Surface = SKSurface.Create(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Premul));
                (_w, _h, _fresh) = (width, height, true);
            }
            fresh = _fresh;
            _fresh = false;
            return Surface;
        }

        public void End() => Ends++;

        /// <summary>What a lost-then-restored context leaves: a canvas with nothing on it.</summary>
        public void LoseAndRestore() { Surface!.Canvas.Clear(SKColors.Transparent); _fresh = true; }

        public SKColor Pixel(int x, int y)
        {
            using var img = Surface!.Snapshot();
            using var bmp = SKBitmap.FromImage(img);
            return bmp.GetPixel(x, y);
        }
    }

    [Fact]
    public void On_the_GPU_the_frame_is_drawn_into_the_canvas_and_nothing_is_presented()
    {
        var js = Boot(new PlainApp());
        var gpu = new FakeGpu();
        WebHostCore.UseGpu(gpu);
        try
        {
            Assert.True(WebHostCore.Tick(300, 200, 1f, 16), "the first tick must paint");
            Assert.Equal(0, js.Presents);                       // the browser composites the canvas itself
            Assert.Equal(1, gpu.Ends);                          // …once the frame has been sent
            Assert.Equal(SKColors.White, gpu.Pixel(290, 190));  // the page's background, drawn there
            Assert.NotNull(js.Aria);                            // the mirror does not depend on the renderer

            Assert.False(WebHostCore.Tick(300, 200, 1f, 32), "nothing changed, so nothing should repaint");
            Assert.Equal(1, gpu.Ends);
        }
        finally { WebHostCore.UseGpu(null); }

        // And back: the bitmap path presents again.
        Assert.True(WebHostCore.Tick(300, 200, 1f, 48));
        Assert.Equal(1, js.Presents);
    }

    /// <summary>The engine repaints only what changed, which assumes the canvas still holds the last
    /// frame. A restored WebGL context holds nothing, so a hover after a restore must repaint the
    /// whole page — or the page is one highlighted row on an empty canvas.</summary>
    [Fact]
    public void A_restored_context_is_repainted_in_full_not_just_the_damage()
    {
        Boot(new ScaledApp(1f));
        var gpu = new FakeGpu();
        WebHostCore.UseGpu(gpu);
        try
        {
            Assert.True(WebHostCore.Tick(300, 200, 1f, 16));

            gpu.Available = false;                              // lost: nothing to draw on
            WebHostCore.MarkDirty();
            Assert.False(WebHostCore.Tick(300, 200, 1f, 32), "a lost context paints nothing");
            Assert.Equal(1, gpu.Ends);

            gpu.Available = true;
            gpu.LoseAndRestore();
            WebHostCore.PointerMove(30, 70);                    // over .hand: a small damage rect
            Assert.True(WebHostCore.Tick(300, 200, 1f, 48));
            Assert.Equal(SKColors.White, gpu.Pixel(290, 4));    // far from the hover: repainted anyway
        }
        finally { WebHostCore.UseGpu(null); }
    }

    /// <summary>GPU first, the CPU whenever the GPU cannot: a target that fails for good ends the
    /// GPU path inside the frame, the host is told once so the page can swap its canvas, the next
    /// frame is drawn on the CPU in full, and the document says why.</summary>
    [Fact]
    public void A_GPU_that_fails_for_good_falls_back_to_the_CPU_and_says_why()
    {
        var js = Boot(new PlainApp());
        var gpu = new FakeGpu();
        WebHostCore.UseGpu(gpu);
        try
        {
            Assert.True(WebHostCore.Tick(300, 200, 1f, 16));
            Assert.Equal(RendererKind.Gpu, WebHostCore.Document.Renderer.Kind);

            gpu.Failure = "the surface could not be made";
            WebHostCore.MarkDirty();
            Assert.False(WebHostCore.Tick(300, 200, 1f, 32), "the failing frame draws nothing");
            Assert.Equal("the surface could not be made", WebHostCore.TakeGpuFallback());
            Assert.Null(WebHostCore.TakeGpuFallback());               // once
            Assert.False(WebHostCore.UsingGpu);

            Assert.True(WebHostCore.Tick(300, 200, 1f, 48), "the next frame is drawn on the CPU");
            Assert.Equal(1, js.Presents);
            Assert.Equal(300, js.LastDamageW);                        // in full: nothing carried over
            Assert.Equal(200, js.LastDamageH);

            var doc = WebHostCore.Document;
            Assert.Equal(RendererKind.Cpu, doc.Renderer.Kind);
            Assert.Equal("the surface could not be made", doc.Renderer.Reason);
            Assert.Equal([RendererKind.Gpu, RendererKind.Cpu], doc.RendererHistory.Select(r => r.Kind));
            Assert.Contains("\"reason\":\"the surface could not be made\"", WebHostCore.RendererStateJson());
        }
        finally { WebHostCore.UseGpu(null); }
    }

    [Fact]
    public void A_GPU_frame_that_throws_falls_back_to_the_CPU()
    {
        var js = Boot(new PlainApp());
        var gpu = new FakeGpu { ThrowOnBegin = new InvalidOperationException("GL said no") };
        WebHostCore.UseGpu(gpu);
        try
        {
            Assert.False(WebHostCore.Tick(300, 200, 1f, 16));
            Assert.Contains("GL said no", WebHostCore.TakeGpuFallback());
            Assert.True(WebHostCore.Tick(300, 200, 1f, 32));
            Assert.Equal(1, js.Presents);
            Assert.Contains("GL said no", WebHostCore.Document.Renderer.Reason);
        }
        finally { WebHostCore.UseGpu(null); }
    }

    /// <summary>A lost context is a pause, not a failure: no frames, no fallback, and the GPU path
    /// resumes when the target can draw again.</summary>
    [Fact]
    public void A_lost_context_pauses_without_falling_back()
    {
        Boot(new PlainApp());
        var gpu = new FakeGpu();
        WebHostCore.UseGpu(gpu);
        try
        {
            Assert.True(WebHostCore.Tick(300, 200, 1f, 16));
            gpu.Available = false;
            WebHostCore.MarkDirty();
            Assert.False(WebHostCore.Tick(300, 200, 1f, 32));
            Assert.Null(WebHostCore.TakeGpuFallback());
            Assert.True(WebHostCore.UsingGpu);
        }
        finally { WebHostCore.UseGpu(null); }
    }

    /// <summary>A host that says nothing still leaves an answer: the first frame reports what it drew
    /// with. (The Mono host says more — that it has no GPU path — and the NativeAOT host reports
    /// before its first frame.)</summary>
    [Fact]
    public void The_first_frame_reports_the_renderer_when_the_host_has_not()
    {
        Boot(new PlainApp());
        Assert.Equal(RendererKind.Unknown, WebHostCore.Document.Renderer.Kind);
        Assert.True(WebHostCore.Tick(300, 200, 1f, 16));
        Assert.Equal(RendererKind.Cpu, WebHostCore.Document.Renderer.Kind);
        Assert.Equal(WebHostCore.CpuRendererName, WebHostCore.Document.Renderer.Name);
    }

    private static RecordingBridge Boot(CupriApp app) => Boot(app, HostKind.WebInterpreted);

    private static RecordingBridge Boot(CupriApp app, HostKind host)
    {
        var bridge = new RecordingBridge { Host = host };
        WebHostCore.Init(app, null, bridge);
        return bridge;
    }

    // ---- per-device ceilings (#227) -------------------------------------------------------------

    /// <summary>An app that branches on the device, for the per-host case #227 asked about: the
    /// compiled-wasm host measured safe at a ratio of 3, the interpreted one dropped two frames at
    /// 2.625.</summary>
    private sealed class PerDeviceApp : CupriApp
    {
        public override string Html => "<body style='margin:0'><p>text</p></body>";
        public override string Css => "body{background:#fff}";
        public override float MaxDevicePixelRatioFor(DeviceProfile d) => d.Host switch
        {
            HostKind.WebCompiled => 3f,
            HostKind.WebInterpreted => 1.5f,
            _ => base.MaxDevicePixelRatioFor(d),
        };
        public override float MaxFrameRateFor(DeviceProfile d) =>
            d.Megapixels > 1f ? 30f : base.MaxFrameRateFor(d);
    }

    /// <summary>Branches on the pixel count, which is the other half of "per device".</summary>
    private sealed class ByAreaApp : CupriApp
    {
        public override string Html => "<body style='margin:0'><p>text</p></body>";
        public override string Css => "body{background:#fff}";
        public override float MaxDevicePixelRatioFor(DeviceProfile d) => d.Megapixels > 4f ? 1f : 3f;
    }

    private sealed class SillyApp : CupriApp
    {
        public override string Html => "<body style='margin:0'><p>text</p></body>";
        public override string Css => "body{background:#fff}";
        public override float MaxDevicePixelRatioFor(DeviceProfile d) => 0f;
    }

    /// <summary>THE DEFAULT IS THE SAME EVERYWHERE, which is the decision #227 actually records. The
    /// two web hosts have very different frame budgets and it would have been easy to ship them
    /// different ceilings; the same app looking sharper on one runtime than the other is a divergence
    /// nobody asked for, so the engine ships one number and hands over the choice instead.</summary>
    [Theory]
    [InlineData(HostKind.WebInterpreted)]
    [InlineData(HostKind.WebCompiled)]
    [InlineData(HostKind.Unknown)]
    public void The_default_ceiling_does_not_depend_on_which_host_is_asking(HostKind host)
    {
        Boot(new ProbeApp(), host);
        Assert.Equal(2f, WebHostCore.MaxDevicePixelRatioFor(2.625, 412, 839));
        Assert.Equal(2f, WebHostCore.MaxDevicePixelRatioFor(3.0, 1440, 900));
    }

    /// <summary>...and an app that HAS measured its own document can say so per host. This is the
    /// answer to #227 rather than a different default: the engine cannot know a caller's document,
    /// and the caller cannot learn which host it was compiled against any other way.</summary>
    [Fact]
    public void An_app_can_set_a_different_ceiling_per_host()
    {
        Boot(new PerDeviceApp(), HostKind.WebCompiled);
        Assert.Equal(3f, WebHostCore.MaxDevicePixelRatioFor(2.625, 412, 839));

        Boot(new PerDeviceApp(), HostKind.WebInterpreted);
        Assert.Equal(1.5f, WebHostCore.MaxDevicePixelRatioFor(2.625, 412, 839));
    }

    /// <summary>The ceiling the PAGE is told and the ceiling the HOST applies are the same function,
    /// so a per-device answer cannot leave the backing store and the paint scale disagreeing — which
    /// is the original #218 bug (draw small into a large buffer, let the compositor stretch it) with
    /// a new way in.</summary>
    [Fact]
    public void A_per_device_ceiling_is_applied_on_the_way_in_too_not_just_offered_to_the_page()
    {
        var app = new ProbeApp { Cap = 1.5f };
        Boot(app, HostKind.WebInterpreted);

        // A page that sized at 1.5 as it was told: 412x840 CSS at 1.5 = 618x1260 device pixels.
        // Both axes divide exactly, so the CSS size comes back without a rounding step to argue about.
        Assert.True(WebHostCore.Tick(618, 1260, 1.5f, 16));
        Assert.Equal(412f, app.LastW);
        Assert.Equal(840f, app.LastH);
    }

    /// <summary>The profile carries the DEVICE PIXEL COUNT, not just the host, because that is what
    /// frame cost actually tracks — a ratio costs its square. An app can spend its budget on the
    /// screens that can afford it without enumerating devices.</summary>
    [Fact]
    public void A_ceiling_can_depend_on_the_pixel_count_rather_than_the_host()
    {
        var app = new PerDeviceApp();
        Boot(app, HostKind.WebCompiled);
        Assert.True(WebHostCore.Tick(824, 1678, 2f, 16), "the first frame must paint");

        // Asserted on the app's own arithmetic rather than inferred from a paint count: what this
        // test is about is the PROFILE reaching the app, and a frame tally would also pass if the
        // threshold were read off something else.
        Assert.Equal(120f, app.MaxFrameRateFor(new DeviceProfile(HostKind.WebCompiled, 1f, 800, 600)));
        Assert.Equal(30f, app.MaxFrameRateFor(new DeviceProfile(HostKind.WebCompiled, 2f, 800, 600)));
    }

    /// <summary>The page re-asks on every sizing rather than caching a boot-time answer, so the two
    /// facts a per-device ceiling depends on — the ratio and the CSS box — are the live ones. A window
    /// dragged to another monitor changes the first without touching the second.</summary>
    [Fact]
    public void The_ceiling_is_recomputed_for_each_device_it_is_asked_about()
    {
        Boot(new ByAreaApp(), HostKind.WebCompiled);

        // Same host, same app, two displays. 300x300 at 3 is 0.81 MP; 1440x900 at 3 is 11.7 MP.
        Assert.Equal(3f, WebHostCore.MaxDevicePixelRatioFor(3.0, 300, 300));
        Assert.Equal(1f, WebHostCore.MaxDevicePixelRatioFor(3.0, 1440, 900));
    }

    /// <summary>A nonsense per-device answer is clamped exactly like a nonsense property, because the
    /// override is a new way to produce the same bad number — and 0 would size the canvas to
    /// nothing.</summary>
    [Fact]
    public void A_nonsense_per_device_ceiling_is_clamped_rather_than_obeyed()
    {
        Boot(new SillyApp(), HostKind.WebCompiled);
        Assert.Equal(1f, WebHostCore.MaxDevicePixelRatioFor(2.625, 412, 839));
    }

    [Fact]
    public void The_host_paints_a_frame_and_mirrors_it_for_screen_readers()
    {
        var js = Boot(new PlainApp());
        Assert.True(WebHostCore.Tick(300, 200, 1f, 16), "the first tick must paint");

        Assert.Equal(1, js.Presents);
        Assert.Equal(300, js.LastWidth);
        Assert.Equal(200, js.LastHeight);
        // A real buffer in memory, sized for RGBA8888 — not a null handed over by a broken bridge.
        Assert.NotEqual(nint.Zero, js.LastPixels);
        Assert.Equal(300 * 200 * 4, js.LastByteCount);
        Assert.False(string.IsNullOrEmpty(js.Aria), "the ARIA mirror must be published on an input-driven frame");

        // Render-on-demand: an unchanged frame paints nothing at all.
        Assert.False(WebHostCore.Tick(300, 200, 1f, 32), "an idle tick must not paint");
        Assert.Equal(1, js.Presents);
    }

    /// <summary>The mirror follows the DOCUMENT, not the pixels and not the frame count.
    ///
    /// <para>Not the pixels: the frame after an animation ends is usually identical to the last
    /// animated one (the transition already painted its end state), and that settled frame is the
    /// one the mirror is published on — returning early on "identical" skipped it. Measured in the
    /// browser gate: a dark-mode toggle from a screen reader flipped the model, animated the theme,
    /// and the mirror never said so. <c>Activating_a_node_by_path…</c> below is that case end to
    /// end.</para>
    ///
    /// <para>Not the frame count either: a frame the host painted with nothing in the document
    /// having moved used to rebuild the tree, serialise it and hand the page a string identical to
    /// the last one, every time. That is what this pins — and that a change which presents no
    /// pixels still gets its mirror.</para></summary>
    [Fact]
    public void The_mirror_is_republished_when_the_document_changes_not_when_a_frame_is_painted()
    {
        var js = Boot(new PlainApp());
        Assert.True(WebHostCore.Tick(300, 200, 1f, 16));
        var arias = js.Calls.Count(c => c == "aria");

        WebHostCore.MarkDirty();
        Assert.False(WebHostCore.Tick(300, 200, 1f, 32), "nothing changed, so nothing should be presented");
        Assert.Equal(1, js.Presents);
        Assert.Equal(arias, js.Calls.Count(c => c == "aria"));

        // The document moved on (a rebuild), though it draws the same pixels: nothing to present,
        // and a mirror to publish all the same.
        WebHostCore.Document.Refresh();
        WebHostCore.MarkDirty();
        Assert.False(WebHostCore.Tick(300, 200, 1f, 48), "the same pixels, so nothing should be presented");
        Assert.Equal(arias + 1, js.Calls.Count(c => c == "aria"));
    }

    /// <summary>The overlay's way back in (#133): an activation by path — what the page sends when a
    /// screen reader clicks a mirror node — operates the control, and the mirror published after
    /// the toggle's animation has settled shows the new state.</summary>
    [Fact]
    public void Activating_a_node_by_path_operates_it_and_the_settled_mirror_shows_it()
    {
        var app = new ToggleApp();
        var js = Boot(app);
        WebHostCore.Tick(300, 200, 1f, 16);
        var path = System.Text.RegularExpressions.Regex.Match(js.Aria!, "role=\"switch\"[^>]*data-path=\"([^\"]+)\"").Groups[1].Value;
        Assert.NotEmpty(path);
        Assert.Contains("aria-checked=\"false\"", js.Aria);

        WebHostCore.AccessibilityActivate(path);
        Assert.True(app.M.Dark, "the switch should have toggled through the model");
        // Run the frame loop through the knob's transition and past it, on the host's own clock.
        for (var t = 32; t < 3000; t += 16) WebHostCore.Tick(300, 200, 1f, t);
        output.WriteLine(js.Aria);
        Assert.Contains("aria-checked=\"true\"", js.Aria);
        Assert.Contains("data-focused=\"true\"", js.Aria);   // and focus followed the activation
    }

    /// <summary>The path the touch gate never reaches: a &lt;cupri-video&gt; must reach the page as
    /// an open request, and then be positioned every painted frame.</summary>
    [Fact]
    public void A_video_element_is_opened_and_kept_glued_to_its_box()
    {
        var js = Boot(new VideoApp());
        WebHostCore.Tick(320, 240, 1f, 16);

        Assert.True(js.Opened.Count > 0,
            "no video was opened — the backend never reached the bridge. Calls: " + string.Join(", ", js.Calls));
        output.WriteLine("opened: " + string.Join(", ", js.Opened.Select(o => $"{o.Id}:{o.Src}")));

        // SyncRects runs in the same painted frame as the blit, so the hole and the element cannot
        // shear apart. A rect with a real size proves the whole chain ran.
        Assert.True(js.Rects.Count > 0, "the video was never positioned. Calls: " + string.Join(", ", js.Calls));
        var last = js.Rects[^1];
        output.WriteLine($"last rect: {last.W}x{last.H} visible={last.Visible}");
        Assert.True(last.W > 0 && last.H > 0, $"the video was sized to nothing ({last.W}x{last.H})");
    }

    /// <summary>The generalised underlay: a surface that reports <c>UnderlayElement == "canvas"</c>
    /// must get an element created for it and then be kept glued to its box, through exactly the
    /// machinery a video uses. This is the seam a WebGL viewport needs, and it exists because the
    /// web host has no GPU context to hand a renderer — the browser composites instead.</summary>
    [Fact]
    public void A_canvas_underlay_is_created_and_kept_glued_to_its_box()
    {
        var js = Boot(new CanvasUnderlayApp());
        WebHostCore.Tick(320, 240, 1f, 16);

        Assert.Contains(js.Calls, c => c.StartsWith("underlayOpenCanvas"));
        Assert.True(js.Rects.Count > 0,
            "the canvas underlay was never positioned. Calls: " + string.Join(", ", js.Calls));
        var last = js.Rects[^1];
        output.WriteLine($"last rect: {last.W}x{last.H} visible={last.Visible}");
        Assert.True(last.W > 0 && last.H > 0, $"the underlay was sized to nothing ({last.W}x{last.H})");

        // Created ONCE, however many frames are painted — a canvas recreated per frame would flicker
        // and leak elements.
        WebHostCore.Tick(320, 240, 1f, 32);
        WebHostCore.Tick(320, 240, 1f, 48);
        Assert.Equal(1, js.Calls.Count(c => c.StartsWith("underlayOpenCanvas")));
    }

    /// <summary>A surface asking the host for a canvas. Produces no frames of its own: the whole
    /// point is that the engine punches a hole and something else fills it.</summary>
    private sealed class CanvasSurface : CupriFace.Paint.ISurfaceSource
    {
        public SkiaSharp.SKImage? CurrentFrame => null;
        public (int W, int H)? NaturalSize => (256, 256);
        public bool HostComposited => true;
        public string? UnderlayElement => "canvas";
        public bool Ticking => false;
    }

    private sealed class CanvasUnderlayApp : CupriApp
    {
        public override bool Transparent => true;   // straight-alpha present, which a hole needs
        public override string Html => """
            <body><div data-cupri-surface="gl" style="width:180px;height:120px"></div></body>
            """;
        public override void Configure(CupriDocument doc) => doc.Surfaces.Register("gl", new CanvasSurface());
    }

    /// <summary>Transport calls must reach the page. These are the player methods whose static
    /// backing became instance state in the refactor.</summary>
    [Fact]
    public void Video_transport_reaches_the_page()
    {
        var js = Boot(new VideoApp());
        WebHostCore.Tick(320, 240, 1f, 16);
        var id = js.Opened[0].Id;

        // The browser reports the element is ready, which is what flips the engine's hole on.
        WebHostCore.VideoReady(id);
        WebHostCore.VideoMeta(id, duration: 12.5, width: 160, height: 90);
        WebHostCore.VideoPlayState(id, playing: true);
        WebHostCore.VideoTime(id, 3.25);

        // With a player ready the present path switches to straight alpha — a whole branch of Paint
        // that nothing else turns on. It must still paint.
        var before = js.Presents;
        Assert.True(WebHostCore.Tick(320, 240, 1f, 200), "a frame with a ready video must paint");
        Assert.True(js.Presents > before, "the straight-alpha path produced no present");
        Assert.Equal(320 * 240 * 4, js.LastByteCount);
    }

    /// <summary>The other half of Open: a local source resolves to BYTES and reaches the page that
    /// way, which is how an app's embedded clip plays on the web.</summary>
    [Fact]
    public void A_local_video_reaches_the_page_as_bytes()
    {
        Assert.True(File.Exists(EmbeddedVideoApp.FixturePath), "the demo clip fixture is missing");
        var js = Boot(new EmbeddedVideoApp());
        WebHostCore.Tick(320, 240, 1f, 16);

        var opened = js.Opened.FirstOrDefault();
        output.WriteLine("opened: " + string.Join(", ", js.Opened.Select(o => $"{o.Id}:{o.Src}")));
        Assert.True(js.Calls.Any(c => c.StartsWith("videoOpenBytes")),
            "a local source must reach the page as bytes. Calls: " + string.Join(", ", js.Calls));
        Assert.StartsWith("bytes:", opened.Src);
        // Real bytes, not an empty array from a resolution that quietly failed.
        Assert.True(int.Parse(opened.Src["bytes:".Length..]) > 1000, $"suspiciously small payload: {opened.Src}");
    }

    /// <summary>The context menu's clipboard route, which the browser gate never exercises. Paste
    /// first, because it reaches the page unconditionally and so proves the handler is wired at all;
    /// then Copy, which only writes when there IS a selection — so it also proves the selection made
    /// it through.</summary>
    [Fact]
    public void The_context_menu_carries_clipboard_commands_to_the_page()
    {
        var js = Boot(new FieldApp());
        WebHostCore.Tick(300, 200, 1f, 16);

        WebHostCore.Document.RequestContextCommand(CupriFace.Interaction.ContextCommand.Paste);
        Assert.Contains("clipboardPaste", js.Calls);

        // Focus the field, select its text, then copy. Copy is conditional on a selection existing,
        // which is exactly why it is worth asserting: a broken bridge and an empty selection look
        // identical from outside.
        WebHostCore.EditKeyPress((int)CupriFace.Interaction.EditKey.Tab, 0);
        WebHostCore.EditKeyPress((int)CupriFace.Interaction.EditKey.SelectAll, 0);
        output.WriteLine($"selection: '{WebHostCore.CopySelection()}'");

        WebHostCore.Document.RequestContextCommand(CupriFace.Interaction.ContextCommand.Copy);
        Assert.True(js.Calls.Contains("clipboardWrite"),
            "Copy did not reach the page. Calls: " + string.Join(", ", js.Calls));
        Assert.Equal("hello", js.ClipboardText);
    }

    [Fact]
    public void Pointer_input_reaches_the_document_and_pushes_a_cursor()
    {
        var js = Boot(new PlainApp());
        WebHostCore.Tick(300, 200, 1f, 16);
        WebHostCore.PointerMove(30, 30);
        // The cursor is pushed only when it CHANGES, so the first move over content sets it.
        Assert.NotNull(js.Cursor);
        output.WriteLine($"cursor: {js.Cursor}");
    }

    [Fact]
    public void The_key_map_the_page_reads_is_the_engines_own()
    {
        Boot(new PlainApp());
        var map = WebHostCore.EditKeyMap();
        Assert.Contains("\"Backspace\":", map);
        Assert.Contains("\"SelectAll\":", map);
        // Both pages parse this as JSON at boot; malformed here is a dead keyboard there.
        Assert.StartsWith("{", map);
        Assert.EndsWith("}", map);
    }

    /// <summary>#99: a hover under a scaled present must reach the page as a PARTIAL damage rect.
    ///
    /// The host used to skip RenderIncremental entirely whenever PresentInfo.Scale was not exactly 1
    /// and re-upload the whole surface, which on a HiDPI screen (2), a fractionally-scaled desktop
    /// (1.25, 1.5) or any fit-to-viewport factor is every frame. Scale 1 was the only case that ever
    /// narrowed, and it is the rarest one in the field.
    ///
    /// The pointer is moved in DEVICE pixels — the same logical spot at every scale — so each case
    /// hovers the one element whose background changes.</summary>
    [Theory]
    [InlineData(1f)]
    [InlineData(1.5f)]
    [InlineData(2f)]
    [InlineData(0.72f)]
    public void A_hover_under_a_scaled_present_damages_only_part_of_the_surface(float scale)
    {
        const int W = 400, H = 300;
        var js = Boot(new ScaledApp(scale));
        Assert.True(WebHostCore.Tick(W, H, 1f, 16), "the first tick must paint");
        var full = js.Calls[^1];

        WebHostCore.PointerMove(60 * scale, 80 * scale);
        Assert.True(WebHostCore.Tick(W, H, 1f, 32), "the hover must repaint");

        var d = (js.LastDamageW, js.LastDamageH);
        output.WriteLine($"scale {scale}: first={full} hover damage={d.Item1}x{d.Item2} of {W}x{H}");

        Assert.True(d.Item1 > 0 && d.Item2 > 0, "a repaint must report a non-empty rect");
        Assert.True(d.Item1 * d.Item2 < W * H,
            $"at scale {scale} the whole surface was re-uploaded ({d.Item1}x{d.Item2} of {W}x{H})");
        // …and it must stay inside the surface, since the page uploads exactly this region.
        Assert.True(js.LastDamageX >= 0 && js.LastDamageY >= 0, "damage starts outside the surface");
        Assert.True(js.LastDamageX + d.Item1 <= W && js.LastDamageY + d.Item2 <= H,
            "damage runs past the surface");
    }

    // ---- the soft keyboard ----------------------------------------------------------------------

    /// <summary>A page that does not scroll, with its field near the bottom of a phone — the shape
    /// a keyboard covers completely.</summary>
    private sealed class BottomFieldApp : CupriApp
    {
        public sealed class Form { public string Email { get; set; } = "ada@example.com"; }
        public float LastH;
        public override object? Model { get; } = new Form();
        public override string Html =>
            "<body><div class='hero'>h</div><cupri-textfield class='email' value=\"{{Email}}\"></cupri-textfield></body>";
        public override string Css => "body{margin:0;background:#fff} .hero{height:780px}";
        public override PresentInfo Present(float w, float h) { LastH = h; return new(w, h, 1f); }
    }

    /// <summary>A phone browser does not resize the page for its keyboard — it shrinks the visual
    /// viewport and leaves the canvas where it was, with the keyboard over the bottom of it. The
    /// page reports what is covered; the app must be presented the rest, and the field being typed
    /// into must end up in it.</summary>
    [Fact]
    public void A_keyboard_over_the_canvas_presents_the_app_what_is_left_and_reveals_the_field()
    {
        const int W = 412, H = 915, Keyboard = 375;
        var app = new BottomFieldApp();
        var js = Boot(app);
        Assert.True(WebHostCore.Tick(W, H, 1f, 16));
        Assert.Equal(H, app.LastH);
        var doc = WebHostCore.Document;

        static Dom.RenderNode Field(CupriDocument d) =>
            TestDoc.Find(d.Root, n => n.Element?.GetAttribute("role") == "textbox")!;
        var (x, y) = TestDoc.Center(Field(doc));
        WebHostCore.PointerDown(x, y, 1);
        WebHostCore.Tick(W, H, 1f, 32);
        Assert.True(doc.GetTextInputState().Focused, "the click did not focus the field");
        Assert.True(y > H - Keyboard, "the field is not under the keyboard, so this proves nothing");

        WebHostCore.SetViewportInset(Keyboard);
        Assert.True(WebHostCore.Tick(W, H, 1f, 48), "the keyboard arriving must repaint");

        Assert.Equal(H - Keyboard, app.LastH);
        var (_, fy, _, fh) = Interaction.HitTesting.ScreenBox(Field(doc));
        output.WriteLine($"field {fy:0}..{fy + fh:0}, visible 0..{H - Keyboard}, pan {doc.ViewportPanY:0}");
        Assert.True(fy >= 0 && fy + fh <= H - Keyboard, $"the field is at {fy:0}..{fy + fh:0}, behind the keyboard");
        // The strip under the keyboard still held the bottom of the taller frame: the whole canvas
        // is presented once, wiped, so it cannot show through as the keyboard slides away.
        Assert.Equal((W, H), (js.LastDamageW, js.LastDamageH));
        // The IME is told where the caret IS, which is where it was panned to.
        Assert.True(js.TextInput is { Focused: true } ti && ti.Y <= H - Keyboard,
            $"the caret was reported at {js.TextInput?.Y}, under the keyboard");

        WebHostCore.SetViewportInset(0);
        Assert.True(WebHostCore.Tick(W, H, 1f, 64), "the keyboard leaving must repaint");
        Assert.Equal(H, app.LastH);
        Assert.Equal(0f, doc.ViewportPanY);
    }

    [Fact]
    public void A_nonsense_inset_cannot_lay_the_page_out_into_nothing()
    {
        var app = new BottomFieldApp();
        Boot(app);
        WebHostCore.SetViewportInset(5000);
        Assert.True(WebHostCore.Tick(412, 915, 1f, 16));
        Assert.True(app.LastH >= 915 / 4, $"the app was presented {app.LastH}px of a 915px canvas");

        WebHostCore.SetViewportInset(double.NaN);
        WebHostCore.Tick(412, 915, 1f, 32);
        Assert.Equal(915, app.LastH);
    }

    // ---- CupriApp.SleepWhenIdle: when the page may stop asking for frames --------------------

    private sealed class SleepyApp(bool sleeps, double refresh = 0, bool animates = false) : CupriApp
    {
        public override bool SleepWhenIdle => sleeps;
        public override double RefreshIntervalSeconds => refresh;
        public override string Html => animates
            ? "<body style=\"margin:0\"><div class='spin'>x</div></body>"
            : "<body style=\"margin:0\"><p style=\"padding:8px\">still</p></body>";
        public override string Css =>
            "body{background:#fff}@keyframes spin{from{opacity:0.2}to{opacity:1}}" +
            ".spin{animation:spin 1s linear infinite;width:50px;height:50px;background:#333}";
    }

    /// <summary>The default is the loop as it has always been: the page is told to ask for the
    /// next frame, every time, whatever the document is doing.</summary>
    [Fact]
    public void A_page_whose_app_has_not_asked_is_never_told_to_stop_its_frame_loop()
    {
        Boot(new SleepyApp(sleeps: false));
        WebHostCore.Tick(300, 200, 1f, 16);
        WebHostCore.Tick(300, 200, 1f, 32);

        Assert.Equal(0, WebHostCore.IdleMs(connectedPads: 0, nowMs: 32));
    }

    [Fact]
    public void A_still_page_may_stop_for_a_heartbeat_once_its_frame_is_painted()
    {
        Boot(new SleepyApp(sleeps: true));

        Assert.Equal(0, WebHostCore.IdleMs(0, 0));               // the first frame is still owed
        Assert.True(WebHostCore.Tick(300, 200, 1f, 16));
        Assert.False(WebHostCore.Tick(300, 200, 1f, 32));        // nothing left to do
        Assert.Equal(250, WebHostCore.IdleMs(0, 32));

        // …and anything that dirties the host takes the answer back until it has been painted.
        WebHostCore.MarkDirty();
        Assert.Equal(0, WebHostCore.IdleMs(0, 48));
    }

    [Fact]
    public void An_animating_page_keeps_its_frame_loop()
    {
        Boot(new SleepyApp(sleeps: true, animates: true));
        WebHostCore.Tick(300, 200, 1f, 16);
        WebHostCore.Tick(300, 200, 1f, 32);

        Assert.Equal(0, WebHostCore.IdleMs(0, 32));
    }

    /// <summary>The Gamepad API has no events for a button or a stick: a pad is read by the loop
    /// running. So a connected pad keeps the loop, unless the app has said the host is not to read
    /// one — which is how an app with no use for a controller sleeps with one plugged in.</summary>
    [Fact]
    public void A_connected_controller_keeps_the_loop_unless_the_host_is_not_reading_it()
    {
        Boot(new SleepyApp(sleeps: true));
        WebHostCore.Tick(300, 200, 1f, 16);
        WebHostCore.Tick(300, 200, 1f, 32);

        Assert.Equal(0, WebHostCore.IdleMs(connectedPads: 1, nowMs: 32));
        WebHostCore.Document.HostGamepadInput = CupriFace.Interaction.HostGamepad.None;
        Assert.Equal(250, WebHostCore.IdleMs(connectedPads: 1, nowMs: 32));
    }

    [Fact]
    public void A_refresh_cadence_shortens_the_sleep_to_the_next_refresh()
    {
        Boot(new SleepyApp(sleeps: true, refresh: 3600));
        WebHostCore.Tick(300, 200, 1f, 16);
        WebHostCore.Tick(300, 200, 1f, 32);
        // An hour away: the heartbeat is the nearer of the two.
        Assert.Equal(250, WebHostCore.IdleMs(0, 32));

        Boot(new SleepyApp(sleeps: true, refresh: 0.05));
        WebHostCore.Tick(300, 200, 1f, 16);
        var wait = WebHostCore.IdleMs(0, 32);
        Assert.InRange(wait, 0, 50);       // due within 50 ms, or already due
    }
}
