# CupriFace vs Avalonia

Avalonia is the closest neighbour CupriFace has in the .NET world, which makes
the comparison unusually instructive: both are cross-platform, both render
every pixel themselves through SkiaSharp rather than wrapping OS controls, both
are MIT-licensed, and both let one codebase produce the same UI on Windows,
macOS, Linux and the browser. The differences are therefore not about *what*
gets drawn — they are about **how a UI is authored, what kind of software each
project is, and where each one is willing to run**.

*Version note: Avalonia statements below were checked against **Avalonia 12.2.1**
(released 2026-12-01; the 11.3.x line is still serviced). Avalonia 12 is a major
release and moved two rows below: it added an **AT-SPI2 accessibility backend**
for Linux, and it **removed `Avalonia.Browser.Blazor`** (Blazor can still host an
`AvaloniaView`). It also dropped the Direct2D backend. **12.2 (2026-11-23) is a feature
release that moved three more**: a CSS-flexbox-style `FlexPanel`, TalkBack role
mapping on Android (VoiceOver arrived in 12.1.2), and Fluent 2 as the default theme.
Avalonia's official hot reload went GA in September 2026 as a **paid** feature. CupriFace
statements were re-checked against this repository in December 2026 at **v0.50.0**; what
has merged since and is not yet released is marked as such. For the mobile-first version of
this argument, see [maui.md](maui.md).*

## At a glance

