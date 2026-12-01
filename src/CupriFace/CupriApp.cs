using CupriFace.Components;
using CupriFace.Resources;
using CupriFace.Text;
using SkiaSharp;

namespace CupriFace;

/// <summary>
/// Which host is carrying the app, for the rare decision that genuinely depends on it.
///
/// <para>Almost nothing should. The engine's whole shape is that a document renders the same
/// everywhere, and branching on this is how that stops being true. It exists because performance
/// ceilings are the one place the hosts are NOT interchangeable: the interpreted-wasm host and the
/// compiled-wasm host run the identical document at very different speeds, and no amount of shared
/// code makes an interpreter as fast as ILC output. See <see cref="DeviceProfile"/>.</para>
/// </summary>
public enum HostKind
{
    /// <summary>A host that did not say — including any host written before it could.</summary>
    Unknown,

    /// <summary>The GLFW/SDL desktop shell (<c>CupriFace.Shell</c>).</summary>
    Desktop,

    /// <summary>The Android host (<c>CupriFace.Android</c>).</summary>
    Android,

    /// <summary>Browser, INTERPRETED wasm — <c>CupriFace.Web.Mono</c>. The slow one, by a wide
    /// margin, and the one a ceiling is usually being set for.</summary>
    WebInterpreted,

    /// <summary>Browser, COMPILED wasm — <c>CupriFace.Web.NativeAot</c>, via ILC/LLVM. Roughly an
    /// order of magnitude faster per painted frame than <see cref="WebInterpreted"/>.</summary>
    WebCompiled,
}

/// <summary>
/// What the app is actually running on, when it is deciding a performance ceiling.
///
/// <para><b>The shipped defaults are uniform, deliberately.</b>
/// <see cref="CupriApp.MaxDevicePixelRatio"/> is 2 and <see cref="CupriApp.MaxFrameRate"/> is 120 on
/// every host and every device, because a gesture that feels different depending on which runtime
/// happens to be painting it is a bug, not a feature — and because a default that varies is a
/// default nobody can reason about. This type is the escape hatch for a caller who has measured
/// their own document on their own devices and knows better, which the engine cannot.</para>
///
/// <para>The motivating case (#227): the compiled-wasm host never drops a frame at a ratio of 3, and
/// the interpreted one drops two frames at 2.625. Shipping different ceilings for the two would have
/// meant the same app looking sharper on one host than the other, so the engine ships one number and
/// hands the choice over instead:</para>
///
/// <code>
/// public override float MaxDevicePixelRatioFor(DeviceProfile device) => device.Host switch
/// {
///     HostKind.WebCompiled    => 3f,   // measured safe on this document
///     HostKind.WebInterpreted => 2f,   // the knee is here
///     _                       => base.MaxDevicePixelRatioFor(device),
/// };
/// </code>
///
/// <para>Or on device pixels rather than host, which is what actually costs the time — frame cost
/// rises with the pixel count, and a phone at ratio 3 has more of them than a laptop at 2:</para>
///
/// <code>
/// public override float MaxDevicePixelRatioFor(DeviceProfile device) =>
///     device.Megapixels > 4f ? 2f : 3f;
/// </code>
/// </summary>
/// <param name="Host">Which host is asking. <see cref="HostKind.Unknown"/> from a host that has not
/// been taught to say, so treat it as "no information" rather than as a platform.</param>
/// <param name="DevicePixelRatio">The ratio the device is ASKING for, before any ceiling is applied
/// — the number a decision has to be made about. On the web this is the page's
/// <c>devicePixelRatio</c>.</param>
/// <param name="LogicalWidth">Viewport width in logical (CSS) pixels.</param>
/// <param name="LogicalHeight">Viewport height in logical (CSS) pixels.</param>
public readonly record struct DeviceProfile(
    HostKind Host,
    float DevicePixelRatio,
    float LogicalWidth,
    float LogicalHeight)
{
    /// <summary>Device pixels the next frame would cover at <see cref="DevicePixelRatio"/> — the
    /// quantity frame cost actually tracks, since a ratio costs its square. This is the number to
    /// branch on when the question is "can this device afford it" rather than "which host is
    /// this".</summary>
    public float DevicePixels =>
        LogicalWidth * LogicalHeight * DevicePixelRatio * DevicePixelRatio;

    /// <summary><see cref="DevicePixels"/> in millions, which is the unit the measurements in
    /// <see cref="CupriApp.MaxDevicePixelRatio"/> are quoted in.</summary>
    public float Megapixels => DevicePixels / 1_000_000f;

    /// <summary>True for either browser host — when the question is "is this wasm" rather than which
    /// wasm.</summary>
    public bool IsWeb => Host is HostKind.WebInterpreted or HostKind.WebCompiled;
}

/// <summary>What wakes a host for the next frame of a continuous animation
/// (see <see cref="CupriApp.FramePacingFor"/>).</summary>
public enum FramePacing
{
    /// <summary>A delay of one frame interval, armed when the previous frame finished.</summary>
    Timer,

