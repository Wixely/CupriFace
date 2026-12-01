using System.Globalization;
using System.Text.RegularExpressions;
using AngleSharp.Dom;
using CupriFace.Dom;
using SkiaSharp;

namespace CupriFace.Style;

/// <summary>
/// Builds the render tree from a DOM and resolves computed styles: user-agent
/// defaults → author rules (cascade by specificity then order) → inline style,
/// with inherited properties flowing down from the parent.
/// </summary>
public sealed partial class StyleResolver
{
    // Source-generated, like CssParser's. RegexOptions.Compiled is a promise only a JIT can keep:
    // under NativeAOT and in WebAssembly there is no Reflection.Emit, so it quietly becomes the
    // regex INTERPRETER — the slowest engine, on the two targets with the least to spare, for
    // patterns that run per declaration per node. On a JIT it also costs a compile at startup.
    [GeneratedRegex(@"var\(\s*(--[\w-]+)\s*(?:,\s*([^)]*))?\)")]
    private static partial Regex VarPattern();
    private static readonly Regex _var = VarPattern();

    [GeneratedRegex(@"(-?(?:\d+\.?\d*|\.\d+))(vmin|vmax|dvh|svh|lvh|dvw|svw|lvw|vh|vw)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ViewportUnitRegex();

    [GeneratedRegex(@"(\w+)\(([^)]*)\)")]
    private static partial Regex TransformFnPattern();

    [GeneratedRegex(@"([\w-]+)\(([^)]*)\)")]
    private static partial Regex FilterFnPattern();

    /// <summary>Resolve var(--token[, fallback]) against the cascaded custom properties.</summary>
    private static string ResolveVars(string value, Dictionary<string, string> props)
    {
        if (!value.Contains("var(", StringComparison.Ordinal)) return value;
        for (var pass = 0; pass < 4 && value.Contains("var(", StringComparison.Ordinal); pass++)
            value = _var.Replace(value, m =>
                props.TryGetValue(m.Groups[1].Value, out var v) ? v : m.Groups[2].Value.Trim());
        return value;
    }

    private readonly SelectorIndex _index;
    private readonly float _viewportWidth;
    private readonly float _viewportHeight;

    /// <summary>
    /// Rules bucketed by their rightmost-compound key. An element is only TESTED against the rules
    /// bucketed under its own tag / classes / id (plus the keyless bucket) — so the whole component
    /// library's CSS costs nothing on elements it can't apply to, and elements inside display:none
    /// subtrees (which BuildChildren prunes) are never matched at all. Matching uses each rule's
    /// selector compiled ONCE at parse time (CssRule.Compiled) — no per-rebuild selector parsing and
    /// no document-wide QuerySelectorAll per rule (which ran on every rebuild AND hover restyle).
    ///
    /// Built once per stylesheet and cached (see <see cref="For"/>): a resolver is constructed on every
    /// rebuild AND every hover restyle, and re-bucketing there made those costs scale with the SIZE OF
    /// THE STYLESHEET rather than the page — +800 unused rules doubled a rebuild.
    /// </summary>
    private sealed class SelectorIndex
    {
        public readonly Dictionary<string, List<CssRule>> ByClass = new();
        public readonly Dictionary<string, List<CssRule>> ById = new();
        public readonly Dictionary<string, List<CssRule>> ByTag = new();
        public readonly List<CssRule> Keyless = new();

        public SelectorIndex(List<CssRule> rules)
        {
            foreach (var rule in rules)
            {
                if (rule.Compiled is null) continue; // selector the engine couldn't parse — never matches
                if (rule.KeyClass is { } c) Bucket(ByClass, c, rule);
                else if (rule.KeyId is { } i) Bucket(ById, i, rule);
                else if (rule.KeyTag is { } t) Bucket(ByTag, t, rule);
                else Keyless.Add(rule);
            }
        }

        private static void Bucket(Dictionary<string, List<CssRule>> map, string key, CssRule rule)
        {
            if (!map.TryGetValue(key, out var list)) map[key] = list = new List<CssRule>();
            list.Add(rule);
        }
    }

    // Keyed by the rule-list instance, which the document parses once and reuses for the life of the
    // stylesheet; the weak table lets a discarded document's index be collected with it.
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<List<CssRule>, SelectorIndex> _indexes = new();

    private static SelectorIndex For(List<CssRule> rules) => _indexes.GetValue(rules, static r => new SelectorIndex(r));

    private static readonly Comparison<CssRule> Cascade =
        static (a, b) => a.Specificity != b.Specificity ? a.Specificity - b.Specificity : a.Order - b.Order;

    public StyleResolver(List<CssRule> rules, float viewportWidth = 1024f, float viewportHeight = 768f)
    {
        _index = For(rules);
        _viewportWidth = viewportWidth;
        _viewportHeight = viewportHeight;
        _cache = _caches.GetValue(rules, static _ => new StyleCache());
        lock (_cache) _cache.For(viewportWidth, viewportHeight);
    }

    // ---- resolved styles, kept --------------------------------------------------------------
    // Resolving an element's style is a function of very little: the style it inherits from, its
    // tag, the rules that matched it and its inline style. Every row of a list is the same four
    // things, and so is the same element on the next rebuild — yet each was resolved from
    // scratch, which means every declaration of every matched rule lower-cased, var()-substituted,
    // split and parsed from its string again, per node, per rebuild and per hover restyle. That
    // was a third of what a rebuild allocated.
    //
    // So the answer is kept, keyed by exactly those inputs, and a node whose inputs have been seen
    // takes a COPY of it. "The style it inherits from" is the parent's Template rather than its
    // values: styles copied from one cached result are interchangeable as parents, so identity
    // stands in for comparing every inheritable property, and it chains — a row's children are
    // found under the row's template whichever row they are in, and next rebuild's tree is found
    // under this one's, from the document element down.
    //
    // What is NOT a function of those inputs stays out: an SVG element (its presentation attributes
    // enter the cascade), anything under a parent that was not itself cached, and every resolve
    // made while CupriDoctor is listening to declarations, which must hear each one.
    //
    // Per stylesheet, like the selector index, and per viewport size: @media decides which rules
    // can match and vw/vh are folded to px as a declaration is applied.
    private sealed class StyleCache
    {
        private const int Limit = 8192;
        private float _vw = float.NaN, _vh = float.NaN;
        public readonly Dictionary<StyleKey, CachedStyle> Styles = new();
        private readonly Dictionary<int, List<CssRule[]>> _ruleSets = new();
        private readonly Dictionary<LayoutKey, object> _layouts = new();

        /// <summary>The token for "lays out like this": the same key as the style's own, with the
        /// parent's token in place of the parent and the paint-only rules removed.</summary>
        public object LayoutIdentity(LayoutKey key)
        {
            if (!_layouts.TryGetValue(key, out var token)) _layouts[key] = token = new object();
            return token;
        }

        public void For(float vw, float vh)
        {
            if (vw == _vw && vh == _vh) return;
            _vw = vw; _vh = vh;
            Clear();
        }

        // Tokens handed out before a clear stay on the styles that hold them and match nothing
        // made after it, which reads as "the layout changed" — the safe answer.
        private void Clear()
        {
            Styles.Clear(); _ruleSets.Clear(); _layouts.Clear();
#if DEBUG
            _asMade.Clear();
#endif
        }

        public void Add(StyleKey key, CachedStyle value)
        {
            // An inline style bound to a value that keeps changing (a progress bar's width, a
            // dragged element's position) makes a new entry for each value, and for everything
            // beneath it. Bounded by starting again: what is on screen is back within a rebuild.
            if (Styles.Count >= Limit) Clear();
            Styles[key] = value;
#if DEBUG
            if (VerifyShared) _asMade[value.Template] = Snapshot(value.Template);
#endif
        }

#if DEBUG
        // CUPRIFACE_VERIFY_STYLES=1, Debug builds only. A cached style is held by every node that
        // resolved to it, so one write through RenderNode.Style — instead of OwnStyle() — changes
        // all of them, silently and for good. Nothing can catch that as it happens: the fields are
        // plain fields. So each cached style is photographed when it is made and compared at the
        // start of every tree build, and the first field found different is named. Run the test
        // suite with the variable set after touching anything that writes to a style.
        public static readonly bool VerifyShared =
            Environment.GetEnvironmentVariable("CUPRIFACE_VERIFY_STYLES") is "1" or "true";

        private static readonly System.Reflection.FieldInfo[] Fields =
            [.. typeof(ComputedStyle).GetFields(System.Reflection.BindingFlags.Instance
                    | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic)
                .Where(f => f.Name is not (nameof(ComputedStyle.TextChild) or nameof(ComputedStyle.Template)
                    or nameof(ComputedStyle.LayoutIdentity)))];

        private readonly Dictionary<ComputedStyle, object?[]> _asMade = new(ReferenceEqualityComparer.Instance);

        private static object?[] Snapshot(ComputedStyle style)
        {
            var values = new object?[Fields.Length];
            for (var i = 0; i < Fields.Length; i++) values[i] = Fields[i].GetValue(style);
            return values;
        }

        public void Verify()
        {
            if (!VerifyShared) return;
            foreach (var (style, made) in _asMade.ToArray())
            {
                Check(style, made, "a cached style");
                if (style.TextChild is not { } text) continue;
                if (_asMade.TryGetValue(text, out var textMade)) Check(text, textMade, "a shared text style");
                else _asMade[text] = Snapshot(text);
            }
        }

        private static void Check(ComputedStyle style, object?[] made, string what)
        {
            for (var i = 0; i < Fields.Length; i++)
            {
                var now = Fields[i].GetValue(style);
                if (Equals(now, made[i])) continue;
                throw new InvalidOperationException(
                    $"{what} was written to after it was made: {Fields[i].Name} was '{made[i]}' and is '{now}'. " +
                    "A style a node holds may be shared (RenderNode.Style); write through RenderNode.OwnStyle().");
            }
        }
#endif

        /// <summary>The one array standing for this sequence of rules, so a key can hold it by
        /// reference.</summary>
        public CssRule[] Intern(List<CssRule> rules)
        {
            var hash = rules.Count;
            foreach (var rule in rules) hash = HashCode.Combine(hash, System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(rule));
            if (!_ruleSets.TryGetValue(hash, out var candidates)) _ruleSets[hash] = candidates = new List<CssRule[]>(1);
            foreach (var candidate in candidates)
            {
                if (candidate.Length != rules.Count) continue;
                var same = true;
                for (var i = 0; same && i < candidate.Length; i++) same = ReferenceEquals(candidate[i], rules[i]);
                if (same) return candidate;
            }
            var interned = rules.ToArray();
            candidates.Add(interned);
            return interned;
        }
    }

    private readonly record struct StyleKey(ComputedStyle? Parent, string Tag, int Flags, CssRule[]? Rules, string? Inline);
    private readonly record struct LayoutKey(object? Parent, string Tag, int Flags, CssRule[]? Rules, string? Inline);
    private readonly List<CssRule> _layoutRules = new(); // scratch: the matched rules that are not paint-only
    private sealed record CachedStyle(ComputedStyle Template, bool SawViewportUnit);

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<List<CssRule>, StyleCache> _caches = new();
    private readonly StyleCache _cache;
    private readonly List<CssRule> _matched = new(); // the rules matching the element being resolved

    public RenderNode BuildTree(IDocument document) => BuildTree(document, previous: null);

    // ---- recycling the nodes of the tree before ----------------------------------------------
    // A rebuild keeps the parts of the DOM that did not change (Binding.TemplateInstance moves last
    // time's elements into the new document), and a restyle that has to build a tree builds it from
    // the very same DOM. A render node made for a DOM node that is still in the document is
    // recycled: reset to exactly what a new node is (RenderNode.ResetForReuse) and built like one,
    // so the tree that comes out is the tree a fresh build makes — the matching, the cascade and the
    // flags all run — only without allocating it again. On a long list that is most of what a
    // rebuild used to allocate.
    // One per thread, not per resolver: a resolver is made for every rebuild, and a map the size of
    // the tree made each time would hand back a good part of what recycling saves.
    //
    // ---- …and their layout ----
    // With a keep generation (BuildTree's keepLayoutGen, non-zero only when the previous tree's
    // layout was current), a recycled node keeps its geometry when nothing under it changed for
    // layout: the same layout identity (StyleCache.LayoutIdentity — which already includes every
    // ancestor's), the same children, recycled from it, each kept and in the same whitespace, and
    // nothing in it that layout reads from outside the tree (an image, a surface, a drawing, a
    // positioned or anchored box, a user-dragged size). LayoutEngine then skips such a node outright
    // when it is asked to lay it out against the constraints it last had. Anything else gets
    // RenderNode.ResetLayout and is laid out as a new node is.
    [ThreadStatic] private static Dictionary<INode, (RenderNode Node, RenderNode? OldParent)>? t_recycle;
    private Dictionary<INode, (RenderNode Node, RenderNode? OldParent)> _recycle => t_recycle ??= new(ReferenceEqualityComparer.Instance);
    private int _keepGen;

    /// <summary>What a recycled element was laid out as, for <see cref="Settle"/>.</summary>
    private readonly record struct Prior(bool Recycled, object? Identity, int ChildCount, bool Eligible);

    // RenderNode.RecycleBits, set on a recycled node for its parent's Settle.
    private const byte SameParent = 1, PriorWsBefore = 2, PriorWsAfter = 4, SameText = 8;

    /// <summary>Build the render tree for <paramref name="document"/>, recycling the nodes of
    /// <paramref name="previous"/> that were made for DOM nodes still in it — and, under a non-zero
    /// <paramref name="keepLayoutGen"/>, keeping the layout of those that did not change.</summary>
    public RenderNode BuildTree(IDocument document, RenderNode? previous, int keepLayoutGen = 0)
    {
        _recycle.Clear();
        _keepGen = keepLayoutGen;
        if (previous is not null) Seed(previous, document);
        try { return BuildFresh(document); }
        finally { _recycle.Clear(); }
    }

    // Each node made for a DOM node of THIS document, without descending into it: what is under
    // it is offered when it is taken (Take), so a subtree is recycled only into the place its
    // root went.
    private void Seed(RenderNode node, IDocument document)
    {
        var source = (INode?)node.Element ?? node.TextSource;
        if (source is not null && ReferenceEquals(source.Owner, document)) { _recycle[source] = (node, node.Parent); return; }
        foreach (var child in node.Children) Seed(child, document);
    }

    private void Offer(RenderNode node)
    {
        foreach (var child in node.Children)
            if (((INode?)child.Element ?? child.TextSource) is { } under) _recycle[under] = (child, node);
    }

    /// <summary>The previous tree's node for <paramref name="source"/>, reset to new — its own
    /// children offered in turn — or null. Under a keep generation its geometry is left for
    /// <see cref="Settle"/> to keep or drop.</summary>
    private RenderNode? Take(INode source, RenderNode newParent, out Prior prior)
    {
        prior = default;
        if (_recycle.Count == 0 || !_recycle.Remove(source, out var entry)) return null;
        var node = entry.Node;
        Offer(node);
        if (_keepGen == 0) { node.ResetForReuse(); return node; }

        prior = new Prior(true, node.StyleIsShared ? node.Style.Template?.LayoutIdentity : null, node.Children.Count,
            Eligible: (node.LaidOut || node.IsText) && node.ResizeW is null && node.ResizeH is null && node.SplitGrow is null);
        var bits = (byte)((ReferenceEquals(entry.OldParent, newParent) ? SameParent : 0)
                        | (node.WsBefore ? PriorWsBefore : 0) | (node.WsAfter ? PriorWsAfter : 0));
        var oldText = node.Text;
        node.ResetExceptLayout();
        node.RecycleBits = bits;
        node.Text = oldText;   // for the text case to compare against; it assigns its own straight after
        return node;
    }

    /// <summary>A recycled element, now built: keep its layout if nothing under it changed for
    /// layout, else drop it (and its text children's) as a new node would have none.</summary>
    private void Settle(RenderNode node, in Prior prior)
    {
        if (!prior.Recycled || _keepGen == 0) return;
        var keep = prior.Eligible && prior.Identity is not null
            && node.StyleIsShared && ReferenceEquals(node.Style.Template?.LayoutIdentity, prior.Identity)
            && node.Children.Count == prior.ChildCount
            && node.ImageSrc is null && node.SurfaceKey is null && node.VectorKey is null
            && node.Style.Position is not (PositionType.Absolute or PositionType.Fixed)
            && node.Element is { } el && !el.HasAttribute("data-cupri-anchor") && !el.ClassList.Contains("cupri-submenu");
        if (keep)
            foreach (var c in node.Children)
            {
                var b = c.RecycleBits;
                if ((b & SameParent) == 0 || c.WsBefore != ((b & PriorWsBefore) != 0) || c.WsAfter != ((b & PriorWsAfter) != 0)
                    || (c.IsText ? (b & SameText) == 0 : c.LayoutKeptGen != _keepGen)) { keep = false; break; }
            }
        foreach (var c in node.Children)
            if (c.IsText && (c.RecycleBits & SameParent) != 0)
            {
                if (keep) c.LayoutKeptGen = _keepGen;
                else c.ResetLayout();
            }
        if (keep) node.LayoutKeptGen = _keepGen;
        else node.ResetLayout();
    }

    private RenderNode BuildFresh(IDocument document)
    {
        var body = document.Body ?? throw new InvalidOperationException("Document has no <body>.");
#if DEBUG
        lock (_cache) _cache.Verify();
#endif
        // The root is always new, even when <body> is the same element: the document keeps caches
        // keyed by which tree they were made against (the last hit test, the focused node), and a
        // new root is what tells them it is a different tree.
        if (_recycle.Remove(body, out var oldRoot)) Offer(oldRoot.Node);
        var root = new RenderNode { Tag = "body", Element = body };

        // The render tree starts at <body>, so <html> is never a node — but `:root { --token: … }`
        // is THE conventional place for a stylesheet's palette, and CSS says custom properties (and
        // the inherited text properties) flow from the document element down. Resolve a style for
        // the document element off to the side and hand it to body as its inheritance parent: the
        // rules land in the normal buckets (`html` by tag, `:root` keyless — AngleSharp matches it
        // against the document element natively), so cascade, @media and var() all behave. The
        // document element is an inheritance ENVIRONMENT here, not a box: its layout and paint
        // properties (width, background, …) are resolved but never consumed — declare those on body.
        ComputedStyle? env = null;
        if (document.DocumentElement is { } html)
        {
            var envNode = new RenderNode { Tag = "html", Element = html };
            ResolveStyle(envNode, parent: null);
            env = envNode.Style;
        }
        ResolveStyle(root, env);
        BuildChildren(root, body);
        return root;
    }

    /// <summary>Fill <see cref="_matched"/> with the rules matching this element, in cascade order.</summary>
    private void MatchRules(IElement el)
    {
        if (_index.ByTag.TryGetValue(el.LocalName, out var bt)) Test(el, bt);
        foreach (var cls in el.ClassList)
            if (_index.ByClass.TryGetValue(cls, out var bc)) Test(el, bc);
        if (el.Id is { Length: > 0 } id && _index.ById.TryGetValue(id, out var bi)) Test(el, bi);
        if (_index.Keyless.Count > 0) Test(el, _index.Keyless);
        if (_matched.Count > 1) _matched.Sort(Cascade); // candidates per element are few
    }

    private void Test(IElement el, List<CssRule> bucket)
    {
        foreach (var rule in bucket)
        {
            if (rule.Media is { } m && !m.Matches(_viewportWidth, _viewportHeight)) continue; // @media gate
            if (rule.Compiled!.Match(el, null)) _matched.Add(rule);
        }
    }

    private void BuildChildren(RenderNode parentNode, IElement parentEl)
    {
        // Track collapsed whitespace between siblings so the inline formatting context keeps the space
        // between flowed runs (e.g. the space in "text <code>x</code>" or between <b>a</b> <b>b</b>).
        // Whitespace-only text isn't added as a node (so flex/grid children are unchanged); instead it
        // flags the previous node's WsAfter and the next node's WsBefore.
        RenderNode? prev = null;
        var pendingWs = false;
        foreach (var child in parentEl.ChildNodes)
        {
            switch (child)
            {
                case IElement el:
                    var tag = el.LocalName.ToLowerInvariant();
                    if (tag is "script" or "style" or "head" or "meta" or "link" or "title") continue;
                    var node = Take(el, parentNode, out var prior) ?? new RenderNode();
                    node.Tag = tag; node.Element = el; node.WsBefore = pendingWs; node.Text = null;
                    if (tag == PseudoElements.Tag)
                    {
                        // Generated content (#261): the element exists so the cascade has
                        // something to match, but it is a BOX only when `content` says so, and
                        // its only child is that text. Resolved before it is added, so a
                        // `content: none` leaves no trace in the tree.
                        ResolveStyle(node, parentNode.Style);
                        var generated = PseudoElements.ContentOf(node.Style, parentEl);
                        if (generated is null) continue;
                        parentNode.AddChild(node);
                        if (generated.Length > 0)
                        {
                            var gen = new RenderNode { Tag = "#text", Text = NormalizeText(generated, node.Style.WhiteSpace) };
                            node.AddChild(gen);
                            TextStyle(gen, node);
                            gen.Text = TextCase.Apply(gen.Text!, gen.Style.TextTransform);
                        }
                        Settle(node, prior);   // its text is always new, so this lets its layout go
                        prev = node; pendingWs = false;
                        break;
                    }
                    parentNode.AddChild(node);
                    ResolveStyle(node, parentNode.Style);
                    node.IconPath = el.GetAttribute("data-cupri-icon"); // set by icon-bearing components
                    node.VectorKey = el.GetAttribute("data-cupri-vector"); // set by CupriFace.Svg
                    if (el.GetAttribute("data-cupri-shape") is { } shapeIdx                  // …and which of its shapes this element is
                        && int.TryParse(shapeIdx, NumberStyles.Integer, CultureInfo.InvariantCulture, out var si))
                        node.VectorShapeIndex = si;
                    node.ImageSrc = el.GetAttribute("data-cupri-image"); // set by <cupri-image> (and video posters)
                    node.SurfaceKey = el.GetAttribute("data-cupri-surface"); // set by <cupri-video> (live frames)
                    node.ChartLine = el.GetAttribute("data-cupri-line"); // set by <cupri-line-chart>/<cupri-sparkline>
                    if (node.Style.Display != DisplayType.None)
                        BuildChildren(node, el);
                    Settle(node, prior);
                    prev = node; pendingWs = false;
                    break;

                case IText t:
                    var text = t.Text;
                    // Whitespace-only text is a SEPARATOR, not a node — except where the parent
                    // preserves whitespace (pre/pre-wrap: a blank line IS content), and except when
                    // it contains a no-break space, which CSS does not count as collapsible at all:
                    // an element whose only content is &nbsp; must keep its height (#69).
                    var ws = parentNode.Style.WhiteSpace;
                    var preserveAll = ws is WhiteSpaceMode.Pre or WhiteSpaceMode.PreWrap;
                    if (text.Length == 0 || (!preserveAll && IsAllCollapsible(text)))
                    {
                        if (prev is not null) prev.WsAfter = true;
                        pendingWs = true;
                        continue;
                    }
                    var textNode = Take(t, parentNode, out var textPrior) ?? new RenderNode();
                    var shownBefore = textPrior.Recycled ? textNode.Text : null;   // Take left it for this
                    textNode.Tag = "#text"; textNode.Text = NormalizeText(text, ws); textNode.TextSource = t;
                    textNode.WsBefore = pendingWs || IsCollapsible(text[0]);
                    textNode.WsAfter = IsCollapsible(text[^1]);
                    parentNode.AddChild(textNode);
                    // Text inherits the parent's computed style directly.
                    TextStyle(textNode, parentNode);
                    // The case it is drawn in is decided here, once the cascade has reached it: the
                    // DOM keeps what the author typed, the render tree carries what is shown (#266).
                    textNode.Text = TextCase.Apply(textNode.Text!, textNode.Style.TextTransform);
                    if (textPrior.Recycled)
                    {
                        // Its parent's Settle keeps or drops its layout — when it is still its parent.
                        if (textPrior.Eligible && string.Equals(shownBefore, textNode.Text, StringComparison.Ordinal))
                            textNode.RecycleBits |= SameText;
                        if ((textNode.RecycleBits & SameParent) == 0) textNode.ResetLayout();
                    }
                    prev = textNode; pendingWs = false;
                    break;
            }
        }
    }

    // The COLLAPSIBLE whitespace set — deliberately not char.IsWhiteSpace, which also matches the
    // no-break space (U+00A0): CSS collapses DOCUMENT whitespace, but &nbsp; exists precisely to
    // occupy space, so it rides through normalisation like any other glyph (#69).
    private static bool IsCollapsible(char c) => c is ' ' or '\t' or '\n' or '\r' or '\f';

    private static bool IsAllCollapsible(string s)
    {
        foreach (var c in s) if (!IsCollapsible(c)) return false;
        return true;
    }

    /// <summary>Per-mode text normalisation (#69). Normal/nowrap collapse every collapsible run to
    /// one space; pre-line keeps newlines — a run containing one becomes exactly one <c>'\n'</c> —
    /// and collapses the rest; pre/pre-wrap keep everything verbatim, with line endings normalised
    /// to <c>'\n'</c>. Leading/trailing runs are trimmed in the collapsing modes (including the
    /// pre-line newline: the run around a bound <c>{{value}}</c> is usually markup indentation, and
    /// a blank first line from source formatting is never what the author meant); the preserving
    /// modes keep their edges, because a code block's leading newline is the author's to spend.</summary>
    /// <summary>
    /// Whether a text node showing <paramref name="before"/> can be made to show
    /// <paramref name="after"/> by changing its text and nothing else — the tree is the tree a
    /// build would make. Not when either is something a build makes no node for (empty, or all
    /// collapsible space outside <c>pre</c>), and not when the text starts or stops beginning or
    /// ending with a space: that is recorded on the node and on its neighbours when the tree is
    /// built, and decides whether the words either side of it touch.
    /// </summary>
    internal static bool CanRetext(RenderNode node, string before, string after)
    {
        if (node.Parent is not { } parent || node.Text is null) return false;
        var ws = parent.Style.WhiteSpace;
        var preserveAll = ws is WhiteSpaceMode.Pre or WhiteSpaceMode.PreWrap;
        if (before.Length == 0 || after.Length == 0) return false;
        if (!preserveAll && (IsAllCollapsible(before) || IsAllCollapsible(after))) return false;
        return IsCollapsible(before[0]) == IsCollapsible(after[0])
               && IsCollapsible(before[^1]) == IsCollapsible(after[^1]);
    }

    /// <summary>Give a text node new text, as <see cref="BuildTree"/> would have: normalised for
    /// its parent's <c>white-space</c>, in the case its <c>text-transform</c> asks for.</summary>
    internal static void Retext(RenderNode node, string text) =>
        node.Text = TextCase.Apply(NormalizeText(text, node.Parent!.Style.WhiteSpace), node.Style.TextTransform);

    /// <summary>Whether <paramref name="s"/> is nothing but collapsible space.</summary>
    internal static bool IsBlank(string s) => s.Length == 0 || IsAllCollapsible(s);

    /// <summary>Whether collapsing would leave <paramref name="s"/> as it is: nothing collapsible
    /// at either end, and every collapsible character a lone space.</summary>
    private static bool AlreadyNormal(string s)
    {
        if (s.Length == 0) return true;
        if (IsCollapsible(s[0]) || IsCollapsible(s[^1])) return false;
        for (var i = 1; i < s.Length - 1; i++)
        {
            if (!IsCollapsible(s[i])) continue;
            if (s[i] != ' ' || IsCollapsible(s[i + 1])) return false;
        }
        return true;
    }

    private static string NormalizeText(string s, WhiteSpaceMode mode)
    {
        if (mode is WhiteSpaceMode.Pre or WhiteSpaceMode.PreWrap)
            return s.Contains('\r') ? s.Replace("\r\n", "\n").Replace('\r', '\n') : s;

        // Most text is already what this would make of it — no space at either end, single spaces
        // between words — and a builder and a second string for each run of text, on every
        // rebuild, was a tenth of what building the tree allocated.
        if (AlreadyNormal(s)) return s;

        var sb = new System.Text.StringBuilder(s.Length);
        bool run = false, runHadNewline = false;
        foreach (var ch in s)
        {
            if (IsCollapsible(ch))
            {
                run = true;
                if (ch is '\n' or '\r') runHadNewline = true;
                continue;
            }
            if (run)
            {
                if (sb.Length > 0) sb.Append(mode == WhiteSpaceMode.PreLine && runHadNewline ? '\n' : ' ');
                run = false; runHadNewline = false;
            }
            sb.Append(ch);
        }
        return sb.ToString();
    }

    private void ResolveStyle(RenderNode node, ComputedStyle? parent)
    {
        // Author rules in cascade order (matched on the fly, bucketed); inline style wins last.
        _matched.Clear();
        if (node.Element is { } el) MatchRules(el);
        var rules = _matched.Count > 0 ? _matched : null;
        var inline = node.Element?.GetAttribute("style");
        if (string.IsNullOrWhiteSpace(inline)) inline = null;

        // Seen before? Then this is a copy, and none of the parsing below happens.
        var cacheable = UnsupportedProperty is null && DeclarationApplied is null
                        && (parent is null || parent.Template is not null)
                        && !(node.Element is { } e0 && IsSvgElement(e0));
        StyleKey key = default;
        if (cacheable)
        {
            // What the user-agent defaults read off the element besides its tag.
            var flags = (node.Element?.HasAttribute("hidden") == true ? 1 : 0)
                      | (node.Tag == "a" && node.Element?.HasAttribute("href") == true ? 2 : 0)
                      | (parent is null ? 4 : 0);
            lock (_cache)
            {
                key = new StyleKey(parent?.Template, node.Tag, flags, rules is null ? null : _cache.Intern(rules), inline);
                if (_cache.Styles.TryGetValue(key, out var known))
                {
                    // The cached style itself, not a copy of it: nothing writes to a node's style
                    // without asking for its own first (RenderNode.OwnStyle).
                    node.ShareStyle(known.Template);
                    SawViewportUnit |= known.SawViewportUnit;
                    return;
                }
            }
        }
        var sawBefore = SawViewportUnit;
        SawViewportUnit = false;

        var style = node.Style;
        if (parent is not null) style.InheritFrom(parent);

        ApplyUserAgentDefaults(node);

        Dictionary<string, string>? inlineDecls = null;
        if (inline is not null) inlineDecls = CssParser.ParseDeclarations(inline);

        // Pass 1: custom properties (--tokens) cascade + inherit into CustomProps (copy-on-write:
        // the parent's dictionary is shared until this node actually declares one).
        if (rules is not null) foreach (var rule in rules) CollectCustomProps(style, rule.Declarations);
        if (inlineDecls is not null) CollectCustomProps(style, inlineDecls);

        // Pass 2: normal properties, with var() resolved against the final tokens.
        //
        // An SVG element's PRESENTATION ATTRIBUTES go first — `<rect fill="#f91880" opacity="0">`
        // — because that is what the SVG specification says they are: author declarations of
        // specificity zero, beneath every rule in the stylesheet. Reading them anywhere else was
        // the bug: the drawing read them in place of the cascade, so a rule in the stylesheet did
        // nothing to a shape and an attribute beat a rule that said otherwise (#262).
        if (node.Element is { } svgEl && IsSvgElement(svgEl) && PresentationAttributes(svgEl) is { } attrs)
            Apply(style, attrs, _viewportWidth, _viewportHeight);
        if (rules is not null)
            foreach (var rule in rules)
                SawViewportUnit |= Apply(style, rule.Declarations, _viewportWidth, _viewportHeight);
        if (inlineDecls is not null)
            SawViewportUnit |= Apply(style, inlineDecls, _viewportWidth, _viewportHeight);

        var sawHere = SawViewportUnit;
        SawViewportUnit |= sawBefore;
        if (!cacheable) return;
        // Kept, and held by this node and every node that resolves the same way from now on. The
        // style it was resolved INTO is let go: it was written to all the way through this method,
        // and the kept one is a copy made after the last of those writes.
        var template = style.Copy();
        template.Template = template;
        _layoutRules.Clear();
        if (rules is not null) foreach (var rule in rules) if (!rule.PaintOnly) _layoutRules.Add(rule);
        lock (_cache)
        {
            template.LayoutIdentity = _cache.LayoutIdentity(new LayoutKey(
                parent?.Template?.LayoutIdentity, key.Tag, key.Flags,
                _layoutRules.Count == 0 ? null : _cache.Intern(_layoutRules), key.Inline));
            _cache.Add(key, new CachedStyle(template, sawHere));
        }
        node.ShareStyle(template);
    }

    // ---- restyling a tree that already exists ------------------------------------------------
    /// <summary>
    /// Re-resolve every style of <paramref name="root"/>'s tree against the DOM it was built from,
    /// keeping the nodes — and with them their geometry, scroll offsets and text layout.
    ///
    /// <para>A change of :hover, :active or :focus used to throw the render tree away and build
    /// another, though what such a change does is almost always recolour one control. The new
    /// tree had no geometry, so the whole document was laid out again as well, to put every box
    /// back exactly where it had been.</para>
    ///
    /// <para><paramref name="layoutChanged"/> is false when every style lays out as it did before —
    /// the styles differ only by rules that are paint-only, or not at all — and the caller may then
    /// keep the layout. It errs towards true.</para>
    ///
    /// <para>Returns false, having possibly restyled part of the tree, when the restyle would
    /// change the tree's SHAPE (a box appearing or going with <c>display</c> or <c>content</c>,
    /// text re-normalised by <c>white-space</c> or <c>text-transform</c>) or meets a style that
    /// was not cached and so cannot be compared. The caller then builds a new tree, as before.</para>
    /// </summary>
    public bool TryRestyle(RenderNode root, IDocument document, out bool layoutChanged)
    {
        layoutChanged = false;
        if (document.Body is not { } body || !ReferenceEquals(root.Element, body)) return false;
#if DEBUG
        lock (_cache) _cache.Verify();
#endif
        ComputedStyle? env = null;
        if (document.DocumentElement is { } html)
        {
            var envNode = new RenderNode { Tag = "html", Element = html };
            ResolveStyle(envNode, parent: null);
            env = envNode.Style;
        }
        return RestyleNode(root, env, ref layoutChanged) && RestyleChildren(root, body, ref layoutChanged);
    }

    private bool RestyleNode(RenderNode node, ComputedStyle? parent, ref bool layoutChanged)
    {
        var old = node.Style;
        node.ClearStyle();
        ResolveStyle(node, parent);
        var now = node.Style;
        if (old.Template is null || now.Template is null) return false;   // nothing to compare by

        if (!ReferenceEquals(old.Template.LayoutIdentity, now.Template.LayoutIdentity))
        {
            // The properties that decide what NODES exist, as opposed to where they go.
            if ((old.Display == DisplayType.None) != (now.Display == DisplayType.None)
                || old.WhiteSpace != now.WhiteSpace || old.TextTransform != now.TextTransform
                || old.Content != now.Content || old.ContentAttr != now.ContentAttr) return false;
            layoutChanged = true;
        }
        // A size an animation or transition was holding: the fresh style says the resting value
        // and the boxes are still at the animated one.
        else if (!Same(old.Width, now.Width) || !Same(old.Height, now.Height)) layoutChanged = true;
        // The one thing layout asks about paint: whether an inline element draws a box at all,
        // because that is when it works out the box's fragments along the lines.
        else if (now.Display == DisplayType.Inline && InlinePaints(old) != InlinePaints(now)) layoutChanged = true;
        return true;
    }

    private static bool Same(Length a, Length b) =>
        a.Unit == b.Unit && a.Value == b.Value && a.PercentPart == b.PercentPart;

    // LayoutEngine's own test, in LayoutInline. The widths and the line style are part of it: a
    // border COLOUR is opaque black by default, on every element, and draws nothing without them.
    private static bool InlinePaints(ComputedStyle s) =>
        s.Background.Alpha > 0 || s.HasBackgroundImage
        || (s.BorderColor.Alpha > 0 && s.BorderStyle != BorderLineStyle.None
            && s.BorderLeft + s.BorderRight + s.BorderTop + s.BorderBottom > 0);

    // The same walk as BuildChildren, over nodes that are already there: each DOM child that
    // BuildChildren would have made a node for must be the next child of the render node.
    private bool RestyleChildren(RenderNode parentNode, IElement parentEl, ref bool layoutChanged)
    {
        var children = parentNode.Children;
        var next = 0;
        foreach (var child in parentEl.ChildNodes)
        {
            switch (child)
            {
                case IElement el:
                {
                    var tag = el.LocalName.ToLowerInvariant();
                    if (tag is "script" or "style" or "head" or "meta" or "link" or "title") continue;
                    var node = next < children.Count ? children[next] : null;
                    if (tag == PseudoElements.Tag)
                    {
                        // A generated box exists only while `content` gives it one. Present: it
                        // must keep the content it has (RestyleNode refuses a change). Absent: it
                        // must stay absent.
                        if (node is not null && ReferenceEquals(node.Element, el))
                        {
                            if (!RestyleNode(node, parentNode.Style, ref layoutChanged)) return false;
                            if (node.Children.Count == 1 && node.Children[0].Element is null)
                                TextStyle(node.Children[0], node);
                            next++;
                        }
                        else
                        {
                            var probe = new RenderNode { Tag = tag, Element = el };
                            ResolveStyle(probe, parentNode.Style);
                            if (PseudoElements.ContentOf(probe.Style, parentEl) is not null) return false;
                        }
                        break;
                    }
                    if (node is null || !ReferenceEquals(node.Element, el)) return false;
                    if (!RestyleNode(node, parentNode.Style, ref layoutChanged)) return false;
                    next++;
                    if (node.Style.Display != DisplayType.None)
                    {
                        if (!RestyleChildren(node, el, ref layoutChanged)) return false;
                    }
                    else if (node.Children.Count > 0) return false;
                    break;
                }

                case IText t:
                {
                    var text = t.Text;
                    var ws = parentNode.Style.WhiteSpace;
                    var preserveAll = ws is WhiteSpaceMode.Pre or WhiteSpaceMode.PreWrap;
                    if (text.Length == 0 || (!preserveAll && IsAllCollapsible(text))) continue;
                    var node = next < children.Count ? children[next] : null;
                    if (node is null || node.Element is not null || node.Text is null) return false;
                    TextStyle(node, parentNode);
                    next++;
                    break;
                }
            }
        }
        return next == children.Count;
    }

    // Text inherits the parent's computed style directly. Under a parent holding a shared style
    // that is one style for every run of text beneath every such parent, kept on the shared style;
    // under a parent with a style of its own (an animated one, an SVG shape) it is made each time.
    private static void TextStyle(RenderNode text, RenderNode parentNode)
    {
        var parent = parentNode.Style;
        if (parentNode.StyleIsShared)
        {
            text.ShareStyle(parent.TextChild ??= MakeTextStyle(parent));
            return;
        }
        text.Style = MakeTextStyle(parent);
    }

    private static ComputedStyle MakeTextStyle(ComputedStyle parent)
    {
        var style = new ComputedStyle();
        style.InheritFrom(parent);
        style.Display = DisplayType.Inline;
        return style;
    }

    private static bool IsSvgElement(IElement el) =>
        el.NamespaceUri is { } ns && ns.EndsWith("svg", StringComparison.Ordinal);

    /// <summary>The presentation attributes the engine's SVG painting understands, as a
    /// declaration block — or null when the element carries none, which is the common case for
    /// a <c>&lt;g&gt;</c> and costs nothing. <c>transform</c> is deliberately absent: the drawing
    /// composes the attribute down its tree already, and a CSS <c>transform</c> on a shape is
    /// applied on top of that (see <c>VectorStyling</c>).</summary>
    private static Dictionary<string, string>? PresentationAttributes(IElement el)
    {
        Dictionary<string, string>? decls = null;
        foreach (var name in SvgPresentationAttributes)
            if (el.GetAttribute(name) is { Length: > 0 } v)
                (decls ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase))[name] = v;
        return decls;
    }

    private static readonly string[] SvgPresentationAttributes =
    [
        "fill", "stroke", "stroke-width", "stroke-dasharray", "stroke-dashoffset",
        "fill-opacity", "stroke-opacity", "opacity", "display",
    ];

    private static void CollectCustomProps(ComputedStyle style, Dictionary<string, string> decls)
    {
        foreach (var (k, v) in decls)
            if (k.StartsWith("--", StringComparison.Ordinal))
                style.OwnCustomProps()[k] = ResolveVars(v, style.CustomProps);
    }

    private static void ApplyUserAgentDefaults(RenderNode node)
    {
        var s = node.Style;
        switch (node.Tag)
        {
            case "div" or "p" or "section" or "header" or "footer" or "main" or "article" or "nav" or "ul" or "ol" or "li":
                s.Display = DisplayType.Block; break;
            case "span" or "a" or "strong" or "b" or "em" or "i" or "small" or "label"
                or "code" or "kbd" or "samp" or "mark" or "abbr" or "cite" or "q"
                or "sub" or "sup" or "time" or "u" or "s" or "del" or "ins" or "var":
                s.Display = DisplayType.Inline; break;
            // A pseudo-element is inline unless the author says otherwise, exactly as in CSS — so
            // a `::after` given only a width and a height draws nothing there too; it takes
            // `display:block`, `inline-block` or `position:absolute` to make a box of it.
            case PseudoElements.Tag: s.Display = DisplayType.Inline; break;
            case "h1": s.Display = DisplayType.Block; s.FontSize = 32; s.FontWeight = 700; break;
            case "h2": s.Display = DisplayType.Block; s.FontSize = 24; s.FontWeight = 700; break;
            case "h3": s.Display = DisplayType.Block; s.FontSize = 19; s.FontWeight = 700; break;
        }
        // The HTML `hidden` attribute is `display: none` in every browser's UA stylesheet, and the
        // engine had no equivalent rule — so a hidden element rendered, and what a hidden element
        // usually holds is data. A JSON island in `<div hidden>` was painted across the frame (#280).
        //
        // Applied at UA origin, which is this method: an author rule is matched after it, so
        // `[hidden] { display: block }` still shows the element, as in a browser. The engine
        // already believed the attribute everywhere EXCEPT here — keyboard focus skips a hidden
        // element (IsHiddenFromFocus) and CupriDoctor counts one as hidden on purpose — so the
        // painted pixels were also unreachable by Tab and exempt from the doctor's own check on
        // elements that produced no output. Nothing reported them.
        if (node.Element?.HasAttribute("hidden") == true) s.Display = DisplayType.None;

        if (node.Tag is "strong" or "b") s.FontWeight = 700;
        if (node.Tag is "code" or "kbd" or "samp" or "var") s.FontFamily = "monospace";
        if (node.Tag is "em" or "i" or "cite" or "address" or "dfn" or "var") s.FontStyle = FontSlant.Italic;
        if (node.Tag is "u" or "ins") s.Decorations |= TextDecorations.Underline;
        if (node.Tag is "s" or "del" or "strike") s.Decorations |= TextDecorations.LineThrough;
        // A link defaults to the copper accent colour AND an underline, as browsers do — colour alone
        // is not a sufficient cue (WCAG 1.4.1). Both are plain CSS defaults: `a { text-decoration:none }`.
        if (node.Tag == "a" && node.Element?.HasAttribute("href") == true)
        {
            s.Color = new SKColor(0xB8, 0x73, 0x33);
            s.Decorations |= TextDecorations.Underline;
        }
    }

    /// <summary>Apply a declaration block onto a style (used by the animation system). The viewport
    /// is optional because a keyframe block is parsed without one; viewport units left unresolved
    /// become <c>auto</c> rather than a definite zero (see <see cref="SubstituteViewportUnits"/>).</summary>
    public static void ApplyDeclarations(ComputedStyle s, Dictionary<string, string> decls,
        float viewportWidth = 0f, float viewportHeight = 0f) => Apply(s, decls, viewportWidth, viewportHeight);

    /// <summary>True once any declaration this resolver applied used a viewport-relative length.
    /// The document watches this: such a document must re-resolve when the viewport changes, the
    /// same way an <c>@media</c> one does, or its lengths stay pinned to the size they were first
    /// resolved at.</summary>
    public bool SawViewportUnit { get; private set; }

    /// <summary>Returns whether any declaration in the block used a viewport-relative length.</summary>
    private static bool Apply(ComputedStyle s, Dictionary<string, string> decls, float vw, float vh)
    {
        var sawViewportUnit = false;
        foreach (var (propRaw, valueRaw) in decls)
        {
            var prop = propRaw.ToLowerInvariant();
            if (prop.StartsWith("--", StringComparison.Ordinal)) continue; // custom props: pass 1
            var v = SubstituteViewportUnits(ResolveVars(valueRaw.Trim(), s.CustomProps), vw, vh, out var usedVp);
            sawViewportUnit |= usedVp;
            // After var substitution, so a gap reached through var(--x) is seen as what it resolves to.
            DeclarationApplied?.Invoke(prop, v);
            switch (prop)
            {
                // The INNER role goes to Display; the OUTER one to InlineLevel. Assigned rather
                // than or-ed, so a later `display:flex` genuinely undoes an earlier `inline-flex`
                // instead of leaving the box inline for the rest of the cascade.
                case "display":
                    s.Display = ParseDisplay(v);
                    s.InlineLevel = IsInlineOuter(v);
                    break;
                case "position": s.Position = v.ToLowerInvariant() switch { "relative" => PositionType.Relative, "absolute" => PositionType.Absolute, "fixed" => PositionType.Fixed, "sticky" => PositionType.Sticky, _ => PositionType.Static }; break;
                case "z-index": s.ZIndex = (int)ParseNum(v); break;
                case "overflow": s.Overflow = v.ToLowerInvariant() switch { "hidden" => OverflowMode.Hidden, "scroll" or "auto" => OverflowMode.Scroll, _ => OverflowMode.Visible }; break;
                // Anything that is not border-box is content-box, which is also the CSS initial
                // value — so an unreadable value falls back to the standard, not to a surprise.
                case "box-sizing": s.BorderBox = v.Trim().ToLowerInvariant() == "border-box"; break;
                case "resize": s.Resize = v.ToLowerInvariant() switch { "both" => ResizeMode.Both, "horizontal" => ResizeMode.Horizontal, "vertical" => ResizeMode.Vertical, _ => ResizeMode.None }; break;

                case "width": s.Width = ParseLen(v); break;
                case "height": s.Height = ParseLen(v); break;
                case "min-width": s.MinWidth = ParseLen(v); break;
                case "min-height": s.MinHeight = ParseLen(v); break;
                case "max-width": s.MaxWidth = ParseLen(v); break;
                case "max-height": s.MaxHeight = ParseLen(v); break;

                // `inset` is the four offsets, mirrored the way every CSS box shorthand mirrors.
                // 273 of 292 uses in one surveyed corpus were exactly `inset: 0` — the modern
                // spelling of "fill your parent" — and it was reported as unsupported and dropped,
                // so the full-bleed overlay it describes covered nothing (#200).
                case "inset":
                {
                    var e = ParseEdges(v);
                    s.Top = e.Top; s.Right = e.Right; s.Bottom = e.Bottom; s.Left = e.Left;
                    break;
                }
                case "margin": s.Margin = ParseEdges(v); break;
                case "margin-top": s.Margin.Top = ParseLen(v); break;
                case "margin-right": s.Margin.Right = ParseLen(v); break;
                case "margin-bottom": s.Margin.Bottom = ParseLen(v); break;
                case "margin-left": s.Margin.Left = ParseLen(v); break;

                case "padding": s.Padding = ParseEdges(v); break;
                case "padding-top": s.Padding.Top = ParseLen(v); break;
                case "padding-right": s.Padding.Right = ParseLen(v); break;
                case "padding-bottom": s.Padding.Bottom = ParseLen(v); break;
                case "padding-left": s.Padding.Left = ParseLen(v); break;

                case "top": s.Top = ParseLen(v); break;
                case "right": s.Right = ParseLen(v); break;
                case "bottom": s.Bottom = ParseLen(v); break;
                case "left": s.Left = ParseLen(v); break;

                case "flex-direction": s.FlexDirection = ParseFlexDir(v); break;
                case "flex-wrap": s.FlexWrap = v.Contains("wrap", StringComparison.OrdinalIgnoreCase) && !v.Contains("nowrap", StringComparison.OrdinalIgnoreCase) ? FlexWrapMode.Wrap : FlexWrapMode.NoWrap; break;
                case "justify-content": s.JustifyContent = ParseJustify(v); break;
                case "align-items": s.AlignItems = ParseAlign(v); break;
                case "justify-items": s.JustifyItems = ParseAlign(v); break;
                case "gap": { var g = ParsePx(v); s.RowGap = s.ColumnGap = g; break; }
                case "row-gap": s.RowGap = ParsePx(v); break;
                case "column-gap": s.ColumnGap = ParsePx(v); break;

                case "flex-grow": s.FlexGrow = ParseNum(v); break;
                case "flex-shrink": s.FlexShrink = ParseNum(v); break;
                case "flex-basis": s.FlexBasis = ParseLen(v); break;
                case "flex": ParseFlexShorthand(s, v); break;

                case "grid-template-columns": s.GridTemplateColumns = ParseTemplate(v, out s.GridColumnLines, out s.GridRepeatColumns); break;
                case "grid-template-rows": s.GridTemplateRows = ParseTemplate(v, out s.GridRowLines, out s.GridRepeatRows); break;
                case "grid-auto-rows": s.GridAutoRows = ParseTrack(v); break;
                case "grid-column": s.GridColumn = ParsePlacement(v); break;
                case "grid-row": s.GridRow = ParsePlacement(v); break;

                case "border": ParseBorderShorthand(s, v); break;
                case "border-width": ParseBorderWidths(s, v); break;
                case "border-color": ParseBorderColors(s, v); break;
                case "border-style": if (ParseBorderStyle(v) is { } st) s.BorderStyle = st; break;

                // One edge at a time - a column separator, a header underline, the coloured rule down
                // the side of a quoted reply. The engine has always laid these out and painted them;
                // there was simply no property that reached them (#170).
                case "border-top": ParseBorderShorthand(s, v, Side.Top); break;
                case "border-right": ParseBorderShorthand(s, v, Side.Right); break;
                case "border-bottom": ParseBorderShorthand(s, v, Side.Bottom); break;
                case "border-left": ParseBorderShorthand(s, v, Side.Left); break;

                case "border-top-width": SetBorderWidth(s, Side.Top, ParsePx(v)); break;
                case "border-right-width": SetBorderWidth(s, Side.Right, ParsePx(v)); break;
                case "border-bottom-width": SetBorderWidth(s, Side.Bottom, ParsePx(v)); break;
                case "border-left-width": SetBorderWidth(s, Side.Left, ParsePx(v)); break;

                case "border-top-color": if (Colors.TryParse(v, out var tc)) s.BorderTopColor = tc; break;
                case "border-right-color": if (Colors.TryParse(v, out var rc)) s.BorderRightColor = rc; break;
                case "border-bottom-color": if (Colors.TryParse(v, out var bbc)) s.BorderBottomColor = bbc; break;
                case "border-left-color": if (Colors.TryParse(v, out var lc)) s.BorderLeftColor = lc; break;
                case "border-radius": s.BorderRadius = ParseBorderRadius(v); break;
                case "border-top-left-radius": s.BorderRadius = WithCorner(s.BorderRadius, 0, v); break;
                case "border-top-right-radius": s.BorderRadius = WithCorner(s.BorderRadius, 1, v); break;
                case "border-bottom-right-radius": s.BorderRadius = WithCorner(s.BorderRadius, 2, v); break;
                case "border-bottom-left-radius": s.BorderRadius = WithCorner(s.BorderRadius, 3, v); break;

                case "background": ParseBackgroundShorthand(s, v); break;
                case "background-image": ParseBackgroundImage(s, v); break; // over bg-color; 'none' clears
                case "background-color": if (Colors.TryParse(v, out var bgc)) s.Background = bgc; break;
                case "background-size": s.BackgroundGeometries = PerLayer(s.BackgroundGeometries, v, WithSize); break;
                case "background-position": s.BackgroundGeometries = PerLayer(s.BackgroundGeometries, v, WithPosition); break;
                case "background-repeat": s.BackgroundGeometries = PerLayer(s.BackgroundGeometries, v, WithRepeat); break;
                case "opacity": s.Opacity = Math.Clamp(ParseNum(v), 0f, 1f); break;
                case "clip-path": s.ClipPath = ParseClipPath(v, prop); break;
                case "transform": ParseTransform(s, v); break;
                case "transform-origin": ParseTransformOrigin(s, v); break;
                // The 3D family (#269). `perspective` is lent to the CHILDREN, about the origin;
                // `transform-style` and `backface-visibility` are read by the painter per node.
                case "perspective":
                    s.Perspective = v.Trim().Equals("none", StringComparison.OrdinalIgnoreCase) ? 0f : MathF.Max(0f, ParsePx(v));
                    break;
                case "perspective-origin":
                {
                    var origin = new ComputedStyle();
                    ParseTransformOrigin(origin, v);
                    s.PerspectiveOriginX = origin.TransformOriginX; s.PerspectiveOriginY = origin.TransformOriginY;
                    break;
                }
                case "transform-style": s.Preserve3D = v.Trim().Equals("preserve-3d", StringComparison.OrdinalIgnoreCase); break;
                case "backface-visibility": s.BackfaceHidden = v.Trim().Equals("hidden", StringComparison.OrdinalIgnoreCase); break;
                // `collapse` is `hidden` for everything that is not a table row or column,
                // and there are no tables here, so the two are the same answer.
                case "visibility":
                    s.Visible = !(v.Trim().Equals("hidden", StringComparison.OrdinalIgnoreCase)
                                  || v.Trim().Equals("collapse", StringComparison.OrdinalIgnoreCase));
                    break;
                case "animation": ParseAnimation(s, v); break;
                // Each longhand is its own comma-separated list, paired with the others by index
                // and repeating when shorter — which is how CSS pairs them (#284).
                case "animation-name":
                    s.Animations = PerAnimation(s.Animations, v, static (a, one) => a with { Name = one });
                    break;
                case "animation-duration":
                    s.Animations = PerAnimation(s.Animations, v, static (a, one) => a with { Duration = ParseSeconds(one) });
                    break;
                case "animation-delay":
                    s.Animations = PerAnimation(s.Animations, v, static (a, one) => a with { Delay = ParseSeconds(one) });
                    break;
                case "animation-iteration-count":
                    s.Animations = PerAnimation(s.Animations, v, static (a, one) => a with { Iterations = ParseIterations(one) });
                    break;
                case "animation-fill-mode":
                    s.Animations = PerAnimation(s.Animations, v, static (a, one) =>
                    {
                        var k = one.Trim().ToLowerInvariant();
                        return a with { FillForwards = k is "forwards" or "both", FillBackwards = k is "backwards" or "both" };
                    });
                    break;
                case "animation-timing-function":
                {
                    var reported = false;
                    s.Animations = PerAnimation(s.Animations, v, (a, one) =>
                    {
                        if (ParseEasing(one.Trim()) is { } e) return a with { Timing = e };
                        if (!reported) { reported = true; UnsupportedProperty?.Invoke("animation-timing-function", one); }
                        return a;
                    });
                    break;
                }
                // Tracking. 150 of 187 blocks in one surveyed corpus set it — the single most-used
                // property the engine did not implement — and there is no way to fake it from
                // outside: word-spacing is the wrong quantity, and per-character spans would need
                // measurement the caller does not have and would break shaping (#202).
                case "letter-spacing":
                    s.LetterSpacing = v.Trim().Equals("normal", StringComparison.OrdinalIgnoreCase)
                        ? 0f : ParsePx(v);
                    break;
                case "transition": ParseTransition(s, v); break;
                case "filter": ParseFilter(s, v); break;
                case "backdrop-filter" or "-webkit-backdrop-filter": s.BackdropFilter = ParseFilterOps(v); break;
                case "box-shadow": ParseBoxShadow(s, v); break;

                case "color": if (Colors.TryParse(v, out var col)) s.Color = col; break;
                case "font-size": s.FontSize = ParsePx(v, s.FontSize); break;
                case "font-weight": s.FontWeight = ParseWeight(v); break;
                case "font-family": s.FontFamily = v.Split(',')[0].Trim().Trim('"', '\''); break;
                case "line-height": ApplyLineHeight(s, v); break;
                case "text-align": s.TextAlign = v.ToLowerInvariant() switch { "center" => TextAlign.Center, "right" => TextAlign.Right, _ => TextAlign.Left }; break;
                case "white-space":
                    s.WhiteSpace = v.Trim().ToLowerInvariant() switch
                    {
                        "nowrap" => WhiteSpaceMode.NoWrap,
                        "pre" => WhiteSpaceMode.Pre,
                        "pre-wrap" => WhiteSpaceMode.PreWrap,
                        "pre-line" => WhiteSpaceMode.PreLine,
                        _ => WhiteSpaceMode.Normal,
                    };
                    break;
                case "word-break": s.WordBreakAll = v.Trim().ToLowerInvariant() == "break-all"; break;
                case "overflow-wrap" or "word-wrap":
                    s.OverflowWrapBreak = v.Trim().ToLowerInvariant() is "break-word" or "anywhere"; break;
                case "cursor": s.Cursor = ParseCursor(v); break;
                case "content": PseudoElements.Parse(s, v, UnsupportedProperty); break;

                // ---- SVG paint: a shape inside an inline <svg> (#262) -----------------------
                // `none` and a paint server (`url(#g)`) both become transparent here: the drawing
                // cannot resolve a gradient, and painting the inherited colour in its place would
                // be worse than painting nothing. `currentColor` is the text colour the cascade
                // has reached so far, which is what it means.
                case "fill": s.SvgFill = ParseSvgPaint(v, s.Color); break;
                case "stroke": s.SvgStroke = ParseSvgPaint(v, s.Color); break;
                case "stroke-width": s.SvgStrokeWidth = ParsePx(v); break;
                case "stroke-dashoffset": s.SvgStrokeDashOffset = ParsePx(v); break;
                case "stroke-dasharray": s.SvgStrokeDashArray = ParseDashArray(v); break;
                case "fill-opacity": s.SvgFillOpacity = Math.Clamp(Amount(v), 0f, 1f); break;
                case "stroke-opacity": s.SvgStrokeOpacity = Math.Clamp(Amount(v), 0f, 1f); break;
                case "transform-box": s.TransformBoxFill = v.Trim().Equals("fill-box", StringComparison.OrdinalIgnoreCase); break;
                case "font-style":
                    s.FontStyle = v.Trim().ToLowerInvariant() switch
                    {
                        "italic" => FontSlant.Italic,
                        "oblique" => FontSlant.Oblique,
                        _ => FontSlant.Normal,
                    };
                    break;
                // Shorthand and longhand both land here: we only support the *line* part, so any
                // colour/style words in the shorthand are ignored rather than mis-parsed.
                case "text-decoration" or "text-decoration-line": s.Decorations = ParseDecorations(v); break;
                // The case the text is drawn in (#266). 52 of 165 designed compositions in one
                // corpus write it: the source says `Live` and the stylesheet makes it `LIVE`, with
                // letter-spacing tuned for capitals. Rendered as typed, a lower third read as a
                // caption. `full-width`/`full-size-kana` are not implemented and are reported.
                case "text-transform":
                    switch (v.Trim().ToLowerInvariant())
                    {
                        case "uppercase": s.TextTransform = TextTransform.Uppercase; break;
                        case "lowercase": s.TextTransform = TextTransform.Lowercase; break;
                        case "capitalize": s.TextTransform = TextTransform.Capitalize; break;
                        case "none": s.TextTransform = TextTransform.None; break;
                        default: UnsupportedProperty?.Invoke(prop, v); break;
                    }
                    break;
                // Everything else is silently ignored, which is the right runtime behaviour — a
                // stylesheet written for a browser must not throw here. But "silently" is exactly
                // what makes a typo'd or unsupported property hard to find, so when a checker is
                // listening it hears about each one. Reporting from the REAL switch is the point: a
                // list of supported properties kept anywhere else would drift from this one and
                // start accusing working CSS of being broken.
                // ---- outline: painted outside the box, never laid out ----------------------
                // Shares border's width/style/colour words because an author who writes one writes
                // the other the same way, and the VALUE order is not assumed -- CSS lets the three
                // parts appear in any order, so "solid 2px #fff" is the same ring as "2px solid #fff".
                case "outline": ParseOutlineShorthand(s, v); break;
                case "outline-width": s.OutlineWidth = ParsePx(v); break;
                case "outline-offset": s.OutlineOffset = ParsePx(v); break;
                case "outline-color": if (Colors.TryParse(v, out var olc)) s.OutlineColor = olc; break;
                case "outline-style":
                    if (ParseBorderStyle(v) is { } ols) s.OutlineStyle = ols;
                    s.OutlineSuppressed = v.Trim().Equals("none", StringComparison.OrdinalIgnoreCase);
                    break;

                // Only tabular-nums is acted on. The rest of font-variant-numeric (ordinals,
                // slashed zero, diagonal fractions) needs OpenType features this engine does not
                // plumb, and quietly accepting them would be the exact failure CF0050 exists to
                // report -- so anything else falls through and is named as unsupported.
                case "font-variant-numeric":
                    if (v.Contains("tabular-nums", StringComparison.OrdinalIgnoreCase)) s.TabularNums = true;
                    else UnsupportedProperty?.Invoke(prop, v);
                    break;

                default: UnsupportedProperty?.Invoke(prop, v); break;
            }
        }
        return sawViewportUnit;
    }

    // "underline", "line-through overline", "none", … → flags. Unknown words are ignored, so the
    // shorthand's colour/style parts (`underline wavy red`) still yield the right line.
    private static TextDecorations ParseDecorations(string v)
    {
        var d = TextDecorations.None;
        foreach (var word in v.ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            d |= word switch
            {
                "underline" => TextDecorations.Underline,
                "line-through" => TextDecorations.LineThrough,
                "overline" => TextDecorations.Overline,
                _ => TextDecorations.None, // includes "none", which leaves it cleared
            };
        return d;
    }

    // CSS cursor keyword → the supported subset (synonyms fold together: the diagonal/axis resize
    // keywords collapse onto the two double-arrows a typical platform cursor set actually provides).
    private static CursorType ParseCursor(string v) => v.Trim().ToLowerInvariant() switch
    {
        "default" => CursorType.Default,
        "pointer" => CursorType.Pointer,
        "text" or "vertical-text" => CursorType.Text,
        "wait" => CursorType.Wait,
        "progress" => CursorType.Progress,
        "help" => CursorType.Help,
        "crosshair" or "cell" => CursorType.Crosshair,
        "move" or "all-scroll" => CursorType.Move,
        "not-allowed" or "no-drop" => CursorType.NotAllowed,
        "grab" => CursorType.Grab,
        "grabbing" => CursorType.Grabbing,
        "col-resize" or "e-resize" or "w-resize" or "ew-resize" => CursorType.EwResize,
        "row-resize" or "n-resize" or "s-resize" or "ns-resize" => CursorType.NsResize,
        "nwse-resize" or "nw-resize" or "se-resize" => CursorType.NwseResize,
        "nesw-resize" or "ne-resize" or "sw-resize" => CursorType.NeswResize,
        "none" => CursorType.None,
        _ => CursorType.Auto, // auto / unknown → let the document infer
    };

    // ---- value parsers -------------------------------------------------------
    /// <summary>Whether a <c>display</c> value puts the box on a line with its siblings.
    ///
    /// <para><c>inline-block</c> is absent on purpose: it carries its own DisplayType and the layout
    /// already treats it as inline-level.</para>
    ///
    /// <para><b><c>inline-grid</c> is absent because it does not work yet, and was measured rather
    /// than assumed.</b> Making it inline-level sends it down the shrink-to-fit path, and that path
    /// asks <c>MaxContentWidth</c> for an intrinsic width — which understands a flex row (it sums
    /// the children and the gaps) but has no track sizing for a grid, so the box came back the full
    /// width of its parent and nothing was gained. Left mapping to block-level grid, exactly as
    /// before, rather than accepting the value and changing nothing about it.</para>
    /// </summary>
    private static bool IsInlineOuter(string v) =>
        v.Trim().ToLowerInvariant() is "inline-flex";

    private static DisplayType ParseDisplay(string v) => v.ToLowerInvariant() switch
    {
        "flex" or "inline-flex" => DisplayType.Flex,
        "grid" or "inline-grid" => DisplayType.Grid,
        "inline-block" => DisplayType.InlineBlock,
        "inline" => DisplayType.Inline,
        "none" => DisplayType.None,
        _ => DisplayType.Block,
    };

    private static FlexDirection ParseFlexDir(string v) => v.ToLowerInvariant() switch
    {
        "row-reverse" => FlexDirection.RowReverse,
        "column" => FlexDirection.Column,
        "column-reverse" => FlexDirection.ColumnReverse,
        _ => FlexDirection.Row,
    };

    private static JustifyContent ParseJustify(string v) => v.ToLowerInvariant() switch
    {
        "center" => JustifyContent.Center,
        "flex-end" or "end" => JustifyContent.FlexEnd,
        "space-between" => JustifyContent.SpaceBetween,
        "space-around" => JustifyContent.SpaceAround,
        "space-evenly" => JustifyContent.SpaceEvenly,
        _ => JustifyContent.FlexStart,
    };

    private static AlignItems ParseAlign(string v) => v.ToLowerInvariant() switch
    {
        "center" => AlignItems.Center,
        "flex-start" or "start" => AlignItems.FlexStart,
        "flex-end" or "end" => AlignItems.FlexEnd,
        _ => AlignItems.Stretch,
    };

    /// <summary>Rewrite viewport-relative lengths to px BEFORE any property parser sees them.
    ///
    /// Done here, once, for two reasons. Every length-bearing property gets them for free —
    /// width/height, insets, padding, margins, gaps, grid tracks, shadows, transforms — and so do
    /// <c>calc()</c> terms, because calc is parsed downstream of this. And unlike <c>%</c>, a
    /// viewport unit is absolute the moment the viewport is known: it does not depend on the
    /// containing block, so it needs no layout-time basis and can be folded in at style time. The
    /// resolver is rebuilt with the live viewport on every frame, so a resize re-resolves.
    ///
    /// <c>dvh</c>/<c>svh</c>/<c>lvh</c> (and the vw forms) are treated as plain <c>vh</c>/<c>vw</c>:
    /// a CupriFace surface has no browser chrome that grows or shrinks, so the dynamic, small and
    /// large viewports are all the same box.
    ///
    /// With no viewport (a keyframe block), the token is left alone and <see cref="ParseLen"/>
    /// turns it into <c>auto</c> — never a definite zero. That mattered: <c>height:100vh</c> was
    /// parsed as a definite <c>0px</c>, which under <c>overflow:hidden</c> clipped an entire
    /// populated subtree away and rendered a black screen (#71).</summary>
    /// <summary>
    /// Diagnostics hook: raised for every declaration this resolver does not understand, with the
    /// property name and its value. Null in normal operation, so it costs one null check per unknown
    /// declaration and nothing at all for supported ones.
    ///
    /// <para>Set by <c>CupriDoctor</c> while it checks a document, and cleared afterwards. Not
    /// thread-safe and not meant to be — it exists for a development-time check, not a running
    /// app.</para>
    /// </summary>
    /// <summary>
    /// Where an ignored property is announced, for whoever is currently checking a document.
    ///
    /// <para><b>Per thread, and that is load-bearing.</b> It used to be one field for the whole
    /// process, so any document resolving styles anywhere wrote into whatever check happened to be
    /// running — a concurrent <c>CupriDoctor.Check</c> got another document's findings, and
    /// <em>merely rendering</em> a document on another thread was enough to plant a warning in a
    /// check of a different one (#185). Findings were moved rather than copied, so a check could
    /// equally well LOSE its own. A document is worked on by one thread, so the thread is the right
    /// scope: a renderer on another thread has no hook set and announces nothing.</para>
    /// </summary>
    [ThreadStatic] internal static Action<string, string>? UnsupportedProperty;

    /// <summary>
    /// Every declaration this resolver applied, property and resolved value — announced to whoever
    /// is currently checking the document, on the same per-thread terms as
    /// <see cref="UnsupportedProperty"/> and for the same reason.
    ///
    /// <para>Exists because some gaps are in the VALUE while the property is perfectly supported:
    /// <c>background: repeating-linear-gradient(…)</c> parses, is accepted, and then paints nothing,
    /// so the default case above never fires for it. The doctor used to find those by searching the
    /// document's TEXT, which meant it reported a comment explaining that the feature is avoided, and
    /// even body copy that merely displayed the words (#188). A declaration is the only thing that
    /// can actually paint nothing, so a declaration is what must be examined.</para>
    /// </summary>
    [ThreadStatic] internal static Action<string, string>? DeclarationApplied;

    private static string SubstituteViewportUnits(string value, float vw, float vh, out bool used)
    {
        used = false;
        // Fast path: the overwhelming majority of declarations have no viewport unit, and this
        // runs for every declaration of every element on every rebuild.
        if (value.IndexOf('v') < 0 && value.IndexOf('V') < 0) return value;

        // No viewport (a keyframe block): report the usage but leave the token, so ParseLen makes
        // it auto rather than a definite zero.
        if (vw <= 0f || vh <= 0f)
        {
            used = ViewportUnitPattern.IsMatch(value);
            return value;
        }

        var found = false;
        var result = ViewportUnitPattern.Replace(value, m =>
        {
            found = true;
            if (!CssNumber.TryParse(m.Groups[1].Value, out var n)) return m.Value;
            var basis = m.Groups[2].Value.ToLowerInvariant() switch
            {
                "vmin" => MathF.Min(vw, vh),
                "vmax" => MathF.Max(vw, vh),
                var u when u.EndsWith('w') => vw,
                _ => vh,
            };
            return (n / 100f * basis).ToString("0.####", CultureInfo.InvariantCulture) + "px";
        });
        used = found;
        return result;
    }

    // Longer units first so vmin/vmax and the d/s/l forms win over a bare vh/vw. The trailing
    // boundary keeps `12vhx` (and identifiers) from matching.
    private static readonly Regex ViewportUnitPattern = ViewportUnitRegex();

    private static Length ParseLen(string v)
    {
        v = v.Trim();
        if (v.Equals("auto", StringComparison.OrdinalIgnoreCase)) return Length.Auto;
        // The intrinsic-size keywords must not fall through to the px parser: ParsePx's fallback
        // is 0, so `width:max-content` silently became a DEFINITE 0px — a 20px padding-only box
        // with every text line spilling out of it, which is exactly how it looked on a phone.
        // Auto is the honest mapping here: for the boxes these keywords are used on (fixed-position
        // popups, shrink-wrapped chips) the engine's auto width already resolves to max-content,
        // clamped by max-width.
        if (v.Equals("max-content", StringComparison.OrdinalIgnoreCase) ||
            v.Equals("min-content", StringComparison.OrdinalIgnoreCase) ||
            v.Equals("fit-content", StringComparison.OrdinalIgnoreCase)) return Length.Auto;
        if (v.StartsWith("calc(", StringComparison.OrdinalIgnoreCase)) return ParseCalc(v);
        if (v.EndsWith('%') && CssNumber.TryParse(v[..^1], out var pct)) return new Length(LengthUnit.Percent, pct);
        // A unit we cannot read must not fall through to a DEFINITE 0px. That is the same trap the
        // intrinsic keywords above are guarded against, and it is what made an unsupported
        // `height:100vh` collapse a full-screen container to nothing: with `overflow:hidden` the
        // zero-height clip hid an entire populated subtree, so the app painted a complete display
        // list into a black screen (#71). Auto is the honest answer for a length we do not know.
        return TryParsePx(v, out var px) ? new Length(LengthUnit.Px, px) : Length.Auto;
    }

    /// <summary>
    /// The text inside a function call's parentheses, tolerating a missing close.
    ///
    /// <para>Three places computed this as <c>v[(IndexOf('(') + 1)..LastIndexOf(')')]</c>, which on
    /// an unclosed call is <c>start..-1</c> — a negative length, and an
    /// <c>ArgumentOutOfRangeException</c> that takes the WHOLE DOCUMENT down rather than dropping one
    /// declaration (#196 reported the colour one; <c>calc(100% - 40px</c> and
    /// <c>minmax(10px, 1fr</c> did the same, and a missing bracket in hand-written CSS is a good deal
    /// more likely than the shape that was reported).</para>
    ///
    /// <para>An unclosed call is read to the end of the value rather than refused. The engine is
    /// forgiving by design, the author's intent is not in doubt, and the alternative — a silent zero
    /// — collapses the box instead of drawing it slightly wrong.</para>
    /// </summary>
    private static string InnerOf(string v)
    {
        var open = v.IndexOf('(');
        if (open < 0) return v;
        var close = v.LastIndexOf(')');
        return close > open ? v[(open + 1)..close] : v[(open + 1)..];
    }

    // Simple calc(): sum of signed px and % terms, e.g. calc(100% - 40px), calc(50% + 8px).
    private static Length ParseCalc(string v)
    {
        var inner = InnerOf(v);
        inner = inner.Replace("+", " + ").Replace("-", " - ");
        var tokens = inner.Split(' ', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);

        float px = 0, percent = 0, sign = 1;
        foreach (var tok in tokens)
        {
            if (tok == "+") { sign = 1; continue; }
            if (tok == "-") { sign = -1; continue; }
            if (tok.EndsWith('%') && CssNumber.TryParse(tok[..^1], out var p)) percent += sign * p;
            else px += sign * ParsePx(tok);
            sign = 1;
        }
        return Length.Calc(px, percent);
    }

    private static LengthEdges ParseEdges(string v)
    {
        var parts = v.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        Length t, r, b, l;
        switch (parts.Length)
        {
            case 1: t = r = b = l = ParseLen(parts[0]); break;
            case 2: t = b = ParseLen(parts[0]); r = l = ParseLen(parts[1]); break;
            case 3: t = ParseLen(parts[0]); r = l = ParseLen(parts[1]); b = ParseLen(parts[2]); break;
            default: t = ParseLen(parts[0]); r = ParseLen(parts[1]); b = ParseLen(parts[2]); l = ParseLen(parts[3]); break;
        }
        return new LengthEdges { Top = t, Right = r, Bottom = b, Left = l };
    }

    private static float ParsePx(string v, float fallback = 0f) => TryParsePx(v, out var px) ? px : fallback;

    /// <summary>The px parse, but able to say "that is not a length I understand" — which
    /// <see cref="ParseLen"/> needs in order to answer <c>auto</c> instead of a definite zero.</summary>
    private static bool TryParsePx(string v, out float px)
    {
        v = v.Trim().ToLowerInvariant();
        if (v.EndsWith("px")) v = v[..^2];
        else if (v.EndsWith("rem") || v.EndsWith("em")) { if (CssNumber.TryParse(v.TrimEnd('r', 'e', 'm'), out var em)) { px = em * 16f; return true; } }
        return CssNumber.TryParse(v, out px);
    }

    /// <summary>
    /// <c>border-radius</c>: one to four lengths or percentages, optionally <c>A / B</c> for separate
    /// horizontal and vertical radii. The shorthand mirrors the way every CSS box shorthand does —
    /// one value is every corner, two are TL/BR then TR/BL, three add BL, four are clockwise from
    /// the top left.
    ///
    /// <para>It used to be one call to the px parser on the whole string, so anything but a single
    /// length failed and fell back to zero: <c>50%</c> drew a square (#162) and <c>14px 14px 0 0</c>
    /// drew no rounding at all (#163), which is worse than ignoring the declaration because the
    /// author asked for SOME rounding and got NONE.</para>
    /// </summary>
    private static BorderRadiusSpec ParseBorderRadius(string v)
    {
        var axes = v.Split('/', 2);
        var h = Corners(axes[0]);
        var vert = axes.Length > 1 ? Corners(axes[1]) : h;     // "A / B", else the same on both axes
        return new BorderRadiusSpec(h[0], vert[0], h[1], vert[1], h[2], vert[2], h[3], vert[3]);

        static RadiusLength[] Corners(string part)
        {
            var parts = part.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0) return [RadiusLength.Zero, RadiusLength.Zero, RadiusLength.Zero, RadiusLength.Zero];
            var r = new RadiusLength[4];
            r[0] = ParseRadius(parts[0]);                                    // top-left
            r[1] = parts.Length > 1 ? ParseRadius(parts[1]) : r[0];          // top-right
            r[2] = parts.Length > 2 ? ParseRadius(parts[2]) : r[0];          // bottom-right
            r[3] = parts.Length > 3 ? ParseRadius(parts[3]) : r[1];          // bottom-left
            return r;
        }
    }

    /// <summary>One corner of the longhands (<c>border-top-left-radius</c> and friends), which take
    /// one or two values — the horizontal radius, then the vertical one.</summary>
    private static BorderRadiusSpec WithCorner(BorderRadiusSpec spec, int corner, string v)
    {
        var parts = v.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return spec;
        var x = ParseRadius(parts[0]);
        var y = parts.Length > 1 ? ParseRadius(parts[1]) : x;
        return corner switch
        {
            0 => spec with { TopLeftX = x, TopLeftY = y },
            1 => spec with { TopRightX = x, TopRightY = y },
            2 => spec with { BottomRightX = x, BottomRightY = y },
            _ => spec with { BottomLeftX = x, BottomLeftY = y },
        };
    }

    /// <summary>A length or a percentage. The percentage is KEPT as one: it is a fraction of the box,
    /// which does not exist yet at style time.</summary>
    private static RadiusLength ParseRadius(string v)
    {
        v = v.Trim();
        if (v.EndsWith('%')) return CssNumber.TryParse(v[..^1], out var pct) ? new RadiusLength(pct, true) : RadiusLength.Zero;
        return TryParsePx(v, out var px) ? new RadiusLength(px, false) : RadiusLength.Zero;
    }

    private static float ParseNum(string v) => CssNumber.TryParse(v.Trim(), out var n) ? n : 0f;

    private static int ParseWeight(string v) => v.ToLowerInvariant() switch
    {
        "bold" or "bolder" => 700,
        "normal" or "lighter" => 400,
        _ => int.TryParse(v, out var w) ? w : 400,
    };

    /// <summary>
    /// <c>line-height</c> in every spelling CSS allows for it.
    ///
    /// <list type="bullet">
    /// <item>A unitless number is a RATIO of the element's font size — the usual spelling.</item>
    /// <item><c>em</c> and <c>%</c> are the same ratio said differently (<c>2em</c> and <c>200%</c>
    /// are the ratio 2). Both used to be unrecognised and fell back to 1.2 with no diagnostic, so a
    /// deliberate line-height did nothing at all.</item>
    /// <item>A LENGTH (<c>px</c>) is an absolute line box and is kept as one. It used to be divided
    /// by a hardcoded 16 to fake a ratio, which made the line box font-size/16 times too tall —
    /// three times over at 48px, and the glyph sits at the bottom of that box, so the text landed
    /// below its own container and everything after it was pushed down the page (#181).</item>
    /// <item><c>normal</c> is the initial 1.2.</item>
    /// </list>
    ///
    /// <para>The one place this parts company with CSS: an <c>em</c>/<c>%</c> line-height computes
    /// to a length in a browser and inherits as that length, where here it inherits as the ratio and
    /// is re-resolved against each element's own font size. That differs only for a child with a
    /// different font size, and is much closer than ignoring the declaration was.</para>
    /// </summary>
    private static void ApplyLineHeight(ComputedStyle s, string v)
    {
        v = v.Trim();
        if (v.Equals("normal", StringComparison.OrdinalIgnoreCase))
        {
            s.LineHeight = 1.2f; s.LineHeightPx = null; return;
        }
        if (v.EndsWith("%", StringComparison.Ordinal)
            && CssNumber.TryParse(v[..^1], out var pct))
        {
            s.LineHeight = pct / 100f; s.LineHeightPx = null; return;
        }
        if (v.EndsWith("em", StringComparison.OrdinalIgnoreCase)
            && CssNumber.TryParse(v[..^2], out var em))
        {
            s.LineHeight = em; s.LineHeightPx = null; return;
        }
        if (v.EndsWith("px", StringComparison.OrdinalIgnoreCase))
        {
            s.LineHeightPx = ParsePx(v); return;                 // an absolute box, kept as one
        }
        if (CssNumber.TryParse(v, out var n))
        {
            s.LineHeight = n; s.LineHeightPx = null; return;
        }
        // Anything else (rem, ch, calc(…)) is not understood. Leave the value alone and let the
        // resolver's own reporting say so, rather than silently substituting a number.
        UnsupportedProperty?.Invoke("line-height", v);
    }

    // ---- grid parsers --------------------------------------------------------
    private static List<TrackSize> ParseTracks(string v) => ParseTemplate(v, out _, out _);

    /// <summary>Parse a grid template into tracks plus any <c>[name]</c> line names → 1-based line
    /// index. A numeric <c>repeat(n, …)</c> expands inline; <c>repeat(auto-fill|auto-fit, …)</c>
    /// comes out through <paramref name="autoRepeat"/> because its count is a function of the
    /// container size, which only layout knows. Line names declared AFTER an auto repeat would
    /// mis-number once it materialises — that combination is not supported.</summary>
    private static List<TrackSize> ParseTemplate(string v,
        out System.Collections.Generic.Dictionary<string, int>? lineNames, out GridAutoRepeat? autoRepeat)
    {
        lineNames = null;
        autoRepeat = null;
        var tracks = new List<TrackSize>();
        foreach (var tok in SplitTopLevel(v))
        {
            if (tok.Length > 1 && tok[0] == '[' && tok[^1] == ']') // [a b] names the line before the next track
            {
                var line = tracks.Count + 1; // 1-based line number
                foreach (var name in tok[1..^1].Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    (lineNames ??= new())[name] = line;
            }
            else if (tok.StartsWith("repeat(", StringComparison.OrdinalIgnoreCase) && tok.EndsWith(')'))
            {
                // SplitTopLevel kept the whole call as one token, so the pattern may itself contain
                // minmax(a, b) — split the count from the pattern at the first TOP-LEVEL comma (a
                // regex that stopped at the first ')' mangled every nested track function).
                var inner = tok[7..^1];
                var comma = TopLevelComma(inner);
                if (comma < 0) continue;
                var countStr = inner[..comma].Trim().ToLowerInvariant();
                var pattern = new List<TrackSize>();
                foreach (var p in SplitTopLevel(inner[(comma + 1)..])) pattern.Add(ParseTrack(p));
                if (pattern.Count == 0) continue;

                if (int.TryParse(countStr, out var count))
                    for (var r = 0; r < count; r++) tracks.AddRange(pattern);
                else if (countStr is "auto-fill" or "auto-fit")
                    // Deferred to LayoutGrid. At most one per template (as in CSS) — a second is dropped.
                    autoRepeat ??= new GridAutoRepeat(pattern, tracks.Count, countStr == "auto-fit");
            }
            else tracks.Add(ParseTrack(tok));
        }
        return tracks;
    }

    /// <summary>Index of the first comma at paren depth 0, or −1 — <c>repeat()</c>'s count/pattern
    /// separator, which a comma inside a nested <c>minmax(a, b)</c> must not be mistaken for.</summary>
    private static int TopLevelComma(string v)
    {
        var depth = 0;
        for (var i = 0; i < v.Length; i++)
        {
            var c = v[i];
            if (c == '(') depth++;
            else if (c == ')') depth = Math.Max(0, depth - 1);
            else if (c == ',' && depth == 0) return i;
        }
        return -1;
    }

    /// <summary>Split on spaces but keep parenthesised groups (minmax(...)) and [name] lists intact.</summary>
    private static List<string> SplitTopLevel(string v)
    {
        var list = new List<string>();
        var sb = new System.Text.StringBuilder();
        var depth = 0;
        foreach (var ch in v)
        {
            if (ch is '(' or '[') depth++;
            else if (ch is ')' or ']') depth--;
            if (char.IsWhiteSpace(ch) && depth == 0)
            {
                if (sb.Length > 0) { list.Add(sb.ToString()); sb.Clear(); }
            }
            else sb.Append(ch);
        }
        if (sb.Length > 0) list.Add(sb.ToString());
        return list;
    }

    private static TrackSize ParseTrack(string v)
    {
        v = v.Trim().ToLowerInvariant();
        if (v == "auto") return TrackSize.Auto;
        if (v.StartsWith("minmax("))
        {
            var inner = InnerOf(v).Split(',', StringSplitOptions.TrimEntries);
            var min = inner.Length > 0 ? ParsePx(inner[0]) : 0f;
            var max = inner.Length > 1 ? ParseTrack(inner[1]) : new TrackSize(TrackKind.Fraction, 1);
            return new TrackSize(max.Kind, max.Value, minPx: min);
        }
        if (v.EndsWith("fr")) return new TrackSize(TrackKind.Fraction, CssNumber.TryParse(v[..^2], out var fr) ? fr : 1);
        if (v.EndsWith('%')) return new TrackSize(TrackKind.Percent, CssNumber.TryParse(v[..^1], out var p) ? p : 0);
        return new TrackSize(TrackKind.Px, ParsePx(v));
    }

    private static GridPlacement ParsePlacement(string v)
    {
        // Supports: "2", "span 3", "2 / 4", "2 / span 3", and named lines ("main / main-end").
        v = v.Trim().ToLowerInvariant();
        var sides = v.Split('/', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);

        int? start = null;
        var span = 1;
        string? startName = null, endName = null;
        if (sides.Length >= 1)
        {
            if (sides[0].StartsWith("span")) span = int.TryParse(sides[0][4..].Trim(), out var sp) ? sp : 1;
            else if (int.TryParse(sides[0], out var st)) start = st;
            else startName = sides[0]; // named grid line
        }
        if (sides.Length >= 2)
        {
            var end = sides[1];
            if (end.StartsWith("span")) span = int.TryParse(end[4..].Trim(), out var sp2) ? sp2 : 1;
            else if (int.TryParse(end, out var e) && start is { } s0) span = Math.Max(1, e - s0);
            else if (!int.TryParse(end, out _)) endName = end; // named end line
        }
        return new GridPlacement(start, span, startName, endName);
    }

    /// <summary>
    /// The <c>animation</c> shorthand: a comma-separated LIST of entries, each
    /// <c>&lt;name&gt; &lt;duration&gt; [timing] [delay] [iteration-count] [direction] [fill-mode]</c>.
    ///
    /// <para>It used to split on spaces alone, so a list collapsed into one hybrid animation built
    /// from parts of each entry — the first entry's name and duration with the second's delay — and
    /// painted that confidently and silently (#284). The shorthand resets every longhand, as CSS
    /// says, which here means replacing the whole list.</para>
    /// </summary>
    private static void ParseAnimation(ComputedStyle s, string v)
    {
        var list = new List<AnimationSpec>();
        foreach (var entry in SplitTopLevel(v, ','))
            list.Add(ParseOneAnimation(entry));
        s.Animations = list.Count > 0 ? list : null;
    }

    /// <summary>One entry of the shorthand. The first time token is the duration and the second the
    /// delay; a bare number is the iteration count; the name is whatever token is none of those and
    /// not a keyword.</summary>
    private static AnimationSpec ParseOneAnimation(string v)
    {
        var a = AnimationSpec.Initial;
        var times = 0;
        foreach (var tok in SplitTopLevel(v, ' '))
        {
            var low = tok.ToLowerInvariant();
            if (low.Length == 0) continue;
            if (char.IsDigit(low[0]) || (low.Length > 1 && low[0] is '-' or '.' or '+' && (char.IsDigit(low[1]) || low[1] == '.')))
            {
                if (low.EndsWith('s')) { if (times++ == 0) a = a with { Duration = ParseSeconds(low) }; else a = a with { Delay = ParseSeconds(low) }; }
                else if (CssNumber.TryParse(low, out var n)) a = a with { Iterations = Math.Max(0f, n) };
                continue;
            }
            switch (low)
            {
                case "infinite": a = a with { Iterations = float.PositiveInfinity }; break;
                case "forwards": a = a with { FillForwards = true }; break;
                case "backwards": a = a with { FillBackwards = true }; break;
                case "both": a = a with { FillForwards = true, FillBackwards = true }; break;
                // The timing keywords USED TO BE MATCHED AND DROPPED HERE, which is why ease-out and
                // linear produced identical values: every animation ran linearly however it was
                // written. The curve was already implemented for transitions.
                case "none" or "step-start" or "step-end"
                     or "normal" or "reverse" or "alternate" or "alternate-reverse" or "running" or "paused": break;
                default:
                    if (ParseEasing(tok) is { } e) { a = a with { Timing = e }; break; }
                    a = a.Name is null ? a with { Name = tok } : a;
                    break;
            }
        }
        return a;
    }

    /// <summary>
    /// Apply one <c>animation-*</c> longhand across the list: its comma-separated values pair with
    /// the entries by index, the shorter list repeating — the same rule the background longhands
    /// follow, and what CSS specifies for both (#284).
    /// </summary>
    private static List<AnimationSpec> PerAnimation(List<AnimationSpec>? existing, string v,
        Func<AnimationSpec, string, AnimationSpec> apply)
    {
        var parts = SplitTopLevel(v, ',');
        var baseList = existing is { Count: > 0 } ? existing : [AnimationSpec.Initial];
        if (parts.Count == 0) return baseList;
        var n = Math.Max(parts.Count, baseList.Count);
        var result = new List<AnimationSpec>(n);
        for (var i = 0; i < n; i++) result.Add(apply(baseList[i % baseList.Count], parts[i % parts.Count]));
        return result;
    }

    private static float ParseIterations(string v)
    {
        v = v.Trim().ToLowerInvariant();
        if (v == "infinite") return float.PositiveInfinity;
        return CssNumber.TryParse(v, out var n) ? Math.Max(0f, n) : 1f;
    }

    private static float ParseSeconds(string v)
    {
        v = v.Trim().ToLowerInvariant();
        if (v.EndsWith("ms")) return CssNumber.TryParse(v[..^2], out var ms) ? ms / 1000f : 0f;
        if (v.EndsWith('s')) return CssNumber.TryParse(v[..^1], out var sec) ? sec : 0f;
        return CssNumber.TryParse(v, out var n) ? n : 0f;
    }

    // transition: <prop|all> <duration> [timing] [delay] [, <prop> <duration> …]. A later `transition`
    // declaration replaces the whole list (CSS shorthand semantics). Splitting is paren-aware so a
    // cubic-bezier(...)'s inner commas/spaces don't split the list or tokens.
    /// <summary>
    /// <c>clip-path</c>: the four basic shapes (#268). <c>none</c> clears; a reference
    /// (<c>url(#mask)</c>), <c>path()</c> and a bare geometry box are reported as unsupported and
    /// leave the element unclipped, which is what they did before.
    /// </summary>
    private static ClipShape? ParseClipPath(string v, string prop)
    {
        var t = v.Trim();
        // A trailing geometry box (`inset(…) border-box`) names the reference box; the border box
        // is the only one here, so the keyword is dropped rather than failing the shape.
        foreach (var box in GeometryBoxes)
            if (t.EndsWith(box, StringComparison.OrdinalIgnoreCase)) { t = t[..^box.Length].Trim(); break; }
        if (t.Equals("none", StringComparison.OrdinalIgnoreCase)) return null;
        var open = t.IndexOf('(');
        if (open <= 0 || !t.EndsWith(')')) { UnsupportedProperty?.Invoke(prop, v); return null; }
        var inner = t[(open + 1)..^1].Trim();
        switch (t[..open].Trim().ToLowerInvariant())
        {
            case "inset": return ParseInset(inner);
            case "circle": return ParseRound(inner, ClipShapeKind.Circle);
            case "ellipse": return ParseRound(inner, ClipShapeKind.Ellipse);
            case "polygon": return ParsePolygon(inner);
            default: UnsupportedProperty?.Invoke(prop, v); return null;
        }
    }

    private static readonly string[] GeometryBoxes =
        ["margin-box", "border-box", "padding-box", "content-box", "fill-box", "stroke-box", "view-box"];

    // inset( <length-percentage>{1,4} [ round <border-radius> ]? ) — the edges mirror as margin's do.
    private static ClipShape ParseInset(string inner)
    {
        var toks = SplitTopLevel(inner, ' ');
        var round = toks.FindIndex(x => x.Equals("round", StringComparison.OrdinalIgnoreCase));
        var edges = (round < 0 ? toks : toks[..round]).Select(ParseLen).ToList();
        var shape = new ClipShape { Kind = ClipShapeKind.Inset };
        if (edges.Count > 0)
        {
            shape.Top = edges[0];
            shape.Right = edges.Count > 1 ? edges[1] : edges[0];
            shape.Bottom = edges.Count > 2 ? edges[2] : edges[0];
            shape.Left = edges.Count > 3 ? edges[3] : shape.Right;
        }
        if (round >= 0 && round + 1 < toks.Count) shape.Round = ParseBorderRadius(string.Join(' ', toks[(round + 1)..]));
        return shape;
    }

    // circle( [<radius>]? [ at <position> ]? ) / ellipse( [<rx> <ry>]? [ at <position> ]? ).
    private static ClipShape ParseRound(string inner, ClipShapeKind kind)
    {
        var shape = new ClipShape { Kind = kind };
        var at = inner.IndexOf(" at ", StringComparison.OrdinalIgnoreCase);
        var radii = at < 0 ? inner : inner[..at];
        var pos = at < 0 ? null : inner[(at + 4)..];
        var toks = SplitTopLevel(radii, ' ');
        if (toks.Count > 0) shape.RX = Radius(toks[0], shape);
        shape.RY = kind == ClipShapeKind.Ellipse && toks.Count > 1 ? Radius(toks[1], shape) : shape.RX;
        if (pos is { Length: > 0 })
        {
            var g = WithPosition(BackgroundGeometry.Default, pos);
            shape.CX = g.PosX; shape.CY = g.PosY;
        }
        return shape;

        static Length Radius(string tok, ClipShape shape)
        {
            switch (tok.ToLowerInvariant())
            {
                case "closest-side": return Length.Auto;
                case "farthest-side": shape.FarthestSide = true; return Length.Auto;
                default: return ParseLen(tok);
            }
        }
    }

    // polygon( [<fill-rule>,]? [<x> <y>]# )
    private static ClipShape ParsePolygon(string inner)
    {
        var shape = new ClipShape { Kind = ClipShapeKind.Polygon };
        var pts = new List<Length>();
        foreach (var seg in SplitTopLevel(inner, ','))
        {
            var low = seg.ToLowerInvariant();
            if (low == "evenodd") { shape.EvenOdd = true; continue; }
            if (low == "nonzero") continue;
            var xy = SplitTopLevel(seg, ' ');
            if (xy.Count < 2) continue;
            pts.Add(ParseLen(xy[0])); pts.Add(ParseLen(xy[1]));
        }
        shape.Points = [.. pts];
        return shape;
    }

    /// <summary>
    /// The <c>background</c> shorthand, token by token.
    ///
    /// <para>It used to be one call to the gradient parser on the whole value and, failing that, one
    /// to the colour parser — so <c>linear-gradient(…) no-repeat</c> matched neither, the whole
    /// declaration was dropped, and the element painted NOTHING: not the gradient tiled, not the
    /// gradient once, with no diagnostic (#265). The longhands worked, which is how it was found —
    /// a probe for background-size wrote its control this way and the control went blank. 10 of 165
    /// designed compositions in one corpus write a keyword after the image.</para>
    ///
    /// <para>As in CSS the shorthand resets every longhand first, then each comma-separated layer
    /// is read: a colour, an image (gradient or <c>url()</c>), repeat keywords, a position, and a
    /// size after a <c>/</c>. The image comes from the FIRST layer that has one and the colour from
    /// whichever layer names it; a token the engine does not know (<c>fixed</c>, a box keyword) is
    /// stepped over rather than costing the layer. Only one image layer is painted.</para>
    /// </summary>
    private static void ParseBackgroundShorthand(ComputedStyle s, string v)
    {
        s.Background = SKColors.Transparent;
        s.BackgroundLayers = null;
        s.BackgroundGeometries = null;
        List<BackgroundLayer>? layers = null;
        List<BackgroundGeometry>? geometries = null;
        foreach (var layer in SplitTopLevel(v, ','))
        {
            var geom = BackgroundGeometry.Default;
            var repeatSeen = false;
            var position = new List<string>();
            var size = new List<string>();
            var inSize = false;
            Gradient? gradient = null;
            string? src = null;
            ShaderUse? shader = null;
            foreach (var raw in SplitSlashes(SplitTopLevel(layer, ' ')))
            {
                if (raw == "/") { inSize = true; continue; }
                var low = raw.ToLowerInvariant();
                if (inSize) { size.Add(low); continue; }
                if (ParseGradient(raw) is { } g) { gradient = g; continue; }
                if (ParseUrl(raw) is { } u) { src = u; continue; }
                if (ShaderUse.Parse(raw) is { } sh) { shader = sh; continue; }
                if (Colors.TryParse(raw, out var c)) { s.Background = c; continue; }
                if (low is "repeat" or "no-repeat" or "repeat-x" or "repeat-y" or "space" or "round")
                {
                    // The two-value form (`repeat no-repeat`) is per axis; one word is both.
                    geom = repeatSeen ? WithRepeat(geom, (geom.RepeatX ? "repeat " : "no-repeat ") + low)
                                      : WithRepeat(geom, low);
                    repeatSeen = true;
                    continue;
                }
                if (low is "left" or "right" or "top" or "bottom" or "center" or "centre" || IsLengthToken(low))
                { position.Add(low); continue; }
                // `fixed`, `scroll`, `local`, `border-box`, `padding-box`, `content-box`: attachment
                // and the clip/origin boxes. Not implemented and not worth losing the layer over.
            }
            if (position.Count > 0) geom = WithPosition(geom, string.Join(' ', position));
            if (size.Count > 0) geom = WithSize(geom, string.Join(' ', size));
            // Every layer is kept, in the order written — the first ends up on top (#279). A layer
            // that names only a colour (the last one usually does) contributes no image.
            if (gradient is not null || src is not null || shader is not null)
            {
                (layers ??= []).Add(shader is not null ? new BackgroundLayer(null, null, shader)
                                                       : new BackgroundLayer(gradient, src));
                (geometries ??= []).Add(geom);
            }
        }
        s.BackgroundLayers = layers;
        s.BackgroundGeometries = geometries;
    }

    /// <summary>
    /// Apply one geometry longhand across the layers: its comma-separated values pair with the
    /// layers by index, and the shorter of the two lists repeats — which is what CSS does, and why
    /// <c>background-size: 50%, cover</c> beside <c>background-position: left</c> gives two sized
    /// layers that share one position (#279).
    /// </summary>
    private static List<BackgroundGeometry> PerLayer(List<BackgroundGeometry>? existing, string v,
        Func<BackgroundGeometry, string, BackgroundGeometry> apply)
    {
        var parts = SplitTopLevel(v, ',');
        var baseList = existing is { Count: > 0 } ? existing : [BackgroundGeometry.Default];
        if (parts.Count == 0) return baseList;
        var n = Math.Max(parts.Count, baseList.Count);
        var result = new List<BackgroundGeometry>(n);
        for (var i = 0; i < n; i++) result.Add(apply(baseList[i % baseList.Count], parts[i % parts.Count]));
        return result;
    }

    /// <summary>`center/cover` and `center / cover` are the same thing: a size follows a slash, and
    /// the slash may be glued to either neighbour. Splits it out as its own token.</summary>
    private static IEnumerable<string> SplitSlashes(List<string> toks)
    {
        foreach (var t in toks)
        {
            if (t == "/" || t.IndexOf('/') < 0 || t.Contains('(')) { yield return t; continue; }
            var i = t.IndexOf('/');
            if (i > 0) yield return t[..i];
            yield return "/";
            if (i + 1 < t.Length) yield return t[(i + 1)..];
        }
    }

    private static bool IsLengthToken(string low) =>
        low.EndsWith('%') || low.EndsWith("px") || low.EndsWith("em") || low.StartsWith("calc(")
        || (low.Length > 0 && (char.IsDigit(low[0]) || low[0] == '-' || low[0] == '.'));

    /// <summary>The <c>background-image</c> longhand: a comma-separated list of layers, first on
    /// top. It does NOT reset the geometry longhands, which keep pairing by index (#279).</summary>
    private static void ParseBackgroundImage(ComputedStyle s, string v)
    {
        var t = v.Trim();
        if (t.Equals("none", StringComparison.OrdinalIgnoreCase)) { s.BackgroundLayers = null; return; }
        List<BackgroundLayer>? layers = null;
        foreach (var seg in SplitTopLevel(t, ','))
        {
            if (ParseGradient(seg) is { } g) (layers ??= []).Add(new BackgroundLayer(g, null));
            else if (ParseUrl(seg) is { } u) (layers ??= []).Add(new BackgroundLayer(null, u));
            else if (ShaderUse.Parse(seg) is { } sh) (layers ??= []).Add(new BackgroundLayer(null, null, sh));
        }
        if (layers is not null) s.BackgroundLayers = layers;
    }

    /// <summary><c>url("x")</c>, <c>url('x')</c> or <c>url(x)</c> → <c>x</c>; null for anything else.</summary>
    private static string? ParseUrl(string tok)
    {
        var t = tok.Trim();
        if (!t.StartsWith("url(", StringComparison.OrdinalIgnoreCase) || !t.EndsWith(')')) return null;
        var inner = t[4..^1].Trim().Trim(QuoteChars);
        return inner.Length > 0 ? inner : null;
    }

    private static readonly char[] QuoteChars = ['"', (char)39];

    /// <summary><c>background-size</c>: <c>cover</c>, <c>contain</c>, <c>auto</c>, or one or two
    /// lengths/percentages (a lone value is the width; the height stays <c>auto</c>).</summary>
    private static BackgroundGeometry WithSize(BackgroundGeometry g, string v)
    {
        var parts = v.Trim().ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0) return g;
        return parts[0] switch
        {
            "cover" => g with { Size = BackgroundSizeKind.Cover },
            "contain" => g with { Size = BackgroundSizeKind.Contain },
            "auto" when parts.Length == 1 || parts[1] == "auto" => g with { Size = BackgroundSizeKind.Auto },
            _ => g with
            {
                Size = BackgroundSizeKind.Length,
                Width = ParseLen(parts[0]),
                Height = parts.Length > 1 ? ParseLen(parts[1]) : Length.Auto,
            },
        };
    }

    /// <summary><c>background-position</c>: the same grammar as <c>transform-origin</c> — edge
    /// keywords in either order, <c>center</c>, lengths and percentages. The four-value offset form
    /// (<c>right 10px bottom 5px</c>) reads as the keywords alone.</summary>
    private static BackgroundGeometry WithPosition(BackgroundGeometry g, string v)
    {
        var parts = v.Trim().ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0) return g;
        var x = new Length(LengthUnit.Percent, 50f);
        var y = new Length(LengthUnit.Percent, 50f);
        var xs = new List<string>(); var ys = new List<string>(); var free = new List<string>();
        foreach (var p in parts)
        {
            if (IsHorizontalKeyword(p)) xs.Add(p);
            else if (IsVerticalKeyword(p)) ys.Add(p);
            else if (p is "center" or "centre") free.Add(p);
            else if (IsLengthToken(p)) free.Add(p);
        }
        if (xs.Count == 0 && ys.Count == 0)
        {
            // Positional: first is x, second is y; a lone value leaves y centred.
            if (free.Count > 0) x = OriginComponent(free[0]);
            if (free.Count > 1) y = OriginComponent(free[1]);
        }
        else
        {
            if (xs.Count > 0) x = OriginComponent(xs[0]);
            if (ys.Count > 0) y = OriginComponent(ys[0]);
            // A keyword on one axis and a free value: the free one is the other axis.
            if (free.Count > 0) { if (xs.Count == 0) x = OriginComponent(free[0]); else if (ys.Count == 0) y = OriginComponent(free[0]); }
        }
        return g with { PosX = x, PosY = y };
    }

