using System.Diagnostics;
using System.Runtime.InteropServices;
using CupriFace.Hosting;
using CupriFace.Interaction;
using Silk.NET.SDL;
using SkiaSharp;

namespace CupriFace.Shell;

/// <summary>
/// CUPRIFACE_KEY_DEBUG=&lt;file.txt&gt;: append one line per keyboard/focus event a window hands the
/// host — BOTH windows write here, because a diagnostic wired into one window once sent this
/// project chasing a "silent" GL window that simply wasn't the window under test. Exists for the
/// same reason as the frame dump: when a machine is reachable only through CI, the window must be
/// able to testify about what it actually received — the hosted-runner keyboard hunt burned five
/// blind runs before anything could say which link broke.
/// </summary>
internal static class KeyDiag
{
    private static readonly string? LogPath = Environment.GetEnvironmentVariable("CUPRIFACE_KEY_DEBUG");

    /// <summary>Whether anything is being written, so a caller can skip SUBSCRIBING rather than
    /// subscribe and discard — the engine's input diagnostics cost nothing while unobserved, and
    /// attaching a listener that throws its lines away would spend that for nothing.</summary>
    public static bool Enabled => LogPath is not null;

    public static void Log(string line)
    {
        if (LogPath is null) return;
        try { File.AppendAllText(LogPath, line + Environment.NewLine); } catch { /* diagnostics never throw */ }
    }
}

/// <summary>
/// Cross-platform no-GPU window (DESIGN.md §7.5). Renders to a CPU <see cref="SKBitmap"/>
/// and presents it through SDL's *software* renderer (a streaming texture), so it needs
/// no OpenGL — works on Windows, macOS, and Linux, including over remote sessions.
/// Frameless transparent windows on Windows present the same bitmap through UpdateLayeredWindow
/// instead of SDL's opaque streaming texture. Other windows keep the SDL software renderer.
/// The opt-in layered GPU mode draws on an off-screen GL surface and reads changed frames back
/// into that bitmap; window/input/presentation stay on this same SDL host.
/// </summary>
public sealed unsafe class SdlSoftwareWindow : IDisposable
{
    // SDL_PIXELFORMAT_ARGB8888 (0xAARRGGBB in a u32 → B,G,R,A in memory ⇒ Bgra8888).
    private const uint PixelFormatArgb8888 = 0x16362004;
    // SDL_PIXELFORMAT_ABGR8888 — R,G,B,A byte order in memory on little-endian (= SDL_PIXELFORMAT_RGBA32).
    private const uint PixelFormatAbgr8888 = 0x16762004;

    private readonly Sdl _sdl = Sdl.GetApi();
    private readonly string _title;
    private readonly FrameStats _stats = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private double _last;

    private int _width, _height;
    private Window* _window;
    private Renderer* _renderer;
    private Texture* _texture;
    private SKBitmap? _bitmap;
    private SKCanvas? _canvas;
    private WindowsAlphaPresenter? _alphaPresenter;
    private LayeredGpuRenderer? _gpuRenderer;
    internal bool UseLayeredGpu { get; set; }
    /// <summary>Draw on a real GL context owned by this SDL window (see <see cref="SdlGlPresenter"/>):
    /// GPU rendering AND touch in one window, which neither of the other two paths can offer.</summary>
    internal bool UseGl { get; set; }

    /// <summary>What this window ended up drawing with, once it is open — GPU when its GL or
    /// layered-GPU path came up, the SDL software renderer otherwise, with the reason when a GPU
    /// path was asked for and refused. DesktopHost reports it to the document.</summary>
    internal RendererInfo Renderer { get; private set; } = new(RendererKind.Cpu, "SDL software renderer");
    private SdlGlPresenter? _gl;
    private bool _registeredAlphaClass;
    private EventFilter? _resizeWatch; // kept alive: fires during the OS modal resize loop

    public event Action<RenderContext>? Render;

    /// <summary>Damage-aware alternative to <see cref="Render"/> (used when set): draw into the RETAINED
    /// bitmap and return the device rect that changed — typically <c>CupriDocument.RenderIncremental</c>'s
    /// result. Null = the frame is unchanged: nothing is uploaded or presented (unless the window was
    /// exposed). A rect uploads just that region of the streaming texture.</summary>
    public Func<RenderContext, SKRectI?>? RenderIncrementalFrame;
    private bool _presentDirty = true; // (re)present the current texture even without a re-render (expose/restore)
    public event Action<float, float, int>? PointerDown;    // x, y, click count (1/2/3)
    public event Action<float, float>? MiddlePointerDown;
    public event Action<float, float>? RightPointerDown;    // right-click → context menu
    public event Action<float, float>? PointerMove;
    /// <summary>Deliver only the last of a run of pointer moves that arrived between two frames
    /// (<see cref="CupriApp.CoalescePointerMoves"/>). Set before <see cref="Run"/>.</summary>
    public bool CoalescePointerMoves { get; set; }
    public event Action<float, float>? PointerUp;
    public event Action<float, float>? MiddlePointerUp;
    public event Action<float, float, float, KeyMods>? PointerWheel; // x, y, deltaY (notches), mods — Ctrl+wheel is zoom

    /// <summary>
    /// A finger, in logical client units: pointer id, phase, x, y (#143).
    ///
    /// <para>Separate from <see cref="PointerDown"/> and friends because a finger is not a mouse:
    /// there can be several at once, each needs its own pointer id, and an id must never collide
    /// with the mouse's — which is fixed at 0. Ids here start at 1.</para>
    ///
    /// <para>Coordinates are NOT clamped to the window. A finger that leaves the window reports
    /// normalised values outside 0..1 (measured on a Steam Deck during a pinch: <c>-0.098</c>), and
    /// that is information, not corruption: a captured drag must keep tracking past the edge, the
    /// same as a mouse dragged out of the window. Hit testing simply finds nothing out there.</para>
    /// </summary>
    public event Action<int, PointerPhase, float, float>? TouchPointer;
    /// <summary>Files dragged in from the OS and dropped: the point, in logical client units, and the
    /// paths. SDL2's drop event carries a filename and a window id and <b>no coordinates</b> (contrast
    /// its mouse events, which have X and Y), so the point comes from a live cursor query at drop
    /// time. SDL2 has no drag-over event at all — <c>Dropbegin</c> arrives with the drop, not before
    /// it — so like the GLFW host this one never raises a drag-over.</summary>
    public event Action<float, float, string[]>? FilesDropped;

    public event Action<string>? TextEntered;               // printable text (IME-aware)
    public event Action<EditKey, KeyMods>? EditKeyPressed;  // key + Shift/Ctrl modifiers
    public event Action<EditKey>? EditKeyReleased;          // the same key let go
    public event Action? FocusLost;                         // every held key is now someone else's
    public event Action<float, float>? GamepadStick;        // left stick, -1..1, y DOWN positive

    // Separate from EditKeyPressed even though they stand for the same keys: an application that owns
    // its own input source switches the host's PAD off and keeps its keyboard, and one event cannot
    // be half-ignored. (down: true = pressed, false = released.)
    public event Action<EditKey, bool>? GamepadKey;
    public event Action<GamepadInfo>? GamepadConnected;
    public event Action<GamepadInfo>? GamepadDisconnected;

    // SDL sends one axis per event; the vector is only whole once both halves are remembered.
    private float _stickX, _stickY;
    private int _controllers;   // recognised controllers open — the joystick fallback defers to them
    private float _lastStickX = float.NaN, _lastStickY = float.NaN;

    /// <summary>Forward the stick only when it CHANGED. A Steam Virtual Gamepad emits a near-identical
    /// neutral sample continuously, so without this every one does the work of a push that never
    /// happened and fills the diagnostic log with a stick nobody touched.</summary>
    private void PublishStick(string what)
    {
        if (_stickX == _lastStickX && _stickY == _lastStickY) return;
        _lastStickX = _stickX; _lastStickY = _stickY;
        // The sign cannot be checked without hardware: push down and this must read y > 0.
        KeyDiag.Log($"{what} stick x={_stickX:F2} y={_stickY:F2}");
        GamepadStick?.Invoke(_stickX, _stickY);
    }

