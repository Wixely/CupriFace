using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using CupriFace.Interaction;

namespace CupriFace.Web;

// The NativeAOT host's half of the browser host: the declarations that reach JS, and nothing else.
// Everything above them — the lifecycle, painting, input, ARIA, IME, clipboard, video — is
// WebHostCore, shared with the Mono host (#79).
//
// There is no Mono runtime here, so no [JSImport]/[JSExport]: exports are UnmanagedCallersOnly over
// the plain C ABI (ints, doubles, UTF-16 pointers) and imports are DllImports bound at link time
// against wwwroot/imports.js. Two consequences run through this file: the ABI has no bool and no
// string, so booleans cross as ints and strings cross as a pointer plus a length.

/// <summary>The JS-facing surface. Public because ILC exports it; an app talks to
/// <see cref="WebHost"/>, never here.</summary>
public static unsafe partial class Interop
{
    /// <summary>What WebHost.Run was handed, before Init consumes it.</summary>
    internal static CupriApp? Pending;
    internal static Action<CupriDocument>? Configure;
    internal static bool Started;

    private static readonly AotBridge Bridge = new();
    private static bool _crashed;

    /// <summary>An exception crossing back into JS would unwind through the C ABI, so every export
    /// catches. Reported once: a failing frame fails ~60 times a second otherwise.</summary>
    private static void Crash(string where, Exception ex)
    {
        if (_crashed) return;
        _crashed = true;
        Console.WriteLine($"[CupriFace] CRASH in {where}: {ex}");
    }

    private static void Guard(string where, Action body)
    { try { body(); } catch (Exception ex) { Crash(where, ex); } }

    // ---- lifecycle -----------------------------------------------------------------------------

    [UnmanagedCallersOnly(EntryPoint = "Init")]
    public static void Init() => Guard("Init", () =>
    {
        var app = Pending ?? throw new InvalidOperationException(
            "No app was registered. A CupriFace.Web.NativeAot app's Main must call " +
            "WebHost.Run(new MyApp()) before the page calls Init.");
        Pending = null;
        Started = true;
        WebHostCore.Init(app, Configure, Bridge);
    });

    [UnmanagedCallersOnly(EntryPoint = "Tick")]
    public static int Tick(int width, int height, float deviceScale, double nowMs)
    {
        // 2: the GPU just failed and the core fell back to the CPU. The page swaps in a fresh canvas
        // (2D, since this one has a WebGL context for good) before the next Tick presents into it.
        try
        {
            var painted = WebHostCore.Tick(width, height, deviceScale, nowMs);
            if (WebHostCore.TakeGpuFallback() is not null) { ReleaseGl(); return 2; }
            return painted ? 1 : 0;
        }
        catch (Exception ex) { Crash("Tick", ex); return 0; }
    }

    // ---- the renderer: the CPU by default; GPU first, when the page opts in ---------------------
    // The GPU renderer is EXPERIMENTAL and off unless the page asks (data-renderer="auto"), so an
    // app updating the package gets no change it did not ask for; UseCpu records the default too.
    // The page drives this, after Init, because only the page owns the canvas: GpuAttach makes a
    // WebGL2 context, the page reads its name and calls GpuStart. Every failure — no context, Skia
    // refusing it, a software-only WebGL, a context lost and never given back, a frame that throws —
    // ends on the CPU path, with the reason in doc.Renderer and the page swapping in a fresh canvas
    // (one that has handed out a WebGL context never hands out a 2D one). Anything that returns 2
    // below means "swap now".

    private static nint _glContext;
    private static WebGlTarget? _gl;

