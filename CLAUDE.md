# Working on CupriFace

CupriFace renders HTML + CSS to a pixel buffer with Skia. **There is no browser, no DOM at runtime
and no JavaScript.** Read [TOOLBOX.md](TOOLBOX.md) for the component library and
[DESIGN.md](DESIGN.md) for the architecture.

---

## Check your UI. You can, in about ten seconds.

This is the single thing that most changes the quality of work in this repo, and it is the thing
most often missed.

**The engine is forgiving on purpose.** An unsupported CSS property is ignored. An element it has no
primitive for lays out and stays empty. A binding that names nothing renders as empty text. A
container too small for its contents does not clip — the contents paint over whatever follows.
Nothing throws, nothing logs, no test fails. A mistake looks exactly like a layout you have not
finished yet, so **reasoning about the markup will not find it.** You have to check.

Everything below is headless — no window, no GPU, no browser — and runs anywhere `dotnet` does.

**Never preview CupriFace markup in a browser.** It shows what Chrome does with the markup, which is
not what the engine does — it hides exactly the failures above. The one-command preview is:

```bash
dotnet run --project src/CupriFace.Tool -- preview path/to/App.html --model sample.json
# → App.preview.png (desktop + phone side by side) and the doctor's findings, in compiler format
```

(`cupri preview …` once the tool is installed; `--sizes`, `--outlines`, `--tree`, `--sweep` and
`cupri check` for CI are in `--help`.) Then read the PNG. The steps below are the same tools from
C#, for tests and for a document already in hand.

**The `cupriface-ui` skill** ([.claude/skills/cupriface-ui/SKILL.md](.claude/skills/cupriface-ui/SKILL.md))
is the short form of this section and of "Five things" below, for agents building UI. It also
ships in the tool (`cupri skill` installs it into another project), so it is what agents outside
this repository see. **Keep the two in step:** a rule changed here belongs there too.

### 1. `CupriDoctor` — before you look

```csharp
using CupriFace.Diagnostics;
var report = CupriDoctor.Check(html, css, model: model);   // pass the model — see below
if (!report.IsClean) Console.WriteLine(report);
```

```
error   CF0060 (line 4): {{Enviroment}} does not name anything on DeployModel, so it renders as empty text.
  -> Did you mean {{Environment}}?
warning CF0070 (line 2): <div class='panel'> is 56px tall but its contents need 132px — they overflow
                         it by 76px and paint over whatever follows.
  -> Remove the fixed height and let it grow, or set overflow:scroll. It does not clip on its own.
error   CF0030 (line 6): <img> is not something the engine draws — it lays out, and then stays empty.
  -> Use <cupri-image src="..."> — the engine has no raw <img> primitive.
```

