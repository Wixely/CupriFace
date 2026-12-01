using Android.Content;
using Android.Widget;
using CupriFace.Android;
using CupriFace.Media;
using LibVLCSharp.Shared;
using AndroidVlcVideoView = LibVLCSharp.Platforms.Android.VideoView;
using VlcMedia = LibVLCSharp.Shared.Media;
using VideoSource = CupriFace.Media.VideoSource;

namespace CupriFace.Media.Android;

/// <summary>
/// Opens <c>&lt;cupri-video&gt;</c> sources with the platform's decoder, and keeps each player's
/// underlay view sitting exactly under the element's box.
///
/// Registered at the HOST composition root (never in a portable app class), same as the desktop
/// and web backends: <c>CupriActivity</c> attaches it, so an app's markup is identical on every
/// platform and only the decoder differs.
/// </summary>
public sealed class VlcVideoBackend : IAndroidVideoBackend
{
    private readonly Context _context;
    private readonly FrameLayout _underlays;      // sits BEHIND the GL surface
    private readonly Action _invalidate;
    private readonly Action<Action> _runOnUi;
    private readonly List<AndroidPlayer> _players = new();
    private readonly List<Task> _retirements = new();
    private readonly AndroidMediaSession _mediaSession;
    private readonly LibVLC _libVlc;
    private readonly Func<LibVLC, VideoSource, VlcMedia?>? _mediaFactory;
    private bool _pictureInPicture;
    private volatile bool _disposed;

    /// <summary>Construct from the services the host hands to
    /// <c>CupriActivity.CreateVideoBackend</c>. Initialising LibVLC here, rather than at type load,
    /// keeps an app that never overrides that hook from loading the native libraries at all.</summary>
    public VlcVideoBackend(AndroidVideoServices services, Func<LibVLC, VideoSource, VlcMedia?>? mediaFactory = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        _context = services.Context;
        _underlays = services.Underlays;
        _invalidate = services.Invalidate;
        _runOnUi = services.RunOnUi;
        _mediaSession = new AndroidMediaSession(services.Context, services.RunOnUi);
        _mediaFactory = mediaFactory;
        Core.Initialize();
        _libVlc = new LibVLC("--no-video-title-show", "--no-snapshot-preview");
    }

    internal VlcMedia? CreateMedia(VideoSource source) => _mediaFactory?.Invoke(_libVlc, source);

    internal void Invalidate() => _invalidate();
    internal void PlayerStateChanged(AndroidPlayer player)
    {
        if (!_disposed) _mediaSession.Update(player);
    }

    public void SetActivityVisible(bool visible)
    {
        AndroidPlayer[] players;
        lock (_players) players = _players.ToArray();
        foreach (var player in players) player.SetActivityVisible(visible);
    }

    /// <summary>True while any player can show pixels — the paint path only needs to hand back
    /// transparent holes once something is actually underneath them.</summary>
    public bool AnyReady
    {
        get { lock (_players) { foreach (var p in _players) if (p.Ready) return true; } return false; }
    }

    public bool PictureInPictureReady => PictureInPicturePlayer()?.Playing == true;

    public (int W, int H)? PictureInPictureSize => PictureInPicturePlayer()?.NaturalSize;

    public void SetPictureInPictureMode(bool active)
    {
        _pictureInPicture = active;
        var selected = PictureInPicturePlayer();
        _runOnUi(() =>
        {
            AndroidPlayer[] players;
            lock (_players) players = _players.ToArray();
            foreach (var player in players)
            {
                if (player.View is not { } view) continue;
                if (active && ReferenceEquals(player, selected)) Fill(view);
                else if (active) Park(view);
            }
            _invalidate();
        });
    }

    public IVideoPlayer Open(VideoSource source)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var player = new AndroidPlayer(this, _libVlc, source);
        lock (_players) _players.Add(player);