    /// <summary>Make a WebGL2 context on the host canvas and a Skia GPU context on it.</summary>
    /// <param name="allowSoftware">0 refuses a WebGL the browser flags as a major performance
    /// caveat — a software rasteriser such as SwiftShader. A policy, not a measurement: whether one
    /// beats the host's own CPU path has not been measured here, and the CPU path is the one that
    /// has been. 1 takes whatever WebGL there is.</param>
    /// <returns>1 ready (the page then calls <see cref="GpuStart"/>); 2 not available — the reason
    /// is already in doc.Renderer and the page swaps to a fresh 2D canvas.</returns>
    [UnmanagedCallersOnly(EntryPoint = "GpuAttach")]
    public static int GpuAttach(int allowSoftware)
    {
        try
        {
            _glContext = Create(failIfSoftware: allowSoftware == 0);
            if (_glContext <= 0)
            {
                // Say WHICH no: a browser with no WebGL2 at all is a different fact from one whose
                // only WebGL2 is software. Asking again on the same canvas is allowed while it has no
                // context, and the probe is destroyed at once.
                var reason = "the browser gave no WebGL2 context";
                if (allowSoftware == 0)
                {
                    var soft = Create(failIfSoftware: false);
                    if (soft > 0) { DestroyContext(soft); reason = "the browser offers only a software WebGL2 (flagged as a major performance caveat), so the CPU path is used; data-renderer=\"webgl\" accepts it"; }
                }
                CpuBecause(reason);
                return 2;
            }
            _gl = WebGlTarget.TryCreate(() => MakeCurrent(_glContext) == 0, out var why);
            if (_gl is null)
            {
                DestroyContext(_glContext); _glContext = 0;
                CpuBecause(why ?? "Skia's GL backend refused the context");
                return 2;
            }
            return 1;
        }
        catch (Exception ex) { ReleaseGl(); CpuBecause($"setting up the GPU failed: {ex.GetType().Name}: {ex.Message}"); return 2; }
    }

    private static nint Create(bool failIfSoftware)
    {
        ContextAttributes attrs;
        InitAttributes(&attrs);
        attrs.Alpha = 1; attrs.PremultipliedAlpha = 1;       // holes for video and overlays
        attrs.Depth = 0; attrs.Stencil = 1;                  // Skia clips with the stencil
        attrs.Antialias = 0;                                 // Skia antialiases its own edges
        attrs.PreserveDrawingBuffer = 1;                     // damage repaints need last frame
        attrs.FailIfMajorPerformanceCaveat = failIfSoftware ? 1 : 0;
        attrs.MajorVersion = 2; attrs.MinorVersion = 0;
        attrs.EnableExtensionsByDefault = 1;
        fixed (byte* target = HostCanvas) return CreateContext(target, &attrs);
    }

    /// <summary>The page has the context's name (only it can read the unmasked renderer string):
    /// draw on the GPU from the next frame.</summary>
    [UnmanagedCallersOnly(EntryPoint = "GpuStart")]
    public static void GpuStart(int len) => Guard("GpuStart", () =>
    {
        if (_gl is null) return;
        var name = In(len);
        _gl.Name = string.IsNullOrWhiteSpace(name) ? "WebGL2" : $"WebGL2 — {name}";
        WebHostCore.UseGpu(_gl);
    });

    /// <summary>The page asked for the CPU (<c>data-renderer="cpu"</c>): record that it was asked,
    /// so a diagnostics page does not read it as a GPU that failed.</summary>
    [UnmanagedCallersOnly(EntryPoint = "UseCpu")]
    public static void UseCpu(int len) => Guard("UseCpu", () => CpuBecause(In(len)));

    /// <summary>Something only the page can see has ended the GPU path for good — a context lost
    /// and never given back. The page swaps the canvas itself after this returns.</summary>
    [UnmanagedCallersOnly(EntryPoint = "GpuFallback")]
    public static void GpuFallback(int len) => Guard("GpuFallback", () =>
    {
        WebHostCore.FallBackToCpu(In(len));
        WebHostCore.TakeGpuFallback();       // the page is already swapping; nothing to signal
        ReleaseGl();
    });

    /// <summary>The page saw <c>webglcontextlost</c>. Painting stops until the restore.</summary>
    [UnmanagedCallersOnly(EntryPoint = "GpuLost")]
    public static void GpuLost() => Guard("GpuLost", () =>
    {
        if (_gl is null) return;
        _gl.ContextLost();
        WebHostCore.ReportRenderer(new RendererInfo(RendererKind.Gpu, _gl.Name,
            "the WebGL context was lost; waiting for the browser to restore it"));
    });

