using System.Reflection;
using CupriFace.Resources;
using SkiaSharp;

namespace CupriFace.Paint;

/// <summary>
/// Decodes and caches raster images for <c>&lt;cupri-image&gt;</c>. The <c>src</c> resolves through
/// the <see cref="CupriSource"/> pipeline (embedded / file / URL) or an inline <c>data:</c> URI, so
/// images inherit the same trust model as markup/CSS.
///
/// Local sources (embedded / file / <c>data:</c>) decode synchronously on first use. <b>Remote</b>
/// (<c>http(s)</c>) sources load <b>asynchronously</b> on a background task so a slow network never
/// blocks the first paint: the image reads as "not ready" until it arrives, then <see cref="TakeArrived"/>
/// flags a repaint. A decode/load failure caches <c>null</c>, so it never retries or throws at paint time.
/// </summary>
public sealed class ImageStore : IDisposable
{
    private readonly object _lock = new();
    private readonly Dictionary<string, SKImage?> _cache = new(StringComparer.Ordinal);
    private readonly HashSet<string> _pending = new(StringComparer.Ordinal); // remote loads in flight

    /// <summary>Remote loads still in flight. A frame rendered while this is non-zero is a frame
    /// with a placeholder in it — a renderer producing output rather than a UI waits for zero.</summary>
    public int PendingCount { get { lock (_lock) return _pending.Count; } }
    private Assembly? _assembly;
    private volatile bool _arrived;
    private bool _disposed;

    /// <summary>Called, on the loading thread, when a remote image has finished loading — for a
    /// host that is not polling <see cref="TakeArrived"/> because it is asleep.</summary>
    internal Action? Arrived { get; set; }

    /// <summary>Policy for remote (<c>http(s)</c>) image URLs (https-only, size cap, timeout…). Null =
    /// the strict <see cref="CupriSource.Url(System.Uri, CupriSourceOptions?)"/> defaults.</summary>
    public CupriSourceOptions? UrlOptions { get; set; }

    /// <summary>App assembly used to resolve a bare <c>src</c> (e.g. <c>Assets/logo.png</c>) as embedded.</summary>
    public void SetAssembly(Assembly? assembly) => _assembly = assembly;

    /// <summary>True (once, then reset) if a background image load has completed since the last call —
    /// the host uses it to trigger a repaint so the image appears. Cheap to poll every frame.</summary>
    public bool TakeArrived()
    {
        if (!_arrived) return false;
        _arrived = false;
        return true;
    }

    // ---- a bound on what is kept -------------------------------------------------------------
    // Every image ever asked for used to stay decoded for the life of the document. That is right
    // for an application with a fixed set of assets and wrong for one that scrolls through other
    // people's pictures — a feed, a chat, a catalogue — where "ever asked for" has no ceiling and
    // the process eventually meets one that does.

    /// <summary>
    /// The most the cache may hold, in bytes of decoded pixels (width x height x 4 per image);
    /// <b>0, the default, is no limit</b> — every image is kept, as before.
    ///
    /// <para>When the total goes over, the images that have gone longest without being drawn or
    /// measured are let go, oldest first, until it fits. An image on screen is never one of them,
    /// so a budget smaller than what a single screen shows is simply exceeded. One that comes back
    /// into view is loaded again — decoded again if it is local, fetched again if it is remote —
    /// which is the price, and the reason this is a number to choose rather than a default.</para>
    /// </summary>
    public long BudgetBytes { get; set; }

    private readonly Dictionary<string, long> _lastUsed = new(StringComparer.Ordinal);
    private readonly List<(SKImage Image, long At)> _released = new();
    private long _frame;

    // A released image is not disposed at once: a display list built before it was released may
    // still name it, and the document re-rasterises a retained list without rebuilding it. Four
    // frames on, every list that could have held it has been replaced.
    private const int ReleaseDelayFrames = 4;