    /// <summary>A controller's D-pad and face buttons as the keys they stand for, so a pad inherits
    /// everything the keyboard already has rather than getting a parallel path that could come to
    /// disagree with it. The same mapping the GL window uses.</summary>
    private static EditKey ToEditKey(GameControllerButton b) => b switch
    {
        GameControllerButton.ControllerButtonDpadUp => EditKey.Up,
        GameControllerButton.ControllerButtonDpadDown => EditKey.Down,
        GameControllerButton.ControllerButtonDpadLeft => EditKey.Left,
        GameControllerButton.ControllerButtonDpadRight => EditKey.Right,
        GameControllerButton.ControllerButtonA => EditKey.Enter,
        GameControllerButton.ControllerButtonB => EditKey.Escape,
        _ => EditKey.None,
    };

    /// <summary>One mapping for both press and release — a duplicate would drift.
    /// <paramref name="shift"/> only separates Tab from Shift+Tab; releases pass false.</summary>
    internal static EditKey ToEditKey(Scancode sc, bool shift) => sc switch
    {
        Scancode.ScancodeBackspace => EditKey.Backspace,
        Scancode.ScancodeDelete => EditKey.Delete,
        Scancode.ScancodeLeft => EditKey.Left,
        Scancode.ScancodeRight => EditKey.Right,
        Scancode.ScancodeHome => EditKey.Home,
        Scancode.ScancodeEnd => EditKey.End,
        Scancode.ScancodeReturn or Scancode.ScancodeReturn2 => EditKey.Enter,
        Scancode.ScancodeUp => EditKey.Up,
        Scancode.ScancodeDown => EditKey.Down,
        Scancode.ScancodeTab => shift ? EditKey.ShiftTab : EditKey.Tab,
        Scancode.ScancodeEscape => EditKey.Escape,
        // F1..F12 are contiguous in both enums.
        >= Scancode.ScancodeF1 and <= Scancode.ScancodeF12 => EditKey.F1 + (sc - Scancode.ScancodeF1),
        _ => EditKey.None,
    };
    public event Action<char, KeyMods>? Shortcut;           // Ctrl/Cmd + letter (a/c/x/v …) or =/-/0 (zoom)
    public FrameStats Stats => _stats;

    /// <summary>Raised once per loop iteration (after the event pump, before the render decision),
    /// on the UI thread — the hook for host work that must run there every frame, e.g. draining
    /// the UIA action queue. Work done here can dirty this same frame.</summary>
    public event Action? Tick;

    /// <summary>Asked at the end of each turn of the loop: how many seconds the window may wait for
    /// SDL to hand it an event before it looks again, or 0 to keep turning at the frame rate. Null
    /// is 0, which is the loop as it has always been. (<c>CupriApp.SleepWhenIdle</c>.)</summary>
    public Func<double>? IdleSeconds { get; set; }

    /// <summary>End a wait begun because of <see cref="IdleSeconds"/>, from any thread: the loop
    /// takes another turn at once. Harmless when the window is not waiting.</summary>
    public void Wake()
    {
        if (!_loopRunning) return;
        // An event of a kind the loop has no case for: its arrival is the whole message.
        var wake = new Event { Type = (uint)EventType.Userevent };
        _sdl.PushEvent(ref wake);
    }

    private volatile bool _loopRunning;

    /// <summary>
    /// Events for ANOTHER SDL window in this process — the dev tools pop-out. SDL has one event
    /// queue for every window, and this window's loop is the one draining it, so anything carrying
    /// a different window id is handed here instead of being read as this window's own input (a
    /// click in the pop-out landing on the app; its close button quitting the app).
    /// </summary>
    internal Action<Event>? ForeignWindowEvent;

    private uint _windowId;

    /// <summary>The window an event belongs to, for the event types that carry one; null for the
    /// rest (controllers, quit, drop batches without a window), which are the process's.</summary>
    internal static uint? WindowOf(in Event e) => (EventType)e.Type switch
    {
        EventType.Windowevent => e.Window.WindowID,
        EventType.Keydown or EventType.Keyup => e.Key.WindowID,
        EventType.Textinput => e.Text.WindowID,
        EventType.Textediting => e.Edit.WindowID,
        EventType.Mousemotion => e.Motion.WindowID,
        EventType.Mousebuttondown or EventType.Mousebuttonup => e.Button.WindowID,
        EventType.Mousewheel => e.Wheel.WindowID,
        EventType.Dropbegin or EventType.Dropfile or EventType.Droptext or EventType.Dropcomplete => e.Drop.WindowID,
        _ => null,
    };

    /// <summary>The Win32 window handle once the window exists; null before <see cref="Run"/> and on
    /// every other OS. What the UIA bridge attaches to — this window is the path GL-less Windows
    /// boxes (RDP sessions, VMs, CI runners) actually take, so it serves UIA too.</summary>
    public nint? Win32Hwnd
    {
        get
        {
            if (_window is null || !OperatingSystem.IsWindows()) return null;
            var info = new SysWMInfo();
            _sdl.GetVersion(&info.Version);   // SDL refuses WM info without the caller's version
            if (!_sdl.GetWindowWMInfo(_window, &info)) return null;
            var hwnd = (nint)info.Info.Win.Hwnd;
            return hwnd == 0 ? null : hwnd;
        }
    }

    /// <summary>The NSWindow once the window exists; null before <see cref="Run"/> and on every
    /// other OS. What the NSAccessibility bridge subclasses the content view of — and, as on
    /// Windows, this software window is the path a GPU-less Mac actually takes, so it has to serve
    /// accessibility too.</summary>
    public nint? CocoaWindow
    {
        get
        {
            if (_window is null || !OperatingSystem.IsMacOS()) return null;
            var info = new SysWMInfo();
            _sdl.GetVersion(&info.Version);   // SDL refuses WM info without the caller's version
            if (!_sdl.GetWindowWMInfo(_window, &info)) return null;
            var window = (nint)info.Info.Cocoa.Window;
            return window == 0 ? null : window;
        }
    }

    /// <summary>Screen position of the client area's top-left (SDL positions windows by client
    /// area, matching the origin pointer coordinates are relative to).</summary>
    public (int X, int Y) ScreenPosition
    {
        get
        {
            int x = 0, y = 0;
            if (_window is not null) _sdl.GetWindowPosition(_window, ref x, ref y);
            return (x, y);
        }
    }

    /// <summary>Nudge the window by a delta, for a frameless window being dragged by an element that
    /// stands in for its missing title bar. A delta rather than a destination because that is what the
    /// engine can report — it knows how far the pointer travelled, not where the window sits.</summary>
    public void MoveBy(int dx, int dy)
    {
        if (_window is null) return;
        var (x, y) = ScreenPosition;
        _sdl.SetWindowPosition(_window, x + dx, y + dy);
    }

    /// <summary>True while the window is fullscreen (see <see cref="SetFullscreen"/>).</summary>
    public bool IsFullscreen { get; private set; }

    /// <summary>Enter/leave fullscreen. Uses SDL's desktop-fullscreen (borderless at the desktop
    /// resolution — instant, no display-mode switch); the size-changed event that follows resizes
    /// the surface and reflows the app like any other resize.</summary>
    public void SetFullscreen(bool on)
    {
        if (_window is null || IsFullscreen == on) return;
        if (_sdl.SetWindowFullscreen(_window, on ? (uint)WindowFlags.FullscreenDesktop : 0) == 0)
        {
            IsFullscreen = on;
            _presentDirty = true;
        }
    }

    /// <summary>Change the native always-on-top state while the window is running.</summary>
    public void SetTopMost(bool on)
    {
        if (_window is not null)
        {
            _sdl.SetWindowAlwaysOnTop(_window, (SdlBool)(on ? 1 : 0));
        }
    }

