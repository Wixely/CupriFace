using CupriFace.Android;
using CupriFace.Media;
using CupriFace.Paint;
using LibVLCSharp.Shared;
using SkiaSharp;
using AndroidVlcVideoView = LibVLCSharp.Platforms.Android.VideoView;
using CupriVideoTrack = CupriFace.Media.VideoTrack;
using VlcMedia = LibVLCSharp.Shared.Media;
using VlcMediaPlayer = LibVLCSharp.Shared.MediaPlayer;
using VideoSource = CupriFace.Media.VideoSource;

namespace CupriFace.Media.Android;

/// <summary>
/// <c>&lt;cupri-video&gt;</c> on Android, rendered by LibVLC into its native video view.
/// The view remains an underlay and the engine punches the same transparent hole it does for every
/// host-composited surface. LibVLC is used instead of framework MediaPlayer because real-world MKV
/// sources commonly require embedded audio/subtitle enumeration, chapters, and reliable HTTP range
/// seeking that the framework extractor does not provide.
/// </summary>
internal sealed class AndroidPlayer : IVideoPlayer, IVideoTrackSelector, IVideoChapterProvider, IVideoBufferingState, ISurfaceSource
{
    private readonly object _gate = new();
    private readonly VlcVideoBackend _backend;
    private readonly LibVLC _libVlc;
    private readonly VlcMediaPlayer _player;
    private VlcMedia? _media;
    private bool _mediaOpened;
    private bool _playWhenReady;
    private bool _activityVisible = true;
    private bool _requestedVisible = true;
    private Task _lifecycle = Task.CompletedTask;
    private double _suspendedPosition;
    private double _suspendedDuration;
    private bool _restoreAfterSuspend;
    internal bool WantsPlayback => _playWhenReady && _activityVisible && !Disposed;

    internal void SetActivityVisible(bool visible)
    {
        lock (_gate)
        {
            if (Disposed || _requestedVisible == visible) return;
            _requestedVisible = visible;
            if (!visible) _activityVisible = false;
            // Serialize stop/restart off the UI thread, including rapid lock/unlock cycles.
            var previous = _lifecycle;
            _lifecycle = Task.Run(async () =>
            {
                try { await previous.ConfigureAwait(false); }
                catch (Exception) { /* A failed transition must not prevent a later recovery. */ }
                if (!TryEnterNative()) return;
                try
                {
                    if (!visible)
                    {
                        _suspendedPosition = Position;
                        _suspendedDuration = Duration;
                        _restoreAfterSuspend = true;
                        _player.Stop();
                        _mediaOpened = false;
                        _ready = false;
                        _playing = false;
                    }
                    else
                    {
                        lock (_gate)
                        {
                            _activityVisible = _requestedVisible;
                        }
                        TryStart();
                    }
                }
                catch (Exception exception)
                {
                    global::Android.Util.Log.Warn(AndroidHost.Tag,
                        $"video lifecycle: {exception.GetType().Name}");
                }
                finally { ExitNative(); }
                _backend.Invalidate();
            });
        }
    }
    private bool _ready;
    private bool _playing;
    private double _positionSeconds;
    private double _durationSeconds;
    private int _startQueued;
    private int _startVersion;
    private bool _loop;
    private double _volume = 1;
    private double _pendingSeek = -1;
    // A seek is only BELIEVED for this long. _pendingSeek makes Position report the target rather
    // than the decoder's own time, which is what stops a drag snapping backwards — but it is
    // cleared by a TimeChanged near the target, and a seek past the seekable range (or a source
    // that stops reporting time) never produces one. Without a deadline the scrubber then reads
    // the target for ever while playback carries on somewhere else.
    private const long SeekBeliefMs = 15_000;
    private long _seekDeadlineMs;
    private int _metadataRefreshQueued;
    private int _seekVersion;
    // Workers currently inside a LibVLC call. Dispose closes this and waits for it to drain,
    // because the native player is freed there and a worker that merely checked "disposed" a
    // moment earlier would otherwise be calling into freed memory — a process crash, not an
    // exception. It shares _gate, so a `lock (_gate) { if (Disposed) … }` check stays atomic with
    // the close. See NativeCallGate.
    private readonly NativeCallGate _native;
    private Task _retirement = Task.CompletedTask;
    internal Task Retirement => _retirement;
    private bool Disposed => _native.IsClosed;
    private bool _buffering;
    private CupriVideoTrack[] _audioTracks = [];
    private CupriVideoTrack[] _subtitleTracks = [];
    private VideoChapter[] _chapters = [];

