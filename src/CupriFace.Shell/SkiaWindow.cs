using System.Diagnostics;
using System.Runtime.InteropServices;
using CupriFace.Hosting;
using CupriFace.Interaction;
using Silk.NET.Input;
using Silk.NET.Maths;
using Silk.NET.Windowing;
using SkiaSharp;
// Aliases, not a namespace import: Silk.NET.GLFW and Silk.NET.Input both define MouseButton and Key,
// and pulling the whole namespace in makes every existing use of those ambiguous.
using GlfwApi = Silk.NET.GLFW.Glfw;
using GlfwWindow = Silk.NET.GLFW.WindowHandle;

namespace CupriFace.Shell;

/// <summary>
/// M0 shell (DESIGN.md Layer 0 + Layer 4 bootstrap). Owns an OS window (Silk.NET),
/// an OpenGL context, and a Skia GPU surface bound to the default framebuffer.
/// Raises <see cref="Render"/> once per vsync'd frame with a ready-to-draw
/// <see cref="RenderContext"/>.
///
/// SCOPE NOTE: this is the single-threaded foundation. The render-thread /
/// commit-snapshot split (DESIGN.md §7.2) is the next increment of M0 and layers
/// on top of this without changing the public draw contract.
/// </summary>
public sealed class SkiaWindow : IDisposable
{
    private readonly WindowOptions _options;
    private readonly FrameStats _stats = new();
    private readonly bool _darkWindowChrome;
    private readonly SKColor _windowChromeColor;

    private IWindow? _window;
    private IInputContext? _input;
    private GRGlInterface? _glInterface;
    private GRContext? _grContext;
    private GRBackendRenderTarget? _renderTarget;
    private SKSurface? _surface;
    private Vector2D<int> _fbSize;

    /// <summary>Raised each frame after the surface is ready. Draw here.</summary>
    public event Action<RenderContext>? Render;

    /// <summary>Raised once per loop iteration, drawn or skipped, on the UI thread — the hook for
    /// host work that must run there every frame (e.g. draining the UIA action queue). Fires
    /// before the render-or-skip decision, so work done here can dirty this same frame.</summary>
    public event Action? Tick;

    /// <summary>The Win32 window handle once the window exists; null before <see cref="Run"/> and
    /// on every other OS. What the UIA bridge attaches to.</summary>
    public nint? Win32Hwnd => _window?.Native?.Win32?.Hwnd;

    /// <summary>The NSWindow once the window exists; null before <see cref="Run"/> and on every
    /// other OS. What the NSAccessibility bridge subclasses the content view of.</summary>
    public nint? CocoaWindow => _window?.Native?.Cocoa;

    /// <summary>Screen position of the client area's top-left (GLFW reports the content area, which
    /// is exactly the origin pointer coordinates are relative to).</summary>
    public (int X, int Y) ScreenPosition => _window is { } w ? (w.Position.X, w.Position.Y) : (0, 0);