    /// <summary>The page saw <c>webglcontextrestored</c>: a new Skia context on it and a full
    /// repaint. 1 back on the GPU; 2 the restored context is unusable, so the CPU from here.</summary>
    [UnmanagedCallersOnly(EntryPoint = "GpuRestored")]
    public static int GpuRestored()
    {
        try
        {
            if (_gl is null) return 0;
            if (!_gl.ContextRestored(out _))
            {
                WebHostCore.FallBackToCpu(_gl.Failure ?? "the restored WebGL context could not be used");
                WebHostCore.TakeGpuFallback();
                ReleaseGl();
                return 2;
            }
            WebHostCore.ReportRenderer(new RendererInfo(RendererKind.Gpu, _gl.Name));
            WebHostCore.MarkDirty();
            return 1;
        }
        catch (Exception ex) { Crash("GpuRestored", ex); return 0; }
    }

    /// <summary>The diagnostics call: what the page is drawn with and every change of it, as JSON
    /// (<see cref="WebHostCore.RendererStateJson"/>). <c>__cupri.rendererState()</c> in the page.</summary>
    [UnmanagedCallersOnly(EntryPoint = "RendererState")]
    public static char* RendererState() { try { return Out(WebHostCore.RendererStateJson()); } catch (Exception ex) { Crash("RendererState", ex); return null; } }

    private static void CpuBecause(string reason) =>
        WebHostCore.ReportRenderer(new RendererInfo(RendererKind.Cpu, WebHostCore.CpuRendererName, reason));

    private static void ReleaseGl()
    {
        _gl?.Dispose(); _gl = null;
        if (_glContext > 0) { DestroyContext(_glContext); _glContext = 0; }
    }

    // The canvas main.js finds by id. A selector, because that is what Emscripten's html5 API takes.
    private static ReadOnlySpan<byte> HostCanvas => "#cupri\0"u8;

    [StructLayout(LayoutKind.Sequential)]
    private struct ContextAttributes
    {
        public int Alpha, Depth, Stencil, Antialias, PremultipliedAlpha, PreserveDrawingBuffer;
        public int PowerPreference, FailIfMajorPerformanceCaveat;
        public int MajorVersion, MinorVersion;
        public int EnableExtensionsByDefault, ExplicitSwapControl;
        public int ProxyContextToMainThread, RenderViaOffscreenBackBuffer;
    }

    [DllImport("emscripten", EntryPoint = "emscripten_webgl_init_context_attributes")]
    private static extern void InitAttributes(ContextAttributes* attrs);
    [DllImport("emscripten", EntryPoint = "emscripten_webgl_create_context")]
    private static extern nint CreateContext(byte* target, ContextAttributes* attrs);
    [DllImport("emscripten", EntryPoint = "emscripten_webgl_make_context_current")]
    private static extern int MakeCurrent(nint context);
    [DllImport("emscripten", EntryPoint = "emscripten_webgl_destroy_context")]
    private static extern int DestroyContext(nint context);

    // ---- input ---------------------------------------------------------------------------------

    [UnmanagedCallersOnly(EntryPoint = "PointerDown")]
    public static void PointerDown(double x, double y, int clicks) => Guard("PointerDown", () => WebHostCore.PointerDown(x, y, clicks));

    [UnmanagedCallersOnly(EntryPoint = "PointerMove")]
    public static void PointerMove(double x, double y) => Guard("PointerMove", () => WebHostCore.PointerMove(x, y));

    [UnmanagedCallersOnly(EntryPoint = "PointerUp")]
    public static void PointerUp(double x, double y) => Guard("PointerUp", () => WebHostCore.PointerUp(x, y));

    [UnmanagedCallersOnly(EntryPoint = "ContextMenu")]
    public static void ContextMenu(double x, double y) => Guard("ContextMenu", () => WebHostCore.ContextMenu(x, y));

    [UnmanagedCallersOnly(EntryPoint = "Wheel")]
    public static int Wheel(double x, double y, double dy, int ctrl)
    {
        // Returns whether the host consumed it, so the page knows whether to preventDefault (#219).
        // Not Guard(): that swallows the answer, and swallowing it here means swallowing the chord.
        try { return WebHostCore.Wheel(x, y, dy, ctrl != 0) ? 1 : 0; }
        catch (Exception ex) { Crash("Wheel", ex); return 0; }
    }