    /// <summary>The display's own refresh signal, once per refresh.</summary>
    Display,
}

/// <summary>How the document is presented into the window (see <see cref="CupriApp.Present"/>).</summary>
/// <summary>
/// What <see cref="CupriApp.Present"/> hands the host: the logical viewport the document is laid
/// out at, and a scale factor the host applies to the canvas (and divides pointer coordinates by).
///
/// <para>Those three numbers can express every scaling strategy, which is why the engine takes them
/// rather than a mode enum — but "can express" is not "explains", and an app author staring at three
/// floats has to derive the arithmetic themselves. The named constructors below are that arithmetic,
/// written once: <see cref="Responsive"/>, <see cref="Fixed"/>, <see cref="Zoom"/> and
/// <see cref="Hybrid"/>. They used to live in a sample, where nobody looking at the engine could
/// find them.</para>
/// </summary>
/// <param name="LogicalWidth">Viewport width the document lays out at, in CSS pixels.</param>
/// <param name="LogicalHeight">Viewport height the document lays out at, in CSS pixels.</param>
/// <param name="Scale">Factor the host applies when painting; 1 means logical == physical.</param>
public readonly record struct PresentInfo(float LogicalWidth, float LogicalHeight, float Scale)
{
    /// <summary>Scale factors outside this range stop being a design choice and start being a bug —
    /// a zero or a NaN silently lays the document out at an absurd size rather than throwing.</summary>
    public const float MinScale = 0.25f, MaxScale = 4f;

    /// <summary>
    /// <b>Responsive</b> (the default): lay out at the window, scale 1. The page reflows as it
    /// resizes, exactly like a web page — more window means more content visible, not bigger content.
    /// </summary>
    public static PresentInfo Responsive(float windowWidth, float windowHeight) =>
        new(windowWidth, windowHeight, 1f);

    /// <summary>
    /// <b>Fixed</b>: always lay out at the design size, scale 1. The window revealing more space
    /// reveals background rather than reflowing. Right for a layout that is only correct at one size.
    /// </summary>
    public static PresentInfo Fixed(float designWidth, float designHeight) =>
        new(designWidth, designHeight, 1f);

    /// <summary>
    /// <b>Zoom</b>: keep the physical window, shrink the logical viewport, and let the host scale up
    /// — the effect of changing display DPI. Text and vectors are re-rasterised at the new size, so
    /// they stay crisp rather than being resampled.
    /// </summary>
    /// <param name="factor">Clamped to [<see cref="MinScale"/>, <see cref="MaxScale"/>].</param>
    public static PresentInfo Zoom(float windowWidth, float windowHeight, float factor)
    {
        var z = float.IsFinite(factor) ? Math.Clamp(factor, MinScale, MaxScale) : 1f;
        return new(windowWidth / z, windowHeight / z, z);
    }

    /// <summary>
    /// <b>Hybrid zoom</b>: zoom to whichever axis is tighter, and let the other one reflow.
    ///
    /// <para><c>z = min(windowW / designW, windowH / designH)</c>. The tighter axis ends up at design
    /// scale — so a layout tuned for <paramref name="designWidth"/> is never squeezed below it — while
    /// the roomier axis gets extra logical space and reflows into it. On a wide monitor that means
    /// "fill the height, spread out".</para>
    ///
    /// <para>The usual choice for mixed content, because pure <see cref="Zoom"/> letterboxes and pure
    /// <see cref="Responsive"/> lets a narrow window crush a layout that assumed room.</para>
    ///
    /// <para><b>It scales DOWN as readily as up, and on a phone that is rarely what is wanted.</b>
    /// The logical viewport is <c>window / z</c>, so with <c>z &lt; 1</c> it is never narrower than
    /// the design width — a 1280-wide design on a 412dp phone lays out at 1280 logical and paints at
    /// 0.32x, which is 14px text at about 4.5dp, and no <c>@media (max-width: …)</c> below 1280 can
    /// ever match. A layout with a desktop design size that must also meet a phone wants
    /// <see cref="Adaptive"/>, which spends surplus without ever crushing.</para>
    /// </summary>
    /// <example>
    /// <code>
    /// public override int Width =&gt; 940;      // the size the layout was designed at
    /// public override int Height =&gt; 720;
    /// public override PresentInfo Present(float w, float h) =&gt; PresentInfo.Hybrid(w, h, Width, Height);
    /// </code>
    /// </example>
    public static PresentInfo Hybrid(float windowWidth, float windowHeight,
                                     float designWidth, float designHeight)
    {
        // A zero or negative design size would divide to infinity and lay out at nothing; treat it as
        // "no design size given" and reflow, which is the harmless answer rather than a blank window.
        if (designWidth <= 0 || designHeight <= 0) return Responsive(windowWidth, windowHeight);
        return Zoom(windowWidth, windowHeight,
                    MathF.Min(windowWidth / designWidth, windowHeight / designHeight));
    }

    /// <summary>
    /// <b>Adaptive</b>: spends surplus, never crushes. <see cref="Hybrid"/> above the design size,
    /// plain <see cref="Responsive"/> below it — so a big monitor gets bigger content and a small
    /// screen gets a real viewport and reflows.
    ///
    /// <para>This is the one to reach for when a layout has a DESKTOP design size and must also meet
    /// a phone. Hybrid cannot: its scale falls below 1 there, and since the logical viewport is
    /// <c>window / z</c>, that makes the viewport WIDER than the design — so the layout never sees a
    /// narrow viewport, no <c>max-width</c> breakpoint can match, and the only thing that changes is
    /// that everything gets smaller. A 1280-wide design on a 412dp phone lays out at 1280 logical
    /// and paints at 0.32x: 14px text at about 4.5dp, and nothing an author writes can respond to
    /// it. Clamping the scale at 1 turns that back into the 412dp viewport the phone actually has,
    /// which is what <c>@media</c> is evaluated against.</para>
    ///
    /// <para>(A layout designed phone-first wants no override at all: <see cref="Responsive"/> is
    /// the default, and there logical pixels ARE density-independent pixels.)</para>
    /// </summary>
    /// <example>
    /// <code>
    /// public override int Width =&gt; 1280;     // the size the layout was designed at
    /// public override int Height =&gt; 800;
    /// public override PresentInfo Present(float w, float h) =&gt; PresentInfo.Adaptive(w, h, Width, Height);
    /// </code>
    /// </example>
    public static PresentInfo Adaptive(float windowWidth, float windowHeight,
                                       float designWidth, float designHeight)
    {
        if (designWidth <= 0 || designHeight <= 0) return Responsive(windowWidth, windowHeight);
        var z = MathF.Min(windowWidth / designWidth, windowHeight / designHeight);
        return z <= 1f ? Responsive(windowWidth, windowHeight) : Zoom(windowWidth, windowHeight, z);
    }
}

