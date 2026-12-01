// CupriFace NativeAOT-LLVM host glue — the same job as WebWasm/wwwroot/main.js, minus the Mono
// runtime: exports are plain wasm functions on Module (Module._Init, Module._Tick, …) and the
// engine's imports live in imports.js (linked into dotnet.native.js at build time).

import { dotnet } from "./dotnet.js";

// `let`, both: the renderer is chosen once the runtime is up, and a failed WebGL attempt replaces
// the element (see below).
let canvas = document.getElementById("cupri");
let ctx = null;

// The renderer. The CPU by DEFAULT: rasterise in wasm and copy the damage out with putImageData,
// exactly as every release before the GPU renderer did. The GPU renderer is experimental, so an
// app updating the package gets no change it did not ask for.
//
// data-renderer="auto" on the canvas opts in: paint on the GPU through WebGL2 when the browser has
// a real one, and fall back to the CPU by itself — at startup, or mid-run on anything that ends the
// GPU path (see Interop.cs). "webgl" is the same but also accepts a software-only WebGL. "cpu" is
// the default said out loud. ?renderer=auto|webgl|cpu on the URL overrides the attribute, to try
// it. Nothing touches the canvas until the choice is made, because the first getContext() call
// fixes its kind for good.
const rendererQuery = new URLSearchParams(location.search).get("renderer");
const rendererAsked = (rendererQuery || canvas.dataset.renderer || "").toLowerCase();
// Where the choice came from, so the reason recorded in doc.Renderer names the thing to change.
const rendererFrom = rendererQuery ? "?renderer=" + rendererAsked : 'data-renderer="' + rendererAsked + '"';
const rendererWanted = rendererAsked === "auto" || rendererAsked === "webgl" ? rendererAsked : "cpu";

// The ARIA overlay: a transparent DOM tree over the canvas mirroring the engine's semantics tree,
// each node at its control's bounds, carrying its data-path and tabindex="-1". Same design and
// same code as CupriFace.Web.Mono's main.js, which carries the full account; the two are twins
// and change together.
canvas.setAttribute("aria-hidden", "true");
const a11y = document.createElement("div");
a11y.id = "cupri-a11y";
a11y.setAttribute("aria-live", "polite");
a11y.style.cssText = "position:absolute;left:0;top:0;width:0;height:0;overflow:hidden;pointer-events:none;";
document.body.appendChild(a11y);
const a11yCss = document.createElement("style");
a11yCss.textContent = "#cupri-a11y div{position:absolute;margin:0;padding:0;white-space:nowrap;color:transparent;outline:none;}"
                    + "#cupri-a11y>div{left:0;top:0;width:100%;height:100%;}"
    // A leaf text field is mirrored as a REAL <input>/<textarea>, completely invisible: the engine
    // paints the text, caret and selection, and this hides the second set the browser would paint
    // over them. Every one of these four properties is needed (measured in a browser).
                    + "#cupri-a11y input,#cupri-a11y textarea{position:absolute;margin:0;padding:0;border:0;"
                    + "background:transparent;color:transparent;caret-color:transparent;"
                    + "-webkit-text-fill-color:transparent;outline:none;resize:none;overflow:hidden;"
                    + "box-sizing:border-box;font:inherit;}"
                    + "#cupri-a11y input::selection,#cupri-a11y textarea::selection{background:transparent;color:transparent;}";
document.head.appendChild(a11yCss);

const editable = el => !!el && (el.tagName === "INPUT" || el.tagName === "TEXTAREA");
const editingNow = () => { const a = document.activeElement; return editable(a) && a.closest("#cupri-a11y") ? a : null; };
const placeA11y = () => {
    const r = canvas.getBoundingClientRect();
    a11y.style.left = Math.round(r.left + window.scrollX) + "px";
    a11y.style.top = Math.round(r.top + window.scrollY) + "px";
    a11y.style.width = Math.round(r.width) + "px";
    a11y.style.height = Math.round(r.height) + "px";
};

// Republish by patching the live tree, keyed by data-path — never by replacing innerHTML, which
// would tear DOM focus off the node holding it on every settled frame.
let a11yHtml = "";
const sameNode = (o, n) => o.nodeType === n.nodeType &&
    (o.nodeType !== 1 || (o.getAttribute("data-path") === n.getAttribute("data-path")
                          && o.getAttribute("role") === n.getAttribute("role")
                          && o.tagName === n.tagName));
function patchA11y(live, next, isRoot) {
    if (!isRoot) {
        for (const a of [...live.attributes]) if (!next.hasAttribute(a.name)) live.removeAttribute(a.name);
        for (const a of next.attributes) if (live.getAttribute(a.name) !== a.value) live.setAttribute(a.name, a.value);
    }
    const olds = [...live.childNodes], news = [...next.childNodes];
    let i = 0;
    for (; i < news.length; i++) {
        const n = news[i], o = olds[i];
        if (o && sameNode(o, n)) { if (n.nodeType === 3) { if (o.data !== n.data) o.data = n.data; } else patchA11y(o, n, false); }
        else if (o) live.replaceChild(n, o);
        else live.appendChild(n);
    }
    for (let j = olds.length - 1; j >= i; j--) live.removeChild(olds[j]);
}
// The engine's text and the DOM's, reconciled after every patch. While a real input holds focus the
// browser is authoritative and the two already agree; when the engine rewrites a value (a clamp, a
// reformat, a picked suggestion) it wins, and the caret goes back where IT says it is.
function reconcileEditors() {
    for (const el of a11y.querySelectorAll("input,textarea")) {
        if (el.type === "password") continue;      // never written from the engine: see AriaHtml
        const want = el.tagName === "INPUT" ? (el.getAttribute("value") || "") : el.textContent;
        if (el.value === want) continue;
        const focused = document.activeElement === el;
        el.value = want;
        if (focused) restoreSel(el);
    }
}
const restoreSel = el => {
    const raw = (el.getAttribute("data-sel") || "").split(",");
    const a = Number(raw[0]), b = Number(raw[1]);
    if (Number.isFinite(a) && Number.isFinite(b)) { try { el.setSelectionRange(a, b); } catch { /* not selectable */ } }
};

