using System.Collections;
using System.Runtime.InteropServices;
using System.Text;
using AngleSharp.Dom;
using CupriFace.Components;
using CupriFace.Style;

namespace CupriFace.Binding;

/// <summary>
/// Makes the bound DOM for a rebuild from the parsed template, in place of a deep clone of the
/// whole template followed by a walk that rewrites every node of the clone
/// (<see cref="BindingEngine.Apply(IDocument, object, Func{string, BindingEngine.VirtualListState}?, Action{string, double}?)"/>).
/// The DOM a rebuild ends with is the one those steps ended with, node for node and attribute for
/// attribute; <c>TemplateInstanceTests</c> and <c>MarkupReuseTests</c> compare them.
///
/// <para><b>What it saves.</b> A rebuild happens on every click, keystroke and model change, and
/// makes the whole document again when what changed is usually one value. So the template is cut
/// into UNITS — every element that can hide, every repeated element, and every element with
/// enough under it to be worth keeping — and a rebuild asks of each unit, top down, whether the
/// one it made last time will do. If it will, that element is moved into the new document, with
/// everything under it, in one insertion. If not, the unit is made from the template and the
/// same question is asked of the units inside it.</para>
///
/// <para><b>"Will do" is two fingerprints, and both must match.</b></para>
/// <list type="bullet">
/// <item><b>Of the bindings.</b> Every <c>{{path}}</c> on and under the unit must resolve to what
/// it resolved to when the kept element was made — worked out from the template and the model
/// without building anything. A repeated element is found by this number rather than by its
/// position, so a row inserted at the top of a list makes one row and moves the rest.</item>
/// <item><b>Of the nodes.</b> The kept element must still be exactly as the rebuild that made it
/// left it once its components had expanded: tags, attributes, text. Validation writes a message
/// beside a field, an edit in progress writes the half-typed text into it, a tooltip records the
/// pointer — a unit any of that reached is made again. This is what makes moving old nodes safe
/// without knowing every place the engine writes to the DOM: whoever wrote, it shows.</item>
/// </list>
///
/// <para>What the engine itself marks and puts back on every rebuild is set aside for that
/// comparison and taken off a unit as it is moved: the hover, press, focus and drop attributes,
/// and the elements standing in for <c>::before</c> and <c>::after</c>.</para>
///
/// <para><b>A hidden unit and a visible one are kept differently.</b> Nothing under an element
/// whose inline style is <c>display:none</c> is expanded, so a hidden unit is kept as it was bound
/// and what a rebuild leaves there is what it always left — <c>ValidateAll()</c> still counts a
/// hidden page's fields, the doctor still sees its tags. A visible unit is kept EXPANDED, which
/// skips its components' work as well as the binding, and is therefore only kept when every
/// component in it gives the same expansion for the same element (see
/// <see cref="ComponentRegistry.ExpansionIsStable"/>): the built-in controls do, bar the few that
/// read a clock or a video player, and a library's are assumed not to until it says so.</para>
///
/// <para><b>How a unit is cut out.</b> Each is lifted out of the template once, leaving an empty
/// copy of itself where it stood. A rebuild deep-clones what is left and binds it in place,
/// walking clone and template side by side; on reaching an empty copy it puts the kept element
/// or a fresh clone of the lifted-out original there, and carries on into a fresh one. A whole
/// unit goes in with one insertion either way — in AngleSharp it is the insertion that costs,
/// about half a kilobyte each, which is why this is not a node-by-node copy.</para>
///
/// <para>Bindings are parsed once per template node (which paths, between which literals), so a
/// rebuild resolves and concatenates and runs no regular expression, and a subtree with nothing
/// bound in it is not walked at all.</para>
/// </summary>
internal sealed class TemplateInstance
{
    /// <summary>An element with at least this many nodes under it is a unit even when it neither
    /// hides nor repeats. Small enough that one changed value — or one control that cannot be
    /// kept — does not drag a page with it; large enough that a unit saves more than the one
    /// insertion it costs. Measured on unchanged refreshes of four pages: 6 allocated 341, 385,
    /// 215 and 138 KB where 16 allocated 523, 405, 236 and 142, and nothing below 6 improved on
    /// it.</summary>
    private const int UnitSize = 6;

