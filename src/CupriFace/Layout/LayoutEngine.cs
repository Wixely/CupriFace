using System.Text;
using CupriFace.Dom;
using CupriFace.Style;
using CupriFace.Text;
using SkiaSharp;

namespace CupriFace.Layout;

public readonly record struct Size(float W, float H);

/// <summary>
/// Managed block + flexbox layout engine (DESIGN.md Layer 3). Single-line-per-item
/// flex with grow/shrink/justify/align/gap, block stacking, the content-box model,
/// and greedy word-wrapped text. Wrap-to-multiple-lines flex and grid are later work.
///
/// Coordinates: each node's <c>X,Y</c> is its border-box top-left in the *parent's*
/// border-box coordinate space (already including the parent's content inset), so the
/// painter simply accumulates <c>parent.abs + child.(X,Y)</c>.
/// </summary>
public sealed class LayoutEngine
{
    private readonly FontService _fonts;
    private readonly Paint.ImageStore? _images;
    private readonly Paint.SurfaceRegistry? _surfaces;
    private readonly Paint.VectorRegistry? _vectors;
    public LayoutEngine(FontService fonts, Paint.ImageStore? images = null,
                        Paint.SurfaceRegistry? surfaces = null, Paint.VectorRegistry? vectors = null)
    { _fonts = fonts; _images = images; _surfaces = surfaces; _vectors = vectors; }

    public void Layout(RenderNode root, float viewportWidth, float viewportHeight)
    {
        // The root (body) is the initial containing block: its BORDER box fills the viewport, so
        // percentage heights resolve and `height:100%` fills the window.
        //
        // Its CONTENT box is that minus its own padding and border — which is the whole of this
        // arithmetic. Forcing the content width to the viewport instead (as this did) made a padded
        // body wider than the window in a content-box model, and every child was measured against the
        // full viewport: a block child of a 600px body with 20px padding came out 600 wide and ran off
        // the right edge. Nested padded elements were always right, because only the root was forced,
        // which is what made it look like a bug in whichever component happened to sit there.
        //
        // Insets are resolved here rather than left to the ordinary auto-width path because that path
        // also subtracts MARGINS — and root.X is pinned to 0 below, so a body margin would narrow the
        // content without shifting it and open a one-sided gap. A body margin is still ignored, as it
        // always has been; this changes padding only.
        var rs = root.Style;
        var insetW = rs.BorderLeft + rs.BorderRight
                   + rs.Padding.Left.Resolve(viewportWidth) + rs.Padding.Right.Resolve(viewportWidth);
        var insetH = rs.BorderTop + rs.BorderBottom
                   + rs.Padding.Top.Resolve(viewportWidth) + rs.Padding.Bottom.Resolve(viewportWidth);
        LayoutNode(root, viewportWidth, viewportHeight,
                   MathF.Max(0, viewportWidth - insetW), MathF.Max(0, viewportHeight - insetH));
        root.X = 0;
        root.Y = 0;
        LayoutFixedNodes(root, viewportWidth, viewportHeight);
        PositionAnchoredPopups(root, viewportWidth, viewportHeight);
        PositionSubmenus(root, viewportWidth, viewportHeight);
    }

    /// <summary>The generation of kept layouts this pass may use (RenderNode.LayoutKeptGen); 0, the
    /// default, uses none. The document sets it for the one layout after a rebuild that kept some,
    /// and clears it after.</summary>
    internal int KeptGeneration;

    /// <summary>How many subtrees the passes since the document last read this skipped.</summary>
    internal int KeptHits;

    private static bool SameForce(float? force, float last) => force is { } f ? f == last : float.IsNaN(last);

    // ---- laying out one box again ----------------------------------------------------------------
    // When the only thing that changed since the last layout is the text in a few text nodes, the
    // whole tree does not have to be laid out again — only the box that lays that text out, provided
    // nothing outside it can tell the difference. What outside could notice, and so what is checked:
    //
    //   - the box's size, and the height its content wants (ContentNaturalHeight): a parent places
    //     its children by their sizes, and a stretched item's line was sized by what it wanted;
    //   - its min- and max-content widths, whenever anything above it sizes by content — a flex or
    //     grid container, a line it sits on, a positioned box. A block in a block, all the way up,
    //     is as wide as what holds it whatever it contains, and is spared the measuring;
    //   - nothing positioned inside it, because absolute, fixed and anchored boxes are placed by
    //     passes that run over the whole tree after it — and the caller refuses outright while the
    //     tree has any anchored popup or fly-out (HasScrollDependentBoxes), whose anchor may be in it.
    //
    // Anything else, or a box that comes out different, is a full layout as before.

    /// <summary>The box that lays out a text node: its parent, or the nearest ancestor that is not a
    /// plain inline element, which is only a passthrough for its line. Null for text at the root.</summary>
    internal static RenderNode? FormattingBox(RenderNode text)
    {
        var p = text.Parent;
        while (p is not null && p.Style.Display == DisplayType.Inline && !p.IsText) p = p.Parent;
        return p?.Parent is null ? null : p;   // the root is laid out by Layout(), with the passes after it
    }

    /// <summary>Whether a box's width is decided by what holds it, all the way to the root — so its
    /// content can change without any ancestor measuring it.</summary>
    internal static bool WidthIgnoresContent(RenderNode box)
    {
        for (var c = box; c.Parent is { } holder; c = holder)
        {
            if (c.Style.Position is PositionType.Absolute or PositionType.Fixed) return false;
            if (IsInlineLevel(c)) return false;                      // on a line: as wide as its content
            if (holder.Style.IsFlexContainer || holder.Style.IsGridContainer) return false;
        }
        return true;
    }

    /// <summary>The engine's own min- and max-content widths of a box — what an ancestor that sizes
    /// by content would measure.</summary>
    internal (float Min, float Max) ContentWidths(RenderNode box) => (MinContentWidth(box), MaxContentWidth(box));

    /// <summary>
    /// Lay <paramref name="box"/> out again, alone, against the constraints it was last laid out
    /// with. True when that was enough — it came out the same size and wants the same height, so
    /// nothing around it moves. False when the caller must lay out the whole tree; the box may be
    /// left half-done, which the full layout then replaces.
    /// </summary>
    internal bool TryRelayout(RenderNode box)
    {
        if (!box.LaidOut || box.Style.Position is PositionType.Absolute or PositionType.Fixed || ContainsPositioned(box)) return false;
        var (w, h, natural) = (box.Width, box.Height, box.ContentNaturalHeight);
        LayoutNode(box, box.LastCbW, box.LastCbH,
            float.IsNaN(box.LastForceW) ? null : box.LastForceW, float.IsNaN(box.LastForceH) ? null : box.LastForceH);
        return box.Width == w && box.Height == h && box.ContentNaturalHeight == natural;
    }

    private static bool ContainsPositioned(RenderNode node)
    {
        foreach (var c in node.Children)
        {
            if (c.Style.Position is PositionType.Absolute or PositionType.Fixed) return true;
            if (c.Element is { } el && (el.HasAttribute("data-cupri-anchor") || el.ClassList.Contains("cupri-submenu"))) return true;
            if (ContainsPositioned(c)) return true;
        }
        return false;
    }

    /// <summary>Whether anything in this tree is positioned from where something ELSE is on screen
    /// — a popup anchored to an element, a fly-out kept inside the viewport. Those are the only
    /// places a scroll offset reaches layout: everything else scrolls at paint time, so a frame
    /// that only scrolled can keep its layout unless this says otherwise.</summary>
    public bool HasScrollDependentBoxes(RenderNode root)
    {
        var popups = PopupsOf(root);
        if (popups.Anchored.Count > 0) return true;
        foreach (var submenu in popups.Submenus)
            if (submenu.Style.Display != DisplayType.None) return true;
        return false;
    }

    /// <summary>Keep visible fly-out menus inside the viewport, preferring the right side but
    /// flipping them to the left of their parent row when the right edge has no room.</summary>
    private void PositionSubmenus(RenderNode root, float vw, float vh)
    {
        foreach (var child in PopupsOf(root).Submenus)
        {
            if (child.Style.Display == DisplayType.None) continue;
            var (x, y, _, _) = AbsoluteBox(child);
            if (x + child.Width > vw - 4f)
                child.X = -child.Width;

            (x, y, _, _) = AbsoluteBox(child);
            if (x < 4f) child.X += 4f - x;
            if (y + child.Height > vh - 4f) child.Y -= y + child.Height - (vh - 4f);
            (x, y, _, _) = AbsoluteBox(child);
            if (y < 4f) child.Y += 4f - y;
        }
    }

    // Which nodes of a tree are anchored popups (with the node each is anchored to) and which are
    // fly-out submenus — found ONCE per tree. Both are facts about attributes, which only a rebuild
    // changes, and a rebuild is a new tree. They used to be rediscovered by every layout: an `id`
    // read from every element to build the anchor map, a `data-cupri-anchor` read from every
    // element to find the popups, a class-list test on every element to find the submenus — three
    // walks of the document through the DOM, per frame of every animation and scroll, on pages
    // that mostly have no popup at all. What CAN change under a living tree — whether the popup is
    // fixed or displayed, its placement, the pointer it follows — is still read at the time.
    private sealed record PopupIndex(RenderNode Root, List<(RenderNode Popup, RenderNode Anchor)> Anchored, List<RenderNode> Submenus);
    private PopupIndex? _popups;

    private PopupIndex PopupsOf(RenderNode root)
    {
        if (_popups is { } known && ReferenceEquals(known.Root, root)) return known;

        List<(RenderNode Popup, string AnchorId)>? wanting = null;
        var submenus = new List<RenderNode>();
        Find(root);
        var anchored = new List<(RenderNode, RenderNode)>();
        if (wanting is not null)
        {
            var byId = new Dictionary<string, RenderNode>();
            IndexIds(root, byId);
            foreach (var (popup, id) in wanting)
                if (byId.TryGetValue(id, out var anchor)) anchored.Add((popup, anchor));
        }
        return _popups = new PopupIndex(root, anchored, submenus);

        void Find(RenderNode node)
        {
            foreach (var child in node.Children) // pre-order, which is the order they are positioned in
            {
                if (child.Element is { } el)
                {
                    if (el.GetAttribute("data-cupri-anchor") is { Length: > 0 } anchorId) (wanting ??= []).Add((child, anchorId));
                    if (el.ClassList.Contains("cupri-submenu")) submenus.Add(child);
                }
                Find(child);
            }
        }
    }

    /// <summary>Reposition fixed popups (data-cupri-anchor) relative to their anchor element.</summary>
    private void PositionAnchoredPopups(RenderNode root, float vw, float vh)
    {
        foreach (var (child, anchor) in PopupsOf(root).Anchored)
        {
            if (child.Style.Position != PositionType.Fixed) continue;
            var (ax, ay, aw, ah) = AbsoluteBox(anchor);
            var placement = child.Element?.GetAttribute("data-cupri-placement") ?? "bottom";
            var followsPointer = float.TryParse(
                child.Element?.GetAttribute("data-cupri-pointer-x"),
                System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture,
                out var pointerX);
            var followsPointerY = float.TryParse(
                child.Element?.GetAttribute("data-cupri-pointer-y"),
                System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture,
                out var pointerY);
            var gap = followsPointerY ? 10f : 4f;
            float x, y;
            switch (placement)
            {
                case "top":
                    x = followsPointer ? pointerX - child.Width / 2f : ax;
                    y = (followsPointerY ? pointerY : ay) - child.Height - gap;
                    break;
                case "right": x = ax + aw + gap; y = ay; break;
                case "left": x = ax - child.Width - gap; y = ay; break;
                default: x = ax; y = ay + ah + gap; break; // bottom
            }
            // Flip if it would overflow, then clamp to the viewport.
            if (placement == "bottom" && y + child.Height > vh - gap) y = ay - child.Height - gap;
            if (placement == "top" && y < gap) y = ay + ah + gap;
            child.X = Math.Clamp(x, gap, MathF.Max(gap, vw - child.Width - gap));
            child.Y = Math.Clamp(y, gap, MathF.Max(gap, vh - child.Height - gap));
        }
    }