| | **CupriFace** | **Avalonia** |
|---|---|---|
| Kind of software | UI **engine** (a library that renders documents into any surface) | UI **framework** (owns the application model, windows, lifetime) |
| Authoring | **HTML + CSS** files + a plain C# model | **XAML** + C# code-behind / view-models |
| Binding | `{{Property}}` against any POCO; controls write back; rebuild-on-change | Compiled/reflection bindings; `INotifyPropertyChanged` / MVVM ceremony |
| Behaviour | C# only — **no JavaScript, ever** (architectural principle) | C# only |
| Rendering | SkiaSharp display list; damage-tracked incremental present; render-on-demand (0% CPU idle) | SkiaSharp through a retained visual tree + compositor |
| Layout | Managed flexbox + CSS grid + block flow (pure C#, no native Yoga) | XAML panels (`Grid`, `StackPanel`, `DockPanel`, …), and since 12.2 a `FlexPanel` modelled on CSS flexbox |
| Text | HarfBuzz shaping (kerning, ligatures, Greek/Cyrillic/Arabic); **IME composition** on Android + both web hosts + desktop; mixed-direction text partial | Mature text stack; IME and `FlowDirection` support |
| Desktop | Windows / macOS / Linux via Silk.NET (OpenGL window, falling back to SDL software mid-run if the GPU is lost); since v0.48 more windows (`doc.Windows.Open`) and Open/Save/folder dialogs (`doc.FileDialogs`), verified on Windows only | Windows / macOS / Linux, mature windowing (multi-window, dialogs, tray, native menus); an opt-in native Wayland backend since 12.1 |
| Browser | First-class target: thin JS glue → `<canvas>`; whole app is one wasm file — **14.5 MB (6.5 MB gzipped)**, re-measured at v0.50.0 on the experimental NativeAOT-LLVM host, down from 17.9 MB at v0.40.0; a minimal build can leave out the controls, fonts and video a page does not use | Supported, but heavyweight: Mono runtime + framework in the browser, large payloads, slower startup (12.2 made input and dispatch cheaper; no payload figures are published) |
| Mobile | **Android** — own host package, engine-level touch/fling/IME, TalkBack bridge, optional LibVLC video (`CupriFace.Media.Android`), driven on an emulator by a blocking CI gate and measured on a Pixel. **No iOS** | iOS **and** Android, both mature |
| Touch & gestures | Two-axis scrolling with momentum and a rubber band; tap-on-release, long-press, double-tap; drag/pinch/rotate via `OnManipulate`, with raw pointers (`OnPointer` + capture) underneath for anything else | Mature gesture recognizers, longer-proven |
| Game controller | **A pad is a first-class input**, new since v0.33.0: D-pad and sticks navigate by GEOMETRY rather than Tab order, on desktop, Android and the browser, with a scripted `GamepadDriver` for tests. Arrow keys can be turned into a D-pad for developing without one | Not a framework concern — keyboard and pointer only; a pad is the application's own problem |
| Embedding | Core capability: `RenderToPixels` / `Render(canvas)` into any RGBA surface — game texture, HTML canvas, server-side PNG | Possible but not the primary shape; the framework expects to own the window (12.1 added `Avalonia.WinUI` for hosting inside WinUI 3) |
| Control set | 81 `<cupri-*>` elements (inputs, pickers, tables, charts, overlays, kanban, command palette, …) with `role`/`aria-*` baked in; since v0.48 third parties can ship their own as an ordinary NuGet class library | Deep, mature control library + third-party vendors (DataGrid, virtualization for huge lists, docking, …) |
| Tooling | Files are plain HTML/CSS — any editor; no visual designer. **Since v0.48 a Debug desktop build has dev tools**: saving the HTML/CSS reloads the app with its state intact, F12 docks an element inspector with a Performance tab, and every reload prints the doctor's findings; none of it is in a Release build. **`CupriDoctor`** (29 diagnostic codes) names what will not work before it is looked for on screen — an unsupported property, a binding that resolves to nothing (also a build warning), contents that overflow, a hover style that moves its neighbours — across phone and desktop sizes at once; `cupri preview` renders a page headlessly from the command line | IDE previewer, XAML hot reload (official hot reload GA since September 2026, **paid** from the Plus tier; the community HotAvalonia is free), commercial dev tools |
| Accessibility | Roles/ARIA in every component; **four bridges — UIA, AT-SPI, NSAccessibility, TalkBack** — each gated in CI by a real AT client; a read-only ARIA mirror on web, gated by role queries. *(a NativeAOT build lost this bridge until it moved to source-generated COM — see [mewui.md](mewui.md#the-aot-caveat-found-while-measuring))* | OS bridges on all three desktops; UIA and NSAccessibility are long-proven, **Linux AT-SPI2 arrived in 12.0**, so on Linux the two projects are closer in age than the rest of this row suggests. On mobile Avalonia draws its own controls and has its **own** bridges: VoiceOver since 12.1.2, TalkBack role mapping since 12.2 — as young as CupriFace's TalkBack bridge |
| Testing | **Headless-first**: the engine renders and takes input with no window; the repo's **2,691 tests** (run on both .NET 10 and .NET 11) click, type, fling and pixel-assert real documents | Headless test platform exists; most testing is app-level/UI automation |
| Dependencies | SkiaSharp, HarfBuzzSharp, Silk.NET, AngleSharp — all MIT, checked as a hard project rule | MIT framework; larger dependency and binary surface |
| Maturity | Young, moving fast; a documented CSS *subset* | Years of production use, commercial backing (incl. paid WPF-compat line) |

## The real difference: what you write

This is the decision that decides everything else.

**Avalonia** asks you to express UI in XAML — an object-instantiation language.
`<Button Content="Save"/>` constructs a `Button` class; styles are XAML
resources with selector-ish syntax; data reaches the screen through the binding
system and (in practice) `INotifyPropertyChanged` view-models. It is WPF's
model, refined and made portable. If your team grew up on WPF, it is home.

**CupriFace** asks you to express UI as a **document**: an HTML file, a CSS
file, and any C# object.

```html
<div class="row">
  <span>Volume</span>
  <cupri-slider min="0" max="100" value="{{Volume}}"></cupri-slider>
  <span>{{Volume}}</span>
</div>
```

```csharp
public class Settings { public int Volume { get; set; } = 60; }
```

That's the entire wiring. The model is a plain object — no base class, no
`INotifyPropertyChanged`, no observables. Dragging the slider writes `Volume`
back; the engine re-binds and repaints, preserving interaction state (scroll
positions, focus, drag-resized panels) across the rebuild. Styling is real CSS
— classes, descendant/child selectors, hover state, `@media` queries, `calc()`,
CSS variables, `@keyframes`, dark mode as a variable swap — living in a file a
web designer can edit without touching C# or learning a framework.

Why that matters in practice:

- **The skills already exist.** HTML/CSS is the most widely held UI skill in
  the industry. An Avalonia project needs XAML fluency, which is scarce outside
  WPF veterans; a CupriFace page can be styled by anyone who has built a web
  page — while behaviour stays in C#, reviewable in one place.
- **No translation layer in your head.** Design references, brand guidelines
  and mockups are expressed in web terms (flexbox, gaps, `border-radius`,
  media queries). In CupriFace they paste in as-is; in Avalonia most are
  mentally recompiled into panels, styles and resource dictionaries (12.2's
  `FlexPanel` narrows this for flexbox rows; the cascade, `@media` and the rest
  still translate).
- **Less ceremony per feature.** No INPC plumbing, no converters, no
  `RelayCommand` — a click handler is `doc.OnClick(".save", …)` on a CSS
  selector, and validation, focus and keyboard behaviour come with the
  `<cupri-*>` element.

The trade: CupriFace implements a documented **subset** of CSS. It is a real
subset — selector cascade, flexbox, grid with `minmax()`/spans, transforms,
animations — but if your design leans on the long tail of modern CSS, you will
find edges. Avalonia's styling system has fewer surprises at its edges because
it never promises to be CSS at all.

## Engine vs framework

Avalonia is the roof over your application: it owns `Main`, the windows, the
dispatcher, the lifetime. That is exactly what you want when the deliverable
*is* a desktop application.

CupriFace inverts this. The engine's contract is
`document + input events → pixels`, and everything else is a replaceable host
(the repo's desktop and web hosts are thin adapters over the same app class).
That buys three things Avalonia is not shaped for:

1. **Render anywhere.** `RenderToPixels` fills any RGBA buffer:
   a game engine HUD, a live texture inside another renderer, a server-side
   screenshot/PDF-ish pipeline, an existing SDL/GL loop you already own. The
   UI is a function you call, not a process you surrender control to.
2. **Headless is not a special mode.** The engine doesn't know whether a
   window exists. The repo's test suite (**2,691 tests**) constructs documents,
   clicks, types, flings and composes IME text into them, and asserts on state
   and pixels — in milliseconds, in CI, with no display server. UI behaviour
   becomes as testable as business logic, which changes how much UI you are
   willing to cover with tests at all. The Android work is the demonstration:
   the phone sample's touch targets are calibrated headlessly at the emulator's
   exact dp geometry, so a layout regression fails in seconds locally rather
   than twenty minutes later on a device.
3. **The web is a first-class citizen, cheaply.** The browser host is a
   `<canvas>`, ~200 lines of non-authored JS glue, and the same app class as
   the desktop. On the experimental NativeAOT-LLVM host the entire application
   — engine, Skia, HarfBuzz, fonts, app — is a single 14.1 MB wasm file
   (6.5 MB over the wire gzipped, with its JS) running at native engine speed (a hover
   restyle measured at 2.1 ms vs 16.2 ms interpreted). Avalonia's browser
   target exists and works, but it carries the framework and runtime into the
   page and it shows in payload and startup; the browser is a port, not a
   home. *(Fairness note: CupriFace's default web host is Mono-interpreted
   today too — the NativeAOT-LLVM host is the experimental fast path.)*

There is also a licensing angle, small but real: CupriFace's entire dependency
list is five MIT packages (SkiaSharp, HarfBuzzSharp, Silk.NET, AngleSharp, and
Tmds.DBus.Protocol for the Linux file dialogs), license-checked as a hard project
rule — an easy conversation with a legal department, and an easy audit. (Video is
the exception, and opt-in: the separate `CupriFace.Media.Windows` and
`CupriFace.Media.Android` packages bundle LGPL LibVLC.)

## Where Avalonia is simply ahead

An honest list, because it's a long one and it decides real projects:

- **Maturity and surface area.** Avalonia has years of production hardening,
  a deep control library, virtualization for very large lists, a `DataGrid`,
  docking layouts, third-party control vendors, and answers on Stack Overflow.
  CupriFace's 81 elements cover a lot of app UI, but the long tail is long.
- **iOS.** Both projects now run on Android; only Avalonia runs on iPhones.
  CupriFace's Android host is the template for an eventual iOS one, but nothing
  is built.
- **Mobile maturity.** Avalonia's mobile targets have years behind them, plus
  the platform-integration surface a real app needs. CupriFace's Android host
  is months old, renders the UI and handles touch/IME/TalkBack and video — and
  offers no platform APIs beyond that (no sensors, permissions or notifications).
- **Desktop-OS integration.** Multi-window, native menus, system dialogs and
  drag-and-drop with the OS — Avalonia has the mature story. CupriFace has
  grown more windows, Open/Save/folder dialogs, files dropped in from the OS, a
  tray icon and Per-Monitor-V2 DPI, but the windows and dialogs are verified on
  Windows only, and all of it is young against Avalonia's soaked implementation.
- **Accessibility maturity on the desktop.** Both cover the three desktops, and
  each of CupriFace's bridges is gated in CI by a real AT client (FlaUI, pyatspi,
  pyobjc, uiautomator). Avalonia's desktop bridges have years of soak and real
  users behind them, where CupriFace's are young — no Text pattern for editable
  fields yet, and no human screen-reader pass on record. On mobile the two are
  now closer in age than they look: Avalonia's own VoiceOver and TalkBack bridges
  arrived in 12.1–12.2.
- **Input depth.** Full bidirectional text is mature in Avalonia and only
  partial here — and Avalonia ships *recognised* gestures (pinch, rotate) where CupriFace hands
  you the raw pointers and expects you to write the arithmetic. (IME composition is no longer on this list: CupriFace grew a
  real preedit model in the engine, wired to Android's InputConnection and both
  web hosts.)
- **Tooling and support.** IDE previewers, a visual designer, commercial
  support contracts, and a funded company behind it. CupriFace now has hot
  reload, an inspector and a command-line preview, but no designer and no IDE
  integration beyond the build-time binding warning, and nobody to call. (Hot
  reload itself is no longer one-sided: Avalonia's official one is paid, and
  CupriFace's is free in any Debug desktop build.)

## Choosing

**Choose CupriFace when:**

- Your team's UI fluency is HTML/CSS, and you want that skill — and your web
  design language — to transfer directly, with all behaviour in C#.
- The same UI must run on desktop, on an Android phone **and** in the browser
  without a browser engine on desktop or a heavyweight payload on the web —
  and you want it to look identical on all of them.
- You need to render UI *into* something: a game, an existing render loop, an
  offscreen buffer, a server.
- You want UI logic under real automated test (headless, fast, in CI) rather
  than end-to-end automation.
- You value a tiny, fully managed, all-MIT dependency surface you can audit in
  an afternoon.
- Binding plain C# objects with zero ceremony matters more to you than a deep
  pre-built control catalogue.

**Choose Avalonia when:**

- You are building a conventional, possibly large, desktop application and
  want the batteries: control depth, data grids, docking, multi-window,
  native OS integration.
- You need **iOS** from the same codebase, or a mobile app that needs the
  platform's own APIs (sensors, permissions, pickers) rather than just a UI.
- Screen-reader support on the **desktop** has to be **proven by real users
  today**, not by automated clients — CupriFace's bridges are gated but young.
- Your team is WPF-fluent, or you are porting a WPF codebase (Avalonia's
  commercial XPF line exists for exactly that).
- You want commercial support and a mature ecosystem more than you want a
  particular authoring model.

The summary sentence: **Avalonia is the better WPF; CupriFace is the browser's
authoring model without the browser.** If XAML is your team's native tongue and
the deliverable is a rich desktop app, Avalonia earns its weight. If your UI
thinking happens in HTML and CSS — and you want one small, testable,
embed-anywhere engine to carry that UI from a desktop window to a `<canvas>`
to a texture — that is precisely the niche CupriFace was built to fill.
