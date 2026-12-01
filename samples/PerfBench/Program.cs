using System.Diagnostics;
using System.Globalization;
using System.Text;
using CupriFace;
using CupriFace.Demo;
using SkiaSharp;

// Where does a frame's time go, and what does each kind of frame allocate? Times the phases of the
// ShowcaseApp pipeline at the viewer's size, one row per thing a device actually does all day: a
// frame where nothing changed, an animation tick, a pointer moving, a model refresh.
//
// Native numbers; WASM is materially slower, but the *relative* breakdown is what decides the
// optimisation — and the ALLOCATION column is the same on every machine, which makes it the one
// worth gating on (`--budget`), where a wall-clock threshold on a shared CI runner would only flap.
//
//   dotnet run -c Release --project samples/PerfBench
//   dotnet run -c Release --project samples/PerfBench -- --json perf.json   (machine-readable)
//   dotnet run -c Release --project samples/PerfBench -- --budget           (exit 1 over budget)
const int W = 940, H = 720;
const int N = 200, Warm = 150;

string? jsonPath = null;
var budget = false;
for (var i = 0; i < args.Length; i++)
{
    if (args[i] == "--json" && i + 1 < args.Length) jsonPath = args[++i];
    else if (args[i] == "--budget") budget = true;
}

var app = new ShowcaseApp();
using var doc = app.CreateDocument();
using var bitmap = new SKBitmap(new SKImageInfo(W, H, SKColorType.Rgba8888, SKAlphaType.Premul));
using var canvas = new SKCanvas(bitmap);
// A second, RETAINED canvas for the incremental path — the one the web and software hosts use.
using var retainedBitmap = new SKBitmap(new SKImageInfo(W, H, SKColorType.Rgba8888, SKAlphaType.Premul));
using var retained = new SKCanvas(retainedBitmap);

var rows = new List<(string Name, double Ms, double Kb, string Note)>();

// Warm-up matters more than it looks. Tiered JIT promotes a method after ~30 calls and finishes in
// the background, and the scenarios share most of their code — so whichever ran FIRST was measured
// half-compiled and read nearly twice what the same operation cost a second later (6.5 ms against
// 3.9 ms for the identical Refresh). Every scenario is therefore run before any is timed.
var scenarios = new List<(string Name, string Note, Action Run)>();
void Measure(string name, string note, Action a) => scenarios.Add((name, note, a));

void RunAll()
{
    foreach (var (_, _, run) in scenarios)
        for (var i = 0; i < Warm; i++) run();
    Thread.Sleep(400); // let the background tier-1 compiles land
    foreach (var (name, note, run) in scenarios)
    {
        for (var i = 0; i < 20; i++) run();
        var a0 = GC.GetAllocatedBytesForCurrentThread();
        var sw = Stopwatch.StartNew();
        for (var i = 0; i < N; i++) run();
        sw.Stop();
        var kb = (GC.GetAllocatedBytesForCurrentThread() - a0) / 1024.0 / N;
        rows.Add((name, sw.Elapsed.TotalMilliseconds / N, kb, note));
    }
}

doc.Refresh();
doc.Render(canvas, W, H);

var clock = 0.0;
var flip = false;

// The Showcase binds a control's attribute to nearly everything it shows, and its first page has a
// date picker — so these two are REBUILDS, with whatever did not change kept.
Measure("refresh", "a rebuild with the model as it was — every click and keystroke that changed nothing",
    () => doc.Refresh());
// One value on the page in view, different every time: what a rebuild is usually FOR.
var volume = 0;
Measure("refresh-one-value", "a rebuild after one bound value on the visible page changed",
    () => { CupriFace.Binding.BindingEngine.TrySet(app.Model, "Volume", 20 + (volume = (volume + 1) % 50)); doc.Refresh(); });
// The same two rebuilds with nothing kept from the one before, which is what every rebuild was.
using var plain = new ShowcaseApp().CreateDocument();
plain.ReuseUnchangedMarkup = false;
plain.Refresh();
Measure("refresh-keep-nothing", "the same rebuild with ReuseUnchangedMarkup off",
    () => plain.Refresh());