    private readonly IDocument _source;
    private readonly IDocument _skeleton;
    private readonly ComponentRegistry? _components;
    /// <summary>The lifted-out original of each empty copy left in the skeleton.</summary>
    private readonly Dictionary<INode, IElement> _full = new(ReferenceEqualityComparer.Instance);

    public TemplateInstance(IDocument template, ComponentRegistry? components)
    {
        _source = template;
        _components = components;
        // A document of our own, parsed from nothing, with the template's nodes copied into it —
        // not a clone of the template. Cloning an AngleSharp document copies the TEXT it was
        // parsed from as well as its nodes, twice over, and a rebuild that clones the skeleton
        // would pay for the whole template's source each time: 220 KB of a 55,000-character
        // template's 300, for nothing anyone reads.
        _skeleton = new AngleSharp.Html.Parser.HtmlParser().ParseDocument("");
        while (_skeleton.LastChild is { } last) _skeleton.RemoveChild(last);
        foreach (var top in template.ChildNodes) _skeleton.AppendChild(_skeleton.Import(top, true));
        if (_skeleton.Body is { } body) Lift(body);
    }

    /// <summary>The parsed template this was made from, for the owner to notice a new one.</summary>
    public IDocument Template => _source;

    /// <summary>The registry whose components decide what may be kept expanded.</summary>
    public ComponentRegistry? Components => _components;

    /// <summary>Units written inside a component's own tags. A component reads and rewrites what
    /// is between its tags when it expands, so what it finds there must be what binding left —
    /// not an element a previous rebuild had already expanded. These are kept only while hidden.</summary>
    private readonly HashSet<INode> _insideComponent = new(ReferenceEqualityComparer.Instance);

    /// <summary>Returns the number of nodes under <paramref name="parent"/>, itself included,
    /// having lifted out every unit below it.</summary>
    private int Lift(IElement parent, bool insideComponent = false)
    {
        var size = 1;
        insideComponent |= _components?.IsComponent(parent.LocalName) == true;
        foreach (var child in parent.ChildNodes.ToArray())
        {
            if (child is not IElement el) { size++; continue; }
            var below = Lift(el, insideComponent);
            size += below;
            if (!el.HasChildNodes) continue;
            var unit = el.HasAttribute("data-repeat")
                       || below >= UnitSize
                       || (el.GetAttribute("style") is { } style && style.Contains("display", StringComparison.OrdinalIgnoreCase));
            if (!unit) continue;
            var empty = (IElement)el.Clone(false);
            parent.ReplaceChild(empty, el);
            _full[empty] = el;
            if (insideComponent) _insideComponent.Add(empty);
        }
        return size;
    }

    // ---- what a template node needs, worked out once -------------------------------------------

    /// <summary>A stretch of literal text, or a path to resolve (already split and trimmed).</summary>
    private readonly record struct Piece(string? Literal, string[]? Path);

    private sealed record BoundAttribute(string Name, Piece[] Pieces, string? TwoWayName, string? TwoWayPath);

    private sealed class ElementPlan
    {
        public string? Repeat;
        public string[]? RepeatPath;
        public BoundAttribute[]? Attributes;
        /// <summary>The lifted-out original, when this element is the empty copy of a unit.</summary>
        public IElement? Full;
        /// <summary>The unit's <c>style</c>: bound, or as the template has it, or absent.</summary>
        public Piece[]? BoundStyle;
        public string? StaticStyle;
        /// <summary>Whether the unit may be kept EXPANDED: no component in it whose expansion can
        /// differ for the same element. Null until asked.</summary>
        public bool? KeepsExpanded;
        /// <summary>Nothing below this element is bound, repeated or lifted out.</summary>
        public bool StaticChildren;
        /// <summary>Nothing on it either: a clone of it is already finished.</summary>
        public bool Untouched => Repeat is null && Attributes is null && Full is null && StaticChildren;
    }