    /// <summary>OS clipboard text, for copy/cut/paste (SDL, via managed Silk bindings). SDL clipboard
    /// strings are UTF-8; marshal them explicitly (Silk's convenience *S/string overloads assume
    /// ANSI, which mangles non-ASCII like “—” into mojibake).</summary>
    public string? ClipboardText
    {
        get
        {
            var ptr = _sdl.GetClipboardText();               // UTF-8; caller must SDL_free it
            if (ptr is null) return null;
            var text = Marshal.PtrToStringUTF8((IntPtr)ptr);
            _sdl.Free(ptr);
            return text;
        }
        set
        {
            if (value is null) return;
            var utf8 = System.Text.Encoding.UTF8.GetBytes(value + '\0'); // null-terminated UTF-8
            fixed (byte* p = utf8) _sdl.SetClipboardText(p);
        }
    }

    private float _lastX, _lastY; // wheel events carry no position — use the last move

    // System cursors, created lazily and cached (SDL_CreateSystemCursor is not free), plus the last one
    // set so a move that doesn't change the cursor is a no-op.
    private readonly Dictionary<SystemCursor, nint> _cursors = new();
    private CupriFace.Style.CursorType _lastCursor = (CupriFace.Style.CursorType)(-1);

    /// <summary>Show the platform cursor matching the engine's <see cref="CupriFace.Style.CursorType"/>
    /// (from <c>CupriDocument.CursorAt</c>). Synonyms without a distinct SDL system cursor fall back to the
    /// closest one (grab → the move arrow, there being no hand-grab; the diagonal resizes → the two-headed arrows).</summary>
    public void SetCursor(CupriFace.Style.CursorType c)
    {
        if (c == _lastCursor) return;
        _lastCursor = c;
        var id = c switch
        {
            CupriFace.Style.CursorType.Pointer => SystemCursor.SystemCursorHand,
            // See SkiaWindow: no platform hand-grab cursor exists, and sharing Pointer's made a drag
            // handle indistinguishable from a link. The move arrow says "this can be dragged".
            CupriFace.Style.CursorType.Grab or CupriFace.Style.CursorType.Grabbing
                or CupriFace.Style.CursorType.Move => SystemCursor.SystemCursorSizeall,
            CupriFace.Style.CursorType.Text => SystemCursor.SystemCursorIbeam,
            CupriFace.Style.CursorType.Wait => SystemCursor.SystemCursorWait,
            CupriFace.Style.CursorType.Progress => SystemCursor.SystemCursorWaitarrow,
            CupriFace.Style.CursorType.Crosshair => SystemCursor.SystemCursorCrosshair,
            CupriFace.Style.CursorType.NotAllowed => SystemCursor.SystemCursorNo,
            CupriFace.Style.CursorType.EwResize => SystemCursor.SystemCursorSizewe,
            CupriFace.Style.CursorType.NsResize => SystemCursor.SystemCursorSizens,
            CupriFace.Style.CursorType.NwseResize => SystemCursor.SystemCursorSizenwse,
            CupriFace.Style.CursorType.NeswResize => SystemCursor.SystemCursorSizenesw,
            _ => SystemCursor.SystemCursorArrow, // Default / Auto / Help / None
        };
        if (!_cursors.TryGetValue(id, out var ptr)) _cursors[id] = ptr = (nint)_sdl.CreateSystemCursor(id);
        _sdl.SetCursor((Cursor*)ptr);
    }

    // Pending window icon (RGBA8888) — set before Run(), applied right after CreateWindow.
    private (byte[] Rgba, int W, int H)? _pendingIcon;

    /// <summary>Set the OS window/taskbar icon from raw RGBA8888 pixels. Call before <see cref="Run"/>.</summary>
    public void SetIcon(byte[] rgba, int width, int height) => _pendingIcon = (rgba, width, height);

    private void ApplyPendingIcon()
    {
        if (_pendingIcon is not { } icon) return;
        fixed (byte* px = icon.Rgba)
        {
            var surface = _sdl.CreateRGBSurfaceWithFormatFrom(px, icon.W, icon.H, 32, icon.W * 4, PixelFormatAbgr8888);
            if (surface is not null)
            {
                _sdl.SetWindowIcon(_window, surface);
                _sdl.FreeSurface(surface);
            }
        }
    }

    private readonly bool _frameless, _topMost, _darkWindowChrome;
    private readonly SKColor _windowChromeColor;

    // Windows frameless transparent windows use UpdateLayeredWindow instead of SDL's opaque blit.
    private readonly bool _transparent;
    public SdlSoftwareWindow(string title = "CupriFace", int width = 1024, int height = 768,
        bool transparent = false, bool frameless = false, bool topMost = false,
        bool darkWindowChrome = false, SKColor? windowChromeColor = null,
        bool dpiAware = true, bool trackMonitorDpi = true)
    {
        _title = title;
        _width = width;
        _height = height;
        _frameless = frameless;
        _transparent = transparent;
        _topMost = topMost;
        _darkWindowChrome = darkWindowChrome;
        _windowChromeColor = windowChromeColor ?? new SKColor(0x20, 0x20, 0x20);
        _dpiAware = dpiAware && (!OperatingSystem.IsWindows() || WindowsDpi.Enabled);
        _trackMonitorDpi = trackMonitorDpi;
        _logicalWidth = width;
        _logicalHeight = height;
    }

    // ---- device scale (#137) -------------------------------------------------------------------

    private readonly bool _dpiAware;
    private readonly bool _trackMonitorDpi;
    private float _deviceScale = 1f;
    private int _logicalWidth, _logicalHeight;  // seeds the tracker; it owns the size after that
    private WindowScaleTracker? _scale;
    private bool _resizingForDpi;               // re-entrancy: our own resize is not a user's

    /// <summary>D for the monitor this window is on — see <see cref="SkiaWindow.DeviceScale"/>. The
    /// software path gets the same treatment as the GL one on purpose: this is the window that
    /// GL-less machines, remote sessions and CI actually run, so a DPI story that only worked on the
    /// GPU path would miss most of the places this ships.</summary>
    public float DeviceScale => _deviceScale;

    /// <summary>Raised when the window lands on a monitor with a different scale.</summary>
    public event Action<float>? DeviceScaleChanged;

    /// <summary>
    /// D, from the only source that reports it per-monitor here.
    ///
    /// <para>Windows only, deliberately. SDL is created without <c>SDL_WINDOW_ALLOW_HIGHDPI</c>, so
    /// on macOS its drawable stays the same size as its window and there is no backing-scale ratio
    /// to read — the software path renders at 1x on a Retina panel exactly as it always has.
    /// Changing that means re-sizing the streaming texture off the RENDERER's output size rather
    /// than the window's, which is a separate change to this path's whole surface story rather than
    /// part of the scale model.</para>
    /// </summary>
    private float ReadDeviceScale()
    {
        if (!_dpiAware || !OperatingSystem.IsWindows()) return 1f;
        return Win32Hwnd is { } hwnd ? HostScale.Sanitize(WindowsDpi.GetScaleForWindow(hwnd)) : _deviceScale;
    }

    /// <summary>
    /// <c>SDL_TOUCH_MOUSEID</c> — the <c>which</c> SDL puts on a mouse event it manufactured from a
    /// touch. Spelled out here because it is a bare <c>#define</c> in SDL's headers and Silk.NET
    /// binds no constant for it; the value was confirmed against a Steam Deck, which reports it as
    /// 4294967295 on every synthesised event.
    /// </summary>
    private const uint TouchMouseId = 0xFFFFFFFFu;

    /// <summary>SDL finger id → the pointer id the engine sees. Allocated on the way down and
    /// released on the way up, so a long session does not climb for ever.</summary>
    private readonly Dictionary<long, int> _fingerPointers = new();
    private int _nextFingerPointer = 1;   // 0 belongs to the mouse, permanently