    /// <summary>A frame has been built: everything it needed has been asked for. Applies the
    /// budget, and disposes what was released long enough ago.</summary>
    internal void FrameBuilt()
    {
        lock (_lock)
        {
            _frame++;
            for (var i = _released.Count - 1; i >= 0; i--)
                if (_frame - _released[i].At >= ReleaseDelayFrames)
                {
                    _released[i].Image.Dispose();
                    _released.RemoveAt(i);
                }
            if (BudgetBytes <= 0 || _disposed) return;

            long total = 0;
            foreach (var image in _cache.Values) total += Bytes(image);
            // (A smaller decode is an entry of its own — "src\n@level" — so it ages, and is
            // released, exactly as an original is.)
            if (total <= BudgetBytes) return;

            // Oldest first, and never one this frame (or the one before it) used.
            List<(string Src, long Used)>? idle = null;
            foreach (var (src, image) in _cache)
            {
                if (image is null) continue;
                var used = _lastUsed.GetValueOrDefault(src);
                if (_frame - used > 1) (idle ??= new()).Add((src, used));
            }
            if (idle is null) return;
            idle.Sort(static (a, b) => a.Used.CompareTo(b.Used));
            foreach (var (src, _) in idle)
            {
                if (total <= BudgetBytes) break;
                var image = _cache[src]!;
                total -= Bytes(image);
                _cache.Remove(src);
                _lastUsed.Remove(src);
                _released.Add((image, _frame));
            }
        }
    }

    // An original that is still lazy (FromEncodedData) holds its encoded bytes until something draws
    // it at full size. With DecodeAtDisplaySize on, what is drawn is usually a smaller copy, so the
    // original costs what it holds, not what it would cost decoded.
    private long Bytes(SKImage? image) =>
        image is null ? 0
        : DecodeAtDisplaySize && image.IsLazyGenerated && image.EncodedData is { } encoded ? encoded.Size
        : (long)image.Width * image.Height * 4;

    // ---- decoding at the size an image is shown -----------------------------------------------

    /// <summary>
    /// Decode an image that is shown smaller than it is at a size near the one it is shown at,
    /// instead of at full size. <b>Default <c>false</c></b>: every image is drawn from its full
    /// decode, as before.
    ///
    /// <para>A photo from a phone is 4000x3000 and costs 48 MB decoded, wherever it is shown; as a
    /// 200-pixel thumbnail it needs a few hundred kilobytes. With this on, an image is decoded at
    /// the largest halving of its size (1/2, 1/4, 1/8…) that still covers the device pixels it
    /// fills, so it is never drawn from fewer pixels than it occupies and never stored at more than
    /// about twice the pixels it needs. JPEG and WebP decode straight to that size; other formats
    /// decode fully once and are scaled down. Halvings, rather than the exact size, so a box that
    /// animates or a window that resizes does not decode again on every frame.</para>
    ///
    /// <para>Layout still sees the image's real size. <c>object-fit: none</c>, which draws an
    /// image at its own pixel size, and a background image, which tiles at it, always use the full
    /// decode.</para>
    /// </summary>
    public bool DecodeAtDisplaySize { get; set; }

    /// <summary>Device pixels per document unit for the frame being built — the document's zoom
    /// times the host's scale. Set by the document before it paints.</summary>
    internal float DisplayScale { get; set; } = 1f;

    /// <summary>
    /// The image to draw for <paramref name="src"/> where it fills <paramref name="w"/> x
    /// <paramref name="h"/> document units — the original, or with <see cref="DecodeAtDisplaySize"/>
    /// on, a smaller decode of it that still covers that many device pixels.
    /// </summary>
    internal SKImage? GetForDisplay(string? src, float w, float h)
    {
        if (Get(src) is not { } original) return null;
        if (!DecodeAtDisplaySize || w <= 0 || h <= 0) return original;
        var level = LevelFor(original.Width, original.Height, w * DisplayScale, h * DisplayScale);
        if (level == 0) return original;

        var key = src + "\n@" + level.ToString(System.Globalization.CultureInfo.InvariantCulture);
        lock (_lock)
        {
            if (BudgetBytes > 0) _lastUsed[key] = _frame;
            if (_cache.TryGetValue(key, out var cached)) return cached ?? original;
        }
        var scaled = DecodeScaled(original, original.Width >> level, original.Height >> level);
        lock (_lock)
        {
            if (_disposed) { scaled?.Dispose(); return original; }
            _cache[key] = scaled;   // null (could not decode smaller) is remembered too: draw the original
        }
        return scaled ?? original;
    }