    private readonly Dictionary<INode, ElementPlan> _elements = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<INode, Piece[]?> _texts = new(ReferenceEqualityComparer.Instance);

    private static Piece[]? Parse(string value)
    {
        if (!value.Contains("{{", StringComparison.Ordinal)) return null;
        var pieces = new List<Piece>();
        var at = 0;
        foreach (System.Text.RegularExpressions.Match m in BindingEngine.Interp().Matches(value))
        {
            if (m.Index > at) pieces.Add(new Piece(value[at..m.Index], null));
            pieces.Add(new Piece(null, Split(m.Groups[1].Value)));
            at = m.Index + m.Length;
        }
        if (at < value.Length) pieces.Add(new Piece(value[at..], null));
        return [.. pieces];
    }

    /// <summary>A dotted path as <see cref="BindingEngine.Resolve"/> walks it: empty segments
    /// dropped, each trimmed, <c>this</c> skipped.</summary>
    private static string[] Split(string path)
    {
        var parts = new List<string>();
        foreach (var raw in path.Split('.', StringSplitOptions.RemoveEmptyEntries))
        {
            var seg = raw.Trim();
            if (seg is "this" or ".") continue;
            parts.Add(seg);
        }
        return [.. parts];
    }

    private Piece[]? PlanFor(IText text)
    {
        if (_texts.TryGetValue(text, out var pieces)) return pieces;
        return _texts[text] = Parse(text.Data);
    }

    private ElementPlan PlanFor(IElement el)
    {
        if (_elements.TryGetValue(el, out var plan)) return plan;
        plan = new ElementPlan { Full = _full.GetValueOrDefault(el) };
        if (el.GetAttribute("data-repeat") is { } repeat)
        {
            plan.Repeat = repeat;
            plan.RepeatPath = Split(repeat);
        }
        List<BoundAttribute>? bound = null;
        foreach (var attr in el.Attributes)
        {
            // A repeated element has the directive taken off before anything is bound.
            if (plan.Repeat is not null && attr.Name == "data-repeat") continue;
            var pieces = Parse(attr.Value);
            if (attr.Name == "style") { plan.BoundStyle = pieces; plan.StaticStyle = attr.Value; }
            if (pieces is null) continue;
            var pure = BindingEngine.PureBinding().Match(attr.Value);
            (bound ??= []).Add(new BoundAttribute(attr.Name, pieces,
                pure.Success ? $"data-bind-{attr.Name}" : null,
                pure.Success ? pure.Groups[1].Value.Trim() : null));
        }
        plan.Attributes = bound?.ToArray();

        var allStatic = true;
        foreach (var child in (plan.Full ?? el).ChildNodes)
        {
            switch (child)
            {
                case IText t:
                    if (PlanFor(t) is not null) allStatic = false;
                    break;
                case IElement e:
                    if (!PlanFor(e).Untouched) allStatic = false;
                    break;
            }
        }
        plan.StaticChildren = allStatic;
        return _elements[el] = plan;
    }

    /// <summary>Whether a unit may be kept expanded. Read off the template: the components a unit
    /// contains are the tags written in it, and what those components emit is theirs to answer
    /// for (a stable component emitting an unstable one is not stable).</summary>
    private bool KeepsExpanded(IElement source, ElementPlan plan)
    {
        if (plan.KeepsExpanded is { } known) return known;
        var ok = !_insideComponent.Contains(source)
                 && (_components is null
                     || (!_components.ExpansionReadsParent(source.LocalName) && AllStable(source)));
        plan.KeepsExpanded = ok;
        return ok;
    }

    private bool AllStable(IElement el)
    {
        if (!_components!.ExpansionIsStable(el.LocalName)) return false;
        foreach (var child in (_full.GetValueOrDefault(el) ?? el).Children)
            if (!AllStable(child)) return false;
        return true;
    }

    // ---- the binding context ---------------------------------------------------------------------

