using System.Runtime.InteropServices.JavaScript;

namespace CupriFace.Web;

// The Mono host's half of the browser host: the declarations that reach JS, and nothing else.
// Everything above them — the lifecycle, painting, input, ARIA, IME, clipboard, video — is
// WebHostCore, shared with the NativeAOT host (#79).
//
// Exports are [JSExport] methods the page calls by name; imports are [JSImport] into the module
// main.js registers as "cupri". Both halves ship in this package so they cannot drift.

/// <summary>The JS-facing surface. Internal: an app talks to <see cref="WebHost"/>, never here.</summary>
internal partial class Interop
{
    /// <summary>What WebHost.Run was handed, before Init consumes it.</summary>
    internal static CupriApp? Pending;
    internal static Action<CupriDocument>? Configure;
    internal static bool Started;

    private static readonly MonoBridge Bridge = new();

    // ---- lifecycle -----------------------------------------------------------------------------

    /// <summary>Build the app's document once. Called by main.js after the runtime is resident,
    /// which is after Main has run — so the app WebHost.Run registered is waiting here.</summary>
    [JSExport]
    internal static void Init()
    {
        var app = Pending ?? throw new InvalidOperationException(
            "No app was registered. A CupriFace.Web app's Main must call WebHost.Run(new MyApp()) — " +
            "the host is handed its app there, and the page boots into whatever Main registered.");
        Pending = null;
        Started = true;
        WebHostCore.Init(app, Configure, Bridge);
        // Said rather than left to the first frame's default, so a diagnostics page on this host
        // explains why it is not on the GPU instead of looking like a GPU that failed.
        WebHostCore.ReportRenderer(new RendererInfo(RendererKind.Cpu, WebHostCore.CpuRendererName,
            "this host has no GPU renderer yet (CupriFace.Web.NativeAot has)"));
    }

    /// <summary>The diagnostics call, as on the NativeAOT host: <c>__cupri.rendererState()</c>.</summary>
    [JSExport] internal static string RendererState() => WebHostCore.RendererStateJson();

    [JSExport] internal static bool Tick(int width, int height, float deviceScale, double nowMs) => WebHostCore.Tick(width, height, deviceScale, nowMs);

    // ---- input ---------------------------------------------------------------------------------

    [JSExport] internal static void PointerDown(double x, double y, int clicks) => WebHostCore.PointerDown(x, y, clicks);
    [JSExport] internal static void PointerMove(double x, double y) => WebHostCore.PointerMove(x, y);
    [JSExport] internal static void PointerUp(double x, double y) => WebHostCore.PointerUp(x, y);
    [JSExport] internal static void ContextMenu(double x, double y) => WebHostCore.ContextMenu(x, y);
    [JSExport] internal static bool Wheel(double x, double y, double dy, bool ctrl) => WebHostCore.Wheel(x, y, dy, ctrl);

    [JSExport] internal static void TouchDown(int id, double x, double y, double tMs) => WebHostCore.TouchDown(id, x, y, tMs);
    [JSExport] internal static void TouchMove(int id, double x, double y, double tMs) => WebHostCore.TouchMove(id, x, y, tMs);
    [JSExport] internal static void TouchUp(int id, double x, double y, double tMs) => WebHostCore.TouchUp(id, x, y, tMs);
    [JSExport] internal static void TouchCancel(int id, double tMs) => WebHostCore.TouchCancel(id, tMs);
    [JSExport] internal static void SetCoarsePointer(bool coarse) => WebHostCore.SetCoarsePointer(coarse);
    [JSExport] internal static void SetViewportInset(double bottomCssPx) => WebHostCore.SetViewportInset(bottomCssPx);

    // Files dropped on the canvas. Mono marshals string and byte[] itself, so these are the plain
    // shapes; the NativeAOT host pushes the same sequence through pointers because its ABI has
    // neither. A drop of N files is DropName/DropType/DropFile x N, then one DropCommit.
    [JSExport] internal static void DropName(string name) => WebHostCore.DropName(name);
    [JSExport] internal static void DropType(string mediaType) => WebHostCore.DropType(mediaType);
    [JSExport] internal static void DropFile(int id, double size, bool isDirectory) => WebHostCore.DropFile(id, size, isDirectory);
    [JSExport] internal static void DropCommit(double x, double y) => WebHostCore.DropCommit(x, y);
    [JSExport] internal static void DropOver(double x, double y) => WebHostCore.DropOver(x, y);
    [JSExport] internal static void DropLeave() => WebHostCore.DropLeave();
    [JSExport] internal static bool AcceptsFileDrop() => WebHostCore.AcceptsFileDrop();
    [JSExport] internal static void DropBytes(int token, byte[] bytes) => WebHostCore.DropBytes(token, bytes);
    [JSExport] internal static void DropFailed(int token, string message) => WebHostCore.DropFailed(token, message);

