using System.Runtime.InteropServices;
using AgentBridge.App.Core;

namespace AgentBridge.App;

// Tells the window when it is cloaked or wholly covered by other windows (#7700), from the shell's window
// events: no timer. It works this out again as the foreground changes, a window is shown, hidden, minimised,
// restored, moved or sized, or a window is cloaked; while covered, also as any window moves, so the window
// counts as seen again as soon as it is uncovered.
internal sealed unsafe partial class OnScreenWatch : IDisposable
{
    const uint SystemForeground = 0x0003, SystemMoveSizeEnd = 0x000B, SystemMinimizeStart = 0x0016, SystemMinimizeEnd = 0x0017;
    const uint ObjectDestroy = 0x8001, ObjectHide = 0x8003, ObjectReorder = 0x8004, ObjectLocationChange = 0x800B, ObjectCloaked = 0x8017, ObjectUncloaked = 0x8018;
    const int ObjIdWindow = 0, GwHwndPrev = 3, GwlExStyle = -20, DwmwaExtendedFrameBounds = 9, DwmwaCloaked = 14;
    // A no-redirection window may draw nothing over much of its bounds, so it is not surely solid.
    const long WsExTransparent = 0x20, WsExLayered = 0x80000, WsExNoRedirectionBitmap = 0x200000;
    // A desktop holds a few hundred windows; past this many above it, the window is taken as seen.
    const int MostAbove = 1024;

    static OnScreenWatch? current;
    readonly nint hwnd;
    readonly uint pid = (uint)Environment.ProcessId;
    readonly List<nint> hooks = [];
    // Hooked only while covered: any window moving or reordering may uncover it.
    nint moves, reorders;

    // Every one of its events hooked: only then is it told of each change, and Cloaked or Covered ever set.
    public bool Watched { get; }
    public bool Cloaked { get; private set; }
    public bool Covered { get; private set; }
    // Cloaked or covered changed; raised on the UI thread, which hooked the events.
    public event Action? Changed;

    public OnScreenWatch(nint hwnd)
    {
        this.hwnd = hwnd;
        current = this;
        Hook(SystemForeground, SystemForeground);
        Hook(SystemMoveSizeEnd, SystemMoveSizeEnd);
        Hook(SystemMinimizeStart, SystemMinimizeEnd);
        Hook(ObjectDestroy, ObjectHide);
        Hook(ObjectCloaked, ObjectUncloaked);
        Watched = hooks.Count == 5;
        Refresh();
    }

    // Worked out again, quietly: for the window's own shown, hidden, minimised or restored.
    public void Refresh()
    {
        // Unwatched, nothing would say it was uncloaked or uncovered: it counts as seen.
        var shown = Watched && IsWindowVisible(hwnd) && !IsIconic(hwnd);
        var cloaked = shown && IsCloaked(hwnd);
        var covered = shown && !cloaked && IsCovered();
        Cloaked = cloaked;
        if (covered == Covered) { return; }
        Covered = covered;
        if (covered && moves == 0)
        {
            moves = SetWinEventHook(ObjectLocationChange, ObjectLocationChange, 0, &OnEvent, 0, 0, 0);
            reorders = SetWinEventHook(ObjectReorder, ObjectReorder, 0, &OnEvent, 0, 0, 0);
            // Nothing would say it was uncovered, nor that it was uncovered before these went in: it counts as seen.
            if (moves == 0 || reorders == 0 || !IsCovered()) { Covered = false; Unwatch(); }
        }
        else if (!covered) { Unwatch(); }
    }

    public void Dispose()
    {
        foreach (var h in hooks) { UnhookWinEvent(h); }
        hooks.Clear();
        Unwatch();
        if (current == this) { current = null; }
    }

    void Unwatch()
    {
        if (moves != 0) { UnhookWinEvent(moves); moves = 0; }
        if (reorders != 0) { UnhookWinEvent(reorders); reorders = 0; }
    }

    void Hook(uint min, uint max)
    {
        if (SetWinEventHook(min, max, 0, &OnEvent, 0, 0, 0) is var h and not 0) { hooks.Add(h); }
    }