// DOM focus follows the engine's. A field with a real input focuses that (it is the editing
// surface); a described-only text field and a masked one keep the hidden textarea, which is where
// the engine's own editing, IME and clipboard path lives.
const textRole = r => r === "textbox" || r === "searchbox" || r === "combobox" || r === "spinbutton";
let a11yFocusPath = null;
function syncA11yFocus() {
    const f = a11y.querySelector("[data-focused]");
    const path = f ? f.getAttribute("data-path") : null;
    if (path === a11yFocusPath) return;
    a11yFocusPath = path;
    if (!f || (textRole(f.getAttribute("role")) && !editable(f)) || f.type === "password") { focusKbd(); return; }
    f.focus({ preventScroll: true });
    if (editable(f)) restoreSel(f);
}
function syncA11y(html) {
    if (html === a11yHtml) return;
    a11yHtml = html;
    const t = document.createElement("template");
    t.innerHTML = html;
    patchA11y(a11y, t.content, true);
    reconcileEditors();
    syncA11yFocus();
}
let a11yAct = null;   // bound once the engine is live (below)
const a11yPathOf = e => { const p = e.target && e.target.closest && e.target.closest("[data-path]"); return p ? p.getAttribute("data-path") : null; };
a11y.addEventListener("click", e => {
    const path = a11yPathOf(e);
    if (path && a11yAct) { e.preventDefault(); a11yAct.activate(path); }
});
a11y.addEventListener("focusin", e => {
    const path = a11yPathOf(e);
    if (path && a11yAct && path !== a11yFocusPath) { a11yFocusPath = path; a11yAct.focus(path); }
});
a11y.addEventListener("keydown", e => {
    if (e.key !== "Enter" && e.key !== " ") return;
    if (editable(e.target)) return;          // in a text field both keys are typing, not activation
    const path = a11yPathOf(e);
    if (!path || !a11yAct) return;
    e.preventDefault(); e.stopPropagation();
    a11yAct.activate(path);
});

// ---- what a real editing element reports back (see the Mono host's main.js for the full account) --

a11y.addEventListener("input", e => {
    const el = e.target;
    if (!editable(el) || !a11yAct) return;
    if (e.isComposing) return;                    // the composition events carry it
    if (document.activeElement === el) a11yAct.setEditText(el.value, el.selectionStart, el.selectionEnd);
    else if (el.getAttribute("data-path")) a11yAct.setText(el.getAttribute("data-path"), el.value);
});

a11y.addEventListener("compositionstart", e => { if (editable(e.target) && a11yAct) a11yAct.composition(""); });
a11y.addEventListener("compositionupdate", e => { if (editable(e.target) && a11yAct) a11yAct.composition(e.data || ""); });
a11y.addEventListener("compositionend", e => {
    if (!editable(e.target) || !a11yAct) return;
    a11yAct.commitComposition(e.data || "");
    a11yAct.setEditText(e.target.value, e.target.selectionStart, e.target.selectionEnd);
});

document.addEventListener("selectionchange", () => {
    const el = editingNow();
    if (el && a11yAct) a11yAct.setEditSelection(el.selectionStart, el.selectionEnd);
});

// Hidden focused textarea owning keyboard focus + native clipboard events (same scheme as WebWasm).
const kbd = document.createElement("textarea");
kbd.id = "cupri-kbd";
kbd.setAttribute("aria-hidden", "true");
kbd.autocapitalize = "off"; kbd.autocomplete = "off"; kbd.spellcheck = false;
kbd.style.cssText = "position:absolute;top:0;left:0;width:1px;height:1px;opacity:0;border:0;padding:0;resize:none;overflow:hidden;";
kbd.value = " ";
document.body.appendChild(kbd);
const keepSelected = () => { kbd.value = " "; kbd.setSelectionRange(0, kbd.value.length); };
const focusKbd = () => { kbd.focus({ preventScroll: true }); keepSelected(); };

const bootLog = document.createElement("pre");
bootLog.id = "bootlog"; bootLog.style.display = "none";
document.body.appendChild(bootLog);
function logBoot(s) { bootLog.textContent += s + "\n"; }
window.addEventListener("error", e => logBoot("WINDOW-ERROR: " + (e.error && e.error.stack || e.message)));
window.addEventListener("unhandledrejection", e => logBoot("UNHANDLED-REJECTION: " + (e.reason && e.reason.stack || e.reason)));
for (const lvl of ["debug", "log", "trace", "warn", "info", "error"]) {
    const orig = console[lvl].bind(console);
    console[lvl] = (...a) => { try { logBoot(lvl.toUpperCase() + ": " + a.map(x => x && x.stack || String(x)).join(" ")); } catch {} orig(...a); };
}

function showError(where, err) {
    const msg = (err && (err.stack || err.message)) || String(err);
    console.error("[CupriFace] " + where, err);
    if (!ctx) {
        // A WebGL canvas has no 2D context to write on, so the message goes into the page.
        bootLog.style.cssText = "display:block;position:fixed;left:0;top:0;margin:0;padding:16px;"
                              + "background:#fff;color:#b00020;font:14px monospace;white-space:pre-wrap;z-index:9";
        bootLog.textContent = "CupriFace (LLVM) failed (" + where + "):\n" + msg;
        return;
    }
    ctx.fillStyle = "#fff"; ctx.fillRect(0, 0, canvas.width, canvas.height);
    ctx.fillStyle = "#b00020"; ctx.font = "14px monospace";
    ctx.fillText("CupriFace (LLVM) failed (" + where + "):", 16, 28);
    msg.split("\n").slice(0, 24).forEach((line, i) => ctx.fillText(line.slice(0, 110), 16, 52 + i * 18));
}