    private static void IndexIds(RenderNode n, Dictionary<string, RenderNode> byId)
    {
        var id = n.Element?.GetAttribute("id");
        if (id is { Length: > 0 }) byId[id] = n;
        foreach (var c in n.Children) IndexIds(c, byId);
    }

    private static (float X, float Y, float W, float H) AbsoluteBox(RenderNode node)
    {
        float x = 0, y = 0;
        for (var n = node; n is not null; n = n.Parent)
        {
            x += n.X; y += n.Y;
            // A scrolled ancestor shifts this node's on-screen position (matching the painter/hit-test), so
            // an anchored popup lands over the anchor's *painted* spot — not where it would sit unscrolled.
            if (n.Parent is { IsScrollable: true } sp) y -= Math.Clamp(sp.ScrollY, 0, sp.MaxScrollY);
        }
        return (x, y, node.Width, node.Height);
    }

    /// <summary>Position position:fixed nodes against the viewport and lift them to the top layer.</summary>
    private void LayoutFixedNodes(RenderNode node, float vw, float vh)
    {
        foreach (var child in node.Children)
        {
            if (child.Style.Display == DisplayType.None) continue;
            if (child.Style.Position == PositionType.Fixed)
            {
                var s = child.Style;
                // Auto-width overlays (popups/tooltips) shrink to their content, not the viewport.
                float? forceW = s.Width.IsAuto ? MathF.Max(0, MaxContentWidth(child) - PadBorderX(s)) : null;
                LayoutNode(child, vw, vh, forceW);
                child.X = s.Left.IsDefinite ? s.Left.Resolve(vw)
                    : s.Right.IsDefinite ? vw - s.Right.Resolve(vw) - child.Width
                    : (vw - child.Width) / 2f;         // no horizontal inset ⇒ centre
                child.Y = s.Top.IsDefinite ? s.Top.Resolve(vh)
                    : s.Bottom.IsDefinite ? vh - s.Bottom.Resolve(vh) - child.Height
                    : (vh - child.Height) / 2f;         // no vertical inset ⇒ centre
                // Keep a context menu fully on-screen (it opens at the pointer, which may be near an edge).
                if (child.Element?.HasAttribute("data-ctx-clamp") == true)
                {
                    child.X = Math.Clamp(child.X, 4f, MathF.Max(4f, vw - child.Width - 4f));
                    child.Y = Math.Clamp(child.Y, 4f, MathF.Max(4f, vh - child.Height - 4f));
                }
                child.IsTopLayer = true;
            }
            LayoutFixedNodes(child, vw, vh);
        }
    }

    /// <summary>
    /// Lay out <paramref name="node"/> inside a containing block of content size
    /// (<paramref name="cbW"/>,<paramref name="cbH"/>). Optionally force the content
    /// size (used by flex to impose resolved item sizes). Returns the border-box size.
    /// </summary>
    private Size LayoutNode(RenderNode node, float cbW, float cbH, float? forceContentW = null, float? forceContentH = null)
    {
        // A subtree a rebuild recycled unchanged (StyleResolver.Settle), asked for against exactly
        // the constraints it was last laid out with: its geometry is the answer, all the way down.
        if (KeptGeneration != 0 && node.LayoutKeptGen == KeptGeneration && node.StyleIsShared
            && cbW == node.LastCbW && cbH == node.LastCbH
            && SameForce(forceContentW, node.LastForceW) && SameForce(forceContentH, node.LastForceH))
        {
            KeptHits++;
            return new Size(node.Width, node.Height);
        }
        node.LayoutKeptGen = 0;   // laid out now: whatever it kept no longer applies
        var s = node.Style;
        node.LaidOut = true; // this node got a real layout pass this frame (see CaptureScroll)
        node.LastCbW = cbW; node.LastCbH = cbH;
        node.LastForceW = forceContentW ?? float.NaN; node.LastForceH = forceContentH ?? float.NaN;

        node.MarginTop = s.Margin.Top.Resolve(cbW);
        node.MarginRight = s.Margin.Right.Resolve(cbW);
        node.MarginBottom = s.Margin.Bottom.Resolve(cbW);
        node.MarginLeft = s.Margin.Left.Resolve(cbW);
        node.PadTop = s.Padding.Top.Resolve(cbW);
        node.PadRight = s.Padding.Right.Resolve(cbW);
        node.PadBottom = s.Padding.Bottom.Resolve(cbW);
        node.PadLeft = s.Padding.Left.Resolve(cbW);
        node.BorderTopW = s.BorderTop;
        node.BorderRightW = s.BorderRight;
        node.BorderBottomW = s.BorderBottom;
        node.BorderLeftW = s.BorderLeft;

        float contentW;
        if (node.ResizeW is { } rw && forceContentW is null) contentW = rw - node.HorizontalInsets; // user-dragged size
        else if (forceContentW is { } fw) contentW = fw;
        else if (s.Width.IsDefinite) contentW = ContentW(s, s.Width, cbW);
        else contentW = MathF.Max(0, cbW - node.MarginLeft - node.MarginRight - node.HorizontalInsets);
        contentW = ClampW(s, contentW, cbW);

        // Image / live surface: size from intrinsic pixels + CSS width/height, aspect-preserving (a
        // leaf with no flow children would otherwise be height 0). Resolves before the block/flex/
        // grid path. A live surface's natural size wins over its poster image once it is known.
        var intrinsic = node.SurfaceKey is { Length: > 0 } sk ? _surfaces?.Get(sk)?.NaturalSize : null;
        // A vector drawing sizes like an image: its own width/height if it states them, otherwise its
        // viewBox — so an <svg> has an intrinsic size and an aspect ratio, CSS width/height still win,
        // and a drawing with neither does not collapse to nothing. Treating it as a replaced element
        // is what lets an author size it from a stylesheet instead of the package writing an inline
        // style over the top of their rule.
        if (intrinsic is null && node.VectorKey is { Length: > 0 } vk && _vectors?.Get(vk) is { } vd)
            intrinsic = vd.NaturalSize is { W: > 0, H: > 0 } vn
                ? ((int)MathF.Round(vn.W), (int)MathF.Round(vn.H))
                : vd.ViewBox is { Width: > 0, Height: > 0 } vb
                    ? ((int)MathF.Round(vb.Width), (int)MathF.Round(vb.Height))
                    : null;
        if (intrinsic is null && node.ImageSrc is { Length: > 0 } imgSrc) intrinsic = _images?.Size(imgSrc);
        if (intrinsic is { W: > 0, H: > 0 } px)
        {
            var aspect = (float)px.W / px.H;
            var wDef = s.Width.IsDefinite || forceContentW is not null || node.ResizeW is not null;
            var hDef = s.Height.IsDefinite || forceContentH is not null || node.ResizeH is not null;
            var hh = node.ResizeH is { } rh2 ? rh2 - node.VerticalInsets
                   : hDef ? (forceContentH ?? ContentH(s, s.Height, cbH))
                   : (wDef ? contentW / aspect : px.H);
            var ww = wDef ? contentW : (hDef ? hh * aspect : px.W);
            node.Width = ClampW(s, ww, cbW) + node.HorizontalInsets;
            node.Height = ClampH(s, hh, cbH) + node.VerticalInsets;
            node.ContentNaturalHeight = node.Height;
            // An image never has children, but a video does (its controls overlay) — absolute
            // children position against the intrinsic box like against any other.
            LayoutAbsoluteChildren(node, node.Width - node.HorizontalInsets, node.Height - node.VerticalInsets);
            return new Size(node.Width, node.Height);
        }

        float usedH;
        // The height a flex container's ITEMS were measured against, which is not always the height
        // the box ends up with: a min-/max-height clamp applies after this and can move it either
        // way. Kept so the clamp can tell whether the items need placing again (#274).
        var flexLaidH = 0f;
        if (node.IsText)
            usedH = LayoutText(node, contentW).H;
        else if (s.IsFlexContainer)
        {
            var heightKnown = forceContentH.HasValue || s.Height.IsDefinite;
            var providedH = forceContentH ?? (s.Height.IsDefinite ? ContentH(s, s.Height, cbH) : 0f);
            usedH = LayoutFlex(node, contentW, providedH, heightKnown);
            // Given a height, that is what they were laid out against; left to themselves, they
            // settled at the extent they reported.
            flexLaidH = heightKnown ? providedH : usedH;
        }
        else if (s.IsGridContainer)
        {
            var providedH = forceContentH ?? (s.Height.IsDefinite ? ContentH(s, s.Height, cbH) : cbH);
            usedH = LayoutGrid(node, contentW, providedH);
        }
        else
        {
            // The children's containing block is THIS node, not its parent — so a percentage height on a
            // child resolves against the height we were given, exactly as the flex and grid paths above
            // already do. Passing cbH straight down handed the children the GRANDparent's height (at the
            // top of a page, the viewport): `height:100%` on the fill of an 18px meter came out 200px and
            // painted over everything below it. Auto keeps forwarding cbH — a height that depends on
            // content is no basis for a percentage, and that is the pre-existing behaviour on all paths.
            var providedH = forceContentH ?? (s.Height.IsDefinite ? ContentH(s, s.Height, cbH) : cbH);
            usedH = LayoutBlock(node, contentW, providedH);
        }

        // Natural border-box height (content-sized, before any explicit/resize/transition constraint) —
        // the target a `transition: height` uses when the CSS height is `auto`.
        node.ContentNaturalHeight = usedH + node.VerticalInsets;

        float contentH;
        if (node.ResizeH is { } rh && forceContentH is null) contentH = rh - node.VerticalInsets; // user-dragged size
        else if (forceContentH is { } fh) contentH = fh;
        else if (s.Height.IsDefinite) contentH = ContentH(s, s.Height, cbH);
        else contentH = usedH;
        contentH = ClampH(s, contentH, cbH);

        // A clamp that BIT leaves a flex container's items measured against a height the box no
        // longer has, so they are laid out again against the one it ended up with.
        //
        // This started (#251) as a min-height that made the box taller than its content: the items
        // stayed aligned against the smaller height with the box growing underneath them, so
        // `align-items:center` put everything at the top and looked ignored. The guard it was
        // written with — auto height only, and only growth — excluded the other three ways a clamp
        // can move the height, and the one it excluded most expensively was a max-height SHRINKING
        // a box with a declared height: the container's own box came out honest while a `flex:1`
        // child kept the size it was given and hung out of the bottom, 162px past a parent that
        // measured as fitting (#274). Comparing against the height the items were actually measured
        // against covers all four, and keeps the property that made the original cheap — when the
        // clamp changes nothing the two agree and no second pass runs. LayoutFlex places from
        // scratch rather than accumulating, so a second pass is a correction, not an addition.
        //
        // A user-dragged size (ResizeH) reaches here too, and deliberately: dragging a flex box
        // shorter is the same correction as clamping it shorter, and it only ever ran before when
        // the drag made an auto-height box taller.
        if (s.IsFlexContainer && MathF.Abs(contentH - flexLaidH) > 0.01f)
            // The extent the items NOW occupy — what `overflow: scroll` must scroll through. Taking
            // the pre-clamp figure would report a box as scrollable whose content had since been
            // compressed to fit it. ContentNaturalHeight is assigned above, before this, and so
            // still reports the unclamped height a `transition: height` animates to.
            usedH = LayoutFlex(node, contentW, contentH, heightKnown: true);

        node.Width = contentW + node.HorizontalInsets;
        node.Height = contentH + node.VerticalInsets;

        // Scroll: remember the full children extent (ScrollY is preserved across layouts).
        //
        // The flow total alone is not that extent. In a flex ROW the vertical axis is the CROSS
        // axis, and a child taller than the line does not add to it — so a 500px card in a 200px
        // row reported 200, scrolled nowhere, and painted straight out of the box with no
        // scrollbar and no clip to show for it (#300). The children's own boxes are measured for
        // the same reason the width below is, and the larger of the two wins: flow still answers
        // for content that is not a box of its own, such as text.
        node.ScrollContentHeight = 0f;
        if (!node.IsText && s.Overflow == OverflowMode.Scroll)
        {
            var bottom = 0f;
            foreach (var child in node.Children)
            {
                if (child.Style.Display == DisplayType.None) continue;
                if (child.Style.Position is PositionType.Fixed) continue;
                bottom = MathF.Max(bottom, child.Y + child.Height + child.MarginBottom);
            }
            // Child Y is relative to this node's border box; the content box starts after the inset.
            node.ScrollContentHeight = MathF.Max(usedH, MathF.Max(0, bottom - node.ContentTopInset));
        }

        // …and the same on the other axis, so a box whose content is WIDER than it is can scroll
        // sideways. Measured from the children's own boxes rather than a flow total, because
        // horizontal overflow is what a too-wide table or a row of cards produces, not a flow.
        node.ScrollContentWidth = 0f;
        if (!node.IsText && s.Overflow == OverflowMode.Scroll)
        {
            var right = 0f;
            foreach (var child in node.Children)
            {
                if (child.Style.Display == DisplayType.None) continue;
                if (child.Style.Position is PositionType.Fixed) continue;
                right = MathF.Max(right, child.X + child.Width + child.MarginRight);
            }
            // Child X is relative to this node's border box; the content box starts after the inset.
            node.ScrollContentWidth = MathF.Max(0, right - node.ContentLeftInset);
        }

        // Absolutely-positioned children are placed against this node's content box.
        if (!node.IsText)
            LayoutAbsoluteChildren(node, contentW, contentH);

        return new Size(node.Width, node.Height);
    }