/// <summary>
/// A portable application definition: markup, styles, components, model, and behaviour —
/// with **no** windowing or platform dependency. The same subclass runs on a desktop host
/// (GL/SDL window) or a web host (WASM → &lt;canvas&gt;); "exporting to a website" is just
/// recompiling this class against the web host. See <c>DesktopHost</c> and <c>CupriView</c>.
/// </summary>
public abstract class CupriApp
{
    /// <summary>Raised when application UI wants to place text on the host clipboard. Desktop and
    /// web hosts can service the request without leaking platform clipboard APIs into the app.</summary>
    public event Action<string>? ClipboardWriteRequested;

    /// <summary>Ask the current host to place text on its clipboard. Returns false when the host
    /// has not supplied clipboard support.</summary>
    protected bool TryWriteClipboard(string text)
    {
        var handler = ClipboardWriteRequested;
        if (handler is null)
        {
            return false;
        }

        handler(text);
        return true;
    }

    /// <summary>Where the markup is loaded from (embedded resource, file, or URL). Preferred over
    /// overriding <see cref="Html"/> directly — see <see cref="EmbeddedAsset"/>.</summary>
    protected virtual CupriSource? MarkupSource => null;

    /// <summary>Where the stylesheet is loaded from. Optional (an app may inline all CSS in its markup).</summary>
    protected virtual CupriSource? StyleSource => null;

    /// <summary>The document markup. Defaults to reading <see cref="MarkupSource"/>; override either.</summary>
    public virtual string Html => MarkupSource?.ReadText()
        ?? throw new InvalidOperationException($"{GetType().Name} must override Html or MarkupSource.");

    /// <summary>The stylesheet. Defaults to reading <see cref="StyleSource"/> (empty if none).</summary>
    public virtual string Css => StyleSource?.ReadText() ?? "";

    /// <summary>Convenience: an embedded resource in this app's own assembly, e.g.
    /// <c>EmbeddedAsset("Assets/App.html")</c>. The generated <c>Assets</c> class is the typed way.</summary>
    protected CupriSource EmbeddedAsset(string logicalName) => CupriSource.Embedded(GetType().Assembly, logicalName);

    /// <summary>Optional application icon as raw image-file bytes (PNG/JPEG). Hosts adapt it to their
    /// platform: the desktop windows decode it and set the OS window/taskbar icon, the web hosts point
    /// the page's favicon at it, and the Android host badges the recents card with it. Typically an
    /// embedded resource: <c>EmbeddedAsset("Assets/logo.png").ReadBytes()</c>.
    ///
    /// This is the icon of a RUNNING app. The icon of an installed one — a Windows <c>.exe</c>, an
    /// Android launcher entry — is read out of the built file before any of this code exists, so it
    /// is set by the build (<c>ApplicationIcon</c>, an <c>ic_launcher</c> resource), never here.</summary>
    public virtual byte[]? Icon => null;