| Code | Finds |
|---|---|
| `CF0010` / `CF0011` | A tag never closed, or a close matching nothing — reported at the line it *opened* on |
| `CF0020` / `CF0021` | An unregistered `cupri-*` or library-prefixed tag (with "did you mean"), or a control that can never open |
| `CF0022` | A tag registered twice through `Register`, the second silently winning (`Replace` says it is meant) |
| `CF0030` / `CF0031` | `<img>`, `<video>`, `<svg>`, `<canvas>` and friends; anything else that produced no output |
| `CF0040` / `CF0041` | `<script>` and `onclick=` — there is no JavaScript engine |
| `CF0042` | A `<button>` (or `role="button"`) nothing answers — no `OnClick` selector matches it or anything holding it, so it does nothing and the keyboard skips it. Usually a class renamed in the markup and not in C#. Needs the app's wiring (`configure:` / `cupri check --app`); markup alone says nothing |
| `CF0050` / `CF0051` | A CSS property or function that is silently ignored |
| `CF0052` | An `@import` — the engine steps over it, so the sheet it names (usually a web font) never loads |
| `CF0053` | A `position: sticky` with no inset on any axis — it pins to nothing and scrolls away |
| `CF0054` | A `shader()` that will not run — its `@shader` block did not compile (the SkSL error is quoted), or it names no shader |
| **`CF0060`** | **A `{{path}}` that names nothing on the model** — renders as empty text, looks like missing data. Also a **build warning** now, at the line and column in the `.html` (TOOLBOX.md §3 "Build-time binding checks") |
| **`CF0070`** | **Contents that do not fit a fixed-height box** — they overflow and paint over the next element |
| **`CF0071`** | **A box that laid out with no area** but has visible content inside it |
| **`CF0074`** | **Two rounded, filled boxes sitting flush** — a margin nobody set, so the curves collide and they read as one broken shape. Square-edged boxes meeting are a seam, not a collision; so is a pair that is faded out or transformed, which is painted somewhere other than where it was laid out |
| **`CF0073`** | **Repeated controls that disagree on their size** — a column checked on widths, a row checked on heights, and a grid of them (rows of the same shape, read as columns) checked as both. One button's longer label pushes it out of line with the others; every box is correct and the SET is wrong. The fix for buttons in rows is one `display:grid` ("Five things" §1) |
| **`CF0072`** | **Contents that run off the SIDE** past the viewport (or a box that clips them) — the way a desktop layout fails on a phone. Pass `width:`/`height:` to check a device size |
| **`CF0076`** | **A positioned box that lands off-screen** — a popup, tooltip, popover or toast placed, or sized, so part of it is past the viewport edge where nothing can scroll it into view. The overflow checks ask whether contents fit their box; this asks whether the box is somewhere. A `fixed` box is judged on every side, an `absolute` one sideways and above, since below the fold may be further down a page |
| **`CF0077`** | **A rounded box flush against the edge of what holds it** — a button with no padding between it and the side of a card, a card with no gutter between it and the side of a phone. CF0074, one level out: it compares a box with its nearest visible container (or the screen) instead of a sibling. Both corners on the touching side must be rounded, so a bottom sheet rounded only on top stays quiet; a header given the card's own radius in the card's corner is a fit, not a collision |
| **`CF0078`** | **Wrapped flex lines with nothing between them** — `column-gap` spaces items along a line, only `row-gap` (or `gap`) spaces the lines, so a row that looks finished on a desktop stacks its second line flush on its first the moment it wraps. A warning when the row has a column gap and no row gap; info when it has neither. It only shows once the row wraps: check the narrow viewport |
| **`CF0075`** | **Contents that spill out of their box and over a SIBLING** — a card shrunk below its long URL, a `nowrap` title through the buttons beside it. Never reaches an edge, so `CF0072` is silent; this is the other way a desktop row fails on a phone. Spill only: overlap by negative margin is a design and stays quiet |
| **`CF0079`** | **A `:hover` or `:focus` rule that moves things** — a border that grows, a bolder label, more padding: pointing at one control shifts the ones around it, and back when the pointer leaves. Both layouts are fine on their own, so every other check passes; this lays the page out at rest and in each state (one element of each kind a `:hover` rule watches, then every control in Tab order) and compares every box. Names the rule and the declaration. The same pass re-runs `CF0090` in each hover state, stamped `[hovering "Save"]`. Only in the string-based check, never on a live document; `:active` is not driven, since a press that is released is a click |
| **`CF0090`** | **Text too close in colour to what is behind it to read** (WCAG AA). One finding per colour PAIR, with a readable replacement suggested. Silent whenever the background cannot be computed exactly — a gradient, an image, a faded ancestor — and inside a `cupri-*` control, whose insides a caller cannot restyle |
| **`CF0080`** | **Characters no installed font can draw** — they paint as empty .notdef boxes. Under-reports on macOS (its LastResort face matches everything): trust a finding, not its absence |

**Pass `model:` whenever the document has one**, and **pass `width:`/`height:` to check a size you
care about** — `CupriDoctor.Check(html, css, width: 412, height: 915, model: model)` is "does this
survive a phone" as one assertion. **If the layout is meant to change shape, pass the sizes
together**: `CupriDoctor.Check(html, css, CupriDoctor.DesktopAndPhone, model: model)` runs every
check at each size and stamps a finding with the sizes it appears at — `[at 412x915 only]` — so
"fine on the desktop, broken on the phone" is one report, and a finding with no stamp is one that
holds everywhere.

**All of that sees the document as it LOADS: every menu closed, nothing focused, no handler run.**
That is the state a layout is least likely to be wrong in. Three ways to check the others:

```csharp
// the document you are looking at, in the state it is in — mid-session, from a debugger, via Post
doc.Post(() => File.WriteAllText("doctor.txt", CupriDoctor.Check(doc).ToString()));

// every bool the markup binds (open="{{Flag}}", display:{{Flag}}…) flipped: alone, all, in pairs;
// then Tab through every control — findings stamped [with DialogOpen, DrawerOpen] / [focus on "Save"]
var sweep = CupriDoctor.Sweep(app.Html, app.Css, app.Components, app.Model, app.Configure,
                              viewports: CupriDoctor.DesktopAndPhone);

// every control clicked, each on a fresh document from the app's own factory, so the HANDLERS run —
// the states no flag names; findings stamped [after clicking "Show details"]
var crawl = InteractionCrawl.Click(app.CreateDocument, 412, 915);
```