    [UnmanagedCallersOnly(EntryPoint = "TouchDown")]
    public static void TouchDown(int id, double x, double y, double tMs) => Guard("TouchDown", () => WebHostCore.TouchDown(id, x, y, tMs));

    [UnmanagedCallersOnly(EntryPoint = "TouchMove")]
    public static void TouchMove(int id, double x, double y, double tMs) => Guard("TouchMove", () => WebHostCore.TouchMove(id, x, y, tMs));

    [UnmanagedCallersOnly(EntryPoint = "TouchUp")]
    public static void TouchUp(int id, double x, double y, double tMs) => Guard("TouchUp", () => WebHostCore.TouchUp(id, x, y, tMs));

    [UnmanagedCallersOnly(EntryPoint = "TouchCancel")]
    public static void TouchCancel(int id, double tMs) => Guard("TouchCancel", () => WebHostCore.TouchCancel(id, tMs));

    [UnmanagedCallersOnly(EntryPoint = "SetCoarsePointer")]
    public static void SetCoarsePointer(int coarse) => Guard("SetCoarsePointer", () => WebHostCore.SetCoarsePointer(coarse != 0));

    [UnmanagedCallersOnly(EntryPoint = "SetViewportInset")]
    public static void SetViewportInset(double bottomCssPx) => Guard("SetViewportInset", () => WebHostCore.SetViewportInset(bottomCssPx));

    [UnmanagedCallersOnly(EntryPoint = "EditKeyPress")]
    public static void EditKeyPress(int code, int mods) => Guard("EditKeyPress", () => WebHostCore.EditKeyPress(code, mods));

    [UnmanagedCallersOnly(EntryPoint = "EditKeyRelease")]
    public static void EditKeyRelease(int code) => Guard("EditKeyRelease", () => WebHostCore.EditKeyRelease(code));

    [UnmanagedCallersOnly(EntryPoint = "GamepadStick")]
    public static void GamepadStick(double x, double y) => Guard("GamepadStick", () => WebHostCore.GamepadStick(x, y));

    [UnmanagedCallersOnly(EntryPoint = "GamepadKey")]
    public static void GamepadKey(int code, int down) => Guard("GamepadKey", () => WebHostCore.GamepadKey(code, down));

    [UnmanagedCallersOnly(EntryPoint = "ReleaseAllKeys")]
    public static void ReleaseAllKeys() => Guard("ReleaseAllKeys", WebHostCore.ReleaseAllKeys);

    [UnmanagedCallersOnly(EntryPoint = "Undo")] public static void Undo() => Guard("Undo", WebHostCore.Undo);
    [UnmanagedCallersOnly(EntryPoint = "Redo")] public static void Redo() => Guard("Redo", WebHostCore.Redo);

    [UnmanagedCallersOnly(EntryPoint = "HostFullscreen")]
    public static void HostFullscreen(int active) => Guard("HostFullscreen", () => WebHostCore.NotifyHostFullscreen(active != 0));

    [UnmanagedCallersOnly(EntryPoint = "IsCoarsePointer")]
    public static int IsCoarsePointer() { try { return WebHostCore.IsCoarsePointer() ? 1 : 0; } catch { return 0; } }

    [UnmanagedCallersOnly(EntryPoint = "IsTransparent")]
    public static int IsTransparent() { try { return WebHostCore.IsTransparent() ? 1 : 0; } catch { return 0; } }

    // The app's ceiling on devicePixelRatio. The PAGE sizes the canvas, so the page is what has to
    // know (#218). Falls back to 2 — the default — rather than 0, which would size it to nothing.
    [UnmanagedCallersOnly(EntryPoint = "MaxDevicePixelRatioFor")]
    public static double MaxDevicePixelRatioFor(double dpr, double cssWidth, double cssHeight)
    { try { return WebHostCore.MaxDevicePixelRatioFor(dpr, cssWidth, cssHeight); } catch { return 2; } }

    // How long the page may stop asking for frames (CupriApp.SleepWhenIdle). 0, "do not", when
    // anything goes wrong: a page that keeps its loop is slower to sleep, never frozen.
    [UnmanagedCallersOnly(EntryPoint = "IdleMs")]
    public static double IdleMs(int connectedPads, double nowMs)
    { try { return WebHostCore.IdleMs(connectedPads, nowMs); } catch { return 0; } }

