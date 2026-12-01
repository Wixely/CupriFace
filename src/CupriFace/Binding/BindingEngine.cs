using System.Collections;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using AngleSharp.Dom;

namespace CupriFace.Binding;

/// <summary>
/// One-way (model → view) data binding over the DOM template, applied before style
/// resolution. Supports <c>{{ path }}</c> interpolation in text and attributes, and
/// <c>data-repeat="Collection"</c> to instantiate an element per item.
///
/// Reflection-based for now; DESIGN.md §6 calls for a Roslyn source generator to make
/// this AOT-clean — the surface here (path resolution + interpolation) is what the
/// generator would emit specialised code for.
/// </summary>
public static partial class BindingEngine
{
    [GeneratedRegex(@"\{\{\s*([^}]+?)\s*\}\}")]
    internal static partial Regex Interp();

    [GeneratedRegex(@"^\s*\{\{\s*([^}]+?)\s*\}\}\s*$")]
    internal static partial Regex PureBinding();

    /// <summary>A <c>&lt;cupri-virtual&gt;</c> list's bind-time state, supplied by the document: the
    /// scroll offset to window at, the measured row pitches (index-aligned margin-box heights; ≤0 =
    /// never measured, fall back to the item-height estimate), whether the list sat pinned at its
    /// bottom, and whether the document has seen the list at all (an unknown bottom-anchored list
    /// opens AT the bottom).</summary>
    /// <param name="ViewportHeight">The list's MEASURED content-box height from the last layout, or
    /// null if it has never been laid out. What <c>height="auto"</c> windows off: the attribute is
    /// not a number then, and the box's real height is only knowable after layout — the same
    /// bind-before-layout ordering the row pitches already solve this way.</param>
    public readonly record struct VirtualListState(double ScrollY, IReadOnlyList<float>? Heights, bool AtBottom, bool Known,
                                                   double? ViewportHeight = null);

    /// <summary>Apply model → view binding. <paramref name="scrollFor"/> (optional) returns a virtual
    /// list's current scroll offset by its <c>data-repeat</c> path, so a <c>data-repeat</c> inside a
    /// <c>&lt;cupri-virtual&gt;</c> is windowed to just the visible rows (+ spacers) instead of every item.</summary>
    public static void Apply(IDocument document, object model, Func<string, double>? scrollFor = null)
        => Apply(document, model,
            scrollFor is null ? null : key => new VirtualListState(scrollFor(key), null, false, true), null);

    /// <summary>Full form: <paramref name="stateFor"/> supplies each virtual list's scroll offset,
    /// measured heights and bottom-pin state; <paramref name="scrollOverride"/> reports back a scroll
    /// offset the WINDOWING chose (bottom anchoring) — the render node it belongs to does not exist
    /// yet, so the document applies it once the tree is built.</summary>
    public static void Apply(IDocument document, object model,
        Func<string, VirtualListState>? stateFor, Action<string, double>? scrollOverride)
    {
        if (document.Body is { } body) Process(body, new Scope(model, null), stateFor, scrollOverride);
    }

    /// <summary>
    /// The binding context, and the ones it sits inside.
    ///
    /// <para>Inside a <c>data-repeat</c> the item used to be the ONLY context: a name the item did
    /// not have resolved to nothing, silently, so a template could not reach a flag on the model that
    /// the list itself came from. An author wanting one had to copy it onto every item or find an
    /// element outside the list to hang it on.</para>
    ///
    /// <para>That is also not what the syntax promises. <c>{{…}}</c> is Mustache, and this engine
    /// already borrows <c>{{.}}</c> from it; Mustache resolves a name against a STACK of contexts,
    /// innermost first. So a developer arriving with that syntax brings this expectation, and the
    /// engine was quietly not meeting it.</para>
    ///
    /// <para><b>A name is looked up innermost-first, and the first non-null answer wins.</b> The
    /// consequence worth knowing: an item property that exists and is genuinely null does not stop
    /// the search, so an outer property of the same name would answer instead. Distinguishing the two
    /// is not possible for a model using the generated accessor — <c>GetBindable</c> returns null for
    /// both "no such name" and "that name is null" — and a rule that behaved differently depending on
    /// how a model opted into binding would be a worse trap than the one it fixed.</para>
    /// </summary>
    private sealed class Scope(object? context, Scope? outer)
    {
        public object? Context => context;
        public Scope? Outer => outer;

