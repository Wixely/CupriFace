using System.Diagnostics;
using CupriFace.Hosting;
using CupriFace.Interaction;
using SkiaSharp;

namespace CupriFace.Web;

/// <summary>
/// The web host, once. Everything a browser host does that is not interop lives here: the
/// render-on-demand lifecycle, damage-rect painting, the premultiplied→straight alpha conversion,
/// input dispatch and scaling, the touch recognizer, the ARIA mirror and IME cadence, and the
/// clipboard/undo plumbing.
///
/// <para>Each host keeps only what is genuinely its own — the declarations that reach JS, in
/// whichever way its runtime reaches JS — and hands this an <see cref="IWebBridge"/>. That split is
/// not tidiness: the two hosts drifted for as long as they both existed, and the difference nobody
/// noticed (the NativeAOT host could not position an IME, #77) was in exactly this shared half. A
/// call added here now reaches both hosts, or fails the parity gate trying (#79).</para>
///
/// <para>Static state, deliberately: one page hosts one app, and the JS half calls in on a single
/// thread. The hosts were written this way and this preserves it rather than inventing an instance
/// model no caller wants.</para>
/// </summary>
public static class WebHostCore
{
    private static IWebBridge _js = null!;
    private static CupriApp _app = null!;
    private static CupriDocument _doc = null!;
    private static TouchInput _touch = null!;
    private static WebVideoBackend? _video;
    private static WebUnderlays? _underlays;

    private static int _primaryPointer = -1;     // the recognizer follows one finger; apps may hold others
    private static SKColor _bg;
    private static bool _transparent;            // overlay mode: transparent clear + straight-alpha present
    // THE TWO SCALES, KEPT APART ON PURPOSE (#218). Conflating them is the documented way to get
    // this wrong twice over — see HostScale: render at logical resolution and get upscaled (soft
    // text), or apply a factor twice (a UI that shrinks on a sharper screen).
    //
    //   _scale        P — the PRESENT scale the app chose. CSS-pixel space. Everything the page
    //                 sees in CSS pixels is in this: pointer un-scaling, ARIA boxes, the IME caret,
    //                 DOM underlays. The browser already applies devicePixelRatio to those itself.
    //   _effective    T — P x devicePixelRatio. DEVICE-pixel space, and the only one that may reach
    //                 the canvas, a damage rect or a surface allocation.
    private static float _scale = 1f;            // P: present scale, for un-scaling pointer coords
    private static float _effective = 1f;        // T: P x dpr, for the canvas and everything device
    private static bool _wasAnimating;           // last tick's answer, so the settled frame gets painted
    private static double _lastAriaMs = -1e9;    // the ARIA mirror's own cadence while animating
    private static (int Version, float W, float H, float Scale) _lastAriaKey; // what the mirror was last built from
    private static SKBitmap? _bitmap;
    private static SKBitmap? _straight;          // staging buffer for the premul→straight conversion
    private static IWebGpuTarget? _gpu;          // set: paint into the canvas on the GPU, present nothing
    private static readonly Stopwatch _clock = Stopwatch.StartNew();
    private static double _lastRefresh;
    private static double _lastAnimMs = double.NaN;   // NaN = nothing drawn yet, so the first frame is due
    private static int _lastW, _lastH;
    // What the page says is covered at the bottom of the canvas (CSS px) — the soft keyboard — and
    // the value the last frame was actually drawn with. See SetViewportInset.
    private static int _insetBottom, _insetDrawn;
    private static float _lastDpr = 1f;   // so a monitor change repaints, not just a resize
    private static bool _dirty = true;
    private static string _cursor = "";
    private static (bool, bool, bool, float, float) _lastTextInput;

    /// <summary>The ceiling the app puts on devicePixelRatio, for the PAGE to size the canvas with.
    ///
    /// <para>The page has to be the one that applies it. It owns the backing store, and if it sized
    /// at the raw ratio while this capped the paint scale, the engine would draw a smaller image
    /// into a larger buffer and the compositor would stretch it — the original bug with extra steps.
    /// So the page asks, and <see cref="Tick"/> clamps again on the way in rather than trusting what
    /// it is told.</para>
    /// </summary>
    public static float MaxDevicePixelRatio =>
        _app is null ? 2f : HostScale.Sanitize(_app.MaxDevicePixelRatio);

    /// <summary>The ceiling for the device the page is actually on, for the PAGE to size the canvas
    /// with — <see cref="MaxDevicePixelRatio"/> with the facts filled in.
    ///
    /// <para>Asked on every sizing rather than once at boot, which is what makes a per-device answer
    /// (#227) possible at all: the ratio and the viewport both change while the page is open — a
    /// window dragged to another monitor, a browser zoom, a phone rotated — and a ceiling computed
    /// once from a device nobody was on yet is the wrong number for all of them.</para>
    /// </summary>
    /// <param name="rawDevicePixelRatio">The page's <c>window.devicePixelRatio</c>, UNCAPPED — the
    /// thing being decided about.</param>
    /// <param name="cssWidth">Canvas width in CSS pixels (<c>clientWidth</c>).</param>
    /// <param name="cssHeight">Canvas height in CSS pixels.</param>
    public static float MaxDevicePixelRatioFor(double rawDevicePixelRatio, double cssWidth, double cssHeight)
    {
        if (_app is null) return 2f;
        var raw = HostScale.Sanitize((float)rawDevicePixelRatio);
        return HostScale.Sanitize(_app.MaxDevicePixelRatioFor(
            new DeviceProfile(_js?.Host ?? HostKind.Unknown, raw, (float)cssWidth, (float)cssHeight)));
    }

    /// <summary>What the app is running on, as the frame loop sees it. The logical size is derived
    /// from the ratio the PAGE reported, which is the already-capped one it sized the backing store
    /// with — so this divides back out to the CSS box exactly, with no second guess at the cap.</summary>
    private static DeviceProfile Profile(int deviceWidth, int deviceHeight, float reportedScale) =>
        new(_js?.Host ?? HostKind.Unknown, reportedScale,
            deviceWidth / reportedScale, deviceHeight / reportedScale);

    /// <summary>The live document — for a host's own queued work.</summary>
    public static CupriDocument Document => _doc;

    /// <summary>Ask for a repaint. Video events and other out-of-band nudges come through here.</summary>
    public static void MarkDirty() => _dirty = true;

    /// <summary>Rebind and repaint (a video's metadata arriving changes what the controls show).</summary>
    public static void Refresh() { _doc?.Refresh(); _dirty = true; }

    public static void NotifyHostFullscreen(bool active) { _doc?.NotifyHostFullscreen(active); _dirty = true; }

    internal static WebVideoBackend? Video => _video;

