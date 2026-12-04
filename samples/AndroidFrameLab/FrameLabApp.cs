using System.Diagnostics;
using System.Globalization;
using System.Text;
using CupriFace;

namespace CupriFace.Samples.AndroidFrameLab;

/// <summary>
/// Runs every combination of the two Android frame switches against three scenes and reports what
/// each did, so the defaults can be chosen on evidence from a phone rather than from an emulator.
///
/// <list type="bullet">
/// <item><b>Retain</b> — <see cref="CupriApp.RetainFrame"/>: keep the frame in a render target and
/// repaint only what changed, then copy it to the screen; or clear and repaint everything.</item>
/// <item><b>Pacing</b> — <see cref="CupriApp.FramePacingFor"/>: wake animation frames with a timer
/// armed after the last one finished, or from the display's own refresh.</item>
/// <item><b>Cap</b> — <see cref="CupriApp.MaxFrameRateFor"/>: 120 (the default) and 60, because the
/// timer's known weakness is a cap equal to the panel's rate.</item>
/// </list>
///
/// <para>All three are read by the host on every frame, so they switch live. The host asks
/// <see cref="RetainFrame"/> exactly once per frame, on the GL thread, after animation and before
/// drawing — which makes it this app's per-frame clock as well as a switch.</para>
///
/// <para>What is measured per run: the interval between frames (fps, p50, p95, and the share that
/// missed a refresh), the engine's own CPU time per frame (<see cref="CupriDocument.LastFrame"/>),
/// the area it repainted, and the whole process's CPU time over the run — which is the one number
/// that includes the GPU driver's thread and the copy a retained frame adds.</para>
/// </summary>
public sealed class FrameLabApp(Func<float> panelHz, string deviceLine) : CupriApp
{
    private const double WarmupSeconds = 1.0, MeasureSeconds = 4.0;

    private static readonly string[] Scenes = ["small", "full", "heavy"];
    private readonly LabModel _model = new() { Device = $"{deviceLine} · CupriFace {EngineBuild()}" };

    /// <summary>The engine's version and commit, so a screenshot says which build it measured.</summary>
    private static string EngineBuild()
    {
        var v = typeof(CupriDocument).Assembly
            .GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
            .OfType<System.Reflection.AssemblyInformationalVersionAttribute>().FirstOrDefault()?.InformationalVersion ?? "?";
        var plus = v.IndexOf('+');
        return plus < 0 ? v : v[..plus] + "+" + v[(plus + 1)..Math.Min(v.Length, plus + 8)];
    }
    private CupriDocument? _doc;

    // What the host reads. Written only on the GL thread (click handlers and Posts run there).
    private bool _retain;
    private bool _retainLast;
    private FramePacing _pacing = FramePacing.Display;   // the engine's default, so a run starts as an app would
    private float _cap = 120f;
    private string _scene = "small";

    public override string Title => "CupriFace — Frame Lab";
    public override int Width => 412;      // the desktop dev-loop window; phones ignore this
    public override int Height => 915;
    public override object Model => _model;

    public override FramePacing FramePacingFor(DeviceProfile device) => _pacing;
    public override float MaxFrameRateFor(DeviceProfile device) => _cap;

    public override bool RetainFrame(DeviceProfile device)
    {
        OnFrame();
        // Switched back on after a spell off: the kept surface holds a frame from minutes ago, and
        // the document's diff base is whatever it last drew directly. Start the kept frame again.
        if (_retain && !_retainLast) _doc?.InvalidateRetainedFrame();
        _retainLast = _retain;
        return _retain;
    }

    // ── measurement ──────────────────────────────────────────────────────────────────────────────

    private sealed class Window
    {
        public readonly List<double> Intervals = new(1024);
        public double EngineMs;
        public long DamagePx;
        public int Frames;
        public long Start = Stopwatch.GetTimestamp();
        public TimeSpan Cpu0 = ProcessCpu();
    }

    private long _lastFrame;
    private Window _live = new();          // the HUD's rolling second
    private Window? _run;                  // a run's measured window, when one is open

