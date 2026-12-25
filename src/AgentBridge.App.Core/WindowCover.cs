namespace AgentBridge.App.Core;

// Whether the window can be seen (#7700): the one signal the app's jobs run on. Shown (not hidden in the tray),
// not minimised, not cloaked (on another virtual desktop) and not wholly under other windows. A doubt counts as
// seen: a window wrongly taken for covered would leave stale text in front of someone.
public static class WindowCover
{
    // Past this many pieces left uncovered the window is taken as seen rather than worked out further.
    const int MostPieces = 256;

    // Cloaked and covered count only while watched, every window event hooked: else nothing would say when they
    // end, and a window taken for unseen would never be updated again.
    public static bool OnScreen(bool visible, bool minimised, bool watched, bool cloaked, bool covered) =>
        visible && !minimised && (!watched || (!cloaked && !covered));

    // Wholly under the windows above it: nothing of it is left once each one's rectangle is taken away.
    public static bool Covered(PixelRect window, IEnumerable<PixelRect> above)
    {
        if (window.Width <= 0 || window.Height <= 0) { return false; }
        var left = new List<PixelRect> { window };
        foreach (var a in above)
        {
            if (a.Width <= 0 || a.Height <= 0) { continue; }
            var next = new List<PixelRect>(left.Count);
            foreach (var r in left) { Subtract(r, a, next); }
            left = next;
            if (left.Count == 0) { return true; }
            if (left.Count > MostPieces) { return false; }
        }
        return false;
    }

    // What of r is outside a: the bands above and below it, and the pieces either side between them.
    static void Subtract(PixelRect r, PixelRect a, List<PixelRect> into)
    {
        if (r.Overlap(a) == 0) { into.Add(r); return; }
        var top = Math.Max(r.Y, a.Y);
        var bottom = Math.Min(r.Bottom, a.Bottom);
        if (a.Y > r.Y) { into.Add(new PixelRect(r.X, r.Y, r.Width, a.Y - r.Y)); }
        if (a.Bottom < r.Bottom) { into.Add(new PixelRect(r.X, a.Bottom, r.Width, r.Bottom - a.Bottom)); }
        if (a.X > r.X) { into.Add(new PixelRect(r.X, top, a.X - r.X, bottom - top)); }
        if (a.Right < r.Right) { into.Add(new PixelRect(a.Right, top, r.Right - a.Right, bottom - top)); }
    }
}
