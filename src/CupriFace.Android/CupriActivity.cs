using Android.OS;
using Android.Views;

namespace CupriFace.Android;

/// <summary>
/// The author-facing API — the closest Android allows to <c>DesktopHost.Run(new MyApp())</c>:
///
/// <code>
/// [Activity(MainLauncher = true,
///     ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize | ConfigChanges.UiMode)]
/// public class MainActivity : CupriActivity
/// {
///     protected override CupriApp CreateApp() => new MyApp();
/// }
/// </code>
///
/// Declaring <c>ConfigurationChanges</c> as above is part of the contract: rotation then resizes
/// the surface instead of destroying the Activity, the document survives, and the next frame
/// simply lays out at the new size — the same thing a desktop window resize does.
/// </summary>
public abstract class CupriActivity : global::Android.App.Activity
{
    private AndroidHost? _host;
    private CupriHostView? _view;
    private Handler? _pump;
    private global::Java.Lang.Runnable? _pumpTick;
    private IAndroidVideoBackend? _videoBackend;

    /// <summary>The app to run. Called once, in OnCreate.</summary>
    protected abstract CupriApp CreateApp();

    /// <summary>Optional host-composition hook, the parity of DesktopHost's <c>configure</c>
    /// parameter: attach platform capabilities to the document here (not in CupriApp.Configure,
    /// which is portable code).</summary>
    protected virtual void ConfigureDocument(CupriDocument document) { }

    /// <summary>
    /// Supply the video backend for <c>&lt;cupri-video&gt;</c>, or null (the default) for an app
    /// that shows none.
    ///
    /// <para>The host brings no decoder, exactly as the desktop shell brings none: reference
    /// <c>CupriFace.Media.Android</c> and return its backend. That package carries LibVLC's native
    /// libraries — tens of megabytes across the ABIs — and its LGPL obligations, so an app that
    /// never plays a video should not pay for either.</para>
    ///
    /// <code>
    /// protected override IAndroidVideoBackend? CreateVideoBackend(AndroidVideoServices services)
    ///     =&gt; new VlcVideoBackend(services);
    /// </code>
    ///
    /// <para>Called once, on the UI thread, after the underlay layer exists and before the first
    /// frame.</para>
    /// </summary>
    protected virtual IAndroidVideoBackend? CreateVideoBackend(AndroidVideoServices services) => null;

    /// <summary>
    /// Opts a video-oriented application into rotating immersive fullscreen to landscape. The
    /// default remains orientation-neutral because CupriFace also hosts forms and other apps whose
    /// fullscreen views should follow the device instead.
    /// </summary>
    protected virtual bool PreferLandscapeFullscreen => false;

    /// <summary>Opt into Android's native picture-in-picture window while video is playing.
    /// The activity must also declare <c>SupportsPictureInPicture = true</c>.</summary>
    protected virtual bool EnablePictureInPicture => false;