`Check(doc)` reads the template, stylesheet and model off the live document and lays it out one
frame, so it comes back as it was. `Sweep` flips the flags on the caller's model and puts them
back; `CupriDoctor.DiscoverFlags(html, model)` lists what it would flip, which is the thing to
assert before trusting a sweep that reports nothing. Both are the union of ordinary checks, so a
finding present as the document loads is plain and only the state-dependent ones carry a stamp.
Budget: about a fifth of a second per state; 12 flags at two sizes is ~160 checks, pairs dropped
first past `SweepOptions.MaxChecks`. `CF0060` and the box checks are skipped without a model, and
those are the two that catch the quietest bugs. A binding typo is invisible in every other
way: unknown property → null → empty string → an element that renders perfectly with nothing in it.

### 2. `RenderToImage` — then actually look

```csharp
using var doc = CupriDocument.Load(html, css);     // or app.CreateDocument()
doc.Bind(model);
doc.Refresh();
using (doc.RenderToImage(w, h)) { }                // throwaway: warms layout + images
using var img = doc.RenderToImage(w, h, bgColor);
using var data = img.Encode(SKEncodedImageFormat.Png, 95);
using (var f = File.Create("ui.png")) data.SaveTo(f);
```

Then **open `ui.png` with the Read tool and look at it.** You can see your own output; a screenshot
settles in one glance what a paragraph of reasoning about flexbox cannot.

**For a layout that has to meet more than one size, render them all into ONE image:**

```csharp
using var sheet = DeviceSheet.Render(doc, CupriDoctor.DesktopAndPhone);   // CupriFace.Diagnostics
```

Desktop and phone side by side, each under its size, every box outlined (`doc.DebugOverlay`, put
back afterwards). An overlap that a plain render hides — overlapping content looks like content —
shows as two rectangles crossing, and one Read covers every size instead of the one you remembered
to render.

### 3. `DumpTree` — what the image cannot tell you

```csharp
Console.WriteLine(doc.DumpTree(maxDepth: 3));
```

```
body.cupri-fine           0,0      340x240
  div.panel               28,28    312x56    << CONTENT OVERFLOWS by 76px
    div.row               40,40    300x34
    div.row               40,78    300x34
  div.after               28,84    312x17
  div.collapsed           28,101   312x0     << EMPTY BOX, has children
```

(`div.after` sitting at y=84 while the rows run to y=150 *is* the overlap, visible as two numbers
rather than as a mysterious picture.)

An image shows you *that* something is wrong; this shows you *what*. A blank rectangle has many
possible causes — `312x0` has one. It is greppable, diffable between runs, cheap to assert on in a
test, and far cheaper in context than reading a PNG. Coordinates are **absolute**, so they are the
numbers to hand to `DispatchClick`.

### 4. `ImageDiff` — did I break anything else?

```csharp
var d = ImageDiff.Compare(before, after);     // render before your change, render after
Console.WriteLine(d);                          // "15,121/81,600 px changed (18.53%) within 14,14 312x129"
if (!d.IsIdentical) Save(ImageDiff.Visualise(before, after));   // changed pixels in magenta
```

This is what makes a broad edit — a variable rename in the cascade, padding on a shared class —
safe rather than nerve-wracking. Eyes are poor at spotting that one row moved three pixels;
subtraction is perfect at it. Default tolerance allows for antialiasing; pass `0` for exactness.

### 5. Driving it

```csharp
var box = HitTesting.AbsoluteBox(node);       // node from doc.Root, or read DumpTree's coordinates
doc.DispatchClick(box.X + box.W / 2f, box.Y + box.H / 2f);
// also: DispatchKey(text, EditKey, KeyMods), DispatchPointerMove/Up
```

Render, click, render again — state changes are checkable too, not just static layout.

**The soft keyboard is a shorter viewport, on every host** — Android pads the view by the IME
inset, the web hosts subtract what `visualViewport` lost. So "does the keyboard cover this field"
is checkable headless: focus the field, render again at the height a keyboard leaves
(`doc.RenderToImage(412, 540)` after 915), and ask `HitTesting.ScreenBox` where it is. The engine
scrolls every scroller the field is in and pans the page for the rest (`doc.ViewportPanY`);
`tests/CupriFace.Tests/SoftKeyboardRevealTests.cs` is a worked example.

