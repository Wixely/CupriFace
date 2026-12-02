using AngleSharp.Dom;
using CupriFace.Components;
using CupriFace.Dom;
using CupriFace.Style;

namespace CupriFace.Diagnostics;

public static partial class CupriDoctor
{
    // ---- 11. does hovering or focusing something move everything else? --------------------------

    /// <summary>
    /// CF0079: a <c>:hover</c> or <c>:focus</c> rule that changes the size of a box, so that
    /// pointing at one control or Tabbing onto it moves the controls around it.
    ///
    /// <para><b>Why no other check sees it.</b> Every other check reads ONE layout, and both layouts
    /// here are fine. A <c>.btn:hover { border: 2px solid }</c> over a 1px border at rest makes the
    /// button 2px larger: nothing overflows, nothing overlaps, every box is where its layout put it —
    /// and the row below jumps 2px each time the pointer crosses it, and back when it leaves. The
    /// defect is the DIFFERENCE between the two layouts, so this lays the page out at rest, then in
    /// each state, and compares every box.</para>
    ///
    /// <para><b>What may change, and what may not.</b> The hovered or focused element may change
    /// however it likes inside itself — that is what a hover style is for. Anything else that moves
    /// or resizes is the finding: its neighbours, what follows it, and the container that grew to
    /// hold it. A <c>transform</c> or <c>outline</c> moves nothing and stays silent, which is why
    /// they are the suggested fix. A border that is the same width in both states (transparent at
    /// rest) also stays silent: the rule is not judged, the layouts are.</para>
    ///
    /// <para><b>Which states.</b> One element of each kind (tag, classes and its parent's) that one
    /// of the page's own <c>:hover</c> rules watches, hovered by moving the pointer to its centre;
    /// then every control in Tab order, when the page has a <c>:focus</c> rule. Transitions are run
    /// to their end first, so a <c>transition: padding</c> is judged on where it arrives. The
    /// built-in controls' own rules are not the caller's to fix and are not looked at. Pressing
    /// (<c>:active</c>) is not driven: a press that is released is a click, and a click runs the
    /// app's handlers.</para>
    ///
    /// <para><b>Boxes are matched by their place in the markup</b>, not by object: a focus change
    /// can rebuild the document, which replaces every element with an equal one.</para>
    ///
    /// <para><b>The same pass checks contrast in each hover state</b> (CF0090), since a hover colour
    /// is written once and never looked at again. A pair that only fails while hovered carries the
    /// state it fails in.</para>
    ///
    /// <para>Runs only on a document the doctor built for itself: on a live document it would move
    /// the user's pointer and focus.</para>
    /// </summary>
    private static void StatesThatMoveTheirNeighbours(CupriDocument doc, ComponentRegistry registry, string? css,
                                                      string html, int width, int height, string[] lines,
                                                      List<Finding> findings)
    {
        var rules = new List<CssRule>(CssParser.Parse(css ?? ""));
        foreach (System.Text.RegularExpressions.Match m in InlineStyleBlocks().Matches(html))
            rules.AddRange(CssParser.Parse(m.Groups[1].Value));
        var hoverRules = rules.Where(r => r.Compiled is not null && r.Selector.Contains("[data-hover]", StringComparison.Ordinal)).ToList();
        var focusRules = rules.Where(r => r.Compiled is not null && r.Selector.Contains("[data-focus]", StringComparison.Ordinal)).ToList();
        if (hoverRules.Count == 0 && focusRules.Count == 0) return;     // the common case costs nothing

        // A clock of our own, jumped well past any transition before each comparison.
        var clock = 0.0;
        Dictionary<string, (RenderNode Node, (float X, float Y, float W, float H) Box)> Settle()
        {
            clock += 30;
            doc.Animate(clock);
            using (doc.RenderToImage(width, height)) { }
            return Snapshot(doc.Root);
        }

        var rest = Settle();
        // Anything that moves with nothing touched — a looping animation of a size — would read as
        // a shift in every state. Measured once, and left out of every comparison.
        var restless = Moved(rest, Settle(), ownerPath: null).Select(t => t.Path).ToHashSet(StringComparer.Ordinal);
        var reported = new HashSet<string>(StringComparer.Ordinal);
        var baseline = new HashSet<string>(findings.Select(Identity), StringComparer.Ordinal);

        // ---- hover ----
        if (hoverRules.Count > 0)
        {
            var watched = StateSensitivity.For(hoverRules);
            var kinds = new HashSet<string>(StringComparer.Ordinal);
            var targets = new List<string>();
            void Collect(RenderNode n)
            {
                if (n.Style.Display == DisplayType.None) return;
                if (n.Element is { } el && !n.IsText && n.Width >= 1 && n.Height >= 1
                    && watched.Affects(InteractionState.Hover, el)
                    && kinds.Add(Signature(n) + ">" + Signature(n.Parent))) targets.Add(DomPath(el));
                // A control's insides are its own: a caller cannot restyle what it expands into.
                if (n.Element is { } own && registry.Tags.Contains(own.LocalName, StringComparer.OrdinalIgnoreCase)) return;
                foreach (var c in n.Children) Collect(c);
            }
            Collect(doc.Root);

            foreach (var path in targets.Take(80))
            {
                // Where it is on screen NOW: the pointer is moved before the next layout, and the
                // last target's hover may have been the last thing laid out.
                var at = Snapshot(doc.Root);
                if (!rest.ContainsKey(path) || !at.TryGetValue(path, out var current)) continue;
                var (x, y, w, h) = Interaction.HitTesting.ScreenBox(current.Node);
                var cx = x + w / 2f; var cy = y + h / 2f;
                if (cx < 0 || cy < 0 || cx >= width || cy >= height) continue;   // nowhere a pointer can be
                doc.DispatchPointerMove(cx, cy);
                var now = Settle();
                if (!now.TryGetValue(path, out var hovered) || hovered.Node.Element?.HasAttribute("data-hover") != true)
                    continue;                                                    // something else is on top of it
                var node = hovered.Node;
                var label = FirstText(node);
                var state = label.Length > 0 ? $"hovering \"{label}\"" : $"hovering {Name(node)}";

                Report(path, node, now, InteractionState.Hover, hoverRules, state);

                // Contrast, in the colours this state paints with. Only what is NEW here is the
                // state's to answer for; the rest was reported at rest.
                var inState = new List<Finding>();
                TextNobodyCanRead(doc, registry, lines, inState);
                foreach (var f in inState)
                    if (!baseline.Contains(Identity(f)) && reported.Add("contrast|" + Identity(f)))
                        findings.Add(f with { State = state });
            }
            doc.DispatchPointerMove(-1000, -1000);
            Settle();
        }

        // ---- focus ----
        if (focusRules.Count > 0)
        {
            var visited = new HashSet<string>(StringComparer.Ordinal);
            for (var step = 0; step < 60; step++)
            {
                doc.DispatchKey(null, Interaction.EditKey.Tab);
                var now = Settle();
                var focused = FocusedNode(doc.Root);
                if (focused?.Element is not { } el || !visited.Add(DomPath(el))) break;   // none, or back round
                var label = FirstText(focused);
                Report(DomPath(el), focused, now, InteractionState.Focus, focusRules,
                       label.Length > 0 ? $"focus on \"{label}\"" : $"focus on {Name(focused)}");
            }
        }

        void Report(string ownerPath, RenderNode ownerNode,
                    Dictionary<string, (RenderNode Node, (float X, float Y, float W, float H) Box)> now,
                    InteractionState kind, List<CssRule> stateRules, string state)
        {
            var moved = Moved(rest, now, ownerPath).Where(t => !restless.Contains(t.Path)).ToList();
            if (moved.Count == 0) return;

            // The rule that did it: one of the state's rules that matches the owner, something in it
            // or something holding it (a hovered card is in the chain of everything inside it), and
            // that sets something with a size.
            var culprit = default(CssRule);
            if (ownerNode.Element is { } owner)
            {
                var involved = new List<IElement> { owner };
                involved.AddRange(owner.QuerySelectorAll("*"));
                for (var p = owner.ParentElement; p is not null; p = p.ParentElement) involved.Add(p);
                culprit = stateRules.FirstOrDefault(r => r.Declarations.Keys.Any(ChangesLayout)
                                                         && involved.Any(e => r.Compiled!.Match(e, null)));
            }
            var hover = kind == InteractionState.Hover;
            var selector = culprit?.Selector.Replace("[data-hover]", ":hover").Replace("[data-focus]", ":focus");
            if (!reported.Add($"{kind}|{selector ?? Signature(ownerNode)}")) return;

            // Name what moved, preferring a neighbour to a container that merely grew.
            var first = moved.FirstOrDefault(t => !IsAncestor(t.Path, ownerPath));
            if (first.Path is null) first = moved[0];
            var by = MathF.Max(MathF.Max(MathF.Abs(first.Dx), MathF.Abs(first.Dy)), MathF.Max(MathF.Abs(first.Dw), MathF.Abs(first.Dh)));
            var how = IsAncestor(first.Path, ownerPath) ? $"grows {Name(first.Node)} by {by:0.#}px"
                                                        : $"moves {Name(first.Node)} by {by:0.#}px";
            var others = moved.Count - 1;
            var props = culprit?.Declarations.Keys.Where(ChangesLayout).ToList() ?? [];
            var because = culprit is null
                ? ""
                : $" Its rule `{selector}` sets "
                  + string.Join("; ", props.Take(3).Select(p => $"{p}: {culprit.Declarations[p]}"))
                  + ", which changes a box's size, and a box's size is laid out.";

            var fix = props.Any(p => p.StartsWith("border", StringComparison.Ordinal))
                ? $"Draw the {(hover ? "hover" : "focus")} state with `outline` or `box-shadow: inset 0 0 0 2px …`, "
                  + "which are painted and never laid out — or give the box the same border width at rest, "
                  + "transparent, and change only `border-color`."
                : props.Any(p => p.StartsWith("font", StringComparison.Ordinal) || p is "letter-spacing" or "word-spacing")
                    ? "A bolder or larger face is a wider one, so the text pushes what follows it. Change the colour "
                      + "or an underline instead, or give the element a min-width that holds the wider text."
                    : "Grow it with `transform: scale(…)`, which is painted and moves nothing, instead of changing "
                      + "padding, margin or size — or reserve the space at rest so the state has nothing to add.";

            findings.Add(new Finding(Severity.Warning, "CF0079",
                $"{(hover ? "Hovering" : "Focusing")} {Name(ownerNode)} {how}"
                + (others > 0 ? $" and {others} other element{(others == 1 ? "" : "s")}" : "")
                + $" — the layout changes under the {(hover ? "pointer" : "focus")}." + because,
                fix,
                (FirstText(ownerNode) is { Length: > 0 } t ? LineOf(lines, t) : 0) is > 0 and var ln
                    ? ln : LineOf(lines, ClassNeedle(ownerNode)),
                State: state));
        }
    }