    private void OnFrame()
    {
        var now = Stopwatch.GetTimestamp();
        var dt = _lastFrame == 0 ? -1 : Stopwatch.GetElapsedTime(_lastFrame, now).TotalMilliseconds;
        _lastFrame = now;
        var last = _doc?.LastFrame ?? default;      // the frame before this one: the engine's part of it
        foreach (var w in (ReadOnlySpan<Window?>)[_live, _run])
        {
            if (w is null) continue;
            w.Frames++;
            w.EngineMs += last.TotalMs;
            w.DamagePx += last.DamagePixels;
            if (dt is > 0 and < 250) w.Intervals.Add(dt);   // longer is the app idling, not a frame
        }
    }

    private static TimeSpan ProcessCpu()
    {
        using var p = Process.GetCurrentProcess();
        return p.TotalProcessorTime;
    }

    private sealed record Result(string Scene, FramePacing Pacing, bool Retain, float Cap, float Hz,
                                 double Fps, double P50, double P95, double MissPct, double CpuPct,
                                 double EngineMs, double DamageKpx, int Frames);

    private Result Close(Window w, float hz)
    {
        var seconds = Stopwatch.GetElapsedTime(w.Start).TotalSeconds;
        var cpu = (ProcessCpu() - w.Cpu0).TotalSeconds;
        var sorted = w.Intervals.ToArray();
        Array.Sort(sorted);
        double Pct(double p) => sorted.Length == 0 ? 0 : sorted[Math.Min(sorted.Length - 1, (int)(p * sorted.Length))];
        // A frame is due every refresh, or every 1/cap if the cap is lower; half as long again is a
        // refresh that went by with nothing new on it.
        var due = 1000.0 / Math.Min(hz, _cap);
        var missed = sorted.Count(i => i > due * 1.5);
        return new Result(_scene, _pacing, _retain, _cap, hz,
            Fps: sorted.Length / Math.Max(seconds, 1e-3),
            P50: Pct(0.50), P95: Pct(0.95),
            MissPct: sorted.Length == 0 ? 0 : 100.0 * missed / sorted.Length,
            CpuPct: 100.0 * cpu / Math.Max(seconds, 1e-3),
            EngineMs: w.Frames == 0 ? 0 : w.EngineMs / w.Frames,
            DamageKpx: w.Frames == 0 ? 0 : w.DamagePx / (double)w.Frames / 1000.0,
            Frames: w.Frames);
    }

    // ── the page ─────────────────────────────────────────────────────────────────────────────────

    public override void Configure(CupriDocument doc)
    {
        _doc = doc;
        Console.WriteLine($"cupri-lab: {deviceLine}");
        Apply();

        doc.OnClick(".b-scene", _ => { if (_cts is null) { _scene = Next(_scene, ["off", .. Scenes]); Apply(); } });
        doc.OnClick(".b-pacing", _ => { if (_cts is null) { _pacing = _pacing == FramePacing.Timer ? FramePacing.Display : FramePacing.Timer; Apply(); } });
        doc.OnClick(".b-retain", _ => { if (_cts is null) { _retain = !_retain; Apply(); } });
        doc.OnClick(".b-cap", _ => { if (_cts is null) { _cap = _cap == 120f ? 60f : 120f; Apply(); } });
        // CacheTransformedShadows (#334): the heavy scene's tiles rotate every frame, which is the
        // case that sends every blurred shadow back to the CPU. This is the A/B for it.
        doc.OnClick(".b-shadows", _ => { if (_cts is null) { doc.CacheTransformedShadows = !doc.CacheTransformedShadows; Apply(); } });
        doc.OnClick(".b-run", _ => { if (_cts is null) StartAll(); else _cts.Cancel(); });
        doc.OnClick(".b-ab", _ => { if (_cts is null) StartShadowAB(); else _cts.Cancel(); });

        // The HUD: one line a second, from what the last second's frames did.
        _ = Task.Run(async () =>
        {
            while (true)
            {
                await Task.Delay(1000);
                doc.Post(() =>
                {
                    var r = Close(_live, panelHz());
                    _live = new Window();
                    _model.Live = _scene == "off" || r.Frames == 0
                        ? $"idle — {panelHz():F0} Hz panel"
                        : $"{r.Fps:F0} fps · p95 {r.P95:F1} ms · missed {r.MissPct:F0}% · cpu {r.CpuPct:F0}% · engine {r.EngineMs:F1} ms · {panelHz():F0} Hz";
                    doc.Refresh();
                });
            }
        });
    }

    private static string Next(string value, string[] options) => options[(Array.IndexOf(options, value) + 1) % options.Length];

