# CupriFace Toolbox

The **Toolbox** is the first‑party library of `cupri-*` custom elements plus the small API a
developer uses to bind them to a C# model. This document explains the mental model, how to wire an
app up, how binding/interaction/styling work, and gives a reference entry for every element.

> CupriFace renders your UI to a pixel buffer with Skia — there is **no HTML DOM at runtime and no
> browser widgets**. You author markup + CSS + a model; the engine parses it once, expands the
> `cupri-*` elements into themed primitive subtrees, lays them out, and paints. The *same* app runs
> on a desktop window (GL/SDL) or in the browser (WASM → `<canvas>`). See [DESIGN.md](DESIGN.md).

---


## Checking a document while you build it

The engine is forgiving at run time on purpose — an unsupported CSS property is ignored, an element
it has no primitive for lays out and then stays empty — so a stylesheet written for a browser cannot
crash your app. The cost is that a mistake looks exactly like a layout you have not finished:
nothing throws, nothing logs, the box is just blank.

**From the command line — and instead of a browser.** A browser preview shows what Chrome does with
the markup, which is not what the engine does. The `cupri` tool renders through the engine:

```bash
dotnet tool install -g CupriFace.Tool
cupri preview Assets/App.html --model sample.json    # App.css beside it is picked up
```

It writes `App.preview.png` — the page at a desktop and a phone size, side by side — and prints the
doctor's findings below in compiler format (`App.html(14): error CF0060: …`), which an editor's
problem matcher lists. The model is JSON shaped like the app's model: `{{Name}}`, `data-repeat`
over arrays and two-way controls all bind to it, and the doctor checks bindings against its keys.
`--sizes desktop,phone,small-phone` or `1280x800`, `--outlines` to draw every box, `--tree` for the
laid-out boxes with coordinates, `--sweep` to check every bool flag on and off, and
`cupri check …` for the findings alone, exiting 1 on an error — for CI. `cupri preview --app
bin/Debug/net10.0/MyApp.dll [--type MyApp]` previews a BUILT app instead — its own markup, C# model,
components and `Configure` — and `--sizes app` is the size its window opens at. `cupri skill` installs a
skill that teaches coding agents all of this, into the project's `.claude/skills`.

A model written as something other than C# properties — JSON, a dictionary — implements
`IBindableShape` (its list of names) as well as `IBindableAccessor`, and CF0060 checks it by value.

`CupriDoctor` turns that silence into a list:

```csharp
using CupriFace.Diagnostics;

var report = CupriDoctor.Check(app.Html, app.Css, app.Components);
if (!report.IsClean) Console.WriteLine(report);
```

```
7 findings (4 error, 3 warning, 0 info)
  error CF0010 (line 2): <div> is never closed — the </body> on line 11 closes its parent first.  -> Add </div> before that.
  error CF0030 (line 4): <img> is not something the engine draws — it lays out, and then stays empty.  -> Use <cupri-image src="..."> — the engine has no raw <img> primitive.
  error CF0020 (line 5): <cupri-slidr> is not a registered component, so it renders nothing.  -> Did you mean <cupri-slider>?
  warning CF0050 (line 1): CSS property 'float' is not supported and was ignored.  -> Use flexbox (display:flex) — there is no float layout.
```