    /// <summary>The contexts a name is looked up in, innermost first; the first non-null answer
    /// wins. The same rule as <see cref="BindingEngine"/>'s own scope, over a path split once.</summary>
    private sealed class Scope(object? context, Scope? outer)
    {
        public object? Resolve(string[] path)
        {
            for (var s = this; s is not null; s = s.Outer)
            {
                var current = s.Context;
                foreach (var seg in path)
                {
                    if (current is null) break;
                    current = BindingEngine.Step(current, seg);
                }
                if (current is not null) return current;
            }
            return null;
        }

        private object? Context => context;
        private Scope? Outer => outer;
    }

    [ThreadStatic] private static StringBuilder? t_builder;

    private static string Interpolate(Piece[] pieces, Scope scope)
    {
        if (pieces.Length == 1)
            return pieces[0].Path is { } only ? BindingEngine.FormatValue(scope.Resolve(only)) : pieces[0].Literal!;
        var sb = t_builder ??= new StringBuilder();
        sb.Clear();
        foreach (var piece in pieces)
            sb.Append(piece.Path is { } path ? BindingEngine.FormatValue(scope.Resolve(path)) : piece.Literal);
        return sb.ToString();
    }

    // ---- units, kept from one rebuild to the next ---------------------------------------------------

    /// <summary>The element made for one unit: what it looked like when its rebuild had finished
    /// expanding it, and the next one made from the same template with the same bindings.</summary>
    private sealed class Kept
    {
        public required IElement Element;
        public required INode Template;
        public required ulong Bindings;
        public ulong Nodes;
        public bool Sealed;
        public bool Hidden;
        public Kept? Next;
        /// <summary>The units directly inside this one, as they were when it was made. A unit
        /// that is moved over whole takes these with it, and they must still be known the day
        /// it is NOT moved — one row of a list that sat unchanged for an hour changes, and the
        /// other rows are only recognised if somebody remembered them.</summary>
        public List<Kept>? Inner;
    }

    /// <summary>The unit being made, for the units inside it to report to.</summary>
    private Kept? _making;

    // Found by template element and by what the bindings resolved to — not by position, so a
    // repeated element is recognised wherever in its list it has moved to. Two instances with
    // the same key are the same DOM and either will do for either.
    private Dictionary<(INode Template, ulong Bindings), Kept> _kept = new();
    private Dictionary<(INode Template, ulong Bindings), Kept> _keptBefore = new();
    private readonly List<Kept> _unsealed = [];

    /// <summary>Units moved over from the previous rebuild, and made from the template, by the
    /// last <see cref="Build"/>: hidden ones, then visible ones.</summary>
    public (int HiddenCarried, int HiddenMade, int VisibleCarried, int VisibleMade) Last { get; private set; }
    private int _hiddenCarried, _hiddenMade, _visibleCarried, _visibleMade;

    private Func<string, BindingEngine.VirtualListState>? _stateFor;
    private Action<string, double>? _scrollOverride;
    private bool _keepExpanded;

    /// <summary>The bound DOM for <paramref name="model"/>. The document returned by the previous
    /// call must still be alive when this one is made — kept elements are moved out of it — and
    /// may be disposed as soon as this returns. Call <see cref="Seal"/> once the new document's
    /// components have expanded.</summary>
    /// <param name="keepExpanded">Whether visible units may be moved over as well as hidden ones.</param>
    public IDocument Build(object model, bool keepExpanded,
        Func<string, BindingEngine.VirtualListState>? stateFor, Action<string, double>? scrollOverride)
    {
        _stateFor = stateFor;
        _scrollOverride = scrollOverride;
        _keepExpanded = keepExpanded;
        (_kept, _keptBefore) = (_keptBefore, _kept);
        _kept.Clear();
        _unsealed.Clear();        // a rebuild that never sealed leaves units nobody may trust
        _making = null;
        _hiddenCarried = _hiddenMade = _visibleCarried = _visibleMade = 0;

        var dom = (IDocument)_skeleton.Clone(true);
        // Binding is the body's: a <head> is left as the template has it, as it always was.
        if (_skeleton.Body is { } source && dom.Body is { } body)
            Element(source, PlanFor(source), body, new Scope(model, null));

        _keptBefore.Clear();          // whatever was not moved belongs to a document about to go
        _stateFor = null;
        _scrollOverride = null;
        Last = (_hiddenCarried, _hiddenMade, _visibleCarried, _visibleMade);
        return dom;
    }