    /// <summary>Put the switches on the page. GL thread.</summary>
    private void Apply()
    {
        _model.SceneLabel = $"Scene: {_scene}";
        _model.PacingLabel = $"Pacing: {(_pacing == FramePacing.Display ? "display" : "timer")}";
        _model.RetainLabel = $"Retain: {(_retain ? "on" : "off")}";
        _model.CapLabel = $"Cap: {_cap:F0}";
        _model.ShadowsLabel = $"Shadows: {(_doc?.CacheTransformedShadows == true ? "cached" : "live")}";
        _model.ShowSmall = _scene == "small" ? "flex" : "none";
        _model.ShowFull = _scene == "full" ? "block" : "none";
        _model.ShowHeavy = _scene == "heavy" ? "flex" : "none";
        _model.ShowIdle = _scene == "off" ? "flex" : "none";
        _model.RunLabel = _cts is null ? "Run all (about 4 minutes)" : "Stop";
        _model.AbLabel = _cts is null ? $"Shadow A/B (about {4 + AbRounds * 2 * (WarmupSeconds + MeasureSeconds):F0} s)" : "Stop";
        _doc?.Refresh();
    }

    // ── the shadow A/B (#334) ────────────────────────────────────────────────────────────────────

    private const int AbRounds = 6;      // live and cached each run this many times

    /// <summary>The heavy scene with <see cref="CupriDocument.CacheTransformedShadows"/> off and on,
    /// alternating so a phone that heats up and throttles part-way through penalises both sides
    /// alike. Everything else stays at what the user has set — by default the Android defaults.</summary>
    private void StartShadowAB()
    {
        var doc = _doc!;
        _cts = new CancellationTokenSource();
        var token = _cts.Token;
        var wasCached = doc.CacheTransformedShadows;
        _model.Ab.Clear();
        _model.AbSummary = "";
        _model.ShowAb = "none";
        _scene = "heavy";
        Apply();

        // L C C L L C C L … — each side goes first equally often.
        var order = Enumerable.Range(0, AbRounds).SelectMany(i => i % 2 == 0 ? new[] { false, true } : [true, false]).ToList();
        var results = new List<(bool Cached, Result R, int Images)>();

        _ = Task.Run(async () =>
        {
            try
            {
                Console.WriteLine($"cupri-lab: shadow a/b start — {order.Count} runs");
                // Both paths once, unmeasured: the first seconds of the heavy scene are the JIT and
                // the shader cache warming up, and whichever side ran first would carry that cost
                // (21 fps against 40 on the emulator's first live run).
                foreach (var cached in new[] { false, true })
                {
                    doc.Post(() => { doc.CacheTransformedShadows = cached; _model.Status = "shadow A/B: warming up"; Apply(); });
                    await Task.Delay(TimeSpan.FromSeconds(2), token);
                }
                for (var i = 0; i < order.Count; i++)
                {
                    var cached = order[i];
                    var n = i + 1;
                    doc.Post(() =>
                    {
                        doc.CacheTransformedShadows = cached;
                        _model.Status = $"shadow A/B {n}/{order.Count}: {(cached ? "cached" : "live")}";
                        Apply();
                    });
                    await Task.Delay(TimeSpan.FromSeconds(WarmupSeconds), token);
                    doc.Post(() => _run = new Window());
                    await Task.Delay(TimeSpan.FromSeconds(MeasureSeconds), token);
                    var done = new TaskCompletionSource<(Result, int)>();
                    doc.Post(() =>
                    {
                        var r = Close(_run!, panelHz());
                        _run = null;
                        done.SetResult((r, doc.CachedShadowCount));
                    });
                    var (result, images) = await done.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
                    results.Add((cached, result, images));
                    Console.WriteLine($"cupri-lab: ab {(cached ? "cached" : "live")} images={images} " + Csv(result));
                }
                doc.Post(() => FinishShadowAB(results, wasCached));
            }
            catch (Exception ex)
            {
                doc.Post(() =>
                {
                    _run = null;
                    doc.CacheTransformedShadows = wasCached;
                    _model.Status = ex is OperationCanceledException ? "stopped" : $"failed: {ex.Message}";
                    Console.WriteLine($"cupri-lab: {_model.Status}");
                    _cts = null;
                    Apply();
                });
            }
        });
    }