    /// <summary>
    /// Paint on the GPU, into <paramref name="target"/>, instead of into a bitmap the page copies out
    /// with <c>putImageData</c>; null goes back to the bitmap. The host calls this when the page asked
    /// for WebGL and a context was had — the page decides, because the choice has to be made before
    /// anything touches the canvas, and a canvas that has handed out one kind of context will never
    /// hand out the other.
    ///
    /// <para>What it buys: the per-pixel work moves to the GPU, which is the whole cost of a
    /// <c>shader()</c> (measured at 960x640 on NativeAOT-LLVM: 726 ms a frame rasterised, 6.4 on
    /// WebGL) and about a third of an ordinary full repaint. Layout and the display list are the same
    /// work either way. See experiments/GpuWeb/README.md.</para>
    /// </summary>
    public static void UseGpu(IWebGpuTarget? target)
    {
        _gpu = target;
        if (target is not null)
        {
            _bitmap?.Dispose(); _bitmap = null; _straight?.Dispose(); _straight = null;
            ReportRenderer(new RendererInfo(RendererKind.Gpu, target.Name));
        }
        _doc?.InvalidateRetainedFrame();
        _dirty = true;
    }

    /// <summary>Whether frames go to the GPU.</summary>
    public static bool UsingGpu => _gpu is not null;

    /// <summary>What the CPU path is, for <see cref="CupriDocument.Renderer"/>.</summary>
    public const string CpuRendererName = "Skia raster in wasm, presented with putImageData";

    /// <summary>
    /// Stop drawing on the GPU and draw on the CPU from the next frame, recording why. The host
    /// calls this for what only the page can see (a context lost and never given back); the core
    /// calls it for what happens inside a frame. Either way the page then needs a fresh canvas — one
    /// that has handed out a WebGL context never hands out a 2D one — which is what
    /// <see cref="TakeGpuFallback"/> tells the host.
    /// </summary>
    public static void FallBackToCpu(string reason)
    {
        if (_gpu is null) return;
        _gpu = null;
        _gpuFallback = reason;
        ReportRenderer(new RendererInfo(RendererKind.Cpu, CpuRendererName, reason));
        _doc?.InvalidateRetainedFrame();
        _dirty = true;
    }

    private static string? _gpuFallback;

    /// <summary>The reason the core just fell back to the CPU, once — the host's cue to give the page
    /// a fresh 2D canvas before the next frame presents into it. Null when nothing happened.</summary>
    public static string? TakeGpuFallback() { var r = _gpuFallback; _gpuFallback = null; return r; }

    /// <summary>The page's diagnostics call (<c>__cupri.rendererState()</c>): the current renderer and
    /// every change of it, as JSON — <c>{"current":{…},"history":[{…}]}</c>, each entry carrying
    /// <c>kind</c>, <c>name</c>, <c>reason</c> (or null) and <c>at</c>. Written with
    /// <see cref="System.Text.Json.Utf8JsonWriter"/>, which needs no reflection under trimming.</summary>
    public static string RendererStateJson()
    {
        static void One(System.Text.Json.Utf8JsonWriter w, RendererInfo r)
        {
            w.WriteStartObject();
            w.WriteString("kind", r.Kind.ToString());
            w.WriteString("name", r.Name);
            if (r.Reason is null) w.WriteNull("reason"); else w.WriteString("reason", r.Reason);
            w.WriteString("at", r.At.ToString("O"));
            w.WriteEndObject();
        }
        using var ms = new MemoryStream();
        using (var w = new System.Text.Json.Utf8JsonWriter(ms))
        {
            w.WriteStartObject();
            w.WritePropertyName("current");
            One(w, _doc?.Renderer ?? _reported ?? RendererInfo.Unknown);
            w.WriteStartArray("history");
            if (_doc is not null) foreach (var r in _doc.RendererHistory) One(w, r);
            w.WriteEndArray();
            w.WriteEndObject();
        }
        return System.Text.Encoding.UTF8.GetString(ms.ToArray());
    }

    private static RendererInfo? _reported;

    /// <summary>Say what the document is being drawn with. Call after <see cref="Init"/>: a report
    /// made before the document exists only reaches the console.</summary>
    public static void ReportRenderer(RendererInfo info)
    {
        _reported = info;
        if (info.Reason is null) Console.WriteLine($"[CupriFace] renderer: {info.Kind} — {info.Name}");
        else Console.WriteLine($"[CupriFace] renderer: {info.Kind} — {info.Name} ({info.Reason})");
        _doc?.ReportRenderer(info);
    }

    private static void LoadBundledFont(string resource)
    {
        using var fs = typeof(WebHostCore).Assembly.GetManifestResourceStream(resource)
                       ?? throw new InvalidOperationException(
                           $"The host is missing its embedded font '{resource}'. Without a real sans " +
                           "face every app renders monospaced (see src/WebFonts.props).");
        var buf = new byte[fs.Length];
        fs.ReadExactly(buf);
        _doc!.LoadFont(buf);
    }