        public object? Resolve(string path)
        {
            for (var s = this; s is not null; s = s.Outer)
                if (BindingEngine.Resolve(s.Context, path) is { } found) return found;
            return null;
        }
    }

    private static void Process(IElement element, Scope context,
        Func<string, VirtualListState>? stateFor, Action<string, double>? scrollOverride)
    {
        // Repeat directive expands this element once per collection item.
        var repeatPath = element.GetAttribute("data-repeat");
        if (repeatPath is not null)
        {
            element.RemoveAttribute("data-repeat");
            var parent = element.ParentElement;
            if (parent is not null && context.Resolve(repeatPath) is IEnumerable seq and not string)
            {
                var items = seq.Cast<object?>().ToList();
                var (first, last, above, below) = Window(parent, repeatPath, items.Count, stateFor, scrollOverride);
                if (above > 0.01) parent.InsertBefore(Spacer(parent, above), element);        // rows above
                for (var i = first; i < last; i++)
                {
                    var clone = (IElement)element.Clone(deep: true);
                    // The item is PUSHED onto the chain rather than replacing it, so a name the
                    // item does not have is still answered by the model the list came from.
                    ProcessSubtree(clone, new Scope(items[i], context), stateFor, scrollOverride);
                    parent.InsertBefore(clone, element);
                }
                if (below > 0.01) parent.InsertBefore(Spacer(parent, below), element); // below
            }
            element.Remove();
            return;
        }

        BindAttributes(element, context);

        // Snapshot children: interpolation/expansion mutates the live collection.
        foreach (var child in element.ChildNodes.ToArray())
        {
            switch (child)
            {
                case IElement childEl: Process(childEl, context, stateFor, scrollOverride); break;
                case IText text: BindText(text, context); break;
            }
        }
    }

    // Full range [0,count), unless the repeat's parent is <cupri-virtual> — then just the rows visible
    // at the container's current scroll offset, padded by a few for smooth scrolling, plus the two
    // spacer heights standing in for everything outside the window (they preserve the scroll extent).
    // Row pitches come from the document's measured cache where a row has ever been materialised, and
    // fall back to the item-height ESTIMATE where it hasn't — which is what makes variable-height rows
    // (a chat log's bubbles) virtualisable: the estimate only has to be in the right neighbourhood,
    // and measurement replaces it the first time a row is seen (#67). Prefix walks, not division —
    // with variable pitches there is no single row height to divide by.
    internal static (int First, int Last, double Above, double Below) Window(IElement parent, string repeatPath,
        int count, Func<string, VirtualListState>? stateFor, Action<string, double>? scrollOverride)
    {
        if (count == 0 || !parent.LocalName.Equals("cupri-virtual", StringComparison.OrdinalIgnoreCase))
            return (0, count, 0, 0);
        parent.SetAttribute("data-virtual-key", repeatPath);
        var window = ComputeWindow(parent, repeatPath, count, stateFor, out var chosen);
        if (chosen is { } y) scrollOverride?.Invoke(repeatPath, y);
        // The capture pass (CupriDocument.CaptureVirtualHeights) maps the materialised rows back to
        // their data indices through this stamp.
        parent.SetAttribute("data-virtual-first", window.First.ToString(CultureInfo.InvariantCulture));
        return window;
    }