    /// <summary><c>background-repeat</c>: one word for both axes, or two, one per axis.
    /// <c>space</c> and <c>round</c> are read as <c>repeat</c>.</summary>
    private static BackgroundGeometry WithRepeat(BackgroundGeometry g, string v)
    {
        var parts = v.Trim().ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0) return g;
        if (parts.Length == 1)
            return parts[0] switch
            {
                "no-repeat" => g with { RepeatX = false, RepeatY = false },
                "repeat-x" => g with { RepeatX = true, RepeatY = false },
                "repeat-y" => g with { RepeatX = false, RepeatY = true },
                _ => g with { RepeatX = true, RepeatY = true },
            };
        return g with { RepeatX = parts[0] != "no-repeat", RepeatY = parts[1] != "no-repeat" };
    }

    // linear-gradient([<angle>|to <side>], stop, stop, …) / radial-gradient([shape,] stop, …).
    // A stop is a colour with an optional position ("#f00 40%"). Returns null if v isn't a gradient.
    private static Gradient? ParseGradient(string v)
    {
        v = v.Trim();
        var lower = v.ToLowerInvariant();
        GradientKind kind;
        if (lower.StartsWith("linear-gradient(") && v.EndsWith(')')) kind = GradientKind.Linear;
        else if (lower.StartsWith("radial-gradient(") && v.EndsWith(')')) kind = GradientKind.Radial;
        else return null;

        var segs = SplitTopLevel(v[(v.IndexOf('(') + 1)..^1], ',');
        if (segs.Count < 2) return null;

        var angle = 180f; // CSS default: to bottom
        var start = 0;
        var radial = default(RadialSpec);
        if (kind == GradientKind.Linear && ParseAngle(segs[0]) is { } a) { angle = a; start = 1; }
        // The prelude used to be stepped over entirely, so `at 18% 20%`, the shape and every size
        // keyword did nothing (#278). A prelude is any first segment that is not a colour stop.
        else if (kind == GradientKind.Radial && !IsColorStop(segs[0])) { radial = ParseRadialPrelude(segs[0]); start = 1; }

        var stops = new List<GradientStop>();
        for (var i = start; i < segs.Count; i++)
        {
            SKColor? col = null;
            var pos = float.NaN;
            var px = float.NaN;
            foreach (var p in SplitTopLevel(segs[i], ' '))
            {
                if (Colors.TryParse(p, out var c)) col = c;
                else if (p.EndsWith('%') && CssNumber.TryParse(p[..^1], out var pct)) pos = pct / 100f;
                // A length position is kept as px and resolved against the gradient box at paint
                // time (#273). Only `%` was read before; a px stop was silently unpositioned.
                else if (TryParsePx(p, out var len)) px = len;
            }
            if (col is { } cc) stops.Add(new GradientStop(cc, pos, px));
        }
        return stops.Count >= 2 ? new Gradient(kind, angle, stops, radial) : null;
    }

    /// <summary>
    /// A radial gradient's prelude: <c>[ &lt;ending-shape&gt; || &lt;size&gt; ]? [ at &lt;position&gt; ]?</c>
    /// — e.g. <c>circle at 18% 20%</c>, <c>ellipse closest-side</c>, <c>60px at left top</c> (#278).
    ///
    /// <para>The position takes the same grammar as <c>background-position</c>, so it is read by the
    /// same helper; a percentage there is a fraction of the BOX rather than of the spare room, which
    /// is the one difference, and it is applied where the centre is resolved.</para>
    /// </summary>
    private static RadialSpec ParseRadialPrelude(string prelude)
    {
        var spec = default(RadialSpec);
        var t = prelude.Trim();

        // `at` splits the shape/size half from the position half. Handled before tokenising because
        // a bare `at left top` has no shape half at all.
        string? position = null;
        if (t.StartsWith("at ", StringComparison.OrdinalIgnoreCase)) { position = t[3..]; t = ""; }
        else
        {
            var at = t.IndexOf(" at ", StringComparison.OrdinalIgnoreCase);
            if (at >= 0) { position = t[(at + 4)..]; t = t[..at]; }
        }

        var radii = new List<Length>();
        foreach (var tok in SplitTopLevel(t, ' '))
            switch (tok.ToLowerInvariant())
            {
                case "circle": spec = spec with { Shape = RadialShape.Circle }; break;
                case "ellipse": spec = spec with { Shape = RadialShape.Ellipse }; break;
                case "closest-side": spec = spec with { Extent = RadialExtent.ClosestSide }; break;
                case "closest-corner": spec = spec with { Extent = RadialExtent.ClosestCorner }; break;
                case "farthest-side": spec = spec with { Extent = RadialExtent.FarthestSide }; break;
                case "farthest-corner": spec = spec with { Extent = RadialExtent.FarthestCorner }; break;
                default: if (ParseLen(tok) is { IsDefinite: true } len) radii.Add(len); break;
            }

        if (radii.Count > 0)
        {
            // One length sizes a circle; two size an ellipse. A sized gradient has no extent.
            spec = spec with { RadiusX = radii[0], RadiusY = radii.Count > 1 ? radii[1] : radii[0] };
            if (radii.Count > 1) spec = spec with { Shape = RadialShape.Ellipse };
        }

        if (position is { Length: > 0 })
        {
            var g = WithPosition(BackgroundGeometry.Default, position);
            spec = spec with { CenterX = g.PosX, CenterY = g.PosY };
        }
        return spec;
    }

    private static bool IsColorStop(string seg)
    {
        var toks = SplitTopLevel(seg, ' ');
        return toks.Count > 0 && Colors.TryParse(toks[0], out _);
    }

    // A gradient direction → CSS angle in degrees (0 = to top, 90 = to right). Null if not an angle.
    private static float? ParseAngle(string seg)
    {
        var t = seg.Trim().ToLowerInvariant();
        if (t.EndsWith("deg") && CssNumber.TryParse(t[..^3], out var d)) return d;
        if (t.StartsWith("to "))
            return t[3..].Trim() switch
            {
                "top" => 0f, "right" => 90f, "bottom" => 180f, "left" => 270f,
                "top right" or "right top" => 45f, "bottom right" or "right bottom" => 135f,
                "bottom left" or "left bottom" => 225f, "top left" or "left top" => 315f,
                _ => null,
            };
        return null;
    }

    // box-shadow: [inset] <dx> <dy> [blur] [spread] [color], … (comma-separated layers).
    private static void ParseBoxShadow(ComputedStyle s, string v)
    {
        if (v.Trim().Equals("none", StringComparison.OrdinalIgnoreCase)) { s.BoxShadow = null; return; }
        var list = new List<BoxShadow>();
        foreach (var seg in SplitTopLevel(v, ','))
        {
            var inset = false;
            var color = new SKColor(0, 0, 0, 0x40); // default when a layer omits its colour
            var lens = new List<float>();
            foreach (var tok in SplitTopLevel(seg, ' '))
            {
                if (tok.Equals("inset", StringComparison.OrdinalIgnoreCase)) inset = true;
                else if (Colors.TryParse(tok, out var c)) color = c;
                else lens.Add(ParsePx(tok));
            }
            if (lens.Count < 2) continue; // need at least offset-x and offset-y
            list.Add(new BoxShadow(lens[0], lens[1],
                lens.Count > 2 ? MathF.Max(0, lens[2]) : 0f,
                lens.Count > 3 ? lens[3] : 0f, color, inset));
        }
        s.BoxShadow = list.Count > 0 ? list : null;
    }

    private static void ParseTransition(ComputedStyle s, string v)
    {
        var list = new List<TransitionSpec>();
        foreach (var seg in SplitTopLevel(v, ','))
        {
            string prop = "all";
            float dur = 0, delay = 0;
            var times = 0;
            var ease = Easing.Ease; // CSS default timing
            foreach (var tok in SplitTopLevel(seg, ' '))
            {
                if (IsTime(tok, out var secs)) { if (times++ == 0) dur = secs; else delay = secs; }
                else if (ParseEasing(tok) is { } e) ease = e;
                else prop = tok.ToLowerInvariant();
            }
            if (prop == "background-color") prop = "background";
            else if (prop == "border") prop = "border-color";
            list.Add(new TransitionSpec(prop, dur, delay, ease));
        }
        s.Transitions = list;
    }

    // Split on `sep` at the top level only (ignoring separators inside parentheses).
    private static List<string> SplitTopLevel(string s, char sep)
    {
        var parts = new List<string>();
        int depth = 0, start = 0;
        for (var i = 0; i < s.Length; i++)
        {
            var c = s[i];
            if (c == '(') depth++;
            else if (c == ')') { if (depth > 0) depth--; }
            else if (c == sep && depth == 0)
            {
                var t = s[start..i].Trim();
                if (t.Length > 0) parts.Add(t);
                start = i + 1;
            }
        }
        var last = s[start..].Trim();
        if (last.Length > 0) parts.Add(last);
        return parts;
    }

    // A timing function: an easing keyword or a cubic-bezier(x1,y1,x2,y2) literal.
    private static Easing? ParseEasing(string tok)
    {
        var t = tok.Trim().ToLowerInvariant();
        if (Easing.FromKeyword(t) is { } k) return k;
        if (t.StartsWith("cubic-bezier(", StringComparison.Ordinal) && t.EndsWith(')'))
        {
            var nums = t[13..^1].Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            if (nums.Length == 4
                && CssNumber.TryParse(nums[0], out var x1) && CssNumber.TryParse(nums[1], out var y1)
                && CssNumber.TryParse(nums[2], out var x2) && CssNumber.TryParse(nums[3], out var y2))
                return new Easing(EasingKind.Bezier, Math.Clamp(x1, 0f, 1f), y1, Math.Clamp(x2, 0f, 1f), y2);
        }
        return null;
    }

    private static bool IsTime(string tok, out float seconds)
    {
        seconds = 0f;
        var t = tok.ToLowerInvariant();
        if (t.EndsWith("ms")) { if (CssNumber.TryParse(t[..^2], out var ms)) { seconds = ms / 1000f; return true; } return false; }
        if (t.EndsWith('s') && CssNumber.TryParse(t[..^1], out var sec)) { seconds = sec; return true; }
        return false;
    }

    private static readonly Regex _transformFn = TransformFnPattern();
    private static readonly Regex _filterFn = FilterFnPattern();

    // filter: blur(4px) brightness(1.2) grayscale(50%) drop-shadow(2px 3px 4px #0008) …
    // …and shader(name, uniform value, …), which is not a FilterOp: it has a name and a variable
    // number of uniforms rather than three floats, and it is painted by a different mechanism (the
    // element is recorded and handed to the shader, rather than composited through an image filter).
    // The two lists are kept apart and both come from this one declaration, so `filter: none`
    // clears both and a later `filter` replaces both.
    private static void ParseFilter(ComputedStyle s, string v)
    {
        s.Filter = ParseFilterOps(v, out var shaders);
        s.ShaderFilters = shaders;
    }

    private static List<FilterOp>? ParseFilterOps(string v) => ParseFilterOps(v, out _);

    private static List<FilterOp>? ParseFilterOps(string v, out List<ShaderUse>? shaders)
    {
        shaders = null;
        if (v.Trim().Equals("none", StringComparison.OrdinalIgnoreCase)) return null;
        var ops = new List<FilterOp>();
        foreach (Match m in _filterFn.Matches(v))
        {
            var fn = m.Groups[1].Value.ToLowerInvariant();
            var arg = m.Groups[2].Value.Trim();
            switch (fn)
            {
                case "shader": if (ShaderUse.ParseArguments(arg) is { } use) (shaders ??= []).Add(use); break;
                case "blur": ops.Add(new FilterOp(FilterKind.Blur, ParsePx(arg), 0, 0, default)); break;
                case "brightness": ops.Add(new FilterOp(FilterKind.Brightness, Amount(arg), 0, 0, default)); break;
                case "contrast": ops.Add(new FilterOp(FilterKind.Contrast, Amount(arg), 0, 0, default)); break;
                case "grayscale" or "greyscale": ops.Add(new FilterOp(FilterKind.Grayscale, Amount(arg), 0, 0, default)); break;
                case "saturate": ops.Add(new FilterOp(FilterKind.Saturate, Amount(arg), 0, 0, default)); break;
                case "sepia": ops.Add(new FilterOp(FilterKind.Sepia, Amount(arg), 0, 0, default)); break;
                case "invert": ops.Add(new FilterOp(FilterKind.Invert, Amount(arg), 0, 0, default)); break;
                case "opacity": ops.Add(new FilterOp(FilterKind.Opacity, Amount(arg), 0, 0, default)); break;
                case "drop-shadow":
                {
                    float dx = 0, dy = 0, blur = 0;
                    var col = new SKColor(0, 0, 0, 0x80);
                    var li = 0;
                    foreach (var p in arg.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                    {
                        if (Colors.TryParse(p, out var c)) col = c;
                        else { var px = ParsePx(p); if (li == 0) dx = px; else if (li == 1) dy = px; else blur = px; li++; }
                    }
                    ops.Add(new FilterOp(FilterKind.DropShadow, dx, dy, blur, col));
                    break;
                }
            }
        }
        return ops.Count > 0 ? ops : null;
    }

    /// <summary>An SVG paint: a colour, <c>none</c>, <c>currentColor</c>, or a paint server the
    /// drawing cannot resolve (transparent — see the <c>fill</c> case). An unreadable value leaves
    /// the cascade where it was, so a typo does not paint black.</summary>
    private static SKColor? ParseSvgPaint(string v, SKColor currentColor)
    {
        v = v.Trim();
        if (v.Equals("none", StringComparison.OrdinalIgnoreCase)) return SKColors.Transparent;
        if (v.Equals("currentcolor", StringComparison.OrdinalIgnoreCase)) return currentColor;
        if (v.StartsWith("url(", StringComparison.OrdinalIgnoreCase)) return SKColors.Transparent;
        return Colors.TryParse(v, out var c) ? c : null;
    }

    /// <summary><c>stroke-dasharray</c>: <c>none</c> is an empty array (solid); a list is read in
    /// user units, and an odd list is repeated to make it even, as SVG and Skia both require.</summary>
    private static float[] ParseDashArray(string v)
    {
        if (v.Trim().Equals("none", StringComparison.OrdinalIgnoreCase)) return [];
        var outp = new List<float>();
        foreach (var part in v.Split([' ', ','], StringSplitOptions.RemoveEmptyEntries))
            if (TryParsePx(part, out var n) && n >= 0) outp.Add(n);
        if (outp.Count % 2 == 1) outp.AddRange(outp.ToArray());
        return [.. outp];
    }

    // A filter amount: bare number or percentage (100% → 1.0). Defaults to 1.0.
    private static float Amount(string v)
    {
        v = v.Trim();
        if (v.EndsWith('%')) return CssNumber.TryParse(v[..^1], out var pct) ? pct / 100f : 1f;
        return CssNumber.TryParse(v, out var n) ? n : 1f;
    }

    private static void ParseTransform(ComputedStyle s, string v)
    {
        foreach (Match m in _transformFn.Matches(v))
        {
            var fn = m.Groups[1].Value.ToLowerInvariant();
            var args = m.Groups[2].Value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            float N(int i, float d) => i < args.Length && CssNumber.TryParse(args[i].TrimEnd('d', 'e', 'g'), out var n) ? n : d;
            // A translate argument is a <length-percentage>: px and % are kept in SEPARATE fields,
            // because the percentage is of the element's own box and that box does not exist yet.
            // Reading it through the px parser turned `translate(-50%, -50%)` into no transform at
            // all, with nothing to say so (#258).
            (float Px, float Pct) T(int i)
            {
                if (i >= args.Length) return (0f, 0f);
                var a = args[i].Trim();
                if (a.EndsWith('%') && CssNumber.TryParse(a[..^1], out var pct)) return (0f, pct);
                return (ParsePx(a), 0f);
            }
            switch (fn)
            {
                case "translate":
                    (s.TranslateX, s.TranslateXPct) = T(0);
                    (s.TranslateY, s.TranslateYPct) = T(1);
                    s.HasTransform = true; break;
                case "translatex": (s.TranslateX, s.TranslateXPct) = T(0); s.HasTransform = true; break;
                case "translatey": (s.TranslateY, s.TranslateYPct) = T(0); s.HasTransform = true; break;
                case "scale": s.ScaleX = N(0, 1); s.ScaleY = args.Length > 1 ? N(1, 1) : s.ScaleX; s.HasTransform = true; break;
                case "scalex": s.ScaleX = N(0, 1); s.HasTransform = true; break;
                case "scaley": s.ScaleY = N(0, 1); s.HasTransform = true; break;
                case "rotate" or "rotatez": s.RotateDeg = N(0, 0); s.HasTransform = true; break;

                // The third dimension (#269). These used to parse and paint nothing (#201).
                case "rotatex": s.RotateXDeg = N(0, 0); s.HasTransform = true; break;
                case "rotatey": s.RotateYDeg = N(0, 0); s.HasTransform = true; break;
                case "rotate3d":
                {
                    // Only an axis-aligned vector maps onto the three rotations the engine keeps;
                    // an arbitrary axis would need a matrix the cascade cannot interpolate.
                    float ax = N(0, 0), ay = N(1, 0), az = N(2, 0), ang = N(3, 0);
                    if (ax != 0 && ay == 0 && az == 0) s.RotateXDeg = ang * MathF.Sign(ax);
                    else if (ay != 0 && ax == 0 && az == 0) s.RotateYDeg = ang * MathF.Sign(ay);
                    else if (az != 0 && ax == 0 && ay == 0) s.RotateDeg = ang * MathF.Sign(az);
                    else UnsupportedProperty?.Invoke("transform: rotate3d() about an axis that is not x, y or z", v);
                    s.HasTransform = true; break;
                }
                case "translate3d":
                    (s.TranslateX, s.TranslateXPct) = T(0);
                    (s.TranslateY, s.TranslateYPct) = T(1);
                    s.TranslateZ = args.Length > 2 ? ParsePx(args[2]) : 0f;
                    s.HasTransform = true; break;
                case "translatez": s.TranslateZ = ParsePx(args[0]); s.HasTransform = true; break;
                case "scale3d": s.ScaleX = N(0, 1); s.ScaleY = N(1, 1); s.HasTransform = true; break;
                case "scalez": break;   // no effect on a flat projection, as in a browser
                case "perspective": s.PerspectiveFn = MathF.Max(0f, ParsePx(args[0])); s.HasTransform = true; break;
            }
        }
    }

    /// <summary>
    /// <c>transform-origin: [ left | center | right | &lt;length-percentage&gt; ]
    ///                      [ top | center | bottom | &lt;length-percentage&gt; ]?</c>
    /// — the transform's fixed point. A third (z) value is accepted and ignored; this is a 2D engine.
    /// </summary>
    private static void ParseTransformOrigin(ComputedStyle s, string v)
    {
        var parts = v.ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0) return;
        s.TransformOriginSet = true;

        // Keywords are legal in EITHER order (`top left` == `left top`, `bottom center` ==
        // `center bottom`), so detect a swapped pair before assigning positionally. The pair is
        // swapped whenever EITHER end says so: a vertical keyword first, or a horizontal keyword
        // second. Requiring both misread the most common chart form of all, `bottom center` (#63) —
        // its second word names no axis, so it fell through to positional, `bottom` was read as an
        // X of 100%, and the origin came out right-middle: for a scaleY, indistinguishable from
        // unset, which is precisely the symptom #54 had just fixed.
        if (parts.Length >= 2 && (IsVerticalKeyword(parts[0]) || IsHorizontalKeyword(parts[1])))
            (parts[0], parts[1]) = (parts[1], parts[0]);

        // A lone vertical keyword sets Y and leaves X centred — `transform-origin: bottom` is the
        // common bar-chart case, and reading it as an X offset would anchor the wrong axis.
        if (parts.Length == 1 && IsVerticalKeyword(parts[0]))
        {
            s.TransformOriginY = OriginComponent(parts[0]);
            s.TransformOriginX = new Length(LengthUnit.Percent, 50f);
            return;
        }

        s.TransformOriginX = OriginComponent(parts[0]);
        s.TransformOriginY = parts.Length >= 2 ? OriginComponent(parts[1]) : new Length(LengthUnit.Percent, 50f);
    }

    private static bool IsHorizontalKeyword(string p) => p is "left" or "right";
    private static bool IsVerticalKeyword(string p) => p is "top" or "bottom";

    /// <summary>One <c>transform-origin</c> component: an edge/centre keyword, or a length/percentage.</summary>
    private static Length OriginComponent(string p) => p switch
    {
        "left" or "top" => Length.Zero,
        "center" or "centre" => new Length(LengthUnit.Percent, 50f),
        "right" or "bottom" => new Length(LengthUnit.Percent, 100f),
        _ => ParseLen(p),
    };

    private static void ParseFlexShorthand(ComputedStyle s, string v)
    {
        // The keyword forms. Only numbers were understood, so `flex: none` — the ordinary way to say
        // "do not let this shrink" — parsed as nothing at all and left the item shrinking, silently.
        // The repository's own sidebar icons ask for it and were relying on a no-op.
        switch (v.Trim().ToLowerInvariant())
        {
            case "none":                                    // 0 0 auto
                s.FlexGrow = 0; s.FlexShrink = 0; s.FlexBasis = Length.Auto; return;
            case "auto":                                    // 1 1 auto
                s.FlexGrow = 1; s.FlexShrink = 1; s.FlexBasis = Length.Auto; return;
            case "initial":                                 // 0 1 auto
                s.FlexGrow = 0; s.FlexShrink = 1; s.FlexBasis = Length.Auto; return;
        }

        var parts = v.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 1 && CssNumber.TryParse(parts[0], out var g)) { s.FlexGrow = g; s.FlexShrink = 1; s.FlexBasis = new Length(LengthUnit.Px, 0); return; }
        if (parts.Length >= 1 && CssNumber.TryParse(parts[0], out var grow)) s.FlexGrow = grow;
        if (parts.Length >= 2 && CssNumber.TryParse(parts[1], out var shrink)) s.FlexShrink = shrink;
        if (parts.Length >= 3) s.FlexBasis = ParseLen(parts[2]);
    }

    /// <summary>Which edge a longhand is talking about; <see cref="Side.All"/> is the shorthand.</summary>
    private enum Side { All, Top, Right, Bottom, Left }

    /// <summary><c>border</c> and its four per-edge forms: a width, a style and a colour in any
    /// order, applied to one side or to all of them.
    ///
    /// <para><b>Style stays whole-box.</b> Width and colour are per side; a mixed style (dashed on
    /// one edge, solid on another) is not expressible and the last one parsed wins. The painter
    /// treats the dash pattern as a property of the whole stroked box, and a border differing by
    /// style per edge is rare enough not to earn a second representation - but it is a real limit,
    /// so it is stated here and in TOOLBOX rather than discovered.</para></summary>
    /// <summary>
    /// <c>border</c> and its per-side forms: a width, a style and a colour in any order.
    ///
    /// <para>Split with <see cref="SplitTopLevel"/>, NOT on spaces. A space split tears
    /// <c>rgb(1, 2, 3)</c> into <c>rgb(1,</c> + <c>2,</c> + <c>3)</c>, and the first of those used to
    /// reach an unterminated-paren bug in the colour parser and throw — so
    /// <c>border: 2px solid rgb(…)</c>, which is what every CSS formatter emits, meant the whole
    /// DOCUMENT failed to build (#196). The colour parser no longer throws either, but on its own
    /// that would only downgrade the crash to a border with no colour: the value has to arrive
    /// whole. <see cref="ParseBorderColors"/> twelve lines down was already doing this correctly,
    /// which is exactly why the longhand worked while the shorthand did not.</para>
    /// </summary>
    private static void ParseBorderShorthand(ComputedStyle s, string v, Side side = Side.All)
    {
        foreach (var token in SplitTopLevel(v))
        {
            if (token.EndsWith("px", StringComparison.OrdinalIgnoreCase) || CssNumber.TryParse(token, out _))
                SetBorderWidth(s, side, ParsePx(token));
            else if (ParseBorderStyle(token) is { } st) s.BorderStyle = st;
            else if (Colors.TryParse(token, out var c)) SetBorderColor(s, side, c);
        }
    }

    /// <summary><c>outline: &lt;width&gt; || &lt;style&gt; || &lt;color&gt;</c>, in any order --
    /// the same tokenising as <see cref="ParseBorderShorthand"/> and for the same reason: an author
    /// writes the two the same way, so they must accept the same thing. <c>outline: none</c> arrives
    /// as a style and switches the ring off without disturbing a width or colour set elsewhere.</summary>
    private static void ParseOutlineShorthand(ComputedStyle s, string v)
    {
        // `outline: none` is the web's way of saying "I draw my own focus styling" — distinct from
        // saying nothing, which is why it is recorded rather than merely resulting in no outline.
        s.OutlineSuppressed = v.Trim().Equals("none", StringComparison.OrdinalIgnoreCase);
        foreach (var token in SplitTopLevel(v))
        {
            if (token.EndsWith("px", StringComparison.OrdinalIgnoreCase) || CssNumber.TryParse(token, out _))
                s.OutlineWidth = ParsePx(token);
            else if (ParseBorderStyle(token) is { } st) s.OutlineStyle = st;
            else if (Colors.TryParse(token, out var c)) s.OutlineColor = c;
        }
    }

    private static void SetBorderWidth(ComputedStyle s, Side side, float w)
    {
        if (side is Side.All or Side.Top) s.BorderTop = w;
        if (side is Side.All or Side.Right) s.BorderRight = w;
        if (side is Side.All or Side.Bottom) s.BorderBottom = w;
        if (side is Side.All or Side.Left) s.BorderLeft = w;
    }

    private static void SetBorderColor(ComputedStyle s, Side side, SKColor c)
    {
        if (side is Side.All or Side.Top) s.BorderTopColor = c;
        if (side is Side.All or Side.Right) s.BorderRightColor = c;
        if (side is Side.All or Side.Bottom) s.BorderBottomColor = c;
        if (side is Side.All or Side.Left) s.BorderLeftColor = c;
    }

    /// <summary><c>border-width</c>, one to four values, mirrored the way every CSS box shorthand
    /// mirrors: one is every edge, two are top/bottom then left/right, three add the bottom, four go
    /// clockwise from the top. It used to hand the whole string to the single-length parser, which
    /// failed on anything containing a space and fell back to zero - so <c>border-width: 1px 0 0 0</c>
    /// removed the border entirely, and with no CF0050 to say so, because the property name was
    /// known (#170).</summary>
    private static void ParseBorderWidths(ComputedStyle s, string v)
    {
        var p = v.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (p.Length == 0) return;
        var top = ParsePx(p[0]);
        var right = p.Length > 1 ? ParsePx(p[1]) : top;
        var bottom = p.Length > 2 ? ParsePx(p[2]) : top;
        var left = p.Length > 3 ? ParsePx(p[3]) : right;
        s.BorderTop = top; s.BorderRight = right; s.BorderBottom = bottom; s.BorderLeft = left;
    }

    /// <summary><c>border-color</c>, one to four values, mirrored the same way.</summary>
    private static void ParseBorderColors(ComputedStyle s, string v)
    {
        var p = SplitTopLevel(v);
        if (p.Count == 0 || !Colors.TryParse(p[0], out var top)) return;
        var right = p.Count > 1 && Colors.TryParse(p[1], out var r) ? r : top;
        var bottom = p.Count > 2 && Colors.TryParse(p[2], out var b) ? b : top;
        var left = p.Count > 3 && Colors.TryParse(p[3], out var l) ? l : right;
        s.BorderTopColor = top; s.BorderRightColor = right; s.BorderBottomColor = bottom; s.BorderLeftColor = left;
    }

    // Supported border-style keywords; hidden→None, unknowns (double/groove/…) fall back to Solid.
    private static BorderLineStyle? ParseBorderStyle(string v) => v.Trim().ToLowerInvariant() switch
    {
        "solid" => BorderLineStyle.Solid,
        "dashed" => BorderLineStyle.Dashed,
        "dotted" => BorderLineStyle.Dotted,
        "none" or "hidden" => BorderLineStyle.None,
        "double" or "groove" or "ridge" or "inset" or "outset" => BorderLineStyle.Solid,
        _ => null,
    };
}