    /// <summary>The running host; available after OnCreate.</summary>
    protected AndroidHost Host => _host ?? throw new InvalidOperationException("not created yet");

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);

        // No system title bar: the app IS the chrome. (Without this, the default Material theme
        // put a black ActionBar with the app's label above every CupriFace app — the first thing
        // a real device showed that no emulator gate had asserted on.)
        ActionBar?.Hide();

        _host = new AndroidHost(this, CreateApp(), ConfigureDocument);

        // The recents card: the app's own title and icon instead of the Activity label and the
        // launcher icon. Re-applied on a push/pop, because the card should name the app you are
        // actually in — open the Showcase from MobileApp's About page and the task switcher says
        // so. This is the RUNTIME icon (CupriApp.Icon); the launcher icon is an APK resource that
        // the system reads long before any of this runs.
        ApplyTaskDescription();
        _host.AppChanged += ApplyTaskDescription;

        _host.FullscreenRequested += cmd => SetImmersive(cmd switch
        {
            Interaction.WindowCommand.EnterFullscreen => true,
            Interaction.WindowCommand.ExitFullscreen => false,
            _ => !_immersive,
        });
        _view = new CupriHostView(this, _host);

        // The window's own background, kept in step with the page's. Everything the document does
        // not paint shows this: the strip a soft keyboard animates over (a bright white flash on a
        // dark app, every time it opened) and the letterbox bars of a fullscreen landscape window.
        _host.PageBackgroundChanged += colour =>
        {
            var c = new global::Android.Graphics.Color(colour.Red, colour.Green, colour.Blue, colour.Alpha);
            Window?.SetBackgroundDrawable(new global::Android.Graphics.Drawables.ColorDrawable(c));
            _container?.SetBackgroundColor(c);
        };

        // Edge-to-edge, DELIBERATELY, wherever insets can be controlled (API 30+): Android 15
        // forces it anyway — the system bars become transparent overlays and a view that ignores
        // them puts its bottom nav underneath the gesture bar, which is exactly what the first
        // real-device test hit (unpressable tabs). Opting in everywhere gives one behaviour
        // instead of two. A container pads the view by the LIVE insets — system bars, display
        // cutout, and the IME: the keyboard inset is how "AdjustResize" works in this world (the
        // view shrinks, the next frame lays out, ScrollCaretIntoView keeps the caret visible).
        // The padding band shows the container's background, painted the app's own colour so the
        // strip behind the transparent status bar belongs to the app, not to a default black.
        if (OperatingSystem.IsAndroidVersionAtLeast(30) && Window is { } w)
        {
            w.SetDecorFitsSystemWindows(false);
#pragma warning disable CA1422 // bar colours: deprecated AT 35 (enforced transparent there) — set below it
            if (!OperatingSystem.IsAndroidVersionAtLeast(35))
            {
                w.SetStatusBarColor(global::Android.Graphics.Color.Transparent);
                w.SetNavigationBarColor(global::Android.Graphics.Color.Transparent);
            }
#pragma warning restore CA1422

            var bg = _host.AppBackground;
            // A light app needs DARK bar icons or the clock vanishes into the background.
            var luminance = (0.299 * bg.Red + 0.587 * bg.Green + 0.114 * bg.Blue) / 255.0;
            if (luminance > 0.5 && w.InsetsController is { } ic)
            {
                var light = (int)(WindowInsetsControllerAppearance.LightStatusBars
                                  | WindowInsetsControllerAppearance.LightNavigationBars);
                ic.SetSystemBarsAppearance(light, light);
            }

            // Let the window extend INTO a notch/punch-hole. Without this the cutout area is simply
            // unavailable, so "true fullscreen" could never reach the top of the phone.
            if (OperatingSystem.IsAndroidVersionAtLeast(28) && w.Attributes is { } attrs)
                attrs.LayoutInDisplayCutoutMode = LayoutInDisplayCutoutMode.ShortEdges;

            var container = _container = new global::Android.Widget.FrameLayout(this);
            container.SetBackgroundColor(new global::Android.Graphics.Color(bg.Red, bg.Green, bg.Blue, bg.Alpha));
            // Video underlays live in their own layer BENEATH the GL surface: the engine punches a
            // transparent hole at a <cupri-video>'s box and the platform's decoder shows through it,
            // which is the same shape the web host uses with an underlaid <video>. Added first, so
            // every later child (the GL surface) sits on top of it.
            var underlays = new global::Android.Widget.FrameLayout(this);
            container.AddView(underlays);
            container.AddView(_view);
            // Video is OPT-IN, and deliberately so: the decoder lives in another package, so an
            // app that shows no <cupri-video> carries neither LibVLC's native libraries nor its
            // licence obligations. Override CreateVideoBackend to bring one.
            if (CreateVideoBackend(_host!.VideoServices(this, underlays)) is { } videoBackend)
            {
                _videoBackend = videoBackend;
                _host!.UseVideo(videoBackend);
            }
            // The IME inset is also the only report of the keyboard GOING AWAY on the platform's
            // own initiative (Back, the keyboard's hide button): nothing else tells the app, which
            // is half of #288. The view keeps the belief; this is what refreshes it.
            _padder = new InsetsPadder { ImeVisibilityChanged = v => _view?.OnImeVisibilityChanged(v) };
            container.SetOnApplyWindowInsetsListener(_padder);
            SetContentView(container);
        }
        else
        {
            SetContentView(_view);
            // Pre-30: the legacy resize path — the window itself shrinks under the keyboard.
            Window?.SetSoftInputMode(SoftInput.AdjustResize);
        }

        // The eventless work (refresh cadence while idle, image decodes finishing) needs a slow
        // heartbeat; 250 ms is imperceptible for both and costs nothing measurable.
        _pump = new Handler(Looper.MainLooper!);
        _pumpTick = new global::Java.Lang.Runnable(() =>
        {
            _host?.Pump();
            _pump?.PostDelayed(_pumpTick!, 250);
        });
        _pump.PostDelayed(_pumpTick, 250);
    }

    /// <summary>Label + badge for the task switcher, taken from the running <see cref="CupriApp"/>.</summary>
    private void ApplyTaskDescription()
    {
        if (_host is null) return;
        var (label, iconBytes) = _host.AppIdentity;

        var icon = iconBytes is { Length: > 0 }
            ? global::Android.Graphics.BitmapFactory.DecodeByteArray(iconBytes, 0, iconBytes.Length)
            : null;

        // A TaskDescription is parcelled to the system server, so its bitmap rides a binder
        // transaction with a ~1 MB ceiling — and an app icon is authored for the launcher, where
        // 512² is normal. That decodes to 1 MB of ARGB on its own, which is the transaction limit
        // rather than a safe distance below it. Scale to the size the launcher itself asks for.
        if (icon is not null)
        {
            var target = (GetSystemService(ActivityService) as global::Android.App.ActivityManager)
                ?.LauncherLargeIconSize ?? 192;
            if (target > 0 && (icon.Width > target || icon.Height > target))
            {
                var scaled = global::Android.Graphics.Bitmap.CreateScaledBitmap(icon, target, target, filter: true);
                if (scaled is not null && !ReferenceEquals(scaled, icon)) { icon.Recycle(); icon = scaled; }
            }
        }

        // Opaque, always — the platform rejects a primary colour with alpha, so drop the app's
        // (a transparent app reports black here anyway) rather than pass it through.
        var bg = _host.AppBackground;
        var primary = new global::Android.Graphics.Color(bg.Red, bg.Green, bg.Blue);

#pragma warning disable CA1422, CS0618 // The (label, Bitmap, colour) constructor is deprecated at API 33 in
                                       // favour of TaskDescription.Builder — which can only take an icon as a
                                       // RESOURCE id. A bitmap decoded at runtime has no resource id, so this
                                       // remains the only route for one, deprecated or not.
        SetTaskDescription(new global::Android.App.ActivityManager.TaskDescription(label, icon, primary));
#pragma warning restore CA1422, CS0618
    }

    protected override void OnStart()
    {
        base.OnStart();
        // OnStop is the "no longer visible" boundary, so OnStart is its matching return path.
        // A PiP activity becomes visible here after device unlock without necessarily reaching
        // OnResume; waiting for Resume leaves its decoder stopped and the PiP surface black.
        _videoBackend?.SetActivityVisible(true);
        // The heartbeat stopped with the activity (OnStop). Removed before it is posted so the
        // first start, which follows OnCreate's own post, does not leave two running.
        if (_pump is not null && _pumpTick is not null)
        {
            _pump.RemoveCallbacks(_pumpTick);
            _pump.PostDelayed(_pumpTick, 250);
        }
    }

    protected override void OnResume()
    {
        base.OnResume();
        _view?.OnResume();
        // A WhenDirty view paints nothing until asked: after a pause/resume round-trip the
        // surface is fresh and blank, and only an explicit render request fills it again.
        _host?.MarkDirty();
    }

    protected override void OnPause() { _view?.OnPause(); base.OnPause(); }

    protected override void OnStop()
    {
        _videoBackend?.SetActivityVisible(false);
        // Nothing is visible, so nothing needs the heartbeat: it used to keep waking the UI thread
        // and the GL thread four times a second for as long as the process lived in the
        // background. OnStop rather than OnPause, because a picture-in-picture window is a paused
        // activity that is very much still on screen.
        if (_pumpTick is not null) _pump?.RemoveCallbacks(_pumpTick);
        base.OnStop();
    }

    /// <summary>Give GPU memory back when Android asks: everything Skia can rebuild once the UI is
    /// no longer showing, and what is not in use when memory is short while it is.</summary>
    public override void OnTrimMemory(global::Android.Content.TrimMemory level)
    {
        base.OnTrimMemory(level);
        _host?.TrimGpuMemory(everything: level >= global::Android.Content.TrimMemory.UiHidden);
    }

    /// <summary>When the user leaves a video-oriented app, hand the live decoder to Android's
    /// draggable system PiP window. MediaSession supplies the platform play/pause/seek controls.</summary>
    protected override void OnUserLeaveHint()
    {
        if (EnablePictureInPicture && OperatingSystem.IsAndroidVersionAtLeast(26)
            && !IsInPictureInPictureMode && _videoBackend?.PictureInPictureReady == true)
        {
            var (width, height) = _videoBackend.PictureInPictureSize is { W: > 0, H: > 0 } size
                ? size
                : (16, 9);
            // Android accepts ratios from 1:2.39 through 2.39:1. Clamp unusual or corrupt stream
            // metadata rather than losing PiP entirely.
            var ratio = Math.Clamp(width / (double)height, 1d / 2.39d, 2.39d);
            const int denominator = 10_000;
            var builder = new global::Android.App.PictureInPictureParams.Builder();
            _ = builder.SetAspectRatio(new global::Android.Util.Rational(
                Math.Max(1, (int)Math.Round(ratio * denominator)), denominator));
            if (OperatingSystem.IsAndroidVersionAtLeast(31))
                _ = builder.SetSeamlessResizeEnabled(true);
            try
            {
                if (builder.Build() is { } parameters) EnterPictureInPictureMode(parameters);
            }
            catch (Exception exception)
            {
                global::Android.Util.Log.Warn(AndroidHost.Tag,
                    $"picture-in-picture unavailable: {exception.GetType().Name}");
            }
        }
        base.OnUserLeaveHint();
    }

    public override void OnPictureInPictureModeChanged(
        bool isInPictureInPictureMode,
        global::Android.Content.Res.Configuration? newConfig)
    {
#pragma warning disable CA1416 // Android invokes this callback only on API 26+, where PiP exists.
        base.OnPictureInPictureModeChanged(isInPictureInPictureMode, newConfig);
#pragma warning restore CA1416
        _videoBackend?.SetPictureInPictureMode(isInPictureInPictureMode);
        if (_view is not null)
        {
            // In PiP the native video underlay owns the whole activity. Hiding only the GL surface
            // reveals it without destroying the Activity, decoder, or system MediaSession.
            _view.Visibility = isInPictureInPictureMode ? ViewStates.Invisible : ViewStates.Visible;
            if (!isInPictureInPictureMode)
            {
                _host?.MarkDirty();
                _view.RequestApplyInsets();
            }
        }
    }

    /// <summary>Applies the live window insets (system bars, display cutout, the soft keyboard)
    /// as padding, so the app's content sits in the truly-usable rectangle while the container's
    /// background fills the strips behind the transparent bars.</summary>
    private InsetsPadder? _padder;
    private global::Android.Widget.FrameLayout? _container;

    private sealed class InsetsPadder : global::Java.Lang.Object, View.IOnApplyWindowInsetsListener
    {
        /// <summary>True fullscreen means the CUTOUT too. Hiding the system bars zeroes their
        /// insets, but a notch's inset survives — which left a blank band across the top of the
        /// phone exactly as tall as the status bar used to be, while the bottom went properly
        /// edge-to-edge. Immersive keeps only the keyboard inset, because a keyboard covering the
        /// field you are typing into is not fullscreen, it is a bug.</summary>
        public bool Immersive;

        /// <summary>Told whether the soft keyboard is up, every time the insets are applied. The
        /// inset's SIZE is already consumed as padding; its VISIBILITY is a separate fact, and the
        /// only one that reports a dismissal the app did not ask for.</summary>
        public Action<bool>? ImeVisibilityChanged;

        public WindowInsets OnApplyWindowInsets(View v, WindowInsets insets)
        {
            if (OperatingSystem.IsAndroidVersionAtLeast(30))
            {
                var kinds = Immersive
                    ? WindowInsets.Type.Ime()
                    : WindowInsets.Type.SystemBars() | WindowInsets.Type.Ime() | WindowInsets.Type.DisplayCutout();
                var i = insets.GetInsets(kinds);
                v.SetPadding(i.Left, i.Top, i.Right, i.Bottom);
                ImeVisibilityChanged?.Invoke(insets.IsVisible(WindowInsets.Type.Ime()));
            }
            return insets;
        }
    }

    protected override void OnDestroy()
    {
        _pump?.RemoveCallbacksAndMessages(null);
        _host?.Dispose();
        base.OnDestroy();
    }

    /// <summary>Back is Android's Escape: an open overlay/menu consumes it and stays put;
    /// otherwise the platform's back behaviour proceeds (finish, or pop — Phase 6 adds the
    /// app stack here). The decision lives on the document thread, so the answer comes back
    /// asynchronously via a reentrancy flag.</summary>
    private bool _backFallthrough;