    /// <summary>The window itself, with nothing written anywhere: which rows, and how tall the
    /// spacers standing in for the rest. <paramref name="chosenScroll"/> is the offset a
    /// bottom-anchored list decided on, for the caller to report. Reads only the host's
    /// <c>item-height</c>, <c>height</c> and <c>anchor</c>.</summary>
    internal static (int First, int Last, double Above, double Below) ComputeWindow(IElement parent, string repeatPath,
        int count, Func<string, VirtualListState>? stateFor, out double? chosenScroll)
    {
        chosenScroll = null;
        var est = ItemH(parent);
        var state = stateFor?.Invoke(repeatPath) ?? new VirtualListState(0, null, false, true);
        // height="auto" hands the box to layout, so the number to window off is the one the last
        // layout MEASURED. Before the first layout there is nothing to measure and the default
        // stands for one frame — the same way a never-seen row uses the item-height estimate.
        var viewH = SizedByLayout(parent)
            ? state.ViewportHeight is { } measured && measured > 0 ? measured : 300
            : Dbl(parent.GetAttribute("height"), 300);
        var heights = state.Heights;
        double H(int i) => heights is not null && i < heights.Count && heights[i] > 0 ? heights[i] : est;

        double total = 0;
        for (var i = 0; i < count; i++) total += H(i);

        // anchor="bottom" (a chat log): open at the bottom, and stay pinned there while rows append —
        // but only while the user actually sat at the bottom (recorded by the document each frame, so
        // one scroll up releases the pin). The chosen offset is reported back through scrollOverride;
        // the node it belongs to is only built after this bind, and the layout then snaps it to the
        // REAL bottom (this one is estimate-based for any never-measured row).
        var scrollY = state.ScrollY;
        if (parent.GetAttribute("anchor") == "bottom" && (state.AtBottom || !state.Known))
        {
            scrollY = Math.Max(0, total - viewH);
            chosenScroll = scrollY;
        }

        const int buffer = 6;
        var firstVisible = 0;
        double acc = 0;
        while (firstVisible < count - 1 && acc + H(firstVisible) <= scrollY) { acc += H(firstVisible); firstVisible++; }
        var first = Math.Max(0, firstVisible - buffer);

        var last = firstVisible;
        var covered = acc;                       // the first visible row's top
        while (last < count && covered < scrollY + viewH) { covered += H(last); last++; }
        last = Math.Min(count, last + buffer);

        double above = 0;
        for (var i = 0; i < first; i++) above += H(i);
        double below = 0;
        for (var i = last; i < count; i++) below += H(i);
        return (first, last, above, below);
    }

    /// <summary>No height, or <c>height="auto"</c>: the box belongs to CSS, so its height is the
    /// layout's answer rather than an attribute's. Only a NUMBER is the attribute's to give.</summary>
    private static bool SizedByLayout(IElement virt) =>
        virt.GetAttribute("height") is not { Length: > 0 } h
        || h.Equals("auto", StringComparison.OrdinalIgnoreCase);