try {
    logBoot("create...");
    const runtime = await dotnet.withDiagnosticTracing(false).create();
    logBoot("created");
    await runtime.runMain("WebLlvm", []);
    logBoot("runMain ok");
    const M = runtime.Module;

    // Every listener on the canvas goes through onCanvas, so a canvas swapped in later (the CPU
    // fallback needs a fresh element) gets all of them again. A swap mid-gesture loses that gesture
    // and nothing else.
    let renderer = "pending";            // "webgl" | "cpu", decided after Init
    const canvasHandlers = [];
    const onCanvas = (type, fn, opts) => { canvasHandlers.push([type, fn, opts]); canvas.addEventListener(type, fn, opts); };
    let resizeObs = null;

    // Onto the CPU path. `swap` when the canvas may hold a WebGL context: it never hands out a 2D one
    // after that, so a fresh element takes its place, with every handler, the resize watch and the
    // backing-store size carried over. C# has already recorded why.
    function useCpuCanvas(swap) {
        if (swap) {
            const fresh = canvas.cloneNode(false);           // attributes, inline style, id
            canvas.replaceWith(fresh);
            if (resizeObs) { resizeObs.unobserve(canvas); resizeObs.observe(fresh); }
            canvas = fresh;
            for (const [type, fn, opts] of canvasHandlers) canvas.addEventListener(type, fn, opts);
        }
        ctx = canvas.getContext("2d");
        renderer = "cpu";
        globalThis.__cupri.canvas = canvas;
        globalThis.__cupri.ctx = ctx;
        logBoot("renderer cpu" + (swap ? " (fresh canvas)" : ""));
    }

    // A GPU reset, a driver update or too many contexts in the tab takes the context away.
    // preventDefault is what asks for it back; without it `restored` never fires. A context that is
    // not back within LOST_MS is treated as gone, and the page carries on on the CPU.
    const LOST_MS = 3000;
    let lostTimer = 0;
    onCanvas("webglcontextlost", e => {
        if (renderer !== "webgl") return;
        e.preventDefault();
        M._GpuLost();
        logBoot("webgl context lost");
        clearTimeout(lostTimer);
        lostTimer = setTimeout(() => {
            if (renderer !== "webgl") return;
            withText("the WebGL context was lost and the browser did not restore it within " + (LOST_MS / 1000) + " s",
                     len => M._GpuFallback(len));
            useCpuCanvas(true);
        }, LOST_MS);
    });
    onCanvas("webglcontextrestored", () => {
        if (renderer !== "webgl") return;
        clearTimeout(lostTimer);
        logBoot("webgl context restored");
        if (M._GpuRestored() === 2) useCpuCanvas(true);
    });

    // Called once, after Init, so every report lands in doc.Renderer — including the default, so a
    // diagnostics page says how to turn the GPU on rather than looking like a GPU that failed.
    function startRenderer() {
        if (rendererWanted === "cpu") {
            const why = rendererAsked === "cpu" ? "the page asked for the CPU renderer (" + rendererFrom + ")"
                : rendererAsked === "" ? 'the GPU renderer is experimental and off by default; data-renderer="auto" on the canvas turns it on'
                : rendererFrom + " is not a renderer (auto, webgl or cpu), so the default is used";
            withText(why, len => M._UseCpu(len));
            useCpuCanvas(false);
            return;
        }
        if (M._GpuAttach(rendererWanted === "webgl" ? 1 : 0) !== 1) { useCpuCanvas(true); return; }
        // The name, for diagnostics. Chromium answers the plain query with "WebKit WebGL" and only
        // the debug extension with the real GPU; Firefox answers the plain query honestly and
        // deprecates the extension, so the extension is asked only when it is needed.
        const gl = canvas.getContext("webgl2");          // the one C# made: asking again returns it
        let name = "";
        try { name = gl.getParameter(gl.RENDERER); } catch { }
        try {
            if (!name || /^WebKit/i.test(name)) {
                const dbg = gl.getExtension("WEBGL_debug_renderer_info");
                if (dbg) name = gl.getParameter(dbg.UNMASKED_RENDERER_WEBGL) || name;
            }
        } catch { }
        withText(name || "", len => M._GpuStart(len));
        renderer = "webgl";
        logBoot("renderer webgl " + name);
    }

    // Bridge for imports.js (which runs inside the Emscripten module scope).
    globalThis.__cupri = {
        canvas, ctx, a11y, syncA11y, kbd, paints: 0,
        // Diagnostics: what is drawing ("webgl" | "cpu"), and the engine's full account of it -
        // the current renderer, why, and every change since the page loaded (doc.RendererHistory).
        get renderer() { return renderer; },
        rendererState: () => { const p = M._RendererState(); return p ? JSON.parse(M.UTF16ToString(p)) : null; },
        // JS → C# strings: write UTF-16 into the engine-owned buffer, then invoke the consumer.
        sendText: (s, entry) => {
            const ptr = M._TextBuffer(s.length + 1);
            M.stringToUTF16(s, ptr, (s.length + 1) * 2);
            M["_" + entry](s.length);
        },
        // Underlays: id -> element BELOW the canvas (a <video>, or a <canvas> a 3D surface draws into) (imports.js moves the bytes and
        // forwards transport; the element + its events live here, where the exports are in scope).
        underlays: new Map(),   // id -> underlaid element: <video> or <canvas>
        videoOpen: (id, src) => {
            canvas.style.position = "relative"; canvas.style.zIndex = "1"; // above all underlays
            const v = document.createElement("video");
            v.src = src;
            v.playsInline = true;          // iOS: never hijack into the native fullscreen player
            v.preload = "auto";
            v.style.cssText = "position:absolute;z-index:0;pointer-events:none;display:none;";
            v.addEventListener("loadedmetadata", () => M._VideoMeta(id, v.duration || 0, v.videoWidth, v.videoHeight));
            v.addEventListener("loadeddata", () => M._VideoReady(id));
            // The browser's play/pause truth (autoplay rejections included) drives the controls.
            v.addEventListener("play", () => M._VideoPlayState(id, 1));
            v.addEventListener("pause", () => M._VideoPlayState(id, 0));
            v.addEventListener("timeupdate", () => M._VideoTime(id, v.currentTime || 0));
            v.addEventListener("ended", () => M._VideoEnded(id));
            document.body.insertBefore(v, canvas);
            globalThis.__cupri.underlays.set(id, v);
            return v;
        },
    };
    window.__paints = () => globalThis.__cupri.paints; // diagnostics parity with the Mono host
    // Diagnostics handle for browser tests: the editing exports (copy/cut/paste/undo/redo) are
    // otherwise only reachable through real clipboard keystrokes, which cannot be driven from
    // automation without wedging it. Exposing the module lets a test exercise the same code paths.
    globalThis.__cupri.M = M;
    // The same automation contract the WASM host publishes, so one browser gate drives both.
    globalThis.__cupri.isCoarse = () => !!M._IsCoarsePointer();
    // The overlay's way back into the engine, and the same automation contract the Mono host
    // publishes (__cupri.a11yAct), so one browser gate drives both.
    // Strings cross the C ABI through the engine-owned buffer: write, then call with the length.
    const withText = (s, call) => {
        const ptr = M._TextBuffer(s.length + 1);
        M.stringToUTF16(s, ptr, (s.length + 1) * 2);
        call(s.length);
    };
    a11yAct = {
        activate: path => withText(path, len => M._A11yActivate(len)),
        focus: path => withText(path, len => M._A11yFocus(len)),
        setValue: (path, value) => withText(path, len => M._A11ySetValue(len, value)),
        setEditText: (text, s, e) => withText(text, len => M._SetEditText(len, s, e)),
        setEditSelection: (s, e) => M._SetEditSelection(s, e),
        // Two strings, one buffer: they arrive concatenated and are split by the path's length.
        setText: (path, text) => withText(path + text, () => M._A11ySetText(path.length, path.length + text.length)),
        composition: text => withText(text, len => M._SetComposition(len)),
        commitComposition: text => withText(text, len => M._CommitComposition(len)),
    };
    globalThis.__cupri.a11yAct = a11yAct;

    // Size the canvas backing store in DEVICE pixels, not CSS pixels (#218). Sizing it at
    // clientWidth alone means the engine rasterises one pixel per CSS pixel and the compositor
    // stretches the result, so text is soft on every HiDPI display and gets softer the more the
    // page is zoomed — browser zoom raises devicePixelRatio while clientWidth stays put. The dpr
    // travels to Tick, where the host splits it back out from the app's own present scale.
    // The app's ceiling on devicePixelRatio (#218). A ratio of 2 is sharp on every current
    // display; the cost above it is quadratic and the benefit is not. Starts at the same default
    // the engine uses, because sizeCanvas runs before the runtime is resident and cannot ask yet;
    // askCap is set once Init has run and the engine is answerable.
    //
    // ASKED ON EVERY SIZING, not once at boot (#227). The app may answer per device, and both of the
    // facts that answer depends on change while the page is open: the ratio (a window dragged to
    // another monitor, a browser zoom) and the CSS box (a resize, a phone rotated). A ceiling read
    // once, from a device nobody was on yet, is the wrong number for every one of those.
    let dprCap = 2;
    let askCap = null;
    const dprOf = () => Math.min(window.devicePixelRatio || 1, dprCap);
    // Re-ask the engine for the ceiling, from the one place that already has the facts. NOT from
    // dprOf(): that runs on every animation frame, and putting a wasm call plus two clientWidth
    // reads there would spend an interop hop and a style recalc per frame to answer a question whose
    // answer only changes when the canvas is sized.
    const refreshCap = (cssW, cssH) => {
        if (!askCap) return;
        // Guarded: a throw crossing back out of wasm here would leave the canvas unsized, which is a
        // blank page — strictly worse than keeping the ceiling we already had.
        try { const c = askCap(window.devicePixelRatio || 1, cssW, cssH); if (c > 0) dprCap = c; }
        catch {}
    };
    // The soft keyboard. A phone browser does not resize the page for it: it shrinks the VISUAL
    // viewport and leaves the layout, and so this canvas, the size it was — with the keyboard over
    // the bottom of it and the field being typed into underneath. Say how much of the canvas is
    // covered and the engine lays the app out in the rest, then scrolls or pans the focused field
    // into it; the same thing Android's host gets from a view that really did get shorter.
    //
    // Both edges are in layout-viewport coordinates, so this is also right for a canvas that is
    // not the whole page, and zero wherever the browser resizes the page itself
    // (interactive-widget=resizes-content). A pinch-zoomed page has a small visual viewport too,
    // and that is not a keyboard.
    const vv = window.visualViewport;
    let inset = -1;
    const reportInset = () => {
        if (!vv) return;
        const covered = Math.abs(vv.scale - 1) < 0.01
            ? Math.max(0, Math.round(canvas.getBoundingClientRect().bottom - (vv.offsetTop + vv.height)))
            : 0;
        if (covered === inset) return;
        try { M._SetViewportInset(covered); inset = covered; } catch { /* before the engine is live; sizeCanvas asks again */ }
    };
    if (vv) { vv.addEventListener("resize", reportInset); vv.addEventListener("scroll", reportInset); }
    // Restarts the frame loop if CupriApp.SleepWhenIdle has stopped it; assigned beside the loop.
    let wake = () => {};
    const sizeCanvas = () => {
        const cssW = canvas.clientWidth || 940, cssH = canvas.clientHeight || 720;
        refreshCap(cssW, cssH);                 // before dprOf(), which consumes what it sets
        const dpr = dprOf();
        const w = Math.max(1, Math.round(cssW * dpr));
        const h = Math.max(1, Math.round(cssH * dpr));
        // GUARDED: assigning width/height clears the canvas even when the value is unchanged, so an
        // unguarded call flashes the page blank on every resize event while dragging.
        if (canvas.width !== w || canvas.height !== h) { canvas.width = w; canvas.height = h; }
        reportInset();
        placeA11y();
        wake();                                 // a ResizeObserver is not an event the page can hear
    };
    sizeCanvas();
    window.addEventListener("resize", sizeCanvas);
    // ResizeObserver AS WELL: a CSS box can change without a window resize (a flex sibling, a
    // devtools split), and ResizeObserver sees that where the window event does not.
    if (typeof ResizeObserver !== 'undefined') { resizeObs = new ResizeObserver(sizeCanvas); resizeObs.observe(canvas); }
    // ...and neither of those fires when a window is dragged to a monitor with a different scale
    // factor: devicePixelRatio changes while the element's CSS box does not. A dppx media query is
    // the one thing that does, and it has to be re-armed after each match because the query it was
    // built from is no longer true.
    const watchDpr = () => {
        const mq = window.matchMedia(`(resolution: ${dprOf()}dppx)`);
        const once = () => { mq.removeEventListener('change', once); sizeCanvas(); watchDpr(); };
        mq.addEventListener('change', once);
    };
    watchDpr();
    const at = e => { const r = canvas.getBoundingClientRect(); return [e.clientX - r.left, e.clientY - r.top]; };

    // Without this the browser keeps every gesture for its own scrolling and pinch-zoom, and
    // pointermove stops arriving as soon as a finger travels.
    canvas.style.touchAction = "none";

    // Fingers take the RECOGNIZER (tap on release, slop, momentum, long-press); a mouse keeps the
    // desktop path. Same split as the WASM host and the Android host.
    const touch = e => e.pointerType === "touch" || e.pointerType === "pen";
    let coarse = null;
    const profile = isCoarse => {
        if (coarse === isCoarse) return;
        coarse = isCoarse;
        try { M._SetCoarsePointer(isCoarse ? 1 : 0); } catch { /* before the engine is live */ }
    };

    onCanvas("pointerdown", e => {
        // Not while a real editing element has focus — the engine decides where focus goes next,
        // and yanking it to the hidden textarea first closes a phone's keyboard for a frame.
        if (!editingNow()) focusKbd();
        profile(touch(e));
        const [x, y] = at(e);
        try { canvas.setPointerCapture(e.pointerId); } catch { /* not capturable */ }
        if (touch(e)) { M._TouchDown(e.pointerId, x, y, e.timeStamp); e.preventDefault(); }
        // LEFT button only — see the same note in CupriFace.Web.Mono's main.js. A right-click used
        // to activate whatever was under it and then open the menu, which the desktop host has
        // never done (#85).
        else if (e.button === 0) M._PointerDown(x, y, e.detail || 1);
    });
    onCanvas("contextmenu", e => {
        e.preventDefault();
        if (coarse) return;                       // touch gets the menu from long-press instead
        focusKbd(); const [x, y] = at(e); M._ContextMenu(x, y);
    });
    onCanvas("pointermove", e => {
        const [x, y] = at(e);
        if (touch(e)) { M._TouchMove(e.pointerId, x, y, e.timeStamp); e.preventDefault(); }
        else M._PointerMove(x, y);
    });
    onCanvas("pointerup", e => {
        const [x, y] = at(e);
        if (touch(e)) { M._TouchUp(e.pointerId, x, y, e.timeStamp); e.preventDefault(); }
        else M._PointerUp(x, y);
    });
    onCanvas("pointercancel", e => { if (touch(e)) M._TouchCancel(e.pointerId, e.timeStamp); });
    onCanvas("wheel", e => {
        profile(false);
        const [x, y] = at(e);
        // Ctrl+wheel is the zoom chord, as every browser has it — and the host decides, because an
        // app may have page zoom turned off. Only cancel what we actually took: cancelling
        // unconditionally is what left Ctrl+wheel doing NOTHING (#219) — it did not zoom the app,
        // because the engine was handed a plain wheel and scrolled, and it did not zoom the browser
        // either, because preventDefault on a non-passive listener cancels page zoom. A page
        // listener cannot un-cancel afterwards, so anything we do not handle is left to the browser.
        const handled = M._Wheel(x, y, e.deltaY, (e.ctrlKey || e.metaKey) ? 1 : 0) !== 0;
        if (handled) e.preventDefault();
    }, { passive: false });

    // ---- files dragged in from the desktop -----------------------------------------------------
    // The page is the only host that learns about a drag BEFORE the drop, so it is the only one that
    // can light up a target while the files are still in the air. dragover fires continuously and
    // must preventDefault on every one of them, or the browser navigates to the file instead.
    //
    // The bytes stay here. A File is a blob handle, not data: it is kept in dropFiles and read only
    // if the app asks (js_drop_read), so dragging in a 4GB video costs nothing unless someone wants
    // its contents.
    const dropFiles = new Map();
    let dropSeq = 0;
    const accepts = () => { try { return !!M._AcceptsFileDrop(); } catch { return false; } };
    const hasFiles = e => Array.prototype.includes.call(e.dataTransfer?.types || [], "Files");

    onCanvas("dragenter", e => {
        if (!hasFiles(e) || !accepts()) return;
        e.preventDefault();
    });
    onCanvas("dragover", e => {
        if (!hasFiles(e) || !accepts()) return;
        e.preventDefault();                       // "yes, you may drop here"
        e.dataTransfer.dropEffect = "copy";
        const [x, y] = at(e);
        M._DropOver(x, y);
    });
    onCanvas("dragleave", e => {
        // Fires for children too; only a leave that actually exits the canvas counts.
        if (e.relatedTarget && canvas.contains(e.relatedTarget)) return;
        M._DropLeave();
    });
    onCanvas("drop", e => {
        if (!hasFiles(e)) return;
        e.preventDefault();                       // never let the browser open the file itself
        if (!accepts()) { M._DropLeave(); return; }
        const files = Array.from(e.dataTransfer.files || []);
        if (!files.length) { M._DropLeave(); return; }
        // Is each one a FOLDER? A browser presents a dropped folder as a zero-byte File that simply
        // fails to read, so without asking, a folder is indistinguishable from an empty file until
        // something tries to open it. webkitGetAsEntry must be called synchronously here — the items
        // list is emptied as soon as this handler returns.
        const items = Array.from(e.dataTransfer.items || []).filter(it => it.kind === "file");
        const isDir = i => {
            try { return items[i]?.webkitGetAsEntry?.()?.isDirectory === true; } catch { return false; }
        };
        for (let i = 0; i < files.length; i++) {
            const f = files[i];
            const id = ++dropSeq;
            dropFiles.set(id, f);
            globalThis.__cupri.sendText(f.name, "DropName");
            globalThis.__cupri.sendText(f.type || "", "DropType");
            M._DropFile(id, f.size, isDir(i) ? 1 : 0);
        }
        const [x, y] = at(e);
        M._DropCommit(x, y);
    });

    // Answer a read the engine asked for: fill a buffer it owns, then say it is ready. Errors come
    // back as DropFailed so the app can tell "unreadable" from "empty".
    // A RANGE, never the whole blob unless the range covers it. This is what lets the engine stream
    // a file far larger than wasm's 4GB address space: slice() does not read anything, so only the
    // chunk asked for is ever materialised.
    globalThis.__cupri.dropReadRange = (id, token, offset, length) => {
        const file = dropFiles.get(id);
        if (!file) { globalThis.__cupri.dropFail(token, "the file is no longer available"); return; }
        const blob = file.slice(offset, offset + length);
        blob.arrayBuffer().then(buf => {
            const bytes = new Uint8Array(buf);
            // The buffer IS the managed array, pinned — writing here writes into it directly, with
            // no second copy inside wasm memory.
            const ptr = M._DropBuffer(token, bytes.length);
            if (!ptr) { globalThis.__cupri.dropFail(token, "out of memory"); return; }
            M.HEAPU8.set(bytes, ptr);
            M._DropBytes(token, bytes.length);
        }).catch(err => globalThis.__cupri.dropFail(token, String(err && err.message || err)));
    };
    globalThis.__cupri.dropFail = (token, message) => {
        const ptr = M._TextBuffer(message.length + 1);
        M.stringToUTF16(message, ptr, (message.length + 1) * 2);
        M._DropFailed(message.length, token);
    };

    let EK = { Backspace: 1, Delete: 2, ArrowLeft: 3, ArrowRight: 4, Home: 5, End: 6, Enter: 7, ArrowUp: 8, ArrowDown: 9, Escape: 13, Tab: 10, ShiftTab: 11, SelectAll: 14 };
    // WINDOW-level, not kbd: app chords (Ctrl+K…) must beat the browser's own (address-bar search)
    // even when the hidden textarea lost focus (fresh load, returning to the tab via its title bar).
    // When kbd IS focused the same event just bubbles here — one listener either way, no double-fire.
    let live = false; // no export calls until the engine is initialised
    window.addEventListener("keydown", e => {
        if (!live) return;
        // Composing IMEs own Enter/Escape/arrows (candidate navigation); keydown fires with
        // key "Process"/keyCode 229 during composition and must be ignored wholesale.
        if (e.isComposing || e.keyCode === 229) return;
        const ctrl = e.ctrlKey || e.metaKey;
        const mods = (e.shiftKey ? 1 : 0) | (ctrl ? 2 : 0);

        // A real editing element owns the keys that EDIT; the engine keeps the rest. Same split and
        // same reasons as the Mono host's main.js, which carries the full account.
        const editingEl = editingNow();
        if (editingEl) {
            if (e.key === "Tab") { M._EditKeyPress(e.shiftKey ? EK.ShiftTab : EK.Tab, mods); e.preventDefault(); return; }
            if (e.key === "Escape") { M._EditKeyPress(EK.Escape, mods); e.preventDefault(); return; }
            if (e.key === "Enter") { M._EditKeyPress(EK.Enter, mods); e.preventDefault(); return; }
            if ((e.key === "ArrowDown" || e.key === "ArrowUp") && editingEl.parentElement?.closest("[role=\"combobox\"]"))
            { M._EditKeyPress(EK[e.key], mods); e.preventDefault(); return; }
            if (e.key === "Backspace" && editingEl.value === "" && !ctrl) { M._EditKeyPress(EK.Backspace, mods); return; }
            if (ctrl) {
                const k = e.key.toLowerCase();
                if (k === "c" || k === "x" || k === "v" || k === "z" || k === "y" || k === "a") return;
                if (k.length === 1 && M._KeyChord(k.charCodeAt(0), mods)) { e.preventDefault(); return; }
            }
            return;   // printable text, arrows, Backspace, Delete, Home/End: the browser's
        }

        if (ctrl) {
            const k = e.key.toLowerCase();
            // Native clipboard events below — on the textarea, which is where the listeners are:
            // DOM focus may be sitting on an overlay node the engine focused.
            if (k === "c" || k === "x" || k === "v") { focusKbd(); return; }
            if (k === "a") { M._EditKeyPress(EK.SelectAll, 0); e.preventDefault(); return; }
            if (k === "z") { if (e.shiftKey) M._Redo(); else M._Undo(); e.preventDefault(); return; }
            if (k === "y") { M._Redo(); e.preventDefault(); return; }
            if (k.length === 1 && M._KeyChord(k.charCodeAt(0), mods)) { e.preventDefault(); return; }
        }
        // Shift rides in the KEY (ShiftTab) rather than in mods; the rest must still travel, as
        // they do for every other named key below. A literal 0 here left Ctrl+Tab unbindable in
        // a browser while it worked on desktop and Android (#96).
        if (e.key === "Tab") { M._EditKeyPress(e.shiftKey ? EK.ShiftTab : EK.Tab, mods); e.preventDefault(); return; }
        if (e.key in EK) { M._EditKeyPress(EK[e.key], mods); e.preventDefault(); return; }
        if (e.key.length === 1 && !ctrl) { globalThis.__cupri.sendText(e.key, "KeyChar"); e.preventDefault(); }
    });

    // IME composition, streamed through the engine's composition seam (see WebWasm's main.js for
    // the full story — the semantics here are identical, only the call mechanism differs).
    kbd.addEventListener("compositionstart", () => { if (live) globalThis.__cupri.sendText("", "SetComposition"); });
    kbd.addEventListener("compositionupdate", e => { if (live) globalThis.__cupri.sendText(e.data ?? "", "SetComposition"); });
    kbd.addEventListener("compositionend", e => { if (live) { globalThis.__cupri.sendText(e.data ?? "", "CommitComposition"); keepSelected(); } });

    kbd.addEventListener("copy", e => { const p = M._CopySelection(); if (p) { e.clipboardData.setData("text/plain", M.UTF16ToString(p)); e.preventDefault(); } keepSelected(); });
    kbd.addEventListener("cut", e => { const p = M._CutSelection(); if (p) { e.clipboardData.setData("text/plain", M.UTF16ToString(p)); e.preventDefault(); } keepSelected(); });
    kbd.addEventListener("paste", e => { const t = e.clipboardData.getData("text/plain"); e.preventDefault(); if (t) globalThis.__cupri.sendText(t, "KeyChar"); keepSelected(); });

    M._Init();
    startRenderer();
    // The app may want a different ceiling than the default; it can only say so once it exists.
    // From here sizeCanvas() re-asks on every sizing, so a per-device answer tracks the device.
    askCap = (d, w, h) => M._MaxDevicePixelRatioFor(d, w, h);
    sizeCanvas();
    { const p = M._EditKeyMap(); if (p) EK = JSON.parse(M.UTF16ToString(p)); }
    logBoot("Init ok");
    live = true;
    focusKbd();
    // An opening guess so a phone gets coarse styling on the FIRST paint; a real pointer corrects it.
    try { profile(window.matchMedia("(pointer: coarse)").matches); } catch { /* ancient browser */ }
    window.addEventListener("focus", focusKbd); // clipboard events still ride the kbd element — re-arm it
    // The browser can end fullscreen on its own (its Esc never reaches our key handler) — tell
    // the engine so an element-fullscreened video returns to its place in the layout.
    document.addEventListener("fullscreenchange", () => M._HostFullscreen(document.fullscreenElement ? 1 : 0));

    let firstTick = true;

    // ---- game controllers ---------------------------------------------------------------------
    // The Gamepad API has no events for buttons or axes: a page must POLL, which is why this lives
    // in the frame loop rather than beside the keyboard listeners. Standard-mapping indices — 12..15
    // are the D-pad, 0 is A, 1 is B.
    //
    // The D-pad and face buttons are sent as the KEYS they stand for, exactly as the desktop and
    // Android hosts do, so a pad inherits directional navigation, corner moves, activation and
    // overlay dismissal rather than getting a path of its own that could drift from the keyboard's.
    const PAD_KEYS = { 12: "ArrowUp", 13: "ArrowDown", 14: "ArrowLeft", 15: "ArrowRight", 0: "Enter", 1: "Escape" };
    const padHeld = new Map();   // "padIndex:button" -> was it down last frame
    let padAx = NaN, padAy = NaN;   // last stick reading forwarded

    // A tab that loses focus never sees the release of anything held: that event goes to
    // whoever gains focus. A direction left marked as held would make the next press read
    // as half of a corner for the rest of the session.
    window.addEventListener("blur", () => { padHeld.clear(); M._ReleaseAllKeys(); });

    // The browser counterpart of CUPRIFACE_KEY_DEBUG. A pad that "does nothing" has two
    // very different causes that look identical from outside: the page never sees it at
    // all (no permission, no gesture yet, unsupported mapping), or it sees it and maps it
    // wrongly. Connection is always announced; add ?padlog=1 for the per-event stream.
    const padLog = new URLSearchParams(location.search).has("padlog");
    window.addEventListener("gamepadconnected", (e) => {
        // The app, not just the console: a fallback reader needs to know whether to start. The name
        // rides the shared text buffer, which is how every string reaches this host.
        try {
            const id = e.gamepad.id;
            const p = M._TextBuffer(id.length);
            for (let i = 0; i < id.length; i++) M.HEAPU16[(p >> 1) + i] = id.charCodeAt(i);
            M._GamepadConnected(id.length, e.gamepad.mapping === "standard" ? 1 : 0);
        } catch { }
    });
    window.addEventListener("gamepadconnected", (e) => console.log(
        "[cupriface] gamepad connected:", e.gamepad.id,
        "mapping=" + (e.gamepad.mapping || "(non-standard)"),
        "buttons=" + e.gamepad.buttons.length, "axes=" + e.gamepad.axes.length));
    window.addEventListener("gamepaddisconnected",
        (e) => console.log("[cupriface] gamepad disconnected:", e.gamepad.id));

    let padCount = 0;                               // connected pads, as of the last poll
    function pollGamepads() {
        if (!navigator.getGamepads) return;        // older browser, or a page without the permission
        let pads;
        try { pads = navigator.getGamepads(); } catch { return; }
        let seen = 0;
        for (const pad of pads) {
            if (!pad || !pad.connected) continue;
            seen++;
            for (const index in PAD_KEYS) {
                const code = EK[PAD_KEYS[index]];
                if (code === undefined) continue;
                const button = pad.buttons[index];
                const down = !!(button && button.pressed);
                const key = pad.index + ":" + index;
                // Edges only. Sending a press per frame would race the selection across the panel
                // for one held button; sending the release is what lets the engine tell a pair
                // pressed TOGETHER from two pressed in turn.
                if (down !== (padHeld.get(key) === true)) {
                    if (padLog) console.log("[cupriface] pad button", index,
                        PAD_KEYS[index], down ? "down" : "up");
                    M._GamepadKey(code, down ? 1 : 0);
                    padHeld.set(key, down);
                }
            }
            // Axis 1 is the left stick's Y and the Gamepad API already defines it down-positive,
            // which is the engine's own convention — nothing is flipped on the way in. Safe every
            // frame: the driver edge-detects, and a stick at rest inside the deadzone does nothing.
            // Push DOWN and y must be positive — that is the one assumption in
            // controller support that cannot be checked without hardware.
            if (padLog && (pad.axes[0] || pad.axes[1]))
                console.log("[cupriface] pad stick", pad.axes[0].toFixed(2), pad.axes[1].toFixed(2));
            // Only when it CHANGED: a Steam Virtual Gamepad emits a near-identical neutral
            // sample every frame, and forwarding each one does the work of a push nobody made.
            const ax = pad.axes[0] || 0, ay = pad.axes[1] || 0;
            if (ax !== padAx || ay !== padAy) { padAx = ax; padAy = ay; M._GamepadStick(ax, ay); }
        }
        padCount = seen;
    }

    // ---- CupriApp.SleepWhenIdle: stopping the loop ---------------------------------------------
    // After each tick the host is asked how long the page may go without another. Zero, the
    // answer of every app that has not opted in, is the loop as it always was: a frame callback
    // on every refresh, most of which decide there is nothing to do. Anything else stops the
    // chain and sets a timer — the host's heartbeat, never more than a quarter of a second — and
    // the chain starts again when the timer fires or when any event reaches the page, whichever
    // is first.
    //
    // The listeners are on the window in the CAPTURE phase, so they see every event bound for
    // anything in the page (the canvas, the hidden textarea, the ARIA mirror, a video underlay)
    // before the handler that will act on it, and they are passive: all they do is restart the
    // chain. What is not a DOM event — a ResizeObserver, a media-query match — calls wake() by
    // name (sizeCanvas). What only the engine knows — an image that finished loading — is what
    // the heartbeat is for.
    //
    // The page lingers for a second after the last event before it stops, so the work an
    // input sets off (a clipboard read, a fetch) finds the loop still running when it lands.
    const LINGER_MS = 1000;
    let parked = 0;                       // the heartbeat timer while the chain is stopped
    let lastBusy = performance.now();     // the last event to reach the page
    let frames = 0;
    window.__frames = () => frames;       // diagnostics: frame callbacks run, painted or not
    wake = () => {
        lastBusy = performance.now();
        if (!parked) return;
        clearTimeout(parked);
        parked = 0;
        requestAnimationFrame(frame);
    };
    for (const type of ["pointerdown", "pointermove", "pointerup", "pointercancel", "wheel", "click", "contextmenu",
        "touchstart", "touchmove", "touchend", "keydown", "keyup", "beforeinput", "input",
        "compositionstart", "compositionupdate", "compositionend", "copy", "cut", "paste",
        "selectionchange", "focus", "blur", "focusin", "focusout", "dragenter", "dragover",
        "dragleave", "drop", "resize", "fullscreenchange", "visibilitychange", "gamepadconnected",
        "gamepaddisconnected", "webglcontextlost", "webglcontextrestored", "loadedmetadata",
        "loadeddata", "play", "pause", "seeked", "ended"])
        window.addEventListener(type, wake, { capture: true, passive: true });

    function frame(now) {
        frames++;
        try { pollGamepads(); } catch { /* a pad must never take the frame loop down */ }
        try {
            // On WebGL nothing is presented (js_present counts the CPU path's paints), so count here
            // and __paints() means the same thing on both renderers.
            // 2: the GPU failed inside that frame and C# has switched to the CPU; the canvas must be
            // swapped before the next Tick presents into it.
            const r = M._Tick(canvas.width, canvas.height, dprOf(), now);
            if (r === 2) useCpuCanvas(true);
            else if (r === 1 && renderer === "webgl") globalThis.__cupri.paints++;
            if (firstTick) { firstTick = false; logBoot("Tick ok"); }
        }
        catch (err) { showError("Tick", err); return; }
        let idle = 0;
        try { idle = M._IdleMs(padCount, now); } catch { /* a host without the call keeps its loop */ }
        if (idle > 0 && now - lastBusy >= LINGER_MS)
            parked = setTimeout(() => { parked = 0; requestAnimationFrame(frame); }, idle);
        else requestAnimationFrame(frame);
    }
    requestAnimationFrame(frame);
} catch (err) {
    showError("boot", err);
}