    /// <summary>
    /// Where the cursor is <i>now</i>, in logical client units — asked of the platform rather than
    /// remembered from the last event.
    ///
    /// <para>This exists for one reason: <b>a file-drop event carries no coordinates.</b> GLFW's drop
    /// callback hands over paths and nothing else, so the only way to know what the user dropped the
    /// files ON is to ask where the pointer is at that moment. The cached position Silk keeps from
    /// pointer callbacks is no use — during an OS drag the window receives no pointer events at all,
    /// so that value is from before the drag started and may predate the cursor ever entering the
    /// window. <c>glfwGetCursorPos</c> queries the OS, which is what makes it correct here.</para>
    /// </summary>
    private (float X, float Y)? CursorInClient()
    {
        if (_window?.Native?.Glfw is not { } handle) return null;
        try
        {
            unsafe
            {
                GlfwApi.GetCursorPos((Silk.NET.GLFW.WindowHandle*)handle, out var x, out var y);
                return ToLogicalClient((float)x, (float)y);
            }
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
        {
            return null;   // no GLFW under us (a headless or SDL path); the caller falls back
        }
    }

    private static Silk.NET.GLFW.Glfw? _glfwApi;
    private static Silk.NET.GLFW.Glfw GlfwApi => _glfwApi ??= Silk.NET.GLFW.Glfw.GetApi();

    /// <summary>Nudge the window by a delta, for a frameless window being dragged by an element that
    /// stands in for its missing title bar. A delta rather than a destination because that is what the
    /// engine can report — it knows how far the pointer travelled, not where the window sits.</summary>
    public void MoveBy(int dx, int dy)
    {
        if (_window is not { } w) return;
        w.Position = new Silk.NET.Maths.Vector2D<int>(w.Position.X + dx, w.Position.Y + dy);
    }

    /// <summary>True while the window is OS-fullscreen (see <see cref="SetFullscreen"/>).
    ///
    /// <para>GLFW is asked for the window's MONITOR rather than Silk being asked for its state.
    /// Silk's <c>WindowState</c> getter reports Iconified and Maximized AHEAD of Fullscreen, and
    /// GLFW keeps the maximized attribute set while a maximized window is fullscreen — so a window
    /// maximized before it went fullscreen reported "Maximized", which reads as "not fullscreen".
    /// Everything downstream then went wrong at once: <see cref="SetFullscreen"/> saw the state it
    /// was asked for and returned early, so exit left the window fullscreen; Escape never exited;
    /// and the host told the document fullscreen had FAILED, which dropped the video back into the
    /// layout around a window that was still fullscreen (#304). Having the monitor is GLFW's own
    /// definition of fullscreen and is immune to that precedence.</para></summary>
    public bool IsFullscreen => GlfwFullscreen ?? _window?.WindowState == WindowState.Fullscreen;

    /// <summary>Whether GLFW has this window on a monitor — fullscreen, by GLFW's own definition.
    /// Null when GLFW is not the windowing layer underneath, which leaves the caller on Silk's
    /// answer, exactly as every non-GLFW host already relied on.</summary>
    private unsafe bool? GlfwFullscreen
    {
        get
        {
            if (GlfwWindowHandle is not { } handle) return null;
            try { return GlfwApi.GetWindowMonitor((GlfwWindow*)handle) is not null; }
            catch { return null; }   // an optional nicety must never take the window down
        }
    }

    // The state to restore on exit — a maximized window must come back maximized, not Normal.
    private WindowState _beforeFullscreen = WindowState.Normal;
    // …and WHERE it was, because going fullscreen through GLFW moves the window to a monitor and
    // forgets where it came from. Null until a GLFW-driven fullscreen has actually happened.
    private (int X, int Y, int W, int H)? _boundsBeforeFullscreen;

    /// <summary>Enter/leave fullscreen (the host maps <c>WindowCommandRequested</c> and the
    /// Escape-to-exit convention here). Resize events flow as normal, so the app reflows.
    ///
    /// <para>Fullscreen goes to the monitor the window is ON, not the primary one. Asking the
    /// windowing layer for "fullscreen" without naming a monitor gets you the primary display, so a
    /// window on a second screen jumped across to the first every time (#304). Exit restores the
    /// exact bounds the window had, because the trip through a monitor loses them.</para></summary>
    public void SetFullscreen(bool on)
    {
        if (_window is null || IsFullscreen == on) return;
        if (on)
        {
            _beforeFullscreen = _window.WindowState;
            if (!GlfwFullscreenOnCurrentMonitor()) _window.WindowState = WindowState.Fullscreen;
        }
        else if (!GlfwRestoreFromFullscreen())
        {
            _window.WindowState = _beforeFullscreen == WindowState.Fullscreen ? WindowState.Normal : _beforeFullscreen;
        }
        _forceRender = true;
    }

    /// <summary>
    /// Put the window fullscreen on the monitor that currently contains it, remembering where it
    /// was. False when GLFW is not the windowing layer underneath (the caller then falls back to
    /// the platform-agnostic path, which is what every non-GLFW host already did).
    /// </summary>
    private unsafe bool GlfwFullscreenOnCurrentMonitor()
    {
        if (GlfwWindowHandle is not { } handle) return false;
        try
        {
            var glfw = GlfwApi;
            var window = (GlfwWindow*)handle;
            glfw.GetWindowPos(window, out var wx, out var wy);
            glfw.GetWindowSize(window, out var ww, out var wh);
            if (ww <= 0 || wh <= 0) return false;

            var monitor = MonitorContaining(glfw, wx + ww / 2, wy + wh / 2);
            if (monitor is null) return false;

            var mode = glfw.GetVideoMode(monitor);
            if (mode is null) return false;
            glfw.GetMonitorPos(monitor, out var mx, out var my);

            _boundsBeforeFullscreen = (wx, wy, ww, wh);
            glfw.SetWindowMonitor(window, monitor, mx, my, mode->Width, mode->Height, mode->RefreshRate);
            return true;
        }
        catch
        {
            return false;   // an optional nicety must never take the window down
        }
    }

    /// <summary>Put the window back exactly where it was. False if we never moved it.</summary>
    private unsafe bool GlfwRestoreFromFullscreen()
    {
        if (_boundsBeforeFullscreen is not { } b || GlfwWindowHandle is not { } handle) return false;
        try
        {
            GlfwApi.SetWindowMonitor((GlfwWindow*)handle, null, b.X, b.Y, b.W, b.H, 0);
            _boundsBeforeFullscreen = null;
            // A window that was maximized before is restored to that, not to the bounds above.
            if (_beforeFullscreen == WindowState.Maximized) _window!.WindowState = WindowState.Maximized;
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>The monitor whose area contains a point — the window's own centre, so a window
    /// straddling two screens goes fullscreen on the one showing most of it. Null if none does
    /// (a window dragged off-screen), which leaves the caller on its fallback.</summary>
    private static unsafe Silk.NET.GLFW.Monitor* MonitorContaining(GlfwApi glfw, int px, int py)
    {
        var monitors = glfw.GetMonitors(out var count);
        if (monitors is null || count <= 0) return null;
        for (var i = 0; i < count; i++)
        {
            var m = monitors[i];
            if (m is null) continue;
            var mode = glfw.GetVideoMode(m);
            if (mode is null) continue;
            glfw.GetMonitorPos(m, out var mx, out var my);
            if (px >= mx && px < mx + mode->Width && py >= my && py < my + mode->Height) return m;
        }
        return null;
    }

    /// <summary>Change the native always-on-top state while the window is running.</summary>
    public void SetTopMost(bool on)
    {
        if (_window is not null)
        {
            _window.TopMost = on;
        }
    }

    // ---- device scale (#137) -------------------------------------------------------------------

    private readonly bool _dpiAware;
    private readonly bool _trackMonitorDpi;
    private readonly bool _transparent;   // asked for, not necessarily achieved — see TransparencyProbe
    private readonly System.Diagnostics.Stopwatch _upTime = System.Diagnostics.Stopwatch.StartNew();
    private long? _firstPresentMs;        // when anything first reached the screen
    private float _deviceScale = 1f;
    private Vector2D<int> _logicalSize;                 // seeds the tracker once the window exists
    private WindowScaleTracker? _scale;                 // owns the logical size after that
    private bool _resizingForDpi;                       // re-entrancy: our own resize is not a user's

    /// <summary>Whether the DPI feature is switched on at all — the process-wide kill switch, read
    /// once here so the non-Windows paths do not have to know about the Windows helper.</summary>
    private static bool WindowsDpiEnabled => !OperatingSystem.IsWindows() || WindowsDpi.Enabled;

    /// <summary>
    /// D: what the OS says a logical pixel is worth on the monitor this window is on. 1 until the
    /// window exists, and 1 for the whole life of a window created with <c>dpiAware: false</c>.
    /// </summary>
    public float DeviceScale => _deviceScale;

    /// <summary>Raised when the window lands on a monitor with a different scale, with the new D.
    /// The host rebuilds anything sized in device pixels and forces a clean frame — a raster surface
    /// allocated for the old scale is the wrong number of pixels for the new one.</summary>
    public event Action<float>? DeviceScaleChanged;

    /// <summary>
    /// Read D from whichever source this platform actually has.
    ///
    /// <para>Windows needs asking directly: GLFW sizes its windows in physical pixels there, so the
    /// framebuffer-to-window ratio every other platform reports its scaling through is a constant 1
    /// no matter what the monitor is set to. Everywhere else that ratio IS the scale — 2 on a Retina
    /// panel, 1 on X11 — and costs no P/Invoke to read.</para>
    /// </summary>
    private float ReadDeviceScale()
    {
        if (!_dpiAware) return 1f;
        if (OperatingSystem.IsWindows())
            return Win32Hwnd is { } hwnd ? HostScale.Sanitize(WindowsDpi.GetScaleForWindow(hwnd)) : _deviceScale;
        if (_window is { } w && w.Size.X > 0 && _fbSize.X > 0)
            return HostScale.Sanitize((float)_fbSize.X / w.Size.X);
        return 1f;
    }

    /// <summary>
    /// GLFW's pointer coordinates → logical client units, done ONCE, here, because the conversion is
    /// a property of the backend rather than of the app.
    ///
    /// <para>GLFW reports the cursor in window units, which are physical pixels on Windows and
    /// points on macOS. The ratio that normalises both is the logical client size over the window
    /// size: on Windows that is 1/D (the host must divide), on Retina it is exactly 1 (the host must
    /// NOT — dividing by D again is the double-divide that puts a click two-thirds of the way to
    /// where the user aimed).</para>
    /// </summary>
    private (float X, float Y) ToLogicalClient(float x, float y)
    {
        if (_window is not { } w || w.Size.X <= 0 || w.Size.Y <= 0 || _fbSize.X <= 0) return (x, y);
        return (x * (_fbSize.X / _deviceScale) / w.Size.X,
                y * (_fbSize.Y / _deviceScale) / w.Size.Y);
    }

    /// <summary>
    /// Follow the window onto another monitor: re-read D and, when it moved, resize the window so it
    /// keeps the same LOGICAL size — which is what Per-Monitor-V2 is for. The window stays the same
    /// physical size on the desk and simply gains or loses pixels; without this it would keep its
    /// pixel count and visibly shrink on the sharper screen.
    /// </summary>
    private void PollDeviceScale()
    {
        if (!_dpiAware || !_trackMonitorDpi || _window is null || _scale is null || _resizingForDpi) return;
        ApplyDpiResize(_scale.ObserveScale(ReadDeviceScale()));
    }

    /// <summary>
    /// Act on a transition the tracker reported: resize to keep the logical size, drop the surfaces
    /// and tell the host.
    ///
    /// <para>Guarded against re-entering itself, because setting <c>Size</c> delivers the framebuffer
    /// callback SYNCHRONOUSLY — and that callback is one of the places this is called from.</para>
    /// </summary>
    private void ApplyDpiResize((int Width, int Height)? wanted)
    {
        if (_scale is null) return;
        _deviceScale = _scale.DeviceScale;
        if (wanted is not { } size || _window is null) return;

        DpiTrace.Significant(
            $"GL scale -> {_deviceScale:0.###}, resize to {size.Width}x{size.Height} " +
            $"(logical {_scale.LogicalWidth}x{_scale.LogicalHeight})");
        _resizingForDpi = true;
        try
        {
            var v = new Vector2D<int>(size.Width, size.Height);
            if (_window.Size != v) _window.Size = v;
            _fbSize = _window.FramebufferSize;
        }
        catch (Exception ex)
        {
            // Resizing from inside a resize callback is refused on some platforms. Survivable — the
            // window is merely the wrong size until the next event — but never silent.
            if (!_dpiResizeFailureReported)
            {
                _dpiResizeFailureReported = true;
                Console.Error.WriteLine(
                    $"[CupriFace] DPI resize refused ({ex.GetType().Name}: {ex.Message}); " +
                    "the window keeps its pixel size across this monitor change.");
            }
        }
        finally { _resizingForDpi = false; }

        // The surface is sized in device pixels, so it is now the wrong shape whether or not the
        // framebuffer callback fired; drop it and force a repaint rather than trusting the resize.
        InvalidateSurface();
        _forceRender = true;
        DeviceScaleChanged?.Invoke(_deviceScale);
    }

    private bool _dpiResizeFailureReported;

    /// <summary>Raised on left-button press with client-area coordinates and the click count
    /// (1/2/3 = single/double/triple — for word/line text selection).</summary>
    public event Action<float, float, int>? PointerDown;
    public event Action<float, float>? MiddlePointerDown;
    public event Action<float, float>? RightPointerDown;     // right-click → context menu
    public event Action<float, float>? PointerMove;
    /// <summary>Deliver only the last of a run of pointer moves that arrived between two frames
    /// (<see cref="CupriApp.CoalescePointerMoves"/>). Set before <see cref="Run"/>.</summary>
    public bool CoalescePointerMoves { get; set; }
    private PointerMoveCoalescer? _moves;
    public event Action<float, float>? PointerUp;
    public event Action<float, float>? MiddlePointerUp;
    public event Action<float, float, float, KeyMods>? PointerWheel; // x, y, deltaY (notches), mods — Ctrl+wheel is zoom
    /// <summary>Files dragged in from the OS and dropped: the point, in logical client units, and the
    /// paths. See <see cref="CursorInClient"/> for where the point comes from — the platform does not
    /// supply one — and note that GLFW gives <b>no warning before the drop</b>, so this host never
    /// raises a drag-over and a <c>:drop-over</c> highlight never appears on it.</summary>
    public event Action<float, float, string[]>? FilesDropped;

    public event Action<string>? TextEntered;
    /// <summary>
    /// A game controller, wired to the SAME events the keyboard raises.
    ///
    /// <para>The D-pad becomes the arrow keys and A/B become Enter/Escape, which is not a shortcut
    /// but the point: a pad then inherits everything the keyboard already has — directional
    /// navigation, corner moves decided from what is still held, activation, closing an overlay —
    /// without a parallel path that could come to disagree with it. It is also what Android does for
    /// free, since the OS reports a controller D-pad as the same keycodes an arrow key produces, so
    /// the two hosts end up behaving identically rather than merely similarly.</para>
    ///
    /// <para>The stick cannot go the same way: it is an axis, not a press, so it is raised raw and
    /// the host turns it into moves through a <c>GamepadDriver</c>.</para>
    /// </summary>
    private void WireGamepad(IGamepad pad)
    {
        // Silk applies a deadzone of its own, which would compound with the app's and leave
        // CupriDocument.GamepadDeadzone quietly not meaning what it says. Take the raw axis and let
        // the app's number be the only one.
        pad.Deadzone = new Deadzone(0f, DeadzoneMethod.Traditional);

        KeyDiag.Log($"gl gamepad connected: {pad.Name}");
        GamepadConnected?.Invoke(new GamepadInfo(pad.Name, "glfw", Recognised: true));
        pad.ButtonDown += (_, b) =>
        {
            KeyDiag.Log($"gl gamepad down {b.Name} -> {ToEditKey(b.Name)?.ToString() ?? "(unmapped)"}");
            if (ToEditKey(b.Name) is { } ek) GamepadKey?.Invoke(ek, true);
        };
        pad.ButtonUp += (_, b) => { if (ToEditKey(b.Name) is { } ek) GamepadKey?.Invoke(ek, false); };
        // Thumbstick 0 is the left stick. Y is DOWN-positive here, matching the engine's own
        // coordinate space: Silk's GLFW backend passes GLFW_GAMEPAD_AXIS_LEFT_Y straight through,
        // and GLFW defines -1 as up.
        pad.ThumbstickMoved += (_, stick) =>
        {
            if (stick.Index != 0) return;
            PublishStick(stick.X, stick.Y, "gl gamepad");
        };
    }

    /// <summary>
    /// A device GLFW did not recognise as a gamepad.
    ///
    /// <para>GLFW only calls something a gamepad if it has a mapping for it in its controller
    /// database; everything else is a plain joystick with numbered axes and no agreed meaning. Those
    /// never reached <see cref="_input"/>'s <c>Gamepads</c>, so an unusual pad — or a virtual one —
    /// produced nothing at all, silently, which is the failure this engine is already too good at.
    /// </para>
    ///
    /// <para>Only honoured while NO gamepad is connected. A recognised device appears in both lists,
    /// and handling it twice would move the selection two squares per push. "No gamepad" is also the
    /// only situation in which guessing at axis 0 and 1 is defensible: on an unmapped device they are
    /// a convention, not a promise, so this is a fallback rather than a second supported path.</para>
    /// </summary>
    private void WireJoystick(IJoystick stick)
    {
        KeyDiag.Log($"gl joystick connected (NOT a recognised gamepad): {stick.Name}");
        GamepadConnected?.Invoke(new GamepadInfo(stick.Name, "glfw", Recognised: false));
        stick.AxisMoved += (js, axis) =>
        {
            if (_input is { Gamepads.Count: > 0 }) return;      // a real gamepad is driving
            if (axis.Index is 0) _joyX = axis.Position;
            else if (axis.Index is 1) _joyY = axis.Position;
            else return;
            PublishStick(_joyX, _joyY, "gl joystick");
        };
        // A joystick's hat is what a D-pad usually is on an unmapped device. It reports a POSITION,
        // not presses, so the keys it no longer includes have to be released explicitly — otherwise
        // every direction the hat ever visited stays held for the rest of the session, and held state
        // is what decides whether two presses were a corner.
        stick.HatMoved += (js, hat) =>
        {
            if (_input is { Gamepads.Count: > 0 }) return;
            var now = HatKeys(hat.Position).ToArray();
            foreach (var was in _hatHeld) if (!now.Contains(was)) GamepadKey?.Invoke(was, false);
            foreach (var ek in now) if (!_hatHeld.Contains(ek)) GamepadKey?.Invoke(ek, true);
            _hatHeld = now;
        };
    }

    private float _joyX, _joyY;
    private EditKey[] _hatHeld = [];
    private float _lastStickX = float.NaN, _lastStickY = float.NaN;

    /// <summary>Forward a stick reading — but only when it CHANGED.
    ///
    /// <para>A Steam Virtual Gamepad emits a near-identical neutral sample continuously, so without
    /// this every frame does the work of a push that never happened and the diagnostic log fills with
    /// a stick nobody touched. Comparing exactly is right: these arrive as the same float until the
    /// stick actually moves, and a tolerance would only invent a threshold that
    /// <see cref="CupriDocument.GamepadDeadzone"/> already owns.</para>
    /// </summary>
    private void PublishStick(float x, float y, string what)
    {
        if (x == _lastStickX && y == _lastStickY) return;
        _lastStickX = x; _lastStickY = y;
        // The SIGN is the one thing here that cannot be checked without hardware: push the stick down
        // and this must read y > 0, or navigation runs upside down.
        KeyDiag.Log($"{what} stick x={x:F2} y={y:F2}");
        GamepadStick?.Invoke(x, y);
    }

    /// <summary>A hat position as the arrow keys it stands for — a diagonal is both of them, which is
    /// also how the engine wants a corner expressed.</summary>
    private static IEnumerable<EditKey> HatKeys(Position2D p)
    {
        if (p is Position2D.Up or Position2D.UpLeft or Position2D.UpRight) yield return EditKey.Up;
        if (p is Position2D.Down or Position2D.DownLeft or Position2D.DownRight) yield return EditKey.Down;
        if (p is Position2D.Left or Position2D.UpLeft or Position2D.DownLeft) yield return EditKey.Left;
        if (p is Position2D.Right or Position2D.UpRight or Position2D.DownRight) yield return EditKey.Right;
    }

    private static EditKey? ToEditKey(ButtonName b) => b switch
    {
        ButtonName.DPadUp => EditKey.Up,
        ButtonName.DPadDown => EditKey.Down,
        ButtonName.DPadLeft => EditKey.Left,
        ButtonName.DPadRight => EditKey.Right,
        ButtonName.A => EditKey.Enter,     // activate, through the path Enter already takes
        ButtonName.B => EditKey.Escape,    // back / cancel, which is what Escape already does
        _ => null,
    };

    /// <summary>One mapping for both directions. It used to live inline in the KeyDown lambda, which
    /// is why releases could not be forwarded without duplicating it — and a duplicate would drift.
    /// <paramref name="shift"/> only distinguishes Tab from Shift+Tab; releases pass false.</summary>
    private static EditKey ToEditKey(Key key, bool shift) => key switch
    {
        Key.Backspace => EditKey.Backspace,
        Key.Delete => EditKey.Delete,
        Key.Left => EditKey.Left,
        Key.Right => EditKey.Right,
        Key.Home => EditKey.Home,
        Key.End => EditKey.End,
        Key.Enter or Key.KeypadEnter => EditKey.Enter,
        Key.Up => EditKey.Up,
        Key.Down => EditKey.Down,
        Key.Tab => shift ? EditKey.ShiftTab : EditKey.Tab,
        Key.Escape => EditKey.Escape,
        // F1..F12 are contiguous in both enums.
        >= Key.F1 and <= Key.F12 => EditKey.F1 + (key - Key.F1),
        _ => EditKey.None,
    };

    public event Action<EditKey, KeyMods>? EditKeyPressed;  // key + Shift/Ctrl modifiers
    public event Action<EditKey>? EditKeyReleased;          // the same key let go; see kb.KeyUp
    public event Action? FocusLost;                         // every held key is now someone else's
    public event Action<float, float>? GamepadStick;        // left stick, -1..1, y DOWN positive

    // A controller's D-pad and face buttons, SEPARATE from EditKeyPressed even though they stand for
    // the same keys. The host has to be able to tell them apart: an application that owns its own
    // input source switches the host's PAD off and keeps its keyboard, and a single event cannot be
    // half-ignored. (down: true = pressed, false = released.)
    public event Action<EditKey, bool>? GamepadKey;
    public event Action<GamepadInfo>? GamepadConnected;
    public event Action<GamepadInfo>? GamepadDisconnected;
    public event Action<char, KeyMods>? Shortcut;           // Ctrl/Cmd + letter (a/c/x/v …) or =/-/0 (zoom)

    /// <summary>
    /// OS clipboard text, for copy/cut/paste.
    ///
    /// <para>GLFW's clipboard is UTF-8, and Silk's binding for it (which is what
    /// <c>IKeyboard.ClipboardText</c> calls) decodes those bytes as the ANSI code page. Pasting
    /// <c>a—b€ü</c> produced <c>aâ€”bâ‚¬Ã¼</c>: every non-ASCII character in a pasted quotation, name
    /// or price came through as mojibake, and copying out wrote the same mangling back to the
    /// clipboard for whatever read it next. Measured, not guessed — the raw bytes round-trip
    /// perfectly through the very same call.</para>
    ///
    /// <para>So the entry points are resolved through GLFW's own loader and marshalled explicitly,
    /// exactly as the SDL software window already does. Falls back to Silk's property if either
    /// symbol cannot be resolved, which keeps ASCII working on a GLFW that somehow lacks them.</para>
    /// </summary>
    public string? ClipboardText
    {
        get
        {
            unsafe
            {
                if (GlfwClipboard is { } g && g.Get != 0 && GlfwWindowHandle is { } h)
                {
                    var p = ((delegate* unmanaged[Cdecl]<GlfwWindow*, byte*>)g.Get)((GlfwWindow*)h);
                    return p is null ? null : Marshal.PtrToStringUTF8((IntPtr)p);
                }
            }
            return _input?.Keyboards is { Count: > 0 } ks ? ks[0].ClipboardText : null;
        }
        set
        {
            if (value is null) return;
            unsafe
            {
                if (GlfwClipboard is { } g && g.Set != 0 && GlfwWindowHandle is { } h)
                {
                    var utf8 = System.Text.Encoding.UTF8.GetBytes(value + '\0');  // null-terminated UTF-8
                    fixed (byte* b = utf8)
                        ((delegate* unmanaged[Cdecl]<GlfwWindow*, byte*, void>)g.Set)((GlfwWindow*)h, b);
                    return;
                }
            }
            if (_input is not null) foreach (var kb in _input.Keyboards) kb.ClipboardText = value;
        }
    }

    private nint? GlfwWindowHandle => _window?.Native?.Glfw;

    // Resolved once, through GLFW's own loader rather than a hardcoded library name, so this works
    // wherever Silk found glfw3 in the first place.
    private static (nint Get, nint Set)? _glfwClipboard;
    private static bool _glfwClipboardTried;
    private static (nint Get, nint Set)? GlfwClipboard
    {
        get
        {
            if (_glfwClipboardTried) return _glfwClipboard;
            _glfwClipboardTried = true;
            try
            {
                var ctx = GlfwApi.GetApi().Context;
                if (ctx.TryGetProcAddress("glfwGetClipboardString", out var get)
                    && ctx.TryGetProcAddress("glfwSetClipboardString", out var set))
                    _glfwClipboard = (get, set);
            }
            catch (Exception ex) { KeyDiag.Log("glfw clipboard symbols unavailable: " + ex.Message); }
            return _glfwClipboard;
        }
    }

    // Click-count tracking (Silk MouseDown carries no count, unlike SDL): rapid clicks near
    // the same point escalate 1→2→3 for word/line selection.
    private readonly Stopwatch _clickClock = Stopwatch.StartNew();
    private double _lastClickMs; private float _lastClickX, _lastClickY; private int _clickCount;

    /// <summary>
    /// Optional per-frame predicate to request window close (used by the headless
    /// smoke test so a run terminates instead of blocking on the render loop).
    /// </summary>
    public Func<FrameStats, bool>? ShouldClose { get; set; }

    /// <summary>Render-on-demand gate: consulted each frame; false skips drawing AND swapping, so a
    /// static UI costs ~nothing (the front buffer stays on screen). Resize/state/focus changes force
    /// the next frame regardless. Null = render every frame (the old behaviour).</summary>
    public Func<bool>? ShouldRender { get; set; }
    private bool _forceRender = true; // first frame, resize, restore, focus — must repaint

    /// <summary>Asked on a turn of the loop that drew nothing: how many seconds the window may wait
    /// for the OS to hand it an event before it looks again, or 0 to keep turning. Null is 0, which
    /// is the loop as it has always been — a short sleep and another look.
    /// (<c>CupriApp.SleepWhenIdle</c>.)</summary>
    public Func<double>? IdleSeconds { get; set; }

    /// <summary>End a wait begun because of <see cref="IdleSeconds"/>, from any thread: the loop
    /// takes another turn at once. Harmless when the window is not waiting.</summary>
    public void Wake()
    {
        if (!_loopRunning) return;
        try { GlfwApi.PostEmptyEvent(); }
        catch { /* the window is going away; nothing is waiting to be woken */ }
    }

    private volatile bool _loopRunning;
    private bool _renderingFromCallback;   // a frame drawn inside a GLFW callback must not wait for events

    // Pending window icon (RGBA8888) — set before Run(), applied in OnLoad when the window exists.
    private (byte[] Rgba, int W, int H)? _pendingIcon;

    /// <summary>Set the OS window/taskbar icon from raw RGBA8888 pixels (any square size; the
    /// platform scales). Call before <see cref="Run"/>.</summary>
    public void SetIcon(byte[] rgba, int width, int height) => _pendingIcon = (rgba, width, height);

    public FrameStats Stats => _stats;

    public SkiaWindow(string title = "CupriFace", int width = 1024, int height = 768,
        bool transparent = false, bool frameless = false, bool topMost = false,
        bool darkWindowChrome = false, SKColor? windowChromeColor = null,
        bool dpiAware = true, bool trackMonitorDpi = true)
    {
        _transparent = transparent;
        _darkWindowChrome = darkWindowChrome;
        _windowChromeColor = windowChromeColor ?? new SKColor(0x20, 0x20, 0x20);
        _dpiAware = dpiAware && WindowsDpiEnabled;
        _trackMonitorDpi = trackMonitorDpi;
        _logicalSize = new Vector2D<int>(width, height);
        _options = WindowOptions.Default with
        {
            Title = title,
            Size = new Vector2D<int>(width, height),
            VSync = true,               // pace to the display (§7.1 target)
            API = GraphicsAPI.Default,  // OpenGL, double-buffered
            // Cross-platform (GLFW) window traits — no OS-specific code. Transparency needs a
            // compositing window manager (universal on Win8+/macOS/modern Linux); it degrades to
            // an opaque black background where none is present — the host environment's concern.
            TransparentFramebuffer = transparent,
            WindowBorder = frameless ? WindowBorder.Hidden : WindowBorder.Resizable,
            TopMost = topMost,
            // Render-on-demand: we swap manually, ONLY on frames we actually drew — a skipped frame
            // must not flip an undrawn back buffer onto the screen.
            ShouldSwapAutomatically = false,
        };
    }

    public void Run()
    {
        _window = Window.Create(_options);
        _window.Load += OnLoad;
        _window.FramebufferResize += OnFramebufferResize;
        _window.Render += OnRender;
        // Files dragged in from the OS. Silk hands over paths alone, so the point is queried here
        // (CursorInClient); when even that is unavailable we pass the window centre rather than
        // invent an offset, because a drop reported at the wrong element is worse than one reported
        // at no element.
        _window.FileDrop += paths =>
        {
            if (paths is not { Length: > 0 }) return;
            _moves?.Flush();
            var (x, y) = CursorInClient() ?? (_logicalSize.X / 2f, _logicalSize.Y / 2f);
            FilesDropped?.Invoke(x, y, paths);
        };
        _window.Closing += DisposeGpu;
        _loopRunning = true;
        try { _window.Run(); }
        finally { _loopRunning = false; }
    }

    /// <summary>Attempt GL bring-up end to end — window, context, usable GL, Skia interface,
    /// GRContext — on an invisible throwaway window, then tear it all down. Run this in a
    /// DISPOSABLE CHILD PROCESS: on a machine with no OpenGL at all (the paravirtual GPU of
    /// virtualised Macs) glfwCreateWindow fails without setting a GLFW error, Silk.NET then
    /// applies the default window position to the NULL handle, and release-build GLFW (asserts
    /// compiled out) dies with a native SIGSEGV inside glfwSetWindowPos. That cannot be caught —
    /// but it can be CONTAINED in a process whose whole job is to die so the real one doesn't.
    /// A managed failure (no context, unusable GL) throws instead; the child maps both to its
    /// exit code. See DesktopHost.GlProbeSurvives.</summary>
    public static void Probe()
    {
        var options = WindowOptions.Default with
        {
            Title = "cupriface-gl-probe",
            Size = new Vector2D<int>(64, 64),
            IsVisible = false,
            API = GraphicsAPI.Default,
            ShouldSwapAutomatically = false,
        };
        using var window = Window.Create(options);
        window.Load += () =>
        {
            var ctx = window.GLContext
                ?? throw new InvalidOperationException("Probe window was created without a GL context.");
            VerifyGlIsUsable(ctx);
            using var iface = GRGlInterface.Create(name =>
                name.StartsWith("gl", StringComparison.Ordinal) && ctx.TryGetProcAddress(name, out var addr)
                    ? addr : IntPtr.Zero)
                ?? throw new InvalidOperationException("Failed to assemble Skia GL interface.");
            using var gr = GRContext.CreateGl(iface)
                ?? throw new InvalidOperationException("Failed to create Skia GL context.");
            GlTrace("probe: GL bring-up OK");
            window.Close();
        };
        window.Run();
    }

    // CUPRIFACE_GL_DEBUG=1 traces GL bring-up to stderr: the context's version/vendor/renderer,
    // then every proc-address Skia requests. When a broken GL stack kills the process natively,
    // the last trace line names the exact call that did it — evidence obtainable no other way,
    // because the crash is a SIGSEGV inside Skia, past any managed catch.
    private static readonly bool GlDebug =
        Environment.GetEnvironmentVariable("CUPRIFACE_GL_DEBUG") is "1" or "true" or "TRUE";

    private static void GlTrace(string message)
    {
        if (!GlDebug) return;
        Console.Error.WriteLine($"[gl] {message}");
        Console.Error.Flush(); // the process may die on the very next native call
    }

    /// <summary>Throws unless the current context can actually answer <c>glGetString(GL_VERSION)</c>.
    /// Cheap, and it is the exact call whose null result crashes Skia's interface assembly.</summary>
    /// <summary>The driver's GL_RENDERER, once the context has been checked — what
    /// <see cref="CupriDocument.Renderer"/> reports for this window.</summary>
    internal static string GlRenderer { get; private set; } = "";

    private static unsafe void VerifyGlIsUsable(Silk.NET.Core.Contexts.IGLContext ctx)
    {
        // If the loader cannot even produce glGetString there is certainly no GL here, and calling
        // through a null address would be its own segfault.
        if (!ctx.TryGetProcAddress("glGetString", out var addr) || addr == IntPtr.Zero)
            throw new InvalidOperationException("No usable OpenGL: glGetString could not be resolved.");

        // Call it through Silk rather than a hand-rolled function pointer: it already knows each
        // platform's calling convention, and this keeps the shell free of bespoke native interop.
        using var gl = Silk.NET.OpenGL.GL.GetApi(ctx);
        if (gl.GetString(Silk.NET.OpenGL.StringName.Version) is null)
            throw new InvalidOperationException(
                "No usable OpenGL: glGetString(GL_VERSION) returned null (GPU-less or virtual display?).");

        GlRenderer = gl.GetStringS(Silk.NET.OpenGL.StringName.Renderer) ?? "";
        if (GlDebug)
        {
            GlTrace($"version : {gl.GetStringS(Silk.NET.OpenGL.StringName.Version)}");
            GlTrace($"vendor  : {gl.GetStringS(Silk.NET.OpenGL.StringName.Vendor)}");
            GlTrace($"renderer: {gl.GetStringS(Silk.NET.OpenGL.StringName.Renderer)}");
        }
    }

    private void OnLoad()
    {
        DisableFullscreenAutoIconify();
        if (_darkWindowChrome && Win32Hwnd is { } hwnd)
        {
            WindowChrome.TryEnableDarkMode(hwnd, _windowChromeColor);
        }

        var ctx = _window!.GLContext
            ?? throw new InvalidOperationException("Window was created without a GL context.");

        // A context object is not the same as usable GL. On a GPU-less or virtual X server
        // (headless CI, many remote/VM sessions) GLFW hands back a context whose entry points
        // resolve but do nothing: glGetString(GL_VERSION) returns NULL. Skia's interface assembly
        // then parses that null pointer and takes the whole process down with SIGSEGV — captured
        // under gdb in CI, crashing inside gr_glinterface_assemble_interface.
        //
        // A native crash cannot be caught, so the fallback in DesktopHost never got a chance. Ask
        // the context the same question Skia is about to ask, and turn a silent kill into an
        // ordinary exception that the SDL software path already handles.
        VerifyGlIsUsable(ctx);

        // Feed Skia the window's GL loader so it resolves the same context. With CUPRIFACE_GL_DEBUG
        // every lookup is traced BEFORE it resolves — if assembling the interface dies natively, the
        // final trace line is the killer.
        GlTrace("assembling Skia GL interface…");
        _glInterface = GRGlInterface.Create(name =>
        {
            GlTrace($"proc? {name}");        // logged BEFORE the lookup: if the lookup itself dies, this line names it

            // Answer ONLY for OpenGL ("gl*") names. Skia also probes for EGL entry points
            // (eglQueryString, eglGetCurrentDisplay) through this same loader, and on X11 the
            // loader is glXGetProcAddressARB — which is SPECIFIED to fabricate a dispatch stub
            // for any name it does not recognise. It returned non-null garbage for the egl*
            // probes, Skia concluded EGL was present, called the stub, and the process died in
            // an uninitialised dispatch slot (the headless-Linux SIGSEGV; the runner's own GL
            // trace named these two probes as the killer). A null here is fully handled: Skia
            // just skips EGL-specific extension detection, which a GLX/WGL context hasn't got.
            if (!name.StartsWith("gl", StringComparison.Ordinal))
            {
                GlTrace("   -> null (non-GL name; loaders lie about these)");
                return IntPtr.Zero;
            }

            var found = ctx.TryGetProcAddress(name, out var addr);
            GlTrace($"   -> {(found ? $"0x{addr:x}" : "null")}");
            return found ? addr : IntPtr.Zero;
        }) ?? throw new InvalidOperationException("Failed to assemble Skia GL interface.");
        GlTrace("interface assembled; creating GRContext…");

        _grContext = GRContext.CreateGl(_glInterface)
            ?? throw new InvalidOperationException("Failed to create Skia GL context.");
        GlTrace("GRContext created.");

        _fbSize = _window.FramebufferSize;

        if (_pendingIcon is { } icon)
        {
            var raw = new Silk.NET.Core.RawImage(icon.W, icon.H, icon.Rgba);
            _window.SetWindowIcon(ref raw);
        }

        // Being restored/refocused can invalidate what's on screen — repaint on the next frame.
        _window.StateChanged += _ => _forceRender = true;
        _window.FocusChanged += f =>
        {
            _moves?.Flush();
            _forceRender = true;
            KeyDiag.Log(f ? "gl focus-gained" : "gl focus-lost");
            // Anything still down belongs to whoever has focus now: its KeyUp is delivered to them,
            // never to us, so a key remembered as held here would stay held for ever.
            if (!f) FocusLost?.Invoke();
        };

        _input = _window.CreateInput();

        // Controllers, including any plugged in later — a pad connected after launch is the normal
        // case, not an edge one.
        foreach (var pad in _input.Gamepads) WireGamepad(pad);
        foreach (var stick in _input.Joysticks) WireJoystick(stick);
        _input.ConnectionChanged += (device, connected) =>
        {
            if (connected)
            {
                if (device is IGamepad pad) WireGamepad(pad);
                else if (device is IJoystick stick) WireJoystick(stick);
                return;
            }
            if (device is IGamepad gone) GamepadDisconnected?.Invoke(new GamepadInfo(gone.Name, "glfw", true));
            else if (device is IJoystick js) GamepadDisconnected?.Invoke(new GamepadInfo(js.Name, "glfw", false));
        };

        // GLFW calls back once per move it was told about, all from inside one poll; with
        // CoalescePointerMoves on, the run is held and only its last position delivered — before any
        // other input below, and before the frame (OnRender).
        _moves = new PointerMoveCoalescer((x, y) => PointerMove?.Invoke(x, y)) { Enabled = CoalescePointerMoves };
        foreach (var mouse in _input.Mice)
        {
            // Every one of these normalises to logical client units FIRST (see ToLogicalClient):
            // the host downstream only ever divides out the application's own present scale, and
            // never learns which backend it is talking to.
            mouse.MouseDown += (m, btn) =>
            {
                _moves.Flush();
                var (x, y) = ToLogicalClient(m.Position.X, m.Position.Y);
                if (btn == MouseButton.Left) PointerDown?.Invoke(x, y, NextClickCount(x, y));
                else if (btn == MouseButton.Middle) MiddlePointerDown?.Invoke(x, y);
                else if (btn == MouseButton.Right) RightPointerDown?.Invoke(x, y);
            };
            mouse.MouseUp += (m, btn) =>
            {
                _moves.Flush();
                var (x, y) = ToLogicalClient(m.Position.X, m.Position.Y);
                if (btn == MouseButton.Left) PointerUp?.Invoke(x, y);
                else if (btn == MouseButton.Middle) MiddlePointerUp?.Invoke(x, y);
            };
            mouse.MouseMove += (m, pos) =>
            {
                var (x, y) = ToLogicalClient(pos.X, pos.Y);
                _moves.Move(x, y);
            };
            mouse.Scroll += (m, wheel) =>
            {
                _moves.Flush();
                var (x, y) = ToLogicalClient(m.Position.X, m.Position.Y);
                PointerWheel?.Invoke(x, y, wheel.Y, _input.Keyboards.Any(Ctrl) ? KeyMods.Ctrl : KeyMods.None);
            };
        }
        foreach (var kb in _input.Keyboards)
        {
            // Skip control chars (Ctrl+letter): those are shortcuts, handled in KeyDown below.
            kb.KeyChar += (k, ch) => { _moves.Flush(); if (!Ctrl(k) && !char.IsControl(ch)) TextEntered?.Invoke(ch.ToString()); };
            kb.KeyDown += (k, key, _) =>
            {
                _moves.Flush();
                KeyDiag.Log($"gl keydown key={key} ctrl={Ctrl(k)}");
                var shift = k.IsKeyPressed(Key.ShiftLeft) || k.IsKeyPressed(Key.ShiftRight);
                var mods = (shift ? KeyMods.Shift : 0) | (Ctrl(k) ? KeyMods.Ctrl : 0);
                // Any Ctrl/Cmd + letter is forwarded as a chord (see the SDL window for why): the host
                // consumes the clipboard/undo ones, the rest reach the app's own OnShortcut bindings.
                if (Ctrl(k) && key is >= Key.A and <= Key.Z)
                {
                    Shortcut?.Invoke((char)('a' + (key - Key.A)), mods);
                    return;
                }
                // Ctrl/Cmd + =/-/0 is page zoom, browser-style; keypad +/-/0 carry the same intent.
                if (Ctrl(k))
                {
                    var zoomCh = key switch
                    {
                        Key.Equal or Key.KeypadAdd => '=',
                        Key.Minus or Key.KeypadSubtract => '-',
                        Key.Number0 or Key.Keypad0 => '0',
                        _ => '\0',
                    };
                    if (zoomCh != '\0') { Shortcut?.Invoke(zoomCh, mods); return; }
                }
                var ek = ToEditKey(key, shift);
                if (ek == EditKey.None) return;
                EditKeyPressed?.Invoke(ek, mods);
                BeginRepeat(k, key, ek);
            };
            kb.KeyUp += (_, key, _) =>
            {
                _moves.Flush();
                if (_repeatKey == key) _repeat.Release();
                // Forward the release. The engine only ever saw presses, which left it guessing from
                // TIMING whether two directional keys were meant together; knowing which keys are
                // still down turns that into a fact. Shift is irrelevant to a release here — it only
                // picks Tab vs Shift+Tab, and neither is a direction.
                var ek = ToEditKey(key, shift: false);
                if (ek != EditKey.None) EditKeyReleased?.Invoke(ek);
            };
        }

        // D, and the window's real size — LAST in OnLoad on purpose. The window was created at the
        // app's size in LOGICAL units, which GLFW took as pixels, so on a scaled monitor it is
        // currently too small; correcting it here makes it the physical size that logical size
        // deserves. Setting Size fires the framebuffer-resize callback, which repaints synchronously
        // (see OnFramebufferResize) — so this must come after everything a frame might touch is
        // built, which is why it is not up beside the first FramebufferSize read.
        _deviceScale = ReadDeviceScale();
        _scale = new WindowScaleTracker(_logicalSize.X, _logicalSize.Y, _deviceScale);
        if (_deviceScale != 1f)
        {
            _resizingForDpi = true;
            try
            {
                var wanted = _scale.WantedPhysical;
                _window.Size = new Vector2D<int>(wanted.Width, wanted.Height);
                _fbSize = _window.FramebufferSize;
            }
            finally { _resizingForDpi = false; }
            // Re-read: on macOS the ratio that produces D only settles once the window has its real
            // size, and on Windows growing the window can cross a monitor boundary.
            ApplyDpiResize(_scale.ObserveScale(ReadDeviceScale()));
        }

        // A monitor change is a MOVE before it is anything else, and GLFW delivers this throughout
        // the drag — including from inside the modal loop that starves the render tick. Without it
        // the window only caught up on mouse-release, which is the "it resizes when I let go"
        // half of the report.
        _window.Move += pos =>
        {
            DpiTrace.Callback("move", $"pos={pos.X},{pos.Y} read={ReadDeviceScale():0.###} cached={_deviceScale:0.###}");
            PollDeviceScale();
        };
    }

    /// <summary>Keep exclusive fullscreen visible when another application receives focus.</summary>
    /// <remarks>
    /// GLFW defaults <c>GLFW_AUTO_ICONIFY</c> to true, which minimizes a fullscreen window on
    /// focus loss. That is appropriate for many games but wrong for a media player on a second
    /// screen: playback should remain visible while the user works in another application.
    /// Explicit user minimization is unaffected.
    /// </remarks>
    private unsafe void DisableFullscreenAutoIconify()
    {
        if (GlfwWindowHandle is not { } handle) return;
        try
        {
            GlfwApi.SetWindowAttrib(
                (GlfwWindow*)handle,
                Silk.NET.GLFW.WindowAttributeSetter.AutoIconify,
                false);
        }
        catch
        {
            // Optional on non-GLFW hosts; the SDL path sets its equivalent hint independently.
        }
    }

    private CupriFace.Style.CursorType _lastCursor = (CupriFace.Style.CursorType)(-1);

    /// <summary>Show the standard cursor matching the engine's <see cref="CupriFace.Style.CursorType"/>
    /// (from <c>CupriDocument.CursorAt</c>). Synonyms fold onto the nearest GLFW standard cursor
    /// (grab → hand; wait/progress/help have no distinct shape → the default arrow).</summary>
    public void SetCursor(CupriFace.Style.CursorType c)
    {
        if (c == _lastCursor || _input?.Mice is not { Count: > 0 } mice) return;
        _lastCursor = c;
        var shape = c switch
        {
            CupriFace.Style.CursorType.Pointer => StandardCursor.Hand,
            // Neither GLFW nor SDL has an open/closed hand, so grab used to fall in with Pointer —
            // which made a drag handle look exactly like a hyperlink. The four-way move arrow is the
            // closest thing either platform has to "this can be dragged", and it is at least DIFFERENT
            // from a link, which is the part that was actually missing.
            CupriFace.Style.CursorType.Grab or CupriFace.Style.CursorType.Grabbing
                or CupriFace.Style.CursorType.Move => StandardCursor.ResizeAll,
            CupriFace.Style.CursorType.Text => StandardCursor.IBeam,
            // Present in GLFW all along and simply never mapped here, while the SDL window has mapped
            // both since it was written — so a busy app showed an hourglass on one desktop path and an
            // arrow on the other. The two tables are now checked against each other by a test.

            CupriFace.Style.CursorType.Wait => StandardCursor.Wait,
            CupriFace.Style.CursorType.Progress => StandardCursor.WaitArrow,
            CupriFace.Style.CursorType.Crosshair => StandardCursor.Crosshair,
            CupriFace.Style.CursorType.NotAllowed => StandardCursor.NotAllowed,
            CupriFace.Style.CursorType.EwResize => StandardCursor.HResize,
            CupriFace.Style.CursorType.NsResize => StandardCursor.VResize,
            CupriFace.Style.CursorType.NwseResize => StandardCursor.NwseResize,
            CupriFace.Style.CursorType.NeswResize => StandardCursor.NeswResize,
            // Help (the arrow-and-question-mark) has no GLFW or SDL standard cursor, so it falls
            // through here on purpose rather than by omission — the one CursorType neither desktop
            // path can honour.
            _ => StandardCursor.Default,
        };
        foreach (var m in mice) { m.Cursor.Type = Silk.NET.Input.CursorType.Standard; m.Cursor.StandardCursor = shape; }
    }

    private static bool Ctrl(IKeyboard k) =>
        k.IsKeyPressed(Key.ControlLeft) || k.IsKeyPressed(Key.ControlRight) ||
        k.IsKeyPressed(Key.SuperLeft) || k.IsKeyPressed(Key.SuperRight); // Cmd on macOS

    private int NextClickCount(float x, float y)
    {
        var now = _clickClock.Elapsed.TotalMilliseconds;
        _clickCount = (now - _lastClickMs <= 400 && Math.Abs(x - _lastClickX) < 5 && Math.Abs(y - _lastClickY) < 5)
            ? _clickCount + 1 : 1;
        _lastClickMs = now; _lastClickX = x; _lastClickY = y;
        return _clickCount;
    }

    /// <summary>Frames drawn from inside a resize callback rather than the normal loop — the ones
    /// that make a drag-resize stream instead of snapping on release. Zero of these after a drag
    /// means the mechanism below is not working, whatever the window looked like.</summary>
    public int ResizeFrames { get; private set; }

    private bool _resizeFailureReported;
    private readonly RenderFrameLifetime _renderLifetime = new();

    private void ReleaseSurface()
    {
        _surface?.Dispose(); _surface = null;
        _renderTarget?.Dispose(); _renderTarget = null;
    }

    private void InvalidateSurface() => _renderLifetime.InvalidateSurface(ReleaseSurface);

    private void OnFramebufferResize(Vector2D<int> size)
    {
        _fbSize = size;

        // Hand the resize to the tracker WITH a freshly-read scale. This callback is delivered from
        // inside the OS modal loop — the same reason the repaint below exists — so it is often the
        // first thing to witness a monitor change, arriving long before the frame tick gets a turn.
        // Reading the scale here rather than trusting the cached one is what tells a user resize
        // apart from a DPI transition; the previous version divided by the cached value and
        // corrupted the logical size, intermittently, depending on which event won the race.
        if (_scale is not null && !_resizingForDpi && _trackMonitorDpi)
        {
            var read = ReadDeviceScale();
            DpiTrace.Callback("resize", $"fb={size.X}x{size.Y} read={read:0.###} cached={_deviceScale:0.###}");
            ApplyDpiResize(_scale.ObserveFramebuffer(size.X, size.Y, read));
        }
        else DpiTrace.Callback("resize", $"fb={size.X}x{size.Y} (ours={_resizingForDpi})");
        // Surface is recreated lazily on the next frame at the new size.
        InvalidateSurface();
        _forceRender = true;

        // Fullscreen and DPI changes can resize the framebuffer from inside a frame. Keep its
        // canvas alive until it returns, then draw the new size on the next loop iteration.
        if (_renderLifetime.IsRendering) return;

        // Repaint NOW. Windows and macOS run a MODAL loop while a window edge is dragged: Run()'s
        // render loop does not get another turn until the mouse is released, so a frame left to
        // "next tick" arrives when the drag ENDS. GLFW still delivers this callback throughout, so
        // this is the only chance to draw mid-drag.
        _renderingFromCallback = true;
        try
        {
            _window?.DoRender();
            ResizeFrames++;
        }
        catch (Exception ex)
        {
            // Re-entrant rendering is refused on some platforms. That is survivable — the window
            // catches up on release — but it must not be SILENT: "resize is janky" needs to be
            // answerable from a log rather than by guesswork.
            if (!_resizeFailureReported)
            {
                _resizeFailureReported = true;
                Console.Error.WriteLine(
                    $"[CupriFace] live-resize repaint unavailable ({ex.GetType().Name}: {ex.Message}); " +
                    "the window will catch up when the drag ends.");
            }
        }
        finally { _renderingFromCallback = false; }

        if (ResizeDebug)
            Console.Error.WriteLine($"[resize] frame {ResizeFrames} at {size.X}x{size.Y}");
    }

    /// <summary>CUPRIFACE_RESIZE_DEBUG=1 traces every mid-drag repaint. One drag of a window edge
    /// then answers the question no CI machine can: does this actually stream?</summary>
    internal static readonly bool ResizeDebug =
        Environment.GetEnvironmentVariable("CUPRIFACE_RESIZE_DEBUG") is "1" or "true";

    private void EnsureSurface()
    {
        if (_surface is not null || _grContext is null) return;
        if (_fbSize.X <= 0 || _fbSize.Y <= 0) return;

        const uint GL_RGBA8 = 0x8058;
        var fbInfo = new GRGlFramebufferInfo(fboId: 0, format: GL_RGBA8);
        _renderTarget = new GRBackendRenderTarget(
            _fbSize.X, _fbSize.Y, sampleCount: 0, stencilBits: 8, fbInfo);
        _surface = SKSurface.Create(
            _grContext, _renderTarget, GRSurfaceOrigin.BottomLeft, SKColorType.Rgba8888);
    }

    // ---- Held-key auto-repeat ------------------------------------------------------------------
    //
    // Silk's GLFW backend raises KeyDown for InputAction.Press only — it has no case for
    // InputAction.Repeat, so GLFW's own repeats are dropped on the floor. Holding Backspace deleted
    // exactly one character and then sat there; so did holding an arrow. TYPING repeated fine,
    // because the character callback fires on repeat, which made the field feel broken rather than
    // unimplemented: letters flowed, deletion did not.
    //
    // The SDL software window never had this — it reads SDL's events directly and SDL delivers the
    // repeats — so the two desktop windows disagreed about the same keystroke. This makes the GLFW
    // one behave like the SDL one, at the same shape of delay and rate the OS uses.
    private readonly Stopwatch _repeatWall = Stopwatch.StartNew();
    private readonly RepeatClock _repeat = new();
    private EditKey _repeatEdit;
    private Key _repeatKey;
    private IKeyboard? _repeatBoard;

    private void BeginRepeat(IKeyboard board, Key key, EditKey edit)
    {
        // Escape and Tab are one-shot: a held Tab would fly through the focus ring and a held Escape
        // would close a stack of things nobody meant to close. Everything else repeats, which is the
        // set SDL already repeats on the other desktop window.
        // The function keys are commands, not characters: a held F12 would open and close the dev
        // tools at the repeat rate.
        if (edit is EditKey.Escape or EditKey.Tab or EditKey.ShiftTab or >= EditKey.F1 and <= EditKey.F12)
        { _repeat.Release(); return; }
        _repeatBoard = board;
        _repeatKey = key;
        _repeatEdit = edit;
        _repeat.Press(_repeatWall.Elapsed.TotalMilliseconds);
    }

    private static KeyMods ModsOf(IKeyboard k) =>
        ((k.IsKeyPressed(Key.ShiftLeft) || k.IsKeyPressed(Key.ShiftRight)) ? KeyMods.Shift : 0)
        | (Ctrl(k) ? KeyMods.Ctrl : 0);

    /// <summary>One frame's worth of auto-repeat. Re-reads the modifiers each time, so letting go of
    /// Shift mid-repeat stops extending the selection, and re-checks that the key is still
    /// physically down — a KeyUp missed while the window was unfocused would otherwise repeat for
    /// ever.</summary>
    private void PumpKeyRepeat()
    {
        if (!_repeat.Armed || _repeatBoard is not { } board) return;
        if (!board.IsKeyPressed(_repeatKey)) { _repeat.Release(); return; }
        if (!_repeat.ShouldFire(_repeatWall.Elapsed.TotalMilliseconds)) return;

        EditKeyPressed?.Invoke(_repeatEdit, ModsOf(board));
        _forceRender = true;      // a repeat is a change; do not let a damage check swallow the frame
    }

    /// <summary>
    /// Why the GPU stopped working while this window was open, or null. Set once, after which the
    /// window closes itself and <see cref="Run"/> returns; DesktopHost reads it and carries on in
    /// the SDL software window with the same document. Without this a lost GPU was a window that
    /// silently stopped drawing (Skia turns every draw on an abandoned context into a no-op) or,
    /// on a surface that could not be made, one that never drew again.
    /// </summary>
    internal string? GpuFailure { get; private set; }

    // CUPRIFACE_SIMULATE_GPU_LOSS=<seconds>: abandon the Skia context that long after start, the
    // desktop counterpart of a browser's WEBGL_lose_context. A real loss cannot be produced on
    // demand, and the fallback is only worth having if it can be watched happening.
    private double? _simulateGpuLossAt =
        double.TryParse(Environment.GetEnvironmentVariable("CUPRIFACE_SIMULATE_GPU_LOSS"),
            System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var s) ? s : null;

    private void FailGpu(string reason)
    {
        if (GpuFailure is not null) return;
        GpuFailure = reason;
        Console.WriteLine($"[CupriFace] the GPU stopped working ({reason}); continuing in the SDL software window.");
        _window?.Close();
    }

    private void OnRender(double deltaSeconds)
    {
        if (!_renderLifetime.TryBegin()) return;
        try { RenderFrame(deltaSeconds); }
        finally { _renderLifetime.End(ReleaseSurface); }
    }

    private void RenderFrame(double deltaSeconds)
    {
        if (GpuFailure is not null) return;      // closing; nothing more is drawn here
        _moves?.Flush();          // the poll that ran before this frame may have held a move back
        // Before Tick, so anything the host does on the tick already sees the new scale. Polling
        // rather than hooking WM_DPICHANGED: GLFW owns this window's procedure, and subclassing it
        // to intercept one message is a far larger liability than one cheap query per frame.
        PollDeviceScale();
        PumpKeyRepeat();          // before Tick, so a repeat is part of the frame it belongs to
        Tick?.Invoke();
        if (_renderLifetime.SurfaceInvalidated) return;

        if (_simulateGpuLossAt is { } at && _upTime.Elapsed.TotalSeconds >= at && _grContext is not null)
        {
            _simulateGpuLossAt = null;
            Console.WriteLine("[CupriFace] CUPRIFACE_SIMULATE_GPU_LOSS: abandoning the Skia GL context.");
            _grContext.AbandonContext();
        }
        // Skia abandons its context when the driver reports a reset (GL robustness). A reset the
        // driver does not report is not seen here — the frame goes on drawing nothing — which is
        // why the surface and frame checks below exist as well.
        if (_grContext is { IsAbandoned: true })
        {
            FailGpu("Skia abandoned its GL context (a driver reset, or a GPU failure it could not recover from)");
            return;
        }

        EnsureSurface();
        if (_surface is null)
        {
            // A live context that will not give a surface at a real size will not give one next
            // frame either. (Zero size is a minimised window, which is not a failure.)
            if (_grContext is not null && _fbSize.X > 0 && _fbSize.Y > 0)
                FailGpu($"Skia could not make a {_fbSize.X}x{_fbSize.Y} surface on the GL window");
            return;
        }

        var render = _forceRender || (ShouldRender?.Invoke() ?? true);
        _forceRender = false;
        if (render)
        {
            _stats.BeginFrame(deltaSeconds);

            try
            {
                Render?.Invoke(new RenderContext(_surface.Canvas, _fbSize.X, _fbSize.Y, _stats, _grContext));
                if (_renderLifetime.SurfaceInvalidated)
                {
                    _stats.EndFrame();
                    return;
                }
                _grContext!.Flush(); // push the recorded draws to the GL framebuffer before swap
            }
            catch (Exception ex)
            {
                // Not every exception here is the GPU's — but this one used to escape Run and reach
                // the software fallback anyway, leaving the dead GL window open behind it. Now it
                // closes first. An engine bug will throw again on the CPU, and say so there.
                FailGpu($"a frame failed on the GPU: {ex.GetType().Name}: {ex.Message}");
                return;
            }
            if (_grContext.IsAbandoned)
            {
                FailGpu("Skia abandoned its GL context during a frame (a driver reset, or a GPU failure it could not recover from)");
                return;
            }

            // CUPRIFACE_FRAME_DUMP, on the GL window too. It existed only on the SDL software
            // window, which meant the path most people actually run could not be inspected at all
            // in a locked session or on CI - and a GPU-composited frame is exactly where a surface
            // texture can come out black while every managed assertion still passes.
            if (_frameDumpPath is { } dump && ++_presentCount % 15 == 0) DumpPresentedPixels(dump);

            _stats.EndFrame();
            _window!.SwapBuffers(); // manual swap: only drawn frames reach the screen

            // Once, after the compositor has had a few frames to actually show something: ask what
            // it did with our alpha. Silent unless it looks like #139, and it costs one screen read
            // in the life of the process. Earlier than this would measure the desktop rather than
            // the window.
            _firstPresentMs ??= _upTime.ElapsedMilliseconds;   // the transparency probe waits from here
        }
        else
        {
            // Nothing changed: the front buffer stays as-is. The vsync wait lives in SwapBuffers,
            // which we skipped — sleep briefly so an idle window doesn't spin the render loop.
            //
            // Or, when the host says nothing is pending (CupriApp.SleepWhenIdle), wait for the OS
            // to deliver an event: input ends the wait the moment it arrives, Wake() ends it from
            // another thread, and the timeout is the host's heartbeat. Not while a key is held —
            // auto-repeat is timed by this loop turning — and never from inside a GLFW callback,
            // where waiting for events is not allowed.
            var idle = _repeat.Armed || _forceRender || _renderingFromCallback ? 0 : IdleSeconds?.Invoke() ?? 0;
            if (idle > 0) GlfwApi.WaitEventsTimeout(idle);
            else System.Threading.Thread.Sleep(8);
        }

        // The transparency probe, once, a beat after the first frame reached the screen. Out here
        // rather than beside SwapBuffers because a static window — which a HUD is — presents a few
        // frames and then idles: anything counted per-present would never come due.
        if (OperatingSystem.IsWindows() && _upTime.ElapsedMilliseconds > 1200)
            TransparencyProbe.CheckOnce(Win32Hwnd ?? 0, _transparent, _firstPresentMs is not null);

        if (ShouldClose?.Invoke(_stats) == true)
            _window!.Close();
    }

    // CUPRIFACE_FRAME_DUMP=<file.png>: read the pixels back FROM THE GPU SURFACE after the flush
    // and overwrite the file. Ground truth of what this frame contains, for environments where
    // OS-level screen capture is unavailable. Debug only, hence the env gate; every Nth frame so
    // the cost stays negligible.
    private readonly string? _frameDumpPath = Environment.GetEnvironmentVariable("CUPRIFACE_FRAME_DUMP");
    private int _presentCount;

    private void DumpPresentedPixels(string path)
    {
        try
        {
            if (_surface is null) return;
            using var img = _surface.Snapshot();
            // A GPU-backed snapshot has to come down to the CPU before it can be encoded.
            using var raster = img.ToRasterImage(ensurePixelData: true);
            using var data = raster.Encode(SKEncodedImageFormat.Png, 90);
            using var f = File.Create(path);
            data.SaveTo(f);
        }
        catch { /* diagnostics must never take the window down */ }
    }

    private void DisposeGpu()
    {
        _surface?.Dispose(); _surface = null;
        _renderTarget?.Dispose(); _renderTarget = null;
        _grContext?.Dispose(); _grContext = null;
        _glInterface?.Dispose(); _glInterface = null;
    }

    public void Dispose()
    {
        DisposeGpu();
        _input?.Dispose();
        _input = null;
        _window?.Dispose();
        _window = null;
    }
}

/// <summary>Everything a frame draw callback needs for one frame.</summary>
/// <param name="Gpu">The window's Skia GPU context, or null when this frame is being rasterised on
/// the CPU (the SDL software window). A surface producer that wants to skip the GPU-to-CPU-and-back
/// round trip needs this; everything else can ignore it. See <c>IGpuSurfaceSource</c>.</param>
public readonly record struct RenderContext(SKCanvas Canvas, int Width, int Height, FrameStats Stats,
                                            GRContext? Gpu = null);