    /// <summary>Record what the visible units made by the last <see cref="Build"/> look like, now
    /// that their components have expanded and before anything else has written to them. A unit
    /// is only ever moved over as it was at this moment.</summary>
    public void Seal()
    {
        foreach (var kept in _unsealed)
        {
            kept.Nodes = NodesFingerprint(kept.Element, out _);
            kept.Sealed = true;
        }
        _unsealed.Clear();
    }

    /// <summary>Forget every kept element: the next rebuild makes everything from the template.</summary>
    public void Forget()
    {
        _kept.Clear();
        _keptBefore.Clear();
        _unsealed.Clear();
    }

    private Kept? Take(INode template, ulong bindings)
    {
        var key = (template, bindings);
        if (!_keptBefore.TryGetValue(key, out var kept)) return null;
        // Each kept element is moved at most once: the next instance with this key gets the next.
        if (kept.Next is { } next) _keptBefore[key] = next; else _keptBefore.Remove(key);
        kept.Next = null;
        return kept;
    }

    private void Keep(Kept kept)
    {
        var key = (kept.Template, kept.Bindings);
        kept.Next = _kept.GetValueOrDefault(key);
        _kept[key] = kept;
        if (_making is { } outer) (outer.Inner ??= []).Add(kept);
    }

    /// <summary>A unit moved over whole: everything kept inside it is still kept.</summary>
    private void KeepInner(Kept kept)
    {
        if (kept.Inner is not { } inner) return;
        foreach (var k in inner)
        {
            var key = (k.Template, k.Bindings);
            k.Next = _kept.GetValueOrDefault(key);
            _kept[key] = k;
            KeepInner(k);
        }
    }

    /// <summary>Bind <paramref name="el"/>, a clone of <paramref name="source"/>, and everything
    /// under it. A repeated element arrives with its directive already taken off.</summary>
    private void Element(IElement source, ElementPlan plan, IElement el, Scope scope)
    {
        Attributes(plan, el, scope);
        if (!plan.StaticChildren) Children(source, el, scope);
    }

    private static void Attributes(ElementPlan plan, IElement el, Scope scope)
    {
        if (plan.Attributes is not { } bound) return;
        foreach (var attr in bound)
        {
            el.SetAttribute(attr.Name, Interpolate(attr.Pieces, scope));
            // A pure `attr="{{Path}}"` records a two-way link so interaction can write back.
            if (attr.TwoWayName is not null) el.SetAttribute(attr.TwoWayName, attr.TwoWayPath!);
        }
    }

    /// <summary>Put a unit where its empty copy stands (<paramref name="placeholder"/>), or in
    /// front of <paramref name="before"/> for one of a run of repeated copies: last time's
    /// element if it will do, a clone of the lifted-out original if not.</summary>
    private void Unit(IElement source, ElementPlan plan, IElement parent, IElement? placeholder, INode? before, Scope scope)
    {
        var full = plan.Full!;
        var style = plan.BoundStyle is { } pieces ? Interpolate(pieces, scope) : plan.StaticStyle;
        var hidden = ComponentRegistry.HasInlineDisplayNone(style);
        var bindings = hidden || (_keepExpanded && KeepsExpanded(source, plan))
            ? Fingerprint(plan, full, hidden, scope)
            : 0;

        if (bindings != 0 && Take(source, bindings) is { } kept)
        {
            if (kept.Sealed && kept.Hidden == hidden && NodesFingerprint(kept.Element, out var marked) == kept.Nodes)
            {
                if (marked) Unmark(kept.Element);
                Place(kept.Element, parent, placeholder, before);
                Keep(kept);
                KeepInner(kept);
                if (hidden) _hiddenCarried++; else _visibleCarried++;
                return;
            }
        }

        // One clone and one insertion for the lot, then bound where they stand.
        var made = (IElement)full.Clone(true);
        if (plan.Repeat is not null) made.RemoveAttribute("data-repeat");
        Attributes(plan, made, scope);
        Place(made, parent, placeholder, before);
        if (hidden) _hiddenMade++; else _visibleMade++;

        if (bindings == 0)
        {
            // Not kept itself; the units inside it report to whatever holds this one.
            if (!plan.StaticChildren) Children(full, made, scope);
            return;
        }
        var fresh = new Kept { Element = made, Template = source, Bindings = bindings, Hidden = hidden };
        Keep(fresh);
        if (!plan.StaticChildren)
        {
            var outer = _making;
            _making = fresh;
            try { Children(full, made, scope); }
            finally { _making = outer; }
        }
        if (hidden)
        {
            // Nothing under a hidden element expands: it is finished now.
            fresh.Nodes = NodesFingerprint(made, out _);
            fresh.Sealed = true;
        }
        else _unsealed.Add(fresh);
    }