    private void FinishShadowAB(List<(bool Cached, Result R, int Images)> results, bool wasCached)
    {
        _cts = null;
        _doc!.CacheTransformedShadows = wasCached;

        foreach (var side in new[] { false, true })
        {
            var runs = results.Where(x => x.Cached == side).Select(x => x.R).ToList();
            _model.Ab.Add(new AbRow
            {
                Label = side ? "cached" : "live",
                Fps = runs.Average(r => r.Fps).ToString("F0", CultureInfo.InvariantCulture),
                P95 = runs.Average(r => r.P95).ToString("F1", CultureInfo.InvariantCulture),
                Miss = runs.Average(r => r.MissPct).ToString("F0", CultureInfo.InvariantCulture) + "%",
                Cpu = runs.Average(r => r.CpuPct).ToString("F0", CultureInfo.InvariantCulture) + "%",
                Engine = runs.Average(r => r.EngineMs).ToString("F1", CultureInfo.InvariantCulture),
                Spread = $"{runs.Min(r => r.Fps):F0}–{runs.Max(r => r.Fps):F0}",
            });
        }

        var first = results[0].R;
        var images = results.Where(x => x.Cached).Select(x => x.Images).DefaultIfEmpty().Max();
        _model.AbSummary =
            $"{results.Count} runs of {MeasureSeconds:F0} s, alternating · pacing {(first.Pacing == FramePacing.Display ? "display" : "timer")} · " +
            $"{(first.Retain ? "retain" : "full")} · cap {first.Cap:F0} · panel {first.Hz:F0} Hz · cached images {images}";
        _model.ShowAb = "block";
        _model.Status = "done — screenshot the A/B block above.";

        var sb = new StringBuilder();
        sb.AppendLine("cupri-lab: ab summary " + _model.AbSummary);
        foreach (var row in _model.Ab)
            sb.AppendLine($"cupri-lab: ab {row.Label}: fps {row.Fps} ({row.Spread}) p95 {row.P95} miss {row.Miss} cpu {row.Cpu} engine {row.Engine}");
        Console.Write(sb.ToString());
        Apply();
    }

    // ── the full run ─────────────────────────────────────────────────────────────────────────────

    private CancellationTokenSource? _cts;

    private void StartAll()
    {
        var doc = _doc!;
        _cts = new CancellationTokenSource();
        var token = _cts.Token;
        _model.Results.Clear();
        _model.Summary = "";
        _model.ShowResults = "none";
        Apply();

        // Every combination, then all of them again in the opposite order, so a phone that warms up
        // and throttles as it goes penalises each combination once early and once late.
        var matrix = (from scene in Scenes
                      from cap in new[] { 120f, 60f }
                      from pacing in new[] { FramePacing.Timer, FramePacing.Display }
                      from retain in new[] { false, true }
                      select (scene, cap, pacing, retain)).ToList();
        var order = matrix.Concat(Enumerable.Reverse(matrix)).ToList();
        var results = new List<Result>();

        _ = Task.Run(async () =>
        {
            try
            {
                Console.WriteLine($"cupri-lab: run start — {order.Count} runs of {WarmupSeconds + MeasureSeconds:F0}s");
                for (var i = 0; i < order.Count; i++)
                {
                    var (scene, cap, pacing, retain) = order[i];
                    var n = i + 1;
                    doc.Post(() =>
                    {
                        _scene = scene; _cap = cap; _pacing = pacing; _retain = retain;
                        _model.Status = $"run {n}/{order.Count}: {Describe(scene, pacing, retain, cap)}";
                        Apply();
                    });
                    await Task.Delay(TimeSpan.FromSeconds(WarmupSeconds), token);
                    doc.Post(() => _run = new Window());
                    await Task.Delay(TimeSpan.FromSeconds(MeasureSeconds), token);
                    var done = new TaskCompletionSource<Result>();
                    doc.Post(() =>
                    {
                        var r = Close(_run!, panelHz());
                        _run = null;
                        done.SetResult(r);
                    });
                    var result = await done.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
                    results.Add(result);
                    Console.WriteLine("cupri-lab: result " + Csv(result));
                }
                doc.Post(() => Finish(results));
            }
            catch (Exception ex)
            {
                doc.Post(() =>
                {
                    _run = null;
                    _model.Status = ex is OperationCanceledException ? "stopped" : $"failed: {ex.Message}";
                    Console.WriteLine($"cupri-lab: {_model.Status}");
                    _cts = null;
                    Apply();
                });
            }
        });
    }

