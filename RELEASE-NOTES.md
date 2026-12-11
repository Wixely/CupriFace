# Release notes

Per-release notes that CI splices into the GitHub release, so a breaking change is recorded in
the SAME commit that makes it rather than reconstructed from memory at tag time.

**How CI picks a section:** it looks for a `## <tag>` heading (e.g. `## v0.2.11`); if there isn't
one, it uses `## Unreleased`. So the normal workflow is: write under `## Unreleased` as you make
the change, and at release time either rename that heading to the version or leave it — both
publish the same text. But rename it before the NEXT release's entries start accumulating: a
left-behind Unreleased section republishes one release's changes in the next one's notes (v0.2.12
had to backfill the v0.2.11 heading for exactly this reason). Nothing here means nothing added,
which is the correct default for a release that breaks nothing.

Keep entries short and say what a caller must DO. The audience is someone whose build just broke.

## Unreleased

### Added

- `CupriDocument.TextInputNavigation = TextInputNavigationMode.NavigateAtBoundary` lets plain
  arrows leave single-line text and password fields. Up/Down moves focus; Left/Right moves only
  at a text boundary with no selection. Keyboard routing and arrow modes still apply. Off-centre
  vertical targets fall back to scoped Tab order. The default remains `Edit`; suggestions,
  selection shortcuts, numeric/multiline editors and IME composition retain their editing keys.

## v0.51.0

### Added