Measure("layout+list", "layout + display-list build, no raster",
    () => doc.BuildDisplayList(W, H));
Measure("render-full", "layout + list + full raster (Android / desktop GL frame)",
    () => { canvas.Clear(app.Background); doc.Render(canvas, W, H); });
Measure("idle-full", "nothing changed, full-frame host",
    () => { canvas.Clear(app.Background); doc.Render(canvas, W, H); });
Measure("idle-incremental", "nothing changed, retained-canvas host (web, SDL)",
    () => doc.RenderIncremental(retained, W, H, app.Background));
Measure("animate-tick", "one animation tick + incremental render",
    () => { doc.Animate(clock += 1 / 60.0); doc.RenderIncremental(retained, W, H, app.Background); });
Measure("pointer-move", "pointer crossing between two targets + incremental render",
    () =>
    {
        flip = !flip;
        doc.DispatchPointerMove(flip ? 120 : 520, flip ? 110 : 380);
        doc.RenderIncremental(retained, W, H, app.Background);
    });
Measure("refresh+render", "one interaction end to end, pointer inside the window",
    () => { doc.Refresh(); doc.RenderIncremental(retained, W, H, app.Background); });

// A second page for the frames the Showcase's first screen does not have: something that
// animates for ever, over enough content for a layout to cost something. 150 rows of the shape
// CLAUDE.md tells people to write (a flex row, three things, centred), a spinner turning above
// them, in a scroller that can be flung.
var rowsHtml = new StringBuilder("<body><div class='spinner'></div><div class='list'>");
for (var i = 0; i < 150; i++)
    rowsHtml.Append(CultureInfo.InvariantCulture,
        $"<div class='row'><span class='name'>Service {i}</span><span class='pill'>running</span><span class='when'>{i % 60}s ago</span></div>");
rowsHtml.Append("</div></body>");
const string RowsCss = """
    body { margin: 0; font-size: 14px; background: #ffffff; }
    .spinner { width: 24px; height: 24px; margin: 12px; border: 3px solid #3366cc; border-radius: 12px; animation: spin 1s linear infinite; }
    @keyframes spin { from { transform: rotate(0deg); } to { transform: rotate(360deg); } }
    .list { height: 600px; overflow: scroll; }
    .row { display: flex; align-items: center; gap: 12px; padding: 8px 16px; border-bottom: 1px solid #e5e5e5; }
    .name { flex: 1; min-width: 0; }
    .pill { display: inline-flex; align-items: center; padding: 2px 10px; border-radius: 10px; background: #e7f5e9; color: #1b5e20; }
    .when { color: #666666; font-variant-numeric: tabular-nums; }
    """;
using var list = CupriDocument.Load(rowsHtml.ToString(), RowsCss);
list.Refresh();
using var listBitmap = new SKBitmap(new SKImageInfo(W, H, SKColorType.Rgba8888, SKAlphaType.Premul));
using var listCanvas = new SKCanvas(listBitmap);
list.RenderIncremental(listCanvas, W, H, SKColors.White);
var listClock = 0.0;
var flingClock = 1000.0;

Measure("spinner-frame", "150-row page, a spinner turning: Animate + incremental render",
    () => { list.Animate(listClock += 1 / 60.0); list.RenderIncremental(listCanvas, W, H, SKColors.White); });
Measure("spinner-full", "the same frame on a full-frame host (Android / desktop GL)",
    () => { list.Animate(listClock += 1 / 60.0); listCanvas.Clear(SKColors.White); list.Render(listCanvas, W, H); });
Measure("fling-frame", "150-row page coasting after a flick: Animate + incremental render",
    () =>
    {
        // Re-armed whenever it runs out (or reaches the end), so every iteration is a moving frame.
        if (!list.HasActiveTransitions || list.Root.Children[1].ScrollY > 3000) { list.Root.Children[1].ScrollY = 0; list.StartFling("/1", 2400f); }
        list.Animate(flingClock += 1 / 60.0);
        list.RenderIncremental(listCanvas, W, H, SKColors.White);
    });