**Touch is a finger, not a mouse, and it has its own driver.** A tap is not a click: touch
activates on finger-UP, so a press that turns into a scroll must never press what it began on.
`TouchDriver` is one call per gesture, on a clock it owns — nothing sleeps, and the same script
produces the same events on any machine.

```csharp
var touch = new TouchDriver(doc);             // CupriFace.Interaction
touch.Tap(x, y);                              // activates on release, like a finger
touch.DoubleTap(x, y);                        // escalates the click count → word select
touch.LongPress(x, y);                        // the context menu
touch.Swipe(x, y, dy: -180);                  // scroll, and STOP where the finger left it
touch.Fling(x, y, dy: -180);                  // …or let go moving, and keep going
touch.Pinch(cx, cy, gapFrom: 40, gapTo: 160); // two fingers, to an OnPointer handler
touch.Advance(1.0);                           // let scripted time pass
```

Three things that bite if you drive `TouchInput` by hand instead:

- **A long press only fires when the host ticks the deadline.** Down and up alone wait for ever and
  give you a tap. `LongPress` ticks it.
- **A fling's momentum comes from the last 100 ms before release, and then needs frames.** After
  `Fling`, call `doc.Animate(t)` with a rising `t` (or `doc.Settle`) or the content sits exactly
  where the finger left it — which looks like a fling that did nothing. `Swipe` deliberately pauses
  before lifting, so it does *not* fling.
- **A swipe on a slider, scrollbar thumb, reorder handle or split divider is a drag from the first
  contact**, not a deferred tap. Same verb; the engine decides.

`new TouchDriver(doc, new TouchOptions { SlopPx = … })` moves the thresholds, for testing a gesture
at its boundary. `tests/CupriFace.Tests/TouchDriverTests.cs` is a worked example of each verb.

**A controller navigates by GEOMETRY, not Tab order, and it has its own driver too.** Tab is
one-dimensional and follows the document, so on a panel in two columns "down" and "next" are
different controls and only one of them is what the user pointed the stick at.

```csharp
var pad = new GamepadDriver(doc);             // CupriFace.Interaction
pad.Press(NavigationDirection.Down);          // a D-pad press: one move
pad.Stick(0.9f, 0f);                          // a stick pushed right: ONE move, then nothing…
pad.Stick(0f, 0f);                            // …until it comes back to centre
pad.Confirm();                                // A / OK — the same path Enter takes
```

**`doc.Gamepad` is the one driver** — a host and an app sharing it is what stops one stick push
becoming two moves. `doc.HostGamepadInput` narrows what the HOST's pad contributes, per capability:
`HostGamepad.Dpad | HostGamepad.Buttons` when your own reader owns the sticks, `HostGamepad.None`
when it owns everything. It never silences the keyboard. `doc.GamepadConnected` tells you a pad
exists and whether the platform recognised it.