    internal AndroidVlcVideoView? View;
    internal (int W, int H)? Natural;
    internal bool Ready => _ready;
    internal VideoSource Source { get; }

    internal AndroidPlayer(VlcVideoBackend backend, LibVLC libVlc, VideoSource source)
    {
        _backend = backend;
        _libVlc = libVlc;
        _native = new NativeCallGate(_gate);
        Source = source;
        _player = new VlcMediaPlayer(libVlc)
        {
            EnableHardwareDecoding = true,
            EnableKeyInput = false,
            EnableMouseInput = false,
        };
        _player.Playing += OnPlaying;
        _player.TimeChanged += OnTimeChanged;
        _player.Buffering += OnBuffering;
        _player.ESAdded += OnElementaryStreamChanged;
        _player.ESDeleted += OnElementaryStreamChanged;
        _player.ESSelected += OnElementaryStreamChanged;
        _player.TitleChanged += OnTitleChanged;
        _player.ChapterChanged += OnChapterChanged;
        _player.EndReached += OnEnded;
        _player.EncounteredError += OnError;
        _ = PrepareAsync();
    }

    public ISurfaceSource Surface => this;
    public SKImage? CurrentFrame => null;
    public (int W, int H)? NaturalSize => Natural;
    public bool Ticking => false;
    public bool HostComposited => _ready;
    public bool Playing { get { lock (_gate) return !Disposed && _playing; } }
    public bool Buffering => _buffering;

    public void Play()
    {
        lock (_gate) _playWhenReady = true;
        TryStart();
        _backend.PlayerStateChanged(this);
    }

    public void Pause()
    {
        lock (_gate)
        {
            _playWhenReady = false;
            _playing = false;
        }
        _ = Task.Run(() =>
        {
            if (!TryEnterNative()) return;
            try { _player.Pause(); }
            catch (Exception exception)
            {
                global::Android.Util.Log.Warn(AndroidHost.Tag,
                    $"video pause: {exception.GetType().Name}");
            }
            finally { ExitNative(); }
            _backend.PlayerStateChanged(this);
        });
        _backend.PlayerStateChanged(this);
    }

    public bool Muted
    {
        get => !Disposed && _player.Mute;
        set { if (!Disposed) _player.Mute = value; }
    }

    public double Volume
    {
        get => _volume;
        set
        {
            _volume = Math.Clamp(value, 0, 1);
            if (!Disposed) _player.Volume = (int)Math.Round(_volume * 100);
        }
    }

    public bool Loop
    {
        get => _loop;
        set => _loop = value;
    }

    public double Duration
    {
        get
        {
            lock (_gate)
                return Disposed ? 0 : _restoreAfterSuspend ? _suspendedDuration : _durationSeconds;
        }
    }

    /// <summary>Whether a requested seek is still worth believing. Expires it in passing, so every
    /// reader — the position, the buffering indicator, the retry on Playing — agrees about it and
    /// none of them can be left waiting on a seek that will never report completion. Call under
    /// <c>_gate</c>.</summary>
    private bool PendingSeekLive()
    {
        if (_pendingSeek < 0) return false;
        if (Environment.TickCount64 <= _seekDeadlineMs) return true;
        _pendingSeek = -1;
        return false;
    }

    // Under _gate: arm a seek and start its clock.
    private void SetPendingSeek(double seconds)
    {
        _pendingSeek = Math.Max(0, seconds);
        _seekDeadlineMs = Environment.TickCount64 + SeekBeliefMs;
    }