// A bound list: 150 rows of three controls each, one row's value changing per rebuild. The
// shape a dashboard or an inbox has, and the case that used to make all 150 rows again.
var inbox = new Inbox();
const string InboxHtml = """
    <body><h1>{{Title}}</h1><div class="list">
      <div class="row" data-repeat="Rows"><span class="name">{{Name}}</span><cupri-badge>{{Count}}</cupri-badge><cupri-button>Open</cupri-button></div>
    </div></body>
    """;
using var listDoc = CupriDocument.Load(InboxHtml, RowsCss).UseComponents(CupriFace.Components.ComponentRegistry.Default());
listDoc.Bind(inbox);
listDoc.Refresh();
var turn = 0;
Measure("list-one-row", "150 bound rows, one row's value changed, rebuild",
    () => { inbox.Rows[turn = (turn + 7) % inbox.Rows.Count].Count++; listDoc.Refresh(); });
Measure("list-insert-row", "150 bound rows, a row put at the top and one taken off the end, rebuild",
    () => { inbox.Rows.Insert(0, new InboxRow { Name = "new", Count = turn++ }); inbox.Rows.RemoveAt(inbox.Rows.Count - 1); listDoc.Refresh(); });
using var listFrame = new SKBitmap(W, H);
using var listFrameCanvas = new SKCanvas(listFrame);
Measure("list-row+render", "150 bound rows, one row's badge changed: rebuild + the frame after it (kept rows keep their layout)",
    () => { inbox.Rows[turn = (turn + 7) % inbox.Rows.Count].Count++; listDoc.Refresh(); listDoc.RenderIncremental(listFrameCanvas, W, H, SKColors.White); });

// The same list, refreshed the way a host's timer refreshes it: nothing changed, and then one
// value that is plain text. Neither is a rebuild — the values are written where they stand.
var titles = 0;
Measure("tick-unchanged", "150 bound rows, Refresh() with the model as it was",
    () => listDoc.Refresh());
Measure("tick-one-text", "150 bound rows, one bound text value changed, Refresh() + incremental render",
    () => { inbox.Title = (titles = (titles + 1) % 2) == 0 ? "Inbox" : "Inbox (1)"; listDoc.Refresh(); listDoc.RenderIncremental(listCanvas, W, H, SKColors.White); });

RunAll();
var commands = doc.BuildDisplayList(W, H).Commands.Count;

Console.WriteLine($"ShowcaseApp @ {W}x{H} — per op (native, avg of {N}); {commands} paint commands");
Console.WriteLine($"  {"scenario",-18} {"ms",8} {"KB alloc",10}   what it is");
foreach (var (name, ms, kb, note) in rows)
    Console.WriteLine($"  {name,-18} {ms,8:F3} {kb,10:F1}   {note}");

// Where one animating frame of the list page goes, from the engine's own per-frame record.
{
    double layout = 0, paint = 0, diff = 0, raster = 0; long bytes = 0; var laidOut = 0; var cmds = 0; var damagePx = 0;
    for (var i = 0; i < N; i++)
    {
        list.Animate(listClock += 1 / 60.0);
        list.RenderIncremental(listCanvas, W, H, SKColors.White);
        var f = list.LastFrame;
        layout += f.LayoutMs; paint += f.PaintListMs; diff += f.DiffMs; raster += f.RasterMs;
        bytes += f.AllocatedBytes; cmds = f.Commands; if (f.LaidOut) laidOut++; damagePx = f.DamagePixels;
    }
    Console.WriteLine($"\n  spinner-frame breakdown (avg of {N}; {cmds} commands, laid out on {laidOut} of {N}):");
    Console.WriteLine($"    pre-paint (layout or its skip) {layout / N,7:F3} ms   paint list {paint / N,7:F3} ms   diff {diff / N,7:F3} ms   raster {raster / N,7:F3} ms   {bytes / 1024.0 / N,7:F1} KB   damage {damagePx} px");
}