    // ---- block ---------------------------------------------------------------
    private float LayoutBlock(RenderNode node, float contentW, float cbH)
    {
        float cursorY = 0;
        var insetL = node.ContentLeftInset;
        var insetT = node.ContentTopInset;

        // Use the child list directly when nothing is out of flow (the common case) — only materialise a
        // filtered copy when there's actually something to skip. Runs for every block every frame.
        var kids = AllInFlow(node.Children) ? node.Children : Filtered(node.Children);

        var i = 0;
        while (i < kids.Count)
        {
            // A run of ≥2 consecutive inline-level children forms an inline formatting context (text +
            // inline/inline-block elements flow into wrapping lines).
            //
            // A LONE one goes down it too when it is an ATOMIC box — an inline-block or an
            // inline-flex. Without that, one chip in a row was laid out as a block and came out the
            // full width of its parent, while two of them shrank correctly, which is a difference no
            // author can see a reason for. It is also most of "my badge fills the row".
            //
            // A lone TEXT child still does not: routing it through the inline path changes
            // white-space handling, line-box heights and measurement across the board (24 tests say
            // so, starting with A_lone_text_child_still_lays_out_normally). Text in a block is the
            // overwhelmingly common case and the block path is tuned for it; an atomic box is the
            // rare one and needs the line.
            if (IsInlineLevel(kids[i]))
            {
                var j = i + 1;
                while (j < kids.Count && IsInlineLevel(kids[j])) j++;
                if (j - i >= 2 || IsAtomicInline(kids[i]))
                { cursorY += LayoutInline(node, kids, i, j, contentW, cbH, cursorY); i = j; continue; }
            }
            var child = kids[i];
            LayoutNode(child, contentW, cbH);
            child.X = insetL + child.MarginLeft + BlockAutoOffset(child, contentW);
            child.Y = insetT + cursorY + child.MarginTop;
            if (child.Style.Position == PositionType.Relative) ApplyRelativeOffset(child, contentW, cbH);
            cursorY += child.MarginTop + child.Height + child.MarginBottom;
            i++;
        }
        return cursorY;
    }

    /// <summary>An ATOMIC inline-level box: one that lays out its own contents and sits on the line
    /// as a single unit. inline-block and inline-flex, and deliberately neither text nor a plain
    /// inline element — those two are what the block path is tuned for, and routing a lone one
    /// through the line changes white-space handling and line-box heights across the engine.</summary>
    private static bool IsAtomicInline(RenderNode n) =>
        !n.IsText && (n.Style.InlineLevel || n.Style.Display == DisplayType.InlineBlock);

    /// <summary>Whether a child joins an inline formatting context — placed on a line with its
    /// siblings — rather than taking a line of its own.
    ///
    /// <para><c>InlineLevel</c> is what makes <c>inline-flex</c> work, and it needs nothing else:
    /// the atomic-box path this sends a node down already shrinks an auto-width box to
    /// <see cref="MaxContentWidth"/>, which already sums a horizontal flex row and its gaps, and
    /// already calls <see cref="LayoutNode"/> so the node runs whatever inner layout it has. The
    /// pieces were all present; the only thing missing was a way to ask for them together.</para>
    /// </summary>
    private static bool IsInlineLevel(RenderNode n) =>
        n.IsText || n.Style.InlineLevel
                 || n.Style.Display is DisplayType.Inline or DisplayType.InlineBlock;

    // Inline formatting context: flow kids[start..end) (text + inline/inline-block) into wrapping line
    // boxes, starting at startY within the block's content box. Text/inline elements are positioned via
    // their fragments (their own X/Y are zeroed, so the fragment coords work through any nesting);
    // inline-blocks are placed as atomic boxes. Returns the total height used.
    private float LayoutInline(RenderNode block, List<RenderNode> kids, int start, int end,
        float contentW, float cbH, float startY)
    {
        var insetL = block.ContentLeftInset;
        var insetT = block.ContentTopInset;
        var align = block.Style.TextAlign;

        var toks = new List<InlineTok>();
        var boxes = new List<(RenderNode El, int Start, int End)>(); // inline elements that paint a bg/border
        var wsPending = false;
        for (var k = start; k < end; k++) CollectInline(kids[k], toks, boxes, ref wsPending, contentW, cbH);

        float penX = 0, penY = 0, lineH = 0;
        var lineItems = new List<InlineTok>();

        void Finish()
        {
            if (lineItems.Count == 0) return;
            var off = align switch
            {
                TextAlign.Center => MathF.Max(0, (contentW - penX) / 2f),
                TextAlign.Right => MathF.Max(0, contentW - penX),
                _ => 0f,
            };
            foreach (var p in lineItems)
            {
                p.AbsX = insetL + p.PlacedX + off;
                p.PlacedY = insetT + startY + penY;
                p.PlacedH = lineH;
                if (p.Box is { } box)
                {
                    box.X = p.AbsX + box.MarginLeft;
                    box.Y = insetT + startY + penY + (lineH - p.H) / 2f + box.MarginTop;
                }
                else
                    p.Owner!.Lines!.Add(new TextLine
                    {
                        Text = p.Text!, X = p.AbsX,
                        Y = insetT + startY + penY, Width = p.W, Height = lineH,
                    });
            }
            penY += lineH;
            penX = 0; lineH = 0;
            lineItems.Clear();
        }

        foreach (var tok in toks)
        {
            var sp = tok.SpaceBefore ? tok.SpaceW : 0f;
            var foot = tok.LeadPad + tok.W + tok.TrailPad; // token + the inline padding reserved around it
            if (penX > 0 && penX + sp + foot > contentW) Finish(); // doesn't fit → wrap
            if (penX > 0) penX += sp;                               // a leading space collapses at line start
            penX += tok.LeadPad;                                   // reserve an enclosing element's padding-left
            tok.PlacedX = penX;
            lineItems.Add(tok);
            penX += tok.W + tok.TrailPad;
            lineH = MathF.Max(lineH, tok.H);
        }
        Finish();

        // Turn each painting inline element's token range into one background box per line it spans.
        foreach (var (el, s0, e0) in boxes)
        {
            if (e0 <= s0) continue;
            var frags = new List<InlineRect>();
            var boxH = el.Style.FontSize * 1.15f + el.PadTop + el.PadBottom; // snug chip, centred in the line
            var i = s0;
            while (i < e0)
            {
                var y = toks[i].PlacedY;
                var left = toks[i].AbsX - (i == s0 ? toks[i].LeadPad : 0f); // left padding only on the first line
                var right = toks[i].AbsX + toks[i].W;
                var j = i;
                while (j < e0 && toks[j].PlacedY == y)
                {
                    right = toks[j].AbsX + toks[j].W + (j == e0 - 1 ? toks[j].TrailPad : 0f);
                    j++;
                }
                frags.Add(new InlineRect(left, y + (toks[i].PlacedH - boxH) / 2f, MathF.Max(0, right - left), boxH));
                i = j;
            }
            el.InlineFragments = frags;
        }
        return penY;
    }

    // Flatten an inline node into tokens (words / atomic inline-block boxes), preserving inter-run
    // whitespace via wsPending (seeded by WsBefore/WsAfter). Zeroes each text/inline node's box so its
    // fragments carry the position.
    private void CollectInline(RenderNode node, List<InlineTok> toks,
        List<(RenderNode El, int Start, int End)> boxes, ref bool wsPending, float contentW, float cbH)
    {
        if (node.IsText)
        {
            node.X = 0; node.Y = 0;
            node.Lines = new List<TextLine>();
            var st = node.Style;
            var sw = _fonts.MeasureText(st, " ");
            var lh = FontService.LineHeightPx(st);
            if (node.WsBefore) wsPending = true;
            // '\n' splits too: preserved-mode text inside an inline formatting context (mixed with
            // <b>/<span> runs) degrades to collapsed flow rather than handing the shaper a literal
            // newline. Hard breaks inside an IFC are not wired yet — the block path is (#69).
            var words = (node.Text ?? "").Split(SpaceOrNewline, StringSplitOptions.RemoveEmptyEntries);
            for (var w = 0; w < words.Length; w++)
            {
                toks.Add(new InlineTok
                {
                    Owner = node, Text = words[w], W = _fonts.MeasureText(st, words[w]),
                    H = lh, SpaceW = sw, SpaceBefore = w == 0 ? wsPending : true,
                });
                wsPending = false;
            }
            wsPending = node.WsAfter;
            return;
        }

        if (node.Style.Display == DisplayType.Inline)
        {
            node.X = 0; node.Y = 0; node.Width = 0; node.Height = 0; // passthrough; children carry the text
            node.InlineFragments = null;
            if (node.WsBefore) wsPending = true;

            // A passthrough inline element never runs LayoutNode, so resolve the box metrics we need to
            // paint a background/border here. Horizontal padding+border reserves flow space around the
            // element's content (via LeadPad/TrailPad on its first/last token).
            var st = node.Style;
            node.PadLeft = st.Padding.Left.Resolve(contentW); node.PadRight = st.Padding.Right.Resolve(contentW);
            node.PadTop = st.Padding.Top.Resolve(contentW); node.PadBottom = st.Padding.Bottom.Resolve(contentW);
            node.BorderLeftW = st.BorderLeft; node.BorderRightW = st.BorderRight;
            node.BorderTopW = st.BorderTop; node.BorderBottomW = st.BorderBottom;
            var paints = st.Background.Alpha > 0 || st.HasBackgroundImage
                || (st.BorderColor.Alpha > 0 && st.BorderStyle != BorderLineStyle.None
                    && node.BorderLeftW + node.BorderRightW + node.BorderTopW + node.BorderBottomW > 0);

            var s0 = toks.Count;
            foreach (var c in node.Children)
                if (c.Style.Display != DisplayType.None && c.Style.Position is not (PositionType.Absolute or PositionType.Fixed))
                    CollectInline(c, toks, boxes, ref wsPending, contentW, cbH);
            if (paints && toks.Count > s0)
            {
                toks[s0].LeadPad += node.BorderLeftW + node.PadLeft;
                toks[^1].TrailPad += node.PadRight + node.BorderRightW;
                boxes.Add((node, s0, toks.Count));
            }
            if (node.WsAfter) wsPending = true;
            return;
        }

        // inline-block (or a stray block-level node in the run): an atomic box on the line, shrunk to its
        // content width when it has no explicit width (so a chip is chip-sized, not full width).
        if (node.WsBefore) wsPending = true;
        float? forceW = node.Style.Width.IsAuto
            ? MathF.Min(contentW, MathF.Max(0, MaxContentWidth(node) - PadBorderX(node.Style)))
            : null;
        LayoutNode(node, contentW, cbH, forceW);
        toks.Add(new InlineTok
        {
            Box = node, W = node.Width + node.MarginLeft + node.MarginRight,
            H = node.Height + node.MarginTop + node.MarginBottom,
            SpaceW = _fonts.MeasureText(node.Style, " "), SpaceBefore = wsPending,
        });
        wsPending = node.WsAfter;
    }