    public double Position
    {
        get
        {
            lock (_gate)
            {
                if (_restoreAfterSuspend) return _suspendedPosition;
                if (PendingSeekLive()) return _pendingSeek;
                return Disposed ? 0 : _positionSeconds;
            }
        }
        set
        {
            lock (_gate) SetPendingSeek(value);
            SetBuffering(true);
            if (_mediaOpened) QueuePendingSeek();
        }
    }

    /// <summary>Enter a LibVLC call from a worker. False when the player is being torn down, which
    /// is the caller's cue to do nothing at all.</summary>
    private bool TryEnterNative() => _native.TryEnter();

    private void ExitNative() => _native.Exit();

    public event Action? Ended;
    public event Action? TracksChanged;
    public event Action? ChaptersChanged;
    public event Action? BufferingChanged;

    public IReadOnlyList<CupriVideoTrack> AudioTracks { get { lock (_gate) return _audioTracks; } }
    public IReadOnlyList<CupriVideoTrack> SubtitleTracks { get { lock (_gate) return _subtitleTracks; } }
    public int SelectedAudioTrack => Disposed ? -1 : _player.AudioTrack;
    public int SelectedSubtitleTrack => Disposed ? -1 : _player.Spu;
    public IReadOnlyList<VideoChapter> Chapters { get { lock (_gate) return _chapters; } }
    public int SelectedChapter => Disposed ? -1 : _player.Chapter;

    public bool SelectAudioTrack(int trackId)
    {
        lock (_gate)
        {
            if (Disposed || !_audioTracks.Any(track => track.Id == trackId)) return false;
            var selected = _player.SetAudioTrack(trackId);
            if (selected) TracksChanged?.Invoke();
            return selected;
        }
    }

    public bool SelectSubtitleTrack(int trackId)
    {
        lock (_gate)
        {
            if (Disposed || !_subtitleTracks.Any(track => track.Id == trackId)) return false;
            var selected = _player.SetSpu(trackId);
            if (selected) TracksChanged?.Invoke();
            return selected;
        }
    }

    public bool SelectChapter(int chapterIndex)
    {
        VideoChapter? chapter;
        lock (_gate)
        {
            if (Disposed || (chapter = _chapters.FirstOrDefault(candidate => candidate.Index == chapterIndex)) is null)
                return false;
            SetPendingSeek(chapter.StartSeconds);
        }

        SetBuffering(true);
        _ = Task.Run(() =>
        {
            // Changing chapters may trigger the same remote range request as a timeline seek.
            // Keep it away from Android's GL/document thread so the loading state can render —
            // and inside the gate, because a blocked request outliving Dispose is a freed player.
            if (!TryEnterNative()) return;
            try { _player.Chapter = chapter.Index; }
            finally { ExitNative(); }
            _backend.PlayerStateChanged(this);
        });
        return true;
    }

    public string DiagnosticsSummary =>
        $"android LibVLC · {(_ready ? "ready" : "loading")} · {(Playing ? "playing" : "paused")} · " +
        $"{Natural?.W ?? 0}x{Natural?.H ?? 0} · {Position:0.0}/{Duration:0.0}s";

    internal void AttachView(AndroidVlcVideoView view)
    {
        if (Disposed) return;
        View = view;
        view.MediaPlayer = _player;
        TryStart();
    }

    private async Task PrepareAsync()
    {
        try
        {
            if (_backend.CreateMedia(Source) is { } suppliedMedia)
            {
                Publish(() => suppliedMedia);
            }
            else if (Source.IsRemote)
            {
                if (!Uri.TryCreate(Source.Src, UriKind.Absolute, out var uri)
                    || uri.Scheme != Uri.UriSchemeHttps || string.IsNullOrWhiteSpace(uri.Host)
                    || !string.IsNullOrEmpty(uri.UserInfo))
                    throw new InvalidOperationException("Remote video sources must use an absolute HTTPS URI without user information.");
                Publish(() => new VlcMedia(_libVlc, uri, ":network-caching=5000", ":http-reconnect", ":input-fast-seek"));
            }
            else
            {
                var path = await Task.Run(() => _backend.MaterialiseToCache(Source)).ConfigureAwait(false);
                if (path is null) return;
                Publish(() => new VlcMedia(_libVlc, path, FromType.FromPath));
            }
            TryStart();
        }
        catch (Exception exception)
        {
            global::Android.Util.Log.Warn(AndroidHost.Tag, $"video preparation: {exception.GetType().Name}");
        }
    }