    private static double ItemH(IElement virt) => Dbl(virt.GetAttribute("item-height"), 40);
    private static double Dbl(string? s, double dflt) => double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) && d > 0 ? d : dflt;
    internal static IElement Spacer(IElement parent, double h)
    {
        var sp = parent.Owner!.CreateElement("div");
        sp.SetAttribute("style", $"height:{h.ToString("0.##", CultureInfo.InvariantCulture)}px");
        sp.SetAttribute("aria-hidden", "true");
        sp.SetAttribute("data-virtual-spacer", "");   // the capture pass skips it when mapping rows to indices
        return sp;
    }

    private static void ProcessSubtree(IElement element, Scope context,
        Func<string, VirtualListState>? stateFor, Action<string, double>? scrollOverride)
    {
        BindAttributes(element, context);
        foreach (var child in element.ChildNodes.ToArray())
        {
            switch (child)
            {
                case IElement childEl: Process(childEl, context, stateFor, scrollOverride); break;
                case IText text: BindText(text, context); break;
            }
        }
    }

    private static void BindAttributes(IElement element, Scope context)
    {
        foreach (var attr in element.Attributes.ToArray())
        {
            if (!attr.Value.Contains("{{")) continue;

            // A pure `attr="{{Path}}"` records a two-way link so interaction can write back.
            var pure = PureBinding().Match(attr.Value);
            element.SetAttribute(attr.Name, Interpolate(attr.Value, context));
            if (pure.Success)
                element.SetAttribute($"data-bind-{attr.Name}", pure.Groups[1].Value.Trim());
        }
    }

    private static void BindText(IText text, Scope context)
    {
        if (!text.Data.Contains("{{")) return;
        text.Data = Interpolate(text.Data, context);
    }

    private static string Interpolate(string template, Scope context) =>
        Interp().Replace(template, m => FormatValue(context.Resolve(m.Groups[1].Value)));

    internal static string FormatValue(object? value) => value switch
    {
        null => "",
        IFormattable f => f.ToString(null, System.Globalization.CultureInfo.InvariantCulture),
        _ => value.ToString() ?? "",
    };

    /// <summary>Resolve a dotted property path against a context object.</summary>
    public static object? Resolve(object? context, string path)
    {
        var current = context;
        foreach (var segRaw in path.Split('.', StringSplitOptions.RemoveEmptyEntries))
        {
            if (current is null) return null;
            var seg = segRaw.Trim();
            if (seg is "this" or ".") continue;
            current = Step(current, seg);
        }
        return current;
    }

    internal static object? Step(object obj, string name)
    {
        // AOT/trim-clean fast path: source-generated accessor (no reflection).
        if (obj is IBindableAccessor accessor)
            return accessor.GetBindable(name);
        return ReflectionGet(obj, name);
    }

    // Fallback for models that don't opt into [CupriBindable]. Not AOT-safe, so the
    // trim warning is suppressed here with intent: prefer IBindableAccessor for AOT.
    [System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("Trimming", "IL2075",
        Justification = "Reflection fallback only; [CupriBindable] models use the generated accessor.")]
    private static object? ReflectionGet(object obj, string name)
    {
        var prop = obj.GetType().GetProperty(name, BindingFlags.Public | BindingFlags.Instance);
        return prop?.GetValue(obj);
    }

    /// <summary>Write <paramref name="value"/> back to a dotted path (two-way binding).</summary>
    public static bool TrySet(object? context, string path, object? value)
    {
        var segs = path.Split('.', StringSplitOptions.RemoveEmptyEntries);
        var current = context;
        for (var i = 0; i < segs.Length - 1; i++)
        {
            if (current is null) return false;
            current = Step(current, segs[i].Trim());
        }
        if (current is null) return false;
        var name = segs[^1].Trim();
        // AOT/trim-clean fast path: source-generated setter (no reflection). Without this, the
        // reflection setter below is trimmed away in a published/AOT build and every two-way
        // control (switch, slider, tabs, select, text fields…) silently stops writing back.
        return current is IBindableAccessor accessor ? accessor.SetBindable(name, value)
                                                     : ReflectionSet(current, name, value);
    }

    [System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("Trimming", "IL2075",
        Justification = "Two-way write-back at interaction time; not a hot path. Generated setters are future work.")]
    private static bool ReflectionSet(object obj, string name, object? value)
    {
        var prop = obj.GetType().GetProperty(name, BindingFlags.Public | BindingFlags.Instance);
        if (prop is null || !prop.CanWrite) return false;
        var t = prop.PropertyType;
        try
        {
            object? converted = value is null ? null
                : t == typeof(int) ? Convert.ToInt32(value)
                : t == typeof(bool) ? Convert.ToBoolean(value)
                : t == typeof(double) ? Convert.ToDouble(value)
                : t == typeof(float) ? Convert.ToSingle(value)
                : t == typeof(string) ? value.ToString()
                : Convert.ChangeType(value, t);
            prop.SetValue(obj, converted);
            return true;
        }
        catch (Exception e) when (e is FormatException or OverflowException or InvalidCastException)
        {
            return false; // invalid partial entry (e.g. "" or "-" into an int) — leave the model unchanged
        }
    }
}