    /// <summary>The <see cref="Icon"/> encoded as a <c>data:</c> URI, or null when there is no icon.
    /// The media type is sniffed from the bytes rather than assumed, so a JPEG is not announced as a
    /// PNG. Web hosts hand this straight to <c>&lt;link rel="icon"&gt;</c>.</summary>
    public string? IconDataUri
    {
        get
        {
            if (Icon is not { Length: > 3 } bytes) return null;   // virtual: read once, it may hit a resource stream
            var png = bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47;
            return $"data:{(png ? "image/png" : "image/jpeg")};base64,{Convert.ToBase64String(bytes)}";
        }
    }

    public virtual string Title => "CupriFace App";
    public virtual int Width => 800;
    public virtual int Height => 600;
    public virtual SKColor Background => SKColors.White;

    /// <summary>Render with a transparent background so the UI composites over what's behind it — the
    /// desktop (a transparent GL window) or an HTML page (a transparent canvas overlay). The host
    /// clears to transparent instead of <see cref="Background"/>.</summary>
    public virtual bool Transparent => false;

    /// <summary>Borderless window — no title bar or chrome (for HUDs / overlays).</summary>
    public virtual bool Frameless => false;

    /// <summary>Keep the window above other windows (always-on-top).</summary>
    public virtual bool TopMost => false;

    /// <summary>Hide the native window instead of exiting when its close button is pressed, and
    /// provide a notification-area icon for restoring or explicitly closing the application.
    /// Currently implemented by the Windows desktop host.</summary>
    public virtual bool CloseToTray => false;

    /// <summary>Label for the explicit exit command in the notification-area menu.</summary>
    public virtual string TrayCloseLabel => $"Close {Title}";

    /// <summary>Request dark native title-bar and border chrome from desktop hosts that support it.
    /// Other hosts and older operating-system versions safely ignore the preference.</summary>
    public virtual bool DarkWindowChrome => false;

    /// <summary>Allow unmuted <c>&lt;cupri-video autoplay&gt;</c> playback. Disabled by default for
    /// browser compatibility; native-only applications may opt in.</summary>
    public virtual bool AllowUnmutedVideoAutoplay => false;

    /// <summary>
    /// When a mouse press inside a <c>data-drag-scroll</c> scroller activates what it landed on. An
    /// APPLICATION defaults to <see cref="Interaction.PointerActivation.OnRelease"/>: a down + up
    /// over the same control is the click, and a press that travels into a pan activates nothing —
    /// which is what a finger has always done here, so a carousel behaves the same under both.
    ///
    /// <para>It reaches NOTHING else. A control outside a pannable scroller has no gesture to lose
    /// its click to, so there is nothing to wait for and it still activates on the press.</para>
    ///
    /// <para>The engine itself still defaults to <see cref="Interaction.PointerActivation.OnPress"/>
    /// (<see cref="CupriDocument.MouseActivation"/>), because a synthesised click — a test, an
    /// accessibility action, a host replaying input — is already a COMPLETED click and has no
    /// release to wait for. The default differs between the two deliberately.</para>
    ///
    /// <para>Override this to <see cref="Interaction.PointerActivation.OnPress"/> for an
    /// application that would rather intercept the press itself.</para>
    /// </summary>
    public virtual Interaction.PointerActivation MouseActivation => Interaction.PointerActivation.OnRelease;

    /// <summary>How long a FULLSCREEN video's control bar stays up once playback is running, in
    /// seconds. Default 3; zero or less keeps it up for ever. See
    /// <see cref="CupriDocument.FullscreenControlsHideSeconds"/> for the exact rules — notably that
    /// a paused video keeps its controls and that any tap brings them back.</summary>
    public virtual double FullscreenControlsHideSeconds => 3;

    /// <summary>How much of the scrollport to keep clear beyond a control that keyboard or
    /// controller focus has scrolled into view, in document units. Default 48 — about one row, so
    /// the user can see what they are about to move onto. See
    /// <see cref="CupriDocument.FocusScrollMargin"/>.</summary>
    public virtual float FocusScrollMargin => 48;

    /// <summary>Opt in to the commit-snapshot render-thread split (DESIGN §7.2): the UI thread builds
    /// the display list and a background thread rasterises it, so rasterisation never blocks input.
    /// Wired for the CPU/SDL software path; the GL path renders inline. Default off.</summary>
    public virtual bool ThreadedRender => false;