    private static void Place(IElement element, IElement parent, IElement? placeholder, INode? before)
    {
        if (placeholder is not null) parent.ReplaceChild(element, placeholder);
        else parent.InsertBefore(element, before);
    }

    /// <summary>Walk the children of a template element and of its clone side by side. The clone's
    /// are followed by sibling link, read before each child is handled, because handling one may
    /// replace it or put a run of repeated copies in front of it.</summary>
    private void Children(IElement source, IElement el, Scope scope)
    {
        // By sibling link on both sides: enumerating a NodeList allocates, and this runs for
        // every bound element of every rebuild.
        var child = el.FirstChild;
        for (var from = source.FirstChild; from is not null; from = from.NextSibling)
        {
            var next = child!.NextSibling;
            switch (from)
            {
                case IText text:
                    if (PlanFor(text) is { } pieces) ((IText)child).Data = Interpolate(pieces, scope);
                    break;
                case IElement fromEl:
                    var plan = PlanFor(fromEl);
                    if (plan.Repeat is not null) Repeat(fromEl, plan, (IElement)child, el, scope);
                    else if (plan.Full is not null) Unit(fromEl, plan, el, (IElement)child, null, scope);
                    else if (!plan.Untouched) Element(fromEl, plan, (IElement)child, scope);
                    break;
            }
            child = next;
        }
    }

    /// <summary>One copy per item where the directive stood, and nothing at all for a path that
    /// names no collection.</summary>
    private void Repeat(IElement source, ElementPlan plan, IElement prototype, IElement parent, Scope scope)
    {
        if (scope.Resolve(plan.RepeatPath!) is IEnumerable seq and not string)
        {
            var items = seq as IList ?? seq.Cast<object?>().ToList();
            var (first, last, above, below) =
                BindingEngine.Window(parent, plan.Repeat!, items.Count, _stateFor, _scrollOverride);
            if (above > 0.01) parent.InsertBefore(BindingEngine.Spacer(parent, above), prototype);
            if (plan.Full is null && first < last) prototype.RemoveAttribute("data-repeat");
            for (var i = first; i < last; i++)
            {
                // The item is PUSHED onto the chain rather than replacing it, so a name the item
                // does not have is still answered by the model the list came from.
                var itemScope = new Scope(items[i], scope);
                if (plan.Full is not null) { Unit(source, plan, parent, null, prototype, itemScope); continue; }
                var copy = (IElement)prototype.Clone(true);
                parent.InsertBefore(copy, prototype);
                Element(source, plan, copy, itemScope);
            }
            if (below > 0.01) parent.InsertBefore(BindingEngine.Spacer(parent, below), prototype);
        }
        prototype.Remove();
    }

    // ---- fingerprints --------------------------------------------------------------------------

    /// <summary>What every binding on and under a unit resolves to right now, as one number — or
    /// 0 when the answer depends on something this cannot see, and the unit is simply made each
    /// time.</summary>
    private ulong Fingerprint(ElementPlan plan, IElement full, bool hidden, Scope scope)
    {
        var h = new Hasher();
        h.Add(hidden ? 0x41ddUL : 0x5e3eUL);
        if (plan.Attributes is { } bound)
            foreach (var attr in bound) MixPieces(attr.Pieces, scope, ref h);
        if (!plan.StaticChildren)
            for (var child = full.FirstChild; child is not null; child = child.NextSibling)
                if (!Mix(child, scope, ref h)) return 0;
        var value = h.Value;
        return value == 0 ? 1 : value;
    }