    /// <summary>Build the native Media and keep it, or free it if the player is going — all inside
    /// one native entry (#317).
    ///
    /// <para>Spooling a local file runs on the thread pool and can outlast the element, and the
    /// activity being destroyed during startup disposes the whole backend, which frees the shared
    /// LibVLC instance. Building the Media BEFORE checking was a call into that freed instance:
    /// <c>libvlc_retain: assertion "p_instance != NULL" failed</c>, SIGABRT, process gone. Inside
    /// the entry, Dispose either waits for the build or the build never starts.</para>
    ///
    /// <para>The check under the gate covers the other half: a Media published after Dispose ran
    /// its <c>_media?.Dispose()</c> would never be freed at all.</para></summary>
    private void Publish(Func<VlcMedia> build) => _native.Run(() =>
    {
        var media = build();
        lock (_gate)
        {
            if (Disposed) { media.Dispose(); return; }
            _media = media;
        }
    });

    private void TryStart()
    {
        Interlocked.Increment(ref _startVersion);
        QueueStart();
    }

    private void QueueStart()
    {
        if (Interlocked.CompareExchange(ref _startQueued, 1, 0) != 0) return;
        _ = Task.Run(() =>
        {
            var observedVersion = Volatile.Read(ref _startVersion);
            try
            {
                if (!TryEnterNative()) return;
                try
                {
                    VlcMedia? media;
                    bool mediaOpened;
                    lock (_gate)
                    {
                        if (Disposed || !_activityVisible || !_playWhenReady || View is null ||
                            _media is null || _playing) return;
                        if (_restoreAfterSuspend)
                        {
                            SetPendingSeek(_suspendedPosition);
                            _restoreAfterSuspend = false;
                        }
                        media = _media;
                        mediaOpened = _mediaOpened;
                    }

                    var started = mediaOpened ? _player.Play() : _player.Play(media);
                    if (!mediaOpened)
                    {
                        lock (_gate)
                        {
                            if (!Disposed) _mediaOpened = started;
                        }
                    }
                }
                finally { ExitNative(); }
            }
            catch (Exception exception)
            {
                global::Android.Util.Log.Warn(AndroidHost.Tag,
                    $"video start: {exception.GetType().Name}");
            }
            finally
            {
                Interlocked.Exchange(ref _startQueued, 0);
                if (observedVersion != Volatile.Read(ref _startVersion)) QueueStart();
            }
        });
    }

    private void QueuePendingSeek()
    {
        double target;
        int version;
        lock (_gate)
        {
            if (Disposed || !PendingSeekLive()) return;
            target = _pendingSeek;
            version = ++_seekVersion;
        }
        _ = Task.Run(() =>
        {
            if (version != Volatile.Read(ref _seekVersion)) return;
            // LibVLC can synchronously wait for a remote range response here. Keeping that call on
            // a worker is what prevents a slow seek from freezing Android's GL/document thread —
            // and the gate is what stops Dispose freeing the player underneath it while it waits.
            if (!TryEnterNative()) return;
            try { _player.Time = (long)Math.Round(target * 1000); }
            finally { ExitNative(); }
            _backend.PlayerStateChanged(this);
        });
    }

