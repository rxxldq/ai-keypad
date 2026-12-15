namespace AiKeypad;

// The place the user put the panel, in screen pixels. Fit only borrows space from it (an expanded panel
// moves up when it would not fit) and never writes the borrowed place back; only the user or another program moving
// the window changes the anchor. What is saved to position.json is the anchor.
internal sealed class PanelAnchor
{
    private (int Left, int Top)? _anchor, _applied;
    internal bool IsSet => _anchor is not null;
    internal int Left => _anchor!.Value.Left;
    internal int Top => _anchor!.Value.Top;
    // The place read from the saved file, or any other deliberate choice.
    internal void Place(int left, int top) => _anchor = (left, top);
    // The window's bounds as Windows reports them. A bound that is not the one Fit set last was a move by the user or
    // another program, and becomes the anchor. A minimized window reports an iconic rectangle, which is not a move.
    internal bool Observe(PixelRect actual)
    {
        if (_anchor is null || _applied is null || actual.IsIconic || (actual.Left, actual.Top) == _applied) return false;
        _anchor = _applied = (actual.Left, actual.Top); return true;
    }
    // Where the window belongs for this size and work area. With settle (the end of a drag) the anchor takes
    // the clamped place, so a window dragged off the screen stays where it was pushed back to.
    internal (int Left, int Top) Resolve(int width, int height, PixelRect work, bool settle = false)
    {
        var anchor = _anchor!.Value;
        var left = (int)Math.Clamp(anchor.Left, work.Left, Math.Max(work.Left, work.Right - width));
        var top = (int)Math.Max(work.Top, Math.Min(anchor.Top, work.Bottom - height));
        if (settle) _anchor = (left, top);
        return (left, top);
    }
    // Records what Fit actually placed, so that its own move is not mistaken for the user's.
    internal void Applied(PixelRect actual) { if (!actual.IsIconic) _applied = (actual.Left, actual.Top); }
    internal PixelRect ForSave(PixelRect bounds) => bounds with { Left = Left, Top = Top };
    // After a screen change: an anchor that is on no screen any more goes back by the same rule as at start-up.
    internal bool Recover(IReadOnlyList<MonitorArea> monitors)
    {
        if (_anchor is not { } a || monitors.Count == 0) return false;
        var restored = PositionStore.Restore(a.Left, a.Top, monitors);
        if ((restored.Left, restored.Top) == a) return false;
        _anchor = (restored.Left, restored.Top); return true;
    }
}