    /// <summary>Build the app's document and wire it to the page. Called once, after the runtime is
    /// resident and <c>Main</c> has registered an app.</summary>
    public static void Init(CupriApp app, Action<CupriDocument>? configure, IWebBridge bridge)
    {
        _js = bridge;
        _app = app;
        _doc = app.CreateDocument();
        _lastAriaKey = default; // a new document counts its versions from the start again
        // The page polls the Gamepad API every frame and reports button releases, so directional
        // navigation can decide a corner from what is still HELD rather than from how fast two
        // presses arrived. See CupriDocument.DiagonalNavigation.
        _doc.ReportsKeyUp = true;

        configure?.Invoke(_doc);
        _touch = new TouchInput(_doc);
        // A new page has reported nothing yet. The first frame reports whatever it drew with, unless
        // the host (choosing between the GPU and the CPU after Init) says something first.
        _reported = null;
        _gpuFallback = null;
        _dropOffSaid = _videoOffSaid = false;

        // The wasm Skia build has ONE embedded face (Noto Mono) — without these, sans-serif silently
        // renders monospaced. Registered faces win over platform lookup; the first family becomes
        // the generic sans target (see FontService). Each is a feature switch (WebFeatures): tested
        // one at a time and directly, so a publish that turned one off folds the test and drops it.
        if (WebFeatures.RegularFont) LoadBundledFont("fonts.NotoSans-Regular.ttf");
        if (WebFeatures.BoldFont) LoadBundledFont("fonts.NotoSans-Bold.ttf");
        if (!WebFeatures.RegularFont && !WebFeatures.BoldFont)
            Console.WriteLine("[CupriFace] no bundled sans face (CupriWebFonts=none). Text uses the fonts the app " +
                              "registered with doc.LoadFont, and Noto Mono where it registered none.");

        _bg = _app.Background;
        _transparent = _app.Transparent;

        // The tab icon, from the app's own bytes — the same CupriApp.Icon the desktop host puts on
        // the window. The page ships without a hard-coded copy: a second, hand-pasted base64 of the
        // logo is a duplicate that drifts the moment the real asset changes.
        if (_app.IconDataUri is { } favicon) _js.SetFavicon(favicon);

        // External links open in a new browser tab. Internal routing and #anchors are the app's and
        // the engine's concern — the same split every host makes.
        _doc.Navigated += e => { if (e.External) _js.Navigate(e.Href); };

        // Video: the browser decodes (no codecs in the wasm binary). Each <cupri-video> gets an
        // underlaid element; the engine punches a transparent hole where it shows and paints its own
        // controls on top. Rect/clip sync happens after each painted frame.
        // A feature switch (WebFeatures.Video): off, and the backend is never built or reachable.
        if (WebFeatures.Video)
        {
            _video = new WebVideoBackend(_js);
            _doc.UseVideo(_video);
        }
        else
        {
            // Off, a <cupri-video> shows its poster and never plays, which looks like a broken
            // source. Say so the first time the page has one, which may be several rebuilds in.
            _doc.OnRebuilt(dom =>
            {
                if (_videoOffSaid || WebFeatureNotices.VideoOff(dom) is not { } line) return;
                _videoOffSaid = true;
                Console.WriteLine(line);
            });
        }
        _underlays = new WebUnderlays(_js);

        // Fullscreen requests (the ⛶ control) go to the browser's Fullscreen API. Escape exits
        // natively; the resize that follows reflows the app like any window resize.
        _doc.WindowCommandRequested += cmd => _js.WindowCommand((int)cmd);

        // Right-click menu → clipboard. The engine raises the chosen command; the browser owns the
        // clipboard (asynchronously), so Copy/Cut/Paste route through the page.
        // A copy button (data-cupri-copy) supplies its own text rather than copying a selection, so
        // it needs the same clipboard path the context menu uses. One line, but it is compiled into
        // both browser hosts and rooted, so it is a deliberate wasm cost rather than an oversight.
        _doc.ClipboardWriteRequested += _js.ClipboardWrite;

        _doc.ContextRequested += cmd =>
        {
            switch (cmd)
            {
                case ContextCommand.Copy: if (_doc.CopySelection() is { } cp) _js.ClipboardWrite(cp); break;
                case ContextCommand.Cut: if (_doc.CutSelection() is { } ct) { _js.ClipboardWrite(ct); _dirty = true; } break;
                case ContextCommand.Paste: _js.ClipboardPaste(); break;   // comes back through KeyChar
                case ContextCommand.SelectAll: if (_doc.DispatchKey(null, EditKey.SelectAll)) _dirty = true; break;
            }
        };

        // A freshly initialised host owes its first frame, and owes the page everything it caches as
        // "already sent". These are all per-PAGE state, and Init means a new page: _cursor and
        // _lastTextInput exist to suppress repeat calls, so carrying them over a re-init silently
        // withholds the first cursor and the first text-input state from a bridge that has never
        // been told either. In a browser this is academic — the page loads once and the statics
        // start empty — and it stops being academic the moment Init runs twice in one process.
        _dirty = true;
        _cursor = "";
        _lastTextInput = default;
        _lastW = _lastH = 0;
        _insetBottom = _insetDrawn = 0;
        _lastAnimMs = double.NaN;    // a second Init must not inherit the first run's frame clock
    }

    /// <summary>One animation frame. Renders ONLY when something changed — after input, on the app's
    /// periodic re-bind, or throttled while something animates — so an idle page costs nothing.
    /// Returns whether it painted.</summary>
    /// <param name="width">Canvas backing-store width in DEVICE pixels (<c>canvas.width</c>, which
    /// the page sizes at <c>clientWidth * devicePixelRatio</c>).</param>
    /// <param name="height">Canvas backing-store height in DEVICE pixels.</param>
    /// <param name="deviceScale">The page's <c>devicePixelRatio</c>. Passed every frame rather than
    /// pushed on change: it is always known here, and a separate setter could arrive after the tick
    /// that needed it — which on a monitor change is exactly one blurry frame.</param>
    public static bool Tick(int width, int height, float deviceScale, double nowMs)
    {
        if (_doc is null || width <= 0 || height <= 0) return false;

        // Clamped here as well as in the page. The page applies the cap when it sizes the backing
        // store and this is the same number coming back, so re-clamping costs nothing — and it means
        // a stale or hand-written page cannot ask for a scale the app refused.
        var reported = HostScale.Sanitize(deviceScale);
        var device = Profile(width, height, reported);
        var dpr = Math.Min(reported, HostScale.Sanitize(_app.MaxDevicePixelRatioFor(device)));

        // Canvas resized → repaint so scaling reflows to the new viewport. The dpr belongs in this
        // comparison too: dragging a window to a monitor with a different scale factor changes the
        // backing store AND the ratio, and a page that only watched the pixel count would keep
        // painting at the old ratio until something else happened to dirty it.
        if (width != _lastW || height != _lastH || dpr != _lastDpr)
        {
            _lastW = width; _lastH = height; _lastDpr = dpr; _dirty = true;
        }

        // A background (remote) image finished loading → repaint so it appears.
        if (_doc.ConsumeImageArrived()) _dirty = true;

        // Live re-bind (e.g. a diagnostics readout) on the app's own cadence.
        if (_app.RefreshIntervalSeconds > 0 && _clock.Elapsed.TotalSeconds - _lastRefresh >= _app.RefreshIntervalSeconds)
        {
            _lastRefresh = _clock.Elapsed.TotalSeconds;
            _doc.Refresh();
            _dirty = true;
        }

        // A press held still becomes a context menu. The recognizer says when it next wants asking;
        // the frame loop is already running, so it asks — no second timer, and the same clock the
        // page stamps its events with.
        if (_touch.NextDeadline is { } deadline && nowMs / 1000.0 >= deadline && _touch.Tick(nowMs / 1000.0))
            _dirty = true;

        // Continuous repaint only while something is actually animating, at the app's ceiling.
        //
        // This used to be a hard-coded `>= 33` — about 30 fps — which neither other host had and no
        // caller could change. On the NativeAOT host a painted frame measures ~7.5 ms, so it was
        // being held to roughly a quarter of what it could draw. The ceiling is now
        // CupriApp.MaxFrameRateFor, defaulting to 120 and shared with desktop and Android — the same
        // number on every host unless the app overrides it for this particular device (#227).
        //
        // Only the DRIVE is throttled. Anything the user did has already set _dirty above and paints
        // on this frame regardless; an interaction that waits on a frame budget feels broken.
        var animating = _doc.HasActiveAnimations;
        if (animating && FrameCeiling.Due(nowMs / 1000.0, _lastAnimMs / 1000.0, _app.MaxFrameRateFor(device)))
        {
            _lastAnimMs = nowMs;
            _dirty = true;
        }
        // The frame AFTER the last animated one. Nothing else marks it dirty, so the settled state
        // was never painted with animating == false - and the ARIA mirror, published only then,
        // kept whatever it held before the animation began. On a page that animates from load that
        // was nothing at all: measured empty 20 s after boot, populated 109 ms after the first
        // click. A screen-reader user does not click first.
        if (_wasAnimating && !animating) _dirty = true;
        _wasAnimating = animating;

        if (!_dirty) return false;
        _dirty = false;
        return Paint(width, height, dpr, animating);
    }