    /// <summary>
    /// Run the desktop window DPI-aware, so the OS reports the monitor's scale instead of
    /// bitmap-stretching the process. <b>Default on</b> (#137).
    ///
    /// <para>On Windows this asks for Per-Monitor-V2 before the window is created. It is a REQUEST:
    /// an executable whose manifest already declares an awareness keeps that choice, and so does an
    /// app that set one itself before calling <c>DesktopHost.Run</c> — a library must not overrule
    /// an application that has decided this for itself.</para>
    ///
    /// <para>Turning it off restores the pre-#137 behaviour: the document is laid out in physical
    /// pixels and Windows scales the result, which is softer above 100% but is what apps written
    /// against the old host assumed. The <c>CUPRIFACE_DPI=0</c> environment variable does the same
    /// thing without a rebuild.</para>
    ///
    /// <para>Other hosts ignore this: the browser and Android are told their scale by the platform
    /// and have no awareness mode to declare.</para>
    /// </summary>
    public virtual bool DpiAware => true;

    /// <summary>
    /// Keep following the monitor's scale after startup, so dragging the window between displays of
    /// different DPI re-lays-out at the new one. <b>Default on</b>, checked once per frame tick.
    ///
    /// <para>Only meaningful when <see cref="DpiAware"/> is on — with awareness off the scale is
    /// pinned at 1 and there is nothing to follow. Leaving awareness ON and this OFF is the one
    /// combination worth avoiding: the framebuffer would resize on a monitor change while the scale
    /// used to lay out stayed stale, so the UI would be wrong until the next resize.</para>
    ///
    /// <para>Off is for an app that is content to be correct for the monitor it started on and would
    /// rather not pay a per-frame DPI query — a single-monitor kiosk, say.</para>
    /// </summary>
    public virtual bool TrackMonitorDpi => true;

    /// <summary>
    /// The highest device-pixel ratio this app is willing to rasterise at. <b>Default 2</b>, which
    /// is sharp on every current display and is what canvas applications conventionally settle on.
    ///
    /// <para><b>Two is where the MONO host's frame budget runs out, measured.</b> Frame pace during
    /// a fling, phone viewport, p90 over three runs each — p90 rather than median, because the
    /// median is pinned at one vsync (16.7 ms) everywhere and says nothing at all:</para>
    ///
    /// <code>
    ///   dpr        pixels     Mono       NativeAOT
    ///   1          0.35 MP    33.3 ms    16.7 ms
    ///   1.5        0.78 MP    33.3 ms    16.7 ms
    ///   2          1.38 MP    33.3 ms    16.7 ms    &lt;- Mono's knee is here
    ///   2.625      2.38 MP    50.0 ms    16.7 ms
    ///   3          3.11 MP    50.0 ms    16.7 ms
    /// </code>
    ///
    /// <para>Mono is flat to 2 and then drops a whole extra frame at 2.625, reproducible to 0.1 ms.
    /// So 2 is the last ratio that costs it nothing, which is what a ceiling should be: the
    /// difference between 2x and 2.625x at arm's length is very small, and the difference between
    /// one dropped frame and two is not.</para>
    ///
    /// <para><b>NativeAOT never drops a frame at all, even at 3.</b> Its budget is not the
    /// constraint, so on that host this default is conservative and an app that wants a sharper
    /// panel can simply raise it — 3 is measured safe there for a document of the Showcase's weight.
    /// The hosts deliberately do NOT carry different defaults (#227): the same app looking sharper on
    /// one runtime than another is a divergence nobody asked for, and a default that varies by
    /// platform is one no caller can reason about. Override
    /// <see cref="MaxDevicePixelRatioFor(DeviceProfile)"/> to make that choice per device or per
    /// host, having measured your own document.</para>
    ///
    /// <para>Originally justified by a browser-gate failure, and that justification was wrong: the
    /// gate was flaky for an unrelated reason (#223 — a synthetic gesture's timestamps, nothing to
    /// do with pixels). The number survived being re-derived; the reasoning did not. Measured on one
    /// machine against the Showcase, so a much heavier document may have a lower knee — which is
    /// what this property is for.</para>
    ///
    /// <para>Raise it for a still image, a poster or a screenshot tool, where frame rate is not the
    /// currency. Lower it — 1.5, or 1 — for a heavy document on a slow runtime. Values are clamped
    /// to a sane range, and a value below 1 still renders, just softly.</para>
    ///
    /// <para>Honoured by the WEB hosts today, where the page owns the canvas and the ratio is a
    /// browser fact the app cannot otherwise reach. The desktop host takes its scale from the
    /// monitor via <see cref="DpiAware"/> and does not cap it; Android is told its density by the
    /// platform.</para>
    /// </summary>
    public virtual float MaxDevicePixelRatio => 2f;