    // ---- strings in: a shared buffer, because the C ABI has none -------------------------------
    // JS asks for a buffer of N chars, writes UTF-16 into it, then calls the consuming export with
    // the length. One live buffer is enough: all input is dispatched synchronously.

    private static char* _inBuf;
    private static int _inBufChars;

    [UnmanagedCallersOnly(EntryPoint = "TextBuffer")]
    public static char* TextBuffer(int chars)
    {
        if (chars > _inBufChars)
        {
            if (_inBuf is not null) NativeMemory.Free(_inBuf);
            _inBufChars = Math.Max(chars, 256);
            _inBuf = (char*)NativeMemory.Alloc((nuint)(_inBufChars * sizeof(char)));
        }
        return _inBuf;
    }

    private static string In(int len) => new(_inBuf, 0, len);

    [UnmanagedCallersOnly(EntryPoint = "KeyChar")]
    public static void KeyChar(int len) => Guard("KeyChar", () => WebHostCore.KeyChar(In(len)));

    [UnmanagedCallersOnly(EntryPoint = "PasteText")]
    public static void PasteText(int len) => Guard("PasteText", () => WebHostCore.KeyChar(In(len)));

    /// <summary>A pad connected. Its NAME comes through the shared buffer, like every other string
    /// on this host — the C ABI has none — so the page fills TextBuffer first and passes the length.
    /// </summary>
    [UnmanagedCallersOnly(EntryPoint = "GamepadConnected")]
    public static void GamepadConnected(int len, int standard) =>
        Guard("GamepadConnected", () => WebHostCore.GamepadConnected(In(len), standard));

    // ---- files dropped on the canvas -----------------------------------------------------------
    // Strings reuse the shared char buffer above (name, then type, then the file itself), so a drop
    // of N files is DropName/DropType/DropFile x N followed by one DropCommit. Bytes coming BACK
    // need their own buffer, because unlike every other input they are not consumed synchronously:
    // JS asks for one sized to the file, fills it, and then says it is ready.

    [UnmanagedCallersOnly(EntryPoint = "DropName")]
    public static void DropName(int len) => Guard("DropName", () => WebHostCore.DropName(In(len)));

    [UnmanagedCallersOnly(EntryPoint = "DropType")]
    public static void DropType(int len) => Guard("DropType", () => WebHostCore.DropType(In(len)));

    [UnmanagedCallersOnly(EntryPoint = "DropFile")]
    public static void DropFile(int id, double size, int isDirectory) =>
        Guard("DropFile", () => WebHostCore.DropFile(id, size, isDirectory != 0));

    [UnmanagedCallersOnly(EntryPoint = "DropCommit")]
    public static void DropCommit(double x, double y) => Guard("DropCommit", () => WebHostCore.DropCommit(x, y));

    [UnmanagedCallersOnly(EntryPoint = "DropOver")]
    public static void DropOver(double x, double y) => Guard("DropOver", () => WebHostCore.DropOver(x, y));

    [UnmanagedCallersOnly(EntryPoint = "DropLeave")]
    public static void DropLeave() => Guard("DropLeave", WebHostCore.DropLeave);

    [UnmanagedCallersOnly(EntryPoint = "AcceptsFileDrop")]
    public static int AcceptsFileDrop()
    { try { return WebHostCore.AcceptsFileDrop() ? 1 : 0; } catch (Exception ex) { Crash("AcceptsFileDrop", ex); return 0; } }

    // One buffer per outstanding read, because a read is the only input that spans turns: JS awaits
    // the blob, and a second drop can be handled in between. Keyed by token, released on delivery.
    //
    // The buffer is the MANAGED array itself, pinned, rather than native memory copied out of
    // afterwards. That used to cost two copies inside wasm's 4GB address space — the staging
    // allocation and the array — so the NativeAOT host hit the ceiling at half the file size the
    // Mono host did, for no reason: JS can write straight into the array it is going to become.
    private static readonly Dictionary<int, (byte[] Bytes, GCHandle Pin)> _dropBufs = [];