    private bool Mix(INode node, Scope scope, ref Hasher h)
    {
        switch (node)
        {
            case IText text:
                if (PlanFor(text) is { } pieces) MixPieces(pieces, scope, ref h);
                return true;
            case IElement el:
            {
                var plan = PlanFor(el);
                if (plan.Repeat is null) return MixElement(el, plan, scope, ref h);
                if (scope.Resolve(plan.RepeatPath!) is not IEnumerable seq || seq is string) { h.Add(0x5eedUL); return true; }
                if (el.ParentElement is { } host && host.LocalName.Equals("cupri-virtual", StringComparison.OrdinalIgnoreCase))
                    return MixWindowed(el, plan, host, seq, scope, ref h);
                var count = 0UL;
                foreach (var item in seq)
                {
                    h.Add(0x17e3UL);
                    if (!MixElement(el, plan, new Scope(item, scope), ref h)) return false;
                    count++;
                }
                h.Add(count);
                return true;
            }
            default:
                return true;
        }
    }

    /// <summary>A repeat inside <c>&lt;cupri-virtual&gt;</c> makes only the rows in view, so only
    /// those are mixed — with the window itself, which moves with the scroll offset and the
    /// measured row heights as well as the model. A list of ten thousand rows is then as cheap to
    /// recognise as it would have been to make. Not attempted when the host's own sizing
    /// attributes are bound: the window is worked out from the template's element here, and those
    /// would not be its real values.</summary>
    private bool MixWindowed(IElement el, ElementPlan plan, IElement host, IEnumerable seq, Scope scope, ref Hasher h)
    {
        if (PlanFor(host).Attributes is { } hostBound)
            foreach (var attr in hostBound)
                if (attr.Name is "item-height" or "height" or "anchor") return false;
        var items = seq as IList ?? seq.Cast<object?>().ToList();
        h.Add(0x71a7UL);
        h.Add((ulong)items.Count);
        if (items.Count == 0) return true;
        var (first, last, above, below) =
            BindingEngine.ComputeWindow(host, plan.Repeat!, items.Count, _stateFor, out var chosen);
        // Said here as binding would say it, so moving the list over leaves the document knowing
        // exactly what it would have known had the list been made.
        if (chosen is { } y) _scrollOverride?.Invoke(plan.Repeat!, y);
        h.Add((ulong)first); h.Add((ulong)last);
        h.Add(BitConverter.DoubleToUInt64Bits(above)); h.Add(BitConverter.DoubleToUInt64Bits(below));
        for (var i = first; i < last; i++)
            if (!MixElement(el, plan, new Scope(items[i], scope), ref h)) return false;
        return true;
    }

    private bool MixElement(IElement el, ElementPlan plan, Scope scope, ref Hasher h)
    {
        if (plan.Untouched) return true;
        if (plan.Attributes is { } bound)
            foreach (var attr in bound) MixPieces(attr.Pieces, scope, ref h);
        if (plan.StaticChildren) return true;
        for (var child = (plan.Full ?? el).FirstChild; child is not null; child = child.NextSibling)
            if (!Mix(child, scope, ref h)) return false;
        return true;
    }

    private static void MixPieces(Piece[] pieces, Scope scope, ref Hasher h)
    {
        foreach (var piece in pieces)
        {
            if (piece.Path is not { } path) continue;
            // Two values that format differently must mix differently. Values that format the
            // same may mix differently (5 and 5L), which costs a miss and nothing else.
            switch (scope.Resolve(path))
            {
                case null: h.Add(0xdeadUL); break;
                case string s: h.Add(1UL); h.Add(s); break;
                case bool b: h.Add(b ? 3UL : 2UL); break;
                case int i: h.Add(4UL); h.Add(unchecked((ulong)i)); break;
                case long l: h.Add(5UL); h.Add(unchecked((ulong)l)); break;
                case double d: h.Add(6UL); h.Add(BitConverter.DoubleToUInt64Bits(d)); break;
                case float f: h.Add(7UL); h.Add(BitConverter.SingleToUInt32Bits(f)); break;
                case var other: h.Add(8UL); h.Add(BindingEngine.FormatValue(other)); break;
            }
        }
    }