    private sealed class InlineTok
    {
        public RenderNode? Owner;   // text node this word belongs to (null for a box)
        public string? Text;        // the word (null for a box)
        public RenderNode? Box;     // an atomic inline-block (null for a word)
        public float W, H, SpaceW;  // token width, line height, space width for the boundary
        public bool SpaceBefore;    // a collapsible space precedes this token
        public float PlacedX;       // x within the content box once placed on a line
        public float LeadPad, TrailPad; // padding+border reserved before/after (from an enclosing inline element)
        public float AbsX, PlacedY, PlacedH; // content-box position + line height once placed (for inline bg boxes)
    }

    private static void ApplyRelativeOffset(RenderNode n, float cbW, float cbH)
    {
        if (n.Style.Left.IsDefinite) n.X += n.Style.Left.Resolve(cbW);
        else if (n.Style.Right.IsDefinite) n.X -= n.Style.Right.Resolve(cbW);
        if (n.Style.Top.IsDefinite) n.Y += n.Style.Top.Resolve(cbH);
        else if (n.Style.Bottom.IsDefinite) n.Y -= n.Style.Bottom.Resolve(cbH);
    }

    /// <summary>
    /// Lay out the absolutely-positioned descendants whose CONTAINING BLOCK is this node, against
    /// its PADDING box — the box CSS says an absolute offset refers to. It used to be the content
    /// box, so a badge at <c>top:0; right:0</c> in a padded card sat a padding's width in from the
    /// corner, and a glow at <c>bottom:-6px</c> sat inside the card rather than straddling its
    /// edge; the offsets are measured from the border's inner edge now, as in a browser.
    ///
    /// <para>The containing block of an absolutely positioned element is its nearest POSITIONED
    /// ancestor — anything but <c>position: static</c> — or the root when there is none. It used
    /// to be the direct parent, positioned or not, so <c>top: 50%</c> inside an unsized static
    /// wrapper resolved against a wrapper with no height and came out 0, and the centred card it
    /// described sat at the top of the frame (#259). Every static wrapper in between is walked
    /// through here; a static node runs no absolute pass of its own.</para>
    /// </summary>
    private void LayoutAbsoluteChildren(RenderNode node, float contentW, float contentH)
    {
        if (!IsContainingBlock(node)) return;
        var padW = contentW + node.PadLeft + node.PadRight;
        var padH = contentH + node.PadTop + node.PadBottom;
        PlaceAbsoluteDescendants(node, node, padW, padH, 0f, 0f);
    }

    /// <summary>A box that absolutely positioned descendants resolve against: positioned, or the
    /// root, which stands in for the initial containing block.</summary>
    private static bool IsContainingBlock(RenderNode n) =>
        n.Parent is null || n.Style.Position != PositionType.Static;

    /// <summary>Walk <paramref name="parent"/>'s children: place the absolute ones against
    /// <paramref name="cb"/>, and descend through the static in-flow ones, whose absolute children
    /// belong to the same containing block. A positioned descendant is a containing block of its
    /// own and is left to its own pass. (<paramref name="offX"/>, <paramref name="offY"/>) is where
    /// the parent's border box sits relative to the containing block's — what converts a position
    /// in the containing block into the parent-relative coordinates every node stores.</summary>
    private void PlaceAbsoluteDescendants(RenderNode cb, RenderNode parent, float cbW, float cbH,
                                          float offX, float offY)
    {
        foreach (var child in parent.Children)
        {
            if (child.Style.Display == DisplayType.None || child.IsText) continue;
            if (child.Style.Position == PositionType.Absolute)
            {
                PlaceAbsolute(cb, parent, child, cbW, cbH, offX, offY);
                continue;
            }
            if (child.Style.Position != PositionType.Static) continue;
            PlaceAbsoluteDescendants(cb, child, cbW, cbH, offX + child.X, offY + child.Y);
        }
    }

    // cbW/cbH: the containing block's padding box, which every offset and percentage below refers to.
    private void PlaceAbsolute(RenderNode cb, RenderNode parent, RenderNode child,
                               float contentW, float contentH, float offX, float offY)
    {
        LayoutNode(child, contentW, contentH);

        // OPPOSITE OFFSETS SIZE THE BOX. With both edges pinned and the size auto, the box
        // stretches between them — which is what `top:0; right:0; bottom:0; left:0` means, and
        // what `inset: 0` desugars to. Both were accepted and then sized to nothing, so the
        // full-bleed overlay, backdrop or end card they describe covered nothing at all and the
        // composition still rendered, leaving nothing to notice (#200).
        //
        // Laid out a SECOND time rather than computed up front: the margins, padding and border
        // that go into the arithmetic are resolved by the first pass, and duplicating that
        // resolution here is how the two would drift.
        var cs = child.Style;
        var stretchW = !cs.Width.IsDefinite && cs.Left.IsDefinite && cs.Right.IsDefinite;
        var stretchH = !cs.Height.IsDefinite && cs.Top.IsDefinite && cs.Bottom.IsDefinite;
        // ONE EDGE PINNED (or none) AND THE WIDTH AUTO: SHRINK-TO-FIT, as a fixed box already
        // does (LayoutFixedNodes) and as CSS says. The first pass above laid the box out as a
        // block, which FILLS the containing block, so a badge with `right:8px` and no width came
        // out as wide as its card, placed at a negative x, and painted across everything in it.
        // The fit is min(available, max-content): the room between the pinned edge and the far
        // side of the containing block, or the content's own width, whichever is smaller.
        var shrinkW = !cs.Width.IsDefinite && !stretchW;
        if (stretchW || stretchH || shrinkW)
        {
            float? fw = null;
            if (stretchW)
                fw = MathF.Max(0, contentW - cs.Left.Resolve(contentW) - cs.Right.Resolve(contentW)
                               - child.MarginLeft - child.MarginRight - child.HorizontalInsets);
            else if (shrinkW)
            {
                var pinned = cs.Left.IsDefinite ? cs.Left.Resolve(contentW)
                           : cs.Right.IsDefinite ? cs.Right.Resolve(contentW) : 0f;
                var available = MathF.Max(0, contentW - pinned - child.MarginLeft - child.MarginRight - child.HorizontalInsets);
                fw = MathF.Min(available, MathF.Max(0, MaxContentWidth(child) - PadBorderX(cs)));
            }
            float? fh = stretchH
                ? MathF.Max(0, contentH - cs.Top.Resolve(contentH) - cs.Bottom.Resolve(contentH)
                             - child.MarginTop - child.MarginBottom - child.VerticalInsets)
                : null;
            LayoutNode(child, contentW, contentH, fw, fh);
        }

        // The offsets place the MARGIN edge, so the margin then moves the border box inside it —
        // exactly as it does in normal flow. Margins were resolved and then never read on this
        // path, which silently disabled the other classic centring idiom, `top:50%; left:50%` with
        // a negative half-size margin (#260). With no offset on an axis the box takes its static
        // position: the start of its own parent's content box, plus the margin.
        //
        // `margin: auto` between two pinned edges on a sized box splits the free space, which is
        // what `left:0; right:0; margin:auto` means and the only way it can be read.
        var m = cs.Margin;
        var staticX = offX + parent.ContentLeftInset - cb.BorderLeftW;
        var staticY = offY + parent.ContentTopInset - cb.BorderTopW;
        float x;
        if (cs.Left.IsDefinite && cs.Right.IsDefinite && cs.Width.IsDefinite && m.Left.IsAuto && m.Right.IsAuto)
            x = cs.Left.Resolve(contentW)
              + MathF.Max(0, contentW - cs.Left.Resolve(contentW) - cs.Right.Resolve(contentW) - child.Width) / 2f;
        else if (cs.Left.IsDefinite) x = cs.Left.Resolve(contentW) + child.MarginLeft;
        else if (cs.Right.IsDefinite) x = contentW - cs.Right.Resolve(contentW) - child.Width - child.MarginRight;
        else x = staticX + child.MarginLeft;
        float y;
        if (cs.Top.IsDefinite && cs.Bottom.IsDefinite && cs.Height.IsDefinite && m.Top.IsAuto && m.Bottom.IsAuto)
            y = cs.Top.Resolve(contentH)
              + MathF.Max(0, contentH - cs.Top.Resolve(contentH) - cs.Bottom.Resolve(contentH) - child.Height) / 2f;
        else if (cs.Top.IsDefinite) y = cs.Top.Resolve(contentH) + child.MarginTop;
        else if (cs.Bottom.IsDefinite) y = contentH - cs.Bottom.Resolve(contentH) - child.Height - child.MarginBottom;
        else y = staticY + child.MarginTop;

        // From the containing block's padding box into the parent's border-box space, which is
        // the coordinate space every node's X/Y is stored in.
        child.X = cb.BorderLeftW + x - offX;
        child.Y = cb.BorderTopW + y - offY;
    }