    /// <summary>Every element's laid-out box, by its place in the markup. The box is COPIED: a
    /// rebuild recycles render nodes, so a node held from an earlier layout may be carrying the
    /// next one's geometry by the time it is compared. The node is kept only to name it, and only
    /// the latest snapshot's nodes are named.</summary>
    private static Dictionary<string, (RenderNode Node, (float X, float Y, float W, float H) Box)> Snapshot(RenderNode root)
    {
        var nodes = new Dictionary<string, (RenderNode, (float, float, float, float))>(StringComparer.Ordinal);
        void Walk(RenderNode n)
        {
            if (n.Style.Display == DisplayType.None) return;
            if (n.Element is { } el && !n.IsText) nodes.TryAdd(DomPath(el), (n, Interaction.HitTesting.AbsoluteBox(n)));
            foreach (var c in n.Children) Walk(c);
        }
        Walk(root);
        return nodes;
    }

    /// <summary>An element's place in the markup — its index among its parent's elements, all the
    /// way up. The same for the same markup across a rebuild, which object identity is not.</summary>
    private static string DomPath(IElement el)
    {
        var parts = new List<int>();
        for (var e = el; e.ParentElement is { } p; e = p)
        {
            var i = 0;
            foreach (var c in p.Children) { if (ReferenceEquals(c, e)) break; i++; }
            parts.Add(i);
        }
        parts.Reverse();
        return "/" + string.Join('/', parts);
    }