    /// <summary>
    /// How many milliseconds the page may go without calling <see cref="Tick"/>, or 0 for "ask for
    /// the next frame as usual" — <c>CupriApp.SleepWhenIdle</c> for a browser, where the loop is
    /// the page's <c>requestAnimationFrame</c> chain and stopping it is the page's to do.
    ///
    /// <para>Asked straight after a tick. The page sets a timer for the answer and goes back to
    /// frames when the timer fires or any event reaches it, whichever is first. Never more than
    /// <see cref="IdleWait.HeartbeatSeconds"/>: nothing on this side can wake the page — an image
    /// that finished loading, work an app posted from a continuation — so the heartbeat is what
    /// shows those, a quarter of a second late at worst.</para>
    /// </summary>
    /// <param name="connectedPads">Controllers the page can see. The Gamepad API has no events for
    /// buttons or sticks, so a pad is only read by the loop running.</param>
    /// <param name="nowMs">The frame's timestamp, the clock touch deadlines are kept in.</param>
    public static double IdleMs(int connectedPads, double nowMs)
    {
        if (_doc is null || _app is null || !_app.SleepWhenIdle) return 0;
        var busy = _dirty || _wasAnimating || _doc.HasActiveAnimations
                   || (connectedPads > 0 && _doc.HostGamepadInput != HostGamepad.None);
        var until = double.PositiveInfinity;
        if (_app.RefreshIntervalSeconds > 0)
            until = _lastRefresh + _app.RefreshIntervalSeconds - _clock.Elapsed.TotalSeconds;
        // A press being held is waiting to become a long press, and only a tick can make it one.
        if (_touch.NextDeadline is { } deadline) until = Math.Min(until, deadline - nowMs / 1000.0);
        return IdleWait.Seconds(true, busy, until) * 1000.0;
    }

    private static unsafe bool Paint(int width, int height, float dpr, bool animating)
    {
        // Step one: the backing store is in DEVICE pixels, so divide before asking the app anything.
        // The app thinks in CSS pixels and must keep doing so — its media queries, its fixed design
        // size and its own zoom are all statements about the page, not about the panel.
        var hs = HostScale.ForFramebuffer(width, height, dpr);
        // Minus whatever the soft keyboard is covering: the app is presented the part of the canvas
        // that can be seen, exactly as if the canvas had been made that much shorter. A quarter of
        // it is always left, so a nonsense report cannot lay the page out into nothing.
        var clientH = (int)hs.LogicalClientHeight;
        var inset = Math.Clamp(_insetBottom, 0, clientH * 3 / 4);
        var p = _app.Present((int)hs.LogicalClientWidth, clientH - inset);

        // Step two: fold in what the app chose. P stays available on its own because half the
        // callers below are in CSS space and the browser scales those itself.
        _scale = p.Scale <= 0 ? 1f : p.Scale;
        _effective = hs.WithPresentScale(_scale).EffectiveScale;

        // DEVICE space: a surface that rasterises to order must do it at the resolution the canvas
        // is actually presented at, or it is the one soft thing left on a sharp screen.
        _doc.Surfaces.DeviceScale = _effective;

        // The first frame says what it was drawn with, if the host has not already.
        if (_reported is null)
            ReportRenderer(_gpu is { } g ? new RendererInfo(RendererKind.Gpu, g.Name) : new RendererInfo(RendererKind.Cpu, CpuRendererName));

        SKRectI? damage;
        if (_gpu is { } gpu)
        {
            // The canvas IS the surface: draw into it and the browser composites it — no bitmap, no
            // straight-alpha staging and no putImageData. Premultiplied output is what a WebGL canvas
            // composites by default, so transparent apps and video holes need no conversion either.
            //
            // Anything that goes wrong here falls back to the CPU rather than leaving the page blank
            // or dead: a surface that cannot be had, a target that has failed for good, or a frame
            // that throws. The frame is lost and the next one is drawn on the CPU, onto the fresh
            // canvas the host swaps in when TakeGpuFallback says so.
            try
            {
                var surface = gpu.Begin(width, height, out var fresh);
                if (surface is null)
                {
                    if (gpu.Failure is { } failure) { FallBackToCpu(failure); return false; }
                    // Lost, not yet restored: nothing can be drawn, and the restore marks the host
                    // dirty again. Returning skips the mirror too, which describes a frame.
                    return false;
                }
                // A new, resized or restored surface does not hold the last frame; the engine's damage
                // tracking assumes it does, and would repaint one button onto a blank canvas.
                if (fresh) _doc.InvalidateRetainedFrame();
                damage = Draw(surface.Canvas, p, width, height, animating);
                gpu.End();
            }
            catch (Exception ex)
            {
                FallBackToCpu($"a GPU frame failed: {ex.GetType().Name}: {ex.Message}");
                return false;
            }
        }
        else
        {
            if (_bitmap is null || _bitmap.Width != width || _bitmap.Height != height)
            {
                _bitmap?.Dispose();
                _bitmap = new SKBitmap(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Premul));
            }
            // The staging bitmap RETAINS last frame's pixels, so the engine repaints only the damaged
            // rect — and tells us when the frame is identical, in which case nothing is converted or
            // presented at all.
            using var canvas = new SKCanvas(_bitmap);
            damage = Draw(canvas, p, width, height, animating);
        }
        // An identical frame presents nothing. It is not "nothing happened": the frame after an
        // animation ends is usually identical to the last animated one, because the transition
        // already painted its end state — and that settled frame is the one the ARIA mirror is
        // published on. A dark-mode toggle from a screen reader animated its theme change, the
        // publish was throttled through the animation, and the settled frame returned here before
        // reaching it (measured: the switch flipped, the mirror never said so). So only the blit is
        // gated on damage; the mirror, the IME placement and the underlays below are not.
        if (damage is { } d && _bitmap is not null && _gpu is null)
        {
            // What the page receives. Opaque apps present the premultiplied render directly;
            // transparent ones must present STRAIGHT alpha, which is what putImageData expects, so
            // they convert into a staging buffer (Skia unpremultiplies for us). Video holes need the
            // same: their alpha-0 pixels only reach the page through the straight-alpha path.
            var present = _bitmap;
            if (_transparent || (WebFeatures.Video && (_video?.AnyReady ?? false)) || (_underlays?.Any ?? false))
            {
                var fresh = _straight is null || _straight.Width != width || _straight.Height != height;
                if (fresh)
                {
                    _straight?.Dispose();
                    _straight = new SKBitmap(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Unpremul));
                }
                using var src = _bitmap.PeekPixels();
                using var dst = _straight!.PeekPixels();
                if (fresh)
                {
                    src.ReadPixels(dst);            // new staging buffer: everything converts once
                }
                else
                {
                    // Only the damage rect changed. Converting the WHOLE bitmap per present cost a
                    // full-frame pass for a 10 px repaint whenever any video was open; the rest of
                    // the staging buffer already holds this frame's pixels from earlier presents.
                    var rectInfo = new SKImageInfo(d.Width, d.Height, SKColorType.Rgba8888, SKAlphaType.Unpremul);
                    src.ReadPixels(rectInfo,
                        (nint)((byte*)dst.GetPixels() + d.Top * dst.RowBytes + d.Left * 4),
                        dst.RowBytes, d.Left, d.Top);
                }
                present = _straight;
            }