    // ---- flex (multi-line / wrap) -------------------------------------------
    // contentH is the container's content height; heightKnown says whether it is
    // definite/forced (stretch target) vs shrink-to-content.
    private float LayoutFlex(RenderNode node, float contentW, float contentH, bool heightKnown)
    {
        var s = node.Style;
        var horizontal = s.MainIsHorizontal;

        var mainKnown = horizontal || heightKnown; // width always fills in M1..M3
        var crossKnown = horizontal ? heightKnown : true;
        var crossContainer = horizontal ? contentH : contentW;
        var mainForBasis = horizontal ? contentW : (heightKnown ? contentH : 0f);

        // Flex items: skip absolutely-positioned children (out of flow). Use the list directly when none
        // are skipped (common) — avoids materialising a copy every frame for every flex container.
        var items = FlexItems(node.Children);
        var n = items.Count;
        if (n == 0) return 0;

        // Does this item's CROSS size come from the container, or from its own content? Only an auto
        // cross can stretch, and only `align-items: stretch` stretches it — every other value means
        // the item is sized by its content and then aligned within the line.
        var stretchItems = s.AlignItems == AlignItems.Stretch;
        bool CrossStretches(RenderNode it) =>
            stretchItems && (horizontal ? it.Style.Height.IsAuto : it.Style.Width.IsAuto);

        // Shrink-to-fit, capped at the container: the same measure an inline-block and an auto-width
        // overlay already use.
        float FitCrossWidth(RenderNode it, float available) => it.Style.Width.IsDefinite
            ? MathF.Max(0, it.Style.Width.Resolve(available) - PadBorderX(it.Style))
            : MathF.Min(available, MathF.Max(0, MaxContentWidth(it) - PadBorderX(it.Style)));

        var baseMain = new float[n];
        var naturalCross = new float[n];
        var mainMargin = new float[n];
        var crossMargin = new float[n];

        for (var i = 0; i < n; i++)
        {
            var item = items[i];
            var size0 = LayoutNode(item, contentW, heightKnown ? contentH : 0f);
            mainMargin[i] = horizontal ? item.MarginLeft + item.MarginRight : item.MarginTop + item.MarginBottom;
            crossMargin[i] = horizontal ? item.MarginTop + item.MarginBottom : item.MarginLeft + item.MarginRight;
            if (item.Style.FlexBasis.IsDefinite)
                baseMain[i] = item.Style.FlexBasis.Resolve(mainForBasis) + (horizontal ? item.HorizontalInsets : item.VerticalInsets);
            else if (horizontal)
                // Auto width in a row → shrink-to-fit (max-content), not fill-the-container.
                baseMain[i] = item.Style.Width.IsDefinite ? size0.W : MaxContentWidth(item);
            else
                baseMain[i] = size0.H;
            // A COLUMN's cross axis is the width, and an auto width on a block fills its container —
            // so size0.W is the container's width, not the item's content. That is only what the
            // item wants when it is being stretched; under any other align-items it shrinks to fit,
            // exactly as an auto width does on the main axis of a row (the line above). Reporting
            // the container's width here also made an auto-width column container size to its
            // parent rather than to its widest child.
            naturalCross[i] = horizontal ? size0.H
                : CrossStretches(item) ? size0.W : FitCrossWidth(item, contentW);
        }

        var gap = horizontal ? s.ColumnGap : s.RowGap;
        var crossGap = horizontal ? s.RowGap : s.ColumnGap;

        // The automatic minimum of each item (CSS `min-width: auto` on a flex item), and the
        // HYPOTHETICAL main size — the basis clamped to it — which is what lines are broken on and
        // what decides whether the row is growing or shrinking. See MinContentFloors.
        var floors = horizontal ? MinContentFloors(items, 0, n) : null;
        var hypMain = baseMain;
        if (floors is not null)
        {
            hypMain = new float[n];
            for (var i = 0; i < n; i++) hypMain[i] = MathF.Max(baseMain[i], floors[i]);
        }
        var mainSize = mainKnown ? (horizontal ? contentW : contentH) : SumOuter(hypMain, mainMargin, gap, 0, n);

        // Partition items into lines.
        var lines = new List<(int start, int end)>();
        if (s.FlexWrap == FlexWrapMode.Wrap && mainKnown)
        {
            var lineStart = 0;
            var run = 0f;
            for (var i = 0; i < n; i++)
            {
                var outer = hypMain[i] + mainMargin[i];
                var withGap = i > lineStart ? gap + outer : outer;
                if (i > lineStart && run + withGap > mainSize + 0.5f)
                {
                    lines.Add((lineStart, i));
                    lineStart = i;
                    run = outer;
                }
                else run += withGap;
            }
            lines.Add((lineStart, n));
        }
        else lines.Add((0, n));

        var insetL = node.ContentLeftInset;
        var insetT = node.ContentTopInset;
        var crossCursor = 0f;
        var maxMainExtent = 0f;
        var single = lines.Count == 1;

        foreach (var (start, end) in lines)
        {
            var count = end - start;
            var lineSum = SumOuter(baseMain, mainMargin, gap, start, end);
            var lineMainSize = mainKnown ? mainSize : SumOuter(hypMain, mainMargin, gap, start, end);
            var free = lineMainSize - lineSum;

            var finalMain = ResolveFlexibleRange(items, baseMain, free, start, end, floors);

            // Re-measure each item at its resolved MAIN size with a content-driven cross, so an item that
            // re-wraps at its reduced width reports its true (taller) cross. The first pass measured the
            // cross at the full container width, which underflows a shrunk, wrapping item — e.g. a card body
            // (flex:1) whose text wraps to a second line only once the grip has taken its share of the row.
            // A stretched item on a definite-cross line is skipped (it's sized by the stretch pass below,
            // not by its content), so the common stretch container keeps the same number of layout passes.
            var contentCross = !(crossKnown && single);      // the line's cross comes from the items' cross sizes
            var stretch = stretchItems;

            for (var i = start; i < end; i++)
            {
                var item = items[i];
                var itemStretch = stretch && (horizontal ? item.Style.Height.IsAuto : item.Style.Width.IsAuto);
                if (!contentCross && itemStretch) continue;
                var main = MathF.Max(0, finalMain[i - start] - (horizontal ? item.HorizontalInsets : item.VerticalInsets));
                if (horizontal) LayoutNode(item, contentW, contentH, main, null);
                // …and the same on the way out: a column item that is not stretched is laid out at
                // its fit-content width, which is what the align pass below then centres. Passing
                // null let it fill the container, so `align-items: center` had nothing to move —
                // the item was already the full width and its text simply sat at the left (#161).
                else LayoutNode(item, contentW, contentH,
                                CrossStretches(item) ? null : FitCrossWidth(item, contentW), main);
                naturalCross[i] = horizontal ? item.Height : item.Width;
            }

            var lineCross = contentCross ? 0f : crossContainer;
            if (contentCross)
                for (var i = start; i < end; i++) lineCross = MathF.Max(lineCross, naturalCross[i] + crossMargin[i]);

            // Stretch auto-cross items up to the line's cross size.
            if (stretch)
                for (var i = start; i < end; i++)
                {
                    var item = items[i];
                    if (!(horizontal ? item.Style.Height.IsAuto : item.Style.Width.IsAuto)) continue;
                    var cross = MathF.Max(0, lineCross - crossMargin[i] - (horizontal ? item.VerticalInsets : item.HorizontalInsets));
                    var main = MathF.Max(0, finalMain[i - start] - (horizontal ? item.HorizontalInsets : item.VerticalInsets));
                    if (horizontal) LayoutNode(item, contentW, contentH, main, cross);
                    else            LayoutNode(item, contentW, contentH, cross, main);
                }

            // The size an item ENDED UP with, which is not always the size it was given: min-width /
            // max-width (and an intrinsic floor) clamp it in LayoutNode. Advancing the pen by the
            // distributed size instead let a clamped item overlap the next one — six 150px cards in
            // a 300px row were laid out 50px apart, drawn on top of each other, and the row reported
            // a content extent of 400px instead of 900px.
            float MainOf(RenderNode it, int idx)
            {
                var actual = horizontal ? it.Width : it.Height;
                return actual > 0 ? actual : finalMain[idx - start];
            }

            var totalMain = gap * MathF.Max(0, count - 1);
            for (var i = start; i < end; i++) totalMain += MainOf(items[i], i) + mainMargin[i];

            // Auto margins on the main axis take the free space BEFORE justify-content sees any of
            // it, and share it equally between them. That is what makes `margin-left:auto` the way
            // to push one item to the end, or centre one while its siblings stay where they are —
            // justify-content can only move the whole line at once.
            var leftover = lineMainSize - totalMain;
            var autoCount = 0;
            for (var i = start; i < end; i++) autoCount += MainAutoMargins(items[i], horizontal);
            var autoShare = 0f;
            if (autoCount > 0 && leftover > 0) { autoShare = leftover / autoCount; leftover = 0; }

            var (lineStartPos, between) = Justify(s.JustifyContent, leftover, gap, count);

            var cursor = lineStartPos;
            for (var i = start; i < end; i++)
            {
                var item = items[i];
                var itemCrossOuter = (horizontal ? item.Height : item.Width) + crossMargin[i];
                var crossPos = s.AlignItems switch
                {
                    AlignItems.Center => (lineCross - itemCrossOuter) / 2f,
                    AlignItems.FlexEnd => lineCross - itemCrossOuter,
                    _ => 0f,
                };

                // The item's own share: a leading auto margin offsets it, and both leading and
                // trailing shares advance the cursor past the space they claimed.
                var mainStyle = item.Style.Margin;
                var leadAuto = (horizontal ? mainStyle.Left : mainStyle.Top).IsAuto ? autoShare : 0f;
                var tailAuto = (horizontal ? mainStyle.Right : mainStyle.Bottom).IsAuto ? autoShare : 0f;

                if (horizontal)
                {
                    item.X = insetL + cursor + item.MarginLeft + leadAuto;
                    item.Y = insetT + crossCursor + crossPos + item.MarginTop;
                }
                else
                {
                    item.Y = insetT + cursor + item.MarginTop + leadAuto;
                    item.X = insetL + crossCursor + crossPos + item.MarginLeft;
                }
                if (item.Style.Position == PositionType.Relative) ApplyRelativeOffset(item, contentW, contentH);
                cursor += MainOf(item, i) + mainMargin[i] + leadAuto + tailAuto + between;
            }

            maxMainExtent = MathF.Max(maxMainExtent, totalMain);
            crossCursor += lineCross + crossGap;
        }

        crossCursor -= crossGap; // no trailing gap after the last line
        return horizontal ? crossCursor : maxMainExtent;
    }

    private static float SumOuter(float[] baseMain, float[] margin, float gap, int start, int end)
    {
        var sum = gap * MathF.Max(0, end - start - 1);
        for (var i = start; i < end; i++) sum += baseMain[i] + margin[i];
        return sum;
    }

    /// <summary>
    /// Distribute a line's free space among its items — CSS Flexbox §9.7, "resolve the flexible
    /// lengths" — with <paramref name="floors"/> as each item's automatic minimum.
    ///
    /// <para><paramref name="free"/> is the line's main size less the sum of the items' flex BASE
    /// sizes (bases, not floored). Whether the line grows or shrinks is decided on the
    /// hypothetical sizes — the bases clamped to their floors — because an item sitting on its
    /// floor is already wider than its base, and that is space the others do not have.</para>
    ///
    /// <para>Then the loop: give every unfrozen item its share, clamp any that fell below its
    /// floor to the floor and freeze it there, and go again with what the frozen ones could not
    /// give. Without floors (null, or all zero) a single pass is the whole story, which is the
    /// behaviour every earlier layout had.</para>
    /// </summary>
    /// <param name="floors">Indexed like <paramref name="items"/>; null when nothing has a floor.</param>
    private static float[] ResolveFlexibleRange(List<RenderNode> items, float[] baseMain, float free, int start, int end,
                                                float[]? floors = null)
    {
        var count = end - start;
        var result = new float[count];
        var frozen = new bool[count];
        var hypFree = free;
        for (var i = 0; i < count; i++)
        {
            var basis = baseMain[start + i];
            var floor = floors is { } f ? f[start + i] : 0f;
            result[i] = MathF.Max(basis, floor);
            hypFree -= result[i] - basis;
        }
        if (MathF.Abs(hypFree) < 0.01f) return result;
        var growing = hypFree > 0;

        // Inflexible items are frozen at their hypothetical size from the start: a zero factor, or
        // — when shrinking — a base already below its floor, which cannot give anything.
        for (var i = 0; i < count; i++)
        {
            var item = items[start + i];
            var factor = growing ? GrowOf(item) : item.Style.FlexShrink;
            if (factor <= 0 || (!growing && result[i] > baseMain[start + i])) frozen[i] = true;
        }

        for (var pass = 0; pass <= count; pass++)
        {
            // Remaining free space: the container less every frozen item's target and every
            // unfrozen item's base.
            var remaining = free;
            float scaled = 0;
            for (var i = 0; i < count; i++)
            {
                var basis = baseMain[start + i];
                if (frozen[i]) remaining -= result[i] - basis;
                else scaled += growing ? GrowOf(items[start + i]) : items[start + i].Style.FlexShrink * basis;
            }
            if (scaled <= 0) break;

            var violated = false;
            for (var i = 0; i < count; i++)
            {
                if (frozen[i]) continue;
                var basis = baseMain[start + i];
                var factor = growing ? GrowOf(items[start + i]) : items[start + i].Style.FlexShrink * basis;
                var want = basis + remaining * factor / scaled;
                var floor = floors is { } f ? f[start + i] : 0f;
                if (want < floor - 0.01f)
                {
                    result[i] = floor;
                    frozen[i] = true;
                    violated = true;
                }
                else result[i] = MathF.Max(0, want);
            }
            if (!violated) break;
        }
        return result;
    }