    [JSExport] internal static void KeyChar(string text) => WebHostCore.KeyChar(text);
    [JSExport] internal static void EditKeyPress(int code, int mods) => WebHostCore.EditKeyPress(code, mods);
    [JSExport] internal static void EditKeyRelease(int code) => WebHostCore.EditKeyRelease(code);
    [JSExport] internal static void GamepadStick(double x, double y) => WebHostCore.GamepadStick(x, y);
    [JSExport] internal static void GamepadKey(int code, int down) => WebHostCore.GamepadKey(code, down);
    [JSExport] internal static void GamepadConnected(string name, int standard) => WebHostCore.GamepadConnected(name, standard);
    [JSExport] internal static void ReleaseAllKeys() => WebHostCore.ReleaseAllKeys();
    [JSExport] internal static bool KeyChord(string text, int mods) => WebHostCore.KeyChord(text, mods);
    [JSExport] internal static string EditKeyMap() => WebHostCore.EditKeyMap();

    [JSExport] internal static void SetComposition(string text) => WebHostCore.SetComposition(text);
    [JSExport] internal static void CommitComposition(string text) => WebHostCore.CommitComposition(text);
    [JSExport] internal static void CancelComposition() => WebHostCore.CancelComposition();

    [JSExport] internal static string? CopySelection() => WebHostCore.CopySelection();
    [JSExport] internal static string? CutSelection() => WebHostCore.CutSelection();
    [JSExport] internal static void Undo() => WebHostCore.Undo();
    [JSExport] internal static void Redo() => WebHostCore.Redo();

    /// <summary>The browser's own fullscreen transitions (its Esc never reaches EditKeyPress).</summary>
    [JSExport] internal static void HostFullscreen(bool active) => WebHostCore.NotifyHostFullscreen(active);

    /// <summary>What the host told the engine it is being driven by. Exists so a browser test can
    /// check the CAPABILITY BOUNDARY — that a touch reached the document as a coarse pointer.</summary>
    [JSExport] internal static bool IsCoarsePointer() => WebHostCore.IsCoarsePointer();

    [JSExport] internal static bool IsTransparent() => WebHostCore.IsTransparent();

    /// <summary>The app's ceiling on devicePixelRatio, for the device the page is on. The PAGE sizes
    /// the canvas, so the page is what has to know (#218) — and it re-asks on every sizing, so an app
    /// that answers per device (#227) is answering about the display it is actually on.</summary>
    [JSExport] internal static double MaxDevicePixelRatioFor(double dpr, double cssWidth, double cssHeight) =>
        WebHostCore.MaxDevicePixelRatioFor(dpr, cssWidth, cssHeight);

    /// <summary>How long the page may stop asking for frames (CupriApp.SleepWhenIdle); 0 = do not.</summary>
    [JSExport] internal static double IdleMs(int connectedPads, double nowMs) => WebHostCore.IdleMs(connectedPads, nowMs);

    // ---- accessibility: what the ARIA overlay posts back (main.js forwards a click on, or focus
    // arriving at, a mirror node by its data-path). The same entry points the native bridges use.
    [JSExport] internal static void A11yActivate(string path) => WebHostCore.AccessibilityActivate(path);
    [JSExport] internal static void A11yFocus(string path) => WebHostCore.AccessibilityFocus(path);
    [JSExport] internal static void A11ySetValue(string path, double value) => WebHostCore.AccessibilitySetValue(path, value);

    // The real editing element over the focused field reports its text and selection; a field
    // nobody is editing reports a fill (a password manager) by path.
    [JSExport] internal static void SetEditText(string text, int selStart, int selEnd) => WebHostCore.SetEditText(text, selStart, selEnd);
    [JSExport] internal static void SetEditSelection(int start, int end) => WebHostCore.SetEditSelection(start, end);
    [JSExport] internal static void A11ySetText(string path, string text) => WebHostCore.AccessibilitySetText(path, text);

    // ---- imports (module "cupri", registered by main.js) ---------------------------------------

    // The pixels are copied into the 2D canvas via putImageData; the damage rect narrows the blit
    // to the region this frame actually changed.
    [JSImport("present", "cupri")]
    internal static partial void Present([JSMarshalAs<JSType.MemoryView>] Span<byte> rgba, int width, int height,
        int dx, int dy, int dw, int dh);

    [JSImport("cursor", "cupri")] internal static partial void SetCursor(string name);
    [JSImport("navigate", "cupri")] internal static partial void OpenUrl(string href);
    [JSImport("favicon", "cupri")] internal static partial void SetFavicon(string dataUri);
    [JSImport("clipboardWrite", "cupri")] internal static partial void ClipboardWrite(string text);
    [JSImport("clipboardPaste", "cupri")] internal static partial void ClipboardPaste();
    [JSImport("dropReadRange", "cupri")] internal static partial void DropReadRange(int fileId, int token, double offset, int length);
    [JSImport("a11y", "cupri")] internal static partial void A11y(string html);
    [JSImport("textInput", "cupri")] internal static partial void TextInputJs(
        bool focused, bool numeric, bool multiline, double x, double y);
    [JSImport("windowCommand", "cupri")] internal static partial void WindowCommand(int command);