| Code | Finds |
|---|---|
| `CF0001` | The document could not be built at all |
| `CF0010` / `CF0011` | A tag never closed, or a close that matches nothing — reported at the line it *opened* on |
| `CF0020` | A `cupri-*` tag (or one under a registered library's prefix) nothing registered, with a "did you mean" for near misses; any other custom-element tag nothing handles is a note |
| `CF0022` | A tag registered twice through `Register`, the second silently winning — use `Replace` if it is meant |
| `CF0021` | A control that can never open — `<cupri-select>` and friends keep open state in the model, and without an `open` binding the trigger is inert while still reporting the click as handled |
| `CF0030` | `<img>`, `<video>`, `<svg>`, `<canvas>`, `<iframe>` and friends, each pointed at what to use here |
| `CF0031` | Anything else in your markup that produced no render output |
| `CF0040` / `CF0041` | `<script>` and `onclick=` — there is no JavaScript engine |
| `CF0042` | A `<button>` or `role="button"` element that nothing answers. A click walks up the document until something takes it — an `OnClick` selector, an `OnAction` attribute, a built-in `data-*` hook, a link — and here nothing does, so the button is inert, and because a Tab stop is a control something answers, the keyboard skips it too. The usual cause is an `OnClick` selector that no longer matches the markup. Runs only when the document has some click wiring (through `configure`, or `cupri check --app`), since markup without its app makes every button look dead. Disabled buttons and anything inside a `cupri-*` control are not reported |
| `CF0050` / `CF0051` | A CSS property, or a function like `repeating-linear-gradient()`, that is silently ignored |
| `CF0052` | An `@import` — stepped over rather than fetched, so the stylesheet it names (usually a web font) never loads |
| `CF0054` | A `shader()` that will not run: its `@shader` block did not compile (the compiler's message is quoted), or its name refers to nothing — the element then paints as though it were not written |
| `CF0060` | A `{{path}}` that names nothing on the model — it renders as empty text, which is indistinguishable from data you have not loaded yet. **Also a compiler warning**, at the line and column in the `.html` — see §3 "Build-time binding checks" |
| `CF0070` | Contents that do not fit a fixed-height box. They do not clip (`overflow: visible` is the CSS default) — they paint over whatever follows, which reads as a z-order bug rather than a height that is too small |
| `CF0071` | A box that laid out with no area at all while holding visible content |
| `CF0074` | Two rounded, filled boxes sitting flush against each other with nothing between them — a margin nobody set, so the two curves collide and the pair reads as one broken shape. Only the corners on the seam are examined and both sides must be curved, which is why a card header above a card body (square where they meet, flush by design) stays silent. Overlap is left alone too: a stack of round avatars pulled together is a design, and only a gap of exactly zero means "unset". A box that is not painted where it was laid out is skipped as well — `opacity: 0` on it or any ancestor, or a `transform` on the box itself — because its layout-box adjacency says nothing about the pixels. Info, not a warning — the layout works, it reads badly |
| `CF0073` | Repeated controls that disagree on their CROSS-axis size: a column is checked on widths, a row on heights. A state-dependent label ("Connect" vs "Configure") makes one button wider so it juts out of a flush column; a description that wraps makes one card taller so it drops below its row. Every box is individually correct, which is why nothing else catches it — the SET is wrong. Controls only (bare text of differing lengths is not a defect), and a column must be built from sibling rows: a stack of chips or nav links sharing one parent is ragged by nature and stays silent. A GRID of controls built as rows ("Previous / Next", "Back to browsing / Pop out") is split the way a reader sees it: the k-th control of each row is a column, provided every row has the same number of them, and each row is a row. Its fix suggests one `display:grid` for a set of buttons |
| `CF0079` | A `:hover` or `:focus` rule that changes a box's size, so pointing at one control (or Tabbing onto it) moves the ones around it — a border that grows, a bolder label, more padding. Each layout is fine on its own, which is why no other check sees it: this lays the page out at rest, then hovers one element of each kind (tag, classes, parent) that the page's own `:hover` rules watch, then Tabs through every control when there is a `:focus` rule, runs transitions to their end, and compares every box. The hovered or focused element may change inside itself; anything else that moves by a pixel or more is the finding, which names the rule and its declarations. Something that moves with nothing touched (a looping animation) is measured first and left out. The same pass re-runs CF0090 in each hover state and stamps a new finding with it. Skipped entirely when the page has no state rules; only in the string-based check, since on a live document it would move the user's pointer and focus. `:active` is not driven — a press that is released is a click, and a click runs handlers |
| `CF0090` | Text whose colour is too close to its background to read, measured against WCAG AA (4.5:1, or 3:1 once the text is large). Reported once per colour pair with a working replacement colour. It stays silent wherever the background is not exactly computable — behind a gradient or an image, or under a faded ancestor — and inside a `cupri-*` control, because a caller cannot restyle what one expands into |
| `CF0072` | Contents that run off the SIDE, past the viewport or past a box that clips them — content nobody can reach, with nothing on screen to say it exists. This is how a desktop layout fails on a phone: width is not height, so the overflowing box is usually one that was never given a width at all. A box with `overflow:scroll` is exempt — it can be dragged to |
| `CF0076` | A positioned box — a popup, tooltip, popover, badge or toast — that lies partly outside the viewport, where nothing can scroll it into view. The overflow checks ask whether a box's CONTENTS fit it; a menu popup laid out 509px wide at x=4 in a 412px viewport passes both and is simply placed where 101px of it does not exist. The engine clamps an anchored popup's position to the viewport but cannot shrink it, so the fix is `max-width` (or wrapping text) on the popup. Out-of-flow boxes only: a `fixed` one is judged on every side, an `absolute` one sideways and above, because below the viewport may be further down a page the user can scroll. Anything inside a scrolling ancestor is exempt on that axis |
| `CF0077` | A rounded box sitting flush against the edge of the box that holds it, or of the screen, with nothing between its curved corners and that straight edge — the padding nobody set. The same collision CF0074 reports between siblings, one level out. The edge is the nearest container with a fill or a border (flush with a transparent wrapper touches nothing anyone sees); with none, it is the viewport's left, right and top, plus its bottom for a `position:fixed` box. BOTH corners on the touching side must be rounded, which is what lets a bottom sheet rounded only on top run edge to edge. A corner that sits in the container's matching corner with the container's own radius is a fit — how a card header is built — and does not count. Flush means zero, and it is info, both exactly as CF0074 |
| `CF0078` | A wrapping flex row (`flex-wrap:wrap`) whose lines touch: an item on one line flush under an item on the line above, both painting a box, with no `row-gap`. `column-gap` spaces the items along a line and only `row-gap` spaces the lines — the `gap` shorthand sets both — so a row written with `column-gap` looks finished until it wraps on a phone. Lines are found by geometry, which is why neither CF0073 nor CF0074 sees this. A warning when the row has a column gap but no row gap (the lines were forgotten); info when it has no gap at all (perhaps a deliberate tight grid). One finding per row |
| `CF0075` | Contents that spill out of their own box and over a SIBLING — the two paint on top of each other. A flex card shrunk below the one long token in it (a URL, a hash, "Disconnecting…") runs that token under the next card; a `white-space:nowrap` title paints through the buttons beside it. Neither reaches the viewport edge, so `CF0072` is silent, and this is what a desktop row looks like the first time it meets a phone. Spill, not overlap: only the part of a box's painted extent OUTSIDE its border box is compared with its siblings, so a stack of avatars pulled together with a negative margin stays silent. A clipped or scrolling box paints nothing outside itself; a pinned-height box running out of the bottom is `CF0070`, not this |
| `CF0080` | Characters no installed font can draw, which paint as empty `.notdef` boxes. A property of the machine, not the document — hence a warning. **Under-reports on macOS**, whose LastResort face matches every codepoint: trust a finding, never its absence |

**Pass the model if the document has one.** `CF0060` and the box checks need it and are skipped
without it, and those catch the quietest failures of the lot:

```csharp
var report = CupriDoctor.Check(app.Html, app.Css, model: app.Model);
```

**Pass several viewports if the layout is meant to change shape.** The same document at a desktop
and a phone, with each finding stamped with the sizes it appears at — "fine on the desktop, broken
on the phone" is one report rather than two to diff by eye:

```csharp
var report = CupriDoctor.Check(app.Html, app.Css, CupriDoctor.DesktopAndPhone, model: app.Model);
// warning CF0072 (line 12) [at 412x915 only]: <div class='chrome'> is 412px wide but its contents need 556px …
```

A finding that holds at every size carries no stamp. `DesktopTabletAndPhones` adds 768x1024 and
360x640; any list of `(width, height)` works. `DeviceSheet.Render(doc, viewports)` is the picture
of the same thing — every size side by side in one image, each box outlined, so an overlap shows
as two rectangles crossing.

**Check the states a document gets INTO, not only the one it starts in.** A fresh document has
every menu closed, nothing focused and no handler run, which is the state a layout is least
likely to be wrong in. Three more entry points:

```csharp
CupriDoctor.Check(doc);                       // THIS document, in the state it is in (mid-session, from a debugger)
CupriDoctor.Sweep(html, css, components, model, configure, viewports, options);
InteractionCrawl.Click(app.CreateDocument, 412, 915);
```

`Check(doc)` reads the template, stylesheet, model and component library off a live document and
lays it out one frame at its current viewport (or a size you give), so it comes back as it was —
scroll, focus and open overlays survive a rebuild as they always do. Call it on the document's
thread, or through `doc.Post` from another.

`Sweep` finds the flags in the markup — every `{{path}}` that is a writable bool on the model,
which is what `open="{{Flag}}"` and `display:{{Flag}}` are bound to — and checks the document
with each flipped alone, all together, and every pair, then Tabs through every control and checks
with the focus on each. Findings present as it loads are plain; the rest carry their state:
`[with DialogOpen, DrawerOpen]`, `[focus on "Save"]`. The model is flipped in place and put back.
`SweepOptions` names the flags, switches pairs or focus off, and caps the checks (pairs are
dropped first); `CupriDoctor.DiscoverFlags(html, model)` is the list it would flip, worth
asserting before trusting a sweep that reports nothing — an anonymous model has read-only
properties and discovers none.

`InteractionCrawl.Click` reaches what no flag names: a click HANDLER's state. It clicks every
focusable control at the centre of its accessible bounds, each on a fresh document from the app's
own factory so the handlers are the real ones, and checks after each — stamped
`[after clicking "Show details"]`. One level deep by design: the first click from a fresh document
is where the first-time failures are, and two levels is the square. `CrawlOptions` filters by
name and caps the clicks.

`DoctorReport.Checks` is how many documents were laid out for the report: 1 for a check, states
times viewports for a sweep, clicks plus one for a crawl. About a fifth of a second each.

`report.IsClean` and `report.HasErrors` are the one-line answers, so this drops into a unit test:

```csharp
[Fact] public void MarkupIsSound() =>
    Assert.False(CupriDoctor.Check(new MyApp().Html, new MyApp().Css).HasErrors);
```

**It reads the engine rather than describing it.** Unrendered elements come from diffing the real
render tree, unknown components from the real `ComponentRegistry`, and unsupported CSS from the real
`StyleResolver` reporting what it threw away — so adding an element or a property to the engine stops
the checker complaining about it, with no list to update. A checker with false positives gets turned
off, and a turned-off checker finds nothing.

---

## Dev tools: hot reload and the F12 inspector

A **Debug build of a desktop app** (`DesktopHost.Run`) comes with three things, and a Release build
with none of them:

- **Hot reload of markup and styles.** Save `Assets/App.html` or `App.css` and the running window
  reloads it — the model, everything the user typed, focus, scroll and zoom all survive, because a
  document is rebuilt from template + model on every interaction anyway; only the template changes.
  An embedded asset is traced back to its project folder (CupriFace.Resources.targets stamps it into
  a Debug build) and read from disk from then on; a `CupriSource.File` is watched where it is.
  Markup that fails to build is rejected and the previous source kept.
- **C# hot reload re-reads the markup too.** Under the debugger (C# Dev Kit) or `dotnet watch`, an
  edit to C# is applied by the runtime, and the engine then re-reads `CupriApp.Html`/`Css` — so
  markup written as a C# string, or an app that builds its markup in code, reloads the same way.
- **The doctor on every save.** Each reload runs `CupriDoctor.Check(doc)` on the live document and
  prints what it finds in the compiler's format:

  ```
  [CupriFace] Doctor: checking.
  C:\src\MyApp\Assets\App.html(14): error CF0060: {{Enviroment}} does not name anything on Model, …
  [CupriFace] Doctor: 1 error.
  ```

  VS Code's Problems panel picks those up with a background problem matcher — the `watch-viewer`
  task in this repo's `.vscode/tasks.json` is a working one to copy — and a click goes to the line.

**F12 docks the inspector** beside the app, which is laid out in the width that is left (so a
`@media` breakpoint can be watched firing as the panel opens):

| Part | What it gives you |
|---|---|
| Elements | The live render tree, `div#id.class` and its size per row; empty and overflowing boxes flagged. Arrow keys walk it once the panel has been clicked; hovering a row highlights the element. |
| Pick | Click it, then click anything in the app: that element is selected and revealed in the tree. Escape cancels. |
| Selected | The box model (margin, border, padding — also tinted over the app), computed values, the matched rules most specific first, `{{bindings}}`, attributes, and the line it was written on with **Open in editor**. |
| Problems | The doctor's findings from the last reload; click one to open its line. |
| Outlines / Reload | `doc.DebugOverlay` on and off; reload and re-check now. |
| Edit | On the selected element: **Edit as HTML**, **Insert after**, **Insert inside**, **Copy**, **Delete**. With the panel clicked, the keyboard is the panel's: Delete removes the element, Enter edits it, Ctrl+C / Ctrl+X copy and cut its HTML, Ctrl+V pastes HTML after it, Ctrl+Z undoes, Ctrl+S applies the editor (or saves). |
| Performance (tab) | What each frame of the app cost — a bar per frame against the 60 fps line, frame time avg / p95 / max over two seconds, how many were over budget, layout / paint / diff / raster — and what the last rebuild cost, stage by stage, slowest first. Recorded per document and only while the tab is showing. The host's own presentation (swap, texture upload) is not included, and an idle app draws nothing: an empty chart means nothing changed. |
| Pop out / Dock | Move the panel into a window of its own beside the app, and back. The app gets its full width back while it is out. Closing that window closes the dev tools; the next F12 opens it popped out again, the way it was left. |

*Open in editor* uses `vscode://file/{path}:{line}`. For another editor set `CUPRIFACE_EDITOR_URI`
(`cursor://file/{path}:{line}`, `vscode-insiders://…`). `CUPRIFACE_DEVTOOLS=open` starts with the
panel docked, `=popout` in its own window. With `CUPRIFACE_FRAME_DUMP=out.png` the popped-out
window dumps its pixels to `out.devtools.png`.

**Moving the shortcut.** The dev tools see their key before the app does, so an app that wants F12
for itself while being developed moves them — modifiers must match exactly, so plain F12 then
reaches the app — or returns null to keep every key:

```csharp
public override KeyChord? DevToolsShortcut => new(EditKey.F12, KeyMods.Ctrl | KeyMods.Shift);
```

**On, off, and AOT.** The switch is `CupriFace.DevTools.IsSupported`, a feature switch set from the
APP's configuration by CupriFace.Shell's build targets: true in Debug, false otherwise. With it false,
a trimmed or NativeAOT publish removes the inspector, the file watcher and the asset redirect
entirely — there is nothing in the binary to find or switch back on. `<CupriDevTools>true</CupriDevTools>`
or `false` in the app's project decides it yourself. C# hot reload never applies to an AOT build in
the first place (there is no JIT to patch); HTML/CSS reload would, if you turned the switch on there.

**Editing is to the markup, as text.** The document is rebuilt from its template on every
interaction, so an edit to the live elements would last one click. Every template element is tagged
with where it was written; the selected element is traced back to that span, the TEXT is spliced —
indentation, comments and line endings as written — and swapped in with `ReplaceSource`, so the model,
focus and scroll survive. Two consequences worth knowing: a `data-repeat` row is one element in the
template, so editing any copy edits them all; and the inside of a component is generated, so selecting
it edits the component's own tag (the panel says which).

**Edits are live until saved.** **Save to file** writes the markup back over the app's `.html` — and
refuses unless that file still holds exactly the text the edits started from, which covers both a
file changed on disk since and an app that builds its markup in code. Hot reload then sees the write
and finds nothing to do. Undo steps back through unsaved edits; a reload from disk discards them.

What it does not do yet: edit a style in the panel (edit the file — the reload is the loop), reload
images, or run in the browser and Android hosts, whose apps get none of this.

---

## 1. Mental model

Three inputs, one output:

| Input | What it is |
|-------|------------|
| **HTML** | A string of markup using plain tags (`div`, `span`, …) and `cupri-*` elements. |
| **CSS**  | A string of styles. A practical subset of CSS: classes, descendant/child selectors, `:hover`‑style state via `[data-hover]`, `@media (width)`, CSS variables. |
| **Model** | Any C# object. `{{Property}}` in markup reads it; interactive controls write back to it. |

The engine turns these into a render tree (`RenderNode`) and paints it. Input events
(`DispatchClick`, `DispatchKey`, …) mutate the model and re‑bind. That's the whole loop.

---

## 2. Quick start

### 2a. Directly with `CupriDocument`

```csharp
using CupriFace;
using CupriFace.Binding;
using CupriFace.Components;

// 1) A model. Mark it [CupriBindable] + partial so binding is reflection-free (AOT/trim-safe).
[CupriBindable]
sealed partial class Settings
{
    public string Name { get; set; } = "Ada";
    public int Volume { get; set; } = 60;
    public bool DarkMode { get; set; }
}

var model = new Settings();

const string html = """
  <body>
    <div class="row"><span class="lbl">Name</span>
      <cupri-textfield value="{{Name}}" placeholder="Your name…"></cupri-textfield></div>
    <div class="row"><span class="lbl">Volume</span>
      <cupri-slider min="0" max="100" value="{{Volume}}"></cupri-slider><span>{{Volume}}</span></div>
    <div class="row"><span class="lbl">Dark mode</span>
      <cupri-switch checked="{{DarkMode}}"></cupri-switch></div>
    <cupri-button class="save">Save</cupri-button>
  </body>
  """;

const string css = ".row{display:flex;align-items:center;gap:12px;margin:10px;} .lbl{width:90px;}";

using var doc = CupriDocument.Load(html, css)
    .UseComponents(ComponentRegistry.Default())   // the Toolbox
    .Bind(model);                                 // two-way binding to `model`

doc.OnClick(".save", _ => Console.WriteLine($"Saved {model.Name}, vol={model.Volume}"));
```

`CupriDocument` is the fluent core:

| Member | Purpose |
|--------|---------|
| `CupriDocument.Load(html, css?)` | Parse markup + optional stylesheet. |
| `.UseComponents(registry)` | Register the `cupri-*` library (use `ComponentRegistry.Default()`). |
| `.Bind(model)` | Bind a model for `{{…}}` and two‑way controls. |
| `.OnClick(selector, handler)` | Register a click handler matched by CSS selector (bubbles target→root). Handler gets a `CupriPointerEvent`. |
| `.OnShortcut(mods, key, handler)` | Register a keyboard shortcut, e.g. `OnShortcut(KeyMods.Ctrl, "k", OpenPalette)` (Cmd maps to Ctrl). A Ctrl/Cmd chord fires anywhere; a plain‑key one only when no field is focused. The Web/Viewer hosts forward Ctrl/Cmd + letter. |
| `.OnAction("data-…", handler)` | Register a **custom interaction primitive**: when a clicked/keyboard‑activated element carries that `data-*` attribute, the handler runs (`CupriActionEvent` = element, value, model, x/y); return true to consume. Extends the built‑in `data-*` vocabulary without an engine change. |
| `.OnContext("data-…", handler)` | The same shape for the moment a **context menu opens**: when the right-click (or long-press) landed on an element carrying that `data-*` attribute, the handler runs with the same `CupriActionEvent`, so a menu item chosen afterwards can act on the row that was actually clicked. Name the row in the attribute — `data-msg="{{Id}}"` — and read `e.Value`: `e.Model` is the root model, as it is for `OnAction`. `.LastContext` exposes the point and hit node for apps that would rather `HitTest` themselves. |
| `.Refresh()` | Re‑bind + rebuild (call after you mutate the model from code). |
| `.Render(canvas, w, h)` | Paint into an `SKCanvas` (a full, stateless repaint). |
| `.RenderIncremental(canvas, w, h, bg)` | Damage‑tracked repaint for a host whose canvas **retains** its pixels between frames: diffs against the last presented frame, repaints only the changed rectangle, and returns it — or `null` when the frame is identical (skip presenting entirely). First call / size change = full. The desktop software window and the WASM host use this; pair it with the `Dispatch*` return values for render‑on‑demand. |
| `.RenderToImage(w, h, clear?)` | Convenience CPU raster to an `SKImage` (headless/tests). |
| `.DumpTree(maxDepth?, includeText?)` | The laid‑out tree as indented text — tag, class, **absolute** position and size, with overflowing and zero‑area boxes flagged inline. What an image cannot tell you: a blank rectangle has many causes, `312x0` has one. Greppable, diffable, assertable; the coordinates are the ones to pass to `DispatchClick`. Call it after a render. |
| `.RenderToPixels(w, h, clear?, straightAlpha?)` | CPU raster to an RGBA8888 `byte[]` — the canonical "embed me in another surface" call (HTML canvas, a game texture). `clear` defaults to **transparent**; set `straightAlpha` for consumers wanting non‑premultiplied alpha (HTML `ImageData`, Unity `RGBA32`). |
| `.DispatchClick/DispatchPointerMove/DispatchPointerUp/DispatchWheel/DispatchKey(...)` | Feed input. Each returns whether anything changed (drives render‑on‑demand). |
| `.DispatchTap(x, y, clicks?)` | A click **from a finger**: `DispatchClick` with touch adjustment — a tap that lands near, but not on, an interactive element within `.TouchAdjustRadius` (default 12 logical px, 0 disables) is moved onto it, to the nearest point inside its box. Never away from something already under the finger, never onto a disabled control, never through an overlay covering the target. Hosts call this for taps and `DispatchClick` for mouse buttons; the engine cannot tell them apart from coordinates and must not guess. |
| `.DispatchContextMenu(x, y)` | Right‑click: opens a Cut/Copy/Paste/Select‑all menu if `(x,y)` is over a text field. Items raise `ContextRequested`; the host performs the clipboard op. Wired for you by `DesktopHost` and the WASM host. |
| `.Root` | The root `RenderNode` (layout boxes via `HitTesting.AbsoluteBox`). |

### 2b. As a portable `CupriApp` (recommended for real apps)

Subclass `CupriApp` and you get a definition with **no windowing dependency** — the desktop and web
hosts both consume it:

```csharp
public sealed class MyApp : CupriApp
{
    private readonly Settings _model = new();

    public override string Html => "...";
    public override string Css  => "...";
    public override string Title => "My App";
    public override object? Model => _model;

    // Optional: register click/behaviour handlers once the doc is built.
    public override void Configure(CupriDocument doc) => doc.OnClick(".save", _ => Save());

    // Optional: re-bind on a timer for values that drift (e.g. live diagnostics). 0 = never.
    public override double RefreshIntervalSeconds => 0;

    // Optional: let the desktop and browser hosts stop their frame loop while nothing is happening.
    // public override bool SleepWhenIdle => true;

    // Optional: control how the logical viewport maps into the window (scaling — see §7).
    // public override PresentInfo Present(float w, float h) => ...;
}
```

Run it on the **desktop** ([`DesktopHost`](src/CupriFace.Shell/DesktopHost.cs) tries GL, falls back
to the SDL software window):

```csharp
CupriFace.Shell.DesktopHost.Run(new MyApp());
```

Run it on the **web**: compile the same class against the WASM host in
[`samples/WebWasm`](samples/WebWasm/) — the thin JS glue blits the engine's pixels to a `<canvas>`
and forwards input. "Exporting to a website" is just recompiling the app against the web host.

Run it on **Android** (`dotnet workload install android` first): reference
[`CupriFace.Android`](src/CupriFace.Android/) from a `net10.0-android` or `net11.0-android` project
(the latter builds against API 37 and needs JDK 21) and subclass
[`CupriActivity`](src/CupriFace.Android/CupriActivity.cs):

```csharp
[Activity(MainLauncher = true)]
public sealed class MainActivity : CupriActivity
{
    protected override CupriApp CreateApp() => new MyApp();
}
```

That's the whole app — the host brings the GL surface, touch gestures (tap/fling/long-press),
the soft keyboard with real IME composition, and the TalkBack bridge. Logical px are Android dp,
so `@media (max-width: …)` phone layouts fire naturally. The runtime is CoreCLR by default (the
package pins it — see [`samples/AndroidProbe/MONO-CRASH.md`](samples/AndroidProbe/MONO-CRASH.md)
for why); [`samples/AndroidViewer`](samples/AndroidViewer/) is the worked example, running the
phone-first `MobileApp` with the desktop Showcase reachable from its About page.

### 2c. Transparent overlays & floating HUDs

Three opt‑in flags on `CupriApp` turn an ordinary window into an overlay that composites over whatever
is behind it — the desktop, a game, or an HTML page — with **no OS‑specific code** (they map to portable
Silk.NET/GLFW window traits):

| Flag | Effect |
|------|--------|
| `Transparent` | Clears to fully transparent instead of `Background`, so wherever the markup doesn't paint stays see‑through. |
| `Frameless` | Borderless window — no title bar or chrome (HUDs, custom windows). |
| `TopMost` | Always‑on‑top. |

```csharp
public override bool Transparent => true;
public override bool Frameless   => true;
public override bool TopMost     => true;
```

- **Desktop:** the GL host opens a transparent framebuffer and clears transparent; premultiplied output
  is exactly what OS compositors expect, so there's no conversion. Transparency needs a compositing
  window manager (universal on Windows 8+/macOS/modern Linux) and degrades to an opaque window where
  none is present — the host environment's concern. The SDL software fallback is opaque, but still
  honours `Frameless`/`TopMost`. See [`samples/TransparentHud`](samples/TransparentHud/).
- **Web:** the canvas clears transparent and presents **straight** (non‑premultiplied) alpha for
  `putImageData`; the JS glue makes the canvas an overlay and passes pointer events **through** wherever
  nothing is drawn.
- **Embedding elsewhere** (a game texture, another render target): use
  [`RenderToPixels`](#) — `straightAlpha: true` for HTML/Unity‑style straight alpha, `false` (premul)
  for OS compositors.

---

## 2.1 Loading markup, styles & assets

Inline strings are fine for a snippet, but real apps author markup/styles (and later images/media)
as **files** and load them through a `CupriSource`, which carries a `ResourceTrust`. There are three
origins:

| Source | Trust | Use it for |
|--------|-------|-----------|
| `CupriSource.Embedded(assembly, "Assets/App.html")` / `Embedded<T>(…)` | **Embedded** — **preferred** | Anything you ship. Compiled into the binary: no IO, no network, tamper‑resistant, resolves identically on desktop and WASM. |
| `CupriSource.File(path)` | **LocalFile** | Loading from disk at runtime (dev, plugins). Reads whatever is at `path` — validate it if the path is untrusted (traversal/TOCTOU). |
| `CupriSource.Url(uri, options?)` | **Remote** | Remote‑hosted UI. The **most dangerous** — see below. |
| `CupriSource.Text(literal)` | Embedded | An in‑memory string escape hatch. |

CupriFace runs **no JavaScript**, so even untrusted markup can't execute code — but it can still drive
bindings, pull sub‑resources (future `url()`), and exhaust memory, so non‑embedded origins surface
their risk. `CupriSource.Url` defaults are strict and loosening them is explicit:
`RequireHttps=true`, `MaxBytes` cap, `Timeout`, `FollowRedirects=false`, optional `AllowedHosts`;
a tripped guard throws `CupriResourceException`.

### The recommended pattern — embedded, but editable

Author files under an **`Assets/`** folder (real `.html`/`.css`, full IDE tooling). **From the
CupriFace package that is all there is to it** — the package embeds everything under `Assets/` and
generates the `Assets` class (set `<CupriFaceAssets>false</CupriFaceAssets>` if your `Assets/` folder
belongs to something else). Inside this repository, where a ProjectReference does not carry the
package's build files, import the resource pipeline and the generator in the `.csproj`:

```xml
<ItemGroup>
  <ProjectReference Include="…/src/CupriFace.Resources.Gen/CupriFace.Resources.Gen.csproj"
                    OutputItemType="Analyzer" ReferenceOutputAssembly="false" />
</ItemGroup>
<Import Project="…/src/CupriFace.Resources.targets" />   <!-- embeds Assets/** at compile time -->
```

The generator emits a **strongly‑typed `Assets` class** from those files, so a rename or a typo is a
**compile error**, not a runtime surprise. Your app just points its sources at them:

```csharp
public sealed class MyApp : CupriApp
{
    protected override CupriSource MarkupSource => Assets.MyApp.Html;   // Assets/MyApp.html
    protected override CupriSource StyleSource  => Assets.MyApp.Css;    // Assets/MyApp.css
}
```

`CupriApp.Html`/`Css` default to reading these sources (override either the sources or the strings).
For a one‑off you can skip the generator with the `EmbeddedAsset("Assets/MyApp.html")` helper. This
same `CupriSource` (via `ReadBytes()`) is how images, fonts and media load — see
[ROADMAP.md](ROADMAP.md). `samples/DemoApp` is the worked example.

---

## 3. Data binding

### Interpolation vs. two‑way

- **`{{Path}}` anywhere in text or in a *mixed* attribute value** → one‑way interpolation (read the
  model, substitute the value).
- **An attribute whose *entire* value is `{{Path}}`** → **two‑way**. The engine substitutes the
  value *and* records a `data-bind-<attr>` hook, so user interaction writes back to `model.Path`.

```html
<cupri-slider value="{{Volume}}"></cupri-slider>   <!-- two-way: dragging sets model.Volume -->
<span>Volume is {{Volume}}%</span>                 <!-- one-way: text interpolation only -->
```

The attribute that is two‑way differs per control (it's called out in the reference below):
`value`, `checked`, `group`, or `open`.

### `[CupriBindable]` models

Mark model types `[CupriBindable]` and `partial`. A source generator emits an `IBindableAccessor`
(get/set by name) so binding uses **zero reflection** — this is what keeps two‑way write‑back working
in trimmed/AOT (published web) builds. Types without the attribute still bind via a reflection
fallback, which is **not** AOT‑safe. Value coercion (`"60"` → `int`, etc.) is handled for you.

### Updating from code

Mutating the model in a click handler and returning re‑binds automatically. If you mutate the model
outside of an input dispatch (e.g. a background timer), call `doc.Refresh()` (or set
`RefreshIntervalSeconds` on your `CupriApp`).

### Build-time binding checks (CF0060)

A misspelt binding resolves to null and renders as empty text — on screen it is a model with no data
yet. The doctor finds it when you run it; **the compiler finds it on every build.** An analyzer in
the CupriFace package checks every `{{Path}}` and every `data-repeat` in an app's markup against the
C# model, and reports one that names nothing where it is written:

```
Assets\ShowcaseApp.html(12,25): warning CF0060: {{NavComponnets}} does not name anything on ShowcaseModel,
    so it renders as empty text. Did you mean {{NavComponents}}?
```

Double-click it and the editor opens the `.html` at that column. Markup written in C# (an `Html`
override, a `const`, a string passed to `CupriDocument.Load`) is reported inside the string literal.

**How it finds the model.** Nothing to configure for the usual shapes:

- a `CupriApp` — whatever its `Html` returns, or failing that its `MarkupSource` (`Assets.App.Html`,
  `EmbeddedAsset("Assets/App.html")`, a constant string), bound to the **static type** of what
  `Model` returns, so `public override object Model => _model;` checks against `_model`'s field type;
- `CupriDocument.Load(markup, …).Bind(model)`, chained, or through one local that nothing reassigns.

Anything else — markup loaded in one place and bound in another, a host that is not a `CupriApp` —
names its markup on the model:

```csharp
[CupriMarkup("Assets/Board.html")]                          // CupriFace.Binding
public sealed partial class BoardModel { … }

[assembly: CupriMarkup("Assets/Board.html", typeof(BoardModel))]   // a model you cannot annotate
```

The file must reach the compiler as an `AdditionalFiles` item — everything under `Assets/` does, via
the package's Assets pipeline (§2.1). A project that adds its own is matched by the end of the path.

**What it checks is the doctor's rule, exactly.** Existence, not value — a property that is null is
fine. Dotted paths walk property types (`{{User.Name}}`, `{{Tasks.Count}}`). Inside a `data-repeat`
a name may come from the item or from anything outside it, as at runtime; item types are found to a
fixed point, so a list that lives on an item type is in scope too. `{{.}}` and `{{this}}` are the
context itself. A `data-repeat` that names nothing is reported (its list renders no rows), and the
bindings inside it are not — fix the list and they are checked.

**What it deliberately does not check.** The build sees declared types; the runtime sees values. So
it stays silent wherever the type cannot say what names a value will have: a model or property typed
`object` or an interface, a type parameter, `dynamic`, a dictionary, `System.Text.Json` nodes, an
`IBindableShape`, a hand-written `IBindableAccessor` (its switch is its own business), and a
`data-repeat` over a non-generic or `object` collection. A property typed as a base class is widened
by every class in the project that derives from it — `{{Current.Radius}}` on a `Shape Current`
holding a `Circle` is not reported. Like the doctor, a name is accepted if it exists on the model or
on ANY list's items in the document, which misses a name used outside its own list but never cries
wolf on markup the engine renders correctly. For those, run the doctor with a real model.

**Severity.** A Warning by default. Set it in a **`.globalconfig`** beside the project, not in a
section of `.editorconfig`:

```ini
is_global = true
dotnet_diagnostic.CF0060.severity = error    # fail the build on a binding typo
# dotnet_diagnostic.CF0060.severity = none   # or switch it off
```

An `.editorconfig` section is matched against the C# file a diagnostic is in, and a finding in an
`.html` file is in no C# file — so `[*.html]` and `[*.cs]` sections never reach it (a `[*.cs]`
section does reach a finding inside a C# string). `<WarningsAsErrors>CF0060</WarningsAsErrors>` or
`<NoWarn>CF0060</NoWarn>` in the project work too.

---

## 4. Interaction model

- **Clicks** hit‑test to the deepest node, then activation walks **up** the ancestor chain applying
  the first built‑in behaviour (stepper, toggle, tab/option select, overlay open/close) or matching
  `OnClick` handler.
- **Control labels are clickable.** Clicking the text label next to a `cupri-checkbox` /
  `cupri-radio` / `cupri-switch` toggles/selects it (like HTML `<label>`), whether the label sits
  before or after the control.
- **Keyboard & focus.** Tab / Shift+Tab move focus across interactive controls (a focus ring shows after
  Tab, not after a mouse click); Space/Enter activate; Escape dismisses an overlay. Arrows drive the
  control they're in: nudge a slider, move+select within a radio group, navigate a date grid or a select
  /combobox list, **→/← expand or collapse a focused tree item**, and **↑/↓ move a focused `<cupri-reorder>`
  row** (the keyboard equivalent of dragging it). Focus is trapped inside an open overlay (dialog/menu
  /drawer).
- **Text editing.** `cupri-textfield` / `cupri-textarea` / `cupri-number` support caret placement,
  selection (drag, double‑click word, triple‑click line, Shift+arrows, Ctrl+A), clipboard
  (Ctrl+C/X/V), and **undo/redo** (Ctrl+Z / Ctrl+Y or Ctrl+Shift+Z — history is per‑field) on both
  desktop and web. Editing is permissive: the field shows a red border while a value is invalid and
  validates/clamps on blur.

  **Keys, in a multi‑line field.** ↑/↓ move a VISUAL row (a soft‑wrapped row counts, as it does in
  a browser) and keep the caret's column across a run of them, so passing a short line does not drag
  it left. Home/End are scoped to that row. A single‑line field keeps whole‑value Home/End, which is
  what `<input>` does. Ctrl+←/→ move by word, Ctrl+Backspace/Delete remove one.

  **Deleting takes a whole character, not a code point.** An emoji, a family emoji joined by
  zero‑width joiners, and `e` + a combining acute are each one Backspace.

  **Text from outside is cleaned on the way in.** A paste from a PDF, a spreadsheet cell or a
  terminal is stripped of control characters that have no glyph (NUL, vertical tab, form feed, the
  C1 range) and has every flavour of line break — CRLF, a lone CR, U+2028/U+2029 — normalised to
  `\n`. Tabs and newlines survive; a single‑line field then flattens the newlines to spaces. This
  applies to text arriving through a platform editor too (the browser's real `<textarea>`, Android's
  input connection), so every host holds the same thing.

- **`float-label` — the placeholder becomes the label.** A labelled field normally costs two lines,
  a label above and a box below. A placeholder-only field costs one, and then forgets what it was
  for the moment you type into it. `float-label` costs one: the prompt sits where the value will go
  while the field is empty, and rises to a smaller line inside the box once there is a value to
  label.
  ```html
  <!-- no separate label element beside it — the field carries its own name -->
  <cupri-textfield value="{{Feedback}}" placeholder="What is wrong with it?" float-label></cupri-textfield>
  ```
  **Until someone types, it is a plain field — pixel for pixel.** Same height, same border, prompt
  and caret on the same line; there is nothing to notice until there is something to label. The box
  is never touched, so the value, the caret and everything below stay exactly where a plain field
  puts them, in both states — a mixed column of these and ordinary fields lines up throughout, and
  typing the first character moves nothing but the label. The risen label lives in the headroom the
  top padding already provides, which is why it is as small as it is.

  Risen, it sits **on** the field's top border, with a pill of the field's own surface colour
  cutting a notch out of the line it crosses. It needs a `placeholder` to have anything to float —
  with none, the attribute does nothing rather than reserving a row for an empty label. Opt‑in
  because it is a look, not because it costs anything.

  **It is also better named than a plain placeholder.** The label carries the placeholder class, so
  the accessibility tree keeps it out of the field's *value* and uses it as the field's *name* — in
  both states. An ordinary placeholder is only rendered while the field is empty, so a filled field
  has to fall back to the attribute.

  Single‑line fields only for now. In a `cupri-textarea` the box scrolls its own content, and a
  label pinned inside it would scroll away with the text.

- **Validation.** A bound field can carry `required`, `pattern="regex"`, `minlength`, and numeric
  `min`/`max`. The engine shows the red border while a rule fails and injects an inline error message
  **once the field is left** (blurred) or the form is validated — so it never nags mid‑type. `error="…"`
  overrides the default message. Call `doc.ValidateAll()` from a submit handler to reveal every field's
  error at once; it returns whether the form is valid.
  ```html
  <cupri-textfield value="{{Email}}" pattern="[^@ ]+@[^@ ]+\.[^@ ]+" error="Enter a valid email"></cupri-textfield>
  ```
- **Links & navigation.** An `<a href="…">` is a real link — focusable (Enter activates), shows the
  pointer cursor, and defaults to the accent colour. Three href kinds:
  - **`#anchor`** — the engine scrolls the element with that `id` to the top of its nearest scrollable
    container. Handled entirely in‑engine.
  - **internal** (a bare path like `charts`) and **external** (anything with a URL scheme —
    `https:`, `mailto:`, `tel:`, protocol‑relative `//`) both raise the multicast `doc.Navigated`
    event as a `NavigateEvent(Href, External)`. The engine opens nothing itself: you route internal
    hrefs (e.g. switch a view) and the host opens external ones. The desktop + WASM hosts already open
    external links in a browser, so you typically only wire the internal side.
  ```csharp
  doc.Navigated += e => { if (!e.External) model.Section = e.Href; };  // route internal links to a view
  ```
  ```html
  <a href="#pricing">Jump to pricing</a>  <a href="reports">Reports</a>  <a href="https://x.com">Docs ↗</a>
  ```
- **Cursors** are automatic for native controls (pointer over links/buttons, text over fields, the resize
  arrows over drag boundaries) and settable with the CSS `cursor` property (see §5). Hosts read
  `doc.CursorAt(x,y)` each move.

You rarely touch any of this directly — you register `OnClick` for custom actions and let bound
controls handle their own state.

---

## 5. Styling & theming

- Author normal CSS. Every component adds stable class hooks you can override
  (e.g. `.cupri-button`, `.cupri-switch`, `.cupri-slider-thumb`).
- **State selectors:** `:hover` / `[data-hover]` (pointer over), `:active` (pressed — held while the
  mouse button is down), `:focus`, `[data-invalid]` (bad field value),
  and variant/state classes like `.on` (checked switch/checkbox/radio) and `.ghost` (button variant),
  `.active` (current tab), `.selected` (chosen option).
- **Positioned parts are overridable too.** Nothing visual is locked behind computed inline styles:
  discrete positions are driven by state classes (e.g. `.cupri-switch.on .cupri-switch-knob { left:23px }`),
  and data-driven positions are published as the custom property `--cupri-fill` (a percentage) that
  the fill/thumb read in CSS — so you can restyle them freely:
  ```css
  .cupri-slider-fill  { width: var(--cupri-fill); background: #10b981; }
  .cupri-slider-thumb { left: calc(var(--cupri-fill) - 9px); border-radius: 4px; }
  .cupri-switch.on .cupri-switch-knob { left: 26px; }
  ```
- **Theme via CSS variables.** Many components read these with sensible fallbacks, so define them
  once (e.g. on `body`) to retheme surfaces/text/borders:
  `--cupri-text`, `--cupri-muted`, `--cupri-surface`, `--cupri-border`, `--cupri-hover`.
  **Setting `color` alone is not enough.** The text inputs draw their value with `--cupri-text` and
  their placeholder with `--cupri-muted` rather than inheriting `color`. A dark theme that sets only
  `body { color: … }` therefore leaves the value on its light-theme near-black default, so text
  looks like it dims as you type — which reads as a disabled field rather than a theming gap.
  The default accent is copper `#B87333` (hence *Cupri*). Controls that don't read a variable can
  still be restyled through their class hooks.
- **Borders, per side.** `border-left` and its three siblings, `border-top-width` and friends,
  `border-bottom-color` and friends, and the one-to-four-value forms of `border-width` and
  `border-color` all work — a header underline, a column separator, the coloured rule down the side
  of a quoted reply. Values mirror the way every CSS box shorthand does: one is every edge, two are
  top/bottom then left/right, three add the bottom, four go clockwise from the top.
  ```css
  .quote  { border-left: 3px solid var(--cupri-border); padding-left: 12px; }
  .rule   { border-width: 1px 0 0 0; border-color: var(--cupri-border); }
  ```
  **`border-style` is whole-box.** Width and colour are per side; a dashed left beside a solid top is
  not expressible and the last style parsed wins. Note also that a border **occupies width**, so a
  1px divider on one cell of a flex row makes that cell a pixel wider than its neighbours — use
  `box-shadow: inset -1px 0 0 …` when the divider must not change the layout.

- `@media (width ...)` is supported and re‑resolves on viewport change, so layouts can be responsive.
- **Scrollbars.** A scrolling box draws a thin thumb at its right-hand edge. The pointer's target is
  the wider **track** around it, which stays invisible until the pointer is inside it and then shows
  itself while the thumb fattens to fill it — the growth is the affordance, and says the column will
  take a press before one is made.
  A press anywhere in the track does something: on the thumb it drags, above or below it it pages
  (a visible height less an overlap, so a line or two of context survives the jump). Nothing behind
  the column receives the press — a button that happens to sit under a scrollbar is not what anyone
  aimed at. Dragging carries on if the pointer wanders out of the column, which is what hands do.


  `CupriFace.Interaction.Scrollbar` carries the numbers if an app needs to reserve a gutter beside a
  list: `TrackWidth`, `ThumbWidth`, `ThumbWidthHot`, `PageFraction`, and `Track`/`Thumb` for the
  rectangles themselves. The painter and the hit-test both read it, so what you can grab is exactly
  what you can see. (Vertical only — the engine paints no horizontal scrollbar, though a box that
  overflows sideways still scrolls by wheel and by touch.)


- **Dragging a scroll box by hand (`data-drag-scroll`).** A scroll box takes the wheel and a
  finger; it does not take a mouse drag, because dragging across a page selects its text and turning
  every scroller into something a hand pushes would take that away everywhere. Put
  `data-drag-scroll` on one and a press that TRAVELS pans it instead. `<cupri-carousel>` sets it on
  its own viewport. Actionable children still activate on release when the pointer stays within the
  drag threshold; once the gesture becomes a pan, their click is cancelled.
  Related, and the reason a carousel felt broken with an ordinary mouse: **a wheel over a scroller
  that can only move SIDEWAYS now moves it sideways**, as browsers do. A plain wheel has no
  horizontal component, so the one axis such a strip has was otherwise unreachable without a tilt
  wheel or a trackpad. At its end the wheel chains outward to the page, exactly as the vertical axis
  already did.

  **A press that becomes a pan does not click.** In a hosted application a mouse down + up over the
  same control is the click, and a press that travels past the slop pans instead of activating what
  it started on — which is what a finger has always done here, so the carousel behaves the same under
  both. Focus, `:active` and caret placement stay on the press either way; those are the press, not
  the click.

  `CupriApp.MouseActivation` is the switch, and `PointerActivation.OnPress` restores the older
  behaviour for an application that would rather intercept the press itself. A raw `CupriDocument`
  stays on `OnPress`, because a synthesised click — a test, an accessibility action — is already a
  completed click with no release coming.

- **`position: sticky`.** An element flows normally, but while its scroll container is scrolled it holds
  at an edge of the scrollport instead of scrolling away, and releases when its containing block scrolls
  out. It paints above the content that slides under it, so give it an opaque background — and it is
  CLICKED where it is painted, so a pinned toolbar is usable rather than just visible.
  (`relative`/`absolute`/`fixed` are also supported; `fixed` lifts to the top layer over the page.)
  ```css
  .section-title { position: sticky; top: 0;    background: var(--cupri-bg); }   /* pins a header */
  .action-bar    { position: sticky; bottom: 0; background: var(--cupri-bg); }   /* pins a footer */
  ```
  **All four insets work, and each AXIS is decided on its own** — exactly as CSS decides it. `top` and
  `bottom` pin to the scrollport's top and bottom edges; `left` and `right` pin to its left and right,
  which is how you freeze a first column or hold a totals column against the right of a wide table. An
  axis whose two insets are both `auto` is not sticky at all and behaves as `relative` there, so a header
  with only `top` is still free to move sideways with the content.
  ```css
  .first-col { position: sticky; left: 0; background: var(--cupri-bg); }   /* frozen column */
  ```
  Set **both** insets on one axis and the start edge wins — the CSS rule whenever the box is smaller than
  the scrollport; a box bigger than it cannot honour both whichever you pick first. The two axes can pin
  to **different elements**: a cell inside a row that scrolls sideways, inside a page that scrolls down,
  takes its `left` from the row and its `top` from the page.

  `position: sticky` with no inset at all pins to nothing and scrolls away like any other block — which
  is what the web does, and **CupriDoctor reports it as `CF0053`** rather than leaving you to notice.
- **`z-index`.** Sorts SIBLINGS: lowest first, document order within a layer, and a negative value goes
  behind its siblings. It applies where CSS says it does — positioned elements, plus flex and grid items
  — so a `z-index` on a static block in normal flow is ignored, as in a browser. Hit-testing follows the
  same order, so what is painted in front is what a click lands on.

  There are no stacking CONTEXTS: the sort is per parent, so a child cannot lift itself past its
  parent's siblings (`z-index: 999` inside a card does not escape the card), and a negative layer sits
  behind its siblings but still in front of its parent's own background. An element that must rise above
  the whole page wants `position: fixed`, which lifts it to the top layer — where z-index orders the
  overlays against each other.
- **`visibility: hidden`.** The box is laid out and keeps its space — it simply paints nothing,
  cannot be clicked, cannot be tabbed to, and is absent from the accessibility tree. That space is
  the whole difference from `display: none`, which removes the box and lets what follows move up.

  It is **inherited, and a child can take it back**: `visibility: visible` on a descendant of a
  hidden element is visible again, which is why nothing in the engine skips a subtree on the
  strength of it. `collapse` means `hidden` here — it differs only on table rows and columns, and
  there are no tables.
  ```css
  .slot      { visibility: hidden; }   /* holds its place in the row, shows nothing */
  .slot .tag { visibility: visible; }  /* …except this, which comes back */
  ```
- **Inline formatting.** A run of text and inline elements (`<code> <b> <em> <mark> <span> …`) flows into
  wrapping line boxes. An inline element with a `background`/`border`/`border-radius` + horizontal
  `padding` paints as a chip that flows with the words and gets its own rounded box on **each line it wraps
  across** — e.g. inline `<code>`. The standard inline tags default to `display:inline` (`code`, `kbd`,
  `mark`, `sub`, `sup`, `abbr`, `cite`, `time`, …); `code`/`kbd`/`samp`/`var` also default to monospace.
  ```css
  code { background: var(--cupri-hover); border: 1px solid var(--cupri-border);
         border-radius: 5px; padding: 1px 5px; }   /* an inline code chip */
  ```
- **`line-height`** takes a unitless ratio (`1.5`), a length (`24px`), `em`, `%`, or `normal`. A
  ratio and `em`/`%` are resolved against the element's own font size; a **length is a length** and
  keeps the same line box whatever the font size is, inheriting as one. A unit the parser does not
  read — `rem`, `ch`, `calc()` — is reported by `CupriDoctor` (CF0050) rather than quietly replaced.

  Worth knowing because the glyph sits at the BOTTOM of the line box: a line-height larger than you
  meant pushes text down and out of its container, and everything after it down the page. If a
  layout's last elements have vanished off the frame, this is the first thing to look at.

- **Motion.** `@keyframes` (looping animations) and **`transition`** are both supported. A `transition`
  eases a property from its old value to its new one whenever that value changes — on `[data-hover]`,
  `:focus`, a state/class change, a model update, or the theme toggle. Animatable: `opacity`,
  `background`/`color`/`border-color`, `transform` (translate/scale/rotate), `filter` (op‑by‑op), and the
  box sizes **`height`** and **`width`** — a `height` animates to/from `auto` too (a panel collapse/expand,
  as `<cupri-accordion>` does); `width` animates between definite sizes (a sidebar collapsing to an icon
  rail). Timing: `linear`/`ease`/`ease-in`/`ease-out`/`ease-in-out` or `cubic-bezier(x1,y1,x2,y2)`
  (overshoot allowed). The same timing keywords apply to an **animation**, shaping each interval
  between two keyframes — through the `animation` shorthand or `animation-timing-function`. Nothing
  is ever interpolated past the first or last keyframe.

  A `@keyframes` stop animates `transform`, `opacity`, `clip-path`, `filter`, an inline SVG shape's
  paint, and `width`/`height`. A property outside that set is the quietest gap in the engine,
  because the static form usually works: the rule paints, the run's timing and easing are honoured,
  and the element never changes. Check a tween you are unsure of by sampling two instants rather
  than by reading the CSS.

  All but `height`/`width` are paint‑only (cheap); a size transition re‑lays‑out each frame, so the
  element and everything around it reflow as it animates.
  ```css
  .nav  { transition: background-color 0.2s ease, color 0.2s ease; }   /* smooth hover highlight */
  .card { transition: transform 0.25s ease-out; }
  .card:hover { transform: translateY(-6px); }                          /* lift on hover */
  .surface { transition: background-color 0.35s ease; }                 /* light/dark cross-fade */
  .rail { width:200px; overflow:hidden; transition: width 0.28s ease; }
  .rail.collapsed { width:64px; }                                       /* sidebar → icon rail, content reflows */
  .panel { height:0; overflow:hidden; transition: height 0.25s ease; }
  .panel.open { height:auto; }                                          /* slide a panel open, content reflows */
  ```
- **`filter`.** `blur() brightness() contrast() grayscale() saturate() sepia() invert() opacity()
  drop-shadow()` are supported and compose left-to-right (applied to the element and its subtree).
  ```css
  .thumb  { filter: grayscale(1) brightness(0.9); }
  .glass  { filter: blur(6px); }
  .raised { filter: drop-shadow(2px 4px 6px #0006); }
  ```
- **Shaders.** `shader(name)` runs an [SkSL](https://skia.org/docs/user/sksl/) program — Skia's
  shading language, GLSL with the serial numbers filed off — and it goes in two places:
  ```css
  .hero  { background-image: shader(plasma); }          /* paints the box */
  .card  { filter: shader(wave, amount 4); }            /* repaints what the element drew */
  body   { filter: shader(crt, strength 0.6); }         /* …and on body, the WHOLE page */
  ```
  As a **background** it is one more image layer: it follows `border-radius`, stacks with gradients
  and images, and always spans the box (it has no size of its own, so `background-size` and
  `-repeat` have nothing to tile). As a **filter** the element and everything under it is handed to
  the shader as `iChannel0`, and the shader's output is what lands in the element's border box —
  anything the element draws outside that box (an outset `box-shadow`, an overflowing child) is
  not drawn. It composes with the other filter functions, which run first whatever order they are
  written in. **On `body` it covers the page**: overlays, the caret and the focus ring included.

  **Declare a shader in the stylesheet**, or register it from code — the two are interchangeable:
  ```css
  @shader wave {
      uniform shader iChannel0;      /* what the element drew (filter only) */
      uniform float  iTime;          /* seconds; declaring it makes the shader animate */
      uniform float  amount;         /* yours: set where it is used, or from code */
      half4 main(float2 p) {         /* p: px from the box's top-left corner, y DOWN */
          return iChannel0.eval(p + float2(sin(p.y * 0.07 + iTime * 3.0), 0) * amount);
      }
  }
  ```
  ```csharp
  doc.Shaders.Register("wave", File.ReadAllText("wave.sksl"));   // throws ShaderCompileException
  doc.Shaders.TryRegister("wave", sksl, out var error);          // …or does not
  doc.Shaders.SetUniform("wave", "amount", 4f);                  // every element using it
  ```
  A shader compiles once. From code a compile error throws, with the compiler's message; from a
  stylesheet it cannot, so the element paints as though the shader were not written and
  **CupriDoctor reports it as `CF0054`** — as it does a `shader()` naming nothing (with "did you
  mean"). Pass code-registered shaders to the doctor through `configure:`.

  **The uniforms the engine fills in**, each only if the shader declares it:

  | Uniform | Value |
  |---|---|
  | `float3 iResolution` | The box's width and height in px (`z` is 1). `float2` works too |
  | `float iTime` | Document time in seconds — the clock `Animate` is given |
  | `float4 iMouse` | `xy`: the pointer, in px from the box's corner. `zw`: where it last went down, negated once released |
  | `shader iChannel0` | The element's own pixels, for a filter: `iChannel0.eval(xy)` |
  | `float iTimeDelta`, `float iFrame` | A nominal 1/60 and `floor(iTime * 60)`, for shaders that expect them |

  **Your own uniforms** are set where the shader is used — `shader(name, uniform value, …)`, a
  uniform name followed by up to four numbers (`px` is dropped, `50%` is 0.5) or one colour, which
  arrives as unpremultiplied rgba in 0..1 (`tint #5B8CFF` → a `half4`; a `half3` takes its rgb).
  Because it is an ordinary declaration, everything that reaches a declaration reaches a uniform:
  `var(--x)`, a binding (`style="filter: shader(wave, amount {{Amount}})"`), and `@keyframes`,
  which interpolates between two stops naming the same shader with the same uniforms:
  ```css
  @keyframes dissolve { from { filter: shader(noise, cut 0); } to { filter: shader(noise, cut 1); } }
  ```
  (`transition: filter` does not interpolate a shader's uniforms — it flips. Use a keyframe.)

  **Cost follows what the shader reads.** One that declares neither `iTime` nor `iMouse` is drawn
  once and is then free. One that declares `iTime` keeps the host drawing for as long as it is on
  screen (`HasActiveAnimations`), repainting its own box and nothing else; one that declares
  `iMouse` repaints on a pointer move. That matters most where frames are rasterised on the CPU
  (the web host, the software window): SkSL needs no GPU, but a full-page animated shader is then
  a full-page software repaint per frame. **In the browser that is not a small cost.** Measured at
  960x640, the demo's two animated shaders take about 700 ms a frame rasterised in wasm, on either
  web runtime. **The NativeAOT host's experimental GPU renderer** (`data-renderer="auto"` on the
  host canvas — off by default) draws on WebGL when the browser has a real GPU, and there the same
  frame is 2 to 8 ms, so animated shaders are fine. Where it has fallen back to the
  CPU, and on the Mono host, treat a shader as a still picture (one with no `iTime` is painted
  once and is fine) — and `doc.Renderer` tells you which case you are in. A filter also keeps its whole subtree in every partial
  repaint, since a shader may read its input from anywhere.

  **A Shadertoy shader can be pasted as it is**, up to a point. A source that defines
  `void mainImage(out vec4 fragColor, in vec2 fragCoord)` and no `main` is given Shadertoy's
  uniforms, its y-up coordinates and an opaque result, so the picture comes out the right way up.
  What does not carry over is the language underneath: SkSL has no `texture()` (sample a child
  with `.eval(xy)`), no `while`, loop bounds must be compile-time constants, and there are no
  multiple passes or buffers. The compiler's message says which one you hit.
  `samples/Shaders` is all four uses in one window, with no C# between the SkSL and the pixels.
- **Gradients.** `background: linear-gradient([<angle>|to <side>], <stop>, …)` and
  `radial-gradient([shape,] <stop>, …)`, where a stop is a colour with an optional position
  (`#4682B4 60%`, or a length: `#000 1px`, measured along the gradient line of the box the gradient
  fills, which under `background-size` is the tile). Angles are CSS (`0deg` = up, `90deg` = right); `to right`/`to bottom right`/… work
  too. Paints over `background-color`; also settable via `background-image`.
  ```css
  .hero { background: linear-gradient(135deg, #B87333, #4682B4); }
  .bar  { background: linear-gradient(#5aa0e0, #2b5f92); }
  .glow { background: radial-gradient(#ffd39a, #B87333); }
  ```
- **Animations come in lists.** `animation` takes one entry per comma, and each `animation-*`
  longhand is its own list paired by index with the shorter repeating. Every entry runs and
  composes onto the element; where two set the same property the last one wins.
  ```css
  .card { animation: slide 400ms ease-out both, fade 250ms linear 150ms both; }
  .item:nth-child(2) { animation-delay: 60ms; }   /* a stagger is just a per-element delay */
  ```
- **Radial gradients take a prelude.** `radial-gradient([<shape>] [<size>] [at <position>], …)` —
  `circle` or `ellipse`, an extent keyword (`closest-side`, `farthest-corner`, …) or explicit
  radii, and a centre in percentages, lengths or keywords. The default is an `ellipse` reaching the
  farthest corner, centred, which is CSS's. Several of them in one declaration is how a designed
  background is lit.
  ```css
  .lit { background:
      radial-gradient(circle 90px at 0% 0%,   #f0d3a6, transparent),
      radial-gradient(circle 90px at 100% 0%, #a6d3f0, transparent), #101418; }
  ```
- **Backgrounds stack.** A `background` or `background-image` takes a comma-separated list of image
  layers, painted back to front with the **first on top**. `background-size`, `-position` and
  `-repeat` pair with the layers by index and repeat when shorter, as in CSS.
- **Background images and the image layer's geometry.** `background-image: url(…)` draws a raster
  image (the same sources as `<cupri-image>`: embedded, file, `data:`, https), and
  `background-size` / `background-position` / `background-repeat` size, place and tile the layer —
  for a gradient as much as an image. The shorthand reads all of it in CSS's order: image, repeat,
  position, then `/ size`. A gradient has no intrinsic size, so `cover`/`contain`/`auto` on one is
  the box.
  ```css
  .photo    { background: url(hero.jpg) no-repeat center / cover; }
  .progress { background-image: linear-gradient(90deg, #10b981, #10b981);
              background-repeat: no-repeat; background-size: 60% 100%; }
  .grid     { background-image: linear-gradient(90deg, #8884 8%, transparent 8%); background-size: 12px 100%; }
  ```
- **`box-shadow`.** `[inset] <x> <y> [blur] [spread] [color]`, comma‑separated for multiple layers —
  outset drop shadows (soft elevation) and `inset` inner shadows. The first‑party cards and overlays
  (dialog, drawer, shelf, menu, select, popover, tooltip, toast, pickers) ship with sensible shadows.
  ```css
  .card    { box-shadow: 0 1px 2px #0000001a, 0 4px 12px #00000014; }
  .modal   { box-shadow: 0 18px 50px #00000040; }
  .pressed { box-shadow: inset 0 2px 6px #00000033; }
  ```
- **`backdrop-filter`.** Frosts what's painted *behind* an element instead of the element itself —
  used by the modal/drawer/shelf scrims (`<cupri-dialog blur>` etc.). Honoured only on a full‑viewport
  **top‑layer** element (`position:fixed` covering the page): it blurs the whole page behind the
  overlay, which then paints sharp on top. Same function syntax as `filter` (typically just `blur()`).
  ```css
  .cupri-backdrop.blurred { background:#00000055; backdrop-filter: blur(9px); }
  ```
- **3D transforms.** `rotateX()`, `rotateY()`, `translateZ()`/`translate3d()`, `perspective()`,
  and the `perspective`, `perspective-origin`, `transform-style: preserve-3d` and
  `backface-visibility` properties. The flip card works the way it does in a browser: the
  container preserves 3D and turns, both faces hide their backs, and the back face is pre-turned.
  ```css
  .scene { perspective: 800px; }
  .card  { position: relative; transform-style: preserve-3d; transition: transform 600ms ease; }
  .card.flipped { transform: rotateY(180deg); }
  .face  { position: absolute; inset: 0; backface-visibility: hidden; }
  .back  { transform: rotateY(180deg); }
  ```
  Children of a preserve-3d parent paint in document order rather than sorted by depth, so a
  cuboid's overlapping faces may overdraw out of order; a flip card and a tilt never notice.
- **`clip-path`.** The basic shapes — `inset(<edges> [round <radius>])`, `circle([r] [at <pos>])`,
  `ellipse([rx ry] [at <pos>])`, `polygon(<points>)` — clip the element and everything in it, in
  its own border box. The numbers animate between `@keyframes` stops of the same kind, which is
  what a wipe, an iris or a mask reveal is.
  ```css
  .reveal  { animation: wipe 600ms ease-out forwards; }
  @keyframes wipe { from { clip-path: inset(0 100% 0 0); } to { clip-path: inset(0 0 0 0); } }
  .avatar  { clip-path: circle(50%); }
  .slanted { clip-path: polygon(0 0, 100% 0, 100% 85%, 0 100%); }
  ```
- **`text-transform`.** `uppercase`, `lowercase` and `capitalize` change the case the text is DRAWN
  in; the markup keeps what was typed. Inherited, so it goes on the label and reaches the text
  inside it, and an inner element can say `none` to opt back out.
  ```css
  .kicker { text-transform: uppercase; letter-spacing: 0.12em; }   /* Live → LIVE, tracked for caps */
  ```
- **`font-style` + `text-decoration`.** `font-style: normal | italic | oblique` selects a real slanted
  face (it measures and shapes in that face, so it composes with `font-weight` — bold italic is a
  genuine bold-italic face, not a synthesised slant). `text-decoration` (or `text-decoration-line`)
  supports `underline`, `line-through`, `overline`, combinations, and `none`; extra shorthand words
  (`wavy`, a colour) are ignored rather than mis-parsed. Both **inherit**. Tag defaults follow the web:
  `<em> <i> <cite> <dfn> <var> <address>` are italic, `<u>/<ins>` underlined, `<s>/<del>` struck, and
  **`<a href>` is underlined** — colour alone is not a sufficient cue (WCAG 1.4.1) — which plain CSS
  overrides.
  ```css
  a          { text-decoration: none; }        /* opt out of the default link underline */
  .price-was { text-decoration: line-through; }
  blockquote { font-style: italic; }
  ```
- **Fonts: `@font-face`, `LoadFont`, `LoadFonts`, `CupriApp.Fonts`.** By default a family resolves
  to whatever the platform has for it — right for an app on a desktop, and the reason the same page
  looks slightly different on two machines. A document can carry its own faces instead:
  ```css
  @font-face { font-family: "Brand"; src: url(Assets/Brand-Regular.woff) format("woff"); }
  @font-face { font-family: "Brand"; src: url(Assets/Brand-Bold.ttf); font-weight: 700; }
  @font-face { font-family: "Brand"; src: url(Assets/Brand-Italic.ttf); font-style: italic; }
  body { font-family: "Brand", sans-serif; }
  ```
  A `url()` takes the same forms an image `src` does — an embedded resource (resolved against the app
  assembly), a file path, a `file:`/`https:` URL, a `data:` URI — and sources are tried in order;
  `local()` is skipped, being exactly the platform dependency this removes. The declared
  `font-weight` (a value or a range, `300 700`) and `font-style` are what the cascade matches, so
  they override the file's own names. TTF, OTF, TTC and **WOFF 1** load; **WOFF 2** is refused by
  name (convert it). From code: `doc.LoadFont(CupriSource.Embedded(asm, "fonts.Brand.ttf"))`,
  `doc.LoadFont("Assets/Brand.ttf")`, `doc.LoadFonts(dir)` for a folder, or on an app
  `public override IEnumerable<CupriSource> Fonts => [...]`, which every document the app creates
  gets before its model binds. The first registered family becomes the target of
  `sans-serif`/`system-ui`; `monospace` stays with the platform.

  **`FontPolicy.RegisteredOnly`** (`doc.FontPolicy` / `CupriApp.FontPolicy`) is for output that must
  not depend on the machine — a test image, a rendered frame. A family with no registered face throws
  `FontNotRegisteredException` naming it, an `@font-face` that fails to load is an error at first
  layout, and glyph fallback for characters a face lacks searches the registered faces only, never
  the platform's emoji font. `doc.FontReport` lists what every family resolved to and what failed;
  `FontReport.IsDeterministic` is the one-line answer. What it guarantees: the same layout on every
  platform, and the same pixels on every machine of one platform. Pixels differ *between* Windows,
  Linux and macOS — Skia's glyph rasteriser is a different one on each — so a pixel comparison
  belongs to one OS.
- **`cursor`.** Sets the pointer shape and **inherits** like normal CSS. Supported keywords: `default`,
  `pointer`, `text`, `wait`, `progress`, `help`, `crosshair`, `move`, `not-allowed`, `grab`, `grabbing`,
  `col-resize`/`ew-resize`, `row-resize`/`ns-resize`, `nwse-resize`, `nesw-resize`, `none` (and `auto` =
  unspecified). Where nothing sets it, the toolkit **infers** one automatically — `pointer` over links,
  buttons and anything wired to act on click; `text` over text fields; the resize arrows over a corner
  resize grip or a resizable table's column edge — so native controls get the right cursor with no CSS.
  Hosts read `CupriDocument.CursorAt(x,y)` (a `CursorType`; `CursorCss(...)` gives the CSS keyword for
  web hosts) after each pointer move and apply it; the desktop + WASM hosts already do.
  ```css
  .help-badge { cursor: help; }
  .disabled   { cursor: not-allowed; }
  ```

```css
body { --cupri-surface:#1e2430; --cupri-text:#eef1f5; --cupri-border:#33405a; }  /* a dark theme */
.cupri-button { border-radius: 12px; }                                           /* override a hook */
```

---

## 6. Element reference (the Toolbox)

`ComponentRegistry.Default()` registers everything below. The **Bind** column names the attribute
that is *two‑way* (writes back to the model when the whole value is `{{Path}}`); other attributes are
static config unless noted.

### Inputs

| Element | Purpose | Key attributes | Bind (two‑way) | Children | role |
|---------|---------|----------------|----------------|----------|------|
| `<cupri-slider>` | Range slider (track/fill/thumb) | `min` (0), `max` (100), `value` | `value` | — | `slider` |
| `<cupri-switch>` | On/off toggle | `checked` | `checked` | — | `switch` |
| `<cupri-checkbox>` | Checkbox with tick icon | `checked` | `checked` | — | `checkbox` |
| `<cupri-radio>` | Radio — standalone or grouped | standalone: `checked`; grouped: `group` + `value` | `checked` **or** `group` | — | `radio` |
| `<cupri-progress>` | Read‑only progress bar | `value` (0), `max` (100) | — | — | `progressbar` |
| `<cupri-button>` | Themed button | `variant` (`primary`\|`ghost`) | — | label text/HTML | `button` |
| `<cupri-icon-button>` | Icon‑only button | `icon` | — | — | `button` |
| `<cupri-textfield>` | Single‑line text input | `value`, `placeholder`, `float-label` | `value` | — | `textbox` |
|  ↳ *draws its value with* `var(--cupri-text, …)` *and its placeholder with* `var(--cupri-muted, …)` — **not** the inherited `color`, so a dark theme must set those variables or the typed value stays near-black. | | | | | |
| `<cupri-number>` | Numeric field + `−/+` steppers | `value`, `min`, `max`, `step` | `value` | — | `spinbutton` |
| `<cupri-textarea>` | Multi‑line text input | `value`, `placeholder`, `follow-tail` | `value` | — | `textbox` (`aria-multiline`) |
| `<cupri-select>` | Dropdown picker | `value`, `open` | `value` (and `open`) | `<cupri-option value="…">Label</cupri-option>` | `combobox` |
| `<cupri-combobox>` | Typeahead: editable field + suggestions that filter as you type (free‑text; the dropdown shows while focused) | `value`, `placeholder` | `value` | `<cupri-option value="…">Label</cupri-option>` | `combobox` |
| `<cupri-datepicker>` | Date field + month calendar popup. `value` is ISO `yyyy‑MM‑dd`; a day pick sets it and closes; ‹ › page months in place | `value`, `open` | `value` (and `open`) | — | `combobox` |
| `<cupri-timepicker>` | Time field + popup with scrollable hour/minute columns. `value` is `HH:mm` (24h); picking updates that part and keeps the popup open | `value`, `open` | `value` (and `open`) | — | `combobox` |
| `<cupri-color>` | Colour field: a chip+hex trigger opens an anchored palette (hue×shade grid + a white→black neutral ramp). `value` is `#RRGGBB` (or `#RGB`); clicking a swatch writes it and closes, and the swatch matching the current value is ringed | `value`, `open`, `placeholder` | `value` (and `open`) | — | `combobox` |
| `<cupri-search>` | Single‑line search field with a leading 🔍 and a trailing clear (×) that shows once there's text | `value`, `placeholder` | `value` | — | `textbox` |
| `<cupri-password>` | Masked text field — value stays plaintext, the field paints bullets and briefly peeks the last‑typed char; copy is blocked until revealed. Add `reveal="{{Show}}"` for an eye toggle | `value`, `placeholder`, `reveal` | `value` (and `reveal`) | — | `textbox` |
| `<cupri-segmented>` | Connected button bar bound to one value (radios rendered as a segmented control); the matching segment is active | `value` | `value` | `<cupri-segment value="…">Label</cupri-segment>` | `radiogroup` |
| `<cupri-rating>` | Star rating; clicking the Nth star writes N (stars up to `value` are filled) | `value`, `max` (5) | `value` | — | `slider` |
| `<cupri-pagination>` | 1‑based page navigator: ‹ prev, first/last, a fixed‑width window around the current page (with … gaps), next › — constant width, so it doesn't shift as you page | `page`, `pages` | `page` | — | `navigation` |
| `<cupri-table sort>` | Add `sort="{{Sort}}"` and the header cells become click‑to‑sort triggers (numeric or text, asc↔desc, ▲/▼) that reorder the body rows | `sort` | `sort` | `<cupri-row>` / `<cupri-cell>` | `table` |
| `<cupri-table select>` | Add `select="{{Set}}"` and body rows are multi‑selectable — a click toggles the row's index in the bound comma‑set (e.g. `"0,3"`) and highlights it. Give the table `height`+`overflow:scroll` and the header row **sticks** to the top while the body scrolls | `select` | `select` | `<cupri-row>` / `<cupri-cell>` | `table` |
| `<cupri-table resize>` | Add `resize="{{Cols}}"` and columns become drag‑resizable — drag a header cell's right boundary and that column's content width (px) is written into the bound comma‑list (e.g. `"160,90"`) and applied to every row's matching cell, so columns stay aligned. The last column is left flexible so the table keeps filling its box | `resize` | `resize` | `<cupri-row>` / `<cupri-cell>` | `table` |

```html
<!-- Radio group: each option shares the bound `group`; clicking sets the group's value -->
<cupri-radio group="{{Size}}" value="small"></cupri-radio><span>Small</span>
<cupri-radio group="{{Size}}" value="large"></cupri-radio><span>Large</span>

<cupri-select value="{{Country}}" open="{{PickerOpen}}">
  <cupri-option value="ie">Ireland</cupri-option>
  <cupri-option value="uk">United Kingdom</cupri-option>
</cupri-select>
```

**Images.** `<cupri-image>` decodes a raster image and paints it, fitted to its box. The `src`
resolves through the same resource pipeline as markup/CSS — a bare name is an **embedded** asset
(`src="Assets/logo.png"`), or use a `data:` URI, an `https://` URL, or a `file://` path. Size it with
CSS `width`/`height` (aspect preserved if you set only one); `fit` defaults to `contain`.
```html
<cupri-image src="Assets/logo.png" alt="Logo" style="width:64px;height:64px;border-radius:12px"></cupri-image>
<cupri-image src="https://example.com/banner.jpg" fit="cover" style="width:100%;height:120px"></cupri-image>
```

**Video.** `<cupri-video>` plays video through whichever backend the HOST registered
(`doc.UseVideo(...)` — the optional `CupriFace.Media` WebM decoder on desktop, the browser's own
decoder on the web host; with no backend the `poster` shows and the controls are inert). `controls`
adds an engine-drawn bar (play/pause, mute, a seek slider with position/duration clocks —
scrub with the pointer, arrow keys step ±5 s, and AT sets it through RangeValue — plus
fullscreen; real components, so they're themable and
accessible); clicking the picture toggles playback. `autoplay` is honored **only together with
`muted`** — the web's rule, applied on every host so one app behaves the same everywhere.
Add `volume-controls` when the application, rather than the device, should expose volume. Hovering
the mute button then reveals a vertical volume slider; clicking the speaker still toggles mute. The
slider is deliberately absent by default, so phone/TV hosts leave volume to platform controls.
Full-window video is just sizing (`width:100%;height:100%` + `fit="cover"`). The ⛶ button
fullscreens **the video itself**, the way the web does it: the element expands over the whole
viewport in the top layer (letterboxed on black, the bar still overlaid) *and* the window goes
OS/browser-fullscreen through `WindowCommandRequested` — together the video fills the screen.
Escape (or ⛶ again) undoes both; on the web the browser's own Esc is picked up via
`fullscreenchange`, so the element never sticks.

A secondary native window can render that exact transport without opening another decoder. Build
a control-only document containing the same `<cupri-video controls>` markup and call
`UseVideoControls(source, existingPlayer)`. The document borrows the player: all ordinary button,
seek, chapter, and fullscreen synchronization applies, while disposal remains with the original
backend/document that owns playback.

**A pop-out window is a seam, not a feature of the engine.** CupriFace draws no second window: a
backend that can move its own native output into one implements `IVideoPopOutPlayer`, and
`doc.SetVideoPoppedOut(src, true)` asks it to. The decoder is never reopened, element and host
fullscreen are released first, and `IVideoPopOutStateNotifier` lets the host's own close button
report back through `VideoPopOutStateChanged` on the document's thread. A track-enabled video's
context menu grows a **Pop out player** item only where a backend offers the capability — with no
capable backend the item does not exist, because a permanently grey one would promise what nothing
can deliver. Build the pop-out's own transport with `UseVideoControls` (above) so it is the same bar.

Embedded audio/subtitle selection is deliberately **off by default**. A backend may implement
`IVideoTrackSelector`; add `tracks` to the video only when users should be allowed to switch those
tracks. That adds an Audio/Subtitles right-click menu. Add the optional
`<cupri-video-tracks src="…">` companion immediately below the player for the same choices in a
collapsible, keyboard/remote-friendly pair of tables. Its panel remains open while tracks are selected,
so several settings can be compared or changed without reopening it. Omitting both UI opt-ins does not
expose track switching.

Embedded chapter navigation is also opt-in. A backend implements `IVideoChapterProvider`; add
`chapters` to `<cupri-video>` to divide its seek bar at chapter boundaries and show each chapter's
name when its section is hovered, and add a matching
`<cupri-video-chapters src="movie.mkv">` below it for a selectable table of chapter number, name,
start, and duration. Add `panel-only` to either companion when your own tab strip already owns the
show/hide: it drops the companion's own toggle button and leaves the panel permanently open, so one
content region is driven from one control rather than two that can disagree. The companion table is collapsed behind its Chapters button by default and
stays open after selection. Decoders without chapter metadata show an empty-state row and an undivided bar.

Applications that persist playback can subscribe to `VideoPlaybackStateChanged`. Its portable
`VideoPlaybackState` snapshot contains source, position, duration, playing/muted state, volume, and
selected audio/subtitle track IDs. Use `GetVideoPlaybackState(source)` for an on-demand snapshot and
`RestoreVideoPlaybackState(source, state)` after reopening that source; if track discovery is
asynchronous, restore again from `VideoTracksChanged` so the saved track IDs can be applied.

On a host that composites the video itself (a native video window), the engine cannot paint ON TOP
of the picture. It therefore reports the menu overlap as `HostSurfacePlacement.Occlusions`:
supporting host adapters remove only those rectangles from their native surface region, leaving the
rest of the video visible. The `<cupri-video-tracks>` companion sits BELOW the player and therefore
needs no cut-out at all.

`src` resolves **exactly like an image** — the developer picks the scheme per element:
an **embedded** asset (bare name, the assembly registered via `UseImages`), a **disk** file
(`file://` or a path), an inline `data:` URI, or a **web URL** fetched under the document's
`UseImageUrlOptions` policy (https-only, size cap, timeout by default). Remote sources open
*deferred* — the poster stays up, playback starts when the bytes land, never blocking a frame; on
the web host, remote URLs stream through the browser natively while embedded/disk/`data:` sources
play from the same resolved bytes, so every scheme works on every host.
```html
<cupri-video src="Assets/intro.webm" poster="Assets/intro.png" controls muted autoplay loop
             label="Product tour" fit="cover" style="width:100%;height:260px"></cupri-video>
<cupri-video src="https://example.com/trailer.webm" controls muted></cupri-video>
<cupri-video src="movie.mkv" controls tracks></cupri-video>
<cupri-video src="movie.mkv" controls volume-controls></cupri-video>
<cupri-video-tracks src="movie.mkv"></cupri-video-tracks>
<cupri-video src="chaptered.mkv" controls chapters></cupri-video>
<cupri-video-chapters src="chaptered.mkv"></cupri-video-chapters>
```
**Wiring a backend.** The web host has one built in (the browser decodes). On desktop, add the
optional **`CupriFace.Media`** package — WebM/VP9+Opus, with decoders for every desktop RID inside
that single package — and attach it at the host composition root, *not* in your `CupriApp` (which
a web build also compiles):
```csharp
DesktopHost.Run(new MyApp(), doc =>
{
    if (NativeDecoders.Available)                       // false → poster + disabled controls
        doc.UseVideo(new WebmVideoBackend(new NativeDecoders(), SdlAudioSink.TryCreate()));
});
```
Audio is optional (`TryCreate` returns null on a machine with no device — video still plays).
Format scope is deliberately royalty-free: **WebM with VP9/VP8 video and Opus audio**; there is no
H.264/MP4 path, by licence policy.

*Where the decoders come from:* consuming the **NuGet package**, they're already inside it
(`runtimes/<rid>/native/` for all **six** desktop RIDs — win/linux/osx × x64/arm64) and .NET picks
the right one — nothing to do. Building **this repo from source**, they aren't in git (they're
build outputs of the pinned upstream sources): download the latest green **Codecs** workflow run's
artifacts into `native/<rid>/` and every project here picks them up automatically, laying them out
per-RID beside the app (a flat copy can't work — `cupricodecs.dll` is *both* Windows RIDs) with
`CodecLibraryResolver` loading the running one. Without them `NativeDecoders.Available` is false
and video degrades to the poster, which is exactly what a consumer without the package sees.

Every one of those six libraries is *executed* in CI, not merely built: the Codecs workflow
publishes MediaProbe once on Windows and decodes real frames from those same binaries on x64 and
ARM Linux, Intel and Apple-silicon macOS, and x64 and ARM Windows.

**Resizable controls.** CSS `resize: both | horizontal | vertical` puts a grab handle in an
element's bottom‑right corner — dragging it resizes the element, clamped to its
`min-/max-width/height`. It's generic (works on any element — a textarea, an image frame, a panel)
and the dragged size survives re‑renders.
```css
.frame { resize: both; min-width:220px; max-width:660px; min-height:140px; max-height:460px; }
cupri-textarea { resize: vertical; min-height:78px; max-height:300px; }
```

**Scrolling text fields.** Give a `cupri-textarea` a bounded height (`max-height` / `height`) and it
scrolls when the content overflows — mouse wheel, a draggable scrollbar thumb, and caret‑into‑view
while typing all work, and the scroll position survives edits. Add **`follow-tail`** to keep it pinned
to the bottom as new lines arrive (logging), *unless* the user has scrolled up:
```html
<cupri-textarea value="{{Log}}" follow-tail style="max-height:160px"></cupri-textarea>
```

### Content

| Element | Purpose | Key attributes | Children | role |
|---------|---------|----------------|----------|------|
| `<cupri-image>` | Raster image (PNG/JPEG/WebP/GIF) | `src`, `alt`, `fit` (`contain`\|`cover`\|`fill`\|`none`) | — | `img` or decorative |
| `<cupri-video>` | Video (host-registered backend) | `src`, `poster`, `fit`, `label`, `controls`, `tracks` (opt-in), `volume-controls` (opt-in), `autoplay` (with `muted`), `muted`, `loop` | — | `img` + button/slider controls |
| `<cupri-video-tracks>` | Opt-in collapsible audio/subtitle form for a track-capable video | `src`, `label` | — | button + track choices |
| `<cupri-icon>` | Vector icon (current text colour) | `name`, `size` (24), `aria-label`? | — | `img` or decorative |
| `<cupri-badge>` | Small pill label | — | text/HTML | — |
| `<cupri-chip>` | Pill with optional close icon | `closable` | text/HTML | — |
| `<cupri-avatar>` | Circular initials | `initials` | — | — |
| `<cupri-card>` | Padded rounded surface | — | arbitrary | — |
| `<cupri-divider>` | Horizontal rule | — | — | `separator` |
| `<cupri-stat>` | Metric value + caption | `value`, `label` | — | — |
| `<cupri-markdown>` | Renders a Markdown subset — `#`…`######` headings, `**bold**`, `*italic*`/`_italic_`, `~~strike~~`, inline `` `code` `` + fenced ```` ``` ```` blocks, `-`/`*` bullet lists, `1.`/`1)` ordered lists, `> ` blockquotes, `---` rules, `[text](url)` links, `![alt](src)` images, blank‑line paragraphs — into the toolkit's own elements (never raw HTML) | `text` (bindable; falls back to the element's own text) | Markdown text (when no `text` attr) | — |

### Navigation & disclosure

| Element | Purpose | Key attributes | Bind | Children | role |
|---------|---------|----------------|------|----------|------|
| `<cupri-tabs>` | Tab strip; one panel at a time | `value` = active tab `id` | `value` | `<cupri-tab id="…" label="…">panel…</cupri-tab>` | `tablist`/`tab`/`tabpanel` |
| `<cupri-accordion>` | Collapsible sections | — | — | `<cupri-accordion-item label="…" open="{{…}}">…</cupri-accordion-item>` | item hdr `button` |
| `<cupri-tree>` | Hierarchical tree | — | — | nested `<cupri-tree-item label="…" open="{{…}}">…</cupri-tree-item>` | `tree`/`treeitem` |
| `<cupri-carousel>` | Horizontal strip of panels | `peek`, `slide-width`, `gap` | — | `<cupri-slide>…</cupri-slide>` | — |
| `<cupri-reorder>` | Drag‑to‑reorder list: drag a row by its grip and the others slide to open a gap; on drop, the document's `OnReorder(e => …)` fires with the item's old/new index (typically reorders the bound model list) | — | — | `<cupri-reorder-item>…</cupri-reorder-item>` (often `data-repeat="List"`) | — |
| `<cupri-board>` | Kanban: a row of `<cupri-reorder>` columns. Drag a card's grip within a column or across to another (source closes its gap, target opens one, the card follows the pointer); `OnReorder` carries the source `List`/`From` and target `ToList`/`To` | — | — | column wrappers, each holding a `<cupri-reorder>` | — |
| `<cupri-split>` | Resizable panels with draggable dividers (auto‑inserted between panels); drag a divider to grow one panel and shrink its neighbour. `vertical` stacks them; nestable. Give it a bounded size | `vertical` | — | `<cupri-split-panel size="N">…</cupri-split-panel>` (`size` = initial share) | — |
| `<cupri-virtual>` | Virtualized scroll list: windows a `data-repeat` to just the rows in view (+ buffer), with spacers keeping the full scroll extent — thousands of rows, only ~a screenful in the DOM. Rows may be ANY height: `item-height` is the estimated pitch, and each materialised row's real height is measured back and replaces it (scroll-anchored, so nothing jumps). `anchor="bottom"` makes it a chat log — opens at the bottom, follows appends while the user is there, releases on scroll-up; prepend history via `CupriDocument.VirtualListInserted` before `Refresh`. **The height comes from LAYOUT** — CSS, a `@media` rule or a flex parent — unless `height` names a number, which is written as an INLINE height and beats every stylesheet rule. The binder windows off the measured box either way, so a list fills the space its chrome leaves. With no rule sizing it, a list is 300px (from this component's own stylesheet, which anything of yours overrides) | `height` (a number, or `auto`/omitted for layout), `item-height` (px, estimate), `anchor` (`bottom`) | — | one `data-repeat` child | `list` |

```html
<cupri-tabs value="{{Tab}}">
  <cupri-tab id="general" label="General">…</cupri-tab>
  <cupri-tab id="advanced" label="Advanced">…</cupri-tab>
</cupri-tabs>
```

### Data

| Element | Purpose | Key attributes | Children | role |
|---------|---------|----------------|----------|------|
| `<cupri-table>` | Flex table | — | `<cupri-row>` → `<cupri-cell>` | `table` |
| `<cupri-row>` | Table row | `header` (flag) | `<cupri-cell>` | `row` |
| `<cupri-cell>` | Table cell | — | text/HTML | `cell` / `columnheader` |

```html
<cupri-table>
  <cupri-row header><cupri-cell>Name</cupri-cell><cupri-cell>Score</cupri-cell></cupri-row>
  <cupri-row><cupri-cell>Ada</cupri-cell><cupri-cell>99</cupri-cell></cupri-row>
</cupri-table>
```

### Charts

Simple data‑viz drawn with the same rounded‑box + stroke paint (no canvas/SVG). Every chart takes its
data **either** as a `values="1,2,3"` string — bindable to a model, e.g. `values="{{Series}}"` — with an
optional `labels="…"`, **or** as child elements when you need per‑item control. Bars scale to `max` (or
the largest value); line/sparkline auto‑scale to the data's range. All are theme‑aware. Bars, stacked
segments, line points and heatmap cells show a **value tooltip on hover** (label + value) — nothing to wire up.

| Element | Purpose | Key attributes | Children | role |
|---------|---------|----------------|----------|------|
| `<cupri-bar-chart>` | Vertical bar chart. Multiple series via `<cupri-series>` children draw **grouped** (side‑by‑side) or `stacked`; `axis` adds a y‑axis + gridlines on a tidy `0..max` scale | `values`, `labels`, `max`, `axis`, `stacked` | `<cupri-bar value label color>` (one series) or `<cupri-series values color label>` (multi) | `img` |
| `<cupri-line-chart>` | Trend line(s): optional area fill, dots, `curve` (smoothing), and `axis` (y‑axis + gridlines, 0‑based). Multiple series via `<cupri-line>` children share one axis + get a legend | `values`, `labels`, `area`, `dots`, `curve`, `axis`, `color` | `<cupri-line values color label>` (multi‑series) or `<cupri-point value label>` (one series) | `img` |
| `<cupri-sparkline>` | Compact axis‑less trend (inline/stat cards) | `values`, `area`, `dots`, `curve`, `color` | `<cupri-point value>` | `img` |
| `<cupri-rolling-chart>` | Time‑series monitor (Task‑Manager style): a full‑width area line over a **fixed** `0..max` range, so newer samples scroll in from the right without the baseline jumping | `values`, `max`, `curve`, `color` | `<cupri-point value>` | `img` |
| `<cupri-heatmap>` | Grid tinted by intensity (contribution‑graph style) | `values`, `columns` (7), `max` | `<cupri-heat value>` | `img` |

```html
<cupri-bar-chart axis values="{{Sales}}" labels="Mon,Tue,Wed,Thu,Fri"></cupri-bar-chart>
<cupri-line-chart axis values="4,8,5,10,7" area dots curve></cupri-line-chart>

<!-- grouped (or add `stacked`) multi-series bars -->
<cupri-bar-chart axis labels="Q1,Q2,Q3,Q4">
  <cupri-series label="2023" values="10,15,12,18" color="#4682B4"></cupri-series>
  <cupri-series label="2024" values="14,19,16,25" color="#B87333"></cupri-series>
</cupri-bar-chart>

<!-- multiple lines on one shared axis (with a legend) -->
<cupri-line-chart curve labels="W1,W2,W3,W4">
  <cupri-line label="Prod"    values="4,8,5,10"></cupri-line>
  <cupri-line label="Staging" values="6,5,7,6"></cupri-line>
</cupri-line-chart>
<span>Revenue $8.9k</span> <cupri-sparkline values="3,5,4,6,8,7,9,11" area></cupri-sparkline>
<cupri-heatmap columns="7" values="0,1,2,4,1,0,3, 2,3,1,0,4,2,1"></cupri-heatmap>

<!-- per-item control via children -->
<cupri-bar-chart>
  <cupri-bar value="12" label="A" color="#B87333"></cupri-bar>
  <cupri-bar value="19" label="B"></cupri-bar>
</cupri-bar-chart>
```

Sizing: charts fill their box (cap with `max-width`/`height`); the line/sparkline stroke width is
`data-cupri-width` (default 2). Line width and dots ride on the engine's polyline paint command.

**Rolling monitors.** `<cupri-rolling-chart>` renders whatever window it's given — the "rolling" comes
from the *model*: keep a fixed-size ring buffer of recent samples, expose it as the bound `values`
string, and let a refresh cadence re-bind it. Its fixed `0..max` range (unlike the auto-scaling line
chart) keeps the baseline still as samples scroll. The showcase's Diagnostics page uses one for live
RAM, appending a sample per second (via `CupriApp.RefreshIntervalSeconds`).

### Feedback

| Element | Purpose | Key attributes | Children | role |
|---------|---------|----------------|----------|------|
| `<cupri-alert>` | Coloured banner + icon | `type` (`info`\|`success`\|`warning`\|`error`) | message | `alert` |
| `<cupri-spinner>` | Rotating loader | — | — | `progressbar` |
| `<cupri-skeleton>` | Pulsing placeholder | — | — | — |

### Overlays

All overlays take a two‑way `open` flag. Clicking a backdrop or the trigger toggles it; focus is
trapped while open. The three scrim overlays — `<cupri-dialog>`, `<cupri-drawer>`, `<cupri-shelf>` —
also take a two‑way **`blur`** flag: when set, the page behind them is frosted (a `backdrop-filter`
blur, see Styling). Bind it to a switch inside the panel to let the user toggle it live.

| Element | Purpose | Key attributes | Bind | Children | role |
|---------|---------|----------------|------|----------|------|
| `<cupri-dialog>` | Modal dialog + backdrop | `open`, `blur` | `open`, `blur` | content | `dialog` (modal) |
| `<cupri-drawer>` | Slide‑in edge panel | `open`, `side` (`left`\|`right`), `blur` | `open`, `blur` | content | `dialog` (modal) |
| `<cupri-shelf>` | Bottom sheet — full‑width panel that rises from the bottom edge, rounded top + grab handle | `open`, `blur` | `open`, `blur` | content | `dialog` (modal) |
| `<cupri-popover>` | Anchored panel below a trigger | `label` (“More”), `open` | `open` | panel content | panel `dialog` |
| `<cupri-menu>` | Dropdown menu (rows fly out into submenus — see below) | `label` (“Menu”), `open` | `open` | `<cupri-menu-item icon="…">Label</cupri-menu-item>` | `menu`/`menuitem` |
| `<cupri-context-menu>` | Right-click menu on a region (opens at the pointer; same items + submenus) | — | — | region content + `<cupri-menu-item>`s | `menu`/`menuitem` |
| `<cupri-command-palette>` | Modal fuzzy-search over commands; auto-focus, type-to-filter, ↑/↓ + Enter | `open`, `value` (query) | `open`, `value` | `<cupri-command data-set-path="…" data-set-value="…">`s | `dialog`/`option` |
| `<cupri-tooltip>` | Anchored bubble — shows on **hover** by default; `open="true"` pins it | `text`, `open` | `open` | trigger element(s) | bubble `tooltip` |
| `<cupri-toast>` | A single transient corner message (bind its visibility) | — | — | message | `status` |
| *`doc.Toast("…")`* | Engine-owned toast **stack**: raise from code; each slides in bottom-right, stacks, auto-dismisses | — (call `doc.Toast(msg, kind)`) | — | — | `status` |

```html
<cupri-button class="open-dlg">Open</cupri-button>
<cupri-dialog open="{{DialogOpen}}">
  <h3>Confirm</h3><p>Are you sure?</p>
</cupri-dialog>
```
```csharp
doc.OnClick(".open-dlg", _ => { model.DialogOpen = true; }); // handler mutates the bound flag
```

**Fly-out submenus.** A `<cupri-menu-item>` that contains its own `<cupri-menu-item>`s becomes a
submenu: it shows a chevron and, on hover, reveals its children in a panel to the right. Give the
parent row a `label` for its own text (its children are the panel, not the label). Nesting works to
any depth. The panel opens on hover alone — no `open` flag or handler — and is flush to the row, so
there's no gap to fall through and dismiss it. It prefers the right side, flips left when needed,
and clamps to the viewport when neither side has enough room.

```html
<cupri-menu label="File">
  <cupri-menu-item icon="download">Download</cupri-menu-item>
  <cupri-menu-item icon="layers" label="Move to">   <!-- has children ⇒ flies out -->
    <cupri-menu-item icon="home">Home</cupri-menu-item>
    <cupri-menu-item icon="clock" label="Recent">   <!-- nests further -->
      <cupri-menu-item>This week</cupri-menu-item>
    </cupri-menu-item>
  </cupri-menu-item>
</cupri-menu>
```

**Right-click menus.** `<cupri-context-menu>` attaches a menu to a region: its non-item children **are**
the region, and its `<cupri-menu-item>`s (fly-out submenus included) open at the pointer on right-click.
Wire an item the usual way — a class + `OnClick`, or `data-set-path`; picking a leaf row runs its action
and closes the menu. An outside click, Escape, or a scroll dismisses it.

```html
<cupri-context-menu>
  <div class="card">Right-click me</div>            <!-- the region -->
  <cupri-menu-item class="rename" icon="edit">Rename</cupri-menu-item>
  <cupri-menu-item class="del" icon="trash">Delete</cupri-menu-item>
</cupri-context-menu>
```
```csharp
doc.OnClick(".rename", _ => { /* … */ });           // items are ordinary clickable rows
```

**Command palette.** `<cupri-command-palette open value>` is a modal fuzzy-search over commands. Bind
`open` (a button toggles it) and `value` (the query); when it opens the search auto-focuses, typing
filters the `<cupri-command>`s (substring on their label), ↑/↓ move a highlight and Enter runs it,
clicking runs it — each command's `data-set-path`/`data-set-value` navigates or sets a model field the
app reacts to, and running one closes the palette. Escape or the backdrop dismisses it.

```html
<cupri-command-palette open="{{PaletteOpen}}" value="{{PaletteQuery}}">
  <cupri-command icon="bar-chart" data-set-path="Section" data-set-value="charts">Go to Charts</cupri-command>
  <cupri-command icon="eye" data-set-path="DarkMode" data-set-value="true">Enable dark mode</cupri-command>
</cupri-command-palette>
```

**Toast stack.** For fire-and-forget notifications, call `doc.Toast(message, kind)` from code — no markup
or model flag. Each toast slides into the bottom-right corner, stacks under any already showing, sits a
few seconds, then slides out and is removed. `kind` may be `"success"` or `"error"` to tint it.

```csharp
doc.OnClick(".save", _ => { Save(); doc.Toast("Changes saved", "success"); });
```

---

## 7. Presentation & scaling

`CupriApp.Present(windowW, windowH)` returns a `PresentInfo(LogicalWidth, LogicalHeight, Scale)` —
the logical viewport the document lays out at and a scale factor the host applies. Common strategies:

Each is a named constructor on `PresentInfo`, so the arithmetic is written once in the engine
rather than re-derived per app:

| strategy | call | behaviour |
|---|---|---|
| **Responsive** (default) | `PresentInfo.Responsive(w, h)` | lay out at the window, scale 1 — reflows like a web page |
| **Fixed** | `PresentInfo.Fixed(designW, designH)` | one size always; a bigger window reveals background, no reflow |
| **Zoom** | `PresentInfo.Zoom(w, h, factor)` | fixed logical size, hard scale — like changing display DPI |
| **Hybrid zoom** | `PresentInfo.Hybrid(w, h, designW, designH)` | zoom the tighter axis to design size, reflow the longer one |
| **Adaptive** | `PresentInfo.Adaptive(w, h, designW, designH)` | Hybrid above the design size, Responsive below it — spends surplus, never crushes |

**Hybrid** is the usual choice for mixed content: pure Zoom letterboxes, and pure Responsive lets a
narrow window crush a layout that assumed room. One line in your app:

```csharp
public override int Width  => 940;      // the size the layout was designed at
public override int Height => 720;
public override PresentInfo Present(float w, float h) => PresentInfo.Hybrid(w, h, Width, Height);
```

**If that design size is a DESKTOP one and the app also has to meet a phone, use `Adaptive`
instead.** Hybrid scales down as readily as up, and the logical viewport is `window / scale` — so
below the design size the viewport comes out *wider* than the design, no `@media (max-width: …)`
can ever match, and the only thing that happens is that everything gets smaller. A 1280-wide design
on a 412dp phone lays out at 1280 logical and paints at 0.32x: 14px text at about 4.5dp, with no
breakpoint able to fire. `Adaptive` floors the scale at 1, which hands the phone back its own
width. (A layout designed phone-first wants no override at all — `Responsive` is the default, and
there logical pixels *are* density-independent pixels.)

The host repaints on demand — after input, on the `RefreshIntervalSeconds` cadence, or while
something animates — so an idle page costs ~nothing.

**"~nothing" is drawing nothing, not doing nothing.** The loop itself goes on turning: a desktop
window looks 60 to 125 times a second and a browser page runs a frame callback on every refresh,
each deciding there is nothing to do. `CupriApp.SleepWhenIdle => true` stops that. A window waits
for the operating system to hand it an event and a page stops asking for frames, and both look
four times a second in case something changed that nobody announced.

| Ends the wait at once | Found on the quarter-second heartbeat |
|---|---|
| Any input the window or page receives | A value changed from another thread without `doc.Post` |
| `doc.Post`, from any thread (desktop) | `doc.Post` and a finished image load, in a browser |
| A remote image or a surface frame arriving (desktop) | A file the dev tools are watching |
| An assistive-technology request | |
| The next `RefreshIntervalSeconds` tick | |

It never sleeps while something animates, while a controller the host reads is connected (a pad is
polled, not announced — `doc.HostGamepadInput = HostGamepad.None` if the app has no use for one),
while a second window is open, or while the dev tools are showing. Off by default; Android has
always worked this way and does not consult it. `CUPRIFACE_LOOP_DEBUG=1` makes a desktop window say
once a second what its loop did and why it did not wait:

```
[CupriFace] loop: 0 drawn, 4 idle checks, 4 waited
[CupriFace] loop: 61 drawn, 0 idle checks, 0 waited (awake because something is animating)
```

### Display scaling is not your `Present` scale

The window sizes you receive are **logical**, already divided by the monitor's scale. Your `Present`
factor multiplies with the monitor's rather than replacing it:

| symbol | what it is | who chooses it |
|---|---|---|
| **D** | monitor scale — 1.5 at 144 DPI, 2 on Retina | the OS |
| **P** | `PresentInfo.Scale` | your app |
| **T** | `D × P` — what actually reaches the canvas, surfaces, damage and screen readers | neither, it is the product |

So a `Hybrid` app on a 150% monitor is asked to present into a 1280×720 logical window (not the
1920×1080 framebuffer), and paints at `1.5 × P`. Nothing in your app needs to know D — pointer
coordinates and layout are already in logical units by the time you see them.

Desktop windows are DPI-aware by default. Two knobs turn it down:

```csharp
public override bool DpiAware        => false;  // pre-#137 behaviour: physical pixels, OS stretches
public override bool TrackMonitorDpi => false;  // aware, but stop following the window between monitors
```

`CUPRIFACE_DPI=0` in the environment does the same as `DpiAware => false` without a rebuild. If your
executable's manifest already declares an awareness, that wins — CupriFace does not override it.

---

## 8. Writing your own component

A component maps one tag to a themed primitive subtree. Implement `ICupriComponent` (or extend
`ComponentBase` for helpers) and add it to the registry.

```csharp
using AngleSharp.Dom;
using CupriFace.Components;

public sealed class StarsComponent : ComponentBase
{
    public override string Tag => "my-stars";      // cupri- is the engine's; use your own prefix

    // Default CSS merged into the stylesheet, BEFORE the app's own — so the app can restyle it.
    public override string DefaultCss => """
        .my-stars { display:inline-flex; gap:2px; color:#B87333; }
        .my-stars-empty { opacity:.25; }
        """;

    public override void Expand(IElement el)
    {
        var value = (int)Num(el, "value", 0);     // helper: parse attribute → number
        el.SetAttribute("role", "img");
        el.ClassList.Add("my-stars");
        // Filled stars for the score, dimmed stars for the rest (icon names come from the built-in set).
        // Markup, not InnerHtml: the same result, without parsing the same string on every rebuild.
        el.Markup = string.Concat(Enumerable.Range(0, 5)
            .Select(i => IconMarkup("star", 18, i < value ? "" : "my-stars-empty")));
    }
}

// In a CupriApp: public override ComponentRegistry Components => base.Components.Add(new StarsComponent());
var registry = ComponentRegistry.Default().Add(new StarsComponent());
```

**`Expand` runs on every rebuild — every click, keystroke and model change — unless you say it
need not.** A rebuild keeps the parts of the page where nothing bound has changed, expanded
components and all (`CupriDocument.ReuseUnchangedMarkup`), but only where it knows a component
would have expanded to the same thing. It knows that of the built-in controls. Of yours it assumes
the opposite, which is always correct and costs the expansion. If `Expand` reads nothing but the
element it is given — its attributes and what is between its tags — declare it:

```csharp
public sealed class StarsComponent : ComponentBase, IStableExpansion { … }
```

Do **not** declare it for a component that reads a clock, a static, a service, a file, the
element's parent or the rest of the document: its markup would stop following the thing it reads,
with no error anywhere. `doc.LastRebuild` says how many units a rebuild kept and how many it made,
and `doc.ReuseUnchangedMarkup = false` is how to rule this out when something does not update.

It matters twice over for a page that refreshes on a timer. A `Refresh()` whose only changes are
plain text and `class`/`style`/`title`/`aria-*` attributes outside any component is not a rebuild
at all — the values are written into the document that is there (`doc.LastRebuild.Patched`) — and
one that changed nothing costs a few kilobytes. But a page SHOWING a component that is not known to
be stable is rebuilt on every refresh, since only expanding it again says what it would draw. So a
ticking value is cheapest as text in your own markup (`<span>{{Uptime}}</span>`), and dearest as an
attribute of a control (`<cupri-stat value="{{Uptime}}">`), which the control has to expand to show.

**`Add` refuses a tag that is already registered** (`ComponentConflictException`, naming the owner).
To override a control on purpose, say so with `Replace` — see *Overriding* below. The original
`Register` still works and still lets the last registration win, but the doctor now reports a
second registration of a tag as `CF0022`, because from the outside an override and a collision look
the same.

`ComponentBase` helpers: `Str(el,name,fallback)`, `Num(el,name,fallback)`, `Flag(el,name)`,
`Percent(value,min,max)`, `IconMarkup(name,size,cssClass?)`, `NextId()` (unique anchor id).
Expansion runs **after** binding (so components see concrete values) and repeats up to 8 passes, so a
component may emit other `cupri-*` elements.

### Interactive `data-*` hooks

If your component should be interactive, emit the hooks the engine already understands (the same ones
the built‑ins use), rather than reinventing input handling:

| Hook | Engine behaviour |
|------|------------------|
| `data-bind-<attr>` | Two‑way binding target (write model on interaction). Generated automatically from a pure `{{…}}` attribute. |
| `data-set-path` + `data-set-value` | Click writes `value` to the model path (tabs, options, tree/tab selection). |
| `data-cupri-toggle="<id>"` | Click toggles the nearest bound `open` (menus, popovers, accordions). |
| `data-cupri-dismiss` | Click closes the nearest overlay (backdrops). |
| `data-cupri-step="±1"` | Stepper button; adjusts the nearest numeric field (`data-min`/`data-max`/`data-step`). |
| `data-cupri-anchor="<id>"` + `data-cupri-placement="top\|bottom"` | Position a popup relative to an anchor. |
| `data-focus-scope` | Trap focus within this subtree while it's the top overlay. |
| `data-cupri-icon="<path>"` | Render vector icon path (produced by `IconMarkup`). |

### Behaviour: `ICupriBehaviour`

When the hooks above are not enough, a component brings its own handlers. Implement
`ICupriBehaviour` next to `ICupriComponent`; the document calls `Attach` **once per document** and
the component registers ordinary document handlers keyed on attributes its own markup emits:

```csharp
public class CounterComponent : ComponentBase, ICupriBehaviour
{
    public override void Expand(IElement el)
    {
        // value="{{Guests}}" arrives as value="2" plus data-bind-value="Guests" — the binder marks
        // every pure binding, so the path to write back is one attribute away.
        el.SetAttribute("data-leaf-path", el.GetAttribute("data-bind-value") ?? "");
        el.RemoveAttribute("data-bind-value");   // that one also means "a text field" to the engine
        el.InnerHtml = "<cupri-button data-leaf-step='1'>+</cupri-button>";
    }

    public void Attach(CupriDocument doc) =>
        doc.OnAction("data-leaf-step", e =>
        {
            var path = e.Element.Closest("[data-leaf-path]")!.GetAttribute("data-leaf-path")!;
            var now = Convert.ToInt32(BindingEngine.Resolve(e.Model, path));
            return BindingEngine.TrySet(e.Model, path, now + int.Parse(e.Value));   // true → refresh
        });
}
```

- **Key handlers on attributes, never on elements.** The DOM is rebuilt from the template on every
  model change and keystroke; an attribute-keyed handler finds the markup again in whichever DOM is
  current, so it survives every rebuild with nothing re-attached.
- **Per-document state goes inside `Attach`** (a closure): one component instance serves every
  document using the registry.
- The seams: `OnAction` (click and keyboard activation), `OnPointer` / `OnManipulate` (drags,
  gestures), `OnWheel`, `OnSubmit`, `OnContext`, `OnRebuilt` (the freshly expanded DOM). Prefix your
  attributes (`data-leaf-*`) so two libraries cannot answer each other's clicks.
- Attached in `UseComponents`, or at the next rebuild for a component added later. There is no
  detach: compose the registry, then hand it over.

### Component libraries

A library of components is an ordinary NuGet class library — markup and CSS in its own `Assets/`,
embedded in its own assembly — with one `ICupriComponentLibrary` and an extension method:

```csharp
public sealed class LeafControls : ICupriComponentLibrary
{
    public string Name => "Leaf.Controls";
    public string Prefix => "leaf-";                         // every tag must carry it
    public IEnumerable<ICupriComponent> Components => [new CounterComponent(), new CardComponent()];
    public string Css => Assets.Leaf.Css.ReadText();         // shared tokens (optional)
}
public static ComponentRegistry AddLeafControls(this ComponentRegistry r) => r.Add(new LeafControls());

// the app
public override ComponentRegistry Components => base.Components.AddLeafControls();
```

A library is added **whole or not at all**: any tag without its prefix, or already registered,
refuses the lot. A library only adds tags — replacing one is the app's call. Everything is
constructed in code, so it is trim- and NativeAOT-safe with nothing to configure.
`samples/ComponentLibrary` is a complete one (counter with behaviour, card with a markup template,
status pill) and `samples/ComponentLibraryApp` consumes it, by ProjectReference and by `.nupkg`.

A PAGE preview (`cupri preview page.html`) knows only the built-in controls: a library tag there is a
`CF0020` note and draws as a plain box, because finding a library's components from a bare page
would take reflection. Preview the BUILT app instead — `cupri preview --app MyApp.dll` uses the app's
own registry, libraries included (`samples/ComponentLibraryApp` previews this way, clean) — or check
in a test with `CupriDoctor.Check(html, css, CupriDoctor.DesktopAndPhone, registry, model)`.

### Overriding what you received

**Styles — plain CSS, no `!important`.** Component CSS is emitted in layers, all of it before the
app's stylesheet; at equal specificity later wins:

`built-ins` < `libraries` < `the app's own components and replacements` < `the app's stylesheet` < `<style>` in the markup

So `.leaf-status.down { background:#000080 }` in the app beats the library's rule of the same
selector, a library's `.cupri-button` rule beats the built-in, and `:root { --leaf-accent:… }` in the
app retunes a library's tokens — regardless of the order things were added. Specificity still beats
order, as in any cascade. **Component class names are public API** — `.cupri-button`,
`.cupri-tt-bubble`, a library's `.leaf-card` — because consumers style them; renaming one is a
breaking change.

**Code — subclass, or wrap.** Every built-in component is unsealed:

```csharp
public sealed class SquareButton : ButtonComponent
{
    public override string DefaultCss => base.DefaultCss + ".cupri-button.square { border-radius:0 }";
    public override void Expand(IElement el) { base.Expand(el); el.ClassList.Add("square"); }
}

registry.Replace(new SquareButton());                       // takes over <cupri-button>
registry.Replace(new Logged(registry.Find("leaf-card")!)); // decorate one you cannot subclass
```

| Call | Tag free | Tag taken |
|---|---|---|
| `Add(component)` | adds | throws `ComponentConflictException` |
| `Add(library)` | adds all | throws; adds none |
| `Replace(component)` | throws — a typo must not add a dead control | replaces; its CSS moves to the app layer |
| `Register(component)` | adds | replaces, recorded in `Conflicts`, doctor `CF0022` |

Override `Tag` as well and `Add` the subclass to have it beside the original. `Registrations`,
`Libraries` and `Conflicts` say what a registry holds and where each tag came from.

---

## 8.1 Touch, multi-touch, and what kind of device you're on

### Two ways an app can differ per device

CupriFace does **not** have a "mobile mode". Platform is the wrong axis: a Windows tablet is a
desktop OS with a coarse pointer and no hover, a laptop with a touchscreen is both at once, and a
docked phone with a mouse is a fine pointer on a mobile OS. What actually varies is **capability**,
so that is what the engine reports.

The host sets `doc.InputProfile` (`InputProfile.Desktop` or `InputProfile.Touch`; apps may override
it), and the engine puts it on the body as classes. That's all it does with it:

| Class | When |
|---|---|
| `cupri-fine` / `cupri-coarse` | a mouse or trackpad / a finger |
| `cupri-nohover` | there is no hover state to read |

So adapting is ordinary CSS, with no new syntax to learn and nothing to switch on in C#:

```css
.stepper-arrows            { display: flex; }
.cupri-coarse .stepper-arrows { display: none; }   /* too small to hit with a thumb */
.cupri-nohover .tooltip-hint  { display: none; }   /* nothing will ever hover it */
```

This works identically in an app's stylesheet and inside a component's own `DefaultCss`. There is
deliberately no `@media (pointer: coarse)`: it would mean teaching the CSS parser a new shape to
reach exactly what the cascade already does with a class.

### Testing touch: `TouchDriver`

Touch is not a mouse with different coordinates, so a test that drives it with `DispatchClick`
proves nothing about it: touch activates on finger-**up**, so a press that turns into a scroll must
never press what it began on, and that deferral is the one behaviour a click cannot exercise.

`TouchDriver` (in `CupriFace.Interaction`) is one call per gesture, on a clock it owns — headless,
nothing sleeps, and the same script produces the same events on any machine.

```csharp
var touch = new TouchDriver(doc);
touch.Tap(x, y);                              // activates on release
touch.DoubleTap(x, y);                        // word select; TripleTap for a line
touch.LongPress(x, y);                        // the context menu
touch.Swipe(x, y, dy: -180);                  // scroll, and stop where the finger left it
touch.Fling(x, y, dy: -180);                  // …or let go moving; then call doc.Animate(t)
touch.Pinch(cx, cy, gapFrom: 40, gapTo: 160); // two fingers → an OnPointer handler
touch.Cancel();                               // the platform took the gesture away
```

Three things it gets right that are easy to get wrong by hand: a **long press** only fires when the
host ticks its deadline (down and up alone just give you a tap); a **fling's** momentum comes from
the velocity of the last 100 ms before release and then needs frames to play out, while a **swipe**
pauses before lifting so it deliberately does not fling; and a swipe on a slider, scrollbar thumb,
reorder handle or split divider is a **drag from the first contact** rather than a deferred tap.

`new TouchDriver(doc, new TouchOptions { SlopPx = …, LongPressSeconds = … })` moves the thresholds,
for testing a gesture at its boundary. `Input` exposes the recogniser underneath for anything the
verbs do not cover.

### Controller focus: `doc.MoveFocus` and `GamepadDriver`

A controller navigates by **where controls are**, and Tab order cannot tell it that. Tab is
one-dimensional and follows the document — the right model for a form — so on a panel laid out in two
columns "down" and "next" are different controls, and only one of them is what the user pointed the
stick at.

```csharp
doc.MoveFocus(NavigationDirection.Down);      // nearest control that way, or false
```

Candidates are scored by a 45° cone (without it the nearest thing to almost any control is its
neighbour on the same row, so every direction walks the row), then a preference for anything whose
span **overlaps** the focused control, then distance along the axis of travel. That middle test is
what keeps a column a column on a **staggered** layout — a masonry panel, or a two-column form with
one tall field — where the next control down this column is further away than something sitting level
with the gap in the next column. Scored on distance alone, the selection drifts sideways as the user
holds Down. An even grid will not show the difference: there the cone rejects the diagonal by itself.

Two behaviours to design around. **It does not wrap** — a stick held right stops at the right-hand
edge rather than reappearing on the left, and the `false` returned there is the hook for paging
across, nudging the panel, or doing nothing. And with nothing focused yet, **the first press enters
from the edge it travels from**: Down lands on the topmost control, not on whatever the markup
happens to begin with.

Focus on a non-text control is visible in the **accessibility tree**, not as an attribute —
`data-focus` marks an editable field, so a focused button has no attribute to look for. Read it with
`BuildAccessibilityTree(w, h)` and the node's `Focused` flag.

### The arrows as a D-pad: `doc.ArrowNavigation`

```csharp
doc.ArrowNavigation = true;                   // off by default
```

**Off is the right default for an ordinary application**, and the reason is not caution: arrow keys
there are expected to move a caret, scroll a view, and step through a radio group or a list. A
general-purpose UI that silently repurposed them would be fighting every habit its users arrived
with, and `Tab` is what moves focus in that world. **On is the right setting for a game**, or
anything else driven from a sofa — the arrows become a keyboard D-pad, so a controller and a
keyboard navigate the same panel the same way, and a controller UI can be built and tested with no
controller plugged in.

Turning it on **takes nothing away**. Everything that already consumed an arrow still does, because
each of those is decided first: a focused text field moves its caret, a slider nudges its value, a
radio group follows the ARIA pattern, a date picker takes the arrows for day navigation, a tree
expands and collapses, a reorder grip moves its row, and `Tab` still follows the document in both
modes. The only thing that changes is what an arrow does when the answer would otherwise have been
"move to the next focusable in document order" — which, on anything laid out in two dimensions, is
the case where document order is the wrong answer.

It is a settable property rather than a constructor argument, so an app can have it on for a game
board and off for the settings screen behind it. `samples/SpatialNav` is a worked example: 30
scattered boxes and an `M` key that flips the mode while you watch.

### Leaving a text field with arrows

Text fields keep their editing keys by default. TV and controller-oriented applications can opt in:

```csharp
doc.ArrowKeyNavigation = NavigationMode.Spatial;
doc.TextInputNavigation = TextInputNavigationMode.NavigateAtBoundary;
```

In single-line text and password fields, plain Up/Down moves focus. Left/Right moves the caret
until it reaches the start/end, then a further press moves focus if there is no selection and a
neighbouring control exists. Horizontal navigation does not wrap. If Up/Down finds no spatial
target, it uses previous/next Tab order, which wraps within the current focus scope. Dialogs keep
focus contained. Keyboard moves respect `KeyboardNavigation` and `ArrowKeyNavigation`; controller
keys retain spatial navigation independently of those keyboard settings.

The default is `TextInputNavigationMode.Edit`. Modified arrows, numeric and multiline fields,
active suggestions and the key that commits an IME composition retain their editing behaviour.
Registered shortcuts run before this policy. No host-specific key handler is needed.

### Corners: `doc.DiagonalNavigation`

```csharp
doc.DiagonalNavigation = true;                // off by default; needs ArrowNavigation on
doc.DiagonalWindowSeconds = 0.08;             // …and this is exactly the latency it adds
```

Two arrows pressed together become **one** move to the corner. Without it they are two moves, and
**where you end up depends on which key the hardware reported first** — on a staggered two-column
layout, Right-then-Down and Down-then-Right land on different controls and neither is the one
actually sitting on the diagonal. That is not a tuning problem; it is a race, and a user pressing
both keys cannot predict which side of it they will get.

**There are two ways it can decide that, and they are not equally good.**

A host that forwards key releases — `doc.ReportsKeyUp = true` plus `DispatchKeyUp(key)`, which the
desktop host does on both its GL and SDL paths and the Android host does too — gets the *exact*
answer: were the two keys down at
the same time? That is a fact about the keyboard, not an inference from timing, so it holds whether
the gap was 20 ms or 300 ms, **nothing is ever delayed**, and there is no number to tune. Such a
host should also call `ReleaseAllKeys()` when its window loses focus: the key-up for anything down
at that moment is delivered to whoever gains focus, never to you, so the key would stay "held" for
the rest of the session and every later arrow would read as half a corner.

Everything below describes the **fallback** for a host that only reports presses.

The cost is unavoidable: to know whether a second key is coming, the first one has to wait. **Every**
arrow press is therefore held for up to `DiagonalWindowSeconds` before anything moves, which is why
this is off by default — a UI that never wants diagonals should not pay for them.

**`DiagonalWindowSeconds` is the one number to turn when corners "do not work".** Two keys a hand
meant to press together are not simultaneous: the skew is routinely 50–100 ms and varies by person,
keyboard, and how the two keys sit under the fingers. Set it too short and deliberate pairs read as
two separate moves, which looks exactly like the feature being broken rather than like a threshold
being missed. Set it too long and every single press feels sluggish. The 0.08 default is a
compromise, not a constant of nature — an app that knows its users should tune it, and one that
cannot should think hard about whether it wants diagonals at all.

The held press is released on a clock, the same way a masked field re-masks itself, so **it needs a
host that calls `Animate`**. Two separate signals matter here and both report true while a press is
waiting: **`HasActiveAnimations`**, which every host polls to decide whether to draw a frame at all,
and **`HasActiveTransitions`**, which decides whether to call `Animate` within that frame. Setting
only the second is invisible — no frame happens, so `Animate` is never reached, the press is never
released, and it sits there until the next press merges with it however much later. (That is not
hypothetical; it shipped in the first cut of this feature.) A test must call `Animate` itself,
exactly as it must after a fling.

**A thumbstick needs none of this.** It reports a vector, so "down and right" arrives as a single
reading and the corner is simply what it says — `new GamepadDriver(doc)` resolves eight sectors with
no window and no latency. Leave `diagonals` unset and it follows the document's
`DiagonalNavigation`, which is what a host wants: the app has already said whether this UI has
corners, and a host answering again could disagree with it (a stick producing corners in a UI whose
keyboard refuses to). Pass a value only to pin the behaviour, as a test does.

**The deadzone belongs to the app.** `doc.GamepadDeadzone` (default 0.5, clamped to 0.05–0.95) is
how far a stick must travel before it counts as pushed, and it is set in `Configure` beside
`ArrowNavigation` rather than on the driver — because the *host* builds the driver, so anything
fixed at construction is a value an integrating developer could never reach. It is read per call, so
an app can retune it at runtime (a settings screen, or a per-controller profile). Too low and a worn
stick creeps the selection while nobody is touching it; too high and a deliberate push is ignored —
and pads genuinely differ, so this is not a number the engine can be right about on its own.

**On desktop a controller is wired to the keyboard's own events.** The D-pad raises the same
`EditKeyPressed`/`EditKeyReleased` an arrow key does, and A/B raise Enter/Escape — so a pad inherits
directional navigation, corner moves decided from what is still held, activation and overlay
dismissal without a parallel path that could drift from the keyboard's. It is also what Android gets
for free, since the OS reports a controller D-pad as the same keycodes an arrow key produces, so the
two hosts behave identically rather than merely similarly. Only the *stick* needs its own handling,
being an axis rather than a press: the host feeds it to a `GamepadDriver`, which takes its deadzone
and its corner policy from the document, so the app's settings govern a pad as well. Both desktop
windows do this — the GL one through Silk.NET's `IGamepad` (with Silk's own deadzone turned off, so
`GamepadDeadzone` is the only one that applies), the software fallback through SDL's controller
events. Pads connected after launch work on both.

**Inside a `data-repeat`, a binding can still see the model the list came from.** Names resolve
innermost-first — the item, then whatever it is nested in, then the model — so a row can reference a
model-level flag without it being copied onto every item:

```html
<body class="{{Theme}}">
  <div class="row" data-repeat="Rows">{{Name}} — {{Theme}}</div>
</body>
```

The item wins where both have a name, or every row would show the same value. One sharp edge: an item
property that exists and is *null* does not stop the search, so an outer name answers instead —
telling "no such name" from "that name is null" is impossible for a model using the generated
accessor, and a rule that behaved differently depending on how a model opted into binding would be
the worse trap.

**Style the selection yourself with `:focus`.** A focused control carries `data-focus`, and
`:focus` and `:focus-visible` are rewritten to it — so `.tile:focus { … }` styles whatever the
selection is, which for a game is usually a fill and an inset edge rather than a ring:

```css
.tile:focus { background:#584e35; box-shadow: inset 0 0 0 3px #f3ce7c; outline: none; }
[data-focus] { outline: none; }    /* …or take the ring off document-wide */
```

**`outline: none` is what suppresses the engine's ring**, the same idiom as on the web; setting your
own `outline` replaces it too. Before this, `button:focus` was a rule that could never match — the
attribute was set only on an editable field — and `outline: none` did nothing, so an application
wanting its own selection styling had to track the selection itself and style a class of its own.

An editable field's `data-focus` still means the narrower thing, that the caret is in it. That is what
lets a combobox reveal its list while being typed into, and why keyboard focus resting on a field does
not mark it a second time.

**`doc.ArrowKeyNavigation` says HOW arrows move** — `Sequential` (the default: document order, Tab
by another name), `Spatial` (a D-pad: the nearest control in that direction), or `Disabled`.

It replaced a boolean, and the reason is worth knowing because it was a real bug in a real
integration: `ArrowNavigation = false` read as "arrows off" and **meant "arrows move in document
order"**. An application driving focus through its own model found the engine moving the selection
underneath it. `Disabled` is the state the boolean could not express. The old property still works and
still means what it meant; it is only marked obsolete.

`Disabled` stops *navigation*, not a control's own arrow behaviour — a focused slider still nudges and
a radio group still follows the ARIA pattern, because those belong to the control.

**`doc.KeyboardNavigation` says WHETHER the keyboard navigates at all** — `Tab`, the arrows,
`Enter`/`Space` to activate, `Escape` to dismiss:

```csharp
doc.KeyboardNavigation = InputRoute.Consume;   // I steer; report these handled so the host stays out
doc.KeyboardNavigation = InputRoute.Ignore;    // …same refusal, but let the host do its own thing
```

The difference between the two "no" answers is not pedantry: `DispatchKey` returns whether the engine
handled the key, and the desktop host exits fullscreen on an Escape the document did not take. **Only
while no text field has focus** — typing is not navigation, and an app saying "I steer" is not asking
for its search box to stop working. Before this, an application had to register no-op handlers on
eight keys to get the same effect.

**`doc.Gamepad` is THE driver — share it, don't make another.** A driver holds which direction is
currently held, which is what turns a continuous axis into discrete moves. Two drivers hold that
twice, so a stick seen by both the host and an app's own reader moves the selection two squares per
push. Shared, the duplicate collapses on its own: the second source reports a direction the first
already claimed and `Stick` returns false. Deadzone and corner policy come from the document, so
every source agrees about them by construction.

**`doc.HostGamepadInput` narrows the HOST's pad, one capability at a time** — for an app with its
own input source: a Linux evdev reader, a HID device, a pad over a network.

```csharp
doc.HostGamepadInput = HostGamepad.Dpad | HostGamepad.Buttons;   // my reader owns the sticks
doc.HostGamepadInput = HostGamepad.None;                         // …and everything else too
```

They are independent because that is the shape such an app actually has: it usually owns the
**sticks**, because it wants the raw axes for something else, and would still like the host's D-pad
and buttons to work. The old boolean could not say that, so an app took over everything and then
reimplemented the half it never meant to. (`HostGamepadNavigation` still works and still means
None/All; it is obsolete.)

It narrows the HOST's pad, never the keyboard: arrows, Enter and Escape are unchanged, because a
person at a keyboard is not the thing being arbitrated. And it never touches `doc.Gamepad`, which is
how your own source gets in.

**A pad is ROUTED as a pad**, which matters because of how one arrives. Every host delivers a D-pad
and its face buttons as the `EditKey`s they stand for — correct, and for a while it meant the
document could not tell a controller from the keyboard beside it. Hosts call
`doc.DispatchGamepadKey(key, down)` and `doc.DispatchGamepadStick(x, y)`, which apply
`HostGamepadInput` and mark the event as a controller's, so the policy lives in the document rather
than being re-derived by four hosts that could come to disagree. Two consequences:

- **`KeyboardNavigation` does not apply to a pad.** "I navigate, not you" is a statement about the
  keyboard. It used to silence the controller too, which is the same bug as the confirm one fixed in
  v0.33.0-alpha.6, in the one path that still had it.
- **A pad navigates by geometry whatever `ArrowKeyNavigation` says.** That setting exists because
  repurposing the arrow keys fights habits a user arrived with; a D-pad has no such habit, there
  being nothing else for it to mean. Left to the keyboard's setting, a host D-pad moved in *document
  order* by default while the stick beside it moved by geometry — one pad disagreeing with itself.

A hat still pairs two simultaneous directions into one corner move, because a D-pad press is still
*delivered* as a key and the held-key path is untouched. Routing it through the driver instead would
have lost that silently.

#### Stick axes: y is DOWN-positive, and no host flips it

Worth stating once, because it is the kind of thing that gets "fixed" by someone who assumes the
opposite and inverts a sign that was never wrong. **Every platform CupriFace runs on already agrees
with the engine's own coordinate space** — y increases downwards — so every host passes the raw axis
straight through, and there is no negation anywhere in the pad path:

| Host | Axis | What the platform defines |
|---|---|---|
| Desktop GL (`SkiaWindow`, GLFW) | `GLFW_GAMEPAD_AXIS_LEFT_Y` | gamepad mappings follow SDL's controller database: −1 up, +1 down |
| Desktop software (`SdlSoftwareWindow`) | `SDL_CONTROLLER_AXIS_LEFTY` | −32768 up … +32767 down (scaled by 32767) |
| Android | `MotionEvent.AXIS_Y` (and `AXIS_HAT_Y`) | normalised −1.0 (up) … 1.0 (down) |
| Web | `pad.axes[1]`, standard mapping | −1.0 up, +1.0 down |

So the convention is **spec-grounded, not guessed** — but note what that does and does not settle. It
says the sign is right *if the events arrive*. Whether the host finds a pad at all is a separate
question, and the engine's own desktop and Android discovery has still never run against physical
hardware: the one integration that has used a controller in anger feeds input from its own reader,
which enters past the host entirely. The unmapped-joystick fallback (`Recognised: false`) is the
exception to the table — on a device GLFW has no mapping for, axes 0 and 1 are a convention rather
than a promise, which is exactly why that case is reported rather than assumed.

**To settle both at once with a pad in hand:** `CUPRIFACE_KEY_DEBUG=keys.log`, push the stick down,
read the file. No lines at all means discovery failed; window lines with no engine line after them
mean the events never reached the document; and a positive y in the stick lines means the axis is the
right way up.

**`doc.GamepadConnected` / `GamepadDisconnected`** tell an application what previously only a
diagnostic log knew: that a pad exists, which backend opened it (`glfw`, `sdl`, `android`, `web`),
and whether the platform actually **recognised** it. `Recognised: false` means it came in through the
joystick fallback — the axes are a guess — and is the signal for an app with its own device knowledge
to prefer its own reader. A log file cannot be branched on; this can.

**Input from your own thread goes through `doc.Post`.** A document is not thread-safe, and the way
it is unsafe is not obvious: every dispatch REBUILDS the render tree, so a reader thread calling
`GamepadDriver.Stick` is replacing the tree underneath layout and paint. There is no exception at the
call site — the test for this crashes the host with `NullReferenceException` and
`ArgumentOutOfRangeException` from several threads at once. `doc.Post(() => …)` runs the work on the
rendering thread at the start of the next frame, and `pad.PostStick(x, y)` / `PostPress` /
`PostConfirm` are the same thing for a pad. That is the seam for a Linux evdev reader, a HID device,
or anything else that arrives on its own thread.

**`doc.WasdNavigation` is for Steam, not for keyboards.** Steam Input maps a thumbstick to WASD for
games with no controller support, so a stick push can arrive as the letter `w` and nothing else — no
gamepad, no axis, just text. Off by default, and only ever acts while no text field has focus, so
typing "sword" into a search box types it. No corner moves: a letter has no release to hold.

**A pad the platform does not recognise still works.** GLFW only calls a device a gamepad if it has a
mapping for it, and SDL likewise — anything else is a plain joystick whose events both desktop
windows used to drop, so an unusual or virtual pad did nothing at all, silently. Both now fall back
to the joystick's axes 0/1 and its hat, but **only while no recognised gamepad is connected**: a
recognised device raises both families of event, and acting on both moves the selection twice per
push.

**On the web the page polls.** The Gamepad API has no events for buttons or axes, so the poll lives
in the frame loop rather than beside the keyboard listeners. Same mapping as everywhere else — D-pad
and A/B become keys, the stick feeds a `GamepadDriver` — and because a poll always sees a button go
up, the web host reports releases too, so corners are decided from held state there as well.

**On Android the driver is the host's own.** `CupriHostView.OnGenericMotionEvent` reads the stick
and hat axes — nothing read them before, so analog input was dropped entirely — and hands them
straight to a `GamepadDriver`. A controller D-pad arrives as the same `Dpad*` keycodes a keyboard's
arrows produce, so it needs nothing special; `ButtonA` maps to Enter and `ButtonB` to Escape, so a
pad activates and cancels through exactly the paths a keyboard already uses. The keyboard's waiting period is a keyboard problem,
not a navigation one.

Scoring differs for a corner, and deliberately. An orthogonal direction takes a 45° cone and then
prefers anything whose span overlaps the control you are leaving, which is what keeps a column a
column. A diagonal has no column to stay in, so it takes the whole quadrant and the nearest thing in
it. Sharing the orthogonal rule would make diagonals nearly unusable: a cone centred on the 45° line
rejects anything more sideways than 45°, which on a staggered layout is most of what the user is
aiming at.

For tests, `GamepadDriver` (also `CupriFace.Interaction`) is the `TouchDriver` counterpart, and
exists for the same reason: a stick is not a keyboard, so driving it as one tests the wrong code.

```csharp
var pad = new GamepadDriver(doc);
pad.Press(NavigationDirection.Down);          // a D-pad press: one move
pad.Stick(0.9f, 0f);                          // a stick pushed right: ONE move, then nothing…
pad.Stick(0f, 0f);                            // …until it returns to centre
pad.Confirm();                                // A / OK — the same path Enter takes
```

Three things it gets right that are easy to get wrong by hand: a **held stick moves once**, not once
per frame, so one flick does not race the selection across the panel; **drift inside the deadzone is
at rest**, which every real controller needs or the selection creeps while nobody is touching it;
and a **diagonal push picks the dominant axis**, because moving two squares for one flick feels
broken. `new GamepadDriver(doc, deadzone: …)` moves the threshold.

### Why did nothing happen? `doc.InputObserved`

Every dispatch returns one bool, and across the seam between your input code and the engine's that
bool has to carry three completely different answers: **the event never arrived**, **it arrived and
meant nothing here**, and **it was deliberately ignored because you asked for that**. They are
indistinguishable, and each has a different fix. Attach a listener and the engine says which:

```csharp
doc.InputObserved += o => Console.WriteLine(o);

// HostGamepad stick 0.00,0.90 -> Navigate "Library" handled
// Keyboard Enter -> Swallowed route=Consume handled
// Gamepad Confirm -> Activate "Play" handled
// Keyboard Backspace -> None unhandled
```

Each observation carries the `Source`, the `Input` as it arrived, the `Action` the engine took, the
`Route` policy in force, whether it was `Handled`, and the `Target` control — named the way the
accessibility tree names it, so a log line and a test assertion agree.

**Three things it is built to answer.**

**"Is the engine finding my pad at all?"** `HostGamepad` is the host's own wiring — GLFW, SDL,
Android, the browser's Gamepad API — and `Gamepad` is your own reader calling `PostStick`. They meet
in one shared driver, which is what stops a push counting twice and is also why nothing else can tell
them apart. A host D-pad arrives as the *keys* it stands for, so hosts call
`doc.AttributeInputTo(InputSource.HostGamepad)` first; the routing is unchanged, only the reporting.

**"Is my own setting doing this?"** `Route=Consume` or `Action=Swallowed` names
`KeyboardNavigation` / `ArrowKeyNavigation` as the reason. This is the single most common support
question about controller support, and it was previously unanswerable from outside.

**"Is y the right way up?"** A stick reports the **reading**, not the direction it resolved to —
`stick 0.00,0.90` rather than `Down`. A log saying "Down" is perfectly consistent with an inverted
axis; the numbers are not. Push down: **y must be positive**.

**A capability you switched off still reports.** `HostGamepadInput` turning an event away produces
`Swallowed route=Ignore`, not silence — silence would make "the host never delivered it"
indistinguishable from "the host delivered it and you told me to ignore it", which is the one
distinction this exists to draw. (It did exactly that in v0.33.0-alpha.7, reported by an integration
whose own reader owns the pad, so *every* host event took that path and its log said nothing at all.)
A turned-away stick reports **once per push** rather than once per sample, because a host polls it
every frame.

It is a **diagnostic, not a hook** — raised synchronously after the engine has acted, and it cannot
veto. An unobserved document pays one null check per event, so it is free to leave unattached. It
covers keys (down and up), directional navigation, confirm, clicks and the wheel; pointer *moves* are
deliberately excluded, since at mouse rate they bury everything else.

On desktop, `CUPRIFACE_KEY_DEBUG=keys.log` writes these lines automatically, interleaved with what
the *window* received — and the pair is what makes a controller bring-up readable, because a window
line with no engine line after it means the event never reached the document.

`samples/SpatialNav` puts the live line in its HUD: press an arrow with `M` on and then off and watch
the verdict change while the keypress does not.

### Multi-touch: `doc.OnPointer`

The engine's own gestures — tap, scroll, fling, long-press, and the drag surfaces on sliders,
scrollbars, split panes and reorder lists — are **single-pointer by design**, and the built-in
`cupri-*` elements stay that way so they keep their keyboard and screen-reader behaviour.

Everything else is yours. `OnPointer` hands you raw pointers, and what a second finger means is
your decision:

```csharp
doc.OnPointer("data-gesture", e =>
{
    if (e.Pointers.Count < 2) return true;          // true = I want this pointer
    var span = Distance(e.Pointers[0], e.Pointers[1]);
    if (e.Phase == PointerPhase.Down) _start = span;
    else _model.Scale = span / _start;
    return true;
});
```

```html
<div class="photo" data-gesture="pinch">…</div>
```

- **The attribute is the opt-in** — nothing becomes multi-touch by accident.
- **A pointer is captured on down and stays with that element** until it lifts. While it is captured
  the ordinary recognizer never sees it, which is what stops a pinch from also scrolling the page
  underneath. (This is why there is no `touch-action` equivalent: capture already solves it.)
- **Returning `false` on `Down` declines** the pointer, and it falls through to the normal gesture
  path as though you weren't there — useful when only a *second* finger is interesting.
- `e.Pointers` is every pointer that element currently holds, so pinch/rotate arithmetic is a
  two-line job. The engine computes no gesture for you: guessing what fingers mean would be worse
  than not guessing.
- `Cancel` arrives when the app is backgrounded or the surface goes away — unwind there.

### Recognised gestures: `doc.OnManipulate`

Most apps that want two fingers want the same three numbers, so the engine works them out for you:

```csharp
// COMPOSE onto a banked base — g.* is cumulative since THIS gesture began (as on every
// platform), so assigning it directly snaps your content back to 1x the moment a second
// grab starts. Bank when a gesture ends; multiply while one is live.
var live = false; double baseScale = 1, baseRot = 0, basePanX = 0, basePanY = 0;
doc.OnManipulate("data-gesture", g => {
    if (!live) { live = true; baseScale = model.Scale; baseRot = model.Rotation;
                 basePanX = model.PanX; basePanY = model.PanY; }
    model.Scale    = Math.Clamp(baseScale * g.Scale, 0.4, 3);
    model.Rotation = baseRot + g.Rotation;           // degrees
    model.PanX     = basePanX + g.PanX;              // the focal point's travel
    model.PanY     = basePanY + g.PanY;
    if (g.Phase is PointerPhase.Up or PointerPhase.Cancel && g.PointerCount <= 1)
        live = false;                                // gesture over: this result is the next base
    return true;
});
```

It is a layer **over** `OnPointer` — same attribute opt-in, same capture, no new rules — so raw
pointers remain available for anything it doesn't describe. What it saves you is not the
trigonometry but the mistakes in it:

- **The focal point.** A pinch scales about the midpoint *between the fingers*
  (`g.FocusX`/`g.FocusY`), not the element's centre. Scale about the centre and the content slides
  out from under the hands holding it. The engine's own first sample made this mistake.
- **Re-baselining.** Adding or lifting a finger changes what "span" means, so the cumulative values
  must be banked and re-measured, or the content jumps mid-gesture.
- **The ±180° seam**, so a small turn past it reads as a few degrees rather than most of a circle.
- **Three fingers**, where "the distance between the two" has no meaning — spread is measured from
  the centroid.

Two more lessons, both learned from a phone rather than from code review:

- **Size the gesture surface for fingers, not for the artwork.** Fingertips are ~10 mm of glass;
  capture is per-element; and a 90dp tile is a target two fingers cannot both land on. Put
  `data-gesture` on the *stage* around the content and apply the transform to the content inside
  it — the collage-editor pattern. Emulators and headless tests will not catch this for you,
  because their fingers are points.
- **Keep the content inside its surface.** A transform can carry the visuals outside the element
  that owns the gesture, and a finger on that overhang touches whatever is underneath instead.
  Clamp scale and pan so everything a user might grab stays over the surface that would capture
  the grab.

Use `OnPointer` directly when the gesture isn't a manipulation: a two-finger swipe, a custom
multi-touch keyboard, anything where you want the pointers themselves.

### Accessibility: where the line is

CupriFace is an engine, not a nanny. **Anything you build with `OnPointer` is yours to make
accessible, or not.** A pinch has no keyboard equivalent and no screen-reader affordance unless you
write one, and the engine will not stop you shipping a gesture-only control.

What the project *does* guarantee is that the **built-in `cupri-*` elements stay accessible** —
roles, states, keyboard operation and the semantics tree behind the four platform bridges. That is
a large part of what they're for. If you replace one with a custom gesture-driven control, you have
taken that on.

If you want both, the usual approach is to keep the built-in control as the reachable path and
treat the gesture as an accelerator on top of it, rather than as the only way in.

## 8.1.1 Files dropped in from outside the window

`<cupri-reorder>` drags things *inside* your window. This is its outward-facing twin: a file dragged
in from Explorer, Finder, Nautilus — or, on the web, from the desktop onto the page.

```csharp
doc.OnFileDrop(async e =>
{
    // Metadata is already here. Nothing has been read yet.
    foreach (var f in e.Files)
    {
        if (f.MediaType != "text/markdown" || f.Size > 1_000_000) continue;
        var text = await f.ReadTextAsync();      // …now it is
        _model.Open(f.Name, text);
    }
});
```

Mark the regions that accept a drop with **`cupri-drop`**, and `e.Target` is the nearest enclosing
one — so "drop onto *this* column" is the hit test the engine already did, not one you repeat:

```html
<div class="column cupri-drop" data-col="inbox">…</div>
```
```css
.cupri-drop:drop-over { border-color: #d9642a; background: #fdf0e8; }
```

`e.Target` is **null** when the drop landed on nothing marked, which is not a failure — an app that
takes files anywhere on its window just ignores it. `e.X`/`e.Y` are document coordinates.

### Metadata now, bytes later — and why

`DroppedFile` splits deliberately, and the split is what lets one handler serve desktop *and*
browser:

| | Available | Why |
|---|---|---|
| `Name`, `Size`, `MediaType`, `IsDirectory` | immediately | all a browser `File` exposes synchronously |
| `ReadBytesAsync()` / `ReadTextAsync()` / `ToSourceAsync()` | awaited, **capped** | a blob read is a promise; there is no synchronous form to offer |
| `OpenReadAsync()` | awaited, **uncapped** | streams in chunks — nothing is held, so the size stops mattering |
| `Path` | **desktop only — null in a browser** | the web withholds it deliberately |

So filter on the cheap questions and await only what survives: dragging in a 4 GB video costs
nothing until somebody wants its contents. `ToSourceAsync()` hands you a
[`CupriSource`](#21-loading-markup-styles--assets) with `LocalFile` trust — the user pointed at the
file, but your app never chose it, so treat it as the least trustworthy local input you have.

Read `Path` only to *remember* a location. An app that reads it to get at the contents is an app
that works everywhere except the browser.

**Check `IsDirectory` before reading** — people drag folders onto windows all the time, a folder has
no bytes, and reading one throws:

```csharp
foreach (var f in e.Files)
{
    if (f.IsDirectory) continue;      // ask, don't catch
    …
}
```

Every way a local read can fail — a folder, a locked file, one that vanished between the drop and
the read — surfaces as `IOException`, the same type on every host, so one `catch` covers it.

### Large files: stream them, don't hold them

`ReadBytesAsync` materialises the whole file and is **capped at `DroppedFile.MaxReadBytes`
(128 MiB by default)**. That cap exists because of the browser: wasm32 gives the entire process one
4 GiB address space, and an unbounded read of whatever someone happened to drag in doesn't throw —
it takes the tab with it. Over the cap you get an `IOException` telling you to stream instead.

For anything larger, don't raise the cap — stream it:

```csharp
await using var stream = await f.OpenReadAsync();
var hash = await SHA256.HashDataAsync(stream);        // a 4 GiB file, a 64 KiB buffer
```

`OpenReadAsync` is a `FileStream` on desktop and `blob.slice()` chunks in a browser, so a file far
bigger than memory can be hashed, parsed or uploaded on either. It's **seekable** — read a header,
seek to the end, read a trailer, and only those two chunks are ever fetched.

**It is async-only: call `ReadAsync`, never `Read`.** A synchronous read throws, deliberately. The
page has one thread, so blocking it on the promise that would deliver the bytes stops that promise
ever resolving — the tab hangs with no error at all. Throwing at the call is the kinder failure.

Past roughly 2 GiB, `ReadBytesAsync` refuses no matter how high you set the cap: a `byte[]` can't
hold that on any platform, wasm or not. Streaming has no such ceiling.

### The highlight is optional, and on desktop it never comes

`:drop-over` is set while files are being dragged over a target — but **only the browser can report
that.** GLFW (our primary desktop window) hands over the paths on release and says nothing
beforehand; SDL2's `Dropbegin` arrives *with* the drop, not before it, and its drop event carries no
coordinates at all. So:

| Host | Drop lands on the right element | Highlight while dragging |
|---|---|---|
| Browser (both WASM hosts) | yes | **yes** |
| Desktop (GLFW and SDL) | yes | no — the platform never says |

Design the zone so it reads as a target when it is *idle*; treat the highlight as a bonus the web
gets. Nothing else about the drop differs.

### Testing it: `DropDriver`

A gesture you cannot script is a gesture that rots, so drops script like touches do:

```csharp
var drop = new DropDriver(doc);
drop.Over(x, y);                                   // the highlight, without letting go
drop.DropText(x, y, "notes.md", "# hello");        // the whole gesture
drop.Drop(x, y, DroppedFile.FromBytes("a.png", bytes));
drop.DropNamed(x, y, "a.csv", "b.csv");            // when only the routing matters
```

This is not a simulation of the browser: a dropped file in a page really *is* bytes with a name,
because that is all a blob offers. `tests/CupriFace.Tests/FileDropTests.cs` is a worked example, and
the Showcase's **Diagnostics** page has a live zone to drag a real file onto.

## 8.1.2 Inline SVG — the `CupriFace.Svg` package

Inline `<svg>` lays out and stays empty unless the optional package is installed. With it, the
shapes are drawn as **real vector paths** — sharp at any size, composing with the engine's transform,
clip and opacity stack, not rasterised at layout size.

```csharp
public override void Configure(CupriDocument doc) => doc.UseSvg();
```

```html
<svg viewBox="0 0 24 24" class="icon">
  <circle cx="12" cy="12" r="10" fill="#d9642a"/>
  <path d="M7 12 L11 16 L17 8" stroke="#fff" stroke-width="2" fill="none" stroke-linecap="round"/>
</svg>
```

**Size it with CSS.** An `<svg>` is a replaced element like `<cupri-image>`: its own `width`/`height`
are the intrinsic size, its `viewBox` the fallback, and a stylesheet rule wins over both. The package
writes nothing to the element's `style`, so `.icon { width: 32px; height: 32px }` does what you mean.
The viewBox is fitted with one uniform scale and centred (`xMidYMid meet`), so nothing is squashed.

Supported: `<g>`, `<path>`, `<rect>` (with `rx`/`ry`), `<circle>`, `<ellipse>`, `<line>`, `<polygon>`,
`<polyline>`; `fill`, `stroke`, `stroke-width`, `fill-rule`, `opacity`, `fill-opacity`,
`stroke-linecap`, `stroke-linejoin`, `stroke-dasharray`, `stroke-dashoffset`; `transform`
(`translate`/`scale`/`rotate`/`skewX`/`skewY`/`matrix`, composed down the tree); presentation
attributes and inline `style` alike. A progress ring — a dashed circle whose `stroke-dashoffset`
animates — works, and so does a `<g>` that carries the stroke for everything inside it.

Not supported: gradients and other paint servers, `<use>`/`<defs>` instancing, `<clipPath>`,
`<mask>`, `<text>`, filters, and SMIL animation. **`fill="url(#…)"` draws nothing rather than
guessing at black.** `src/CupriFace.Svg/SVG-SUPPORT.md` lists each of these with what it would take.

**Checking a document that uses it** needs the checker to know:

```csharp
CupriDoctor.Check(html, css, configure: doc => doc.UseSvg());
```

Without `configure:`, `CF0030` reports every `<svg>` as undrawable — correctly, because the document
the checker built has no SVG support in it.

## 8.1.3 The desktop's own file dialogs, and more windows

Two host services an app reaches through its document. **Both are null where the host has none** —
a browser, Android, a headless test — so the same app class runs everywhere and simply asks:

| | Windows | macOS | Linux | Web / Android / headless |
|---|---|---|---|---|
| `doc.FileDialogs` | Common Item Dialog | `NSOpenPanel` / `NSSavePanel` sheet | xdg-desktop-portal `FileChooser` | `null` |
| `doc.Windows` | SDL window | SDL window | SDL window | `null` |

The host sets them **after** `CupriApp.Configure` runs, so read them when you need them (in a
handler), never cache them during `Configure`, where they are still null. `samples/DesktopDemo` is a
worked example of everything below.

### Open, Save, folder: `doc.FileDialogs`

```csharp
doc.OnClick(".open", async _ =>
{
    if (doc.FileDialogs is not { } dialogs) return;          // no dialogs on this host
    var path = await dialogs.OpenFileAsync(new OpenFileOptions
    {
        Title = "Open a note",
        Filters = [new FileFilter("Text", "txt", "md"), FileFilter.AllFiles],
    });
    if (path is null) return;                                // the user cancelled
    _model.Text = await File.ReadAllTextAsync(path);
    doc.Refresh();                                           // safe: we are on the document's thread
});
```

| Call | Returns | Options |
|---|---|---|
| `OpenFilesAsync(OpenFileOptions?)` | `string[]?` | `Title`, `Filters`, `AllowMultiple`, `InitialDirectory` |
| `OpenFileAsync(OpenFileOptions?)` | `string?` | the same, one file |
| `SaveFileAsync(SaveFileOptions?)` | `string?` | `Title`, `Filters`, `InitialDirectory`, `DefaultName` |
| `PickFolderAsync(PickFolderOptions?)` | `string?` | `Title`, `InitialDirectory` |

- **Cancelled is `null`**, not an exception. A `CancellationToken` that fires closes the dialog and
  cancels the task; a dialog the OS could not show faults it with the reason.
- **The app keeps drawing while a dialog is open.** On Windows the dialog runs on a thread of its
  own (still owned by, and modal to, your window); on macOS it is a sheet; on Linux the desktop draws
  it in another process. Nothing waits on the render loop.
- **The code after the `await` runs on the document's thread**, inside the next frame, so it may
  touch the model and the document directly. The answer crosses back through `doc.Post`.
- **One at a time per window.** A second request while one is open throws
  `InvalidOperationException`; `dialogs.IsShowing` says whether one is.
- `FileFilter` takes extensions as `"png"`, `".png"` or `"*.png"`; `"*"` is every file. Anything
  else (a glob with a wildcard in the middle, `"png;jpg"`) is refused when the filter is built.
  On Windows the first filter's extension is appended to a name typed without one. macOS shows one
  list of allowed types (the union of the filters); the Linux portal matches them case-insensitively.
- Save does not write: it returns the path the user chose, after the OS has asked about
  overwriting.
- `CUPRIFACE_FILE_DIALOGS=0` turns them off, to try an app's fallback on a desktop.
- On Linux the portal must exist on the session bus; without one the request faults with a
  `NotSupportedException` that says so.

### More windows: `doc.Windows`

```csharp
if (doc.Windows is { } windows)
{
    var window = windows.Open(new SettingsApp());            // another CupriApp, in its own window
    if (window is not null)
        window.Closed += why => _model.Status = $"settings closed ({why})";
}

// …or any document, laid out responsively at the window's size
var w = doc.Windows?.Open(myDocument, new WindowOptions { Title = "Inspector", Width = 360, Height = 480 });
```

- `Open(CupriApp)` builds a fresh `app.CreateDocument()` and uses the app's `Title`, `Width`,
  `Height`, `Background` and `Present`. `Open(CupriDocument, WindowOptions?)` shows a document you
  already have (`Title`, `Width`, `Height` in logical units, `Background`, `Resizable`).
- It returns **null** when the OS refused the window. A document can be in one window at a time.
- **Every window runs on the same thread** — the host's. Code in one window can change another
  window's model and call its `Refresh()` directly. Call `Open` on that thread (a handler, or through
  `doc.Post`).
- Input in a window goes to **its** document: pointer, wheel (Ctrl+wheel zooms it), keys including
  the F-keys, typed text, Ctrl+A/C/X/V/Z/Y against the OS clipboard, the context menu, files dropped
  on it, cursors. Its `data-window-command` fullscreen and `data-window-drag` act on that window.
- `window.Close()` is safe from the window's own click handler — it goes at the end of the tick.
  `Closed` fires once, with `WindowCloseReason.User` (its close button), `App` (`Close()`), or
  `Host` (the main window closed and took it along). `window.Title` retitles it; `windows.OpenWindows`
  lists those still open.
- A document in a second window gets its own `FileDialogs` (dialogs come up over *that* window) and
  the same `Windows`, so it can open more.
- Not in a second window (yet): GPU rendering (they draw in software, like the dev tools pop-out),
  touch, controllers (a pad drives the main window's document), native video overlays, accessibility
  bridges, and the F12 inspector.

## 8.1.4 Minimal web builds

A trimmed or NativeAOT publish keeps what is *reachable*, not what a page uses. By default that is
more than most pages need: `CupriApp.Components` returns `ComponentRegistry.Default()`, which
constructs every control, and the web hosts embed two fonts and wire up video and file drops
whether the app uses them or not. Four settings leave those parts out of the binary. Each one
removes code at publish time, not just at run time:

```csharp
// Only the controls the markup uses. Default() constructs all of them, so all of them stay.
public override ComponentRegistry Components =>
    ComponentRegistry.Of(new SliderComponent(), new SwitchComponent());
```

```xml
<!-- in the app's .csproj -->
<CupriWebFonts>regular</CupriWebFonts>      <!-- all (default) | regular | none -->
<CupriWebVideo>false</CupriWebVideo>        <!-- no browser-video backend -->
<CupriWebFileDrop>false</CupriWebFileDrop>  <!-- the page accepts no drops -->
```

What each one does, measured on `samples/WebLlvmShaders` (NativeAOT-LLVM linked at `-O1`, which is
now `CupriWebOptimizeSize=false` — see "A Release publish links for size" below; a 15,768,972-byte
wasm before any of them and 14,557,940 with the sample's own settings, which keep the regular face;
brotli-11 takes the download from 3,895,626 to 3,631,523 bytes):

| Setting | What goes | wasm bytes |
|---|---|---:|
| `ComponentRegistry.Of(...)` with the 2 controls used | every other control: charts, pickers, Markdown, carousel… | −492,068 |
| `CupriWebFonts=regular` | NotoSans-Bold.ttf. Bold text is the regular face, thickened | −631,670 |
| `CupriWebFonts=none` | NotoSans-Regular.ttf as well | −621,449 more |
| *(nothing to set: the host's narrower root, below)* | host code no export reaches | −62,998 |
| `CupriWebVideo=false`, `CupriWebFileDrop=false` | the host's video backend and drop reader | −24,296 together |

- **A control left out of `Of`** stays an unexpanded tag. `CupriDoctor` given the registry reports
  it as CF0020, and `cupri check --app` passes the app's own registry. A control that expands into
  another one needs both named.
- **With `CupriWebFonts=none`**, the app brings its own face: `doc.LoadFont(bytes)` in `Configure`.
  The first face registered becomes `sans-serif`. Without one, text is drawn in Noto Mono, the only
  face in the wasm Skia build. The host prints a console line saying so.
- **With `CupriWebVideo=false`**, a `<cupri-video>` shows its poster. **With `CupriWebFileDrop=false`**,
  the page tells the browser it accepts no drops. The page's exports stay in both cases and do
  nothing. Neither fails silently: the first time the page has a `<cupri-video>`, or a file is
  dragged over a document with a drop handler, the console names the switch that left it out.
- **They work on both web hosts.** On Mono the trimmer drops the same code; only the NativeAOT
  figures above are measured.

`samples/WebLlvmShaders` is the reference minimal build and `samples/WebLlvm` the full one. CI
publishes both and checks the result, not the source:

- excluded types are absent from ILC's map, and neither build carries the legacy code pages;
- the bold face's bytes are absent from the wasm;
- every export the page calls is still there;
- the minimal build boots, animates and answers input in Chromium (`MinimalBuildTests`), and keeps
  doing so after a resize, on the CPU renderer, and through a lost WebGL context, both one the
  browser gives back and one it never does.

The sizes, raw and compressed, go to the job summary.

**How the NativeAOT host is rooted.** The page calls the host through `[UnmanagedCallersOnly]`
exports, so nothing managed reaches them and they must be rooted explicitly. The host roots only its
`Interop` type (`buildTransitive/CupriFace.Web.NativeAot.roots.xml`); everything else is kept
because those exports call it. It used to root the whole host assembly, which kept every method
whether or not a feature switch had made it unreachable. Narrowing the root cut 71,685 bytes from
the full Showcase with no switch set. `<CupriWebRootWholeHost>true</CupriWebRootWholeHost>`
restores the old root if a build ever needs it.

**A Release publish links for size (NativeAOT-LLVM).** The compiler's own defaults favour a quick
link: emcc `-O1`, which never runs wasm-opt, and managed code compiled for speed. The host's targets
turn a Release publish (`Optimize=true`) to `OptimizationPreference=Size` and emcc `-Oz`. Measured on
`samples/WebLlvmShaders` with its minimal settings:

| Link | wasm | wasm, brotli 11 | JS glue | JS glue, brotli 11 | Publish time |
|---|---:|---:|---:|---:|---:|
| `-O1` (`CupriWebOptimizeSize=false`) | 14,557,940 | 3,630,158 | 395,097 | 68,534 | 35 s |
| `OptimizationPreference=Size` only | 14,272,710 | 3,577,412 | 395,097 | 68,477 | 32 s |
| `-Oz` only | 12,418,173 | 3,641,225 | 202,199 | 41,057 | 111 s |
| **Size + `-Oz` (the default)** | **12,176,449** | **3,581,863** | **202,199** | **41,089** | 111 s |
| Size + `-O3` | 12,421,464 | 3,592,537 | 202,420 | 41,180 | 124 s |
| Size + `-Oz` + `StackTraceSupport=false` | 11,788,840 | 3,425,261 | 201,828 | 41,093 | 110 s |

- **Most of the saving is raw, not downloaded.** Raw size is what the browser compiles and keeps in
  memory: 2.4 MB less, about 16%. Brotli already squeezed out most of what wasm-opt removes, so the
  download shrinks by about 76 KB, glue included.
- **It is safe.** Upstream turns wasm-opt off only because it discards debug info
  ([runtimelab#2357](https://github.com/dotnet/runtimelab/issues/2357)), and a Release link strips
  that anyway. The Showcase passes its whole web gate built this way, and CI checks that both
  samples' JS glue came out minified, which shows the size link applied.
- **It is slower to publish**, by about 75 seconds. For an edit-publish loop, set
  `<CupriWebOptimizeSize>false</CupriWebOptimizeSize>` (or pass `-p:CupriWebOptimizeSize=false`).
  A Debug publish is unchanged either way.
- **Your own settings win.** An `OptimizationPreference` in the app's project is left alone, and an
  `-O3` in its own `EmccExtraArgs` comes after the default `-Oz`, so it has the last word.
- **`<StackTraceSupport>false</StackTraceSupport>` is the largest download saving left** (another
  157 KB under brotli). It is not the default, because an exception's trace then no longer names
  its methods, and that is what a bug report from the field depends on.

**Not yet removable:**

- **The engine's media model.** `VideoChapter`, `VideoTrack` and their generic instantiations stay
  with video off, because the engine itself reaches them.
- **Native Skia and HarfBuzz: just under half the code.** Measured on `samples/WebLlvmShaders` from
  a link that kept function names (`NativeDebugSymbols=true`; the shipping link strips them, so
  these are shares, not exact shipping bytes). The shipping wasm is 11.46 MB: 8.15 MB of code,
  3.21 MB of data, and the rest is tables. The code splits like this:

  | Part | Code | Share |
  |---|---:|---:|
  | Managed: the engine, the app, the .NET libraries (ILC) | 4,367,978 | 48.0% |
  | Skia, core: raster, paths, text, image filters | 1,457,535 | 16.0% |
  | Skia, GPU backend (Ganesh on WebGL) | 1,107,629 | 12.2% |
  | HarfBuzz: text shaping | 586,427 | 6.4% |
  | Skia, SkSL: the shader compiler, for runtime shaders and the GPU | 521,269 | 5.7% |
  | Image codecs, zlib, Brotli, all inside Skia: JPEG, WebP, GIF, PNG | 346,191 | 3.8% |
  | FreeType, inside Skia | 319,547 | 3.5% |
  | Other: more codec and font code, libc, the NativeAOT runtime | 395,824 | 4.3% |
  | **Total, this link** | **9,102,400** | |

  None of the native part can be left out with a switch. Skia and HarfBuzz come as prebuilt static
  archives (`SkiaSharp.NativeAssets.WebAssembly`, `HarfBuzzSharp.NativeAssets.WebAssembly`), and
  the linker keeps whatever the managed side can reach through P/Invoke. The engine reaches the
  codecs for every image and FreeType and HarfBuzz for every glyph. The two largest candidates for
  a later build are the GPU backend and SkSL, 1.63 MB together. A page that never uses the GPU
  renderer still links them, because the host's renderer choice happens at run time. SkSL is
  needed on the CPU as well for any `shader()`. Shrinking any of this means building different
  native archives, which is outside this repository.

### The bundled fonts

Both web hosts embed two faces, so text has a real sans-serif without the app doing anything:
**Noto Sans 2.015**, Regular (400) and Bold (700), 621,572 and 631,484 bytes. They are static faces,
not a variable font. Each covers the same 2,965 code points:

| Covered | Not covered |
|---|---|
| Latin, with Latin Extended A/B and Vietnamese | Arabic, Hebrew, Indic scripts |
| Greek, with Greek Extended | CJK |
| Cyrillic, with its extensions | Emoji |
| IPA and combining marks, general punctuation, 33 currency signs | Arrows, most mathematical operators |

A character neither face has paints as an empty box unless the app registers a face that has it.
`CupriDoctor` reports that as CF0080 on the desktop; on the web it shows only in the page.

**The licence.** The faces are under the SIL Open Font License 1.1, which allows bundling them in
an app, commercial or not, as long as the licence travels with them. Both web packages carry it as
`THIRD-PARTY-NOTICES/fonts-OFL.txt`, and the repository copy is
[src/WebFonts/OFL.txt](src/WebFonts/OFL.txt). An app that ships its own `THIRD-PARTY-NOTICES`
should include it, unless it publishes with `CupriWebFonts=none`.

**The default is `all`, so the fonts are opt-out.** Leaving them out by default would save 1.25 MB
for every app that never noticed the setting, but an app that updated the package would then
render in monospace with no error. So a page has to ask for less: `regular` keeps one face and
thickens it for bold, and `none` leaves both out.

**Bringing your own face.** Publish with `CupriWebFonts=none`, embed the font in the app, and
register it before the first frame:

```csharp
public override void Configure(CupriDocument doc)
{
    using var s = typeof(MyApp).Assembly.GetManifestResourceStream("MyApp.Inter-Regular.ttf")!;
    var bytes = new byte[s.Length];
    s.ReadExactly(bytes);
    doc.LoadFont(bytes);      // the first face registered becomes sans-serif
}
```

Register a bold weight the same way if the app has one. Without it, bold is the regular face
thickened.

**Covering another script** (Arabic, CJK) needs no `none`: register a face for it alongside the
bundled ones and name its family in `font-family` on the text that uses it. Automatic fallback for a
single missing character searches the registered faces only under
`doc.FontPolicy = FontPolicy.RegisteredOnly`; the default policy asks Skia's font manager, which in
a browser has nothing to offer.

### AngleSharp's legacy code pages

**Left out by default, with nothing to set.** The HTML parser, AngleSharp, registers .NET's
legacy code-page provider when it is configured. The provider's tables are a 612,764-byte
resource, `codepages.nlp`. They decode bytes in charsets like windows-1252 or Shift_JIS. The engine
always parses markup from a string, so there are never bytes to decode, and the tables are never
read. Both web hosts tell the linker to skip that registration
(`buildTransitive/CupriFace.Web.legacy-encodings.xml`), which drops the provider and its tables:

| Build | wasm | wasm, brotli 11 |
|---|---:|---:|
| NativeAOT `samples/WebLlvmShaders`, before | 12,176,449 | 3,581,863 |
| NativeAOT `samples/WebLlvmShaders`, after | **11,461,035** (−715,414) | **3,398,876** (−182,987) |
| NativeAOT `samples/WebLlvm` (the Showcase) | 15,217,112 → **14,504,723** | |
| Mono `samples/WebShaders`, whole `_framework`, brotli | 4,954,474 → **4,780,446** (−174,028) | |

What changes for an app: `Encoding.GetEncoding("windows-1252")` and other legacy code pages now
throw `NotSupportedException` in a web build, as they do in any .NET app that has not registered
the provider itself. Before, they worked only because AngleSharp registered it. To get them back,
publish with `<CupriWebLegacyEncodings>true</CupriWebLegacyEncodings>`, or register the provider
in your own code, which also keeps it. On the Mono host, publish clean (or delete `obj/`) after
changing the setting, because the trimmer does not rerun when only its arguments change.

## 8.2 Scrolling

`overflow: scroll` scrolls on **both axes**, independently. A box whose content is wider than it is
can be dragged sideways with a finger, flung, and it keeps its own momentum:

```css
.card-row      { overflow: scroll; display: flex; gap: 8px; }
.card-row > *  { min-width: 160px; }     /* stop the row collapsing to fit */
```

Things worth knowing, because each one was a bug before it was a rule:

- **The axes chain independently.** A card row inside a scrolling page takes the sideways part of a
  diagonal drag while the page takes the up-down part — neither steals the other's axis.
- **A gesture locks to the axis it committed to**, so a sideways drag doesn't creep the page
  vertically. A genuinely diagonal start moves both, which is what a map or a zoomed image wants.
- **Pulling past an edge stretches** (the rubber band) with resistance, then springs back on
  release. That is what distinguishes "you have reached the end" from "the app stopped responding".
  It never engages mid-content.
- **What is scrolled into view is where it can be tapped.** Paint, hit-testing and the semantics
  tree read one effective offset, so a control dragged into view — or pushed down by the rubber
  band — is touchable and readable where it now appears.

A wide block on a phone is usually better scrolled than shrunk: a six-column table squeezed into
393dp is visible without being *usable*. The Showcase does this with a wrapper (`overflow: scroll`)
around content that keeps a minimum width.

## 8.3 Forms that a password manager understands

Two attributes and one call:

```html
<cupri-textfield value="{{Email}}" inputmode="email" enterkeyhint="next"
                 autocomplete="username" aria-label="Email"></cupri-textfield>
<cupri-password  value="{{Password}}" enterkeyhint="done"
                 autocomplete="current-password" aria-label="Password"></cupri-password>
<cupri-button class="signin">Sign in</cupri-button>
```

```csharp
doc.OnClick(".signin", _ => { SignIn(); doc.SubmitForm(); });
```

- **`autocomplete`** is what a fill service reads — `username`, `current-password`, `email`,
  `tel`, `name`, `postal-code`… A field **without** one is deliberately not offered for filling.
  The engine will not guess that something is a password field.
- **`inputmode`** picks the keyboard (an `@` key for email, a dial pad for `tel`), and
  **`enterkeyhint`** names the action key. Both are the web platform's own attributes, so the
  Android host and the web host read the same markup.
- **`SubmitForm()` is what makes a manager offer to SAVE.** Filling is passive — a service reads
  the structure whenever it likes — but saving only happens when the app declares the entry
  finished. Without that call, correct `autocomplete` attributes will still never produce a save
  prompt. (On Android the host answers it with `AutofillManager.Commit()`; elsewhere nothing
  listens and nothing breaks.)

## 9. Where to look in the repo

- Core engine & document API: [src/CupriFace/CupriDocument.cs](src/CupriFace/CupriDocument.cs)
- Portable app base: [src/CupriFace/CupriApp.cs](src/CupriFace/CupriApp.cs)
- Component library: [src/CupriFace/Components/](src/CupriFace/Components/) and its
  [ComponentRegistry](src/CupriFace/Components/ComponentRegistry.cs)
- Binding: [src/CupriFace/Binding/](src/CupriFace/Binding/) (`[CupriBindable]`, `IBindableAccessor`)
- Desktop host: [src/CupriFace.Shell/DesktopHost.cs](src/CupriFace.Shell/DesktopHost.cs)
- Android host: [src/CupriFace.Android/](src/CupriFace.Android/) (`CupriActivity`,
  `CupriHostView`, `AndroidHost`, the TalkBack bridge)
- Touch, multi-touch & IME (portable, engine-side):
  [src/CupriFace/Interaction/](src/CupriFace/Interaction/) — `TouchInput` (the single-pointer
  gesture recognizer), `MultiPointerEvent` (the `OnPointer` seam), `InputProfile`, `TextInputState`
- Accessibility: the portable semantics tree is
  [src/CupriFace/Accessibility/](src/CupriFace/Accessibility/); the per-OS bridges that serve it
  to screen readers live in [src/CupriFace.Shell/Accessibility/](src/CupriFace.Shell/Accessibility/)
  (UIA on Windows, AT-SPI on Linux, NSAccessibility on macOS) and
  [src/CupriFace.Android/TalkBackBridge.cs](src/CupriFace.Android/TalkBackBridge.cs) (TalkBack).
  You do not call these — set `role`/`aria-*` and they follow.
- Shaders: [src/CupriFace/Paint/ShaderRegistry.cs](src/CupriFace/Paint/ShaderRegistry.cs)
  (compile, uniforms, `@shader` blocks); [samples/Shaders/](samples/Shaders/) is the worked example
- Web host (raw WASM): [samples/WebWasm/](samples/WebWasm/)
- Runnable samples: [samples/](samples/) — `Viewer` (desktop showcase; `--app mobile` runs the
  phone sample), `AndroidViewer` (the same `MobileApp` on a phone), `Interactive`,
  `ControlsGallery`, `Keyboard`, `Scaling`, and more.
- Architecture rationale: [DESIGN.md](DESIGN.md)