    private void Finish(List<Result> results)
    {
        _cts = null;
        _scene = "off";

        // One row per combination: the mean of its early and late run.
        var rows = results
            .GroupBy(r => (r.Scene, r.Cap, r.Pacing, r.Retain))
            .Select(g => g.Aggregate((a, b) => a with
            {
                Fps = (a.Fps + b.Fps) / 2, P50 = (a.P50 + b.P50) / 2, P95 = (a.P95 + b.P95) / 2,
                MissPct = (a.MissPct + b.MissPct) / 2, CpuPct = (a.CpuPct + b.CpuPct) / 2,
                EngineMs = (a.EngineMs + b.EngineMs) / 2, DamageKpx = (a.DamageKpx + b.DamageKpx) / 2,
            }))
            .ToList();
        foreach (var r in rows)
            _model.Results.Add(new ResultRow
            {
                Label = Describe(r.Scene, r.Pacing, r.Retain, r.Cap),
                Fps = r.Fps.ToString("F0", CultureInfo.InvariantCulture),
                P95 = r.P95.ToString("F1", CultureInfo.InvariantCulture),
                Miss = r.MissPct.ToString("F0", CultureInfo.InvariantCulture) + "%",
                Cpu = r.CpuPct.ToString("F0", CultureInfo.InvariantCulture) + "%",
            });

        // The two questions, each answered across everything else held equal.
        string Compare(string what, Func<Result, bool> on, string onName, string offName)
        {
            var a = rows.Where(r => !on(r)).ToList();
            var b = rows.Where(on).ToList();
            return $"{what}: {offName} → {onName}: missed {a.Average(r => r.MissPct):F1}% → {b.Average(r => r.MissPct):F1}%, " +
                   $"cpu {a.Average(r => r.CpuPct):F0}% → {b.Average(r => r.CpuPct):F0}%, " +
                   $"fps {a.Average(r => r.Fps):F0} → {b.Average(r => r.Fps):F0}";
        }
        _model.Summary = $"shadows {(_doc?.CacheTransformedShadows == true ? "cached" : "live")} · panel {results[0].Hz:F0} Hz\n" +
                         Compare("Retain", r => r.Retain, "on", "off") + "\n" +
                         Compare("Pacing", r => r.Pacing == FramePacing.Display, "display", "timer");
        _model.ShowResults = "block";
        _model.Status = $"done — {results.Count} runs. Screenshot this, or send the logcat.";

        var sb = new StringBuilder();
        sb.AppendLine("cupri-lab: csv begin");
        sb.AppendLine("cupri-lab: csv scene,cap,pacing,retain,hz,fps,p50,p95,miss_pct,cpu_pct,engine_ms,damage_kpx,frames");
        foreach (var r in results) sb.AppendLine("cupri-lab: csv " + Csv(r));
        sb.AppendLine("cupri-lab: csv end");
        foreach (var line in _model.Summary.Split('\n')) sb.AppendLine("cupri-lab: summary " + line);
        Console.Write(sb.ToString());
        Apply();
    }

    private static string Describe(string scene, FramePacing pacing, bool retain, float cap) =>
        $"{scene} · {(pacing == FramePacing.Display ? "display" : "timer")} · {(retain ? "retain" : "full")} · {cap:F0}";

    private static string Csv(Result r) => string.Join(",",
        r.Scene, r.Cap.ToString("F0", CultureInfo.InvariantCulture),
        r.Pacing == FramePacing.Display ? "display" : "timer", r.Retain ? "on" : "off",
        F(r.Hz, 1), F(r.Fps, 1), F(r.P50, 2), F(r.P95, 2), F(r.MissPct, 1), F(r.CpuPct, 1),
        F(r.EngineMs, 2), F(r.DamageKpx, 1), r.Frames.ToString(CultureInfo.InvariantCulture));

    private static string F(double v, int places) => v.ToString("F" + places, CultureInfo.InvariantCulture);

    // ── markup ───────────────────────────────────────────────────────────────────────────────────

    private static string Tiles(int count)
    {
        var sb = new StringBuilder();
        for (var i = 0; i < count; i++)
            sb.Append($"<div class=\"tile t{i % 4}\" style=\"animation-delay:{i * 45 % 1200}ms\"></div>");
        return sb.ToString();
    }