    [JSImport("videoOpen", "cupri")] internal static partial void VideoOpen(int id, string src);
    [JSImport("underlayOpenCanvas", "cupri")] internal static partial void UnderlayOpenCanvas(int id, string key);
    [JSImport("underlayClose", "cupri")] internal static partial void UnderlayClose(int id);
    [JSImport("videoOpenBytes", "cupri")] internal static partial void VideoOpenBytes(int id,
        [JSMarshalAs<JSType.MemoryView>] Span<byte> bytes);
    [JSImport("videoClose", "cupri")] internal static partial void VideoClose(int id);
    [JSImport("videoPlay", "cupri")] internal static partial void VideoPlay(int id);
    [JSImport("videoPause", "cupri")] internal static partial void VideoPause(int id);
    [JSImport("videoMuted", "cupri")] internal static partial void VideoMuted(int id, bool muted);
    [JSImport("videoVolume", "cupri")] internal static partial void VideoVolume(int id, double volume);
    [JSImport("videoLoop", "cupri")] internal static partial void VideoLoop(int id, bool loop);
    [JSImport("videoSeek", "cupri")] internal static partial void VideoSeek(int id, double seconds);
    [JSImport("underlayRect", "cupri")] internal static partial void UnderlayRect(int id,
        double x, double y, double w, double h,
        double cT, double cR, double cB, double cL,
        bool visible, string fit,
        double ta, double tb, double tc, double td, double te, double tf);
}

/// <summary>The bridge, over Mono's JS interop. Nothing but adaptation: the core asks in plain
/// terms and each method forwards to the matching [JSImport] above.</summary>
internal sealed unsafe class MonoBridge : IWebBridge
{
    public HostKind Host => HostKind.WebInterpreted;

    /// <summary>The one call whose shape differs between the hosts. Mono marshals a MemoryView, so
    /// the address the core hands over becomes a Span here — a view over the same wasm memory, not
    /// a copy, which is what keeps the frame path allocation-free.</summary>
    public void Present(nint pixels, int byteCount, int width, int height, int dx, int dy, int dw, int dh) =>
        Interop.Present(new Span<byte>((void*)pixels, byteCount), width, height, dx, dy, dw, dh);

    public void SetCursor(string cssCursor) => Interop.SetCursor(cssCursor);
    public void Navigate(string href) => Interop.OpenUrl(href);
    public void SetFavicon(string dataUri) => Interop.SetFavicon(dataUri);
    public void ClipboardWrite(string text) => Interop.ClipboardWrite(text);
    public void ClipboardPaste() => Interop.ClipboardPaste();
    public void DropReadRange(int fileId, int token, double offset, int length) =>
        Interop.DropReadRange(fileId, token, offset, length);
    public void PublishAria(string html) => Interop.A11y(html);
    public void SetTextInput(bool focused, bool numeric, bool multiline, double x, double y) =>
        Interop.TextInputJs(focused, numeric, multiline, x, y);
    public void WindowCommand(int command) => Interop.WindowCommand(command);

    public void VideoOpen(int id, string src) => Interop.VideoOpen(id, src);
    public void VideoOpenBytes(int id, byte[] bytes) => Interop.VideoOpenBytes(id, bytes.AsSpan());
    public void VideoClose(int id) => Interop.VideoClose(id);
    public void VideoPlay(int id) => Interop.VideoPlay(id);
    public void VideoPause(int id) => Interop.VideoPause(id);
    public void VideoMuted(int id, bool muted) => Interop.VideoMuted(id, muted);
    public void VideoVolume(int id, double volume) => Interop.VideoVolume(id, volume);
    public void VideoLoop(int id, bool loop) => Interop.VideoLoop(id, loop);
    public void VideoSeek(int id, double seconds) => Interop.VideoSeek(id, seconds);
    public void UnderlayOpenCanvas(int id, string surfaceKey) => Interop.UnderlayOpenCanvas(id, surfaceKey);
    public void UnderlayClose(int id) => Interop.UnderlayClose(id);
    public void UnderlayRect(int id, double x, double y, double w, double h,
                             double clipTop, double clipRight, double clipBottom, double clipLeft,
                             bool visible, string fit,
                             double a, double b, double c, double d, double e, double f) =>
        Interop.UnderlayRect(id, x, y, w, h, clipTop, clipRight, clipBottom, clipLeft, visible, fit, a, b, c, d, e, f);
}
