namespace CupriFace.Hosting;

/// <summary>
/// Holds a window's newest pointer move until something needs it, so a run of moves that arrived
/// between two frames reaches the document as ONE move to where the pointer ended up (see
/// <see cref="CupriApp.CoalescePointerMoves"/>).
///
/// <para>Every pointer move costs a hit test, often a restyle (hover), and on a slider or a table
/// column being dragged a full rebuild — and a window can be handed several of them between two
/// frames, all of which are drawn as one. Only the last position is ever seen.</para>
///
/// <para>The rule that keeps this invisible is ORDER: a move is only ever held back past other
/// moves. The window calls <see cref="Flush"/> before it delivers anything else — a press, a
/// release, a wheel notch, a key, a drop, focus leaving — and before it draws, so nothing ever
/// sees the pointer anywhere it would not have been had every move been delivered.</para>
///
/// <para>Compiled into the desktop host AND the tests as source (DesktopHosting.props), like
/// <see cref="DocumentInput"/>. NOT thread-safe: the window's event thread only.</para>
/// </summary>
internal sealed class PointerMoveCoalescer(Action<float, float> deliver)
{
    private float _x, _y;
    private bool _pending;

    /// <summary>Off, every move is delivered as it arrives, as it always was.</summary>
    public bool Enabled { get; set; }

    /// <summary>Moves held back and never delivered, because a later one replaced them — the
    /// count a host's loop diagnostics report.</summary>
    public long Coalesced { get; private set; }

    /// <summary>A move from the platform: delivered now, or held as the newest.</summary>
    public void Move(float x, float y)
    {
        if (!Enabled) { deliver(x, y); return; }
        if (_pending) Coalesced++;
        _x = x; _y = y;
        _pending = true;
    }

    /// <summary>Deliver the held move, if there is one. Call before delivering any other input and
    /// before drawing.</summary>
    public void Flush()
    {
        if (!_pending) return;
        _pending = false;
        deliver(_x, _y);
    }
}