    private static string Bars(int count)
    {
        var sb = new StringBuilder();
        for (var i = 0; i < count; i++)
            sb.Append($"<div class=\"bar\" style=\"animation-delay:{i * 110}ms\"></div>");
        return sb.ToString();
    }

    public override string Html => $$$"""
        <body>
          <div class="wrap">
            <div class="title">Frame Lab</div>
            <p class="device">{{Device}}</p>

            <!-- At the top, so the whole matrix is one screenshot without scrolling. -->
            <div class="results" style="display:{{ShowResults}}">
              <div class="ab-title">Run all</div>
              <p class="summary">{{Summary}}</p>
              <div class="rrow head"><span class="lbl">scene · pacing · frame · cap</span><span class="n">fps</span><span class="n">p95</span><span class="n">miss</span><span class="n">cpu</span></div>
              <div class="rrow" data-repeat="Results"><span class="lbl">{{Label}}</span><span class="n">{{Fps}}</span><span class="n">{{P95}}</span><span class="n">{{Miss}}</span><span class="n">{{Cpu}}</span></div>
            </div>

            <div class="stage">
              <div class="scene idle" style="display:{{ShowIdle}}">nothing animating</div>
              <div class="scene small" style="display:{{ShowSmall}}"><div class="spinner"></div></div>
              <div class="scene full" style="display:{{ShowFull}}"><div class="wash"></div>{{{Bars(8)}}}</div>
              <div class="scene heavy" style="display:{{ShowHeavy}}">{{{Tiles(40)}}}</div>
            </div>

            <p class="live">{{Live}}</p>

            <div class="ab" style="display:{{ShowAb}}">
              <div class="ab-title">Shadow A/B · #334</div>
              <div class="arow head"><span class="lbl">shadows</span><span class="n">fps</span><span class="n w">range</span><span class="n">p95</span><span class="n">miss</span><span class="n">cpu</span><span class="n">eng</span></div>
              <div class="arow" data-repeat="Ab"><span class="lbl">{{Label}}</span><span class="n">{{Fps}}</span><span class="n w">{{Spread}}</span><span class="n">{{P95}}</span><span class="n">{{Miss}}</span><span class="n">{{Cpu}}</span><span class="n">{{Engine}}</span></div>
              <p class="ab-note">{{AbSummary}}</p>
            </div>

            <cupri-button class="b-ab">{{AbLabel}}</cupri-button>

            <div class="controls">
              <cupri-button class="b-scene">{{SceneLabel}}</cupri-button>
              <cupri-button class="b-pacing">{{PacingLabel}}</cupri-button>
              <cupri-button class="b-retain">{{RetainLabel}}</cupri-button>
              <cupri-button class="b-cap">{{CapLabel}}</cupri-button>
              <cupri-button class="b-shadows">{{ShadowsLabel}}</cupri-button>
            </div>
            <cupri-button class="b-run">{{RunLabel}}</cupri-button>
            <p class="status">{{Status}}</p>

          </div>
        </body>
        """;