    private void OnPlaying(object? sender, EventArgs args)
    {
        lock (_gate)
        {
            _ready = true;
            _playing = true;
        }
        // LibVLC callbacks must not call back into LibVLC synchronously. Move seeking and metadata
        // queries to a worker after the callback returns.
        _ = Task.Run(() =>
        {
            if (!TryEnterNative()) return;
            bool hasPendingSeek;
            try
            {
                uint width = 0, height = 0;
                if (_player.Size(0, ref width, ref height) && width > 0 && height > 0)
                    Natural = ((int)width, (int)height);
                var duration = Math.Max(0, _player.Length / 1000.0);
                lock (_gate)
                {
                    _durationSeconds = duration;
                    hasPendingSeek = PendingSeekLive();
                }
                RefreshTracks();
                RefreshChapters();
            }
            finally { ExitNative(); }
            if (hasPendingSeek) QueuePendingSeek();
            _backend.Invalidate();
            _backend.PlayerStateChanged(this);
            Console.WriteLine($"cupri-gate: video ready {Natural?.W ?? 0}x{Natural?.H ?? 0}");
        });
    }

    private void OnElementaryStreamChanged(object? sender, EventArgs args) => ScheduleMetadataRefresh();

    private void OnTitleChanged(object? sender, MediaPlayerTitleChangedEventArgs args) => ScheduleMetadataRefresh();

    private void ScheduleMetadataRefresh()
    {
        if (Disposed || Interlocked.Exchange(ref _metadataRefreshQueued, 1) != 0) return;
        _ = Task.Run(async () =>
        {
            // ES/title events are emitted while LibVLC is still updating its description lists.
            // Let that callback complete and coalesce a burst of discoveries into one UI update.
            await Task.Delay(100).ConfigureAwait(false);
            Interlocked.Exchange(ref _metadataRefreshQueued, 0);
            if (!TryEnterNative()) return;
            try
            {
                RefreshTracks();
                RefreshChapters();
            }
            finally { ExitNative(); }
            _backend.Invalidate();
        });
    }

    private void OnTimeChanged(object? sender, MediaPlayerTimeChangedEventArgs args)
    {
        lock (_gate)
        {
            _positionSeconds = Math.Max(0, args.Time / 1000.0);
            if (!PendingSeekLive() || Math.Abs(args.Time / 1000.0 - _pendingSeek) > 2) return;
            _pendingSeek = -1;
        }
        SetBuffering(false);
    }

    private void OnBuffering(object? sender, MediaPlayerBufferingEventArgs args)
    {
        bool seekPending;
        lock (_gate) seekPending = PendingSeekLive();
        SetBuffering(seekPending || args.Cache < 100f);
    }

    private void SetBuffering(bool value)
    {
        if (_buffering == value) return;
        _buffering = value;
        BufferingChanged?.Invoke();
        _backend.Invalidate();
    }

    private void RefreshTracks()
    {
        if (Disposed) return;
        var audio = _player.AudioTrackDescription
            .Where(track => track.Id >= 0)
            .Select((track, index) => new CupriVideoTrack(track.Id, Label(track.Name, "Audio", index + 1)))
            .ToArray();
        var subtitles = _player.SpuDescription
            .Select((track, index) => new CupriVideoTrack(track.Id,
                track.Id < 0 ? "Off" : Label(track.Name, "Subtitle", index + 1)))
            .ToList();
        if (subtitles.All(track => track.Id >= 0)) subtitles.Insert(0, new CupriVideoTrack(-1, "Off"));

        var changed = false;
        lock (_gate)
        {
            if (!_audioTracks.SequenceEqual(audio) || !_subtitleTracks.SequenceEqual(subtitles))
            {
                _audioTracks = audio;
                _subtitleTracks = subtitles.ToArray();
                changed = true;
            }
        }
        if (changed)
        {
            TracksChanged?.Invoke();
            global::Android.Util.Log.Info(AndroidHost.Tag,
                $"video metadata: audio={audio.Length}; subtitles={subtitles.Count}");
        }
    }