    /// <summary>
    /// One finger, converted into the same space the mouse arrives in and given a pointer id of
    /// its own.
    ///
    /// <para>SDL reports fingers NORMALISED to 0..1 rather than in pixels, so they are multiplied
    /// by the window size before <see cref="ToLogicalClient"/> divides out the device scale — the
    /// same two-step the mouse path does implicitly, and the step whose omission puts every tap in
    /// the wrong place on a scaled display.</para>
    ///
    /// <para>A finger id is a <c>long</c> and, on the Steam Deck, climbs for the life of the
    /// session (354, 355, 356 …). It is mapped rather than cast: the engine's pointer ids are small
    /// integers, and pointer 0 is the mouse's for ever.</para>
    /// </summary>
    private void DispatchFinger(EventType type, TouchFingerEvent f)
    {
        var phase = type switch
        {
            EventType.Fingerdown => PointerPhase.Down,
            EventType.Fingerup => PointerPhase.Up,
            _ => PointerPhase.Move,
        };

        if (phase == PointerPhase.Down && !_fingerPointers.ContainsKey(f.FingerId))
            _fingerPointers[f.FingerId] = _nextFingerPointer++;
        // A move or an up for a finger whose down was never seen (the window gained focus mid-touch)
        // has no id to use, and inventing one would open a pointer nothing will ever close.
        if (!_fingerPointers.TryGetValue(f.FingerId, out var pointerId)) return;

        var (x, y) = ToLogicalClient(f.X * _width, f.Y * _height);
        TouchPointer?.Invoke(pointerId, phase, x, y);

        if (phase is PointerPhase.Up) _fingerPointers.Remove(f.FingerId);
    }

    /// <summary>SDL's pointer coordinates → logical client units. SDL reports the cursor in window
    /// coordinates, and this window's surface is exactly its window size, so the ratio is simply
    /// 1/D — the conversion done once, here, for the same reason the GL window does it.</summary>
    // Files gathered between Dropbegin and Dropcomplete (see the event loop).
    private readonly List<string> _dropBatch = [];
    private bool _dropBatching;

    // Raise the gathered drop at wherever the cursor actually is.
    //
    // SDL_GetGlobalMouseState asks the OS rather than replaying the event queue, which is the only
    // thing that works here: during a drag the window receives no motion events, so any remembered
    // position is from before the drag began. Converting global -> client needs the window's own
    // position, which SDL reports for the client area — the same origin mouse events use.
    private void FlushDrop()
    {
        if (_dropBatch.Count == 0) return;
        var paths = _dropBatch.ToArray();
        _dropBatch.Clear();

        int gx = 0, gy = 0;
        _sdl.GetGlobalMouseState(ref gx, ref gy);
        int wx = 0, wy = 0;
        if (_window is not null) _sdl.GetWindowPosition(_window, ref wx, ref wy);
        var (x, y) = ToLogicalClient(gx - wx, gy - wy);

        FilesDropped?.Invoke(x, y, paths);
    }

    private (float X, float Y) ToLogicalClient(float x, float y) =>
        _deviceScale == 1f ? (x, y) : (x / _deviceScale, y / _deviceScale);

    /// <summary>Follow the window onto another monitor, keeping its LOGICAL size — the software
    /// twin of <c>SkiaWindow.PollDeviceScale</c>. The surface is recreated at the new pixel size,
    /// which raises <see cref="SurfaceRecreated"/> and so restarts the host's damage tracking from a
    /// full repaint; a retained bitmap from the old scale has nothing valid in it.</summary>
    private void PollDeviceScale()
    {
        if (!_dpiAware || !_trackMonitorDpi || _window is null || _scale is null || _resizingForDpi) return;
        ApplyDpiResize(_scale.ObserveScale(ReadDeviceScale()));
    }

    /// <summary>Act on a transition the tracker reported — the software twin of
    /// <c>SkiaWindow.ApplyDpiResize</c>, including its re-entrancy guard: setting the window size
    /// delivers a size event that would otherwise be read back as a user resize.</summary>
    private void ApplyDpiResize((int Width, int Height)? wanted)
    {
        if (_scale is null) return;
        _deviceScale = _scale.DeviceScale;
        if (wanted is not { } size || _window is null) return;

        _resizingForDpi = true;
        try
        {
            _sdl.SetWindowSize(_window, size.Width, size.Height);
            EnsureSurface(size.Width, size.Height);
        }
        finally { _resizingForDpi = false; }

        _presentDirty = true;
        DeviceScaleChanged?.Invoke(_deviceScale);
    }

