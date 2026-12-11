using System.Diagnostics;
using System.Globalization;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;
using CupriFace.Binding;
using CupriFace.Components;
using CupriFace.Dom;
using CupriFace.Interaction;
using CupriFace.Layout;
using CupriFace.Paint;
using CupriFace.Resources;
using CupriFace.Style;
using CupriFace.Text;
using SkiaSharp;

namespace CupriFace;

/// <summary>
/// The public entry point: loads HTML + CSS, applies data binding, resolves styles,
/// and renders to a Skia canvas. Ties together Layers 1–5 of DESIGN.md.
/// </summary>
public sealed partial class CupriDocument : IDisposable
{
    // Not readonly only so ReplaceSource can swap them; nothing else writes either.
    private string _templateHtml;
    private string? _css;
    private object? _model;
    private ComponentRegistry? _components;

    private readonly FontService _fonts;
    private readonly LayoutEngine _layout;
    private readonly Painter _painter;
    private readonly SkiaRasterizer _rasterizer;
    private readonly Paint.ImageStore _images;

    private IDocument? _dom;
    private IDocument? _templateDom; // the template parsed once; each rebuild is made from it (see Rebuild)
    private TemplateInstance? _instance;   // makes each rebuild's bound DOM from _templateDom
    private int _instanceComponents;       // the registry version _instance was made for

    /// <summary>
    /// Whether a rebuild may keep the parts of the document that have not changed. <b>Default
    /// <c>true</c>.</b>
    ///
    /// <para>A rebuild makes the document again from the template and the model. With this on,
    /// each sizeable piece of the template — a page that can hide, a row of a list, any element
    /// with enough under it — is first compared with the one made last time: if every binding in
    /// it resolves to what it did then, and nothing has written to the old element since its
    /// components expanded, the old element is moved into the new document as it is, expanded
    /// components and all. One changed value then costs the pieces it is in, not the page.</para>
    ///
    /// <para>The document a rebuild ends with is the same either way; <see cref="LastRebuild"/>
    /// says how much was kept. Set it <c>false</c> to have everything visible made on every
    /// rebuild — to rule this out when something does not update, or for a component whose
    /// expansion reads more than its element and has been (wrongly) declared
    /// <see cref="Components.IStableExpansion"/>. Hidden parts are kept regardless: nothing in
    /// them is expanded, so there is nothing a component could have read.</para>
    /// </summary>
    public bool ReuseUnchangedMarkup { get; set; } = true;
    private Func<string, BindingEngine.VirtualListState>? _virtualStateFor;
    private Action<string, double>? _virtualScrollOverride;
    private RenderNode _root = null!;
    private List<CssRule> _rules = new();   // reused by ReStyle (hover/active without a full rebuild)
    private Dictionary<string, List<Keyframe>> _keyframes = new();

    /// <summary>The parsed <c>@keyframes</c>, for the checker. A keyframe's declarations never pass
    /// through the resolver's normal loop, so nothing else announces them — and <c>transform</c> is
    /// one of the few properties that animates, which makes a keyframes block the most likely place
    /// to find a value the engine cannot draw (#201).</summary>
    internal IReadOnlyDictionary<string, List<Keyframe>> ParsedKeyframes => _keyframes;
    private List<CssRule>? _cachedRules;    // parsed once (CSS is immutable) and reused every rebuild
    private Dictionary<string, List<Keyframe>>? _cachedKeyframes;
    private float _viewportWidth = 1024f;
    private float _viewportHeight = 768f;
    // The last size laid out, and whether the CURRENT tree has been laid out at it. A rebuild/restyle
    // produces a fresh tree with no geometry; hosts lay out once per frame and then dispatch input, so
    // input arriving before that frame would hit-test a tree whose boxes are all zero — see EnsureLaidOut.
    private float _laidOutWidth, _laidOutHeight;
    private bool _layoutDirty = true;
    private bool _hasMedia;
    // Set once any resolved declaration used vh/vw/vmin/vmax. Such a document must re-resolve when
    // the viewport changes, exactly as an @media one does — without this its viewport lengths stay
    // pinned to whatever size they were first resolved at (the default, before any host laid out).
    private bool _hasViewportUnits;
    private readonly Style.TransitionEngine _transitions = new();

    // Hover + drag + text-focus state
    private readonly List<IElement> _hoverChain = new();
    private IElement? _focusMarked;   // the element currently carrying data-focus for keyboard focus
    private readonly List<IElement> _activeChain = new(); // :active — the pressed element + ancestors
    private string? _focusKey;  // the focused field's bound path (survives rebuilds)
    private string _focusInputMode = "", _focusEnterHint = "", _focusPlaceholder = "";
    private bool _focusNumeric; // focused field is validated as a number
    private bool _focusMultiline; // focused field is a textarea (Enter inserts a newline)
    private bool _focusMask;    // focused field masks its text (data-mask, e.g. <cupri-password>)
    private bool _focusSubmitOnEnter; // focused field submits on Enter (Shift+Enter still inserts)
    private string? _focusTagList;    // focused field appends to this comma-separated path on Enter
    private int _maskRevealPos = -1;          // index of a masked char being briefly "peeked" after typing; -1 = none
    // IME composition (preedit): a marked range INSIDE _editBuffer — rendered underlined, never
    // committed to the model until the IME says so. -1 start = no composition.
    private int _compStart = -1;
    private int _compLen;
    private (string Value, int Caret, int Anchor)? _compUndo;   // pre-composition snapshot: ONE undo step per composition
    private double _maskRevealStart = double.NaN; // Animate() clock time the peek began (NaN = not yet stamped)
    private double? _focusMin, _focusMax; // numeric field bounds (for validation/clamping)
    private bool _focusRequired;          // focused field's validation rules (for the mid-edit red border)
    private string? _focusPattern;
    private int? _focusMinLen;
    private readonly HashSet<string> _touched = new(); // fields visited (blurred) → their error text may show
    private bool _validateAll;            // set by ValidateAll() (form submit) → show every field's error
    private string? _editBuffer; // raw text being edited (permissive); validated/committed on blur
    // The x a run of Up/Down is aiming for, in the row's own coordinates. Held across consecutive
    // vertical moves so passing through a short line does not drag the caret left with it; cleared
    // by anything else that moves the caret.
    private float? _caretGoalX;
    private int _caret;
    private int _selAnchor;      // selection anchor; selection is [min(anchor,caret), max]. anchor==caret ⇒ none.
    private int _listHi = -1;    // highlighted option index for a focused listbox field (combobox); -1 = none
    private int _gridHi = -1;    // highlighted cell index for an open [data-gridnav] overlay (datepicker); -1 = none
    private bool _textDrag;      // a mouse drag is extending the text selection
    private int _kbIndex = -1;      // keyboard focus: index into the focusable list (-1 = none)
    // A directional press held back for a moment in case its partner on the other axis is already
    // on the way: Right and Down pressed together should be ONE move to the corner, not two moves
    // through whatever happens to sit beside it. Null when nothing is waiting. Only used by the
    // timing fallback — a host that reports key-up does not need it; see DiagonalNavigation.
    private NavigationDirection? _pendingNav;
    private double _pendingNavAt = double.NaN;   // stamped on the first Animate after the press

    // Which directional keys are PHYSICALLY DOWN, and whether this host says so at all. A host that
    // reports key-up turns "were these two pressed together?" from a guess about timing into a fact
    // about state, which is the whole reason to want it.
    private readonly HashSet<NavigationDirection> _heldNav = [];
    // Where the last directional move started, so a corner press arriving while the first key is
    // still down can be re-scored from there instead of compounding onto its result.
    private int _navOriginIndex = -1;
    private NavigationDirection? _navOriginKey;
    private bool _focusVisible;     // show the focus ring? true after Tab, false after a mouse click
    private bool _dragging;
    // A live window drag (data-window-drag) and the point it was grabbed at, in window pixels.
    private bool _windowDrag;
    private float _windowDragX, _windowDragY;
    private float _dragX0, _dragInnerW, _dragPad;
    private double _dragMin, _dragMax;
    private string? _dragPath;
    private bool _caretMoved;           // caret changed since last render → scroll it into view once
    private RenderNode? _scrollDrag;    // scrollable node whose scrollbar thumb is being dragged
    // Drag-to-pan (data-drag-scroll): the node being panned, where the press started, and where its
    // scroll offsets were then. Held as a PATH — a rebuild between press and move would strand a
    // node reference. Not engaged until the pointer has travelled past the slop, so a press that
    // turns out to be a click still activates what it landed on.
    private string? _panPath;
    private float _panX0, _panY0, _panScrollX0, _panScrollY0;
    private bool _panEngaged;
    // OnRelease activation: what the press landed on, waiting to see whether it becomes a drag.
    private string? _pendingActivation;
    private float _pendingX, _pendingY;
    private const float PanSlopPx = 4f;
    private string? _scrollbarHotPath;  // the scrollbar the pointer is over (a path: the tree is rebuilt)
    private RenderNode? _scrollbarHotNode;
    private float _scrollDragY0, _scrollDragScroll0;
    // Each <cupri-virtual> list's scroll offset by its data-repeat path, so the next rebuild windows it to
    // the rows in view. Updated when a virtual list scrolls (which then rebuilds to re-window).
    private readonly Dictionary<string, double> _virtualScroll = new();
    // Measured row pitches (margin-box heights) per <cupri-virtual>, keyed like _virtualScroll and
    // index-aligned with the bound collection; ≤0 = never measured, so windowing falls back to the
    // item-height estimate. Filled by CaptureVirtualHeights after every layout; cleared when the
    // list's content width changes — rows are wrap-sized, so a resize invalidates every pitch (#67).
    private readonly Dictionary<string, List<float>> _virtualHeights = new();
    private readonly Dictionary<string, float> _virtualWidth = new();
    // Each <cupri-virtual height="auto"> list's measured content-box height, so the binder can
    // window off the box LAYOUT gave it rather than off an attribute. Same lifetime and keying as
    // the pitches above; see CaptureVirtualList.
    private readonly Dictionary<string, float> _virtualViewport = new();
    // Whether each virtual list sat at its bottom last frame — anchor="bottom" pins only while the
    // user is actually there, so one scroll up releases the pin until they return.
    private readonly Dictionary<string, bool> _virtualAtBottom = new();
    // Scroll offsets decided while BINDING (bottom anchoring, prepend compensation): the node they
    // belong to is only built afterwards — applied and synced into _virtualScroll after RestoreScroll.
    // Keys the binder pinned to the bottom also land in _virtualPinned, so the capture pass can snap
    // them to the REAL bottom once the layout knows it exactly.
    private readonly Dictionary<string, double> _pendingVirtualScroll = new();
    private readonly HashSet<string> _virtualPinned = new();
    // Scroll/resize state keyed by structural path, kept BEYOND the lifetime of any one tree: a
    // `display:none` page builds no children, so what it had cannot be captured when it is hidden.
    private readonly Dictionary<string, NodeState> _scrollMemory = new();
    private RenderNode? _resizeDrag;    // node whose resize grip is being dragged
    private float _resizeX0, _resizeY0, _resizeW0, _resizeH0;

    // Drag-to-reorder: the list being reordered, its item nodes, the source/target slot, the grab Y, each
    // item's original mid-line (for slot hit-testing), and the per-slot shift distance.
    // Drag-to-reorder — one list, or several columns of a kanban board (all .cupri-reorder lists under a
    // shared .cupri-board). The lifted card follows the pointer across columns; the source column closes
    // its gap and the target column opens one; on drop OnReorder carries the source + target lists.
    private RenderNode? _reorderList;      // the source column the drag started in
    private RenderNode? _reorderCard;      // the lifted card (Dragging = true)
    private List<RenderNode>? _reorderItems; // every card across the group's columns (for the ease pass)
    private readonly record struct ReorderCol(RenderNode List, List<RenderNode> Items, float[] Mids, float Left, float Right);
    private List<ReorderCol>? _reorderCols; // per-column geometry for target/gap computation
    private int _reorderFromCol, _reorderToCol, _reorderFrom, _reorderTo;
    private float _reorderX0, _reorderY0, _reorderShift;
    private double _reorderAnimT = double.NaN; // previous ease time, for frame-rate-independent smoothing
    private Action<ReorderEvent>? _onReorder;

    // Split pane: the two panels either side of the divider being dragged, the drag axis, the grab point,
    // and the pair's initial pixel sizes + total flex-grow (kept constant so other panels don't move).
    private RenderNode? _splitA, _splitB;
    private bool _splitVertical;
    private float _splitStart, _splitPA0, _splitPB0, _splitGSum;

    // The last pointer hit-test (from UpdateHover), reused by CursorAt so a host's move→cursor pair costs
    // one tree walk, not two. Valid only for the same coordinates on the SAME tree — _lastHitRoot guards
    // against a restyle/rebuild having replaced the nodes in between.
    private RenderNode? _lastHit, _lastHitRoot;
    private float _lastHitX = float.NaN, _lastHitY = float.NaN;

    // Table column resize: the bound width-list path, the dragged column, the grab origin (its content
    // width + pointer x), and the list as it stood when the drag began. All value types (the width list is
    // written to the model each move, which rebuilds), so nothing here dangles across the per-move rebuild.
    private string? _colPath;
    private int _colIndex;
    private float _colStartW, _colStartX, _colMaxW;
    private string[] _colList = [];

    /// <summary>Narrowest a dragged column may get — enough to stay grabbable and show a little content.</summary>
    private const float MinColumnW = 24f;

    /// <summary>A drag-to-reorder drop: the source list, the item's index in it (<see cref="From"/>), and the
    /// target index (<see cref="To"/>) in <see cref="ToList"/>. For a single list (or a within-column move)
    /// <see cref="ToList"/> equals <see cref="List"/>; across kanban columns they differ. Register a handler
    /// with <see cref="OnReorder"/>; it moves the item from the source list to the target.</summary>
    public readonly record struct ReorderEvent(IElement List, int From, int To, IElement ToList);
    public CupriDocument OnReorder(Action<ReorderEvent> handler) { _onReorder = handler; return this; }

    // ---- files dropped from outside the window ---------------------------------------------------
    // The counterpart to reorder: that drags WITHIN the window, this accepts what the OS (or the
    // browser) drags INTO it. Same shape deliberately — markup names the target with a class, the app
    // registers one handler, the event carries the IElement — because they are the same gesture as far
    // as the person doing it is concerned, and the boundary between them should not be visible.

    private Action<FileDropEvent>? _onFileDrop;
    private IElement? _dropTarget;   // currently carrying data-drop-over, cleared on leave/drop

    /// <summary>
    /// A drop of one or more files onto the window. <see cref="Target"/> is the nearest enclosing
    /// element carrying <c>cupri-drop</c>, or <b>null</b> when the drop landed somewhere no element
    /// claimed — which is not a failure: an app that accepts files anywhere on its window simply
    /// ignores it. <see cref="X"/>/<see cref="Y"/> are document coordinates, so they can be handed
    /// straight to <see cref="DumpTree"/>'s numbers or a hit test.
    /// </summary>
    public readonly record struct FileDropEvent(IElement? Target, float X, float Y, IReadOnlyList<DroppedFile> Files);

    /// <summary>Register the handler for files dropped on the window. Fluent, like
    /// <see cref="OnReorder"/>. The files arrive with their metadata already populated; their bytes
    /// are read asynchronously — see <see cref="DroppedFile"/> for why that split exists.</summary>
    public CupriDocument OnFileDrop(Action<FileDropEvent> handler) { _onFileDrop = handler; return this; }

    /// <summary>Whether anything would come of a drop — false when no handler is registered. Hosts ask
    /// before telling the platform they accept a drag, so a document that wants no files does not get
    /// a drop cursor over it.</summary>
    public bool AcceptsFileDrop => _onFileDrop is not null;

    /// <summary>
    /// The pointer is over the window mid-drag, carrying files. Marks the <c>cupri-drop</c> element
    /// under the point with <c>data-drop-over</c> (matched by <c>:drop-over</c> in CSS) so it can light
    /// up, exactly as <c>:hover</c> works. Returns true when something changed and a repaint is due.
    ///
    /// <para><b>Not every host can call this.</b> A browser reports drag-over continuously and so gets
    /// the highlight for free; SDL brackets the drag with begin/complete events and can poll; GLFW —
    /// our primary desktop window — reports the drop and nothing before it, so there the highlight
    /// never appears. That is why it is a separate entry point rather than something
    /// <see cref="DispatchFileDrop"/> implies: an app must look right when it is never called.</para>
    /// </summary>
    public bool DispatchDropOver(float x, float y)
    {
        EnsureLaidOut();
        if (!AcceptsFileDrop) return false;
        return Bump(SetDropTarget(DropTargetAt(Zc(x), Zc(y))));
    }

    /// <summary>The drag left the window, or was cancelled. Clears any <c>data-drop-over</c>.</summary>
    public bool DispatchDropLeave() => Bump(SetDropTarget(null));

    /// <summary>
    /// Files were dropped at (<paramref name="x"/>, <paramref name="y"/>). Clears the drag highlight
    /// and raises <see cref="OnFileDrop"/>.
    ///
    /// <para>The host supplies the point, because <b>no desktop platform puts one in the drop event</b>
    /// — SDL's carries a filename and a window id, GLFW's carries paths alone — so each host pairs the
    /// drop with a live cursor query. A host that genuinely cannot locate the pointer should pass the
    /// window centre rather than invent an offset; <see cref="FileDropEvent.Target"/> being wrong is
    /// worse than it being null.</para>
    /// </summary>
    public bool DispatchFileDrop(float x, float y, IReadOnlyList<DroppedFile> files)
    {
        ArgumentNullException.ThrowIfNull(files);
        EnsureLaidOut();
        float dx = Zc(x), dy = Zc(y);
        var target = DropTargetAt(dx, dy);
        var changed = SetDropTarget(null);
        if (files.Count > 0 && _onFileDrop is { } handler)
        {
            handler(new FileDropEvent(target?.Element, dx, dy, files));
            changed = true;   // a handler that changed the model needs the frame either way
        }
        return Bump(changed);
    }

    // The nearest ancestor of the hit node marked as a drop target. Null when nothing claimed the
    // point — a drop on bare background is still a drop, it just has no element to name.
    private RenderNode? DropTargetAt(float x, float y)
    {
        var n = HitTesting.HitTest(_root, x, y);
        while (n is not null && n.Element?.ClassList.Contains("cupri-drop") != true) n = n.Parent;
        return n;
    }

    // Move data-drop-over onto `node`'s element (or nowhere). Only the target itself is marked, not its
    // ancestors the way :hover chains — a drop lands on ONE thing, and lighting up every enclosing panel
    // as well would say otherwise.
    private bool SetDropTarget(RenderNode? node)
    {
        var el = node?.Element;
        if (ReferenceEquals(el, _dropTarget)) return false;
        _dropTarget?.RemoveAttribute("data-drop-over");
        _dropTarget = el;
        el?.SetAttribute("data-drop-over", "");
        ReStyle();
        return true;
    }

    // Right-click context menu (Cut/Copy/Paste/Select-all) over a text field. The engine owns
    // opening/positioning/rendering/dismissing it; the host performs the chosen clipboard action.
    private bool _ctxOpen;
    private float _ctxX, _ctxY;
    private bool _ctxHasSelection;  // enables Cut/Copy
    private bool _ctxHasText;       // enables Select All
    // A custom <cupri-context-menu> region's menu, opened at (_ctxX,_ctxY). Identified by the host's
    // document-order index (stable across rebuilds; element identity and generated ids are not). -1 = none.
    private int _ctxCustomIndex = -1;

    /// <summary>Raised when a context-menu item is chosen. The host performs the clipboard action
    /// (via <see cref="CopySelection"/>/<see cref="CutSelection"/>/<see cref="DispatchKey"/> +
    /// its own clipboard), keeping platform clipboard code out of the engine.</summary>
    public event Action<Interaction.ContextCommand>? ContextRequested;

    /// <summary>
    /// The document asks its host to put text on the clipboard — raised by a control carrying
    /// <c>data-cupri-copy</c>, such as the copy button on a <c>&lt;cupri-markdown&gt;</c> code block.
    ///
    /// <para>Separate from <see cref="ContextRequested"/> because that copies the SELECTION, and a
    /// copy button copies a specific string the user never selected. Every host already has a
    /// clipboard-write path for the context menu; this is the same path reached with text supplied
    /// rather than derived. A host that does not subscribe simply does not copy — so if you are
    /// writing a host, wire this alongside <c>ContextCommand.Copy</c>.</para>
    /// </summary>
    public event Action<string>? ClipboardWriteRequested;

    /// <summary>Raised when a link (<c>&lt;a href&gt;</c>) is activated with a non-anchor href (see
    /// <see cref="Interaction.NavigateEvent"/>). In-page <c>#anchor</c> links are scrolled into view by the
    /// engine and do not raise this. Multicast: an app can route internal hrefs (e.g. switch a view) while a
    /// host opens external ones in a browser — the engine itself opens nothing (that's a host concern).</summary>
    public event Action<Interaction.NavigateEvent>? Navigated;

    /// <summary>Raised when an element carrying <c>data-window-command</c> (e.g. a video's
    /// fullscreen button) is activated. The engine owns pixels, not the OS window — the host
    /// performs the command (desktop: window state; web: the Fullscreen API). Escape-to-exit is
    /// also host-side: when <see cref="DispatchKey"/> returns unhandled for Escape and the window
    /// is fullscreen, the host exits it (so overlays keep winning Escape first).</summary>
    public event Action<Interaction.WindowCommand>? WindowCommandRequested;

    /// <summary>Raised repeatedly while a drag is live on an element marked <c>data-window-drag</c>:
    /// the title bar a frameless window does not have. Carries how far the pointer has moved from
    /// where it was pressed, for the host to add to the window's position.
    ///
    /// <para>Same engine→host split as <see cref="WindowCommandRequested"/> — the engine owns pixels,
    /// not the OS window. A host with nothing to move (a browser page, an Android activity) simply
    /// does not subscribe, and the drag then does nothing rather than misbehaving.</para></summary>
    public event Action<Interaction.WindowMove>? WindowMoveRequested;

    /// <summary>The colour the page itself paints behind everything — <c>body</c>'s computed
    /// background, or the root's if the body is transparent. A host needs it for the surfaces the
    /// document does NOT paint: the strip a soft keyboard animates over, the bars a fullscreen
    /// window letterboxes with. Leaving those the platform default is why a dark app flashed white
    /// every time the keyboard opened. Transparent when the page genuinely has no background.</summary>
    public SkiaSharp.SKColor PageBackground
    {
        get
        {
            for (var n = _root; n is not null; n = n.Children.Count > 0 ? n.Children[0] : null)
            {
                if (n.Style.Background.Alpha > 0) return n.Style.Background;
                if (n.Tag is "body") break;              // don't descend into the app's own content
            }
            return SkiaSharp.SKColors.Transparent;
        }
    }

    /// <summary>Raise a clipboard/edit command as though the engine's own context menu had asked
    /// for it — the seam an Android IME's edit menu routes into, so a paste from the keyboard, from
    /// our menu and from Ctrl+V all take the same path through the host.</summary>
    public void RequestContextCommand(Interaction.ContextCommand command) =>
        ContextRequested?.Invoke(command);

    /// <summary>Raised when the app says a form was submitted. A password manager only offers to
    /// SAVE a new credential when the app tells it the entry is finished — filling is passive, but
    /// saving needs a moment declared. On Android the host answers this with
    /// <c>AutofillManager.Commit()</c>; elsewhere nothing listens and nothing breaks.</summary>
    public event Action? FormSubmitted;

    /// <summary>Declare that the user finished entering a form — the sign-in button, the last field
    /// of a wizard. Call it after the model has the final values.</summary>
    public void SubmitForm() => FormSubmitted?.Invoke();

    /// <summary>Ask the host for a window command from code — the same seam
    /// <c>data-window-command</c> uses, for apps whose own logic decides (a settings switch, a
    /// presentation mode, a kiosk that starts fullscreen). No-op when no host is listening, exactly
    /// like the attribute path: an embedded or headless consumer simply has no window to command.</summary>
    public void RequestWindowCommand(Interaction.WindowCommand command) =>
        WindowCommandRequested?.Invoke(command);

    // Engine-owned toast stack (doc.Toast). Each toast slides in, waits, then slides out and is removed —
    // driven by Animate. Entering/Leaving render off-screen; the flip to/from Shown is what the transition
    // engine animates (paint-only). Rendered bottom-right by InjectToaster + the ToasterComponent's CSS.
    private enum ToastPhase { Entering, Shown, Leaving }
    private sealed class ToastEntry { public string Msg = ""; public string Kind = ""; public ToastPhase Phase; public double T = double.NaN; }
    private readonly List<ToastEntry> _toasts = new();
    private const double ToastShowSeconds = 3.6, ToastExitSeconds = 0.36;
    private bool ToastsPending => _toasts.Count > 0;

    /// <summary>Raise a transient toast (bottom-right stack). <paramref name="kind"/> may be
    /// <c>"success"</c> or <c>"error"</c> to tint it. It slides in, sits a few seconds, then slides out.</summary>
    public void Toast(string message, string kind = "")
    {
        _toasts.Add(new ToastEntry { Msg = message, Kind = kind });
        Rebuild(); // render it (off-screen); Animate flips it in on the next frame
    }

    // Per-field undo/redo history (cleared on focus change). A snapshot of the edit buffer + caret.
    private readonly record struct EditState(string Buffer, int Caret, int Anchor);
    private readonly List<EditState> _undo = new();
    private readonly List<EditState> _redo = new();
    private bool _typingGroup;          // coalesce a run of printable chars into one undo step

    private CupriDocument(string html, string? css)
    {
        _templateHtml = html;
        _css = css;
        _fonts = new FontService();
        _images = new Paint.ImageStore();
        // An image decoded on a pool thread, or a surface frame published from a decoder's, is
        // something a frame should show and nothing else announces: see FrameRequested.
        _images.Arrived = () => FrameRequested?.Invoke();
        Surfaces.Arrived = () => FrameRequested?.Invoke();
        _layout = new LayoutEngine(_fonts, _images, Surfaces, Vectors);
        _painter = new Painter(_images, Surfaces, Vectors, Shaders) { RootShadersArePageLevel = true };
        // A shader registered, replaced or given a new uniform value changes what the retained
        // display list would draw, so it must not be replayed as it stands.
        Shaders.Changed = () => _inputsVersion++;
        _rasterizer = new SkiaRasterizer(_fonts);
    }

    /// <summary>Live pixel producers (video players, future 3D viewports), keyed by the element
    /// attribute <c>data-cupri-surface</c>. Backends register their sources here; a playing
    /// surface keeps the render loop live via <see cref="HasActiveAnimations"/>.</summary>
    public Paint.SurfaceRegistry Surfaces { get; } = new();

    /// <summary>Vector drawings by key — what <c>CupriFace.Svg</c> registers for an inline
    /// <c>&lt;svg&gt;</c>. Empty in an app that never draws one, and the engine links no SVG code
    /// either way: it knows how to paint a list of paths and nothing about the language.</summary>
    public Paint.VectorRegistry Vectors { get; } = new();

    /// <summary>
    /// SkSL shaders by name — what <c>background-image: shader(name)</c> and
    /// <c>filter: shader(name)</c> refer to. Register from code here, or declare one in the
    /// stylesheet as <c>@shader name { … }</c>.
    ///
    /// <para>A shader that declares <c>uniform float iTime</c> keeps the host drawing frames for
    /// as long as it is on screen (<see cref="HasActiveAnimations"/>); one that does not is
    /// painted once and costs nothing afterwards.</para>
    /// </summary>
    public Paint.ShaderRegistry Shaders { get; } = new();

    // What the last built frame said about its shaders: whether any reads the clock (the host
    // must keep drawing, and Animate must keep invalidating) or the pointer (a move must repaint
    // even when it changes no hover state).
    private bool _shadersUseTime, _shadersUsePointer;
    private double _shaderTime;
    // The pointer in document coordinates, for iMouse. Kept apart from _lastHitX/Y, which several
    // drag paths return before updating — and which are a hit-test cache, not a position.
    private float _pointerX, _pointerY, _pressX, _pressY;
    private bool _pointerDown;

    /// <summary>Hand the painter this frame's clock and pointer, for the shaders' uniforms.</summary>
    private void StampShaderInputs()
    {
        _painter.ShaderTime = (float)_shaderTime;
        _painter.PointerX = _pointerX; _painter.PointerY = _pointerY;
        _painter.PressX = _pressX; _painter.PressY = _pressY;
        _painter.PointerDown = _pointerDown;
    }

    /// <summary>
    /// <c>body { filter: shader(…) }</c> covers the PAGE: everything the frame draws, including
    /// the overlays, the caret and the focus ring, which are painted after — and outside — the
    /// body's own box. So it is wrapped around the finished list here, not pushed by the painter.
    /// </summary>
    private void WrapPageShaders(DisplayList list, float width, float height)
    {
        if (_root.Style.ShaderFilters is { Count: > 0 } page && width > 0 && height > 0)
            foreach (var use in page) // the first written is innermost, so each later one wraps it
                if (_painter.CallFor(use, 0, 0, width, height) is { } call)
                {
                    list.Insert(0, new PushShader(0, 0, width, height, call));
                    list.Add(new PopShader());
                }
        _shadersUseTime = _painter.ShadersUseTime;
        _shadersUsePointer = _painter.ShadersUsePointer;
    }

    /// <summary>Register the assembly used to resolve embedded media sources (a bare
    /// <c>src="Assets/logo.png"</c> on a <c>&lt;cupri-image&gt;</c> — and equally a
    /// <c>&lt;cupri-video&gt;</c>'s clip). Data URIs, URLs and file paths need no assembly.</summary>
    public CupriDocument UseImages(System.Reflection.Assembly assembly)
    {
        _images.SetAssembly(assembly);
        _sourceAssembly = assembly;
        return this;
    }

    private System.Reflection.Assembly? _sourceAssembly; // shared by image + video resolution

    /// <summary>
    /// The most decoded image data the document keeps, in bytes (width x height x 4 per image).
    /// <b>0, the default, keeps every image it has ever shown</b> — right for an application with
    /// its own fixed set of assets.
    ///
    /// <para>Set it for one that shows an open-ended stream of pictures (a feed, a chat with
    /// avatars and attachments, a catalogue): past the budget, the images that have been off
    /// screen longest are released, and loaded again if they come back. Nothing on screen is ever
    /// released. 64–128 MB is a reasonable figure for a phone.</para>
    /// </summary>
    public long ImageMemoryBudget
    {
        get => _images.BudgetBytes;
        set => _images.BudgetBytes = Math.Max(0, value);
    }

    /// <summary>
    /// Decode a <c>&lt;cupri-image&gt;</c> that is shown smaller than it is at about the size it is
    /// shown — the largest halving of it that still covers the device pixels it fills — instead of
    /// at full size. <b>Default <c>false</c></b>: every image is drawn from its full decode.
    ///
    /// <para>A 4000x3000 photo costs 48 MB decoded, wherever it is shown; as a 200-pixel thumbnail
    /// on a 3x phone it needs about 1.5 MB. Pair it with <see cref="ImageMemoryBudget"/> on a page
    /// of pictures: the budget then counts the small decodes, not the full ones. Layout still sees
    /// each image's real size; <c>object-fit: none</c> and background images use the full decode.
    /// The cost is a decode per size an image is shown at, and slightly different resampling.</para>
    /// </summary>
    public bool DecodeImagesAtDisplaySize
    {
        get => _images.DecodeAtDisplaySize;
        set
        {
            if (_images.DecodeAtDisplaySize == value) return;
            _images.DecodeAtDisplaySize = value;
            _inputsVersion++;                  // the retained display list names the old images
            InvalidateRetainedFrame();
        }
    }

    /// <summary>Policy for remote (<c>http(s)</c>) image URLs (https-only, size cap, host allow-list…).
    /// Defaults are strict; override to e.g. allow a specific host.</summary>
    public CupriDocument UseImageUrlOptions(Resources.CupriSourceOptions options)
    {
        _images.UrlOptions = options;
        return this;
    }

    // ---- Video wiring (<cupri-video> ↔ the host-registered backend) --------------------------
    // The engine owns the seam, not the codecs: a backend opens players; the document owns their
    // lifetime by structural presence — a player exists while its src appears in the DOM, and is
    // disposed when it no longer does (a hidden section stops its video).
    private Media.IVideoBackend? _videoBackend;
    private readonly Dictionary<string, Media.IVideoPlayer> _videoPlayers = new(StringComparer.Ordinal);
    // A control-only document may borrow a player owned by another document/backend. It can use
    // the ordinary <cupri-video> transport and input paths, but must never dispose the shared
    // decoder or unregister the surface it did not register.
    private readonly HashSet<string> _borrowedVideoPlayers = new(StringComparer.Ordinal);
    private string? _videoTrackPanelSource;
    private string? _videoChapterPanelSource;
    private int _videoStateChanged; // set (any thread) by Ended → consumed on the UI thread
    // …and WHICH source ended, because the consumer below iterates every player and would not
    // otherwise know. Written on the player's thread, drained on the UI one.
    private readonly System.Collections.Concurrent.ConcurrentQueue<string> _videoEndedSources = new();
    private readonly System.Collections.Concurrent.ConcurrentQueue<(string Source, bool PoppedOut)> _videoPopOutChanges = new();
    // The same, for tracks and chapters appearing. Both are announced by the backend whenever it
    // finishes parsing, which is its thread and not ours.
    private readonly System.Collections.Concurrent.ConcurrentQueue<string> _videoTracksFound = new();
    private readonly System.Collections.Concurrent.ConcurrentQueue<string> _videoChaptersFound = new();
    private string? _fullscreenVideo; // src of the video currently element-fullscreened (web model: one at most)
    private double _videoControlsHideAt = double.NaN;
    private bool _videoControlsHidden;

    /// <summary>
    /// How long a FULLSCREEN video's control bar stays up once playback is running, in seconds.
    /// Default 3. <b>Zero or less keeps it up for ever</b> — "off" means the bar does not leave,
    /// not that it leaves at once, which is what anyone disabling a timeout is asking for.
    ///
    /// <para>Only fullscreen, and only while PLAYING: a paused video keeps its controls, because
    /// there is nothing moving for them to be in the way of. Any tap or click brings the bar back
    /// and is swallowed, so the gesture that reveals it cannot also press what was under it.
    /// Leaving fullscreen always restores it.</para>
    ///
    /// <para>Set it per document, or for a whole application with
    /// <see cref="CupriApp.FullscreenControlsHideSeconds"/>.</para>
    /// </summary>
    public double FullscreenControlsHideSeconds { get; set; } = 3;

    /// <summary>
    /// How much of the scrollport to keep clear BEYOND a control that keyboard or controller focus
    /// has just scrolled into view, in document units. Default 48 — about one row.
    ///
    /// <para>Why a margin at all: scrolling only far enough to make the focused control visible
    /// parks it flush against the edge it came in from, which tells the user nothing about what
    /// comes next — and "what comes next" is exactly what they are about to press Down for. The
    /// margin is the glimpse of the row beyond.</para>
    ///
    /// <para>Zero scrolls only as far as it must; it does not switch scrolling off, because a
    /// selection nobody can see is not a selection. A margin larger than the scrollport cannot be
    /// honoured on both sides at once, and visibility wins — the control is never pushed off-screen
    /// to satisfy an impossible request.</para>
    ///
    /// <para>Only KEYBOARD and CONTROLLER focus scrolls. A pointer cannot click what it cannot see,
    /// so a mouse click never moves the view. Set it for a whole application with
    /// <see cref="CupriApp.FocusScrollMargin"/>.</para>
    /// </summary>
    public float FocusScrollMargin { get; set; } = 48;

    /// <summary>Allow an unmuted video with <c>autoplay</c> to start immediately. The default is
    /// false because browsers reject audible autoplay; native applications may opt in explicitly.</summary>
    public bool AllowUnmutedVideoAutoplay { get; set; }

    /// <summary>Register the video backend (host composition root — see <see cref="Media.IVideoBackend"/>).</summary>
    private List<Action<AngleSharp.Dom.IDocument>>? _rebuiltHandlers;

    /// <summary>Run <paramref name="handler"/> after every rebuild, once components have expanded and
    /// bindings are concrete — the same moment the engine wires its own video players.
    ///
    /// <para>This is what a surface producer living outside the engine needs. Registering an
    /// <see cref="Paint.ISurfaceSource"/> is only half of it; something has to notice that an element
    /// asking for one has appeared, and that another's element has gone, and the DOM is rebuilt on
    /// every keystroke and every model change. Without this an optional package can ship a component
    /// that expands correctly and renders nothing forever.</para>
    ///
    /// <para>Handlers see the DOM the frame is about to be built from, so mutating it is allowed and
    /// is how a producer publishes what it learned (a natural size, a poster). Keep it cheap: this runs
    /// on the rebuild path, which is also the typing path.</para></summary>
    public CupriDocument OnRebuilt(Action<AngleSharp.Dom.IDocument> handler)
    {
        (_rebuiltHandlers ??= []).Add(handler);
        Rebuild();                     // wire whatever is already in the tree
        return this;
    }

    public CupriDocument UseVideo(Media.IVideoBackend backend)
    {
        _videoBackend = backend;
        Rebuild(); // wire any <cupri-video> already in the tree
        return this;
    }

    /// <summary>Bind an existing player to a control-only <c>&lt;cupri-video&gt;</c> with the given
    /// source. The document borrows the player: it uses the normal HTML controls and input logic,
    /// but neither owns nor disposes the decoder and does not register its video surface.</summary>
    /// <remarks>This is intended for secondary native chrome such as a picture-in-picture window
    /// which must present the same transport as the owning document without opening a second
    /// player. The source must match the control element's <c>src</c>.</remarks>
    public CupriDocument UseVideoControls(string source, Media.IVideoPlayer player)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(source);
        ArgumentNullException.ThrowIfNull(player);
        if (_videoPlayers.TryGetValue(source, out var existing))
        {
            if (_borrowedVideoPlayers.Contains(source) && ReferenceEquals(existing, player)) return this;
            throw new InvalidOperationException($"A video player is already registered for '{source}'.");
        }
        _videoPlayers[source] = player;
        _borrowedVideoPlayers.Add(source);
        Rebuild();
        return this;
    }

    /// <summary>
    /// Raised on the UI thread when a video's backend discovers or changes its selectable media
    /// tracks, carrying its <c>src</c>. Deferred to <see cref="ConsumeImageArrived"/> for the same
    /// reasons as <see cref="VideoEnded"/>, and for one more: a backend that already knows its
    /// tracks announces them while the player is being opened, which happens DURING a rebuild —
    /// so a handler that called <see cref="Refresh"/> used to re-enter the rebuild it was raised
    /// from. The cost is that this first notification now arrives a frame later than it did.
    /// </summary>
    public event Action<string>? VideoTracksChanged;

    /// <summary>Raised on the UI thread when a host's own pop-out chrome changes a video's docked
    /// state — the user closing its window, for instance, rather than the document asking.</summary>
    public event Action<string, bool>? VideoPopOutStateChanged;

    /// <inheritdoc cref="VideoTracksChanged"/>
    /// <summary>Raised on the UI thread when a video's backend discovers chapters or changes the
    /// current chapter. Same deferral, same reasons.</summary>
    public event Action<string>? VideoChaptersChanged;

    /// <summary>Raised on the UI thread when transport, position, volume, or selected tracks change.
    /// Applications can persist this portable snapshot without depending on a concrete backend.</summary>
    public event Action<Media.VideoPlaybackState>? VideoPlaybackStateChanged;

    /// <summary>
    /// Raised on the UI thread when a video reaches its natural end, carrying its <c>src</c>.
    ///
    /// <para>A backend reports the end on whatever thread it decodes on, so this is deferred to the
    /// same pump that already reacts to it (<see cref="ConsumeImageArrived"/>) rather than handed
    /// straight on. Starting the next item in a playlist is the whole point of this event, and
    /// doing that means touching the document — which from a decoder thread takes the process down
    /// rather than failing cleanly.</para>
    ///
    /// <para>It is raised BEFORE the rebuild that follows, so a handler that swaps the source has
    /// it reflected in the same frame instead of the next one.</para>
    /// </summary>
    public event Action<string>? VideoEnded;

    /// <summary>Record a notice for the UI thread to hand on. Enqueued BEFORE the flag, so the
    /// pump can never find the flag set with nothing behind it.</summary>
    private void QueueVideoNotice(System.Collections.Concurrent.ConcurrentQueue<string> queue, string src)
    {
        queue.Enqueue(src);
        VideoStateChanged();
    }

    /// <summary>Something about a video changed on its own thread: flag it for the next host
    /// poll, and wake a host that has stopped polling.</summary>
    private void VideoStateChanged()
    {
        System.Threading.Interlocked.Exchange(ref _videoStateChanged, 1);
        FrameRequested?.Invoke();
    }

    public Media.VideoPlaybackState? GetVideoPlaybackState(string source) =>
        _videoPlayers.TryGetValue(source, out var player) ? SnapshotVideoState(source, player) : null;

    /// <summary>Toggle an already-open video's transport by source. This lets an application
    /// provide compact or remote transport chrome outside the video element without opening a
    /// second player.</summary>
    public bool ToggleVideoPlayback(string source)
    {
        if (!_videoPlayers.TryGetValue(source, out var player)) return false;
        if (player.Playing) player.Pause(); else player.Play();
        NotifyVideoPlaybackState(source, player);
        Rebuild();
        return true;
    }

    /// <summary>Apply the focused desktop player's conventional playback keys to an already-open
    /// video: Left/Right seek 10 seconds (five minutes with Shift), Up/Down change volume by five
    /// percentage points, and Space toggles playback.</summary>
    /// <remarks>This method deliberately does not install or imply a global shortcut. A desktop
    /// host calls it only for a focused fullscreen player window; ordinary embedded
    /// document input therefore keeps its existing navigation behaviour.</remarks>
    public bool DispatchVideoPlaybackShortcut(string source, Interaction.EditKey key,
        Interaction.KeyMods mods = Interaction.KeyMods.None)
    {
        if (!_videoPlayers.TryGetValue(source, out var player)) return false;
        switch (key)
        {
            case Interaction.EditKey.Left:
            case Interaction.EditKey.Right:
                var seconds = mods.HasFlag(Interaction.KeyMods.Shift) ? 300d : 10d;
                var target = player.Position + (key == Interaction.EditKey.Left ? -seconds : seconds);
                player.Position = Math.Clamp(target, 0, player.Duration > 0 ? player.Duration : double.MaxValue);
                break;
            case Interaction.EditKey.Up:
                player.Volume = Math.Clamp(player.Volume + 0.05, 0, 1);
                break;
            case Interaction.EditKey.Down:
                player.Volume = Math.Clamp(player.Volume - 0.05, 0, 1);
                break;
            case Interaction.EditKey.Space:
                if (player.Playing) player.Pause(); else player.Play();
                break;
            default:
                return false;
        }
        NotifyVideoPlaybackState(source, player);
        Rebuild();
        return true;
    }

    /// <summary>Apply a playback shortcut only when this document currently owns an
    /// element-fullscreen video. Desktop hosts use this gate before ordinary document input.</summary>
    public bool DispatchFullscreenVideoPlaybackShortcut(Interaction.EditKey key,
        Interaction.KeyMods mods = Interaction.KeyMods.None) =>
        _fullscreenVideo is { } source && DispatchVideoPlaybackShortcut(source, key, mods);

    /// <summary>Toggle an already-rendered video between element and host fullscreen. The source
    /// must still be present in the document; a decoder is not required.</summary>
    public bool ToggleVideoFullscreen(string source)
    {
        if (!_videoPlayers.ContainsKey(source)) return false;
        return ToggleVideoFullscreenCore(source);
    }

    /// <summary>Move a capable player's existing native output into or out of a host-provided
    /// pop-out window. Returns false when the backend does not offer that capability.</summary>
    /// <remarks>The engine ships no pop-out window of its own: this is the seam a host or
    /// application implements (see <see cref="Media.IVideoPopOutPlayer"/>), because a pop-out is
    /// native window chrome and every platform's is different.</remarks>
    public bool SetVideoPoppedOut(string source, bool poppedOut)
    {
        if (!_videoPlayers.TryGetValue(source, out var player) || player is not Media.IVideoPopOutPlayer popOut)
            return false;
        // Element fullscreen is a contract between this document and its host window. Moving the
        // decoder to a second native window without releasing that contract leaves the application
        // fullscreen around an empty-looking video element. Exit first, while the original host
        // still owns the surface, then hand the same player over.
        if (poppedOut && string.Equals(_fullscreenVideo, source, StringComparison.Ordinal))
            ToggleVideoFullscreenCore(source);
        var changed = popOut.SetPoppedOut(poppedOut);
        if (changed) Rebuild();
        return changed;
    }

    /// <summary>Whether <paramref name="source"/> is currently showing in a host pop-out.</summary>
    public bool IsVideoPoppedOut(string source) =>
        _videoPlayers.TryGetValue(source, out var player)
        && player is Media.IVideoPopOutPlayer { IsPoppedOut: true };

    public bool RestoreVideoPlaybackState(string source, Media.VideoPlaybackState state)
    {
        if (!_videoPlayers.TryGetValue(source, out var player)) return false;
        player.Muted = state.Muted;
        player.Volume = Math.Clamp(state.Volume, 0, 1);
        player.Position = Math.Max(0, state.PositionSeconds);
        if (state.Playing) player.Play(); else player.Pause();
        if (player is Media.IVideoTrackSelector tracks)
        {
            if (state.AudioTrackId is { } audioTrackId) tracks.SelectAudioTrack(audioTrackId);
            if (state.SubtitleTrackId is { } subtitleTrackId) tracks.SelectSubtitleTrack(subtitleTrackId);
        }
        NotifyVideoPlaybackState(source, player);
        Rebuild();
        return true;
    }

    public IReadOnlyList<Media.VideoTrack> GetVideoAudioTracks(string source) =>
        _videoPlayers.TryGetValue(source, out var player) && player is Media.IVideoTrackSelector tracks
            ? tracks.AudioTracks
            : Array.Empty<Media.VideoTrack>();

    public IReadOnlyList<Media.VideoTrack> GetVideoSubtitleTracks(string source) =>
        _videoPlayers.TryGetValue(source, out var player) && player is Media.IVideoTrackSelector tracks
            ? tracks.SubtitleTracks
            : Array.Empty<Media.VideoTrack>();

    public int? GetSelectedVideoAudioTrack(string source) =>
        _videoPlayers.TryGetValue(source, out var player) && player is Media.IVideoTrackSelector tracks
            ? tracks.SelectedAudioTrack
            : null;

    public int? GetSelectedVideoSubtitleTrack(string source) =>
        _videoPlayers.TryGetValue(source, out var player) && player is Media.IVideoTrackSelector tracks
            ? tracks.SelectedSubtitleTrack
            : null;

    public bool SelectVideoAudioTrack(string source, int trackId) => SelectVideoTrack(source, trackId, audio: true);

    public bool SelectVideoSubtitleTrack(string source, int trackId) => SelectVideoTrack(source, trackId, audio: false);

    public IReadOnlyList<Media.VideoChapter> GetVideoChapters(string source) =>
        _videoPlayers.TryGetValue(source, out var player) && player is Media.IVideoChapterProvider chapters
            ? chapters.Chapters
            : Array.Empty<Media.VideoChapter>();

    public int? GetSelectedVideoChapter(string source) =>
        _videoPlayers.TryGetValue(source, out var player) && player is Media.IVideoChapterProvider chapters
            ? chapters.SelectedChapter
            : null;

    public bool SelectVideoChapter(string source, int chapterIndex)
    {
        if (!_videoPlayers.TryGetValue(source, out var player) || player is not Media.IVideoChapterProvider chapters)
            return false;
        var selected = chapters.SelectChapter(chapterIndex);
        if (selected)
        {
            NotifyVideoPlaybackState(source, player);
            Rebuild();
        }
        return selected;
    }

    private bool SelectVideoTrack(string source, int trackId, bool audio)
    {
        if (!_videoPlayers.TryGetValue(source, out var player) || player is not Media.IVideoTrackSelector tracks)
            return false;
        var selected = audio ? tracks.SelectAudioTrack(trackId) : tracks.SelectSubtitleTrack(trackId);
        if (selected)
        {
            NotifyVideoPlaybackState(source, player);
            Rebuild();
        }
        return selected;
    }

    private static Media.VideoPlaybackState SnapshotVideoState(string source, Media.IVideoPlayer player)
    {
        var tracks = player as Media.IVideoTrackSelector;
        return new Media.VideoPlaybackState(
            source,
            player.Position,
            player.Duration,
            player.Playing,
            player.Muted,
            player.Volume,
            tracks?.SelectedAudioTrack,
            tracks?.SelectedSubtitleTrack);
    }

    private void NotifyVideoPlaybackState(string source, Media.IVideoPlayer player) =>
        VideoPlaybackStateChanged?.Invoke(SnapshotVideoState(source, player));

    // Runs each rebuild, right after component expansion: open/adopt a player per visible source,
    // reflect its transport state into the fresh DOM's controls, retire players whose element is
    // gone. (Expansion skips display:none subtrees, so switching a section away stops its video.)
    private void SyncVideos(AngleSharp.Dom.IDocument dom)
    {
        HashSet<string>? seen = null;
        foreach (var el in dom.QuerySelectorAll("[data-cupri-video]"))
        {
            if (el.GetAttribute("data-cupri-video") is not { Length: > 0 } src) continue;
            (seen ??= new HashSet<string>(StringComparer.Ordinal)).Add(src);
            if (GetOrOpenPlayer(src, el) is { } player)
            {
                Components.Controls.VideoComponent.SyncControls(el, player);
                Components.Controls.VideoComponent.SyncTracks(el, src, player as Media.IVideoTrackSelector);
                Components.Controls.VideoComponent.SyncChapters(el, player as Media.IVideoChapterProvider, player.Duration);
                Components.Controls.VideoComponent.SyncPopOut(el, src, player as Media.IVideoPopOutPlayer);
            }
            else
            {
                Components.Controls.VideoComponent.MarkInert(el);   // no backend: honest controls
                Components.Controls.VideoComponent.SyncTracks(el, src, null);
                Components.Controls.VideoComponent.SyncChapters(el, null, 0);
                Components.Controls.VideoComponent.SyncPopOut(el, src, null);
            }
            // The fresh DOM starts windowed; re-mark the fullscreen one each rebuild.
            if (src == _fullscreenVideo)
                Components.Controls.VideoComponent.ApplyFullscreenState(el, _videoControlsHidden);
        }

        // Each companion track form, refreshed against its video's player — including the ones whose
        // src names no player, which is how "No selectable tracks" is reached rather than a stale list.
        foreach (var el in dom.QuerySelectorAll("[data-video-track-controls]"))
        {
            var src = el.GetAttribute("data-video-track-controls") ?? "";
            _videoPlayers.TryGetValue(src, out var player);
            Components.Controls.VideoTracksComponent.Sync(
                el,
                src,
                player as Media.IVideoTrackSelector,
                string.Equals(src, _videoTrackPanelSource, StringComparison.Ordinal));
        }

        foreach (var el in dom.QuerySelectorAll("[data-video-chapter-controls]"))
        {
            var src = el.GetAttribute("data-video-chapter-controls") ?? "";
            _videoPlayers.TryGetValue(src, out var player);
            Components.Controls.VideoChaptersComponent.Sync(
                el,
                src,
                player as Media.IVideoChapterProvider,
                string.Equals(src, _videoChapterPanelSource, StringComparison.Ordinal));
        }

        // The fullscreen video's element left the DOM (section switched away) — nothing is
        // fullscreen any more; the WINDOW state is the host's, released via the same event.
        if (_fullscreenVideo is not null && (seen is null || !seen.Contains(_fullscreenVideo)))
        {
            _fullscreenVideo = null;
            WindowCommandRequested?.Invoke(Interaction.WindowCommand.ExitFullscreen);
        }

        if (_videoPlayers.Count == 0) return;
        List<string>? gone = null;
        foreach (var src in _videoPlayers.Keys)
            if (seen is null || !seen.Contains(src)) (gone ??= new List<string>()).Add(src);
        if (gone is null) return;
        foreach (var src in gone)
        {
            NotifyVideoPlaybackState(src, _videoPlayers[src]);
            if (!_borrowedVideoPlayers.Remove(src))
            {
                try { _videoPlayers[src].Dispose(); } catch { /* a dying decoder must not kill the rebuild */ }
                Surfaces.Unregister("video:" + src);
            }
            _videoPlayers.Remove(src);
            if (string.Equals(_videoTrackPanelSource, src, StringComparison.Ordinal))
                _videoTrackPanelSource = null;
            if (string.Equals(_videoChapterPanelSource, src, StringComparison.Ordinal))
                _videoChapterPanelSource = null;
        }
    }

    private Media.IVideoPlayer? GetOrOpenPlayer(string src, AngleSharp.Dom.IElement el)
    {
        if (_videoPlayers.TryGetValue(src, out var existing)) return existing;
        if (_videoBackend is null) return null; // no backend on this host — poster only

        Media.IVideoPlayer player;
        // The source carries the SAME resolution pipeline images use (embedded / file / data: /
        // policied https) — the developer picks the scheme, every backend honours it.
        var source = new Media.VideoSource(src, _sourceAssembly, _images.UrlOptions);
        try { player = _videoBackend.Open(source); }
        catch { return null; } // an unusable source must not take the app down; the poster stays

        _videoPlayers[src] = player;
        Surfaces.Register("video:" + src, player.Surface);
        player.Ended += () => QueueVideoNotice(_videoEndedSources, src);
        if (player is Media.IVideoTrackSelector tracks)
        {
            tracks.TracksChanged += () => QueueVideoNotice(_videoTracksFound, src);
            if (tracks.AudioTracks.Count > 0 || tracks.SubtitleTracks.Count > 0)
                QueueVideoNotice(_videoTracksFound, src);
        }
        if (player is Media.IVideoChapterProvider chapters)
        {
            chapters.ChaptersChanged += () => QueueVideoNotice(_videoChaptersFound, src);
            if (chapters.Chapters.Count > 0) QueueVideoNotice(_videoChaptersFound, src);
        }
        if (player is Media.IVideoPopOutStateNotifier popOutNotifier)
            popOutNotifier.PoppedOutChanged += poppedOut =>
            {
                _videoPopOutChanges.Enqueue((src, poppedOut));
                VideoStateChanged();
            };
        if (player is Media.IVideoBufferingState buffering)
            buffering.BufferingChanged += VideoStateChanged;
        player.Loop = el.HasAttribute("data-video-loop");
        player.Muted = el.HasAttribute("data-video-muted");
        // Browsers reject audible autoplay, so muted remains the portable default. A native app can
        // explicitly allow audible autoplay without weakening the default used by web hosts.
        if (el.HasAttribute("data-video-autoplay") && (player.Muted || AllowUnmutedVideoAutoplay))
            player.Play();
        NotifyVideoPlaybackState(src, player);
        return player;
    }

    // Transport commands from the controls / the frame itself. DELIBERATELY synchronous inside
    // input dispatch: the web backend needs the user gesture still on the stack when the call
    // reaches video.play() (browsers refuse unmuted playback otherwise).
    private bool VideoCommand(RenderNode node, string cmd)
    {
        string? src = null;
        for (var n = node; n is not null; n = n.Parent)
            if (n.Element?.GetAttribute("data-cupri-video") is { Length: > 0 } s) { src = s; break; }
        if (src is null) return false;

        // Fullscreen is the video's OWN fullscreen (web semantics): the element covers the
        // viewport in the top layer AND the window goes OS-fullscreen — together they make the
        // video fill the screen. Needs no decoder (a poster fullscreens fine), so it's handled
        // before the player lookup; still synchronous inside the input dispatch, because the web
        // host's requestFullscreen demands the user gesture on the stack.
        if (cmd == "fullscreen") return ToggleVideoFullscreenCore(src);
        if (!_videoPlayers.TryGetValue(src, out var player)) return false;

        switch (cmd)
        {
            case "mute": player.Muted = !player.Muted; break;
            case "play": player.Play(); break;
            case "pause": player.Pause(); break;
            default: if (player.Playing) player.Pause(); else player.Play(); break;
        }
        NotifyVideoPlaybackState(src, player);
        Rebuild(); // the controls' glyphs + labels reflect the new state
        return true;
    }

    private bool ToggleVideoFullscreenCore(string source)
    {
        var entering = _fullscreenVideo != source;
        _fullscreenVideo = entering ? source : null;
        _videoControlsHidden = false;
        _videoControlsHideAt = double.NaN;
        WindowCommandRequested?.Invoke(entering
            ? Interaction.WindowCommand.EnterFullscreen
            : Interaction.WindowCommand.ExitFullscreen);
        Rebuild();
        return true;
    }

    /// <summary>A click on the opt-in track UI: the companion form's open/close toggle, or one
    /// audio/subtitle choice from either the form or the video's context menu. A disabled entry
    /// ("No selectable tracks") reports handled so the click does not fall through to the
    /// transport underneath it.</summary>
    private bool VideoTrackAction(AngleSharp.Dom.IElement el)
    {
        if (el.HasAttribute("data-video-track-disabled")) return true;
        if (el.GetAttribute("data-video-track-toggle") is { } toggleSource)
        {
            _videoTrackPanelSource = string.Equals(_videoTrackPanelSource, toggleSource, StringComparison.Ordinal)
                ? null
                : toggleSource;
            Rebuild();
            return true;
        }
        if (el.GetAttribute("data-video-track-source") is not { } source ||
            el.GetAttribute("data-video-track-kind") is not { } kind ||
            !int.TryParse(el.GetAttribute("data-video-track-id"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var trackId))
            return false;

        var selected = string.Equals(kind, "audio", StringComparison.Ordinal)
            ? SelectVideoAudioTrack(source, trackId)
            : string.Equals(kind, "subtitle", StringComparison.Ordinal) && SelectVideoSubtitleTrack(source, trackId);
        return selected;
    }

    private bool VideoPopOutAction(AngleSharp.Dom.IElement el)
    {
        if (el.GetAttribute("data-video-popout-source") is not { Length: > 0 } source) return false;
        if (!_videoPlayers.TryGetValue(source, out var player) || player is not Media.IVideoPopOutPlayer popOut)
            return true;   // the item is only built for a capable player; swallow a stale click
        SetVideoPoppedOut(source, !popOut.IsPoppedOut);
        return true;
    }

    private bool VideoChapterAction(AngleSharp.Dom.IElement el)
    {
        if (el.HasAttribute("data-video-chapter-disabled")) return true;
        if (el.GetAttribute("data-video-chapter-toggle") is { } toggleSource)
        {
            _videoChapterPanelSource = string.Equals(_videoChapterPanelSource, toggleSource, StringComparison.Ordinal)
                ? null
                : toggleSource;
            Rebuild();
            return true;
        }
        if (el.GetAttribute("data-video-chapter-source") is not { } source ||
            !int.TryParse(el.GetAttribute("data-video-chapter-id"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var chapterId))
            return false;
        return SelectVideoChapter(source, chapterId);
    }

    /// <summary>The host's fullscreen state changed OUTSIDE the engine's own commands — the
    /// browser's Esc key ends fullscreen without the engine ever seeing a keystroke. Hosts call
    /// this from their fullscreen-change notification; leaving fullscreen releases any
    /// element-fullscreened video back into the layout.</summary>
    public void NotifyHostFullscreen(bool active, string? videoSource = null)
    {
        if (active)
        {
            if (string.IsNullOrWhiteSpace(videoSource) || !_videoPlayers.ContainsKey(videoSource)) return;
            _fullscreenVideo = videoSource;
        }
        else
        {
            if (_fullscreenVideo is null) return;
            _fullscreenVideo = null;
        }
        _videoControlsHidden = false;
        _videoControlsHideAt = double.NaN;
        Rebuild();
    }

    /// <summary>True (once, then reset) if a background image load finished — or a live surface
    /// published a frame / (un)registered — since the last call. A render-on-demand host repaints
    /// when this returns true, so an async image appears and a paused video shows its seek frame.
    /// (Single pipe on purpose: both sides must consume their flag every poll.) Also the UI-thread
    /// reaction point for a video reaching its end (raised on the player's thread): the rebuild
    /// here flips its controls back to "Play".</summary>
    public bool ConsumeImageArrived()
    {
        if (System.Threading.Interlocked.Exchange(ref _videoStateChanged, 0) == 1)
        {
            foreach (var (src, player) in _videoPlayers)
                NotifyVideoPlaybackState(src, player);
            while (_videoTracksFound.TryDequeue(out var tracked)) VideoTracksChanged?.Invoke(tracked);
            while (_videoChaptersFound.TryDequeue(out var chaptered)) VideoChaptersChanged?.Invoke(chaptered);
            while (_videoPopOutChanges.TryDequeue(out var popOut))
                VideoPopOutStateChanged?.Invoke(popOut.Source, popOut.PoppedOut);
            while (_videoEndedSources.TryDequeue(out var ended)) VideoEnded?.Invoke(ended);
            Rebuild();
            return true;
        }
        // The seek bar's clocks and fill live in the DOM, which only changes on rebuilds — but
        // Position advances continuously while playing (frames ride the fast path and rebuild
        // nothing). Reflect it about once a second: one ordinary rebuild per second per playing
        // video, with the fast path carrying every frame in between.
        foreach (var (src, player) in _videoPlayers)
        {
            if (!player.Playing) continue;
            var pos = player.Position;
            if (Math.Abs(pos - _reflectedPositions.GetValueOrDefault(src, -10)) < 0.95) continue;
            _reflectedPositions[src] = pos;
            NotifyVideoPlaybackState(src, player);
            Rebuild();
            return true;
        }
        // A loaded IMAGE changes the display list (DrawImage captures at build time) — invalidate
        // the fast path. A live-surface frame does NOT (DrawSurface resolves at raster time):
        // that's exactly the case the fast path exists for, so it must not bump.
        var image = _images.TakeArrived();
        if (image) _inputsVersion++;
        return image | Surfaces.TakeArrived();
    }

    private readonly Dictionary<string, double> _reflectedPositions = new(StringComparer.Ordinal);

    public RenderNode Root => _root;

    /// <summary>Dev aid: outline every element's box on top of the paint (scroll containers in blue),
    /// to inspect layout in the live window. Off by default.</summary>
    public bool DebugOverlay { get => _painter.DebugOutline; set { _painter.DebugOutline = value; _inputsVersion++; } }

    /// <summary>Parse an HTML document and an optional external stylesheet.</summary>
    public static CupriDocument Load(string html, string? css = null)
    {
        var doc = new CupriDocument(html, css);
        doc.Rebuild();
        return doc;
    }

    /// <summary>
    /// Replace the markup and stylesheet of a LIVE document — the hot-reload entry point.
    ///
    /// <para>Everything that is state rather than source survives: the bound model (so every value a
    /// user typed, every flag a click set), focus, scroll positions, zoom, registered click handlers
    /// and fonts. That is most of what a hot reload has to preserve, and it comes for free here
    /// because a document is rebuilt from template + model on every interaction anyway; this only
    /// changes which template.</para>
    ///
    /// <para>Pass <paramref name="css"/> as null to keep the current stylesheet. A change of either
    /// re-parses the rules, <c>@keyframes</c>, <c>@shader</c> and <c>@font-face</c> blocks, and
    /// invalidates the retained frame so the next render is a full one. Calling it with the text the
    /// document already has is cheap and returns false.</para>
    ///
    /// <para>Like every other member but <see cref="Post"/>, call it on the thread that renders. A
    /// file watcher should <c>doc.Post(() =&gt; doc.ReplaceSource(html, css))</c>.</para>
    /// </summary>
    /// <returns>Whether anything changed.</returns>
    public bool ReplaceSource(string html, string? css = null)
    {
        ArgumentNullException.ThrowIfNull(html);
        var htmlChanged = !string.Equals(html, _templateHtml, StringComparison.Ordinal);
        var cssChanged = css is not null && !string.Equals(css, _css, StringComparison.Ordinal);
        if (!htmlChanged && !cssChanged) return false;

        if (htmlChanged)
        {
            _templateHtml = html;
            _templateDom?.Dispose();
            _templateDom = null;
        }
        if (cssChanged) _css = css;
        // A template's own <style> blocks feed the rule cache too, so EITHER change invalidates it.
        _cachedRules = null;
        _cachedKeyframes = null;
        InvalidateRetainedFrame();
        _inputsVersion++;
        Rebuild();
        return true;
    }

    /// <summary>The cascade's rules as last resolved, in source order — for the dev tools, which
    /// show which of them match an element.</summary>
    internal IReadOnlyList<CssRule> ActiveRules => _rules;

    /// <summary>Register a component library; custom elements expand during build (§10). Every
    /// <see cref="ICupriBehaviour"/> the registry's components and libraries carry is attached to this
    /// document here, once each.</summary>
    public CupriDocument UseComponents(ComponentRegistry components)
    {
        _components = components;
        _componentsVersion = -1; // forces the sync below: CSS cache dropped, behaviours attached
        Rebuild();
        return this;
    }

    // The registry version this document last synchronised with, and the behaviours already attached
    // to it. Kept so a registry changed AFTER it was handed over — a library added by a later
    // Configure step — still gets its CSS parsed and its handlers attached, rather than expanding
    // markup that has no styles and no behaviour behind it.
    private int _componentsVersion = -1;
    private HashSet<ICupriBehaviour>? _attachedBehaviours;

    /// <summary>Bring the document up to date with its registry: drop the CSS cache and attach any
    /// behaviour not yet attached. Runs at the top of a rebuild, before anything of the old DOM is
    /// touched, because an <see cref="ICupriBehaviour.Attach"/> is allowed to call members such as
    /// <see cref="OnRebuilt"/> that themselves rebuild — the version is recorded first, so that nested
    /// rebuild finds nothing to do and simply runs, and the outer one then runs again.</summary>
    private void SyncComponents()
    {
        if (_components is null || _components.Version == _componentsVersion) return;
        _componentsVersion = _components.Version;
        _cachedRules = null;     // component CSS changes the rule set — rebuild the cache
        _cachedKeyframes = null;
        foreach (var behaviour in _components.Behaviours.ToList())
            if ((_attachedBehaviours ??= new(ReferenceEqualityComparer.Instance)).Add(behaviour))
                behaviour.Attach(this);
    }

    /// <summary>Bind a model; interpolations and <c>data-repeat</c> resolve against it.</summary>
    public CupriDocument Bind(object model)
    {
        _model = model;
        Rebuild();
        return this;
    }

    /// <summary>Register a font from raw TTF/OTF/TTC or WOFF 1 bytes (e.g. an embedded resource).
    /// Registered faces are consulted before platform fonts, and the first registered family becomes
    /// the target of the generic families (<c>sans-serif</c> etc.) — essential in the browser, where
    /// the wasm Skia build embeds only a monospace face. Register each style you use (Regular, Bold, …)
    /// before rendering. A stylesheet's <c>@font-face</c> rules do the same thing declaratively.</summary>
    public CupriDocument LoadFont(byte[] fontData)
    {
        _fonts.RegisterFont(fontData);
        return this;
    }

    /// <summary>Register a font from a <see cref="CupriSource"/> — embedded resource, file, or URL.</summary>
    public CupriDocument LoadFont(CupriSource source)
    {
        ArgumentNullException.ThrowIfNull(source);
        _fonts.RegisterFont(source.ReadBytes());
        return this;
    }

    /// <summary>Register a font by the same kind of <c>src</c> an image takes: a bare embedded-resource
    /// path (resolved against the <see cref="UseImages"/> assembly), a file path or <c>file:</c> URL, a
    /// <c>data:</c> URI, or an <c>https:</c> URL under the image URL policy.</summary>
    public CupriDocument LoadFont(string src)
    {
        var bytes = Resources.SourceResolver.Load(src, _sourceAssembly, _images.UrlOptions)
                    ?? throw new Resources.CupriResourceException($"Font source '{src}' could not be loaded.");
        _fonts.RegisterFont(bytes);
        return this;
    }

    /// <summary>Register every font file in a directory (<c>.ttf</c>, <c>.otf</c>, <c>.ttc</c>,
    /// <c>.woff</c>; a <c>.woff2</c> is noted in <see cref="FontReport"/> rather than loaded). The
    /// files' own family/weight/style names are used — the way an OS installs a fonts folder.</summary>
    public CupriDocument LoadFonts(string directory, bool recursive = false)
    {
        var opt = recursive ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly;
        var files = Directory.EnumerateFiles(directory, "*.*", opt)
            .Where(f => Path.GetExtension(f).ToLowerInvariant() is ".ttf" or ".otf" or ".ttc" or ".woff" or ".woff2")
            .OrderBy(f => f, StringComparer.Ordinal); // a stable order: the first family registered becomes the sans default
        foreach (var file in files)
        {
            try { _fonts.RegisterFont(File.ReadAllBytes(file)); }
            catch (Exception ex) when (ex is NotSupportedException or ArgumentException)
            {
                _fontProblems.Add(new FontFaceProblem(Path.GetFileName(file), [file], ex.Message));
            }
        }
        return this;
    }

    /// <summary>See <see cref="Text.FontPolicy"/>. Set <see cref="Text.FontPolicy.RegisteredOnly"/> for
    /// output that must not depend on the machine (the same layout on every platform; the same
    /// pixels within one).</summary>
    public FontPolicy FontPolicy
    {
        get => _fonts.Policy;
        set => _fonts.Policy = value;
    }

    /// <summary>What the document's text resolved to, and any <c>@font-face</c> or font file that
    /// could not be loaded. Under <see cref="Text.FontPolicy.Platform"/> the resolutions marked
    /// <see cref="FontSource.Platform"/> or <see cref="FontSource.Default"/> are the machine-dependent ones.</summary>
    public FontReport FontReport
    {
        get { EnsureFontFaces(); return new(_fonts.Resolutions, _fonts.RegisteredFamilies, _fontProblems.ToList()); }
    }

    /// <summary>Remote image loads still in flight.</summary>
    public int PendingLoads => _images.PendingCount;

    /// <summary>
    /// True when no resource load is in flight.
    ///
    /// <para><b>Only meaningful AFTER a render.</b> A remote image is not fetched until a layout or
    /// paint asks for it, so on a document that has never been drawn this is true because nothing
    /// has STARTED — not because everything has arrived. Measured: a document with one remote image
    /// reports <c>IsLoaded = true, PendingLoads = 0</c> before its first render, then
    /// <c>false / 1</c> immediately after it. A caller that polls this to decide the first frame is
    /// ready captures the frame without the image. Use <see cref="Settle"/>, which renders first.</para>
    /// </summary>
    public bool IsLoaded => _images.PendingCount == 0;

    /// <summary>
    /// Render until the next frame is complete: every remote image fetched and painted, every
    /// <c>@font-face</c> registered. Returns false if <paramref name="timeout"/> passed first —
    /// a caller that ignores that is shipping a frame with holes in it.
    ///
    /// <para><b>Why this is a loop and not a flag.</b> A remote fetch only starts when a layout asks
    /// for the image, so something has to render before there is anything to wait for. And an image
    /// that arrives can change the layout — its intrinsic size is what it was laid out without —
    /// which can bring a further image into view and start a fetch of its own. So the condition is
    /// not "nothing pending" but "a whole render left nothing pending", and reaching it can take
    /// several passes. <c>tools/Screenshots</c> approximated this with one throwaway render and a
    /// hope; this is the same idea done properly.</para>
    ///
    /// <para>Fonts need no waiting: <c>@font-face</c> sources resolve synchronously inside layout,
    /// so the first render either registers them or throws. They are named here because "has
    /// everything arrived" is the question this answers, and a caller should not have to know which
    /// half of it was already true.</para>
    ///
    /// <para>Blocking and synchronous, like the rest of the engine. Intended for headless callers —
    /// a screenshot tool, a frame renderer, a test. A windowed host does not need it: it renders
    /// continuously and repaints when <see cref="ConsumeImageArrived"/> reports an arrival.</para>
    /// </summary>
    /// <param name="width">Viewport to lay out at — the same size the real frame will use, because
    /// which images a layout asks for can depend on it.</param>
    /// <param name="height">Viewport height.</param>
    /// <param name="timeout">Give up after this long. Default 10 seconds.</param>
    /// <returns>True when a full render left nothing outstanding; false on timeout.</returns>
    public bool Settle(int width, int height, TimeSpan? timeout = null)
    {
        var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(10));
        while (true)
        {
            // A real render, because layout is what requests an image and paint is what needs it.
            using (RenderToImage(width, height)) { }
            if (_images.PendingCount == 0) return true;
            if (DateTime.UtcNow >= deadline) return false;
            Thread.Sleep(10);
        }
    }

    private readonly List<FontFaceProblem> _fontProblems = new();
    private List<FontFaceRule>? _fontFaceRules;   // parsed with the cached rules
    private bool _fontFacesLoaded = true;         // false while parsed rules await the first layout
    private readonly HashSet<string> _loadedFaces = new(StringComparer.Ordinal); // family+url, so a rule re-cache does not re-register

    // Text is measured in layout, so this is the last moment a face can arrive; every layout entry
    // point calls it. A no-op after the first time (and always, for a document with no @font-face).
    private void EnsureFontFaces()
    {
        if (_fontFacesLoaded) return;
        _fontFacesLoaded = true;
        LoadFontFaces();
    }

    private void LoadFontFaces()
    {
        foreach (var rule in _fontFaceRules ?? [])
        {
            if (!_loadedFaces.Add(rule.Family + "\n" + string.Join("\n", rule.Sources.Select(x => x.Url)))) continue;
            Exception? last = null;
            var loaded = false;
            foreach (var src in rule.Sources)
            {
                try
                {
                    var bytes = Resources.SourceResolver.Load(src.Url, _sourceAssembly, _images.UrlOptions);
                    if (bytes is null) { last = new Resources.CupriResourceException($"'{src.Url}' could not be loaded."); continue; }
                    _fonts.RegisterFont(bytes, rule.Family, rule.WeightMin, rule.WeightMax, rule.Slant);
                    loaded = true;
                    break;
                }
                catch (Exception ex) { last = ex; }
            }
            if (loaded) continue;
            var problem = new FontFaceProblem(rule.Family, rule.Sources.Select(x => x.Url).ToList(), last?.Message ?? "no url() source");
            _fontProblems.Add(problem);
            // Under Platform the family falls to the machine, as it would in a browser; under
            // RegisteredOnly there is nothing to fall to, so say so now rather than at first paint.
            if (_fonts.Policy == FontPolicy.RegisteredOnly)
                throw new Resources.CupriResourceException($"@font-face \"{rule.Family}\" could not be loaded ({problem.Reason}), and the font policy is RegisteredOnly.", last);
        }
    }

    /// <summary>Re-apply bindings with the current model (call after model changes).</summary>
    public void Refresh()
    {
        if (!TryPatch()) Rebuild();
    }

    /// <summary>The rebuild after an input that ran app code or wrote the model — a handled click,
    /// an activation from the keyboard, a shortcut, a value set: written in place when the only
    /// thing that changed is values (<see cref="TryPatch"/>), rebuilt otherwise. Engine code whose
    /// OWN state changed calls <see cref="Rebuild"/>, as before.</summary>
    private void RebuildAfterInput()
    {
        if (!TryPatch(afterInput: true)) Rebuild();
    }

    // ---- a refresh that only changed values ------------------------------------------------------

    /// <summary>The engine's own state that a rebuild reads — as opposed to the model, which
    /// <see cref="TemplateInstance.TryPatch"/> compares binding by binding. A refresh may be
    /// answered by writing values into the document only while ALL of this is what it was when the
    /// document was last made; anything else here changing is a rebuild's to show.</summary>
    private readonly record struct RebuildInputs(
        string? FocusKey, bool Validating, string? ValidateScope, int Touched, InputProfile Profile,
        List<CssRule>? Rules, float ViewportWidth, float ViewportHeight, int Components, object? Model);

    private RebuildInputs _builtFrom;
    private readonly List<TemplateInstance.Change> _patch = [];

    private RebuildInputs CurrentInputs() => new(
        _focusKey, _validateAll, _validateScope, _touched.Count, _inputProfile,
        _cachedRules, _viewportWidth, _viewportHeight, _components?.Version ?? 0, _model);

    /// <summary>
    /// Answer a <see cref="Refresh"/> by writing the values that changed into the document as it
    /// stands — no new DOM, no expansion, no new render tree — when that is all a rebuild would
    /// have changed. False, having touched nothing, when it is not, and a rebuild follows.
    ///
    /// <para><see cref="Refresh"/> comes here, and so does <see cref="RebuildAfterInput"/> — the
    /// rebuild after a click, a key or a value set that ran app code or wrote the model. Every
    /// other rebuild the engine asks for itself (a focus change, a toast, a menu) is a full one,
    /// because those are exactly the moments its own state has moved; and an input whose rebuild
    /// would have moved any of it is refused here by the same checks.</para>
    ///
    /// <para><paramref name="afterInput"/>: the press that delivered the input is still held, and
    /// keyboard focus may have moved to the control it landed on. A rebuild drops the one (the
    /// new DOM carries no <c>data-active</c>) and re-marks the other; the patch does the same to
    /// the DOM it keeps, so the two leave the document alike.</para>
    /// </summary>
    private bool TryPatch(bool afterInput = false)
    {
        if (!ReuseUnchangedMarkup || _model is null || _dom is null || _instance is null || _root is null) return false;
        if (ProfileHook is not null) return false;                 // someone is timing rebuilds: give them one
        if (!ReferenceEquals(_instance.Template, _templateDom) || !ReferenceEquals(_instance.Components, _components)) return false;
        // Mid-edit, a menu or a toast showing, a press held, a video on the page: each is engine
        // state a rebuild re-applies or resets, and none of it is in the model.
        if (_editBuffer is not null || _ctxOpen || _ctxCustomIndex >= 0 || _toasts.Count > 0) return false;
        if ((_activeChain.Count > 0 && !afterInput) || _dropTarget is not null || _videoPlayers.Count > 0) return false;
        if ((_stateStylePending && !afterInput) || CurrentInputs() != _builtFrom) return false;
        // Inline errors are made by the rebuild from the values it binds (ApplyValidation), and an
        // input is exactly what changes a value. A Refresh has always patched here; an input that
        // may have just made a field valid or invalid does not.
        if (afterInput && (_validateAll || _touched.Count > 0)) return false;

        var started = Performance is null ? 0 : System.Diagnostics.Stopwatch.GetTimestamp();
        if (!_instance.TryPatch(_model, _patch, _virtualStateFor)) return false;

        // Everything is decided before anything is written: a change that turns out to need a new
        // tree must leave the document exactly as it was for the rebuild that follows.
        Dictionary<AngleSharp.Dom.INode, RenderNode>? shown = null;
        var restyle = false;
        foreach (var change in _patch)
        {
            if (change.Text is { } text)
            {
                shown ??= TextNodesShowing(_patch);
                if (shown.TryGetValue(text, out var node))
                {
                    if (!StyleResolver.CanRetext(node, text.Data, change.Value)) return false;
                }
                // Not on screen (a hidden page): nothing shows it, unless a build would now make
                // a node where there was none, or the reverse.
                else if (StyleResolver.IsBlank(text.Data) || StyleResolver.IsBlank(change.Value)) return false;
            }
            else
            {
                // A class or id can decide which elements stand in for ::before and ::after.
                if (change.Attribute == "class" && _rules.Exists(r => r.Pseudo is not null)) return false;
                restyle = true;
            }
        }

        // Text alone, written into a document whose layout is current, may be laid out a box at a
        // time (TryPartialLayout). The boxes are found now, and the ones an ancestor sizes by
        // content are measured while they still hold the old text.
        List<(RenderNode Box, float Min, float Max, bool Measured)>? boxes = null;
        if (!restyle && shown is not null && !_layoutDirty && _layoutVersion == _inputsVersion)
        {
            boxes = [];
            foreach (var change in _patch)
            {
                if (change.Text is not { } text || !shown.TryGetValue(text, out var node)) continue;   // not on screen
                if (LayoutEngine.FormattingBox(node) is not { } box) { boxes = null; break; }
                if (boxes.Exists(b => ReferenceEquals(b.Box, box))) continue;
                var measured = !LayoutEngine.WidthIgnoresContent(box);
                var (min, max) = measured ? _layout.ContentWidths(box) : (0f, 0f);
                boxes.Add((box, min, max, measured));
            }
        }

        foreach (var change in _patch)
        {
            if (change.Text is { } text)
            {
                text.Data = change.Value;
                if (shown!.TryGetValue(text, out var node)) StyleResolver.Retext(node, change.Value);
            }
            else change.Element!.SetAttribute(change.Attribute!, change.Value);
        }
        _instance.Commit();

        if (afterInput)
        {
            // What the rebuild this stands in for would have done to engine state on the DOM it
            // replaced: no press mark on the new tree, and the focus mark on the focused control.
            restyle |= _stateStylePending;
            if (_activeChain.Count > 0)
            {
                restyle |= StateRules.Affects(Style.InteractionState.Active, _activeChain);
                foreach (var e in _activeChain) e.RemoveAttribute("data-active");
                _activeChain.Clear();
            }
            restyle |= ApplyFocusAttribute();
            // A value that changed may have moved something under a pointer that did not move;
            // the rebuild has the next layout check, and so does this.
            if (_patch.Count > 0) _hoverUnverified = float.IsFinite(_lastHitX) && float.IsFinite(_lastHitY);
            if (restyle && _patch.Count == 0)
            {
                _inputsVersion++;
                ReStyle();
            }
        }

        if (_patch.Count > 0)
        {
            _inputsVersion++;          // what the retained display list was built from has changed
            _layoutDirty = true;
            _partialLayout = !restyle && boxes is { Count: > 0 } ? new PartialLayout(_inputsVersion, boxes) : null;
            _pendingKeptGen = 0;      // and it may have written into a subtree a rebuild kept the layout of
            if (restyle) ReStyle();
        }
        // Whoever follows the DOM from rebuild to rebuild is told, as after any refresh.
        if (_rebuiltHandlers is { Count: > 0 })
            foreach (var h in _rebuiltHandlers) h(_dom);
        LastRebuild = new RebuildStats(0, 0, 0, 0, Patched: true, ValuesWritten: _patch.Count);
        if (Performance is { } perf)
        {
            perf.BeginRebuild();
            perf.AddPhase("patch", System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        }
        _patch.Clear();
        return true;
    }

    /// <summary>The render nodes showing the text nodes about to change: one walk of the tree,
    /// and only when something is changing.</summary>
    private Dictionary<AngleSharp.Dom.INode, RenderNode> TextNodesShowing(List<TemplateInstance.Change> changes)
    {
        var wanted = new HashSet<AngleSharp.Dom.INode>(ReferenceEqualityComparer.Instance);
        foreach (var change in changes) if (change.Text is { } text) wanted.Add(text);
        var found = new Dictionary<AngleSharp.Dom.INode, RenderNode>(ReferenceEqualityComparer.Instance);
        void Walk(RenderNode node)
        {
            if (node.TextSource is { } source && wanted.Contains(source)) found[source] = node;
            foreach (var child in node.Children) Walk(child);
        }
        Walk(_root);
        return found;
    }

    /// <summary>Optional diagnostic hook: invoked with (phaseName, ms) for each Rebuild phase.</summary>
    public static Action<string, double>? ProfileHook;

    private void Rebuild()
    {
        var layoutWasCurrent = !_layoutDirty && _layoutVersion == _inputsVersion;
        SyncComponents();
        _inputsVersion++; // a fresh DOM invalidates the fast path's retained display list
        var prof = ProfileHook;
        var perf = Performance;   // this document's own log, while the dev tools are reading it
        perf?.BeginRebuild();
        var t = prof is not null || perf is not null ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
        void Mark(string phase)
        {
            if (prof is null && perf is null) return;
            var now = System.Diagnostics.Stopwatch.GetTimestamp();
            var ms = System.Diagnostics.Stopwatch.GetElapsedTime(t, now).TotalMilliseconds;
            prof?.Invoke(phase, ms);
            perf?.AddPhase(phase, ms);
            t = now;
        }

        // A rebuild starts from a fresh DOM, so scroll offsets on the fresh tree would reset — carry
        // them over (keyed by structural path, since element identity isn't stable across rebuilds).
        var scroll = CaptureScroll();
        // Keyboard focus is an INDEX into the focusable list, and that list is rebuilt from scratch
        // here — so a control appearing or disappearing anywhere earlier silently slides the
        // selection onto a different thing. Carry an identity across instead and re-find it below.
        var focus = CaptureFocus();
        var hoveredVolumeSource = HoveredVolumeSource();
        var hoverPath = CaptureHoverPath(); // before the DOM it indexes is disposed
        var focusMarkPath = _focusMarked is { } marked ? ElementPath(marked) : null;
        CancelOrphanedPointerDrags(); // any node the pointer was dragging is about to be orphaned

        // Parse the (immutable) template ONCE; every rebuild — each keystroke — starts from the
        // parsed DOM instead of re-tokenizing the HTML string, which is severalfold cheaper.
        _templateDom ??= DevTools.CupriDevTools.IsSupported && _trackSource ? ParseTracked() : new HtmlParser().ParseDocument(_templateHtml);
        Mark("parse-html");

        // The bound DOM, made in one walk of the template (Binding.TemplateInstance): each node is
        // copied and bound as it is reached, and what sits under an element that came out
        // `display:none` is carried over from the previous rebuild when nothing it binds changed.
        // The previous DOM is therefore still alive here, and is let go just below.
        IDocument dom;
        if (_model is null) dom = (IDocument)_templateDom.Clone();
        else
        {
            // What may be kept depends on which components there are, so a registry that has
            // changed starts again — as a new template does.
            if (_instance is null || !ReferenceEquals(_instance.Template, _templateDom)
                || !ReferenceEquals(_instance.Components, _components) || _instanceComponents != (_components?.Version ?? 0))
            {
                _instance = new TemplateInstance(_templateDom, _components);
                _instanceComponents = _components?.Version ?? 0;
            }
            dom = _instance.Build(_model, ReuseUnchangedMarkup,           // window each <cupri-virtual>
                _virtualStateFor ??= key => new BindingEngine.VirtualListState(
                    _virtualScroll.GetValueOrDefault(key),
                    _virtualHeights.GetValueOrDefault(key),
                    _virtualAtBottom.GetValueOrDefault(key),
                    Known: _virtualScroll.ContainsKey(key) || _virtualAtBottom.ContainsKey(key),
                    ViewportHeight: _virtualViewport.TryGetValue(key, out var vh) ? vh : null),
                _virtualScrollOverride ??= (key, y) => { _pendingVirtualScroll[key] = y; _virtualPinned.Add(key); });
            var units = _instance.Last;
            LastRebuild = new RebuildStats(units.HiddenCarried, units.HiddenMade, units.VisibleCarried, units.VisibleMade);
        }
        _dom?.Dispose();
        _dom = null;
        Mark("bind");

        // Expand custom elements after binding so components see concrete attribute values.
        _components?.Expand(dom);
        // The moment a unit made this time is recorded for next time: expanded, and before any of
        // what follows — video labels, an app's own rebuild handlers, focus, validation — has
        // written to it. Anything those write makes the unit one that is made again.
        if (_model is not null) _instance?.Seal();
        SyncVideos(dom); // players follow the DOM: open for new sources, label controls, retire gone ones
        RestoreHoveredVolume(dom, hoveredVolumeSource);
        // …and the same moment, opened up. A surface producer outside this assembly — a Lottie player,
        // and the 3D viewport or camera SurfaceRegistry already anticipates — needs exactly what
        // SyncVideos needs: the expanded DOM, every rebuild, so it can open sources that appeared and
        // retire ones whose element is gone. Without it an optional package can ship a component that
        // renders nothing, because nothing ever told it the element exists.
        if (_rebuiltHandlers is { Count: > 0 })
            foreach (var h in _rebuiltHandlers) h(dom);
        Mark("expand-components");

        // Re-apply text focus across the rebuild (typing rebuilds the DOM each keystroke), and
        // paint the raw edit buffer (which may be invalid) over the bound value, flagging
        // data-invalid so the field can show a red border while the user is mid-edit.
        var focusEl = _focusKey is not null ? dom.QuerySelector($"[data-bind-value=\"{_focusKey}\"]") : null;

        // Auto-focus a field that asked for it (e.g. a command palette's search) when no text field is
        // already focused — so opening the palette lands the caret in the search box, ready to type. Only
        // present while its overlay is open, so it never steals focus otherwise.
        if (focusEl is null && dom.QuerySelector("[data-autofocus][data-bind-value]") is { } af)
        {
            _focusKey = af.GetAttribute("data-bind-value");
            _editBuffer = null;
            var qlen = (_model is not null ? BindingEngine.Resolve(_model, _focusKey!)?.ToString() : null)?.Length ?? 0;
            _caret = _selAnchor = qlen; // caret at the end of any existing text
            focusEl = af;
        }

        if (focusEl is not null)
        {
            focusEl.SetAttribute("data-focus", "");
            if (_editBuffer is not null)
            {
                // Only overwrite the value text when the buffer is non-empty: blanking a text
                // node removes it (no line box → the field collapses and its rounded corners
                // read as a pill). An empty buffer keeps the component's own content — e.g. the
                // placeholder for a text field stays visible until the user types.
                if (_editBuffer.Length > 0)
                {
                    var anchor = focusEl.QuerySelector("[data-caret-anchor]") ?? focusEl;
                    if (focusEl.HasAttribute("data-multiline"))
                        anchor.InnerHtml = Components.Controls.TextAreaComponent.RenderLines(_editBuffer);
                    else // mask secret fields (data-mask): paint bullets, keep the plaintext in the buffer
                        anchor.TextContent = MaskText(_editBuffer);
                }
                if (!BufferValid(_editBuffer)) focusEl.SetAttribute("data-invalid", "");
            }
        }

        Mark("focus");

        // The context menu is engine-owned, so re-inject it on every rebuild (the DOM re-parses
        // from the template each time) while it's open — same approach as focus re-application.
        if (_ctxOpen) InjectContextMenu(dom);
        if (_ctxCustomIndex >= 0) RevealCustomContextMenu(dom); // a <cupri-context-menu>'s popup, opened at the pointer
        if (_toasts.Count > 0) InjectToaster(dom);              // the engine-owned toast stack (doc.Toast)

        // CSS rules + @keyframes come from immutable sources (component CSS, author CSS, template
        // <style> tags), so parse them ONCE and reuse across rebuilds — a rebuild happens on every
        // click/keystroke, and re-parsing + re-allocating the rule set each time was pure waste.
        if (_cachedRules is null)
        {
            var rules = new List<CssRule>();
            if (_components is not null) rules.AddRange(CssParser.Parse(_components.AggregatedCss));
            rules.AddRange(CssParser.Parse(_css));
            foreach (var styleEl in dom.QuerySelectorAll("style"))
                rules.AddRange(CssParser.Parse(styleEl.TextContent));
            for (var i = 0; i < rules.Count; i++) rules[i].Order = i; // later stylesheets win ties

            // @shader blocks: the same immutable sources, compiled once. The rule parser above has
            // already stepped over them as an at-rule it does not know.
            if (_components is not null) Shaders.RegisterFromCss(_components.AggregatedCss);
            Shaders.RegisterFromCss(_css);
            foreach (var styleEl in dom.QuerySelectorAll("style"))
                Shaders.RegisterFromCss(styleEl.TextContent);

            var kf = Animation.Parse(_css);
            if (_components is not null)
                foreach (var (k, frames) in Animation.Parse(_components.AggregatedCss)) kf[k] = frames;
            foreach (var styleEl in dom.QuerySelectorAll("style"))
                foreach (var (k, frames) in Animation.Parse(styleEl.TextContent)) kf[k] = frames;

            // @font-face rules: same immutable sources, same one-time parse. They are LOADED at the
            // first layout rather than here: Load() rebuilds before UseImages has named the assembly
            // an embedded font resolves against, and before the app has chosen a font policy.
            var faceCss = new List<string?> { _css };
            if (_components is not null) faceCss.Add(_components.AggregatedCss);
            foreach (var styleEl in dom.QuerySelectorAll("style")) faceCss.Add(styleEl.TextContent);
            _fontFaceRules = faceCss.SelectMany(FontFace.Parse).ToList();
            _fontFacesLoaded = _fontFaceRules.Count == 0;

            _cachedRules = rules;
            _cachedKeyframes = kf;
            _hasMedia = rules.Exists(r => r.Media is not null);
        }
        _rules = _cachedRules;
        _keyframes = _cachedKeyframes!;
        // ::before / ::after get a real element to live in, on the expanded DOM so a component's
        // own markup can carry one too; whether each becomes a box is the cascade's call (#261).
        PseudoElements.Inject(dom, _rules);
        ApplyInputProfile(dom);
        Mark("parse-css");

        ApplyValidation(dom); // inject inline error messages before the tree is built
        Mark("validate");

        _hoverChain.Clear();
        CarryHover(dom, hoverPath);
        var focusMarkCarried = CarryFocusMark(dom, focusMarkPath);
        _activeChain.Clear();   // same reason as hover: the fresh DOM carries no data-active, and a
                                // stale chain would hand ClearActive() dead elements on pointer-up
        _dropTarget = null;     // …and the same for the drag highlight: the element holding it belongs
                                // to the old DOM. A drag over a document that rebuilds under it (a
                                // polling dashboard) drops the highlight for a frame and the next
                                // DispatchDropOver restores it, which is the same deal hover gets.
        var resolver = new StyleResolver(_rules, _viewportWidth, _viewportHeight);
        // Kept units' nodes are recycled, and keep their layout where it still stands — only when
        // the layout being replaced was current, and no box anywhere carries a dragged size (that
        // is restored by position below, so it could land on a node that kept its geometry).
        var keepGen = ReuseUnchangedMarkup && layoutWasCurrent && !HasUserSizes(scroll) ? ++_keptGenCounter : 0;
        _root = resolver.BuildTree(dom, ReuseUnchangedMarkup ? _root : null, keepGen);
        _stateStylePending = false; // the tree is resolved from this DOM, states and all
        _hasViewportUnits |= resolver.SawViewportUnit;
        _layoutDirty = true; // fresh tree: no geometry until the next layout
        _partialLayout = null;
        _pendingKeptGen = keepGen;
        RestoreScroll(scroll);
        RestoreFocus(focus);
        // Scroll offsets the BINDER chose (a bottom-anchored list opening at / following its tail,
        // or a prepend's compensation): the node exists only now. Overrides whatever RestoreScroll
        // carried, and syncs _virtualScroll so the next wheel tick measures drift against the same
        // number instead of immediately re-windowing.
        foreach (var (vkey, vy) in _pendingVirtualScroll)
        {
            if (FindByVirtualKey(_root, vkey) is { } vn) vn.ScrollY = (float)vy;
            _virtualScroll[vkey] = vy;
        }
        _pendingVirtualScroll.Clear();
        _dom = dom;
        // A model refresh replaces every DOM element, so :hover has to be put back or it blinks off
        // until the mouse moves again. This matters most for periodically refreshed dashboards:
        // otherwise each refresh clears hover, and every small pointer movement restores it,
        // repeatedly restarting hover transitions under a still cursor.
        //
        // CarryHover above has already put it back, on the element in the same place, BEFORE the
        // tree was built — so the one BuildTree above is the only one. This used to lay the fresh
        // tree out, hit-test it and restyle: a second whole-document cascade and a second layout on
        // every keystroke, to arrive at the answer the previous tree already had. The hit test
        // still happens, at the first layout this tree gets anyway (VerifyCarriedHover), and only a
        // rebuild that really moved something else under the pointer pays for a restyle.
        _hoverUnverified = float.IsFinite(_lastHitX) && float.IsFinite(_lastHitY);
        // A carried focus mark is checked HERE, not left for the frame: focus is decided from the
        // tree (which exists now) and needs no layout, and a stale mark must not outlive this
        // method — the accessibility tree and the caret both ask "what carries data-focus?" between
        // a rebuild and the frame after it. Usually the mark is right and this is a comparison.
        // When focus moved in the same breath as the rebuild (Tab, a D-pad press) it is not, and
        // the restyle that follows is the one the next frame would have done anyway.
        if (focusMarkCarried && ApplyFocusAttribute()) ReStyle(); // …which detects transitions itself
        else _transitions.Detect(_root, _laidOutWidth, _laidOutHeight); // (re)start transitions whose target value changed this rebuild
        Mark("style+tree");
        _hasActiveAnim = _keyframes.Count > 0 && AnyAnimated(_root);
        _animRunning = true; // until Animate says the last finite animation has ended
        _builtFrom = CurrentInputs();
    }

    // Per-node interaction state preserved across a rebuild, keyed by structural path (child-index
    // chain from root) since the DOM — and thus element identity — is re-parsed each rebuild.
    private readonly record struct NodeState(float ScrollY, bool AtBottom, bool FollowTail, float? ResizeW, float? ResizeH, float ScrollX, float NaturalHeight, float DisplayHeight, float? SplitGrow);

    // A height transition needs the element's natural (auto) height at Detect time, which runs on the
    // freshly-rebuilt tree before it's laid out — so carry the last measured value across the rebuild.
    private static bool HasHeightTransition(Style.ComputedStyle s)
    {
        if (s.Transitions is not { Count: > 0 } specs) return false;
        foreach (var sp in specs) if (sp.Property is "height" or "all") return true;
        return false;
    }

    /// <summary>
    /// What keyboard focus is ON, in a form that survives the tree being rebuilt.
    ///
    /// <para><b>A key</b> — <c>data-bind-value</c>, else <c>id</c> — is the identity text focus has
    /// always used (see <c>_focusKey</c>), and the only authoritative one: it follows the control
    /// wherever the rebuild puts it, however much changed around it.</para>
    ///
    /// <para><b>A label</b> is the fallback for a control the author gave no key, and it is used only
    /// when exactly one focusable carries it. It is how a person would re-find the control, and for
    /// the buttons this mostly concerns it is both stable and meaningful.</para>
    ///
    /// <para><b>A structural path is deliberately NOT used here</b>, though the engine has one and
    /// scroll restoration leans on it. A path is a position, and the whole problem is that positions
    /// shift: when a control appears above the focused one, the path slides by exactly as the index
    /// does, and resolving it returns the neighbour with every appearance of confidence. It would add
    /// a mechanism without adding an answer.</para>
    ///
    /// <para>When neither is available the index is left to fend for itself, as it always did. For an
    /// unkeyed, unlabelled control in a reshaped tree there is no identity to carry, and inventing
    /// one would move the selection with more confidence rather than less.</para>
    /// </summary>
    private (string? Key, string? Label) CaptureFocus()
    {
        if (_kbIndex < 0 || CurrentFocusNode() is not { } node) return (null, null);
        return (FocusKeyOf(node), LabelOf(node));
    }

    /// <summary>Point <c>_kbIndex</c> back at whatever <see cref="CaptureFocus"/> identified, now
    /// that the tree is a different set of objects.</summary>
    private void RestoreFocus((string? Key, string? Label) focus)
    {
        if (_kbIndex < 0 || (focus.Key is null && focus.Label is null)) return;
        var f = Focusables();

        if (focus.Key is { Length: > 0 } key)
            for (var i = 0; i < f.Count; i++)
                if (FocusKeyOf(f[i]) == key) { _kbIndex = i; return; }

        // Only an unambiguous label is worth acting on: two buttons reading "Delete" identify
        // nothing, and picking the first would be a coin toss dressed up as a decision.
        if (focus.Label is { Length: > 0 } label)
        {
            var found = -1;
            for (var i = 0; i < f.Count; i++)
                if (LabelOf(f[i]) == label) { if (found >= 0) { found = -1; break; } found = i; }
            if (found >= 0) { _kbIndex = found; return; }
        }

        // Nothing matched — the control is gone. Keep the index inside the list rather than leaving
        // it past the end of one that just got shorter, which reads as "nothing focused" and leaves
        // a controller with no way back except Tab.
        if (_kbIndex >= f.Count) _kbIndex = f.Count - 1;
    }

    private static string? FocusKeyOf(RenderNode n) =>
        n.Element?.GetAttribute("data-bind-value") ?? n.Element?.GetAttribute("id");

    /// <summary>The control's text, read off the ELEMENT rather than the laid-out node: a rebuild
    /// leaves no geometry and no line boxes, so there is nothing measured to read at this point.</summary>
    private static string? LabelOf(RenderNode n)
    {
        var text = n.Element?.TextContent?.Trim();
        return text is { Length: > 0 } ? text : null;
    }

    private Dictionary<string, NodeState>? CaptureScroll()
    {
        if (_root is null) return null;
        Dictionary<string, NodeState>? map = null;
        void Walk(RenderNode n, int pathLength)
        {
            var tail = n.Element?.HasAttribute("data-follow-tail") == true;
            // EVERY scroller is recorded, including one sitting at 0. The memory below outlives the
            // tree, so an unrecorded scroller would keep whatever offset it had when it vanished —
            // "scrolled back to the top" has to be remembered just as firmly as "scrolled down".
            var isScroller = n.Style.Overflow == OverflowMode.Scroll;
            var scroll = isScroller && (n.ScrollY > 0.01f || tail);
            // A node not laid out this cycle (a rebuild landed before the next layout) has a stale 0
            // height — carry its last real displayed height (PrevHeight) forward instead, so a height
            // transition doesn't think an open panel collapsed to nothing.
            var displayH = n.LaidOut ? n.Height : n.PrevHeight;
            // Carry for ANY on-screen height (not only measured-natural content): a definite-height
            // element — the video card between its size presets — has no flow content, so natural
            // height stays 0; without the carry its transition would animate up from zero.
            var hTrans = (n.ContentNaturalHeight > 0 || displayH > 0) && HasHeightTransition(n.Style);
            if (scroll || isScroller || n.ResizeW is not null || n.ResizeH is not null || n.ScrollX > 0.01f || hTrans || n.SplitGrow is not null)
            {
                var path = new string(_pathBuffer, 0, pathLength);
                // "Was it at the bottom" asked of a node no layout has reached reads its MaxScrollY
                // of 0, and every offset is >= 0 - so a second rebuild before a layout (a host's
                // refresh cadence landing in the frame an app already rebuilt in) recorded a reader
                // who had scrolled up as sitting at the end, and the follow-tail restore below put
                // them there. Carry the last laid-out answer instead, which is the same carry the
                // height gets above.
                //
                // …but only when there IS one. A scroller seen for the first time has nothing
                // remembered, and Bind itself rebuilds before the first layout — so answering "no"
                // there opened every follow-tail log at its first line, and it then never followed.
                // With nothing remembered, keep the live answer, which is the opening-at-the-end
                // behaviour a follow-tail log has always had.
                var atBottom = n.LaidOut
                    ? n.ScrollY >= n.MaxScrollY - 1f
                    : _scrollMemory.TryGetValue(path, out var known) ? known.AtBottom : n.ScrollY >= n.MaxScrollY - 1f;
                var state = new NodeState(n.ScrollY, atBottom, tail, n.ResizeW, n.ResizeH, n.ScrollX, n.ContentNaturalHeight, displayH, n.SplitGrow);
                (map ??= new())[path] = state;
                _scrollMemory[path] = state;
            }
            var children = n.Children;
            for (var i = 0; i < children.Count; i++) Walk(children[i], ExtendPath(pathLength, i));
        }
        Walk(_root, 0);
        return map;
    }

    // The structural path of the node a tree walk is standing on — "/2/0/5", child indices from the
    // root — kept in one buffer that each step down extends in place. PathOf below gives the same
    // string for a single node, by walking UP with an IndexOf at every level; calling that for
    // every node of the tree, which the scroll restore did on every rebuild and every hover
    // restyle, made a 300-row list cost 300 comparisons and a string per row.
    private char[] _pathBuffer = new char[128];

    private int ExtendPath(int length, int childIndex)
    {
        if (length + 12 > _pathBuffer.Length) Array.Resize(ref _pathBuffer, _pathBuffer.Length * 2);
        _pathBuffer[length] = '/';
        childIndex.TryFormat(_pathBuffer.AsSpan(length + 1), out var written, default, CultureInfo.InvariantCulture);
        return length + 1 + written;
    }

    /// <summary>What kind of input this app is being driven by. Hosts set it (a phone is coarse and
    /// hoverless, a desktop window is fine and hovers); apps may override it. The engine's only job
    /// is to put it on the body as classes, so ordinary CSS can respond:
    /// <c>cupri-coarse</c>/<c>cupri-fine</c> and <c>cupri-nohover</c>.
    ///
    /// Deliberately NOT a media feature. `@media (pointer: coarse)` would mean teaching the CSS
    /// parser a discrete-keyword shape it does not have (it matches numeric px lengths), to reach
    /// exactly what the cascade already does with a class — and a class works identically for app
    /// stylesheets and for a component's own DefaultCss.</summary>
    public InputProfile InputProfile
    {
        get => _inputProfile;
        set
        {
            if (_inputProfile == value) return;
            _inputProfile = value;
            if (_dom is not null) { ApplyInputProfile(_dom); Rebuild(); }
        }
    }
    private InputProfile _inputProfile = InputProfile.Desktop;

    private void ApplyInputProfile(AngleSharp.Dom.IDocument dom)
    {
        if (dom.Body is not { } body) return;
        body.ClassList.Remove("cupri-coarse", "cupri-fine", "cupri-nohover");
        body.ClassList.Add(_inputProfile.CoarsePointer ? "cupri-coarse" : "cupri-fine");
        if (!_inputProfile.Hover) body.ClassList.Add("cupri-nohover");
    }

    private void RestoreScroll(Dictionary<string, NodeState>? map)
    {
        // Nothing remembered means nothing to restore, anywhere: skip the walk.
        if (map is null && _scrollMemory.Count == 0) return;
        // Looked up by the characters in the path buffer, so no node costs a string to ask about.
        var memory = _scrollMemory.GetAlternateLookup<ReadOnlySpan<char>>();
        void Walk(RenderNode n, int pathLength)
        {
            // The capture map only sees what was in the LAST tree, and `display:none` builds no
            // children (StyleResolver) — so a page that was hidden when the rebuild happened
            // contributed nothing, and its scroller would come back at zero. That is what left the
            // virtualised list blank on return: the window (kept per virtual key, which does
            // survive) still described row 15 while the offset had been reset to 0, so the rows
            // were laid out past the bottom of an unscrolled viewport. The memory outlives the
            // tree, so a page restores where the user left it.
            var path = _pathBuffer.AsSpan(0, pathLength);
            if ((map is not null && map.GetAlternateLookup<ReadOnlySpan<char>>().TryGetValue(path, out var s))
                || memory.TryGetValue(path, out s))
            {
                if (n.Style.Overflow == OverflowMode.Scroll)
                    n.ScrollY = s.FollowTail && s.AtBottom ? float.MaxValue : s.ScrollY; // MaxValue → new bottom (tail-follow)
                n.ResizeW = s.ResizeW;
                n.ResizeH = s.ResizeH;
                n.ScrollX = s.ScrollX;
                if (s.NaturalHeight > 0 && n.LayoutKeptGen == 0) n.ContentNaturalHeight = s.NaturalHeight; // seed a height transition's auto target (a kept node has its own)
                n.PrevHeight = s.DisplayHeight;                                     // …and the height it animates from
                n.SplitGrow = s.SplitGrow;                                          // …and a dragged split ratio
            }
            var children = n.Children;
            for (var i = 0; i < children.Count; i++) Walk(children[i], ExtendPath(pathLength, i));
        }
        Walk(_root, 0);
    }

    // ---- hover across a rebuild -----------------------------------------------------------------
    // The hovered element as a position: child indices from the document element down, with the tag
    // at each step. Element identity does not survive a rebuild (the DOM is a fresh clone), and a
    // position usually does. "Usually" is enough here because nothing trusts it: the first layout of
    // the new tree hit-tests the pointer again and corrects a wrong guess before anything is painted.
    private bool _hoverUnverified;

    private List<(int Index, string Tag)>? CaptureHoverPath() =>
        _hoverChain.Count == 0 || !float.IsFinite(_lastHitX) || !float.IsFinite(_lastHitY)
            ? null
            : ElementPath(_hoverChain[0]);

    /// <summary>Where an element sits: for each step down from the document element, which
    /// element-child it is and what tag it has.</summary>
    private static List<(int Index, string Tag)> ElementPath(IElement target)
    {
        var path = new List<(int, string)>();
        for (var e = target; e.ParentElement is not null; e = e.ParentElement)
        {
            var index = 0;
            for (var prev = e.PreviousElementSibling; prev is not null; prev = prev.PreviousElementSibling) index++;
            path.Add((index, e.LocalName));
        }
        path.Reverse();
        return path;
    }

    /// <summary>Follow a path down <paramref name="dom"/> as far as it still fits, adding each
    /// element met (document element first) to <paramref name="chain"/>. True when it fitted all the
    /// way — the same position, with the same tags along it.</summary>
    private static bool FollowElementPath(IDocument dom, List<(int Index, string Tag)> path, List<IElement> chain)
    {
        if (dom.DocumentElement is not { } cur) return false;
        chain.Add(cur);
        foreach (var (index, tag) in path)
        {
            var child = cur.FirstElementChild;
            for (var i = 0; i < index && child is not null; i++) child = child.NextElementSibling;
            if (child is null || child.LocalName != tag) return false; // the rebuild reshaped this part of the page
            chain.Add(child);
            cur = child;
        }
        return true;
    }

    private void CarryHover(IDocument dom, List<(int Index, string Tag)>? path)
    {
        if (path is null) return;
        // Whatever part of the path still fits is hovered; if that is not all of it, the hit test
        // at the next layout finds the real target.
        FollowElementPath(dom, path, _hoverChain);
        _hoverChain.Reverse(); // target first, as UpdateHover keeps it
        foreach (var e in _hoverChain) e.SetAttribute("data-hover", "");
    }

    /// <summary>Keyboard focus's <c>data-focus</c>, across a rebuild, by the same means as hover and
    /// for the same reason. The fresh DOM carries no mark, so the next frame used to find the
    /// focused control unmarked, mark it and restyle — a second whole-document cascade after every
    /// rebuild for as long as anything had keyboard focus, which in a controller-driven UI is
    /// always. Only an exact fit is taken; <see cref="ApplyFocusAttribute"/> still decides, on the
    /// new tree and before the rebuild returns, what is really focused, and moves the mark if this
    /// guess was wrong.</summary>
    private bool CarryFocusMark(IDocument dom, List<(int Index, string Tag)>? path)
    {
        if (path is null) return false;
        var chain = new List<IElement>(path.Count + 1);
        if (!FollowElementPath(dom, path, chain)) return false;
        _focusMarked = chain[^1];
        _focusMarked.SetAttribute("data-focus", "");
        return true;
    }

    // ---- which state changes can restyle anything --------------------------------------------
    private Style.StateSensitivity? _stateRules;
    private object? _stateRulesFor;

    internal Style.StateSensitivity StateRules
    {
        get
        {
            if (_stateRules is null || !ReferenceEquals(_stateRulesFor, _rules))
            {
                _stateRules = Style.StateSensitivity.For(_rules);
                _stateRulesFor = _rules;
            }
            return _stateRules;
        }
    }

    // A state attribute was changed on the DOM in a way some rule can see, and the tree has not
    // been resolved since. Whoever restyles next clears it; anything that would otherwise skip a
    // restyle must not while it is set, or the change it stands for would never be drawn.
    private bool _stateStylePending;

    /// <summary>Check the hover a rebuild carried over against the tree it was carried to, now that
    /// the tree has geometry. Called straight after a layout; lays out again only when the pointer
    /// turned out to be over something else.</summary>
    private void VerifyCarriedHover(float width, float height)
    {
        if (!_hoverUnverified) return;
        _hoverUnverified = false;
        // True for a restyle (a new tree, with no geometry) and equally for a pointer-anchored
        // tooltip, whose position is an attribute on the fresh DOM that layout reads.
        if (UpdateHover(_lastHitX, _lastHitY)) LayoutTree(width, height);
    }

    private static string PathOf(RenderNode n)
    {
        var sb = new System.Text.StringBuilder();
        for (var cur = n; cur.Parent is { } p; cur = p) sb.Insert(0, "/" + p.Children.IndexOf(cur));
        return sb.ToString();
    }

    /// <summary>Advance @keyframes animations and in-flight CSS transitions to the given elapsed time.
    /// Mostly paint-only; a <c>transition: height</c> — or a width/height <c>@keyframes</c> — writes a
    /// definite size that the following layout honours, so the element and its siblings reflow.
    /// Returns true if anything animated this frame.</summary>
    public bool Animate(double timeSeconds)
    {
        var any = false;
        // Whether this tick did anything layout could see. Everything below is assumed to unless
        // it is one of the few things known not to: a keyframe or transition that wrote no size, a
        // shader's clock, a scroll offset moving under momentum. See LayoutCurrent.
        var layoutTouched = false;
        var scrolled = false;
        // A shader on screen that reads iTime: the frame differs because the clock did.
        _shaderTime = timeSeconds;
        if (_shadersUseTime) any = true;
        var volumeHovered = HoveredVolumeSource() is not null;
        if (volumeHovered && _fullscreenVideo is not null && !_videoControlsHidden)
        {
            // A stationary pointer on the fly-out is still active interaction. Keep both the popup
            // and its transport bar present until the pointer actually leaves the volume control.
            _videoControlsHideAt = double.NaN;
            any = true;
        }
        if (!volumeHovered && FullscreenControlsHideSeconds > 0 && _fullscreenVideo is not null && !_videoControlsHidden
            && _videoPlayers.TryGetValue(_fullscreenVideo, out var fullscreenPlayer)
            && fullscreenPlayer.Playing)
        {
            if (double.IsNaN(_videoControlsHideAt))
                _videoControlsHideAt = timeSeconds + FullscreenControlsHideSeconds;
            if (timeSeconds >= _videoControlsHideAt)
            {
                _videoControlsHidden = true;
                _videoControlsHideAt = double.NaN;
                Rebuild();
            }
            else any = true;
        }
        // Advance the toast stack first: a phase flip rebuilds and Detects a new opacity/transform target,
        // so the transition below applies it the SAME frame — the toast starts from its off-screen state
        // instead of flashing at the target for one frame before the transition kicks in.
        if (_toasts.Count > 0 && StepToasts(timeSeconds)) any = layoutTouched = true;
        // A directional press waiting for a partner on the other axis. Released here rather than at
        // the keystroke precisely so that the partner has a moment to arrive.
        if (_pendingNav is not null && StepPendingNav(timeSeconds)) any = layoutTouched = true;
        // @keyframes RULES existing is not animation HAPPENING: hosts call Animate whenever rules
        // exist (HasAnimations), but only a visibly animated node makes this frame's output differ.
        if (_keyframes.Count > 0)
        {
            // A finite animation that has run its iterations stops driving frames (a `forwards`
            // fill holds its last frame); a host polling HasActiveAnimations goes idle with it.
            _animRunning = Animation.Apply(_root, _keyframes, timeSeconds, out var keyframedSize);
            if (_hasActiveAnim && _animRunning) any = true;
            // Unconditionally, not only while running: the frame an animation ENDS on is the one
            // where a size it was holding snaps back.
            if (keyframedSize) any = layoutTouched = true;
        }
        if (_transitions.Apply(_root, timeSeconds)) any = true; // interpolate transitions over @keyframes
        // A transition's LAST frame writes its end value and reports itself finished in the same
        // call, so "still running" is false on the one frame that most needs laying out.
        if (_transitions.WroteLayout) any = layoutTouched = true;
        if (_maskRevealPos >= 0) // a masked field is peeking its last-typed char — time it out
        {
            if (double.IsNaN(_maskRevealStart)) _maskRevealStart = timeSeconds;      // stamp on the first frame
            else if (timeSeconds - _maskRevealStart >= MaskPeekSeconds)              // window elapsed → re-mask
            {
                _maskRevealPos = -1; _maskRevealStart = double.NaN;
                Rebuild(); // re-bake the field text fully masked (paint-only content swap)
            }
            any = true;
        }
        if (EaseReorder(timeSeconds)) any = layoutTouched = true; // slide reorder rows into their gap
        if (StepFling(timeSeconds)) any = scrolled = true;   // momentum scrolling (touch fling)
        if (StepOverscroll(timeSeconds)) any = scrolled = true;   // the rubber band springing back
        // Animation wrote style/offset values this frame → the retained fast-path list is stale.
        // A quiet call (rules exist, nothing active — every page of an app with a spinner
        // somewhere) must NOT bump, or the surface fast path would never fire anywhere.
        if (any)
        {
            // A tick layout cannot see leaves the layout as current as it found it: the version
            // moves, and the layout's stamp moves with it.
            var layoutWasCurrent = _layoutVersion == _inputsVersion;
            _inputsVersion++;
            if (!layoutTouched && layoutWasCurrent) _layoutVersion = _inputsVersion;
            if (scrolled) _scrolledSinceLayout = true;
        }
        return any;
    }

    // ---- when a frame may keep the layout it has ------------------------------------------------
    // BuildFrame used to lay the whole tree out on every frame, whatever had happened: a spinner
    // turning, a toast fading, a list coasting after a flick. Layout is the largest fixed cost of a
    // frame and none of those can change its result.
    //
    // The rule is deliberately one-sided. _inputsVersion already moves for everything that can
    // change what is drawn — every dispatch, every rebuild, every image that arrives — and a
    // layout is trusted only for the version it was computed at. So anything NOT known to be
    // paint-only lays out exactly as it always did, including whatever nobody has thought of. The
    // few changes that ARE known to be paint-only say so — an Animate tick that wrote no size, a
    // pointer move whose only effect was a hover that restyled paint — by moving the version and
    // the layout's stamp together.
    private int _layoutVersion;        // _inputsVersion the current layout answers for
    private int _layoutFonts = -1;     // FontService.Generation it was measured under
    private int _layoutSurfaces;       // SurfaceRegistry.LayoutStamp(): which surfaces, what natural sizes
    private bool _scrolledSinceLayout; // an offset moved; only anchored popups and fly-outs care

    /// <summary>Record that the tree was just laid out against everything as it now stands.</summary>
    private void StampLayout()
    {
        _layoutDirty = false;
        _layoutVersion = _inputsVersion;
        _layoutFonts = _fonts.Generation;
        _layoutSurfaces = Surfaces.LayoutStamp();
        _scrolledSinceLayout = false;
    }

    /// <summary>Whether the tree's geometry still answers for the document as it now is, at this
    /// size.</summary>
    private bool LayoutCurrent(float width, float height) =>
        !_layoutDirty
        && width == _laidOutWidth && height == _laidOutHeight
        && _layoutVersion == _inputsVersion
        && _layoutFonts == _fonts.Generation
        && _layoutSurfaces == Surfaces.LayoutStamp()
        && !(_scrolledSinceLayout && _layout.HasScrollDependentBoxes(_root));

    // True while a masked field is peeking its last-typed char — keeps the host's frame pump alive
    // (folded into both continuous-render signals below) so Animate() can time the peek out.
    private bool MaskPeeking => _maskRevealPos >= 0;

    public bool HasAnimations => _keyframes.Count > 0;

    /// <summary>True while a CSS transition is mid-flight (a continuous host should keep calling
    /// <see cref="Animate"/> and repainting until it settles). Also true while a masked field is
    /// peeking its last-typed char, so the host keeps ticking until <see cref="Animate"/> re-masks it.</summary>
    public bool HasActiveTransitions => _transitions.Active || MaskPeeking || ReorderEasing || ToastsPending || FlingActive || OverscrollActive || _pendingNav is not null
        // …and while a shader that reads iTime is on screen: hosts gate their Animate call on this,
        // and Animate is where the shader's clock comes from.
        || _shadersUseTime;

    /// <summary>True only if a *visible* node is currently animating (display:none subtrees are
    /// absent from the render tree). Lets a host render continuously only when it must, instead
    /// of every frame — critical for the CPU-rendered web host. Cached per rebuild (the animated
    /// set only changes when the tree does), so a host may poll it every frame for free. Also true
    /// while a masked field peeks its last-typed char (see <see cref="HasActiveTransitions"/>),
    /// and while any live surface (a playing video) is producing frames.</summary>
    public bool HasActiveAnimations => (_hasActiveAnim && _animRunning) || _shadersUseTime || _transitions.Active || MaskPeeking || ReorderEasing || ToastsPending || Surfaces.AnyTicking || FlingActive || OverscrollActive || _pendingNav is not null || !_posted.IsEmpty
        // …and while a fullscreen control bar is still counting down, because the hide happens in
        // Animate and a render-on-demand host would otherwise stop pumping and never reach it.
        // Gated on the timeout being ENABLED: without that, switching it off would leave every
        // fullscreen player asking for frames for the whole film and never using one.
        || (FullscreenControlsHideSeconds > 0 && _fullscreenVideo is { } fullscreenSource && !_videoControlsHidden
            && _videoPlayers.TryGetValue(fullscreenSource, out var fullscreenPlayer) && fullscreenPlayer.Playing);
    private bool _hasActiveAnim;
    private bool _animRunning = true;

    private static bool AnyAnimated(RenderNode n)
    {
        if (n.Style.HasAnimation) return true;
        foreach (var c in n.Children) if (AnyAnimated(c)) return true;
        return false;
    }

    // ---- page zoom ---------------------------------------------------------------------------
    // REFLOW zoom, which is what a browser's Ctrl+= does and what accessibility guidance asks for:
    // the document lays out at size/Zoom and paints scaled up, so content reflows into the narrower
    // viewport instead of forcing the reader to scroll sideways. A magnifier (fixed layout, pan
    // around a bigger surface) would be the other choice and is deliberately NOT this: reflow is
    // what keeps a zoomed page readable in one column.
    //
    // It lives in the engine rather than in each host so every platform gets it at once. A host
    // keeps passing window-logical coordinates; everything crossing that boundary is divided by
    // Zoom on the way in, and the semantics tree's bounds are multiplied on the way out.

    /// <summary>The narrowest and widest the page may be scaled to.</summary>
    public const float MinZoom = 0.5f, MaxZoom = 4f;

    /// <summary>
    /// The viewport the document was last laid out in, in its OWN coordinates — the host's logical
    /// size divided by <see cref="Zoom"/>. This is the size <c>@media</c> was evaluated against and
    /// that <c>vw</c>/<c>vh</c> resolved to, so an app comparing it to its own breakpoints gets the
    /// same answer the cascade did.
    ///
    /// <para>Post-zoom is the half that matters. An app that reads the host's logical width instead
    /// disagrees with the stylesheet the moment zoom is not 1, and the disagreement is invisible
    /// until someone changes their zoom level.</para>
    ///
    /// <para>What it is for: a responsive control with three states — auto, forced open, forced
    /// closed — which is the minimum a collapsible sidebar needs, because a two-state flag cannot
    /// override a media rule in both directions. Such a toggle means "the opposite of what I can
    /// currently SEE", and below the breakpoint that is not the same as "the opposite of the flag".
    /// Before this existed the only way to know was to record the width in <c>Present()</c> every
    /// frame, which the engine's own Showcase did.</para>
    ///
    /// <para>Zero until the first layout: nothing has been measured yet, and reporting a default
    /// would be a guess an app could not tell apart from a measurement.</para>
    /// </summary>
    public float ViewportWidth => _laidOutWidth;

    /// <inheritdoc cref="ViewportWidth"/>
    public float ViewportHeight => _laidOutHeight;

    // What CupriDoctor needs to check THIS document rather than rebuild one from strings: the
    // template, the stylesheet, the bound model, the component library in use and the expanded DOM
    // of the last rebuild. Internal because they describe the document's inputs, not its state —
    // an app already has every one of them, and the doctor is the one caller that has the document
    // but not the app.
    /// <summary>The markup this document is built from: what it was loaded with, or the last
    /// <see cref="ReplaceSource"/> — which is how the dev tools' edits and a hot reload change it.</summary>
    public string TemplateHtml => _templateHtml;

    // ---- source tracking, for the dev tools' element editing ------------------------------------

    /// <summary>The attribute every template element carries while <see cref="TrackSourceElements"/>
    /// is on: its index in <see cref="SourceStarts"/>. Cloned with the template, so a live element —
    /// every copy a <c>data-repeat</c> makes of it, too — names the markup it came from.</summary>
    internal const string SourceAttribute = "data-cupri-src";

    private bool _trackSource;
    private List<int> _sourceStarts = [];

    /// <summary>Tag every template element with where it was written, so the dev tools can edit the
    /// markup behind whatever is selected. Off unless the dev tools turn it on; turning it on
    /// re-parses the template once.</summary>
    internal bool TrackSourceElements
    {
        get => _trackSource;
        set
        {
            if (_trackSource == value) return;
            _trackSource = value;
            _templateDom?.Dispose();
            _templateDom = null;
            Rebuild();
        }
    }

    /// <summary>Where each tracked template element's start tag begins in <see cref="TemplateHtml"/>
    /// (0-based), indexed by its <see cref="SourceAttribute"/>.</summary>
    internal IReadOnlyList<int> SourceStarts => _sourceStarts;

    private IDocument ParseTracked()
    {
        var dom = new HtmlParser(new HtmlParserOptions { IsKeepingSourceReferences = true }).ParseDocument(_templateHtml);
        _sourceStarts = [];
        foreach (var el in dom.All)
        {
            // Only what the author wrote: the parser's implied <html>/<head>/<body> have no source.
            if (el.SourceReference is not { } src) continue;
            el.SetAttribute(SourceAttribute, _sourceStarts.Count.ToString(CultureInfo.InvariantCulture));
            _sourceStarts.Add(src.Position.Index);
        }
        return dom;
    }
    internal string? Stylesheet => _css;
    internal object? BoundModel => _model;
    internal ComponentRegistry? ComponentsInUse => _components;
    internal IDocument? ExpandedDom => _dom;

    private float _zoom = 1f;

    /// <summary>Whole-document zoom, 1 = unzoomed. Clamped to
    /// <see cref="MinZoom"/>..<see cref="MaxZoom"/>. Layout happens at viewport/Zoom, so raising it
    /// makes everything bigger AND reflows the content to the narrower width — <c>@media</c>
    /// queries see that narrower width, exactly as a browser's page zoom behaves.
    ///
    /// <para>Settable before the first frame, which is how an app restores a remembered level:
    /// <c>DesktopHost.Run(app, doc =&gt; doc.Zoom = LoadMyZoom())</c> — the host's configure hook
    /// runs after the document is built and before anything is laid out, so the first frame the
    /// user sees is already at their zoom, with no visible jump from 1.</para></summary>
    public float Zoom
    {
        get => _zoom;
        set
        {
            var z = Math.Clamp(value, MinZoom, MaxZoom);
            if (MathF.Abs(z - _zoom) < 0.0005f) return;
            _zoom = z;
            _layoutDirty = true;
            _partialLayout = null;
            _pendingKeptGen = 0;
            _lastPresented = null;   // the retained damage list describes the old scale
            _lastList = null;
            Bump(true);
            ZoomChanged?.Invoke(z);
        }
    }

    /// <summary>Raised after <see cref="Zoom"/> settles at a new level, carrying the CLAMPED value —
    /// so what an app stores is exactly what it can hand back.
    ///
    /// <para><b>Persistence is the app's, deliberately.</b> The engine has no idea where this app
    /// keeps settings, and a UI toolkit that picks a file path for you is a toolkit you have to
    /// fight later. Subscribe and store it wherever the rest of your preferences live:</para>
    /// <code>
    /// doc.Zoom = Prefs.Zoom;              // restore before the first frame
    /// doc.ZoomChanged += z => Prefs.Zoom = z;   // remember every later change
    /// </code>
    /// <para>This fires for EVERY route to a new level — a pinch, Ctrl/Cmd +/−/0, Ctrl+wheel, or an
    /// assignment — because the user-driven ones are exactly the changes an app cannot otherwise
    /// see. It does NOT fire when a set lands on the level already in force (including a clamp that
    /// collapses onto the current one), so a naive handler that writes to disk will not be called
    /// in a loop by a user holding a zoom key at the limit.</para></summary>
    public event Action<float>? ZoomChanged;

    // The browser's zoom ladder. Discrete steps rather than a multiplier so that repeated in/out
    // always returns exactly home (no 1×1.1÷1.1 drift), the jumps feel like a browser's, and the
    // ends are the same MinZoom/MaxZoom the pinch obeys.
    private static readonly float[] ZoomSteps =
        { 0.5f, 0.67f, 0.75f, 0.8f, 0.9f, 1f, 1.1f, 1.25f, 1.5f, 1.75f, 2f, 2.5f, 3f, 4f };

    /// <summary>One ladder step larger — a host's Ctrl/Cmd+= (or Ctrl+wheel-up). From a value the
    /// ladder doesn't contain (a pinch can leave 1.37) it climbs to the next rung above. Honours
    /// <see cref="PageZoomEnabled"/>, because it is the same affordance by another input.</summary>
    public void ZoomIn() { if (PageZoomEnabled) Zoom = StepFrom(_zoom, +1); }

    /// <summary>One ladder step smaller — Ctrl/Cmd+− (or Ctrl+wheel-down).</summary>
    public void ZoomOut() { if (PageZoomEnabled) Zoom = StepFrom(_zoom, -1); }

    /// <summary>One step larger, keeping whatever sits under (<paramref name="hostX"/>,
    /// <paramref name="hostY"/>) where it is — Ctrl+wheel, which happens at a pointer.</summary>
    public void ZoomIn(float hostX, float hostY) => ZoomStepAnchored(+1, hostX, hostY);

    /// <summary>One step smaller, anchored at the pointer.</summary>
    public void ZoomOut(float hostX, float hostY) => ZoomStepAnchored(-1, hostX, hostY);

    // Zoom a step and then scroll so the thing the user was pointing at has not moved.
    //
    // The anchor is an ELEMENT, not a coordinate, and that is forced by what this feature IS. A
    // magnifier could keep a pixel still, but this reflows: at a new zoom the text rewraps and
    // every coordinate below the change means something else, so "the point that was at y=400"
    // is not a promise the engine can keep. "The paragraph you were pointing at" is — re-found
    // after the reflow by structural path, the same way flings and focus survive a rebuild.
    private void ZoomStepAnchored(int dir, float hostX, float hostY)
    {
        if (!PageZoomEnabled) return;
        var target = StepFrom(_zoom, dir);
        if (MathF.Abs(target - _zoom) < 0.0005f) return;   // already at the end of the ladder

        EnsureLaidOut();
        var before = _zoom;
        var anchor = HitTesting.HitTest(_root, Zc(hostX), Zc(hostY));
        // Anchoring means scrolling something, so both the anchor and the scroller that carries it
        // have to survive the reflow; without a scroller there is nothing to correct with.
        var scroller = anchor;
        while (scroller is not null && !scroller.IsScrollable) scroller = scroller.Parent;
        var anchorPath = anchor is null ? null : PathOf(anchor);
        var scrollPath = scroller is null ? null : PathOf(scroller);
        var wasAtHost = anchor is null ? 0 : PaintedTopLeft(anchor).Y * before;   // host px, pre-zoom

        Zoom = target;
        if (anchorPath is null || scrollPath is null) return;

        EnsureLaidOut();                                    // reflow at the new level
        if (NodeAtPath(anchorPath) is not { } again || NodeAtPath(scrollPath) is not { IsScrollable: true } sc)
            return;                                         // the anchor did not survive; leave the scroll alone

        // Painted top in host pixels now, versus where it sat before. Scrolling by d moves painted
        // content up by d, so the correction is simply the difference.
        var nowAtHost = PaintedTopLeft(again).Y * _zoom;
        var delta = (nowAtHost - wasAtHost) / _zoom;        // back into document px, which scroll is in
        sc.ScrollY = Math.Clamp(sc.ScrollY + delta, 0, sc.MaxScrollY);
        Bump(true);
    }

    /// <summary>Back to 1:1 — Ctrl/Cmd+0. Not gated: whatever zoomed the page, undoing it must
    /// always be available.</summary>
    public void ZoomReset() => Zoom = 1f;

    private static float StepFrom(float current, int dir)
    {
        if (dir > 0)
        {
            foreach (var s in ZoomSteps) if (s > current + 0.0005f) return s;
            return MaxZoom;
        }
        for (var i = ZoomSteps.Length - 1; i >= 0; i--) if (ZoomSteps[i] < current - 0.0005f) return ZoomSteps[i];
        return MinZoom;
    }

    /// <summary>Window-logical → document coordinates. Every public entry point that accepts a
    /// point from a host passes through this, so a zoomed page is still clicked where it looks.</summary>
    private float Zc(float v) => v / _zoom;

    /// <summary>Lay out at the given viewport size and paint onto <paramref name="canvas"/>.</summary>
    public void Render(SKCanvas canvas, float width, float height)
    {
        _frameAllocStart = GC.GetAllocatedBytesForCurrentThread();
        var list = BuildFrame(width, height);
        var r0 = Stopwatch.GetTimestamp();
        if (_zoom == 1f) _rasterizer.Paint(canvas, list);
        else
        {
            var restore = canvas.Save();
            canvas.Scale(_zoom);
            _rasterizer.Paint(canvas, list);
            canvas.RestoreToCount(restore);
        }
        // The full-frame path reports its timings too. Only RenderIncremental used to, so on the GL
        // window — which draws every frame with this — LastFrame never changed after startup.
        LastFrame = new FrameTimings(_tLayout, _tPaint, 0, Stopwatch.GetElapsedTime(r0).TotalMilliseconds, 0);
    }

    // The previously-presented frame's commands, for RenderIncremental's damage diff. Only that path
    // writes these — Render/RenderToImage stay stateless full repaints.
    private IReadOnlyList<Paint.PaintCommand>? _lastPresented;
    private float _lastPresentedW, _lastPresentedH;

    // ---- the surface fast path ----------------------------------------------------------------
    // Everything that can change the rendered output EXCEPT a live surface swapping its frame
    // bumps _inputsVersion (dispatch shims, Rebuild, Animate, image arrivals). BuildFrame stamps
    // the version it was built from. When they match at render time, the retained display list is
    // still exact — a new video frame changed no command (DrawSurface resolves at raster time) —
    // so the frame costs one clipped raster of the video rect instead of layout+paint+diff of the
    // whole page (measured 3.49 ms → the ~0.3 ms floor on the Showcase).
    private int _inputsVersion = 1, _builtVersion;
    private DisplayList? _lastList; // the retained list the fast path re-rasters
    private readonly Dictionary<Paint.ISurfaceSource, SKImage?> _seenSurfaceFrames = new();
    // The culled replay for the fast path's damage rect — identical from frame to frame while the
    // video sits still, so cull once and reuse until the list or the rect changes.
    private IReadOnlyList<Paint.PaintCommand>? _cullCache;
    private SKRectI _cullCacheRect;
    private object? _cullCacheList;
    private DrawSurface[] _lastListSurfaces = []; // pre-extracted, so fast frames skip the full walk

    /// <summary>One user-perceived character: a single UTF-16 unit, or one surrogate pair.</summary>
    private static bool IsSingleCodePoint(string s) =>
        s.Length == 1 || (s.Length == 2 && char.IsHighSurrogate(s[0]) && char.IsLowSurrogate(s[1]));

    private bool Bump(bool changed)
    {
        if (changed)
        {
            // Every dispatch is assumed to have touched something layout reads — except one that
            // has said, on its way out, that it did not (see LayoutCurrent).
            var keep = _bumpKeepsLayout && _layoutVersion == _inputsVersion;
            _inputsVersion++;
            if (keep) _layoutVersion = _inputsVersion;
        }
        _bumpKeepsLayout = false;
        return changed;
    }
    private bool _bumpKeepsLayout;

    /// <summary>Monotonic counter of input-driven content changes (dispatches, rebuilds, animation
    /// writes, image arrivals) — live-surface frame swaps deliberately excluded. Lets a host skip
    /// work that depends only on semantics/layout, e.g. re-publishing an accessibility snapshot
    /// 60×/s while a video merely plays.</summary>
    public int ContentVersion => _inputsVersion;

    // Union into `damage` the box of every DrawSurface whose frame changed since the last render,
    // remembering the new references. The damage DIFF can't see those changes — two DrawSurface
    // records with the same source and geometry compare equal by design. `prune` (the normal,
    // freshly-built path) also drops remembered sources that left the list, so retired players
    // don't accumulate. A first-sight source unions its rect too — on the normal path the diff
    // already covers it (harmless double-union), and the fast path can't meet one.
    /// <summary>Map a damage rectangle returned by <see cref="RenderIncremental"/> into DEVICE pixels,
    /// for a host that applied its OWN scale to the canvas before calling it — a HiDPI present, or an
    /// authored design size fitted to the viewport. Such a host renders the document at logical size
    /// and scales the raster, so the rectangle comes back in logical units and the region it must
    /// re-upload is that rectangle scaled.
    ///
    /// <para>Rounds OUTWARD and clamps to the surface, for the reasons in <c>DeviceRect</c>: short by
    /// a fraction of a device pixel leaves a stale seam, past the edge is an out-of-bounds upload.
    /// Identity at <paramref name="scale"/> 1, so a host can call it unconditionally (#99).</para></summary>
    public static SKRectI ScaleDamageToDevice(SKRectI logical, float scale, int deviceWidth, int deviceHeight)
    {
        var left = Math.Max(0, (int)MathF.Floor(logical.Left * scale));
        var top = Math.Max(0, (int)MathF.Floor(logical.Top * scale));
        var right = Math.Min(deviceWidth, (int)MathF.Ceiling(logical.Right * scale));
        var bottom = Math.Min(deviceHeight, (int)MathF.Ceiling(logical.Bottom * scale));
        return right <= left || bottom <= top ? SKRectI.Empty : new SKRectI(left, top, right, bottom);
    }

    /// <summary>Map a DOCUMENT-space damage rectangle to the DEVICE rectangle a host re-uploads.
    /// Zoom is a uniform <c>canvas.Scale</c> — no rotation, no skew — so this is an exact multiply.
    /// The care is all in rounding OUTWARD: floor the minimum and ceil the maximum, because a
    /// rectangle short by a fraction of a device pixel leaves a stale seam on screen, while one that
    /// is a pixel too generous costs a pixel. Clamped to the surface, since the result is an upload
    /// region and an out-of-bounds one is a host-side fault (#99).</summary>
    private SKRectI DeviceRect(SKRect doc, float width, float height)
    {
        var s = _zoom;
        var left = Math.Max(0, (int)MathF.Floor(doc.Left * s));
        var top = Math.Max(0, (int)MathF.Floor(doc.Top * s));
        var right = Math.Min((int)MathF.Ceiling(width), (int)MathF.Ceiling(doc.Right * s));
        var bottom = Math.Min((int)MathF.Ceiling(height), (int)MathF.Ceiling(doc.Bottom * s));
        return right <= left || bottom <= top ? SKRectI.Empty : new SKRectI(left, top, right, bottom);
    }

    private SKRect SurfaceDamage(IReadOnlyList<Paint.PaintCommand> cmds, SKRect damage, bool prune)
    {
        List<Paint.ISurfaceSource>? present = prune ? new() : null;
        // A source may be drawn by MORE THAN ONE element — four sizes of one Lottie, a video and
        // its thumbnail — and a new frame damages every one of them. Remembering the frame as soon
        // as the first element was seen made the rest look unchanged, so only the first was
        // repainted and the others showed whatever frame they were last drawn with. (It went
        // unnoticed while a Lottie handed out a new image on every read, which made every element
        // look changed for the wrong reason.) So: which sources changed is decided against what
        // was remembered BEFORE this pass, and remembered only after it.
        List<(Paint.ISurfaceSource Source, SKImage? Frame)>? changed = null;
        foreach (var cmd in cmds)
        {
            if (cmd is not DrawSurface ds) continue;
            present?.Add(ds.Source);
            var frame = ds.Source.CurrentFrame;
            if (_seenSurfaceFrames.TryGetValue(ds.Source, out var seen) && ReferenceEquals(seen, frame)) continue;
            (changed ??= new()).Add((ds.Source, frame));
            var r = SKRect.Create(ds.X, ds.Y, ds.W, ds.H);
            damage = damage.IsEmpty ? r : SKRect.Union(damage, r);
        }
        if (changed is not null)
            foreach (var (source, frame) in changed) _seenSurfaceFrames[source] = frame;
        if (present is not null && _seenSurfaceFrames.Count > present.Count)
        {
            List<Paint.ISurfaceSource>? drop = null;
            foreach (var k in _seenSurfaceFrames.Keys) if (!present.Contains(k)) (drop ??= new()).Add(k);
            if (drop is not null) foreach (var k in drop) _seenSurfaceFrames.Remove(k);
        }
        return damage;
    }

    /// <summary>Blur a rotated or skewed <c>box-shadow</c> once and redraw the result, instead of
    /// blurring it again every frame. On by default (#334).
    ///
    /// <para>A GPU draws a blurred rounded rectangle cheaply only while it stays axis-aligned; turned
    /// or skewed, Skia blurs it on the CPU for every shadow on every frame, which is what pegged a
    /// phone's core under forty wobbling tiles. With this on, such a shadow is blurred into a small
    /// image once and drawn as a textured quad. Axis-aligned shadows are drawn as before either way.
    /// On a Pixel 10 Pro Fold the frame lab's heavy scene went from 46–48 fps and every refresh
    /// missed to 82 fps (timer pacing) or a locked 120 (display pacing), at half the CPU.</para>
    ///
    /// <para>Set it <c>false</c> to have every shadow blurred where it is drawn: under a large
    /// zoom-in a cached shadow is slightly softer than a live one.</para></summary>
    public bool CacheTransformedShadows
    {
        get => _rasterizer.CacheTransformedShadows;
        set
        {
            if (_rasterizer.CacheTransformedShadows == value) return;
            _rasterizer.CacheTransformedShadows = value;
            InvalidateRetainedFrame();
            _inputsVersion++;
        }
    }

    /// <summary>How many shadow images <see cref="CacheTransformedShadows"/> is holding — zero while
    /// it is off, or while nothing rotated has a shadow. Diagnostics: the way to see the switch is
    /// doing something.</summary>
    public int CachedShadowCount => _rasterizer.CachedShadowCount;

    /// <summary>Whether live surfaces — video, Lottie, GL viewports — are drawn through mipmaps.
    /// <c>true</c> by default: the smoothest picture for a clip shown much smaller than its
    /// natural size, at the price of building a mip chain for every frame that arrives.
    ///
    /// <para>Set it <c>false</c> where that price matters more than the last of the smoothing — a
    /// phone, a CPU-rendered web page, a wall of small previews. A frame is then sampled
    /// bilinearly: the same to the eye down to about half size, coarser below it. Still images are
    /// not affected; they build their mipmaps once and keep them.</para></summary>
    public bool SurfaceMipmaps
    {
        get => _rasterizer.SurfaceMipmaps;
        set
        {
            if (_rasterizer.SurfaceMipmaps == value) return;
            _rasterizer.SurfaceMipmaps = value;
            // The same commands now draw different pixels, which no damage diff can see.
            InvalidateRetainedFrame();
            _inputsVersion++;
        }
    }

    /// <summary>The host's retained canvas lost its pixels (its backing surface was recreated —
    /// e.g. the SDL window rebuilt its bitmap+texture on a size change). The damage diff would
    /// otherwise keep assuming last frame's pixels are still on screen and repaint only what
    /// changed — into a blank surface, leaving everything else black. Dropping the diff base
    /// makes the next <see cref="RenderIncremental"/> a full repaint.</summary>
    public void InvalidateRetainedFrame() { _lastPresented = null; _lastList = null; }

    /// <summary>Where the last rendered frame's time went — the observability the video work runs
    /// on. Layout + paint-list come from <see cref="BuildFrame"/>; diff + raster + damage area
    /// from <see cref="RenderIncremental"/> (a full <see cref="Render"/> reports raster only).</summary>
    public readonly record struct FrameTimings(
        double LayoutMs, double PaintListMs, double DiffMs, double RasterMs, int DamagePixels,
        bool FastPath = false)
    {
        public double TotalMs => LayoutMs + PaintListMs + DiffMs + RasterMs;

        /// <summary>Paint commands in the display list this frame was drawn from.</summary>
        public int Commands { get; init; }

        /// <summary>Managed bytes the frame allocated on the rendering thread, from the start of
        /// <see cref="Render"/> / <see cref="RenderIncremental"/> to its end. The number a
        /// millisecond figure cannot give you: it is the same on every machine, and on a phone or in
        /// a browser it is what decides how often the collector interrupts an animation.</summary>
        public long AllocatedBytes { get; init; }

        /// <summary>Whether the frame laid the tree out. False when nothing layout reads had
        /// changed since the last one — a paint-only animation tick, a list coasting after a
        /// flick — and the frame reused the geometry it had.</summary>
        public bool LaidOut { get; init; }

        /// <summary>The frame's layout was of a few boxes, not the tree: since the last one only
        /// text had changed, and laying out the boxes that hold it again changed nothing around
        /// them. <see cref="LaidOut"/> is true as well.</summary>
        public bool LaidOutPartly { get; init; }

        /// <summary>Subtrees the frame's layout skipped because a rebuild had kept them unchanged
        /// — recycled with the same styles, the same children and the same constraints — so their
        /// geometry from the last layout still stood. Zero on a frame after anything but a
        /// rebuild.</summary>
        public int LayoutsKept { get; init; }
    }

    /// <summary>What the most recent rebuild was able to keep. A rebuild makes the document again
    /// from the template and the model, a unit at a time — a unit being an element that can hide,
    /// a repeated element, or one with enough under it to be worth keeping — and this counts the
    /// units it reached. A unit inside one that was kept is not reached, and not counted.</summary>
    /// <param name="HiddenCarried">Units that came out <c>display:none</c> and were moved over
    /// from the previous rebuild as they stood, because nothing they bind had changed.</param>
    /// <param name="HiddenMade">Units that came out <c>display:none</c> and were made from the
    /// template: seen for the first time, bound to something that changed, or written to since
    /// (a validation message, a focus mark).</param>
    /// <param name="VisibleCarried">Visible units moved over with their components already
    /// expanded (<see cref="ReuseUnchangedMarkup"/>).</param>
    /// <param name="VisibleMade">Visible units made from the template and expanded: bound to
    /// something that changed, written to since they were made, or holding a component whose
    /// expansion is not known to be stable.</param>
    /// <param name="Patched">The refresh made nothing at all: the document, its expanded
    /// components and its render tree are the ones it had, and the values that changed were
    /// written into them. The four counts are then zero.</param>
    /// <param name="ValuesWritten">How many values a patched refresh wrote — zero when the model
    /// had not changed anything the page shows.</param>
    public readonly record struct RebuildStats(int HiddenCarried, int HiddenMade, int VisibleCarried = 0, int VisibleMade = 0,
        bool Patched = false, int ValuesWritten = 0);

    /// <summary>What the most recent rebuild skipped (see <see cref="RebuildStats"/>).</summary>
    public RebuildStats LastRebuild { get; private set; }

    /// <summary>Timings of the most recent rendered frame (see <see cref="FrameTimings"/>).</summary>
    public FrameTimings LastFrame
    {
        get => _lastFrame;
        private set
        {
            _lastFrame = value with
            {
                Commands = _frameCommands,
                AllocatedBytes = GC.GetAllocatedBytesForCurrentThread() - _frameAllocStart,
                LaidOut = _frameLaidOut,
                LaidOutPartly = _frameLaidOut && _frameLaidOutPartly,
                LayoutsKept = TakeKeptLayoutHits(),
            };
            _frameLaidOut = false; // a frame that never reaches BuildFrame (the fast path) laid nothing out
            _frameLaidOutPartly = false;
            Performance?.AddFrame(_lastFrame);
        }
    }
    private FrameTimings _lastFrame;
    private long _frameAllocStart; // stamped where a frame begins, read where LastFrame is set
    private int _frameCommands;
    private bool _frameLaidOut;
    private bool _frameLaidOutPartly;

    /// <summary>A per-document record of frames and rebuilds, for the dev tools' Performance view.
    /// Null — and free — unless they attach one.</summary>
    internal DevTools.PerformanceLog? Performance { get; set; }
    private double _tLayout, _tPaint; // BuildFrame's contribution to the frame being rendered

    /// <summary>Live playback internals of every open video player that reports any
    /// (<see cref="Media.IVideoPlayer.DiagnosticsSummary"/>) — one line per player, or null.</summary>
    public string? VideoDiagnostics
    {
        get
        {
            List<string>? lines = null;
            foreach (var p in _videoPlayers.Values)
                if (p.DiagnosticsSummary is { Length: > 0 } s) (lines ??= []).Add(s);
            return lines is null ? null : string.Join("\n", lines);
        }
    }

    /// <summary>Render for a host whose canvas RETAINS its pixels between frames (the SDL software
    /// bitmap, the WASM staging bitmap): diffs this frame's display list against the last one presented,
    /// clips the repaint to the damaged rectangle, and returns that rectangle — or <c>null</c> when the
    /// frame is identical, in which case nothing was drawn and the host can skip presenting entirely.
    /// The very first call (and any viewport size change) repaints in full. Only valid when every frame
    /// lands on the SAME retained canvas; one-shot renders should use <see cref="Render"/>.
    /// The result is visually identical to a full render; anti-aliased pixels of primitives crossing the
    /// damage boundary may differ from a monolithic render by a couple of least-significant bits (Skia
    /// computes AA coverage against the clip).</summary>
    public SKRectI? RenderIncremental(SKCanvas canvas, float width, float height, SKColor background)
    {
        // Damage is computed in DOCUMENT space and returned in DEVICE space; DeviceRect maps between
        // them. This used to give up and repaint in full whenever _zoom != 1, on the grounds that zoom
        // is "a deliberate, occasional act" — true of Ctrl+plus, false of a device pixel ratio, which
        // is 2 on a HiDPI screen and 1.25 or 1.5 on a fractionally-scaled desktop. Scale 1 is the
        // exception, so that bail-out cost damage tracking on most machines (#99).

        // Posted work FIRST, before the fast path below can decide that nothing changed. Post wakes a
        // render-on-demand host (HasActiveAnimations) precisely so that a frame runs the work — and
        // the queue used to be drained only inside BuildFrame, which the fast path skips. On the SDL
        // software window, the one host that draws incrementally, posted work therefore never ran
        // while the page was otherwise idle, and the host was woken for it again on every tick, for
        // ever. Work that changes the page (a Refresh, a dispatch) bumps _inputsVersion, so draining
        // here sends this frame down the full path, exactly as if the work had arrived as input.
        _frameAllocStart = GC.GetAllocatedBytesForCurrentThread();
        DrainPosted();

        // FAST PATH: no input/rebuild/animation touched the document since the retained list was
        // built — only live-surface frames can differ. Re-raster the SAME list clipped to the
        // changed surfaces (DrawSurface resolves its frame at raster time); skip layout, paint
        // building and the diff entirely.
        if (_builtVersion == _inputsVersion && _lastList is { } retained && _lastPresented is not null
            && _lastPresentedW == width && _lastPresentedH == height)
        {
            var f0 = Stopwatch.GetTimestamp();
            var surface = SurfaceDamage(_lastListSurfaces, SKRect.Empty, prune: false);
            if (surface.IsEmpty)
            {
                LastFrame = new FrameTimings(0, 0, 0, 0, 0, FastPath: true);
                return null;                                   // no new frames either — clean
            }
            // TWO rectangles, and mixing them paints the wrong region: the cull is matched against
            // command bounds, which are in document space; the clip and the returned rect are what
            // the host re-uploads, which is device space.
            var srect = SKRectI.Ceiling(surface);
            var sdev = DeviceRect(surface, width, height);
            if (sdev.IsEmpty)
            {
                LastFrame = new FrameTimings(0, 0, 0, 0, 0, FastPath: true);
                return null;
            }
            // Replay only what intersects the rect: submitting the whole page for Skia to
            // clip-reject costs more than the video raster itself (measured ~2.3 ms of walk).
            // The culled list is stable while the video sits still — cull once, reuse.
            if (_cullCache is null || !ReferenceEquals(_cullCacheList, retained) || _cullCacheRect != srect)
            {
                _cullCache = Paint.DamageDiff.CullTo(retained.Commands, srect);
                _cullCacheList = retained;
                _cullCacheRect = srect;
            }
            canvas.Save();
            canvas.ClipRect(sdev);                             // device: clip before the scale
            canvas.Clear(background);
            if (_zoom != 1f) canvas.Scale(_zoom);              // …then draw in document units
            _rasterizer.Paint(canvas, _cullCache);
            canvas.Restore();
            LastFrame = new FrameTimings(0, 0, 0, Ms(f0, Stopwatch.GetTimestamp()),
                sdev.Width * sdev.Height, FastPath: true);
            return sdev;
        }

        var list = BuildFrame(width, height);
        var t0 = Stopwatch.GetTimestamp();
        var prev = _lastPresentedW == width && _lastPresentedH == height ? _lastPresented : null;
        // Document dimensions: the commands being diffed are in document space, so the bound they
        // are clamped against must be too — at zoom 2 the host's pixels are twice the page's.
        var damage = Paint.DamageDiff.Compute(prev, list.Commands, width / _zoom, height / _zoom);
        damage = SurfaceDamage(list.Commands, damage, prune: true); // frames may ALSO have arrived
        var t1 = Stopwatch.GetTimestamp();
        _lastPresented = list.Commands;
        _lastList = list;
        // Stamp HERE, not inside BuildFrame: the stamp vouches for the RETAINED list. Other
        // BuildFrame callers (headless layout, the threaded host, the a11y tree) never update
        // _lastList — a stamp there would let the fast path re-raster a stale list.
        _builtVersion = _inputsVersion;
        _lastPresentedW = width; _lastPresentedH = height;
        // Pre-extract the (few) DrawSurface commands so fast frames need not walk the whole list.
        List<DrawSurface>? surfaces = null;
        foreach (var cmd in list.Commands)
            if (cmd is DrawSurface ds) (surfaces ??= new(2)).Add(ds);
        _lastListSurfaces = surfaces?.ToArray() ?? [];
        if (damage.IsEmpty)
        {
            LastFrame = new FrameTimings(_tLayout, _tPaint, Ms(t0, t1), 0, 0);
            return null;                                       // identical frame — nothing to present
        }

        var rect = DeviceRect(damage, width, height);
        if (rect.IsEmpty)
        {
            LastFrame = new FrameTimings(_tLayout, _tPaint, Ms(t0, t1), 0, 0);
            return null;                                       // nothing of it lands on the surface
        }
        canvas.Save();
        canvas.ClipRect(rect);                                 // device: clip before the scale
        canvas.Clear(background);                              // Clear respects the clip
        if (_zoom != 1f) canvas.Scale(_zoom);                  // …then draw in document units
        // Replay only what reaches the damage. Handing Skia the whole list to clip-reject is not
        // free: the rasteriser has already shaped the text and built the gradient by the time the
        // draw is rejected, so a hover on one button cost every line on the page. Past about half
        // the viewport the cull saves less than its own walk, and the whole list goes as before.
        var docArea = (width / _zoom) * (height / _zoom);
        if (damage.Width * damage.Height < docArea * 0.5f)
            _rasterizer.Paint(canvas, Paint.DamageDiff.CullTo(list.Commands, damage));
        else
            _rasterizer.Paint(canvas, list);
        canvas.Restore();
        LastFrame = new FrameTimings(_tLayout, _tPaint, Ms(t0, t1), Ms(t1, Stopwatch.GetTimestamp()),
            rect.Width * rect.Height);
        return rect;
    }

    private static double Ms(long from, long to) => (to - from) * 1000.0 / Stopwatch.Frequency;

    /// <summary>The UI-thread half of the commit-snapshot seam: lay out, scroll the caret into view,
    /// and paint the render tree (with caret/selection/focus-ring) into an immutable
    /// <see cref="DisplayList"/> — <b>without rasterising</b>. A threaded host hands this to a render
    /// thread (see <c>ThreadedPresenter</c>); <see cref="Render"/> just rasterises it inline.</summary>
    public DisplayList BuildFrame(float hostWidth, float hostHeight)
    {
        // Sizes arrive in the WINDOW's logical pixels and the document is laid out at size/Zoom.
        // Dividing here — rather than in each caller — is what keeps Render, the semantics tree and
        // every test speaking one coordinate space.
        float width = hostWidth / _zoom, height = hostHeight / _zoom;
        var t0 = Stopwatch.GetTimestamp();
        // Anything another thread handed us, run HERE: on the render thread, before layout, so it is
        // indistinguishable from input that arrived on this thread and its effects paint this frame.
        DrainPosted();
        // Then publish which control is focused, as an ATTRIBUTE, so `:focus` can reach it. Done
        // here rather than at each of the dozen places focus moves: one spot catches a press, a
        // click, a controller, an accessibility client and an overlay opening, and cannot be
        // forgotten by the next thing that moves focus.
        if (ApplyFocusAttribute()) ReStyle();
        // @media and viewport units both depend on the viewport size — re-resolve styles when
        // either axis changes (height-qualified queries are how phone landscape and a desktop
        // window are told apart; vh/vw are resolved to px at style time and must be re-folded).
        if ((_hasMedia || _hasViewportUnits)
            && (Math.Abs(width - _viewportWidth) > 0.5f || Math.Abs(height - _viewportHeight) > 0.5f))
        {
            _viewportWidth = width;
            _viewportHeight = height;
            Rebuild();
        }
        EnsureFontFaces();
        // The viewport changed height under a focused field. Shorter is the soft keyboard arriving
        // (every host reports it as a shorter viewport) and the caret has NOT moved, so the ordinary
        // caret-follow would not look again and the field just tapped would sit behind the keyboard.
        // Taller only matters while the page is panned: that is the keyboard leaving, and the pan
        // it needed has to be let go.
        if (_focusKey is not null && _revealHeight > 0 && MathF.Abs(height - _revealHeight) > 0.5f)
        {
            var grew = height > _revealHeight;
            if (!grew || _viewportPan != 0) _caretMoved = true;
            if (grew) _revealFromRest = true;
        }
        _revealHeight = height;
        // Lay out — unless nothing layout reads has changed since the tree was last laid out at
        // this size, which is every frame of a paint-only animation and of a list coasting after a
        // flick. See LayoutCurrent for what "nothing" has to mean.
        if (!LayoutCurrent(width, height))
        {
            _frameLaidOutPartly = TryPartialLayout(width, height);
            if (!_frameLaidOutPartly) LayoutTree(width, height);
            VerifyCarriedHover(width, height);
            _frameLaidOut = true;
        }
        // Recorded BEFORE the capture pass, which reads the viewport height to bound what an
        // auto-height virtual list may window. Assigning it afterwards left that height at 0 on the
        // very first layout, so the first list measured itself as 1px tall and the next frame built
        // one row where it needed eight — a visible flash of a nearly empty list, once, at startup.
        _laidOutWidth = width; _laidOutHeight = height;
        StampLayout();
        CaptureVirtualHeights(_root); // measured pitches + scroll anchoring, before anything reads offsets
        ScrollCaretIntoView(height); // after layout, before paint: keep the caret visible
        ScrollCaretIntoViewX(); // and horizontally, in a single-line (nowrap) field
        var t1 = Stopwatch.GetTimestamp();
        _tLayout = Ms(t0, t1);

        // Re-attach the hovered scrollbar to THIS tree. The flag lives on a node and the tree is
        // rebuilt constantly, so the path is the durable half — without this a bar lit up under the
        // pointer and went dark again on the next rebuild, for as long as the pointer sat still.
        ApplyScrollbarHot();
        StampShaderInputs();
        _images.DisplayScale = _zoom * Surfaces.DeviceScale;   // images decoded at the pixels they fill
        var list = _painter.Build(_root);
        // A panned page has moved off one end of the viewport and left a strip nothing paints. It
        // is the page's own colour that belongs there, as a browser's canvas takes the body's —
        // not whatever the host happened to clear with.
        if (_viewportPan != 0 && PageBackground is { Alpha: > 0 } pageBg)
        {
            var strip = MathF.Min(MathF.Abs(_viewportPan), height);
            list.Insert(0, new FillRect(0, _viewportPan > 0 ? height - strip : 0, width, strip, CornerRadii.None, pageBg));
        }
        // Caret + selection are drawn outside the scrolled subtree, so clip them to the focused
        // field's scroll box — otherwise they'd draw over neighbours when the field is scrolled.
        var clip = CaretClipRect();
        if (clip is { } c) list.Add(new PushClip(c.X, c.Y, c.W, c.H, c.Radius));
        AppendSelection(list);
        AppendCompositionUnderline(list);
        AppendCaret(list);
        if (clip is not null) list.Add(new PopClip());
        AppendFocusRing(list);
        WrapPageShaders(list, width, height);
        _tPaint = Ms(t1, Stopwatch.GetTimestamp());
        _frameCommands = list.Commands.Count;
        list.SurfaceMipmaps = _rasterizer.SurfaceMipmaps; list.CacheTransformedShadows = _rasterizer.CacheTransformedShadows;
        _images.FrameBuilt();
        return list;
    }

    private const char MaskChar = '•'; // • — the bullet a masked (data-mask) field paints per character
    private const double MaskPeekSeconds = 1.4; // how long a masked field shows its last-typed char

    // Mask <paramref name="plain"/> for a data-mask field: one bullet per UTF-16 unit (so caret/
    // selection/scroll offsets line up 1:1 with the mask), except the one character being peeked
    // (_maskRevealPos) after a keystroke, which stays visible until Animate() expires the peek.
    private string MaskText(string plain)
    {
        if (!_focusMask) return plain;
        var arr = new char[plain.Length];
        for (var i = 0; i < plain.Length; i++) arr[i] = i == _maskRevealPos ? plain[i] : MaskChar;
        return new string(arr);
    }

    // The text to DISPLAY/measure for the focused field: the raw edit buffer (or the bound value),
    // masked when the field opted in via data-mask (e.g. <cupri-password>).
    private string FocusedDisplayText()
    {
        var value = _editBuffer ?? (_focusKey is null ? null : BindingEngine.Resolve(_model, _focusKey)?.ToString()) ?? "";
        return MaskText(value);
    }

    // If the caret moved (typing/nav, not wheel) and its field scrolls, nudge that container's
    // ScrollY so the caret's row sits inside the visible band.
    /// <summary>Ask for the caret to be scrolled back into view on the next frame, even though it
    /// has not moved.
    ///
    /// The caret-follow normally fires when the caret itself moves, which is the right trigger for
    /// typing. It is the wrong trigger for the VIEWPORT moving: tapping a field sets the caret while
    /// the window is still full height, and the soft keyboard only takes its half of the screen a
    /// moment later. By then the caret has not moved, so nothing looked again — and the field you
    /// had just tapped sat behind the keyboard. A host calls this whenever the usable area changes.</summary>
    public void EnsureCaretVisible()
    {
        if (_focusKey is null) return;
        _caretMoved = true;
        Rebuild();
    }

    /// <summary>
    /// How far the whole document is currently slid up (positive) or down (negative) to keep the
    /// field being typed into on screen, in document units. Zero almost always.
    ///
    /// <para>Scrolling is how a focused field is normally revealed, and it is tried first, through
    /// every scroller the field sits in. This is what is left when scrolling cannot do it: a field
    /// at the bottom of a page that does not scroll, on a screen the soft keyboard has just halved.
    /// There is nothing to scroll, so the page itself moves — the same thing a browser does with
    /// its visual viewport, and the same thing Android calls <c>adjustPan</c>.</para>
    ///
    /// <para>It moves no further than the field needs, stays put while the next field tapped is
    /// already visible, and goes back to zero when the field loses focus or the viewport grows
    /// back enough to show the field where it was laid out. Everything follows it — paint,
    /// hit-testing, the accessibility tree, the caret rectangle a host hands its IME — because it
    /// is applied to the laid-out tree rather than to the canvas.</para>
    /// </summary>
    public float ViewportPanY => _viewportPan;

    private float _viewportPan;       // applied to the tree after every layout — see LayoutTree
    private float _revealHeight;      // the viewport height the caret was last revealed against
    private bool _revealFromRest;     // the viewport grew: recompute the pan from zero, not from where it is

    /// <summary>Layout, then the viewport pan on top of it. Layout pins the root to 0,0 every time,
    /// so the pan has to be put back every time — which is also what makes it survive a rebuild.</summary>
    private void LayoutTree(float width, float height)
    {
        _partialLayout = null;
        // What a rebuild kept (StyleResolver.Settle) answers only for the size, fonts and surfaces
        // the old tree was laid out against, and not while anything animates: an animation writes
        // sizes into styles after the tree is built.
        _layout.KeptGeneration = _pendingKeptGen != 0 && width == _laidOutWidth && height == _laidOutHeight
            && _layoutFonts == _fonts.Generation && _layoutSurfaces == Surfaces.LayoutStamp()
            && !_transitions.Active && !_hasActiveAnim ? _pendingKeptGen : 0;
        _pendingKeptGen = 0;
        try { _layout.Layout(_root, width, height); }
        finally { _layout.KeptGeneration = 0; }
        ShiftViewport(_viewportPan);
    }

    private int _keptGenCounter;       // the last keep generation a rebuild handed out
    private int _pendingKeptGen;       // the one the next layout may use, or 0

    /// <summary>Subtrees whose layout a rebuild kept and the layout since skipped — reset as it is
    /// read. For tests and the benchmark.</summary>
    internal int TakeKeptLayoutHits() { var n = _layout.KeptHits; _layout.KeptHits = 0; return n; }

    private bool HasUserSizes(Dictionary<string, NodeState>? map)
    {
        if (map is not null)
            foreach (var st in map.Values)
                if (st.ResizeW is not null || st.ResizeH is not null || st.SplitGrow is not null) return true;
        foreach (var st in _scrollMemory.Values)
            if (st.ResizeW is not null || st.ResizeH is not null || st.SplitGrow is not null) return true;
        return false;
    }

    /// <summary>The boxes a patch changed text in, and what each measured before — kept by
    /// <see cref="TryPatch"/> for the layout that follows it, valid only while nothing else has
    /// changed (<see cref="Version"/> is the inputs version the patch left).</summary>
    private sealed record PartialLayout(int Version, List<(RenderNode Box, float Min, float Max, bool Measured)> Boxes);
    private PartialLayout? _partialLayout;

    /// <summary>
    /// Lay out only the boxes whose text a patch changed, when that is provably all the layout the
    /// change needs (<see cref="LayoutEngine.TryRelayout"/>). True when it was; false, and the
    /// caller lays out the whole tree, otherwise — including when anything at all happened between
    /// the patch and now besides the patch itself.
    /// </summary>
    private bool TryPartialLayout(float width, float height)
    {
        if (_partialLayout is not { } part) return false;
        _partialLayout = null;
        if (part.Version != _inputsVersion || width != _laidOutWidth || height != _laidOutHeight
            || _layoutFonts != _fonts.Generation || _layoutSurfaces != Surfaces.LayoutStamp()
            || _scrolledSinceLayout || _layout.HasScrollDependentBoxes(_root)) return false;
        foreach (var (box, min, max, measured) in part.Boxes)
        {
            // Measured BEFORE it is laid out again: it is what an ancestor sizing by content would
            // see, and it is the same either side of the relayout.
            if (measured && _layout.ContentWidths(box) != (min, max)) return false;
            if (!_layout.TryRelayout(box)) return false;
        }
        StampLayout();
        return true;
    }

    private void SetViewportPan(float pan)
    {
        if (MathF.Abs(pan) < 0.5f) pan = 0;
        ShiftViewport(pan - _viewportPan);
        _viewportPan = pan;
    }

    // The root carries everything in flow. A position:fixed node owns viewport coordinates of its
    // own, so the root does not carry it — and mostly it should not be carried: a tab bar, a toast
    // or a scrim is pinned to the SCREEN, and a pan that dragged it up the page would leave it
    // floating in the middle of the content. See PanFollowers for the ones that do go.
    private void ShiftViewport(float dy)
    {
        if (dy == 0) return;
        _root.Y -= dy;
        foreach (var layer in PanFollowers(FocusedNode(), pinned: null)) layer.Y -= dy;
    }

    /// <summary>
    /// The position:fixed nodes that travel with a viewport pan; the rest go to
    /// <paramref name="pinned"/>.
    ///
    /// <para>Three kinds follow the page. The one holding the focused field, because that field is
    /// what the pan is for — a sheet or dialog with a form in it. A popup anchored to something
    /// that moved (a combobox's list, under the field being typed into), or it would come away
    /// from its anchor. And anything fixed INSIDE one of those, which belongs to it.</para>
    /// </summary>
    private List<RenderNode> PanFollowers(RenderNode? field, List<RenderNode>? pinned)
    {
        var followers = new List<RenderNode>();
        Walk(_root, inFollower: false);
        return followers;

        void Walk(RenderNode n, bool inFollower)
        {
            foreach (var c in n.Children)
            {
                var follows = inFollower;
                if (c.IsTopLayer)
                {
                    follows = inFollower || Holds(c, field) || AnchorMoves(c);
                    if (follows) followers.Add(c);
                    else if (c.Style.Display != DisplayType.None) pinned?.Add(c);
                }
                Walk(c, follows);
            }
        }

        static bool Holds(RenderNode layer, RenderNode? node)
        {
            for (var n = node; n is not null; n = n.Parent) if (ReferenceEquals(n, layer)) return true;
            return false;
        }

        // In flow, or inside the layer that holds the field: either way its anchor moved.
        bool AnchorMoves(RenderNode popup)
        {
            if (popup.Element?.GetAttribute("data-cupri-anchor") is not { Length: > 0 } id) return false;
            if (FindNode(_root, n => n.Element?.GetAttribute("id") == id) is not { } anchor) return false;
            for (var n = anchor; n is not null; n = n.Parent)
                if (n.IsTopLayer) return Holds(n, field);
            return true;
        }

        static RenderNode? FindNode(RenderNode n, Func<RenderNode, bool> match)
        {
            if (match(n)) return n;
            foreach (var c in n.Children) if (FindNode(c, match) is { } f) return f;
            return null;
        }
    }

    /// <summary>
    /// Bring the focused field back on screen: through every scroller it sits in, then against the
    /// viewport itself.
    ///
    /// <para>Runs when the caret moved (typing, a tap, focus arriving) or the viewport shrank under
    /// a focused field — the soft keyboard, on every host, since each of them reports it as a
    /// shorter viewport. Never on an ordinary frame: a reader who scrolls away from the field they
    /// are typing in is allowed to, until they type again.</para>
    ///
    /// <para>Three steps, each doing only what the one before could not. Innermost first, every
    /// scroller shows the field inside its own band — nearest alone is not enough, a list inside a
    /// scrolling page has to end up visible in both. Then, if the field is in every band and still
    /// off the screen (a scroller taller than what the keyboard left), the scrollers give what
    /// range they have towards the viewport. Then the page pans by whatever remains.</para>
    /// </summary>
    private void ScrollCaretIntoView(float viewportHeight)
    {
        if (_focusKey is null)
        {
            // Nothing is being typed into, so nothing is owed a displaced page.
            SetViewportPan(0);
            return;
        }
        if (!_caretMoved) return;
        _caretMoved = false;
        var field = FocusedNode();
        if (field is null) return;

        // Minimal movement is the rule — except when the viewport GREW. Then the pan was for a
        // keyboard that has gone, and holding it would leave the page displaced over empty space.
        if (_revealFromRest) SetViewportPan(0);
        _revealFromRest = false;

        var anchor = FindCaretAnchor(field) ?? field;
        var value = FocusedDisplayText();
        var caret = Math.Clamp(_caret, 0, value.Length);
        var t = RowForCaret(BuildTextRows(anchor, value), caret); // wrap-aware for textarea + wrapped field

        // Reveal the FIELD's border box, not just the caret's text row — with breathing room.
        // Scrolling the bare row flush to the band's last pixel is technically "visible", but on a
        // phone it parks the field's bottom chrome exactly against whatever sits below the
        // scroller (the tab bar), which reads as the keyboard/footer covering the input — the
        // device report that prompted this. A field taller than the band (a big textarea) falls
        // back to the row, which is the only part that MUST be seen.
        const float margin = 8f;
        var (_, fieldY) = PaintedTopLeft(field);
        float rowTop = t.Y, rowBottom = t.Y + t.Height;
        float boxTop = fieldY - margin, boxBottom = fieldY + field.Height + margin;

        // The boxes do not move until the next layout, so what each scroll did is tracked here
        // rather than read back. Two of them: a textarea scrolling ITSELF moves its rows and not
        // its box.
        float rowShift = 0, boxShift = 0;
        (float Top, float Bottom) Target(float room, bool rowOnly) =>
            !rowOnly && boxBottom - boxTop <= room
                ? (boxTop - boxShift, boxBottom - boxShift)
                : (rowTop - rowShift, rowBottom - rowShift);
        void Scroll(RenderNode sc, float by)
        {
            var want = Math.Clamp(sc.ScrollY + by, 0, sc.MaxScrollY);
            var moved = want - sc.ScrollY;
            sc.ScrollY = want;
            rowShift += moved;
            if (!ReferenceEquals(sc, field)) boxShift += moved;
        }
        static (float Top, float Bottom) Band(RenderNode sc)
        {
            var top = PaintedTopLeft(sc).Y + sc.ContentTopInset;
            return (top, top + sc.ContentBoxHeight);
        }

        // 1. Inside every scroller. A fixed node is positioned by the viewport, not by what it is
        //    written inside, so nothing above one can move it and the walk ends there.
        for (var sc = field; sc is not null; sc = sc.Parent)
        {
            if (sc.IsScrollable)
            {
                var (bandTop, bandBottom) = Band(sc);
                var (top, bottom) = Target(sc.ContentBoxHeight, rowOnly: ReferenceEquals(sc, field));
                if (top < bandTop) Scroll(sc, top - bandTop);                  // scroll up to reveal
                else if (bottom > bandBottom) Scroll(sc, bottom - bandBottom); // down
            }
            if (sc.IsTopLayer) break;
        }

        // What of the viewport can actually be seen. A bar pinned along its top or bottom edge
        // does not move with anything below, so the field has to clear it as well: revealed to the
        // last pixel of the viewport, it would be sitting under the tab bar. Only a bar — something
        // wide, on an edge, and short; a scrim covers the whole screen and hides nothing.
        float seenTop = 0, seenBottom = viewportHeight;
        var pinned = new List<RenderNode>();
        PanFollowers(field, pinned);
        foreach (var bar in pinned)
        {
            if (bar.Width < _laidOutWidth / 2 || bar.Height <= 0 || bar.Height > viewportHeight / 3) continue;
            if (bar.Y <= 0.5f) seenTop = MathF.Max(seenTop, bar.Y + bar.Height);
            else if (bar.Y + bar.Height >= viewportHeight - 0.5f) seenBottom = MathF.Min(seenBottom, bar.Y);
        }

        // 2. Against the viewport, with whatever range those scrollers have left — but never so
        //    far that the field leaves the band of the scroller doing it.
        float Residual()
        {
            var (top, bottom) = Target(seenBottom - seenTop, rowOnly: false);
            return bottom > seenBottom && top > seenTop ? MathF.Min(bottom - seenBottom, top - seenTop)
                 : top < seenTop && bottom < seenBottom ? MathF.Max(top - seenTop, bottom - seenBottom)
                 : 0;
        }
        for (var sc = field.Parent; sc is not null && MathF.Abs(Residual()) > 0.5f; sc = sc.Parent)
        {
            if (sc.IsScrollable)
            {
                var need = Residual();
                var (bandTop, bandBottom) = Band(sc);
                var (top, bottom) = Target(sc.ContentBoxHeight, rowOnly: false);
                Scroll(sc, need > 0 ? MathF.Min(need, MathF.Max(0, top - bandTop))
                                    : MathF.Max(need, MathF.Min(0, bottom - bandBottom)));
            }
            if (sc.IsTopLayer) break;
        }

        // 3. The page itself, for what nothing could scroll.
        SetViewportPan(_viewportPan + Residual());
    }

    /// <summary>
    /// The element that CLIPS a single-line field's text, and therefore the one whose horizontal
    /// caret-follow offset moves it: the nearest ancestor of the caret anchor, up to and including
    /// the field, whose overflow is not visible.
    ///
    /// <para>For every ordinary field that IS the field — it carries both the clip and the nowrap,
    /// and nothing changes. It stops being the field when a component puts a clip closer in, which
    /// is what lets a float-label field let its label out over its own border while the value it is
    /// labelling still clips to the box. Scrolling the field there would have moved the clip along
    /// with the text and scrolled nothing at all.</para>
    /// </summary>
    private static RenderNode ClipOwner(RenderNode field, RenderNode anchor)
    {
        RenderNode? best = null;
        for (var n = anchor; n is not null; n = n.Parent)
        {
            if (n.Style.Overflow != OverflowMode.Visible) best ??= n;
            if (ReferenceEquals(n, field)) break;
        }
        return best ?? field;
    }

    // Keep the caret horizontally visible in a single-line (white-space:nowrap) field by scrolling its
    // content — mirrors ScrollCaretIntoView on the X axis. Preserved across rebuilds via NodeState.
    private void ScrollCaretIntoViewX()
    {
        if (_focusKey is null) return;
        var field = FocusedNode();
        if (field is null || field.Style.WhiteSpace != WhiteSpaceMode.NoWrap) return;
        if (field.Element?.HasAttribute("data-multiline") == true) return;

        var anchor = FindCaretAnchor(field) ?? field;
        var value = FocusedDisplayText();
        var caret = Math.Clamp(_caret, 0, value.Length);
        var caretX = _fonts.MeasureText(anchor.Style, value[..caret]); // from the text start
        var full = value.Length == 0 ? 0 : _fonts.MeasureText(anchor.Style, value);
        // Whatever clips the text is what has to move it; see ClipOwner.
        var scroller = ClipOwner(field, anchor);
        var boxW = scroller.ContentBoxWidth;

        var sx = scroller.ScrollX;
        if (caretX - sx < 0) sx = caretX;                    // caret ran off the left → reveal it
        else if (caretX - sx > boxW) sx = caretX - boxW;     // ran off the right → reveal it
        scroller.ScrollX = Math.Clamp(sx, 0, MathF.Max(0, full - boxW));
    }

    // The focused field's scroll-container content box (painted), for clipping caret/selection; null if none.
    private (float X, float Y, float W, float H, float Radius)? CaretClipRect()
    {
        if (_focusKey is null) return null;
        var focused = FocusedNode();
        // A single-line (nowrap) field scrolls horizontally under overflow:hidden — clip the caret and
        // selection to its content box so they never draw past the field edge when scrolled.
        var sc = ScrollableContainer(focused)
            ?? (focused is { } f && f.Style.WhiteSpace == WhiteSpaceMode.NoWrap
                ? ClipOwner(f, FindCaretAnchor(f) ?? f)
                : null);
        if (sc is null) return null;
        var (sx, sy) = PaintedTopLeft(sc);
        return (sx + sc.ContentLeftInset, sy + sc.ContentTopInset,
                sc.Width - sc.HorizontalInsets, sc.Height - sc.VerticalInsets, 0f);
    }

    // Draw the text caret for the focused field, after the field's own text.
    private void AppendCaret(DisplayList list)
    {
        if (ComputeCaretRect() is not { } r) return;
        var field = FocusedNode()!;
        var anchor = FindCaretAnchor(field) ?? field;
        list.Add(new FillRect(r.X, r.Y, r.W, r.H, 0f, anchor.Style.Color));
    }

    /// <summary>The caret's painted rectangle in logical px — shared by the caret paint and the
    /// IME state (candidate windows position against this). Null when nothing is focused.</summary>
    internal (float X, float Y, float W, float H)? ComputeCaretRect()
    {
        if (_focusKey is null) return null;
        var field = FocusedNode();
        if (field is null) return null;

        // Anchor the caret to the node that actually paints the value text (a component may
        // nest it in a padded span — e.g. cupri-number puts its padding on the text span, not
        // the field), so the caret lines up regardless of where the padding lives.
        var anchor = FindCaretAnchor(field) ?? field;
        var value = FocusedDisplayText();
        var caret = Math.Clamp(_caret, 0, value.Length);
        var ch = anchor.Style.FontSize * 1.1f;

        // Place the caret at its real painted position via wrap-aware visual rows — correct for a
        // textarea AND for a single-line field whose long value has soft-wrapped to several rows.
        var rows = BuildTextRows(anchor, value);
        var target = RowForCaret(rows, caret);
        // Measure the LOGICAL text from the row's start to the caret — not the laid-out row's text.
        // Line layout drops trailing whitespace (correct for prose: a line does not end in a visible
        // gap), so a caret after "abc  " measured against the painted row measures "abc" and never
        // leaves the last non-space glyph. The value keeps its spaces; only the painted line does
        // not, and typing a space at the end of a field must still move the caret.
        var from = Math.Clamp(target.Start, 0, value.Length);
        var to = Math.Clamp(caret, from, value.Length);
        var cx = target.X + _fonts.MeasureText(anchor.Style, value[from..to]);
        var cy = target.Y + (target.Height - ch) / 2f;
        return (cx, cy, 2f, ch);
    }

    /// <summary>Underline the IME preedit (the marked range) — the visual difference between
    /// text that is committed and text the IME is still deciding about.</summary>
    private void AppendCompositionUnderline(DisplayList list)
    {
        if (_compStart < 0 || _focusKey is null) return;
        var field = FocusedNode();
        if (field is null) return;
        var anchor = FindCaretAnchor(field) ?? field;
        var value = FocusedDisplayText();
        var start = Math.Clamp(_compStart, 0, value.Length);
        var end = Math.Clamp(_compStart + _compLen, 0, value.Length);
        if (end <= start) return;

        var rows = BuildTextRows(anchor, value);
        foreach (var row in rows)
        {
            var s0 = Math.Max(start, row.Start);
            var s1 = Math.Min(end, row.Start + row.Text.Length);
            if (s1 <= s0) continue;
            var x0 = row.X + _fonts.MeasureText(anchor.Style, row.Text[..(s0 - row.Start)]);
            var x1 = row.X + _fonts.MeasureText(anchor.Style, row.Text[..(s1 - row.Start)]);
            var uy = row.Y + (row.Height + anchor.Style.FontSize * 1.1f) / 2f + 1f;
            list.Add(new FillRect(x0, uy, Math.Max(1f, x1 - x0), 1.5f, 0f, anchor.Style.Color));
        }
    }

    // Draw the text selection highlight (behind the text) for the focused field.
    private void AppendSelection(DisplayList list)
    {
        if (_focusKey is null || _selAnchor == _caret) return;
        var field = FocusedNode();
        if (field is null) return;
        var anchor = FindCaretAnchor(field) ?? field;
        var value = FocusedDisplayText();
        int s = Math.Clamp(Math.Min(_selAnchor, _caret), 0, value.Length);
        int e = Math.Clamp(Math.Max(_selAnchor, _caret), 0, value.Length);
        if (s == e) return;

        var ch = anchor.Style.FontSize * 1.1f;
        var sel = new SKColor(0x2F, 0x6F, 0xED, 0x40); // translucent selection blue

        // Per visual row (wrap-aware) highlight — for both a textarea and a soft-wrapped single-line
        // field. A selected newline at a logical line's end shows a small trailing sliver.
        foreach (var row in BuildTextRows(anchor, value))
        {
            int re = row.Start + row.Text.Length;
            if (e <= row.Start || s > re) continue;
            int ca = Math.Clamp(s - row.Start, 0, row.Text.Length);
            int cb = Math.Clamp(e - row.Start, 0, row.Text.Length);
            var x1 = row.X + _fonts.MeasureText(anchor.Style, row.Text[..ca]);
            var x2 = row.X + _fonts.MeasureText(anchor.Style, row.Text[..cb]);
            var w = (x2 - x1) + (row.NewlineAfter && e > re ? 6f : 0f); // selected trailing newline → sliver
            if (w > 0) list.Add(new FillRect(x1, row.Y + (row.Height - ch) / 2f, w, ch, 0f, sel));
        }
    }

    /// <summary>A visual (post-wrap) row of a field's text: the buffer range it covers
    /// (<c>[Start,End]</c>, contiguous so no caret position falls in a gap), its visible text, and
    /// the absolute top-left it is PAINTED at (matching the painter's <c>AbsoluteBox(textNode)+line.X/Y</c>),
    /// so caret/selection/hit-testing line up with wrapped text instead of a synthetic line grid.</summary>
    /// <param name="LineEnd">This is the LAST visual row of its logical line — so End belongs at the
    /// logical line's end (trailing spaces and all) rather than at the wrap point. A wrapped row's
    /// End sits after the whitespace the wrap consumed, which is a row further down than the one
    /// someone pressing End is looking at.</param>
    private readonly record struct TextRow(int Start, int End, string Text, float X, float Y, float Height,
                                           bool NewlineAfter, bool LineEnd = false);

    private static List<TextRow> BuildTextRows(RenderNode anchor, string value)
    {
        var rows = new List<TextRow>();
        var logical = value.Split('\n');
        // The textarea renders one <div class="cupri-ta-line"> per logical line, in order.
        var lineDivs = anchor.Children.Where(c => c.Element is not null).ToList();
        var lh = FontService.LineHeightPx(anchor.Style);
        var offset = 0;
        for (var i = 0; i < logical.Length; i++)
        {
            var lineText = logical[i];
            var newlineAfter = i < logical.Length - 1;
            var div = i < lineDivs.Count ? lineDivs[i] : null;
            // Textarea: one line-<div> per logical line, each wrapping a text node. Single-line field:
            // no line divs — the value text node sits directly under the anchor span. Handle both.
            var textNode = (div ?? anchor).Children.FirstOrDefault(c => c.IsText);

            if (lineText.Length > 0 && textNode?.Lines is { Count: > 0 } lines)
            {
                var (tx, ty) = PaintedTopLeft(textNode);
                // Each visual row's start column in the logical line (skips whitespace consumed at wraps).
                var cols = new int[lines.Count];
                var cursor = 0;
                for (var r = 0; r < lines.Count; r++)
                {
                    var col = lineText.IndexOf(lines[r].Text, Math.Min(cursor, lineText.Length), StringComparison.Ordinal);
                    cols[r] = col < 0 ? Math.Min(cursor, lineText.Length) : col;
                    cursor = cols[r] + lines[r].Text.Length;
                }
                for (var r = 0; r < lines.Count; r++)
                {
                    // Cover contiguously up to the next row's start (or the line's end for the last
                    // row) so a caret in consumed/trailing whitespace still maps here — no gaps, so the
                    // caret/scroll never falls through to the bottom row.
                    var end = offset + (r + 1 < lines.Count ? cols[r + 1] : lineText.Length);
                    rows.Add(new TextRow(offset + cols[r], end, lines[r].Text,
                        tx + lines[r].X, ty + lines[r].Y, lines[r].Height,
                        r == lines.Count - 1 && newlineAfter, r == lines.Count - 1));
                }
            }
            else
            {
                // Empty logical line (or no laid-out text): a zero-width row at the line box.
                var (dx, dy) = PaintedTopLeft(div ?? anchor);
                rows.Add(new TextRow(offset, offset, "",
                    dx + (div?.ContentLeftInset ?? 0f), dy + (div?.ContentTopInset ?? 0f), lh, newlineAfter, true));
            }
            offset += lineText.Length + 1;
        }
        return rows;
    }

    /// <summary>Text arriving from outside the engine, made safe to hold. Strips the control
    /// characters that have no glyph and no meaning in a field — NUL, vertical tab, form feed, the
    /// C1 range — and normalises CRLF and a lone CR to a newline, so a paste from Windows, a PDF or
    /// a terminal does not put characters into the model that the app never asked for and cannot
    /// display. Newline and tab survive: those two are text.</summary>
    internal static string SanitiseInsert(string text)
    {
        if (text.Length == 0) return text;
        var needs = false;
        foreach (var c in text)
            // U+2028/U+2029 are category Zl/Zp, NOT control characters, so char.IsControl says no to
            // them \u2014 and a LINE SEPARATOR from a Word document would have sailed past this check and
            // sat in the buffer as an invisible character that is not a newline.
            if (c is '\r' or '\u0085' or '\u2028' or '\u2029'
                || (char.IsControl(c) && c is not ('\n' or '\t'))) { needs = true; break; }
        if (!needs) return text;

        var sb = new System.Text.StringBuilder(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c == '\r')
            {
                sb.Append('\n');
                if (i + 1 < text.Length && text[i + 1] == '\n') i++;   // CRLF is ONE line break
                continue;
            }
            if (c == '\u0085' || c == '\u2028' || c == '\u2029') { sb.Append('\n'); continue; }
            if (char.IsControl(c) && c is not ('\n' or '\t')) continue;
            sb.Append(c);
        }
        return sb.ToString();
    }

    /// <summary>The focused field's visual rows and the index of the one the caret is in — the SAME
    /// wrap-aware rows the caret and selection are painted from, so Home/End and Up/Down land where
    /// the text actually is rather than where the newlines are. Null when there is nothing laid out
    /// to ask, in which case the caller falls back to whole-buffer behaviour.</summary>
    private (List<TextRow> Rows, int Index)? CaretRows(string value)
    {
        if (_layoutDirty) return null;
        var field = FocusedNode();
        if (field is null) return null;
        var rows = BuildTextRows(FindCaretAnchor(field) ?? field, value);
        if (rows.Count == 0) return null;
        var row = RowForCaret(rows, Math.Clamp(_caret, 0, value.Length));
        return (rows, rows.IndexOf(row));
    }

    /// <summary>Where End belongs on a row: the logical line's end on the row that finishes it
    /// (so trailing spaces are included, as every editor does), and the wrap point otherwise.</summary>
    private static int RowEnd(TextRow r) => r.LineEnd ? r.End : r.Start + r.Text.Length;

    /// <summary>The x a vertical move is aiming for, in the row's own coordinates. Sticky across a
    /// run of Up/Down so passing through a short line does not drag the caret left with it — which
    /// is the difference between arrow keys that feel like a text editor and ones that do not.</summary>
    private float CaretGoalX(string value, TextRow row, int caret)
    {
        if (_caretGoalX is { } g) return g;
        var field = FocusedNode();
        var style = (field is null ? null : (FindCaretAnchor(field) ?? field).Style) ?? _root.Style;
        var from = Math.Clamp(row.Start, 0, value.Length);
        var to = Math.Clamp(caret, from, value.Length);
        var x = _fonts.MeasureText(style, value[from..to]);
        _caretGoalX = x;
        return x;
    }

    /// <summary>The offset in <paramref name="row"/> nearest a goal x — the other half of a vertical
    /// move, and the same measurement a click uses to place the caret.</summary>
    private int OffsetInRow(TextRow row, float goalX)
    {
        var field = FocusedNode();
        var style = (field is null ? null : (FindCaretAnchor(field) ?? field).Style) ?? _root.Style;
        return row.Start + NearestColumn(style, row.Text, goalX);
    }

    // The visual row a caret sits in: the row whose [Start,End] contains it, else the nearest by
    // offset (never the last row by default, which would jump the caret/scroll to the bottom).
    private static TextRow RowForCaret(List<TextRow> rows, int caret)
    {
        var best = rows[0];
        var bestDist = int.MaxValue;
        foreach (var r in rows)
        {
            var d = caret < r.Start ? r.Start - caret : caret > r.End ? caret - r.End : 0;
            if (d <= bestDist) { bestDist = d; best = r; } // <= keeps the later row on a boundary tie
        }
        return best;
    }

    /// <summary>
    /// The focused field's text: the edit buffer, or — when there is none yet — the model's value.
    ///
    /// <para>A null buffer is not an empty field. Focus(selector), SetFieldValue and an autofocused
    /// field all leave it null on purpose, meaning "read the model", and it is only created by the
    /// first edit. Everything that reads the field's text must fall back to the model the way the
    /// edit paths do; the ones that read the buffer alone treated a focused, full field as empty —
    /// every click placed the caret at 0 until a key had been typed.</para>
    /// </summary>
    private string FocusedValue() =>
        _editBuffer ?? (_focusKey is null ? null : BindingEngine.Resolve(_model, _focusKey)?.ToString()) ?? "";

    // The caret index in the focused field's buffer nearest the point (x,y) — click-to-place-caret.
    private int CaretFromPoint(RenderNode field, RenderNode anchorNode, float x, float y)
    {
        var value = FocusedValue();
        if (value.Length == 0) return 0;

        // Pick the visual (wrap-aware) row nearest y, then the nearest column within it. Works for
        // both a textarea and a single-line field whose long value soft-wraps to several rows.
        _ = field;
        var rows = BuildTextRows(anchorNode, value);
        var row = rows[0];
        var bestDy = float.MaxValue;
        foreach (var r in rows)
        {
            var dy = y < r.Y ? r.Y - y : y > r.Y + r.Height ? y - (r.Y + r.Height) : 0f;
            if (dy < bestDy) { bestDy = dy; row = r; }
        }
        return row.Start + NearestColumn(anchorNode.Style, row.Text, x - row.X);
    }

    // Painted top-left of a node: like HitTesting.AbsoluteBox but subtracts each scrollable ancestor's
    // clamped scroll offset, so caret/selection line up with where the Painter actually draws the text
    // (the Painter shifts a scrollable node's children up by its ScrollY).
    private static (float X, float Y) PaintedTopLeft(RenderNode node)
    {
        float x = 0, y = 0;
        for (var n = node; n is not null; n = n.Parent)
        {
            x += n.X; y += n.Y;
            if (n.Parent is { } p)
            {
                if (p.IsScrollable) y -= Math.Clamp(p.ScrollY, 0, p.MaxScrollY);
                x -= p.ScrollX; // horizontal caret-follow shift (0 unless a single-line field)
            }
            if (n.IsTopLayer) break;
        }
        return (x, y);
    }

    // The nearest scrollable ancestor of a node (or the node itself), for clipping/scrolling; null if none.
    private static RenderNode? ScrollableContainer(RenderNode? node)
    {
        for (var n = node; n is not null; n = n.Parent) if (n.IsScrollable) return n;
        return null;
    }

    /// <summary>The scrollbar thumb's painted rect, or null if the node does not scroll. The
    /// geometry itself lives in <see cref="Interaction.Scrollbar"/>, which the painter uses too —
    /// this used to be a second copy of the arithmetic and the two had already drifted.</summary>
    private (float X, float Y, float W, float H)? ThumbRect(RenderNode n)
    {
        if (!Interaction.Scrollbar.Applies(n)) return null;
        var (ax, ay) = PaintedTopLeft(n);
        return Interaction.Scrollbar.Thumb(n, ax, ay, n.ScrollbarHot);
    }

    /// <summary>A press in the empty part of the track: move a page towards it, the way a desktop
    /// scrollbar has always done. Less an overlap, so a line or two of context survives the jump —
    /// a full viewport leaves nothing to reattach the eye to.</summary>
    private void PageScroll(RenderNode n, float y)
    {
        var (_, ay) = PaintedTopLeft(n);
        var th = Interaction.Scrollbar.Thumb(n, 0f, ay, n.ScrollbarHot);
        var page = n.ContentBoxHeight * Interaction.Scrollbar.PageFraction;
        var to = y < th.Y ? n.ScrollY - page : n.ScrollY + page;
        n.ScrollY = Math.Clamp(to, 0, n.MaxScrollY);
        // A paged scroll is a scroll: a virtual list has to re-window around where it landed, or the
        // rows it should now be showing are not built.
        RewindowVirtual(n);
    }

    /// <summary>Is the pointer in this node's scrollbar track? The track is the hit surface: a press
    /// anywhere in it does something, on the thumb or not.</summary>
    private bool InScrollTrack(RenderNode n, float x, float y)
    {
        if (!Interaction.Scrollbar.Applies(n)) return false;
        var (ax, ay) = PaintedTopLeft(n);
        return Interaction.Scrollbar.InTrack(n, ax, ay, x, y);
    }

    private bool OnScrollThumb(RenderNode n, float x, float y)
    {
        if (!Interaction.Scrollbar.Applies(n)) return false;
        var (ax, ay) = PaintedTopLeft(n);
        return Interaction.Scrollbar.OnThumb(n, ax, ay, x, y, n.ScrollbarHot);
    }

    /// <summary>The scrollable whose track the pointer is in, if any. Walks the hit chain so a
    /// scrollbar inside a scrollbar answers for the innermost one the pointer is actually over.</summary>
    private RenderNode? ScrollTrackAt(float x, float y)
    {
        for (var n = HitTesting.HitTest(_root, x, y); n is not null; n = n.Parent)
            if (InScrollTrack(n, x, y)) return n;
        return null;
    }

    /// <summary>Remember which scrollbar the pointer is over, so the painter can show its track and
    /// fatten its thumb. Held as a PATH rather than a node: the tree is rebuilt constantly and a
    /// reference taken on one frame is a dead node by the next.</summary>
    private bool SetScrollbarHot(string? path)
    {
        if (path == _scrollbarHotPath) return false;
        _scrollbarHotPath = path;
        ApplyScrollbarHot();
        return true;
    }

    private void ApplyScrollbarHot()
    {
        if (_scrollbarHotNode is { } old) old.ScrollbarHot = false;
        _scrollbarHotNode = _scrollbarHotPath is null ? null : NodeAtPath(_scrollbarHotPath);
        if (_scrollbarHotNode is { } now) now.ScrollbarHot = true;
    }

    // Is (x,y) over the resize grip (bottom-right corner) of a resizable node?
    private bool InResizeGrip(RenderNode n, float x, float y)
    {
        if (n.Style.Resize == ResizeMode.None) return false;
        var (ax, ay) = PaintedTopLeft(n);
        float right = ax + n.Width, bottom = ay + n.Height;
        const float hot = 18f;
        return x >= right - hot && x <= right + 2 && y >= bottom - hot && y <= bottom + 2;
    }

    // Clamp a dragged border-box size to a floor + the element's min/max-* (resolved approximately).
    private float ClampResize(RenderNode n, float value, bool horizontal)
    {
        var s = n.Style;
        float min = 24f, max = float.MaxValue;
        if (horizontal)
        {
            if (s.MinWidth.IsDefinite) min = MathF.Max(min, s.MinWidth.Resolve(_viewportWidth) + n.HorizontalInsets);
            if (s.MaxWidth.IsDefinite) max = s.MaxWidth.Resolve(_viewportWidth) + n.HorizontalInsets;
        }
        else
        {
            if (s.MinHeight.IsDefinite) min = MathF.Max(min, s.MinHeight.Resolve(_viewportWidth) + n.VerticalInsets);
            if (s.MaxHeight.IsDefinite) max = s.MaxHeight.Resolve(_viewportWidth) + n.VerticalInsets;
        }
        return Math.Clamp(value, min, MathF.Max(min, max));
    }

    // The column in <paramref name="text"/> whose x-offset is nearest <paramref name="localX"/>.
    private int NearestColumn(ComputedStyle style, string text, float localX)
    {
        var bestCol = 0;
        var bestDist = MathF.Abs(localX);
        for (var i = 1; i <= text.Length; i++)
        {
            var d = MathF.Abs(localX - _fonts.MeasureText(style, text[..i]));
            if (d < bestDist) { bestDist = d; bestCol = i; }
        }
        return bestCol;
    }

    // Draw a keyboard focus ring around the focused control (only after Tab — "focus-visible").
    private void AppendFocusRing(DisplayList list)
    {
        if (!_focusVisible || _kbIndex < 0) return;
        var f = Focusables();
        if (_kbIndex >= f.Count) return;
        var node = f[_kbIndex];

        // THE AUTHOR'S OWN RING WINS, and the engine draws nothing.
        //
        // An app that styles [data-focus] with `outline` has already had it painted, in the right
        // place, by the normal paint pass. Drawing this one on top would put two rings round one
        // control -- and the reason apps reach for their own is that this one is a fixed blue, which
        // is wrong in most palettes. Before the --cupri-focus variable below existed, an author who
        // wanted a ring in their own colour had no way to ask for one, so they drew it with `border`
        // instead and the layout moved every time the selection did. That is the bug this is for.
        // …and so does `outline: none`, which is the web's way of saying "I style focus myself".
        // Both leave nothing for the paint pass to draw, so only the explicit `none` distinguishes
        // "I have my own" from "I never mentioned it".
        if (node.Style.HasOutline || node.Style.OutlineSuppressed) return;

        // The ring is viewport chrome, so it must use the same scroll-adjusted coordinates as the
        // focused control's painted box. AbsoluteBox is document-space: after keyboard navigation
        // scrolls a menu, it leaves the ring behind at the control's pre-scroll position.
        var (x, y, w, h) = HitTesting.ScreenBox(node);
        const float t = 2f, pad = 2f;                 // ring thickness + gap outside the border box
        var (rx, ry, rw, rh) = (x - pad, y - pad, w + 2 * pad, h + 2 * pad);
        // --cupri-focus recolours it without anyone having to reimplement it. Inherited like any
        // custom property, so setting it once on :root themes every control in the document.
        var c = node.Style.CustomProps.TryGetValue("--cupri-focus", out var themed)
                && Style.Colors.TryParse(themed, out var parsed)
            ? parsed
            : new SKColor(0x2F, 0x6F, 0xED);          // accessible focus blue, when nobody said
        list.Add(new FillRect(rx, ry, rw, t, 0f, c));           // top
        list.Add(new FillRect(rx, ry + rh - t, rw, t, 0f, c));  // bottom
        list.Add(new FillRect(rx, ry, t, rh, 0f, c));           // left
        list.Add(new FillRect(rx + rw - t, ry, t, rh, 0f, c));  // right
    }

    // The node carrying data-focus, found once per TREE rather than once per question. A frame
    // with a focused field asks five or six times (reveal the caret, clip it, draw the selection,
    // the composition underline, the caret itself), each a walk of the whole document testing an
    // attribute on every element — and that is every frame of every animation or scroll for as
    // long as a phone has its keyboard up. Keyed on the root's identity: a rebuild or a restyle
    // replaces the root, and the one place that moves data-focus without either
    // (ApplyFocusAttribute, when no rule styles :focus) drops this itself.
    private RenderNode? _focusedNode, _focusedNodeRoot;

    private RenderNode? FocusedNode()
    {
        if (!ReferenceEquals(_focusedNodeRoot, _root))
        {
            _focusedNode = FindFocused(_root);
            _focusedNodeRoot = _root;
        }
        return _focusedNode;
    }

    private static RenderNode? FindFocused(RenderNode n)
    {
        if (n.Element?.HasAttribute("data-focus") == true) return n;
        foreach (var c in n.Children) { var f = FindFocused(c); if (f is not null) return f; }
        return null;
    }

    // The descendant a component marks as the value-text node (data-caret-anchor); null → use the field itself.
    private static RenderNode? FindCaretAnchor(RenderNode n)
    {
        if (n.Element?.HasAttribute("data-caret-anchor") == true) return n;
        foreach (var c in n.Children) { var f = FindCaretAnchor(c); if (f is not null) return f; }
        return null;
    }

    /// <summary>Build the committed display-list snapshot without rasterising (the seam).</summary>
    public DisplayList BuildDisplayList(float width, float height)
    {
        EnsureFontFaces();
        LayoutTree(width, height);
        StampShaderInputs();
        _images.DisplayScale = _zoom * Surfaces.DeviceScale;
        var list = _painter.Build(_root);
        WrapPageShaders(list, width, height);
        list.SurfaceMipmaps = _rasterizer.SurfaceMipmaps; list.CacheTransformedShadows = _rasterizer.CacheTransformedShadows;   // as BuildFrame stamps it: a list says how it is to be drawn
        return list;
    }

    // ---- interaction (Layer 0 → hit-test → dispatch) -------------------------
    // Registered selector → handler. The selector is COMPILED once here (see Matches) rather than
    // re-parsed on every click, hover and cursor query.
    private readonly List<(string Selector, AngleSharp.Css.Dom.ISelector? Compiled, Action<CupriPointerEvent> Handler)> _clickHandlers = new();

    /// <summary>Register a click handler matched by CSS selector (bubbles from target up).</summary>
    /// <remarks>The built-in interaction primitives claim a click FIRST and stop the walk, so a selector
    /// matching one of them never runs. The common surprise is <c>OnClick("a", ...)</c>: it is silent for
    /// EVERY anchor, because the link branch has already raised <see cref="Navigated"/> and returned.
    /// Route links off <see cref="Navigated"/> instead — it carries every non-<c>#</c> href, with
    /// <c>External</c> separating an in-app path from one a host should open externally; a host's own
    /// re-emission of it (<c>IWebBridge.Navigate</c>, <c>DesktopHost.OpenExternal</c>) is the external
    /// subset only, so watching that instead makes relative and custom-scheme links look dropped when they
    /// are not. Steppers, video transport, window commands, toggles and the ARIA control roles shadow a
    /// selector the same way. A shadowed handler looks exactly like one whose selector does not match.</remarks>
    public CupriDocument OnClick(string selector, Action<CupriPointerEvent> handler)
    {
        _clickHandlers.Add((selector, CompileSelector(selector), handler));
        return this;
    }

    private readonly Dictionary<string, Action> _shortcuts = new();

    /// <summary>Register a keyboard shortcut. <paramref name="mods"/> is usually <see cref="KeyMods.Ctrl"/>
    /// (Cmd maps to it on macOS); <paramref name="key"/> is either a single character, e.g. <c>"k"</c>, or
    /// the name of one of the editing keys — <c>"Enter"</c>, <c>"Escape"</c>, <c>"Tab"</c>, <c>"Space"</c>,
    /// <c>"Backspace"</c>, <c>"Delete"</c>, <c>"Home"</c>, <c>"End"</c> or an arrow (case-insensitive).
    /// A Ctrl shortcut fires anywhere (even while editing a field); a plain-key one only fires when no
    /// field is focused, so a bare <c>"Enter"</c> binding cannot eat a newline being typed. Escape is the
    /// exception: it fires below the engine's own dismissals (a menu, an open overlay and video fullscreen
    /// each win) but above the plain blur, so it still means "cancel" while a field has focus.
    /// The host must deliver the chord — the built-in Web/Viewer hosts forward Ctrl/Cmd + letter.
    ///
    /// <para>A modifier plus <c>"Tab"</c> is delivered on desktop and Android but, in practice, never in
    /// a browser: Ctrl+Tab and Ctrl+Shift+Tab switch browser tabs and Alt+Tab belongs to the window
    /// manager, so the keydown does not reach the page at all and <c>preventDefault</c> cannot claim it.
    /// The hosts forward the modifiers correctly (#96) — the platform is what withholds the chord, which
    /// is why this is documented rather than refused: the same registration works elsewhere.</para></summary>
    /// <exception cref="ArgumentException">The key can never be delivered, so the binding would be dead:
    /// anything that is neither a single character nor one of the names above. Two shipped features once
    /// did nothing for weeks behind exactly that silence (#88), so it fails at the call site instead.</exception>
    public CupriDocument OnShortcut(KeyMods mods, string key, Action handler)
    {
        if (!IsBindable(key))
            throw new ArgumentException(
                $"\"{key}\" is not a bindable shortcut key — it can never be delivered, so the handler " +
                $"would never run. Use a single character (\"k\") or one of: {NamedKeyList}.", nameof(key));
        _shortcuts[ShortcutKey(mods, key)] = handler;
        return this;
    }
    private static string ShortcutKey(KeyMods mods, string key) => (mods.HasFlag(KeyMods.Ctrl) ? "ctrl+" : "") + key.ToLowerInvariant();

    /// <summary>
    /// Move keyboard focus to a bound field, as a click would. Returns false if the selector matches
    /// nothing or the match is not a bound field.
    ///
    /// <para>Exists because an app had no way to do this at all: the only focus-shaped API was
    /// <see cref="AccessibilityFocus"/>, which is keyed by accessibility path and meant for a screen
    /// reader rather than for ordinary behaviour. Without it, any "put this into the input for the
    /// user to edit" flow dead-ends — a right-click "Edit" that loads a message into a composer left
    /// the text sitting there while typing went nowhere, because choosing the menu item had moved
    /// focus off the field (#111).</para>
    ///
    /// <para>The caret lands at the end of the current value, which is what "carry on typing" wants.
    /// Use <see cref="SetFieldValue"/> to place text there first.</para>
    /// </summary>
    public bool Focus(string selector) => Bump(FocusCore(selector));

    private bool FocusCore(string selector)
    {
        EnsureLaidOut();
        if (_dom?.QuerySelector(selector) is not { } el) return false;
        if (el.GetAttribute("data-bind-value") is not { Length: > 0 } bind) return false;
        UpdateFocus(el);                       // no-ops if it is already the focused field
        // Keyboard focus moves WITH the caret, as it does when the field is clicked. Left where it
        // was, the control that had it — the button that asked for this — stayed marked focused
        // beside the field, so the document had two focused things and Tab continued from the wrong one.
        _kbIndex = FocusableIndexOf(el);
        var value = _model is null ? "" : BindingEngine.Resolve(_model, bind)?.ToString() ?? "";
        _editBuffer = null;
        _caret = _selAnchor = value.Length;
        _caretMoved = true;
        // Mark it as the focused field NOW. A field is drawn as focused — its caret, its selection,
        // its :focus border — from data-focus, which a rebuild sets from the focus key; nothing here
        // caused one, and a later click on the field does not either (focus did not change), so the
        // caret stayed invisible until the first keystroke and the field looked as if it could not
        // be clicked into. Marked on the live DOM and RESTYLED rather than rebuilt: a rebuild
        // cancels a drag in progress (a held scrollbar thumb), and a restyle keeps it.
        foreach (var other in _dom.QuerySelectorAll("[data-bind-value][data-focus]"))
            if (!ReferenceEquals(other, el)) other.RemoveAttribute("data-focus");
        el.SetAttribute("data-focus", "");
        ReStyle();
        return true;
    }

    /// <summary>Remove keyboard focus from whatever holds it, committing a field's pending edit the
    /// way clicking away would.</summary>
    public bool Blur() => Bump(_focusKey is not null && UpdateFocus(null));

    /// <summary>
    /// Set a bound field's text from the app — including while that field has focus, which is the
    /// whole point.
    ///
    /// <para>Assigning the bound property directly does not work on a focused field: the component
    /// edits a permissive buffer that is only committed on blur, so the assignment is discarded and
    /// the next keystroke lands at the old caret offset inside the old text. Completing "@da" to
    /// "@dagger" and then typing produced "@dalook at thisgger" — the completion vanished and the
    /// sentence was interleaved into the fragment (#111). This writes the model AND resets the
    /// buffer and caret together, so the field agrees with the model immediately.</para>
    ///
    /// <para>Focus is preserved, so the user carries on typing where they left off. The caret is
    /// placed at the end of the new text.</para>
    /// </summary>
    public bool SetFieldValue(string selector, string text) => Bump(SetFieldValueCore(selector, text));

    private bool SetFieldValueCore(string selector, string text)
    {
        EnsureLaidOut();
        if (_dom?.QuerySelector(selector) is not { } el) return false;
        if (el.GetAttribute("data-bind-value") is not { Length: > 0 } bind) return false;
        if (_model is null || !BindingEngine.TrySet(_model, bind, text)) return false;
        // The buffer outranks the model for the FOCUSED field, so leaving it stale is exactly the
        // bug this method exists to fix — clearing it makes the next read come from the model.
        if (bind == _focusKey)
        {
            _editBuffer = null;
            _caret = _selAnchor = text.Length;
            _caretMoved = true;
        }
        Rebuild();
        return true;
    }

    /// <summary>
    /// May a BARE Up/Down reach an app's shortcut even though a field has focus?
    ///
    /// <para>Up and Down are the only editing keys a focused text field does not act on — there is no
    /// vertical caret movement in a textarea today — so they are the only ones that can be offered to
    /// an app without taking something away. Everything else is spoken for: Left/Right/Home/End move
    /// the caret, Backspace/Delete edit, Enter submits, Space types, Tab traverses, Escape blurs. That
    /// is why this is a two-key exception and not the general "any bare key falls through" rule: a
    /// bare-letter binding would silently eat typing, which is what the original no-bare-keys-while-
    /// focused rule existed to prevent (#111).</para>
    ///
    /// <para>An arrow over an OPEN LIST is the one moment an app most needs a bare key, and it is
    /// exactly the moment a field always has focus — so a typeahead was unbuildable without this.
    /// A focused <c>data-listbox</c> still wins, because the engine's own combobox is actively using
    /// those keys; an app's binding only gets what nothing else is using.</para>
    ///
    /// <para>If vertical caret movement is ever added to multiline fields, this must shrink to nothing
    /// and apps must be given a different seam — the premise here is that these two keys are inert.</para>
    /// </summary>
    private bool ArrowFreeWhileEditing(EditKey key) =>
        key is EditKey.Up or EditKey.Down && FocusedListbox() is not { Count: > 0 };

    // The editing keys an app may bind by name, and the name each binds under. Keys that cannot
    // meaningfully be bound are absent: None is "no key", ShiftTab is Tab plus a modifier, and SelectAll
    // is already Ctrl+A. A key here is looked up on the way in exactly as a character is.
    private static readonly (EditKey Key, string Name)[] NamedKeys =
    [
        (EditKey.Enter, "enter"), (EditKey.Escape, "escape"), (EditKey.Tab, "tab"), (EditKey.Space, "space"),
        (EditKey.Backspace, "backspace"), (EditKey.Delete, "delete"), (EditKey.Home, "home"), (EditKey.End, "end"),
        (EditKey.Left, "left"), (EditKey.Right, "right"), (EditKey.Up, "up"), (EditKey.Down, "down"),
    ];
    private static readonly string NamedKeyList = string.Join(", ", Array.ConvertAll(NamedKeys, k => k.Name));

    private static string? NameOf(EditKey key)
    {
        foreach (var (k, name) in NamedKeys) if (k == key) return name;
        return null;
    }

    private static bool IsBindable(string key)
    {
        if (key.Length == 1) return true;
        foreach (var (_, name) in NamedKeys)
            if (string.Equals(key, name, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    // Custom interaction primitives (extensibility): a data-* attribute → behaviour, alongside the
    // engine's built-in vocabulary (data-set-path / data-cupri-toggle / …). Fires on click AND on
    // keyboard activation (Enter/Space) since both route through ActivateFrom.
    private readonly List<(string Attr, Func<Interaction.CupriActionEvent, bool> Handler)> _actionHandlers = new();

    /// <summary>Register a custom activation primitive: when a clicked/activated element (or an
    /// ancestor) carries <paramref name="dataAttribute"/> (e.g. <c>"data-sort-by"</c>), the handler
    /// runs with the element, its attribute value and the model. Return true if it handled the event
    /// (stops bubbling + triggers a refresh). Lets components define new interactions without an engine
    /// change — the registration point the built-in <c>data-*</c> hooks were missing for third parties.</summary>
    public CupriDocument OnAction(string dataAttribute, Func<Interaction.CupriActionEvent, bool> handler)
    {
        _actionHandlers.Add((dataAttribute, handler));
        return this;
    }

    private readonly List<(string Attr, Func<Interaction.CupriActionEvent, bool> Handler)> _contextHandlers = new();

    /// <summary>The <see cref="OnAction"/> shape, for the moment a context menu OPENS rather than the
    /// moment something is clicked: when the pointer that opened it was over an element (or an
    /// ancestor) carrying <paramref name="dataAttribute"/>, the handler runs with that element, its
    /// attribute value and the bound model — so a menu item chosen afterwards can act on the row that
    /// was actually right-clicked.
    ///
    /// <para>Without this an app could not aim a context menu at all. A right-click is not a click, so
    /// <see cref="OnAction"/> never fires for it; <c>ContextRequested</c> carries a command and no
    /// target; and the pointer position that would make <see cref="HitTest"/> usable was never
    /// published. The only workable pattern left was to select on left-click and act on the selection,
    /// which is a click more than anyone expects (#85).</para>
    ///
    /// <para>Fires for a right-click and for the touch recognizer's long-press alike — both arrive
    /// through <see cref="DispatchContextMenu"/>, which is where this is raised. Returning true stops
    /// it bubbling to ancestors; the menu opens either way, because whether a handler claimed the
    /// target says nothing about whether a menu should appear.</para>
    ///
    /// <para>NAME THE ROW IN THE ATTRIBUTE — <c>data-msg="{{Id}}"</c> — and read it from
    /// <c>e.Value</c>. <c>e.Model</c> is the ROOT model, not the row's, exactly as it is for
    /// <see cref="OnAction"/>: <c>data-repeat</c> substitutes each item's bindings and then discards
    /// the item, so a <c>RenderNode</c> never learns which one produced it. The attribute value is
    /// how a repeated row is identified, and it is enough.</para></summary>
    public CupriDocument OnContext(string dataAttribute, Func<Interaction.CupriActionEvent, bool> handler)
    {
        _contextHandlers.Add((dataAttribute, handler));
        return this;
    }

    /// <summary>Where the last context menu was opened, in document coordinates, and what was under
    /// it. Null until one has opened. For apps that would rather <see cref="HitTest"/> themselves than
    /// register a handler — and for anything that needs the point rather than an element.</summary>
    public (float X, float Y, RenderNode? Target)? LastContext { get; private set; }

    private readonly List<(string Attr, Func<Interaction.CupriActionEvent, bool> Handler)> _submitHandlers = new();

    /// <summary>The <see cref="OnAction"/> shape again, for a field being SUBMITTED: when a field takes
    /// a plain Enter, the handler runs with the field — or an ancestor — carrying
    /// <paramref name="dataAttribute"/>, its attribute value and the bound model. The edit buffer is
    /// committed to the model FIRST, so a handler reading the bound value sees what was just typed.
    ///
    /// <para>A SINGLE-LINE field submits without opting in, as <c>&lt;input&gt;</c> does inside a
    /// <c>&lt;form&gt;</c> — Enter had no other meaning there worth keeping. A TEXTAREA must be marked
    /// <c>submit-on-enter</c> (engine attribute <c>data-submit-on-enter</c>), because Enter already
    /// means newline in one.</para>
    ///
    /// <para>There is no <c>&lt;form&gt;</c> element in this engine, so the ancestor carrying
    /// <paramref name="dataAttribute"/> IS the form boundary: a field with no such ancestor claims
    /// nothing and keeps the behaviour it had. That is what makes the implicit case safe — it can only
    /// reach fields an app has already scoped for submission.</para>
    ///
    /// <para>This is the chat-composer idiom — Enter sends, Shift+Enter starts a new line — and it is
    /// opt-in per field precisely because the alternatives are not. A bare <c>Enter</c>
    /// <see cref="OnShortcut"/> would eat newlines in every textarea on the page rather than the one
    /// that wants it; <c>FormSubmitted</c> is parameterless and the engine never raises it (only
    /// <see cref="SubmitForm"/> does, for prompting a password manager); and watching the bound value
    /// cannot work, because Enter and Shift+Enter both arrive as an inserted "\n" and are
    /// indistinguishable by the time the model changes (#90).</para>
    ///
    /// <para>Shift+Enter always inserts, whatever is registered. If NO handler claims the submit, the
    /// key falls through to its ordinary behaviour — a newline in a textarea, commit-and-blur in a
    /// single-line field — so a field marked <c>submit-on-enter</c> with nothing listening behaves
    /// exactly as it did without the attribute rather than swallowing Enter into silence.</para>
    ///
    /// <para>NAME THE ROW IN THE ATTRIBUTE and read it from <c>e.Value</c>, as with
    /// <see cref="OnAction"/> and <see cref="OnContext"/>: <c>e.Model</c> is the root model, not a
    /// repeated row's. <c>e.X</c>/<c>e.Y</c> are 0 — a submit comes from the keyboard and has no
    /// pointer position.</para></summary>
    public CupriDocument OnSubmit(string dataAttribute, Func<Interaction.CupriActionEvent, bool> handler)
    {
        _submitHandlers.Add((dataAttribute, handler));
        return this;
    }

    /// <summary>Offer the focused field's submit to any handler registered for an attribute the field
    /// or an ancestor carries. False if nothing claimed it — the caller then lets Enter do its ordinary
    /// work, so the attribute never eats a keystroke that goes nowhere.</summary>
    private bool RaiseSubmit()
    {
        if (_submitHandlers.Count == 0 || _focusKey is null) return false;
        for (var node = FocusedRenderNode(); node is not null; node = node.Parent)
        {
            if (node.Element is not { } el) continue;
            foreach (var (attr, handler) in _submitHandlers)
                if (el.GetAttribute(attr) is { } av
                    && handler(new Interaction.CupriActionEvent(node, el, av, _model, 0, 0)))
                    return true;
        }
        return false;
    }

    /// <summary>The render node of the focused field, found the way focus itself identifies it
    /// (<c>data-bind-value</c>, else <c>id</c>). Null when nothing is focused or the tree no longer
    /// holds it.</summary>
    private RenderNode? FocusedRenderNode()
    {
        if (_focusKey is null) return null;
        RenderNode? found = null;
        void Walk(RenderNode n)
        {
            if (found is not null) return;
            if (n.Element is { } e
                && (e.GetAttribute("data-bind-value") ?? e.GetAttribute("id")) == _focusKey) { found = n; return; }
            foreach (var c in n.Children) Walk(c);
        }
        Walk(_root);
        return found;
    }

    /// <summary>Publish the target of a context menu about to open, and offer it to any handler
    /// registered for an attribute the element or an ancestor carries.</summary>
    private void RaiseContextTarget(RenderNode? hit, float x, float y)
    {
        LastContext = (x, y, hit);
        if (_contextHandlers.Count == 0) return;
        for (var node = hit; node is not null; node = node.Parent)
        {
            if (node.Element is not { } el) continue;
            foreach (var (attr, handler) in _contextHandlers)
                if (el.GetAttribute(attr) is { } av
                    && handler(new Interaction.CupriActionEvent(node, el, av, _model, x, y)))
                    return;
        }
    }

    public RenderNode? HitTest(float x, float y) { EnsureLaidOut(); return HitTesting.HitTest(_root, Zc(x), Zc(y)); }

    /// <summary>Lay out the current tree if it hasn't been, at the last size a frame used. A rebuild or
    /// restyle throws away the laid-out tree, and hosts render once per frame and dispatch input in
    /// between — so input arriving after a hover/model change but before the next frame would hit-test a
    /// tree whose boxes are all zero, and be silently swallowed (a click landing in the same frame as the
    /// hover that preceded it did nothing). Every hit-testing entry point calls this first. It's a no-op
    /// on the common path (the frame just laid out), and the work it does is what the next frame would
    /// have done anyway.</summary>
    private void EnsureLaidOut()
    {
        if (!_layoutDirty || _laidOutWidth <= 0 || _laidOutHeight <= 0) return;
        EnsureFontFaces();
        if (!TryPartialLayout(_laidOutWidth, _laidOutHeight)) LayoutTree(_laidOutWidth, _laidOutHeight);
        VerifyCarriedHover(_laidOutWidth, _laidOutHeight);
        StampLayout();
    }

    /// <summary>The cursor the host should show at (x, y). A drag in progress dictates it; otherwise the
    /// drag affordance under the pointer (a resize grip or a resizable table's column edge) wins, then the
    /// nearest explicit CSS <c>cursor</c>, then one inferred from the element (pointer over links / buttons /
    /// clickables, text over text fields). Hosts call this after each move and map it to a platform cursor.</summary>
    public Style.CursorType CursorAt(float x, float y)
    {
        EnsureLaidOut();
        // 1) An active drag owns the cursor regardless of what's under the pointer — the pointer routinely
        //    leaves the grabbed control mid-drag, and flickering to whatever it passes over reads as a
        //    broken drag. Every drag the document can be in is listed here.
        if (_colPath is not null) return Style.CursorType.EwResize;
        if (_splitA is not null) return _splitVertical ? Style.CursorType.NsResize : Style.CursorType.EwResize;
        if (_reorderItems is not null) return Style.CursorType.Grabbing;
        if (_scrollDrag is not null) return Style.CursorType.Default;  // scrollbar thumb
        if (_windowDrag) return Style.CursorType.Grabbing;             // moving the window
        if (_dragging) return Style.CursorType.Pointer;                // slider thumb
        if (_textDrag) return Style.CursorType.Text;                   // drag-selecting in a field
        if (_resizeDrag is { } rd) return rd.Style.Resize switch
        {
            Style.ResizeMode.Horizontal => Style.CursorType.EwResize,
            Style.ResizeMode.Vertical => Style.CursorType.NsResize,
            _ => Style.CursorType.NwseResize,
        };

        // Reuse the hit the move dispatch just recorded for these exact coordinates on this same tree —
        // hosts call CursorAt right after DispatchPointerMove, so this usually saves the second tree walk.
        // (A restyle/rebuild replaces the tree, which invalidates the cache by identity; EnsureLaidOut
        // above guarantees the fresh tree has geometry, so re-hit-testing it is correct.)
        var hit = ReferenceEquals(_lastHitRoot, _root) && _lastHitX == x && _lastHitY == y
            ? _lastHit
            : HitTesting.HitTest(_root, x, y);
        if (hit is null) return Style.CursorType.Default;

        // 2) Drag affordances under the pointer (a corner grip / a column boundary) — before CSS, so they
        //    beat an inherited cursor the way the grab itself takes priority over a normal click.
        for (var n = hit; n is not null; n = n.Parent)
        {
            if (InResizeGrip(n, x, y)) return n.Style.Resize switch
            {
                Style.ResizeMode.Horizontal => Style.CursorType.EwResize,
                Style.ResizeMode.Vertical => Style.CursorType.NsResize,
                _ => Style.CursorType.NwseResize,
            };
            if (ColumnBoundaryAt(n, x) is not null) return Style.CursorType.EwResize;
            // A window-drag handle is a grab affordance, not a click one — and it belongs in this
            // section rather than with the inferred pointers below, so a title bar containing a
            // button still reads as grabbable everywhere the button is not.
            if (n.Element?.HasAttribute("data-window-drag") == true && WindowMoveRequested is not null)
                return Style.CursorType.Grab;
        }

        // 3) The nearest explicit CSS cursor (Auto = unspecified → keep looking up the chain).
        for (var n = hit; n is not null; n = n.Parent)
            if (n.Style.Cursor != Style.CursorType.Auto) return n.Style.Cursor;

        // 4) Inferred: disabled controls → not-allowed; text fields → text; anything that acts on a
        //    click → pointer. Checked innermost-out, so a disabled control inside a clickable row wins.
        for (var n = hit; n is not null; n = n.Parent)
        {
            if (n.Element is not { } el) continue;
            if (IsDisabled(el)) return Style.CursorType.NotAllowed;
            if (el.GetAttribute("role") is "textbox" or "spinbutton") return Style.CursorType.Text;
            if (ActsOnClick(el)) return Style.CursorType.Pointer;
        }

        // 5) A checkbox/radio/switch's text label activates the control (HTML <label> behaviour), so it
        //    gets the control's cursor — same walk the click uses, so the two always agree.
        return LabelTargets(hit).Any() ? Style.CursorType.Pointer : Style.CursorType.Default;
    }

    /// <summary>Would a click on this element (not its ancestors) do something? The single definition
    /// behind the pointer cursor: the interactive roles, links, every built-in <c>data-*</c> activation
    /// hook, and — the ones easily forgotten — app-registered <see cref="OnClick"/> selectors and
    /// <see cref="OnAction"/> attributes, which <see cref="ActivateFrom"/> honours and so must show a
    /// pointer too (a sidebar nav row wired only by <c>OnClick</c> is the canonical case).</summary>
    private bool ActsOnClick(IElement el) =>
        el.GetAttribute("role") is "link" or "button" or "switch" or "checkbox" or "radio" or "slider"
        || el.LocalName is "a" or "button"
        || el.HasAttribute("data-set-path") || el.HasAttribute("data-set-toggle")
        || el.HasAttribute("data-cupri-toggle") || el.HasAttribute("data-cupri-dismiss")
        || el.HasAttribute("data-cupri-copy")
        || el.HasAttribute("data-cupri-step")
        || _actionHandlers.Exists(h => el.HasAttribute(h.Attr))
        || _clickHandlers.Exists(h => Matches(el, h.Compiled));

    /// <summary>Would a click on this element reach anything that acts — here or on any element
    /// holding it, since a click walks up until something takes it (<see cref="ActivateFrom"/>)?
    /// Unlike <see cref="ActsOnClick"/>, a bare <c>&lt;button&gt;</c> or <c>role="button"</c> does
    /// not count by being one: it only acts through what is wired to it. Asked by the doctor's
    /// dead-button check (CF0042).</summary>
    internal bool ClickIsWired(IElement el)
    {
        for (var e = el; e is not null; e = e.ParentElement)
            if (Wired(e)) return true;
        return false;

        bool Wired(IElement e) =>
            e.GetAttribute("role") is "switch" or "checkbox" or "radio" or "slider"
            || (e.LocalName == "a" && e.HasAttribute("href"))
            || e.HasAttribute("data-set-path") || e.HasAttribute("data-set-toggle")
            || e.HasAttribute("data-cupri-toggle") || e.HasAttribute("data-cupri-dismiss")
            || e.HasAttribute("data-cupri-copy") || e.HasAttribute("data-cupri-step")
            || e.HasAttribute("data-window-drag") || e.HasAttribute("data-window-command")
            || e.HasAttribute("data-video-cmd") || e.HasAttribute("data-video-popout-source")
            || e.HasAttribute("data-video-track-toggle") || e.HasAttribute("data-video-track-id")
            || e.HasAttribute("data-video-chapter-toggle") || e.HasAttribute("data-video-chapter-id")
            || _actionHandlers.Exists(h => e.HasAttribute(h.Attr))
            || _clickHandlers.Exists(h => Matches(e, h.Compiled));
    }

    /// <summary>Has the app wired any click at all — an <see cref="OnClick"/> selector or an
    /// <see cref="OnAction"/> attribute? The doctor only calls a button dead when this is true:
    /// otherwise it is looking at markup without its app, and every button would look dead.</summary>
    internal bool HasClickWiring => _clickHandlers.Count > 0 || _actionHandlers.Count > 0;

    /// <summary>A control the author marked unavailable (<c>aria-disabled</c>, or the <c>disabled</c>
    /// class/attribute the components use, e.g. a pagination arrow on the first page). It keeps its role
    /// for a11y but drops its activation hooks, so the cursor must not promise a click. The definition
    /// lives on <see cref="Accessibility.AccessibilityTree"/> so the semantics tree and the cursor can
    /// never disagree about what counts as disabled.</summary>
    private static bool IsDisabled(IElement el) => Accessibility.AccessibilityTree.IsDisabled(el);

    /// <summary>The CSS <c>cursor</c> keyword for a <see cref="Style.CursorType"/> — for web hosts that set
    /// <c>canvas.style.cursor</c> from <see cref="CursorAt"/>.</summary>
    public static string CursorCss(Style.CursorType c) => c switch
    {
        Style.CursorType.Pointer => "pointer",
        Style.CursorType.Text => "text",
        Style.CursorType.Wait => "wait",
        Style.CursorType.Progress => "progress",
        Style.CursorType.Help => "help",
        Style.CursorType.Crosshair => "crosshair",
        Style.CursorType.Move => "move",
        Style.CursorType.NotAllowed => "not-allowed",
        Style.CursorType.Grab => "grab",
        Style.CursorType.Grabbing => "grabbing",
        Style.CursorType.EwResize => "ew-resize",
        Style.CursorType.NsResize => "ns-resize",
        Style.CursorType.NeswResize => "nesw-resize",
        Style.CursorType.NwseResize => "nwse-resize",
        Style.CursorType.None => "none",
        _ => "default",
    };

    /// <summary>Build the platform-neutral semantics tree (§5) at the given size. Uses the SAME
    /// focusable predicate as Tab order and marks the currently focused control, so what a screen
    /// reader is told never diverges from what the keyboard does. Skips re-layout when the frame
    /// just laid out at this size (the common per-frame case).</summary>
    public Accessibility.AccessibilityNode BuildAccessibilityTree(float width, float height)
    {
        // The caller passes the WINDOW's size; the document is laid out at size/Zoom like every
        // other path.
        float w = width / _zoom, h = height / _zoom;   // same division BuildFrame performs
        if (_layoutDirty || _laidOutWidth != w || _laidOutHeight != h)
        {
            EnsureFontFaces();
            LayoutTree(w, h);
            _laidOutWidth = w;
            _laidOutHeight = h;
            StampLayout();
        }
        var focused = FocusedNode() ?? CurrentFocusNode();
        var tree = Accessibility.AccessibilityTree.Build(_root, IsFocusable, focused);

        // Bounds go back out in the HOST's space. A screen reader draws its focus rectangle from
        // these and a magnifier follows them, so reporting document coordinates on a zoomed page
        // would point assistive technology at the wrong place on screen — the one bug that would
        // make zoom actively hostile to the users it exists for.
        if (_zoom != 1f) ScaleBounds(tree, _zoom);
        return tree;
    }

    private static void ScaleBounds(Accessibility.AccessibilityNode n, float k)
    {
        var (x, y, w, h) = n.Bounds;
        n.Bounds = (x * k, y * k, w * k, h * k);
        foreach (var c in n.Children) ScaleBounds(c, k);
    }

    /// <summary>Resolve a structural path (<see cref="Accessibility.AccessibilityNode.Path"/>) back to
    /// a node in the CURRENT render tree — the identity that survives rebuilds (the same scheme scroll
    /// restoration uses). Null when the path no longer exists.</summary>
    public RenderNode? NodeAtPath(string path)
    {
        var n = _root;
        foreach (var seg in path.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (!int.TryParse(seg, out var i) || i < 0 || i >= n.Children.Count) return null;
            n = n.Children[i];
        }
        return n;
    }

    // ---- Accessibility actions (AT bridges call these; UIA Invoke/Toggle/SetValue etc.) ----------
    // Each one resolves the path against the current tree and then reuses the ordinary interaction
    // machinery, so an AT-initiated action behaves exactly like the user doing it.

    /// <summary>Activate a node the way a click at its centre would (UIA Invoke / Toggle / Select /
    /// ExpandCollapse all funnel here). Same dispatch path as a real click, so activation rules,
    /// overlays, focus sync and disabled handling all apply. Returns true if anything changed.</summary>
    public bool AccessibilityActivate(string path) => Bump(AccessibilityActivateCore(path));
    private bool AccessibilityActivateCore(string path)
    {
        EnsureLaidOut();
        if (NodeAtPath(path) is not { } n) return false;
        var (x, y) = HitTesting.ActivationPoint(n);   // inline-aware: a wrapped link's box centre
        return DispatchClick(x, y);                   // can sit between its lines

    }

    /// <summary>Move keyboard focus to the control at (or containing) the node — UIA SetFocus.</summary>
    public bool AccessibilityFocus(string path) => Bump(AccessibilityFocusCore(path));
    private bool AccessibilityFocusCore(string path)
    {
        EnsureLaidOut();
        if (NodeAtPath(path) is not { } n) return false;
        var i = IndexOfFocusable(n);
        if (i < 0) return false;
        _kbIndex = i;
        _focusVisible = true;
        var focusables = Focusables();
        var el = focusables[i].Element;
        UpdateFocus(el?.GetAttribute("role") is "textbox" or "spinbutton" ? el : null);
        ScrollFocusIntoView(focusables[i]);
        Rebuild();
        return true;
    }

    /// <summary>Write text into the field at <paramref name="path"/> — what an autofill service
    /// does when it fills a username and password. Goes through the SAME binding a keystroke would,
    /// so validation, formatting and change notification all behave as though a person typed it.
    /// Returns false when the path is not a bound field.</summary>
    public bool AccessibilitySetText(string path, string text) => Bump(AccessibilitySetTextCore(path, text));

    private bool AccessibilitySetTextCore(string path, string text)
    {
        EnsureLaidOut();
        if (NodeAtPath(path)?.Element is not { } el) return false;
        if (el.GetAttribute("data-bind-value") is not { Length: > 0 } bind) return false;
        if (_model is null) return false;
        if (!BindingEngine.TrySet(_model, bind, text)) return false;
        RebuildAfterInput();
        return true;
    }

    /// <summary>Set a slider's value directly — UIA RangeValue.SetValue. Clamps to min/max and writes
    /// through the same binding a drag would, rounded the way a drag rounds.</summary>
    public bool AccessibilitySetValue(string path, double value) => Bump(AccessibilitySetValueCore(path, value));
    private bool AccessibilitySetValueCore(string path, double value)
    {
        EnsureLaidOut();
        if (NodeAtPath(path)?.Element is not { } el) return false;
        if (el.GetAttribute("role") is not "slider") return false;
        // The video seek bar: AT's RangeValue.SetValue seeks the player, seconds in = seconds set.
        if (SeekPlayerOf(el) is { } seekPlayer)
        {
            seekPlayer.Position = Math.Clamp(value, 0, Math.Max(seekPlayer.Duration, 0));
            Rebuild();
            return true;
        }
        if (VolumePlayerOf(el) is { } volumePlayer)
        {
            volumePlayer.Volume = Math.Clamp(value, 0, 100) / 100;
            NotifyVideoPlaybackStateFor(volumePlayer);
            Rebuild();
            return true;
        }
        if (_model is null) return false;
        if (el.GetAttribute("data-bind-value") is not { Length: > 0 } bind) return false;
        var min = ParseAttr(el, "min", 0);
        var max = ParseAttr(el, "max", 100);
        var ok = BindingEngine.TrySet(_model, bind, Math.Round(Math.Clamp(value, min, max)));
        if (ok) RebuildAfterInput();
        return ok;
    }

    /// <summary>Serialise the semantics tree to an ARIA HTML fragment for the web host's overlay
    /// (the canvas is opaque to assistive tech). See <see cref="Accessibility.AriaHtml"/>.
    /// <paramref name="presentScale"/> is the host's canvas scale, so the overlay's boxes land on
    /// the painted controls in the page's own pixels; the document's zoom is applied here.</summary>
    public string BuildAriaHtml(float width, float height, float presentScale = 1f)
    {
        var tree = BuildAccessibilityTree(width, height);
        // The focused field's selection travels with the tree, so a host driving a real editing
        // element can put the caret back where the ENGINE says it is after a value it rewrote
        // (a clamp, a reformat, a picked suggestion). Without it the caret jumps to the end.
        // The buffer travels verbatim with it: what an editor must hold is the text being edited,
        // not the trimmed text a screen reader reads. A masked field's never leaves the engine —
        // the serialiser drops it, and the page leaves the field for a password manager to fill.
        var edit = _focusKey is null ? ((string, int, int)?)null
            : (_editBuffer ?? BindingEngine.Resolve(_model, _focusKey)?.ToString() ?? "",
               Math.Min(_selAnchor, _caret), Math.Max(_selAnchor, _caret));
        return Accessibility.AriaHtml.Serialize(tree, _zoom * presentScale, edit);
    }

    /// <summary>
    /// Dispatch a click at (x,y): hit-test, run built-in control behaviour (switch
    /// toggle, slider set) and user handlers along the bubble path, write back to the
    /// bound model, and refresh. Returns true if anything handled it (→ needs repaint).
    /// </summary>
    public bool DispatchClick(float x, float y, int clickCount = 1)
    {
        if (RevealFullscreenVideoControls()) return true;
        return Outermost
            ? Observe(Interaction.InputSource.Pointer, $"click {x:0},{y:0}", Interaction.InputRoute.Navigate,
                      () => Bump(DispatchClickCore(Zc(x), Zc(y), clickCount)))
            : Bump(DispatchClickCore(Zc(x), Zc(y), clickCount));
    }

    /// <summary>
    /// Scroll every scrollable ancestor so <paramref name="node"/> sits inside its scrollport, clear
    /// of <see cref="FocusScrollMargin"/> at the edge it would otherwise hug.
    ///
    /// <para>Innermost first, and each scroll shifts the node for the ancestors still to be
    /// considered — a row inside a scrolling panel inside a scrolling page has to end up visible in
    /// all three, and the boxes do not move until the next layout, so the shift is tracked here
    /// rather than read back.</para>
    ///
    /// <para>Scroll offsets are interaction state carried across the rebuild that follows, so
    /// setting them before <c>Refresh()</c> is what makes the new position the one that paints.</para>
    /// </summary>
    private void ScrollFocusIntoView(Dom.RenderNode? node)
    {
        if (node is null) return;
        EnsureLaidOut();
        var margin = MathF.Max(0, FocusScrollMargin);
        var (nx, ny, nw, nh) = Interaction.HitTesting.ScreenBox(node);
        float shiftX = 0, shiftY = 0;   // what the scrolls decided so far move this node by

        for (var scroller = node.Parent; scroller is not null; scroller = scroller.Parent)
        {
            if (!scroller.IsScrollable && !scroller.IsScrollableX) continue;
            var (sx, sy, _, _) = Interaction.HitTesting.ScreenBox(scroller);

            if (scroller.IsScrollable)
            {
                var top = sy + scroller.ContentTopInset;
                var height = scroller.ContentBoxHeight;
                // A margin is only ever needed on the edge the control came in from, so the limit is
                // the room left once the control itself is placed — not half of it. Clamping to half
                // would quietly cap any margin past (port - control) / 2, which for a 40px row in a
                // 200px port is a cap of 80 on a perfectly satisfiable 90.
                var m = MathF.Min(margin, MathF.Max(0, height - nh));
                var y = ny - shiftY;
                var over = (y + nh) - (top + height - m);   // past the bottom edge
                var under = y - (top + m);                  // short of the top edge
                var delta = under < 0 ? under : over > 0 ? over : 0;
                if (delta != 0)
                {
                    var want = Math.Clamp(scroller.ScrollY + delta, 0, scroller.MaxScrollY);
                    shiftY += want - scroller.ScrollY;
                    scroller.ScrollY = want;
                }
            }

            if (scroller.IsScrollableX)
            {
                var left = sx + scroller.ContentLeftInset;
                var width = scroller.ContentBoxWidth;
                var m = MathF.Min(margin, MathF.Max(0, width - nw));
                var x = nx - shiftX;
                var over = (x + nw) - (left + width - m);
                var under = x - (left + m);
                var delta = under < 0 ? under : over > 0 ? over : 0;
                if (delta != 0)
                {
                    var want = Math.Clamp(scroller.ScrollX + delta, 0, scroller.MaxScrollX);
                    shiftX += want - scroller.ScrollX;
                    scroller.ScrollX = want;
                }
            }
        }
    }

    private bool RevealFullscreenVideoControls()
    {
        if (_fullscreenVideo is null) return false;
        _videoControlsHideAt = double.NaN;
        if (!_videoControlsHidden) return false;
        _videoControlsHidden = false;
        Rebuild();
        return true;
    }
    private bool DispatchClickCore(float x, float y, int clickCount, float adjustRadius = 0f)
    {
        _pointerX = _pressX = x; _pointerY = _pressY = y; _pointerDown = true;
        return _shadersUsePointer | ClickCore(x, y, clickCount, adjustRadius);
    }

    private bool ClickCore(float x, float y, int clickCount, float adjustRadius)
    {
        EnsureLaidOut();
        _textDrag = false;

        // An open context menu intercepts the next click: an item runs its command (without
        // blurring the underlying field, so the selection survives for Copy/Cut); a click
        // elsewhere (or on a disabled/separator row) just dismisses it. Either way it's swallowed.
        if (_ctxOpen)
        {
            var ctxHit = HitTesting.HitTest(_root, x, y);
            if (InContextMenu(ctxHit))
            {
                if (ContextCommandOf(ctxHit) is { } cmd) { _ctxOpen = false; ContextRequested?.Invoke(cmd); Rebuild(); }
                return true; // inside but not actionable → keep the menu open
            }
            _ctxOpen = false; Rebuild(); return true; // outside → dismiss
        }

        // A custom <cupri-context-menu>: a click outside dismisses it; a click on a leaf row closes it
        // AND runs the row's action via the normal flow below; a click on a submenu parent keeps it open.
        if (_ctxCustomIndex >= 0)
        {
            var ctxHit = HitTesting.HitTest(_root, x, y);
            if (!InCustomContextMenu(ctxHit)) { _ctxCustomIndex = -1; Rebuild(); return true; } // outside → dismiss
            if (!OnLeafMenuItem(ctxHit))
            {
                // A mouse reveals a fly-out through :hover. Touch has no hover phase, so tapping
                // a submenu parent must deliberately establish the same hover chain. A second tap
                // can then choose the now-visible child without dismissing the custom menu.
                if (OnParentMenuItem(ctxHit)) UpdateHover(x, y);
                return true;                                                                      // parent/padding → keep open
            }
            _ctxCustomIndex = -1;                                                                // leaf → close, then fall through
        }

        var hit = HitTesting.HitTest(_root, x, y);
        // A finger that missed by a little is moved onto what it meant (CupriDocument.Touch.cs).
        // Zero for a mouse, which means what it points at.
        if (adjustRadius > 0) (hit, x, y) = AdjustForTouch(hit, x, y, adjustRadius);

        // Click-away: close any open bound-flag popup (picker/select/popover) the click landed outside.
        // Doesn't consume the click, so it still does its normal thing; the refresh below applies it.
        var strayClosed = CloseStrayPopups(hit);

        if (hit is null) // click on empty space blurs (and closes any stray popup)
        {
            _kbIndex = -1;
            var blurred = UpdateFocus(null);
            if (strayClosed) RebuildAfterInput();
            return blurred || strayClosed;
        }

        // Drag surfaces (grips, boundaries, thumbs, handles) grab the pointer before anything
        // else — shared with the touch layer, which must know these drag from the FIRST touch.
        if (TryGrabDragSurface(hit, x, y)) return true;

        // A pannable scroller under the pointer becomes a PAN CANDIDATE. Deliberately not a grab:
        // the press must still reach whatever it landed on, because most presses on a carousel are
        // someone clicking a card rather than starting a drag. Only travel past the slop turns it
        // into a pan, and by then the click has already happened — which is how a real carousel
        // behaves and why this is not in TryGrabDragSurface.
        var panCandidate = StartPanCandidate(hit, x, y);

        // :active press feedback — mark the pressed element chain (restyled below; cleared on pointer-up).
        SetActive(hit.Element);

        // Focus: a click inside a text/number field focuses it; elsewhere blurs.
        RenderNode? field = hit;
        while (field is not null && field.Element?.GetAttribute("role") is not ("textbox" or "spinbutton")) field = field.Parent;
        var focusChanged = UpdateFocus(field?.Element);

        // A click back INTO the focused field moves nothing and so raises no state event. Said
        // separately, because a host whose keyboard the platform can dismiss behind its back has
        // no other way to hear it — see TextInputReactivated.
        if (!focusChanged && field is not null && _focusKey is not null)
            TextInputReactivated?.Invoke(GetTextInputState());

        // Sync keyboard focus to the clicked control (so Tab continues from here), but don't
        // show the focus ring for a mouse click — it appears on Tab/Shift-Tab (focus-visible).
        _kbIndex = IndexOfFocusable(hit);
        _focusVisible = false;

        // Built-in behaviour first (steppers, toggles, buttons, user handlers) — unless the press
        // landed in a PANNABLE scroller on a document that confirms those on the release, in which
        // case it only remembers where it landed and DispatchPointerUp decides once it is known
        // whether the press became a drag. Deliberately narrow: a button that is not inside a
        // drag-scroll box has no gesture to lose the click to, so nothing is gained by making it
        // wait, and everything that synthesises a bare press would stop working.
        var label = Observing ? ControlName(hit) : null;
        var handled = false;
        if (panCandidate && MouseActivation == Interaction.PointerActivation.OnRelease)
        {
            _pendingActivation = PathOf(hit); _pendingX = x; _pendingY = y;
        }
        else
        {
            handled = ActivateFrom(hit, x, y);
            if (handled) Note(Interaction.InputAction.Activate, label);

            // Clicking a checkbox/radio/switch's text label toggles the control (like <label>).
            if (!handled && ActivateLabel(hit) is { } labelled)
            {
                _kbIndex = FocusableIndexOf(labelled); // continue Tab order from the toggled control
                handled = true;
            }
        }

        // If the click landed in a focused text field and nothing else consumed it, position the
        // caret / select a word (double-click) or line (triple-click), and arm a drag-select.
        if (!handled && field is not null && _focusKey is not null)
        {
            var pos = CaretFromPoint(field, FindCaretAnchor(field) ?? field, x, y);
            var buf = FocusedValue();
            if (clickCount >= 3) { var (a, b) = LineAt(buf, pos); _selAnchor = a; _caret = b; }
            else if (clickCount == 2) { var (a, b) = WordAt(buf, pos); _selAnchor = a; _caret = b; }
            else { _caret = pos; _selAnchor = pos; _textDrag = true; }
            _caretMoved = true;
            if (focusChanged || strayClosed) Rebuild(); // new field or a dismissed popup → rebuild
            ReconcileScope();
            return true;
        }

        if (handled || focusChanged || strayClosed) RebuildAfterInput();
        else if (_activeChain.Count > 0 && _stateStylePending) ReStyle(); // show the :active press even if nothing else changed
        ReconcileScope(); // a click may have opened/closed an overlay → update the focus scope
        return handled || focusChanged || strayClosed || _activeChain.Count > 0;
    }

    /// <summary>
    /// When a mouse press activates what it landed on. <see cref="Interaction.PointerActivation.OnPress"/>
    /// by default — unchanged behaviour, and the right one for an application that would rather
    /// intercept the press itself.
    ///
    /// <para><see cref="Interaction.PointerActivation.OnRelease"/> makes a mouse down + up over the
    /// same control the confirmed click, and a press that travels into a pan activates nothing. That
    /// is exactly what touch has always done, so setting it makes a drag-to-pan carousel behave the
    /// same under a finger and under a mouse.</para>
    ///
    /// <para><b>It applies only inside a <c>data-drag-scroll</c> scroller.</b> Everywhere else a
    /// press still activates on the press: there is no gesture it could turn into, so there is
    /// nothing to wait for — and every caller that synthesises a bare press without a release would
    /// otherwise stop working.</para>
    ///
    /// <para>Focus, <c>:active</c> feedback and caret placement still happen on the press either
    /// way — those are the press, not the click.</para>
    /// </summary>
    public Interaction.PointerActivation MouseActivation { get; set; } = Interaction.PointerActivation.OnPress;

    /// <summary>Note a press on a scroller that has opted into drag-to-pan, without consuming it.
    /// The element opts in with <c>data-drag-scroll</c>; <c>&lt;cupri-carousel&gt;</c> sets it on its
    /// viewport, and an app can put it on any scroll box it wants a hand to be able to push.</summary>
    /// <returns>Whether the press landed in something that can actually be panned.</returns>
    private bool StartPanCandidate(RenderNode hit, float x, float y)
    {
        _panPath = null; _panEngaged = false;
        for (var n = hit; n is not null; n = n.Parent)
        {
            if (n.Element?.HasAttribute("data-drag-scroll") != true) continue;
            if (!n.IsScrollableX && !n.IsScrollable) return false; // nothing to pan
            _panPath = PathOf(n);
            _panX0 = x; _panY0 = y;
            _panScrollX0 = n.ScrollX; _panScrollY0 = Math.Clamp(n.ScrollY, 0, n.MaxScrollY);
            return true;
        }
        return false;
    }

    /// <summary>One frame of a pan. Returns whether anything moved.</summary>
    private bool MovePan(float x, float y)
    {
        if (_panPath is null || NodeAtPath(_panPath) is not { } n) return false;
        var dx = x - _panX0;
        var dy = y - _panY0;
        // Below the slop this is still a click that happens to be wobbling.
        if (!_panEngaged && MathF.Abs(dx) < PanSlopPx && MathF.Abs(dy) < PanSlopPx) return false;
        _panEngaged = true;

        var moved = false;
        if (n.IsScrollableX)
        {
            var before = n.ScrollX;
            // The content follows the hand: dragging left moves the strip left, which is a scroll
            // offset INCREASING. Anything else feels like pushing a rope.
            n.ScrollX = Math.Clamp(_panScrollX0 - dx, 0, n.MaxScrollX);
            moved |= MathF.Abs(n.ScrollX - before) > 0.01f;
        }
        if (n.IsScrollable)
        {
            var before = n.ScrollY;
            n.ScrollY = Math.Clamp(_panScrollY0 - dy, 0, n.MaxScrollY);
            moved |= MathF.Abs(n.ScrollY - before) > 0.01f;
            if (moved) RewindowVirtual(n);
        }
        // A pan that has engaged is not a text selection, whatever the press started on.
        if (moved) { _textDrag = false; ScrolledOnly(); }
        return moved;
    }

    /// <summary>Try to grab a drag surface under the pointer — resize grip, table column boundary,
    /// scrollbar thumb, reorder handle, split divider — starting the drag when one is hit. The
    /// priority order is load-bearing (corner grip beats thumb beats content). Shared by the mouse
    /// path (this IS the old top of DispatchClickCore, verbatim) and the touch layer.</summary>
    private bool TryGrabDragSurface(RenderNode hit, float x, float y)
    {
        // Grabbing a resize grip (bottom-right corner) starts a resize-drag — corner takes priority.
        for (var n = hit; n is not null; n = n.Parent)
            if (InResizeGrip(n, x, y))
            {
                _resizeDrag = n; _resizeX0 = x; _resizeY0 = y;
                _resizeW0 = n.ResizeW ?? n.Width; _resizeH0 = n.ResizeH ?? n.Height;
                return true;
            }

        // Grabbing a resizable table's column boundary (a header cell's right edge) starts a column drag.
        for (var n = hit; n is not null; n = n.Parent)
            if (StartColumnResize(n, x)) return true;

        // A press in a scrollbar TRACK always does something (takes priority; doesn't focus/blur).
        // On the thumb it drags; above or below it, it pages, the way every desktop scrollbar has
        // since they were invented. The track is the target, not the bar inside it.
        for (var n = hit; n is not null; n = n.Parent)
        {
            if (!InScrollTrack(n, x, y)) continue;
            if (OnScrollThumb(n, x, y))
            {
                _scrollDrag = n; _scrollDragScroll0 = Math.Clamp(n.ScrollY, 0, n.MaxScrollY); _scrollDragY0 = y;
            }
            else PageScroll(n, y);
            return true;
        }

        // Grabbing a drag-reorder handle starts a reorder drag (paint-time; doesn't focus/blur).
        for (var n = hit; n is not null; n = n.Parent)
            if (n.Element?.ClassList.Contains("cupri-reorder-handle") == true && StartReorder(n, x, y))
                return true;

        // Grabbing a split-pane divider starts a split-resize drag.
        for (var n = hit; n is not null; n = n.Parent)
            if (n.Element?.ClassList.Contains("cupri-split-divider") == true && StartSplit(n, x, y))
                return true;

        return false;
    }

    // ---- the touch layer's view of a press (TouchInput; internal, same assembly) --------------

    /// <summary>What a finger landed on, decided WITHOUT side effects — the touch layer defers
    /// activation for everything except dedicated drag surfaces, which drag from the first touch.</summary>
    internal enum PressKind { Empty, DragSurface, TextField, Other }

    internal PressKind ClassifyPress(float xHost, float yHost)
    {
        EnsureLaidOut();
        float x = Zc(xHost), y = Zc(yHost);
        var hit = HitTesting.HitTest(_root, x, y);
        if (hit is null) return PressKind.Empty;

        // Pure mirrors of TryGrabDragSurface's conditions (no drag is started), plus the slider:
        // ActivateFrom starts a slider drag on click, so to a finger it too is a drag surface.
        for (var n = hit; n is not null; n = n.Parent)
        {
            if (InResizeGrip(n, x, y)) return PressKind.DragSurface;
            if (ColumnBoundaryAt(n, x) is not null) return PressKind.DragSurface;
            if (InScrollTrack(n, x, y)) return PressKind.DragSurface;
            if (n.Element?.ClassList.Contains("cupri-reorder-handle") == true) return PressKind.DragSurface;
            if (n.Element?.ClassList.Contains("cupri-split-divider") == true) return PressKind.DragSurface;
            if (n.Element?.GetAttribute("role") == "slider") return PressKind.DragSurface;
        }

        for (var n = hit; n is not null; n = n.Parent)
            if (n.Element?.GetAttribute("role") is "textbox" or "spinbutton") return PressKind.TextField;

        return PressKind.Other;
    }

    /// <summary>Press feedback for a deferred tap: :active on the chain under the finger — and
    /// nothing else. No focus, no activation; those happen at finger-up if the press turns out to
    /// be a tap.</summary>
    internal bool SetPressed(float xHost, float yHost)
    {
        EnsureLaidOut();
        float x = Zc(xHost), y = Zc(yHost);
        var hit = HitTesting.HitTest(_root, x, y);
        if (hit?.Element is null) return false;
        SetActive(hit.Element);
        if (_stateStylePending) ReStyle();
        return true;
    }

    /// <summary>The press became a scroll (or was cancelled): drop the :active feedback.</summary>
    internal bool ClearPressed() => ClearActive();

    /// <summary>The structural path of the scroller a drag at (x, y) would move — captured once at
    /// gesture start so a fling can outlive the per-keystroke rebuild (paths survive; node
    /// references do not).</summary>
    internal string? ScrollTargetAt(float xHost, float yHost, bool horizontal = false)
    {
        EnsureLaidOut();
        float x = Zc(xHost), y = Zc(yHost);
        for (var n = HitTesting.HitTest(_root, x, y); n is not null; n = n.Parent)
            if (horizontal ? n.IsScrollableX : n.IsScrollable) return PathOf(n);
        return null;
    }

    // ---- fling (momentum scrolling) ------------------------------------------------------------
    // Lives in the DOCUMENT, not the gesture recognizer, so every host's existing wake gate
    // (HasActiveAnimations) and drive gate (HasActiveTransitions) see it with zero host changes.
    // State is a structural path + a velocity — nothing that can dangle across a rebuild.


    /// <summary>Seconds beyond which a frame gap is a STALL rather than a slow frame, and is
    /// therefore not elapsed animation time at all.
    ///
    /// <para>Sits in a real gap rather than being picked by eye. The slowest legitimate painted
    /// frame measured on the slowest host — the Mono web host, phone viewport, full relayout — is
    /// about 115 ms, and the smallest stall measured (a main thread blocked for 500 ms) arrives as
    /// 483 ms. A quarter of a second is above the first and below the second.</para>
    /// </summary>
    private const double StallSeconds = 0.25;

    /// <summary>
    /// Time elapsed since the last step, for a <c>dt</c>-integrating animation — and the stamp
    /// updated in passing.
    ///
    /// <para><b>A stall returns zero, it is not truncated.</b> This used to be
    /// <c>Math.Clamp(now - last, 0, 0.1)</c>, which conflated two different things: a frame that
    /// genuinely took 140 ms, and a clock that jumped because something blocked the thread. Clamping
    /// treats both as 100 ms — so a slow host silently integrated LESS time than really passed, on
    /// every frame. The fling still ends up in the right PLACE (exponential decay converges to the
    /// same distance however it is stepped) but it gets there late: it runs in its own slow clock and
    /// drifts further behind the wall clock the worse the frame rate is. Measured at 8 fps it took
    /// 25% longer in real time to settle than at 60 fps — the same gesture, visibly draggier on the
    /// slower host (#229).</para>
    ///
    /// <para>So: a slow frame now integrates in full, and a stall integrates nothing. Zero is the
    /// honest answer to "how much of that two-second gap was animation" — the alternative is to
    /// teleport the scroll to wherever the elapsed time carries it. Missing one frame of motion is
    /// self-correcting; jumping a screenful is not.</para>
    ///
    /// <para>Measured rather than assumed: a blocked main thread delivers the whole gap to the host
    /// as a frame timestamp, and fires no <c>visibilitychange</c> — so detecting the discontinuity
    /// by page visibility, the obvious first instinct, would miss it entirely.</para>
    /// </summary>
    private static double StepDt(ref double last, double now)
    {
        if (double.IsNaN(last)) { last = now; return 0; }   // first frame stamps the clock only
        var raw = now - last;
        last = now;
        if (raw <= 0) return 0;                             // a clock that went backwards
        return raw > StallSeconds ? 0 : raw;
    }

    private string? _flingPath;
    private float _flingV;
    // The fling's scroll range as of the last frame its scroller was laid out in. A rebuild hands
    // the next step an unlaid tree whose range reads 0; the fling moves against this instead, and
    // the layout that follows clamps to the real range. NaN until the scroller has been seen laid out.
    private float _flingMax = float.NaN;
    private double _flingT = double.NaN;
    private const float FlingDecay = 3f;        // exp decay per second — calm, native-adjacent feel
    private const float FlingStopSpeed = 30f;   // px/s below which the scroll just stops

    /// <summary>True while a momentum scroll is in flight (drives the host frame loop).</summary>
    public bool FlingActive => _flingPath is not null;

    /// <summary>Begin a momentum scroll of the scroller at <paramref name="path"/> (from
    /// <see cref="ScrollTargetAt"/>), at signed pixels/second (positive scrolls down). The
    /// integration happens in <see cref="Animate"/>; a fling deliberately does NOT chain to
    /// ancestor scrollers — momentum dies at the edge, as native platforms do.</summary>
    // ---- overscroll (the rubber band) ----------------------------------------------------------
    // Lives beside the fling for the same reason: it is an animation the hosts already know how to
    // drive, and its state is a structural path plus a number — nothing that dangles on a rebuild.

    private string? _overscrollPath;
    private const float OverscrollMax = 90f;      // how far the band can stretch, logical px
    private const float OverscrollResist = 0.4f;  // …and how much of your drag it converts
    private const float OverscrollSpring = 12f;   // decay rate on release (per second, exponential)
    private bool _overscrollHeld;                 // a finger is still stretching it

    /// <summary>Stretch a scroller past its edge. Called when a drag had nowhere left to go: the
    /// alternative is a dead stop, which gives a finger no signal that it has arrived. Resistance
    /// makes the band feel like a band — the further it is pulled, the less each pixel gives.</summary>
    public bool Overscroll(string path, float pixelDelta) => Overscroll(path, pixelDelta, false);

    /// <inheritdoc cref="Overscroll(string, float)"/>
    /// <param name="horizontal">Stretch the sideways axis instead. A row that scrolls sideways
    /// deserves the same signal at ITS end as the page does at the bottom; without this, reaching
    /// the end of a horizontal strip felt like the app had died while the page still bounced.</param>
    public bool Overscroll(string path, float pixelDelta, bool horizontal)
    {
        if (horizontal)
        {
            if (NodeAtPath(path) is not { IsScrollableX: true } nx) return false;

            var atLeft = nx.ScrollX <= 0.01f && pixelDelta < 0;
            var atRight = nx.ScrollX >= nx.MaxScrollX - 0.01f && pixelDelta > 0;
            if (!atLeft && !atRight && MathF.Abs(nx.OverscrollX) < 0.01f) return false;

            HandOverBandTo(path);
            _overscrollHeld = true;
            var slackX = 1f - MathF.Min(1f, MathF.Abs(nx.OverscrollX) / OverscrollMax);
            nx.OverscrollX = Math.Clamp(nx.OverscrollX + pixelDelta * OverscrollResist * slackX,
                                        -OverscrollMax, OverscrollMax);
            return Bump(true);
        }

        if (NodeAtPath(path) is not { IsScrollable: true } n) return false;

        // Only past an EDGE: pulling back toward the content is ordinary scrolling.
        var atTop = n.ScrollY <= 0.01f && pixelDelta < 0;
        var atBottom = n.ScrollY >= n.MaxScrollY - 0.01f && pixelDelta > 0;
        if (!atTop && !atBottom && MathF.Abs(n.OverscrollY) < 0.01f) return false;

        HandOverBandTo(path);
        _overscrollHeld = true;
        var slack = 1f - MathF.Min(1f, MathF.Abs(n.OverscrollY) / OverscrollMax);
        n.OverscrollY = Math.Clamp(n.OverscrollY + pixelDelta * OverscrollResist * slack,
                                   -OverscrollMax, OverscrollMax);
        return Bump(true);
    }

    /// <summary>The finger let go: let the band spring back.</summary>
    public void ReleaseOverscroll() => _overscrollHeld = false;

    /// <summary>True while a band is stretched or springing — a host's animation gate.</summary>
    public bool OverscrollActive =>
        _overscrollPath is not null && NodeAtPath(_overscrollPath) is { } n && Stretched(n);

    private static bool Stretched(RenderNode n) =>
        MathF.Abs(n.OverscrollY) > 0.05f || MathF.Abs(n.OverscrollX) > 0.05f;

    /// <summary>Only one scroller holds a band at a time. Moving to another must release the last
    /// one by hand: it is no longer stepped, so a band left stretched would freeze at that offset
    /// and shift the content permanently.</summary>
    private void HandOverBandTo(string path)
    {
        if (_overscrollPath is not null && _overscrollPath != path &&
            NodeAtPath(_overscrollPath) is { } prev)
        { prev.OverscrollY = 0; prev.OverscrollX = 0; }
        _overscrollPath = path;
    }

    private bool StepOverscroll(double now)
    {
        if (_overscrollPath is null) return false;
        if (NodeAtPath(_overscrollPath) is not { } n || !Stretched(n))
        {
            if (NodeAtPath(_overscrollPath) is { } done) { done.OverscrollY = 0; done.OverscrollX = 0; }
            _overscrollPath = null;
            return false;
        }
        if (_overscrollHeld) return true;           // still being pulled; nothing to animate

        var dt = StepDt(ref _overscrollT, now);
        if (dt <= 0) return true;

        var decay = (float)Math.Exp(-dt * OverscrollSpring);
        n.OverscrollY *= decay;
        n.OverscrollX *= decay;
        if (MathF.Abs(n.OverscrollY) < 0.05f) n.OverscrollY = 0;
        if (MathF.Abs(n.OverscrollX) < 0.05f) n.OverscrollX = 0;
        return true;
    }

    private double _overscrollT = double.NaN;

    public bool StartFling(string path, float pixelsPerSecond, bool horizontal = false)
    {
        if (MathF.Abs(pixelsPerSecond) < FlingStopSpeed) return false;
        _flingPath = path;
        _flingV = pixelsPerSecond;
        _flingHorizontal = horizontal;
        _flingT = double.NaN;
        _flingMax = NodeAtPath(path) is { LaidOut: true } sn ? (horizontal ? sn.MaxScrollX : sn.MaxScrollY) : float.NaN;
        return true;
    }

    /// <summary>Stop any in-flight momentum scroll (a finger landing mid-fling catches the list).</summary>
    public void StopFling()
    {
        _flingPath = null;
        _flingT = double.NaN;
    }

    private bool _flingHorizontal;

    private bool StepFling(double now)
    {
        if (_flingPath is null) return false;

        // A rebuild between two frames - an app that refreshes on a cadence does this every few
        // frames - hands this a tree no layout has reached yet, whose scroller reports MaxScrollY 0
        // and so "not scrollable": the fling was stopped dead on the first refresh after the finger
        // lifted, and a chat that rebuilt at 20 Hz had no momentum at all. An unlaid scroller is not
        // a vanished one, so it keeps MOVING, against the range from the last frame it was laid out
        // in; the layout that follows clamps to the real range.
        //
        // Moving rather than waiting is the point. Waiting for a laid-out frame (the first version of
        // this fix) never ends for a host that rebuilds before EVERY step - a refresh interval at or
        // below the frame time, or a 20 Hz app on a phone running at 20 fps - so the fling neither
        // moved nor finished, kept the host rendering, and then coasted its whole distance from
        // wherever the clock happened to be when the rebuilds stopped.
        var n = NodeAtPath(_flingPath);
        if (n is null) { StopFling(); return false; }
        var laid = n.LaidOut;
        if (laid) _flingMax = _flingHorizontal ? n.MaxScrollX : n.MaxScrollY;
        else if (float.IsNaN(_flingMax)) return true;   // never seen laid out: nothing to move against yet

        var dt = StepDt(ref _flingT, now);
        if (dt <= 0) return true;                       // first frame stamps the clock only

        // THE DISPLACEMENT IS THE INTEGRAL OVER THE STEP, not a sample of the velocity times the step.
        //
        // This used to decay the velocity and then move by `_flingV * dt` — a rectangle drawn at the
        // END of a falling curve, so it fitted underneath and the fling travelled short. Always short,
        // never long: the velocity decreases monotonically, so the right-hand sample is below the
        // interval's average on EVERY frame, and a few hundred frames of a fling accumulate a few
        // hundred deficits in the same direction rather than cancelling.
        //
        // How short, exactly: with u = FlingDecay * dt the ratio of the old form to the true integral
        // is u / (e^u - 1), which is 1 - u/2 to first order — you lose about half of whatever fraction
        // the velocity decays in one frame. Measured against that formula, seven frame rates, all
        // within half a point: -2.3% at 60fps, -17% at 8fps, -32% at 4fps (#231). There was no frame
        // rate at which it was right, only frame rates where it was small.
        //
        // The closed form below has no step size in its error because it has no discretisation at all,
        // and it costs the same single Exp. Overscroll and the reorder ease do NOT need this: they
        // decay the quantity they are updating rather than its rate of change, and exponentials
        // compose (e^-ka * e^-kb = e^-k(a+b)), so those two were already exact.
        var decay = (float)Math.Exp(-dt * FlingDecay);
        var travel = _flingV * (1f - decay) / FlingDecay;   // integral of v*e^(-kt) over [0, dt]
        _flingV *= decay;
        if (laid ? !(_flingHorizontal ? n.IsScrollableX : n.IsScrollable) : _flingMax <= 0.5f) { StopFling(); return false; }

        bool moved;
        if (_flingHorizontal)
        {
            var beforeX = n.ScrollX;
            n.ScrollX = Math.Clamp(n.ScrollX + travel, 0, _flingMax);
            moved = Math.Abs(n.ScrollX - beforeX) > 0.01f;
        }
        else
        {
            var before = n.ScrollY;
            n.ScrollY = Math.Clamp(n.ScrollY + travel, 0, _flingMax);
            moved = Math.Abs(n.ScrollY - before) > 0.01f;
            // A virtual list re-windows off measured rows, which an unlaid tree does not have yet;
            // the next laid-out step catches it up.
            if (laid) RewindowVirtual(n);               // may rebuild; we hold a path, not the node
        }
        if (!moved || MathF.Abs(_flingV) < FlingStopSpeed) StopFling();
        return moved;
    }

    // Walk from a node up the ancestor chain, applying the first built-in control behaviour or
    // user click handler. Shared by mouse clicks and keyboard activation (Enter/Space).
    private bool ActivateFrom(RenderNode start, float x, float y)
    {
        for (var node = start; node is not null; node = node.Parent)
        {
            if (node.Element is not { } el) continue;

            // Custom registered interaction primitives (extensibility) — checked before the built-ins
            // so a third party can define new data-* behaviours.
            foreach (var (attr, handler) in _actionHandlers)
                if (el.GetAttribute(attr) is { } av && handler(new Interaction.CupriActionEvent(node, el, av, _model, x, y)))
                    return true;

            // A link: an in-page #anchor scrolls its target into view here; any other href raises Navigated
            // (the app routes internal hrefs, a host opens external ones). Keyboard Enter routes here too.
            if (el.LocalName == "a" && el.GetAttribute("href") is { Length: > 0 } href)
            {
                if (href[0] == '#') return ScrollToAnchor(href[1..]);
                Navigated?.Invoke(new Interaction.NavigateEvent(href,
                    Interaction.ExternalLinkPolicy.IsAllowed(href)));
                return true;
            }

            // Number stepper: +/- button adjusts the nearest numeric field's bound value.
            if (el.GetAttribute("data-cupri-step") is { Length: > 0 } stepRaw) return StepNumber(node, stepRaw);

            // Opt-in embedded audio/subtitle selection, shared by the video's context menu and
            // its companion <cupri-video-tracks> form.
            if (el.HasAttribute("data-video-track-toggle") ||
                el.HasAttribute("data-video-track-id") ||
                el.HasAttribute("data-video-track-disabled"))
                return VideoTrackAction(el);

            if (el.HasAttribute("data-video-chapter-toggle") ||
                el.HasAttribute("data-video-chapter-id") ||
                el.HasAttribute("data-video-chapter-disabled"))
                return VideoChapterAction(el);

            // Video transport (play/pause toggle, mute) for the nearest enclosing <cupri-video>.
            if (el.GetAttribute("data-video-popout-source") is { Length: > 0 }) return VideoPopOutAction(el);
            if (el.GetAttribute("data-video-cmd") is { Length: > 0 } videoCmd) return VideoCommand(node, videoCmd);

            // Window drag: a frameless window has no title bar, so an element can be one. The press
            // only ARMS it — every later move reports its distance from here, and the host adds that
            // to the window's position. Claimed only when a host is listening, so the same markup in
            // a browser leaves the press to whatever else wanted it.
            if (el.HasAttribute("data-window-drag"))
            {
                if (WindowMoveRequested is null) return false;
                _windowDrag = true;
                _windowDragX = x;
                _windowDragY = y;
                return true;
            }

            // Window command (fullscreen…): raised for the host, like Navigated. Handled only when
            // a host actually subscribed — headless/embedded consumers just ignore the click.
            if (el.GetAttribute("data-window-command") is { Length: > 0 } wc)
            {
                if (WindowCommandRequested is not { } windowHandlers) return false;
                windowHandlers(wc switch
                {
                    "enter-fullscreen" => Interaction.WindowCommand.EnterFullscreen,
                    "exit-fullscreen" => Interaction.WindowCommand.ExitFullscreen,
                    _ => Interaction.WindowCommand.ToggleFullscreen,
                });
                return true;
            }

            // Generic "set a bound value" click (tabs, select options, tree selection). Closes any
            // containing overlay so picking an option dismisses its dropdown — unless the element opts
            // out with data-set-keep (an in-place control that adjusts a value without dismissing, e.g.
            // the date picker's month navigation).
            if (el.GetAttribute("data-set-path") is { Length: > 0 } setPath && _model is not null)
            {
                var ok = BindingEngine.TrySet(_model, setPath, el.GetAttribute("data-set-value") ?? "");
                if (!el.HasAttribute("data-set-keep")) SetNearestOpen(node, false);
                return ok;
            }

            // Toggle a value in a bound comma-set (multi-select table rows): add it if absent, else remove it.
            if (el.GetAttribute("data-set-toggle") is { Length: > 0 } togPath && _model is not null)
            {
                var v = el.GetAttribute("data-toggle-value") ?? "";
                var set = (BindingEngine.Resolve(_model, togPath)?.ToString() ?? "")
                    .Split(',', StringSplitOptions.RemoveEmptyEntries).ToList();
                if (!set.Remove(v)) set.Add(v);
                return BindingEngine.TrySet(_model, togPath, string.Join(",", set));
            }

            // Put this element's text on the host clipboard. The engine has no clipboard of its
            // own — every host has a different one — so it asks, through the event below.
            if (el.GetAttribute("data-cupri-copy") is { Length: > 0 } copy)
            {
                ClipboardWriteRequested?.Invoke(copy);
                return true;
            }

            // Overlay open/close: dismiss (backdrop/outside) and trigger toggle.
            if (el.HasAttribute("data-cupri-dismiss")) return SetNearestOpen(node, false);
            if (el.HasAttribute("data-cupri-toggle")) return ToggleNearestOpen(node);

            switch (el.GetAttribute("role"))
            {
                case "switch" or "checkbox" or "radio": return ActivateControl(el);
                case "slider": return StartSliderDrag(node, el, x, y);
                default:
                    var any = false;
                    foreach (var (_, compiled, handler) in _clickHandlers)
                    {
                        if (!Matches(el, compiled)) continue;
                        handler(new CupriPointerEvent(x, y, node, el));
                        any = true;
                    }
                    if (any) return true;
                    break;
            }
        }
        return false;
    }

    // In-page anchor: scroll the element with this id to the top of its nearest scrollable ancestor.
    // Scroll offsets survive the rebuild (CaptureScroll), so the page stays put at the anchor.
    private bool ScrollToAnchor(string id)
    {
        if (id.Length > 0 && FindById(_root, id) is { } target)
            for (var s = target.Parent; s is not null; s = s.Parent)
            {
                if (!s.IsScrollable) continue;
                var offset = HitTesting.AbsoluteBox(target).Y - HitTesting.AbsoluteBox(s).Y; // unscrolled offset
                s.ScrollY = Math.Clamp(offset - 12f, 0, s.MaxScrollY);                        // 12px above
                break;
            }
        return true; // the link is handled whether or not the anchor exists / anything scrolls
    }

    private static RenderNode? FindById(RenderNode n, string id)
    {
        if (n.Element?.GetAttribute("id") == id) return n;
        foreach (var c in n.Children) { var f = FindById(c, id); if (f is not null) return f; }
        return null;
    }

    // ---- keyboard focus + tab order (a11y capability #4) ---------------------
    // The interactive roles/attributes Tab stops on; an element is focusable if it is one of
    // these AND has no focusable descendant (so we land on the actual control, not a wrapper).
    private static bool IsFocusableRole(IElement el) =>
        el.GetAttribute("role") is "switch" or "checkbox" or "radio" or "slider"
                                or "textbox" or "spinbutton" or "button"
        || (el.LocalName == "a" && el.HasAttribute("href"))
        || el.HasAttribute("data-cupri-toggle")
        || el.HasAttribute("data-cupri-copy")
        || el.HasAttribute("data-set-path")
        || el.HasAttribute("data-set-toggle")
        || el.HasAttribute("data-cupri-step");

    private bool IsFocusable(IElement el)
    {
        // tabindex, as on the web: 0 or more puts any element in the Tab order — the way to make a
        // custom control reachable without wiring a handler first — and a negative value takes it
        // out, whatever else it is. It used to be ignored, so `<div tabindex="0">` was not a Tab
        // stop and `tabindex="-1"` on a handled button did not remove it. (Order is still the
        // document's: positive values are not sorted ahead, which the web itself advises against.)
        if (el.GetAttribute("tabindex") is { } ti && int.TryParse(ti, System.Globalization.NumberStyles.Integer,
                System.Globalization.CultureInfo.InvariantCulture, out var index))
            return index >= 0;
        if (IsFocusableRole(el)) return true;
        // A plain loop: this runs for every element of the tree, and the lambda it used to be
        // captured `el`, which is an allocation per element.
        foreach (var h in _clickHandlers) if (Matches(el, h.Compiled)) return true;
        return false;
    }

    /// <summary>
    /// A subtree the keyboard must not enter, because nothing in it can be seen.
    ///
    /// <para>The focus walk used to assert that "display:none subtrees are already absent from the
    /// render tree". <b>They are not</b> — <see cref="Diagnostics.CupriDoctor"/> depends on exactly
    /// the opposite, walking the tree for <c>display:none</c> nodes to tell "hidden on purpose" from
    /// "never drawn". So one half of the engine assumed what the other half relies on being false,
    /// and a hidden control was a Tab stop that ran its click handler on Enter (#195).</para>
    ///
    /// <para>The failure is quiet in the worst way: nothing is drawn, so someone tabbing through a
    /// form sees the focus ring vanish for one press and come back, with no way to know what holds
    /// it — and if they press Enter there, an invisible control runs.</para>
    ///
    /// <para><c>aria-hidden</c> is the sharpest of the three: the element is announced as absent to
    /// assistive technology and simultaneously operable from the keyboard, which is a contradiction
    /// rather than a gap.</para>
    ///
    /// <para><b>Not here, but next door: <c>visibility: hidden</c>.</b> It is implemented now, and
    /// paint and focus do agree — but it is asked in <c>Focusables</c> rather than here, because
    /// this method skips a whole SUBTREE and that property must not. A descendant may set
    /// <c>visibility: visible</c> and be plainly on screen; making it unreachable by keyboard would
    /// be a worse bug than the one this method fixes.</para>
    /// </summary>
    private static bool IsHiddenFromFocus(RenderNode n)
    {
        if (n.Style.Display == DisplayType.None) return true;
        if (n.Element is not { } el) return false;
        return el.HasAttribute("hidden")
            || string.Equals(el.GetAttribute("aria-hidden"), "true", StringComparison.OrdinalIgnoreCase);
    }

    // Focusable render nodes in DOM (pre-order) order; skips a matched node's subtree so a
    // control counts once, and skips a hidden one entirely (see IsHiddenFromFocus). When an
    // overlay is open its panel is a focus scope — Tab is trapped within it (a11y).
    //
    // Computed once per tree and shared — callers only read it. It used to be rebuilt on every
    // call, and a frame with keyboard focus calls it twice before anything is drawn (to publish
    // data-focus, and to place the ring): two walks of the document with a selector match per
    // registered click handler per element, on frames where nothing had changed. A controller UI
    // has focus on every frame it ever draws. What it depends on is the tree and the set of click
    // handlers; anything else that could change the answer restyles or rebuilds, replacing the root.
    private List<RenderNode>? _focusables;
    private RenderNode? _focusablesRoot, _focusScope;
    private int _focusablesHandlers;

    private bool FocusCacheCurrent =>
        _focusables is not null && ReferenceEquals(_focusablesRoot, _root) && _focusablesHandlers == _clickHandlers.Count;

    private List<RenderNode> Focusables()
    {
        if (FocusCacheCurrent) return _focusables!;
        var focusScope = FindFocusScope();
        var scope = focusScope ?? _root;
        var list = new List<RenderNode>();
        void Walk(RenderNode n)
        {
            if (IsHiddenFromFocus(n)) return;                 // the whole subtree, not just this node
            // `visibility: hidden` is the one that CANNOT skip a subtree: a descendant may set
            // `visibility: visible` and be on screen, and an on-screen control has to be reachable.
            // So it is asked of the candidate itself, where paint and focus give the same answer.
            if (n.Element is { } el && IsFocusable(el) && n.Style.Visible) { list.Add(n); return; }
            foreach (var c in n.Children) Walk(c);
        }
        foreach (var c in scope.Children) Walk(c);
        _focusables = list;
        _focusScope = focusScope;
        _focusablesRoot = _root;
        _focusablesHandlers = _clickHandlers.Count;
        return list;
    }

    // The top-most open overlay panel (marked data-focus-scope), or null when none is open.
    private RenderNode? FocusScope()
    {
        _ = Focusables();
        return _focusScope;
    }

    private RenderNode? FindFocusScope()
    {
        RenderNode? scope = null;
        void Walk(RenderNode n)
        {
            if (IsHiddenFromFocus(n)) return;
            if (n.Element?.HasAttribute("data-focus-scope") == true) scope = n; // last wins → topmost
            foreach (var c in n.Children) Walk(c);
        }
        Walk(_root);
        return scope;
    }

    // Keep keyboard focus consistent as overlays open/close: entering a scope focuses its first
    // control; leaving clears focus. Called after any state change that may open/close an overlay.
    private bool _overlayFocused;
    private void ReconcileScope()
    {
        var scoped = FocusScope() is not null;
        if (scoped != _overlayFocused) _kbIndex = scoped ? 0 : -1;
        _overlayFocused = scoped;
    }

    private RenderNode? CurrentFocusNode()
    {
        var f = Focusables();
        return _kbIndex >= 0 && _kbIndex < f.Count ? f[_kbIndex] : null;
    }

    private int IndexOfFocusable(RenderNode hit)
    {
        // The focusable ancestor of the hit node (or itself), matched against the current list.
        List<RenderNode>? f = null;
        // A hit inside a hidden subtree has no Tab index at all — the same predicate Focusables
        // uses, or a click-through on something invisible would set _kbIndex to a stop that the
        // list does not contain.
        for (var h = hit; h is not null; h = h.Parent) if (IsHiddenFromFocus(h)) return -1;
        for (var n = hit; n is not null; n = n.Parent)
            if (n.Element is { } el && IsFocusable(el))
            {
                f ??= Focusables();
                for (var i = 0; i < f.Count; i++) if (ReferenceEquals(f[i], n)) return i;
                // Focusable, but not a Tab stop: it sits inside another focusable (a switch in a
                // clickable row) and Focusables counts a control once, at the outermost. Keep
                // climbing to the one Tab actually stops on — so a click on the switch, or an AT
                // focusing it by path, continues the Tab order from its row rather than from the
                // top of the document.
            }
        return -1;
    }

    // Index of the focusable whose element is `el` (for syncing Tab order after a label click).
    private int FocusableIndexOf(IElement el)
    {
        var f = Focusables();
        for (var i = 0; i < f.Count; i++) if (ReferenceEquals(f[i].Element, el)) return i;
        return -1;
    }

    /// <summary>
    /// Tell the document a key was RELEASED. Optional, and the engine works without it — but a host
    /// that reports it gets materially better directional navigation, so every host should.
    ///
    /// <para>Without key-up the engine only ever sees presses, so "did the user mean these two
    /// together?" can only be guessed from how close together they arrived — which is what
    /// <see cref="DiagonalWindowSeconds"/> is, and why it needs tuning per person and keyboard. With
    /// key-up the question is not a guess at all: if the first key is still physically down when the
    /// second arrives, they were pressed together. That is true whether the gap was 20 ms or 300 ms,
    /// so the window stops mattering and the latency it costs can be skipped entirely.</para>
    ///
    /// <para>Set <see cref="ReportsKeyUp"/> once at startup to select the held-state path. Detecting
    /// it from the first release instead would be tidier to wire and wrong to use: no key has been
    /// released when the first arrow of a session is pressed, so the first corner would silently
    /// behave differently from every later one.</para>
    ///
    /// <para>Returns true when the release changed something the caller should repaint for. Hosts
    /// should also call <see cref="ReleaseAllKeys"/> when the window loses focus, or a key released
    /// while unfocused is remembered as held for ever.</para>
    /// </summary>
    public bool DispatchKeyUp(EditKey key)
    {
        var outer = _eventSource;
        _eventSource = TakeSource(Interaction.InputSource.Keyboard);
        try
        {
            return Outermost
                ? Observe(_eventSource, TakeInput(key + " up"), KeyboardNavigation,
                          () => DispatchKeyUpCore(key))
                : DispatchKeyUpCore(key);
        }
        finally { _eventSource = outer; }
    }

    private bool DispatchKeyUpCore(EditKey key)
    {
        if (Arrow(key) is not { } direction) return false;
        _heldNav.Remove(direction);
        if (_navOriginKey == direction) { _navOriginKey = null; _navOriginIndex = -1; }
        return false;   // a release moves nothing on its own
    }

    private readonly System.Collections.Concurrent.ConcurrentQueue<Action> _posted = new();

    /// <summary>
    /// Run <paramref name="work"/> on the thread that renders, at the start of the next frame. The
    /// ONLY member of this class safe to call from another thread.
    ///
    /// <para><b>A document is not thread-safe, and the ways it is unsafe are not obvious.</b>
    /// Dispatching input rebuilds the render tree — the whole tree, replaced — so a background
    /// thread calling <c>DispatchKey</c>, <c>MoveFocus</c> or a <see cref="Interaction.GamepadDriver"/>
    /// is swapping the tree out from under layout and paint. The failure is not an exception at the
    /// call site; it is sporadic corruption somewhere else, which is the expensive kind.</para>
    ///
    /// <para>This is the seam for anything that arrives on its own thread: a Linux evdev reader, a
    /// network message, a file watcher, a device that notifies. Post it, and it happens where every
    /// other input happens.</para>
    ///
    /// <code>
    /// // on the reader thread
    /// doc.Post(() => pad.Stick(x, y));
    /// </code>
    ///
    /// <para><b>Posting wakes a sleeping host.</b> A render-on-demand window draws only when something
    /// says it must, and the queue is drained inside a frame — so without this, posted work would wait
    /// for a frame that was itself waiting for a reason to happen, and an idle window would simply
    /// never receive it. A pending post is reported through <see cref="HasActiveAnimations"/> for
    /// hosts that poll, and <see cref="FrameRequested"/> wakes hosts whose render thread is parked.</para>
    ///
    /// <para>Queued work runs in the order it was posted, before the frame lays out — so anything it
    /// changes is visible in that same frame rather than the one after. An exception thrown by posted
    /// work propagates out of the frame rather than being swallowed: it is application code, and a
    /// silently dropped exception here would be invisible in a way the engine is already criticised
    /// for. Work posted to a document that never renders again never runs.</para>
    /// </summary>
    public void Post(Action work)
    {
        ArgumentNullException.ThrowIfNull(work);
        _posted.Enqueue(work);
        FrameRequested?.Invoke();
    }

    /// <summary>
    /// Raised when the document wants a frame that no input asked for, so a render-on-demand host
    /// can wake a parked render thread: after thread-safe work is queued by
    /// <see cref="Post(Action)"/>, when a remote image finishes loading, when a surface publishes a
    /// frame or is registered, and when a video's state changes. The handler may run on any thread
    /// and must only signal the host; document work still belongs in a posted action and runs at
    /// the start of a frame. It can be raised when nothing turns out to need drawing, and more
    /// than once for one frame.
    /// </summary>
    public event Action? FrameRequested;

    /// <summary>Run everything posted from other threads. First thing in a frame, so posted work is
    /// indistinguishable from input that arrived on this thread.</summary>
    private void DrainPosted()
    {
        while (_posted.TryDequeue(out var work)) work();
    }

    private Interaction.GamepadDriver? _gamepad;

    /// <summary>
    /// <b>The</b> controller for this document — one driver, shared by the host and by any input
    /// source of the application's own.
    ///
    /// <para>It has to be one. A driver holds the state that turns a continuous axis into discrete
    /// moves: which direction is currently held, and therefore whether the next sample is a new push
    /// or the same one still going. Two drivers hold that state twice, so a stick seen by both the
    /// host and an evdev reader moves the selection two squares per push — which is why an
    /// application with its own reader has had to switch one of them off.</para>
    ///
    /// <para>Shared, the duplicate collapses on its own: the second source reports the direction the
    /// first already claimed, and <see cref="Interaction.GamepadDriver.Stick"/> says so by returning
    /// false. Deadzone and corner policy come from this document, so every source agrees about those
    /// too rather than by convention.</para>
    ///
    /// <code>
    /// doc.Gamepad.PostStick(x, y);     // from your own reader, on any thread
    /// </code>
    /// </summary>
    public Interaction.GamepadDriver Gamepad => _gamepad ??= new Interaction.GamepadDriver(this);

    /// <summary>
    /// Which parts of the HOST's own controller handling drive this document. Everything, by default.
    ///
    /// <para>Narrow it when the application has an input source of its own — a Linux evdev reader, a
    /// proprietary HID device, a pad arriving over a network. The capabilities are independent
    /// because that is how such an application is actually shaped: it usually owns the STICKS,
    /// because it wants the raw axes for something else, and would still like the host's D-pad and
    /// buttons to work.</para>
    ///
    /// <code>
    /// doc.HostGamepadInput = HostGamepad.Dpad | HostGamepad.Buttons;   // my reader owns the sticks
    /// doc.HostGamepadInput = HostGamepad.None;                         // …and everything else too
    /// </code>
    ///
    /// <para>It narrows the HOST's pad, not the keyboard: arrow keys, Enter and Escape are unchanged,
    /// because a person at a keyboard is not the thing being arbitrated. Nor does it affect
    /// <see cref="Gamepad"/>, which is how the application's own source gets in.</para>
    /// </summary>
    public Interaction.HostGamepad HostGamepadInput { get; set; } = Interaction.HostGamepad.All;

    /// <summary>Whether the HOST's own controller handling drives navigation.</summary>
    [Obsolete("Use HostGamepadInput. The boolean cannot say 'the host keeps the D-pad, I take the " +
              "sticks', which is the shape an application with its own input source actually has — " +
              "so saying false and re-implementing the half it did not mean to take over was the " +
              "only option. false still means None and true still means All.")]
    public bool HostGamepadNavigation
    {
        get => HostGamepadInput != Interaction.HostGamepad.None;
        set => HostGamepadInput = value ? Interaction.HostGamepad.All : Interaction.HostGamepad.None;
    }

    /// <summary>
    /// A thumbstick reading from the HOST's own pad, −1..1 with y DOWN positive. Returns true when
    /// the selection moved. Safe to call every frame — the driver edge-detects.
    ///
    /// <para><b>For hosts.</b> It applies <see cref="HostGamepadInput"/> and attributes the event, so
    /// the policy lives here rather than being re-derived by four hosts that could come to disagree
    /// about it.</para>
    /// </summary>
    public bool DispatchGamepadStick(float x, float y)
    {
        if (HostGamepadInput.HasFlag(Interaction.HostGamepad.Stick))
        {
            _padStickDropped = false;
            return Gamepad.HostStick(x, y);
        }

        // EDGE-LIMITED exactly as the driver would be, rather than reported per sample: a host polls
        // the stick every frame, so a pad held over while the capability is off would file sixty
        // lines a second and bury everything else. One report per push is what an ACCEPTED stick
        // produces, and a rejected one should not be noisier than the thing it stands in for.
        var pushed = MathF.Abs(x) >= GamepadDeadzone || MathF.Abs(y) >= GamepadDeadzone;
        var edge = pushed && !_padStickDropped;
        _padStickDropped = pushed;
        return edge && RejectedPadInput($"stick {x:0.00},{y:0.00}");
    }

    private bool _padStickDropped;

    /// <summary>
    /// A host pad event that <see cref="HostGamepadInput"/> turned away — reported, then dropped.
    ///
    /// <para>Returning quietly was wrong, and wrong in the one way this diagnostic exists to prevent:
    /// it made "the host never delivered the event" and "the host delivered it and you told me to
    /// ignore it" the same silence. Reported from an integration whose own reader owns the controller,
    /// so EVERY host pad event takes this path and the log it was reading said nothing at all.</para>
    ///
    /// <para><see cref="Interaction.InputRoute.Ignore"/> is the honest route: the engine did not act
    /// and did not consume, so the host remains free to do something else with it.</para>
    /// </summary>
    private bool RejectedPadInput(string input)
    {
        if (InputObserved is not null)
        {
            _obsAction = Interaction.InputAction.Swallowed;
            _obsTarget = null;
            Raise(Interaction.InputSource.HostGamepad, input, Interaction.InputRoute.Ignore, handled: false);
        }
        // Nothing downstream ran, so nothing consumed these; left set they would attach themselves
        // to whatever event came next.
        _obsAttrib = null;
        _obsInput = null;
        return false;
    }

    /// <summary>
    /// A D-pad or face button from the HOST's own pad, as the <see cref="EditKey"/> it stands for.
    ///
    /// <para><b>For hosts</b>, and it decides two things a host should not: which capability the key
    /// belongs to — a direction is <see cref="Interaction.HostGamepad.Dpad"/>, anything else is
    /// <see cref="Interaction.HostGamepad.Buttons"/> — and that the event is a PAD event, which is
    /// what keeps <see cref="KeyboardNavigation"/> from applying to a controller.</para>
    /// </summary>
    public bool DispatchGamepadKey(EditKey key, bool down)
    {
        var capability = Arrow(key) is not null
            ? Interaction.HostGamepad.Dpad
            : Interaction.HostGamepad.Buttons;
        if (!HostGamepadInput.HasFlag(capability))
            return RejectedPadInput(down ? key.ToString() : key + " up");

        AttributeInputTo(Interaction.InputSource.HostGamepad);
        return down ? DispatchKey(null, key) : DispatchKeyUp(key);
    }

    /// <summary>A controller appeared. Hosts raise it; an application listens to decide whether its
    /// own fallback reader is needed — which previously meant parsing a diagnostic LOG, since the
    /// only way to know was <c>CUPRIFACE_KEY_DEBUG</c>.</summary>
    public event Action<Interaction.GamepadInfo>? GamepadConnected;

    /// <summary>A controller went away.</summary>
    public event Action<Interaction.GamepadInfo>? GamepadDisconnected;

    /// <summary>Called by a HOST when it opens a controller. Not for applications — an app that wants
    /// to announce its own device is announcing something this document cannot see.</summary>
    public void ReportGamepadConnected(Interaction.GamepadInfo pad) => GamepadConnected?.Invoke(pad);

    /// <inheritdoc cref="ReportGamepadConnected"/>
    public void ReportGamepadDisconnected(Interaction.GamepadInfo pad) => GamepadDisconnected?.Invoke(pad);

    // ---- input diagnostics -------------------------------------------------------------------------

    /// <summary>
    /// Every input event the engine was given, and what it made of it — source, what arrived, the
    /// action taken, the routing policy in force, and whether anything changed.
    ///
    /// <para><b>Why.</b> An integration owns one half of its input path and the engine owns the
    /// other, and a dispatch returns one bool across that seam. So "the host never found the pad",
    /// "the engine saw it and had no use for it" and "the engine ignored it because I told it to"
    /// are a single <c>false</c>, indistinguishable. Two integrations have now lost time to exactly
    /// that, one of them attributing a bug in its own evdev code to CupriFace.</para>
    ///
    /// <code>
    /// doc.InputObserved += o => Console.WriteLine(o);
    /// // HostGamepad Down -> Navigate "Library" handled
    /// // Keyboard Enter -> Swallowed route=Consume handled
    /// </code>
    ///
    /// <para>Raised SYNCHRONOUSLY on the dispatching thread, after the engine has finished with the
    /// event. It reports and cannot veto — an input filter is a different feature with different
    /// risks, and this one is safe to leave attached.</para>
    ///
    /// <para><b>What it covers:</b> keys (down and up), directional navigation, confirm/activate,
    /// clicks and the wheel. Pointer MOVES are deliberately excluded — at mouse rate they would bury
    /// everything else, and a stream nobody can read is not a diagnostic. An unobserved document
    /// pays one null check per event.</para>
    /// </summary>
    public event Action<Interaction.InputObservation>? InputObserved;

    // Set by GamepadDriver immediately before it calls in, so a pad's MoveFocus is not reported as
    // application code having called MoveFocus itself — which is the one distinction the whole
    // diagnostic exists to make. Consumed by the next outermost entry point.
    private Interaction.InputSource? _obsAttrib;
    private string? _obsInput;

    // The source of the event being dispatched RIGHT NOW. Set whether or not anything is observing,
    // because it decides routing as well as reporting: a pad's D-pad arrives as the key it stands
    // for, and a document that could not tell the two apart applied the KEYBOARD's policy to a
    // controller. Saved and restored rather than cleared, so a shortcut handler that dispatches a
    // key of its own cannot strand the outer event's source.
    private Interaction.InputSource _eventSource = Interaction.InputSource.Keyboard;

    private bool FromPad =>
        _eventSource is Interaction.InputSource.Gamepad or Interaction.InputSource.HostGamepad;
    private int _obsDepth;
    private Interaction.InputAction _obsAction;
    private string? _obsTarget;

    /// <summary>
    /// Attribute the NEXT dispatch to <paramref name="source"/> in <see cref="InputObserved"/>, with
    /// <paramref name="input"/> in place of the engine's own description of what arrived. Changes
    /// nothing about what happens. <b>For hosts</b> — an application has no use for it.
    ///
    /// <para>Every host delivers a controller's D-pad and face buttons as KEYS, because they stand
    /// for the same keys and an app that silences the host's pad must keep its keyboard. Correct, and
    /// it leaves a diagnostic unable to tell a player's keyboard from the pad in their hands, which is
    /// the first thing anyone bringing a controller up needs to know. This says which it was.</para>
    ///
    /// <para>Consumed by the next entry point, and ignored entirely when nothing is observing — so a
    /// host may call it unconditionally.</para>
    /// </summary>
    public void AttributeInputTo(Interaction.InputSource source, string? input = null)
    {
        _obsAttrib = source;
        _obsInput = input;
    }

    // The guard every instrumented path checks first. Nested entry points (a key that reaches
    // MoveFocus) see a depth above zero and only NOTE, so one event is one observation.
    private bool Observing => InputObserved is not null;

    // Clearing the attribution here as well is what stops it leaking: a host calls AttributeInputTo
    // unconditionally, so with nothing listening the value would sit there and be picked up by
    // whatever event came next after someone attached a listener.
    private bool Outermost
    {
        get
        {
            if (InputObserved is not null && _obsDepth == 0) return true;
            if (_obsDepth == 0) { _obsAttrib = null; _obsInput = null; }
            return false;
        }
    }

    private Interaction.InputSource TakeSource(Interaction.InputSource fallback)
    {
        var source = _obsAttrib ?? fallback;
        _obsAttrib = null;
        return source;
    }

    private string TakeInput(string fallback)
    {
        var input = _obsInput ?? fallback;
        _obsInput = null;
        return input;
    }

    // What the engine DID, recorded by the site that knows rather than guessed at from the outside.
    // First note wins: a keystroke that moved focus has navigated, whatever else follows.
    private void Note(Interaction.InputAction action, string? target = null)
    {
        if (!Observing || _obsAction != Interaction.InputAction.None) return;
        _obsAction = action;
        _obsTarget = target ?? FocusLabel();
    }

    private string? ControlName(RenderNode? node) =>
        node is { Element: { } el }
            ? Accessibility.AccessibilityTree.AccessibleName(node, el, el.GetAttribute("role") ?? "")
            : null;

    private string? FocusLabel() => ControlName(CurrentFocusNode());

    private void Raise(Interaction.InputSource source, string input, Interaction.InputRoute route, bool handled) =>
        InputObserved?.Invoke(new Interaction.InputObservation(
            source, input, _obsAction, route, handled, _obsTarget ?? FocusLabel()));

    private bool Observe(Interaction.InputSource source, string input, Interaction.InputRoute route, Func<bool> run)
    {
        _obsDepth++;
        _obsAction = Interaction.InputAction.None;
        _obsTarget = null;
        bool handled;
        try { handled = run(); }
        finally { _obsDepth--; }
        Raise(source, input, route, handled);
        return handled;
    }

    // A keystroke, which needs one thing the others do not: nothing INSIDE owns "text went into a
    // field", so it is named from the outside when nothing deeper claimed the event.
    private bool ObserveKey(string? text, EditKey key, KeyMods mods)
    {
        _obsDepth++;
        _obsAction = Interaction.InputAction.None;
        _obsTarget = null;
        bool handled;
        try { handled = Bump(DispatchKeyCore(text, key, mods)); }
        finally { _obsDepth--; }
        if (_obsAction == Interaction.InputAction.None && handled && text is { Length: > 0 })
            _obsAction = Interaction.InputAction.Text;
        Raise(_eventSource, TakeInput(Describe(text, key, mods)),
              FromPad ? Interaction.InputRoute.Navigate : KeyboardNavigation, handled);
        return handled;
    }

    // The ENUM's spelling, not NameOf's: that table is the one shortcuts are looked up in and is
    // lower-cased for matching, which reads as a typo in a log beside "HostGamepad" and "Navigate".
    private static string Describe(string? text, EditKey key, KeyMods mods)
    {
        var name = key != EditKey.None ? key.ToString() : text is { Length: > 0 } ? text : "None";
        return mods == KeyMods.None ? name : $"{mods}+{name}";
    }

    /// <summary>
    /// How far a thumbstick must travel from centre before it counts as pushed, 0..1. Default 0.5.
    ///
    /// <para><b>Set this per app, not per host.</b> It is a property of the hardware and of the game
    /// rather than of the platform: pads differ in how far they travel and how much they drift once
    /// worn, and a menu wants a larger deadzone than a cursor does. The host builds the driver — on
    /// Android the view owns it, because it is what receives the motion events — so an integrating
    /// developer could not otherwise reach it; setting it here, in <c>Configure</c> alongside
    /// <see cref="ArrowNavigation"/>, works on every host.</para>
    ///
    /// <para>Too low and a worn stick creeps the selection while nobody is touching it; too high and
    /// a deliberate push is ignored. Clamped to a sane range — 1.0 could never be reached on a
    /// circular gate, and 0 would make drift indistinguishable from input.</para>
    /// </summary>
    public float GamepadDeadzone
    {
        get => _gamepadDeadzone;
        set => _gamepadDeadzone = Math.Clamp(value, 0.05f, 0.95f);
    }
    private float _gamepadDeadzone = 0.5f;

    /// <summary>
    /// True when this host forwards key releases through <see cref="DispatchKeyUp"/>. Hosts set it
    /// once, at wire-up.
    ///
    /// <para>It selects how <see cref="DiagonalNavigation"/> decides that two arrows were pressed
    /// together. Set, the answer is whether the first key is still physically down — exact, and
    /// independent of how fast the two arrived, so no press is ever delayed. Unset, the engine has
    /// only arrival times to go on and falls back to holding each press for
    /// <see cref="DiagonalWindowSeconds"/>, which costs latency and needs tuning per keyboard.</para>
    /// </summary>
    public bool ReportsKeyUp { get; set; }

    /// <summary>Forget every held key. A host calls this when its window loses focus: the key-up for
    /// anything down at that moment is delivered to whoever has focus next, never to us, and a
    /// direction remembered as held for ever would make the next press read as a corner.</summary>
    public void ReleaseAllKeys()
    {
        _heldNav.Clear();
        _navOriginKey = null;
        _navOriginIndex = -1;
    }

    /// <summary>The keys CupriFace navigates or activates with — what
    /// <see cref="KeyboardNavigation"/> switches off. Not an exhaustive list of keys it reads: text
    /// editing, shortcuts and IME are a different question and are not navigation.</summary>
    private static bool IsNavigationKey(EditKey key) => key is
        EditKey.Tab or EditKey.ShiftTab or EditKey.Escape or EditKey.Enter or EditKey.Space
        or EditKey.Up or EditKey.Down or EditKey.Left or EditKey.Right;

    private static NavigationDirection? WasdDirection(char c) => char.ToLowerInvariant(c) switch
    {
        'w' => NavigationDirection.Up,
        'a' => NavigationDirection.Left,
        's' => NavigationDirection.Down,
        'd' => NavigationDirection.Right,
        _ => null,
    };

    private static NavigationDirection? Arrow(EditKey key) => key switch
    {
        EditKey.Up => NavigationDirection.Up,
        EditKey.Down => NavigationDirection.Down,
        EditKey.Left => NavigationDirection.Left,
        EditKey.Right => NavigationDirection.Right,
        _ => null,
    };

    /// <summary>
    /// Let the ARROW KEYS navigate by geometry, the way a D-pad does. <b>Off by default.</b>
    ///
    /// <para>Off is the right default for an ordinary application, and deliberately so: arrow keys
    /// are expected to move a caret, scroll a view, and step through a radio group or a list, and a
    /// general-purpose UI that quietly repurposed them would be fighting every habit its users
    /// already have. <c>Tab</c> is what moves focus there, and it stays that way whatever this is
    /// set to.</para>
    ///
    /// <para>On is the right setting for a GAME, or anything else driven from a sofa: the arrows
    /// become a keyboard D-pad, so a controller and a keyboard navigate the same panel the same way
    /// and one layout serves both. It also makes a controller UI developable without a controller.</para>
    ///
    /// <para><b>Turning it on takes nothing away.</b> Every arrow that was already spoken for stays
    /// spoken for, because each of those is decided before this one is reached: a focused text field
    /// moves its caret, a slider nudges its value, a radio group follows the ARIA pattern, a date
    /// picker takes the arrows for day navigation, a tree expands and collapses, and a reorder grip
    /// moves its row. The only thing that changes is what an arrow does when the answer would
    /// otherwise have been "move to the next focusable in document order" — which, on anything laid
    /// out in two dimensions, is the case where document order is the wrong answer.</para>
    ///
    /// <para>Settable rather than a constructor argument, because an app may well want it on for a
    /// game board and off for the settings screen behind it.</para>
    /// </summary>
    /// <summary>
    /// How the ARROW KEYS move focus: <see cref="NavigationMode.Sequential"/> (the default, document
    /// order — Tab by another name), <see cref="NavigationMode.Spatial"/> (a D-pad: the nearest
    /// control in that direction), or <see cref="NavigationMode.Disabled"/>.
    ///
    /// <para><b>Disabled is why this is an enum.</b> It replaces a boolean that had three meaningful
    /// states and could express two: <c>ArrowNavigation = false</c> read as "arrows off" and meant
    /// "arrows move in document order". An application that drove focus itself therefore found the
    /// engine still moving the selection underneath it, and worked around it by registering key
    /// handlers that did nothing — which is a sentence that should never have been true of an API.</para>
    ///
    /// <para>Spatial is the right setting for a game and the wrong one for an ordinary application,
    /// where arrows are expected to move a caret and step through a radio group. Whichever is chosen,
    /// <c>Tab</c> is unaffected, and so is arrow behaviour that belongs to a CONTROL rather than to
    /// navigation — a slider still nudges, a radio group still follows the ARIA pattern, a date
    /// picker still takes the arrows for its grid.</para>
    /// </summary>
    public NavigationMode ArrowKeyNavigation { get; set; } = NavigationMode.Sequential;

    /// <summary>
    /// Whether the keyboard navigates at all: <c>Tab</c>, the arrows, <c>Enter</c>/<c>Space</c> to
    /// activate, and <c>Escape</c> to dismiss. <see cref="InputRoute.Navigate"/> by default.
    ///
    /// <para>Set it to <see cref="InputRoute.Consume"/> when the application decides what is selected
    /// and wants the engine to keep its hands off — the keys are reported as handled, so the host
    /// does not apply its own fallback either. <see cref="InputRoute.Ignore"/> is the same refusal
    /// without that claim, leaving the host free to act.</para>
    ///
    /// <para><b>By default, only while no text field has focus.</b> Opting into
    /// <see cref="TextInputNavigationMode.NavigateAtBoundary"/> also applies this route when an
    /// arrow would leave a text field. Typing is not navigation: inside a field the
    /// arrows move a caret, Enter submits and Tab leaves, and an application saying "I navigate, not
    /// you" is not asking for its text boxes to stop working.</para>
    ///
    /// <para>This exists because there was no way to say it. An integration that drove its own focus
    /// had to register no-op handlers on eight keys — left, right, up, down, tab, enter, space,
    /// escape — to stop the engine acting, which is a workaround the engine should have made
    /// unnecessary.</para>
    /// </summary>
    public InputRoute KeyboardNavigation { get; set; } = InputRoute.Navigate;

    /// <summary>Spatial arrow navigation, as a boolean.</summary>
    [Obsolete("Use ArrowKeyNavigation. The boolean cannot say 'off': false means Sequential, not " +
              "Disabled, which is the state an application driving its own focus actually wants.")]
    public bool ArrowNavigation
    {
        get => ArrowKeyNavigation == NavigationMode.Spatial;
        set => ArrowKeyNavigation = value ? NavigationMode.Spatial : NavigationMode.Sequential;
    }

    /// <summary>
    /// Treat two arrows pressed TOGETHER as one move to the corner. Off by default, and only has any
    /// effect while <see cref="ArrowNavigation"/> is on.
    ///
    /// <para>Without it, pressing Right and Down together is two separate moves, and <b>where you
    /// end up depends on which key the hardware happened to report first</b> — right-then-down and
    /// down-then-right land on different controls, and neither is the one diagonally adjacent. With
    /// it on, the two presses combine into a single <see cref="NavigationDirection.DownRight"/>,
    /// which is both what the user meant and the same answer whichever key won the race.</para>
    ///
    /// <para><b>The cost is latency, and it is unavoidable:</b> to know whether a second key is
    /// coming, the first one has to wait. Every arrow press is therefore held for up to
    /// <see cref="DiagonalWindowSeconds"/> before it moves anything. That is why this is off by
    /// default — a UI that never wants diagonals should not pay for them.</para>
    ///
    /// <para><b>It needs a host that calls <see cref="Animate"/>.</b> The held press is released on a
    /// clock, the same way a masked field re-masks itself. BOTH
    /// <see cref="HasActiveAnimations"/> and <see cref="HasActiveTransitions"/> report true while one
    /// is waiting, and both are load-bearing: hosts poll the first to decide whether to produce a
    /// frame at all, and the second to decide whether to call <c>Animate</c> within it. A flag on
    /// only the second is invisible — the host never wakes, so the press is never released, and it
    /// sits there until the NEXT press merges with it however much later that comes. A test must
    /// call <c>Animate</c> itself, exactly as it must after a fling.</para>
    /// </summary>
    public bool DiagonalNavigation { get; set; }

    /// <summary>
    /// Let <b>W A S D</b> navigate, the way the arrow keys do under
    /// <see cref="ArrowNavigation"/>. Off by default.
    ///
    /// <para>This exists because of Steam, not because of keyboards. Steam Input maps a thumbstick to
    /// WASD for games with no controller support, so on a Steam Deck or through the Steam overlay a
    /// stick push can arrive as the letter "w" and nothing else — no gamepad, no axis, just text. An
    /// app that wants a pad to work in that configuration has no other way to see it.</para>
    ///
    /// <para><b>Only while no text field has focus</b>, which is the same guard the arrows use — so
    /// typing "sword" into a search box types it rather than steering. That is also why this is
    /// opt-in: in an application with any text entry at all, silently stealing four letters would be
    /// indefensible.</para>
    ///
    /// <para>No corner moves here, deliberately. <see cref="DiagonalNavigation"/> decides a pair from
    /// keys being held, and a letter arriving as text has no release to hold — a diagonal push mapped
    /// to WASD arrives as "w" and "d" repeating against each other, which no amount of coalescing
    /// turns back into one intent.</para>
    /// </summary>
    public bool WasdNavigation { get; set; }


    /// <summary>
    /// How long a directional press waits for a partner on the other axis, in seconds. Default 0.08.
    /// Only consulted while <see cref="DiagonalNavigation"/> is on, and it is the exact latency that
    /// flag adds to every arrow press.
    ///
    /// <para><b>This is the one number to turn when corners "do not work".</b> Two keys a hand meant
    /// to press together are not simultaneous — the skew is routinely 50–100 ms, and varies by
    /// person, keyboard and how the two keys sit under the fingers. Too short and deliberate pairs
    /// are read as two moves, which looks exactly like the feature being broken; too long and every
    /// single press feels sluggish. 0.08 is a compromise, not a constant of nature: an app that
    /// knows its users should tune it, and one that cannot should consider leaving diagonals off.
    /// </para>
    /// </summary>
    public double DiagonalWindowSeconds { get; set; } = 0.08;

    /// <summary>
    /// Move keyboard focus to the nearest control in a DIRECTION — a D-pad, a thumbstick, or the
    /// arrow keys on a page that is laid out as a grid rather than as a form.
    ///
    /// <para>Tab order cannot answer this. It is one-dimensional and follows the document, so on a
    /// panel of buttons in two columns "down" and "next" are different controls, and only one of them
    /// is what the user pointed the stick at. Every controller-driven CupriFace app so far has
    /// written this itself, reading geometry back out of the accessibility tree because the engine
    /// offered nothing else.</para>
    ///
    /// <para>Returns false when nothing lies that way, and deliberately does NOT wrap: a stick held
    /// right should stop at the right-hand edge rather than reappear on the left. Tab wraps because a
    /// form is a loop; a grid is not.</para>
    ///
    /// <para>With no focus yet, the first press focuses the control nearest the corner the user is
    /// travelling FROM — pressing Down lands on the topmost control, not on whatever happens to be
    /// first in the markup.</para>
    /// </summary>
    public bool MoveFocus(NavigationDirection direction) =>
        Outermost
            ? Observe(TakeSource(Interaction.InputSource.Application), TakeInput(direction.ToString()),
                      Interaction.InputRoute.Navigate, () => MoveFocusCore(direction))
            : MoveFocusCore(direction);

    private bool MoveFocusCore(NavigationDirection direction)
    {
        // This navigates by WHERE CONTROLS ARE, so it is a geometry entry point like hit-testing, and
        // needs the same guard: a focus change rebuilds the tree, so a second press arriving before
        // the next frame would score against boxes that are all zero — nothing would be "in
        // direction", and the press would be silently swallowed.
        EnsureLaidOut();
        var f = Focusables();
        if (f.Count == 0) return false;

        var index = _kbIndex >= 0 && _kbIndex < f.Count
            ? BestInDirection(f, _kbIndex, direction)
            : EntryPoint(f, direction);
        if (index < 0) return false;

        _kbIndex = index;
        _focusVisible = true;
        var el = f[_kbIndex].Element;
        UpdateFocus(el?.GetAttribute("role") is "textbox" or "spinbutton" ? el : null);
        ScrollFocusIntoView(f[_kbIndex]);
        Rebuild();
        Note(Interaction.InputAction.Navigate, ControlName(f[_kbIndex]));
        return true;
    }

    /// <summary>
    /// The best candidate in <paramref name="direction"/> from the focused control, or -1.
    ///
    /// <para><b>Three tests, in order, and the order is what makes it feel right.</b></para>
    ///
    /// <para><b>1. A 45-degree cone.</b> A candidate counts as "up" only if it is more above than it
    /// is beside — <c>|dx| &lt;= -dy</c>. Without it, the nearest thing to almost any control is its
    /// immediate neighbour on the same row, and every direction walks the row.</para>
    ///
    /// <para><b>2. The beam.</b> A candidate whose horizontal span OVERLAPS the focused control's
    /// wins over one that does not, before distance is considered at all. This is the rule that keeps
    /// a column a column: pressing Down in the left column goes to the next button down that column
    /// even when a button in the right column is slightly nearer. Scoring on raw distance alone
    /// produces a selection that wanders diagonally across a grid, which is the usual way this is got
    /// wrong.</para>
    ///
    /// <para><b>3. Then distance</b> — along the travel axis first, across it second, and finally
    /// document order so that a genuine tie is resolved the same way every time rather than by
    /// whichever node the walk happened to reach first.</para>
    /// </summary>
    private static int BestInDirection(List<RenderNode> f, int from, NavigationDirection direction)
    {
        var current = Box(f[from]);
        var best = -1;
        var bestScore = (Beam: int.MaxValue, Primary: float.MaxValue, Secondary: float.MaxValue);

        for (var i = 0; i < f.Count; i++)
        {
            if (i == from) continue;
            var candidate = Box(f[i]);
            if (!IsInDirection(current, candidate, direction)) continue;

            var score = Score(current, candidate, direction);
            if (score.Beam < bestScore.Beam
                || (score.Beam == bestScore.Beam && score.Primary < bestScore.Primary)
                || (score.Beam == bestScore.Beam && score.Primary == bestScore.Primary
                    && score.Secondary < bestScore.Secondary))
            {
                best = i;
                bestScore = score;
            }
        }
        return best;
    }

    /// <summary>Where focus lands on the first directional press, with nothing focused yet: the
    /// control furthest back along the direction of travel, so Down starts at the top and Right starts
    /// at the left. Falling back to index 0 would start wherever the markup happens to begin, which on
    /// a grid is rarely where the user is looking.</summary>
    private static int EntryPoint(List<RenderNode> f, NavigationDirection direction)
    {
        var best = 0;
        var bestEdge = float.MaxValue;
        for (var i = 0; i < f.Count; i++)
        {
            var b = Box(f[i]);
            // A diagonal enters from a CORNER, so both axes count; an orthogonal uses one edge.
            var edge = direction switch
            {
                NavigationDirection.Down => b.Y,
                NavigationDirection.Up => -(b.Y + b.H),
                NavigationDirection.Right => b.X,
                NavigationDirection.Left => -(b.X + b.W),
                NavigationDirection.DownRight => b.X + b.Y,
                NavigationDirection.DownLeft => -(b.X + b.W) + b.Y,
                NavigationDirection.UpRight => b.X - (b.Y + b.H),
                _ => -(b.X + b.W) - (b.Y + b.H),                  // UpLeft
            };
            if (edge < bestEdge) { bestEdge = edge; best = i; }
        }
        return best;
    }

    private static (float X, float Y, float W, float H) Box(RenderNode n) => HitTesting.AbsoluteBox(n);

    private static bool IsInDirection((float X, float Y, float W, float H) a,
                                      (float X, float Y, float W, float H) b,
                                      NavigationDirection direction)
    {
        var dx = (b.X + b.W / 2f) - (a.X + a.W / 2f);
        var dy = (b.Y + b.H / 2f) - (a.Y + a.H / 2f);
        return direction switch
        {
            // Orthogonal: a 45-degree cone. Without it the nearest thing to almost any control is
            // its neighbour on the same row, and every direction walks the row.
            NavigationDirection.Up => dy < 0 && MathF.Abs(dx) <= -dy,
            NavigationDirection.Down => dy > 0 && MathF.Abs(dx) <= dy,
            NavigationDirection.Left => dx < 0 && MathF.Abs(dy) <= -dx,
            NavigationDirection.Right => dx > 0 && MathF.Abs(dy) <= dx,
            // Diagonal: the whole quadrant. "Down-right" names a corner rather than a lane, so a
            // cone centred on the 45-degree line would reject most of what the user is aiming at —
            // a box 140 right and 110 down sits at 38 degrees and would miss a +/-22.5 cone.
            NavigationDirection.UpLeft => dx < 0 && dy < 0,
            NavigationDirection.UpRight => dx > 0 && dy < 0,
            NavigationDirection.DownLeft => dx < 0 && dy > 0,
            NavigationDirection.DownRight => dx > 0 && dy > 0,
            _ => false,
        };
    }

    private static (int Beam, float Primary, float Secondary) Score(
        (float X, float Y, float W, float H) a, (float X, float Y, float W, float H) b,
        NavigationDirection direction)
    {
        var dx = MathF.Abs((b.X + b.W / 2f) - (a.X + a.W / 2f));
        var dy = MathF.Abs((b.Y + b.H / 2f) - (a.Y + a.H / 2f));

        // A diagonal has no column or row to stay in, so the beam rule has nothing to say about it
        // and applying it anyway would prefer whatever happened to share an edge over what the user
        // was pointing at. Straight-line distance is the whole of it.
        if (direction.IsDiagonal()) return (0, dx * dx + dy * dy, 0);

        var horizontal = direction is NavigationDirection.Left or NavigationDirection.Right;
        // The beam is the focused control's extent ACROSS the direction of travel, swept forwards.
        // Anything it touches is "in this column" (or row) and is preferred outright.
        var inBeam = horizontal
            ? Overlaps(a.Y, a.Y + a.H, b.Y, b.Y + b.H)
            : Overlaps(a.X, a.X + a.W, b.X, b.X + b.W);
        return (inBeam ? 0 : 1,
                horizontal ? dx : dy,
                horizontal ? dy : dx);
    }

    private static bool Overlaps(float a1, float a2, float b1, float b2) => a1 < b2 && b1 < a2;

    /// <summary>Move keyboard focus to the next (dir=+1) or previous (dir=-1) control, wrapping.</summary>
    private bool MoveFocus(int dir)
    {
        var f = Focusables();
        if (f.Count == 0) return false;
        _kbIndex = _kbIndex < 0 || _kbIndex >= f.Count
            ? (dir > 0 ? 0 : f.Count - 1)
            : (_kbIndex + dir + f.Count) % f.Count;
        _focusVisible = true;
        // If the newly focused control is a text field, start editing it; otherwise blur text.
        var el = f[_kbIndex].Element;
        UpdateFocus(el?.GetAttribute("role") is "textbox" or "spinbutton" ? el : null);
        ScrollFocusIntoView(f[_kbIndex]);
        Rebuild();
        return true;
    }

    // Activate the keyboard-focused control (Enter/Space) as if clicked at its centre.
    /// <summary>
    /// Activate whatever currently has keyboard focus — the same thing Enter or Space does, reached
    /// without going through the keyboard at all.
    ///
    /// <para>That distinction is the whole point of it being public. A controller's confirm used to
    /// be dispatched AS an Enter key, which was tidy until <see cref="KeyboardNavigation"/> existed:
    /// an application that had said "I navigate, not you" then found its own
    /// <see cref="Interaction.GamepadDriver.Confirm"/> swallowed by its own setting, because the
    /// engine could not tell the controller from the keyboard it was borrowing. Moving the selection
    /// never broke, since that calls <see cref="MoveFocus(Interaction.NavigationDirection)"/>
    /// directly — which is exactly the asymmetry that identified the bug.</para>
    /// </summary>
    public bool Activate() =>
        Outermost
            ? Observe(TakeSource(Interaction.InputSource.Application), TakeInput("Confirm"),
                      Interaction.InputRoute.Navigate, ActivateFocused)
            : ActivateFocused();

    private bool ActivateFocused()
    {
        var f = Focusables();
        if (_kbIndex < 0 || _kbIndex >= f.Count) return false;
        var (bx, by, bw, bh) = HitTesting.AbsoluteBox(f[_kbIndex]);
        var label = Observing ? ControlName(f[_kbIndex]) : null;
        var handled = ActivateFrom(f[_kbIndex], bx + bw / 2, by + bh / 2);
        if (handled) { RebuildAfterInput(); ReconcileScope(); Note(Interaction.InputAction.Activate, label); }
        return handled;
    }

    // Arrow-key nav within a group: radios move+select among their group; everything else
    // (menu items, list options, general) moves focus to the previous/next focusable. Sliders
    // are handled separately (they nudge their value) before this is called.
    private bool ArrowMove(int dir, NavigationDirection nav)
    {
        if (CurrentFocusNode() is { } cur && cur.Element?.GetAttribute("role") == "radio")
            return RadioArrow(cur, dir);
        // The one place where the answer would otherwise be "the next focusable in document order",
        // which is the answer ArrowNavigation exists to replace. Up and Left are both dir = -1, so
        // the axis has to be passed in: document order has no axes.
        // Disabled stops NAVIGATION, not the control-level arrow behaviour above: a radio group is
        // part of its control, as a slider's nudge is, and both are decided before this.
        // A PAD navigates by geometry, always. ArrowKeyNavigation is a statement about the arrow
        // KEYS — whether repurposing them would fight the habits a user arrived with — and a
        // controller has no such habit to fight: there is nothing else for a D-pad to mean. Left to
        // the keyboard's setting, a host D-pad moved in DOCUMENT ORDER by default while the stick
        // beside it moved by geometry, which is the same pad disagreeing with itself.
        if (FromPad) return Directional(nav);

        if (ArrowKeyNavigation == NavigationMode.Disabled) { Note(Interaction.InputAction.Swallowed); return false; }
        if (ArrowKeyNavigation == NavigationMode.Sequential) return MoveFocus(dir);
        return Directional(nav);
    }

    // Spatial navigation, with corners if they are on. Shared so a pad and the arrow keys cannot
    // drift apart on the one thing they genuinely do identically.
    private bool Directional(NavigationDirection nav)
    {
        if (!DiagonalNavigation) return MoveFocus(nav);
        return ReportsKeyUp ? HeldDirectional(nav) : QueueDirectional(nav);
    }

    /// <summary>
    /// Directional navigation for a host that reports key-up — no waiting, and no window.
    ///
    /// <para>The press moves IMMEDIATELY, so ordinary navigation costs nothing. What makes corners
    /// work is the second press: if the key that caused the previous move is <b>still physically
    /// down</b>, the two were pressed together, and the move is re-scored as a corner FROM WHERE THE
    /// FIRST ONE STARTED rather than compounded onto its result. That is the whole difference
    /// key-up makes — "together" becomes a fact about the keyboard instead of a guess about
    /// timing, so it holds whether the gap was 20 ms or 300 ms.</para>
    ///
    /// <para>Two presses that are genuinely separate are unaffected, because the first key has been
    /// released by then and there is nothing to combine with.</para>
    /// </summary>
    private bool HeldDirectional(NavigationDirection nav)
    {
        var held = _heldNav.Count > 0 && _navOriginKey is { } origin
            && _heldNav.Contains(origin) && origin.CombinesWith(nav)
            && _navOriginIndex >= 0;
        _heldNav.Add(nav);

        if (held && NavigationDirections.Combine(_navOriginKey!.Value, nav) is { } corner)
        {
            _kbIndex = _navOriginIndex;          // back to where the pair began…
            var moved = MoveFocus(corner);       // …and one move, to the corner
            _navOriginKey = null;                // a corner is final: a third press starts afresh
            _navOriginIndex = -1;
            return moved;
        }

        var from = _kbIndex;
        var ok = MoveFocus(nav);
        if (ok) { _navOriginIndex = from; _navOriginKey = nav; }
        return ok;
    }

    /// <summary>
    /// Hold a directional press briefly, in case its partner on the other axis is on the way.
    ///
    /// <para>Three cases. A press with nothing waiting starts the window. A press on the OTHER axis
    /// combines with the one waiting and moves once, to the corner — this is the whole point, and it
    /// gives the same answer whichever key the hardware reported first. A press on the SAME axis
    /// means the first one was a move in its own right, so it is released now and this one starts a
    /// fresh window.</para>
    ///
    /// <para>Returns true in every case: nothing has moved yet when a window opens, but the press was
    /// consumed, and saying so is what keeps a render-on-demand host awake to tick the deadline.</para>
    /// </summary>
    private bool QueueDirectional(NavigationDirection nav)
    {
        if (_pendingNav is not { } waiting) return HoldDirectional(nav);
        ClearPendingNav();
        if (NavigationDirections.Combine(waiting, nav) is { } corner) return MoveFocus(corner);
        MoveFocus(waiting);                  // same axis: two real presses, in order
        return HoldDirectional(nav);
    }

    private bool HoldDirectional(NavigationDirection nav)
    {
        _pendingNav = nav;
        _pendingNavAt = double.NaN;          // stamped on the first Animate, as the mask peek is
        return true;
    }

    private void ClearPendingNav() { _pendingNav = null; _pendingNavAt = double.NaN; }

    /// <summary>Release a held directional press once its window has passed with no partner. Called
    /// from <see cref="Animate"/>; true when focus actually moved.</summary>
    private bool StepPendingNav(double timeSeconds)
    {
        if (_pendingNav is not { } waiting) return false;
        if (double.IsNaN(_pendingNavAt)) { _pendingNavAt = timeSeconds; return false; }
        if (timeSeconds - _pendingNavAt < DiagonalWindowSeconds) return false;
        ClearPendingNav();
        return MoveFocus(waiting);
    }

    // Move to the previous/next radio in the same group and select it (ARIA radio pattern).
    private bool RadioArrow(RenderNode cur, int dir)
    {
        var group = cur.Element!.GetAttribute("data-bind-group");
        var f = Focusables();
        var radios = f.Where(n => n.Element?.GetAttribute("role") == "radio"
                                  && n.Element.GetAttribute("data-bind-group") == group).ToList();
        if (radios.Count < 2) return false;
        var pos = radios.FindIndex(n => ReferenceEquals(n, cur));
        var next = radios[(pos + dir + radios.Count) % radios.Count];
        _kbIndex = f.FindIndex(n => ReferenceEquals(n, next));
        _focusVisible = true;
        ScrollFocusIntoView(next);
        var ok = group is { Length: > 0 } && _model is not null
            && BindingEngine.TrySet(_model, group, next.Element!.GetAttribute("value"));
        RebuildAfterInput();
        return ok;
    }

    // Arrow-nudge a focused slider by its step (or 1/20th of range), clamped to min/max.
    private bool NudgeSlider(RenderNode node, int dir)
    {
        var el = node.Element!;
        // The video seek bar: arrows scrub the PLAYER — 5 s steps, the players' convention.
        if (SeekPlayerOf(el) is { } seekPlayer)
        {
            seekPlayer.Position = Math.Clamp(seekPlayer.Position + dir * 5, 0, Math.Max(seekPlayer.Duration, 0));
            _focusVisible = true;
            Rebuild();
            return true;
        }
        if (VolumePlayerOf(el) is { } volumePlayer)
        {
            volumePlayer.Volume = Math.Clamp(volumePlayer.Volume + dir * 0.05, 0, 1);
            NotifyVideoPlaybackStateFor(volumePlayer);
            _focusVisible = true;
            Rebuild();
            return true;
        }
        if (el.GetAttribute("data-bind-value") is not { Length: > 0 } path || _model is null) return false;
        var min = double.TryParse(el.GetAttribute("min"), out var mn) ? mn : 0;
        var max = double.TryParse(el.GetAttribute("max"), out var mx) ? mx : 100;
        var step = double.TryParse(el.GetAttribute("step"), out var s) && s > 0 ? s : Math.Max(1, (max - min) / 20);
        var cur = BindingEngine.Resolve(_model, path) is { } v && double.TryParse(v.ToString(), out var d) ? d : min;
        var next = Math.Clamp(cur + dir * step, min, max);
        var text = next == Math.Floor(next) ? ((long)next).ToString() : next.ToString();
        _focusVisible = true;
        var ok = BindingEngine.TrySet(_model, path, text);
        RebuildAfterInput();
        return ok;
    }

    // Escape: close the top-most open overlay if any; otherwise blur a focused text field.
    private bool HandleEscape(KeyMods mods)
    {
        RenderNode? target = null;
        void Walk(RenderNode n)
        {
            if (n.Element?.GetAttribute("data-bind-open") is { Length: > 0 } p
                && _model is not null && BindingEngine.Resolve(_model, p) as bool? == true) target = n;
            foreach (var c in n.Children) Walk(c);
        }
        Walk(_root);
        if (target?.Element?.GetAttribute("data-bind-open") is { Length: > 0 } path && _model is not null)
        {
            BindingEngine.TrySet(_model, path, false);
            _overlayFocused = false; _kbIndex = -1;
            Rebuild();
            return true;
        }
        // No overlay to dismiss: Escape ends video fullscreen (element AND window, like the web).
        if (_fullscreenVideo is not null)
        {
            _fullscreenVideo = null;
            WindowCommandRequested?.Invoke(Interaction.WindowCommand.ExitFullscreen);
            Rebuild();
            return true;
        }
        // An app-registered Escape shortcut sits here: below everything the engine dismisses itself (the
        // context menu above, an open overlay and video fullscreen already returned), and above the plain
        // blur — because "cancel this edit" is wanted precisely while the field still has focus, which is
        // the one case the general plain-key rule (_focusKey is null) would have refused (#88).
        if (_shortcuts.TryGetValue(ShortcutKey(mods, "escape"), out var esc)) { esc(); RebuildAfterInput(); ReconcileScope(); return true; }

        if (_focusKey is not null) { UpdateFocus(null); Rebuild(); return true; }
        return false;
    }

    // The option rows of the focused field's listbox (a data-listbox field, e.g. the combobox), for
    // keyboard nav; null if the focused field isn't a listbox.
    private List<IElement>? FocusedListbox()
    {
        if (_dom is null || _focusKey is null) return null;
        var input = _dom.QuerySelector($"[data-bind-value=\"{_focusKey}\"]");
        if (input is null || !input.HasAttribute("data-listbox") || input.ParentElement is not { } container) return null;
        var opts = new List<IElement>();
        foreach (var o in container.QuerySelectorAll("[role=\"option\"][data-set-value]")) opts.Add(o);
        return opts;
    }

    // An open [data-gridnav] overlay (the date picker's day grid) + its option cells and column count,
    // for arrow-key 2D navigation; null if none is open.
    private (List<IElement> Cells, int Cols)? FocusedGrid()
    {
        if (_dom is null || _dom.QuerySelector("[data-gridnav]") is not { } grid) return null;
        var cols = int.TryParse(grid.GetAttribute("data-gridnav"), out var c) ? Math.Max(1, c) : 7;
        var cells = new List<IElement>();
        foreach (var cell in grid.QuerySelectorAll("[data-set-value]")) cells.Add(cell);
        return cells.Count > 0 ? (cells, cols) : null;
    }

    private static int GridSelectedIndex(List<IElement> cells)
    {
        for (var i = 0; i < cells.Count; i++) if (cells[i].ClassList.Contains("selected")) return i;
        return 0;
    }

    private bool MoveGrid((List<IElement> Cells, int Cols) g, int delta)
    {
        _gridHi = Math.Clamp(_gridHi + delta, 0, g.Cells.Count - 1); // clamp keeps it within the shown month
        foreach (var cell in g.Cells) cell.RemoveAttribute("data-highlight");
        g.Cells[_gridHi].SetAttribute("data-highlight", "");
        ReStyle();
        return true;
    }

    private bool ActivateGrid((List<IElement> Cells, int Cols) g)
    {
        if (_gridHi < 0 || _gridHi >= g.Cells.Count || _model is null) return false;
        var cell = g.Cells[_gridHi];
        if (cell.GetAttribute("data-set-path") is not { Length: > 0 } path) return false;
        BindingEngine.TrySet(_model, path, cell.GetAttribute("data-set-value") ?? "");
        for (var e = cell; e is not null; e = e.ParentElement) // close the overlay (set its bound open=false)
            if (e.GetAttribute("data-bind-open") is { Length: > 0 } op) { BindingEngine.TrySet(_model, op, "false"); break; }
        _gridHi = -1;
        Rebuild();
        return true;
    }

    private bool UpdateFocus(IElement? field)
    {
        var key = field?.GetAttribute("data-bind-value") ?? field?.GetAttribute("id");
        if (key == _focusKey) return false;
        if (HasComposition) CommitCompositionCore(null); // focus is leaving: the preedit commits
        CommitBuffer(); // blur the previous field: validate + commit (or revert) its edit buffer
        _focusKey = key;
        _focusNumeric = field?.HasAttribute("data-numeric") == true;
        _focusMultiline = field?.HasAttribute("data-multiline") == true;
        _focusMask = field?.HasAttribute("data-mask") == true;
        _focusSubmitOnEnter = field?.HasAttribute("data-submit-on-enter") == true;
        _focusTagList = field?.GetAttribute("data-tag-list");
        // The same vocabulary the web platform uses, so one authored attribute drives Android's
        // EditorInfo and the web host's inputmode/enterkeyhint alike.
        _focusInputMode = field?.GetAttribute("inputmode") ?? "";
        _focusEnterHint = field?.GetAttribute("enterkeyhint") ?? "";
        _focusPlaceholder = field?.GetAttribute("placeholder") ?? "";
        _maskRevealPos = -1; _maskRevealStart = double.NaN; // the last-typed peek is per-field
        _focusMin = double.TryParse(field?.GetAttribute("data-min"), out var mn) ? mn : null;
        _focusMax = double.TryParse(field?.GetAttribute("data-max"), out var mx) ? mx : null;
        _focusRequired = field?.HasAttribute("required") == true;
        _focusPattern = field?.GetAttribute("pattern");
        _focusMinLen = int.TryParse(field?.GetAttribute("minlength"), out var mlen) ? mlen : null;
        _editBuffer = key is null ? null : BindingEngine.Resolve(_model, key)?.ToString() ?? "";
        _caret = _editBuffer?.Length ?? 0;
        _selAnchor = _caret;
        _caretMoved = true;
        _listHi = -1; // listbox highlight is per-field
        _undo.Clear(); _redo.Clear(); _typingGroup = false; // undo history is per-field
        // The host's cue to show/hide the soft keyboard. Built without layout (mid-dispatch the
        // tree may be dirty): the kind flags are what show/hide needs; rects come from polling.
        TextInputStateChanged?.Invoke(GetTextInputState());
        return true;
    }

    // ---- IME composition (preedit) -------------------------------------------------------------
    // The engine-side half of soft-keyboard IMEs (Android InputConnection, the browser's
    // composition events, SDL_TEXTEDITING). The preedit lives INSIDE the edit buffer as a marked
    // range: rendering, wrapping and caret math need no second text source, and the permissive-
    // buffer contract holds by construction — the model only ever sees committed text.

    /// <summary>True while an IME composition (preedit) is in progress in the focused field.</summary>
    public bool HasComposition => _compStart >= 0;

    /// <summary>Move the caret / selection to an absolute range in the focused field's text, in
    /// UTF-16 units — the same units Android and the DOM count in, so an IME's offsets need no
    /// translation. This is how a soft keyboard moves the cursor: swiping the spacebar, tapping to
    /// reposition, selecting a word to correct. Out-of-range values clamp rather than fail, because
    /// an IME's model of the text can legitimately lag ours by a frame.</summary>
    public bool SetTextSelection(int start, int end) => Bump(SetTextSelectionCore(start, end));

    private bool SetTextSelectionCore(int start, int end)
    {
        if (_focusKey is null) return false;
        var value = _editBuffer ?? BindingEngine.Resolve(_model, _focusKey)?.ToString() ?? "";
        var s = Math.Clamp(start, 0, value.Length);
        var e = Math.Clamp(end, 0, value.Length);
        if (s == _selAnchor && e == _caret) return false;

        _selAnchor = s;
        _caret = e;
        _caretMoved = true;
        _maskRevealPos = -1;              // moving the caret is not a fresh keystroke
        Rebuild();
        return true;
    }

    /// <summary>
    /// Replace the focused field's text and selection with what an EXTERNAL editor now holds — the
    /// web host's real <c>&lt;input&gt;</c> over the painted field, where the browser owns the
    /// keystrokes, the IME, the clipboard and its own undo, and reports the result.
    ///
    /// <para>It edits the PERMISSIVE buffer, exactly as typing does, and deliberately not through
    /// the binding: a field mid-edit is allowed to be invalid (a red border, validated and clamped
    /// on blur), and committing every keystroke through the model would clamp "1" to a minimum of 10
    /// the moment it was typed. <see cref="AccessibilitySetText"/> is the other door — a value
    /// arriving for a field nobody is editing (a password manager filling a form), which does go
    /// through the binding because there is no edit in progress to be permissive about.</para>
    ///
    /// <para>Ignored while an IME composition is in flight: the preedit lives inside this same
    /// buffer, and the composition seam owns it until it commits. Returns false when nothing is
    /// focused or nothing changed.</para>
    /// </summary>
    public bool SetEditText(string text, int selStart, int selEnd) => Bump(SetEditTextCore(text, selStart, selEnd));

    private bool SetEditTextCore(string text, int selStart, int selEnd)
    {
        if (_focusKey is null || _model is null || HasComposition) return false;

        // The same normalisation the keystroke path applies, so text arriving from a platform editor
        // — the browser's real <textarea>, Android's input connection — cannot carry line endings or
        // control characters the engine's own typing would never produce. A paste in the browser
        // never reaches the keystroke path at all: the page's editor takes it and pushes the whole
        // new value through here, so the guarantee has to be made in both places or in neither.
        text = SanitiseInsert(text);
        if (!_focusMultiline && text.IndexOf('\n') >= 0) text = text.Replace('\n', ' ');

        var old = _editBuffer ?? BindingEngine.Resolve(_model, _focusKey)?.ToString() ?? "";
        var caret = Math.Clamp(selEnd, 0, text.Length);
        var anchor = Math.Clamp(selStart, 0, text.Length);
        if (text == old && caret == _caret && anchor == _selAnchor) return false;

        if (text != old)
        {
            // Undo history, grouped the way typing is: a run of single characters appended at the
            // caret is one step, anything else (a paste, a deletion, a replaced selection) starts a
            // new one. Without the grouping every keystroke became its own undo step, so Ctrl+Z
            // walked back one letter at a time on the web and one word at a time everywhere else.
            var typingChar = text.Length == old.Length + 1 && text.StartsWith(old, StringComparison.Ordinal)
                             && text[^1] is not ('\n' or ' ');
            if (!(typingChar && _typingGroup))
            {
                _undo.Add(new EditState(old, Math.Clamp(_caret, 0, old.Length), Math.Clamp(_selAnchor, 0, old.Length)));
                if (_undo.Count > 300) _undo.RemoveAt(0);
                _redo.Clear();
            }
            _typingGroup = typingChar;
            _editBuffer = text;
            _listHi = -1;                  // the suggestion list re-filters on edit
            // Live-commit only while the buffer is valid, so other bindings track it; invalid text
            // stays in the buffer and the model keeps its last good value.
            if (BufferValid(text)) BindingEngine.TrySet(_model, _focusKey, text);
        }

        _caret = caret;
        _selAnchor = anchor;
        _caretMoved = true;
        _maskRevealPos = -1;               // the external editor renders its own; ours shows nothing
        Rebuild();
        return true;
    }

    /// <summary>Mark an already-committed range as the composition — what a keyboard asks for when
    /// you tap a finished word to correct it. The text is unchanged; it simply becomes preedit, so
    /// the next <see cref="SetComposition"/> replaces exactly that range. Returns false when the
    /// range is empty or there is nothing focused.</summary>
    public bool SetComposingRegion(int start, int end) => Bump(SetComposingRegionCore(start, end));

    private bool SetComposingRegionCore(int start, int end)
    {
        if (_focusKey is null) return false;
        var value = _editBuffer ?? BindingEngine.Resolve(_model, _focusKey)?.ToString() ?? "";
        var s = Math.Clamp(Math.Min(start, end), 0, value.Length);
        var e = Math.Clamp(Math.Max(start, end), 0, value.Length);
        if (e <= s) return false;

        // The buffer becomes authoritative (the region is now preedit), and the undo snapshot is
        // taken here so correcting a word is still ONE undo step, as any other composition is.
        _compUndo = (value, _caret, _selAnchor);
        _editBuffer = value;
        _compStart = s;
        _compLen = e - s;
        _caret = e;
        _selAnchor = e;
        _caretMoved = true;
        Rebuild();
        return true;
    }

    /// <summary>Begin or update the composition: the marked text becomes <paramref name="text"/>,
    /// with the caret placed <paramref name="caretInComposition"/> UTF-16 units into it (or at its
    /// end when negative). Starting a composition replaces any selection, exactly as typing would.</summary>
    public bool SetComposition(string text, int caretInComposition = -1) => Bump(SetCompositionCore(text, caretInComposition));

    private bool SetCompositionCore(string text, int caretInComposition)
    {
        if (_focusKey is null) return false;
        var value = _editBuffer ?? BindingEngine.Resolve(_model, _focusKey)?.ToString() ?? "";
        if (!_focusMultiline) text = text.Replace('\n', ' ');

        if (_compStart < 0)
        {
            // New composition: snapshot for the single undo step, then replace the selection.
            var selS = Math.Min(_selAnchor, _caret);
            var selE = Math.Max(_selAnchor, _caret);
            selS = Math.Clamp(selS, 0, value.Length);
            selE = Math.Clamp(selE, 0, value.Length);
            _compUndo = (value, _caret, _selAnchor);
            if (selE > selS) value = value.Remove(selS, selE - selS);
            _compStart = selS;
        }
        else
        {
            value = value.Remove(_compStart, Math.Min(_compLen, value.Length - _compStart));
        }

        value = value.Insert(_compStart, text);
        _compLen = text.Length;
        _editBuffer = value;
        _caret = _compStart + (caretInComposition < 0 ? text.Length : Math.Clamp(caretInComposition, 0, text.Length));
        _selAnchor = _caret;
        _caretMoved = true;
        _maskRevealPos = -1;                       // a composition is not a single fresh keystroke
        Rebuild();                                 // preedit renders like text — because it IS text
        return true;
    }

    /// <summary>Commit the composition — optionally replacing the preedit with the IME's
    /// <paramref name="finalText"/> — writing through the normal permissive-buffer validation and
    /// recording exactly one undo step for the whole composition. With no composition in progress
    /// a non-null <paramref name="finalText"/> inserts as ordinary typed text.</summary>
    public bool CommitComposition(string? finalText = null) => Bump(CommitCompositionCore(finalText));

    private bool CommitCompositionCore(string? finalText)
    {
        if (_compStart < 0) return finalText is { Length: > 0 } && DispatchKeyCore(finalText, EditKey.None, KeyMods.None);
        if (finalText is not null && finalText != CompositionText()) SetCompositionCore(finalText, -1);

        var undo = _compUndo;
        _compStart = -1; _compLen = 0; _compUndo = null;
        if (undo is { } u && _editBuffer != u.Value)
        {
            _undo.Add(new EditState(u.Value, u.Caret, u.Anchor));
            if (_undo.Count > 300) _undo.RemoveAt(0);
            _redo.Clear();
            _typingGroup = false;
        }
        if (_editBuffer is { } v && _focusKey is { } fk && BufferValid(v)) BindingEngine.TrySet(_model, fk, v);
        Rebuild();
        return true;
    }

    /// <summary>Abandon the composition: the preedit text vanishes and the buffer returns to its
    /// pre-composition state. (What Escape does mid-composition.)</summary>
    public bool ClearComposition() => Bump(ClearCompositionCore());

    private bool ClearCompositionCore()
    {
        if (_compStart < 0) return false;
        if (_compUndo is { } u) { _editBuffer = u.Value; _caret = u.Caret; _selAnchor = u.Anchor; }
        else if (_editBuffer is { } v) { _editBuffer = v.Remove(_compStart, Math.Min(_compLen, v.Length - _compStart)); _caret = _selAnchor = _compStart; }
        _compStart = -1; _compLen = 0; _compUndo = null;
        _caretMoved = true;
        Rebuild();
        return true;
    }

    private string CompositionText() =>
        _compStart >= 0 && _editBuffer is { } v ? v.Substring(_compStart, Math.Min(_compLen, v.Length - _compStart)) : "";

    // ---- text-input state (what a host's IME layer reads) --------------------------------------

    /// <summary>Raised when text-input focus changes (a field gained or lost focus) — the host's
    /// cue to show or hide the soft keyboard and restart its input connection. Caret movement
    /// within a field is NOT evented; poll <see cref="GetTextInputState"/> after dirty frames.</summary>
    public event Action<Interaction.TextInputState>? TextInputStateChanged;

    /// <summary>Raised when the user activates the field that ALREADY has focus — a second tap or
    /// click inside the field they are editing. <see cref="TextInputStateChanged"/> cannot carry
    /// this: it is an EDGE, and there is no edge here. Nothing about the document changed.
    ///
    /// <para>Which matters wherever the soft keyboard can be dismissed without telling the
    /// application — Android's Back gesture, the keyboard's own hide button, the browser on a
    /// phone. There the focus edge is a host's only cue to show the keyboard, and after a dismissal
    /// it never comes again: the field keeps the caret, the engine agrees it is focused, and
    /// tapping the one field you are looking at does nothing at all. On a phone that reads as the
    /// app having hung (#288). So the engine says the part a host cannot infer — the user asked for
    /// this field, again — and leaves what to do about it to the host that owns the keyboard.</para>
    ///
    /// <para>Fires on the tap that lands IN the focused field and nothing else: a tap elsewhere
    /// blurs (a focus edge, already evented), and a swipe that begins on the field is a scroll
    /// rather than an activation, so it never reaches here.</para></summary>
    public event Action<Interaction.TextInputState>? TextInputReactivated;

    /// <summary>The focused field's identity, kind, content, selection and caret rectangle
    /// (logical px), for IME integration. Snapshot semantics: value-typed, safe to hand across
    /// threads.</summary>
    public Interaction.TextInputState GetTextInputState()
    {
        if (_focusKey is null) return default;
        var field = _layoutDirty ? null : FocusedNode();
        var value = FocusedValue();
        return new Interaction.TextInputState(
            Focused: true,
            Role: field?.Element?.GetAttribute("role"),
            Numeric: _focusNumeric,
            Multiline: _focusMultiline,
            Masked: _focusMask,
            Value: value,
            SelStart: Math.Min(_selAnchor, _caret),
            SelEnd: Math.Max(_selAnchor, _caret),
            Composing: HasComposition,
            CaretRect: _layoutDirty ? null : ComputeCaretRect(),
            InputMode: _focusInputMode,
            EnterKeyHint: _focusEnterHint,
            Placeholder: _focusPlaceholder);
    }

    /// <summary>
    /// Feed a keystroke to the focused text field: printable text via <paramref name="text"/>,
    /// or an editing key (backspace/arrows/…). Edits the bound string and refreshes.
    /// </summary>
    public bool DispatchKey(string? text, EditKey key, KeyMods mods = KeyMods.None)
    {
        var outer = _eventSource;
        _eventSource = TakeSource(Interaction.InputSource.Keyboard);
        try { return Outermost ? ObserveKey(text, key, mods) : Bump(DispatchKeyCore(text, key, mods)); }
        finally { _eventSource = outer; }
    }
    private bool DispatchKeyCore(string? text, EditKey key, KeyMods mods)
    {
        var wasComposing = HasComposition;
        // An in-flight IME composition owns the next keystroke: Escape abandons the preedit and is
        // swallowed (the IME's own cancel), anything else commits it first and then acts normally
        // (typing mid-composition commits-then-inserts; Enter commits, then commits the field).
        if (HasComposition)
        {
            if (key == EditKey.Escape) return ClearCompositionCore();
            CommitCompositionCore(null);
        }

        ReconcileScope(); // reflect any overlay that opened/closed since the last event

        // Any keystroke dismisses an open context menu; Escape only closes it (swallowed).
        if (_ctxOpen || _ctxCustomIndex >= 0) { _ctxOpen = false; _ctxCustomIndex = -1; Rebuild(); if (key == EditKey.Escape) return true; }

        // A registered keyboard shortcut consumes the key. A Ctrl/Cmd chord fires anywhere; a plain-key
        // shortcut only when no text field is focused (so it doesn't eat normal typing). An unbound Ctrl
        // chord is swallowed too (returns false → the host can defer to the browser) rather than typed.
        // A named key (Enter, Tab, an arrow…) arrives as an EditKey with no text at all, so it is looked
        // up by name. Gating this block on the text being one character made it unreachable for those,
        // which left every OnShortcut(…, "Enter") registered-but-dead — and dead identically to a working
        // one, since the registration itself succeeded (#88). Escape is deliberately not matched here: it
        // is consulted inside HandleEscape, deep enough that an open menu, overlay or video fullscreen
        // still wins over an app's binding.
        var chord = text is { Length: 1 } ? text : key == EditKey.Escape ? null : NameOf(key);
        if (chord is not null && (mods.HasFlag(KeyMods.Ctrl) || _focusKey is null || ArrowFreeWhileEditing(key)))
        {
            // Refresh: the handler almost certainly mutated the model (open a palette, toggle a panel) —
            // without the rebuild the change only became visible on the NEXT event's ReconcileScope,
            // which desktop's constant mouse-moves masked and the web host's quiet keyboard didn't.
            if (_shortcuts.TryGetValue(ShortcutKey(mods, chord), out var shortcut))
            { Note(Interaction.InputAction.Shortcut); shortcut(); RebuildAfterInput(); ReconcileScope(); return true; }
            // Never insert a Ctrl/Cmd + letter as text. Only text can be inserted, so an unbound Ctrl +
            // named key must fall through to its ordinary handling below rather than be swallowed here —
            // Ctrl+Enter still activates a focused control when nothing bound it.
            if (mods.HasFlag(KeyMods.Ctrl) && text is not null) return false;
        }

        // Normalize pasted/typed line endings to '\n' (a textarea's internal newline). Windows
        // clipboards deliver "\r\n"; the stray '\r' would otherwise render as a collapsed empty line.
        if (text is { } t && t.IndexOf('\r') >= 0) text = t.Replace("\r\n", "\n").Replace('\r', '\n');

        // An application that navigates for itself. Checked before any of it — Tab and Escape are
        // decided above the no-text-field guard — but only WHEN no text field has focus, because
        // typing is not navigation and "I steer, not you" is not a request to break text boxes.
        // …and it is about the KEYBOARD. A controller is not one, however it arrives: every host
        // delivers a D-pad and its face buttons as the keys they stand for, so an application that
        // said "I navigate, not you" about the keyboard silenced the pad in the player's hands as
        // well — the same shape as the confirm bug fixed in v0.33.0-alpha.6, in the one path that
        // still had it. HostGamepadInput is a pad's off switch; this is not.
        if (_focusKey is null && !FromPad && KeyboardNavigation != InputRoute.Navigate && IsNavigationKey(key))
        {
            Note(Interaction.InputAction.Swallowed);
            return KeyboardNavigation == InputRoute.Consume;
        }

        if (key == EditKey.Escape) return HandleEscape(mods);
        // Tab moves keyboard focus regardless of edit state (trapped within an open overlay).
        if (key == EditKey.Tab) return MoveFocus(+1);
        if (key == EditKey.ShiftTab) return MoveFocus(-1);

        if (!wasComposing && TryNavigateTextInput(key, mods, out var inputNavigationHandled))
            return inputNavigationHandled;

        // With no text field focused, Enter/Space activate and arrows navigate groups/sliders.
        // (Hosts deliver space as either EditKey.Space or a " " character.)
        if (_focusKey is null)
        {
            // An open [data-gridnav] overlay (the date picker) captures the arrows for 2D day nav,
            // Enter/Space to pick the highlighted day, ±1 = day, ±cols = week.
            if (key is EditKey.Left or EditKey.Right or EditKey.Up or EditKey.Down or EditKey.Enter or EditKey.Space
                && FocusedGrid() is { } grid)
            {
                if (_gridHi < 0) _gridHi = GridSelectedIndex(grid.Cells);
                return key switch
                {
                    EditKey.Left => MoveGrid(grid, -1),
                    EditKey.Right => MoveGrid(grid, +1),
                    EditKey.Up => MoveGrid(grid, -grid.Cols),
                    EditKey.Down => MoveGrid(grid, +grid.Cols),
                    _ => ActivateGrid(grid), // Enter / Space
                };
            }

            var focused = CurrentFocusNode();
            var role = focused?.Element?.GetAttribute("role");

            // Reorder: ↑/↓ on a focused grip moves the row a slot (the keyboard equivalent of the drag).
            if (focused?.Element?.ClassList.Contains("cupri-reorder-handle") == true && key is EditKey.Up or EditKey.Down)
                return KeyboardReorder(focused, key == EditKey.Up ? -1 : +1);
            // Tree: →/← expand/collapse a focused tree item (ARIA tree pattern).
            if (focused?.Element?.ClassList.Contains("cupri-tree-twist") == true && key is EditKey.Left or EditKey.Right)
                return TreeExpand(focused, key == EditKey.Right);

            // Steam maps a stick to WASD for games with no pad support, so a push can arrive as a
            // LETTER. Checked here, inside the "no text field focused" guard, so it cannot eat a
            // keystroke meant for a search box. Straight to geometry: the only reason to turn this on
            // is that something is pretending to be a keyboard on a controller's behalf.
            if (WasdNavigation && text is { Length: 1 } && WasdDirection(text[0]) is { } wasd)
                return MoveFocus(wasd);

            switch (key)
            {
                case EditKey.Enter or EditKey.Space: return ActivateFocused();
                case EditKey.Up: return role == "slider" ? NudgeSlider(CurrentFocusNode()!, +1) : ArrowMove(-1, NavigationDirection.Up);
                case EditKey.Down: return role == "slider" ? NudgeSlider(CurrentFocusNode()!, -1) : ArrowMove(+1, NavigationDirection.Down);
                case EditKey.Left: return role == "slider" ? NudgeSlider(CurrentFocusNode()!, -1) : ArrowMove(-1, NavigationDirection.Left);
                case EditKey.Right: return role == "slider" ? NudgeSlider(CurrentFocusNode()!, +1) : ArrowMove(+1, NavigationDirection.Right);
            }
            return text == " " && ActivateFocused();
        }

        if (_model is null) return false;

        // Combobox / focused-listbox keyboard nav: Down/Up move a highlight over the suggestion rows,
        // Enter commits the highlighted one. (Applies only to a focused field marked data-listbox.)
        if (key is EditKey.Down or EditKey.Up or EditKey.Enter && FocusedListbox() is { } lb)
        {
            if (key is EditKey.Down or EditKey.Up)
            {
                if (lb.Count == 0) return false;
                foreach (var o in lb) o.RemoveAttribute("data-highlight");
                _listHi = key == EditKey.Down
                    ? Math.Min(_listHi < 0 ? 0 : _listHi + 1, lb.Count - 1)
                    : Math.Max(_listHi < 0 ? 0 : _listHi - 1, 0);
                lb[_listHi].SetAttribute("data-highlight", "");
                ReStyle();
                return true;
            }
            if (_listHi >= 0 && _listHi < lb.Count && lb[_listHi].GetAttribute("data-set-path") is { Length: > 0 } sp)
            {
                var row = lb[_listHi];                     // capture before the blur below resets _listHi
                var picked = row.GetAttribute("data-set-value") ?? "";
                UpdateFocus(null);                         // blur (commits the typed buffer)…
                BindingEngine.TrySet(_model, sp, picked);  // …then overwrite with the chosen suggestion
                // Close the enclosing overlay if the row lives in one (a command palette) — mirrors the
                // click path's SetNearestOpen; a plain combobox has no data-bind-open ancestor, so this no-ops.
                for (var e = row; e is not null; e = e.ParentElement)
                    if (e.GetAttribute("data-bind-open") is { Length: > 0 } op) { BindingEngine.TrySet(_model, op, false); break; }
                Rebuild();
                return true;
            }
        }

        // Edit a permissive buffer (may hold an invalid value while typing); it shows a red
        // border and is validated/clamped on blur — never block the user mid-edit.
        var value = _editBuffer ?? BindingEngine.Resolve(_model, _focusKey)?.ToString() ?? "";
        var caret = Math.Clamp(_caret, 0, value.Length);
        var anchor = Math.Clamp(_selAnchor, 0, value.Length);
        var shift = mods.HasFlag(KeyMods.Shift);
        var ctrl = mods.HasFlag(KeyMods.Ctrl);
        int selS = Math.Min(anchor, caret), selE = Math.Max(anchor, caret);
        var hasSel = selS != selE;
        var edited = false;
        var (oValue, oCaret, oAnchor) = (value, caret, anchor); // pre-edit snapshot (for undo)
        // Only a run of Up/Down keeps the goal column; every other key re-derives it from wherever
        // the caret ends up.
        if (key is not (EditKey.Up or EditKey.Down)) _caretGoalX = null;

        switch (key)
        {
            case EditKey.SelectAll: anchor = 0; caret = value.Length; break;

            case EditKey.Left:
                if (!shift && hasSel) caret = selS;                                        // collapse to left edge
                else caret = ctrl ? WordLeft(value, caret) : caret - StepBack(value, caret);
                if (!shift) anchor = caret;
                break;
            case EditKey.Right:
                if (!shift && hasSel) caret = selE;
                else caret = ctrl ? WordRight(value, caret) : caret + StepForward(value, caret);
                if (!shift) anchor = caret;
                break;
            // Home/End are LINE-scoped in a multi-line field, as they are in every editor and every
            // browser textarea. They used to jump to the start and end of the whole buffer, so Home
            // in a long note went to the top of it and Shift+Home selected everything above the
            // caret. A single-line field keeps whole-buffer behaviour: that is what <input> does,
            // and its "lines" are only soft wraps of one logical line.
            case EditKey.Home:
                caret = _focusMultiline && CaretRows(value) is { } hc ? hc.Rows[hc.Index].Start : 0;
                if (!shift) anchor = caret;
                break;
            case EditKey.End:
                caret = _focusMultiline && CaretRows(value) is { } ec ? RowEnd(ec.Rows[ec.Index]) : value.Length;
                if (!shift) anchor = caret;
                break;

            // Up/Down move the caret a VISUAL row in a multi-line field. They did nothing at all
            // before: the focus-movement branch above only runs with no field focused, the listbox
            // branch only for a combobox, and the edit switch had no case — so the arrows reached
            // `default`, found no text to insert, and silently stopped. A textarea could not be
            // walked vertically by keyboard, which is also how a screen-reader user reads one back.
            case EditKey.Up or EditKey.Down when _focusMultiline && CaretRows(value) is { } vc:
            {
                var row = vc.Rows[vc.Index];
                var goal = CaretGoalX(value, row, caret);
                var next = vc.Index + (key == EditKey.Up ? -1 : +1);
                // Off the top or bottom: go to the very start or end, which is what every editor
                // does rather than refusing to move.
                caret = next < 0 ? 0
                      : next >= vc.Rows.Count ? value.Length
                      : Math.Clamp(OffsetInRow(vc.Rows[next], goal), 0, value.Length);
                if (!shift) anchor = caret;
                break;
            }

            case EditKey.Backspace
                when _focusTagList is { Length: > 0 } backPath && FocusedValue().Length == 0 && !hasSel:
                // The tag-box idiom: Backspace on an EMPTY entry takes back the last chip, so a
                // mistyped tag is undone where the hand already is instead of by hunting for its ×.
                // Gated on the entry being empty — while there is text to delete, Backspace deletes
                // text, and eating a chip mid-word would be its own small disaster.
                if (RemoveLastTag(backPath)) Rebuild();
                return true;

            case EditKey.Backspace:
                if (hasSel) { value = value.Remove(selS, selE - selS); caret = selS; edited = true; }
                else if (ctrl && caret > 0) { var w = WordLeft(value, caret); value = value.Remove(w, caret - w); caret = w; edited = true; }
                else if (caret > 0) { var n = StepBack(value, caret); value = value.Remove(caret - n, n); caret -= n; edited = true; }
                anchor = caret;
                break;
            case EditKey.Delete:
                if (hasSel) { value = value.Remove(selS, selE - selS); caret = selS; edited = true; }
                else if (ctrl && caret < value.Length) { var w = WordRight(value, caret); value = value.Remove(caret, w - caret); edited = true; }
                else if (caret < value.Length) { value = value.Remove(caret, StepForward(value, caret)); edited = true; }
                anchor = caret;
                break;

            case EditKey.Enter:
                // "Enter sends, Shift+Enter starts a new line" (#90). Shift always inserts.
                //
                // A SINGLE-LINE field tries this without asking, which is what <input> does inside a
                // <form>: Enter there has no other meaning worth keeping — it committed and blurred,
                // which is quieter and less useful than submitting. A TEXTAREA must opt in with
                // submit-on-enter, because Enter already means newline and taking that by default
                // would eat a keystroke in every other textarea on the page.
                //
                // There is no <form> element in this engine, so the scope is the attribute OnSubmit
                // bubbles to: an ancestor carrying data-… IS the form boundary, and a field with no
                // such ancestor claims nothing and behaves exactly as before.
                //
                // Commit BEFORE raising: the handler's whole job is to read the value that was just
                // typed. Focus is deliberately kept — a composer goes on composing after it sends.
                // Nothing claimed it → fall through to the ordinary Enter below, so an unhandled
                // field behaves as it did rather than swallowing the key.
                // A tag field claims Enter before any submit does: in a "type a tag, press Enter"
                // control the key means "commit this tag", and letting it submit the surrounding form
                // instead would send a half-filled form every time someone added a tag.
                if (_focusTagList is { Length: > 0 } tagPath && !shift)
                {
                    var entry = (_editBuffer ?? "").Trim();
                    if (entry.Length == 0) return true;              // Enter on an empty tag box: no-op
                    if (AppendTag(tagPath, entry)) { _editBuffer = ""; _caret = _selAnchor = 0; Rebuild(); }
                    return true;
                }
                if ((_focusSubmitOnEnter || !_focusMultiline) && !shift)
                {
                    var pending = _editBuffer;
                    CommitBuffer();
                    if (RaiseSubmit()) { Rebuild(); ReconcileScope(); return true; }
                    _editBuffer = pending;                     // unclaimed: put the edit back, untouched
                }
                if (_focusMultiline)
                {
                    if (hasSel) { value = value.Remove(selS, selE - selS); caret = selS; }
                    value = value.Insert(caret, "\n"); caret++; anchor = caret; edited = true; break;
                }
                CommitBuffer(); _focusKey = null; Rebuild(); return true; // validate + commit + blur

            default:
                if (!string.IsNullOrEmpty(text))
                {
                    // Text arriving from OUTSIDE — a paste from a PDF, a spreadsheet cell, a terminal —
                    // carries whatever control characters the source had. A NUL or a vertical tab has
                    // no glyph, no meaning here, and would be committed to the model and handed back to
                    // the app as part of its data. Strip them the way a browser does, keeping the two
                    // that mean something: a newline, and a tab.
                    text = SanitiseInsert(text);
                    if (text.Length == 0) break;
                    // A single-line field takes no hard line breaks (like <input>): a pasted multi-line
                    // string collapses its newlines to spaces so it stays one logical line.
                    if (!_focusMultiline && text.IndexOf('\n') >= 0) text = text.Replace('\n', ' ');
                    if (hasSel) { value = value.Remove(selS, selE - selS); caret = selS; }
                    value = value.Insert(caret, text); caret += text.Length; anchor = caret; edited = true;
                }
                break;
        }

        // Caret/delete arithmetic is GRAPHEME aware, not code-unit and not code-point. An emoji is
        // two UTF-16 units and stepping one would split the surrogate pair into mojibake; "e" plus a
        // combining acute is two code points that paint as ONE character "é", and deleting one of
        // them left a bare "e" behind after a backspace that looked like it should have cleared the
        // letter. StringInfo walks the text elements the reader actually sees.
        static int StepBack(string v, int at)
        {
            if (at <= 0) return 0;
            var start = 0;
            var e = System.Globalization.StringInfo.GetTextElementEnumerator(v);
            while (e.MoveNext())
            {
                var i = e.ElementIndex;
                if (i >= at) break;
                start = i;
            }
            return Math.Max(1, at - start);
        }
        static int StepForward(string v, int at)
        {
            if (at >= v.Length) return 0;
            var e = System.Globalization.StringInfo.GetTextElementEnumerator(v);
            while (e.MoveNext())
            {
                if (e.ElementIndex < at) continue;
                if (e.ElementIndex > at) return e.ElementIndex - at;     // mid-cluster: to its end
                return Math.Max(1, ((string)e.Current).Length);
            }
            return Math.Max(1, v.Length - at);
        }

        // Mobile-style peek: a masked field briefly shows the character you just typed, then re-masks
        // it (Animate expires the peek). Any other edit — delete, navigation, multi-char paste —
        // hides it immediately so only a single fresh keystroke is ever visible.
        if (_focusMask)
        {
            if (edited && key == EditKey.None && text is not null && IsSingleCodePoint(text)) { _maskRevealPos = caret - text.Length; _maskRevealStart = double.NaN; }
            else _maskRevealPos = -1;
        }

        if (edited)
        {
            // Record undo history. Coalesce a run of printable non-space chars into one step;
            // space/newline/delete/paste/any selection-replace start a new step.
            var typingChar = key == EditKey.None && text is not null && IsSingleCodePoint(text) && text[0] is not ('\n' or ' ') && !hasSel;
            if (!(typingChar && _typingGroup))
            {
                _undo.Add(new EditState(oValue, oCaret, oAnchor));
                if (_undo.Count > 300) _undo.RemoveAt(0);
                _redo.Clear();
            }
            _typingGroup = typingChar;
        }
        else _typingGroup = false;

        _caret = caret;
        _selAnchor = anchor;
        _caretMoved = true;
        if (edited)
        {
            _editBuffer = value;
            _listHi = -1; // the suggestion list re-filters on edit → drop the stale highlight
            // Live-commit only when the buffer is currently valid, so other bindings track it;
            // invalid text stays in the buffer (red border) and the model keeps its last good value.
            if (BufferValid(value)) BindingEngine.TrySet(_model, _focusKey, value);
            Rebuild(); // buffer changed → rebuild so the field re-renders the new text
        }
        // A caret/selection-only change needs just a repaint (the caret + selection are drawn from
        // _caret/_selAnchor at render time), so we skip the rebuild — the host repaints on `true`.
        return true;
    }

    // ---- text: clipboard + word/line boundaries (host provides the actual clipboard I/O) ----

    /// <summary>The currently selected text in the focused field, or null if nothing is selected.
    /// A masked field (data-mask, e.g. an un-revealed &lt;cupri-password&gt;) never yields its
    /// plaintext to the clipboard — copy/cut are disabled until the value is revealed.</summary>
    public string? CopySelection()
    {
        if (_focusKey is null || _selAnchor == _caret || _focusMask) return null;
        var value = FocusedValue();   // not the buffer alone: a field focused from code has none yet
        int s = Math.Clamp(Math.Min(_selAnchor, _caret), 0, value.Length);
        int e = Math.Clamp(Math.Max(_selAnchor, _caret), 0, value.Length);
        return e > s ? value[s..e] : null;
    }

    /// <summary>Copy the selection and delete it (cut). Returns the cut text, or null.</summary>
    public string? CutSelection() { var t = CutSelectionCore(); if (t is not null) _inputsVersion++; return t; }
    private string? CutSelectionCore()
    {
        var t = CopySelection();
        if (t is not null) DispatchKey(null, EditKey.Delete);
        return t;
    }

    // ---- right-click context menu (Cut/Copy/Paste/Select-all on text fields) -----------------

    /// <summary>Open a context menu at (x,y) if it's over a text field. Focuses the field (a fresh
    /// focus has no selection, so Cut/Copy start disabled; right-clicking the already-focused field
    /// keeps its selection). Returns true if a menu opened or an open one closed (→ repaint).</summary>
    public bool DispatchContextMenu(float x, float y) => Bump(DispatchContextMenuCore(Zc(x), Zc(y)));
    private bool DispatchContextMenuCore(float x, float y)
    {
        EnsureLaidOut();
        var hit = HitTesting.HitTest(_root, x, y);

        // Publish the target FIRST, before any branch below decides what kind of menu this is (or
        // that there is none). An app needs to know what was under the pointer whether the engine
        // goes on to open a custom region, an editing menu, or nothing at all.
        RaiseContextTarget(hit, x, y);

        // A <cupri-context-menu> region under the pointer opens its own menu at the pointer.
        for (var n = hit; n is not null; n = n.Parent)
            if (n.Element is { } hostEl && hostEl.HasAttribute("data-cupri-ctx-host") && HostIndex(hostEl) is >= 0 and var idx)
            {
                _ctxOpen = false; _ctxCustomIndex = idx; _ctxX = x; _ctxY = y;
                Rebuild(); // the rebuild reveals the menu at (x,y)
                return true;
            }

        RenderNode? field = hit;
        while (field is not null && field.Element?.GetAttribute("role") is not ("textbox" or "spinbutton"))
            field = field.Parent;

        if (field is null) // not over an editable or a custom region → close any open menu, else nothing to do
        {
            if (!_ctxOpen && _ctxCustomIndex < 0) return false;
            _ctxOpen = false; _ctxCustomIndex = -1; Rebuild(); return true;
        }

        // Focus the field (does nothing if already focused — so an existing selection is kept).
        UpdateFocus(field.Element);
        _kbIndex = IndexOfFocusable(hit!); // hit is non-null here (field is hit or an ancestor)
        _focusVisible = false;

        _ctxOpen = true; _ctxX = x; _ctxY = y;
        _ctxHasSelection = CopySelection() is not null;
        _ctxHasText = !string.IsNullOrEmpty(_editBuffer);
        Rebuild(); // rebuild injects the menu subtree
        return true;
    }

    // Is this node inside the open context menu? (walk up to the data-ctx-menu container)
    private static bool InContextMenu(RenderNode? n)
    {
        for (; n is not null; n = n.Parent)
            if (n.Element?.HasAttribute("data-ctx-menu") == true) return true;
        return false;
    }

    // The command a clicked menu row carries (data-cupri-context), searching up from the hit node.
    private static Interaction.ContextCommand? ContextCommandOf(RenderNode? n)
    {
        for (; n is not null; n = n.Parent)
            if (n.Element?.GetAttribute("data-cupri-context") is { Length: > 0 } cmd)
                return cmd switch
                {
                    "cut" => Interaction.ContextCommand.Cut,
                    "copy" => Interaction.ContextCommand.Copy,
                    "paste" => Interaction.ContextCommand.Paste,
                    "selectall" => Interaction.ContextCommand.SelectAll,
                    _ => (Interaction.ContextCommand?)null,
                };
        return null;
    }

    // Inject the menu as a position:fixed overlay at the pointer. Self-styled (inline) so it never
    // depends on the app's stylesheet or which component library is registered.
    private void InjectContextMenu(IDocument dom)
    {
        if (dom.Body is not { } body) return;
        var x = _ctxX.ToString(CultureInfo.InvariantCulture);
        var y = _ctxY.ToString(CultureInfo.InvariantCulture);

        static string Row(string cmd, string label, string hint, bool enabled)
        {
            var color = enabled ? "#1e2430" : "#b0b6c0";
            var attr = enabled ? $" role='menuitem' data-cupri-context='{cmd}'" : "";
            return $"<div{attr} style='display:flex;justify-content:space-between;gap:28px;"
                 + $"padding:7px 12px;border-radius:6px;color:{color};font-size:14px;'>"
                 + $"<span>{label}</span><span style='color:#9aa2b1'>{hint}</span></div>";
        }
        const string sep = "<div style='height:1px;background:#e6e9f0;margin:4px 6px;'></div>";

        var menu = $"<div data-ctx-menu data-ctx-clamp style='position:fixed;left:{x}px;top:{y}px;"
            + "background:#ffffff;border:1px #e6e9f0;border-radius:8px;padding:5px;min-width:180px;"
            + "font-family:sans-serif;z-index:60;'>"
            + Row("cut", "Cut", "Ctrl+X", _ctxHasSelection)
            + Row("copy", "Copy", "Ctrl+C", _ctxHasSelection)
            + Row("paste", "Paste", "Ctrl+V", true)
            + sep
            + Row("selectall", "Select All", "Ctrl+A", _ctxHasText)
            + "</div>";

        body.Insert(AngleSharp.Dom.AdjacentPosition.BeforeEnd, menu);
    }

    // ---- custom <cupri-context-menu> --------------------------------------------------------------

    // Document-order index of a context-menu host, so the open one can be re-found after a rebuild.
    private int HostIndex(IElement host)
    {
        if (_dom is null) return -1;
        var hosts = _dom.QuerySelectorAll("[data-cupri-ctx-host]");
        for (var i = 0; i < hosts.Length; i++) if (ReferenceEquals(hosts[i], host)) return i;
        return -1;
    }

    // Reveal the open custom menu at the pointer: flip its popup to display:block, place it at (x,y),
    // and mark it data-ctx-clamp so layout keeps it on-screen (same clamp the text menu uses).
    private void RevealCustomContextMenu(IDocument dom)
    {
        var hosts = dom.QuerySelectorAll("[data-cupri-ctx-host]");
        if (_ctxCustomIndex >= hosts.Length) { _ctxCustomIndex = -1; return; } // host went away since the click
        if (hosts[_ctxCustomIndex].QuerySelector(".cupri-ctx-menu") is not { } menu) { _ctxCustomIndex = -1; return; }
        var x = _ctxX.ToString(CultureInfo.InvariantCulture);
        var y = _ctxY.ToString(CultureInfo.InvariantCulture);
        menu.SetAttribute("data-ctx-clamp", "");
        menu.SetAttribute("style", $"display:block;left:{x}px;top:{y}px;"); // position:fixed + look come from .cupri-ctx-menu
    }

    private static bool InCustomContextMenu(RenderNode? n)
    {
        for (; n is not null; n = n.Parent) if (n.Element?.HasAttribute("data-cupri-ctx-menu") == true) return true;
        return false;
    }

    // The pointer is over an actionable (leaf) row — not a submenu parent or the popup's own padding.
    private static bool OnLeafMenuItem(RenderNode? n)
    {
        for (; n is not null; n = n.Parent)
            if (n.Element?.ClassList.Contains("cupri-menu-item") == true)
                return !n.Element.ClassList.Contains("cupri-menu-parent");
        return false;
    }

    private static bool OnParentMenuItem(RenderNode? n)
    {
        for (; n is not null; n = n.Parent)
            if (n.Element?.ClassList.Contains("cupri-menu-item") == true)
                return n.Element.ClassList.Contains("cupri-menu-parent");
        return false;
    }

    // ---- toast stack (doc.Toast) ------------------------------------------------------------------

    // Inject the current toasts at the body end. Entering/Leaving render off-screen (translated + faded);
    // the .cupri-toast-item transition animates the flip to/from the shown state as Animate advances phases.
    private void InjectToaster(IDocument dom)
    {
        if (dom.Body is not { } body || _toasts.Count == 0) return;
        var sb = new System.Text.StringBuilder("<div class='cupri-toaster'>");
        foreach (var t in _toasts)
        {
            var off = t.Phase != ToastPhase.Shown; // Entering + Leaving sit off to the right, transparent
            var kind = t.Kind.Length > 0 ? " " + t.Kind : "";
            sb.Append($"<div class='cupri-toast-item{kind}' role='status' style='opacity:{(off ? "0" : "1")};")
              .Append($"transform:translateX({(off ? "120%" : "0")})'>")
              .Append(EscapeHtml(t.Msg)).Append("</div>");
        }
        sb.Append("</div>");
        body.Insert(AngleSharp.Dom.AdjacentPosition.BeforeEnd, sb.ToString());
    }

    // Advance each toast: Entering → Shown (flip in) on its first tick; Shown → Leaving (flip out) once it
    // has sat for ToastShowSeconds; Leaving → removed once the exit slide has run. Rebuilds on any change so
    // the transition engine sees the new target. Returns true while any toast remains (keeps the loop alive).
    private bool StepToasts(double t)
    {
        var changed = false;
        for (var i = _toasts.Count - 1; i >= 0; i--)
        {
            var e = _toasts[i];
            switch (e.Phase)
            {
                case ToastPhase.Entering: e.Phase = ToastPhase.Shown; e.T = t; changed = true; break;
                case ToastPhase.Shown when t - e.T >= ToastShowSeconds: e.Phase = ToastPhase.Leaving; e.T = t; changed = true; break;
                case ToastPhase.Leaving when t - e.T >= ToastExitSeconds: _toasts.RemoveAt(i); changed = true; break;
            }
        }
        if (changed) Rebuild();
        return _toasts.Count > 0;
    }

    private static string EscapeHtml(string s) => s.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");

    /// <summary>Undo the last edit in the focused field (Ctrl+Z). Returns true if it changed anything.</summary>
    public bool Undo() => Bump(UndoCore());
    private bool UndoCore()
    {
        if (_focusKey is null || _undo.Count == 0) return false;
        _redo.Add(new EditState(_editBuffer ?? "", _caret, _selAnchor));
        var s = _undo[^1]; _undo.RemoveAt(_undo.Count - 1);
        ApplyEditState(s);
        return true;
    }

    /// <summary>Redo the last undone edit (Ctrl+Y / Ctrl+Shift+Z). Returns true if it changed anything.</summary>
    public bool Redo() => Bump(RedoCore());
    private bool RedoCore()
    {
        if (_focusKey is null || _redo.Count == 0) return false;
        _undo.Add(new EditState(_editBuffer ?? "", _caret, _selAnchor));
        var s = _redo[^1]; _redo.RemoveAt(_redo.Count - 1);
        ApplyEditState(s);
        return true;
    }

    private void ApplyEditState(EditState s)
    {
        _editBuffer = s.Buffer;
        _caret = Math.Clamp(s.Caret, 0, s.Buffer.Length);
        _selAnchor = Math.Clamp(s.Anchor, 0, s.Buffer.Length);
        _caretMoved = true;
        _typingGroup = false;
        if (_model is not null && _focusKey is not null && BufferValid(s.Buffer))
            BindingEngine.TrySet(_model, _focusKey, s.Buffer);
        Rebuild();
    }

    private static bool IsWordChar(char c) => char.IsLetterOrDigit(c) || c == '_';

    private static int WordLeft(string s, int i)
    {
        i = Math.Clamp(i, 0, s.Length);
        while (i > 0 && !IsWordChar(s[i - 1])) i--;
        while (i > 0 && IsWordChar(s[i - 1])) i--;
        return i;
    }

    private static int WordRight(string s, int i)
    {
        i = Math.Clamp(i, 0, s.Length);
        while (i < s.Length && !IsWordChar(s[i])) i++;
        while (i < s.Length && IsWordChar(s[i])) i++;
        return i;
    }

    // The word (or whitespace/punctuation run) around index i — for double-click selection.
    private static (int, int) WordAt(string s, int i)
    {
        if (s.Length == 0) return (0, 0);
        i = Math.Clamp(i, 0, s.Length);
        int a = i, b = i;
        if ((i < s.Length && IsWordChar(s[i])) || (i > 0 && IsWordChar(s[i - 1])))
        {
            while (a > 0 && IsWordChar(s[a - 1])) a--;
            while (b < s.Length && IsWordChar(s[b])) b++;
        }
        else
        {
            while (a > 0 && !IsWordChar(s[a - 1]) && s[a - 1] != '\n') a--;
            while (b < s.Length && !IsWordChar(s[b]) && s[b] != '\n') b++;
        }
        return (a, b);
    }

    // The whole line around index i (between newlines) — for triple-click selection.
    private static (int, int) LineAt(string s, int i)
    {
        i = Math.Clamp(i, 0, s.Length);
        int a = i, b = i;
        while (a > 0 && s[a - 1] != '\n') a--;
        while (b < s.Length && s[b] != '\n') b++;
        return (a, b);
    }

    // Toggle/select a checkbox, switch, or radio from its element alone (no RenderNode needed) —
    // shared by a direct click on the control and a click on its adjacent text label.
    private bool ActivateControl(IElement el) => el.GetAttribute("role") switch
    {
        "switch" or "checkbox" => ToggleSwitch(el),
        "radio" => el.GetAttribute("data-bind-group") is { Length: > 0 } gp && _model is not null
            ? BindingEngine.TrySet(_model, gp, el.GetAttribute("value"))
            : SetChecked(el, true),
        _ => false,
    };

    private static bool IsLabelableControl(IElement? el) =>
        el?.GetAttribute("role") is "switch" or "checkbox" or "radio";

    /// <summary>
    /// The controls a click at <paramref name="hit"/> could activate as a label, nearest first.
    /// Labels are authored as siblings of the control, so we look outward from the clicked node: the
    /// immediately-adjacent control, preferring the one BEFORE the label (the "[box] Label" pattern)
    /// then the one AFTER it (the "Label [switch]" pattern). A following control is only offered when
    /// it has no trailing label of its own, so a group heading like "Size" that precedes the first
    /// radio doesn't hijack it. (The whole ancestor chain of <paramref name="hit"/> is non-interactive
    /// when this runs — ActivateFrom already found no control above it — so walking out to adjacent
    /// siblings stays on inert text.) Enumerating candidates rather than acting lets <see cref="CursorAt"/>
    /// and <see cref="ActivateLabel"/> share ONE definition of "this text is a label", so the cursor
    /// can't promise a click the activation wouldn't honour.
    /// </summary>
    private static IEnumerable<IElement> LabelTargets(RenderNode hit)
    {
        RenderNode? node = hit;
        for (var hops = 0; node is not null && hops < 5; node = node.Parent, hops++)
        {
            if (node.Element is not { } el) continue;
            // An adjacent control is only a label target when the click came through inert text.
            // A spinbutton/textbox/slider/button is an interaction boundary even when its particular
            // click was not consumed (for example, clicking the editable body of cupri-number). Without
            // this boundary, a number field beside a switch is mistaken for that switch's label.
            if (IsFocusableRole(el)) yield break;
            if (el.PreviousElementSibling is { } prev && IsLabelableControl(prev)) yield return prev;
            if (el.NextElementSibling is { } next && IsLabelableControl(next) && !HasTrailingLabel(next))
                yield return next;
        }
    }

    /// <summary>
    /// A click that hit no control but landed on a checkbox/radio/switch's text label activates
    /// that control (HTML <c>&lt;label&gt;</c> behaviour). Returns the activated control, or null —
    /// a candidate that declines to act (e.g. an unbound radio) falls through to the next.
    /// </summary>
    private IElement? ActivateLabel(RenderNode hit)
    {
        foreach (var control in LabelTargets(hit))
            if (ActivateControl(control)) return control;
        return null;
    }

    // True when a control already owns a text label on its far side — i.e. its next sibling is a
    // non-control element — so an element before it is a heading, not its label.
    private static bool HasTrailingLabel(IElement control) =>
        control.NextElementSibling is { } sib && !IsLabelableControl(sib);

    private bool ToggleSwitch(IElement el)
    {
        var path = el.GetAttribute("data-bind-checked");
        if (path is null || _model is null) return false;
        var current = BindingEngine.Resolve(_model, path) as bool? ?? false;
        return BindingEngine.TrySet(_model, path, !current);
    }

    private bool SetChecked(IElement el, bool value)
    {
        var path = el.GetAttribute("data-bind-checked");
        return path is not null && _model is not null && BindingEngine.TrySet(_model, path, value);
    }

    // Walk up to the nearest element with a two-way-bound `open` and set/toggle it.
    private bool SetNearestOpen(RenderNode node, bool value)
    {
        for (var n = node; n is not null; n = n.Parent)
            if (n.Element?.GetAttribute("data-bind-open") is { Length: > 0 } path && _model is not null)
                return BindingEngine.TrySet(_model, path, value);
        return false;
    }

    // Click-away dismissal: close any open anchored popup (select / date / time picker / popover) whose
    // open state is a bound flag, when the click lands outside both the popup and its trigger. Mutates
    // the flag like SetNearestOpen but does NOT consume the click, so it composes with whatever else the
    // click does (e.g. opening a different picker). A rebuild by the caller applies it.
    private bool CloseStrayPopups(RenderNode? hit)
    {
        if (_dom is null || _model is null) return false;
        var closed = false;
        foreach (var popup in _dom.QuerySelectorAll("[data-cupri-anchor]"))
        {
            var anchorId = popup.GetAttribute("data-cupri-anchor");
            var insideOrTrigger = false;
            for (var n = hit; n is not null; n = n.Parent)
                if (n.Element is { } el && (ReferenceEquals(el, popup) || el.GetAttribute("id") == anchorId)) { insideOrTrigger = true; break; }
            if (insideOrTrigger) continue;

            for (var e = popup; e is not null; e = e.ParentElement)
                if (e.GetAttribute("data-bind-open") is { Length: > 0 } path)
                { if (BindingEngine.TrySet(_model, path, false)) closed = true; break; }
        }
        return closed;
    }

    private bool ToggleNearestOpen(RenderNode node)
    {
        for (var n = node; n is not null; n = n.Parent)
            if (n.Element?.GetAttribute("data-bind-open") is { Length: > 0 } path && _model is not null)
            {
                var current = BindingEngine.Resolve(_model, path) as bool? ?? false;
                return BindingEngine.TrySet(_model, path, !current);
            }
        return false;
    }

    // A stepper (+/-) inside a number field: nudge the field's bound value by step*delta, clamped.
    private bool StepNumber(RenderNode node, string stepRaw)
    {
        if (_model is null || !int.TryParse(stepRaw, out var dir)) return false;
        for (var n = node; n is not null; n = n.Parent)
        {
            if (n.Element?.GetAttribute("data-bind-value") is not { Length: > 0 } path) continue;
            if (_focusKey == path) CommitBuffer(); // flush any in-progress edit before stepping
            var cur = BindingEngine.Resolve(_model, path) is { } v && double.TryParse(v.ToString(), out var d) ? d : 0;
            var step = double.TryParse(n.Element.GetAttribute("data-step"), out var s) ? s : 1;
            var next = cur + dir * step;
            if (double.TryParse(n.Element.GetAttribute("data-min"), out var min)) next = Math.Max(min, next);
            if (double.TryParse(n.Element.GetAttribute("data-max"), out var max)) next = Math.Min(max, next);
            // Keep integers integral so a bound int round-trips cleanly.
            var text = next == Math.Floor(next) ? ((long)next).ToString() : next.ToString();
            var ok = BindingEngine.TrySet(_model, path, text);
            if (_focusKey == path) { _editBuffer = text; _caret = text.Length; } // keep the buffer in sync with the step
            return ok;
        }
        return false;
    }

    // ---- field validation: permissive typing, validate on commit (blur/Enter) --------------
    // The philosophy across all fields: let the user type freely (invalid states show a red
    // border), and only validate/clamp when the field loses focus — so text stays editable.

    // Is the buffer currently valid for its field? Plain text: always. Numeric: parseable + in range.
    private bool BufferValid(string buf)
    {
        if (_focusNumeric)
        {
            if (!double.TryParse(buf, out var n)) return false;
            if ((_focusMin is { } mn && n < mn) || (_focusMax is { } mx && n > mx)) return false;
        }
        // required / pattern / minlength drive the red border mid-edit too, not just numeric range.
        return FieldValidation.Check(_focusRequired, _focusPattern, _focusMinLen, null, null, buf, null) is null;
    }

    // The value to write on commit, or null to leave the model unchanged (revert an unparseable buffer).
    private string? BufferCommit(string buf)
    {
        if (!_focusNumeric) return buf;
        if (!double.TryParse(buf, out var n)) return null; // e.g. "" or "abc" — keep the last good value
        if (_focusMin is { } mn) n = Math.Max(mn, n);
        if (_focusMax is { } mx) n = Math.Min(mx, n);
        return n == Math.Floor(n) ? ((long)n).ToString() : n.ToString();
    }

    // Validate and commit the current edit buffer to the model, then clear it (blur). Marks the field
    // "touched" so its inline error can show now that the user has left it.
    /// <summary>Append one entry to a comma-separated list at <paramref name="path"/>, refusing a
    /// duplicate. A comma-joined string is the list shape because it round-trips through the same
    /// binding a text field uses — a real collection would need the binder to write back into an
    /// element of it, which is a bigger change than a tag box is worth.</summary>
    private bool AppendTag(string path, string entry)
    {
        if (_model is null) return false;
        entry = entry.Replace(",", " ").Trim();          // a comma inside an entry would split it in two
        if (entry.Length == 0) return false;

        var current = BindingEngine.Resolve(_model, path)?.ToString() ?? "";
        foreach (var existing in current.Split(',', StringSplitOptions.RemoveEmptyEntries))
            if (string.Equals(existing.Trim(), entry, StringComparison.OrdinalIgnoreCase))
                return false;                            // already there: adding it twice is never meant

        return BindingEngine.TrySet(_model, path, current.Trim().Length == 0 ? entry : current + "," + entry);
    }

    /// <summary>Drop the last entry from a comma-separated list. Returns false when there is nothing
    /// to drop, so an empty tag box swallows nothing and Backspace stays inert rather than appearing
    /// to do something.</summary>
    private bool RemoveLastTag(string path)
    {
        if (_model is null) return false;
        var parts = (BindingEngine.Resolve(_model, path)?.ToString() ?? "")
            .Split(',', StringSplitOptions.RemoveEmptyEntries)
            .Select(p => p.Trim()).Where(p => p.Length > 0).ToList();
        if (parts.Count == 0) return false;
        parts.RemoveAt(parts.Count - 1);
        return BindingEngine.TrySet(_model, path, string.Join(",", parts));
    }

    private void CommitBuffer()
    {
        if (_focusKey is not null && _editBuffer is not null && _model is not null
            && BufferCommit(_editBuffer) is { } committed)
            BindingEngine.TrySet(_model, _focusKey, committed);
        if (_focusKey is not null) _touched.Add(_focusKey);
        _editBuffer = null;
    }

    // Inline validation: for each bound field with rules that is invalid AND has been visited (or the form
    // was submitted), flag it invalid and inject an error message after it. The focused field is left to
    // its mid-edit red border (no message while you're still typing in it).
    /// <summary>Is this field inside the named <c>&lt;cupri-form&gt;</c>? Walked rather than selected,
    /// because the caller already has the element and a selector per field would re-query the DOM.</summary>
    private static bool InForm(IElement field, string formName)
    {
        for (IElement? e = field; e is not null; e = e.ParentElement)
            if (e.GetAttribute("data-cupri-form") == formName) return true;
        return false;
    }

    private void ApplyValidation(IDocument dom)
    {
        foreach (var field in dom.QuerySelectorAll("[data-bind-value]"))
        {
            if (!FieldValidation.HasRules(field)) continue;
            var key = field.GetAttribute("data-bind-value")!;
            if (key == _focusKey) continue;
            // A field is revealed because it was visited, or because a submit asked for every error.
            // A SCOPED submit asks only for its own form's: without this a Validate("login") would
            // still light up the signup box beside it, which is the thing scoping exists to stop.
            var bySubmit = _validateAll && (_validateScope is null || InForm(field, _validateScope));
            if (!bySubmit && !_touched.Contains(key)) continue;
            if (FieldValidation.Evaluate(field, field.GetAttribute("value") ?? "") is not { } error) continue;

            field.SetAttribute("data-invalid", "");
            var msg = dom.CreateElement("div");
            msg.ClassName = "cupri-field-error";
            msg.TextContent = error;
            field.Parent?.InsertBefore(msg, field.NextSibling);
        }
    }

    /// <summary>Reveal every validated field's inline error (mark all fields touched) and re-render — call
    /// from a form's submit handler. Returns true when every field is currently valid.</summary>
    public bool ValidateAll() => ValidateScope(null);

    /// <summary>Validate only the fields inside one <c>&lt;cupri-form name="…"&gt;</c>, rather than
    /// every bound field on the page.
    ///
    /// <para>A page with two independent forms could not be validated a form at a time:
    /// <see cref="ValidateAll"/> is document-wide, so submitting the login box reported the
    /// half-finished signup box's errors as well — and showed them, since validation reveals every
    /// field it checks. Naming the form is how you say which one you meant.</para>
    ///
    /// <para>An unknown name validates nothing and returns true, which is the same answer a form with
    /// no rules gives.</para></summary>
    public bool Validate(string formName) => ValidateScope(formName);

    private bool ValidateScope(string? formName)
    {
        _validateScope = formName;
        _validateAll = true;
        Rebuild();
        if (_dom is null) return true;
        var fields = formName is null
            ? _dom.QuerySelectorAll("[data-bind-value]")
            : _dom.QuerySelectorAll($"[data-cupri-form=\"{formName}\"] [data-bind-value]");
        foreach (var field in fields)
            if (FieldValidation.HasRules(field) && FieldValidation.Evaluate(field, field.GetAttribute("value") ?? "") is not null)
                return false;
        return true;
    }

    // Which form's fields the pending "show every error" pass applies to (null = the whole document).
    // Without this a scoped Validate would still light up every field on the page, because the
    // message-injection pass below is what actually reveals them.
    private string? _validateScope;

    // The player a video-seek slider controls: the element marks itself data-video-role='seek'
    // and its enclosing <cupri-video> names the src. Null when it isn't a seek bar (or the video
    // has no player — no backend — in which case the bar is marked disabled anyway).
    private Media.IVideoPlayer? SeekPlayerOf(IElement el)
    {
        if (el.GetAttribute("data-video-role") != "seek") return null;
        return VideoPlayerOf(el);
    }

    private Media.IVideoPlayer? VolumePlayerOf(IElement el)
    {
        if (el.GetAttribute("data-video-role") != "volume") return null;
        return VideoPlayerOf(el);
    }

    private Media.IVideoPlayer? VideoPlayerOf(IElement el)
    {
        if (el.GetAttribute("aria-disabled") == "true") return null;
        for (var e = (IElement?)el; e is not null; e = e.ParentElement)
            if (e.GetAttribute("data-cupri-video") is { Length: > 0 } src && _videoPlayers.TryGetValue(src, out var p))
                return p;
        return null;
    }

    private void NotifyVideoPlaybackStateFor(Media.IVideoPlayer player)
    {
        foreach (var (source, candidate) in _videoPlayers)
            if (ReferenceEquals(candidate, player))
            {
                NotifyVideoPlaybackState(source, player);
                return;
            }
    }

    private void SyncVideoControlsFor(Media.IVideoPlayer player)
    {
        if (_dom is null) return;
        foreach (var video in _dom.QuerySelectorAll("[data-cupri-video]"))
            if (video.GetAttribute("data-cupri-video") is { Length: > 0 } source
                && _videoPlayers.TryGetValue(source, out var candidate)
                && ReferenceEquals(candidate, player))
                Components.Controls.VideoComponent.SyncControls(video, player);
    }

    // Begin a slider interaction: cache its geometry so drag-moves don't need the node.
    private bool StartSliderDrag(RenderNode node, IElement el, float x, float y)
    {
        // The video seek bar: same geometry mapping, but the value goes to the PLAYER (there is
        // no model path). Scrubbing works because Position-setting presents the landing frame.
        if (SeekPlayerOf(el) is { } seekPlayer)
        {
            var sBox = HitTesting.ScreenBox(node);
            _dragging = true;
            _dragX0 = sBox.X;
            _dragPad = node.ContentLeftInset;
            _dragInnerW = sBox.W - node.HorizontalInsets;
            _dragMin = 0;
            _dragMax = Math.Max(seekPlayer.Duration, 0.01);
            _dragPath = null;
            _dragClampMin = _dragClampMax = null;
            _dragSeek = seekPlayer;
            _dragVolume = null;
            _dragVertical = false;
            return ApplySliderValue(x, y);
        }

        if (VolumePlayerOf(el) is { } volumePlayer)
        {
            var sBox = HitTesting.ScreenBox(node);
            _dragging = true;
            _dragY0 = sBox.Y;
            _dragVerticalPad = node.ContentTopInset;
            _dragInnerH = sBox.H - node.VerticalInsets;
            _dragMin = 0;
            _dragMax = 100;
            _dragPath = null;
            _dragClampMin = _dragClampMax = null;
            _dragSeek = null;
            _dragVolume = volumePlayer;
            _dragVertical = true;
            return ApplySliderValue(x, y);
        }

        var path = el.GetAttribute("data-bind-value");
        if (path is null || _model is null) return false;

        // A thumb may take its geometry from an ancestor TRACK instead of itself. A range slider has
        // two thumbs sharing one track, so each is its own role=slider — separately focusable, with
        // its own aria-valuenow, and nudged by the existing arrow handling — but mapping the pointer
        // across an 18px thumb would make it undraggable. The track is the scale; the thumb is just
        // the grab handle.
        var geomNode = node;
        for (var p = node; p is not null; p = p.Parent)
            if (p.Element?.HasAttribute("data-slider-track") == true) { geomNode = p; break; }

        // Box AND insets both come from whichever node supplies the scale — mixing the track's box
        // with the thumb's padding would offset every value by the thumb's own inset.
        var box = HitTesting.AbsoluteBox(geomNode);
        _dragging = true;
        _dragX0 = box.X;
        _dragPad = geomNode.ContentLeftInset;
        _dragInnerW = box.W - geomNode.HorizontalInsets;
        // min/max are the SCALE — what the track's width represents. They must stay the full range
        // even for a thumb that cannot reach all of it, or the pointer stops landing where you point:
        // scaling a range thumb across only its permitted span put a drag to 60% of the track at 60%
        // of what was left, which is a different number and visibly wrong under the cursor.
        _dragMin = ParseAttr(el, "min", 0);
        _dragMax = ParseAttr(el, "max", 100);
        // …and the LIMIT is separate, for a thumb bounded by something other than the scale — the
        // other thumb of a range. Absent on an ordinary slider, where the scale is the limit.
        _dragClampMin = el.HasAttribute("data-clamp-min") ? ParseAttr(el, "data-clamp-min", _dragMin) : null;
        _dragClampMax = el.HasAttribute("data-clamp-max") ? ParseAttr(el, "data-clamp-max", _dragMax) : null;
        _dragPath = path;
        _dragSeek = null;
        _dragVolume = null;
        _dragVertical = false;
        _dragUndecided = false;

        // BOTH THUMBS ON THE SAME VALUE. Only the one painted last is hit-testable there, so every
        // press would grab that same thumb and the other could never be moved again — a range dragged
        // shut is a range that stays shut. Which thumb was meant is genuinely unknowable at press
        // time, so the choice waits for the first move: pull left and you meant the low thumb, pull
        // right and you meant the high one. Nothing is written until then, so a press that never moves
        // changes nothing.
        //
        // (The alternative — let them cross and swap which is which — reaches the same end state, but
        // swaps the labels under the finger mid-drag and gives up the no-crossing guarantee for every
        // other drag as well. Deciding by direction costs one deferred frame and changes nothing else.)
        var side = el.GetAttribute("data-drag-side");
        if (el.GetAttribute("data-peer-path") is { Length: > 0 } peerPath
            && (side == "low" || side == "high")
            && BindingEngine.Resolve(_model, peerPath) is { } peerRaw
            && double.TryParse(peerRaw.ToString(), System.Globalization.NumberStyles.Any,
                               CultureInfo.InvariantCulture, out var peerValue))
        {
            var mine = ParseAttr(el, "aria-valuenow", double.NaN);
            if (!double.IsNaN(mine) && Math.Abs(mine - peerValue) < 0.5)
            {
                _dragUndecided = true;
                _dragPressX = x;
                _dragSharedValue = mine;
                _dragLowPath = side == "low" ? path : peerPath;
                _dragHighPath = side == "low" ? peerPath : path;
                _dragPath = null;                    // decided on the first move, not now
                return true;
            }
        }
        return ApplySliderValue(x, y);
    }

    // A press that landed where both range thumbs sit. Which one is being dragged is decided by the
    // direction of the first move, so these hold the candidates until then.
    private bool _dragUndecided;
    private string? _dragLowPath, _dragHighPath;
    private float _dragPressX;
    private double _dragSharedValue;

    /// <summary>Resolve a deferred range drag once the pointer has committed to a direction. Returns
    /// false while the movement is still too small to read as one, which leaves both thumbs alone —
    /// the alternative is guessing on the first stray pixel and moving the wrong one.</summary>
    private bool DecideRangeThumb(float x)
    {
        const float threshold = 2f;               // below this a "drag" is hand tremor, not intent
        var dx = x - _dragPressX;
        if (MathF.Abs(dx) < threshold) return false;

        var goingLeft = dx < 0;
        _dragPath = goingLeft ? _dragLowPath : _dragHighPath;
        // The thumb left behind is the bound: neither may pass the point they were sharing.
        _dragClampMin = goingLeft ? null : _dragSharedValue;
        _dragClampMax = goingLeft ? _dragSharedValue : null;
        _dragUndecided = false;
        return _dragPath is not null;
    }

    private Media.IVideoPlayer? _dragSeek; // the seek bar's player while a scrub drag is live
    private Media.IVideoPlayer? _dragVolume; // the volume slider's player while a drag is live
    private bool _dragVertical;
    private float _dragY0, _dragVerticalPad, _dragInnerH;
    // A bound the dragged thumb may not pass, distinct from the scale it is measured on.
    private double? _dragClampMin, _dragClampMax;

    private bool ApplySliderValue(float x, float y)
    {
        // A deferred range drag decides which thumb it is on the first real movement.
        if (_dragUndecided && !DecideRangeThumb(x)) return false;

        var ratio = _dragVertical
            ? (_dragInnerH > 0 ? 1 - Math.Clamp((y - _dragY0 - _dragVerticalPad) / _dragInnerH, 0, 1) : 0)
            : (_dragInnerW > 0 ? Math.Clamp((x - _dragX0 - _dragPad) / _dragInnerW, 0, 1) : 0);
        var value = _dragMin + ratio * (_dragMax - _dragMin);
        // A thumb may be limited by something other than the scale — the other thumb of a range.
        if (_dragClampMin is { } lo) value = Math.Max(value, lo);
        if (_dragClampMax is { } hi) value = Math.Min(value, hi);
        if (_dragSeek is { } seek)
        {
            seek.Position = value;   // unrounded: sub-second scrubbing
            Rebuild();               // clocks + fill track the thumb while dragging
            return true;
        }
        if (_dragVolume is { } volume)
        {
            volume.Volume = value / 100;
            // Keep the current DOM and its hover ancestry while the pointer moves through this
            // out-of-flow popup. Re-parsing the template would hide it before it could be hit-tested.
            SyncVideoControlsFor(volume);
            ReStyle();
            return true;
        }
        if (_dragPath is null || _model is null) return false;
        return BindingEngine.TrySet(_model, _dragPath, Math.Round(value));
    }

    /// <summary>Pointer move: drag a slider, or update :hover. Returns true if a repaint is needed.</summary>
    // Grab a card by its handle: record the source column, every column in its board group (all
    // .cupri-reorder lists under a shared .cupri-board — else just this list), each column's cards and
    // their mid-lines + X-span for hit-testing which column/slot the pointer is over as it's dragged.
    private bool StartReorder(RenderNode handle, float x, float y)
    {
        RenderNode? item = handle;
        while (item is not null && item.Element?.ClassList.Contains("cupri-reorder-item") != true) item = item.Parent;
        if (item?.Parent is not { } list) return false;

        RenderNode? board = list;
        while (board is not null && board.Element?.ClassList.Contains("cupri-board") != true) board = board.Parent;
        var lists = new List<RenderNode>();
        if (board is not null) CollectReorderLists(board, lists); else lists.Add(list);

        var cols = new List<ReorderCol>();
        var all = new List<RenderNode>();
        int fromCol = -1, from = -1;
        for (var ci = 0; ci < lists.Count; ci++)
        {
            var items = new List<RenderNode>();
            foreach (var c in lists[ci].Children) if (c.Element?.ClassList.Contains("cupri-reorder-item") == true) items.Add(c);
            // ScreenBox, not AbsoluteBox: the pointer these mids are compared against is in SCREEN
            // space. Inside a scrolled page the unscrolled boxes sit below where the pointer can
            // reach — the row lifted and followed, but the target slot never changed, so the drop
            // was a silent no-op (the field report: "drag row doesn't work").
            var mids = new float[items.Count];
            for (var i = 0; i < items.Count; i++) { var b = HitTesting.ScreenBox(items[i]); mids[i] = b.Y + b.H / 2f; }
            var lb = HitTesting.ScreenBox(lists[ci]);
            cols.Add(new ReorderCol(lists[ci], items, mids, lb.X, lb.X + lb.W));
            all.AddRange(items);
            var idx = items.IndexOf(item);
            if (idx >= 0) { fromCol = ci; from = idx; }
        }
        if (fromCol < 0) return false;

        _reorderCols = cols; _reorderItems = all; _reorderList = list; _reorderCard = item;
        _reorderFromCol = _reorderToCol = fromCol; _reorderFrom = _reorderTo = from;
        _reorderX0 = x; _reorderY0 = y;
        // How far the other cards slide to open/close the gap = the dragged card's own footprint (its
        // height + the list gap), NOT the distance between the first two cards — which overshoots when a
        // card wraps to a taller height, sliding the rest off the top of the column and leaving a gap below.
        var srcCol = cols[fromCol];
        var gap = srcCol.Items.Count >= 2
            ? MathF.Max(0f, (srcCol.Mids[1] - srcCol.Mids[0]) - (srcCol.Items[0].Height + srcCol.Items[1].Height) / 2f)
            : 8f;
        _reorderShift = item.Height + gap;
        _reorderAnimT = double.NaN;
        item.Dragging = true;
        return true;
    }

    // Every .cupri-reorder list under a board (a found list is a column — don't descend into its cards).
    private static void CollectReorderLists(RenderNode n, List<RenderNode> outp)
    {
        foreach (var c in n.Children)
            if (c.Element?.ClassList.Contains("cupri-reorder") == true) outp.Add(c);
            else CollectReorderLists(c, outp);
    }

    // Dragging: the lifted card follows the pointer (both axes, so it can cross columns); the column under
    // the pointer opens a gap at the drop slot and the source column closes the one the card left. Paint-time.
    private bool MoveReorder(float x, float y)
    {
        if (_reorderCols is not { } cols || _reorderCard is not { } card) return false;
        card.DragOffsetX = x - _reorderX0;
        card.DragOffsetY = y - _reorderY0;

        // Target column: the one whose X-span holds the pointer, else the nearest by centre.
        var toCol = _reorderFromCol; var best = float.MaxValue;
        for (var ci = 0; ci < cols.Count; ci++)
        {
            if (x >= cols[ci].Left && x < cols[ci].Right) { toCol = ci; best = -1; break; }
            var d = MathF.Abs(x - (cols[ci].Left + cols[ci].Right) / 2f);
            if (best >= 0 && d < best) { best = d; toCol = ci; }
        }

        // Target slot in that column, from the pointer's Y against the column's card mid-lines.
        var mids = cols[toCol].Mids;
        int to;
        if (toCol == _reorderFromCol)
        {
            to = _reorderFrom;                                                   // within the source column
            for (var i = _reorderFrom + 1; i < mids.Length && y > mids[i]; i++) to = i;
            for (var i = _reorderFrom - 1; i >= 0 && y < mids[i]; i--) to = i;
        }
        else { to = 0; for (var i = 0; i < mids.Length; i++) if (y > mids[i]) to = i + 1; } // into another column
        _reorderToCol = toCol; _reorderTo = to;

        ApplyReorderGaps();
        return true;
    }

    // Slide each card toward its gap target: within the source column the cards between the source and target
    // slots shift one place; across columns the source closes (cards after the origin move up) and the target
    // opens (cards at/after the drop move down). The lifted card is skipped — it tracks the pointer.
    private void ApplyReorderGaps()
    {
        if (_reorderCols is not { } cols) return;
        for (var ci = 0; ci < cols.Count; ci++)
        {
            var items = cols[ci].Items;
            for (var i = 0; i < items.Count; i++)
            {
                if (items[i].Dragging) continue;
                float t;
                if (ci == _reorderFromCol && ci == _reorderToCol)
                    t = _reorderTo > _reorderFrom && i > _reorderFrom && i <= _reorderTo ? -_reorderShift
                      : _reorderTo < _reorderFrom && i >= _reorderTo && i < _reorderFrom ? _reorderShift : 0f;
                else if (ci == _reorderFromCol) t = i > _reorderFrom ? -_reorderShift : 0f;   // source closes
                else if (ci == _reorderToCol)   t = i >= _reorderTo ? _reorderShift : 0f;      // target opens
                else t = 0f;
                items[i].DragTargetY = t;
            }
        }
    }

    private string? HoveredVolumeSource()
    {
        if (!_hoverChain.Any(element => element.ClassList.Contains("cupri-video-volume"))) return null;
        return _hoverChain.Select(element => element.GetAttribute("data-cupri-video"))
            .FirstOrDefault(source => !string.IsNullOrEmpty(source));
    }

    private static void RestoreHoveredVolume(IDocument dom, string? source)
    {
        if (source is null) return;
        foreach (var volume in dom.QuerySelectorAll(".cupri-video-volume"))
            for (var parent = volume.ParentElement; parent is not null; parent = parent.ParentElement)
                if (string.Equals(parent.GetAttribute("data-cupri-video"), source, StringComparison.Ordinal))
                {
                    volume.SetAttribute("data-hover", "");
                    return;
                }
    }

    // Ease each shifting row toward its target offset (the lifted row is skipped — it tracks the pointer).
    // Returns true while any row is still moving, which keeps the host's frame loop ticking mid-drag.
    private bool EaseReorder(double now)
    {
        if (_reorderItems is not { } items) return false;
        var dt = StepDt(ref _reorderAnimT, now);
        var f = (float)(1 - Math.Exp(-dt * 18)); // frame-rate-independent smoothing
        var moving = false;
        foreach (var it in items)
        {
            if (it.Dragging) continue;
            var diff = it.DragTargetY - it.DragOffsetY;
            if (MathF.Abs(diff) < 0.4f) { it.DragOffsetY = it.DragTargetY; continue; }
            it.DragOffsetY += diff * f;
            moving = true;
        }
        return moving;
    }

    /// <summary>True while a reorder drag's rows are still sliding toward their gap — keeps the host
    /// rendering between pointer moves so the slide eases instead of snapping.</summary>
    public bool ReorderEasing
    {
        get
        {
            if (_reorderItems is not { } items) return false;
            foreach (var it in items) if (!it.Dragging && MathF.Abs(it.DragTargetY - it.DragOffsetY) > 0.4f) return true;
            return false;
        }
    }

    // A rebuild replaces every RenderNode, so any node the pointer was mid-drag on is now orphaned. The
    // paint-time drags (reorder / split / resize / scrollbar) hold references to those dead nodes — drop
    // them, or pointer-moves keep routing to a drag that no longer paints (the reorder row looks stuck or
    // stacked on its neighbours and :hover stops updating) until some unrelated event clears it. This is
    // the safety net for a missed pointer-up (released off-window) or a rebuild landing mid-drag. Any
    // committed size/ratio was already carried across by CaptureScroll, so nothing visible is lost. The
    // slider drag (_dragging) is deliberately NOT reset: it rebuilds on every move by design and re-finds
    // its node, so it must survive a rebuild.
    private void CancelOrphanedPointerDrags()
    {
        _reorderList = null; _reorderItems = null; _reorderCols = null; _reorderCard = null;
        _splitA = _splitB = null;
        _resizeDrag = null;
        _scrollDrag = null;
    }

    // Drop: clear the offsets and, if the card landed in a new column/slot, fire the reorder event (which
    // moves it in the model and rebuilds). A no-op drop just repaints the offsets away.
    private void EndReorder()
    {
        if (_reorderItems is { } items)
            foreach (var it in items) { it.DragOffsetX = 0f; it.DragOffsetY = 0f; it.DragTargetY = 0f; it.Dragging = false; }
        var cols = _reorderCols;
        var (fromCol, from, toCol, to) = (_reorderFromCol, _reorderFrom, _reorderToCol, _reorderTo);
        _reorderList = null; _reorderItems = null; _reorderCols = null; _reorderCard = null;
        if (cols is null) return;
        var fromEl = cols[fromCol].List.Element;
        var toEl = cols[toCol].List.Element;
        if ((toCol != fromCol || to != from) && fromEl is not null && toEl is not null)
        { _onReorder?.Invoke(new ReorderEvent(fromEl, from, to, toEl)); Rebuild(); }
    }

    // Keyboard reorder: move the focused row's item one slot (↑ up / ↓ down), commit via OnReorder, and
    // keep focus on the moved row so repeated presses keep moving it — the keyboard equivalent of the drag.
    private bool KeyboardReorder(RenderNode handle, int dir)
    {
        RenderNode? item = handle;
        while (item is not null && item.Element?.ClassList.Contains("cupri-reorder-item") != true) item = item.Parent;
        if (item?.Parent is not { } list || list.Element is not { } listEl) return false;

        var items = new List<RenderNode>();
        foreach (var c in list.Children) if (c.Element?.ClassList.Contains("cupri-reorder-item") == true) items.Add(c);
        var from = items.IndexOf(item);
        var to = Math.Clamp(from + dir, 0, items.Count - 1);
        if (from < 0 || to == from) return true; // already at an edge — consume the key

        _onReorder?.Invoke(new ReorderEvent(listEl, from, to, listEl)); // keyboard reorder stays within one list
        Rebuild();
        FocusReorderGrip(to);
        return true;
    }

    // After a keyboard move + rebuild, put focus back on the grip of the row now at slot `nth`.
    private void FocusReorderGrip(int nth)
    {
        RenderNode? container = null;
        void FindC(RenderNode n) { if (container is null && n.Element?.ClassList.Contains("cupri-reorder") == true) container = n; foreach (var c in n.Children) FindC(c); }
        FindC(_root);
        if (container is null) return;

        var rows = new List<RenderNode>();
        foreach (var c in container.Children) if (c.Element?.ClassList.Contains("cupri-reorder-item") == true) rows.Add(c);
        if (nth < 0 || nth >= rows.Count) return;

        RenderNode? grip = null;
        void FindG(RenderNode n) { if (grip is null && n.Element?.ClassList.Contains("cupri-reorder-handle") == true) grip = n; foreach (var c in n.Children) FindG(c); }
        FindG(rows[nth]);
        if (grip is null) return;

        var idx = Focusables().FindIndex(n => ReferenceEquals(n, grip));
        if (idx >= 0) { _kbIndex = idx; _focusVisible = true; }
    }

    // Tree: expand/collapse the focused item by toggling its twist, but only when it isn't already in the
    // requested state (→ expands a closed item, ← collapses an open one; otherwise the key is consumed).
    private bool TreeExpand(RenderNode twist, bool expand)
    {
        RenderNode? item = twist;
        while (item is not null && item.Element?.HasAttribute("aria-expanded") != true) item = item.Parent;
        if (item?.Element is not { } el) return true;
        var expanded = el.GetAttribute("aria-expanded") == "true";
        return expand == expanded || ActivateFocused(); // already there → consume; else toggle the twist
    }

    // Grab a split divider: find the panels either side of it, and cache their sizes + total grow so the
    // drag can trade size between just those two while the rest of the split stays put.
    private bool StartSplit(RenderNode divider, float x, float y)
    {
        if (divider.Parent is not { } split) return false;
        var kids = split.Children;
        var di = kids.IndexOf(divider);
        RenderNode? a = null, b = null;
        for (var i = di - 1; i >= 0; i--) if (kids[i].Element?.ClassList.Contains("cupri-split-panel") == true) { a = kids[i]; break; }
        for (var i = di + 1; i < kids.Count; i++) if (kids[i].Element?.ClassList.Contains("cupri-split-panel") == true) { b = kids[i]; break; }
        if (a is null || b is null) return false;

        _splitVertical = split.Element?.ClassList.Contains("vertical") == true;
        _splitA = a; _splitB = b;
        _splitStart = _splitVertical ? y : x;
        _splitPA0 = _splitVertical ? a.Height : a.Width;
        _splitPB0 = _splitVertical ? b.Height : b.Width;
        _splitGSum = (a.SplitGrow ?? a.Style.FlexGrow) + (b.SplitGrow ?? b.Style.FlexGrow);
        return true;
    }

    // Trade size between the two panels by the drag delta, clamped so neither collapses; re-express as
    // flex-grow (their sum unchanged) so layout redistributes and everything else holds.
    private bool MoveSplit(float x, float y)
    {
        if (_splitA is not { } a || _splitB is not { } b) return false;
        var total = _splitPA0 + _splitPB0;
        if (total <= 1f || _splitGSum <= 0f) return true;
        var delta = (_splitVertical ? y : x) - _splitStart;
        var newPA = Math.Clamp(_splitPA0 + delta, 40f, total - 40f);
        a.SplitGrow = _splitGSum * newPA / total;
        b.SplitGrow = _splitGSum - a.SplitGrow.Value;
        return true; // re-layout on repaint; no rebuild
    }

    // Grab a resizable table's column boundary: the press must be on a header cell (of a table marked
    // data-cupri-colresize), within ~7px of that cell's right edge, and not on the last column (which is
    // left flexible). Caches the column's content width so the drag is jump-free (flex-basis is content-box).
    private bool StartColumnResize(RenderNode cell, float x)
    {
        if (_model is null || ColumnBoundaryAt(cell, x) is not { } at) return false;
        var (table, col) = at;
        _colPath = table.Element!.GetAttribute("data-cupri-colresize")!;
        _colIndex = col; _colStartX = x;
        _colStartW = cell.ContentBoxWidth;                            // flex-basis we write is content-box
        _colList = (table.Element.GetAttribute("resize") ?? "").Split(',');

        // How wide this column may become: the table's content box, less what the OTHER columns need —
        // the ones to its left keep the width they have, the ones to its right keep at least the floor.
        // Without this a column could be dragged far past the table, collapsing every other column and
        // overflowing the container (dragging one boundary right made a 360px table 828px wide).
        var cells = cell.Parent!.Children.Where(c => c.Element?.LocalName == "cupri-cell").ToList();
        var before = 0f;
        for (var i = 0; i < col && i < cells.Count; i++) before += cells[i].Width;
        var after = Math.Max(0, cells.Count - col - 1);
        // Reserve in BORDER-box terms (what actually occupies the row), then convert the remainder back
        // to the content width we write as flex-basis. Cells share the component's padding, so this
        // cell's insets stand in for the others'.
        var insets = cell.Width - cell.ContentBoxWidth;               // this cell's own padding/border
        var free = table.ContentBoxWidth - before - after * (MinColumnW + insets);
        _colMaxW = Math.Max(MinColumnW, free - insets);
        return true;
    }

    // Is the pointer on a resizable table's column boundary — a non-last header cell's right edge (±7px)?
    // Returns the table node + column index if so. Shared by the grab (StartColumnResize) and CursorAt.
    private static (RenderNode Table, int Col)? ColumnBoundaryAt(RenderNode cell, float x)
    {
        if (cell.Element is not { LocalName: "cupri-cell" } ce) return null;
        if (ce.GetAttribute("data-col") is not { } cs || !int.TryParse(cs, out var col)) return null;
        if (cell.Parent?.Element?.ClassList.Contains("header") != true) return null;

        RenderNode? table = cell.Parent;
        while (table is not null && table.Element?.GetAttribute("data-cupri-colresize") is not { Length: > 0 }) table = table.Parent;
        if (table is null) return null;

        var lastCol = cell.Parent!.Children.Count(c => c.Element?.LocalName == "cupri-cell") - 1;
        if (col >= lastCol) return null;                              // the last column fills remaining width

        var box = HitTesting.AbsoluteBox(cell);
        return x >= box.X + box.W - 7f && x <= box.X + box.W + 7f ? (table, col) : null;
    }

    // Write the dragged column's new content width into the bound list and rebuild; Expand re-applies it to
    // every row's matching cell, so the whole column tracks the pointer in step (like the slider drag).
    private bool MoveColumnResize(float x)
    {
        if (_colPath is null || _model is null) return false;
        var w = Math.Clamp(_colStartW + (x - _colStartX), MinColumnW, _colMaxW);
        var list = _colList.ToList();
        while (list.Count <= _colIndex) list.Add("");
        list[_colIndex] = ((int)MathF.Round(w)).ToString(System.Globalization.CultureInfo.InvariantCulture);
        BindingEngine.TrySet(_model, _colPath, string.Join(',', list));
        RebuildAfterInput();
        return true;
    }

    public bool DispatchPointerMove(float x, float y) => Bump(DispatchPointerMoveCore(Zc(x), Zc(y)));
    private bool DispatchPointerMoveCore(float x, float y) => TrackPointer(x, y) | PointerMoveCore(x, y);

    // iMouse. Recorded before anything can return early, and reported as a change only while a
    // shader on screen reads it — otherwise every pointer move would repaint every document.
    private bool TrackPointer(float x, float y)
    {
        var moved = x != _pointerX || y != _pointerY;
        _pointerX = x; _pointerY = y;
        return moved && _shadersUsePointer;
    }

    private bool PointerMoveCore(float x, float y)
    {
        EnsureLaidOut();
        // A mouse has no tap, and MOVING is the gesture that asks for a hidden control bar back —
        // clicking to see the controls would be a click the user did not mean to spend. Deliberately
        // not consumed: hover still has to reach whatever is under the pointer. The reveal also
        // re-arms the countdown, so the bar follows the pointer's activity and leaves again once it
        // stops.
        RevealFullscreenVideoControls();
        // Which scrollbar the pointer is over, before anything else looks at the position. While a
        // thumb is being dragged the pointer may well have left the column — the bar stays hot,
        // because the gesture is still about it.
        var hotChanged = SetScrollbarHot(_scrollDrag is { } bar ? PathOf(bar)
                                         : ScrollTrackAt(x, y) is { } track ? PathOf(track) : null);
        if (_colPath is not null) return MoveColumnResize(x) || hotChanged;
        // Before the text-selection drag below: once a pan has engaged, the gesture is a pan.
        if (_panPath is not null && MovePan(x, y)) return true;
        if (_splitA is not null) return MoveSplit(x, y);
        if (_reorderItems is not null) return MoveReorder(x, y);
        if (_resizeDrag is { } rz)
        {
            var mode = rz.Style.Resize;
            if (mode is ResizeMode.Both or ResizeMode.Horizontal)
                rz.ResizeW = ClampResize(rz, _resizeW0 + (x - _resizeX0), horizontal: true);
            if (mode is ResizeMode.Both or ResizeMode.Vertical)
                rz.ResizeH = ClampResize(rz, _resizeH0 + (y - _resizeY0), horizontal: false);
            return true; // re-layout on repaint; no rebuild
        }
        if (_scrollDrag is { } sd)
        {
            var boxH = sd.ContentBoxHeight;
            var thumbH = MathF.Max(28f, boxH * boxH / sd.ScrollContentHeight);
            var travel = boxH - thumbH;
            if (travel > 0.5f)
                sd.ScrollY = Math.Clamp(_scrollDragScroll0 + (y - _scrollDragY0) / travel * sd.MaxScrollY, 0, sd.MaxScrollY);
            // If it's a virtual list, re-windowing rebuilds the tree — which runs CancelOrphanedPointerDrags
            // and drops _scrollDrag, so the drag would die after one frame. Re-link to the rebuilt scroller
            // by its stable data-virtual-key so the thumb keeps tracking the pointer.
            var vkey = sd.Element?.GetAttribute("data-virtual-key");
            if (RewindowVirtual(sd) && vkey is { Length: > 0 })
                _scrollDrag = FindByVirtualKey(_root, vkey);
            ScrolledOnly();
            return true;          // scroll is paint-time → repaint (RewindowVirtual rebuilds if needed)
        }
        // Dragging the window by a data-window-drag element. The press point is NOT updated as we go:
        // once the host has moved the window, the pointer is back over the point it grabbed, so the
        // next event's distance is measured from the same origin again. Updating it would halve every
        // movement. Rounded to whole pixels because a window position is an integer.
        if (_windowDrag)
        {
            var dx = (int)MathF.Round(x - _windowDragX);
            var dy = (int)MathF.Round(y - _windowDragY);
            if (dx != 0 || dy != 0) WindowMoveRequested?.Invoke(new Interaction.WindowMove(dx, dy));
            return false;                        // the window moved; nothing in the document changed
        }
        if (_dragging)
        {
            // A slider write rebuilds the document. Preserve the drag pointer, not the position
            // from before the press, so an out-of-flow hover popup remains hovered under the
            // pointer throughout the drag and after release.
            _lastHitX = x;
            _lastHitY = y;
            if (!ApplySliderValue(x, y)) return false;
            if (_dragVolume is null) RebuildAfterInput();
            return true;
        }
        // Drag-select text: extend the selection caret to the pointer (anchor stays put).
        if (_textDrag && _focusKey is not null && FocusedNode() is { } field)
        {
            _caret = CaretFromPoint(field, FindCaretAnchor(field) ?? field, x, y);
            _caretGoalX = null;   // a click sets a new column for any vertical move that follows
            _caretMoved = true; // auto-scroll if the drag runs past the visible edge
            return true; // caret/selection only → repaint, no rebuild
        }
        // A move that got this far did nothing but hover. If hovering only changed paint, say so
        // to the Bump that follows, so the frame it asks for does not lay the document out again
        // to draw a button in another colour.
        var hovered = UpdateHover(x, y);
        _bumpKeepsLayout = hovered && _hoverKeptLayout;
        return hovered;
    }

    /// <summary>Pointer up: end any slider drag, scrollbar drag, or text drag-select.</summary>
    /// <summary>Pointer released: end any drag and clear the :active press. Returns true if the press
    /// state cleared (→ repaint needed to un-press).</summary>
    public bool DispatchPointerUp(float x, float y) => Bump(DispatchPointerUpCore(Zc(x), Zc(y)));
    private bool DispatchPointerUpCore(float x, float y) => ReleasePointer(x, y) | PointerUpCore(x, y);

    private bool ReleasePointer(float x, float y)
    {
        var was = _pointerDown;
        _pointerDown = false; _pointerX = x; _pointerY = y;
        return was && _shadersUsePointer;
    }

    private bool PointerUpCore(float x, float y)
    {
        if (_reorderItems is not null) { EndReorder(); return true; }
        if (_splitA is not null) { _splitA = null; _splitB = null; return true; }
        if (_colPath is not null) { _colPath = null; return true; }
        var activated = ResolvePendingActivation();
        _panPath = null; _panEngaged = false;
        if (_dragVolume is { } volume) NotifyVideoPlaybackStateFor(volume);
        _dragging = false; _dragSeek = null; _dragVolume = null; _dragUndecided = false; _windowDrag = false; _textDrag = false; _scrollDrag = null; _resizeDrag = null;
        return ClearActive() | activated;
    }

    /// <summary>
    /// The release half of <see cref="Interaction.PointerActivation.OnRelease"/>: activate what the
    /// press landed on, unless the press turned into a pan or a drag.
    ///
    /// <para>Activation uses the PRESS coordinates, not the release ones — the pointer may have
    /// wobbled inside the slop, and the user pressed what they first pointed at. That is the same
    /// rule <c>TouchInput.Up</c> applies to a tap, deliberately, so the two paths cannot drift.</para>
    /// </summary>
    private bool ResolvePendingActivation()
    {
        if (_pendingActivation is not { } path) return false;
        _pendingActivation = null;
        if (_panEngaged || _textDrag || _dragging || _scrollDrag is not null || _resizeDrag is not null)
            return false;                                   // it became a gesture, so it was never a click
        if (NodeAtPath(path) is not { } hit) return false;  // the element went away under the press

        var label = Observing ? ControlName(hit) : null;
        var handled = ActivateFrom(hit, _pendingX, _pendingY);
        if (handled) Note(Interaction.InputAction.Activate, label);
        else if (ActivateLabel(hit) is { } labelled)
        {
            _kbIndex = FocusableIndexOf(labelled);
            handled = true;
        }
        if (handled) Rebuild();
        return handled;
    }

    /// <summary>Scroll wheel: scroll the nearest scrollable element under the pointer by pixels.</summary>
    public bool DispatchWheel(float x, float y, float pixelDelta) => DispatchWheel(x, y, pixelDelta, 0f);

    /// <summary>Scroll under the pointer, on either axis. <paramref name="horizontalDelta"/> is
    /// positive-right, matching the vertical convention (positive-down); a touch drag supplies both
    /// so a box that overflows diagonally follows the finger.</summary>
    public bool DispatchWheel(float x, float y, float pixelDelta, float horizontalDelta) =>
        Outermost
            ? Observe(Interaction.InputSource.Pointer, $"wheel {pixelDelta:0}", Interaction.InputRoute.Navigate,
                      () => WheelObserved(x, y, pixelDelta, horizontalDelta))
            : Bump(DispatchWheelCore(Zc(x), Zc(y), pixelDelta, horizontalDelta));

    // A handled wheel scrolled something; no single site inside owns that, so it is named here.
    private bool WheelObserved(float x, float y, float pixelDelta, float horizontalDelta)
    {
        var handled = Bump(DispatchWheelCore(Zc(x), Zc(y), pixelDelta, horizontalDelta));
        if (handled) Note(Interaction.InputAction.Scroll);
        return handled;
    }

    /// <summary>Scroll the scrollers CAPTURED at gesture start (from <see cref="ScrollTargetAt"/>)
    /// rather than whatever currently lies under the finger.
    ///
    /// A wheel is dispatched at a live pointer, so re-resolving the target per event is right for a
    /// mouse. A touch drag is the opposite: the finger holds one point while the CONTENT moves
    /// beneath it. Re-hit-testing then hands the gesture to whatever happens to slide under that
    /// point — dragging the page from well above a virtualised list would scroll the page until the
    /// list arrived under the finger, at which point the list silently took over the drag.
    ///
    /// The axes are captured separately because the nearest sideways scroller is rarely the nearest
    /// vertical one.</summary>
    public bool ScrollCaptured(string? verticalPath, string? horizontalPath,
                               float pixelDelta, float horizontalDelta)
    {
        EnsureLaidOut();
        DismissContextMenuForScroll();
        return Bump(ScrollCore(horizontalPath is null ? null : NodeAtPath(horizontalPath),
                               verticalPath is null ? null : NodeAtPath(verticalPath),
                               pixelDelta, horizontalDelta));
    }

    private void DismissContextMenuForScroll()
    {
        if (_ctxOpen || _ctxCustomIndex >= 0) { _ctxOpen = false; _ctxCustomIndex = -1; Rebuild(); }
    }

    private bool DispatchWheelCore(float x, float y, float pixelDelta, float horizontalDelta)
    {
        EnsureLaidOut();
        DismissContextMenuForScroll();
        if (DispatchAuthoredWheel(x, y, pixelDelta, horizontalDelta)) return true;
        var hit = HitTesting.HitTest(_root, x, y);
        return ScrollCore(hit, hit, pixelDelta, horizontalDelta);
    }

    /// <summary>The chaining itself, shared by the pointer-resolved and path-resolved entry points.
    /// Each axis starts from its own node and chains outward through ancestors.</summary>
    private bool ScrollCore(RenderNode? xStart, RenderNode? yStart, float pixelDelta, float horizontalDelta)
    {
        var hit = xStart;
        var moved = false;

        // The axes chain INDEPENDENTLY: the nearest ancestor that can move on each one takes that
        // axis. A row of cards inside a vertically scrolling page is the ordinary case — the row
        // takes the sideways part of a diagonal drag while the page takes the up-down part.
        if (Math.Abs(horizontalDelta) > 0.01f)
            for (var n = hit; n is not null; n = n.Parent)
            {
                if (!n.IsScrollableX) continue;
                var before = n.ScrollX;
                n.ScrollX = Math.Clamp(n.ScrollX + horizontalDelta, 0, n.MaxScrollX);
                if (Math.Abs(n.ScrollX - before) > 0.01f) { moved = true; break; }
                // At its edge: chain outward, as browsers do.
            }

        if (Math.Abs(pixelDelta) > 0.01f)
            for (var n = yStart; n is not null; n = n.Parent)
            {
                // A scroller that can ONLY move sideways takes the wheel sideways. Browsers do this,
                // and without it an ordinary mouse cannot move a carousel AT ALL: a plain wheel has
                // no horizontal component, so the one axis the strip has was unreachable unless the
                // pointing device happened to have a tilt wheel or a trackpad.
                if (!n.IsScrollable && n.IsScrollableX)
                {
                    var beforeX = n.ScrollX;
                    n.ScrollX = Math.Clamp(n.ScrollX + pixelDelta, 0, n.MaxScrollX);
                    if (Math.Abs(n.ScrollX - beforeX) > 0.01f) { moved = true; break; }
                    continue;   // at its edge: chain outward, as the vertical axis does
                }
                if (!n.IsScrollable) continue;
                var before = n.ScrollY;
                n.ScrollY = Math.Clamp(n.ScrollY + pixelDelta, 0, n.MaxScrollY);
                if (RewindowVirtual(n)) return true;                 // a virtual list re-windowed (rebuilt)
                if (Math.Abs(n.ScrollY - before) > 0.01f) { moved = true; break; }
                // This scroller is already at its edge in that direction — chain to the next scrollable
                // ancestor, as browsers do. Without this, a wheel over an inner scroller (a table with
                // overflow:scroll) went dead once it hit bottom instead of scrolling the page.
            }
        if (moved) ScrolledOnly();
        return moved;
    }

    /// <summary>An offset moved and nothing else did — a wheel notch, a finger dragging a list, a
    /// scrollbar thumb. Offsets are applied when painting, so the Bump that follows may leave the
    /// layout standing; the one thing layout does place from a scrolled box (an anchored popup, a
    /// fly-out) is checked for when the frame is built. Call it last: it speaks for the whole
    /// dispatch, and is only heard by the next Bump.</summary>
    private void ScrolledOnly()
    {
        _bumpKeepsLayout = true;
        _scrolledSinceLayout = true;
    }

    // A scrolled <cupri-virtual> list: once it has moved ~2 rows since its last window, record the offset and
    // rebuild so the newly-exposed rows are built (a 4-row buffer covers the rows in between). Returns true if
    // it rebuilt. Scroll offsets survive the rebuild (CaptureScroll), so the list stays put + re-windows.
    // Find the (rebuilt) virtual-list scroller by its stable key — used to re-link an in-flight
    // scrollbar drag across the re-window rebuild.
    private static RenderNode? FindByVirtualKey(RenderNode n, string key)
    {
        if (n.Element?.GetAttribute("data-virtual-key") == key) return n;
        foreach (var c in n.Children) { var f = FindByVirtualKey(c, key); if (f is not null) return f; }
        return null;
    }

    private bool RewindowVirtual(RenderNode n)
    {
        if (n.Element?.GetAttribute("data-virtual-key") is not { Length: > 0 } key) return false;
        // Threshold ONE estimated row (the window carries a six-row buffer each side): with variable
        // pitches drift is pixels, not rows, and rebuilding a windowed list costs ~a millisecond.
        // Clamped — a follow-tail restore parks ScrollY at float.MaxValue until layout clamps it,
        // and storing that raw would poison every later drift comparison.
        var itemH = VirtualItemH(n.Element);
        var scrollY = Math.Clamp(n.ScrollY, 0, n.MaxScrollY);
        if (Math.Abs(scrollY - _virtualScroll.GetValueOrDefault(key)) < itemH) return false;
        _virtualScroll[key] = scrollY;
        // The pin question ("is the user at the bottom?") must be answered from where they ARE:
        // this rebuild IS the scroll that may have just left the bottom, and the per-frame capture
        // has not run since — a stale true would pin the wheel-up straight back down (#67).
        _virtualAtBottom[key] = scrollY >= n.MaxScrollY - 1f;
        Rebuild();
        // The caller is mid-gesture — a fling step, a scrollbar drag — and the very next thing it
        // touches is the FRESH tree's geometry (IsScrollable, MaxScrollY), which an unlaid tree
        // reports as zero: a fling died on the first re-window it crossed because the rebuilt
        // scroller "wasn't scrollable" for one frame. Lay the new tree out before returning.
        EnsureLaidOut();
        return true;
    }

    private static double VirtualItemH(AngleSharp.Dom.IElement el) =>
        double.TryParse(el.GetAttribute("item-height"), System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out var h) && h > 0 ? h : 40;

    // ---- variable-height virtualisation (#67) ------------------------------------------------

    /// <summary>After layout: record each materialised virtual row's real pitch (margin-box height)
    /// into the per-list cache, and keep the scroll HONEST while doing it. A row measured for the
    /// first time ABOVE the viewport top changes what the spacer above should have been — everything
    /// on screen would jump by the difference — so the offset shifts by the same amount in the same
    /// frame (scroll anchoring). Runs every frame; a fixed-height list measures pitch == estimate
    /// everywhere and every correction is zero.</summary>
    private void CaptureVirtualHeights(RenderNode n)
    {
        if (n.Element?.GetAttribute("data-virtual-key") is { Length: > 0 } key && n.Style.Overflow == OverflowMode.Scroll)
            CaptureVirtualList(n, key);
        foreach (var c in n.Children) CaptureVirtualHeights(c);
    }

    private void CaptureVirtualList(RenderNode n, string key)
    {
        if (!_virtualHeights.TryGetValue(key, out var pitches)) _virtualHeights[key] = pitches = new List<float>();

        // Pitches are wrap-determined: a different content width re-wraps every bubble, so the whole
        // cache is stale, not just the visible rows.
        var width = n.ContentBoxWidth;
        if (_virtualWidth.TryGetValue(key, out var w0) && MathF.Abs(w0 - width) > 0.5f) pitches.Clear();
        _virtualWidth[key] = width;

        // The viewport a height="auto" list windows off. Measured here for the same reason the row
        // pitches are: binding runs BEFORE layout, so the only height available at bind time is the
        // one the previous layout produced. Capped at the document's own viewport, because an
        // auto-height list in a context that does not constrain it grows to the rows it materialises
        // — which would otherwise materialise more rows, and grow again, every frame.
        _virtualViewport[key] = MathF.Min(n.ContentBoxHeight, MathF.Max(_laidOutHeight, 1f));

        var est = (float)VirtualItemH(n.Element!);
        var scrollY = Math.Clamp(n.ScrollY, 0, n.MaxScrollY);
        var idx = int.TryParse(n.Element!.GetAttribute("data-virtual-first"), out var f) ? f : 0;
        var delta = 0f;
        foreach (var row in n.Children)
        {
            if (row.Element is null || row.Style.Display == DisplayType.None
                || row.Style.Position is PositionType.Absolute or PositionType.Fixed
                || row.Element.HasAttribute("data-virtual-spacer")) continue;
            var pitch = row.MarginTop + row.Height + row.MarginBottom;
            while (pitches.Count <= idx) pitches.Add(0f);
            if (MathF.Abs(pitches[idx] - pitch) > 0.01f)
            {
                // What the current spacer assumed for this row: its previous measurement, else the
                // estimate. A row wholly above the viewport top has its size error baked into what
                // the user is looking at — compensate so the visible content stays put.
                var assumed = pitches[idx] > 0 ? pitches[idx] : est;
                if (row.Y - n.ContentTopInset + pitch <= scrollY + 0.5f) delta += pitch - assumed;
                pitches[idx] = pitch;
            }
            idx++;
        }

        if (_virtualPinned.Remove(key))
        {
            // The binder pinned this list to its (estimate-based) bottom; the layout knows the real
            // one — snap exactly, so the last row sits flush and AtBottom below records true.
            n.ScrollY = n.MaxScrollY;
            _virtualScroll[key] = n.ScrollY;
        }
        else if (MathF.Abs(delta) > 0.01f)
        {
            n.ScrollY = Math.Clamp(scrollY + delta, 0, n.MaxScrollY);
            if (_virtualScroll.TryGetValue(key, out var stored)) _virtualScroll[key] = stored + delta;
        }

        // Recorded, not enforced: the pin itself belongs to the binder (anchor="bottom") and the
        // restore path (data-follow-tail) — this is only the "was the user at the bottom" fact.
        _virtualAtBottom[key] = Math.Clamp(n.ScrollY, 0, n.MaxScrollY) >= n.MaxScrollY - 1f;
    }

    /// <summary>Tell the engine that <paramref name="count"/> rows were inserted into a virtualised
    /// collection at <paramref name="index"/> — the "load older history" prepend in a chat log —
    /// BEFORE calling <see cref="Refresh"/>. The measured-pitch cache shifts to stay index-aligned,
    /// and when the insertion lands above the viewport the scroll offset advances by the inserted
    /// rows' estimated extent, so the content on screen stays put instead of leaping down by the new
    /// rows. Appends need no call: existing indices do not move.</summary>
    public void VirtualListInserted(string repeatPath, int index, int count)
    {
        if (count <= 0 || index < 0) return;
        var est = 40.0;
        if (_root is not null && FindByVirtualKey(_root, repeatPath) is { Element: { } el }) est = VirtualItemH(el);

        var pitches = _virtualHeights.GetValueOrDefault(repeatPath);
        if (pitches is not null && index <= pitches.Count)
            for (var k = 0; k < count; k++) pitches.Insert(index, 0f);

        // Above the viewport ⇔ the content prefix up to the insertion point fits inside the current
        // offset (at the very top — the usual prepend — index 0 always qualifies).
        var scrollY = _virtualScroll.GetValueOrDefault(repeatPath);
        double prefix = 0;
        for (var i = 0; i < index; i++)
            prefix += pitches is not null && i < pitches.Count && pitches[i] > 0 ? pitches[i] : est;
        if (prefix <= scrollY + 0.5)
        {
            var compensated = scrollY + count * est;
            _virtualScroll[repeatPath] = compensated;         // the next bind windows against this
            _pendingVirtualScroll[repeatPath] = compensated;  // …and the rebuilt node starts here
        }
    }

    /// <summary>
    /// Mark the keyboard-focused control with <c>data-focus</c>, which is what <c>:focus</c> and
    /// <c>:focus-visible</c> are rewritten to. Returns true when it moved, so the caller can
    /// re-resolve styles — the same restyle-not-rebuild that hover does, and for the same reason:
    /// which element is focused is decided from the RENDER tree, and CSS can only see the DOM.
    ///
    /// <para><b>Before this, <c>button:focus</c> could never match anything.</b> The attribute was set
    /// only on an editable field — the one whose binding path is being typed into — so an author
    /// styling a focused button wrote a rule that was dead on arrival, with nothing to say so. At
    /// least one application worked around it by tracking the selection itself and styling a class of
    /// its own.</para>
    ///
    /// <para>Set whenever there IS keyboard focus, not only when the ring is showing: that matches
    /// what <c>:focus</c> means on the web, where a control focused by a click is still focused. The
    /// RING stays conditional on having arrived by keyboard, which is the <c>:focus-visible</c>
    /// distinction — an author who wants that difference can draw their own and suppress ours with
    /// <c>outline: none</c>.</para>
    /// </summary>
    private bool ApplyFocusAttribute()
    {
        var want = _kbIndex >= 0 ? CurrentFocusNode()?.Element : null;
        // An EDITABLE field is not ours to mark. Its data-focus already means something more precise
        // — the caret is in it — set from the binding path being typed, and components rely on that
        // reading: a combobox reveals its dropdown with `.cupri-cb-input:focus ~ .cupri-cb-popup`, so
        // marking the field merely because the selection rests there holds the list open after the
        // user has picked from it. Keyboard focus on a field already implies the caret (MoveFocus
        // hands a textbox to UpdateFocus), so nothing is lost by standing aside.
        if (want?.GetAttribute("role") is "textbox" or "spinbutton") want = null;
        if (ReferenceEquals(want, _focusMarked)) return false;

        // Whether any rule styles :focus on what lost it or what gained it. The mark moves either
        // way — it is what `:focus` matches — but with nothing watching there is nothing to resolve.
        var rules = StateRules;
        var affected = _stateStylePending
            || rules.Affects(Style.InteractionState.Focus, _focusMarked)
            || rules.Affects(Style.InteractionState.Focus, want);

        // The old element may be from a tree that no longer exists; removing an attribute from an
        // orphan is harmless, and cheaper than checking whether it is still in the document.
        _focusMarked?.RemoveAttribute("data-focus");
        _focusMarked = want;
        // An editable field already carries this from the rebuild (keyed by its binding path), and
        // setting it twice is the same attribute with the same value.
        want?.SetAttribute("data-focus", "");
        // The mark moved and the tree may not be replaced for it: whoever asks which node carries
        // data-focus has to look again.
        _focusedNodeRoot = null;
        return affected;
    }

    // Toggle data-hover on the hovered element + ancestors, then re-resolve styles (no full rebuild).
    private bool UpdateHover(float x, float y)
    {
        var hit = HitTesting.HitTest(_root, x, y);
        _lastHit = hit; _lastHitRoot = _root; _lastHitX = x; _lastHitY = y; // reused by CursorAt
        var target = hit?.Element;
        var pointerAnchorChanged = UpdatePointerAnchoredTooltip(target, x, y);
        _hoverUnverified = false; // this IS the check a carried hover was waiting for
        if (_hoverChain.Count > 0 && ReferenceEquals(_hoverChain[0], target)) return pointerAnchorChanged;
        // Over nothing before and over nothing now: no attribute moves, so no style can have changed.
        if (_hoverChain.Count == 0 && target is null) return pointerAnchorChanged;

        // Does any rule care? Only the elements whose hover actually CHANGES can alter a style: the
        // ones leaving the chain and the ones joining it. A pointer moving between two children of
        // the same hovered card changes neither the card nor anything above it.
        var rules = StateRules;
        _hoverScratch.Clear();
        for (var e = target; e is not null; e = e.ParentElement) _hoverScratch.Add(e);
        var affected = _stateStylePending;
        foreach (var e in _hoverChain)
            if (!affected && !_hoverScratch.Contains(e)) affected = rules.Affects(Style.InteractionState.Hover, e);
        foreach (var e in _hoverScratch)
            if (!affected && !_hoverChain.Contains(e)) affected = rules.Affects(Style.InteractionState.Hover, e);

        foreach (var e in _hoverChain) e.RemoveAttribute("data-hover");
        _hoverChain.Clear();
        foreach (var e in _hoverScratch)
        {
            e.SetAttribute("data-hover", "");
            _hoverChain.Add(e);
        }
        // No rule is watching any of them: every computed style is what it was, so the tree, its
        // layout and the frame on screen all stand. This is a pointer crossing ordinary content.
        _hoverKeptLayout = false;
        if (!affected) return pointerAnchorChanged;
        ReStyle();
        // …and when a rule IS watching, what it usually does is recolour. A pointer-anchored
        // tooltip is the exception that is not a style at all: its position is read by layout.
        _hoverKeptLayout = _restyleKeptLayout && !pointerAnchorChanged;
        return true;
    }
    private bool _hoverKeptLayout;   // the last UpdateHover changed how things paint and nothing else
    private readonly List<IElement> _hoverScratch = new();

    private static bool UpdatePointerAnchoredTooltip(IElement? target, float x, float y)
    {
        for (var element = target; element is not null; element = element.ParentElement)
        {
            if (!element.HasAttribute("data-video-chapter-title")) continue;
            if (element.QuerySelector("[data-cupri-follow-pointer]") is not { } tooltip) return false;
            var xValue = x.ToString("0.###", CultureInfo.InvariantCulture);
            var yValue = y.ToString("0.###", CultureInfo.InvariantCulture);
            if (tooltip.GetAttribute("data-cupri-pointer-x") == xValue
                && tooltip.GetAttribute("data-cupri-pointer-y") == yValue) return false;
            tooltip.SetAttribute("data-cupri-pointer-x", xValue);
            tooltip.SetAttribute("data-cupri-pointer-y", yValue);
            return true;
        }
        return false;
    }

    // Mark data-active (CSS :active) on the pressed element + ancestors — set on pointer-down (the
    // caller restyles), cleared on pointer-up. Holds while the button is down, unlike hover. Just
    // mutates the DOM (no restyle here) so it doesn't disturb the click's in-progress hit logic.
    private void SetActive(IElement? target)
    {
        var rules = StateRules;
        if (rules.Affects(Style.InteractionState.Active, _activeChain)) _stateStylePending = true;
        foreach (var e in _activeChain) e.RemoveAttribute("data-active");
        _activeChain.Clear();
        for (var e = target; e is not null; e = e.ParentElement)
        {
            e.SetAttribute("data-active", "");
            _activeChain.Add(e);
        }
        // Recorded rather than acted on, as before: the caller restyles. What is new is that it
        // only has to when a rule has an :active to show for one of these elements.
        if (rules.Affects(Style.InteractionState.Active, _activeChain)) _stateStylePending = true;
    }

    private bool ClearActive()
    {
        if (_activeChain.Count == 0) return false;
        var affected = _stateStylePending || StateRules.Affects(Style.InteractionState.Active, _activeChain);
        foreach (var e in _activeChain) e.RemoveAttribute("data-active");
        _activeChain.Clear();
        if (affected) ReStyle();
        return true;
    }

    /// <summary>Re-resolve styles on the existing DOM (for :hover/:active) without re-parsing/binding.</summary>
    private static void NoteDisplayedHeights(RenderNode n)
    {
        if (n.LaidOut && HasHeightTransition(n.Style)) n.PrevHeight = n.Height;
        foreach (var c in n.Children) NoteDisplayedHeights(c);
    }

    // Whether the last ReStyle left every box where it was (same nodes, paint-only differences).
    private bool _restyleKeptLayout;

    private void ReStyle()
    {
        if (_dom is null) return;

        // First, in place: the same nodes with new styles. Nothing has to be carried anywhere —
        // scroll offsets, resize state and a held scrollbar all live on nodes that are still
        // here — and when the restyle only changed how things paint, the layout stands too.
        var inPlace = new StyleResolver(_rules, _viewportWidth, _viewportHeight);
        var focusBefore = CaptureFocus();
        if (inPlace.TryRestyle(_root, _dom, out var layoutChanged))
        {
            _stateStylePending = false;
            _hasViewportUnits |= inPlace.SawViewportUnit;
            if (layoutChanged) { _layoutDirty = true; _partialLayout = null; _pendingKeptGen = 0; }
            // The root is the same object, so what is remembered against it has to be dropped by
            // hand: which nodes take focus (visibility may have changed), which carries data-focus,
            // and the last hit test.
            _focusables = null;
            _focusedNodeRoot = null;
            _lastHitRoot = null;
            RestoreFocus(focusBefore);
            // A height transition starts from the height on screen, which Detect reads from
            // PrevHeight. A new tree is handed that by the scroll restore; these nodes ARE the ones
            // on screen, so it is simply their height.
            NoteDisplayedHeights(_root);
            _transitions.Detect(_root, _laidOutWidth, _laidOutHeight);
            _restyleKeptLayout = !layoutChanged;
            return;
        }
        _restyleKeptLayout = false;

        // The restyle changes the SHAPE of the tree (or met something it cannot compare): build a
        // new one. TryRestyle may have restyled part of the old tree before it found out, which
        // does not matter — the old tree is about to be replaced, and what is captured from it
        // below is state that lives on nodes, not in styles.
        var scrollbarDragPath = _scrollDrag is { } scrollbar ? PathOf(scrollbar) : null;
        // Restyle (hover/active) rebuilds the tree too, so preserve scroll offsets — otherwise any
        // mouse move over the page snaps a scrolled field back to the top. Keyboard focus needs
        // carrying for the same reason: a :hover rule that reveals or hides a control changes the
        // focusable list, and a mouse moving across the page must not drag the selection with it.
        var scroll = CaptureScroll();
        var focus = CaptureFocus();
        var resolver = new StyleResolver(_rules, _viewportWidth, _viewportHeight);
        _root = resolver.BuildTree(_dom, ReuseUnchangedMarkup ? _root : null);  // the same DOM: every node recycled
        _stateStylePending = false;
        _hasViewportUnits |= resolver.SawViewportUnit;
        _layoutDirty = true; // fresh tree: no geometry until the next layout
        _partialLayout = null;
        _pendingKeptGen = 0;
        RestoreScroll(scroll);
        // Restyling keeps the DOM, but replaces RenderNodes. Keep a held scrollbar attached
        // to the live node across hover/focus restyles instead of moving an orphaned tree.
        if (scrollbarDragPath is not null) _scrollDrag = NodeAtPath(scrollbarDragPath);
        RestoreFocus(focus);
        _transitions.Detect(_root, _laidOutWidth, _laidOutHeight); // hover/focus/class change → (re)start any transitions that flipped
    }

    private static double ParseAttr(IElement el, string name, double fallback) =>
        double.TryParse(el.GetAttribute(name), CultureInfo.InvariantCulture, out var v) ? v : fallback;

    // Selector matching for OnClick handlers.
    //
    // NOT `el.Matches(selector)`: that resolves a CSS selector parser off the element's browsing
    // context at call time, and in a TRIMMED WebAssembly publish that resolution fails — it threw, the
    // old catch swallowed it, and every selector-registered OnClick silently became a no-op on the web
    // host (dead sidebar nav, toast buttons, swatches…) while behaving perfectly on desktop. Compiling
    // the selector up front with CssSelectorParser is the same path the style resolver uses — which
    // demonstrably survives trimming, since the published build styles the page correctly — and it also
    // removes a per-click/per-mouse-move parse.
    private static readonly AngleSharp.Css.Parser.CssSelectorParser SelectorParser = new();

    private static AngleSharp.Css.Dom.ISelector? CompileSelector(string selector)
    {
        try { return SelectorParser.ParseSelector(selector); }
        catch { return null; } // unparseable selector: the handler simply never matches
    }

    private static bool Matches(IElement el, AngleSharp.Css.Dom.ISelector? compiled) =>
        compiled is not null && compiled.Match(el, null);

    /// <summary>
    /// The laid-out render tree as indented text: what each node IS, and where it ended up.
    ///
    /// <code>
    /// body                    0,0    320x190
    ///   div.panel             14,14  292x44
    ///     div.row             20,20  280x26   "Alpha"
    /// </code>
    ///
    /// <para><b>Why text as well as a picture.</b> A screenshot shows you THAT something is wrong;
    /// this shows you WHAT. A card that renders as nothing is a blank rectangle in an image and a
    /// <c>292x0</c> in one line here — and a blank rectangle has many possible causes while a zero
    /// height has one. It is also greppable, diffable between two runs, and cheap to assert on in a
    /// unit test, none of which an image is.</para>
    ///
    /// <para>Coordinates are ABSOLUTE, so the numbers are the ones to hand to
    /// <see cref="DispatchClick"/> — the dump tells you where to click as well as what is there.
    /// Call it after <see cref="Refresh"/> and at least one render, or every box reads 0x0 because
    /// nothing has been laid out yet.</para>
    /// </summary>
    /// <param name="maxDepth">Stop descending past this depth (0 = no limit). A deep component
    /// expands into a lot of primitives; 3 or 4 is usually the level a person is thinking at.</param>
    /// <param name="includeText">Include text nodes. Off gives you the box structure alone.</param>
    public string DumpTree(int maxDepth = 0, bool includeText = true)
    {
        var sb = new System.Text.StringBuilder();
        Walk(_root, 0, 0, 0);
        return sb.ToString().TrimEnd();

        void Walk(RenderNode n, int depth, float ox, float oy)
        {
            // A position:fixed node owns viewport coordinates; what it is written inside does not
            // offset it — which a panned page (ViewportPanY) makes true of the root as well.
            if (n.IsTopLayer) ox = oy = 0;
            var x = ox + n.X;
            var y = oy + n.Y;
            if (n.IsText && !includeText) return;
            if (maxDepth <= 0 || depth <= maxDepth)
            {
                var label = new string(' ', depth * 2) + DescribeNode(n);
                sb.Append(label.PadRight(Math.Max(34, label.Length + 1)))
                  .Append($"{x:0},{y:0}".PadRight(12))
                  .Append($"{n.Width:0}x{n.Height:0}");
                // The two shapes that explain most "why is nothing there": a box with no height, and
                // content that does not fit the box it was given. Flagged inline because the whole
                // point of the dump is to answer that question without a second tool.
                // The SAME predicate the doctor uses (BoxOverflow), not a private restatement of it:
                // the first version of this line was a restatement, lacked the inline exclusion,
                // and flagged every link in every paragraph as an empty box.
                if (Diagnostics.BoxOverflow.IsEmptyBoxWithContent(n))
                    sb.Append("   << EMPTY BOX, has visible content");
                else if (Diagnostics.BoxOverflow.Overshoot(n) is { } over)
                    sb.Append($"   << CONTENT OVERFLOWS by {over:0}px");
                // '\n', not AppendLine: this output exists to be diffed between runs and parsed by
                // whatever is reading it, and Environment.NewLine would make the same tree differ
                // between Windows and Linux by line endings alone — and leave a trailing '\r' on
                // every token for anyone splitting on '\n', which is what a reader naturally does.
                sb.Append('\n');
            }
            if (maxDepth > 0 && depth >= maxDepth) return;
            // No inset added on the way down: a child's X/Y already include the parent's padding
            // and border (they are border-box-relative — see HitTesting.AbsoluteBox, which sums
            // them the same way). The first version added the content inset as well and printed
            // every child under a padded parent too far in by that inset, so the coordinates it
            // offered for DispatchClick were wrong exactly where a small target made it matter.
            foreach (var c in n.Children)
                Walk(c, depth + 1, x, y);
        }
    }

    /// <summary>How <see cref="DumpTree"/> and the dev tools name a node: <c>div#id.first-class</c>,
    /// a quoted text run, or <c>tag::before</c> for a generated box.</summary>
    internal static string DescribeNode(RenderNode n)
    {
        if (n.IsText)
        {
            var t = n.Text!.Replace("\n", " ").Trim();
            if (t.Length > 30) t = t[..29] + "…";
            return $"\"{t}\"";
        }
        var name = n.Tag.Length > 0 ? n.Tag : "?";
        // A generated box reads as the pseudo-element it is, not as the engine's stand-in tag.
        if (n.Tag == PseudoElements.Tag)
            return (n.Parent?.Tag ?? "") + "::" + n.Element?.GetAttribute(PseudoElements.SideAttribute);
        if (n.Element?.Id is { Length: > 0 } id) name += "#" + id;
        if (n.Element?.GetAttribute("class") is { Length: > 0 } cls)
            name += "." + cls.Split(' ', StringSplitOptions.RemoveEmptyEntries)[0];
        return name;
    }

    /// <summary>Convenience CPU-raster render to an image (headless/tests).</summary>
    public SKImage RenderToImage(int width, int height, SKColor? clear = null)
    {
        var info = new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Premul);
        using var surface = SKSurface.Create(info);
        surface.Canvas.Clear(clear ?? SKColors.White);
        Render(surface.Canvas, width, height);
        surface.Canvas.Flush();
        return surface.Snapshot();
    }

    /// <summary>Render a frame to an RGBA8888 byte buffer (<c>width*height*4</c>) — the canonical
    /// "embed me in another surface" entry point (HTML canvas, a game texture, …). Clears to
    /// <paramref name="clear"/> (default transparent, for overlays). Set <paramref name="straightAlpha"/>
    /// for consumers that want NON-premultiplied alpha (HTML <c>ImageData</c>, Unity <c>RGBA32</c>);
    /// leave it false for desktop compositors, which want premultiplied — Skia's native output.
    /// (A host needing zero per-frame allocation can instead call <see cref="Render"/> into its own
    /// surface and read its pixels directly.)</summary>
    public byte[] RenderToPixels(int width, int height, SKColor? clear = null, bool straightAlpha = false)
    {
        using var surface = SKSurface.Create(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Premul));
        surface.Canvas.Clear(clear ?? SKColors.Transparent);
        Render(surface.Canvas, width, height);
        surface.Canvas.Flush();
        using var img = surface.Snapshot();
        // Read back in the requested alpha type — Skia converts premultiplied → straight for us.
        using var bmp = new SKBitmap(new SKImageInfo(width, height, SKColorType.Rgba8888,
            straightAlpha ? SKAlphaType.Unpremul : SKAlphaType.Premul));
        img.ReadPixels(bmp.PeekPixels(), 0, 0);
        return bmp.Bytes;
    }

    public void Dispose()
    {
        foreach (var (src, player) in _videoPlayers)
        {
            NotifyVideoPlaybackState(src, player);
            if (!_borrowedVideoPlayers.Contains(src))
                try { player.Dispose(); } catch { /* a dying decoder must not block disposal */ }
        }
        _videoPlayers.Clear();
        _borrowedVideoPlayers.Clear();
        _rasterizer.Dispose();
        _fonts.Dispose();
        _images.Dispose();
        _dom?.Dispose();
        _templateDom?.Dispose();
    }
}