    private static bool IsAncestor(string path, string of) => of.StartsWith(path + "/", StringComparison.Ordinal);

    /// <summary>The elements outside <paramref name="ownerPath"/> whose box differs by a pixel or
    /// more. Elements in only one of the two (a tooltip that appeared) are not moves.</summary>
    private static List<(string Path, RenderNode Node, float Dx, float Dy, float Dw, float Dh)> Moved(
        Dictionary<string, (RenderNode Node, (float X, float Y, float W, float H) Box)> before,
        Dictionary<string, (RenderNode Node, (float X, float Y, float W, float H) Box)> after, string? ownerPath)
    {
        var moved = new List<(string, RenderNode, float, float, float, float)>();
        foreach (var (path, (_, a)) in before)
        {
            if (!after.TryGetValue(path, out var now)) continue;
            if (ownerPath is not null && (path == ownerPath || IsAncestor(ownerPath, path))) continue;
            var b = now.Box;
            float dx = b.X - a.X, dy = b.Y - a.Y, dw = b.W - a.W, dh = b.H - a.H;
            if (MathF.Abs(dx) >= 1 || MathF.Abs(dy) >= 1 || MathF.Abs(dw) >= 1 || MathF.Abs(dh) >= 1)
                moved.Add((path, now.Node, dx, dy, dw, dh));
        }
        return moved;
    }

    /// <summary>Could this declaration change the size of a box? Colours, radii, shadows, outlines
    /// and transforms cannot; a border's width or style, spacing, size and type can.</summary>
    private static bool ChangesLayout(string property)
    {
        if (property.Contains("color", StringComparison.Ordinal) || property.Contains("radius", StringComparison.Ordinal)
            || property.Contains("image", StringComparison.Ordinal)) return false;
        return property.StartsWith("border", StringComparison.Ordinal)
               || property.StartsWith("padding", StringComparison.Ordinal)
               || property.StartsWith("margin", StringComparison.Ordinal)
               || property.StartsWith("font", StringComparison.Ordinal)
               || property.StartsWith("flex", StringComparison.Ordinal)
               || property.StartsWith("grid", StringComparison.Ordinal)
               || property.StartsWith("min-", StringComparison.Ordinal)
               || property.StartsWith("max-", StringComparison.Ordinal)
               || property is "width" or "height" or "letter-spacing" or "word-spacing" or "line-height"
                   or "gap" or "row-gap" or "column-gap" or "display" or "position" or "white-space"
                   or "text-transform" or "box-sizing";
    }
}
