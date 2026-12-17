using AgentBridge.App.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

namespace AgentBridge.App;

// Reads the names the hang watchdog logs when the UI freezes. Run by the watchdog's ping, so on the UI thread, which is the only thread that may touch the XAML.
static class UiStateReader
{
    public static string Read(XamlRoot? root)
    {
        if (root is null) { return UiStateSnapshot.Describe([], null, CaptureHolders.None); }
        var popups = VisualTreeHelper.GetOpenPopupsForXamlRoot(root).Select(p => p.Child ?? p).ToArray();
        // Capture is searched for across both trees: the holder is often neither focused nor a popup root (a pane divider being dragged).
        DependencyObject[] trees = root.Content is { } content ? [content, .. popups] : [.. popups];
        var captures = CaptureHolders.Find(trees, Children, e => e is UIElement { PointerCaptures.Count: > 0 } ? Info(e) : null);
        return UiStateSnapshot.Describe(popups.Select(Info).ToArray(),
            FocusManager.GetFocusedElement(root) is DependencyObject focused ? Info(focused) : null, captures);
    }

    static IEnumerable<DependencyObject> Children(DependencyObject parent)
    {
        var count = VisualTreeHelper.GetChildrenCount(parent);
        for (var i = 0; i < count; i++) { yield return VisualTreeHelper.GetChild(parent, i); }
    }

    static UiElementInfo Info(DependencyObject element) => new(element.GetType().Name, (element as FrameworkElement)?.Name);
}
