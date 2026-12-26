namespace AgentBridge.App.Core;

// A view's generated bindings while it is off screen (#7700): its page not chosen, or the window
// minimised or hidden in the tray. They stop listening to the models, so a session update redraws
// nothing no one can see, and are brought up to date once, as they are now, when the view is shown
// again: one redraw, not each change missed meanwhile.
public sealed class ShownBindings(Action update, Action stop, Func<bool>? live = null)
{
    bool shown = true;

    public bool Shown
    {
        get => shown;
        set
        {
            if (shown == value) { return; }
            shown = value;
            // A view not loaded (live false) has stopped its bindings itself, and updates them as it loads.
            if (live?.Invoke() == false) { return; }
            if (value) { update(); }
            else { stop(); }
        }
    }

    // In place of the bindings' own Update, which starts them listening again: off screen they stop at once.
    public void Update()
    {
        update();
        if (!shown) { stop(); }
    }
}