    public void Run()
    {
        var layered = _transparent && _frameless && OperatingSystem.IsWindows();
        if (layered)
        {
            // WS_EX_LAYERED must not be used with CS_OWNDC/CS_CLASSDC. SDL's default class has
            // CS_OWNDC; register a software-only class before SDL_Init registers its default.
            if (_sdl.RegisterApp("CupriFaceAlphaWindow", 0, (void*)0) != 0)
                throw new InvalidOperationException($"SDL_RegisterApp failed: {_sdl.GetErrorS()}");
            _registeredAlphaClass = true;
        }
        // Gamecontroller alongside video: without the subsystem SDL never produces controller
        // events at all, and a pad would simply do nothing with no error anywhere.
        if (_sdl.Init(Sdl.InitVideo | Sdl.InitGamecontroller) != 0)
            throw new InvalidOperationException($"SDL_Init failed: {_sdl.GetErrorS()}");

        // A media window on one display must remain visible while the user works on another.
        // This controls only SDL's automatic fullscreen focus-loss minimization; an explicit
        // minimize request continues to work normally.
        _sdl.SetHint("SDL_VIDEO_MINIMIZE_ON_FOCUS_LOSS", "0");

        var flags = WindowFlags.Resizable;
        if (UseGl)
        {
            // Read by SDL_CreateWindow. Set a line later and they are silently ignored.
            SdlGlPresenter.RequestAttributes(_sdl);
            flags |= WindowFlags.Opengl;
        }
        if (layered) flags |= WindowFlags.Hidden;
        if (_frameless) flags |= WindowFlags.Borderless;
        if (_topMost) flags |= WindowFlags.AlwaysOnTop;
        _window = _sdl.CreateWindow(_title, Sdl.WindowposCentered, Sdl.WindowposCentered,
            _width, _height, (uint)flags);
        if (_window is null) throw new InvalidOperationException($"SDL_CreateWindow failed: {_sdl.GetErrorS()}");
        _windowId = _sdl.GetWindowID(_window);
        if (UseGl)
        {
            // Survivable, never silent: a machine with no usable GL gets the software renderer and
            // a line saying so, rather than a dead window. The line names the exception because a
            // bare fallback is how the trimmed-GL and headless-runner hunts went blind before.
            try
            {
                _gl = new SdlGlPresenter(_sdl, _window);
                var (dw, dh) = _gl.DrawableSize;
                // Report the ratio, not a diagnosis. A Steam Deck answered 940x717 against a 940x720
                // window — three pixels, a compositor's decoration accounting, nothing to do with
                // scale — and the first version of this line confidently blamed HiDPI for it. Only
                // a ratio that could BE a scale factor gets the scaling note.
                var ratio = _height > 0 ? (float)dh / _height : 1f;
                var note = dw == _width && dh == _height ? ""
                    : ratio is < 0.9f or > 1.1f
                        ? $" — NOTE: drawable is {ratio:0.00}x the window; that scale is not yet folded into D, so taps will land short by that factor"
                        : " (differs by a few pixels — decoration accounting, harmless)";
                Console.WriteLine($"[CupriFace] SDL GL window: {_gl.Renderer}; drawable {dw}x{dh}, window {_width}x{_height}{note}");
                Renderer = new RendererInfo(RendererKind.Gpu, $"OpenGL through SDL — {_gl.Renderer}");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[CupriFace] SDL GL context unavailable ({ex.GetType().Name}: {ex.Message}); using the SDL software renderer.");
                _gl = null;
                Renderer = new RendererInfo(RendererKind.Cpu, "SDL software renderer",
                    $"the SDL GL context was unavailable ({ex.GetType().Name}: {ex.Message})");
            }
        }
        ApplyPendingIcon();
        if (_darkWindowChrome && Win32Hwnd is { } hwnd)
        {
            WindowChrome.TryEnableDarkMode(hwnd, _windowChromeColor);
        }

        // D, now that a window exists to ask about. It was created at the app's size in LOGICAL
        // units, which SDL took as pixels — so on a scaled monitor it is currently too small, and
        // this is where it becomes the physical size that logical size deserves.
        _deviceScale = ReadDeviceScale();
        _scale = new WindowScaleTracker(_logicalWidth, _logicalHeight, _deviceScale);
        if (_deviceScale != 1f)
        {
            _resizingForDpi = true;
            try
            {
                var wanted = _scale.WantedPhysical;
                _width = wanted.Width;
                _height = wanted.Height;
                _sdl.SetWindowSize(_window, _width, _height);
            }
            finally { _resizingForDpi = false; }
        }

        // `layered` already required Windows, but the platform analyser cannot follow a local.
        // Repeating the check here folds to a constant at JIT and AOT time and makes the invariant
        // that follows — _alphaPresenter is non-null only on Windows — checkable rather than stated.
        if (layered && OperatingSystem.IsWindows())
        {
            _alphaPresenter = new WindowsAlphaPresenter(Win32Hwnd
                ?? throw new InvalidOperationException("Transparent SDL window has no HWND."));
            if (UseLayeredGpu)
            {
                _gpuRenderer = new LayeredGpuRenderer();
                Renderer = new RendererInfo(RendererKind.Gpu, $"off-screen OpenGL, Windows layered window — {_gpuRenderer.Renderer}");
            }
            else
            {
                Console.WriteLine("[CupriFace] Windows per-pixel alpha presentation (software rendering).");
                Renderer = new RendererInfo(RendererKind.Cpu, "Skia raster, Windows per-pixel alpha (layered window)");
            }
        }
        else
        {
            if (_transparent)
                Console.Error.WriteLine("[CupriFace] Software desktop transparency requires a frameless Windows window; this window will be opaque.");
            if (_gl is null)
            {
                _renderer = _sdl.CreateRenderer(_window, -1, (uint)RendererFlags.Software);
                if (_renderer is null) throw new InvalidOperationException($"SDL_CreateRenderer failed: {_sdl.GetErrorS()}");
            }
        }

        EnsureSurface(_width, _height);
        if (layered)
        {
            RenderFrame();
            _sdl.ShowWindow(_window);
        }
        _sdl.StartTextInput(); // deliver Textinput events (handles IME composition)

        // Repaint DURING resize: Windows/macOS run a modal loop that blocks the main loop,
        // but SDL still dispatches size events to an event watch — so we render from there.
        _resizeWatch = ResizeWatch;
        _sdl.AddEventWatch(new PfnEventFilter(_resizeWatch), null);

        var running = true;
        var e = new Event();
        _loopRunning = true;
        // SDL queues every motion the platform reported, and this loop drains the queue before it
        // draws. With CoalescePointerMoves on, a run of them is held and only its last position
        // delivered: before the next event that is not a move, and when the queue is empty.
        var moves = new PointerMoveCoalescer((x, y) => PointerMove?.Invoke(x, y)) { Enabled = CoalescePointerMoves };
        while (running)
        {
            var iterationStart = _clock.Elapsed.TotalMilliseconds;
            while (_sdl.PollEvent(ref e) != 0)
            {
                if ((EventType)e.Type != EventType.Mousemotion) moves.Flush();
                // Another window's event (0 = none named, which SDL uses for "the focused one").
                if (WindowOf(e) is { } owner && owner != 0 && owner != _windowId)
                {
                    ForeignWindowEvent?.Invoke(e);
                    continue;
                }
                switch ((EventType)e.Type)
                {
                    case EventType.Quit:
                    case EventType.Windowevent when (WindowEventID)e.Window.Event == WindowEventID.Close:
                        running = false;
                        break;
                    // Each of these normalises to logical client units first, so the host downstream
                    // only ever divides out the application's own present scale (#137).
                    // A tap arrives TWICE: SDL manufactures a mouse event from it as well as the
                    // finger events below, and both were measured on a Steam Deck (131 of 166 mouse
                    // events in one session were synthetic). Handling fingers without dropping these
                    // would deliver every tap as two presses — two clicks, two drags fighting each
                    // other. Dropped here rather than by setting SDL_TOUCH_MOUSE_EVENTS=0, because
                    // filtering works whatever a platform's default for that hint happens to be.
                    case EventType.Mousebuttondown when e.Button.Which == TouchMouseId:
                    case EventType.Mousebuttonup when e.Button.Which == TouchMouseId:
                    case EventType.Mousemotion when e.Motion.Which == TouchMouseId:
                        break;
                    case EventType.Mousebuttondown:
                    {
                        var (x, y) = ToLogicalClient(e.Button.X, e.Button.Y);
                        if (e.Button.Button == Sdl.ButtonRight) RightPointerDown?.Invoke(x, y);
                        else if (e.Button.Button == Sdl.ButtonMiddle) MiddlePointerDown?.Invoke(x, y);
                        else if (e.Button.Button == Sdl.ButtonLeft) PointerDown?.Invoke(x, y, e.Button.Clicks); // SDL tracks click count
                        break;
                    }
                    // ---- files dropped in from the OS ------------------------------------------
                    // SDL delivers a multi-file drop as Dropbegin, one Dropfile per file, then
                    // Dropcomplete — so they are gathered and raised ONCE, because dropping a
                    // selection is one gesture and an app should not see three. Dropfile without a
                    // preceding Dropbegin (older SDL, and some backends) is flushed on its own.
                    case EventType.Dropbegin:
                        _dropBatch.Clear();
                        _dropBatching = true;
                        break;
                    case EventType.Dropfile:
                    {
                        // e.Drop.File is UTF-8 allocated by SDL; the receiver frees it.
                        var path = Marshal.PtrToStringUTF8((IntPtr)e.Drop.File);
                        _sdl.Free(e.Drop.File);
                        if (path is { Length: > 0 }) _dropBatch.Add(path);
                        if (!_dropBatching) FlushDrop();
                        break;
                    }
                    case EventType.Dropcomplete:
                        _dropBatching = false;
                        FlushDrop();
                        break;
                    case EventType.Droptext:
                        _sdl.Free(e.Drop.File);   // dropped text, not a file — freed, not delivered
                        break;
                    case EventType.Mousebuttonup:
                    {
                        var (x, y) = ToLogicalClient(e.Button.X, e.Button.Y);
                        if (e.Button.Button == Sdl.ButtonMiddle) MiddlePointerUp?.Invoke(x, y);
                        else if (e.Button.Button == Sdl.ButtonLeft) PointerUp?.Invoke(x, y);
                        break;
                    }
                    case EventType.Fingerdown:
                    case EventType.Fingermotion:
                    case EventType.Fingerup:
                    {
                        DispatchFinger((EventType)e.Type, e.Tfinger);
                        break;
                    }
                    case EventType.Mousemotion:
                    {
                        // _lastX/_lastY feed the wheel event, which carries no position of its own —
                        // so they are stored ALREADY converted, or a wheel would scroll the element
                        // under a different point than the one the pointer is over.
                        var (x, y) = ToLogicalClient(e.Motion.X, e.Motion.Y);
                        _lastX = x; _lastY = y;
                        moves.Move(x, y);
                        break;
                    }
                    case EventType.Mousewheel:
                        // The wheel event itself carries no modifier state; ask SDL at delivery time.
                        var wheelMods = ((ushort)_sdl.GetModState() & ((ushort)Keymod.Ctrl | (ushort)Keymod.Gui)) != 0
                            ? KeyMods.Ctrl : KeyMods.None;
                        PointerWheel?.Invoke(_lastX, _lastY, e.Wheel.Y, wheelMods);
                        break;
                    case EventType.Textinput:
                    {
                        var text = Marshal.PtrToStringUTF8((IntPtr)e.Text.Text);
                        if (!string.IsNullOrEmpty(text)) TextEntered?.Invoke(text);
                        break;
                    }
                    case EventType.Windowevent when (WindowEventID)e.Window.Event == WindowEventID.FocusGained:
                        KeyDiag.Log("sdl focus-gained");
                        break;
                    case EventType.Windowevent when (WindowEventID)e.Window.Event == WindowEventID.FocusLost:
                        KeyDiag.Log("sdl focus-lost");
                        FocusLost?.Invoke();   // their key-ups go elsewhere; forget what we think is held
                        break;
                    case EventType.Keydown:
                    {
                        KeyDiag.Log($"sdl keydown sc={e.Key.Keysym.Scancode} mod=0x{e.Key.Keysym.Mod:x}");
                        var mod = e.Key.Keysym.Mod;
                        var shift = (mod & (ushort)Keymod.Shift) != 0;
                        var ctrl = (mod & ((ushort)Keymod.Ctrl | (ushort)Keymod.Gui)) != 0; // Gui = Cmd (macOS)
                        var mods = (shift ? KeyMods.Shift : 0) | (ctrl ? KeyMods.Ctrl : 0);
                        // Any Ctrl/Cmd + letter is forwarded as a chord — the six clipboard/undo ones the
                        // host consumes, and every other letter so an app's own OnShortcut (e.g. Ctrl+K
                        // for a command palette) can fire. Scancodes A..Z are contiguous, so one range
                        // test replaces a per-letter switch that silently dropped everything unlisted.
                        if (ctrl && e.Key.Keysym.Scancode is >= Scancode.ScancodeA and <= Scancode.ScancodeZ)
                        {
                            Shortcut?.Invoke((char)('a' + (e.Key.Keysym.Scancode - Scancode.ScancodeA)), mods);
                            continue;
                        }
                        // Ctrl/Cmd + =/-/0 is page zoom, browser-style; keypad +/-/0 are the same
                        // intent on other keys, so they normalise to the same three chords.
                        if (ctrl)
                        {
                            var zoomCh = e.Key.Keysym.Scancode switch
                            {
                                Scancode.ScancodeEquals or Scancode.ScancodeKPPlus => '=',
                                Scancode.ScancodeMinus or Scancode.ScancodeKPMinus => '-',
                                Scancode.Scancode0 or Scancode.ScancodeKP0 => '0',
                                _ => '\0',
                            };
                            if (zoomCh != '\0') { Shortcut?.Invoke(zoomCh, mods); continue; }
                        }
                        var ek = ToEditKey(e.Key.Keysym.Scancode, shift);
                        // A HELD key repeats — SDL delivers the repeats itself, which is why this
                        // window always had auto-repeat and the GLFW one did not (Silk's GLFW input
                        // backend drops InputAction.Repeat, so holding Backspace there deleted one
                        // character and stopped). Two keys are one-shot on both windows: a held Tab
                        // would fly through the focus ring and a held Escape would close a stack of
                        // things nobody meant to close.
                        if (e.Key.Repeat != 0 && ek is EditKey.Escape or EditKey.Tab or EditKey.ShiftTab
                                or >= EditKey.F1 and <= EditKey.F12) break;
                        if (ek != EditKey.None) EditKeyPressed?.Invoke(ek, mods);
                        break;
                    }
                    // A pad plugged in (SDL reports every already-connected one at startup too).
                    // Opening it is what makes SDL deliver its events; without the open it stays a
                    // joystick nobody is listening to.
                    case EventType.Controllerdeviceadded:
                    {
                        var handle = _sdl.GameControllerOpen(e.Cdevice.Which);
                        _controllers++;
                        var name = Marshal.PtrToStringUTF8((IntPtr)_sdl.GameControllerName(handle)) ?? "controller";
                        KeyDiag.Log($"sdl gamepad connected: {name} (index {e.Cdevice.Which})");
                        GamepadConnected?.Invoke(new GamepadInfo(name, "sdl", Recognised: true));
                        break;
                    }
                    case EventType.Controllerdeviceremoved:
                        if (_controllers > 0) _controllers--;
                        GamepadDisconnected?.Invoke(new GamepadInfo("controller", "sdl", true));
                        break;
                    // A device SDL does NOT recognise as a game controller never produces the
                    // controller events above — it produces these instead, and they were dropped, so
                    // an unusual or virtual pad did nothing at all with nothing said about it. Opened
                    // only while no recognised controller is present: a recognised one raises BOTH
                    // families, and acting on both would move the selection twice per push.
                    case EventType.Joydeviceadded:
                        if (_controllers == 0 && _sdl.IsGameController(e.Jdevice.Which) == SdlBool.False)
                        {
                            _sdl.JoystickOpen(e.Jdevice.Which);
                            KeyDiag.Log($"sdl joystick connected (NOT a recognised controller): index {e.Jdevice.Which}");
                            GamepadConnected?.Invoke(
                                new GamepadInfo($"joystick {e.Jdevice.Which}", "sdl", Recognised: false));
                        }
                        break;
                    case EventType.Joyaxismotion:
                    {
                        if (_controllers > 0) break;
                        // Axes 0 and 1 are a convention on an unmapped device, not a promise. This is
                        // a fallback for a pad that would otherwise be invisible, not a second path.
                        if (e.Jaxis.Axis == 0) _stickX = e.Jaxis.Value / 32767f;
                        else if (e.Jaxis.Axis == 1) _stickY = e.Jaxis.Value / 32767f;
                        else break;
                        PublishStick("sdl joystick");
                        break;
                    }
                    case EventType.Controllerbuttondown:
                    {
                        var ek = ToEditKey((GameControllerButton)e.Cbutton.Button);
                        KeyDiag.Log($"sdl gamepad down {(GameControllerButton)e.Cbutton.Button} -> {ek}");
                        if (ek != EditKey.None) GamepadKey?.Invoke(ek, true);
                        break;
                    }
                    case EventType.Controllerbuttonup:
                    {
                        var ek = ToEditKey((GameControllerButton)e.Cbutton.Button);
                        if (ek != EditKey.None) GamepadKey?.Invoke(ek, false);
                        break;
                    }
                    case EventType.Controlleraxismotion:
                    {
                        // SDL reports one axis per event, so the other half of the vector has to be
                        // remembered — a stick pushed diagonally arrives as two events, and sending
                        // each with the other axis zeroed would read as two separate pushes.
                        var axis = (GameControllerAxis)e.Caxis.Axis;
                        if (axis == GameControllerAxis.ControllerAxisLeftx) _stickX = e.Caxis.Value / 32767f;
                        else if (axis == GameControllerAxis.ControllerAxisLefty) _stickY = e.Caxis.Value / 32767f;
                        else break;
                        PublishStick("sdl gamepad");
                        break;
                    }
                    case EventType.Keyup:
                    {
                        // Forward the release: the engine can only tell "pressed together" from
                        // "pressed one after the other" if it knows what is still down.
                        var up = ToEditKey(e.Key.Keysym.Scancode, shift: false);
                        if (up != EditKey.None) EditKeyReleased?.Invoke(up);
                        break;
                    }
                    case EventType.Windowevent when (WindowEventID)e.Window.Event == WindowEventID.SizeChanged:
                        EnsureSurface(e.Window.Data1, e.Window.Data2);
                        break;
                    case EventType.Windowevent when (WindowEventID)e.Window.Event == WindowEventID.Moved:
                        PollDeviceScale();
                        break;
                    case EventType.Windowevent when (WindowEventID)e.Window.Event
                        is WindowEventID.Exposed or WindowEventID.Shown or WindowEventID.Restored:
                        _presentDirty = true; // window contents may be stale — re-present the texture
                        break;
                }
            }
            moves.Flush();            // the queue is empty: the last move of this pass is due
            // Before Tick, so host work on the tick already sees the new scale (#137).
            PollDeviceScale();
            ReportAlphaState();
            Tick?.Invoke();
            RenderFrame();
            // ~60 fps cap: sleep what is LEFT of 16 ms, not 16 ms on top of the work. A fixed delay
            // made the period "frame time + 16", so a software frame that took 8 ms animated at 41
            // fps — and the GL presenter, whose swap has already waited for vsync, slept a second
            // whole frame after every one it drew and ran at half the display's rate. An idle
            // iteration spends nothing and still sleeps the full 16.
            //
            // Or, when the host says nothing is pending (CupriApp.SleepWhenIdle), wait for SDL to
            // have an event: a null event pointer leaves it in the queue for the loop above to
            // read, so input ends the wait the moment it arrives, Wake() ends it from another
            // thread, and the timeout is the host's heartbeat.
            var idle = running ? IdleSeconds?.Invoke() ?? 0 : 0;
            if (idle > 0) { _sdl.WaitEventTimeout((Event*)null, (int)(idle * 1000)); continue; }
            var spent = _clock.Elapsed.TotalMilliseconds - iterationStart;
            if (spent < 15) _sdl.Delay((uint)(16 - spent));
        }
        _loopRunning = false;
    }