    /// <summary>How many times an image of <paramref name="iw"/> x <paramref name="ih"/> can be
    /// halved and still cover <paramref name="dw"/> x <paramref name="dh"/> device pixels.</summary>
    internal static int LevelFor(int iw, int ih, float dw, float dh)
    {
        var level = 0;
        while (level < 8 && (iw >> (level + 1)) >= dw && (ih >> (level + 1)) >= dh
               && (iw >> (level + 1)) > 0 && (ih >> (level + 1)) > 0)
            level++;
        return level;
    }

    private static SKImage? DecodeScaled(SKImage original, int tw, int th)
    {
        try
        {
            using var encoded = original.EncodedData;
            if (encoded is null) return null;
            using var codec = SKCodec.Create(encoded);
            if (codec is null) return null;

            // The smallest size the codec can produce directly that still covers the target —
            // JPEG has 1/2, 1/4 and 1/8 built in and WebP any size; PNG and GIF only their own.
            var native = codec.GetScaledDimensions(Math.Max((float)tw / codec.Info.Width, (float)th / codec.Info.Height));
            if (native.Width < tw || native.Height < th) native = codec.Info.Size;
            var info = new SKImageInfo(native.Width, native.Height, SKImageInfo.PlatformColorType, SKAlphaType.Premul);
            using var decoded = new SKBitmap(info);
            var result = codec.GetPixels(info, decoded.GetPixels());
            if (result is not (SKCodecResult.Success or SKCodecResult.IncompleteInput)) return null;
            if (native.Width == tw && native.Height == th)
            {
                decoded.SetImmutable();
                return SKImage.FromBitmap(decoded);
            }

            using var resized = new SKBitmap(new SKImageInfo(tw, th, SKImageInfo.PlatformColorType, SKAlphaType.Premul));
            if (!decoded.ScalePixels(resized, new SKSamplingOptions(SKCubicResampler.Mitchell))) return null;
            resized.SetImmutable();
            return SKImage.FromBitmap(resized);
        }
        catch { return null; }   // a variant is an optimisation: failing to make one draws the original
    }

    /// <summary>The decoded image for <paramref name="src"/>, or null (missing / undecodable / a remote
    /// image still loading). Cached; remote loads are kicked off on the first request.</summary>
    public SKImage? Get(string? src)
    {
        if (string.IsNullOrEmpty(src)) return null;

        lock (_lock)
        {
            if (BudgetBytes > 0) _lastUsed[src] = _frame;
            if (_cache.TryGetValue(src, out var cached)) return cached;
            if (IsRemote(src))
            {
                if (_pending.Add(src)) StartRemoteLoad(src); // fetch once, in the background
                return null;                                 // not ready yet — paint nothing this frame
            }
        }

        // Local source (embedded / file / data:) — fast, decode synchronously.
        var img = TryDecode(src);
        lock (_lock) { if (!_disposed) _cache[src] = img; else img?.Dispose(); }
        return img;
    }

    /// <summary>Intrinsic pixel size of <paramref name="src"/>, for layout; null if it can't load yet.</summary>
    public (int W, int H)? Size(string? src) => Get(src) is { } img ? (img.Width, img.Height) : null;

    private static bool IsRemote(string src) => SourceResolver.IsRemote(src);

    private void StartRemoteLoad(string src) => Task.Run(() =>
    {
        var img = TryDecode(src);
        lock (_lock)
        {
            _pending.Remove(src);
            if (_disposed) { img?.Dispose(); return; }
            _cache[src] = img;
            _arrived = true; // signal the host to repaint
        }
        Arrived?.Invoke();   // outside the lock: it reaches into the host
    });

    private SKImage? TryDecode(string src)
    {
        try
        {
            // Resolution is SHARED with video (SourceResolver) — same schemes, same trust model.
            var bytes = SourceResolver.Load(src, _assembly, UrlOptions);
            return bytes is { Length: > 0 } ? SKImage.FromEncodedData(bytes) : null;
        }
        catch { return null; } // undecodable → null (paint nothing), never throw
    }

    public void Dispose()
    {
        lock (_lock)
        {
            _disposed = true;
            foreach (var img in _cache.Values) img?.Dispose();
            _cache.Clear();
            foreach (var (img, _) in _released) img.Dispose();
            _released.Clear();
        }
    }
}
