# Comparisons

How CupriFace relates to other ways of building a .NET UI. Each document is a
working comparison — what the two projects share, where they genuinely differ,
and which situations favour which. They are written to be honest in both
directions: every one ends with a *"choose the other one when…"* section, because
a comparison that only ever recommends CupriFace would tell you nothing.

## The one-paragraph positioning

CupriFace is a **UI engine, not an application framework**: a fully managed
.NET pipeline that parses HTML + CSS, lays it out, paints it with Skia, and
binds it to plain C# objects — no browser, no JavaScript engine, no XAML. Hosts
are thin adapters: the same app class renders into a desktop window (Windows,
macOS, Linux), an Android phone, a browser `<canvas>` via WebAssembly, or any
RGBA buffer you hand it (a game texture, a server-side PNG). If your mental
model of a UI is *"a document I style with CSS, driven by a C# object"*,
CupriFace is that model with the browser removed.

## Documents

| Compared with | One-liner | Document |
|---|---|---|
| **Avalonia** | XAML application framework vs HTML/CSS rendering engine — the closest .NET neighbour, and the most instructive contrast | [avalonia.md](avalonia.md) |
| **.NET MAUI** | Native controls per platform vs one renderer everywhere; first-party mobile with iOS, against Linux + browser and headless-testable UI | [maui.md](maui.md) |
| **Flutter** | The one project that made the *same* bet — own the renderer, identical pixels everywhere — executed at ten times the scale, in Dart instead of C# | [flutter.md](flutter.md) |
| **MewUI** | The opposite answer to the same complaint about XAML: fluent C# markup and the smallest possible NativeAOT binary, vs HTML/CSS and run-anywhere. Both projects have reached the browser, so the dividing lines are mobile, accessibility and tooling — and MewUI's unreleased `main` is now closing the desktop half of the accessibility one | [mewui.md](mewui.md) |
| **Electron** | The comparison the project was founded on — keep HTML and CSS, delete the browser. What that costs, and when it's worth it | [electron.md](electron.md) |

Planned next (no documents yet): Tauri, Blazor Hybrid.

*All five documents were reviewed in **December 2026** against CupriFace **v0.50.0**, and each names
the version of the project it compares against: Avalonia 12.2.1, .NET MAUI 11.0.10, Flutter 3.50.1,
MewUI v0.22.1 (plus its unreleased `main`), Electron 45.6.1. Shared CupriFace figures, measured for
this pass: **2,691 tests** (run on both .NET 10 and .NET 11), **81 `cupri-*` elements**, **1,169
commits**, **29 `CupriDoctor` codes**, and the sizes a v0.50.0 release attaches — **20.9 MB** win-x64
single file, **21.1 MB** linux-x64, **19.1 MB** osx-arm64. Things merged since v0.50.0 and not yet
released — .NET 11, SkiaSharp 4, cached rotated shadows — are named as such where they matter. One
of them moves a headline figure: SkiaSharp 4's larger native libraries take the win-x64 single file
to **~24.4 MB** in the next release, measured from `main`.*

*The four headline figures were **re-measured at v0.50.0**, on the same machine as October's (win-x64,
NVIDIA GTX 1060, hardware GL confirmed by NVIDIA's OpenGL driver being loaded in the running
process):*

| | September (v0.18.0) | October (v0.40.0) | December (v0.50.0) |
|---|---|---|---|
| NativeAOT publish | 25.05 MiB, 5 files | 26.4 MiB, 5 files | **27.2 MiB (28.5 MB), 5 files** |
| wasm payload | 14.2 MB / 5.5 MB gz | 17.9 MB / 7.3 MB gz | **14.5 MB / 6.5 MB gz** |
| Idle RSS | ~130 MB | ~127 MB | **~127 MB** (127.0 / 127.2 / 127.2, 20 s idle) |
| Cold start to window | ~97 ms *(wrong)* | ~1.9 s warm, ~7.8 s first run | **~1.9 s** warm (1,846 / 1,881 / 1,895 ms), **~7.6 s** first run |