            // Zero-copy on both hosts: an address into wasm memory, never a managed copy. `.Bytes`
            // would allocate and copy ~2.7 MB every frame. The damage rect narrows the blit to what
            // changed.
            _js.Present(present.GetPixels(), present.ByteCount, width, height, d.Left, d.Top, d.Width, d.Height);
        }

        // Mirror the semantics tree so screen readers can read a canvas. Every settled frame, and
        // once a second while animating: the tree changes on interaction, so re-parsing HTML 30x/s
        // under a spinner is waste - but a page with a permanent spinner still has controls on it,
        // and "never while animating" left that page with no accessibility tree at all.
        //
        // And only when the document CHANGED since the last publish. "Settled" is not "different":
        // a frame can be painted without the content moving on at all (a video frame arriving, a
        // repaint the host asked for), and every such frame used to walk the tree, serialise it to
        // HTML and marshal the string across to JS merely for JS to find it equal to the last one.
        // ContentVersion is the engine's own answer to "could the semantics differ" — the Android
        // and desktop bridges already key on it. The throttled publish under an animation records
        // the version it saw, so the settled frame that follows still publishes: the animation
        // moved the version on after it.
        var nowMs = _clock.Elapsed.TotalMilliseconds;
        var ariaKey = (_doc.ContentVersion, p.LogicalWidth, p.LogicalHeight, _scale);
        if ((!animating || nowMs - _lastAriaMs >= 1000) && ariaKey != _lastAriaKey)
        {
            _lastAriaMs = nowMs;
            _lastAriaKey = ariaKey;
            _js.PublishAria(_doc.BuildAriaHtml(p.LogicalWidth, p.LogicalHeight, _scale));
        }

        // IME placement, on the same cadence and only when it moved. The caret's BOTTOM is where a
        // candidate window belongs.
        if (!animating)
        {
            var ti = _doc.GetTextInputState();
            var r = ti.CaretRect ?? default;
            var cur = (ti.Focused, ti.Numeric, ti.Multiline, r.X, r.Y);
            if (cur != _lastTextInput)
            {
                _lastTextInput = cur;
                _js.SetTextInput(ti.Focused, ti.Numeric, ti.Multiline, r.X * _scale, (r.Y + r.H) * _scale);
            }
        }

        // Keep each underlaid element glued to its box: same painted frame, same page task as the
        // blit above, so the hole and the element cannot shear apart.
        // One syncer for every underlaid element. Video resolves to the player id it already
        // owns; a surface asking for a canvas gets one created here. Both then move identically
        // through the clip and transform chains.
        _underlays?.Sync(_doc, _scale, key => WebFeatures.Video ? _video?.IdForSurface(key) : null);
        return damage is not null;
    }

    /// <summary>One frame onto <paramref name="canvas"/>, whichever kind it is. Returns the damage in
    /// device pixels, or null for a frame identical to the last.</summary>
    private static SKRectI? Draw(SKCanvas canvas, PresentInfo p, int width, int height, bool animating)
    {
        if (animating) _doc.Animate(_clock.Elapsed.TotalSeconds);  // @keyframes
        var bg = _transparent ? SKColors.Transparent : _bg;        // overlays: page shows through
        // Scale the canvas, then let the engine damage-clip inside it: the clip it applies is
        // interpreted in the scaled space, which IS logical space, so the region it repaints is
        // right and only the rectangle it hands back needs converting to device pixels.
        //
        // This used to repaint the whole surface whenever the scale was not exactly 1, on the
        // grounds that damage coordinates would not map 1:1. They do not — but the mapping is a
        // multiply, because the scale is uniform. Scale 1 is the rare case, not the common one:
        // a HiDPI ratio of 2, fractional desktop scaling of 1.25, or any fit-to-viewport factor
        // all landed here, so most machines re-uploaded every pixel on every hover (#99).
        // The covered strip is outside the area the engine is now asked to draw, so nothing it
        // repaints reaches it — and it still holds the bottom of a taller frame. Wipe it once, when
        // the inset changes, and present the whole canvas that time.
        var insetChanged = _insetBottom != _insetDrawn;
        if (insetChanged)
        {
            _insetDrawn = _insetBottom;
            _doc.InvalidateRetainedFrame();
            canvas.Clear(bg);
        }
        canvas.Save();
        if (_effective != 1f) canvas.Scale(_effective);
        var damage = _doc.RenderIncremental(canvas, p.LogicalWidth, p.LogicalHeight, bg);
        canvas.Restore();
        if (insetChanged)
            damage = new SKRectI(0, 0, width, height);
        else if (damage is { } logical)
            damage = CupriDocument.ScaleDamageToDevice(logical, _effective, width, height);
        canvas.Flush();
        return damage;
    }

    // ---- pointer -------------------------------------------------------------------------------
    // Each Dispatch* returns whether anything actually changed; only then is a repaint marked.
    // (Marking dirty unconditionally repainted the whole canvas on every mouse-move, even over
    // empty space where hover did not change, saturating the CPU while moving.)

    private static float L(double v) => (float)(v / _scale);

    public static void PointerDown(double x, double y, int clicks)
    { if (_doc?.DispatchClick(L(x), L(y), clicks) == true) _dirty = true; UpdateCursor(x, y); }

    // ---- files dropped onto the canvas -----------------------------------------------------------
    //
    // The browser is the host that can do this BEST, which is not what you would guess. A desktop
    // window is told a drop happened and nothing before it; a page gets `dragover` continuously, with
    // coordinates, so the :drop-over highlight costs nothing here and cannot exist there.
    //
    // What a page cannot do is hand over a path or synchronous bytes — a File is a blob, and reading
    // one is a promise. So the metadata crosses immediately (name, size, type: all a File offers
    // synchronously) and the bytes stay in JS behind a handle until something asks for them. That is
    // exactly the shape DroppedFile.Deferred exists for, and it is why an app written against this
    // API never has to ask which host it is running on.

    private static readonly List<DroppedFile> _dropPending = [];
    private static readonly Dictionary<int, TaskCompletionSource<byte[]>> _dropReads = [];
    private static int _dropToken;
    private static string _dropName = "", _dropType = "";
    private static bool _dropOffSaid, _videoOffSaid;   // WebFeatureNotices: once per page each

    /// <summary>The name of the file whose metadata is being assembled. Sent separately because the
    /// C ABI has no string type, so each one crosses through the shared buffer in its own call.</summary>
    public static void DropName(string name) { if (WebFeatures.FileDrop) _dropName = name; }

    /// <summary>The media type of the file being assembled — whatever the browser inferred.</summary>
    public static void DropType(string mediaType) { if (WebFeatures.FileDrop) _dropType = mediaType; }

    /// <summary>One file in the drop, identified by the handle JS kept for it. Gathered rather than
    /// dispatched: a drop of three files is one gesture and must reach the app as one event.
    ///
    /// <para><paramref name="isDirectory"/> comes from <c>webkitGetAsEntry</c>, which the page must
    /// ask during the drop event itself. A browser presents a dropped folder as a zero-byte File that
    /// simply fails to read, so without asking, a folder would be indistinguishable from an empty
    /// file until someone tried to open it.</para></summary>
    public static void DropFile(int id, double size, bool isDirectory)
    {
        if (!WebFeatures.FileDrop) return;
        var name = _dropName; var type = _dropType;   // captured: the fields move on to the next file
        _dropName = ""; _dropType = "";
        var length = (long)size;
        _dropPending.Add(DroppedFile.Deferred(name, length, type,
            ct => ReadDropRangeAsync(id, 0, length, ct),
            isDirectory,
            // The range reader is what lets OpenReadAsync stream rather than buffer. Supplying it is
            // the difference between "a 4GB drop ends the tab" and "a 4GB drop is a Stream".
            (offset, len, ct) => ReadDropRangeAsync(id, offset, len, ct)));
    }

    /// <summary>Every file has crossed: raise the drop at the point the page reported.</summary>
    public static void DropCommit(double x, double y)
    {
        if (!WebFeatures.FileDrop) return;
        var files = _dropPending.ToArray();
        _dropPending.Clear();
        if (files.Length == 0) return;
        if (_doc?.DispatchFileDrop(L(x), L(y), files) == true) _dirty = true;
    }

    /// <summary>Dragging over the canvas — the highlight the desktop hosts cannot offer.</summary>
    public static void DropOver(double x, double y)
    { if (WebFeatures.FileDrop && _doc?.DispatchDropOver(L(x), L(y)) == true) _dirty = true; }

    /// <summary>The drag left, or was abandoned.</summary>
    public static void DropLeave()
    {
        if (!WebFeatures.FileDrop) return;
        _dropPending.Clear();
        if (_doc?.DispatchDropLeave() == true) _dirty = true;
    }

    /// <summary>Whether the document would do anything with a drop. The page asks before it tells the
    /// browser it accepts the drag, so a document with no handler keeps the "no entry" cursor. With
    /// <see cref="WebFeatures.FileDrop"/> off, never.</summary>
    public static bool AcceptsFileDrop()
    {
        if (WebFeatures.FileDrop) return _doc?.AcceptsFileDrop == true;
        // Off, the browser shows "no entry" over a drop zone the app wrote, which looks like a
        // broken handler. Say why the first time it happens.
        if (!_dropOffSaid && WebFeatureNotices.FileDropOff(_doc?.AcceptsFileDrop == true) is { } line)
        {
            _dropOffSaid = true;
            Console.WriteLine(line);
        }
        return false;
    }

    // Ask the page for part of a file and wait. The round trip is a token rather than a promise
    // because the C ABI carries neither — JS answers by calling DropBytes/DropFailed with the token
    // it was given, the same shape the clipboard paste already uses.
    //
    // Cancellation unregisters the waiter rather than telling the page to stop: a blob read already
    // in flight cannot be recalled, and leaving a cancelled TaskCompletionSource in the table would
    // keep both it and the answer's buffer alive for a read nobody wants.
    private static async Task<byte[]> ReadDropRangeAsync(int id, long offset, long length, CancellationToken ct)
    {
        if (_js is null) throw new InvalidOperationException(
            "No browser bridge: a dropped file cannot be read.");
        if (length <= 0) return [];
        if (length > Array.MaxLength) throw new IOException(
            $"A single read of {length} bytes cannot fit in an array; stream it instead.");

        var token = ++_dropToken;
        var tcs = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        _dropReads[token] = tcs;
        _js.DropReadRange(id, token, offset, (int)length);

        using var reg = ct.Register(() => { _dropReads.Remove(token); tcs.TrySetCanceled(ct); });
        return await tcs.Task.ConfigureAwait(false);
    }

    /// <summary>JS answering a <c>DropRead</c>: the bytes for that token.</summary>
    public static void DropBytes(int token, byte[] bytes)
    {
        if (!WebFeatures.FileDrop) return;
        if (_dropReads.Remove(token, out var tcs)) tcs.TrySetResult(bytes);
    }

    /// <summary>JS answering a <c>DropRead</c> that failed — the file moved, or the read was refused.
    /// Faulted rather than empty: an app must be able to tell "unreadable" from "zero bytes".</summary>
    public static void DropFailed(int token, string message)
    {
        if (!WebFeatures.FileDrop) return;
        if (_dropReads.Remove(token, out var tcs))
            tcs.TrySetException(new IOException($"The dropped file could not be read: {message}"));
    }

    // ---- accessibility actions ------------------------------------------------------------------
    // What the ARIA overlay posts back: the page forwards a click on, or a focus arriving at, a
    // mirror node by its data-path. The same three entry points every native bridge uses, so an
    // activation from a screen reader runs the same code as a real click — and marks a repaint the
    // same way, or the mirror would show the change a frame late.

    public static void AccessibilityActivate(string path)
    { if (_doc?.AccessibilityActivate(path) == true) _dirty = true; }

    public static void AccessibilityFocus(string path)
    { if (_doc?.AccessibilityFocus(path) == true) _dirty = true; }

    public static void AccessibilitySetValue(string path, double value)
    { if (_doc?.AccessibilitySetValue(path, value) == true) _dirty = true; }

    // ---- real editing elements -------------------------------------------------------------------
    // A leaf text field is mirrored as a transparent <input>/<textarea> over the painted field, and
    // while it holds focus the BROWSER owns the text, the selection, the IME and its own undo. These
    // are how it reports back. Two doors, because they mean different things: the field being edited
    // takes text into the PERMISSIVE buffer (invalid mid-edit is allowed, and clamping a value the
    // moment it is typed is the bug that rule exists to prevent), while a value arriving for a field
    // nobody is editing — a password manager filling a form — goes through the binding.

    public static void SetEditText(string text, int selStart, int selEnd)
    { if (_doc?.SetEditText(text, selStart, selEnd) == true) _dirty = true; }

    public static void SetEditSelection(int start, int end)
    { if (_doc?.SetTextSelection(start, end) == true) _dirty = true; }

    public static void AccessibilitySetText(string path, string text)
    { if (_doc?.AccessibilitySetText(path, text) == true) _dirty = true; }

    public static void PointerMove(double x, double y)
    { if (_doc?.DispatchPointerMove(L(x), L(y)) == true) _dirty = true; UpdateCursor(x, y); }

    public static void PointerUp(double x, double y)
    { if (_doc?.DispatchPointerUp(L(x), L(y)) == true) _dirty = true; UpdateCursor(x, y); }

    public static void ContextMenu(double x, double y)
    { if (_doc?.DispatchContextMenu(L(x), L(y)) == true) _dirty = true; }

    /// <summary>A wheel notch. <paramref name="ctrl"/> is the zoom chord, split HERE rather than in
    /// the page for the same reason the desktop host splits it in the host: the engine never learns
    /// chord conventions, it is told to zoom or to scroll.
    ///
    /// <para>Returns whether the host consumed it, which the page needs in order to decide about
    /// preventDefault. Cancelling unconditionally is what made #219 unfixable from a page: Ctrl+wheel
    /// neither zoomed the app (the engine was handed a plain wheel and scrolled) nor zoomed the
    /// browser (preventDefault on a non-passive listener cancels page zoom), and a page listener
    /// cannot un-cancel afterwards.</para>
    ///
    /// <para>Anchored at the pointer, because a wheel zoom HAS a pointer — the user is pointing at
    /// the thing they want to look at more closely. Better than browser zoom here too: doc.Zoom lays
    /// out at viewport/zoom and paints to match, so it re-rasterises and @media sees the narrower
    /// width, where browser zoom on a canvas can only resample.</para>
    /// </summary>
    public static bool Wheel(double x, double y, double dy, bool ctrl)
    {
        if (_doc is null) return false;

        if (ctrl)
        {
            // An app that has turned page zoom off is not asking for this chord either; say so, so
            // the page can hand it back to the browser rather than swallowing it on our behalf.
            if (!_doc.PageZoomEnabled) return false;
            if (dy < 0) _doc.ZoomIn(L(x), L(y));
            else if (dy > 0) _doc.ZoomOut(L(x), L(y));
            else return false;                       // a zero-delta notch is not a zoom step
            _dirty = true;
            return true;
        }

        if (_doc.DispatchWheel(L(x), L(y), (float)dy) == true) _dirty = true;
        return true;                                 // a plain wheel is ours whether or not it moved
    }

    /// <summary>Push the cursor for the current position — only when it changes, because assigning
    /// it on every mouse-move is needless DOM churn.</summary>
    private static void UpdateCursor(double x, double y)
    {
        if (_doc is null) return;
        var css = CupriDocument.CursorCss(_doc.CursorAt(L(x), L(y)));
        if (css != _cursor) { _cursor = css; _js.SetCursor(css); }
    }

    // ---- touch ---------------------------------------------------------------------------------
    // Routed exactly as the Android host routes it: an element that opted into raw pointers
    // (doc.OnPointer / doc.OnManipulate) CAPTURES the finger that lands on it and the single-pointer
    // recognizer never sees it — which is what stops a pinch from also scrolling the page beneath.
    // Everything uncaptured goes to the recognizer, one finger at a time.

    public static void TouchDown(int id, double x, double y, double tMs)
    {
        if (_doc is null) return;
        float lx = L(x), ly = L(y);
        if (_doc.DispatchPointer(id, PointerPhase.Down, lx, ly)) _dirty = true;
        CancelTouchForPageZoom(tMs);
        if (_doc.IsPointerCaptured(id) || _doc.PageZoomActive) return;
        if (_primaryPointer >= 0) return;                  // a second finger the app did not want
        _primaryPointer = id;
        if (_touch.Down(lx, ly, tMs / 1000.0)) _dirty = true;
    }

    public static void TouchMove(int id, double x, double y, double tMs)
    {
        if (_doc is null) return;
        float lx = L(x), ly = L(y);
        // Offered to the document first: captured pointers belong to their element, and an
        // uncaptured one may be half of a page-zoom pinch. Only the declined reach the recognizer.
        if (_doc.DispatchPointer(id, PointerPhase.Move, lx, ly)) { CancelTouchForPageZoom(tMs); _dirty = true; return; }
        if (id == _primaryPointer && _touch.Move(lx, ly, tMs / 1000.0)) _dirty = true;
    }

    public static void TouchUp(int id, double x, double y, double tMs)
    {
        if (_doc is null) return;
        float lx = L(x), ly = L(y);
        if (_doc.DispatchPointer(id, PointerPhase.Up, lx, ly)) { _dirty = true; return; }
        if (id != _primaryPointer) return;
        _primaryPointer = -1;
        if (_touch.Up(lx, ly, tMs / 1000.0)) _dirty = true;
    }

    /// <summary>The browser took the gesture away (scroll takeover, a system gesture, the tab
    /// hiding). A cancel must never become a click.</summary>
    public static void TouchCancel(int id, double tMs)
    {
        if (_doc is null) return;
        if (_doc.IsPointerCaptured(id)) { if (_doc.DispatchPointer(id, PointerPhase.Cancel, 0, 0)) _dirty = true; return; }
        if (id != _primaryPointer) return;
        _primaryPointer = -1;
        if (_touch.Cancel(tMs / 1000.0)) _dirty = true;
    }

    /// <summary>A page-zoom pinch took over: end the single-pointer gesture so a half-finished
    /// scroll cannot run alongside it, and so the finger never becomes a tap when it lifts.</summary>
    private static void CancelTouchForPageZoom(double tMs)
    {
        if (_doc is null || !_doc.PageZoomActive || _primaryPointer < 0) return;
        _primaryPointer = -1;
        if (_touch.Cancel(tMs / 1000.0)) _dirty = true;
    }

    /// <summary>What is driving the app right now. The engine puts it on the body as
    /// cupri-coarse/cupri-fine/cupri-nohover, so adapting is ordinary CSS. Reported from the POINTER
    /// actually in use rather than from the device: a laptop with a touchscreen is honestly both,
    /// and whichever the user just touched is the truthful answer.</summary>
    public static void SetCoarsePointer(bool coarse)
    {
        if (_doc is null) return;
        var next = coarse ? InputProfile.Touch : InputProfile.Desktop;
        if (_doc.InputProfile == next) return;
        _doc.InputProfile = next;
        _dirty = true;
    }

    /// <summary>How much of the BOTTOM of the canvas is covered by something the page did not
    /// draw, in CSS pixels — in practice the soft keyboard.
    ///
    /// <para>A phone browser does not resize the page when its keyboard opens: it shrinks the
    /// <c>visualViewport</c> and leaves the layout — and so the canvas — the size it was, with the
    /// keyboard over the bottom half. The page reports the covered part here and the app is laid
    /// out in what is left, which turns this host's keyboard into the same thing Android's is: a
    /// shorter viewport. The engine does the rest, and does it once for every host — a focused
    /// field is scrolled, or the page panned, until it is on screen
    /// (<see cref="CupriDocument.ViewportPanY"/>).</para>
    ///
    /// <para>Zero whenever the browser resizes the page itself
    /// (<c>interactive-widget=resizes-content</c>), since the canvas is then already short.</para></summary>
    public static void SetViewportInset(double bottomCssPx)
    {
        var next = double.IsFinite(bottomCssPx) ? Math.Max(0, (int)Math.Round(bottomCssPx)) : 0;
        if (next == _insetBottom) return;
        _insetBottom = next;
        _dirty = true;
    }

    // ---- keyboard, clipboard, IME --------------------------------------------------------------

    public static void KeyChar(string text) { if (_doc?.DispatchKey(text, EditKey.None) == true) _dirty = true; }
    public static void EditKeyPress(int code, int mods)
    { if (_doc?.DispatchKey(null, (EditKey)code, (KeyMods)mods) == true) _dirty = true; }

    /// <summary>A key let go. The page sends this for a controller's D-pad and face buttons, which
    /// it polls rather than receives as events — so unlike a keyboard it always knows the release
    /// happened, and the engine gets held state for free.</summary>
    public static void EditKeyRelease(int code)
    { if (_doc?.DispatchKeyUp((EditKey)code) == true) _dirty = true; }

    /// <summary>The left stick, −1..1, y DOWN positive — which is what the Gamepad API's axis 1
    /// already reports, so nothing is flipped on the way in. Safe to call every frame: the driver
    /// edge-detects, so a stick held over moves the selection once rather than once per frame.</summary>
    public static void GamepadStick(double x, double y)
    {
        if (_doc is null) return;
        if (_doc.DispatchGamepadStick((float)x, (float)y)) _dirty = true;
    }

    /// <summary>A controller's D-pad or face button — separate from <see cref="EditKeyPress"/> even
    /// though it stands for the same key, so an app that owns its own input source can silence the
    /// host's pad while keeping its keyboard.</summary>
    public static void GamepadKey(int code, int down)
    {
        if (_doc is null) return;
        if (_doc.DispatchGamepadKey((EditKey)code, down != 0)) _dirty = true;
    }

    /// <summary>The page saw a pad connect. <paramref name="standard"/> is whether the browser gave
    /// it the standard mapping — false means the button indices below are a guess.</summary>
    public static void GamepadConnected(string name, int standard) =>
        _doc?.ReportGamepadConnected(new GamepadInfo(name, "web", Recognised: standard != 0));

    /// <summary>Every held key forgotten — the page calls this when the tab loses focus, because the
    /// release of anything down at that moment is delivered to whoever has focus next and never to
    /// us. A direction remembered as held for ever would make the next press read as a corner.</summary>
    public static void ReleaseAllKeys() => _doc?.ReleaseAllKeys();

    /// <summary>A Ctrl/Cmd + letter chord. Returns whether the engine took it, so the page can
    /// preventDefault only then and otherwise leave the browser its own shortcuts.</summary>
    public static bool KeyChord(string text, int mods)
    {
        var handled = _doc?.DispatchKey(text, EditKey.None, (KeyMods)mods) == true;
        if (handled) _dirty = true;
        return handled;
    }

    public static void SetComposition(string text) { if (_doc?.SetComposition(text) == true) _dirty = true; }
    public static void CommitComposition(string text) { if (_doc?.CommitComposition(text) == true) _dirty = true; }
    public static void CancelComposition() { if (_doc?.ClearComposition() == true) _dirty = true; }

    public static string? CopySelection() => _doc?.CopySelection();
    public static string? CutSelection() { var t = _doc?.CutSelection(); _dirty = true; return t; }
    public static void Undo() { if (_doc?.Undo() == true) _dirty = true; }
    public static void Redo() { if (_doc?.Redo() == true) _dirty = true; }

    // ---- video events pushed in from the page --------------------------------------------------
    // The browser owns playback; these are its truth arriving. Shared, because what they do to a
    // player is the same wherever the call came from — only the declaration that receives them is
    // host-specific.

    public static void VideoMeta(int id, double duration, int width, int height)
    {
        if (!WebFeatures.Video || _video?.Get(id) is not { } p) return;
        p.DurationSeconds = duration;
        p.Natural = width > 0 && height > 0 ? (width, height) : null;
        _dirty = true;   // intrinsic size may reflow the element
    }

    public static void VideoReady(int id)
    {
        if (!WebFeatures.Video) return;
        if (_video?.Get(id) is not { } p) return;
        p.Ready = true;  // HostComposited flips on → the next paint punches the hole
        _dirty = true;
    }

    /// <summary>The browser's own play/pause truth, autoplay-policy rejections included: the
    /// engine's controls follow it, so they can never claim a playback the browser refused.</summary>
    public static void VideoPlayState(int id, bool playing)
    {
        if (!WebFeatures.Video) return;
        if (_video?.Get(id) is not { } p) return;
        p.PlayingNow = playing;
        _doc?.Refresh();  // relabel the play/pause control
        _dirty = true;
    }

    public static void VideoTime(int id, double seconds)
    { if (WebFeatures.Video && _video?.Get(id) is { } p) p.PositionSeconds = seconds; }

    public static void VideoEnded(int id) { if (WebFeatures.Video) _video?.Get(id)?.RaiseEnded(); }

    public static bool IsCoarsePointer() => _doc?.InputProfile.CoarsePointer == true;

    /// <summary>True when the app renders as a transparent overlay — the page then makes the canvas
    /// transparent and passes pointer events through wherever nothing is drawn.</summary>
    public static bool IsTransparent() => _transparent;

    /// <summary>The EditKey wire codes, published ONCE. Both pages used to hand-copy these ordinals,
    /// which is the kind of duplicated contract that breaks silently when an enum member moves.</summary>
    public static string EditKeyMap() =>
        $"{{\"Backspace\":{(int)EditKey.Backspace},\"Delete\":{(int)EditKey.Delete}," +
        $"\"ArrowLeft\":{(int)EditKey.Left},\"ArrowRight\":{(int)EditKey.Right}," +
        $"\"Home\":{(int)EditKey.Home},\"End\":{(int)EditKey.End},\"Enter\":{(int)EditKey.Enter}," +
        $"\"ArrowUp\":{(int)EditKey.Up},\"ArrowDown\":{(int)EditKey.Down},\"Escape\":{(int)EditKey.Escape}," +
        $"\"Tab\":{(int)EditKey.Tab},\"ShiftTab\":{(int)EditKey.ShiftTab},\"SelectAll\":{(int)EditKey.SelectAll}}}";
}