    /// <summary>
    /// The devicePixelRatio ceiling for THIS device, given what the host can tell us about it.
    /// Defaults to <see cref="MaxDevicePixelRatio"/> — the same number everywhere, which is the
    /// point of it.
    ///
    /// <para>Override this instead of the property when the right ceiling is not one number: a host
    /// that can afford more (the compiled-wasm host measures safe at 3 where the interpreted one
    /// does not), a screen whose pixel count has already spent the budget, or a device you have
    /// measured and the engine has not. <see cref="DeviceProfile"/> carries worked examples of each
    /// and explains why the defaults are uniform.</para>
    ///
    /// <para>Consulted whenever the canvas is sized, not once at startup, so a window dragged to a
    /// different monitor gets a fresh answer. It must therefore be CHEAP and it must be a pure
    /// function of its argument — anything expensive belongs in a field the constructor filled.</para>
    ///
    /// <para>Honoured by the web hosts, where the page owns the backing store and the ratio is a
    /// browser fact the app cannot otherwise reach. Desktop and Android take their scale from the OS
    /// and do not cap it: there the ratio is the user's own display preference, and quietly
    /// rendering below it would make text soft on a machine that asked for sharp text.</para>
    /// </summary>
    public virtual float MaxDevicePixelRatioFor(DeviceProfile device) => MaxDevicePixelRatio;

    /// <summary>
    /// The most frames per second a CONTINUOUS animation may drive. <b>Default 120</b>; zero or
    /// negative means no ceiling, and the host paints as often as its frame source offers.
    ///
    /// <para>This throttles the animation DRIVE only. Anything the user did — a click, a key, a
    /// finger — marks the document dirty and paints on the very next frame regardless, because an
    /// interaction that waits for a frame budget is an interaction that feels broken. A frame is
    /// still only painted when something actually changed, and only the damaged region is blitted;
    /// this is a ceiling on top of that, not a replacement for it.</para>
    ///
    /// <para><b>Nothing here changes how an animation LOOKS over time.</b> Every animated subsystem
    /// in the engine is time-based, not frame-based: <c>@keyframes</c>, transitions, the mask peek
    /// and toasts all compute their phase from an absolute clock, while the fling, overscroll and
    /// reorder easing integrate a real <c>dt</c>. Halving the frame rate makes motion coarser, never
    /// slower or shorter. That is exactly why a ceiling is safe to have.</para>
    ///
    /// <para>Raise it for a high-refresh panel, or set it to 0 and let vsync decide. Lower it to
    /// spend less battery on a page that animates constantly. It applies identically on every host;
    /// the web hosts previously carried a hard-coded 30 fps gate of their own, which meant the
    /// NativeAOT host — whose painted frames measure ~7.5 ms, so roughly 130 fps of capability —
    /// was held to a quarter of what it could draw for no reason a caller could see or change.</para>
    /// </summary>
    public virtual float MaxFrameRate => 120f;

    /// <summary>
    /// The animation frame ceiling for THIS device. Defaults to <see cref="MaxFrameRate"/>, the same
    /// on every host — see <see cref="DeviceProfile"/> for why that is the default and how to
    /// override it per device.
    ///
    /// <para>Override it to spend the budget where the device has one: 120 on a high-refresh panel
    /// and 60 on a phone that is going to be holding a battery, say. Lowering it does not slow any
    /// animation down — every animated subsystem integrates real time (see
    /// <see cref="MaxFrameRate"/>) — it only makes motion coarser.</para>
    ///
    /// <para>Consulted every frame, so it must be cheap and side-effect free.</para>
    /// </summary>
    public virtual float MaxFrameRateFor(DeviceProfile device) => MaxFrameRate;

    /// <summary>
    /// Whether a GPU host keeps the frame it drew and repaints only what changed, instead of
    /// rasterising the whole document again for every frame.
    ///
    /// <para>A GL window's back buffer is gone after each swap, so the only way such a host could
    /// draw was to clear and redraw everything — for a caret, a hover, one turn of a spinner. With
    /// this on, the document is drawn into a surface the size of the window that the host keeps
    /// (see <see cref="Paint.RetainedFrame"/>), only the damaged part of it is repainted, and the
    /// window is given a copy. It costs one window-sized render target and saves the rest of the
    /// frame, which on a phone at three times the density is most of it.</para>
    ///
    /// <para><b>On for the desktop GL window; off on Android, where a phone measured no gain.</b> Override it to return <c>true</c> to turn it on there — that is the whole of
    /// the opt-in — or <c>false</c> to turn it off anywhere. The web hosts and the software window
    /// already draw this way, on a canvas that keeps its pixels, and do not consult it.</para>
    ///
    /// <para>What is known: on a desktop GPU a page with a fifth of the window animating drew in
    /// 6.0 ms against 7.0 ms. On the Android emulator, whose GL is rasterised on the CPU, it was
    /// SLOWER — 40 fps against 44 — because there the extra window-sized copy costs more than the
    /// repaint it saves. On a phone's GPU (a Pixel 10 Pro Fold, <c>samples/AndroidFrameLab</c>) it
    /// made no difference that could be measured: frame rate, frame intervals and process CPU were
    /// within run-to-run noise in every scene, including one where a few thousand pixels changed a
    /// frame. With nothing to gain and a window-sized render target to pay, the default there stays
    /// off. A host logs which way it is drawing.</para>
    ///
    /// <para>Consulted every frame, so it must be cheap and side-effect free.</para>
    /// </summary>
    public virtual bool RetainFrame(DeviceProfile device) => device.Host == HostKind.Desktop;