#pragma warning disable CS0672, CA1422 // OnBackPressed: deprecated for predictive back, which this
                                       // app does not opt into; it remains the delivered path.
    public override void OnBackPressed()
    {
        if (_backFallthrough || _host is null)
        {
            _backFallthrough = false;
            base.OnBackPressed();
            return;
        }
        _host.EscapeThen(() =>
        {
            if (_host.TryPop()) return;                  // a pushed app: Back returns to the previous one
            _backFallthrough = true;
            OnBackPressed();
        });
    }
#pragma warning restore CS0672, CA1422

    // ---- immersive fullscreen (the document's ⛶ request) -------------------------------------

    private bool _immersive;
    private global::Android.Content.PM.ScreenOrientation? _orientationBeforeFullscreen;

    private void SetImmersive(bool on)
    {
        if (on && !_immersive && PreferLandscapeFullscreen)
        {
            _orientationBeforeFullscreen = RequestedOrientation;
            RequestedOrientation = global::Android.Content.PM.ScreenOrientation.SensorLandscape;
        }
        else if (!on && _immersive && _orientationBeforeFullscreen is { } previous)
        {
            RequestedOrientation = previous;
            _orientationBeforeFullscreen = null;
        }
        _immersive = on;
        if (_padder is not null)
        {
            _padder.Immersive = on;
            _view?.RequestApplyInsets();     // re-pad now; insets do not change on their own here
        }
        if (Window is not { } w) return;
        if (OperatingSystem.IsAndroidVersionAtLeast(30))
        {
            if (on)
            {
                w.InsetsController?.Hide(WindowInsets.Type.SystemBars());
                if (w.InsetsController is { } c)
                    c.SystemBarsBehavior = (int)WindowInsetsControllerBehavior.ShowTransientBarsBySwipe;
            }
            else w.InsetsController?.Show(WindowInsets.Type.SystemBars());
        }
        else if (_view is not null)
        {
#pragma warning disable CA1422 // the pre-API-30 path, by definition running on old APIs
            _view.SystemUiFlags = on
                ? SystemUiFlags.ImmersiveSticky | SystemUiFlags.Fullscreen | SystemUiFlags.HideNavigation
                : SystemUiFlags.Visible;
#pragma warning restore CA1422
        }
    }
}
