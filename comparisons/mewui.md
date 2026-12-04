# CupriFace vs MewUI

[MewUI](https://github.com/aprillz/MewUI) is a fascinating comparison because it
is the *opposite answer to the same question*. Both projects looked at the .NET
desktop UI landscape, decided XAML frameworks were heavier than they needed to
be, and built a small managed engine from scratch. Then they diverged on the one
choice that defines everything else: **how a developer describes a UI.** MewUI
says "in C#, fluently, with no markup at all." CupriFace says "in HTML and CSS,
with no C# in the view at all."

They are also near-peers in a way the Avalonia comparison isn't: both are young,
both are MIT, both are small-team projects moving fast, both are pre-1.0 with
churning APIs. Neither gets to play the maturity card against the other.

*Version note (December 2026): MewUI statements were checked against the public
repository. Its latest **release is still v0.22.1** (2026-09-30), but its `main` branch has
moved by about 400 commits since — 785 stars, ~3,490 commits, "the public API surface is
still being stabilized". Where `main` has something no release does, this document says
**"on `main`, unreleased"** and judges the row on what has shipped. CupriFace statements come
from this repository at **v0.50.0** (1,169 commits; the repo's first commit is 2026-08-03).
The biggest move this time is on MewUI's side, and it is aimed squarely at the gap this
document leaned on hardest — see [What changed](#what-changed-since-the-last-revision).*

*Measurement note: nothing below is estimated. CupriFace's NativeAOT and
trimmed-single-file figures come from `dotnet publish samples/Viewer -c Release -r win-x64
-p:Aot=true` for the AOT number, and the same publish with `-p:PublishSingleFile=true
-p:Trim=true -p:EnableCompressionInSingleFile=true` for the single file — which is what
releases attach. **Both were re-measured at v0.50.0 for this pass**: the NativeAOT publish
(`-p:Aot=true -p:IlcUseEnvironmentalTools=true` after `vcvars64.bat` — ILC's own
`findvcvarsall.bat` does not recognise a VS 18 install, which is what made an earlier attempt
report "Platform linker not found" on a machine that has the linker), and the single file taken
straight from the v0.50.0 release asset. The wasm payload is `samples/WebLlvm` published at
v0.50.0 and summed without `.pdb` files. CupriFace's test count is a `dotnet test` run.
MewUI's desktop sizes are its own published measurements (`tools/aot-size/release-sizes.json`,
now v0.22.0 data, generated 2026-09-28); MewUI's browser payload was measured from its live
deployment on 2026-09-07 by summing the `_framework` assets and has not been re-measured.
Sizes use binary units (1 MB = 1024 KB), which is MewUI's convention, so both columns agree —
except where a decimal figure is named as one.*

## What changed since the last revision

**December 2026 pass (MewUI v0.22.1 → `main`, CupriFace v0.40.0 → v0.50.0).** The
earlier entries below still stand except where one is corrected here.

- **MewUI is building an OS accessibility bridge — the gap this document called the
  widest.** On `main`, unreleased: automation peers (2026-10-23), then the tree served
  to **UIA on Windows, NSAccessibility on macOS and AT-SPI2 on Linux** (2026-11-13),
  tested with each platform's own clients (Narrator, Accessibility Insights and FlaUI;
  VoiceOver; Orca and Accerciser), with text, focus, invoke, toggle, value, selection,
  expand and scroll. It is **opt-in** (`MewUIAutomation` defaults to false), the
  browser host does not serve it, and there is no Android. Once it ships, the
  accessibility row stops being a whole-axis difference and becomes one about the web
  mirror, phones and defaults.
- **More on MewUI's `main`, also unreleased**: a **headless** package modelled on
  Avalonia.Headless (windows, layout, bindings and input with no display, optional
  pixel read-back), **touch and pen** on Win32 and X11 with a gesture recogniser, a
  Linux **framebuffer** platform (DRM/KMS), `dotnet new` templates, browser packaging,
  and a tray icon. A release looks close — trusted NuGet publishing was set up in
  November — and it will carry breaking API changes.
- **A correction to the October pass**: MewUI's browser host was **not** unannounced.
  The v0.21.1 release notes announce it, and the v0.22.1 README has a WebAssembly
  badge, an "In the browser" section and a Browser row. What was and still is true is
  that its browser packages are not on NuGet.
- **MewUI's published sizes were already stale in October**: its size file holds
  v0.22.0 data — Hello World **3.44–4.82 MB**, Gallery **8.02–10.02 MB**, not the
  v0.21.0 figures the table carried.
- **CupriFace's tooling moved** — the axis this document named its weakest. Since
  v0.48 a Debug desktop build **hot-reloads the HTML/CSS** with state intact, docks an
  **F12 inspector** with a Performance tab, and prints the doctor's findings on every
  save; `cupri preview` renders a page from the command line, and a binding typo is a
  **build warning**. `CupriDoctor` is 29 checks. MewUI still has things CupriFace does
  not — an in-editor preview and IDE integrations, and hot reload of the C# itself —
  so this narrows the gap rather than closing it.
- **CupriFace's sizes went two ways.** The wasm payload **shrank** 17.9 → 14.5 MB
  (v0.48 links the NativeAOT-LLVM build for size), so CupriFace is now the smaller of
  the two raw, though still larger gzipped. The NativeAOT publish grew 26.4 → 27.2 MiB,
  and the shipped single file held at 20.9 MB (19.95 MiB).
- **Also on CupriFace's side**: 2,078 → 2,691 tests, 79 → 81 elements, more windows
  and file dialogs (verified on Windows), SkSL shaders, video on Android, and control
  libraries shipped as ordinary NuGet packages.

**October 2026 pass (MewUI v0.21.1 → v0.22.1, CupriFace v0.18.0 → v0.40.0).** The
September entries below still stand; these are on top of them.

- **MewUI gained a `TextInput` element** with clipboard, selection, undo/redo and
  IME, plus compositing layers (window shadows and blurs), text outline and shadow
  effects, and a round of layout and shape-rendering performance work. Its
  drag-and-drop now reads every format another application offers on all three
  desktops.
- **MewUI's gaps that this document relies on have not moved**: no OS
  accessibility bridge, no mobile target, and the browser host is still
  unannounced. Those rows were re-checked against v0.22.0 and v0.22.1 rather than
  assumed, because the previous revision was wrong in exactly that way. *(The
  December pass found the last of these wrong too — see above.)*
- **CupriFace's test suite went 818 → 2,078** and its element count 74 → 79, but
  the change that matters to this document is **tooling, which was named its
  weakest axis**: `CupriDoctor` arrived in v0.21.0 and is now 20 static checks.
  It is not an inspector and does not compete with DevTools — it answers a
  different question, before the app runs. The tooling row below says so.
- **CupriFace also gained a game controller** on all four hosts (geometric focus
  navigation, not Tab order), 3D transforms, `clip-path`, `::before`/`::after`,
  inline `<svg>`, background images, `z-index`, WOFF 2 and animated `filter`.
- **The AOT caveat below is re-confirmed fixed.** A NativeAOT build published and
  launched for this pass reports `renderer: NVIDIA GeForce GTX 1060` — it is on
  the GPU, not the software fallback that v0.19.0's bug left it on.
- **Sizes moved the wrong way on two of three axes.** The NativeAOT publish went
  25.05 → 26.4 MiB and the wasm payload 14.2 → 17.9 MB; only the shipped single
  file held, at 20.8 MB. Features are not free and these are where they land.

**September 2026 pass.** Worth stating plainly, because the revision before it was
wrong about the single biggest difference between the two projects:

- **MewUI has a browser host now.** `src/MewUI.Platform.Browser` and
  `src/MewUI.Backend.MewVG.Browser` (with a WebGL shim) render the Gallery to a
  `<canvas>` in the browser, and `.github/workflows/pages.yml` deploys it as a
  live site. "MewUI has no browser story" is no longer true. What remains true is
  much narrower, and the [browser section](#the-browser-both-projects-are-there-now)
  spells out exactly what.
- **MewUI grew a serious tooling story**: DevTools (element inspector, visual
  tree, performance monitor, profiler timeline), Hot Reload with no setup, and an
  editor preview that is now a real VS Code extension, with Visual Studio and
  Rider integrations alongside it. This was CupriFace's weakest axis and the gap
  widened.
- **MewUI's binaries grew**, and are still small: Hello World 3.17–4.52 MB,
  Gallery 7.35–9.24 MB (was 2.6–4.4 / 5.6–7.4).
- **CupriFace's test suite went from 423 to 818**, its element count from 69 to
  74, and it gained GPU-surface composition (`IGpuSurfaceSource`, the
  `CupriFace.Gl` package, 3D on all three hosts), a Lottie package, a desktop
  WebM package, and named scaling strategies.
- **CupriFace's desktop size story changed twice while this document was being
  written.** The NativeAOT build measures 25.05 MB across five files; then a
  trimmed, compressed single-file publish came in at **20.8 MB in one file** —
  smaller than the AOT build, and a 78% cut from the 95.4 MB the project actually
  ships. Measuring all of it also surfaced a problem: **trimming and NativeAOT
  both silently disable the Windows UIA bridge and hardware GL.** Trimming's
  losses are recoverable with build properties; AOT's are not. See
  [The AOT caveat](#the-aot-caveat-found-while-measuring).

## At a glance

| | **CupriFace** | **MewUI** |
|---|---|---|
| Tagline | HTML + CSS rendered by a managed engine — an Electron alternative with no browser | "Cross-platform, lightweight, code-first .NET GUI framework… NativeAOT/Trim-friendly desktop apps without requiring a separate .NET runtime" |
| Authoring | **HTML + CSS files** + a plain C# model | **Fluent C# markup** — `new Window().Title("…").Content(new StackPanel().Children(…))` |
| Styling | Real CSS: cascade, classes, descendant/child selectors, `@media`, variables, `@keyframes` | `Style` objects with typed `Setter`s in a `StyleSheet`; named styles + type rules; `StateTrigger` for hover/pressed; a documented theming system |
| Binding | `{{Path}}` interpolation against any POCO; controls write back; no INPC | Explicit, **reflection-free** delegate bindings — `x => x.Customer.City` as code, checked by the compiler, with notification attached at every step |
| Layout | CSS box model: managed flexbox, grid (`minmax()`, spans), block flow | WPF-style **measure/arrange** with panels (`Grid`, `StackPanel`, `DockPanel`, `UniformGrid`, `WrapPanel`, `Canvas`, `SplitPanel`) |
| Rendering | SkiaSharp only, one path everywhere | **Pluggable**: Direct2D, GDI (Windows), MewVG (managed NanoVG port — GL on Win/Linux, Metal on macOS, WebGL in the browser); SkiaSharp as an *extension* |
| Desktop | Windows / macOS / Linux via Silk.NET; more windows and file dialogs since v0.48 (verified on Windows) | Windows 10+ / Linux X11 / macOS 12+, per-backend hosts (a Linux framebuffer platform on `main`, unreleased) |
| Browser / WASM | **Shipped and packaged**: same app class → `<canvas>`; two hosts (Mono-interpreted, NativeAOT-LLVM); **14.5 MB / 6.5 MB gzipped** at v0.50.0; a **read-only ARIA mirror** screen readers can read (not yet operate), CI-gated by role queries | **Shipped and announced, not packaged**: browser platform + WebGL backend, announced in v0.21.1 and in the README, Gallery deployed to a live site; 17.08 MB / 5.37 MB gzipped (September). Not on NuGet yet (packaging and templates are on `main`); canvas only, no a11y mirror |
| Mobile | **Android** — own host package, engine-level touch/fling/IME, TalkBack bridge, optional video, emulator-gated in CI and measured on a Pixel | **None** — desktop and browser only (an Android/iOS proposal is open) |
| Touch | Two-axis scrolling with momentum and rubber band; multi-touch capture seam | Desktop input (mouse, keyboard); the browser host handles touch and IME on the canvas. Touch and pen on Win32 and X11 are on `main`, unreleased |
| Deployment | **20.9 MB (19.95 MiB)** single self-contained file (trimmed + compressed, no runtime install) — what releases ship, confirmed by the v0.50.0 asset. NativeAOT is **28.5 MB (27.2 MiB) in 5 files** at v0.50.0, up from 26.4 MiB at v0.40.0 | **The whole point**: single self-contained exe, Hello World **3.44–4.82 MB**, Gallery **8.02–10.02 MB** (v0.22.0) |
| Native footprint | Skia (9.16 MB) + HarfBuzz (1.71 MB) + SDL (1.62 MB) + GLFW (0.22 MB) on win-x64, before any app code | Direct2D/GDI ride OS libraries; MewVG is managed — near-zero native payload |
| AOT posture | Design goal, verified by hand — **opt-in and explicitly not run in CI**. Both the UIA bridge and hardware GL silently degraded under it until the bridge moved to source-generated COM | **Non-negotiable design constraint**, validated continuously; `LibraryImport` P/Invoke; DevTools deliberately refuse to ship in a trimmed/AOT build rather than lie |
| Embedding | Core capability: `RenderToPixels` into any RGBA buffer (game texture, canvas, server); `IGpuSurfaceSource` for zero-copy GPU handover | Not a stated goal — the framework hosts the window. (Its `WriteableBitmap` and `WinFormsHost` samples point *inward*: drawing into a MewUI control, hosting WinForms inside MewUI) |
| Testing | **Headless-first**: engine needs no window; **2,691 tests** click/type/fling/pixel-assert | Broad and conventional — unit, generator, analyzer, SVG, graphics-backend and benchmark suites, plus a real-window automation suite (`MewUI.WindowAutomationTest`) covering DPI crossing, multi-monitor popups and drag. A headless package is on `main`, unreleased |
| Accessibility | `role`/`aria-*` in every component; **four bridges — UIA, AT-SPI, NSAccessibility, TalkBack — each CI-gated by a real AT client**, on by default; a read-only ARIA mirror on the web host, gated by role queries. *(UIA did not initialise under NativeAOT until the bridge moved to source-generated COM — see below)* | **Released: no OS bridge.** On `main`, unreleased: UIA, NSAccessibility and AT-SPI2 bridges tested with each platform's clients, **opt-in** (off by default); nothing in the browser or on a phone |
| Extras | Charts, kanban, command palette, pickers, Markdown, video, Lottie, SkSL shaders built in (81 elements); control libraries as ordinary NuGet packages | Thin core + **optional packages**: MewDock (VS-style docking), SVG, Skia, MewCharts, MewvalonEdit (code editor), WebView2 (and a terminal control and Markdown maths on `main`) |
| Dev tooling | Plain text files, any editor; no designer. Since v0.48 a Debug desktop build **hot-reloads the HTML/CSS** with state intact and docks an **F12 inspector** with a Performance tab, all removed from Release builds; `cupri preview` renders a page from the command line; a binding typo is a build warning. **`CupriDoctor`** (29 diagnostic codes) answers what will silently not work, at phone and desktop sizes at once | **Hot Reload** of the C# (no setup), **DevTools** (inspector, visual tree, perf monitor, profiler timeline), **editor preview** as a VS Code extension, plus VS and Rider integrations — still ahead, by less than it was |
| Getting started | `dotnet run --project samples/Viewer` | Also **one command, no project**: `curl … fba_gallery.cs \| dotnet run -` (file-based app, .NET 10) |
| Non-goals | JavaScript in the authoring model, ever | XAML compatibility, designer-first workflows, reflection binding, exhaustive control catalogue |
| Maturity | Young, pre-1.0, API churning | Young, pre-1.0, API churning ("breaking changes can happen between minor releases") |

## The fork in the road: markup vs code

Everything else follows from this, and this is the part that has not moved.

**MewUI** removes the markup layer entirely. The UI *is* C#:

```csharp
var window = new Window()
    .Title("Hello MewUI")
    .Resizable(520, 360)
    .Content(new StackPanel().Children(/* … */));
```

The wins are real and shouldn't be understated: one language, one toolchain,
full IntelliSense and refactoring over your entire UI, compile-time type safety
on every property, no parser at runtime, and — critically for MewUI's mission —
**nothing to reflect over**, so NativeAOT and trimming stay honest. Bindings are
part of that: `x => x.Customer.City` is a path the compiler checks and the
trimmer can see, and renaming the property renames the binding.

**CupriFace** removes the C# from the view instead. The UI is a document:

```html
<div class="row">
  <span>Volume</span>
  <cupri-slider min="0" max="100" value="{{Volume}}"></cupri-slider>
</div>
```

```css
.row { display: flex; align-items: center; gap: 12px; }
.row:hover { background: var(--hover); }
```

```csharp
public class Settings { public int Volume { get; set; } = 60; }
```

The wins here are different in kind: the UI is **data, not code**. It can be
edited by someone who has never opened Visual Studio, reviewed as a diff that
looks like a web page, restyled without recompiling, and — because CSS is a
cascade rather than a constructor call — themed globally by swapping variables
rather than touching every control. A designer's mockup, expressed in flexbox
and `border-radius` and media queries, transfers across essentially unchanged.

Neither is "better." They are aimed at different bottlenecks:

- If your bottleneck is **shipping a small, fast, dependency-free binary**, code-first
  is the right shape and markup is a liability.
- If your bottleneck is **iterating on visual design** — or letting web-fluent
  people work on the UI at all — markup + CSS is the right shape and fluent
  builders become a translation tax on every design change.

Put bluntly: MewUI optimises for the **developer building the app**; CupriFace
optimises for the **design surviving contact with the app**.

## The browser: both projects are there now

This was the previous revision's clearest dividing line, and it is gone. MewUI
ships `MewUI.Platform.Browser` (a canvas host with pointer, touch and IME
handling) and `MewUI.Backend.MewVG.Browser` (its managed vector renderer over
WebGL), and its Gallery is deployed and reachable. Two projects that both refuse
to embed a browser both decided the browser was worth targeting anyway.

The payloads have swapped places twice in three revisions. Re-measured at v0.50.0:

| | Payload | Gzipped | How it was measured |
|---|---|---|---|
| CupriFace `samples/WebLlvm` (NativeAOT-LLVM) | **14.52 MB** | **6.49 MB** | Published and summed at v0.50.0, excluding `.pdb` files a browser never fetches (the `dotnet.native.wasm` module alone is 14.05 MB) |
| MewUI Gallery (wasm AOT) | 17.08 MB | 5.37 MB | Summed from the live deployment, 2026-09-07; not re-measured |
| *CupriFace at v0.40.0, for reference* | *17.90 MB* | *7.29 MB* | *The October pass* |
| *CupriFace at v0.18.0, for reference* | *14.2 MB* | *5.5 MB* | *The September pass* |

**Raw, CupriFace is now 2.6 MB smaller.** In October it was 820 KB larger; what
changed is that v0.48 links the NativeAOT-LLVM build for size rather than speed, and
v0.49 dropped AngleSharp's legacy code pages from web builds. **Gzipped — what a
browser actually pulls over the wire — MewUI is still 1.1 MB smaller**, down from
1.9 MB, because CupriFace's module still compresses less well. A minimal CupriFace
web build, which leaves out the controls, fonts, video and file drops a page does
not use, is smaller again; the figure above is the full Showcase.

Neither is a small download; both are dominated by the .NET wasm runtime rather
than by the UI engine (MewUI's own assemblies are ~2.2 MB of its 17.08 MB). If
you were hoping the code-first project would produce a dramatically smaller
browser bundle the way it produces a dramatically smaller desktop binary — it
does not, because on the web the runtime, not the renderer, is the bill. Linking
for size moved CupriFace by almost as much as twenty-two releases of features had
added, which says the same thing from the other direction.

What CupriFace still has here, stated no wider than it deserves:

- **It is packaged.** Two hosts (`CupriFace.Web.Mono` and
  `CupriFace.Web.NativeAot`) with the identical `WebHost.Run` API, documented in
  the README and PACKAGE guide, on NuGet, and gated in CI. MewUI's browser host
  is announced and clearly works, but it is **not yet published to NuGet** — so
  today you would be building it from source. Its `main` branch packs the browser
  packages and adds templates, so this point is likely to expire with its next
  release.
- **Accessibility on the web.** CupriFace mirrors its semantics tree into an
  ARIA DOM tree beside the canvas, so a screen reader can read the UI — roles,
  names, states, values, with scrolled-away content marked hidden, and gated in
  CI by role queries against the browser's own accessibility tree. It is
  read-only: an AT can read a control but not yet operate it, and it has no
  geometry. MewUI's browser host draws to a canvas and exposes a hidden text
  input for IME; there is no mirror at all, and its new desktop bridges on `main`
  say explicitly that the browser platform does not serve the tree. A canvas with
  no accessible tree is opaque to assistive technology.

If either of those matters, the gap is real. If neither does, this row is now a
tie, and the honest summary is that MewUI got to the browser faster than this
document expected.

## Where MewUI is genuinely stronger

An honest list, and it got longer:

- **Deployment size.** This is MewUI's founding purpose and it still delivers: a
  3.44–4.82 MB Hello World and an 8.02–10.02 MB Gallery, self-contained, no .NET
  install. CupriFace's best comparable number is **19.95 MB** (binary; 20.9 MB
  decimal) — the full Showcase, trimmed and bundle-compressed into one
  self-contained file, with hardware GL and the UIA bridge verified intact, and
  within 0.1 MB of where it was at v0.40.0 ten releases earlier. That is roughly
  **2.0–2.5× MewUI's Gallery**.

  The previous revision of this document called the gap "structural rather than a
  matter of tuning," on the grounds that SkiaSharp's native library cannot be
  linked into the executable the way MewUI's Direct2D/GDI/MewVG backends call
  into the OS. Tuning then took 95.4 MB to 20.8 MB, so that was overstated — the
  single-file bundle carries the natives perfectly well. What is structural is the
  floor, not the packaging: CupriFace ships ~12.7 MB of Skia, HarfBuzz, SDL and
  GLFW before a line of app code, where MewUI ships almost no native payload at
  all. MewUI still wins "smallest possible standalone app" outright, and on this
  architecture always will — it just wins by less than was claimed.
- **Developer tooling.** Still ahead, by less than it was. MewUI has **Hot
  Reload** of the C# with no declaration required (`dotnet watch run`, rebuilding
  only the nodes whose build code changed), **DevTools** behind one MSBuild
  property — element inspector, visual tree window, performance monitor and
  profiler timeline on keyboard shortcuts — and an **editor preview** that renders
  your `Window` and `UserControl` types in a VS Code panel without launching the
  app, updating on save, with Visual Studio and Rider integrations beside it.
  Since v0.48 CupriFace has its own versions of two of those: saving the HTML/CSS
  reloads a Debug desktop app with its state intact, and F12 docks an element
  inspector with a Performance tab — plus `cupri preview`, which renders a page
  headlessly from the command line rather than in an editor panel. What it still
  lacks is the in-editor preview, IDE integration beyond a build warning for
  binding typos, and hot reload of C#.
- **Backend flexibility.** Direct2D, GDI and a managed MewVG let MewUI ride OS
  libraries with almost no native payload; CupriFace has exactly one rendering
  path (Skia) and pays for it in bytes. MewUI's ability to fall back to GDI on
  ancient or remote machines is a real operational advantage — one this very
  document ran into from the other side, since CupriFace's GL window is
  unavailable over a remote session and falls back to a software SDL window.
- **AOT rigour as a constant.** MewUI treats AOT/trim safety as a hard constraint
  validated on every change: reflection-free bindings, `LibraryImport` P/Invoke,
  analyzers and source generators enforcing it, and DevTools that *refuse to load*
  in a trimmed or AOT build because a reflected member list would silently omit
  members. CupriFace's AOT build is verified by hand and explicitly **not run in
  CI** (`ci.yml` says so, and gives the reason: it needs a C++ toolchain and
  isn't single-file anyway). The next section is what that costs.
- **Type safety over the whole UI.** A renamed property breaks MewUI's build. In
  CupriFace it is a build *warning* at the line in the `.html` (CF0060) and an
  empty value at runtime — the classic markup trade, softened but not removed.
- **A docking system.** MewDock's VS-style docking is a substantial piece of
  desktop UI that CupriFace does not have.
- **Text as a first-class subsystem.** MewUI now has a documented text engine
  with a retained layout contract over DirectWrite, GDI, CoreText and FreeType,
  viewport virtualization for large documents, styled inline runs, editable
  documents, syntax views and a code-editor extension (MewvalonEdit). CupriFace's
  HarfBuzz shaping is still a real advantage for complex scripts, but "a
  NanoVG-derived renderer stops at simple text" — the previous revision's claim —
  is no longer a fair description of MewUI.
- **WPF-shaped familiarity.** Measure/arrange, a property system with change
  notification, control templates, commands — a WPF developer is productive in
  MewUI on day one. CupriFace asks them to think in the box model instead.
- **Trying it costs nothing.** `curl … fba_gallery.cs | dotnet run -` runs the
  Gallery with no clone and no project file.

## The AOT caveat, found while measuring

Worth its own section because it was found by writing this document, it cut
against two claims CupriFace makes elsewhere, and it is now fixed — the finding
is kept because how it hid is the more useful half.

*Status: fixed after v0.19.0 (#126). The UIA bridge went through the runtime's
built-in COM interop, which NativeAOT does not have; it now goes through
source-generated COM, and the Silk.NET roots that keep hardware GL under
trimming apply to AOT too. Verified with the repo's UIA gate against the AOT
exe (identical to JIT) and a direct launch taking the GPU lane. What follows is
the state that shipped in v0.19.0, left as written.*

The NativeAOT Showcase publishes, launches and renders — the frame it produced
while writing this is the Motion page mid-animation. But it renders on the
**software** window, having silently lost hardware GL, and it also prints:

```
[CupriFace] UIA bridge unavailable (NotSupportedException: COM Interop requires
ComWrapper instance registered for marshalling.); continuing without it.
```

The same binary built JIT, in the same session, initialises the bridge without
complaint and takes the real GPU. So **a NativeAOT build quietly loses both the
Windows screen-reader bridge and hardware rendering**, while still opening a
window and drawing a correct-looking frame. Trimming without AOT breaks the same
two things for the same two reasons — Silk.NET discovers its window backends by
reflection, and the UIA bridge marshals through built-in COM — but there both are
recoverable with `TrimmerRootAssembly` and `BuiltInComInteropSupport`, which is
how the 20.8 MB build above keeps them. AOT has no built-in COM marshalling at
all, so its UIA loss needs the bridge ported to source-generated ComWrappers.
Three consequences for this comparison:

1. The accessibility row above is a CupriFace advantage *on the runtime CI
   actually gates*. Ship AOT on Windows today and you ship without UIA.
2. Any performance or memory figure taken from the AOT build is measuring the
   software renderer. An earlier revision of [electron.md](electron.md) quoted one
   as though it were the GL path, and understated CupriFace's idle memory by half.
3. It is a concrete instance of exactly the difference the previous section
   describes. MewUI's AOT guarantee is structural — enforced by design, by
   analyzers, and by a CI that treats it as a constraint. CupriFace's is a spot
   check, and this is what a spot check misses: both regressions log a line and
   carry on, so every automated check still passed. The AT-SPI, NSAccessibility
   and TalkBack bridges have not been checked under AOT or trimming at all.

## Where CupriFace is genuinely stronger

- **Phones.** The same app class that runs on the desktop and in a browser also
  runs on Android, with engine-level touch (tap-on-release, momentum fling,
  long-press), a soft keyboard with real IME composition, and a TalkBack bridge —
  proven every CI run by driving a real APK on an emulator. MewUI is desktop and
  browser only. Both projects value small binaries; only one of them is on a phone.
  With the browser row now a tie, **this is the reach argument.**
- **CSS as the styling model.** A cascade with selectors, inheritance, variables,
  media queries and keyframe animations is a more expressive theming system than
  typed setters plus state triggers — and it's a system your team, and the entire
  design world, already knows. Dark mode is a variable swap; responsive layout is
  a media query; restyling ships without a recompile.
- **Headless-first testing.** The CupriFace engine doesn't know whether a window
  exists, so UI behaviour is unit-testable: the repo's **2,691 tests** build
  documents, click, type, fling and compose IME text into them, and assert on
  state and pixels — in CI, in milliseconds, with no display. The screenshots in
  the README are `doc.Render()` output for the same reason. MewUI tests broadly
  too, and its released window-level coverage lives in a real-window automation
  suite driving actual monitors and DPI transitions, which is a slower and more
  fragile place to keep behavioural tests than a headless document. Its `main`
  branch now has a headless package of its own, so expect this to narrow when it
  ships.
- **Accessibility that reaches an actual screen reader, today and by default.**
  Every `cupri-*` component carries `role`/`aria-*`, and that portable semantics
  tree is bridged to UIA on Windows, AT-SPI on Linux, NSAccessibility on macOS and
  TalkBack on Android — each with a blocking CI gate driven by a real AT client —
  plus a DOM ARIA mirror on the web. No released MewUI has an OS bridge. Its
  `main` branch has desktop bridges for all three, tested with the platforms' own
  clients, but opt-in, with nothing in the browser or on a phone. When that
  ships, this stops being the widest gap and becomes three narrower ones: the web
  mirror, Android, and on-by-default. All subject to the AOT caveat above.
- **Render-into-anything.** `RenderToPixels` fills any RGBA buffer — a game HUD,
  a texture in someone else's renderer, a server-side image — and
  `IGpuSurfaceSource` lets a producer draw on the host's own GL context and hand
  over a texture with no copy, on all three hosts. CupriFace is a library you
  call; MewUI is a framework that runs your app. MewUI's embedding samples point
  the other way: hosting WinForms controls *inside* a MewUI window, or drawing
  into a MewUI bitmap control.
- **Batteries for app UI.** Charts, tables with sort/select/resize, a command
  palette, kanban with drag-and-drop, date/time/colour pickers, Markdown, video,
  Lottie — 81 elements in the box, versus MewUI's deliberately thin core plus
  optional packages. (MewUI calls an exhaustive catalogue an explicit non-goal,
  so this is a difference in philosophy, not an oversight — and MewDock and
  MewvalonEdit are two things MewUI has in packages that CupriFace has nowhere.)
- **Complex-script text.** HarfBuzz shaping — kerning, ligatures,
  Greek/Cyrillic/Arabic, bidi reorder with a dedicated sample — comes standard on
  every host including the browser, where MewUI's canvas renderer does its own
  measurement.

## Choosing

**Choose MewUI when:**

- The deliverable is a **small self-contained desktop executable** — no runtime
  install, a few megabytes, fast cold start. This is its reason to exist and
  nothing here comes close.
- You want your entire UI in type-checked C# with IntelliSense and refactoring,
  and you consider a separate markup language a cost rather than a feature.
- **Inner-loop tooling matters**: hot reload of the code, a profiler timeline,
  an in-editor preview. CupriFace now reloads markup and styles and has an
  inspector, but none of those three.
- NativeAOT and trim safety are hard requirements you must be able to *trust*
  rather than spot-check.
- You want to minimise native payload by riding Direct2D/GDI, or need GDI as a
  fallback on constrained or remote machines.
- You need docking, or a code editor control, and you want it from the framework.
- A WPF-shaped mental model (measure/arrange, properties, templates, commands) is
  what your team already has.

**Choose CupriFace when:**

- The same UI must run **on an Android phone** as well as the desktop and the
  browser, from one codebase.
- **Screen-reader support is a requirement today** — on any platform with a
  release, and in the browser or on a phone even after MewUI's desktop bridges
  ship.
- Your UI is designed in web terms and you want CSS itself — cascade, variables,
  media queries, keyframes — as the theming system, editable without a rebuild
  by people who don't write C#.
- You want UI behaviour under **fast headless automated tests** rather than
  real-window automation.
- You need to render UI *into* something you already own: a game, a render loop,
  an offscreen buffer, a server.
- You want charts, data tables, pickers, Markdown, video and a command palette in
  the box.
- Binding plain POCOs with no INPC and no ceremony matters more than
  compile-time checking of every binding path.
- Download size is not your binding constraint (because today, honestly, it
  would count against you).

**Note that the browser is no longer a tiebreaker** unless you need the web host
to be a supported, packaged, accessible target — in which case it still is.

## The honest summary

MewUI is the better answer to *"ship me a tiny native desktop app with no runtime
and no markup,"* and it is still the better answer to *"give me a good inner loop
while I build it,"* though by less than in October. It is disciplined about its
goals and it hits them — and on `main` it is now going after the accessibility gap
too.
CupriFace is the better answer to *"let me author a UI as a styled document, have
a screen reader read it, test it headlessly, and run it anywhere — a window, a
phone, a canvas, a texture."*

The clearest way to decide: **if your hardest constraint is the size of the thing
you ship or the quality of your inner loop, take MewUI. If your hardest
constraint is where the UI has to run, who has to be able to style it, and
whether assistive technology can read it, take CupriFace.**

What is most interesting about this revision is the convergence. Two projects
that started from the same complaint about XAML and diverged as far as markup and
no-markup have since arrived independently at the same conclusion about the
browser — while remaining as far apart as ever on how a human describes a UI.
That is the difference that was real all along.