    /// <summary>
    /// What wakes the host for the next frame of a continuous animation. <b>Default
    /// <see cref="FramePacing.Display"/></b>. Only the Android host consults it: a browser is
    /// always paced by <c>requestAnimationFrame</c> and a desktop window by its swap.
    ///
    /// <para><see cref="FramePacing.Display"/> takes the wake from the display's own refresh
    /// (<c>Choreographer</c>), which arrives once per refresh however long the frame before it
    /// took; the ceiling is applied by letting refreshes go by. <see cref="FramePacing.Timer"/>,
    /// what releases before this one did, arms a delay of one frame interval when a frame
    /// FINISHES, so the period is the frame's own cost plus the interval and the animation never
    /// reaches the ceiling it was given.</para>
    ///
    /// <para>Measured on a Pixel 10 Pro Fold (120 Hz) with <c>samples/AndroidFrameLab</c>: at a
    /// ceiling of 120 the timer drew 95–98 fps where the display drew 120; at a ceiling of 60 the
    /// timer drew 50–54 where the display drew 60. The CPU cost per frame was about the same or less.
    /// Return <see cref="FramePacing.Timer"/> to go back to the old wake; logcat says
    /// <c>pacing: display</c> or <c>pacing: timer</c> once an animation is running.</para>
    ///
    /// <para>Consulted every animated frame, so it must be cheap and side-effect free.</para>
    /// </summary>
    public virtual FramePacing FramePacingFor(DeviceProfile device) => FramePacing.Display;

    /// <summary>
    /// Whether the desktop and browser hosts stop running their frame loop while nothing is
    /// happening. <b>Default <c>false</c></b>: the loop goes on turning, as it always has, and an
    /// idle frame only skips the drawing.
    ///
    /// <para>That idle loop is cheap but it is not nothing: the GL window wakes 125 times a second
    /// to find out it has nothing to do, the software window about 60, and a browser page runs a
    /// <c>requestAnimationFrame</c> callback into wasm on every refresh. On a laptop or a phone that
    /// is a process that never lets the CPU sleep. With this on, a host with nothing to draw waits
    /// for the operating system to hand it an event instead, and a browser page stops asking for
    /// frames.</para>
    ///
    /// <para><b>What wakes it:</b> any input the window or page receives, <c>doc.Post</c> from any
    /// thread, an image or a surface frame arriving, a request from assistive technology, the next
    /// <see cref="RefreshIntervalSeconds"/> tick, and anything that animates. It does not sleep at all while an animation runs, while a
    /// controller the host reads is connected (a pad has to be polled; set
    /// <c>doc.HostGamepadInput = HostGamepad.None</c> if the app does not use one and should sleep
    /// regardless), while the app has a second window open, or while the dev tools are showing.</para>
    ///
    /// <para><b>What it costs, and why it is a choice.</b> Whatever a host only notices by looking
    /// — which is everything not in the list above — is noticed on a heartbeat of a quarter of a
    /// second instead of on the next frame: a value your code changed from another thread without
    /// calling <c>doc.Post</c>, a file the dev tools are watching, a pasted clipboard the browser
    /// handed over late. The heartbeat is what turns a wake the engine failed to ask
    /// for into a short delay rather than a frozen window. The Android host has always worked this
    /// way and does not consult this.</para>
    /// </summary>
    public virtual bool SleepWhenIdle => false;

    /// <summary>
    /// Whether the desktop and Android hosts deliver only the LAST of several pointer moves that
    /// arrived between two frames, as a browser does. <b>Default <c>false</c></b>: every move the
    /// platform reports reaches the document, as it always has.
    ///
    /// <para>Every move costs a hit test and usually a restyle for hover; on a slider, a table
    /// column or a split being dragged it costs a rebuild. All of the moves between two frames are
    /// drawn as one frame, so only the last position is ever seen. A phone samples a finger faster
    /// than it refreshes (240 Hz and up against 60–120) and hands the samples over in one batch per
    /// frame; an SDL window drains a queue of every motion since the last frame.</para>
    ///
    /// <para><b>What does not change.</b> Order: a held move is delivered before any press,
    /// release, wheel notch, key or drop that came after it, and before the frame is drawn, so
    /// nothing sees the pointer anywhere it was not. A fling's speed: on Android the samples a move
    /// stands in for still feed the release velocity (<see cref="Interaction.TouchInput.Sample"/>).
    /// And a pointer an element captured through <c>doc.OnPointer</c> still gets every sample — a
    /// drawing surface wants the whole stroke, which is what <c>getCoalescedEvents</c> is for on
    /// the web.</para>
    ///
    /// <para>The browser hosts do not consult it: browsers already deliver at most one pointer move
    /// per frame. Neither does an SDL window's touch screen (its fingers are delivered as they
    /// come).</para>
    /// </summary>
    public virtual bool CoalescePointerMoves => false;