    private void RefreshChapters()
    {
        if (Disposed) return;
        VideoChapter[] chapters;
        try
        {
            chapters = _player.FullChapterDescriptions(-1)
                .Select((chapter, index) => new VideoChapter(index,
                    Label(chapter.Name, "Chapter", index + 1),
                    Math.Max(0, chapter.TimeOffset / 1000.0),
                    Math.Max(0, chapter.Duration / 1000.0)))
                .ToArray();
        }
        catch { chapters = []; }

        var changed = false;
        lock (_gate)
        {
            if (!_chapters.SequenceEqual(chapters))
            {
                _chapters = chapters;
                changed = true;
            }
        }
        if (changed)
        {
            ChaptersChanged?.Invoke();
            global::Android.Util.Log.Info(AndroidHost.Tag, $"video metadata: chapters={chapters.Length}");
        }
    }

    private static string Label(string? value, string fallback, int number) =>
        string.IsNullOrWhiteSpace(value) ? $"{fallback} {number}" : value.Trim();

    private void OnChapterChanged(object? sender, MediaPlayerChapterChangedEventArgs args)
    {
        ChaptersChanged?.Invoke();
        _backend.Invalidate();
    }

    private void OnEnded(object? sender, EventArgs args)
    {
        if (_loop)
        {
            _ = Task.Run(() =>
            {
                if (!TryEnterNative()) return;
                try { _player.Stop(); _player.Play(); }
                finally { ExitNative(); }
            });
            return;
        }
        _playWhenReady = false;
        _playing = false;
        Ended?.Invoke();
        _backend.PlayerStateChanged(this);
    }

    private void OnError(object? sender, EventArgs args)
    {
        _playWhenReady = false;
        _ready = false;
        _playing = false;
        global::Android.Util.Log.Warn(AndroidHost.Tag, "video: LibVLC reported a playback error");
        _backend.Invalidate();
        _backend.PlayerStateChanged(this);
    }

    public void Dispose()
    {
        // Refuse new native work now, but do not wait here. Dispose runs while the Android document
        // is updated on the main thread, and a live stream can leave Play or Stop blocked long
        // enough for Android to declare an input-timeout ANR. Retirement waits on a worker before
        // freeing the native objects, preserving the no-use-after-free guarantee.
        var closing = _native.CloseAsync();
        if (closing.IsCompletedSuccessfully && !closing.Result) return;
        _player.Playing -= OnPlaying;
        _player.TimeChanged -= OnTimeChanged;
        _player.Buffering -= OnBuffering;
        _player.ESAdded -= OnElementaryStreamChanged;
        _player.ESDeleted -= OnElementaryStreamChanged;
        _player.ESSelected -= OnElementaryStreamChanged;
        _player.TitleChanged -= OnTitleChanged;
        _player.ChapterChanged -= OnChapterChanged;
        _player.EndReached -= OnEnded;
        _player.EncounteredError -= OnError;
        _ready = false;
        _playing = false;
        // The view leaves the player only AFTER the player has stopped (RetireAsync). Detaching it
        // first — which is what this used to do, posting it to the UI thread at once — takes LibVLC's
        // Android window away while a starting video may be creating its output on a VLC thread:
        // `vout_window_New` → JNI `GetObjectClass` on a null object, SIGSEGV. An activity destroyed
        // during startup is exactly that moment, and the device gate caught it at random.
        var view = _backend.Close(this);
        _retirement = Task.Run(() => RetireAsync(closing, view));
        _backend.Retiring(_retirement);   // the shared LibVLC is freed only after this
    }

    private async Task RetireAsync(Task<bool> closing, AndroidVlcVideoView? view)
    {
        if (!await closing.ConfigureAwait(false)) return;
        try { _player.Stop(); }   // joins LibVLC's output threads: nothing is using the window after this
        catch (Exception exception)
        {
            global::Android.Util.Log.Warn(AndroidHost.Tag,
                $"video retirement: {exception.GetType().Name}");
        }
        // The view's detach calls into the player, so it must finish before the player is freed.
        // A UI thread that never gets to it (the process going away) leaves the player unfreed —
        // a leak, which is the right failure; freeing it under a pending detach is a crash.
        if (!await _backend.ReleaseViewAsync(view).ConfigureAwait(false)) return;
        _media?.Dispose();
        _player.Dispose();
    }
}