    public override string Css => """
        body { font-family:sans-serif; background:#f4f5f7; color:#1e2430; }
        /* The page is taller than a phone: the wrap is the scroller (the body does not scroll). */
        .wrap { height:100%; overflow:scroll; box-sizing:border-box; padding:16px 14px 28px; }
        .results { background:#ffffff; border-radius:12px; padding:10px 12px; margin-bottom:10px; }
        .title { font-size:22px; font-weight:bold; }
        .device { color:#5b6472; font-size:12px; margin:2px 0 10px; }

        .stage { position:relative; height:260px; overflow:hidden; border-radius:12px; background:#1d2230; }
        .scene { height:260px; }
        .idle { align-items:center; justify-content:center; color:#9aa3b2; font-size:14px; }

        /* small: one 64px bar turning — a few thousand pixels change a frame */
        .small { align-items:center; justify-content:center; }
        .spinner { width:64px; height:14px; border-radius:7px; background:#c87533; animation:spin 0.9s linear infinite; }

        /* full: the whole stage changes every frame, cheaply */
        .full { position:relative; padding-top:10px; }
        .wash { position:absolute; left:0; top:0; right:0; bottom:0;
                background:linear-gradient(135deg, #3a4ba8, #b0477f); animation:fade 2s ease-in-out infinite; }
        .bar { height:20px; margin:8px 12px; border-radius:10px; background:#f1c27d; animation:slide 1.6s ease-in-out infinite; }

        /* heavy: forty soft shadows rotating — frames that cost something to rasterise */
        .heavy { flex-wrap:wrap; gap:10px; padding:12px; }
        .tile { width:34px; height:34px; border-radius:9px; box-shadow:0 6px 14px rgba(0,0,0,0.55);
                animation:wobble 1.2s ease-in-out infinite; }
        .t0 { background:linear-gradient(135deg, #f6d365, #fda085); }
        .t1 { background:linear-gradient(135deg, #84fab0, #8fd3f4); }
        .t2 { background:linear-gradient(135deg, #a18cd1, #fbc2eb); }
        .t3 { background:linear-gradient(135deg, #ff9a9e, #fecfef); }

        @keyframes spin { from { transform:rotate(0deg); } to { transform:rotate(360deg); } }
        @keyframes fade { 0% { opacity:1; } 50% { opacity:0.35; } 100% { opacity:1; } }
        @keyframes slide { 0% { transform:translateX(-40px); } 50% { transform:translateX(40px); } 100% { transform:translateX(-40px); } }
        @keyframes wobble { 0% { transform:rotate(0deg) scale(1); } 50% { transform:rotate(180deg) scale(0.8); } 100% { transform:rotate(360deg) scale(1); } }

        .live { font-size:13px; color:#1e2430; margin:10px 0; min-height:36px; }
        .controls { display:flex; flex-direction:column; gap:8px; margin-bottom:8px; }
        .controls cupri-button { min-height:44px; }
        .b-run { display:block; width:100%; min-height:48px; font-size:16px; }
        .b-ab { display:block; width:100%; min-height:48px; font-size:16px; margin-bottom:10px; }

        .ab { background:#ffffff; border-radius:12px; padding:10px 12px; margin-bottom:10px; }
        .ab-title { font-size:15px; font-weight:bold; margin-bottom:4px; }
        .arow { display:flex; align-items:center; gap:4px; padding:4px 0; font-size:13px;
                border-bottom:1px solid #dde1e7; font-variant-numeric:tabular-nums; }
        .arow.head { color:#5b6472; font-weight:bold; font-size:12px; }
        .arow .n { width:38px; }
        .arow .n.w { width:58px; }
        .ab-note { color:#5b6472; font-size:11px; margin:6px 0 0; }
        .status { color:#5b6472; font-size:13px; margin:8px 0; }

        .summary { font-size:13px; white-space:pre-wrap; margin:6px 0 10px; }
        .rrow { display:flex; align-items:center; gap:6px; padding:3px 0; font-size:12px;
                border-bottom:1px solid #dde1e7; }
        .rrow.head { color:#5b6472; font-weight:bold; }
        .lbl { flex:1 1 0; min-width:0; }
        .n { width:44px; text-align:right; }
        """;
}

public sealed class LabModel
{
    public string Device { get; set; } = "";
    public string SceneLabel { get; set; } = "";
    public string PacingLabel { get; set; } = "";
    public string RetainLabel { get; set; } = "";
    public string ShadowsLabel { get; set; } = "";
    public string CapLabel { get; set; } = "";
    public string RunLabel { get; set; } = "";
    public string AbLabel { get; set; } = "";
    public string ShowAb { get; set; } = "none";
    public string AbSummary { get; set; } = "";
    public List<AbRow> Ab { get; set; } = [];
    public string ShowIdle { get; set; } = "none";
    public string ShowSmall { get; set; } = "none";
    public string ShowFull { get; set; } = "none";
    public string ShowHeavy { get; set; } = "none";
    public string ShowResults { get; set; } = "none";
    public string Live { get; set; } = "measuring…";
    public string Status { get; set; } = "Tap the buttons to watch one combination, or run them all.";
    public string Summary { get; set; } = "";
    public List<ResultRow> Results { get; set; } = [];
}

public sealed class AbRow
{
    public string Label { get; set; } = "";
    public string Fps { get; set; } = "";
    public string Spread { get; set; } = "";
    public string P95 { get; set; } = "";
    public string Miss { get; set; } = "";
    public string Cpu { get; set; } = "";
    public string Engine { get; set; } = "";
}

public sealed class ResultRow
{
    public string Label { get; set; } = "";
    public string Fps { get; set; } = "";
    public string P95 { get; set; } = "";
    public string Miss { get; set; } = "";
    public string Cpu { get; set; } = "";
}