    // The attributes the engine puts on elements between rebuilds and puts back (or deliberately
    // does not) on every rebuild: whether a kept element carries one says nothing about whether
    // it is what a fresh one would be, and a moved element must not arrive wearing last time's.
    private static bool IsMark(string name) =>
        name is "data-hover" or "data-active" or "data-focus" or "data-drop-over";

    /// <summary>An element and everything under it as they are now: tags, attributes, text —
    /// leaving out the engine's own marks, and reporting whether there were any.</summary>
    private static ulong NodesFingerprint(IElement element, out bool marked)
    {
        var h = new Hasher();
        marked = false;
        MixNode(element, ref h, ref marked);
        return h.Value;
    }

    private static void MixNode(INode node, ref Hasher h, ref bool marked)
    {
        switch (node)
        {
            case IText text:
                h.Add(0x7e47UL);
                h.Add(text.Data);
                break;
            case IElement el:
                if (el.LocalName == PseudoElements.Tag) { marked = true; break; }
                h.Add(0xe1e3UL);
                h.Add(el.LocalName);
                // By index and by sibling link: this walks every node of every kept unit on
                // every rebuild, and an enumerator apiece was most of what a rebuild allocated.
                var attrs = el.Attributes;
                for (int i = 0, n = attrs.Length; i < n; i++)
                {
                    var attr = attrs[i]!;
                    if (IsMark(attr.Name)) { marked = true; continue; }
                    h.Add(attr.Name); h.Add(attr.Value);
                }
                h.Add(0xc41dUL);
                for (var child = el.FirstChild; child is not null; child = child.NextSibling)
                    MixNode(child, ref h, ref marked);
                h.Add(0xe4d0UL);
                break;
            default:
                h.Add((ulong)node.NodeType);
                break;
        }
    }

    /// <summary>Take the engine's marks off an element about to be moved into a new document,
    /// which will be given its own.</summary>
    private static void Unmark(IElement element)
    {
        if (element.LocalName == PseudoElements.Tag) { element.Remove(); return; }
        if (element.HasAttribute("data-hover")) element.RemoveAttribute("data-hover");
        if (element.HasAttribute("data-active")) element.RemoveAttribute("data-active");
        if (element.HasAttribute("data-focus")) element.RemoveAttribute("data-focus");
        if (element.HasAttribute("data-drop-over")) element.RemoveAttribute("data-drop-over");
        for (var child = element.FirstElementChild; child is not null;)
        {
            var next = child.NextElementSibling;
            Unmark(child);
            child = next;
        }
    }

    /// <summary>64 bits, order-sensitive. Not cryptographic and not meant to be: it has to tell
    /// "the same as last time" from "not", and a false "same" needs two different subtrees to
    /// agree on all 64 bits.</summary>
    private struct Hasher
    {
        private ulong _state;

        public Hasher() => _state = 0x9E3779B97F4A7C15UL;

        public readonly ulong Value => Finish(_state);

        public void Add(ulong value)
        {
            _state = (_state ^ value) * 0xff51afd7ed558ccdUL;
            _state ^= _state >> 32;
        }

        public void Add(string text)
        {
            Add((ulong)text.Length);
            var bytes = MemoryMarshal.AsBytes(text.AsSpan());
            while (bytes.Length >= 8)
            {
                Add(MemoryMarshal.Read<ulong>(bytes));
                bytes = bytes[8..];
            }
            var tail = 0UL;
            foreach (var b in bytes) tail = (tail << 8) | b;
            Add(tail);
        }

        private static ulong Finish(ulong x)
        {
            x ^= x >> 33; x *= 0xc4ceb9fe1a85ec53UL; x ^= x >> 33;
            return x;
        }
    }
}