    private static void ReleaseDropBuf(int token, out byte[]? bytes)
    {
        bytes = null;
        if (!_dropBufs.Remove(token, out var held)) return;
        held.Pin.Free();
        bytes = held.Bytes;
    }

    [UnmanagedCallersOnly(EntryPoint = "DropBuffer")]
    public static byte* DropBuffer(int token, int byteLen)
    {
        try
        {
            ReleaseDropBuf(token, out _);                       // a retried read replaces its buffer
            if (byteLen < 0) return null;
            var bytes = new byte[byteLen];
            var pin = GCHandle.Alloc(bytes, GCHandleType.Pinned);
            _dropBufs[token] = (bytes, pin);
            return (byte*)pin.AddrOfPinnedObject();
        }
        catch (Exception ex) { Crash("DropBuffer", ex); return null; }
    }

    [UnmanagedCallersOnly(EntryPoint = "DropBytes")]
    public static void DropBytes(int token, int byteLen) => Guard("DropBytes", () =>
    {
        ReleaseDropBuf(token, out var bytes);
        if (bytes is null) return;
        // A short answer is legal (the file shrank); hand over exactly what arrived.
        WebHostCore.DropBytes(token, byteLen == bytes.Length ? bytes : bytes[..Math.Max(byteLen, 0)]);
    });

    [UnmanagedCallersOnly(EntryPoint = "DropFailed")]
    public static void DropFailed(int len, int token) => Guard("DropFailed", () =>
    {
        ReleaseDropBuf(token, out _);
        WebHostCore.DropFailed(token, In(len));
    });

    [UnmanagedCallersOnly(EntryPoint = "KeyChord")]
    public static int KeyChord(int len, int mods)
    {
        try { return WebHostCore.KeyChord(In(len), mods) ? 1 : 0; }
        catch (Exception ex) { Crash("KeyChord", ex); return 0; }
    }

    [UnmanagedCallersOnly(EntryPoint = "SetComposition")]
    public static void SetComposition(int len) => Guard("SetComposition", () => WebHostCore.SetComposition(In(len)));

    [UnmanagedCallersOnly(EntryPoint = "CommitComposition")]
    public static void CommitComposition(int len) => Guard("CommitComposition", () => WebHostCore.CommitComposition(In(len)));

    [UnmanagedCallersOnly(EntryPoint = "CancelComposition")]
    public static void CancelComposition() => Guard("CancelComposition", WebHostCore.CancelComposition);

    // ---- accessibility: what the ARIA overlay posts back (main.js forwards a click on, or focus
    // arriving at, a mirror node by its data-path, through the same text buffer). The same entry
    // points the native bridges use.

    [UnmanagedCallersOnly(EntryPoint = "A11yActivate")]
    public static void A11yActivate(int len) => Guard("A11yActivate", () => WebHostCore.AccessibilityActivate(In(len)));

    [UnmanagedCallersOnly(EntryPoint = "A11yFocus")]
    public static void A11yFocus(int len) => Guard("A11yFocus", () => WebHostCore.AccessibilityFocus(In(len)));

    [UnmanagedCallersOnly(EntryPoint = "A11ySetValue")]
    public static void A11ySetValue(int len, double value) => Guard("A11ySetValue", () => WebHostCore.AccessibilitySetValue(In(len), value));

    // ---- real editing elements ------------------------------------------------------------------

    [UnmanagedCallersOnly(EntryPoint = "SetEditText")]
    public static void SetEditText(int len, int selStart, int selEnd) =>
        Guard("SetEditText", () => WebHostCore.SetEditText(In(len), selStart, selEnd));

    [UnmanagedCallersOnly(EntryPoint = "SetEditSelection")]
    public static void SetEditSelection(int start, int end) =>
        Guard("SetEditSelection", () => WebHostCore.SetEditSelection(start, end));

    /// <summary>A fill for a field nobody is editing. TWO strings over an ABI with one buffer, so
    /// they arrive concatenated and are split by the first one's length — a path is digits and
    /// slashes, so no delimiter could be both safe and free.</summary>
    [UnmanagedCallersOnly(EntryPoint = "A11ySetText")]
    public static void A11ySetText(int pathLen, int totalLen) => Guard("A11ySetText", () =>
    {
        var both = In(totalLen);
        WebHostCore.AccessibilitySetText(both[..pathLen], both[pathLen..]);
    });