*The wasm payload is the one that moved, and it moved CupriFace's way: v0.48 links the
NativeAOT-LLVM build for size, and v0.49 dropped AngleSharp's legacy code pages from web builds —
nearly undoing what twenty-two releases of features had added (14.2 → 17.9 → 14.5 MB). Memory and start-up did not move
at all, through ten releases that included reworking the rebuild and the frame. The start-up row is
still the October finding: comparable to Electron, not faster.*

***A release defect found while measuring.*** *The Android APK figure could not be taken from the
release: since v0.43.0, the asset named `CupriFace-Viewer-…-android-arm64.apk` has contained only
**x86_64** libraries (the Viewer project pins the CI emulator's ABI, and that pin overrides the
release's `-r android-arm64`), so it does not run on a phone. The documents use a correct arm64
build of v0.50.0 instead: **41.2 MB**, of which 19.7 MB is the LibVLC video the sample opts into.*

*What moved on the other side is recorded in each document. The largest: **MAUI 11 replaced Mono
with CoreCLR** on Android and iOS, which retires a contrast [maui.md](maui.md) drew;
**Flutter's Impeller has been the desktop default since 3.47**, which the October pass missed;
Avalonia 12.2 added a CSS-flexbox-style `FlexPanel` and its own mobile screen-reader bridges; and
**MewUI's unreleased `main` has UIA, NSAccessibility and AT-SPI2 bridges** — the gap
[mewui.md](mewui.md) called the widest. Two October claims were corrected outright: MewUI's browser
host had in fact been announced, and Spectron, which electron.md named, has been deprecated since
2022.*

*On CupriFace's side, v0.40.0 → v0.50.0 is ten releases, and the change that touches these documents
most is **tooling**, which every one of them named as a weakness: since v0.48 a Debug desktop build
hot-reloads its HTML/CSS with state intact and docks an F12 inspector, `cupri preview` renders a page
from the command line, and a binding typo is a build warning. It narrows the gap against Avalonia,
MAUI and MewUI without closing it, and against Flutter and Electron it is a start.*

*What this pass did **not** do: re-read every paragraph against the engine. It refreshed every version
and figure, re-checked each competitor's claims against its current release (with a research pass per
project, citing sources), and corrected what those turned up. Prose about architecture and trade-offs
is carried forward.*

<details><summary>The October 2026 pass (v0.40.0)</summary>

*The four figures the September pass could only estimate were all re-measured in October. **The
start-up figure did not survive contact with a stopwatch, and that retired a headline claim**: ~97 ms
became ~1,925 ms (median of 1,853 / 1,925 / 1,933). Against Electron's typical 1–3 s that is
comparable rather than "10–30× faster to a window", which is what [electron.md](electron.md) said until
then. The NativeAOT build does start in 0.64 s, so the old number most likely came from that build
rather than the shipped one. Memory held: ~127 MB against ~130 MB, so the ~2.5–4× advantage over
Electron stands. Between v0.18.0 and v0.40.0 CupriFace gained a game controller with geometric focus
navigation, 3D transforms, `clip-path`, `::before`/`::after`, inline `<svg>`, background images,
`z-index`, WOFF 2 fonts, animated `filter`, OS file drops, and `CupriDoctor`, which did not exist at
v0.18.0.*

</details>

*Three findings from the September pass are recorded in the documents rather than smoothed over: the
Windows UIA bridge **did not initialise under NativeAOT** — fixed since by moving it to
source-generated COM ([mewui.md](mewui.md#the-aot-caveat-found-while-measuring)); the download this
project shipped was far larger than it needed to be, fixed in v0.19.0 ([electron.md](electron.md));
and the idle-memory figure those documents carried for a year was measured on the software fallback,
so the memory advantage over Electron is ~2.5–4×, not the order of magnitude previously claimed.*

## Ground rules for these documents

- Claims about CupriFace come from this repository — the docs
  ([DESIGN.md](../DESIGN.md), [TOOLBOX.md](../TOOLBOX.md)), the test suite, and
  measured numbers from the samples, stated with their conditions.
- Claims about other projects describe their *published, stable* feature set,
  not their roadmaps — and version-sensitive statements name the version they
  were checked against.
- Feature tables mark maturity honestly: CupriFace is young, and several of its
  rows say so.