    /// <summary>Component library available to the markup (defaults to the built-ins).</summary>
    public virtual ComponentRegistry Components => ComponentRegistry.Default();

    /// <summary>Optional bound model for <c>{{...}}</c> interpolation and two-way controls.</summary>
    public virtual object? Model => null;

    /// <summary>Hook to register click handlers etc. after the document is built.</summary>
    public virtual void Configure(CupriDocument document) { }

    /// <summary>
    /// If &gt; 0, the host re-binds the model (<c>doc.Refresh()</c>) at this cadence in seconds,
    /// so computed values that drift over time — e.g. live diagnostics like RAM usage — update
    /// without user interaction. Default 0 = never (re-binds only on interaction).
    /// </summary>
    public virtual double RefreshIntervalSeconds => 0;

    /// <summary>
    /// Given the window size, return the logical viewport the document is laid out at and a scale
    /// factor the host applies. Default = <see cref="PresentInfo.Responsive"/>: lay out at the
    /// window, scale 1, reflowing like a web page.
    ///
    /// <para>Override with one of the named strategies rather than deriving the arithmetic:
    /// <see cref="PresentInfo.Hybrid"/> (zoom the tighter axis, reflow the other — the usual choice
    /// for mixed content), <see cref="PresentInfo.Zoom"/> (DPI-like), or
    /// <see cref="PresentInfo.Fixed"/> (one size, no reflow).</para>
    ///
    /// <para>Called every frame, so it must be cheap and must not allocate.</para>
    /// </summary>
    /// <example>
    /// <code>
    /// public override PresentInfo Present(float w, float h) =&gt; PresentInfo.Hybrid(w, h, Width, Height);
    /// </code>
    /// </example>
    public virtual PresentInfo Present(float windowWidth, float windowHeight) =>
        PresentInfo.Responsive(windowWidth, windowHeight);

    /// <summary>Dev aid: outline every element box in the window (see <see cref="CupriDocument.DebugOverlay"/>).</summary>
    public virtual bool DebugOverlay => false;

    /// <summary>
    /// The key that opens and closes the dev tools panel — the element inspector, the doctor's
    /// findings and the hot-reload status. <b>F12 by default; null leaves every key to the app.</b>
    ///
    /// <para>Only a Debug build of a desktop app has the dev tools at all (see
    /// <see cref="DevTools.CupriDevTools"/>), so in a Release build this is never consulted and the
    /// key reaches the app like any other. In a Debug build the dev tools see the key FIRST; an app
    /// that wants F12 for itself while it is being developed should move them:</para>
    /// <code>
    /// public override KeyChord? DevToolsShortcut =&gt; new(EditKey.F12, KeyMods.Ctrl | KeyMods.Shift);
    /// </code>
    /// <para>Modifiers must match exactly, so with the chord above a plain F12 still reaches the
    /// app.</para>
    /// </summary>
    public virtual Interaction.KeyChord? DevToolsShortcut => new(Interaction.EditKey.F12);

    // For hot reload, which has to know where the markup came from to watch it. Protected members
    // cannot be read from outside the type, and these two have no reason to be public.
    internal CupriSource? MarkupSourceForDevTools => MarkupSource;
    internal CupriSource? StyleSourceForDevTools => StyleSource;

    /// <summary>Fonts registered on every document this app creates, before the model binds —
    /// embedded resources, files or URLs, each read once. The files' own family/weight/style are
    /// used; for declared metadata use an <c>@font-face</c> rule in <see cref="Css"/> instead.</summary>
    public virtual IEnumerable<CupriSource> Fonts => [];

    /// <summary>See <see cref="Text.FontPolicy"/>. <see cref="Text.FontPolicy.RegisteredOnly"/> makes
    /// a family with no registered face an error and keeps platform fonts out of glyph fallback —
    /// the setting for output that must not depend on the machine.</summary>
    public virtual FontPolicy FontPolicy => FontPolicy.Platform;

    /// <summary>Build a ready-to-render document — identical on every host.</summary>
    public CupriDocument CreateDocument()
    {
        var doc = CupriDocument.Load(Html, Css).UseComponents(Components).UseImages(GetType().Assembly);
        doc.FontPolicy = FontPolicy;
        doc.AllowUnmutedVideoAutoplay = AllowUnmutedVideoAutoplay;
        doc.MouseActivation = MouseActivation;
        doc.FullscreenControlsHideSeconds = FullscreenControlsHideSeconds;
        doc.FocusScrollMargin = FocusScrollMargin;
        foreach (var font in Fonts) doc.LoadFont(font);
        if (Model is { } model) doc.Bind(model);
        doc.DebugOverlay = DebugOverlay;
        Configure(doc);
        return doc;
    }
}