    /// <summary>The automatic minimum main size of each item in a ROW — CSS's <c>min-width: auto</c>
    /// for a flex item, which is its min-content width (and, for an item with a definite width,
    /// the smaller of that width and its content's min-content: the "specified size suggestion").
    ///
    /// <para><b>What it changes.</b> Without it a card shrinks past the longest word in it and the
    /// word spills under the next card, invisibly to layout; with it the card stops at that word
    /// and the ROW overflows instead, which is what a browser does and what every overflow check
    /// can see. The floor is zero — the item may shrink to nothing — when the author has said so:
    /// a definite <c>min-width</c> (LayoutNode clamps to that instead), or any overflow other than
    /// <c>visible</c>, which is the spec's own escape hatch and the idiom <c>min-width: 0</c>
    /// exists for.</para>
    /// </summary>
    private float[] MinContentFloors(List<RenderNode> items, int start, int end)
    {
        var floors = new float[end - start];
        for (var i = start; i < end; i++)
        {
            var it = items[i];
            var st = it.Style;
            if (st.MinWidth.IsDefinite || st.Overflow != OverflowMode.Visible) continue;
            var content = MinContentWidth(it, ignoreOwnWidth: true);
            floors[i - start] = st.Width.Unit == LengthUnit.Px
                ? MathF.Min(content, st.BorderBox ? MathF.Max(st.Width.Value, PadBorderX(st)) : st.Width.Value + PadBorderX(st))
                : content;
        }
        return floors;
    }