- **Rotated and skewed box-shadows are blurred once, not every frame** (#334). A GPU draws a
  blurred rounded rectangle cheaply only while it stays axis-aligned; rotated or skewed, Skia blurs
  a mask on the CPU for every shadow on every frame. Such a shadow is now blurred once into a small
  image and drawn as a textured quad; axis-aligned shadows are drawn exactly as before. On a Pixel
  10 Pro Fold (120 Hz), the frame lab's heavy scene (40 rotating tiles with shadows) went from
  46–48 fps with every refresh missed to 82 fps with timer pacing and a locked 120 fps with display
  pacing, at roughly half the CPU. **What to see:** under a large zoom-in a rotated shadow is a
  little softer than before. `doc.CacheTransformedShadows = false` restores blurring every frame;
  `doc.CachedShadowCount` says how many images the cache holds. `samples/AndroidFrameLab`'s
  **Shadow A/B** button measures both on a device.

### Changed

- **.NET 11 alongside .NET 10.** Every package carries a `net10.0` and a `net11.0` build (the
  Android packages `net10.0-android` and `net11.0-android`), so an app on the .NET 10 LTS keeps
  working unchanged and one on .NET 11 gets a build for its runtime. `CupriFace.Web.NativeAot` stays
  `net10.0` only: no .NET 11 NativeAOT-LLVM compiler has been published. Building this repository
  now needs the .NET 11 SDK (`global.json` pins 11.0.1xx) with the .NET 10 runtime beside it.
  **What to do:** nothing to stay on .NET 10. To move an app to .NET 11, change its target; for
  `net11.0-android` the Android SDK needs API 37 and the build needs JDK 21. A `net10.0` LLVM web
  app built with the .NET 11 SDK also needs `dotnet workload install wasm-tools-net10` — the host
  package now imports Emscripten itself in that case, because the SDK 11 workload no longer does
  for an app that sets `UsingBrowserRuntimeWorkload=false`.
- **SkiaSharp 4.159 and HarfBuzzSharp 15** (from 3.116.1 and 8.3.0.1). The Skia and HarfBuzz
  built into SkiaSharp 3.116 date from 2023; NuGet's vulnerability data does not cover native
  code, so this is where the security fixes in those two libraries arrive. Rendering is unchanged
  apart from anti-aliasing: the Showcase differs from the 3.116 render in 0.14% of pixels, all on
  the edges of curves (radio rings, the slider thumb, icons); text and layout are identical.
  **What to do:** if your app references SkiaSharp, SkiaSharp.Views or SkiaSharp.Skottie itself,
  move it to 4.159.0 too — the managed bindings and the native library must be the same version.
  SkiaSharp 4 marks the mutating `SKPath` methods and the sampling-less `DrawImage`/`DrawBitmap`
  overloads obsolete; they still work. **What it costs:** the newer native libraries are larger
  (Windows `libSkiaSharp` 9.6 → 13.3 MB, `libHarfBuzzSharp` 1.8 → 2.7 MB), so the single-file
  Viewer grows from 20.9 to about 24.4 MB.
- **A publish no longer carries SkiaSharp's native debug symbols.** SkiaSharp 4's Windows packages
  ship a `.pdb` beside each native library — 131 MB per RID — and publish copied them beside your
  app. The CupriFace package now leaves them out; set `CupriFaceKeepNativeSymbols=true` to keep
  them. The `cupri` tool targets `net10.0` and rolls forward onto later runtimes, and carries the
  eight common desktop RIDs rather than all sixteen SkiaSharp 4 ships, so it stays at ~57 MB
  instead of the 413 MB the symbols, two target frameworks and the new RIDs would have made it.

- **Dependencies updated.** AngleSharp 1.7.0 → 1.11.0, LibVLCSharp 3.10.1 → 3.10.2, Silk.NET
  2.22.0 → 2.23.0 and Tmds.DBus.Protocol 0.94.2 → 0.95.2. None had a published vulnerability; this
  keeps the HTML parser and the windowing stack current. **What to do:** nothing, unless your app
  references one of these packages itself at a lower version, in which case NuGet asks you to
  raise it. The Roslyn package the source generators build against stays at 4.14 on purpose: it
  decides the oldest compiler an app can build with, and 5.x would exclude the .NET 10 SDK.
  The SDL controller, axis and GL-profile names Silk.NET 2.23 deprecated, and Tmds.DBus's
  `Notification.Exception`, are replaced by their new names, so the Shell builds with no
  obsolete-API warnings. The samples now set `ArrowKeyNavigation` rather than the obsolete
  `ArrowNavigation` boolean.

### Fixed

- **The Android Viewer attached to a release runs on a phone again.** From v0.43.0 to v0.50.0
  the asset named `CupriFace-Viewer-…-android-arm64.apk` carried only **x86_64** libraries: the
  sample pinned the CI emulator's ABI, and that pin overrode the release's `-r android-arm64`. It
  installed on an emulator and nowhere else. The sample's ABI now follows `-r`, and CI fails if
  either APK carries any ABI but its own. **What to do:** if you sideloaded one of those releases
  onto a phone and it would not start, take this one. An app of your own was never affected — the
  pin was in the sample, not in a package.
- **`monospace` is monospaced and `serif` has serifs on Windows** (and `monospace` on macOS
  under SkiaSharp 4). Windows does not know the CSS generic names, so all of them came back as
  Segoe UI: code in `<cupri-markdown>`, the colour picker's hex field and anything else set in
  `monospace` was proportional. A generic the platform does not know is now resolved to the first
  real face present for it (Consolas, Menlo, DejaVu Sans Mono… / Times New Roman, Times, DejaVu
  Serif…). Linux was unaffected; fontconfig maps the names itself. **What to see:** monospace and
  serif text on Windows changes face — to the one it always asked for.
- **`font-variant-numeric: tabular-nums` no longer spreads letters apart** (#335). Two causes, both
  invisible on an ASCII string in a desktop face. A shaped run's cluster values are UTF-8 byte
  offsets, and they were read as string indexes, so after any non-ASCII character (`·`, `é`, an
  emoji) letters were padded as if they were digits — "engine" drew as "eng i ne" on Android. And
  the widest digit was measured by Skia while each glyph's advance came from HarfBuzz; where the
  two differ (Android, and macOS under SkiaSharp 4) a face whose digits are already one width
  still padded every digit. Both now come from the same shaper, and clusters are mapped back to
  characters. Confirmed on an Android 16 emulator with the frame lab's HUD.
- **Italic text in a family the platform does not know by name draws italic again.** Under
  SkiaSharp 4 an unknown family — including `sans-serif`, which Windows does not know by that
  name — comes back as the default face upright and regular whatever style was asked, so italic
  in the default family drew upright. The engine now asks again for the face it fell back to, by
  its real name, with the style; bold in that family also gets the real bold face rather than a
  synthesised one.

## v0.50.0

### Changed

- **A frame does less when less changed.** Measured with `samples/PerfBench` on one desktop: an
  animating frame of a 150-row page went from 2.2 ms and 599 KB allocated to 0.26 ms and 20 KB on a
  retained-canvas host (web, SDL) and to 1.0 ms and 43 KB on a full-frame one; a pointer crossing
  between two hover-styled elements from 1,110 KB to 82 KB; a model refresh from 3.7 ms and 3.4 MB
  to 1.6 ms and 0.33 MB. Rendered output is unchanged: every Showcase page except the
  live diagnostics readout is byte-identical to v0.49.0 at desktop and phone size. What is behind
  it:
  - **Layout runs only when something it reads has changed.** A transform, opacity, filter or
    shader animation, a scroll (wheel, finger, scrollbar or the coast after a flick), a hover
    that only recolours, and an unchanged frame keep the layout they have. Any other dispatch, a
    rebuild, an animated `width`/`height`, a loaded image, a registered font and a surface whose
    natural size changed lay out as before. **What to do:** nothing, unless your code writes to
    a `RenderNode`'s `Style` or geometry directly and expects the next frame to lay out from it.
    Change the model and call `Refresh()` instead.
  - **A resolved style is kept and shared.** An element whose parent style, tag, matched rules
    and inline style have been seen before holds the earlier result itself; nothing is parsed
    again and nothing is copied. That holds across rebuilds. **`RenderNode.Style` is therefore to
    read**: one object may be the style of many nodes. **What to do:** nothing, unless your code
    writes to a node's style — call `node.OwnStyle()` and write to what it returns.
  - **A rebuild keeps what did not change** (`CupriDocument.ReuseUnchangedMarkup`, default on).
    The template is cut into units — an element that can hide, a repeated element, any element
    with six or more nodes under it — and a rebuild moves last time's element into the new
    document, components already expanded, when every binding in the unit resolves to what it
    did and nothing has written to the old element since. One changed value costs the units it
    is in. A repeated element is found by what it binds, so a row inserted at the top of a
    150-row list makes one row and moves 149 (1,374 KB to 653 KB). The document a rebuild ends
    with is the same either way: two copies of every Showcase page, one keeping and one not,
    were driven through the same clicks, keys and refreshes and compared node for node and pixel
    for pixel after each. `CupriDocument.LastRebuild` says how much was kept.
    - **A unit holding a library's or an app's own component is expanded every time**, as before,
      because that component may read anything. A component whose expansion depends only on its
      element can say so by implementing `IStableExpansion`, and is then kept like the built-ins.
    - What is hidden (`display:none` inline) is kept as it was bound and is still in the DOM, so
      `ValidateAll()` and the doctor see what they saw.
  - **A `Refresh()` that only changed values writes them in place.** When every binding that
    resolves differently is text outside any component's tags, or a `class`, `style`, `title` or
    `aria-*` attribute of a plain element, the values are written into the document as it stands:
    no new DOM, no expansion, no new render tree, and scroll offsets, focus and hover are simply
    still there. On a 150-row bound page a refresh that changed nothing went from 653 KB to 13 KB
    and 0.04 ms, which is what a `RefreshIntervalSeconds` timer costs between changes.
    `LastRebuild.Patched` says when it happened.
    - **Anything else is a rebuild, as before:** a value a component reads, a list with a
      different number of rows, an element shown or hidden, text that becomes empty or gains a
      space at either end, and any refresh while a field is being edited, a menu or toast is
      showing, a press is held or a video is on the page. So is a page showing a component whose
      expansion is not declared stable.
    - **Only `Refresh()` does this.** The rebuilds the engine asks for itself — after a click, a
      key, a focus change — are full ones.
    - **What to do:** nothing, unless your code changes something the engine draws that is
      neither in the model nor an engine API — a static a component reads, say — and calls
      `Refresh()` to show it. Declare the component unstable (do not implement
      `IStableExpansion`) or set `ReuseUnchangedMarkup = false`.
  - **The built-in controls set their markup through `el.Markup`**, which keeps what a string
    parsed to and hands out copies, where `el.InnerHtml` parses it again on every rebuild.
    Available to any component: same result, same line.
  - **`:hover`, `:active` and `:focus` restyle the tree in place.** The render nodes are kept, with
    their geometry and scroll offsets, where a new tree used to be built and laid out. A change
    that adds or removes a box (`display`, `content`) still builds a new tree.
  - **An animation damages its own box.** A change to how a transform, opacity or filter group
    opens used to repaint the whole viewport on `RenderIncremental` hosts; only shaders were
    handled. A 24px spinner now repaints 24px.
  - **A rebuild resolves styles once.** `:hover` under a still pointer and `:focus` on the focused
    control are carried onto the fresh DOM before the tree is built, in place of a second cascade
    and a second layout after it.
  - **Hover, press and focus restyle only when a rule can tell.** A pointer crossing content that
    no `:hover` rule styles changes nothing and now costs nothing. **What to do:** if you used
    the `true` from `DispatchPointerMove` to mean "the element under the pointer changed", it no
    longer means that. It means something visible changed, which is what a host repaints on.
  - **Text is shaped once.** Shaped lines are kept between frames, keyed by text and font.
  - **The damage-clipped repaint replays only the commands that reach the damage.**
- **An element at `opacity: 0` emits no paint commands**, so a display list no longer contains
  the subtree of a faded-out tooltip or an element waiting for its entrance. Nothing was visible
  before either. An element with `filter: shader()` is still painted.
- **Android's 250 ms heartbeat stops while the activity is stopped**, and GPU caches are released
  when Android asks for memory.
- **`CupriDocument.FrameRequested` is raised for more than `Post`**: also when a remote image
  finishes loading, when a surface is registered, removed or publishes a frame while it is not
  ticking, and when a video's state changes. It may now be raised when nothing turns out to need
  drawing. **What to do:** nothing, unless a handler assumed posted work was waiting.
- **`LottiePlayer.CurrentFrame` returns the same image when read again within half a frame of the
  animation.** The engine reads it several times per frame and each read used to render again.
- **The web hosts publish the ARIA mirror when the document changes**, not on every painted frame.
  A settled frame after an animation still publishes.
- **The SDL window paces to what is left of 16 ms**, in place of sleeping 16 ms after every frame.
  Its GL presenter ran at half the display's rate.
- **`Animate` returns true on the frame a `width` or `height` transition ends**, since that frame
  writes the end value.
- `SkiaRasterizer` is `IDisposable`. `CupriDocument.Dispose` and `ThreadedRenderer.Dispose` call
  it. **What to do:** dispose one you constructed yourself.

### Added

- **CF0079: a hover or focus style that moves things.** `.btn:hover { border: 2px solid }` over a
  1px border grows the button, and the row below jumps every time the pointer crosses it. Both
  layouts are fine on their own, so no check could see it. The doctor now lays the page out at
  rest, hovers one element of each kind the page's own `:hover` rules watch, Tabs through every
  control when there is a `:focus` rule, and compares every box. A finding names the rule and the
  declaration that did it, and suggests `outline`, an inset `box-shadow`, a transparent border at
  rest, or `transform: scale()`. A page with no state rules pays nothing for it.
- **CF0042: a button nothing answers.** A `<button>` or `role="button"` element that no `OnClick`
  selector, `OnAction` attribute or built-in hook reaches — on it or on anything holding it — does
  nothing when clicked, and the keyboard skips it. The usual cause is a class renamed in the
  markup and not in the C#. Reported only when the doctor has the app's wiring (`configure:`, or
  `cupri check --app`): markup on its own would make every button look dead.
- **CF0090 is checked in each hover state too.** A hover colour pair too close to read is
  reported with the state it appears in: `[hovering "Save"]`.
- **`FrameTimings.AllocatedBytes`, `.Commands` and `.LaidOut`** on `CupriDocument.LastFrame`: the
  managed bytes a frame allocated, its paint command count, and whether it laid out. The dev
  tools' Performance tab shows the first two.
- **`samples/PerfBench` measures frames as well as rebuilds**, and `--budget` fails when a scenario
  allocates more than its budget. CI runs it. Allocation is gated and time is only printed, because
  bytes do not depend on how busy the runner is. `--json <file>` writes the figures.
- **`CupriApp.RetainFrame(DeviceProfile)`: a GPU host keeps the frame it drew and repaints only the
  damage.** A GL window's back buffer does not survive a swap, so those hosts rasterised the whole
  document every frame. The frame is now drawn into a render target the host keeps
  (`Paint.RetainedFrame`) and copied to the window. **On by default on the desktop GL window**,
  where a page with a fifth of the window animating drew in 6.0 ms against 7.0 ms. **Off by
  default on Android**: on a Pixel 10 Pro Fold it made no measurable difference to frame rate,
  frame intervals or CPU in any scene, and on the emulator, whose GL runs on the CPU, it was slower
  (40 fps against 44). Override it to return `true` to turn it on there; logcat says
  `frame: retained` when it is in effect. `samples/AndroidLottie` turns it on.
- **Android: animation frames now wake on the display's refresh** (`Choreographer`), not on a
  timer armed when the previous frame finished. The timer's period is the frame's cost plus the
  interval, so an animation never reached its frame cap. On a 120 Hz Pixel 10 Pro Fold the timer
  drew 95–98 fps against a cap of 120 and 50–54 against a cap of 60; the display's refresh drew
  120 and 60, at about the same CPU per frame or less. `CupriApp.FramePacingFor(DeviceProfile)` returns
  `FramePacing.Timer` to go back to the old wake. Logcat says `pacing: display` or
  `pacing: timer`. Only Android consults it.
- **`samples/AndroidFrameLab`**: the APK that measures both switches on a phone. It flips
  `RetainFrame`, `FramePacingFor` and the frame cap live, and its "Run all" button runs every
  combination against three scenes twice (about four minutes), then shows fps, p95 frame
  interval, missed refreshes and process CPU per combination and logs them as CSV under `cupri`.
- **Android video: no more "isn't responding" from a parked underlay, and no crash when the activity
  is recreated while a video starts.** A parked video underlay was `MatchParent` with a −100000
  margin, which in a `FrameLayout` makes the view 100000 pixels LARGER rather than moving it: its
  surface asked the compositor for a 101080×102201 texture and the app stopped responding (#332 —
  every launch on an API 36 emulator, at random on CI's). It is now parked at the display's size.
  And a player being disposed detached its LibVLC view at once, while LibVLC could still be
  creating its video output — a null window in `vout_window_New` and SIGSEGV, the intermittent
  "LibVLC at startup" failure of the device gate. The player now stops first, then the view is
  detached on the UI thread, then the player is freed. The display-refresh wake also stops when
  its activity is destroyed instead of re-arming against a disposed document.
- **A rebuild recycles the render nodes of what it kept.** The elements a rebuild carries over
  from the last one keep their render nodes too: each is reset to exactly what a new node is and
  built like one — matching, cascade and flags all run, so `:nth-child` on a row that moved is
  right — only without allocating it again. A restyle that has to build a new tree recycles all
  of them. PerfBench, KB per op: one row of a 150-row list changed 682 → 275, a row inserted
  676 → 269, a refresh that changed nothing 333 → 238. Off with `ReuseUnchangedMarkup = false`.
  **They keep their layout too**, when the layout being replaced was current: a recycled subtree
  with the same layout identity, the same children and nothing that layout reads from outside the
  tree (an image, a surface, a positioned or anchored box, a dragged size) keeps its geometry, and
  the next layout skips it when it is asked for it against the same constraints. Not while
  anything animates, and not after a resize, a font or surface change, a patch or a restyle that
  moved layout. `LastFrame.LayoutsKept` counts the subtrees skipped. One row of the 150-row list
  changed, rebuild and frame: 2.9 ms / 726 KB → 2.2 ms / 291 KB (PerfBench `list-row+render`).
- **A refresh that only changed text lays out the box holding it, not the page.** After a patched
  refresh (or a patched click), the next frame lays out again only the boxes whose text changed,
  against the constraints they were last laid out with — provided nothing outside them can tell:
  each comes out the same size and wants the same height; when anything above it sizes by content
  (a flex or grid container, a line, a positioned box) its min- and max-content widths are
  unchanged too; nothing inside it is positioned, and the page has no anchored popup. Anything
  else, or anything else happening before the frame, is a full layout as before.
  `LastFrame.LaidOutPartly` says which. On the 150-row inbox page, one changed title went from
  0.81 ms and 465 KB per frame to 0.19 ms and 27 KB (PerfBench `tick-one-text`, now budgeted).
- **A click, key or shortcut that only changed values is written in place.** The rebuild after an
  input that ran app code or wrote the model — a handled click, an activation from the keyboard, a
  shortcut, a value set from a slider, a radio arrow or assistive technology — now goes through the
  same patch a `Refresh()` does when all it changed is text or a class/style on a plain element:
  no new DOM, no expansion, no new render tree (`LastRebuild.Patched`). Before, only an app or
  host `Refresh()` could patch, and every interaction rebuilt. A press still held when its handler
  runs loses its `:active` mark and keyboard focus is re-marked, exactly as the rebuild did, and
  the patch is refused — a full rebuild follows — whenever focus moved into a field, a menu or
  toast is open, a video is on the page or inline validation is showing.
- **`doc.DecodeImagesAtDisplaySize`** (default `false`): a `<cupri-image>` shown smaller than it
  is, is decoded at the largest halving of its size that still covers the device pixels it fills
  (zoom and the host's scale included), not at full size. A 2000x1500 picture in a 100x75 box is
  drawn from 125x93 pixels — 46 KB instead of 12 MB — and renders the same within antialiasing
  for `contain`, `cover` and `fill`. JPEG and WebP decode straight to that size; other formats
  decode once and scale down. Layout still sees the real size, `object-fit: none` and background
  images use the full decode, and `ImageMemoryBudget` counts the small decodes.
- **`CupriApp.CoalescePointerMoves`** (default `false`): of the pointer moves that arrive between
  two frames, only the last reaches the document, as in a browser. Each move is a hit test and
  usually a hover restyle, and on a slider, a table column or a split being dragged a rebuild —
  and an Android batch carries every sample the touch screen took since the last frame, while an
  SDL window drains every motion queued since its last turn. A held move is always delivered before
  the next press, release, wheel notch, key or drop and before the frame, so nothing sees the
  pointer anywhere it was not; on Android the samples a move stands in for still feed the fling
  velocity (new `TouchInput.Sample`), and a pointer an element captured through `doc.OnPointer`
  still gets every sample. The browser hosts do not consult it: browsers already deliver one move
  per frame. `CUPRIFACE_LOOP_DEBUG=1` now counts the pointer moves that reached the document each
  second — more of them than frames drawn while the mouse moves is what this would save. The
  desktop Viewer turns it on with `--coalesce`.
- **`CupriApp.SleepWhenIdle`** (default `false`): the desktop and browser hosts stop turning their
  frame loop while nothing is happening. A GL window with nothing to draw looked again 112 times a
  second and the software window 65; with this on, both wait for the operating system to hand
  them an event and look 4 times a second. A browser page stops its `requestAnimationFrame` chain
  (60 callbacks a second into wasm) and runs 4. Input, `doc.Post` from any thread, an image or
  surface frame arriving, an assistive-technology request and the next `RefreshIntervalSeconds`
  tick all end the wait at once: work posted from another thread ran 0.3 ms later on a sleeping
  window, against 1 to 9 ms on one that polls.
  - **It does not sleep** while anything animates, while a controller the host reads is connected
    (set `doc.HostGamepadInput = HostGamepad.None` if the app has no use for one), while a second
    window is open, or while the dev tools are showing.
  - **What it costs:** anything a host only finds by looking is found on a quarter-second
    heartbeat instead of the next frame. In a browser that includes a remote image finishing and
    `doc.Post` from a continuation, because nothing in wasm can wake the page.
  - `samples/Viewer --sleep` turns it on. `CUPRIFACE_LOOP_DEBUG=1` prints once a second how many
    frames a desktop window drew, how often it asked whether it could wait, and why not when it
    could not. `window.__frames()` counts a page's frame callbacks.
  - Measured on Windows (GL and SDL software windows) and in Chrome on the Mono host. The NativeAOT
    host carries the same page code and has not been run.
- **`CupriDocument.ReuseUnchangedMarkup`**, **`CupriDocument.LastRebuild`**, **`IStableExpansion`**,
  **`ComponentRegistry.ExpansionIsStable(tag)`**, **`el.Markup`** and **`RenderNode.OwnStyle()`**:
  see "A frame does less" above.
- **`samples/PerfBench` reports allocation per rebuild phase**, and has rows for a rebuild after
  one value changed, a rebuild with nothing kept, a 150-row bound list with one row changed or
  inserted, and a timer refresh of that list with nothing and with one text value changed.
- **`CUPRIFACE_VERIFY_STYLES=1`** (Debug builds): every cached style is checked at each tree
  build against what it was when made, and the first field written to since is named. For
  anyone changing code that writes to a style.
- **`CupriDocument.SurfaceMipmaps`** (default `true`): set it `false` to draw live surfaces
  (video, Lottie, GL viewports) without building a mip chain for every frame. A clip shown at
  under half its natural size is then slightly less smooth.
- **`CupriDocument.ImageMemoryBudget`** (default 0, no limit): past this many bytes of decoded
  pixels, the images longest off screen are released, and loaded again if they come back.

### Fixed

- Shadow blur filters, clip rectangles and filter-chain intermediates are released when drawn
  rather than left to the finalizer. A plain `overflow: hidden` no longer allocates a rounded-rect
  object per clip per frame.
- The Mono web host copies the damaged rows of a frame to the canvas, not the whole frame twice.
- **A GL window with a GPU surface registered no longer draws on every refresh for ever.** Asking
  a producer for a frame counted as a frame arriving, which drew again, which asked again — even
  when the producer's element was on a page nobody was looking at and it returned at once. The
  desktop Showcase, which registers a 3D viewport, spent 12% of a core sitting on a static page;
  it now spends nothing measurable. A frame arrives when a producer publishes one.
- A surface shown by more than one element repaints all of them when its frame changes. Only the
  first was damaged on `RenderIncremental` hosts; a Lottie hid it by handing out a new image on
  every read.
- `RegexOptions.Compiled` is gone from the style resolver. Under NativeAOT and in WebAssembly it
  fell back to the regex interpreter; the patterns are source-generated now.
- **`tabindex` is honoured.** `tabindex="0"` (or any value of 0 or more) puts an element in the
  Tab order, and `tabindex="-1"` takes one out, even a button with a handler — it still answers a
  click. Both were ignored, so a custom control could only become a Tab stop by having a handler
  wired. Order is still the document's: positive values are not sorted ahead. The built-in video
  track and chapter rows, which already said `tabindex='0'`, are now Tab stops as they meant to be.
- **A grid sizes its rows for labels that wrap, from the first layout.** The grid measured each
  item before the item's padding and border were known, so on a document's first layout an item
  was measured as much as its padding wider than its cell. A button whose label wraps in its cell
  fit it on one line there, the row was sized for one line, and the second line painted over the
  button's border. A later layout at a new size read the previous pass's padding and came out
  right, which is why it looked intermittent.
- **CF0073 checks a grid of controls built as rows.** Three flex rows of two buttons, with the
  bottom-left label longer than the others, were neither one column nor one row, so the check
  skipped them — the most common shape of the defect was the one it missed. The k-th control of
  each row is now checked as a column, when every row has the same number of them, and the
  suggested fix names one `display:grid` for a set of buttons. CLAUDE.md and the `cupriface-ui`
  skill say the same thing up front: a set of buttons is one grid, not a flex row per line.

## v0.49.0

### Changed

- **Web builds no longer carry AngleSharp's legacy code pages** (#325): 612,764 bytes of
  `codepages.nlp`, and the code that reads them. A NativeAOT page loses 715 KB of wasm (183 KB
  under brotli), and a Mono page 174 KB of download. The engine never read them: it parses markup
  from a string. **What to do:** nothing, unless your app calls `Encoding.GetEncoding` for a legacy
  code page such as windows-1252 in a web build. That worked only because AngleSharp registered the
  provider, and now throws `NotSupportedException`. Register `CodePagesEncodingProvider` yourself,
  or publish with `<CupriWebLegacyEncodings>true</CupriWebLegacyEncodings>`.

### Added

- **A web build says when a page reaches for a part it left out** (#325). With
  `CupriWebVideo=false`, a page that has a `<cupri-video>` prints a console line naming the switch,
  instead of showing its poster with no explanation. With `CupriWebFileDrop=false`, a file dragged
  over a document with a drop handler does the same.
- **TOOLBOX.md §8.1.4 documents the bundled fonts**: what Noto Sans covers, its licence (OFL 1.1,
  shipped in the packages), why the default stays `all`, and how to bring your own face. It also
  records how much of a web build is native Skia and HarfBuzz: just under half the code.

## v0.48.0

### Added

- **Minimal web builds: leave out the controls, fonts, video and file drops a page does not use**
  (#325). Each of these removes code at publish time, not just at run time:
  - `ComponentRegistry.Of(new SliderComponent(), ...)` registers only the controls named, so a
    trimmed or NativeAOT publish drops the rest. `Default()` constructs every control, so every
    control stays.
  - `<CupriWebFonts>regular|none</CupriWebFonts>` leaves out the web hosts' bundled bold face, or
    both faces. Bold text is then the regular face thickened.
  - `<CupriWebVideo>false</CupriWebVideo>` and `<CupriWebFileDrop>false</CupriWebFileDrop>` leave
    out the host's video backend and drop reader.

  `samples/WebLlvmShaders` is now the minimal build: 15,768,972 → 14,557,940 bytes of wasm, and
  3.90 → 3.63 MB under brotli. CI checks the published output: what is excluded is absent from
  ILC's map and the wasm, the page's exports are all there, and the page runs in Chromium. Both
  builds' sizes go to the job summary. TOOLBOX.md §8.1.4 has the figure for each setting.

- **A NativeAOT-LLVM Release publish now links for size** (#325). The host's targets set
  `OptimizationPreference=Size` and emcc `-Oz`, which runs wasm-opt and minifies the JS glue, in
  place of the compiler's quick `-O1` link. On `samples/WebLlvmShaders` the wasm goes from
  14,557,940 to 12,176,449 bytes and the JS glue from 395,097 to 202,199. Under brotli the download
  is about 76 KB smaller. Publishing takes about 75 seconds longer;
  `<CupriWebOptimizeSize>false</CupriWebOptimizeSize>` restores the quick link. An app's own
  `OptimizationPreference` or `EmccExtraArgs` still wins. `<StackTraceSupport>false</StackTraceSupport>`
  saves another 157 KB under brotli, and TOOLBOX.md §8.1.4 explains why it is not the default.

- **Dev tools for desktop apps: hot reload, an F12 inspector, and the doctor on every save.** In a
  Debug build of a desktop app, saving `Assets/App.html` or `App.css` reloads it into the running
  window with the model, focus and scroll intact, and a C# hot reload (the debugger's, or
  `dotnet watch`) re-reads markup written in code. Every reload runs `CupriDoctor`, and its findings
  are printed in the compiler's format (`App.html(12): error CF0060: …`), so VS Code's Problems panel
  lists them — `.vscode/tasks.json` has a `watch-viewer` task with the matcher. **F12** docks an
  inspector beside the app: the element tree (empty and overflowing boxes flagged), a picker, the box
  model, computed values, matched rules, bindings, attributes, the line the element was written on
  with an *Open in editor* link, and the doctor's findings. **Pop out** moves the panel into a window
  of its own beside the app (the app gets its full width back); **Dock** brings it back. **The markup
  is editable from the panel:** delete an element, edit it as HTML, insert HTML after it or inside
  it, cut / copy / paste elements, undo — live in the running app, and **Save to file** writes the
  result back to the `.html` (only when the file still holds what the edits started from). Edits
  splice the markup TEXT, so indentation, comments and line endings are kept. Details in TOOLBOX.md
  §"Dev tools".
- **Release builds have none of it — not hidden, removed.** The tools hang off a feature switch,
  `CupriFace.DevTools.IsSupported`, that CupriFace.Shell's build targets set from the APP's
  configuration: true in Debug, false otherwise, and a trimmed or NativeAOT publish drops the code
  behind it. Set `<CupriDevTools>true|false</CupriDevTools>` in the app's project to decide yourself.
- **The shortcut is the app's to move.** Override `CupriApp.DevToolsShortcut` with another
  `KeyChord` — `new(EditKey.F12, KeyMods.Ctrl | KeyMods.Shift)` — or return null to keep every key.
  Modifiers must match exactly, so a remapped chord leaves plain F12 to the app.
- **`cupri`, a command-line preview — the CupriFace.Tool package** (`dotnet tool install -g
  CupriFace.Tool`). `cupri preview App.html --model sample.json` renders the page through the engine
  at a desktop and a phone size into one PNG and prints CupriDoctor's findings in compiler format;
  `cupri check` is the findings alone with an exit code, for CI. It exists because a browser is the
  easy way to look at HTML and the wrong way to look at CupriFace markup — it hides exactly the
  silent failures the doctor finds. The model is JSON, bound and checked like an app's model.
- **`cupri preview --app MyApp.dll`** previews a built app — its own markup, C# model, component
  library and `Configure` — rather than a page and a JSON model, and names the `.html`/`.css` the
  markup came from in its findings. `--sizes app` is the size the app's window opens at.
- **A Performance tab in the F12 dev tools:** a bar per frame against the 60 fps line, frame time
  avg / p95 / max, frames over budget, the layout / paint / diff / raster split, and the last
  rebuild broken down by stage. Recorded per document, only while the tab is showing.
- `CupriDocument.LastFrame` is now set by `Render` too. It was only set by `RenderIncremental`, so on
  the GL window — which draws every frame with `Render` — it never changed after startup.
- **A skill for coding agents: `cupriface-ui`.** In this repository at `.claude/skills/cupriface-ui`;
  `cupri skill` installs it into any project. It tells an agent that CupriFace is not a browser, to
  look at its UI with `cupri preview` rather than a browser, and the layout rules that differ.
- **Binding typos are a build warning now.** Every `{{Path}}` in an app's markup is checked against
  the C# model it is bound to, and one that names nothing is reported by the compiler as **CF0060**
  — the doctor's code, a Warning, at the line and column in the `.html` file (or inside the C#
  string the markup is written in): `App.html(12,25): warning CF0060: {{NavComponnets}} does not
  name anything on ShowcaseModel, so it renders as empty text. Did you mean {{NavComponents}}?`
  The model is worked out from a `CupriApp` (its `Html`/`MarkupSource` and the static type its
  `Model` returns) and from `CupriDocument.Load(markup).Bind(model)`; anything else says so with
  `[CupriMarkup("Assets/App.html")]` on the model class (or
  `[assembly: CupriMarkup("Assets/App.html", typeof(Model))]`). Models whose names cannot be known
  from their type — `object`, an interface, a dictionary, JSON, `IBindableShape` — are not checked.
  `dotnet_diagnostic.CF0060.severity = error` in a `.globalconfig` (`is_global = true`) fails the
  build on one and `= none` turns it off — an `.editorconfig` section does not reach a finding in an
  `.html` file. `<NoWarn>CF0060</NoWarn>` works too. Details in TOOLBOX.md §3 "Build-time binding checks".
- **The CupriFace package now carries the Assets pipeline.** Every file under an app's `Assets/`
  folder is embedded under its logical name (`Assets/App.html`) and the typed `Assets` class is
  generated, with nothing to import — previously that took `CupriFace.Resources.targets`, which only
  existed inside this repository. **If you copied that file into your project, delete the copy and
  its `<Import>`** (a leftover copy is tolerated, not needed). An app whose `Assets/` folder belongs
  to something else sets `<CupriFaceAssets>false</CupriFaceAssets>`.
- `IBindableShape`: a model whose properties are not .NET properties (JSON, a dictionary) lists its
  names, so CupriDoctor's binding check (CF0060) can check it — by value, into repeated items.
- `CupriDocument.ReplaceSource(html, css)` swaps a live document's markup and stylesheet, keeping its
  model and state — the call hot reload makes, public for an app that loads its UI some other way.
- `CupriDocument.TemplateHtml` is public: the markup the document is built from now, after any
  `ReplaceSource`.
- `EditKey.F1` … `EditKey.F12`: the desktop windows now deliver the function keys (one-shot, no
  auto-repeat). The engine gives them no meaning, so they reach an app's own key handling.
- **Component libraries: ship `cupri`-style controls as an ordinary NuGet class library**
  (COMPONENT-PACKAGING.md, TOOLBOX.md §8). A library implements `ICupriComponentLibrary` (`Name`,
  a tag `Prefix` such as `"acme-"`, `Components`, shared `Css`) and the app adds it with
  `registry.Add(new AcmeControls())` — usually through an extension method the library ships,
  `base.Components.AddAcmeControls()`. All registration is explicit code: trim- and NativeAOT-safe.
- **Components can carry behaviour: `ICupriBehaviour.Attach(CupriDocument)`.** Called once per
  document; the component registers ordinary `OnAction` / `OnPointer` / `OnRebuilt` handlers keyed on
  attributes its own markup emits, so they keep working across every rebuild. A package now ships
  markup, CSS and handlers, and the app wires nothing.
- **An override contract, pinned by tests.** Component CSS is emitted in layers — built-ins, then
  libraries, then the app's own components and replacements — all before the app's stylesheet, so
  at equal specificity the app always wins, a library beats the built-ins it restyles, and a
  replacement beats what it replaced, whatever order things were added in. **Component class names
  (`.cupri-button`, `.cupri-tt-bubble`, …) are now public API**: renaming one is a breaking change.
- **`ComponentRegistry.Add` and `Replace`, which say what they mean.** `Add` refuses a tag that is
  already registered (`ComponentConflictException`, naming the owner); `Replace` refuses a tag that is
  NOT, so a misspelled override throws instead of quietly adding a dead control; a library is refused
  whole if any tag lacks its prefix or is taken — a library only adds, only the app replaces. Also
  `Find(tag)` (wrap a component you cannot subclass), `Registrations`, `Libraries`, `Conflicts`.
- **Every built-in component is unsealed** (`ButtonComponent`, `SliderComponent`, …): subclass one,
  call `base.Expand(el)`, adjust the result, and `Replace` the original — or give the subclass its
  own `Tag` and `Add` it beside the original.
- **CupriDoctor CF0022** (warning): a tag registered twice through `Register`, the second silently
  winning. **CF0020** now also covers a library's prefix (an unknown `<acme-*>` is an error with a
  suggestion), and notes (info) any other custom-element-shaped tag nothing handles — which is what
  `cupri preview` shows for a page using a library, since the tool knows only the built-ins.
- `samples/ComponentLibrary` (the `Leaf.Controls` package: `leaf-counter`, `leaf-card`,
  `leaf-status`) and `samples/ComponentLibraryApp`, which consumes it through a ProjectReference or
  through its packed `.nupkg` — the proof that the packaging works, not a description of it.

- **Open, Save and folder dialogs: `doc.FileDialogs`.** `OpenFilesAsync` / `OpenFileAsync` (filters,
  multi-select, initial folder), `SaveFileAsync` (default name, filters) and `PickFolderAsync`, with
  `FileFilter("Images", "png", "jpg")` for the type list. They return paths, **null when the user
  cancelled**, and the code after the `await` runs on the document's thread, so it may touch the model
  directly. The app keeps drawing while a dialog is open. **Null on a host without dialogs** (web,
  Android, headless) — check before showing an "Open…" button. Windows uses the Common Item Dialog,
  macOS `NSOpenPanel`/`NSSavePanel` as a sheet, Linux the xdg-desktop-portal FileChooser.
  `CUPRIFACE_FILE_DIALOGS=0` turns them off. TOOLBOX.md §8.1.3.
- **More windows: `doc.Windows.Open(app)` / `Open(document, options)`.** Another `CupriApp` or any
  document in a window of its own, on the same thread as the main one, with all of its input — pointer,
  wheel, keys including the F-keys, text, clipboard chords, drops, cursors. `AppWindow.Close()`, a
  `Title` setter, and `Closed` with the reason (`User`, `App`, `Host`). Null where a host cannot open
  windows. Second windows draw in software and do not yet get touch, controllers, native video
  overlays or the accessibility bridges. The dev tools pop-out is now built on the same window.
- `samples/DesktopDemo`: a small notes app with Open…, Save as…, Choose folder… and a second window.
- **Verified on Windows only.** The Windows dialogs were driven for real (OK with a typed path, OK
  with a default name and extension, Cancel, WM_CLOSE, a cancelled token, a refused second request)
  and second windows by synthetic SDL input on the software path, at 150% scaling. The macOS and Linux
  dialog code, and second windows beside a GLFW (GPU) main window, are written but **have never run** —
  expect the first run there to find something.

### Changed

- **`ComponentRegistry.Register` still lets the last registration win, but no longer silently**: a
  second registration of a tag is recorded in `registry.Conflicts` and reported by the doctor as
  CF0022. Nothing breaks; to quiet it, say what you meant — `Replace(...)` for an override, `Add(...)`
  for a new tag. (The TOOLBOX example used to register `cupri-rating`, which is a built-in.)
- Component CSS order within the aggregated stylesheet now follows the layers above. Built-ins come
  first as before; an app that registered a component over a built-in now gets that component's CSS
  after the built-ins rather than in the built-in's old slot, which only matters if you relied on a
  built-in rule beating your replacement's at equal specificity.

### Fixed

- **The NativeAOT web host no longer keeps every method it contains.** It rooted its whole
  assembly so the page's exports would survive trimming. That also kept every method a feature
  switch had made unreachable. It now roots only the exports, which keep the rest by calling it:
  71,685 bytes off the full Showcase with nothing set, and the export list is unchanged.
  `<CupriWebRootWholeHost>true</CupriWebRootWholeHost>` restores the old root. (#325)
- **The Settings sample fits its own window and a phone.** Its panel was a content-box `width:520px`
  plus padding and margin, 620px in all: 20px past its own 600px window and 208px past a phone. It is
  now `border-box` with a `max-width`, and narrows its labels below 480px. (#326)
- **Work posted with `doc.Post` now runs on the SDL software window when nothing else changes.** The
  incremental renderer's fast path returned before draining the queue, so on an otherwise idle page
  posted work never ran — and the host was woken for it again on every tick. Hosts drawing with
  `RenderIncremental` get it for free.

- **`doc.Focus(selector)` moves keyboard focus to the field as well as the caret.** Called from a
  button's click handler — "Edit" putting the user into a field — it left the button marked focused
  beside the field, so the document had two focused things, Tab continued from the button, and the
  button was drawn as an empty field with its label gone.
- **A field focused from code can be clicked into, selected and copied from straight away.** After
  `doc.Focus(selector)` the field showed no caret, no selection and no `:focus` style until a key had
  been typed — it was focused but never marked as the focused field, which is what all three are
  drawn from — and every click put the caret at the start. Fields that `Focus`, `SetFieldValue` or an
  autofocus leave without an edit buffer (meaning "read the model") were read as EMPTY by the click
  path, `CopySelection`, the IME/host text state (`GetTextInputState`) and a tag box's Backspace
  check, which could take back a chip from a field that had text in it. All of them now read the
  model the way the edit paths already did.
- **CupriDoctor no longer reports every binding inside a repeat over an `IEnumerable<T>` property**
  as CF0060. Its item-type lookup asked the interface for the interfaces it implements, which do not
  include itself, so a list typed `IEnumerable<Row>` (rather than `List<Row>` or an array) had no item
  type and every `{{Field}}` in its rows was an error on markup that rendered correctly.
- **`cupri-textarea` shows the spaces that were typed.** Its lines used normal white-space, so runs of
  spaces collapsed and leading ones vanished — indented text lost its indentation, and the caret,
  placed by index into the real text, drifted off what was drawn. Now `pre-wrap`, as a browser's is.
- **The soft keyboard no longer covers the field it was opened for.** A field was only brought
  back into view when it sat inside exactly one scroller, and on Android only. Now, on every
  host, a focused field is revealed through every scroller it is inside, and when nothing can
  scroll far enough — a field at the bottom of a page that does not scroll — the page itself
  slides up by what is missing and returns when the keyboard goes or the field loses focus
  (`doc.ViewportPanY` reports it). `position:fixed` chrome stays on the screen edge and the field
  is kept clear of a bar pinned there. Nothing to call: a host that resizes for the keyboard is
  handled by the engine, so `EnsureCaretVisible()` is no longer needed after a resize.
- **Web hosts: the keyboard is now seen at all.** A phone browser leaves the canvas full height
  with the keyboard over it; the page now reports the covered part (`visualViewport`) and the app
  is laid out in what is left. The same report means a `100vh` canvas no longer hides its bottom
  edge behind a mobile browser's toolbar. **If you ship your own copy of `main.js`, take the new
  one**; a host with its own interop needs the `SetViewportInset` export. Verified against the
  host core and in headless renders, not yet on a physical phone.
- **`DumpTree` reports a `position:fixed` node where it is on screen.** It added the offset of
  whatever the node was nested in, so the coordinates were wrong to hand to `DispatchClick`.
- Android picture-in-picture video now restarts when its activity becomes visible after the device
  is unlocked, even when Android does not resume the PiP activity. No caller changes are required.

## v0.47.0

### Added

- **Shaders: `shader(name)` runs an SkSL program on any element, or on the whole page.**
  `background-image: shader(plasma)` paints a box with one; `filter: shader(wave, amount 4)` hands
  the element's own pixels to one as `iChannel0`; the same filter on `body` covers the page,
  overlays included. Declare a shader in the stylesheet as `@shader name { … }` or register it
  with `doc.Shaders.Register(name, sksl)`. The engine fills in `iResolution`, `iTime`, `iMouse` and
  `iChannel0` for a shader that declares them; your own uniforms are set where the shader is used
  (`shader(name, uniform value)`, so `var()`, bindings and `@keyframes` all reach them) or with
  `doc.Shaders.SetUniform`. A Shadertoy-style `mainImage` is accepted as written, y-up included —
  though SkSL is not GLSL, and `texture()`, `while` and multi-pass shaders do not carry over. It
  needs no GPU: the CPU raster backend (headless rendering, the software window, the web host)
  runs the same shaders. See TOOLBOX.md §5 and `samples/Shaders`.
  - **A shader that declares `iTime` keeps the host drawing** for as long as it is on screen
    (`HasActiveAnimations` and `HasActiveTransitions` are both true). A custom host that already
    honours those needs no change; one that draws on its own schedule must call `Animate` with a
    rising time, or the shader holds its first frame.
  - **`CF0054`**: a `shader()` whose `@shader` block did not compile, with the compiler's message,
    or whose name refers to nothing. Both otherwise paint as though the shader were not written.
- `BackgroundLayer` has a third member, `Shader`. Code that constructs or deconstructs one
  positionally with two values still compiles; a `switch` over its two old members should add it.
- **Experimental, off by default: the NativeAOT web host can paint on the GPU, falling back to
  the CPU by itself.** Nothing changes for an app that updates: the CPU path stays the default.
  Opt in with `data-renderer="auto"` on the `<canvas id="cupri">` in your page, or try it with
  `?renderer=auto` on the URL. When the browser has a real WebGL2, Skia then draws straight into
  the canvas instead of rasterising in wasm and copying out with `putImageData`. An animated shader frame at 960x640 went from 626 ms
  to 5.3 ms in Firefox and from 160 ms to 1.7 ms in Chrome; an ordinary full repaint gains about a
  third. The CPU path takes over when there is no WebGL2, only a software WebGL, a context Skia
  refuses, a GPU frame that fails, or a context lost and not restored within 3 s. The last two
  happen mid-run, and the page carries on on a fresh canvas with its input intact. Video,
  transparent overlays and 3D underlays work on both paths.
  - `data-renderer="webgl"` is the same but also accepts a software-only WebGL;
    `data-renderer="cpu"` states the default. `?renderer=auto|webgl|cpu` on the URL overrides the
    attribute. An app left on the default reports why in `doc.Renderer`, with the attribute that
    turns the GPU on.
  - `samples/WebLlvmShaders` opts in; `samples/WebLlvm` does not.
  - The Mono host stays on the CPU, and reports that it has no GPU path.
  - A custom host built on `WebHostCore` can paint into any `SKSurface` through
    `IWebGpuTarget` and `WebHostCore.UseGpu`, and fall back with `WebHostCore.FallBackToCpu`.
    `WebGlTarget` implements it for Skia's GL backend.
  - An app that names its own `<DirectPInvoke Include="emscripten" />` no longer needs to; the
    host's build targets now include it.
- **`doc.Renderer` says what a document is drawn with, and why.** Every host reports it: the
  desktop host its GL window, or the SDL software window and the reason it is there; Android its
  GL ES renderer; the web hosts WebGL or the CPU and why. `doc.RendererHistory` keeps every
  change, `RendererChanged` fires on each, and `DebugDump()` includes both. In a page,
  `__cupri.rendererState()` returns the same as JSON. Custom hosts call `doc.ReportRenderer`.
  The Showcase's Diagnostics page and `samples/Shaders` show it.
- `samples/WebLlvmShaders`: `samples/Shaders` on the NativeAOT-LLVM host.
- **The desktop GL window falls back to software mid-run.** Previously a GPU lost while the
  window was open left it frozen or blank: Skia turns every draw on an abandoned context into a
  no-op. Now an abandoned context, a surface that cannot be made, or a frame that fails closes the
  GL window and continues in the SDL software window with the same document, and `doc.Renderer`
  says why. The new window opens at the app's default size and position. A GL viewport on the old
  context moves to its readback lane rather than freezing on its last frame.
  `CUPRIFACE_SIMULATE_GPU_LOSS=<seconds>` triggers it on purpose.
  - Hosts can tell surface producers the same thing with `SurfaceRegistry.GpuContextLost()`.
    `IGpuSurfaceSource` gains `OnGpuContextLost()`, with a do-nothing default, so existing
    producers compile unchanged.

### Fixed

- Android video startup, pause, and media-session status no longer make blocking LibVLC calls on
  the UI thread. Native player teardown also drains in the background instead of waiting for a
  slow live stream on Android's main thread. Live or slow media inputs no longer cause an
  input-timeout ANR while opening or replacing a video element. No caller changes are required.
- SDL resize callbacks no longer enter rendering while another frame is active. Native child
  surfaces can now resize during a frame without concurrently mutating document collections.
  No caller changes are required.
- Android video keeps the screen awake during playback and restarts the decoder at its saved
  position after the activity becomes visible again. Unchanged video bounds no longer request
  another native layout on every frame. Custom Android video backends may implement the new
  optional `SetActivityVisible` hook to handle activity stop/resume.
- Keep a held scrollbar thumb attached to the live render tree when focus or hover styling
  changes between pointer moves. Virtual lists no longer stop dragging after a focus restyle.
  No caller changes are required.

## v0.46.0

### Added

- **`CF0077`: a rounded box flush against the edge of what holds it.** A button with no padding
  between it and the side of a card, or a card with no gutter between it and the side of a phone,
  reads as jammed against the side rather than placed inside it. CF0074 asks this of two siblings;
  CF0077 asks it of a box and its nearest visible container, or the screen. Both corners on the
  touching side must be rounded, so a bottom sheet rounded only on top stays quiet, and a header
  that fills a card's corner with the card's own radius is a fit, not a collision. Info, like
  CF0074. Run it at a phone size: a centred card capped at 600px only loses its gutter there.
- **`CF0078`: wrapped flex lines with nothing between them.** `column-gap` spaces items along a
  line; only `row-gap` (or `gap`) spaces the lines. A wrapping row written with `column-gap` looks
  finished until it wraps, and then its second line sits flush on its first. A warning when the row
  has a column gap and no row gap, info when it has neither. Fix: `row-gap`, or `gap` for both.

Both are new findings on existing markup, not new errors: CF0077 is info, and CF0078 is a warning
only where a column gap shows the spacing was meant. A test that asserts `IsClean` on a document
with a rounded card pressed against the screen will now see CF0077 — give the card a margin.

### Fixed

- **A document rebuild mid-fling no longer stops the fling.** An app that refreshes on a cadence
  handed the next animation step a tree no layout had reached yet, whose scroller reported
  `MaxScrollY` 0 and so "not scrollable" - and the fling was stopped dead on the first refresh
  after the finger lifted. A chat that rebuilt at 20 Hz had no momentum at all on a phone. On an
  unlaid frame the fling now keeps moving against the scroll range from the last frame that WAS
  laid out, and the layout that follows clamps to the real one, so it travels the same distance
  however often the document rebuilds - including before every frame, where an app refreshing at
  or above the frame rate would otherwise have a fling that never moved and never ended. Nothing
  to change in your app.

## v0.45.0

### Fixed

- **An Android app playing a local `<cupri-video>` no longer crashes if its activity is destroyed
  while the video is still loading** (#317). Destroying the activity frees the shared LibVLC
  instance, and a player still spooling its file then built its media against it: `libvlc_retain:
  assertion "p_instance != NULL" failed`, SIGABRT, process gone. Most often seen at startup. The
  media is now built inside the same native-call gate the player's other workers use, so teardown
  waits for it or it never starts. Nothing to change in your app.

### Added

- **`CupriDoctor.Check(doc)` checks a LIVE document in the state it is in** — the drawer open, a
  row selected, the focus three Tabs in — rather than a fresh one built from strings, which only
  ever shows the state a document loads in. Reads the template, stylesheet, model and component
  library off the document; lays it out one frame at its current viewport (or a size you pass)
  and leaves it as it was. From a debugger or another thread: `doc.Post(() => CupriDoctor.Check(doc))`.
- **`CupriDoctor.Sweep(html, css, …, viewports, options)` checks the states a document gets into.**
  Every `{{path}}` in the markup that is a writable bool on the model — what `open="{{Flag}}"` and
  `display:{{Flag}}` bind — is flipped alone, all together and in pairs, then the focus is Tabbed
  through every control, each state at each viewport. Findings present as the document loads are
  plain; the rest are stamped `[with DialogOpen, DrawerOpen]` or `[focus on "Save"]`. The model is
  flipped in place and put back. `SweepOptions` names flags, switches pairs or focus off and caps
  the checks; `CupriDoctor.DiscoverFlags` lists what would be flipped.
- **`InteractionCrawl.Click(app.CreateDocument, w, h)` clicks every control, each on a fresh
  document, and checks after each** — the states a click handler produces, which no flag names.
  Stamped `[after clicking "Show details"]`. `CrawlOptions` filters and caps.
- **`CF0076`: a positioned box that lands off-screen** — a popup, tooltip, popover or toast placed,
  or sized, so part of it is past the viewport edge where nothing can scroll it into view. The
  overflow checks ask whether contents fit their box; this asks whether the box is somewhere. The
  first thing the sweep found: the drawer panel, `height:100%` plus padding, 44px taller than the
  viewport (fixed below).
- `Finding` has a seventh positional field, `State` (empty outside a sweep or crawl), and
  `DoctorReport.Checks` says how many documents were laid out for a report.

- **`CupriFace.Media.NativeCallGate`**, the gate that fix uses, for anyone writing their own video
  backend. Workers call `TryEnter`/`Exit` (or `Run`) around native calls; `Close` refuses new
  entries and waits for the ones inside, so the native object can then be freed safely. It shares
  the owner's lock, so `lock (sync) { if (gate.IsClosed) … }` checks stay atomic with the close.

## v0.44.1

### Fixed

- **A second rebuild before a layout no longer sends a scrolled-up reader to the bottom of a
  `follow-tail` / `anchor="bottom"` list.** Asked of a tree no layout had reached yet, "is this
  scroller at the bottom?" read its MaxScrollY of 0, so every offset counted as the end - and the
  restore that follows a list's tail put a reader who had scrolled up straight back there. A host
  produces exactly that whenever its refresh cadence lands in a frame the app has already rebuilt
  in, which on a render-on-demand phone is often: a chat log jumped to the newest message on the
  next scroll after a message arrived or a page of history loaded. The answer is now carried from
  the last laid-out frame, the same way an unlaid node's height already was. A scroller with no
  laid-out frame behind it keeps the old answer, so a `<cupri-textarea follow-tail>` log still
  opens at its last line. Nothing to change in your app.

## v0.44.0

### Added

- **`CF0075`: contents that paint over a sibling.** A flex card shrunk below the long token in it, or
  a `white-space:nowrap` title beside a row of buttons, spills its text under the neighbour without
  ever reaching the viewport edge — so `CF0072` had nothing to say. The new check compares the part
  of a box's painted extent OUTSIDE its border box with its siblings; overlap by design (negative
  margins) has no spill and stays silent. Reported once per box and side.
- **`CupriDoctor.Check(html, css, viewports, …)` checks one document at several sizes** and stamps
  each finding with the sizes it appears at — `[at 412x915 only]` — so a responsive layout's
  "desktop fine, phone broken" is one report. `Finding.Viewports` carries the stamp;
  `CupriDoctor.DesktopAndPhone` and `DesktopTabletAndPhones` are the usual lists.
- **`DeviceSheet.Render(doc, viewports)`** renders the same document at every size side by side
  in one image with every box outlined, so an overlap shows as rectangles crossing. One read of one
  PNG covers the desktop and the phone.

### Changed

- **BREAKING: a flex item in a row no longer shrinks below its content** — CSS flexbox's automatic minimum
  (`min-width: auto`), which the engine never had. A card holding a long URL stops at the URL and
  the ROW overflows, as it does in a browser, instead of the URL painting under the next card. An
  item with a pixel width still shrinks, down to the smaller of that width and its content. Items
  are released from the floor the ways CSS releases them: `min-width: 0`, any `overflow` other
  than `visible`, or text allowed to break inside a word (`overflow-wrap: anywhere`,
  `word-break: break-all`). **What to do if a row that used to fit now runs off the side:** it was
  already painting over itself — give the row `flex-wrap: wrap`, stack it in a `@media` rule, or
  say `min-width: 0` on the items you mean to crush. `cupri-cell` says it already, because a
  table manages its own columns; a `cupri-toolbar` in the Showcase wraps below 600px.

### Fixed

- **An absolutely positioned box with `width:auto` and ONE horizontal edge pinned now shrinks to
  its content**, as CSS says and as `position:fixed` already did. It was laid out as a block filling
  its containing block, so a badge with `right:8px` and no width came out as wide as its card, at
  a negative x, and painted across everything in it. A box with both `left` and `right` still
  stretches between them. If you relied on the fill, say `left:0; right:0` or give it a width.
- The Showcase's Markdown page stacks its two panes below 600px. The textarea's floor was wider
  than its pane and painted under the other one at 393dp — the first thing `CF0075` found.

### Changed

- `Finding` has a sixth positional field, `Viewports` (empty unless the sweep set it). Positional
  deconstruction into five variables no longer compiles; construction with five arguments still does.

## v0.43.0

### Added

- **A second window can show the same transport without a second decoder.** Build a control-only
  document containing the same `<cupri-video controls>` markup and call
  `UseVideoControls(source, existingPlayer)`. The document BORROWS the player: ordinary button,
  seek, chapter and fullscreen handling all apply, while the original document keeps ownership and
  disposal. Nothing to change in your app.
- **`<cupri-video volume-controls>` adds an application-owned volume slider.** Hovering the
  existing mute button reveals an accessible pointer/keyboard vertical slider; clicking the speaker
  still toggles mute. Omitted by default, so phone and TV hosts keep leaving volume to the platform.
- **`panel-only` on the video track and chapter companions** drops their own toggle button, so an
  application-owned tab strip can drive one stable content region without a nested control.
- **A video can be handed to a host's own pop-out window, through a seam the engine does not
  implement.** A backend that can move its existing native output into a second window implements
  `IVideoPopOutPlayer` (and optionally `IVideoPopOutStateNotifier` to report its own window being
  closed); `CupriDocument.SetVideoPoppedOut` / `IsVideoPoppedOut` drive it, `VideoPopOutStateChanged`
  reports it, and a track-enabled video's context menu grows a Pop out player item. The decoder is
  never reopened — popping out is presentation, not a second playback session — and element/host
  fullscreen is released first, so the application is not left fullscreen around an empty video.

  **CupriFace ships no pop-out window.** Native window chrome differs per platform and cannot be
  verified headlessly, so it belongs in the host or application that can put one on screen. With no
  capable backend the menu item is ABSENT rather than greyed out, which is the case on the web, on
  Android, and with the portable WebM decoder. Nothing to change in your app.
- **Android video hosts can opt into native picture-in-picture.** Override
  `CupriActivity.EnablePictureInPicture`, declare `SupportsPictureInPicture = true` on the activity,
  and use an Android backend implementing the PiP seam. CupriFace's LibVLC backend keeps the same
  decoder and MediaSession alive, fills the system PiP window, and restores the document surface on
  return. Off by default.
- Added focused desktop video shortcuts for a fullscreen player: Left/Right seek ten seconds,
  Shift+Left/Right seek five minutes, Up/Down adjust volume, Space toggles playback. Embedded
  players and unfocused windows are unaffected, and no global hotkeys are registered.

### Changed

- **A release now builds its own codec decoders instead of fetching another workflow run's.** The
  six `cupricodecs` libraries are built on a tag, by jobs the release job depends on, from the
  `VPX_TAG`/`OPUS_TAG` pins in the commit being tagged. So what a release ships is reproducible
  from its own tree, where before it was whatever the last green Codecs run happened to leave
  behind — a pointer that could move between two tags with nothing recording it.

  This closes a failure that has broken three releases in the same shape: v0.5.0 shipped a 25KB
  `CupriFace.Media` with no decoders under a fully green build, v0.31.0 failed outright a day
  after v0.30.0 shipped fine, and before this release the artifacts had vanished altogether. An
  Actions artifact always has a retention deadline and 90 days is the ceiling for a public
  repository, so no retention setting could have fixed it; a release must not depend on a
  different run surviving. The Codecs workflow stays, monthly, as an early warning that an
  upstream tag or a runner toolchain has broken — it is no longer an input to anything.

  Nothing to change in your app; ordinary CI is unaffected, since the codec jobs are tag-only.

- **The Android gate's nav taps are verified rather than assumed.** `MobileModel.Page` now prints
  a `cupri-gate: page=` marker when it changes, the way the notification switch already prints its
  state, and the gate waits for that marker before trusting what is on screen. Navigation is
  declarative (`data-set-path`), so nothing announced the page and a dropped nav tap was silent:
  every later assertion measured the page the app was still on, and the failure surfaced steps
  later wearing someone else's name. It was the one gesture in that step with no delivery check,
  in a step whose own comments record the emulator eating injected gestures at random.

  The fling assertion also splits two faults it used to report as one. "No fling ever STARTED" is
  a gesture that never arrived as a fling — a dropped injection, or a page with nothing to scroll.
  "Started but never settled" is the momentum integrator. Run 734 was the first, and the message
  named the second.

- **The Android Viewer package ID is now `com.wixely.cuprifaceviewer`.** Existing installations
  use a different Android application identity and must be uninstalled before installing this build.

  The CI gate now takes that name from one `ANDROID_PKG` variable rather than repeating the
  literal. The rename was written before the gate grew its hang-versus-crash diagnostic, and that
  diagnostic looks the app up BY NAME: left as two literals, the install used the new id while
  `pidof` kept the old one, so a LIVE app answered "no such process" and every failure read as a
  crash — including the hangs the diagnostic exists to tell apart.

### Fixed

- **The release build can publish again.** Its post-pack consumer probe called
  `dotnet add package` with `--source` twice, which the parser accepts as one option with two
  values and then rejects — failing the release *after* every package had been built. v0.42.0 was
  tagged and never published because of it, and v0.43.0 hit the same wall on its first attempt.
  The probe's two feeds are now declared in a `NuGet.config`, which has no arity to get wrong.
  Nothing to change in your app; **v0.42.0 has no GitHub release, so v0.43.0 is the first release
  since v0.41.0 and carries both versions' notes.**
- **A fixed element nested inside another fixed element is no longer painted twice-offset.** Every
  top-layer node owns viewport coordinates, so an inner one inherited its ancestor's origin and
  added those offsets a second time — which put a chapter label inside a fullscreen video wholly
  off-screen. Painting and hit-testing now agree about where it is. Nothing to change in your app.
- **Fullscreen native video no longer exposes lower page layers through stale cut-outs.** Surface
  occlusions now respect top-layer stacking order, so sticky navigation and mini-player controls
  painted below a fullscreen video cannot leave transparent strips or button-shaped artifacts.
  Higher overlays and the video's own transport, menus and chapter labels still punch the precise
  holes they need. Nothing to change in your app.
- **Fullscreen playback controls no longer resize the video as they appear and hide.** Native video
  keeps its full-screen geometry while the visible control bar is composited through a temporary
  cut-out above it. Embedded players retain their measured control strip.
- **Contained Windows video stays centred in fullscreen.** The Windows adapter applies
  `object-fit: contain` to its own native surface window before handing it to LibVLC, and fixed
  fullscreen surfaces no longer inherit clipping from the page's sidebar/content ancestors —
  a stale clip there could remove the left side of the picture. The adapter also ignores desktop
  VLC preferences and resets inherited zoom, crop, aspect-ratio and alignment overrides. (#304)
- **Fullscreen media stays visible when another application takes focus.** The GLFW and SDL desktop
  hosts no longer auto-minimize a fullscreen window on focus loss, which is right for a player on a
  second screen. Explicit minimization still works.
- Fixed host-composited surfaces, including Windows native video, staying at their unzoomed size
  and drifting away from their element when whole-page zoom changed. Native placement now composes
  monitor/application scale with document zoom.
- Fixed the built-in keyboard focus ring using unscrolled document coordinates: after arrow-key
  navigation scrolled a menu down and back up, the ring stayed behind.
- Fixed Windows next-item autoplay being able to freeze while retiring a naturally-ended LibVLC
  player. That teardown no longer issues a redundant synchronous stop while the native end callback
  may still be unwinding.

## v0.42.0

### Added

- **Windows media backends can expose a single-decoder pop-out player.** The new optional
  `IVideoPopOutPlayer` capability and `CupriDocument.SetVideoPoppedOut` API let track-enabled video
  context menus move native playback into a draggable, resizable, always-on-top tool window and
  return it without reopening the source or losing position. The LibVLC implementation remembers
  the pop-out's normal bounds across sessions, clamps restored bounds to an available monitor, and
  applies dark native chrome. It is a standard resizable Windows window so Snap Layouts and edge
  snapping work; closing its native X docks the live decoder back into the application. A pop-out
  request may be made before native attachment, allowing a replacement source to inherit the same
  pop-out placement instead of briefly becoming an embedded player. Maximized state is persisted
  independently from bounds, so replacement playback remains maximized to the monitor work area.
  Full-monitor Windows Snap zones are detected from their monitor-filling rectangle because Windows
  reports those windows as normal rather than maximized.
- **The Windows LibVLC pop-out has a synchronized native transport overlay.** It provides
  play/pause, mute, time, seek, chapter markers and hover labels, fullscreen/restore, and
  audio/subtitle context menus over the same decoder. The bar overlays rather than resizes video
  and auto-hides during fullscreen playback.
- **Android video hosts can opt into native picture-in-picture.** Override
  `CupriActivity.EnablePictureInPicture`, declare `SupportsPictureInPicture = true` on the activity,
  and use an Android backend implementing the PiP seam. CupriFace's LibVLC backend keeps the same
  decoder and MediaSession alive, fills the system PiP window, and restores the document surface on
  return.
- **Android video, in a NEW optional package: `CupriFace.Media.Android`.** LibVLC-backed, it
  exposes embedded audio/subtitle tracks and chapters, performs potentially blocking remote seeks
  away from the UI thread, reports optional `IVideoBufferingState`, and keeps long track menus
  usable on phone-sized viewports.

  **It also registers an Android media session**, so playback gets lock-screen and
  notification-shade controls and responds to hardware play/pause and seek buttons — the reason an
  app targeting Android 13 or later wants `POST_NOTIFICATIONS` (below). The portable document knows
  nothing about any of it.

  **It is a separate package on purpose, and `CupriFace.Android` no longer carries a decoder at
  all.** VideoLAN's native libraries weigh tens of megabytes across the ABIs and are LGPL, which an
  app redistributing them has to honour — so an app with no `<cupri-video>` in it now pays for
  neither. **To play video on Android, reference `CupriFace.Media.Android` and override
  `CupriActivity.CreateVideoBackend`:**

  ```csharp
  protected override IAndroidVideoBackend? CreateVideoBackend(AndroidVideoServices services)
      => new VlcVideoBackend(services);
  ```

  That mirrors the desktop shell, which has always taken its decoder from `CupriFace.Media` rather
  than shipping one. A host of your own can implement `IAndroidVideoBackend` instead.

  **Your APP must also reference the native package itself**, or it builds fine and throws on the
  device:

  ```xml
  <PackageReference Include="VideoLAN.LibVLC.Android" Version="3.6.5" />
  ```

  VideoLAN ships `libvlc.so` from its `build\*.targets`, as `AndroidNativeLibrary` items
  conditioned on the ABIs or `RuntimeIdentifiers` of the project importing them — and NuGet imports
  a package's `build\*.targets` only into the project that references that package. In a LIBRARY
  both properties are empty, so the declaration in `CupriFace.Media.Android` contributes no native
  library at all; in an APP the Android SDK has set `RuntimeIdentifiers`, so the same declaration
  there contributes one. Referencing `CupriFace.Media.Android` alone therefore gets you the managed
  binding with no `.so` behind it, and nothing fails until LibVLC is constructed.
  `samples/AndroidViewer` is the worked example.

  Budget for the size: `libvlc.so` is ~43 MB per ABI (51 MB for x86_64), so narrow
  `RuntimeIdentifiers` to the ABIs you ship — the sample pins `android-x64` for the emulator gate
  and lands at 47 MB.

  One build warning is expected and is **not** a blocker: **XA0141**, because every native library
  in LibVLC 3.6.5 is 4 KB-page-aligned (`p_align=0x1000`) rather than 16 KB. Despite the warning's
  wording this does not stop it running on Android 16 — 16 KB pages are a per-DEVICE configuration,
  4 KB-aligned libraries load normally on a 4 KB-page device, and even a 16 KB device offers a
  backcompat mode. Playback has been confirmed on real Android 16 hardware. What it does affect is
  **Google Play**, which requires apps targeting API 35+ to support 16 KB pages for updates
  published from **1 February 2027** — so a shipping app needs VideoLAN to realign before then, or
  a `libvlc.so` of its own.

  Packages redistributing the native libraries must retain the bundled VideoLAN LGPL notice and
  licence assets, which now travel with the media package. Apps targeting Android 13 or later still
  need `POST_NOTIFICATIONS` for playback controls in the notification shade.

- **`AllowUnmutedVideoAutoplay` lets a native app autoplay WITH SOUND.** `<cupri-video autoplay>`
  starts muted unless you say otherwise, because browsers reject audible autoplay and the portable
  default has to be the one that works everywhere. An application that only ever runs natively can
  set `CupriApp.AllowUnmutedVideoAutoplay` (or `doc.AllowUnmutedVideoAutoplay`) to opt in, without
  weakening the default the web hosts rely on.

- **`CupriActivity.PreferLandscapeFullscreen` rotates immersive fullscreen to landscape** on
  Android, for a video-oriented app. Off by default, deliberately: CupriFace also hosts forms,
  whose fullscreen view should follow the device rather than fight it. Entering fullscreen
  remembers the previous `RequestedOrientation` and exit restores it, so the setting cannot leak
  into the rest of the app.

- **Video completion is observable.** Subscribe to `VideoEnded` to start follow-on playback after a
  source reaches its natural end. It is raised **on the UI thread**, just before the rebuild that
  follows, so a handler may swap the source directly and have it land in the same frame — no `Post`
  needed. Chapter hover tooltips also cut through native video surfaces when chapter controls are
  enabled.

- **Video playback state has an application persistence boundary.** Subscribe to
  `VideoPlaybackStateChanged` to store position, duration, transport, volume, mute, and selected
  track IDs without depending on a concrete decoder, or read one on demand with
  `GetVideoPlaybackState(src)`. Reapply a snapshot with `RestoreVideoPlaybackState`;
  track-discovering backends can retry from `VideoTracksChanged`.

- **`samples/MediaWindows` runs the Windows media adapter in a real window.** The companion to
  the `media-windows` CI gate, which cannot: the gate parents its video child to a hidden `STATIC`
  window on a runner with no GPU, so neither D3D11VA hardware decode nor the child HWND composited
  OVER a GL surface is ever exercised there. Both need a desktop, and this is how you look at them.
  `dotnet run --project samples/MediaWindows -- <file>`, or the two **MediaWindows** entries in
  `.vscode/launch.json`. No argument plays the repo's audio+video fixture; pass an MKV — or use the
  sample's **Open a media file…** button, the real Windows open-file dialog — to exercise several
  audio/subtitle tracks and chapters. The source is model-bound, so picking a second file retires
  the first decoder and opens the new one without restarting. It also prints what the document discovers through
  `GetVideoAudioTracks` / `GetVideoSubtitleTracks` / `GetVideoChapters`, so a run leaves a readable
  trace and not only a window.

- **CI now loads LibVLC for real.** A `media-windows` job drives the shipped Windows adapter on a
  runner: it constructs the backend (so the single-file native discovery is exercised, not just
  asserted by the packaging gate), parents a child window to a real HWND, plays the repo's existing
  9 KB fixture, enumerates tracks, and checks that pausing and resuming keeps its place. Both faults
  the media-player integration found are covered by it. It does NOT cover D3D11VA hardware decode or
  the child window composited over a GL surface — the runner has no GPU and takes the software path,
  so those still need real hardware, and the job says so.

- **`Win32HostWindow` is constructable by any host**, not only `CupriFace.Shell`. A host built on
  WPF, WinForms or a bespoke message loop offers the same feature to the same adapters, and so does
  a test harness; an internal constructor meant the only possible supplier was this one assembly,
  which is the opposite of what the feature registry is for.

- **Video chapters are an opt-in player capability.** Implement `IVideoChapterProvider`, add
  `chapters` to `<cupri-video>` for chapter divisions and title tooltips on the seek bar, and add
  `<cupri-video-chapters src="...">` for a selectable chapter table. The Windows LibVLC adapter
  exposes embedded chapter names, offsets, durations, and seeking. The companion table is collapsed
  behind a Chapters button by default and remains open while selecting rows.
- **Windows LibVLC playback resumes in place.** Pausing and resuming now preserves the current
  time, decoder, and buffered input instead of reopening the media from the beginning.

- **`position: sticky` now honours all four insets, per axis.** `bottom` pins an action bar to the
  bottom of the scrollport; `left` and `right` pin a frozen first column or a totals column in a
  table that scrolls sideways. Each axis is decided on its own, as CSS decides it, and the two can
  pin to different elements — a cell in a row that scrolls sideways inside a page that scrolls down
  takes its `left` from the row and its `top` from the page. With both insets on one axis the start
  edge wins. (#302)

- **`CF0053`: `position: sticky` with no inset on any axis.** It parses, costs a deferred paint pass,
  and pins to nothing. The doctor now says so instead of leaving you to find it by scrolling.

- **`doc.MouseActivation` chooses when a mouse press activates what it landed on**, and
  `CupriApp.MouseActivation` sets it for a hosted application. Focus, `:active` and caret placement
  still happen on the press either way — those are the press, not the click. (#302)

- `TransparentHud --present-count N` adds a minimal GLFW/OpenGL reproduction for #212.
  `Test-WindowsAlpha.ps1 -GlBaseline -PresentCount N` verifies the swap count, native DLL,
  GPU alpha, and composited output. Acceptance captures now reject obscured backdrops
  and indistinguishable panels. This is diagnostic tooling, not a transparency fix.

- **`CupriFace.Media.Windows` provides optional LibVLC/D3D11VA playback for Windows applications.**
  Reference the package, construct `new LibVlcVideoBackend()` (optionally with a cache directory),
  keep it alive for the host lifetime, and register it with `document.UseVideo(video)`. The backend streams HTTPS sources directly, renders into a
  host-composited child window and uses a black native-video background. The package remains MIT
  licensed, carries pinned LibVLC dependencies with their LGPL notice, licence text and
  corresponding-source links, and keeps those
  dependencies separate and replaceable even in a consuming application's single-file publish.
  Every GitHub release also carries the pinned VideoLAN corresponding-source archives beside the
  binary and NuGet assets.

- **Chrome painted over a host-composited surface must be marked `data-surface-overlay`.** A
  host-composited surface (the web host's underlaid `<video>`, a native video window) is presented
  on top of everything the engine paints, so an overlay control bar inside the element would be
  invisible there. Mark it and the host shortens the surface by the bar's **laid-out** height,
  keeping the strip for the engine. `<cupri-video controls>` does this for you; mark your own
  element's chrome if it supplies a host-composited surface. See DESIGN.md §7.5.1.

- **Optional embedded audio/subtitle track selection.** Backends may implement
  `IVideoTrackSelector`; `CupriDocument` gains enumeration and selection APIs, and the Windows
  LibVLC backend exposes the tracks it finds. User-facing selection stays **off** unless you ask
  for it: add `tracks` to `<cupri-video>` for a right-click menu, and `<cupri-video-tracks
  src="...">` for a collapsible companion form below the player. Note that on a host-composited
  video the host cuts the menu rectangle out of the native surface while it is open, leaving the
  rest of the picture visible; the companion form sits outside that box and needs no cut-out.

- **A popup marked `data-surface-occluder` cuts through a host-composited surface it overlaps.**
  The engine's context menus are marked for you. Mark your own popups if they can open over a video
  or another host-composited element; without it they are painted underneath it and are not visible.

### Changed

- **Fullscreen video controls now hide themselves after 3 seconds of playback**, and **the delay is
  configurable**: set `doc.FullscreenControlsHideSeconds`, or `CupriApp.FullscreenControlsHideSeconds`
  for a whole application. **Zero or less keeps the bar up for ever** — off means it does not leave,
  not that it leaves at once, which is what anyone disabling a timeout is asking for (a kiosk, a
  review tool). This is the ENGINE, not one host: every host that drives `Animate` gets it, so a
  desktop or web app with a fullscreen `<cupri-video>` behaves this way too, not only Android.

  Bringing it back takes whatever gesture the device has. **Moving the mouse reveals it** and
  restarts the countdown, so the bar follows the pointer's activity and leaves again once it stops —
  a move is not consumed, so hover still reaches what is under it. A **tap or click** also reveals
  it, and that one IS swallowed, so the gesture cannot press the control it just uncovered. A paused
  video keeps its controls, and leaving fullscreen always restores them.

- **`VideoTracksChanged` and `VideoChaptersChanged` are now raised on the UI thread**, like
  `VideoEnded` and `VideoPlaybackStateChanged` beside them, instead of on whichever thread the
  backend parsed on. You no longer need `Post` in a handler. Two behaviour changes come with it:
  a backend that already knows its tracks announced them INLINE while the player was being opened —
  that is, during a rebuild, so a handler calling `Refresh()` re-entered the rebuild that raised it
  — and that notice now arrives on the next host pump instead, about a frame later. Read
  `GetVideoAudioTracks` / `GetVideoSubtitleTracks` / `GetVideoChapters` directly if you need the
  data sooner; only the notice is deferred, never the data.

- **Breaking: a mouse press inside a `data-drag-scroll` box now activates on RELEASE in a hosted
  application.** `CupriApp.MouseActivation` defaults to `PointerActivation.OnRelease`, so a down + up
  over the same control is the click and a press that travels into a pan or a drag activates nothing
  — what a finger has always done here, so a carousel finally behaves the same under both. Only the
  press/release pairing changes; a plain click is unaffected. Override `MouseActivation` to
  `OnPress` for an application that would rather intercept the press itself.

  **`CupriDocument.MouseActivation` still defaults to `OnPress`**, and that difference is deliberate:
  a synthesised click — a test, an accessibility action — is already a completed click with no
  release coming, and waiting for one would mean it never fired. (#302)

- **Breaking (small): `position: sticky` with no inset no longer pins to the top.** This engine used
  to invent `top: 0` when neither inset was given; CSS treats an axis whose insets are both `auto` as
  `relative`, and now so does this. Markup ported from the web cannot have depended on the old
  behaviour — it did nothing in a browser — so this only affects CupriFace-native markup written
  against it. **Add the inset you meant** (`top: 0` for a header, `bottom: 0` for an action bar), and
  `CF0053` names every element that needs one. (#302)

### Fixed

- **Android playback no longer crashes an app that declares no launcher icon.** The media
  session's notification took `ApplicationInfo.Icon` with a null-coalescing fallback that an `int`
  can never trigger, so an app without `android:icon` posted a notification with small icon 0 and
  Android killed the process on the main thread the moment playback started. The fallback now
  applies when the icon is 0, and a notification Android rejects is logged under `cupri` instead
  of taking playback down. Nothing to do unless your app has no icon -- then update.
- **Keyboard and controller focus now scrolls what it focuses into view.** Walking a D-pad or Tab
  down a list inside an `overflow:scroll` box used to leave the selection past the fold: the focus
  moved, the scroller did not, and the user was pressing Down at a control they had no way of
  seeing. Every scrollable ancestor is now brought along — a row inside a scrolling panel inside a
  scrolling page ends up visible in all three.

  **It scrolls with a margin rather than to the edge**, because a control parked flush against the
  edge it arrived from says nothing about what comes next, and what comes next is exactly what the
  user is about to press Down for. `doc.FocusScrollMargin` (or `CupriApp.FocusScrollMargin`) sets
  it; the default is 48 document units, about one row. Zero still scrolls — just no further than it
  must — because a selection nobody can see is not a selection, and a margin wider than the
  scrollport is reduced rather than obeyed, so the control is never pushed off-screen to satisfy an
  impossible request. Near the start or end of a list the content itself limits the margin: there is
  no row above the first one to reveal.

  Only keyboard and controller focus moves the view. A **mouse click never scrolls**, because a
  pointer cannot click what it cannot see — the one case that needed no fixing. Tab, directional
  and controller navigation, arrow-stepping a radio group, and a screen reader's `SetFocus` all go
  through it.

- **A fling works on Android.** The host read only the newest pointer sample from each batched
  `MotionEvent`, throwing away nearly all of the velocity evidence on a busy UI thread — so a
  release often looked stationary and the scroller refused to fling at all. Every historical sample
  is now copied before the event is recycled and replayed in timestamp order, which is what the
  velocity estimate needs to see. Nothing to change in your app.

- **Tapping a submenu parent in a `<cupri-context-menu>` now opens the fly-out.** A fly-out is
  revealed by `:hover`, and touch has no hover phase, so a finger could reach a submenu's parent row
  and nothing would happen — the menu stayed open around an item that appeared inert. A press on a
  parent row now establishes the same hover chain a mouse would, and a second tap chooses from the
  revealed child without dismissing the menu. `<cupri-video tracks>`'s Audio and Subtitles rows are
  the case this was found on.

- **A post now wakes a PARKED render thread, not just a polling one.** `HasActiveAnimations` reports
  pending work to a host that asks, but a `RENDERMODE_WHEN_DIRTY` GLSurfaceView has stopped asking —
  so work queued with `CupriDocument.Post` from a background thread waited for a frame that was
  itself waiting for a reason to happen, and on an idle Android screen never arrived at all.
  `Post` now also raises the new `FrameRequested` event, and the Android host maps it to
  `RequestRender`. **A host of your own that draws on demand should subscribe to `FrameRequested`
  and signal its render thread from it** — raised on the POSTING thread, so the handler must only
  signal; document work still belongs in the posted action.

- **A CLOSED popup no longer traps keyboard or controller focus.** A hidden overlay panel still won
  the topmost-`data-focus-scope` election, and focus was then confined to a scope with nothing
  focusable in it — so with a `<cupri-context-menu>` in the markup, arrow and Tab navigation moved
  nowhere until it had been opened and dismissed once. The scope walk now skips what is hidden, as
  the focusable walk beside it already did. Nothing to change in your markup.

- **Native video stays visible around context menus.** Host-composited surfaces now receive precise
  popup cut-outs instead of disappearing wholesale, and fly-out submenus flip or clamp at viewport
  edges rather than opening off-screen. Windows media adapters should apply `Occlusions` when
  constructing their native surface region.
- **Fullscreen stays on the monitor the window is on, and restores where it came from.** Asking the
  windowing layer for fullscreen without naming a monitor gets you the PRIMARY display, so a window
  on a second screen jumped across every time. It now picks the monitor containing the window's
  centre and puts the exact previous bounds back on exit (a maximized window still returns
  maximized). GLFW's own monitor API, so Linux and macOS multi-monitor get it too; the SDL software
  window was already correct. (#304)

- **The desktop host now tells the document what fullscreen actually did.** Only the web host ever
  called `NotifyHostFullscreen`, so leaving fullscreen by a route the engine cannot see — Escape,
  the window manager, the title bar — left a `<cupri-video>` element-fullscreened around a window
  that was not, or the reverse. Both desktop paths report the state they ENDED in rather than the
  one they were asked for, which also covers a host that refuses. Hosts outside this repo should do
  the same. (#304)

- **…and a MAXIMIZED window now reports that state correctly.** Reporting observed state made
  `SkiaWindow.IsFullscreen` load-bearing in three places — the `SetFullscreen` guard, Escape-exits,
  and what the document is told — and deriving it from Silk's `WindowState` was wrong for one window
  in particular. That getter ranks the states and checks Maximized before Fullscreen, while GLFW
  keeps the maximized attribute set on a maximized window that is fullscreen, so such a window
  reported "not fullscreen" the whole time it was fullscreen: exit returned early and left it
  fullscreen, Escape did nothing, and the document was told fullscreen had failed and dropped the
  video back into the layout around a still-fullscreen window. It now asks GLFW for the window's
  monitor, which is GLFW's own definition and ranks nothing, and falls back to Silk only where GLFW
  is not the windowing layer. Nothing for a caller to change. (#304)

- **`overflow: scroll` now scrolls CROSS-axis overflow.** In a flex row the vertical axis is the
  cross axis, and a child taller than the line added nothing to the scroll extent — so the box
  reported itself unscrollable, took no wheel, and painted its content straight out of itself with
  neither a scrollbar nor a clip to show for it. The children's own boxes are measured now, the way
  the horizontal extent already was. Nothing to change in your markup. (#300)

- **A video's track context menu no longer hides behind the native video window.** `<cupri-video
  tracks>` builds its own menu markup and was missing the `data-surface-occluder` marker that makes
  a host-composited surface stand down, so on the Windows backend the menu was painted underneath
  the picture. Every context menu the toolbox builds now carries it, and a test asserts that for all
  of them rather than for the one that was reported. (#305)

- **The companion video track selector now uses contained audio/subtitle tables.** Long track labels
  no longer paint into neighbouring choices, its default trigger reads `Audio / Video`, and selecting
  a track leaves the panel open for further changes. Long unbroken names wrap within the Track column,
  and video track fly-out menus use a wider, high-contrast surface with bounded wrapping.
- **A `position: sticky` element is now clicked where it is painted.** Paint, hit-testing and
  `ScreenBox`/`ActivationPoint` each worked out a stuck node's position separately, so a pinned
  header was painted in one place, clicked in another, and reported to assistive technology in a
  third — it looked like sticky content simply could not be clicked. The rule now lives in one place
  (`HitTesting.StickyShift`) that all three read, and hit-testing defers sticky nodes exactly as the
  painter does, so a stuck element also wins over the content it visibly covers. (#302)

- **`position: sticky` no longer disappears once you scroll past one scrollport of content.** The
  clamp that keeps a stuck node inside its containing block measured that block with the scroll
  container's *visible* height instead of its scrolled content height, which dragged the node off
  the top and stopped it painting at all. Nothing to change in your markup. (#302)

- **The Windows media backend finds external LibVLC beside a single-file application.** It now
  resolves the RID-specific native directory beside `Environment.ProcessPath`, falling back to
  `AppContext.BaseDirectory`, rather than assuming the extracted managed assembly directory.
  This keeps the LGPL libraries replaceable and loadable even with all-content self-extraction.

- **Maximizing a window on a secondary monitor no longer moves it to the primary one.** GLFW and
  SDL can inherit primary-monitor bounds when Windows asks their HWND for `WM_GETMINMAXINFO`, so
  the title bar's maximize button jumped the window across displays. The shell now answers that
  message with the work area of the monitor the window is actually on. Nothing to call: it applies
  to every desktop window, on both the GL and software paths, and is inert off Windows.

## v0.41.0

### Added

- **`visibility: hidden`.** The box is laid out and keeps its space, and paints nothing. It cannot
  be clicked, cannot be tabbed to, and is absent from the accessibility tree. Keeping the space is
  the whole difference from `display: none` — and until now the property was parsed by nothing,
  reported by `CF0050` as ignored, and the element was fully painted and fully operable.

  **It is inherited, and a child can take it back**: `visibility: visible` on a descendant of a
  hidden element is visible again. That single fact shapes the implementation — nothing may skip a
  subtree on the strength of this property, which is exactly what `display: none` is allowed to do,
  so the two could not share a path. The cascade gives the semantics for free (inheritance runs
  before the author's rules, so a child's own declaration simply wins), and every subsystem then
  asks each node for itself: paint, hit-testing, focus, the accessibility tree and `CF0074`.

  The focus walk had already written down why it would not implement half of this: paint and focus
  have to agree, or a control that is plainly on screen becomes unreachable by keyboard. They agree
  now. `collapse` is treated as `hidden`, which is what it means outside a table.

  One test changed sides: `visibility: hidden` used to be asserted as *still a Tab stop, because it
  is still painted*, which was right while the property did nothing. It now asserts the opposite,
  and a new test covers the visible-child-of-a-hidden-parent case that makes the subtree shortcut
  illegal.

  Note that `CupriFace.Svg` has honoured `visibility: hidden` on shapes inside an inline `<svg>` all
  along; it was only HTML elements that ignored it. The two now agree.

### Fixed

- **`CF0074` no longer reports a pair that cannot be seen, or cannot be seen there (#296).** The
  check shipped in v0.40.0 validated against 16 flush adjacent pairs across four sample apps and
  rejected every one. Run over a 172-document corpus it fired twice, and both were correct
  documents: four subtitle cues stacked flush in one bar, every one `opacity: 0` at rest and faded
  in one at a time by a timeline, so no viewer ever sees two of them; and a 3D card's depth face
  placed at exactly the card's width — which is what makes it flush — and then turned edge-on with
  `rotateY(90deg)`, where flush is the construction rather than an accident, since a depth face
  that did *not* meet the front face would be a visible crack in the solid.

  Both reduce to one thing, and it is stated generally rather than per-symptom: **a box painted
  somewhere other than where it was laid out is not visually adjacent to anything.** A box is now
  skipped when it, or any ancestor, has `opacity: 0`, or when the box itself carries a `transform`.
  A transform on a shared *ancestor* still reports — it moves both peers together and leaves the
  seam exactly as it was, so excluding it would let one `transform` on a page disable the check.

  Excluding every transform rather than only the out-of-plane rotation that was reported costs
  something worth naming: a genuinely colliding pair where one box is nudged by
  `translateY(-2px)` will no longer be reported. The general statement is the honest one, and
  under-reporting is this check's stated posture.

  Note for anyone reaching for the other half of the usual pair: **`visibility: hidden` is not
  supported by this engine at all** — `CF0050` reports it as an ignored property — so there is
  nothing for this check to skip there.

## v0.40.0

### Added

- **`CF0074`: two rounded, filled boxes sitting flush, with nothing between them.** A margin
  nobody set — the curves collide, the background shows through the wedge between them, and the
  pair reads as one broken shape instead of two objects.

  **Flush is not evidence on its own**, which is the only reason this can be checked at all.
  Measured, the defect and its commonest innocent twin are identical: a card header above a card
  body is also two filled boxes meeting at exactly 0px, and is correct. What separates them is the
  corners on the seam — square on both sides says "these two are one surface", curved on both says
  two things have collided. So only the corners where the boxes actually touch are examined.

  Overlap is left alone (a stack of round avatars pulled together with a negative margin is a
  design), and so is any gap at all: zero is the number that means "unset", and one pixel is a
  number somebody chose. Reported as **Info** — the first check in the tool to use that level —
  because the layout works and only reads badly, so the most subjective finding here is also the
  easiest to ignore and cannot fail a gate that counts warnings.

  Across the Showcase, MobileApp, ControlsApp and SettingsApp at two viewport sizes there are 16
  flush adjacent pairs and the corner rule rejects every one of them: the rule is doing work on
  real documents rather than finding nothing to look at.

- **`CF0073`: repeated controls that disagree on their size.** Three rows each ending in
  a button reading "Connect", "Configure", "Connect" — the middle one is 12px wider because its
  label is longer, so its left edge juts out of a column that is otherwise flush. Every box is
  exactly the size it asked to be: nothing overflows, nothing clips, every binding resolves, and
  every other check says the document is fine. The set is wrong, not any element in it, and a
  state-dependent label ("Connect" / "Disconnecting…") produces it on any render but the first.

  **The hard half is silence.** In the page this came from, the status labels beside those buttons
  are 88px, 250px and 88px wide — ragged by 162px and entirely correct — so "sizes disagree" cannot
  be the rule. Two things narrow it. A peer must be a CONTROL (the same role
  `AccessibilityTree.RoleOf` gives a screen reader, or a registered `cupri-*` tag), and the peers
  must sit in SIBLING ROWS, which is what makes a column anyone expects to line up: a stack of
  chips, bubbles or nav links shares one parent, is shrink-wrapped by nature, and stays quiet.

  **Both axes, because the CROSS one is what carries a line.** Along the axis peers are stacked on,
  size is just content being different lengths — a toolbar's buttons are as wide as their labels and
  nobody expects otherwise. Across it, a line the eye follows breaks. So a COLUMN of peers is
  checked on its widths and a ROW on its heights: the second catches the deck of cards where one
  description wrapped to an extra line and dropped that card below its neighbours. The structural
  rule flips with the axis too — a column must be built from sibling rows (one shared parent is a
  stack of chips, not a table), while for a row one shared parent is the ordinary shape.

  It under-reports deliberately. Three peers are needed, because the finding is "this one disagrees
  with those two" and a pair has no majority; a difference under 4px is ignored (CI settled that
  number — labels one letter apart measured 2px apart on Linux fonts and under a pixel on Windows
  and macOS, so anything tighter is both invisible and machine-dependent); three different sizes
  say nothing, for want of an honest number to pin to; and an explicit size on the axis in question is taken at its word, which
  is what spares a hand-rolled bar chart whose bars are explicitly sized by definition. A div styled
  as a button but carrying no role is invisible to it — trust a finding, not its absence.

  Silent across the Showcase, MobileApp, ControlsApp and SettingsApp at two viewport sizes — where
  four peer groups do reach the size comparison and agree, so that silence is the check running
  rather than finding nothing to look at.
## v0.39.0

### Added

- **`CF0090`: text too close in colour to what is behind it to read.** The quietest defect there
  is — the element lays out, the colours are valid CSS, nothing throws, and the only symptom is
  that nobody can read the words. A white label on a lime accent measures 1.3:1 where text that
  size needs 4.5:1.

  Measured as WCAG AA: 4.5:1 for ordinary text, 3:1 once it is large (24px, or 18.66px bold), both
  taken from the computed size and weight. A semi-transparent text colour is composited onto its
  background first, so it is judged as what the eye sees. Each finding names both colours, the
  ratio, and a replacement that would work.

  **It is built to stay quiet rather than to catch everything.** The background is found by walking
  ancestors for the nearest opaque colour, and any gradient, background image or faded ancestor on
  the way makes the answer a guess — so it declines to judge instead of reporting. Text inside a
  `cupri-*` control is skipped too, on the same grounds the component library's CSS is already
  swept out of `CF0050`: a caller cannot restyle what a control expands into. The cost of that
  second rule is worth naming: retuning `--cupri-accent` to something unreadable will not be caught
  here. Findings are also collapsed one per colour PAIR rather than per run of text, since the pair
  is what gets fixed, in one rule — on the shipped Showcase that is the difference between 55
  findings and 11.

  `Contrast` is public alongside it: `Ratio`, `RelativeLuminance`, `Over`, `RequiredFor` and
  `MeetsAa`, for picking a readable foreground or asserting a palette in your own tests.

- **`CupriDocument.TextInputReactivated`** — the user activated the field that ALREADY has focus.
  A host that shows a soft keyboard off the focus edge needs this as well: see the Android fix
  below for why one event cannot be both.

- **`CF0052`: an `@import` is stepped over, not fetched.** There is no CSS loader here, so a sheet
  imported for a web font never arrives and the text renders in whatever fallback the stack names.
  Register the font with `LoadFonts`/`LoadFont` and name it in `font-family`, or inline the rules.

### Fixed

- **`z-index` orders siblings (#290).** It was read for exactly one thing — ordering the top layer,
  so a dialog sits above a dropdown — and ignored everywhere else. Two overlapping positioned
  siblings always stacked in document order whatever either declared, and `z-index: -1` did not put
  an element behind. 71 of 165 corpus compositions declare it, 258 declarations in all: it is how a
  scrim goes over a photo and a caption above a gradient, and document order is frequently the
  opposite of what the author wanted, which is why they reached for the property.

  Siblings now paint lowest layer first, document order within a layer, negative behind. It applies
  where CSS says — positioned elements, plus flex and grid items — so a `z-index` on a static block
  in normal flow is still ignored and no page that renders correctly today is reordered.
  Hit-testing walks the same order, so a scrim lifted above a photo also receives the click.

  **There are still no stacking contexts.** The sort is per parent: a child cannot lift itself past
  its parent's siblings, and a negative layer sits behind its siblings but in front of its parent's
  own background (CSS would put it behind that background, and so hide it under an opaque parent).
  An element that must rise above the whole page wants `position: fixed` and the top layer, as
  before. Verified pixel-identical across the ten deterministic Showcase pages, the component
  library's own 20-odd `z-index` declarations included.

- **`filter` animates from a `@keyframes` stop (#291).** It painted from a rule and was never read
  off a keyframe, so the animated form was inert from the first frame to the last — a blur that
  ramps up as one slide leaves and back down as the next arrives did nothing at all, with the
  timing, the easing and the stops all working. 171 tweens across 18 of 165 corpus compositions
  animate a filter.

  Chains of the same shape interpolate op by op (`blur(0px)` → `blur(12px)`), a stop that omits the
  property holds the element's own filter, and chains of different shapes flip at the midpoint —
  the policy `transition: filter` already used, now shared with the keyframe path rather than
  written twice.

- **An `@import` no longer swallows the rule after it (#289).** The parser read everything up to
  the first `{` as a selector, so a blockless at-rule — `@import`, `@charset`, `@layer x;`,
  `@namespace` — rode into the next rule's header, which then began with `@` and was skipped
  wholesale. Exactly one rule was lost, whichever the author wrote first, so it read as one rule
  mysteriously not applying rather than as a parse failure.

  A font `@import` at the top of a `<style>` is the ordinary way to pull a web font in CSS: this
  cost 18 of 165 corpus compositions their first rule, and one of them its composition root — the
  background, the size and the clipping in a single stroke. Statement at-rules are now consumed to
  their semicolon (the one inside `url("…?family=X:wght@800;900")` does not count), and `CF0052`
  says that the import itself is still not fetched.

- **Android: the soft keyboard never came back once dismissed (#288).** Tapping a field opened the
  keyboard; dismissing it with Back or the keyboard's own hide button and tapping the SAME field
  again did nothing at all, and the only way back was to focus something else and return. On a
  phone, a field you have tapped and cannot type into reads as the app having hung — which is how
  it was reported, from a physical device.

  Two halves, both now closed. The dismissal is invisible to the app (the platform handles Back
  entirely), so the host's `_keyboardShown` was a belief nothing refreshed — the IME inset's
  VISIBILITY now corrects it, the window insets having carried that answer all along. And a tap on
  an already-focused field changes nothing about the document, so the focus edge that shows the
  keyboard could never fire again — the engine now says it outright
  (`CupriDocument.TextInputReactivated`), and the Android host shows the keyboard off that without
  restarting the input connection or re-entering the autofill session.

  Nothing to do in an app. If you host the engine yourself: subscribe to `TextInputReactivated`
  wherever your platform's keyboard can be dismissed without telling you.

## v0.38.0

### Fixed

- **A fade to `transparent` keeps its hue (#283).** CSS interpolates gradient stops in
  PREMULTIPLIED alpha, which is what makes the keyword usable: it means "this colour at zero
  alpha". Interpolated in straight RGBA it is `rgba(0,0,0,0)`, so a warm glow fading out was
  dragged towards BLACK and came out darker and desaturated. 124 gradients across 45 of 165 corpus
  compositions fade to transparent — it is how every glow, vignette, scrim and soft edge is built,
  and it read as "a bit flat" rather than as a defect, which is why it lasted so long.

  A fully transparent stop now takes the hue of the stop beside it, which at zero alpha is exactly
  what premultiplied interpolation produces rather than an approximation of it. A transparent stop
  BETWEEN two different colours becomes a coincident pair, one per side, so
  `red, transparent, blue` is two clean fades instead of one through purple.
  `linear-gradient(#f0d3a6, transparent)` and `linear-gradient(#f0d3a6, rgba(240,211,166,0))` now
  paint identical pixels, which is what CSS says they are.

  **One narrower case is still straight-interpolated**: a stop with PARTIAL alpha whose hue differs
  from its neighbour's. SkiaSharp 3.116 exposes no premultiplied-interpolation flag — there is no
  gradient-flags overload at all — so that waits on the SkiaSharp 4 upgrade.

- **An element can carry a LIST of animations (#284).** There was room for exactly one. The
  shorthand was tokenised on spaces alone, so a comma-separated list collapsed into a single hybrid
  built from parts of each entry: `slide 2s linear both, fade 1s linear 1s both` ran SLIDE with
  FADE's delay, and the even-looking case ran the first animation at its very first frame — which
  looks exactly like nothing happening. The longhand list failed differently and just as quietly:
  `animation-name: slide,fade` was stored whole and matched no `@keyframes`. Neither said a word.

  `animation` now parses one entry per comma, and `animation-name`, `-duration`, `-delay`,
  `-timing-function`, `-iteration-count` and `-fill-mode` are each a comma-separated list paired by
  index with the shorter repeating, as CSS pairs them. Every entry runs, composing onto the
  element, with the last to touch a property winning. This is what makes a **stagger** (per-element
  delay), **overlapping tweens** and **per-tween easing** expressible at all.

- **`transform` and `opacity` on the same element no longer clip it to where it would have been.**
  The opacity and filter layers are opened outside the transform, and were sized to the laid-out
  box, so the transformed content fell outside its own layer: `transform: translateX(60px);
  opacity: .5` painted NOTHING, and a 20px shift painted only the sliver still overlapping its old
  position. `scale()` and `rotate()` were cropped to the untransformed box the same way. The layers
  are now sized to the box the transform actually puts the element in, unioned with the original.

  This is the commonest pairing there is — every fade-and-slide entrance — and it was found while
  fixing #284, because one animation rarely moves AND fades at once while two routinely do.

## v0.37.0

### Fixed

- **A `radial-gradient()`'s prelude is read (#278).** `at <position>`, `circle`/`ellipse` and every
  size keyword did nothing: the parser stepped over the prelude and the rasteriser filled in a
  centred circle reaching the farthest corner. So all 63 positioned gradients in one surveyed
  corpus were drawn in the middle of their box, and a composition lit from two corners came out as
  one dull blob in the centre. The centre and the size are now one calculation, because an extent
  keyword measures FROM the centre: `at <position>` in percentages, lengths and keywords;
  `closest-side`, `closest-corner`, `farthest-side`, `farthest-corner`; and explicit radii
  (`circle 60px`, `ellipse 80px 40px`). A corner extent keeps the matching side extent's aspect
  ratio and scales it to meet that corner, as CSS specifies.

  **This changes gradients that were already written.** CSS's default ending shape is an ELLIPSE,
  not a circle — Chrome confirms it by normalising the keyword away in a computed value while
  keeping `circle` — so a bare `radial-gradient(…)` in a non-square box is now an ellipse where it
  used to be a circle of half the box diagonal. In a 400x200 box that is 283 by 141 rather than
  224 by 224. Write `circle` to keep the old shape. The engine's own component library and every
  test were unaffected, but a document of your own with a bare radial gradient in a wide box will
  look different, and correct.

- **Every image layer of a background is painted (#279).** A `background` or `background-image`
  with several comma-separated images painted exactly one of them, so a background built from two
  or three glows over a base colour — the normal way a designed background is made, and 38 of 165
  corpus compositions — kept one of its lights and lost the rest. The computed style now holds a
  list of layers, painted back to front with the **first on top**, as in CSS. `background-size`,
  `background-position` and `background-repeat` are per-layer lists paired with them by index, the
  shorter one repeating, so `background-size: 50%, cover` beside `background-position: left` gives
  two sized layers sharing one position. The shorthand still carries a size per layer after each
  layer's `/`.

  This and #278 only pay off together: the case both were reported from is four corner glows in one
  declaration, where three were dropped here and the fourth was drawn in the centre.

- **The HTML `hidden` attribute is honoured (#280).** `<div hidden>…</div>` rendered its contents,
  so a hidden data island was painted across the frame — one corpus composition keeps its message
  list in `<div hidden data-hf-primitive-data>{…}</div>` and the raw JSON was drawn in a line
  across the top. It is now `display: none` at UA-stylesheet origin, as in every browser, so an
  author rule or inline style that sets `display` still shows the element.

  The engine already believed the attribute everywhere else: keyboard focus skipped a hidden
  element and CupriDoctor counted one as hidden on purpose. The painted pixels were therefore
  unreachable by Tab AND exempt from the check on elements that produce no output, which is why
  nothing ever reported them.

## v0.36.0

### Fixed

- **A gradient stop's position can be a length (#273).** `radial-gradient(circle, #000 1.5px,
  transparent 2px)` is a 1.5px dot; `linear-gradient(#0003 1px, transparent 1px)` is a 1px line.
  Only a `%` position was ever read: a px position was dropped and the stop left unpositioned, so
  both of those became a fade across the whole gradient box — invisible while the box was the
  element, and a field of blobs once 0.35.0 tiled it at `background-size`. The px is now kept and
  divided by the gradient line's length (a radial gradient's radius) over the box the gradient
  fills, which under `background-size` is the tile. The stop fix-up is CSS's: the first and last
  default to 0 and 1, a run of unpositioned stops spreads evenly between its positioned
  neighbours, and a stop that would sit before the one above it is pulled up to it. The issue's
  dot grid goes from 38.6% of the box dark to about half a percent.

- **A `min-height`/`max-height` clamp on a flex container now lays its items out again (#274).**
  The items were measured against the container's DECLARED height and the clamp applied to the box
  afterwards, so when the clamp bit, the box and its contents disagreed and only the contents were
  wrong. A `max-height` that shrank a `height: 620px` column left a `flex: 1` child 520 tall inside
  a 458 box — 162px of content hanging out of the bottom of a parent that measured as fitting,
  which is exactly the case `max-height` exists for (bounding a fixed-size panel by the window).
  A `min-height` that grew a declared height left the other half of the problem: 258px of empty box
  with nothing in it.

  The re-layout this needs was already there, added in 0.30 for a `min-height` that grew an
  AUTO-height box, but its guard excluded every box with a declared `height` and every clamp that
  shrank one. It now compares the height the items were actually measured against with the height
  the box ended up with, which covers all four combinations and keeps the property that made the
  original cheap: when the clamp changes nothing, the two agree and no second pass runs.

  Two consequences worth knowing. A **user-dragged resize** (CSS `resize`) that makes a flex box
  shorter now reflows its items too; before, only a drag that made an auto-height box taller did.
  And a clamped **`overflow: scroll`** container now reports the extent its items ended at rather
  than the pre-clamp one, so a box whose content was compressed to fit no longer claims to be
  scrollable. The unclamped height is still what `transition: height` animates to.

### Known gap, measured alongside

- **A `flex: 1` item contributes nothing to the height of an auto-height column.** With no `height`
  on the container, `display: flex; flex-direction: column` with a `flex: 1` child measures the
  child at 0 and the container at the height of its other items. Chrome sizes the same document to
  its content. This is independent of the clamp above and is why `max-height` ALONE on such a
  container appears to do nothing: the content height never reaches the ceiling. Fixing it is the
  intrinsic main-size algorithm (each item's max-content flex fraction), not a one-line change, so
  it is recorded in `FlexClampReflowTests` at today's numbers rather than quietly altered.

## v0.35.0

A second set of conformance gaps from the same corpus survey (#265–#270), filed against 0.34.0.

### Fixed

- **A `background` shorthand with a keyword after the image now keeps the image (#265).**
  `background: linear-gradient(…) no-repeat` painted NOTHING — not the gradient tiled, not the
  gradient once — and no diagnostic named it. The shorthand was one call to the gradient parser on
  the whole value and, failing that, one to the colour parser; a value that matched neither was
  dropped entire. It is now read token by token, as CSS defines it: a colour, an image, repeat
  keywords, a position, and a size after a `/`, in any order, across comma-separated layers (the
  first layer with an image is the one painted). A token the engine does not implement (`fixed`, a
  box keyword) is stepped over rather than costing the layer. Nothing to do.

- **A `;` inside `url()` or a string no longer ends the declaration.** A `data:image/png;base64,…`
  background was cut at its media type and never loaded. Declarations are split on the semicolons
  between them only.

- **CupriDoctor no longer tells a document that has CupriFace.Svg to add CupriFace.Svg when the
  `<svg>` is simply empty (#270).** An `<svg>` with nothing drawable inside it — no shape, line,
  text, image or `<use>` at any depth — stays empty with or without the package, so CF0030 now
  says so: *"has no drawable content in the markup"*, with the advice that if a script was going to
  fill it, there is no script here. The package advice is kept for an `<svg>` that HAS content and
  was not claimed, which is the case it was written for. The empty case is a warning rather than
  an error, since a placeholder is sometimes what was meant.

### Added

- **`background-size`, `background-position` and `background-repeat` (#267).** All three were
  reported unsupported and ignored, so an image or gradient filled its whole box whatever it was
  told. The image layer is now sized (lengths, percentages, `cover`, `contain`, a lone value with
  `auto` height), placed (keywords, lengths, percentages of the spare room, so `center` and `right`
  mean what they say) and tiled (`repeat`, `no-repeat`, `repeat-x`, `repeat-y`, or one word per
  axis). The tile is recorded once and laid across the box as a picture shader, so a 4px dot grid
  over a full frame is one fill rather than a hundred thousand. A gradient has no intrinsic size, so
  `cover`, `contain` and `auto` on one are the box, as in CSS.

- **`background-image: url(…)`.** A raster image as a background, resolved through the same store
  as `<cupri-image>` (embedded, file, `data:`, https), tiled at its own size by default and sized
  by the properties above. The issue's "cover on a photo background" now works. A remote image
  paints nothing until it arrives, exactly as `<cupri-image>` does.

- **`text-transform: uppercase | lowercase | capitalize` (#266).** The case the text is drawn in,
  whatever case it was typed in — `Live` becomes `LIVE`, with the letter-spacing that was tuned
  for capitals now applied to capitals. Inherited like every text property, and applied to each
  text node as the render tree is built, once the cascade has reached it, so the DOM keeps the
  author's text and anything reading the document back gets what was typed. The accessibility
  tree and the laid-out lines carry what is shown. `full-width` and `full-size-kana` are reported
  as before.

- **`clip-path` basic shapes: `inset()` with `round`, `circle()`, `ellipse()`, `polygon()` (#268).**
  The element's paint — its shadow, its box and its children — is clipped to the shape in its own
  border box, inside its transform so the shape turns with it. Percentages resolve against the box
  (a circle's radius against the diagonal over √2, as CSS says); `closest-side` and `farthest-side`
  work; `at <position>` takes the same grammar as `background-position`. **The shape's numbers
  animate between `@keyframes` stops** of the same kind — a wipe is an `inset()` moving from one
  edge, an iris a `circle()` growing from a point, a polygon reveal moves every point — and a pair
  of different kinds flips at the midpoint, as CSS does. `url(#mask)`, `path()` and a bare geometry
  box are reported by CupriDoctor and leave the element unclipped, as before. Hit-testing does not
  yet consult the clip: a clipped-away corner is still clickable.

- **The 3D transform family (#269): `rotateX()`, `rotateY()`, `rotateZ()`, axis-aligned
  `rotate3d()`, `translate3d()`, `translateZ()`, `scale3d()`, `perspective()`, and the
  `perspective`, `perspective-origin`, `transform-style` and `backface-visibility` properties.**
  The functions parsed and painted nothing (#201); the properties were reported unsupported. The
  transform is now a 4×4 matrix projected to the plane at paint time, with the perspective terms
  carried in Skia's own 3×3, so a tilted card costs one `Concat` like a rotated one. A parent's
  `perspective` is lent to its children about its `perspective-origin`; `backface-visibility:
  hidden` culls a face whose front is turned away, before any of its layers are pushed, so it paints
  nothing at all; and **`transform-style: preserve-3d` is implemented**, not merely accepted — a
  preserve-3d element hands its matrix to its children, each of which composes its own transform
  into it, which is what makes the classic flip card (a rotating container, two faces with hidden
  backs, the back pre-turned) show exactly one face at every angle. Without it the container
  flattens and a half-turn shows the front mirrored, as in a browser. The 3D terms animate in
  `@keyframes` and in `transition: transform`. Hit-testing follows the projection, and a hidden back
  face cannot be hit.

  Two limits, both named by the issue as "can come second": children of a preserve-3d parent paint
  in document order, not sorted by depth, so a cuboid's faces can overdraw out of order where two
  front-facing faces overlap; and `rotate3d()` about an axis that is not x, y or z alone is
  reported rather than drawn. `matrix()`, `matrix3d()` and the shears are reported as before.
  CupriDoctor no longer lists the 3D functions as value gaps, since they are drawn.

## v0.34.0

Six conformance gaps, each found by rendering a designed composition beside a browser and measuring
the difference (#258–#263). All of them were silent: the markup laid out, nothing threw, and the
element was simply somewhere else, something else, or not there.

### Fixed

- **A percentage `translate()` now moves the element by a fraction of its own box (#258).**
  `transform: translate(-50%, -50%)` is the commonest centring idiom there is, and it was parsed as
  0px and dropped — the element painted exactly where it would with no transform at all, in a
  static declaration and inside `@keyframes` alike, and no diagnostic named it. The percentage part
  is now kept apart from the px part, interpolated in its own unit the way a percentage width is,
  and resolved against the border box at paint time. Hit-testing resolves it the same way, so a
  centred card is clickable where it is drawn. Nothing to do; a document that had written the px
  form by hand renders as before.

- **An absolutely positioned element now resolves against its nearest POSITIONED ancestor, or the
  root (#259).** It used to resolve against its direct parent whether or not that parent was
  positioned, so `top: 50%` inside an unsized static wrapper was 50% of nothing and every centred
  card in such a block sat at the top of the frame. Static wrappers in between are now walked
  through, as a browser does; the root stands in for the initial containing block when nothing is
  positioned. This is also what makes `position: relative` on a wrapper mean something.

  **Check anything that leaned on the old behaviour.** An absolute child of a static, unpositioned
  parent was placed against that parent; it is now placed against the nearest positioned ancestor,
  which may be further out. Where the parent had an explicit size and no positioned ancestor of its
  own the answer is usually the same, which is why the shipped components and samples needed no
  change — but a layout that relied on a static parent being the containing block should give that
  parent `position: relative`, which is the one-line fix and the browser's rule.

  **The offsets are now measured from the containing block's PADDING box**, as CSS says, where
  they used to be measured from its content box. A badge at `top:0; right:0` in a padded card sits
  in the corner inside the border rather than a padding's width in from it, a glow at `bottom:-6px`
  straddles the card's edge instead of sitting inside it, and a `width:50%` is half the padding
  box. An absolute child of a PADDED positioned parent moves outward by that padding; the shipped
  text field's floating label was the one component that leaned on the old box and now names the
  field's own padding as its offset, which is what the rule had always meant.

- **Margins now apply to an absolutely positioned element (#260).** They were resolved and then never
  read on that path, so `margin-left: 80px` moved a static block and moved an absolute one nowhere,
  and the other classic centring idiom — `top: 50%; left: 50%` with a negative half-size margin —
  did nothing. The offsets place the margin edge and the margin moves the border box inside it,
  exactly as in flow; `margin: auto` between two pinned edges on a sized box splits the free space,
  so `inset: 0; margin: auto` centres. An absolute element that carried a margin it was not
  expecting to see will move by it.

- **A bold request on a face that cannot answer it bold is now synthesised (#263).** Google Fonts
  answers a modern browser's request for `Inter:wght@400;700` with ONE variable file, declared once
  per weight. Registered that way the engine resolved 700 to the same bytes as 400 and drew the two
  pixel-identical, so every bold display name, title and kicker set in a face from that service was
  lost. The SkiaSharp this engine builds against (3.116) cannot set a variation axis — that is
  `SKFontArguments`, which arrived in SkiaSharp 4 — so until the dependency moves, a face lighter
  than asked is thickened the way a browser's `font-synthesis: weight` thickens a family with no
  bold file. The threshold is the browsers' (a request of 600 or more on a face below 600) and the
  test is on the face's OWN weight, so a static Bold file declared at 700 is left exactly as it was.
  **How heavy the synthesised weight comes out is Skia's own, and it differs per platform** — the
  same face and size put on about 45% more ink on Windows than at 400, and noticeably less than
  that on macOS. It is bolder everywhere; it is not the same bold everywhere, and a design that
  needs one should ship a real bold file.
  A platform family with no bold face gains the same synthesis, which is what a browser does with it.
  `FontService.NeedsSyntheticBold(typeface, weight)` is the rule, public so a test can ask.

- **The stylesheet and the animation engine now reach the elements inside an inline `<svg>`
  (#262).** Only the `<svg>` root took CSS; a rule written against a `<rect>` did nothing, a
  `@keyframes` on it parsed, ran and moved nothing, and a presentation attribute beat a stylesheet
  rule that said otherwise. The elements inside a drawing were always nodes in the render tree —
  the cascade and the keyframes already ran over them — but the drawing read its attributes in
  place of the cascade. Now the presentation attributes enter the cascade as the lowest-priority
  declarations the SVG specification says they are, each shape is bound to the node of the element
  it came from, and the painter re-reads the shape from that node: `fill`, `stroke`,
  `stroke-width`, `stroke-dasharray`, `stroke-dashoffset`, `fill-opacity`, `stroke-opacity`,
  group `opacity` multiplied down, `display`, and a CSS `transform`. All of those animate, so a
  heart fills, a path draws on, a ring scales. `transform-box: fill-box` and `transform-origin` are
  honoured, and a shape's default origin is `0 0` of the viewBox as in a browser — say
  `transform-box: fill-box; transform-origin: center` to spin a shape about itself. A drawing
  styled by attributes alone paints exactly as before. See `CupriFace.Svg/SVG-SUPPORT.md`.

### Added

- **`::before` and `::after` (#261).** They were never generated: a solid, explicitly sized
  `::after` on a sized, relative parent painted nothing, and 60 of 165 designed compositions in one
  surveyed corpus use one — a glow along the bottom of a card, an underline that grows under a
  title, a scrim over a photo. A pseudo-element now gets a real element to live in: on every
  rebuild, each element matched by a rule naming `::before`/`::after` (or the legacy `:before`)
  gains a `<cupri-pseudo data-pseudo="…">` child at that end, the rule is rewritten to match it,
  and from there the cascade, layout, paint, hit-testing and `@keyframes` treat it as the element
  it is. The one rule CSS has for them is kept: **it is a box only when `content` is set** —
  `content: ""` is the box most designs want, a string is decoded (escapes, concatenation,
  `open-quote`), `attr(name)` reads the owner's attribute, and `none` or no declaration generates
  nothing. `counter()` and `url()` are reported (`CF0050`) and give an empty box. As in CSS it is
  `display: inline` unless the author says otherwise, so a `::after` given only a width and a height
  draws nothing in a browser and draws nothing here; `display:block`, `inline-block` or
  `position:absolute` makes a box of it. `DumpTree` prints one as `div::after`. The doctor knows the
  stand-in and does not report it.

## v0.33.0

A controller, end to end: directional navigation, all four hosts, the policy to decide who owns the
pad — and the diagnostics to say why a controller appears to be doing nothing, which turned out to
matter more than any of it.

Built over eight prereleases against a real integration driving a Steam Machine from a sofa, and
most of the list below started as one of their bug reports: a confirm silenced by the application's
own setting, a focus ring that could not be styled, a flex box that ignored `align-items`, a binding
that could not see past its own row. Two of their reports were against a prerelease of this very
work, including one where the diagnostic undid itself by staying silent about events it had
deliberately refused.

**Minor rather than patch, for one behaviour change and one layout fix.** A CONTROLLER IS NO LONGER
ROUTED AS THE KEYBOARD IT ARRIVES AS: every host delivers a D-pad as the arrow keys it stands for,
and the engine could not tell the two apart, so `KeyboardNavigation` silenced the pad and a host
D-pad moved in *document order* while the stick beside it moved by geometry. Anything driving the
host's D-pad on the default `ArrowKeyNavigation` moves differently now. And A FLEX BOX SIZED BY
`min-height` NOW CENTRES ITS CHILDREN rather than stacking them at the top, which is a layout change
for any box that was relying on — or working around — the old behaviour.

Still not verified on hardware by anyone: whether the engine's own desktop and Android pad
DISCOVERY finds a controller, because the integration that has used one in anger feeds input from
its own reader. The stick axis convention is settled and documented (TOOLBOX.md §Stick axes); the
discovery path is not.

### Added

- **Directional focus navigation — `doc.MoveFocus(NavigationDirection.Up)`.** A D-pad, a thumbstick,
  or the arrow keys on a page laid out as a grid rather than as a form. Tab order cannot answer "what
  is above this": it is one-dimensional and follows the document, so on a panel in two columns "down"
  and "next" are different controls and only one of them is what the user pointed the stick at. Every
  controller-driven CupriFace app so far wrote this itself, reading geometry back out of the
  accessibility tree because the engine offered nothing else.

  Candidates are scored by a 45-degree cone, then a preference for anything whose span overlaps the
  focused control, then distance along the travel axis. The middle test is what keeps a column a
  column on a staggered layout, where the next control down this column is further away than
  something level with the gap in the next one.

  **It does not wrap**, unlike Tab: a stick held right stops at the right-hand edge rather than
  reappearing on the left, and the `false` it returns there is the host's hook for paging across
  instead. With nothing focused yet, the first press enters from the edge it travels from — Down
  lands on the topmost control, not on whatever comes first in the markup.

- **`doc.ArrowKeyNavigation` — the arrow keys as a D-pad, and the ways to switch that off.** Three
  states, and the default is unchanged behaviour:

  ```csharp
  doc.ArrowKeyNavigation = NavigationMode.Sequential;   // default: arrows follow the document
  doc.ArrowKeyNavigation = NavigationMode.Spatial;      // a game: arrows move by GEOMETRY
  doc.ArrowKeyNavigation = NavigationMode.Disabled;     // I drive focus myself: arrows move nothing
  ```

  `Spatial` is off by default on purpose: arrow keys in an ordinary application are expected to move
  a caret, scroll a view and step through a radio group, and silently repurposing them would fight
  every habit a user arrived with. `Tab` is what moves focus there, in every mode. On is for a game,
  or anything driven from a sofa — and it is how a controller UI gets built without a controller,
  since a pad and a keyboard then navigate the same panel the same way.

  Turning it on takes nothing away. A focused text field still moves its caret, a slider still
  nudges, a radio group still follows the ARIA pattern, a date picker still takes the arrows for day
  navigation, a tree still expands and a reorder grip still moves its row — each is decided before
  this is reached. It only changes what an arrow does when the answer would otherwise have been
  "move to the next focusable in document order".

  **`Disabled` is the state a boolean could not express**, and the reason this is an enum. An
  application driving focus through its own model needs "arrows move nothing"; off read as
  "arrows move in document order", so the engine moved the selection underneath such an app, which
  worked around it by registering handlers that did nothing. `Disabled` stops navigation and not a
  control's own arrows: a focused slider still nudges.

  (`doc.ArrowNavigation`, the boolean, exists as an obsolete alias — `false` is `Sequential` and
  `true` is `Spatial`. It never appeared in a released version.)

- **`doc.DiagonalNavigation` — two arrows pressed together as one move to the corner.** Off by
  default. Without it the two presses are two moves, and **which control you land on depends on
  which key the hardware reported first**: on a staggered two-column layout Right-then-Down and
  Down-then-Right disagree, and neither is the control actually on the diagonal.

  The cost is latency and it cannot be avoided — to know whether a second key is coming, the first
  has to wait. `DiagonalWindowSeconds` (default 0.08) is exactly that wait, and it applies to every
  arrow press while the flag is on — and it is the one number to turn when corners seem not to work,
  because two keys a hand meant to press together are routinely 50–100 ms apart. The held press is released on a clock, so this needs a host that
  calls `Animate`: both `HasActiveAnimations` (which every host polls to decide whether to draw a
  frame at all) and `HasActiveTransitions` (which decides whether to call `Animate` within it) now
  report true while a press is waiting. A test must call `Animate` itself, as it must after a fling.

  A thumbstick needs none of it: it reports a vector, so `new GamepadDriver(doc, diagonals: true)`
  resolves a corner from one reading, eight sectors, no window. `NavigationDirection` gains
  `UpLeft`, `UpRight`, `DownLeft` and `DownRight`; a diagonal is scored over the whole quadrant by
  straight-line distance rather than through the cone-and-beam rule, which names a lane a corner
  does not have.

- **Key releases reach the engine: `doc.DispatchKeyUp`, `ReleaseAllKeys` and `ReportsKeyUp`.** The
  engine previously saw only presses, so "were these two arrows meant together?" could only be
  inferred from how close together they arrived — which is what `DiagonalWindowSeconds` is, and why
  it needed tuning per person and keyboard. With releases the question is answered exactly: is the
  first key still physically down? That holds at any gap, **delays nothing**, and has no number to
  tune. The desktop host forwards releases on both its GL and SDL paths and sets `ReportsKeyUp`; a
  host that does not keeps the timing fallback unchanged.

  Hosts forwarding releases must also call `ReleaseAllKeys()` on focus loss — the key-up for
  anything held when a window loses focus goes to whoever gains it, so the key would otherwise be
  remembered as held for the rest of the session. Both desktop windows now raise `FocusLost` for
  this, and the key→`EditKey` mapping each had inline is now one shared method per window rather
  than a copy that could drift between press and release.

- **`GamepadDriver` — a controller, scripted**, alongside `TouchDriver` and `DropDriver` in
  `CupriFace.Interaction`. A stick is not a keyboard, so testing it as one tests the wrong code: a
  thumbstick delivers a continuous axis, and turning that into "one move left" needs a deadzone, an
  edge, and a rule about returning to centre. A held stick moves once rather than once per frame,
  drift inside the deadzone is at rest, and a diagonal push picks the dominant axis.

- **`doc.Gamepad` — one navigation driver per document, shared by the host and by the application.**
  A driver holds which direction is currently held, so two of them turn one stick push into two moves;
  an app with its own evdev reader had to switch one path off to avoid it. Shared, the duplicate
  collapses by itself — the second source reports a direction the first already claimed. Every host
  now uses it instead of making its own, so deadzone and corner policy are one answer rather than
  several.

- **`doc.GamepadDeadzone` — the stick deadzone, set by the app rather than the host.** Default 0.5,
  clamped to 0.05–0.95, read per call so it can be retuned at runtime. The host builds the driver
  (on Android the view owns it, being what receives the motion events), so a deadzone fixed at
  construction was one an integrating developer could not reach. Pads differ in travel and in how
  much they drift once worn, and a menu wants a different answer from a cursor — so this is not a
  number the engine can be right about on its own.

- **`GamepadDriver` follows the document's `DiagonalNavigation` by default.** `diagonals` is now
  nullable and unset means "ask the document". A host should not have to answer a question the app
  has already answered — and if it did, it could disagree, giving a stick corners in a UI whose
  keyboard refuses them.

- **A game controller works on the desktop host.** The D-pad and face buttons are wired to the
  keyboard's own events — `EditKeyPressed`/`EditKeyReleased`, with A as Enter and B as Escape — so a
  pad inherits directional navigation, corner moves decided from held state, activation and overlay
  dismissal rather than getting a parallel path that could drift from the keyboard's. Only the stick
  needs its own handling, being an axis rather than a press; it feeds a `GamepadDriver` that takes
  both its deadzone and its corner policy from the document.

  Done on **both** windows: the GL one through Silk.NET's `IGamepad` (whose own deadzone is turned
  off so `GamepadDeadzone` is the only one that applies), the software fallback through SDL's
  controller events, with `SDL_INIT_GAMECONTROLLER` added — without that subsystem SDL produces no
  controller events at all and a pad does nothing, silently. Pads connected after launch work on
  both.

  `CUPRIFACE_KEY_DEBUG` now records controller buttons and stick readings too. Controller support is
  the part of this engine that cannot be verified without hardware, so the window being able to
  testify about what it received is the difference between a five-minute answer and a blind hunt.

- **A game controller works on Android.** Three gaps closed at once. **Analog sticks were dropped
  entirely** — nothing in the repo read `OnGenericMotionEvent`, which is how Android delivers stick
  and hat axes; the view now reads them and feeds a `GamepadDriver`, so a stick produces a direction
  (and a corner, with no timing window, because a stick reports a vector rather than two presses).
  **Releases are forwarded**, so directional navigation uses held state rather than guessing a
  corner from arrival times, and focus loss clears what is held. **`ButtonA` activates and `ButtonB`
  cancels**, mapping to Enter and Escape so a pad goes through exactly the paths a keyboard already
  does.

  A controller D-pad needs nothing special: Android reports it as the same `Dpad*` keycodes a
  keyboard's arrow keys produce, so whether arrows move a caret or the selection stays one app-level
  decision (`ArrowNavigation`) that means the same thing for both.

- **A game controller works in the browser** — the last of the four hosts. The Gamepad API has no
  events for buttons or axes, so the page polls in its existing frame loop; the D-pad and face
  buttons are sent as the keys they stand for, and the stick feeds a `GamepadDriver`. Because a poll
  always sees a button go up, the web host reports releases too (`EditKeyRelease`), so corners are
  decided from held state rather than from arrival times here as well. A tab losing focus clears
  what it thought was held — that release is delivered to whoever gains focus, never to us.

- **A controller the platform does not recognise now works on the desktop.** GLFW calls a device a
  gamepad only if it has a mapping for it, and SDL likewise; anything else raises plain joystick
  events, which both desktop windows dropped — so an unusual or virtual pad did nothing at all, with
  nothing said about it. Both now fall back to the joystick's axes and hat, and only while no
  recognised gamepad is connected, since a recognised one raises both families and acting on both
  would move the selection twice per push.

- **`doc.GamepadConnected` / `GamepadDisconnected`** report a pad as an event: its name, which backend
  opened it, and whether the platform **recognised** it (false meaning it arrived through the joystick
  fallback, so its axes are a guess). Previously the only thing that knew any of this was the
  `CUPRIFACE_KEY_DEBUG` log — a file, written for a human, that an application cannot branch on.

- **`doc.HostGamepadInput` — how much of the HOST's pad drives this document**, as independent
  capabilities:

  ```csharp
  doc.HostGamepadInput = HostGamepad.All;                          // default
  doc.HostGamepadInput = HostGamepad.Dpad | HostGamepad.Buttons;   // my reader owns the sticks
  doc.HostGamepadInput = HostGamepad.None;                         // …and everything else too
  ```

  For an application with an input source of its own — a Linux evdev reader, a HID device, a pad
  over a network. They are independent because that is the shape such an application actually has:
  it usually owns the **sticks**, because it wants the raw axes for something else, and would still
  like the host's D-pad and buttons to work. All-or-nothing meant taking over everything and then
  reimplementing the half it never meant to.

  It narrows the HOST's pad only — never the keyboard, because a person at a keyboard is not the
  thing being arbitrated, and never `doc.Gamepad`, which is how your own source gets in.

  (`doc.HostGamepadNavigation`, the boolean, exists as an obsolete alias for `All`/`None`. It never
  appeared in a released version.)

- **`doc.KeyboardNavigation` — whether the keyboard navigates at all.** `Tab`, the arrows,
  `Enter`/`Space` and `Escape`, as one switch: `Navigate` (the default), `Consume` (do nothing, and
  report handled so the host does not fall back either) or `Ignore` (do nothing, and say so). Only
  while no text field has focus — typing is not navigation. This replaces having to register no-op
  handlers on eight keys, which is what an integration had to do to drive its own focus.

- **`doc.InputObserved` — every input event, and what the engine made of it.** A dispatch returns one
  bool, and across the seam between an integration's input code and the engine's that bool has to
  carry three different answers: the event never arrived, it arrived and meant nothing, or it was
  deliberately ignored because the application asked for that. They were indistinguishable, and each
  has a different fix. Two integrations have now lost time to it — one of them attributing a bug in
  its own evdev code to CupriFace.

  ```csharp
  doc.InputObserved += o => Console.WriteLine(o);
  // HostGamepad stick 0.00,0.90 -> Navigate "Library" handled
  // Keyboard Enter -> Swallowed route=Consume handled
  ```

  Each observation carries the source, the input as it arrived, the action taken, the routing policy
  in force, whether it was handled, and the control involved — named the way the accessibility tree
  names it, so a log line and a test assertion agree. It covers keys (down and up), directional
  navigation, confirm, clicks and the wheel; pointer moves are excluded, since at mouse rate they
  bury everything else. A diagnostic, not a hook: raised after the engine has acted, and it cannot
  veto. Unobserved it costs one null check per event.

  **`InputSource.HostGamepad` vs `Gamepad` is the distinction it exists for.** The host's own pad
  wiring and an application's reader meet in one shared driver — which is what stops a push counting
  twice, and is also why nothing could tell them apart. "Is the engine finding my pad at all, or am I
  only seeing my own reader?" is the first question anyone bringing a controller up asks, and it had
  no answer. Hosts call the new `GamepadDriver.HostStick` / `HostPress` / `HostConfirm`; a host
  delivering a D-pad as the keys it stands for calls `doc.AttributeInputTo(InputSource.HostGamepad)`
  first, which changes the reporting and nothing else.

  **A stick reports its READING, not the direction it resolved to** — `stick 0.00,0.90`, not `Down`.
  The sign of y on a desktop or Android pad cannot be checked without hardware, and a log saying
  "Down" is perfectly consistent with an inverted axis. Push down: y must be positive.

  On desktop `CUPRIFACE_KEY_DEBUG` writes these lines automatically, interleaved with what the
  *window* received — a window line with no engine line after it means the event never reached the
  document. `samples/SpatialNav` shows the live line in its HUD.

- **`doc.Post(Action)` — the one member of a document safe to call from another thread**, plus
  `GamepadDriver.PostStick` / `PostPress` / `PostConfirm`. Every dispatch rebuilds the render tree, so
  an input source on its own thread — a Linux evdev reader, a HID device — was replacing the tree
  underneath layout and paint with no exception at the call site. The test that reproduces it does not
  fail, it **crashes the host** with `NullReferenceException` and `ArgumentOutOfRangeException` thrown
  from several threads at once. Posted work runs on the rendering thread at the start of the next
  frame, in order, before layout, so its effects paint in that same frame.

- **`doc.WasdNavigation` — W A S D as a D-pad**, off by default. For Steam rather than for keyboards:
  Steam Input maps a thumbstick to WASD for games with no controller support, so a push arrives as a
  letter and nothing else. Only acts while no text field has focus, so typing is never stolen.

- **`:focus` can style a focused BUTTON — it never could before.** The selector is rewritten to
  `[data-focus]`, and that attribute was set only on an editable field, so `button:focus { … }` was a
  rule that could never match, with nothing to say so. The keyboard-focused control now carries it,
  which is the hook an application needs to make selection look like selection rather than like a form
  field. `:focus-visible` is understood too; it was not recognised at all.

- **`outline: none` now takes the engine's focus ring off**, the same idiom as on the web — and
  `[data-focus] { outline: none }` does it document-wide. Previously "none" was indistinguishable from
  never mentioning outline, so the universal way to say "I style focus myself" left the blue ring
  drawn on top of whatever the author had done.

  `samples/SpatialNav` demonstrates both: **F** switches between the engine's ring and the sample's
  own `:focus` styling — a filled tile with an inset edge, which is what a game usually wants — and
  the headless mode renders one PNG of each, because a ring is painted rather than laid out and a
  picture is the only way to check it.

  An editable field's `data-focus` keeps its narrower meaning (the caret is in it): a combobox reveals
  its list with `.cupri-cb-input:focus ~ .cupri-cb-popup`, and marking a field merely because the
  selection rests there would hold the list open after the user had picked from it.

- **The shipped samples can turn controller navigation on, so it can be tested.** A pad already
  worked without this — a D-pad arrives as arrow keys and a stick navigates by geometry regardless —
  but the arrows stepped through the markup rather than the screen, which is the half worth
  watching. `Viewer --gamepad` on the desktop, and `adb shell am start -n <activity> --ez gamepad
  true` on Android. Both opt-in for the same reason the engine's own default is off: these are
  ordinary applications, where arrow keys are expected to move a caret.

### Changed

- **A controller is no longer routed as the keyboard it arrives as.** Every host delivers a D-pad and
  its face buttons as the `EditKey`s they stand for, and the document could not tell the two apart.
  Two consequences, both of them wrong and both fixed:

  **`KeyboardNavigation` no longer silences the pad.** An application that said "I navigate, not you"
  about the keyboard also silenced the controller in the player's hands — the same shape as the
  `Confirm` bug fixed in v0.33.0-alpha.6, surviving in the one path that still had it.
  `HostGamepadInput` is a pad's off switch; `KeyboardNavigation` is the keyboard's.

  **A pad navigates by geometry whatever `ArrowKeyNavigation` says.** That setting exists because
  repurposing the arrow keys fights habits a user arrived with, and a D-pad has no such habit —
  there is nothing else for it to mean. Left to the keyboard's setting, a host D-pad moved in
  *document order* by default while the stick beside it moved by geometry: one pad disagreeing with
  itself. **This changes behaviour** for an app using the host's D-pad on the default
  `ArrowKeyNavigation`, which is the point.

  A hat still pairs two simultaneous directions into one corner move — a D-pad press is still
  delivered as a key, and the held-key path is untouched.

  Hosts now call `doc.DispatchGamepadKey(key, down)` and `doc.DispatchGamepadStick(x, y)` instead of
  `DispatchKey`; the policy lives in the document rather than being re-derived by four hosts that
  could come to disagree about it.

### Fixed

- **Keyboard focus no longer slides onto a different control when the page rebuilds.** Focus was an
  index into the focusable list, and that list is rebuilt from scratch on every rebuild — every
  keystroke, every model change, every `:hover` restyle. While the tree kept its shape the index
  happened to still point at the right thing, which is why this was easy to miss; the moment a
  control appeared or disappeared **anywhere earlier**, every index after it slid by one and the
  selection was silently on something the user was not looking at. A controller UI is where it bites
  hardest, being driven entirely by the selection and exactly the kind of UI whose contents change.

  Focus is now carried across a rebuild as an identity: `data-bind-value`/`id` where the author gave
  one — the same key text focus has always used — and otherwise the control's label, used only when
  exactly one focusable carries it (two buttons reading "Delete" identify nothing). Carried on both
  rebuild paths, `Rebuild` and `ReStyle`.

  A structural path is deliberately not part of this, though the engine has one and scroll
  restoration uses it: a path is a position, and positions are the thing that shifts. When a control
  appears above the focused one the path slides exactly as the index does, so resolving it returns
  the neighbour with every appearance of confidence.

- **A binding inside a `data-repeat` can see the model the list came from.** The item used to be the
  only context, so a name the item did not have resolved to nothing — silently — and an author
  wanting a model-level flag in a list had to copy it onto every item or find an element outside the
  list to hang it on. Names now resolve innermost-first: the item, then each enclosing repeat, then
  the model.

  This is also what the syntax promises. `{{…}}` is Mustache, and the engine already borrows `{{.}}`
  from it; Mustache resolves against a stack of contexts. The expectation arrives with the syntax and
  the engine was quietly not meeting it.

  The item still wins where both have a name, or every row would show the same value. An item
  property that exists and is *null* does not stop the search — "no such name" and "that name is
  null" are indistinguishable for a model using the generated accessor, and a rule that varied by how
  a model opted into binding would be the worse trap. `CupriDoctor`'s CF0060 needed no change and is
  now exactly right rather than deliberately lenient: its "exists in any scope" rule and the binder's
  scope chain are the same rule.

- **A flex box sized by `min-height` now centres its children in the height it ends up with** (#251).
  `min-height` was applied AFTER the items were placed, so they were aligned against the content
  height and the box grew underneath them: `align-items:center` looked ignored, everything sat at the
  top, and the border and background were the right size — which is what made it confusing. An
  explicit `height` never showed it, because that is known before the items are placed, so swapping
  one for the other appeared to be the fix. The items are laid out again when, and only when, the
  minimum actually raised the height.

- **A prerelease tag publishes as a prerelease.** `gh release create` never passed `--prerelease`,
  so a tag like `v0.33.0-alpha.1` would have been marked **Latest** — the download every visitor
  gets, and the answer every "what is the newest release" check believes. Any tag with a hyphen is
  now published as a prerelease, which is exactly what semver calls one and what NuGet already uses
  to keep such a package out of a default `dotnet add package`.

- **Unchanged stick samples are no longer forwarded.** A Steam Virtual Gamepad emits a near-identical
  neutral sample continuously; every one of them did the work of a push that never happened and wrote
  a line to the diagnostic log. All four hosts now suppress a reading identical to the last.

- **Posted work now wakes a sleeping host.** `doc.Post` drains inside a frame, and a
  render-on-demand window draws only when something says it must — so posted work was waiting for a
  frame that was itself waiting for a reason to happen, and an idle window never received it. It
  worked in every test (which render unconditionally) and did nothing in front of a user. A pending
  post is now reported through `HasActiveAnimations`, the signal every host polls.

- **A focus move arriving between frames is no longer swallowed.** Directional navigation reads where
  controls are, which makes it a geometry entry point like hit-testing — and a focus change rebuilds
  the tree, so a second press before the next frame scored against boxes that were all zero, matched
  nothing in any direction, and did nothing at all. Three presses of Down left focus on the first
  control. Hosts cannot avoid this (Android delivers key events when it likes, and a held D-pad
  autorepeats faster than a frame), so `MoveFocus` now lays the tree out on entry the way every other
  geometry entry point already did.

- **A controller's confirm is no longer swallowed by `KeyboardNavigation`.** `GamepadDriver.Confirm`
  dispatched an Enter KEY, which was tidy until that setting existed — an application that had said
  "I navigate, not you" then found its own confirm silenced by its own setting, because nothing
  distinguished the pad from the keyboard it was borrowing. It now calls `doc.Activate()`, which is
  public for exactly this reason. Moving the selection never broke, since that calls `MoveFocus`
  directly, and that asymmetry is what identified it.

- **A host pad event turned away by `HostGamepadInput` is reported rather than silently dropped**
  (#255). `DispatchGamepadKey` and `DispatchGamepadStick` returned at the capability check, before
  raising `InputObserved` — so a policy-rejected event and an event that never reached the document
  were the same silence. That is precisely the distinction `InputObserved` exists to draw, and it
  bit hardest where the capabilities are most used: an application whose own reader owns the
  controller sets `HostGamepad.None`, so *every* host pad event took that path and the log it was
  reading said nothing at all. Reported against v0.33.0-alpha.7 from a real integration.

  They now report `Swallowed route=Ignore` — not acted on and not consumed, so the event remains the
  host's to use. A turned-away stick reports **once per push** rather than once per sample, matching
  what an accepted stick produces: a host polls the stick every frame, and sixty lines a second
  would bury the log it is meant to clarify.

## v0.32.0

Four ways a CupriFace UI came out looking wrong for reasons that were the ENGINE's rather than the
author's, and the diagnostic that could not tell you about any of them.

All four were reported from real integrations, and three separate apps had already worked around them
by hand before any of it was written down — 42 of one app's 65 flex rules are a single line of
`align-items:center`, which is a default pointing the wrong way rather than 42 decisions.

Minor rather than patch: there is new CSS support, and two changes to how existing markup lays out.
**A lone shrink-to-fit box no longer fills its row** (18 of the shipped controls were affected), and
**a width set on a `cupri-*` control is now the outer box**. Neither changes how a control looks on
its own; both change what a declaration around one means.

### Added

- **`display: inline-flex`** — a row that shrinks to its content. The engine could do "a row with
  its contents centred" (`flex`, which fills the width) and "a box that shrinks to its content"
  (`inline-block`, whose contents align on the text baseline), but not both at once — and both at
  once is a button, a badge, a chip, a tag, a toolbar item, a status pill. `inline-flex` parsed and
  mapped to plain `flex`, so asking for it got a full-width row.

  ```css
  .pill { display:inline-flex; align-items:center; gap:8px; padding:10px 18px; }
  ```

  Implemented as a flag beside the existing flex rather than a new `DisplayType`: CSS's `display` is
  an OUTER role (block or inline) and an INNER one (flow, flex, grid), and `inline-flex` changes only
  the outer. 34 places compare against `DisplayType.Flex` and a new enum value would have had to be
  right in all of them; this way the inner role is untouched and one gate reads the outer.

  **`<cupri-button>` now uses it**, which closes the icon-beside-a-label misalignment: a button
  shrinks to its label, shares a row with the next one, and centres its contents — all three, which
  was not previously expressible.

  **A lone one shrinks too, which it did not before.** A single inline-level child skipped the inline
  path and laid out as a block, so one chip came out the full width of its parent while two of them
  shrank correctly. That hit **18 of the shipped controls**: a `<cupri-badge>` on its own measured 600
  wide and now measures 52.5, a `<cupri-chip>` 600 and now 56.5, with heights unchanged. It applies
  to `inline-block` as well, so a lone `<span>`-style pill no longer fills its row. A lone TEXT child
  still takes the block path — routing that through the line changes white-space handling and
  line-box heights across the engine.

  `inline-grid` is deliberately NOT included. It needs an intrinsic width and the engine has no track
  sizing for a grid, so making it inline-level left it the full width of its parent — accepting the
  value and changing nothing. It stays block-level, as before.

- **`outline` and `outline-offset`** — a frame painted OUTSIDE the border box that takes part in no
  layout. This is how a focus or selection ring must be drawn: a `border` is part of the box, so
  adding one on focus grows the element and shifts everything after it, which is what a
  controller-driven UI looks like when the selection moves. Measured: an outlined element and its
  sibling do not move by a pixel.

  ```css
  [data-focus] { outline: 2px solid #8b5cf6; outline-offset: 2px; }
  ```

  Note the hook is `[data-focus]`, not `:focus` — the engine marks focus with an attribute.

- **`--cupri-focus` recolours the engine's own focus ring**, which was a hard-coded blue. That was
  the reason apps drew their own with `border` and got the shift above. An element that sets its own
  `outline` now suppresses the built-in ring rather than getting two.

- **`font-variant-numeric: tabular-nums`** — every digit takes the widest digit's advance, so a value
  that changes does not change the width of the thing showing it. In most faces a `1` is narrower
  than a `0`, which is right for prose and wrong for a clock, a score, a counter or a percentage: as
  `15:00:32` ticks over the text physically changes width and everything beside it twitches.

  ```css
  .clock { font-variant-numeric: tabular-nums; }
  ```

  Measured on a proportional face, four values that spanned 128–172px wide all measure 172.3 with it
  on, and a tabular run of `1`s is exactly as wide as a plain run of `0`s. Text with no digits is
  untouched, and a face that already has tabular figures takes its original code path unchanged.

  "Already tabular" is judged relative to the digit width — a hundredth of a digit, not of a pixel.
  macOS's generic monospace face reports advances that differ by 0.02px at 40pt, which is rounding
  and nothing anyone wants padded, and an absolute floor would also get stricter as text gets
  smaller.

  Measuring and painting share **one** computation, which is the whole design — a run measured one
  width and drawn another is text that clips or sits off-centre, and the two paths are a hundred
  lines apart. Only `tabular-nums` is acted on; the other values of the property still report
  CF0050, because accepting a declaration and ignoring it is the failure this work exists to remove.

### Changed

- **The `cupri-*` controls are `box-sizing: border-box`.** A control chose its own padding and often
  its own border, so a caller who writes `width: 120px` on one means the box they can see — under
  content-box that silently excluded the control's padding and it came out wider than asked for,
  which is indistinguishable from a layout bug. **Author elements are unchanged** and keep the CSS
  default, because that is what someone who knows CSS expects of their own markup.

  **No control changes size.** Each one's own declared values were re-derived to mean the same thing:
  the text field's `min-height` 20 → 42, the textarea's 78 → 102, the checkbox and radio 20 → 24, the
  slider's `min-width` 120 → 138. Verified by censusing all 79 registered components before and
  after — zero moved — and then by a pixel diff of a sheet containing every one of them, which came
  back identical.

  The one visible change is the intended one: a **caller** who sets an explicit size on a control now
  gets that outer size. A `<cupri-slider style="width:220px">` is 220px wide where it used to be 238,
  so its track is 18px narrower and a drag to the same place reads a percent or two higher.

### Fixed

- **CupriDoctor reports an ignored CSS property wherever it is written, including inside a state.**
  CF0050 was derived from declarations the resolver APPLIED, and a document is checked at rest — so
  no `:focus`, `:hover`, `:active` or runtime-added class rule was ever examined. `.btn { outline: … }`
  reported; the identical `.btn:focus { outline: … }` reported nothing. That was the worst possible
  blind spot, because a focus ring lives in exactly such a rule. Every author rule is now replayed
  through the resolver regardless of whether its selector matches anything.

- **A `ghost` button is now the same size as a primary one.** The 2px border was declared only on
  `.ghost`, so switching variant — which apps do to show state — resized the control by 4px in both
  axes and nudged everything beside it. The base rule now carries a transparent border of the same
  width, so the variants are interchangeable. `<cupri-button>` also gets `box-sizing: border-box`,
  which is safe on this one control because it declares no width or height of its own: nothing it
  says changes meaning, and a width a CALLER sets now means the box they can see.

  **An icon beside a label in a button is still not centred** (its contents align on the text
  baseline, which an icon and a label do not share). The fix is `display:flex`, and that was tried:
  a flex container here is BLOCK-level, so two buttons became full-width and stacked instead of
  sitting side by side — much worse than the problem. `inline-flex` parses but maps to the same
  display type and `fit-content` maps to auto, so the engine currently has no shrink-to-fit row.
  That is the next thing to add.

## v0.31.0

Frame-rate independence, finished. What a user sees no longer depends on how fast the host happens
to be painting — not the animation clock, not the scroll physics — and the one deliberate ceiling
that remains is the same number on every platform, overridable per device by a caller who has
measured their own document.

Minor rather than patch for two reasons: there is new public API on `CupriApp`
(`MaxDevicePixelRatioFor`, `MaxFrameRateFor`, and the `DeviceProfile`/`HostKind` they take), and a
fling now travels about 2.5% further at 60fps than it used to. Nothing here needs action from an
ordinary app; the one exception is a hand-written web page, called out below.

### Fixed

- **Animations no longer run slow on a slow host** (#229). Every `dt`-integrating animation — the
  fling, the overscroll rubber band, the list-reorder slide — clamped its timestep to 100 ms. A host
  painting at 8 fps therefore integrated 100 ms per 125 ms frame, so animations ran in their own slow
  clock and drifted behind the wall clock: a fling took 25% longer in real time to settle at 8 fps
  than at 60 fps, the same gesture visibly draggier on the slower host. A slow frame now integrates
  all of the time that passed. A genuine STALL — a blocked thread, a backgrounded tab, over 250 ms —
  integrates nothing rather than teleporting the scroll, since a blocked main thread delivers the
  whole gap as one frame timestamp and fires no `visibilitychange` to detect it by.

- **A fling now travels the same distance at every frame rate** (#231). It decayed the velocity and
  then moved by `velocity * dt` — a rectangle drawn at the *end* of a falling curve, so it fitted
  underneath and the scroll came up short. Always short and never long, because velocity falls
  monotonically, so the sample was below the interval's average on every frame and a few hundred
  frames accumulated a few hundred deficits in the same direction. Measured: **2.3% short at 60fps,
  17% at 8fps, 32% at 4fps** — there was no frame rate at which it was right, only rates where it was
  small. The displacement is now the analytic integral over the step, which has no step size in its
  error because it has no discretisation, and costs the same single `Exp`.

  **A fling therefore travels about 2.5% further than before at 60fps** — roughly 8px on a 320px
  throw. `FlingDecay` is deliberately unchanged: re-tuning it to cancel this would mean keeping the
  old shortfall on purpose. If you had dialled a gesture in against the old behaviour, that is the
  one number to revisit.

  Overscroll and the reorder ease were checked and need no change: they decay the quantity they are
  updating rather than its rate of change, and exponentials compose, so both were already exact. The
  distinction is not spring-versus-fling — it is whether the decaying thing *is* what you are
  updating, or is how fast it changes.

- **The web touch gate's fling test no longer flakes** (#223). It failed about one run in three on
  the Mono leg, and the same commit both failed and passed it. A synthetic `PointerEvent` is stamped
  when it is constructed, and the Mono host blocks the main thread while painting — so the swipe's
  moves landed 90-100ms apart, fell outside the recogniser's 0.1s velocity ring, and the fling
  branch never ran. The gesture now carries its own timeline, which is the property a real finger's
  events already have: hardware stamps them when the touch happened.

### Changed

- **Performance ceilings can now be set per device, and their defaults stay uniform** (#227).
  `CupriApp.MaxDevicePixelRatio` and `MaxFrameRate` are unchanged at **2** and **120**, identical on
  every host and every device — the measurements said the compiled-wasm host could afford a ratio of 3
  where the interpreted one could not, and shipping the two different defaults would have meant the
  same app looking sharper depending on which runtime painted it. So the defaults stay one number and
  the choice is handed over instead: override `MaxDevicePixelRatioFor(DeviceProfile)` or
  `MaxFrameRateFor(DeviceProfile)`. `DeviceProfile` carries which host is asking (`HostKind`), the
  ratio the device is asking for, the viewport in CSS pixels, and `Megapixels` — frame cost tracks the
  pixel count, and a ratio costs its square.

  ```csharp
  public override float MaxDevicePixelRatioFor(DeviceProfile d) => d.Host switch
  {
      HostKind.WebCompiled => 3f,          // measured safe on this document
      _ => base.MaxDevicePixelRatioFor(d),
  };
  ```

  Nothing to change if you were not overriding either property; both still work and are still what the
  new methods default to. Two things did change behind the seam: the web hosts' page now re-asks for
  the ratio ceiling **on every canvas sizing** instead of once at boot, so a window dragged to another
  monitor gets a fresh answer — and the wasm export it calls was renamed from `MaxDevicePixelRatio` to
  `MaxDevicePixelRatioFor(dpr, cssWidth, cssHeight)`. That only matters if you wrote your own page
  against the export directly; the shipped `main.js` is updated.

- **`CupriApp.MaxDevicePixelRatio`'s default of 2 is now justified by a measurement rather than by a
  flaky test** (#224). The number is unchanged. Frame pace during a fling on the Mono host is flat
  at a p90 of 33.3ms up to and including dpr 2, and steps to 50.0ms — a whole extra dropped frame —
  at 2.625, reproducibly. So 2 is the last ratio that costs it nothing, which is what a ceiling
  should be. The original justification cited a browser-gate failure that turned out to be #223 and
  had nothing to do with pixels.

  **`CupriFace.Web.NativeAot` never drops a frame at all**, even at dpr 3 — its p90 is a flat
  16.7 ms across the whole range. On that host the default is conservative, and an app that wants a
  sharper panel can raise it.

- **The frame ceiling is one shared, overridable number instead of three different answers.**
  `CupriApp.MaxFrameRate` defaults to **120** and applies identically on desktop, Android and both
  web hosts; 0 means no ceiling.

  Before this, the web hosts carried a hard-coded `>= 33` gate — about 30 fps — that neither other
  host had and no caller could change, while desktop and Android had no ceiling at all. On
  `CupriFace.Web.NativeAot`, whose painted frames measure ~7.5 ms, that held animation to **30 fps
  when the display and the host could both do 60**. Measured after the change: the same fling now
  paints at 60 fps on NativeAOT, i.e. vsync-bound rather than throttle-bound. The Mono host is
  unchanged in practice at ~26 fps, which is its own frame cost rather than a gate.

  **Only the continuous animation DRIVE is throttled.** Anything the user did marks the document
  dirty and paints on the very next frame whatever the ceiling is. Frames are still only painted
  when something changed, and still only the damaged region is blitted.

  Nothing about how an animation *looks over time* changes: every animated subsystem is time-based,
  not frame-based. `@keyframes`, transitions, the mask peek and toasts compute their phase from an
  absolute clock; the fling, overscroll and reorder easing integrate a real `dt`. A lower frame rate
  makes motion coarser, never slower or shorter.

## v0.30.0

The browser hosts get the pixels they should always have had, and a build error
learns to name itself.

### Changed — action needed if you wrote your own page

**Both web hosts changed two interop signatures.** Nothing in an ordinary app touches these: if
your `Program.cs` is `WebHost.Run(new MyApp())` and your page is the shipped `main.js`, the host
updates both halves together and there is nothing to do. This matters only if you hand-wrote a page
against these exports.

| | was | now |
|---|---|---|
| `Tick` | `(width, height, nowMs)` | `(width, height, deviceScale, nowMs)` |
| `Wheel` | `(x, y, dy)` → void | `(x, y, dy, ctrl)` → **bool**, whether the host took it |

`width`/`height` are now **device pixels** rather than CSS pixels — size the canvas backing store at
`clientWidth * devicePixelRatio` (capped, see below) and pass that. `Wheel`'s return says whether to
call `preventDefault()`: cancel only what the host claims, or you swallow the browser's own chords.

The shipped `main.js` does all of this; copying it is the shortest path.

**`CupriFace.Web.NativeAot` no longer defaults `RuntimeIdentifier`.** It could never work from a
package — see below — and an app that relied on it needs the line in its own csproj. A build
without it now fails as `CUPRI1001` naming the host, rather than `NETSDK1047` naming an assets file.

### Fixed

- **`CupriFace.Web.NativeAot` now says what is wrong when an app has no `RuntimeIdentifier`,
  instead of letting the SDK blame an assets file** (#216). A package cannot supply this property —
  NuGet does not apply package build files during restore, and restore is what decides whether the
  assets file carries a `net10.0/browser-wasm` target — so publishing without the line failed with
  `NETSDK1047`, naming `obj/project.assets.json` and a target framework. "Ensure that restore has
  run" is the first thing anyone tries and the least useful.

  Publishing without it now fails as `CUPRI1001`, naming the host, the missing line and the reason.
  A wrong RID (a desktop one, say) fails as `CUPRI1002` and points at `CupriFace.Shell`.

  **The host's props no longer defaults `RuntimeIdentifier`.** It looked right and did nothing, and
  it actively prevented this check: with it set, the property read `browser-wasm` at build time
  whether or not restore had ever seen one, so nothing downstream could tell a configured app from
  a broken one. v0.29.0's notes wrongly said the workaround could be deleted; that advice is
  corrected there. Keep the line — `samples/WebLlvm` now carries it too, like any other consumer.

- **Both web hosts presented at CSS pixels, so text was soft on every HiDPI display** (#218). The
  canvas backing store was sized at `clientWidth`/`clientHeight` and blitted 1:1, so the engine
  rasterised one pixel per CSS pixel and the compositor stretched the result. It got **worse the
  more the page was zoomed**, because browser zoom raises `devicePixelRatio` while `clientWidth`
  stays put — the reported trigger was Chrome at 150%.

  The host now paints at `devicePixelRatio` and still lays out in CSS pixels, which are two
  different scales and have to stay that way: the app is asked to present into the CSS size of its
  canvas, and only the canvas, damage rects and surface allocations see `P x dpr`. Pointer
  coordinates, ARIA boxes, the IME caret and DOM underlays stay in CSS space, because the browser
  already applies the ratio to those itself.

  `PresentInfo.Adaptive` was never the fix and still is not — it decides layout scale in CSS space,
  where this is about how many device pixels a CSS pixel is worth.

  **Capped at 2 by default, and `CupriApp.MaxDevicePixelRatio` moves it.** The cost of a ratio is
  quadratic and the benefit is not: a phone reporting 2.625 asks for 6.9x the pixels of a 1x
  buffer, against 4x at the cap, and nobody can tell the two apart at arm's length. Uncapped, the
  browser gate caught the Mono host — which runs the engine interpreted — failing to paint a
  phone-scale canvas fast enough for fling momentum to run at all. Raise it for a poster or a
  screenshot tool; lower it for a heavy document on a slow runtime.

- **Ctrl+wheel did nothing in either web host** (#219). The page passed every wheel notch on as a
  plain scroll and called `preventDefault()` unconditionally, so the chord neither zoomed the app
  (the engine was handed a plain wheel) nor zoomed the browser (`preventDefault` on a non-passive
  listener cancels page zoom) — it scrolled, which is the one thing nobody asked for.

  Ctrl+wheel now zooms the document, anchored at the pointer, as the desktop host has since #137.
  An app with page zoom disabled refuses the chord, and the host now tells the page what it took so
  **only handled gestures are cancelled** — anything the host does not want is left to the browser
  instead of being swallowed.

## v0.29.0

Three things that failed silently, and the checks that would have caught them. A font every browser
reads now loads, a package consumer now receives the properties the host sets for them, and a
stylesheet can describe its own naming convention without failing the lint.

### Fixed

- **`CupriFace.Woff2` refused fonts it should have read, because it rebuilt `glyf` about 75% larger
  than the table it came from** (#214). The decoder wrote the uncompressed coordinate form — a flag
  byte per point, every delta a full `int16`, no `REPEAT` runs. That is valid SFNT and renders
  identically, so nothing failed until a font arrived whose real `glyf` sat within that margin of
  the 131,070 bytes a short `loca` can address. Then the rebuilt table overflowed a ceiling the font
  itself was nowhere near, and the decoder reported the font as inconsistent.

  Caveat 700's latin subset is the example: it declares 87,532 bytes of `glyf`, the old decoder
  produced 152,828, and `@font-face "Caveat" could not be loaded` followed. Under
  `FontPolicy.RegisteredOnly` that is not a substituted face but a composition that will not render
  at all. **Any font whose `glyf` exceeds roughly 75 KB was at risk**, which is an ordinary size for
  a detailed display face.

  `glyf` is now written in the compact form the format intends, and comes back byte-for-byte
  identical to the TTF the WOFF 2 was built from. Fonts that already worked are unaffected — the
  outlines were always correct, only the encoding was wasteful — so this is purely fonts that used
  to fail and now load. If you pinned a substitute family to work around a refusal, you can drop it.

  The decoder's short-`loca` path now has a test for the first time. Every WOFF 2 fixture the repo
  had used the long form, so the branch this was reported on had never been executed by a test at
  all; Caveat is checked in under `tests/CupriFace.Tests/Assets/` (OFL, with its licence and
  provenance beside it) precisely because it takes that path.

- **The sizes a WOFF 2 declares for its own tables are now checked rather than discarded.**
  `glyf`/`loca` `origLength` and `totalSfntSize` all travelled in the file for this purpose and were
  parsed and thrown away, which is why a 75% overshoot went unnoticed for as long as it did. A
  reconstruction that does not match what the font says it should be is now an error that says so.

- **Both web hosts shipped a `buildTransitive` props with nothing in it, so a package consumer got
  none of the properties the host sets for them** (#216). The StaticWebAssets SDK generates its own
  props at `buildTransitive/<PackageId>.props`, NuGet keeps whichever file it saw first, and the
  hand-authored one lost — with a single `NU5118` warning in the packing log as the only sign. The
  `.targets` half was untouched, so the package looked wired up.

  For `CupriFace.Web.NativeAot` this cost a consumer `-sMAX_WEBGL_VERSION=2`, whose absence
  silently downgrades a WebGL2 context request to WebGL1 and surfaces as a shader error on a line
  you did not write.
  `CupriFace.Web.Mono` lost `WasmBuildNative` and `NoWarn`, quieter only because the WebAssembly SDK
  supplies the RID anyway.

  **If you pinned `NoWarn` or `EmccFlags` in your own csproj to work around this, you can delete
  them** from this version on. Setting them yourself still works and still wins — the package only
  defaults them.

  **KEEP YOUR `RuntimeIdentifier`.** A package cannot supply it, and this release does not change
  that. NuGet sets `ExcludeRestorePackageImports=true` while restoring, and the import of a
  package's `buildTransitive` props sits inside an `ImportGroup` guarded by exactly that — so
  package props are deliberately not applied during **restore**, and restore is what decides
  whether the assets file carries a `net10.0/browser-wasm` target. A RID that arrives at build time
  arrives too late. Delete the line and publishing fails with `NETSDK1047: Assets file
  'obj/project.assets.json' doesn't have a target for 'net10.0/browser-wasm'`, which names an
  assets file and a framework rather than the host. An app on this host still needs:

  ```xml
  <RuntimeIdentifier>browser-wasm</RuntimeIdentifier>
  ```

  `samples/WebLlvm` does not show this, for the same reason it did not show the original bug: it
  imports the props by hand at the top of its project body, outside that guard, so its RID is set
  during restore. A package consumer cannot copy that — the import it would need is the one NuGet
  is suppressing.

- **The packaged-build-file check now reads the file instead of listing it.** The existing guard for
  `CupriFace.Gl` grepped `unzip -l` output for the path, which #216 walked straight through: the file
  existed and was a 101-byte import shim. CI now unpacks the props for `CupriFace.Gl` and both web
  hosts and asserts each one still sets the property that is the point of it.

- **`CupriDoctor` no longer reads angle brackets inside `<style>`, `<script>`, `<textarea>` or
  `<title>` as HTML tags** (#215). A stylesheet with a comment like `/* the runtime injects --<id> */`
  was reported as two unclosed-tag **errors** on a document that renders perfectly, so a tool
  treating the lint as a gate rejected it. Those elements' children are text and never markup, so the
  scanner now jumps the whole element. A `<style>` that genuinely never closes is still reported, at
  the line it opened on.

## v0.28.1

**`CupriFace.Woff2` was announced in v0.28.0 and not published.** If you went looking for it on
NuGet after reading those notes, it was not there. It is here.

### Fixed

- **`CupriFace.Woff2` is now actually packed and published.** The release job packs a hand-written
  list of project files, and the new package was never added to it. Everything else passed: the
  project was in the solution, built on three operating systems, tested by 1,507 tests, and packed by
  nothing. v0.28.0 therefore shipped nine packages and release notes describing ten.

  Nothing in v0.28.0 is wrong except the omission — the engine change that lets a host install a WOFF 2
  decoder shipped correctly in `CupriFace`. If you are on v0.28.0 and want WOFF 2, take
  `CupriFace.Woff2` 0.28.1; the rest of the family can stay where it is.

- **The release job now refuses to publish an incomplete set.** Anything under `src/` that does not opt
  out with `IsPackable=false` must produce a nupkg, or the job fails naming the project. The list stays
  hand-written — it controls order and is the right place to make packaging deliberate — but falling
  behind the solution is now a build error instead of a quiet gap in a release.

## v0.28.0

The web font format everything actually emits now loads, and the two browser hosts are ranked
honestly.

**Nothing here changes what a correct app already rendered, and nothing asks anything of you.** If a
composition brings its own `.woff2` — which is what a font pipeline produces and what Google Fonts
serves — it has until now rendered in a *substitute face*, at different widths, with only the font
report saying so. Add **`CupriFace.Woff2`** and call `UseWoff2()` and it renders as designed. The
other half is documentation: `CupriFace.Web.NativeAot` is the recommended browser host, the Mono
host is its peer rather than the default, and the size difference everyone assumed exists does not.

### Added

- **A transparent window now says when the compositor painted it black** (#139, #210). On some
  Windows display paths a transparent framebuffer composites with every alpha-zero pixel opaque
  black: the app draws the right pixels, the GPU readback holds the right alpha, and the desktop
  shows a black rectangle with nothing in the process noticing. A transparent window now reads back
  its own screen rectangle once, shortly after the first frame, and reports if more than 15% of it is
  exactly black — naming the issue and pointing at `RunWithLayeredGpu`. Measured 28.22% on the
  reporting machine and 0.00% on a healthy one. **If your design really is a large field of pure
  black this is a false alarm:** set `CUPRIFACE_QUIET_TRANSPARENCY=1`. `CUPRIFACE_ALPHA_PROBE=1`
  prints the measurement whatever the verdict and logs it under `%TEMP%`. It is a detector, not a
  fix, and silence is not proof the compositor is healthy.

- **`CupriFace.Woff2` — WOFF 2 web fonts, as an optional package.** The format every font pipeline
  emits and Google Fonts serves. Reference the package and call `UseWoff2()`; after that a `.woff2`
  registers like a TTF, through `RegisterFont`, `LoadFont`/`LoadFonts`, an `@font-face` rule, or a
  face fetched at run time. Decoding happens at load, deliberately, so a font can arrive
  dynamically rather than being converted at build time.

  **Until now a WOFF 2 was refused and the text rendered in a substitute face** — different metrics,
  so different widths and wrapping, with only the font report saying why. The refusal message now
  names the package instead of naming the problem.

  **No new dependency, on any platform, and no native asset of ours.** The container and the
  `glyf`/`loca` transform are written from the W3C Recommendation (royalty-free commitments from
  Google for Brotli and Monotype for WOFF 2), so nothing third-party enters the tree. Brotli comes
  from `BrotliStream` in the BCL off the browser, and on the Mono wasm host from the runtime pack's
  own brotli archives, reached under dotnet/runtime's own module name — which needs no
  `NativeFileReference` and no build-file change, because `DeflateStream` already registers that
  module there.

  **Cost:** nothing unless you reference it. The published assembly is **24,341 bytes**, plus about
  1.2 KB of brotli linkage on wasm. Verified decoding in real Chromium on the Mono wasm host, and
  against the TTF it was made from on desktop: identical measured text width across five strings.

  **Not available on the NativeAOT-LLVM web host.** Its compiler pack ships zlib and no brotli
  archive at all, so there is nothing to reach. That host reports the limitation by name rather than
  substituting a face. Two other limits worth knowing: font **collections** (`ttcf`) are refused, and
  so is the optional `hmtx` transform, which some encoders emit — both by name, with what to do
  about it.

  The root cause is upstream and now has a proven fix: `System.IO.Compression.Brotli` has no
  `-browser` target framework, so browser-wasm gets a generated throw-everything assembly, and
  `dotnet.native` never linked the brotli archives it ships. Both halves are fixed and building on a
  fork; if that lands, this package's browser path becomes `BrotliStream` like everywhere else.

### Changed

- **`CupriFace.Web.NativeAot` is now the recommended browser host**, and `CupriFace.Web.Mono` is
  documented as the peer you fall back to rather than the default. **Nothing about either package
  changed** — no API, no behaviour, no build files — so no app needs to do anything. This is the
  positioning catching up with what was already true, plus two facts that were missing from it.

  **The download is the same size either way.** A clean publish of each measures **16.9 MB raw**;
  gzipped, 6.9 MB AOT against 7.0 MB interpreted. The old README printed a size for the AOT host
  and only "the whole engine" for the Mono one, which read as though compiling ahead of time cost
  payload. It does not. The case for AOT is latency alone — hover restyle **2.1 ms against
  16.2 ms** on the 940x720 showcase.

  **The AOT host does not build on every machine, and that is now stated where you choose.**
  `runtime.<rid>.Microsoft.DotNet.ILCompiler.LLVM` carries the pinned `10.0.0-rc.1.26357.1` for
  `win-x64`, `linux-x64` and `linux-arm64`; `osx-x64` and `win-arm64` stop at a March 2024 .NET 9
  alpha, and `osx-arm64` has never been published. On those machines the failure is at **restore**,
  before any CupriFace build file is read, so the error names a missing package rather than this
  choice. Both hosts cross-compile to `browser-wasm` — this constrains the build machine only, never
  the browsers or operating systems your published app reaches. If you are on a Mac or Windows-ARM:
  build the web app in CI or a container, or develop against `CupriFace.Web.Mono` and publish the
  recommended host from your pipeline. The API is identical, so the app is unchanged either way.

  Two places also still described the NativeAOT-LLVM host as a sibling "planned for speed" —
  `PACKAGE.md` and the release table CI generates. It has shipped since v0.22.0.

## v0.27.0

Three gaps that a designed composition falls into closed, and one silence ended.

A full-bleed overlay written the way everyone writes it now has a size; `letter-spacing` does
something; and inline `<svg>` draws, through a new optional **`CupriFace.Svg`** package. Nothing here
changes what a correct app already rendered — but **`letter-spacing` was being ignored, so any
composition that set it will now look as it was designed** rather than as it came out. Worth a glance
at anything with tracked headings or all-caps labels.

### Added

- **An absolutely positioned box pinned on opposite edges now takes the size between them (#200).**
  `position:absolute; top:0; right:0; bottom:0; left:0` — the canonical spelling of "fill your
  parent", twenty years older than `inset` — was accepted with no diagnostic and sized to nothing, so
  the full-bleed overlay, backdrop or end card it describes covered nothing at all. The composition
  still rendered, which left nothing to notice: in one reported case a closing card drew its text
  over the scene with no card behind it, and fixing that one declaration took the final frame from
  5.4% to 97.3% matching a browser.

  **`inset` is supported too**, mirroring one to four values the way every box shorthand does, and is
  no longer reported as an unknown property. It was 61% of one surveyed corpus, 273 of its 292 uses
  being exactly `inset: 0`.

  A declared `width`/`height` still wins over an opposite offset, as in CSS, and a single offset
  still positions without sizing — so nothing that was already laid out correctly moves.

- **`letter-spacing` is implemented (#202).** Tracking — negative on a large display heading so the
  letters close up, positive and wide on a small all-caps label. It was reported by `CF0050` and
  ignored, and it was **150 of 187 blocks** in one surveyed corpus: the most-used property the engine
  did not implement, ahead of inline SVG and 3D transforms.

  Unlike most gaps this one could not be worked around from outside — `word-spacing` is the wrong
  quantity, and per-character spans need measurement a caller does not have and would break shaping.

  Applied per grapheme **cluster**, so a ligature is spaced once and a combining mark is not pushed
  off the letter it belongs to; the run is shaped first and then re-positioned, so HarfBuzz's kerning
  survives. It inherits, like the other text properties, and it widens the box as well as the paint,
  so a tracked label reserves the room it needs. `normal` is zero.

  Text with no tracking takes the same code path it always did, pixel for pixel — that is pinned by a
  test, since the alternative was shifting every word in every document by a subpixel.

  **The Showcase's own section labels already set it**, so five of the twelve reference screenshots
  (and the README images that embed them) change here: those labels are now drawn as the design asked.

- **Inline `<svg>` is drawn, through the new optional `CupriFace.Svg` package (#203).** It used to lay
  out and stay empty — 32% of one surveyed corpus, and unlike the other gaps a whole sub-language
  rather than one declaration.

  ```csharp
  public override void Configure(CupriDocument doc) => doc.UseSvg();
  ```

  Shapes become **real vector paths**, sharp at any size and composing with the engine's transform,
  clip and opacity stack rather than being rasterised at layout size. An `<svg>` sizes like a
  replaced element: its own `width`/`height`, else its `viewBox`, with a stylesheet rule winning over
  both — the package writes nothing to the element's `style`.

  Supported: `<g>`, `<path>`, `<rect>`/`<circle>`/`<ellipse>`/`<line>`/`<polygon>`/`<polyline>`;
  `fill`, `stroke`, `stroke-width`, `fill-rule`, `opacity`, `fill-opacity`, `stroke-linecap`,
  `stroke-linejoin`, `stroke-dasharray`, `stroke-dashoffset`; `transform` composed down the tree;
  presentation attributes and inline `style` alike. That covers what the corpus used SVG for — logos,
  icons, a progress ring, diagram lines.

  Not supported, and listed with what each would cost in `src/CupriFace.Svg/SVG-SUPPORT.md`:
  gradients and other paint servers, `<use>`/`<defs>`, `<clipPath>`, `<mask>`, `<text>`, filters, and
  SMIL. **`fill="url(#…)"` draws nothing rather than guessing at black.**

  `CupriDoctor.Check` takes a **`configure:`** callback now, for this and any other optional package:
  without it the checker builds a document with none of them and reports their markup as undrawable.
  `CF0030` for `<svg>` names the package instead of saying SVG does not exist.

  No new dependency: the engine's own HTML parser already keeps the `<svg>` subtree, and Skia already
  parses the `d` grammar. Managed code only, no native assets.

### Fixed

- **Three kinds of declaration were accepted in silence and then painted nothing (#201).** A property
  the engine does not support says so with `CF0050`; these said nothing, which is the worst of the
  three outcomes — a document that reports nothing is indistinguishable from one that worked.

  - **3D transforms** (`rotateY`, `rotateX`, `rotate3d`, `translate3d`, `translateZ`, `scale3d`,
    `matrix3d`) and the 2D forms that were never implemented (`matrix`, `skew`, `skewX`, `skewY`) now
    report `CF0051`. This was the sharpest case: `transform` is one of the few properties that
    *animates*, so a composition could run a `rotateY` through a whole keyframe sequence with the
    timing, easing and stops all working while the element never turned. **Declarations inside
    `@keyframes` are checked too** — they never pass through the resolver's normal loop, so nothing
    had ever announced them.
  - **`backdrop-filter` outside the top layer.** It is not unsupported — a dialog or drawer really
    does frost what is behind it — so the report names the condition rather than the property, and
    stays quiet on the elements where it works.

  The 2D transforms that do work stay quiet, as does plain `filter`.

  One row of the report needed no change: `repeating-linear-gradient` was already reported, because
  the #188 fix made `CF0051` raise from the parsed declaration.

## v0.26.2

Two fixes, both of which made something disappear. A `border` with an `rgb()` colour stopped the
whole document building — so nothing rendered at all — and a hidden control was still a Tab stop that
ran its handler on Enter. Neither asks anything of you; upgrade and both stop happening.

### Fixed

- **`border: 2px solid rgb(1, 2, 3)` stopped the whole document building (#196).** Two defects
  stacked. The `border` shorthand split on spaces, tearing `rgb(1, 2, 3)` into `rgb(1,` + `2,` +
  `3)`; the colour parser then met that unterminated paren, computed a substring of length −5, and
  threw — so nothing rendered and nothing else about the composition could be inspected. It is what
  every CSS formatter emits, and it made 19% of one downstream corpus unrenderable.

  Both halves are fixed: the shorthand splits on top-level tokens (as `border-color` beside it
  already did, which is why the longhand worked), and `Colors.TryParse` now honours its contract and
  returns false instead of throwing — for `#gggggg` as well, which threw `FormatException` by the
  same reasoning and had not been reported.

  **The same negative-length bug was in two more places**, both reachable by forgetting a bracket in
  hand-written CSS, which is likelier than the reported shape: `calc(100% - 40px` and
  `minmax(10px, 1fr` also took the document down. A malformed value now costs that declaration, never
  the composition.

  Also fixed while here, because the report offered them as workarounds and neither worked as
  advertised: **`hsl()`/`hsla()` are now supported** (every form returned false, so a border took the
  advice and came out colourless — the quieter failure and the harder to find), and the modern
  space-separated `rgb(1 2 3)` / `rgb(1 2 3 / 0.5)` spellings parse.

  `CF0001` now names the declaration the resolver was applying when a build fails, and reports its
  line, rather than relaying a raw exception at line 0 that mentions neither CSS nor a colour.

- **A hidden control was a Tab stop, and Enter operated it (#195).** The focus walk collected
  focusable nodes without asking whether any could be seen, on the strength of a comment claiming
  `display:none` subtrees are absent from the render tree. They are not — `CupriDoctor` depends on
  exactly the opposite. So an element hidden by `display:none` (from a class or inline), by the
  `hidden` attribute, or by `aria-hidden="true"` still took a Tab stop and ran its click handler.

  Quiet in the worst way: nothing is drawn, so a person tabbing through a form sees the focus ring
  vanish for one press and come back, with no way to know what holds it. `aria-hidden` was the
  sharpest — announced as absent to assistive technology and simultaneously operable by keyboard.
  Hidden subtrees are skipped whole, so a hidden panel donates none of its buttons.

  **`visibility: hidden` deliberately still takes a stop.** That property is not implemented at all
  (CF0050 reports it and it is ignored), so such an element is fully painted — skipping it would make
  a control that is plainly on screen unreachable by keyboard, which is worse than the bug being
  fixed. It belongs with an implementation of the property, where paint and focus can agree, and
  there is a test pinning the reasoning so it is not rediscovered.

## v0.26.1

Two fixes, and **one of them asks something of you**: if you consume
`CupriFace.Android`, add `<UseMonoRuntime>false</UseMonoRuntime>` to your app's `.csproj`. The
package cannot set it in time for restore, and without it a build on a machine that has not already
cached the CoreCLR runtime packs fails with `NETSDK1112`. Details below.

### Fixed

- **An Android package consumer could not build on a clean machine (#191).** The CoreCLR pin lands
  correctly at build time (#172), but the property that decides which runtime the build *asks for*
  is not the one that decides which runtime packs restore *fetches* — NuGet evaluates your project
  with `ExcludeRestorePackageImports=true` during restore, so the package's `.props` is not imported
  then. Restore provisioned Mono's packs, the build asked for CoreCLR's, and the build failed with
  `NETSDK1112`. Measured on the package consumer: the same project resolves `UseMonoRuntime=false`
  at build time and `true` as restore sees it.

  **If you consume `CupriFace.Android`, add `<UseMonoRuntime>false</UseMonoRuntime>` to your app's
  `.csproj`.** A package cannot do this for you; a file that is not imported cannot contribute
  anything, and a forced restore evaluates the project the same way. Nothing changes on a machine
  that already has the packs cached — which is every machine that has built a CoreCLR Android app,
  and why this stayed invisible for weeks.

  What the package can do, and now does, is stop the failure being a mystery: when the pin came from
  the package and a required runtime pack is missing, the build reports **CUPRI0002** naming the one
  line to add, instead of an `NETSDK1112` that names a runtime pack and suggests a restore that will
  not help. The CI guard meant to catch this now builds a consumer from a cold package cache and
  checks both halves — that an unfixed consumer gets `CUPRI0002`, and that the fix it names actually
  works. It previously only asked what the property resolved to, without ever building, which is why
  it was green throughout.

- **`CF0051` reported an unsupported CSS function that the document never used (#188).** It was a
  substring search over the stylesheet and the markup, so it fired on a CSS comment explaining that
  the feature is deliberately avoided, on an HTML comment, and even on body copy that merely
  displayed the words. It could not be silenced except by not writing the name down — so a project
  could not document why it avoided a gap without failing its own lint, and any composition whose
  subject was CSS became unlintable.

  It is now raised from the declarations the resolver applied, which is where `CF0050` has always
  been raised from and why that check never had the problem: only a declaration can paint nothing.
  A gap used by many elements reports once rather than once per element, and one reached through
  `var()` is still found, because the hook reports resolved values.

  Widened in 0.25.1 by the fix that made the doctor read a document's own `<style>` — that part was
  right, but it fed the whole document to a matcher that only ever looked at text.

## v0.26.0

One feature, and it reaches across every host: an app can now accept a file dragged in from outside
its window — desktop **and** browser, through a single handler. Nothing here changes what an existing
app renders or breaks an existing call.

### Added

- **An app can accept a file dragged in from outside its window (#182)** — on the desktop *and* in a
  browser, through one handler:

  ```csharp
  doc.OnFileDrop(async e => {
      foreach (var f in e.Files)
          if (f.MediaType == "text/markdown") _model.Open(f.Name, await f.ReadTextAsync());
  });
  ```

  Mark the regions that take a drop with `cupri-drop` and `e.Target` is the nearest enclosing one, so
  "drop onto *this* column" is the hit test the engine already did. `e.Target` is null when the drop
  landed on nothing marked — an app that takes files anywhere just ignores it.

  **`DroppedFile` gives you metadata synchronously and bytes asynchronously**, and that split is the
  whole reason it travels. `Name`, `Size` and `MediaType` are all a browser `File` exposes without a
  round trip, so they are in hand and you can refuse something before reading it; the contents come
  from `ReadBytesAsync`/`ReadTextAsync`/`ToSourceAsync`, because a blob read is a promise and there is
  no synchronous form to offer. Dragging in a 4GB video costs nothing until someone wants it.

  `Path` is **desktop-only and null in a browser** — the web withholds it deliberately. Read it to
  remember a location; read the bytes for anything else, or you have written an app that works
  everywhere except the browser.

  **Check `IsDirectory` before reading.** Dragging a folder in is ordinary, a folder has no bytes,
  and both hosts report it up front rather than leaving you to find out by exception — the desktop
  asks the OS, the page asks `webkitGetAsEntry`. Every way a local read can fail then surfaces as
  `IOException`, the same type on every host.

  **The `:drop-over` highlight only appears in a browser.** A page reports drag-over continuously;
  GLFW hands over the paths on release and says nothing beforehand, and SDL2's `Dropbegin` arrives
  *with* the drop rather than before it. Drops land on the right element on every host — only the
  in-flight highlight differs, so design the zone to read as a target when idle. (Neither desktop
  platform puts coordinates in the drop event either; each host queries the live cursor instead.)

  `DropDriver` scripts the gesture — `Over`, `Leave`, `Drop`, `DropText`, `DropNamed` — for the same
  reason `TouchDriver` exists. It is not a simulation of the browser: a dropped file in a page really
  is bytes with a name. The Showcase's **Diagnostics** page has a live zone to drag a real file onto,
  which is the only way to exercise the half no headless test can reach.

  **Large files are streamed, not held.** `ReadBytesAsync` materialises everything and is capped at
  `DroppedFile.MaxReadBytes` (128 MiB by default, raisable), because on wasm32 the whole process
  shares one 4 GiB address space and an unbounded read of whatever was dragged in does not throw — it
  ends the tab. Over the cap you get an `IOException` pointing at the alternative:

  ```csharp
  await using var stream = await f.OpenReadAsync();
  var hash = await SHA256.HashDataAsync(stream);      // a 4 GiB file, a 64 KiB buffer
  ```

  `OpenReadAsync` is a `FileStream` on desktop and `blob.slice()` chunks in a browser, seekable on
  both, so a header-and-trailer read costs two chunks rather than the file. It is **async-only** —
  a synchronous `Read` throws rather than deadlocking the page's single thread against the promise
  that would feed it. Past ~2 GiB `ReadBytesAsync` refuses whatever the cap, since no `byte[]` can
  hold that on any platform; streaming has no ceiling.

  Dragging *out* of the window is not included: that needs a platform drag source and a data promise,
  and is a much larger thing than accepting a drop.

- `CupriSource.Bytes(origin, content)` — in-memory bytes labelled with where they came from, carrying
  `LocalFile` trust. What a dropped file becomes, and what a browser blob needs since it has no path
  to describe it by.

## v0.25.1

Five silent ones. **Two of these change what an existing app renders**, because both were producing
the wrong thing before:

- if you set `line-height` in `px`, your text is no longer several times further down than you asked
  for — check any layout that was built around the old behaviour;
- your `@keyframes` animations now ease the way they were written, instead of always running linearly.

### Fixed

- **A CSS comment inside `@keyframes` silently corrupted the animation.** The keyframes parser read
  the RAW stylesheet while every other parser got a copy with the comments stripped, so a
  `/* comment */` between two stops was swallowed into the next stop's selector — `"/* one */ 60%"`
  parses as no percentage — and that stop was dropped. What remained was then interpolated across and
  **extrapolated past**: with two comments a bar declared to finish at 545px settled at 714px and
  held there. No exception, no diagnostic, a clean doctor report, and a smooth animation to a wrong
  number. Comments are legal anywhere, and the stops are exactly where an author wants them.

  Also, nothing is extrapolated beyond the first or last keyframe any more, however that is reached.

- **An animation's timing function was parsed and thrown away.** Every keyword was matched and
  discarded, so `ease-out` and `linear` produced identical values at every sample and every animation
  ran linearly. Noticed while isolating the comment bug. The curve machinery already existed for
  transitions; animations simply never asked for it. Both the shorthand and
  `animation-timing-function` are honoured now, and an unreadable one is reported rather than ignored.

- **A `line-height` in px produced a line box font-size/16 times too tall.** A length was divided by
  a hardcoded 16 to fake a ratio — "refined once font-size is known", and nothing refined it. At 48px
  the box came out three times the height asked for; at 16px it was exactly right, which is why it
  looked like a fixed factor. The glyph sits at the bottom of that box, so text landed BELOW its own
  container and everything after it was pushed down the page. **`em` and `%` were not recognised at
  all** and fell back to the default with no diagnostic.

  A length is kept as a length now and inherits as one; `em` and `%` are the ratio they describe; a
  unit the parser does not understand is REPORTED (CF0050) rather than silently replaced with a
  number. The symptom used to appear nowhere near the cause — "the last few elements of my layout
  have vanished off the frame" — and it made a no-JavaScript odometer, a digit column sliding inside
  `overflow:hidden`, impossible to build. There is a test for that shape now.

- **`CupriDoctor` returned findings belonging to other documents.** The sink an ignored CSS property
  was announced through was one field for the whole PROCESS, so a check running alongside anything
  else got whatever happened to be in it. Two checks at once traded findings — the document that
  produced one was as likely to lose it as another was to gain it — and, worse, merely RENDERING a
  document on another thread planted its warnings in a check of a different one. 115 of 120 checks
  of a clean document came back carrying a renderer's warning.

  There was no way around it from outside either: locking every `Check` does not help when the other
  thread is not calling `Check`. The sinks are per-thread now, which is the right scope because a
  document is worked on by one thread; a renderer on another has no hook set and announces nothing.

- **`CupriDoctor.Check(html, null)` silently skipped every CSS check.** A null stylesheet was read as
  "do not look at CSS" rather than "there is no external stylesheet", and it took the document's own
  `<style>` block with it — so a document that keeps its rules where nearly every document keeps them
  reported no problems found. `null` is the obvious argument, and the signature (`string? css`)
  invites it. `null` and `""` now mean the same thing, and a finding is located by looking in the
  markup as well as the stylesheet, since an inline block lives in the first.

## v0.25.0

### Added

- **Scrollbars have a track, and the whole of it is live.** The bar was five pixels wide and the
  only thing you could press was the thumb; the empty space above and below it did nothing at all.
  There is now a wider track column behind it — invisible until the pointer is in it, and then
  visible, with the thumb fattening to fill it.

  A press anywhere in that column acts: on the thumb it drags, above or below it it pages by a
  visible height less an overlap, the way desktop scrollbars have always paged. The press never
  reaches the content behind the column, and a drag survives the pointer leaving it.

  The painter and the hit-test now read one geometry (`CupriFace.Interaction.Scrollbar`, public, so
  an app can reserve a gutter of the right width). They used to work it out separately and had
  already drifted: the hit-test padded the thumb by six pixels on one side and eight on the other to
  make a five-pixel bar catchable, so what you could grab was not where it was drawn.

- **`TouchDriver`: touch you can script, the way `DispatchClick` scripts a mouse.** The gesture
  recogniser was always headless and deterministic; driving it was not. A test had to invent a
  monotonic clock, know the slop radius, know that a long press only fires when the host ticks its
  deadline, and know that momentum comes from the velocity of the last 100 ms before the finger
  lifts. Each is easy to get wrong, and a gesture built wrong does nothing — which reads as a bug in
  whatever was under test.

  One call per gesture now: `Tap`, `DoubleTap`, `TripleTap`, `LongPress`, `Swipe`, `Fling`, `Pinch`,
  `Cancel`, plus `Advance` to let scripted time pass. The clock is owned, so nothing sleeps and the
  same script produces the same events on any machine. `Swipe` ends still and `Fling` ends moving,
  which is the distinction momentum actually turns on. `TouchOptions` moves the thresholds for a
  boundary test, and `Input` exposes the recogniser for anything the verbs do not cover.

  Documented in CLAUDE.md beside the mouse and keyboard verbs, where an agent looking for "how do I
  drive this" reads — it said nothing about touch before, so the honest conclusion from reading it
  was that touch could not be simulated at all.

- **`float-label` on `<cupri-textfield>`: the placeholder becomes the label.** A labelled field costs
  two lines, a label above and a box below; a placeholder-only field costs one and then forgets what
  it was for the moment you type into it. This costs one. The prompt sits where the value will go
  while the field is empty and rises to a smaller line inside the box once there is a value to label.

  **Until someone types, it is a plain field — pixel for pixel**, focused or not, asserted by
  subtraction rather than by eye. Same height, same border, prompt and caret on the same line. The
  box is never touched, so the value, the caret and everything below sit exactly where a plain field
  puts them in both states: a mixed column lines up throughout, and typing the first character moves
  nothing but the label. The risen label lives in the headroom the top padding already provides,
  which is why it is as small as it is. With no `placeholder` the attribute does nothing rather than
  reserving a row for an empty label. Single-line fields only: a `cupri-textarea` scrolls its own
  content and a label pinned inside it would scroll away with the text.

  Risen, the label sits **on** the field's top border with a pill of the field's own surface colour
  notching the line it crosses. Getting it out there meant the field could no longer be the thing
  that clips its own text, so **the engine now scrolls whatever clips a single-line field's text
  rather than assuming that is the field** (`ClipOwner`). For every existing field those are the
  same element and nothing changes; it lets a component put a clip closer in, which is what keeps a
  long value inside the box while the label hangs over the border.

  It is also better *named* than a plain placeholder. The label carries the placeholder class, so the
  accessibility tree keeps it out of the field's value and uses it as the field's name in **both**
  states — an ordinary placeholder is only rendered while the field is empty.

- **Borders differ per side.** `border-left` / `-right` / `-top` / `-bottom`, the `border-*-width`
  and `border-*-color` longhands, and the one-to-four-value forms of `border-width` and
  `border-color` all resolve now. Width and colour are per edge; **`border-style` stays whole-box**,
  so a dashed left beside a solid top is not expressible and the last style parsed wins.

  Both halves used to fail, and differently. `border-left: 3px solid #fbbf24` was not in the
  property switch at all, so it was discarded and CF0050 said so. `border-width: 1px 0 0 0` **was**
  in the switch, and handed the whole string to the single-length parser, which failed and fell back
  to zero — so the box lost its border and nothing reported anything, because the property name was
  known.

### Changed

- **Components look slightly different, because their own stylesheets finally apply.** Tabs, the
  accordion, table rows, the number field's stepper and the Markdown blockquote have always carried
  per-side border declarations that were silently thrown away. They paint now: the tab strip gets its
  rail and the active tab its copper underline, accordion items and table rows get separators, the
  stepper gets its divider. Nothing was restyled — the declarations were already there. Borders take
  space, so content below them shifts down by one or two pixels.

  **If you relied on one of those declarations doing nothing, it no longer does.** A border occupies
  width: a 1px divider on one cell of a flex row makes that cell a pixel wider than its neighbours.
  Where a divider must not change layout, use `box-shadow: inset -1px 0 0 …`, which is what the
  resizable table's column divider now does so its header cells stay aligned with the body.

### Fixed

- **Pages that used inline `<code>` chips were painting five percent wrong, and nobody could see
  why.** A chip lays out as a 0x0 box with padding, which gives it a negative content height — so
  "content taller than the box" was arithmetically true of an element with nothing in it, and the
  scrollbar code took it for a scroll container. Its thumb height then divided by a zero content
  height and came out **infinite**, and its position multiplied zero by that infinity and came out
  **NaN**.

  No bar was ever visible, because a rectangle at NaN is nowhere. What it did instead was disturb
  what was composited after it: the Showcase's gradient swatches, further down the same page,
  painted visibly washed out. Three pages were affected. It was found by differencing screenshots
  over an unrelated change, and there is now a test that asserts no frame contains non-finite
  geometry at all — run against real Showcase pages, because the page that had the bug is not one
  anybody would have thought to check.

- **A carousel could not be moved at all with an ordinary mouse.** It scrolls sideways and only
  sideways, and both ways of reaching that axis needed particular hardware or a hand: a horizontal
  wheel, or a finger. A plain wheel has no horizontal component and a scroll box is not a drag
  surface, so on a desktop there was no way to move it — the component read as broken while every
  part of it worked.

  Two fixes. **A wheel over a scroller that can only move sideways now moves it sideways**, which is
  what browsers do, and chains outward at its end exactly as the vertical axis already did. And a
  scroll box can opt into being pushed by hand with **`data-drag-scroll`**, which `cupri-carousel`
  sets on its viewport.

- **Pasting no longer mangles every non-ASCII character on the GLFW desktop window.** GLFW's
  clipboard is UTF-8 and Silk's binding for it decoded those bytes as the ANSI code page, so
  `a—b€ü` arrived as `aâ€”bâ‚¬Ã¼` — and copying OUT wrote the same mangling back for whatever read
  it next. The entry points are called directly and marshalled as UTF-8 now, which is what the SDL
  software window already did. Measured both ways: the raw bytes round-trip exactly, emoji included.

- **A held key repeats on the GLFW desktop window.** Holding Backspace deleted one character and
  stopped; so did holding an arrow. Silk's GLFW input backend raises KeyDown for a press and has no
  case for a repeat, so GLFW's own repeats were dropped — while TYPING repeated fine, because the
  character callback does fire on repeat, which made a field feel broken rather than unfinished.
  450 ms, then about 30 a second, and a stall does not come back as a burst. Tab and Escape stay
  one-shot on **both** desktop windows now: a held Tab flew through the focus ring on the SDL one.

- **↑/↓ move the caret in a multi-line field.** They did nothing at all: the focus-movement branch
  runs only when no field is focused, so the arrows reached the insert case, found no text and
  stopped. A textarea could not be walked vertically by keyboard. They move a VISUAL row now (a soft
  wrap counts, as in a browser) and keep the caret's column across a run of them.

- **Home/End are scoped to the line in a multi-line field.** They jumped to the start and end of the
  whole buffer, so Home in a long note went to the top of it and Shift+Home selected everything above
  the caret. A single-line field still takes Home/End to the whole value, which is what `<input>` does.

- **Backspace deletes a character, not a code point.** `é` written as `e` plus a combining acute took
  two presses and left a bare `e` after the first, which reads as a keystroke that did not work. One
  Backspace now takes a whole grapheme — a combining accent, an emoji, a family emoji joined by
  zero-width joiners. Delete does the same forwards.

- **Text from outside is cleaned on the way in.** A paste from a PDF, a spreadsheet or a terminal
  carried its control characters straight into the model: a NUL or a vertical tab became part of the
  app's data. Those are stripped now, tabs and newlines are kept, and every flavour of line break
  (CRLF, a lone CR, U+2028/U+2029) normalises to `\n`. The same applies to text pushed in by a
  platform editor — the browser's real `<textarea>`, Android's input connection — where a paste never
  reaches the keystroke path at all.

- **`CupriFace.Android`'s CoreCLR pin now actually reaches apps that consume the package.** It
  never has. The pin sat in the package's `buildTransitive/*.targets`, guarded on the property
  being unset — and NuGet imports a package's `.targets` long after the Android workload has
  already defaulted `UseMonoRuntime` to `true`, so the guard could never be true. Right shape,
  wrong file. **Every consuming app shipped Mono and died in `OnCreate` before its first frame**,
  which is the exact crash the pin exists to prevent. Moving the same one line to a
  `buildTransitive/*.props` fixes it: from there the Android SDK's own "only if unset" condition
  correctly declines to overwrite it.

  Nothing in this repository could have caught it. Every Android app here sets `UseMonoRuntime` in
  its own csproj, because buildTransitive does not cross a `ProjectReference` edge, so the
  package's build contribution had never been exercised by a single build in the tree that produces
  it. `tests/PackageConsumer` is now a CI gate that consumes the package the way an outside app
  does and asks MSBuild which runtime it resolved to.

  **If you carry a hand-written `UseMonoRuntime=false` in your Android csproj, you can delete it.**
  Keeping it is harmless. And an app that opts back INTO Mono now fails the build with
  **CUPRI0001**, naming the cause, instead of producing an APK that crashes on a device; set
  `CupriFaceAllowMonoRuntime=true` if you want to build it anyway.

- **The `XA1040` warning now says who caused it.** Choosing CoreCLR makes the Android SDK warn that
  the runtime is "an experimental feature and not yet suitable for production use" — accurate, and
  completely silent about the fact that this package forced the choice. A consumer got a production-
  readiness warning in a build they did not configure, with nothing connecting it to CupriFace.
  The build now prints the reason next to it, and `PACKAGE.md` states the trade in full: XA1040
  fires for **any** non-Mono runtime (NativeAOT included), so Mono is the only runtime it stays
  quiet about and the only one that crashes — there is no setting that is both quiet and working.
  It clears when CoreCLR on Android stops being experimental, which is a *different* upstream event
  from Mono's defect being fixed. `CupriFaceQuietRuntimeNote=true` silences the note,
  `<NoWarn>XA1040</NoWarn>` the warning. CUPRI0001 says the same thing from the other direction.

- **The Showcase's Markdown page can be opened by name again.** `--section markdown` silently landed
  on Inputs, and an internal link naming it did nothing, because the set of routable section ids was
  a hand-written copy of the sidebar and the Markdown page had been added to one and not the other.
  Neither failure reported anything: you got the default page and assumed you had mistyped the id.
  The ids are read out of the sidebar markup now, so the two cannot drift, and a test walks every
  page the sidebar offers and opens each by name.
## v0.24.1

### Added

- **Author-owned wheel surfaces and middle-button pointer capture.** `CupriDocument.OnWheel`
  offers wheel input to opted-in elements before ordinary scrolling, and
  `DispatchMiddlePointer` identifies middle-button gestures through `MultiPointerEvent.IsMiddleButton`.
  Both desktop backends now forward the middle button, so canvas-style apps can implement
  cursor-anchored wheel zoom and grab-to-pan without host-specific input code.

### Fixed

- **A grid row is as tall as its items' margin box.** It was sized from their border boxes while the
  margin was still applied to the item's position, so an item with a vertical margin overflowed its
  row — and the grid — by exactly that margin, eating whatever padding sat below. Reported from the
  colour picker, whose neutral ramp is the last row of the same grid and is set apart by a 9px top
  margin: the popup declares 10px of padding and 1px of it survived under the greys. A stretched
  item now also leaves room for its own margins instead of overflowing its cell by them. Every
  Showcase page renders pixel-identical, so this reaches only grids whose items carry margins.

- **`CF0060` no longer accuses correct markup when a `data-repeat` is nested inside another (#160).**
  Repeat scopes were collected by resolving every `data-repeat` name against the ROOT model type
  alone, so a collection living on an *item* type — a per-row detail panel, an options group, a
  thread — resolved to nothing, its element type never entered scope, and every `{{path}}` inside it
  was reported as naming nothing. At `Severity.Error`, which says "this will not appear on screen",
  against markup that renders perfectly. Scopes now resolve to a fixed point: each repeat name is
  tried against every type already in scope until a pass adds nothing, which is what the docstring
  already claimed ("retried against the element type of every repeat collection in the document").
  Bounded by the number of distinct row types, and a self-referential row type terminates. Measured
  on the app that reported it: **3 errors before, 0 after**, with its 5 warnings unchanged.

- **`border-radius` takes a percentage, and every corner takes its own value (#162, #163).** Both
  were parsed by handing the whole declaration to a single-number parser, which failed and fell back
  to zero — so `border-radius: 50%`, the standard circular avatar, painted a **square**, and
  `border-radius: 14px 14px 0 0` painted **no rounding at all** rather than rounding the top. The
  second is the worse failure: the author asked for some rounding and got none, with the
  single-value control right beside it working, which makes the cause look like anything but the
  value. The shorthand now expands the usual way (one value every corner, two TL/BR then TR/BL,
  three adding the bottom left, four clockwise), takes the `A / B` two-axis form, and the four
  `border-*-radius` longhands work. A percentage resolves against the box at paint time —
  horizontally against its width and vertically against its height — so `50%` on a rectangle is the
  **ellipse** CSS says it is rather than a circle. Hit testing follows the painted shape per corner:
  a box rounded only at the top still takes a click at its square bottom corner.

  Four things in this repository had been asking for this and silently not getting it: the bar
  chart's bars (`5px 5px 0 0`), the line chart's dots and the Styling page's colour swatches
  (`50%`), and the bottom sheet (`18px 18px 0 0`). They render as their stylesheets always asked.
  The committed screenshots predate that and are correspondingly stale; regenerating them is a
  separate pass, because this machine's fonts would drift every image in the set.

- **`align-items` works on a column flex container (#161).** Centring a heading in a column — the
  most common flex idiom there is — did nothing. A column's cross axis is the WIDTH, and an auto
  width on a block fills its container, so the item was already the full width, there was no free
  space to centre it in, and its text simply sat at the left. An item with an explicit width centred
  correctly, which made it look like an alignment bug rather than a sizing one. An unstretched item
  now shrinks to its content first, exactly as an auto width already did on the main axis of a row,
  and `align-items` then has something to move. `stretch` — the default — still fills the container.
  Worth knowing if you relied on the old behaviour: `align-items: flex-start` was **also** stretching
  the item and only looked right, so a flex-start item with a background now hugs its text.

## v0.24.0

### Added

- **`PresentInfo.Adaptive(w, h, designW, designH)` — spends surplus, never crushes (#153).** Use it
  instead of `Hybrid` when a layout has a DESKTOP design size and also has to meet a phone. Hybrid
  scales down as readily as up, and the logical viewport is `window / scale`, so below the design
  size the viewport comes out **wider** than the design: a 1280-wide design on a 412dp phone lays
  out at 1280 logical and paints at 0.32x, which is 14px text at about 4.5dp. Worse, the layout has
  no way to answer — `@media (max-width: …)` is evaluated against that logical width, so no
  breakpoint below the design width can ever match, on any device. `Adaptive` is Hybrid above the
  design size and `Responsive` below it, which hands the phone back its own width. Measured against
  the Showcase at 393x771: under Hybrid the sidebar cannot become its icon rail; under Adaptive it
  does. Nothing else changes, and `Hybrid`'s own behaviour is untouched — but its documentation now
  says which way it scales, because the old wording ("on a phone that usually means fill the width,
  scroll the length") described the opposite of what it does with a desktop design size.

- **`doc.ViewportWidth` / `doc.ViewportHeight` — the size the document was laid out in (#155).**
  Post-`Zoom`, so it is the size `@media` was evaluated against and `vw`/`vh` resolved to: an app
  comparing the host's logical width to its own breakpoints instead disagrees with the cascade the
  moment zoom is not 1, and the disagreement is invisible until someone zooms. Zero until the first
  layout. What it is for: a responsive control with three states (auto, forced open, forced closed),
  which is the minimum a collapsible sidebar needs, because a two-state flag cannot override a media
  rule in both directions — such a toggle means "the opposite of what I can currently SEE". The
  engine's own Showcase had been shadowing the width from `Present()` every frame to answer that,
  and now reads it from the document (which also fixes the shadow being the pre-zoom width).

- **`CF0072` — CupriDoctor sees horizontal overflow (#154).** It was vertical only, which left the
  exact failure mode of a desktop layout on a phone undetectable: fixed columns adding up to more
  than the viewport simply run off the side, with nothing on screen to say the missing part exists.
  `CupriDoctor.Check(html, css, width: 412, height: 915, model: model)` is now "does this survive a
  phone" as a single CI assertion.

  Two things make it quiet enough to leave on. It has no pinned-width requirement, because width is
  not height — a block box's `auto` width is filled from its parent rather than grown from its
  content, so the overflowing box is usually one that was never given a width at all, and requiring
  a definite width would have missed every real instance. And it reports only overflow that reaches
  an edge that LOSES content: the viewport, or an ancestor with `overflow:hidden`. An
  `overflow:scroll` ancestor exempts everything inside it, because the content can be dragged to.
  Measured on the Showcase: the geometric rule alone reported two harmless cases at the design size,
  and this one reports none at either the design size or a phone's — which is now a gate. Only the
  OUTERMOST box that runs off the edge is reported, because everything inside one is off the edge
  too: a chrome of three fixed columns holding an over-wide card produced three findings for one
  visual failure before that rule, and fixing the first is what decides whether the others were ever
  real.

- **`<cupri-virtual height="auto">` takes its height from layout (#152).** A virtual list could only
  be sized by its `height` attribute, which the component wrote as an **inline** style — beating
  every stylesheet rule, `@media` rule and flex rule there is. So a virtual list could never fill
  the space its chrome leaves, and an app whose main surface IS the list had to compute the height
  itself and push it through the view model on every resize, which is re-implementing layout outside
  the engine.

  The trap underneath it was worse than the limitation. The author's own `style` is appended AFTER
  the component's, so `<cupri-virtual height="300" style="height:100%">` genuinely wins the paint —
  but the binder windows off the ATTRIBUTE, so the list paints full height and materialises 300px of
  rows. Measured: a list laid out at 940px with `height="300"` leaves a **340px blank strip** at the
  bottom of the viewport once it is scrolled. It looks perfectly finished until someone scrolls it.

  With `height="auto"` — **or no `height` at all, which now means the same thing** — no inline height
  is written, so the box belongs to the cascade, and the binder windows off the height the last
  layout measured. That is the same bind-before-layout route the measured row pitches already take,
  capped at the document's own viewport so an unconstrained list cannot grow itself a frame at a
  time. A NUMBER still becomes an inline height and still beats every stylesheet rule: naming one is
  how an author says "this size, and I mean it". The Showcase's list now takes its 224px from the
  stylesheet, rendering pixel for pixel what it did.

  **Upgrading.** A list that names a numeric `height` is unaffected. A list with NO `height`
  attribute still comes out 300px and still scrolls, because that default moved from an inline style
  into the component's own stylesheet — so the only change is that your CSS, a `@media` rule or a
  flex parent can now override it, where previously nothing could. If a list of yours was relying on
  a stylesheet rule being ignored, it will now be obeyed. (The default did not become CSS `auto`:
  that was measured and rejected, because a scroller with no constraint grows to its whole content
  and a bare 2,000-row list came out 80,000px tall with nothing to scroll — worse than the arbitrary
  number it replaced.)

- **A text field on the web is now a real `<input>`, so the browser's own editor works on it (#133).**
  The canvas had one hidden textarea following the caret: typing and IME worked, nothing else did.
  A screen reader saw a `role="textbox"` it could not edit, and a password manager saw no field at
  all — `AutofillHint` was carried by the engine and unused by the web. Every leaf text field in the
  accessibility overlay is now a transparent `<input>` (or `<textarea>` when multiline) positioned
  over the painted field, carrying its kind, `placeholder`, `inputmode`, `enterkeyhint` and the
  author's `autocomplete`. While one holds focus the **browser owns the text, the selection, the IME
  and its own undo**, and reports them through `CupriDocument.SetEditText(text, selStart, selEnd)` —
  a new seam that edits the permissive buffer exactly as typing does, so a value that is invalid
  mid-edit is still not clamped under the cursor. The engine keeps the keys that are not editing:
  Tab, Escape, Enter (so "Enter sends, Shift+Enter starts a new line" still holds), a combobox's
  arrows, and app chords. A value the engine rewrites — a clamp, a reformat, a picked suggestion —
  replaces what the browser holds and restores the caret the engine reports. Nothing to do in an
  app. There is no change on any other host.

  **A password is never published.** A masked field's plaintext stays out of the DOM, as it stays
  out of every other bridge: its `<input type="password">` is a FILL TARGET, carrying the author's
  `autocomplete` so a manager can find and fill it, and a fill arrives through the binding the way
  any autofill does. The engine goes on owning the typing for a masked field. So filling works and
  saving a newly typed password does not.

- **A text field keeps its accessible name once there is text in it** — on every bridge, not just
  the web. A component may keep the author's attributes on the custom element, and `<cupri-password>`
  does: its inner `role="textbox"` carried neither the label nor the placeholder, and the
  placeholder is only rendered while the field is empty. So a password field became nameless the
  moment someone typed into it, and a screen reader announced it as "edit". The name now falls back
  to what the author wrote on the component — and to nothing else: a control inside a labelled group
  stays nameless rather than borrowing a name that reads as true.

- **The web host's accessibility mirror is now a bridge (#133).** A screen reader could read the
  canvas and not use it: activating the mirror's "Dark mode" switch left the model unchanged, the
  mirror had no geometry (a 1×1 clipped div), and focus was never announced. The mirror is now a
  transparent overlay positioned over the canvas — every node at its control's bounds, carrying
  `data-path` and `tabindex="-1"` — so an AT gets hit-testing, a focus ring and touch exploration,
  a `click` dispatched to a node runs `AccessibilityActivate(path)` (the same entry point the four
  native bridges use), focus arriving on a node runs `AccessibilityFocus(path)`, and DOM focus
  follows the engine's so a focus change is announced the way UIA's focus-changed event is. Both
  web hosts: three new exports each (`A11yActivate` / `A11yFocus` / `A11ySetValue`), published for
  automation as `__cupri.a11yAct`. The overlay is `pointer-events:none`, so a real pointer still
  reaches the canvas, and republishes patch the live DOM keyed by `data-path` rather than replacing
  `innerHTML`, which would tear focus off the node holding it on every settled frame. Nothing to do
  in an app. `BuildAriaHtml` takes an optional `presentScale` so the overlay scales with the
  canvas; `AriaHtml.Serialize` takes the same. Text fields were left on the hidden keyboard textarea
  by this change and are handled by the real-`<input>` entry above, which shipped in the same
  release. Gated in `tests/WebTouchGate/A11yTests.cs` against Chromium's accessibility tree.

  Three engine fixes the gate forced, each of them measured rather than reasoned:
  - **The web host published the mirror only on frames whose pixels changed.** The frame after an
    animation ends is usually identical to the last animated one, because the transition already
    painted its end state — and that settled frame is the one the mirror is published on. A
    dark-mode toggle animated its theme change, the publish was throttled through the animation,
    and the settled frame returned on "identical" before reaching it: the switch flipped, the
    mirror never said so. Only the blit is gated on damage now; the mirror, IME placement and
    underlay sync are not.
  - **Focus on a roleless clickable row is announced on the control inside it.** A row with a click
    handler wrapping the switch it toggles (the Showcase's "Dark mode" row) is the Tab stop, and
    it has no role, so no bridge — web or native — had anything to announce when Tab landed there.
    The tree now reports focus on the first control inside such a row.
  - **A control that is not itself a Tab stop can still be focused by path**, and a click on it
    continues the Tab order from the stop that owns it. `AccessibilityFocus` on the switch above
    was refused, because the switch sits inside the row and `Focusables` counts a control once, at
    the outermost; the lookup now climbs to that stop. The same lookup runs after a mouse click,
    which used to reset the Tab order to the top of the document after clicking a nested control.

- **`doc.Settle(width, height, timeout?)` — render until the next frame is complete.** Returns false
  on timeout rather than handing back a frame with holes in it. It is a loop, not a flag, for two
  measured reasons: a remote image is not fetched until a layout asks for it, so **`IsLoaded` is
  `true` before the first render because nothing has *started*** — a caller polling it to decide the
  first frame is ready captures the frame without the image — and an image that arrives can change
  the layout enough to pull a further image into view, so the condition is "a whole render left
  nothing pending". `@font-face` needs no waiting; those sources resolve synchronously inside
  layout. `tools/Screenshots` now uses it, and **skips a capture that did not settle** rather than
  overwriting a committed image with an incomplete one, exiting non-zero so CI cannot publish a set
  with holes quietly.

### Fixed

- **A screen reader gets the web host's accessibility tree without anyone clicking first.** The ARIA
  mirror was published only on a settled frame, and the frame after the last animated one was never
  painted — so on a page that animates from load the mirror stayed empty until the first input.
  Measured: zero nodes 20 s after boot, 45 nodes 109 ms after a click. It now publishes on the
  settled frame and once a second while animating.

- **The mirror carries what the tree carries.** Scrolled-away content is `aria-hidden` (the desktop
  bridge already reported `IsOffscreen`), a field's text content is its value rather than its name,
  and `data-automation-id` is emitted. The `tabindex` attributes are gone: the engine owns Tab and
  stops the browser's default, so a tab stop in the mirror was unreachable — measured — and said
  otherwise. **It is still read-only**: an AT can read a control but not operate it, and it has no
  geometry. That is the next piece of work: #133.

- **An empty field no longer reports its placeholder as its value — on every bridge.** The tree took
  a field's value from its rendered text, and an empty field renders its placeholder in the same box;
  UIA's `IValueProvider.Value` was wrong in the same way, so this was found on the web and fixed for
  all five. The mirror-image fault is fixed too: a field's **name** was its typed text (a picker's,
  the date it held), which told a screen reader nothing about what the control was for. A field is
  now named by `aria-label`, else its placeholder, else nothing — **so label your fields**: a
  `cupri-number` or a picker with neither is nameless, and the gates say so.

- **The pagination arrows have names** ("Previous page", "Next page"), from the component. Two
  nameless buttons on every page that used it, on every bridge.

### Gates
- **The web host has an accessibility gate** (`tests/WebTouchGate/A11yTests.cs`), the first of the
  five bridges' gates to be missing. It asserts through Chromium's own accessibility tree — the tree a
  screen reader reads — with no prior input: the mirror is populated on arrival, controls resolve by
  role and name, every interactive node has a name, fields read values not placeholders, offscreen
  content is hidden, and Tab stays with the engine.

## v0.23.0

### Added

- **The SDL window can own a real GL context: `CUPRIFACE_SDL_GL=1`.** GPU rendering and touch in one
  window, which neither existing path could offer — the GLFW window has the GPU but no touch API,
  the SDL window had touch but rasterised on the CPU. This draws straight into the window's
  framebuffer and swaps: no readback, no hidden window, no new dependency. GPU surface producers run
  on it unchanged (the Showcase 3D page brought its shared-GPU lane up on the SDL context). Opt-in
  for now; `CUPRIFACE_SOFTWARE=1` still wins a tie. Choosing it automatically on touchscreen machines
  is a policy decision not yet made. Known gap: on a scaled Wayland desktop the drawable is larger
  than the window and that ratio is not yet folded into D — the startup line says so when it happens.

- **Touch adjustment: a finger that lands beside a control presses it.** `DispatchTap` is a click
  from a finger; within `TouchAdjustRadius` (12 logical px by default, 0 to disable) it moves the
  tap onto the nearest interactive element — to the nearest point inside its box, so a slider edge
  stays an edge. A tap already on a control is never moved, a disabled control never attracts one,
  and the snap is verified by a real hit test so nothing under an overlay can be reached through
  it. Fingers only: the mouse keeps `DispatchClick` and means what it points at. Wired on the
  desktop, Android and web hosts. Reported from a Steam Deck as touch being "a bit too accurate",
  which is what a 1 px pointer feels like under a 9 mm fingertip.

### Fixed

- **Desktop builds deliver touch (#143).** The SDL window handles `SDL_FINGER*`: each finger gets a
  pointer id of its own from 1 (the mouse keeps 0), coordinates are scaled from SDL's normalised
  0..1 into the same space the mouse arrives in, and mouse events SDL manufactures from touch are
  dropped — every tap arrived twice before. Measured on a Steam Deck. The GLFW window is untouched
  because GLFW has no touch API; X11 emulates a mouse from touch and Wayland does not, which is why
  the same build looked fine in a desktop session and was inert in Game Mode. Reaching the SDL
  window on a machine with working GL needs `CUPRIFACE_SOFTWARE=1` or `CUPRIFACE_SDL_GL=1`.
- **Taps no longer accumulate phantom fingers.** An uncaptured lift was routed past the engine, and
  the page-zoom tracker only forgets a finger when it sees its Up — so two taps looked like two
  fingers and the next drag became a pinch against a meaningless baseline ("any kind of drag
  massively zooms in"). Every pointer phase now goes through `DispatchPointer`. It was never
  touch-only: a mouse click left pointer 0 on the books the same way.
- **A hovering mouse is not a finger.** The fix above exposed its mirror image on the Steam Deck:
  routing every mouse Move through the pointer path registered the trackpad cursor — which never
  lifts, because a hover has no Up — as a permanent finger on the page. The first real finger then
  arrived as the second of a pair, its Down was consumed as a pinch, and no tap reached a click
  while every drag zoomed. The engine now ignores a Move for a pointer it never saw go Down. This is
  in `CupriDocument`, so every host gets it.
- **`CupriDoctor` no longer accuses working markup (#145).** Reproduced against the reporter's real
  app and model — 19 findings, of which 13 were false — and now 6, all real. Four faults, each with
  a test that fails without the fix:
  - **`CF0031` on elements inside hidden pages.** With a real model most of an app is
    `style="display:{{PageDisplay}}"`, and everything inside a hidden section is absent from the
    render tree by design. That was read as "never drawn". Hidden — by inline style, stylesheet
    class, `hidden`, or `aria-hidden="true"` — is now exempt, and only the root of a genuinely
    missing subtree is reported, not every descendant.
  - **The line number pointed at the wrong element.** Findings were attributed to the *first*
    element sharing the tag, so a hidden page's paragraph was reported as the visible subtitle on
    line 6. Findings now name the actual occurrence.
  - **`CF0020`/`CF0031` on `<cupri-option>`.** An option is data its parent select consumes;
    rendering nothing is its job. Anything inside a registered component's subtree is exempt.
  - **`CF0070` on every fixed-height button.** The rule measured a border-relative extent against
    the content box — two mistakes at once. Children are positioned relative to the parent's
    border box (padding included), and CSS overflow clips at the *padding* edge, so a centred
    label sitting in the padding is not overflow. Measured against the padding box in the right
    coordinates, the reporter's buttons stop firing and the genuine overflows still do.
- **`DumpTree` coordinates were too far in by the parent's padding.** The walk added the content
  inset to child positions that already include it, so the coordinates it offered for
  `DispatchClick` were wrong exactly where a small target made it matter. Now they match
  `HitTesting.AbsoluteBox`, with a test that compares the two under a padded parent.
- **`CF0071` on overlay hosts.** A zero-height element whose content is entirely `position:fixed`
  or `absolute` is a dialog anchor, not a collapsed box. Out-of-flow and hidden content no longer
  count as "visible content that has nowhere to go".
- The `RenderNode` comment that said child coordinates are "in parent content coordinates" was
  wrong, and two diagnostics were written to it. It now states the border-box convention that
  `HitTesting.AbsoluteBox` has always used.

## v0.22.0

### Added

- **Four new `CupriDoctor` checks, for the failures that leave no trace.** Pass `model:` to unlock
  them — without it the two most valuable are skipped rather than guessed.

  - `CF0060` — a `{{path}}` that names nothing on the model. An unknown property resolves to null,
    null formats as the empty string, and the element renders perfectly with nothing in it, so on
    screen it is indistinguishable from data that has not loaded. Comes with "did you mean", and
    understands `data-repeat` scopes so list templates are not accused.
  - `CF0070` — contents that do not fit a fixed-height box. They do not clip (`overflow: visible` is
    the CSS default): they paint over whatever follows, because the next sibling is positioned using
    the declared height. **The screenshot misleads here** — the symptom is two unrelated elements
    drawn on top of each other, which reads as a z-order bug rather than a height that is too small.
  - `CF0071` — a box that laid out with no area while holding visible content.
  - `CF0080` — characters no installed font can draw, which paint as empty `.notdef` boxes. A
    warning, not an error: it is a property of the machine, not the document. It under-reports on
    macOS, whose LastResort face matches every codepoint — trust a finding, never its absence.

- **`CupriDocument.DumpTree()`** — the laid-out tree as indented text, with absolute positions and
  sizes and the two problem shapes flagged inline. An image shows you *that* something is wrong;
  this shows you *what*. Greppable, diffable between runs, assertable in a test, and the coordinates
  are the ones to hand to `DispatchClick`.

- **`ImageDiff.Compare` / `ImageDiff.Visualise`** — how much changed between two renders, where, and
  a picture with the changed pixels in magenta. Turns "did my change touch anything it should not
  have" into a number. Tolerance defaults to 8 so antialiasing is not reported as change.

- **`CLAUDE.md` and `AGENTS.md`** — the repo had neither, so nothing told an agent starting work that
  any of the above existed. The headless check-render-look loop is now the first thing in both.

### Fixed

- **A refused frame no longer kills a transparent Windows app.** `UpdateLayeredWindow` and
  `GetWindowRect` fail transiently during ordinary desktop upheaval — a session lock, an RDP
  transition, a monitor change — and per-pixel alpha presentation runs them on every frame, so an
  exception there turned a compositor hiccup into a dead process. A refused frame is now dropped and
  counted, the window keeps what it last showed, and the next frame retries. Construction still
  throws: failing to make a window layered at startup is permanent, and the caller must not show a
  window it cannot present to.

- **Transparent windows repaint while you drag them.** The resize watch is the only thing that runs
  during an OS modal drag loop — the frame tick is starved until the mouse comes up — and layered
  windows were returning from it immediately. That meant no frames at all during a drag, and the
  #137 DPI poll never ran mid-drag. It now streams frames again; what it skips is feeding the SDL
  event's own (stale) coordinates back as a size, because `UpdateLayeredWindow` sizes the window
  itself and the settled outer rect is read from the window instead.

- **Transparent windows report `modal frames` alongside `resize frames`.** Both count work done from
  inside the SDL event watch — `ModalFrames` every frame, `ResizeFrames` the subset driven by a size
  change. Read a zero carefully: a frameless window has no OS resize border and SDL raises no MOVED
  event for a move it initiated itself, so an ordinary `data-window-drag` on a single monitor leaves
  both at 0 no matter how healthy the path is. They climb for geometry changes the OS initiates —
  which is what a cross-monitor DPI change is, and the case the early return used to swallow.

### Changed

- **`ThreadedRender` under layered GPU presentation now says it is ignored.** The two cannot both own
  the frame — one rasterises on a background thread into the CPU bitmap, the other draws on the GL
  context and reads back on the UI thread. It was already ignored; now it is ignored out loud.

- **The layered GPU readback is measured, not described.** Transparent windows print their dropped
  frames, resize-frame count and average readback cost a few seconds in, so the price this mode pays
  for working alpha is a number rather than a caveat. Measured at **0.3–0.5 ms** per frame at
  510x336 (RTX 5090 and GTX 1060), i.e. well inside a 60 fps budget.

- **The transparent HUD sample shows a live pulse instead of fixed numbers.** Its readout was
  hardcoded strings, so a frozen window looked exactly like a working one — the animation is driven
  by the render, so it stops dead when frames stop. `TransparentHud.csproj` also gained the
  `IncludeAllContentForSelfExtract` that single-file publishing needs, which `DpiProbe.csproj`
  already documented.

## v0.21.0

### Fixed

- **The caret moves when you type a space at the end of a field.** It was measured against the
  PAINTED text row, and line layout drops trailing whitespace (correct for prose — a line should not
  end in a visible gap), so the caret stopped at the last non-space glyph and typing more spaces
  moved nothing. It is now measured against the logical value. Affected `cupri-textfield`,
  `cupri-textarea` and `cupri-search`.

  **No text was ever lost**: the model held every space throughout. But text you cannot see plus a
  caret that does not move is indistinguishable from text that was discarded, which is how it was
  reported. Every text control now has tests for both halves — the value keeps the whitespace, and
  the caret advances over it.
- **The Showcase's Keyboard-page dropdown can be opened.** It was written
  `<cupri-select value="{{Plan}}">` with no `open="{{Flag}}"`, and a control that opens a panel keeps
  its open state in the MODEL — so it expanded, laid out, drew its trigger and was dead.

  **Worth knowing if you use `<cupri-select>`, `<cupri-popover>`, `<cupri-drawer>` or the pickers:**
  without an `open` binding they can never open, and the click is reported as HANDLED either way, so
  nothing at any layer tells you. `CupriDoctor` now reports this as `CF0021`.
- **`<cupri-markdown>` no longer hangs on an h4.** Any line starting with `#` that was not `# `,
  `## ` or `### ` — an h4/h5/h6 heading, or a bare `#hashtag` — matched no heading branch, fell
  through to the paragraph branch, and was rejected by that branch's own `!StartsWith("#")` guard.
  Nothing was consumed, the index never advanced, and the renderer spun forever on one line. Markdown
  is routinely text somebody else wrote, so that was a denial of service rather than a cosmetic
  fault. The paragraph branch now always consumes the line that reached it, so forward progress is a
  property of the branch rather than of a guard a future block type could contradict.
- **An image renders as an image.** `![alt](src)` used to emit a literal `!` followed by a link,
  because the link rule matched from index 1. Images are matched first, the link rule refuses a
  leading `!`, and the result is a `<cupri-image>` — not a raw `<img>`, which the engine has no
  primitive for and which therefore rendered as an empty box.

### Added

- **`<cupri-markdown>` covers more of the syntax**: headings to `######`, ordered lists (`1.` / `1)`),
  blockquotes (`> `), thematic breaks (`---` / `***` / `___`) and `~~strikethrough~~`. Still a
  subset, still no dependency, and still escaped before any inline rule runs — so raw HTML in the
  source stays text and can never become markup.
- **A Markdown page in the Showcase** (`samples/DemoApp`) with a live editor beside the rendered
  output, plus panels for each shape that used to break.
- **A copy button on `<cupri-markdown>` code blocks**, top right. It hands over the RAW source, not
  the rendered block — the `<pre>` is a stack of divs with non-breaking spaces standing in for
  indentation, so reading its text back would lose the line breaks and mangle the indentation.
- **`CupriDocument.ClipboardWriteRequested`** — the document asking its host to put a given string on
  the clipboard, raised by any control carrying `data-cupri-copy`. Separate from `ContextRequested`,
  which copies the *selection*; this supplies text the user never selected. Wired in all three hosts
  (desktop, browser, Android). **If you maintain a host, subscribe to it** alongside
  `ContextCommand.Copy`, or copy buttons will silently do nothing.
- **`CupriDoctor.Check(html, css)`** — a development-time check that names what will not work before
  you go looking for it on screen: unbalanced tags (reported at the line they *opened* on), `<img>`
  and other browser habits pointed at their `cupri-*` equivalents, unregistered `cupri-` tags with a
  "did you mean", `<script>` and `onclick=`, and CSS properties or functions the engine silently
  ignores. `report.IsClean` / `report.HasErrors` drop straight into a unit test. The checks read
  from the engine — the render tree, the component registry, the style resolver — rather than from a
  list that would drift, so adding a feature to the engine stops the checker complaining about it.

## v0.20.0

### Added

- **Installable fonts.** A document can carry its own faces instead of depending on what the machine
  has:
  - `@font-face { font-family: X; src: url(…) format(…); font-weight: 300 700; font-style: italic }`
    in any stylesheet (app CSS, component CSS, `<style>`). Sources are tried in order; a `url()` takes
    the same forms an image `src` does (embedded resource, file path, `file:`/`https:` URL, `data:`
    URI); `local()` is skipped. The declared family, weight (or range) and style are what the cascade
    matches, overriding the file's own names.
  - `doc.LoadFont(CupriSource)`, `doc.LoadFont(string src)`, `doc.LoadFonts(directory)` (`.ttf`
    `.otf` `.ttc` `.woff`), and on an app `override IEnumerable<CupriSource> Fonts` — registered on
    every document the app creates, before the model binds.
  - **WOFF 1** is unwrapped in the engine. **WOFF 2** is recognised and refused by name (it needs a
    Brotli + glyf-transform decoder the engine does not carry yet): convert to TTF/OTF/WOFF 1.
  - Registered faces are keyed by **weight bucket** (100–900), so Light/Regular/Medium/Bold all
    register and CSS's nearest-weight rule picks between them; an italic request with no italic face
    takes the upright one rather than the platform's.
- **`FontPolicy.RegisteredOnly`** (`doc.FontPolicy`, `CupriApp.FontPolicy`) — for output that must
  not depend on the machine. A family with no registered face throws `FontNotRegisteredException`
  naming it, an `@font-face` that cannot load is an error at first layout, and glyph fallback for
  characters a face lacks searches the registered faces only, never the platform's. `doc.FontReport`
  lists what every family resolved to (`Registered` / `Platform` / `Default`) and what failed to load;
  `FontReport.IsDeterministic` is the one-line answer. What that buys, measured on CI: the same
  text **lays out identically** on Windows, Linux and macOS (a layout hash is compared across the
  three), and renders to identical pixels on every machine of one platform — but not across
  platforms, because Skia's glyph rasteriser is a different one on each (FreeType, DirectWrite,
  CoreText). A frame renderer gets the same picture wherever it runs on one OS; a pixel test
  belongs to one OS.
- **`doc.PendingLoads` / `doc.IsLoaded`** — remote image loads still in flight, so a headless
  renderer can wait for a complete frame instead of one with placeholders in it.
- **`animation-delay`, `animation-iteration-count`, `animation-fill-mode`**, and the `animation`
  shorthand reads them (`animation: fade 1s ease 0.5s 2 both`). Timing is a pure function of the
  document clock — `Animate(t)` at any t, in any order, gives that t's frame — and a finished
  animation leaves `HasActiveAnimations`, so a host goes idle with it.

### Changed

- **Desktop windows are DPI-aware by default (#137).** On Windows the host now asks for
  Per-Monitor-V2 before creating a window, and both desktop windows (GL and SDL) lay the document out
  in LOGICAL pixels while painting at `monitor scale × your PresentInfo.Scale`. Above 100% display
  scaling this replaces Windows' bitmap stretching with real rasterisation — text and vectors are
  crisp, the window keeps its logical size when dragged between monitors of different DPI, and UIA
  bounding rectangles land on the right physical pixels.

  **What a caller must do:** normally nothing. Two cases need attention:
  - **You assumed `app.Width`/`Height` were physical pixels.** They are logical now, so a window
    opens *larger* in pixels on a scaled monitor (1024 logical = 1536 pixels at 150%) and the same
    physical size as before on the desk.
  - **Your app already declares DPI awareness** in its manifest or by calling
    `SetProcessDpiAwarenessContext` itself. Yours wins — CupriFace's request is refused by Windows
    and nothing changes. This is deliberate.

  To opt out: `override bool DpiAware => false` on your `CupriApp`, or set `CUPRIFACE_DPI=0` in the
  environment to disable it for a run without a rebuild. `override bool TrackMonitorDpi => false`
  keeps awareness but stops the per-frame check that follows the window between monitors.
- **`ThreadedRender` now honours `Present` and the device scale.** It never called `app.Present` at
  all, so it silently ignored `PresentInfo.Hybrid`/`Zoom` as well as DPI, and published accessibility
  geometry at a hard-coded scale of 1. It now computes exactly what the inline paths do.
  `ThreadedPresenter.Submit` and `ThreadedRenderer.Commit` take an optional trailing `scale`
  (default `1`, so existing calls compile and behave unchanged).
- **`animation-iteration-count` defaults to `1`, as in CSS.** An animation without `infinite` looped
  forever before; it now runs once and reverts (or holds its last frame with `forwards`). Add
  `infinite` to a spinner that relied on the old behaviour — every shipped sample already has it.
- `tools/Screenshots` registers the web hosts' Noto faces before capture, so `docs/screenshots`
  shows the document's text rather than the generating machine's sans. The images are regenerated.

## v0.19.1

### Fixed

- **A NativeAOT publish keeps its accessibility bridge and its GPU** (#126). The Windows UIA bridge
  went through the runtime's built-in COM interop, which the SDK switches off for trimmed apps and
  NativeAOT does not have at all — so an AOT build opened a window, drew a correct frame, and served
  no accessibility tree, saying so only on stderr. It now goes through source-generated COM
  (`[GeneratedComInterface]` / `[GeneratedComClass]` / `[LibraryImport]`), which is ordinary compiled
  code and needs no runtime feature. The `TrimmerRootAssembly` items that keep Silk.NET's window
  backends alive under trimming now apply to `-p:Aot=true` as well, so hardware GL comes up too.

  Verified with `tests/UiaSmoke` against the AOT exe — identical to JIT (50 elements, 44 from
  CupriFace, every pattern) — and by a direct launch taking the SharedGpu lane on a real driver.

  **If you build `samples/Viewer` with `-p:Trim=true` yourself**, `BuiltInComInteropSupport` is no
  longer set and no longer needed; drop it from any copy you made.

- **The GPU-fallback line says why.** `[CupriFace] GPU unavailable (…)` now carries the exception
  message, not just its type. A bare type name was misread twice — once as a driverless machine when
  a test harness was forcing the software path, once as a session limit when the trimmer had removed
  Silk.NET's backends. That line is the only witness a silent fallback leaves.

### Fixed in the dev loop (nothing shipped changes)

- **The `Web (NativeAOT-LLVM)` launch configurations start a browser again.** They had gone back to
  the Edge debug adapter, which fails here with "Unable to attach to browser" — and attaching buys
  nothing on a host that is NativeAOT-compiled to wasm with a minified loader. They run the server
  directly and let `serverReadyAction` open the system browser, as they did before the JavaScript
  serve script was removed. The Lottie entry got the same treatment.

- **A leftover server no longer fails the next launch.** `tools/Serve` announced itself BEFORE
  binding, so a server that then died of `AddressInUseException` had already told the VS Code task
  it was ready — and the task exited non-zero, so nothing launched. It now binds first, and an
  occupied port is only fatal when the incumbent is serving a DIFFERENT directory (it says which).
  A background task outliving its debug session is normal, so this was most launches.

### Gates

- **Trimming can no longer remove hardware GL unnoticed** (#125). Silk.NET's window backends are
  found by reflection, so the trimmer drops them unless rooted, and the app then falls back to the
  software window silently. CI now asserts the three GLFW backends survive into the trimmed assembly
  set — no GPU needed, and it fails if the roots ever go.

- **The Android soft-keyboard assertion retries delivery** (#127). It was one tap, a fixed sleep and
  one read: the only assertion in that job with no tolerance for a dropped tap, and it cost v0.19.0's
  tag build a run. It now retries the tap and polls for the IME, and waits for the view to finish
  resizing after the keyboard hides before the next tap. The assertions themselves are unchanged.

## v0.19.0

### Added

- **The GL seam is a package: `CupriFace.Gl`.** Hand it something that draws with GL and it acquires
  the context, sizes the target to the element's device box, keeps the driver in a state Skia
  survives, and runs on desktop, Android and the browser unchanged. Ordinary UI composites over it at
  any alpha.

- **The Showcase's 3D is drawn by [Khalkos3D](https://github.com/Wixely/Khalkos3D)**, a separate
  engine, through about thirty lines of glue — replacing the hand-written sample renderer. The swap
  is one type name, which is the evidence that the seam is a seam. `samples/Demo3d` stays as the
  reference the engine was measured against.

- **The standalone downloads are trimmed and compressed.** The win-x64 single file goes from
  **95.4 MB to 20.8 MB**, and the arm64 APK from 22.1 MB to 19.4 MB — still one self-contained file
  each, still no .NET install. Nothing to do: the release assets are simply smaller.

- **If you publish `samples/Viewer` yourself**, the flags are `-p:Trim=true
  -p:EnableCompressionInSingleFile=true`, and `dotnet restore` needs `-p:Trim=true` too if your
  publish runs `--no-restore`. `Trim` is a project property rather than `-p:PublishTrimmed=true`
  because on the command line that reaches the netstandard2.0 source generators and fails there
  (NETSDK1124).

### Fixed

- **The 3D model no longer blurs to a flat colour on a phone** (Khalkos3D 0.2.2). A mip chain was
  built without anisotropic filtering, and this model's unwrap is a lathe: the `u` gradient around
  the ring dwarfs `v`, so isotropic mip selection took the worst axis and picked a level far blurrier
  than the surface deserved. Most of the teapot became its own average colour, which looks exactly
  like a broken UV map.

  It is minification-dependent, so it was correct on a desktop window and wrong on a phone — found on
  a real device, against a desktop that had never shown it.

### Note if you trim or AOT your own app

Two things break **silently** under trimming, and both did here before they were fixed. The app still
opens a window and draws a correct-looking frame, so a smoke test that only asks "did it render"
passes while the build is materially worse:

- **Hardware GL.** Silk.NET discovers its window backends by scanning for `IWindowPlatform`
  implementations (IL2104), so the trimmer removes them, bring-up throws
  `PlatformNotSupportedException`, and `DesktopHost` catches it and drops to the SDL software window.
  Fixed with `TrimmerRootAssembly` for the Silk.NET backends, at a cost of ~0.13 MB. **Verified by
  hand, not by CI** — GitHub runners have no GPU, so the desktop GL path cannot be gated there and a
  future regression would not be caught. The Android device gate covers the GLES path; nothing
  covers this one.
- **The UIA accessibility bridge.** It marshals `IRawElementProviderSimple` through built-in COM
  (IL2050), which the SDK switches off for trimmed apps. Fixed with
  `BuiltInComInteropSupport=true`, and verified with `tests/UiaSmoke` against the trimmed exe —
  identical to the untrimmed build.

**A NativeAOT publish still loses both**, and the second one is not fixable with a property: AOT has
no built-in COM marshalling at all, so the bridge would need porting to source-generated
ComWrappers. Anything you measure on an AOT build today is measuring the software renderer without a
screen reader attached. `-p:Aot=true` remains opt-in and is still not run in CI.

## v0.18.0

### Added

- **The scaling strategies are in the engine now, with names.** `PresentInfo` gains
  `Responsive`, `Fixed`, `Zoom` and `Hybrid` as named constructors, and `CupriApp.Present` documents
  them with a worked example. Hybrid zoom in one line:

  ```csharp
  public override PresentInfo Present(float w, float h) => PresentInfo.Hybrid(w, h, Width, Height);
  ```

  Nothing changes for existing apps — the default is still responsive and the record's three fields
  are unchanged. What changes is that the arithmetic is no longer something each app derives from a
  record of three floats: it lived only inside `ShowcaseApp`, so "hybrid zoom" was a thing you could
  read about in the docs and then had to reinvent. `Zoom` and `Hybrid` also clamp, and `Hybrid` falls
  back to reflowing when handed a zero or negative design size rather than laying out at infinity.

- **The 3D viewport runs on Android**, completing the set: desktop, browser and phone. Android takes
  the same zero-copy path the desktop GL window does — the host renders through an
  `SKGLSurfaceView`, which owns a real `GRContext`, so a surface draws on the host's own context and
  hands over a texture. There is no private context, no offscreen EGL and no readback in the Android
  surface at all; `IGpuSurfaceSource` turned the host that looked hardest into the shortest one.

  Entry points come from `dlsym` against `libGLESv3.so` rather than `eglGetProcAddress`, because some
  drivers return a non-null stub for any name — which makes a missing entry point look present and
  then crash on the call.

  Gated on a device in CI, which asserts the driver's own `GL_VERSION` and a frame count. Note the
  limit: the emulator answers with SwiftShader (software GL), so the gate proves the code path
  rather than any particular phone's driver.

- **`AndroidHost.PaintFrame` now receives the view's `GRContext`**, which is what lets any
  `IGpuSurfaceSource` work on the phone. Nothing to call: apps get it.

- **The Android sample starts on a named Showcase section** from the launch intent —
  `adb shell am start -n <activity> --es section 3d` — mirroring the desktop Viewer's `--section`.
  Any page past the front screen was previously reachable only by tapping through, which a test can
  do only by guessing coordinates.

### Note for `IGpuSurfaceSource` authors — read this if you draw GL

`RenderOnGpu` hands you the **host's** context, so you inherit a pipeline configured by Skia's last
draw call. Set the state you depend on; do not assume defaults. The 3D sample was corrected on two
counts after both showed up as rendering bugs on a real phone that a desktop driver had hidden:

- **A bound sampler object overrides every texture parameter.** Skia binds them, so `glTexParameteri`
  calls for wrap, filtering and LOD were being ignored at draw time in favour of Skia's — which
  clamps. A model whose UVs run past 1.0 and rely on `REPEAT` then samples one edge texel over most
  of its surface, which looks exactly like a broken UV map. Call `glBindSampler(unit, 0)` first.
- **Enables are inherited too** — blend, scissor, stencil, cull, depth mask, colour mask. Skia clips
  with the scissor box *and* the stencil buffer, so fragments get discarded in patterns that read as
  speckle, and a leftover blend reads as unwanted transparency.

The reverse direction was already handled: `SurfaceRegistry` calls `GRContext.ResetContext()` after
every producer, so Skia recovers from you. Nothing but the producer can do the other half.

### Fixed

- **The 3D sample's texture filtering.** It hardcoded `LINEAR_MIPMAP_LINEAR` and generated mipmaps
  for every texture regardless of what the asset asked for. The loader now carries the glTF sampler
  (`minFilter`/`magFilter`/`wrapS`/`wrapT`), wrap modes are honoured exactly, and anisotropic
  filtering is requested where available — which a lathe-style unwrap needs, since its `u` gradient
  dwarfs `v` and isotropic mip selection takes the worst axis and blurs to a flat average.

- **`samples/Scaling` rendered `scale-none-a/b.png` in responsive mode.** The model defaults to
  responsive and the sample never selected `"none"`, so two images were named after a mode they had
  never shown.

## v0.17.0

### Added

- **A surface can draw on the host's GPU instead of handing over pixels.** Implement
  `IGpuSurfaceSource` and `RenderOnGpu(GRContext)` is called on the render thread with the host's GL
  context current, before the frame is recorded; publish a texture-backed `SKImage` and the engine
  draws it with no copy. The registry calls `GRContext.ResetContext()` after any producer has run,
  which is what makes issuing raw GL on Skia's own context safe — a producer restores nothing.

  Measured on one desktop with a 512x512 viewport: the old path spent **1.47 ms per frame**
  transporting the image (`glReadPixels` 0.61 ms, to-`SKImage` 0.86 ms); this spends none, at 8 us
  of CPU to submit the draw. That is a claim about transport, not about rendering — nothing syncs,
  so the GPU's own work is not in those numbers.

  Nothing changes for existing surfaces. Hosts without a GPU context — every web host, Android, and
  a desktop host that fell back to a software window — never call it, so a producer that wants to
  run everywhere keeps its `CurrentFrame` path and checks `SurfaceRegistry.HasGpuFrameHook`.

- **An app can build a typeahead** (#111). Three gaps that only bit together, so an @-mention list,
  an autocomplete or any "complete this as I type" control was unbuildable without workarounds:

  - **A bare `Up`/`Down` now reaches `OnShortcut` while a field has focus.** Those two keys and no
    others: they are the only editing keys a focused text field does not act on, so they are the
    only ones that can be offered without taking something away. A bare letter still cannot fire —
    it would silently eat typing. A focused `data-listbox` still wins, so the built-in combobox is
    unaffected.
  - **`doc.SetFieldValue(selector, text)`** writes a bound field *while it has focus*, keeping the
    caret with the new text. Assigning the bound property does not work there — the component edits
    a buffer committed only on blur, so the write was discarded and the next keystroke landed at the
    old offset in the old text.
  - **`doc.Focus(selector)` and `doc.Blur()`** move keyboard focus from code. Previously the only
    focus-shaped API was `AccessibilityFocus`, keyed by accessibility path and meant for a screen
    reader — so any "put this into the input for the user to edit" flow dead-ended.

  The Showcase's **Keyboard** page now carries a working @-mention typeahead built entirely from
  these; the engine gains no typeahead component.

- **Anything can now live under a hole on the web, not just video.** `ISurfaceSource` gains one
  optional member, `UnderlayElement`. Return `"canvas"` and the web host creates a
  `<canvas id="cupri-underlay-{key}">` beneath the engine's own, then keeps it glued to the box the
  engine laid out — through the scroll offset, the clip against every `overflow` ancestor, and the
  transform chain — and removes it when the element goes. Video returns `null`, keeps owning its
  element, and is positioned by the same code: this is `WebVideo.SyncRects` generalised, not a second
  implementation. Nothing to change in an existing app.

- **A 3D page in the Showcase**, on the desktop Viewer and in the browser (`samples/WebLlvm`). One
  app and one piece of markup, composited two different ways depending on what the host can do:
  **painted** into the display list on desktop, **host-composited** through a punched hole on the
  web — and the page reports which lane it got by asking the engine's public surface registry.
  `ShowcaseApp` holds no reference to a renderer; the surfaces attach at each composition root,
  exactly where video already does. Hosts that wire nothing (WebWasm, Android) show the poster, which
  is the engine's ordinary behaviour for a surface with no frames. See `samples/Demo3d/README.md`.

### Fixed

- **`CUPRIFACE_FRAME_DUMP` now works on the GL window too**, not only the SDL software one. The path
  most people actually run was the one that could not be inspected in a locked session or on CI —
  and a GPU-composited frame is exactly where a surface texture can come out black while every
  managed assertion still passes.

- **A `<canvas>` underlay is given a drawing buffer, not just a CSS box.** A canvas defaults to
  300x150 regardless of its size on the page, and a `<video>` has no backing store at all — so the
  video path never needed this. The symptom was not a missing image but a stretched one.

- **`-sMAX_WEBGL_VERSION=2` now flows through `CupriFace.Web.NativeAot`'s build props.** Without it
  `emscripten_webgl_create_context` silently downgrades to WebGL1, and the first symptom is a shader
  error blaming `#version 300 es` — three steps from the cause.

  **This costs every NativeAOT-LLVM app about 66 KB uncompressed** (+9.4 KB wasm, +56.7 KB JS glue),
  whether or not it uses WebGL. Deliberate: the failure it prevents is invisible at the point it
  happens, and a build that links cleanly and then reports a shader error is a worse day than 66 KB.
  Nothing to do — apps already rendering WebGL into a surface underlay simply work.

### Note for surface authors

`ISurfaceSource.Ticking` feeds the document's "something is animating" signal. Returning a constant
`true` stops a render-on-demand host ever idling; report it honestly, and gate per-frame work on
`RenderNode.LaidOut` rather than on whether the painter asked for `HostComposited` — the display list
is rebuilt every tick to compute damage, so the painter consults surfaces in `display:none` sections
too.

## v0.16.0

### Added

- **Android tells the keyboard where the caret is drawn (`CursorAnchorInfo`).** Nothing to call: any
  app on the Android host gets it. `requestCursorUpdates` was never implemented, so
  `BaseInputConnection` answered false and Gboard stopped asking — which left a candidate window with
  no idea where the text it was completing sat on screen, free to cover the word being corrected.
  The caret's rectangle is now reported in the view's own pixel space with a matrix onto the screen,
  scaled by the same factor the canvas, touch and the accessibility bounds already use, so a zoomed
  app does not drift. Reported off the caret's RECTANGLE rather than the selection indices: a reflow,
  a scrolled field or a resize move where the caret is drawn without changing what it points at, and
  an IME drawing over the text needs those too.

### Changed

- **The Android Lottie claim is now enforced on every run, not measured once.** v0.15.0 said
  `samples/AndroidLottie` renders and animates on a device, on the strength of a local emulator
  session. The Android CI gate now installs that APK and asserts it itself: that Skottie parsed the
  file on the device (the same 120x120/1.50s shape the desktop tests assert) and that the frames are
  actually moving, measured as changed pixels between two captures. Nothing changes for a caller —
  the claim is simply one that can no longer quietly stop being true.

## v0.15.0

### Fixed

- **The GL window now shows the wait and busy cursors.** `CursorType.Wait` and `Progress` were never
  mapped there, while the SDL window has mapped both since it was written — so a busy app showed an
  hourglass on one desktop path and a plain arrow on the other. GLFW had the cursors all along.
  `Help` remains unmapped on both, which no platform standard cursor covers; it is now listed as a
  deliberate exception rather than an omission. A test compares the two tables against the enum and
  against each other, so a cursor added to one window cannot go missing from the other.

- **A bound `autoplay` on `<cupri-lottie>` now actually pauses.** The player is deliberately kept
  across rebuilds so an animation does not restart on every keystroke, but `autoplay` was read only
  when the player was first opened — so a Pause button bound to it flipped the model, rewrote the DOM
  and reached nothing. Independently: a bound C# bool renders as `"False"`, and the check was an
  ORDINAL compare against `"false"`, so even the initial value was ignored. It is now re-read on
  every rebuild and parsed case-insensitively, as a tri-state — an ABSENT `autoplay` means "no
  opinion", so several elements sharing one animation (the surface key is the `src`) are controlled
  only by the ones that ask for it.

- **The web launch configurations start their server again.** `tools/Serve` produced a `Serve.exe`
  apphost, and `dotnet run` rebuilds before launching — so while ANY earlier server was alive the
  copy over that file failed and the server never started. A VS Code background task routinely
  outlives the debug session that started it, so this hit every `serve-*` task, and the symptom was
  a browser opening on `ERR_CONNECTION_REFUSED` with the real reason buried in MSBuild retry
  warnings. The tool no longer builds an apphost, so there is nothing to lock.

### Added

- **`CupriFace.Lottie` — an optional package playing After Effects JSON via `<cupri-lottie>`.**
  Enable with `Components.UseLottie()` and `doc.UseLottie(assembly)`. The element becomes a live
  surface, so `object-fit` sizing, damage-clipped repainting and render-on-demand all come from the
  engine, and a paused animation stops ticking so the window goes idle.
  **It costs about 65 KB of managed assemblies and no native code at all**: Lottie is already inside
  Skia, and `SkiaSharp.Skottie` (MIT) is managed bindings over the same `libSkiaSharp` the engine
  already loads — so unlike `CupriFace.Media` there are no per-RID builds. It is still opt-in, since
  most apps do not play Lottie. `samples/LottieDemo` shows it with an original MIT-licensed spinner.
  End-to-end tested on desktop, and it builds and links on **both** web hosts —
  `samples/WebLottie` (Mono) and `samples/WebLlvmLottie` (NativeAOT-LLVM), the latter being the
  strict test since NativeAOT links statically and a missing symbol fails the link. On the web it
  costs **+408 KB of raw wasm, +119 KB gzipped (2.3%)**, measured as the same app with and without
  the package. **Confirmed rendering in real Chromium on both web hosts** by the browser gate: the
  spinner is on the canvas and the canvas keeps changing, with no console errors.
  **Proven on Android too**, by `samples/AndroidLottie` — an APK driven on a device rather than a
  symbol table: playing, 53,199 pixels change over 400 ms; paused, exactly 0 change while the last
  frame stays on screen; resumed, 40,336. Every `.so` in that APK is .NET's runtime or a library the
  engine already loaded — there is no Skottie native, because there is none to ship.

- **`doc.OnRebuilt(handler)`** — run a handler after each rebuild, once components have expanded, the
  moment the engine wires its own video players. This is what a surface producer living outside the
  engine needs: registering an `ISurfaceSource` is only half of it, and something has to notice that
  an element wanting one has appeared or gone. Without it an optional package can ship a component
  that expands correctly and renders nothing forever.

## v0.14.0

### Added

- **`data-window-drag` — the title bar a frameless window does not have.** Mark an element with it
  and a drag there moves the OS window: the engine reports how far the pointer has travelled through
  the new `doc.WindowMoveRequested`, and the host adds that to the window's position. Same
  engine→host split as `WindowCommandRequested` — a host with no window to move (a browser page, an
  Android activity) simply does not subscribe, and the press is then left to whatever else wanted it
  rather than swallowed by a drag that could never do anything. The handle shows a grab cursor, but
  only while a host is listening. Both desktop windows gained `MoveBy`; the `TransparentHud` sample
  now has a real title bar.

### Fixed

- **A grab cursor no longer looks like a link on the desktop.** Both desktop windows folded
  `CursorType.Grab` and `Grabbing` in with `Pointer`, so every drag handle — a window title bar, a
  reorder grip — reached the OS as the same pointing hand a hyperlink gets, and read as clickable
  rather than draggable. Neither GLFW nor SDL has an open/closed hand, so they now map to the
  four-way move arrow: not a true grab, but at least not a link.

## v0.13.0

### Added

- **`cupri-carousel`** (with `cupri-slide`) — a horizontal strip that scrolls sideways by finger,
  wheel or fling. It is a scroll container rather than a widget with its own gesture code, so the
  second scrolling axis does the work. `slide-width` fixes the panel width; `peek` sizes panels
  against the container so a sliver of the next one shows.

- **Five controls**: `cupri-breadcrumb` (with `cupri-crumb`), `cupri-toolbar` (with
  `cupri-toolbar-group` and `cupri-toolbar-sep`), `cupri-form`, `cupri-range` and `cupri-taginput`.
  A breadcrumb's last crumb is the page you are on, so it renders as text with `aria-current` rather
  than a link to here. A toolbar is one `role="toolbar"` group, and a group marked `push` takes the
  free space before it. A range is two thumbs that cannot cross. A tag input takes a comma-separated
  value: type and press Enter to add, click a chip's × to remove.

- **`doc.Validate("formName")`** validates only the fields inside that `<cupri-form name="…">`, and
  reveals only that form's errors. `ValidateAll()` is unchanged and still document-wide — two forms
  on one page previously could not be submitted apart, because validating one reported AND displayed
  the other's errors.

- **`<cupri-form name="…">` is a submit scope as well as a validation scope.** It emits
  `data-cupri-form`, which is what `OnSubmit` bubbles to, so `doc.OnSubmit("data-cupri-form", …)`
  hands you the form's name in `e.Value` and Enter in any single-line field inside it submits that
  form. The boundary an app previously spelled with a hand-chosen `data-` attribute is now a
  declaration.

- **A slider thumb can take its drag geometry from an ancestor marked `data-slider-track`**, and can
  be limited by `data-clamp-min`/`data-clamp-max` separately from the `min`/`max` it is measured on.
  Both exist for `cupri-range`, where two thumbs share one track and bound each other: the scale must
  stay the whole range or the pointer stops landing where you point, while the limit is the other
  thumb.

### Fixed

- **`flex: none` works.** The `flex` shorthand parsed only numbers, so the keyword forms — `none`,
  `auto`, `initial` — matched nothing and left the item at the default `flex-shrink: 1`. `flex: none`
  read as working everywhere it was written and silently did not, including in this repository's own
  sidebar. **What to do:** nothing, unless a layout was relying on an item shrinking despite asking
  not to.

- **`cupri-taginput` takes back the last tag on Backspace** when the entry is empty — the tag-box
  idiom. While there is text to delete, Backspace still deletes text.

- **A `cupri-range` whose thumbs sit on the same value can be dragged apart again.** Only the thumb
  painted last is hit-testable where two coincide, so every press there grabbed the same one and the
  other could never be moved — a range dragged shut stayed shut. The press now waits for the first
  movement and picks by direction: pull left and the low thumb follows, pull right and the high one
  does. A press that does not move writes nothing, and a drag on thumbs that are already apart is
  unchanged.

- **A child of a padded `<body>` now gets the body's content width.** The root was laid out with its
  content width forced to the viewport width, and in a content-box model the padding is then added
  outside it — so a padded body's border box came out wider than the window and every child was
  measured against the full viewport. A block child of a 600px body with `padding:20px` was 600 wide
  and ran 20px off the right edge. Nested padded elements were always correct, since only the root
  was forced, which is what made this look like a bug in whichever component happened to sit there.
  **What to do:** nothing, unless a layout was built around the old overflow — a body with no padding
  is unaffected, and `height:100%` still fills the window. A body MARGIN is still ignored, as before:
  applying it would narrow the content without shifting it, and half a margin is worse than none.

## v0.12.0

### Added

- **A Keyboard page in the Showcase**, which ships in the Viewer downloads below. Tab and Shift+Tab
  walk a row of controls, a composer marked `submit-on-enter` sends on Enter and takes a newline on
  Shift+Enter, `Ctrl+Enter` sends from anywhere and `Escape` clears — with a readout naming whichever
  just happened, because a keyboard interaction leaves nothing on screen to see otherwise. It also
  demonstrates that an open palette swallows the first `Escape` before an app's own binding runs.

### Changed

- **A single-line field submits on Enter without opting in.** `submit-on-enter` is no longer needed
  on a `cupri-textfield` (or any single-line field): Enter raises the submit, exactly as Enter in an
  `<input>` submits its form on the web. Previously it committed and blurred, which is quieter and
  less useful. A **textarea still has to opt in**, because Enter already means newline there.
  **What to do:** nothing, unless you have an `OnSubmit` handler whose attribute sits on an ancestor
  of a single-line field you did not intend to submit — that field will now submit on Enter instead
  of blurring. There is no `<form>` element in this engine, so the ancestor carrying the `OnSubmit`
  attribute is the scope: a field with no such ancestor claims nothing and keeps the behaviour it
  had, and an app that registered no `OnSubmit` is untouched.

### Fixed

- **Both web hosts now forward the modifiers when dispatching `Tab`** ([#96]). The `Tab` line passed a
  literal `0` where the line directly below it forwards the real modifiers for every other named key,
  so `OnShortcut(KeyMods.Ctrl, "Tab", …)` was a registration that fired on desktop and Android and
  never in a browser. **What to do:** nothing, and expect nothing — in practice a browser still will
  not deliver the chord, because Ctrl+Tab and Ctrl+Shift+Tab switch browser tabs and never reach the
  page. This removes an incorrectness in the hosts rather than enabling a shortcut; the limitation is
  the platform's and is now stated on `OnShortcut` instead of being discovered.

[#96]: https://github.com/Wixely/CupriFace/issues/96

## v0.11.0

### Added

- **`CupriDocument.ScaleDamageToDevice(logical, scale, deviceWidth, deviceHeight)`** — maps a damage
  rectangle from `RenderIncremental` into device pixels, for a host that applied its own scale to the
  canvas before calling it (a HiDPI present, or an authored design size fitted to the viewport). Such
  a host renders at logical size and scales the raster, so the rectangle comes back in logical units.
  Rounds outward and clamps to the surface; identity at scale 1, so it can be called unconditionally.
  The built-in web and desktop hosts use it, and it is public so a third-party host need not
  reimplement the rounding rule. See [#99].

### Fixed

- **Damage-clipped repainting now works under scale** ([#99]). Both the engine and the hosts used to
  repaint the whole surface whenever the scale was not exactly 1 — `RenderIncremental` bailed on
  `Zoom != 1`, and the web and desktop hosts would not even call it when `PresentInfo.Scale != 1` —
  on the grounds that a damage rectangle computed in document space would not map 1:1 onto device
  pixels. It does not map 1:1, but the mapping is a multiply, because the scale is uniform. The
  rectangle is now scaled and rounded OUTWARD, so a hover repaints its own band rather than the
  page. **What to do:** nothing. This is a per-frame saving on every display that is not exactly
  scale 1, which is most of them — a HiDPI ratio of 2, fractional desktop scaling of 1.25 or 1.5,
  and any fit-to-viewport factor all previously gave up damage tracking entirely.
  A host that applies its own scale to the canvas can map the returned rectangle with the new
  `CupriDocument.ScaleDamageToDevice`.

- **`WebHostCore.Init` resets the state it caches per page.** Re-initialising in one process kept
  `_dirty`, the last cursor, the last text-input state and the last surface size from the previous
  page, so a new document could sit unpainted and a new bridge never be told the first cursor.
  Unobservable in a browser, where the page loads once and the statics start empty.

[#99]: https://github.com/Wixely/CupriFace/issues/99

## v0.10.1

### Fixed

- **Hovering or focusing a field no longer resizes it** ([#93]). Every field component's state rules
  redeclared the whole `border` shorthand (`[data-hover] { border:2px … }`), and an attribute
  selector outranks an app's plain class — so an app that wrote `border: 0` got width 0 at rest and
  2px back the moment the pointer crossed the control, growing it 4px and shifting every sibling in
  the row. The state rules now set `border-color` alone, so the width belongs to whoever declared
  it and the states only recolour what is there. Fixed in all eleven components that had the
  pattern, not only `cupri-textarea` where it was reported. **What to do:** if you reserved the
  space with `border: 2px solid transparent` and reduced padding to compensate, you can drop that
  workaround — but it still behaves correctly, so there is no hurry.

[#93]: https://github.com/Wixely/CupriFace/issues/93

## v0.10.0

### Added

- **Enter can send, and Shift+Enter can still mean a new line** ([#90]). Mark a field
  `submit-on-enter` — as in `<cupri-textarea value="{{Composer}}" submit-on-enter>` — and answer it
  with `doc.OnSubmit("data-…", handler)`, which is attribute-keyed and bubbling like `OnAction` and
  `OnContext`, with `e.Value` naming the field that submitted.
  It is per-field on purpose: a global Enter shortcut would eat newlines in every other textarea on
  the page. The edit buffer commits BEFORE the handler runs, so it reads the text just typed; focus
  is kept, since a composer goes on composing after it sends; and if no handler claims the submit,
  Enter falls through to its ordinary behaviour rather than vanishing. `submit-on-enter` also labels
  the on-screen keyboard's action key `send` unless you authored an `enterkeyhint`.

- **`OnShortcut` can bind named keys** ([#88]). `"Enter"`, `"Escape"`, `"Tab"`, `"Space"`,
  `"Backspace"`, `"Delete"`, `"Home"`, `"End"` and the four arrows, case-insensitive, alongside the
  single characters that already worked. Same rule as before: a Ctrl chord fires anywhere, a bare
  key only when no field is focused.

### Changed

- **`OnShortcut` now throws on a key that can never be delivered.** Anything that is neither a
  single character nor one of the names above — `"F5"`, `"PageDown"`, `""` — raises
  `ArgumentException` at the call site. **What to do:** nothing, unless you registered a binding
  that has never worked; such a binding was dead before this release and is now loud. This is the
  half of [#88] that matters, since a dead registration was previously indistinguishable from a
  working one.

- **A bare `Escape` shortcut fires below the engine's own dismissals.** An open context menu,
  overlay or video fullscreen still closes first; your handler runs when there is nothing left for
  Escape to dismiss, and before the focused field is blurred — so it still means "cancel" while
  the field being cancelled has focus.

### Fixed

- **Named-key shortcuts were registered but never matched** ([#88]). The lookup was gated on the
  keystroke's text being one character long, and named keys arrive as an `EditKey` with no text at
  all, so the whole block was unreachable for them. `OnShortcut(Ctrl, "Enter", …)` stored
  `"ctrl+enter"` correctly and nothing ever read it.

### Documented

- **Links are not delivered to `OnClick`, and never were** ([#89]). An `<a href>` click is claimed
  by the engine's link branch, so a selector matching an anchor never runs — for any href. Route
  links off `doc.Navigated`, which carries every non-`#` href with `External` separating an in-app
  path from one a host should open in a browser; a host's re-emission of it (`IWebBridge.Navigate`,
  `DesktopHost.OpenExternal`) is the external subset only, which is what made relative and
  custom-scheme links look dropped. Now on `OnClick`'s own XML docs and in a new "Handling input"
  section in the README. **No behaviour changed and no upgrade is needed for this** — `Navigated`
  has carried every non-`#` href with a correct `External` flag for many releases (confirmed on
  0.8.0 in the issue). Only the documentation is new.

[#88]: https://github.com/Wixely/CupriFace/issues/88
[#89]: https://github.com/Wixely/CupriFace/issues/89
[#90]: https://github.com/Wixely/CupriFace/issues/90

## v0.9.0

### Added

- **A context menu can say what it was opened over** ([#85]). `doc.OnContext("data-…", handler)`
  mirrors `OnAction` for the moment a menu OPENS: the handler runs with the element the right-click
  or long-press landed on, its attribute value and the model, so a menu item chosen afterwards can
  act on the row that was actually clicked. `doc.LastContext` exposes the point and hit node for
  apps that would rather `HitTest` themselves. Both fire for a mouse and for the touch recognizer's
  long-press, since both arrive through the same dispatch.
  Name the row in the attribute (`data-msg="{{Id}}"`) and read `e.Value`; `e.Model` is the root
  model, exactly as for `OnAction`, because `data-repeat` discards each item after substituting its
  bindings.

### Fixed

- **A right-click no longer activates what it lands on, in the browser** ([#85]). Both web hosts
  dispatched a click for ANY pointer button, so on the web a right-click pressed the button under
  it and then opened the menu — while the desktop host has always sent right-click to the context
  dispatch alone. That divergence was silent: an app aimed by the accidental click worked in a
  browser and did nothing on the desktop. Both hosts now dispatch a click for the left button only.

[#85]: https://github.com/Wixely/CupriFace/issues/85

## v0.8.0

### Added

- **`CupriFace.Web.NativeAot` — the browser host, compiled ahead of time** ([#78]). The second web
  runtime now has a package too, so `samples/WebLlvm` is three lines of app rather than ~740 lines
  of host. The API is identical to `CupriFace.Web.Mono` — same namespace, same `WebHost.Run` — so
  moving between the two runtimes, or falling back from one to the other, is a `PackageReference`
  change and no app code.
  It is the fast one: the engine is compiled rather than interpreted. It costs toolchain maturity —
  the ILCompiler.LLVM backend is on the experimental dotnet/runtimelab feed, and **a package cannot
  add a restore source to its consumer**, so an app must still declare that feed, the ILC packages
  and the two wasm native-asset packages itself. `samples/WebLlvm/WebLlvm.csproj` is a working copy
  of exactly that block; everything else (the link line, the Emscripten JS library, the static
  archives, the trimmer roots, the RID) comes from the package.

[#78]: https://github.com/Wixely/CupriFace/issues/78

### Changed

- **The two web hosts are one host now** ([#79]). The lifecycle, damage-rect painting, the
  premultiplied→straight alpha conversion, input dispatch, the touch recognizer, the ARIA mirror,
  IME cadence, clipboard and the video backend are written once in a shared core; each package
  keeps only the declarations that reach JS, in whichever way its runtime reaches JS. About 1,000
  lines of duplicated host code are gone, and a call added to one host now reaches both by
  construction. A parity test compares the two surfaces (31 exports, 19 imports) and fails naming
  whichever host is missing one — which is what would have caught the IME gap in #77 the day it
  appeared. Nothing an app writes changes.

[#79]: https://github.com/Wixely/CupriFace/issues/79

### Fixed

- **The NativeAOT-LLVM web host now positions the IME** ([#77]). It had composition input but never
  told JS where the caret was, so a candidate window opened at the page's top-left instead of at
  the field being typed into, and `inputmode` was never set — a touch keyboard could not offer
  digits for a numeric field. The Mono host has always done this; the two had simply drifted. The
  browser gate now asserts it on **both** hosts, so the gap cannot reopen on one of them.

[#77]: https://github.com/Wixely/CupriFace/issues/77

## v0.7.0

### Added

- **`CupriFace.Web.Mono` — the browser host as a package** ([#73]). The web platform now has what
  desktop and Android already had: `WebHost.Run(new MyApp())` is the whole of an app's
  `Program.cs`. The package brings the frame loop, damage-rect blitting, pointer/touch/wheel/
  keyboard input, the touch recognizer (tap-on-release, momentum fling, long-press), the ARIA
  mirror screen readers read, IME composition, the clipboard, browser-decoded video, and the two
  font faces the wasm Skia build omits — plus the Skia/HarfBuzz wasm natives as transitive
  dependencies and the Mono AOT interpreter workaround, which used to live in every consumer's
  csproj where nobody could tell them when it stopped being needed.
  `samples/WebWasm` was the web host before this, so a second web app had to copy ~1,000 lines and
  the copies silently arrived without accessibility, the IME and touch — the parts you can omit and
  still see a first frame. An app now owns its page shell and nothing else; a default
  `index.html` ships in the package under `template/` to start from, and the host's JS half is
  served at `_content/CupriFace.Web.Mono/main.js`.
  Migrating an app built on the old sample: delete the copied `Program.cs`, `main.js` and video
  backend, reference `CupriFace.Web.Mono`, call `WebHost.Run`, and point the page's `<script>` at
  `_content/CupriFace.Web.Mono/main.js`.

[#73]: https://github.com/Wixely/CupriFace/issues/73

### Fixed

- **`box-sizing: border-box` now works** ([#76]) — it was not read at all, so a declared width was
  always the CONTENT box. Every full-bleed `width:100%` container with padding therefore overflowed
  its parent by twice that padding, silently shifting anything centred inside it, and the global
  `* { box-sizing: border-box }` almost every stylesheet writes could not rescue it. It applies to
  `width`/`height` and to `min-`/`max-` alike. If you compensated by subtracting padding from a
  width by hand, that box is now smaller than you intended — remove the compensation.

- **`margin: auto` centres again** ([#76]) — `auto` resolved to `0` like any unresolved length, so
  a box with `margin-left:auto; margin-right:auto` sat flush against its container instead of
  centring. Both axes' shorthand now behave: two auto margins centre, a single `margin-left:auto`
  pushes a box to the far side. On a flex item they take the free space before `justify-content`
  sees it, which is what makes them the way to move ONE item while its siblings stay put.

### Changed

- **Placeholder text now reads `--cupri-muted`** instead of a hard-coded grey, matching every other
  muted label in the toolbox. The fallback is the same colour, so nothing changes unless you set
  the variable — at which point the text inputs finally follow your theme. Noted while documenting
  that the fields draw their value with `--cupri-text` rather than inheriting `color`, which is why
  a dark theme that sets only `body { color: … }` appears to grey text out as it is typed ([#76]).

[#76]: https://github.com/Wixely/CupriFace/issues/76

## v0.6.0

### Fixed

- **Viewport units (`vh`/`vw`/`vmin`/`vmax`) now work** ([#71]) — they were not parsed at all, so
  a viewport length fell through to the px parser, whose fallback is `0`. `height:100vh` became a
  DEFINITE `0px`: a full-screen container collapsed, and with `overflow:hidden` its zero-height
  clip hid the whole subtree, so an app with a complete display list painted a **blank screen**.
  The `dvh`/`svh`/`lvh` (and `dvw`/`svw`/`lvw`) forms are accepted as synonyms — a CupriFace
  surface has no browser chrome that grows or shrinks, so all three viewports are the same box.
  They work anywhere a length does, `calc(100vh - 64px)` and `var()` tokens included, and a
  document that uses them now re-resolves when the viewport changes, as an `@media` one does.
  If you worked around this with `height:100%` or a hard-coded pixel height, `100vh` now does what
  it says — check any layout that was compensating for the old behaviour.

- **An unreadable length is `auto`, not a definite `0px`** — the general defence behind the above.
  A unit the parser cannot read (`20q`, a future CSS unit) no longer silently collapses the box it
  is on and clips the subtree away; it is treated as `auto`, which is the honest answer.

[#71]: https://github.com/Wixely/CupriFace/issues/71

## v0.5.0

### Added

- **`white-space: pre | pre-wrap | pre-line`** ([#69]) — preserved newlines in text (bound values
  included) are HARD line breaks, so a multi-line string renders as multiple lines from one value:
  `pre` also keeps spaces verbatim and never wraps (code blocks, indentation intact); `pre-wrap`
  keeps spaces and wraps long lines (chat, logs — and `overflow-wrap` works inside it); `pre-line`
  keeps the newlines but collapses runs of spaces. Blank lines keep their height. The default
  stays CSS-correct (newlines collapse), so nothing changes for markup that says nothing. If you
  split multi-line values across a nested `data-repeat` as a workaround, one `white-space:
  pre-wrap` replaces it. Note: `pre` previously behaved as `nowrap`; it now means what CSS says.
  Limit: hard breaks apply to text in block flow — inside an inline run mixed with `<b>`/`<span>`
  they degrade to collapse.

### Fixed

- **A no-break space is no longer collapsed** ([#69]). `&nbsp;` was treated as collapsible
  whitespace (an element containing only `&nbsp;` laid out at height 0, and runs of them folded
  to one space) because .NET's `char.IsWhiteSpace` counts U+00A0 and CSS does not. It now rides
  through normalisation like any other glyph: it occupies space, keeps a line's height, and is
  never a wrap point.

[#69]: https://github.com/Wixely/CupriFace/issues/69

## v0.4.0

### Added

- **`<cupri-virtual>` rows may be any height — and it can be a chat log** ([#66], [#67]). `item-height`
  is now the ESTIMATED row pitch, not a requirement: each materialised row's real height is
  measured back into a per-list cache and replaces the estimate, with the scroll offset anchored
  in the same frame so measurement never makes the visible content jump. New `anchor="bottom"`
  opens the list at its bottom and follows appended rows while the user is there (one scroll up
  releases it; returning re-engages it), and new **`CupriDocument.VirtualListInserted(path,
  index, count)`** is the prepend hook — call it before `Refresh` when loading older history and
  the content on screen stays put. Measured: appending to a 5,000-row wrap-height chat costs
  ~3ms where the unvirtualised path costs ~660ms. Fixed-height lists behave exactly as before
  (estimate == measured ⇒ every correction is zero). Keep the estimate near a typical row; the
  cache re-measures automatically when the list's width changes. Also fixed while there: a fling
  died on the first re-window it crossed (the rebuilt scroller was unlaid for one frame and
  reported itself unscrollable).

[#66]: https://github.com/Wixely/CupriFace/issues/66
[#67]: https://github.com/Wixely/CupriFace/issues/67

## v0.3.0

### Added

- **`word-break: break-all` and `overflow-wrap: break-word|anywhere`** (plus the legacy
  `word-wrap` alias) — mid-token line breaking ([#59]). A long unbreakable token (a 62-char
  bech32 address, a hash, a URL) used to force its container into horizontal overflow with no
  recourse; now `overflow-wrap` breaks it only when it cannot fit a line of its own, and
  `break-all` packs every line full. Breaks never split a surrogate pair, never lose a character,
  and a sliver-thin container still terminates (one code point per line). Both properties inherit,
  as in CSS. Applies to text in block flow; mid-token breaking inside an inline formatting context
  (text mixed with `<b>`/`<span>` runs) is not yet wired.

[#59]: https://github.com/Wixely/CupriFace/issues/59

### Fixed

- **`transform-origin: bottom center` parses** ([#63]) — and every other keyword-plus-`center`
  pair (`top center`, `center left`, …). The keyword-order swap required BOTH words to name an
  axis, and `center` names none: the pair fell through to positional reading, `bottom` became an
  X of 100%, and the origin silently came out right-middle — for a `scaleY`, indistinguishable
  from unset, i.e. the exact symptom [#54] had just fixed. All spellings of the same origin now
  agree (`bottom` == `bottom center` == `center bottom` == `50% 100%`). **Nothing to do**; a
  single-keyword workaround can stay or revert, they are identical.

[#63]: https://github.com/Wixely/CupriFace/issues/63

## v0.2.12

### Added

- **`CupriApp.Icon` now reaches every host, not just the desktop window.** The web hosts point the
  page's `<link rel="icon">` at it during boot (so a sample's `index.html` no longer carries a
  hand-pasted base64 copy of the logo that could drift), and the Android host badges the **recents
  card** with it — label and icon following a pushed/popped app, so the task switcher names the app
  you are actually in. New `CupriApp.IconDataUri` gives any host the bytes as a `data:` URI with the
  media type sniffed rather than assumed. **Nothing to do** — apps without an `Icon` are unchanged.
  Note this is the icon of a *running* app; a Windows `.exe` icon and an Android *launcher* icon are
  read out of the built file before your code exists and remain build settings (see `PACKAGE.md`).

- **`transform-origin`** ([#54]) — keywords (`left`/`center`/`right`, `top`/`center`/`bottom`, in
  either order), percentages and lengths, one or two values. Transforms previously always pivoted
  about the border-box centre, so `scaleY` on a bar grew it equally up *and* down; `transform-origin:
  bottom` now anchors it to a baseline, which is what an animated bar chart needs. The initial value
  is `50% 50%`, so **anything not naming an origin behaves exactly as before**. Hit-testing pivots
  about the same point as the paint, so a re-anchored element stays clickable where it is drawn.

[#54]: https://github.com/Wixely/CupriFace/issues/54

- **`@keyframes` can animate `width` and `height`** ([#56]). The keyframe declarations were always
  parsed — the interpolation only ever read transform and opacity out of them, so a keyframed bar
  held its start size for the whole run while the engine reported the animation active. Width and
  height now lerp to a definite length that the frame's layout honours (the same road a
  `transition: height` already took), so the element **and everything below it** reflow as it
  moves. Same-unit px or % pairs interpolate; a non-interpolable pair (auto, mixed units) flips at
  the midpoint, as in CSS. `transition: width` needed no fix — transitions start on a target-value
  *change* (hover, class, model), which a clock-only harness never triggers; now pinned by a test.

[#56]: https://github.com/Wixely/CupriFace/issues/56

### Fixed

- **Custom properties on `:root` and `html` now inherit** ([#53]). The render tree starts at
  `<body>`, so rules on the document element matched nothing: a palette declared the conventional
  way silently vanished and every `var()` behaved as if the token were undefined. The document
  element now participates in *inheritance* — custom properties, `color` and the other inherited
  text properties declared on `:root`/`html` flow into `body` and below. It is still not a layout
  box: `html { background: … }` and friends stay inert; declare those on `body`. **Nothing to do**;
  a palette moved to `body` as a workaround can move back.

[#53]: https://github.com/Wixely/CupriFace/issues/53

- **A percentage height inside a fixed-height block resolves against that block** ([#55]). The block
  layout path passed its own containing block down to its children instead of itself, so
  `height:100%` on the fill of an `18px` meter resolved against the *grandparent* — at the top of a
  page, the viewport — and came out 200px, painting over everything below it. Flex and grid parents
  were always correct. **Nothing to do**; if you made a track `display:flex` purely to get this
  right, plain block now works too.

[#55]: https://github.com/Wixely/CupriFace/issues/55

- **Grid `repeat(auto-fill|auto-fit, …)` templates work** ([#51]). The repeat expander only took a
  numeric count, so the standard responsive-card idiom fell through the track parser as one bogus
  0px track — every item collapsed to its padding and stacked in a single column, silently. The
  count is now computed per layout pass from the container width and the pattern's minimum (the
  `minmax()` floor, fixed sizes, resolved percentages), then the template materialises and sizes
  exactly like an explicit one; `auto-fit` additionally collapses repetitions beyond the item
  count so leftover space goes to occupied tracks. Fixed alongside: a **numeric** repeat whose
  pattern contained `minmax(…)` was cut at the inner `)` — `repeat(3, minmax(200px, 1fr))` now
  parses too. Not supported: `[name]` line names declared after an auto repeat.

[#51]: https://github.com/Wixely/CupriFace/issues/51

- **A percentage `max-width` no longer collapses a shrink-to-fit element to nothing.** Intrinsic
  sizing has no containing block, so `max-width:100%` was resolved against 0 and read as
  `max-width:0` — an auto-width flex item carrying one was handed 0px, and anything inside it that
  could wrap wrapped onto its own line. `<cupri-pagination>` in a flex row came out as a vertical
  column of page numbers. Percentage min/max-width are now ignored during intrinsic sizing (px
  still applies) and clamp only where the basis is actually known. **Nothing to do**; if you worked
  around it by dropping a percentage `max-width`, you can put it back.

## v0.2.11

### Breaking

- **`NavigateEvent.External` is narrower, and your code still compiles.** It used to be true for
  any href carrying a URL scheme — including custom schemes (`myapp:`) and protocol-relative
  (`//host/path`). It is now true only for an absolute URI that `ExternalLinkPolicy` allows:
  `http:`, `https:` (with a host), `mailto:`, `tel:`. Everything else reports `External = false`
  and falls to in-app routing. The point is to stop remote markup reaching executable, local-file,
  or intent handlers through a host that trusted the flag. **If you relied on `External` to launch
  a custom scheme, do it explicitly**: match the href yourself in your `Navigated` handler.

- **`SkiaWindow.PointerWheel` and `SdlSoftwareWindow.PointerWheel` gained a `KeyMods` argument**
  (`Action<float, float, float>` → `Action<float, float, float, KeyMods>`), so a host can tell
  Ctrl+wheel (page zoom) from a plain wheel (scroll). Only affects code that drives those window
  classes directly; `DesktopHost.Run` handles it for you. **Fix**: add the parameter and ignore it
  (`(x, y, dy, _) => …`) to keep the old behaviour.

### Added

- **Page zoom from the keyboard and wheel**: Ctrl/Cmd `=` / `−` / `0` (keypad included) and
  Ctrl+wheel step a discrete browser ladder (0.5…4). `CupriDocument` gains `ZoomIn()`,
  `ZoomOut()`, `ZoomReset()` beside the existing `Zoom` property. `PageZoomEnabled` gates in/out
  as it gates the pinch — but `ZoomReset()` always works, so a zoom can always be undone.

- **Zoom is restorable, and the app owns the storage.** `CupriDocument.Zoom` was already
  settable; it is now settable *meaningfully at startup* (assign it in the host's configure hook —
  `DesktopHost.Run(app, doc => doc.Zoom = Prefs.Zoom)`, `ConfigureDocument` on Android — and the
  first frame is already at that level, with no jump from 1), and a new **`ZoomChanged`** event
  reports every settled level so an app knows when to save. It fires for a pinch, a chord, a wheel
  notch or an assignment alike — the user-driven ones being exactly what an app cannot otherwise
  see — carries the CLAMPED value so what you store round-trips, and stays quiet when a change
  lands on the level already in force, so a key held at the limit does not hammer your saver.
  **CupriFace deliberately does not persist anything itself**: it has no business choosing where
  your app keeps settings.

- **Ctrl+wheel zooms at the pointer.** `ZoomIn(hostX, hostY)` / `ZoomOut(hostX, hostY)` keep
  whatever you are pointing at where it is; the parameterless overloads still zoom from the origin
  for keyboard chords. Because this is reflow zoom rather than a magnifier, the anchor is the
  *element* under the cursor re-found after the rewrap, not a pixel coordinate.

- **Video on Android**: `<cupri-video>` plays through the platform's own `MediaPlayer` under a
  `SurfaceView` beneath the punched hole — no codecs ship in the app, and the device's hardware
  decoders do the work.