        _runOnUi(() =>
        {
            // LibVLC's VideoView owns the Android AWindow/surfaces. It is added at index 0 so it
            // remains beneath the translucent GL surface where CupriFace punches the video hole.
            var view = new AndroidVlcVideoView(_context);
            // Give LibVLC a real-sized surface before attaching the player. Its Android VideoView
            // creates its child SurfaceViews during attachment; starting them at 1x1 leaves the
            // decoder's output surface permanently at 1x1 even after this parent is rearranged.
            // The size is the display's, in pixels — see Park for why it must not be MatchParent.
            var (w, h) = ParkedSize();
            var lp = new FrameLayout.LayoutParams(w, h)
            {
                LeftMargin = ParkedOffset,
                TopMargin = ParkedOffset,
            };
            view.LayoutParameters = lp;
            _underlays.AddView(view, 0);
            player.AttachView(view);
        });
        return player;
    }

    /// <summary>Stop tracking a player that is being disposed, and hand back its view — still
    /// attached, because the player has not stopped yet (see <see cref="ReleaseViewAsync"/>).</summary>
    internal AndroidVlcVideoView? Close(AndroidPlayer player)
    {
        lock (_players) _players.Remove(player);
        _mediaSession.Remove(player);
        var view = player.View;
        player.View = null;   // nothing positions it from here on; it stays parked where it is
        return view;
    }

    /// <summary>Record a player's retirement, so the shared LibVLC is freed only after it.</summary>
    internal void Retiring(Task retirement)
    {
        lock (_players) _retirements.Add(retirement);
    }

    /// <summary>Detach a STOPPED player's view and remove it, on the UI thread. True once that has
    /// happened; false when the UI thread did not get to it in time — the caller must then not free
    /// the player, because the detach calls into it.</summary>
    internal async Task<bool> ReleaseViewAsync(AndroidVlcVideoView? view)
    {
        if (view is null) return true;
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // The main looper itself, not _runOnUi: that runs the action in place when the host's view
        // has no handler — which is the case once the activity is gone, the very time this runs —
        // and this is called from a worker.
        new global::Android.OS.Handler(global::Android.OS.Looper.MainLooper!).Post(() =>
        {
            try
            {
                view.MediaPlayer = null;
                _underlays.RemoveView(view);
                view.Dispose();
            }
            catch (Exception exception)
            {
                global::Android.Util.Log.Warn(AndroidHost.Tag, $"video view release: {exception.GetType().Name}");
            }
            finally { done.TrySetResult(); }
        });
        var finished = await Task.WhenAny(done.Task, Task.Delay(TimeSpan.FromSeconds(5))).ConfigureAwait(false);
        return finished == done.Task;
    }

    /// <summary>MediaPlayer wants a path or descriptor, and the engine resolves every media source
    /// through ONE pipeline (embedded asset, file, data:, policied https). A resolved source is
    /// therefore spooled once into the cache directory — so an app's embedded clip plays here
    /// exactly as it does on desktop, from the same bytes.</summary>
    internal string? MaterialiseToCache(VideoSource source)
    {
        try
        {
            // A remote URL is handed to MediaPlayer directly: it streams with range requests,
            // which beats downloading the whole clip before the first frame.
            if (source.IsRemote) return source.Src;

            var bytes = source.LoadBytes();
            if (bytes is null) return null;

            var dir = _context.CacheDir?.AbsolutePath ?? Path.GetTempPath();
            var path = Path.Combine(dir, "cupri-video-" + Math.Abs(source.Src.GetHashCode()).ToString("x") + ".bin");
            if (!File.Exists(path) || new FileInfo(path).Length != bytes.LongLength)
                File.WriteAllBytes(path, bytes);
            return path;
        }
        catch (Exception ex)
        {
            global::Android.Util.Log.Warn(AndroidHost.Tag, $"video source: {ex.Message}");
            return null;
        }
    }

    /// <summary>Called after each painted frame: move every underlay to its element's on-screen
    /// box, in PHYSICAL pixels. The engine has already punched a transparent hole there, so the
    /// two must agree to the pixel or the video shows a seam.</summary>
    public void SyncRects(CupriDocument doc, float inputScale)
    {
        List<AndroidPlayer> snapshot;
        lock (_players)
        {
            if (_players.Count == 0) return;
            snapshot = new List<AndroidPlayer>(_players);
        }

        foreach (var player in snapshot)
        {
            var node = FindSurface(doc.Root, player);
            var view = player.View;
            if (view is null) continue;
            _runOnUi(() => view.KeepScreenOn = player.WantsPlayback);

            if (_pictureInPicture)
            {
                var selected = PictureInPicturePlayer();
                _runOnUi(() =>
                {
                    if (ReferenceEquals(player, selected)) Fill(view); else Park(view);
                });
                continue;
            }

            if (node is null || !node.LaidOut)
            {
                // Parked off-screen rather than hidden: hiding a SurfaceView destroys its
                // surface, which would tear down the decoder attached to it.
                _runOnUi(() => Park(view));
                continue;
            }

            var (x, y, w, h) = Interaction.HitTesting.ScreenBox(node);
            int px = (int)(x * inputScale), py = (int)(y * inputScale);
            int pw = (int)(w * inputScale), ph = (int)(h * inputScale);
            if (pw <= 0 || ph <= 0)
            {
                _runOnUi(() => Park(view));
                continue;
            }

            _runOnUi(() =>
            {
                if (view.LayoutParameters is FrameLayout.LayoutParams lp)
                {
                    if (lp.Width == pw && lp.Height == ph && lp.LeftMargin == px && lp.TopMargin == py) return;
                    lp.Width = pw; lp.Height = ph;
                    lp.LeftMargin = px; lp.TopMargin = py;
                    view.LayoutParameters = lp;
                }
            });
        }
    }

    // Off-screen but not hidden or collapsed. LibVLC's child SurfaceViews keep their initial
    // buffer size, so collapsing this parent to 1x1 can strand the decoder on a 1x1 surface.
    //
    // The size is explicit pixels, never MatchParent. A MatchParent child of a FrameLayout is the
    // parent's size MINUS its margins — so a margin of -100000 did not move the view away, it made
    // it 100000 pixels larger: 101080x102201 on a 1080-wide phone. Its surface then asked the
    // compositor for a texture that size ("Attempted to create an ExternalTexture with size
    // (101080, 102201)") and the app stopped responding, on every launch of a page with a video on
    // an API 36 emulator (#332), and at random on the CI gate's.
    private const int ParkedOffset = -100000;

    private void Park(AndroidVlcVideoView view)
    {
        if (view.LayoutParameters is not FrameLayout.LayoutParams lp) return;
        if (lp.Width <= 1 || lp.Height <= 1) (lp.Width, lp.Height) = ParkedSize();
        lp.LeftMargin = ParkedOffset;
        lp.TopMargin = ParkedOffset;
        view.LayoutParameters = lp;
    }

    /// <summary>A real size for a parked underlay: the display's, in pixels.</summary>
    private (int W, int H) ParkedSize()
    {
        var metrics = _context.Resources?.DisplayMetrics;
        return (Math.Max(1, metrics?.WidthPixels ?? 1080), Math.Max(1, metrics?.HeightPixels ?? 1920));
    }

    private static void Fill(AndroidVlcVideoView view)
    {
        if (view.LayoutParameters is not FrameLayout.LayoutParams lp) return;
        lp.Width = FrameLayout.LayoutParams.MatchParent;
        lp.Height = FrameLayout.LayoutParams.MatchParent;
        lp.LeftMargin = 0;
        lp.TopMargin = 0;
        view.LayoutParameters = lp;
    }

    private AndroidPlayer? PictureInPicturePlayer()
    {
        lock (_players)
        {
            for (var index = _players.Count - 1; index >= 0; index--)
                if (_players[index].Ready && _players[index].Playing) return _players[index];
            for (var index = _players.Count - 1; index >= 0; index--)
                if (_players[index].Ready) return _players[index];
            return null;
        }
    }

    // The element that owns this player, found by the surface key the document assigned it.
    private static Dom.RenderNode? FindSurface(Dom.RenderNode n, AndroidPlayer player)
    {
        if (n.Element?.GetAttribute("data-cupri-surface") is { Length: > 0 } key
            && key.EndsWith(player.Source.Src, StringComparison.Ordinal)) return n;
        foreach (var c in n.Children) if (FindSurface(c, player) is { } f) return f;
        return null;
    }

    public void Dispose()
    {
        AndroidPlayer[] players;
        lock (_players)
        {
            if (_disposed) return;
            _disposed = true;
            players = _players.ToArray();
        }
        foreach (var player in players) player.Dispose();
        _mediaSession.Dispose();
        Task[] retirements;
        lock (_players) retirements = _retirements.ToArray();
        _ = Task.Run(async () =>
        {
            await Task.WhenAll(retirements).ConfigureAwait(false);
            _libVlc.Dispose();
        });
    }
}