    [UnmanagedCallersOnly]
    static void OnEvent(nint hook, uint evt, nint hwnd, int idObject, int idChild, uint thread, uint time)
    {
        if (current is not { } self || idObject != ObjIdWindow || idChild != 0) { return; }
        // While covered, a window going may uncover it, and one gone has no ancestors left to ask after; otherwise
        // only top-level windows, and the desktop's order, place what covers it, not controls within them.
        var uncovers = self.Covered && evt is ObjectDestroy or ObjectHide;
        var topLevel = hwnd != 0 && (hwnd == GetDesktopWindow() || GetAncestor(hwnd, 2) == hwnd);
        if (!uncovers && !topLevel) { return; }
        UiCallbacks.Guard.Run(() =>
        {
            var (cloaked, covered) = (self.Cloaked, self.Covered);
            self.Refresh();
            if (cloaked != self.Cloaked || covered != self.Covered) { self.Changed?.Invoke(); }
        });
    }

    // Each window above this one that is drawn and solid, not one of the app's own (a flyout or a dialog).
    bool IsCovered()
    {
        if (!Bounds(hwnd, out var ours)) { return false; }
        var above = new List<PixelRect>();
        var h = hwnd;
        for (var n = 0; (h = GetWindow(h, GwHwndPrev)) != 0; n++)
        {
            if (n == MostAbove) { return false; }
            // Only what is surely drawn and solid covers: uncloaked, unshaped, with frame bounds from DWM.
            if (!IsWindowVisible(h) || IsIconic(h) || DwmGetWindowAttributeInt(h, DwmwaCloaked, out var c, sizeof(int)) != 0 || c != 0) { continue; }
            if (GetWindowRgnBox(h, out _) != 0) { continue; }
            if ((GetWindowLongPtrW(h, GwlExStyle) & (WsExLayered | WsExTransparent | WsExNoRedirectionBitmap)) != 0) { continue; }
            if (GetWindowThreadProcessId(h, out var owner) == 0 || owner == pid) { continue; }
            if (Bounds(h, out var r)) { above.Add(r); }
        }
        return WindowCover.Covered(ours, above);
    }

    static bool IsCloaked(nint h) => DwmGetWindowAttributeInt(h, DwmwaCloaked, out var c, sizeof(int)) == 0 && c != 0;

    static bool Bounds(nint h, out PixelRect r)
    {
        if (DwmGetWindowAttribute(h, DwmwaExtendedFrameBounds, out var b, sizeof(Rect)) != 0) { r = default; return false; }
        r = new PixelRect(b.Left, b.Top, b.Right - b.Left, b.Bottom - b.Top);
        return true;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct Rect { public int Left, Top, Right, Bottom; }

    [LibraryImport("user32.dll")]
    private static partial nint SetWinEventHook(uint min, uint max, nint module, delegate* unmanaged<nint, uint, nint, int, int, uint, uint, void> proc, uint process, uint thread, uint flags);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool UnhookWinEvent(nint hook);

    [LibraryImport("user32.dll")]
    private static partial nint GetWindow(nint hwnd, int cmd);

    [LibraryImport("user32.dll")]
    private static partial nint GetAncestor(nint hwnd, uint flags);

    [LibraryImport("user32.dll")]
    private static partial nint GetDesktopWindow();

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool IsWindowVisible(nint hwnd);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool IsIconic(nint hwnd);

    [LibraryImport("user32.dll")]
    private static partial long GetWindowLongPtrW(nint hwnd, int index);

    [LibraryImport("user32.dll")]
    private static partial uint GetWindowThreadProcessId(nint hwnd, out uint process);

    [LibraryImport("user32.dll")]
    private static partial int GetWindowRgnBox(nint hwnd, out Rect rect);

    [LibraryImport("dwmapi.dll")]
    private static partial int DwmGetWindowAttribute(nint hwnd, int attribute, out Rect value, int size);

    [LibraryImport("dwmapi.dll", EntryPoint = "DwmGetWindowAttribute")]
    private static partial int DwmGetWindowAttributeInt(nint hwnd, int attribute, out int value, int size);
}