    /// <summary>Frames drawn from inside the resize watch rather than the main loop — the ones that
    /// make a drag-resize stream instead of snapping on release. Zero of these after a drag means
    /// the watch below is not firing, whatever the window looked like.</summary>
    public int ResizeFrames { get; private set; }

    /// <summary>SDL delivers size events to an event watch synchronously, from INSIDE the OS's modal
    /// resize loop — which is the whole reason this exists, because <see cref="Run"/>'s loop gets no
    /// turn until the mouse is released.</summary>
    /// <summary>
    /// Frames rendered from inside the event watch rather than from the frame tick.
    ///
    /// <para><b>Read the zero carefully.</b> This counts events the watch actually receives, and SDL
    /// does not deliver a MOVED event for a move SDL ITSELF initiated — measured, not assumed: 60
    /// <see cref="MoveBy"/> calls produce 0 of these, while 60 moves driven from another process
    /// produce 60. So a <c>data-window-drag</c>, which is the host calling MoveBy on the tick,
    /// legitimately leaves this at 0, and so does any frameless window's (nonexistent) resize
    /// border. A zero here means "the watch saw nothing", which is the normal state; it is only
    /// evidence of a fault when something OUTSIDE the app moved or resized the window.</para>
    ///
    /// <para>Kept because that outside case is real, and confirmed on a mixed-DPI machine: dragging
    /// a transparent window across a scale boundary gave <c>resize 1</c> at 340x224 and then
    /// <c>resize 2</c> at 510x336 as the surface followed the new scale. Windows resizes the window
    /// itself on a DPI change, so <c>SizeChanged</c> DOES reach a frameless window — just never from
    /// a user dragging an edge it does not have. That is the case the layered early return swallowed
    /// entirely, and the original #137 symptom of a window that only resized once you let go.</para>
    /// </summary>
    public int ModalFrames { get; private set; }