    /// <summary>The narrowest this node can be without its content spilling out of it: the longest
    /// unbreakable run of text, or the widest such run among its children.</summary>
    /// <param name="ignoreOwnWidth">Measure the CONTENT even when the box has a pixel width — the
    /// flex item case, where the automatic minimum is the smaller of the two.</param>
    private float MinContentWidth(RenderNode node, bool ignoreOwnWidth = false)
    {
        var s = node.Style;
        if (node.IsText)
        {
            var t = node.Text ?? "";
            if (t.Length == 0) return 0;
            // Allowed to break inside a word: nothing is unbreakable, so the floor is one glyph's
            // worth, which is near enough nothing to call it that.
            if (s.OverflowWrapBreak || s.WordBreakAll) return 0;
            // Not allowed to break at all: the whole run is the floor.
            if (s.WhiteSpace is WhiteSpaceMode.NoWrap or WhiteSpaceMode.Pre) return MaxContentWidth(node);
            float mx = 0;
            foreach (var word in t.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
                mx = MathF.Max(mx, _fonts.MeasureText(s, word));
            return mx;
        }

        if (!ignoreOwnWidth && s.Width.Unit == LengthUnit.Px)
            return s.BorderBox ? MathF.Max(s.Width.Value, PadBorderX(s)) : s.Width.Value + PadBorderX(s);
        // A clipping or scrolling box can be any width; what does not fit is not painted.
        if (s.Overflow != OverflowMode.Visible) return PadBorderX(s);

        float inner = 0;
        if (s.IsFlexContainer && s.MainIsHorizontal && s.FlexWrap != FlexWrapMode.Wrap)
        {
            var first = true;
            foreach (var c in node.Children)
            {
                if (!IsInFlow(c)) continue;
                if (!first) inner += s.ColumnGap;
                first = false;
                inner += MinContentWidth(c) + MarginX(c.Style);
            }
        }
        else
        {
            foreach (var c in node.Children)
                if (IsInFlow(c)) inner = MathF.Max(inner, MinContentWidth(c) + MarginX(c.Style));
        }
        var w = PadBorderX(s) + inner;
        if (s.MinWidth.Unit == LengthUnit.Px) w = MathF.Max(w, s.MinWidth.Value + PadBorderX(s));
        if (s.MaxWidth.Unit == LengthUnit.Px) w = MathF.Min(w, s.MaxWidth.Value + PadBorderX(s));
        return w;
    }

    // ---- grid ----------------------------------------------------------------
    // Subset: explicit columns (px/%/fr/auto/repeat), row-major auto-placement with
    // column/row spans, explicit start lines and named grid lines, gap, content-sized
    // (or grid-auto-rows) rows, items stretched to their cell.
    private float LayoutGrid(RenderNode node, float contentW, float contentH)
    {
        var s = node.Style;
        var items = InFlowChildren(node);
        var colGap = s.ColumnGap;
        var rowGap = s.RowGap;

        // repeat(auto-fill|auto-fit, …) could not expand at parse time — its count IS the container
        // width — so the template materialises here, and everything downstream sizes and places
        // against real tracks exactly as it would for an explicit template.
        var templates = s.GridTemplateColumns;
        if (s.GridRepeatColumns is { } repC)
            templates = MaterialiseAutoRepeat(repC, templates, contentW, colGap, items.Count);
        templates ??= new List<TrackSize> { new(TrackKind.Fraction, 1) };
        var nCols = Math.Max(1, templates.Count);

        var colWidths = ResolveTracks(templates, contentW, colGap);

        var colX = new float[nCols];
        var acc = 0f;
        for (var c = 0; c < nCols; c++) { colX[c] = acc; acc += colWidths[c] + colGap; }

        // --- auto-placement (row-major) with column + row spans ---
        var occupied = new List<bool[]>();
        void Ensure(int r) { while (occupied.Count <= r) occupied.Add(new bool[nCols]); }
        bool Free(int r, int rowSpan, int c0, int span)
        {
            if (c0 < 0 || c0 + span > nCols) return false;
            for (var rr = r; rr < r + rowSpan; rr++)
            {
                Ensure(rr);
                for (var c = c0; c < c0 + span; c++) if (occupied[rr][c]) return false;
            }
            return true;
        }
        void Occupy(int r, int rowSpan, int c0, int span)
        {
            for (var rr = r; rr < r + rowSpan; rr++) { Ensure(rr); for (var c = c0; c < c0 + span; c++) occupied[rr][c] = true; }
        }

        var placedRow = new int[items.Count];
        var placedCol = new int[items.Count];
        var placedSpan = new int[items.Count];
        var placedRowSpan = new int[items.Count];
        int cursorRow = 0, cursorCol = 0;

        for (var i = 0; i < items.Count; i++)
        {
            var gc = items[i].Style.GridColumn;
            var gr = items[i].Style.GridRow;
            // Resolve named grid lines against the container's template line names.
            var colStart = ResolveLine(gc, s.GridColumnLines);
            var rowStart = ResolveLine(gr, s.GridRowLines);
            var span = Math.Min(ResolveSpan(gc, colStart, s.GridColumnLines), nCols);
            var rowSpan = Math.Max(1, ResolveSpan(gr, rowStart, s.GridRowLines));

            int r, c;
            if (colStart is { } startLine)
            {
                c = Math.Clamp(startLine - 1, 0, nCols - span);
                r = rowStart is { } rowLine ? rowLine - 1 : cursorRow;
                while (!Free(r, rowSpan, c, span)) r++;
            }
            else
            {
                r = cursorRow; c = cursorCol;
                while (!Free(r, rowSpan, c, span)) { c++; if (c + span > nCols) { c = 0; r++; } }
            }

            Occupy(r, rowSpan, c, span);
            placedRow[i] = r; placedCol[i] = c; placedSpan[i] = span; placedRowSpan[i] = rowSpan;
            cursorRow = r; cursorCol = c + span;
            if (cursorCol >= nCols) { cursorCol = 0; cursorRow = r + 1; }
        }

        var nRows = occupied.Count;

        // --- size items to their cell width, measure natural heights per (single) row ---
        var rowHeights = new float[Math.Max(1, nRows)];
        var natural = new float[items.Count];
        for (var i = 0; i < items.Count; i++)
        {
            var item = items[i];
            var cellW = SpanWidth(colWidths, colGap, placedCol[i], placedSpan[i]);
            // What occupies the cell is the item's MARGIN box. Sizing the row from the border box
            // alone made a row exactly as short as its items' vertical margins, and the margin was
            // still applied to the item's position — so the last row of a grid overflowed the
            // container by that much and ate the padding below it. In the colour picker the neutral
            // ramp's 9px top margin left 1px of a 10px pad under the greys.
            //
            // Margins are resolved BY the layout below, so they can only be read after it — the
            // same order the flex path takes. A horizontal margin then narrows the box it was
            // measured in, which is worth a second pass, but only for the items that have one.
            //
            // The padding and border come from the STYLE, not from item.HorizontalInsets: those are
            // filled in by LayoutNode, so before the item's first layout they read 0. A button then
            // measured 44px wider than its cell, its label fit on one line, and the row was sized
            // for one line while the label wrapped to two — until a later layout happened to read
            // the previous pass's insets and corrected it.
            var insetsX = item.Style.Padding.Left.Resolve(contentW) + item.Style.Padding.Right.Resolve(contentW)
                          + item.Style.BorderLeft + item.Style.BorderRight;
            var h = LayoutNode(item, contentW, contentH, MathF.Max(0, cellW - insetsX)).H;
            var marginsX = item.MarginLeft + item.MarginRight;
            if (marginsX > 0.01f)
                h = LayoutNode(item, contentW, contentH, MathF.Max(0, cellW - marginsX - item.HorizontalInsets)).H;
            natural[i] = h + item.MarginTop + item.MarginBottom;
            if (placedRowSpan[i] == 1)
                rowHeights[placedRow[i]] = MathF.Max(rowHeights[placedRow[i]], natural[i]);
        }

        // Explicit row tracks / grid-auto-rows override content heights.
        var rowTemplates = s.GridTemplateRows;
        if (s.GridRepeatRows is { } repR)
            rowTemplates = MaterialiseAutoRepeat(repR, rowTemplates, contentH, rowGap, items.Count);
        for (var r = 0; r < nRows; r++)
        {
            if (rowTemplates is { } rows && r < rows.Count && rows[r].Kind != TrackKind.Fraction)
                rowHeights[r] = ResolveTrack(rows[r], contentH);
            else if (s.GridAutoRows is { } auto && auto.Kind != TrackKind.Fraction)
                rowHeights[r] = ResolveTrack(auto, contentH);
        }

        // Row-spanning items: grow their last row if the span can't contain them.
        for (var i = 0; i < items.Count; i++)
        {
            if (placedRowSpan[i] == 1) continue;
            var have = SpanHeight(rowHeights, rowGap, placedRow[i], placedRowSpan[i]);
            var lastRow = placedRow[i] + placedRowSpan[i] - 1;
            if (natural[i] > have) rowHeights[lastRow] += natural[i] - have;
        }

        var rowY = new float[Math.Max(1, nRows)];
        acc = 0f;
        for (var r = 0; r < nRows; r++) { rowY[r] = acc; acc += rowHeights[r] + rowGap; }

        // --- position each item within its cell (align-items / justify-items) ---
        var insetL = node.ContentLeftInset;
        var insetT = node.ContentTopInset;
        for (var i = 0; i < items.Count; i++)
        {
            var item = items[i];
            var cellW = SpanWidth(colWidths, colGap, placedCol[i], placedSpan[i]);
            var cellH = SpanHeight(rowHeights, rowGap, placedRow[i], placedRowSpan[i]);

            var stretchX = s.JustifyItems == AlignItems.Stretch;
            var stretchY = s.AlignItems == AlignItems.Stretch;
            var marginsX = item.MarginLeft + item.MarginRight;
            var marginsY = item.MarginTop + item.MarginBottom;
            // A stretched item fills what is left of the cell AFTER its margins, and an aligned one
            // is positioned by its margin box — the same box the row was sized from above.
            var forceW = stretchX ? cellW - marginsX - item.HorizontalInsets : (float?)null;
            var forceH = stretchY ? cellH - marginsY - item.VerticalInsets : (float?)null;
            var size = LayoutNode(item, contentW, contentH,
                forceW is { } fw ? MathF.Max(0, fw) : null, forceH is { } fh ? MathF.Max(0, fh) : null);

            var offX = AlignOffset(s.JustifyItems, cellW - size.W - marginsX);
            var offY = AlignOffset(s.AlignItems, cellH - size.H - marginsY);
            item.X = insetL + colX[placedCol[i]] + offX + item.MarginLeft;
            item.Y = insetT + rowY[placedRow[i]] + offY + item.MarginTop;
        }

        var total = 0f;
        for (var r = 0; r < nRows; r++) total += rowHeights[r];
        total += rowGap * MathF.Max(0, nRows - 1);
        return total;
    }

    // Resolve a placement's start line: a named line (via the container's line-name map) else the
    // numeric start (both 1-based).
    private static int? ResolveLine(GridPlacement p, Dictionary<string, int>? names)
        => p.StartName is { } n && names is not null && names.TryGetValue(n, out var li) ? li : p.Start;

    // Resolve a placement's span: from a named end line (end − start) when both resolve, else the span.
    private static int ResolveSpan(GridPlacement p, int? start, Dictionary<string, int>? names)
    {
        if (p.EndName is { } en && names is not null && names.TryGetValue(en, out var el) && start is { } st)
            return Math.Max(1, el - st);
        return p.Span;
    }

    /// <summary>Expand a template's <c>repeat(auto-fill|auto-fit, …)</c> into real tracks: the
    /// largest repetition count whose MINIMUM widths (the minmax() floor, fixed sizes, resolved
    /// percentages) fit the container, always at least one — so the tracks then share space via
    /// their maxima (the usual <c>1fr</c>) exactly like an explicit template. auto-fit additionally
    /// collapses repetitions beyond the item count, so leftover space goes to occupied tracks
    /// instead of to empty columns (approximate: items are counted, not placed — explicit
    /// placements and spans are rare inside an auto grid).</summary>
    private static List<TrackSize> MaterialiseAutoRepeat(GridAutoRepeat rep, List<TrackSize>? fixedTracks,
        float available, float gap, int itemCount)
    {
        fixedTracks ??= new List<TrackSize>();
        float MinOf(TrackSize t) => t.Kind switch
        {
            TrackKind.Px => t.Value,
            TrackKind.Percent => t.Value / 100f * available,
            _ => t.MinPx, // fr/auto: the minmax() floor (0 = no measurable minimum)
        };

        float fixedMin = 0, patternMin = 0;
        foreach (var t in fixedTracks) fixedMin += MinOf(t);
        foreach (var t in rep.Pattern) patternMin += MinOf(t);

        // A pattern with no measurable floor (bare 1fr/auto — which CSS forbids in an auto repeat
        // anyway) implies no count; one repetition is the honest answer. Otherwise: the largest N
        // with fixedMin + N·patternMin + gap·(tracks − 1) ≤ available. Iterated rather than solved
        // in closed form — the gap term's −1 breeds off-by-ones, and N is tiny.
        var count = 1;
        if (patternMin > 0)
            while (count < 1000)
            {
                var n = count + 1;
                var totalTracks = fixedTracks.Count + n * rep.Pattern.Count;
                if (fixedMin + n * patternMin + gap * Math.Max(0, totalTracks - 1) > available + 0.5f) break;
                count = n;
            }

        if (rep.Fit) count = Math.Clamp(itemCount, 1, count);

        var outTracks = new List<TrackSize>(fixedTracks.Count + count * rep.Pattern.Count);
        for (var i = 0; i < rep.InsertAt && i < fixedTracks.Count; i++) outTracks.Add(fixedTracks[i]);
        for (var r = 0; r < count; r++) outTracks.AddRange(rep.Pattern);
        for (var i = rep.InsertAt; i < fixedTracks.Count; i++) outTracks.Add(fixedTracks[i]);
        return outTracks;
    }

    private static float[] ResolveTracks(List<TrackSize> tracks, float available, float gap)
    {
        var n = tracks.Count;
        var widths = new float[n];
        var innerAvail = available - gap * MathF.Max(0, n - 1);

        float fixedSum = 0, frSum = 0;
        foreach (var t in tracks)
        {
            switch (t.Kind)
            {
                case TrackKind.Px: fixedSum += t.Value; break;
                case TrackKind.Percent: fixedSum += t.Value / 100f * available; break;
                default: frSum += t.Kind == TrackKind.Fraction ? t.Value : 1f; break; // auto ≈ 1fr (M-grid)
            }
        }
        var frUnit = frSum > 0 ? MathF.Max(0, innerAvail - fixedSum) / frSum : 0f;

        for (var i = 0; i < n; i++)
        {
            var t = tracks[i];
            widths[i] = t.Kind switch
            {
                TrackKind.Px => t.Value,
                TrackKind.Percent => t.Value / 100f * available,
                TrackKind.Fraction => MathF.Max(t.Value * frUnit, t.MinPx), // minmax floor
                _ => MathF.Max(frUnit, t.MinPx), // auto
            };
        }
        return widths;
    }

    private static float ResolveTrack(TrackSize t, float basis) => t.Kind switch
    {
        TrackKind.Px => t.Value,
        TrackKind.Percent => t.Value / 100f * basis,
        _ => t.Value,
    };

    private static float SpanWidth(float[] colWidths, float gap, int col, int span)
    {
        float w = 0;
        for (var c = col; c < col + span && c < colWidths.Length; c++) w += colWidths[c];
        return w + gap * MathF.Max(0, span - 1);
    }

    private static float SpanHeight(float[] rowHeights, float gap, int row, int span)
    {
        float h = 0;
        for (var r = row; r < row + span && r < rowHeights.Length; r++) h += rowHeights[r];
        return h + gap * MathF.Max(0, span - 1);
    }

    private static float AlignOffset(AlignItems align, float free) => align switch
    {
        AlignItems.Center => free / 2f,
        AlignItems.FlexEnd => free,
        _ => 0f, // FlexStart / Stretch
    };

    private static (float start, float between) Justify(JustifyContent j, float leftover, float gap, int n)
    {
        switch (j)
        {
            case JustifyContent.Center: return (leftover / 2f, gap);
            case JustifyContent.FlexEnd: return (leftover, gap);
            case JustifyContent.SpaceBetween: return (0, gap + (n > 1 ? leftover / (n - 1) : 0));
            case JustifyContent.SpaceAround: { var u = leftover / n; return (u / 2f, gap + u); }
            case JustifyContent.SpaceEvenly: { var u = leftover / (n + 1); return (u, gap + u); }
            default: return (0, gap); // FlexStart
        }
    }

    // ---- text ----------------------------------------------------------------
    private Size LayoutText(RenderNode node, float maxWidth)
    {
        var s = node.Style;
        var lh = FontService.LineHeightPx(s);
        var text = node.Text ?? "";

        // Reuse the wrapped lines when nothing that affects them changed (the common case each frame during
        // an animation that isn't resizing this text) — skips the split/measure/TextLine allocations.
        var key = new TextLayoutKey(text, maxWidth, s.FontSize, s.FontWeight, s.FontFamily, lh, s.WhiteSpace, s.FontStyle,
            s.WordBreakAll, s.OverflowWrapBreak);
        if (node.Lines is not null && node.TextKey == key) return new Size(node.TextW, node.TextH);

        var lines = new List<TextLine>();

        // white-space:nowrap — one line, no wrapping (it overflows and is clipped by the field). Report
        // a width clamped to the box so the container doesn't grow unbounded; the line keeps its true
        // width for caret/selection/horizontal-scroll.
        if (s.WhiteSpace == WhiteSpaceMode.NoWrap)
        {
            var full = text.Length == 0 ? 0 : _fonts.MeasureText(s, text);
            node.Lines = [new TextLine { Text = text, X = 0, Y = 0, Width = full, Height = lh }];
            node.TextKey = key; node.TextW = MathF.Min(full, maxWidth); node.TextH = lh;
            return new Size(node.TextW, node.TextH);
        }

        var sb = new StringBuilder();
        var lineW = 0f;
        var spaceW = _fonts.MeasureText(s, " ");
        var longest = 0f;

        void Flush()
        {
            var t = sb.ToString();
            var w = t.Length == 0 ? 0 : _fonts.MeasureText(s, t);
            lines.Add(new TextLine { Text = t, X = 0, Y = lines.Count * lh, Width = w, Height = lh });
            longest = MathF.Max(longest, w);
            sb.Clear();
            lineW = 0;
        }

        // Mid-token breaking (issue #59): break-all fills every line before wrapping; break-word
        // (overflow-wrap) is the emergency break for a token wider than the whole line — a 62-char
        // address in a 260px box. Both guarantee at least one code point per line, so a sliver-thin
        // container cannot loop forever. Without either, a too-wide token overflows its own line,
        // exactly as before.
        var breakAll = s.WordBreakAll;
        var breakWord = breakAll || s.OverflowWrapBreak;

        // Greedy word wrap over a run whose spaces are collapsed (normal text, and pre-line's
        // segments — those were space-collapsed at build time).
        void WrapCollapsed(string run)
        {
            foreach (var word in run.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                var rest = word;
                while (rest.Length > 0)
                {
                    var ww = _fonts.MeasureText(s, rest);
                    var joinW = sb.Length > 0 ? spaceW : 0f;
                    if (lineW + joinW + ww <= maxWidth || (sb.Length == 0 && ww <= maxWidth))
                    {
                        if (sb.Length > 0) { sb.Append(' '); lineW += spaceW; }
                        sb.Append(rest);
                        lineW += ww;
                        break;
                    }

                    // Doesn't fit. break-all: pack the remainder of THIS line with the token's head
                    // before wrapping — that is the property's whole point versus break-word.
                    if (breakAll)
                    {
                        var head = LongestFittingPrefix(s, rest, maxWidth - lineW - joinW);
                        if (head == 0 && sb.Length == 0) head = NextCodePoint(rest);
                        if (head > 0)
                        {
                            if (sb.Length > 0) sb.Append(' ');
                            sb.Append(rest.AsSpan(0, head));
                            rest = rest[head..];
                        }
                        Flush();
                        continue;
                    }

                    if (sb.Length > 0) { Flush(); continue; }   // normal wrap: the token starts the next line

                    // Alone on its line and still too wide.
                    if (!breakWord) { sb.Append(rest); lineW += ww; break; }   // overflow, the old behaviour
                    var h = LongestFittingPrefix(s, rest, maxWidth);
                    if (h == 0) h = NextCodePoint(rest);
                    sb.Append(rest.AsSpan(0, h));
                    Flush();
                    rest = rest[h..];
                }
            }
        }

        // pre-wrap: spaces are CONTENT. Tokenise a segment into runs of spaces and words; break
        // only before a word; a space run that overflows the line hangs off its end, as CSS says.
        // Leading spaces start the line — that is a code block's indentation surviving the wrap.
        void WrapPreserving(string seg)
        {
            var i = 0;
            while (i < seg.Length)
            {
                var isSpace = seg[i] == ' ';
                var j = i;
                while (j < seg.Length && (seg[j] == ' ') == isSpace) j++;
                var tok = seg[i..j];
                i = j;
                var w = _fonts.MeasureText(s, tok);
                if (isSpace)
                {
                    sb.Append(tok);
                    lineW += w;
                    continue;
                }
                if (sb.Length > 0 && lineW + w > maxWidth) Flush();
                if (breakWord && sb.Length == 0 && w > maxWidth)
                {
                    // The #59 emergency break, inside a preserved segment: a token wider than the
                    // whole line splits at the last fitting code point.
                    var rest = tok;
                    while (_fonts.MeasureText(s, rest) > maxWidth)
                    {
                        var h = LongestFittingPrefix(s, rest, maxWidth);
                        if (h == 0) h = NextCodePoint(rest);
                        sb.Append(rest.AsSpan(0, h));
                        Flush();
                        rest = rest[h..];
                        if (rest.Length == 0) break;
                    }
                    if (rest.Length > 0) { sb.Append(rest); lineW += _fonts.MeasureText(s, rest); }
                    continue;
                }
                sb.Append(tok);
                lineW += w;
            }
        }

        // white-space pre / pre-wrap / pre-line (#69): the text arrives with its newlines intact
        // (BuildChildren normalises per mode), and every '\n' is a HARD break — including the empty
        // segment between two of them, which is a blank line at full line height. pre never wraps
        // (code); pre-wrap wraps long segments with spaces kept verbatim; pre-line's segments wrap
        // like ordinary text.
        if (s.WhiteSpace is WhiteSpaceMode.Pre or WhiteSpaceMode.PreWrap or WhiteSpaceMode.PreLine)
        {
            foreach (var seg in text.Split('\n'))
            {
                if (s.WhiteSpace == WhiteSpaceMode.Pre)
                {
                    sb.Append(seg);
                    lineW += seg.Length == 0 ? 0 : _fonts.MeasureText(s, seg);
                }
                else if (s.WhiteSpace == WhiteSpaceMode.PreWrap) WrapPreserving(seg);
                else WrapCollapsed(seg);
                Flush();                                    // the hard break itself
            }
            node.Lines = lines;
            node.TextKey = key;
            // pre can overflow sideways (it never wraps): report a width clamped to the box, like
            // nowrap does, so the container does not grow unbounded.
            node.TextW = s.WhiteSpace == WhiteSpaceMode.Pre ? MathF.Min(longest, maxWidth) : maxWidth;
            node.TextH = lines.Count * lh;
            return new Size(node.TextW, node.TextH);
        }

        WrapCollapsed(text);
        if (sb.Length > 0 || lines.Count == 0) Flush();   // the open line; empty text still gets one

        node.Lines = lines;
        node.TextKey = key; node.TextW = maxWidth; node.TextH = lines.Count * lh;
        return new Size(node.TextW, node.TextH);
    }

    private static readonly char[] SpaceOrNewline = [' ', '\n'];

    /// <summary>Longest prefix of <paramref name="token"/> that fits <paramref name="avail"/>,
    /// never splitting a surrogate pair; 0 when not even the first code point fits. Each candidate
    /// is measured as a whole prefix, so kerning/shaping see the real run. Linear with an early
    /// exit — prefix widths grow monotonically, and only overlong tokens ever pay this.</summary>
    private int LongestFittingPrefix(ComputedStyle s, string token, float avail)
    {
        var best = 0;
        for (var i = 1; i <= token.Length; i++)
        {
            if (i < token.Length && char.IsLowSurrogate(token[i])) continue;   // inside a pair: not a cut
            if (_fonts.MeasureText(s, token[..i]) > avail) break;
            best = i;
        }
        return best;
    }

    // The forced-progress unit: one code point, which is two chars when a surrogate pair leads.
    private static int NextCodePoint(string t) => t.Length > 1 && char.IsHighSurrogate(t[0]) ? 2 : 1;

    // ---- intrinsic sizing ----------------------------------------------------
    /// <summary>Preferred (max-content) border-box width: the width the node wants if
    /// nothing forces it to wrap. Used to shrink-to-fit auto-width flex items.</summary>
    private float MaxContentWidth(RenderNode node)
    {
        var s = node.Style;
        if (node.IsText)
        {
            var t = node.Text ?? "";
            // Preserved white-space keeps '\n' in the text: max-content is the LONGEST LINE, not
            // the whole string shaped as one run (which would hand the shaper literal newlines).
            if (t.Contains('\n'))
            {
                float mx = 0;
                foreach (var seg in t.Split('\n')) mx = MathF.Max(mx, seg.Length == 0 ? 0 : _fonts.MeasureText(s, seg));
                return mx;
            }
            return _fonts.MeasureText(s, t);
        }

        float baseW;
        if (s.Width.Unit == LengthUnit.Px)
            // Under border-box the declared value already contains the frame; adding it again
            // would make an intrinsic measurement wider than the box it describes.
            baseW = s.BorderBox ? MathF.Max(s.Width.Value, PadBorderX(s)) : s.Width.Value + PadBorderX(s);
        else
        {
            // Iterate the in-flow children directly — MaxContentWidth recurses the whole subtree and runs
            // per auto-width item, so materialising a filtered list at each node was the layout pass's
            // dominant allocation.
            float inner = 0;
            if (s.IsFlexContainer && s.MainIsHorizontal)
            {
                var first = true;
                foreach (var c in node.Children)
                {
                    if (!IsInFlow(c)) continue;
                    if (!first) inner += s.ColumnGap;
                    inner += MaxContentWidth(c) + MarginX(c.Style);
                    first = false;
                }
            }
            else
            {
                foreach (var c in node.Children)
                    if (IsInFlow(c)) inner = MathF.Max(inner, MaxContentWidth(c) + MarginX(c.Style));
            }
            baseW = PadBorderX(s) + inner;
        }

        // Respect the node's own min/max-width (content-box floors/ceilings) so an auto-width control
        // that only sets min-width (e.g. a picker trigger) reports its true footprint to flex/intrinsic
        // sizing — otherwise it under-reports and the next flex item overlaps it.
        //
        // Px only. There is no containing block here, so a percentage has nothing to resolve against —
        // and resolving it against 0 does not mean "unconstrained", it means max-width:0. That is what
        // flattened the pagination strip into a vertical column: max-width:100% reported a max-content
        // width of 0, so the row handed it 0px and every page slot wrapped onto its own line. A
        // percentage max-width cannot constrain max-content anyway (CSS agrees); the real clamp happens
        // in LayoutNode, which does know the containing block.
        if (s.MinWidth.Unit == LengthUnit.Px) baseW = MathF.Max(baseW, s.MinWidth.Value + PadBorderX(s));
        if (s.MaxWidth.Unit == LengthUnit.Px) baseW = MathF.Min(baseW, s.MaxWidth.Value + PadBorderX(s));
        return baseW;
    }

    // A split pane's divider drag overrides a panel's flex-grow (its share of the container).
    private static float GrowOf(RenderNode n) => n.SplitGrow ?? n.Style.FlexGrow;

    private static bool IsInFlow(RenderNode c) =>
        c.Style.Display != DisplayType.None && c.Style.Position is not (PositionType.Absolute or PositionType.Fixed);

    private static bool AllInFlow(List<RenderNode> kids)
    {
        foreach (var c in kids) if (!IsInFlow(c)) return false;
        return true;
    }
    private static List<RenderNode> Filtered(List<RenderNode> kids)
    {
        var outp = new List<RenderNode>(kids.Count);
        foreach (var c in kids) if (IsInFlow(c)) outp.Add(c);
        return outp;
    }

    private static List<RenderNode> InFlowChildren(RenderNode node) =>
        node.Children.Where(IsInFlow).ToList();

    // Out-of-flow children (display:none, position:absolute *and* fixed) don't take a slot in the flex
    // line — matching IsInFlow and block layout. A fixed popup (menu/tooltip/context menu) is sized and
    // placed by LayoutFixedNodes, so counting it here only reserved a phantom slot that shoved its
    // siblings (e.g. centred text jumping aside when a context menu opened over its region). Reuse the
    // child list when nothing is skipped.
    private static List<RenderNode> FlexItems(List<RenderNode> kids)
    {
        var skip = false;
        foreach (var c in kids) if (!IsInFlow(c)) { skip = true; break; }
        if (!skip) return kids;
        var outp = new List<RenderNode>(kids.Count);
        foreach (var c in kids) if (IsInFlow(c)) outp.Add(c);
        return outp;
    }

    private static float PadBorderX(ComputedStyle s) =>
        s.Padding.Left.Resolve(0) + s.Padding.Right.Resolve(0) + s.BorderLeft + s.BorderRight;

    private static float PadBorderY(ComputedStyle s) =>
        s.Padding.Top.Resolve(0) + s.Padding.Bottom.Resolve(0) + s.BorderTop + s.BorderBottom;

    private static float MarginX(ComputedStyle s) => s.Margin.Left.Resolve(0) + s.Margin.Right.Resolve(0);

    // ---- auto margins --------------------------------------------------------
    // `margin: auto` means "take a share of whatever is left over", and it is the idiomatic way to
    // centre a box — `margin-left:auto; margin-right:auto` on a block, or on a single flex item
    // that should sit apart from its siblings. Length.Auto resolves to 0 like any other unresolved
    // length, so without these it silently did nothing and boxes sat flush against their container
    // (#76).

    /// <summary>How many of an item's MAIN-axis margins are auto (0, 1 or 2).</summary>
    private static int MainAutoMargins(RenderNode item, bool horizontal)
    {
        var m = item.Style.Margin;
        var (lead, tail) = horizontal ? (m.Left, m.Right) : (m.Top, m.Bottom);
        return (lead.IsAuto ? 1 : 0) + (tail.IsAuto ? 1 : 0);
    }

    /// <summary>The horizontal offset auto margins give a block-level child: both auto centres it
    /// in the containing block, a lone `margin-left:auto` pushes it to the right edge. A lone
    /// `margin-right:auto` is the default already (flush left), so it adds nothing. Negative free
    /// space is ignored — an overflowing box stays at the start rather than being pulled backwards.</summary>
    private static float BlockAutoOffset(RenderNode child, float contentW)
    {
        var m = child.Style.Margin;
        if (!m.Left.IsAuto) return 0f;
        var free = contentW - child.Width - child.MarginLeft - child.MarginRight;
        if (free <= 0) return 0f;
        return m.Right.IsAuto ? free / 2f : free;
    }

    // ---- box-sizing ----------------------------------------------------------
    // The engine lays out in CONTENT boxes: node.Width is contentW + HorizontalInsets. A declared
    // length therefore has to be read differently depending on box-sizing — under border-box it
    // already includes the frame, so the frame comes back out of it. Floored at zero, because a
    // width smaller than its own padding cannot make a negative content box; CSS clamps it and the
    // border box ends up exactly the frame.
    private static float ContentW(ComputedStyle s, Length len, float basis) =>
        s.BorderBox ? MathF.Max(0, len.Resolve(basis) - PadBorderX(s)) : len.Resolve(basis);

    private static float ContentH(ComputedStyle s, Length len, float basis) =>
        s.BorderBox ? MathF.Max(0, len.Resolve(basis) - PadBorderY(s)) : len.Resolve(basis);

    // ---- clamps --------------------------------------------------------------
    // min/max follow box-sizing too: under border-box a `max-width:200px` caps the BORDER box, so
    // it has to be compared against a content width with the frame already removed.
    private static float ClampW(ComputedStyle s, float v, float cb)
    {
        if (s.MinWidth.IsDefinite) v = MathF.Max(v, ContentW(s, s.MinWidth, cb));
        if (s.MaxWidth.IsDefinite) v = MathF.Min(v, ContentW(s, s.MaxWidth, cb));
        return MathF.Max(0, v);
    }

    private static float ClampH(ComputedStyle s, float v, float cb)
    {
        if (s.MinHeight.IsDefinite) v = MathF.Max(v, ContentH(s, s.MinHeight, cb));
        if (s.MaxHeight.IsDefinite) v = MathF.Min(v, ContentH(s, s.MaxHeight, cb));
        return MathF.Max(0, v);
    }
}