// Break the rebuild into phases to see what to optimise. The hook is called as each phase ENDS,
// so the bytes allocated since the previous call are that phase's — measured here rather than in
// the engine, which would otherwise read the allocation counter on every rebuild for nobody.
var phases = new Dictionary<string, (double Ms, long Bytes)>();
var count = 0;
var phaseMark = 0L;
CupriDocument.ProfileHook = (name, ms) =>
{
    var now = GC.GetAllocatedBytesForCurrentThread();
    var (m, b) = phases.GetValueOrDefault(name);
    phases[name] = (m + ms, b + now - phaseMark);
    if (name == "style+tree") count++;
    phaseMark = GC.GetAllocatedBytesForCurrentThread();
};
for (var i = 0; i < N; i++) { phaseMark = GC.GetAllocatedBytesForCurrentThread(); doc.Refresh(); }
CupriDocument.ProfileHook = null;
Console.WriteLine($"\n  Rebuild phase breakdown (avg of {count}):");
foreach (var (name, (ms, bytes)) in phases.OrderByDescending(p => p.Value.Bytes))
    Console.WriteLine($"    {name,-20}: {ms / count,7:F3} ms {bytes / 1024.0 / count,9:F1} KB");

if (jsonPath is not null)
{
    var sb = new StringBuilder("{\n");
    sb.Append(CultureInfo.InvariantCulture, $"  \"commands\": {commands},\n  \"scenarios\": {{\n");
    for (var i = 0; i < rows.Count; i++)
        sb.Append(CultureInfo.InvariantCulture,
            $"    \"{rows[i].Name}\": {{ \"ms\": {rows[i].Ms:F4}, \"kb\": {rows[i].Kb:F2} }}{(i < rows.Count - 1 ? "," : "")}\n");
    sb.Append("  }\n}\n");
    File.WriteAllText(jsonPath, sb.ToString());
}

// Allocation budgets, in KB per op. Bytes allocated do not depend on how busy the machine is, so
// unlike a millisecond threshold these can fail a build honestly. Each is the measured figure plus
// headroom — a ceiling that catches a regression, not a target. Lower them as the work lands.
if (budget)
{
    // Measured on the commit that set them (KB): see the table this prints. Before any of that
    // work the frames were 599, the pointer move 1110 and the refresh 3421.
    var budgets = new Dictionary<string, double>
    {
        ["idle-incremental"] = 1,     // nothing changed: nothing allocated
        ["spinner-frame"] = 80,       // a paint-only animation frame must not lay out or rebuild
        ["spinner-full"] = 120,
        ["fling-frame"] = 120,        // nor a list coasting after a flick
        ["render-full"] = 120,
        ["pointer-move"] = 200,       // a restyle in place, sharing cached styles
        ["refresh"] = 350,            // what did not change is kept, expanded components, render nodes and all
        ["refresh-one-value"] = 380,  // one changed value costs the units it is in, not the page
        ["refresh+render"] = 750,
        ["list-one-row"] = 400,       // one row made, 149 moved, their render nodes recycled
        ["list-insert-row"] = 400,    // found by what a row binds, not by where it is
        ["list-row+render"] = 420,    // …and the frame after it skips the rows that kept their layout (726 before)
        ["tick-unchanged"] = 16,      // a refresh that changed nothing makes nothing
        ["tick-one-text"] = 60,       // one text written in place, its box laid out alone (465 before)
    };
    var failed = false;
    foreach (var (name, _, kb, _) in rows)
    {
        if (!budgets.TryGetValue(name, out var max) || kb <= max) continue;
        Console.Error.WriteLine($"OVER BUDGET: {name} allocated {kb:F1} KB per op, budget {max:F0} KB");
        failed = true;
    }
    if (failed) return 1;
    Console.WriteLine("\n  Allocation budgets: ok");
}
return 0;

sealed class InboxRow
{
    public string Name { get; set; } = "";
    public int Count { get; set; }
}

sealed class Inbox
{
    public string Title { get; set; } = "Inbox";
    public List<InboxRow> Rows { get; set; } =
        [.. Enumerable.Range(0, 150).Select(i => new InboxRow { Name = $"Thread {i}", Count = i % 9 })];
}