**A pad is routed as a pad, not as the keys it arrives as.** Every host delivers a D-pad and its face
buttons as `EditKey`s, so hosts call `doc.DispatchGamepadKey` / `DispatchGamepadStick` rather than
`DispatchKey` — those apply `HostGamepadInput` and mark the event as a controller's. Two consequences
worth knowing: **`KeyboardNavigation` does not apply to a pad** (it is a statement about the
keyboard; `HostGamepadInput` is a pad's off switch), and **a pad navigates by geometry whatever
`ArrowKeyNavigation` says** — there is no habit to protect, because there is nothing else for a D-pad
to mean.

**Input from another thread must go through `doc.Post(() => …)`** — it is the only thread-safe
member. Every dispatch rebuilds the render tree, so a reader thread calling input directly replaces
it underneath layout and paint; the reproduction crashes the process rather than failing cleanly.
`pad.PostStick(x, y)` is the same thing for a controller.

**For a game, `doc.ArrowKeyNavigation = NavigationMode.Spatial` makes the ARROW KEYS a D-pad** — off by default,
because an ordinary application's arrows are expected to move a caret, scroll, and step through a
radio group, and quietly repurposing them would fight every habit a user has. Turning it on takes
nothing away: a focused text field still moves its caret, a slider still nudges, a radio group still
follows the ARIA pattern, and Tab still follows the document. It only changes what an arrow does
when the answer would otherwise be "the next focusable in document order". It is also how you
develop a controller UI without a controller. `NavigationMode.Disabled` is how an app that drives
focus itself stops the engine moving the selection too, and `doc.KeyboardNavigation = InputRoute.Consume`
extends that to Tab, Enter, Space and Escape. `samples/SpatialNav` is 30 scattered boxes and an M
key that flips the mode live, so you can watch the same keypress do two different things.

**`doc.TextInputNavigation = TextInputNavigationMode.NavigateAtBoundary` lets arrows leave a text
field.** This is opt-in; `Edit` remains the default. In single-line text/password fields, Up/Down
moves focus, and Left/Right moves only at the text boundary with no selection. Keyboard routing
and arrow modes still apply; controller keys use spatial navigation. Up/Down falls back to scoped
Tab order for off-centre actions. Numeric/multiline editors, active suggestions, modified arrows
and the key committing IME composition retain their editing behaviour. See TOOLBOX.md for details.

**`doc.DiagonalNavigation = true` makes two arrows pressed together one move to the corner.** Also
off by default, and it costs latency: to know whether a second key is coming, the first has to wait
(`DiagonalWindowSeconds`, default 0.05). Without it, Right-then-Down and Down-then-Right land on
different controls and neither is the one diagonally adjacent — where you end up depends on which
key the hardware reported first.

**How it decides "together" depends on whether the host forwards key releases.** A host that sets
`doc.ReportsKeyUp = true` and calls `DispatchKeyUp` (desktop and Android both do) gets the exact
answer — *is the first key still physically down?* — which holds at any gap and delays nothing. A
host that does not falls back to holding every arrow press for `DiagonalWindowSeconds` and guessing
from arrival times; that costs latency, needs tuning per keyboard, and needs a host that calls
`Animate` (all three do). Hosts should also call `ReleaseAllKeys()` on focus loss, or a key held at
that moment is remembered as held for ever. **A thumbstick needs none of this** — it
reports a vector, so `new GamepadDriver(doc, diagonals: true)` resolves a corner from one reading
with no window at all.

`doc.MoveFocus(NavigationDirection.Up)` is the engine call under it. Three things to know:
**it does not wrap** — a stick held right stops at the edge rather than reappearing on the left (Tab
wraps because a form is a loop; a grid is not), and the `false` it returns at the boundary is your
hook for paging across instead; **the first press enters from the edge it travels from**, so Down
lands on the topmost control rather than on whatever is first in the markup; and **focus on a button
is visible both as `[data-focus]` in CSS and in the accessibility tree** — for a test, assert with
`BuildAccessibilityTree(w, h)` (`TestDoc.FocusedName()`) rather than looking for an attribute that
will never be there. `tests/CupriFace.Tests/DirectionalFocusTests.cs` is a worked example.

**A file dropped in from the OS has its own driver too**, for the same reason:

```csharp
var drop = new DropDriver(doc);               // CupriFace.Interaction
drop.DropText(x, y, "notes.md", "# hello");   // drag in and release
drop.Over(x, y);                              // the :drop-over highlight, without letting go
```

Three things that catch people out: **`DroppedFile` gives metadata synchronously and bytes only
asynchronously** (a browser `File` is a blob — there is no synchronous read to offer, and `Path` is
null there); **the drag-over highlight exists only in a browser** — GLFW reports the drop with no
warning beforehand, so a drop zone must read as a target while idle; and **`ReadBytesAsync` is capped
at 128 MiB** because an unbounded read on wasm ends the tab rather than throwing — use
`OpenReadAsync` to stream anything larger. See TOOLBOX.md §8.1.1.

### Gotchas

- `doc.Refresh()` before the first render, and throw away one frame before capturing — layout and
  images are warm only after a render.
- `doc.LoadFonts(dir)` if an image will be compared across machines, or you are comparing whichever
  sans-serif each box happens to have.
- Rendering at 2x means laying out at the logical size and scaling the canvas — **not**
  `RenderToImage(w*2, h*2)`, which lays out a wider viewport and gives a different screenshot.
- `tools/Screenshots` is a worked 12-page example if you need surfaces, dark mode or 2x capture.

### For a running window

**A Debug desktop build has dev tools** (TOOLBOX.md §"Dev tools"): saving the app's HTML/CSS
reloads it live with state intact, every reload prints `CupriDoctor` findings in compiler format,
and F12 (`CupriApp.DevToolsShortcut`) docks an element inspector, which can pop out into its own
window. `CUPRIFACE_DEVTOOLS=open` (or `=popout`) starts with it showing, which with
`CUPRIFACE_FRAME_DUMP` lets you see the inspector without pressing a key (a popped-out panel dumps
to `<name>.devtools.png`).
None of it exists in a Release build — every use is behind `CupriDevTools.IsSupported`, a trimmer
feature switch, and a new host call into `CupriFace.DevTools` must sit behind that test too.

`CUPRIFACE_FRAME_DUMP=out.png` dumps what the window actually presented, read back from the render
target — ground truth when a live window looks wrong but the document seems right.

`CUPRIFACE_SIMULATE_GPU_LOSS=3` abandons the GL window's Skia context three seconds in, so the
mid-run fallback to the SDL software window can be watched rather than waited for: the console
names the switch, `doc.Renderer` carries the reason, and a GL viewport moves to its readback lane.
In a browser the equivalent is `WEBGL_lose_context.loseContext()` on the host canvas, never restored.

`CUPRIFACE_LOOP_DEBUG=1` prints once a second how many frames the window drew, how often it asked
whether it could wait for an event instead of looking again, and the first reason it could not —
"something is animating", "a controller is connected", "SleepWhenIdle is off". Reach for it when a
window uses CPU while nothing is happening: a frame drawn on every refresh and a loop that merely
never sleeps look the same from outside, and the first is a bug (a GL viewport's producer used to
cause exactly that) while the second is `CupriApp.SleepWhenIdle` being off, which is the default.

`CUPRIFACE_KEY_DEBUG=keys.log` makes the window testify about the input it actually received —
keys, focus changes, and **every controller button and stick reading**. Reach for it before
theorising about a pad that "does nothing": it separates "no events arrive at all" (wrong subsystem,
pad not opened) from "events arrive and are mapped wrongly", which look identical from the outside.
The stick lines carry the readings, which is how you tell those apart for a pad: no lines at all
means the host never found it. **y is DOWN-positive on every platform** (GLFW, SDL, Android and the
Gamepad API all agree with the engine's own space, and no host negates it — TOOLBOX.md §Stick axes),
so push down and `y` must be positive. What that does NOT settle is whether the host finds a pad in
the first place: the engine's own desktop and Android discovery has never run against physical
hardware, because the one integration using a controller in anger feeds input from its own reader.

In the browser the equivalent is the console: a connected pad is always announced (with its id and
whether the browser gave it the standard mapping), and `?padlog=1` on the URL adds the per-event
stream of buttons and stick readings.

**`doc.InputObserved` is the headless version of all of that**, and it needs no window:

```csharp
doc.InputObserved += o => output.WriteLine(o.ToString());
// HostGamepad stick 0.00,0.90 -> Navigate "Library" handled
// Keyboard Enter -> Swallowed route=Consume handled
```

Reach for it the moment input "does nothing", because one returned bool cannot tell **nothing
arrived** from **arrived and meant nothing** from **ignored because you asked for that** — and the
three have different fixes. It names the source (`HostGamepad` is the host's own wiring, `Gamepad` an
app's own reader), the action, the routing policy that applied, and the control involved. A stick
reports its READING rather than the direction it resolved to, which is the only way the sign of y is
visible without hardware. It reports and cannot veto; unobserved it costs one null check.

For the WASM/browser host, drive the canvas with the Playwright MCP.

---

## Five things that make a UI look wrong here

These are not style preferences. Each is a place where markup that would be right in a browser comes
out visibly wrong in this engine, and three separate apps (Shade, CursorGoblin, Bantz) each worked
the first four out the hard way before any of it was written down.

### 1. A row is `display:flex`. There is no inline box.

**Everything lays out as a block that fills its parent.** `<span>`, `<div>` and a `<cupri-badge>` all
measure the same full width — `span.p 600x35`, `div.p 600x35`. So two "pills" written side by side do
not sit side by side; they stack, each as wide as the row.

Things only sit in a line, and only align with each other, when **the parent says so**:

```css
.row { display:flex; align-items:center; gap:8px; }
```

`align-items:center` is the one that matters. Without it a taller item stretches its neighbours or
sits them on a baseline you did not choose — which is what "my buttons do not line up" always is.
42 of Bantz's 65 flex rules are this exact line.

**For a box that shrinks to its content AND centres what is inside it, use `display:inline-flex`** —
a button, a badge, a chip, a tag, a pill. Plain `flex` is block-level and fills the row, so two of
them stack instead of sitting side by side:

```css
.pill { display:inline-flex; align-items:center; gap:8px; padding:10px 18px; }
```

`inline-block` also shrinks, but its contents align on the text baseline rather than centring, so an
icon beside a label sits slightly off. `inline-grid` is still block-level (grid has no intrinsic
width yet) and `fit-content` maps to `auto`.

**A SET of buttons is one grid, not a flex row per line.** This is what agents get wrong most
often, and it survives every review because each row is correct: "Previous / Next", "Mini-player /
Retry", "Back to browsing / Pop out" as three flex rows each size their buttons from their own
labels, so the longest label makes one button wider than the two above it and the columns never
line up. Put the buttons straight into one grid:

```css
.actions { display:grid; grid-template-columns:repeat(2, 1fr); gap:12px; }
.actions > * { text-align:center; }      /* a wrapped label stays centred */
/* or repeat(auto-fit, minmax(160px, 1fr)) — as many columns as the width holds */
```

Every button takes its width from the same track, a label that wraps grows its whole row (its
partner stretches to match), and the grid needs no `@media` rule to drop to fewer columns on a
phone. `CF0073` reports a set that disagrees, including one built from rows.

### 2. Never draw focus or selection with `border`.

A border is part of the box, so adding one on focus **grows the element and shifts everything after
it** — the whole row jitters as a controller moves the selection. The same goes for `:hover`, and
for a bolder `font-weight` or more padding in either. **`CF0079` reports it**: the doctor hovers and
Tabs through the page and compares the layouts. Two correct options:

```css
/* the engine's own ring, recoloured — layout-safe, nothing else to write */
:root { --cupri-focus: #8b5cf6; }

/* or your own, with outline: painted OUTSIDE the box, never laid out */
:focus { outline: 2px solid #8b5cf6; outline-offset: 2px; }

/* or style it however the design wants, and take the engine's ring off */
.tile:focus { background: #584e35; box-shadow: inset 0 0 0 3px #f3ce7c; outline: none; }
```

**`:focus` and `:focus-visible` work, and so does `[data-focus]`** — the first two are rewritten to
the third, which is what the engine actually marks. A game that wants selection to look like
selection rather than like a form field should reach for the third example: **`outline: none` is what
takes the built-in ring off**, exactly as on the web, and one `[data-focus] { outline: none }` does it
document-wide. Setting your own `outline` also replaces the ring, so you never get two.

The engine marks the focused control itself; an EDITABLE field's `data-focus` means something
narrower — the caret is in it — which is what lets a combobox reveal its list while being typed into.

### 3. Pin anything whose text changes.

A button sized by its label resizes when the label does — "Connect" → "Disconnecting…" moves every
control beside it. Give it a floor:

```css
.cupri-button { min-width: 120px; }
```

Digits are the sharp case — a clock or a score reflows its row on every tick, because in most faces
a `1` is narrower than a `0`. Say so:

```css
.clock { font-variant-numeric: tabular-nums; }
```

Every digit then takes the widest digit's advance, so the value can change without the box moving.
Only `tabular-nums` is supported; the other values of that property are reported by CupriDoctor.

**`CF0073` now catches this one for you** — but only once a column already disagrees, which means
only in the state you happened to render. Three rows ending in "Connect", "Configure", "Connect"
report; the same three all reading "Connect" cannot, because at that instant the layout is correct
and the defect only exists in a state you have not drawn. So the floor is still worth writing
BEFORE anything is wrong, exactly as above: the check finds this where you forgot, it does not
remove the reason to remember.

### 4. `box-sizing` is `content-box` in YOUR markup, `border-box` on the controls.

In your own CSS, `width: 200px` plus `padding: 12px` is a 224px box — the CSS default. Say
`box-sizing: border-box` yourself when you mean the outer size; Shade does it four times for exactly
this reason.

The `cupri-*` controls are already `border-box`, so a width you set on one is the box you can see:
`<cupri-textfield style="width:220px">` is 220px wide, padding and border included.

### 5. A phone is not a narrow desktop. Check both before you say it is done.

The failure is always the same: the layout was built at the window size it was developed in, and
the first time the window is 412px wide the columns run off the side, the cards paint over each
other and the title goes through the buttons. Two things about flex here that decide how that
looks:

- **A flex item stops shrinking at its longest word**, as in a browser (`min-width:auto`). So a
  card holding a URL does not shrink past the URL: the ROW runs off the side, and `CF0072` says
  so. That is the honest failure, and the fix is still yours: let the row wrap or stack, or say
  `min-width:0` plus `overflow-wrap:anywhere` on anything that can hold a URL, a hash or a long
  label — and then it CAN shrink past its content, and `CF0075` is what reports the spill.
- **`flex: 1 1 0` in a COLUMN is a zero-height basis with nothing to grow into.** The same rule
  that shares a row evenly collapses every item to 0px once a `@media` rule stacks the row. Set
  `flex: none` on the items in the same rule that sets `flex-direction: column`.

Rules that keep the first phone render right:

- **A row of more than two things wraps or stacks.** `flex-wrap:wrap` on the row, or a
  `@media (max-width: 600px) { .row { flex-direction:column } .item { flex:none } }` rule. The
  engine's `@media` understands `min-width`, `max-width`, `min-height` and `max-height` in px, and
  re-resolves on resize. Nothing else — no `orientation`, no `pointer`.
- **Columns get `flex:1` and `min-width:0`, never a pixel width.** A pixel width is the desktop
  talking; `CF0072` reports it at 412px, and the sweep above tells you it only happens there.
- **A wide block scrolls rather than shrinks.** A six-column table on a phone is better as
  `overflow:scroll` than crushed; both overflow checks treat a scrolling box as intentional.
- **`white-space:nowrap` only with `overflow:hidden` and `text-overflow:ellipsis`.** On its own
  it is a promise to paint over whatever is beside it.
- **A desktop design that also meets a phone uses `PresentInfo.Adaptive`** (TOOLBOX.md, present
  modes), so the phone keeps its own width and the breakpoints can fire. `Hybrid` scales the
  desktop layout down to a third of its size and no `@media` rule ever matches.
- **Run the sweep with the model, and look at the sheet.** `CupriDoctor.Check(html, css,
  CupriDoctor.DesktopAndPhone, model: model)` in the test, `DeviceSheet.Render` when you look.
  A layout only checked at one size is correct at one size.

### And run the doctor over the states, not just the page

`CupriDoctor.Check(html, css, width:, height:, model:)` reports a CSS property the engine ignores
**wherever you wrote it** — including inside `:focus`, `:hover` and classes you only add at runtime,
which it could not see before and which is where focus styling lives.

---

## Other things worth knowing

- **Trimming and AOT fail silently here.** A trimmed build can lose hardware GL or the accessibility
  bridge and still render, so it looks fine. Check the console line naming the renderer before
  concluding anything about a published binary.
- **`PublishSingleFile` needs `IncludeAllContentForSelfExtract`** — Silk.NET finds SDL2/GLFW through
  `Assembly.Location`, which is dead inside a bundle. See `samples/DpiProbe/DpiProbe.csproj`.
- **A rebuild keeps what did not change, so three things are easy to get wrong.** A component sets
  its markup with `el.Markup = …`, not `el.InnerHtml = …` (same result, parsed once). A node's
  style is shared with every node that resolved the same way: read `node.Style`, and write only
  through `node.OwnStyle()` — after touching anything that writes to a style, run the tests in
  Debug with `CUPRIFACE_VERIFY_STYLES=1`, which names the first shared style written to. And an
  element a rebuild kept did not go through `Expand` again: a new built-in whose expansion reads
  anything but its own element (a clock, its parent, a player) must be listed in
  `ComponentRegistry.ExpansionIsStable`. A `Refresh()` that only changed plain text or a
  `class`/`style` outside any component rebuilds nothing at all (`LastRebuild.Patched`), which is
  decided against the engine state listed in `CupriDocument.RebuildInputs` — **new engine state
  that a rebuild puts on screen belongs in that record, or in `TryPatch`'s refusals**, and engine
  code that changed its own state calls `Rebuild()`, never `Refresh()`. Engine code that only ran
  app code or wrote the model (a handled click, a shortcut, a value set) calls
  `RebuildAfterInput()`, which may patch too. `doc.LastRebuild` says what was kept;
  `doc.ReuseUnchangedMarkup = false` rules it out. `MarkupReuseTests` is the proof that both ways
  give the same document — a new control belongs on a Showcase page so that it is covered.
- **Release notes are written in the same commit as the change**, under `## Unreleased` in
  [RELEASE-NOTES.md](RELEASE-NOTES.md). CI splices the section into the GitHub release.
- **Prefer `LibraryImport` over `DllImport`** (AOT), and mark Windows-only types
  `[SupportedOSPlatform("windows")]`.
- Every snapshot sample writes a PNG and exits, headless — `samples/HelloBox`, `samples/HtmlView`,
  `samples/Interactive` and ~9 others are runnable references for all of the above.