    private int _frameActive;

    private bool TryBeginFrame() => Interlocked.CompareExchange(ref _frameActive, 1, 0) == 0;

    private void EndFrame() => Volatile.Write(ref _frameActive, 0);

    private int ResizeWatch(void* userData, Event* e)
    {
        var moved = (EventType)e->Type == EventType.Windowevent
            && (WindowEventID)e->Window.Event == WindowEventID.Moved;
        var sizeChanged = (EventType)e->Type == EventType.Windowevent
            && (WindowEventID)e->Window.Event == WindowEventID.SizeChanged;
        if (!moved && !sizeChanged) return 0;
        if (e->Window.WindowID != _windowId) return 0;   // another window's (the dev tools pop-out)

        // SDL may invoke an event watch from another thread, or re-enter it from an SDL call made
        // while painting. The queued event will still reach the main loop, so defer rather than
        // mutate the document and its retained surfaces from two frames at once.
        if (!TryBeginFrame()) return 0;
        try
        {
            // A monitor change is a MOVE before it is a resize, and this watch is the only thing that
            // runs while the window is being dragged — the main loop below gets no turn until the mouse
            // is released. Polling here is what makes a DPI change land mid-drag instead of on release.
            if (moved)
            {
                PollDeviceScale();
                RenderFrameCore();
                ModalFrames++;
            }
            if (sizeChanged)
            {
                // A layered window is sized by UpdateLayeredWindow itself, so the coordinates carried by
                // THIS event are exactly the stale ones that would be fed back as a resize. RenderFrame
                // asks the presenter for the window's own settled rect instead, which is why the outer
                // rect is used there — so it is safe to paint from inside the modal loop, and skipping
                // this block entirely was costing more than it saved: no frames at all during a drag,
                // ResizeFrames stuck at 0 (the repo's own instrument for "is this streaming?"), and
                // PollDeviceScale above never running mid-drag.
                if (_alphaPresenter is null) EnsureSurface(e->Window.Data1, e->Window.Data2);
                RenderFrameCore();
                ResizeFrames++;
                ModalFrames++;
                if (SkiaWindow.ResizeDebug)
                    Console.Error.WriteLine($"[resize] frame {ResizeFrames} at {e->Window.Data1}x{e->Window.Data2}"
                        + (_alphaPresenter is not null ? $" (layered; presented {_width}x{_height})" : ""));
            }
        }
        finally { EndFrame(); }
        return 0;
    }

    /// <summary>Raised whenever the retained bitmap + texture were actually recreated (size change,
    /// first creation) and thus hold NOTHING — the damage-diff producer must forget its last frame
    /// and repaint in full, or only the next change's rect would be visible on black. The host wires
    /// this to <c>CupriDocument.InvalidateRetainedFrame</c>.</summary>
    public event Action? SurfaceRecreated;