    // ---- strings out: a null-terminated UTF-16 buffer the page reads with UTF16ToString --------

    private static char* _outBuf;
    private static int _outBufChars;

    private static char* Out(string? s)
    {
        if (string.IsNullOrEmpty(s)) return null;
        if (s.Length + 1 > _outBufChars)
        {
            if (_outBuf is not null) NativeMemory.Free(_outBuf);
            _outBufChars = Math.Max(s.Length + 1, 256);
            _outBuf = (char*)NativeMemory.Alloc((nuint)(_outBufChars * sizeof(char)));
        }
        s.CopyTo(new Span<char>(_outBuf, s.Length));
        _outBuf[s.Length] = ' ';
        return _outBuf;
    }

    [UnmanagedCallersOnly(EntryPoint = "CopySelection")]
    public static char* CopySelection() { try { return Out(WebHostCore.CopySelection()); } catch (Exception ex) { Crash("CopySelection", ex); return null; } }

    [UnmanagedCallersOnly(EntryPoint = "CutSelection")]
    public static char* CutSelection() { try { return Out(WebHostCore.CutSelection()); } catch (Exception ex) { Crash("CutSelection", ex); return null; } }

    [UnmanagedCallersOnly(EntryPoint = "EditKeyMap")]
    public static char* EditKeyMap() { try { return Out(WebHostCore.EditKeyMap()); } catch (Exception ex) { Crash("EditKeyMap", ex); return null; } }

    // ---- imports (wwwroot/imports.js; DirectPInvoke("js") binds these at link time) -------------

    [DllImport("js", EntryPoint = "js_present")]
    private static extern void JsPresent(byte* rgba, int width, int height, int dx, int dy, int dw, int dh);

    [DllImport("js", EntryPoint = "js_cursor")] private static extern void JsCursor(char* utf16, int len);
    [DllImport("js", EntryPoint = "js_navigate")] private static extern void JsNavigate(char* utf16, int len);
    [DllImport("js", EntryPoint = "js_favicon")] private static extern void JsFavicon(char* utf16, int len);
    [DllImport("js", EntryPoint = "js_clipboard_write")] private static extern void JsClipboardWrite(char* utf16, int len);
    [DllImport("js", EntryPoint = "js_clipboard_paste")] private static extern void JsClipboardPaste();
    [DllImport("js", EntryPoint = "js_drop_read_range")]
    private static extern void JsDropReadRange(int fileId, int token, double offset, int length);
    [DllImport("js", EntryPoint = "js_a11y")] private static extern void JsA11y(char* utf16, int len);
    [DllImport("js", EntryPoint = "js_text_input")]
    private static extern void JsTextInput(int focused, int numeric, int multiline, double x, double y);
    [DllImport("js", EntryPoint = "js_window_command")] private static extern void JsWindowCommand(int command);

    [DllImport("js", EntryPoint = "js_video_open")] private static extern void JsVideoOpen(int id, char* src, int len);
    [DllImport("js", EntryPoint = "js_video_open_bytes")] private static extern void JsVideoOpenBytes(int id, byte* data, int len);
    [DllImport("js", EntryPoint = "js_video_close")] private static extern void JsVideoClose(int id);
    [DllImport("js", EntryPoint = "js_video_play")] private static extern void JsVideoPlay(int id);
    [DllImport("js", EntryPoint = "js_video_pause")] private static extern void JsVideoPause(int id);
    [DllImport("js", EntryPoint = "js_video_muted")] private static extern void JsVideoMuted(int id, int muted);
    [DllImport("js", EntryPoint = "js_video_volume")] private static extern void JsVideoVolume(int id, double volume);
    [DllImport("js", EntryPoint = "js_video_loop")] private static extern void JsVideoLoop(int id, int loop);
    [DllImport("js", EntryPoint = "js_video_seek")] private static extern void JsVideoSeek(int id, double seconds);
    [DllImport("js", EntryPoint = "js_underlay_open_canvas")] private static extern void JsUnderlayOpenCanvas(int id, char* key, int keyLen);
    [DllImport("js", EntryPoint = "js_underlay_close")] private static extern void JsUnderlayClose(int id);
    [DllImport("js", EntryPoint = "js_underlay_rect")] private static extern void JsUnderlayRect(int id,
        double x, double y, double w, double h,
        double clipTop, double clipRight, double clipBottom, double clipLeft,
        int visible, char* fit, int fitLen,
        double ta, double tb, double tc, double td, double te, double tf); // CSS matrix(a..f)