    private void EnsureSurface(int w, int h)
    {
        // Queued SDL resize events can lag the native size. UpdateLayeredWindow also sets the
        // HWND size, so presenting a stale bitmap would undo the user's resize and feed it back.
        if (OperatingSystem.IsWindows() && _alphaPresenter is not null)
        {
            // Null means minimised, or Windows would not say — either way there is nothing to size
            // to, and the queued SDL event's own numbers are the stale ones we are avoiding.
            if (_alphaPresenter.WindowSize is not { } native) return;
            (w, h) = native;
        }
        if (w <= 0 || h <= 0) return;
        // The logical size is the tracker's business, and it is told the scale read AT THIS MOMENT
        // rather than a cached one — that is what separates a user dragging an edge from the OS
        // moving us across a DPI boundary. Deriving it here from _deviceScale is the bug that made
        // the GL window fail to shrink on the way back, intermittently, and this path had it too.
        if (_scale is not null && !_resizingForDpi && _trackMonitorDpi)
            ApplyDpiResize(_scale.ObserveFramebuffer(w, h, ReadDeviceScale()));
        if (_gl is not null)
        {
            // No bitmap and no texture: the surface is framebuffer 0 at the DRAWABLE size, which the
            // presenter measures itself. _width/_height stay the window size, because that is the
            // space pointer and finger coordinates arrive in.
            var changed = w != _width || h != _height;
            _width = w; _height = h;
            _gl.EnsureSurface();
            _presentDirty = true;
            if (changed) SurfaceRecreated?.Invoke();
            return;
        }
        // Same size and alive: keep the retained pixels. This matters beyond thrift — SDL delivers
        // a size change both to the resize WATCH (which repaints) and again from the polled queue;
        // recreating on the echo would throw away the frame the watch just painted.
        if (_bitmap is not null && w == _width && h == _height) return;
        _width = w; _height = h;
        if (_gpuRenderer is null) _canvas?.Dispose();
        _bitmap?.Dispose();
        _bitmap = new SKBitmap(new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Premul));
        _canvas = _gpuRenderer?.Resize(w, h) ?? new SKCanvas(_bitmap);
        if (_texture is not null) _sdl.DestroyTexture(_texture);
        if (_alphaPresenter is null)
            _texture = _sdl.CreateTexture(_renderer, PixelFormatArgb8888, (int)TextureAccess.Streaming, w, h);
        _presentDirty = true;
        SurfaceRecreated?.Invoke();
    }

    /// <summary>#139 diagnostic: say what the alpha path is actually doing, a few seconds in and
    /// again later. Frames dropped, the readback cost the GPU mode pays, and whether the resize
    /// watch is streaming — the three numbers that separate "working" from "looks like it works".</summary>
    private void ReportAlphaState()
    {
        if (!OperatingSystem.IsWindows() || _alphaPresenter is null || _alphaReports >= 3) return;
        if (_clock.Elapsed.TotalSeconds < (_alphaReports + 1) * 4) return;
        _alphaReports++;
        var gpu = _gpuRenderer is { Readbacks: > 0 } g
            ? $", readback {g.AverageReadbackMs:0.00} ms x{g.Readbacks} at {_width}x{_height}"
            : "";
        Console.WriteLine($"[CupriFace] alpha after {_clock.Elapsed.TotalSeconds:0}s: "
            + $"dropped {_alphaPresenter.DroppedFrames}, modal frames {ModalFrames} "
            + $"(resize {ResizeFrames}){gpu}");
    }

    private int _alphaReports;

    private void RenderFrame()
    {
        if (!TryBeginFrame()) return;
        try { RenderFrameCore(); }
        finally { EndFrame(); }
    }

    private void RenderFrameCore()
    {
        if (_gl is not null) { RenderFrameGl(); return; }
        if (OperatingSystem.IsWindows() && _alphaPresenter is not null)
        {
            if (_alphaPresenter.WindowSize is not { } size || size.Width <= 0 || size.Height <= 0) return;
            EnsureSurface(size.Width, size.Height);
        }
        if (_canvas is null || _bitmap is null) return;
        _gpuRenderer?.MakeCurrent();

        var delta = _clock.Elapsed.TotalSeconds - _last;
        _last = _clock.Elapsed.TotalSeconds;

        if (RenderIncrementalFrame is { } incremental)
        {
            // Damage-aware path: the bitmap retains last frame's pixels; the callback repaints only the
            // changed rect (or nothing). Upload just that region; skip presenting entirely when clean.
            _stats.BeginFrame(delta);
            var damage = incremental(new RenderContext(_canvas, _width, _height, _stats, _gpuRenderer?.Context));
            _canvas.Flush();
            _stats.EndFrame();

            if (damage is { } d && d.Width > 0 && d.Height > 0)
            {
                _gpuRenderer?.ReadBack(_bitmap);
                var rect = new Silk.NET.Maths.Rectangle<int>(d.Left, d.Top, d.Width, d.Height);
                var pixels = (byte*)_bitmap.GetPixels() + d.Top * _width * 4 + d.Left * 4;
                if (_alphaPresenter is null)
                    _sdl.UpdateTexture(_texture, &rect, pixels, _width * 4); // pitch = the full row stride
                _presentDirty = true;
            }
            if (!_presentDirty) return; // unchanged and not exposed — don't even present
            _presentDirty = false;
        }
        else
        {
            _stats.BeginFrame(delta);
            Render?.Invoke(new RenderContext(_canvas, _width, _height, _stats, _gpuRenderer?.Context));
            _canvas.Flush();
            _gpuRenderer?.ReadBack(_bitmap);
            _stats.EndFrame();
            if (_alphaPresenter is null)
                _sdl.UpdateTexture(_texture, null, (void*)_bitmap.GetPixels(), _width * 4);
        }

        if (OperatingSystem.IsWindows() && _alphaPresenter is not null)
        {
            // A refused frame is dropped and reported once; the window keeps what it last showed.
            // The damage path has already cleared the dirty flag by here, so set it BACK — otherwise
            // a frame Windows refused during a lock or a monitor change is simply never redrawn, and
            // the window sits on stale pixels until something else happens to dirty it.
            if (!_alphaPresenter.Present(_bitmap)) _presentDirty = true;
            if (_frameDumpPath is { } alphaDump && ++_presentCount % 15 == 0) DumpPresentedPixels(alphaDump);
            return;
        }
        _sdl.RenderClear(_renderer);
        _sdl.RenderCopy(_renderer, _texture, null, null);
        // Throttled: a full read-back + PNG encode per present would starve the UI thread (and
        // with it the UIA provider). Every Nth present keeps the file ≲1 s stale.
        if (_frameDumpPath is { } dump && ++_presentCount % 15 == 0) DumpPresentedPixels(dump);
        _sdl.RenderPresent(_renderer);
    }

    /// <summary>
    /// The GL frame: draw into framebuffer 0 and swap — or, when nothing changed, do neither.
    ///
    /// <para>The default framebuffer is not retained across a swap, so this path has no "re-present
    /// the old pixels" move: an expose must be a full redraw. <see cref="SurfaceRecreated"/> is how
    /// the host is told to redraw everything, so an exposed window raises it and the next
    /// <see cref="RenderIncrementalFrame"/> call sees the host's dirty flag. A frame that is not
    /// drawn is not swapped, and the front buffer keeps what it last showed — the same rule as the
    /// GL window's manual swap.</para>
    /// </summary>
    private void RenderFrameGl()
    {
        _gl!.MakeCurrent();
        var canvas = _gl.EnsureSurface();
        if (canvas is null) return;
        var (dw, dh) = _gl.DrawableSize;

        if (_presentDirty) { SurfaceRecreated?.Invoke(); _presentDirty = false; }

        var delta = _clock.Elapsed.TotalSeconds - _last;
        _last = _clock.Elapsed.TotalSeconds;
        _stats.BeginFrame(delta);
        bool drew;
        if (RenderIncrementalFrame is { } incremental)
        {
            var damage = incremental(new RenderContext(canvas, dw, dh, _stats, _gl.Context));
            drew = damage is { } d && d.Width > 0 && d.Height > 0;
        }
        else
        {
            Render?.Invoke(new RenderContext(canvas, dw, dh, _stats, _gl.Context));
            drew = true;
        }
        _stats.EndFrame();
        if (!drew) return;

        _gl.Present();
        if (_frameDumpPath is { } dump && ++_presentCount % 15 == 0) DumpGlPixels(dump);
    }

    private void DumpGlPixels(string path)
    {
        try
        {
            using var img = _gl?.Snapshot();
            if (img is null) return;
            using var data = img.Encode(SKEncodedImageFormat.Png, 90);
            using var f = File.Create(path);
            data.SaveTo(f);
        }
        catch { /* diagnostics never throw */ }
    }

    // CUPRIFACE_FRAME_DUMP=<file.png>: periodically read the pixels BACK FROM THE RENDER TARGET
    // (not our bitmap — the texture upload is exactly what can silently go wrong) and overwrite
    // the file. Ground truth of what the window presents, for environments where OS-level screen
    // capture is unavailable (locked sessions, CI). Debug only, hence the env gate.
    private readonly string? _frameDumpPath = Environment.GetEnvironmentVariable("CUPRIFACE_FRAME_DUMP");
    private int _presentCount;

    private void DumpPresentedPixels(string path)
    {
        try
        {
            using var bmp = new SKBitmap(new SKImageInfo(_width, _height, SKColorType.Bgra8888, SKAlphaType.Premul));
            if (_alphaPresenter is not null)
            {
                if (!_bitmap!.CopyTo(bmp)) return;
            }
            else if (_sdl.RenderReadPixels(_renderer, null, PixelFormatArgb8888, (void*)bmp.GetPixels(), _width * 4) != 0) return;
            using var img = SKImage.FromBitmap(bmp);
            using var png = img.Encode(SKEncodedImageFormat.Png, 90);
            using var f = File.Create(path);
            png.SaveTo(f);
        }
        catch { /* diagnostics must never take the window down */ }
    }

    public void Dispose()
    {
        if (_resizeWatch is not null)
        {
            _sdl.DelEventWatch(new PfnEventFilter(_resizeWatch), null);
            _resizeWatch = null;
        }
        if (OperatingSystem.IsWindows()) _alphaPresenter?.Dispose();
        _alphaPresenter = null;
        foreach (var p in _cursors.Values) _sdl.FreeCursor((Cursor*)p);
        _cursors.Clear();
        _gl?.Dispose(); _gl = null;
        if (_texture is not null) _sdl.DestroyTexture(_texture);
        if (_renderer is not null) _sdl.DestroyRenderer(_renderer);
        if (_window is not null) _sdl.DestroyWindow(_window);
        _sdl.Quit();
        if (_registeredAlphaClass) { _sdl.UnregisterApp(); _registeredAlphaClass = false; }
        if (_gpuRenderer is null) _canvas?.Dispose();
        _gpuRenderer?.Dispose();
        _gpuRenderer = null;
        _bitmap?.Dispose();
    }
}