    // Each string call pins for exactly the duration of the call: the pointer is only valid inside
    // the fixed scope, and every one of these is synchronous on the JS side.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Send(string s, delegate*<char*, int, void> to) { fixed (char* p = s) to(p, s.Length); }

    internal static void SendCursor(string s) => Send(s, &JsCursor);
    internal static void SendNavigate(string s) => Send(s, &JsNavigate);
    internal static void SendFavicon(string s) => Send(s, &JsFavicon);
    internal static void SendClipboardWrite(string s) => Send(s, &JsClipboardWrite);
    internal static void SendA11y(string s) => Send(s, &JsA11y);

    /// <summary>The bridge, over the C ABI. Nothing but adaptation: bools become ints and strings
    /// become a pinned pointer plus a length, because the ABI has neither.</summary>
    internal sealed class AotBridge : IWebBridge
    {
        public HostKind Host => HostKind.WebCompiled;

        /// <summary>The one call whose shape differs between the hosts. Here the address the core
        /// hands over is passed straight through — JS wraps HEAPU8 at it, so nothing is copied.</summary>
        public void Present(nint pixels, int byteCount, int width, int height, int dx, int dy, int dw, int dh) =>
            JsPresent((byte*)pixels, width, height, dx, dy, dw, dh);

        public void SetCursor(string cssCursor) => SendCursor(cssCursor);
        public void Navigate(string href) => SendNavigate(href);
        public void SetFavicon(string dataUri) => SendFavicon(dataUri);
        public void ClipboardWrite(string text) => SendClipboardWrite(text);
        public void ClipboardPaste() => JsClipboardPaste();
        public void DropReadRange(int fileId, int token, double offset, int length) =>
            JsDropReadRange(fileId, token, offset, length);
        public void PublishAria(string html) => SendA11y(html);
        public void SetTextInput(bool focused, bool numeric, bool multiline, double x, double y) =>
            JsTextInput(focused ? 1 : 0, numeric ? 1 : 0, multiline ? 1 : 0, x, y);
        public void WindowCommand(int command) => JsWindowCommand(command);

        public void VideoOpen(int id, string src) { fixed (char* p = src) JsVideoOpen(id, p, src.Length); }
        public void VideoOpenBytes(int id, byte[] bytes) { fixed (byte* p = bytes) JsVideoOpenBytes(id, p, bytes.Length); }
        public void VideoClose(int id) => JsVideoClose(id);
        public void VideoPlay(int id) => JsVideoPlay(id);
        public void VideoPause(int id) => JsVideoPause(id);
        public void VideoMuted(int id, bool muted) => JsVideoMuted(id, muted ? 1 : 0);
        public void VideoVolume(int id, double volume) => JsVideoVolume(id, volume);
        public void VideoLoop(int id, bool loop) => JsVideoLoop(id, loop ? 1 : 0);
        public void VideoSeek(int id, double seconds) => JsVideoSeek(id, seconds);

        public void UnderlayOpenCanvas(int id, string surfaceKey)
        { fixed (char* p = surfaceKey) JsUnderlayOpenCanvas(id, p, surfaceKey.Length); }
        public void UnderlayClose(int id) => JsUnderlayClose(id);

        public void UnderlayRect(int id, double x, double y, double w, double h,
                              double clipTop, double clipRight, double clipBottom, double clipLeft,
                              bool visible, string fit,
                              double a, double b, double c, double d, double e, double f)
        {
            fixed (char* p = fit)
                JsUnderlayRect(id, x, y, w, h, clipTop, clipRight, clipBottom, clipLeft,
                            visible ? 1 : 0, p, fit.Length, a, b, c, d, e, f);
        }
    }
}
