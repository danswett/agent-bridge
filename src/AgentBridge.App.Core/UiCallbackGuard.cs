namespace AgentBridge.App.Core;

// An exception leaving a DispatcherQueue callback cannot be handled anywhere: CoreMessagingXP fail-fasts the
// process with 0xC000027B even when Application.UnhandledException set Handled (microsoft-ui-xaml#8940). Every
// callback the app posts runs through this guard, which applies the app's last-chance rule inside the callback.
public sealed class UiCallbackGuard(UiExceptionGuard limit, Action<Exception> record, Action<string> log, bool survive = true)
{
    public void Run(Action work)
    {
        try { work(); }
        // Decided in the filter: a refused exception was never caught, so it leaves with its stack as before.
        catch (Exception e) when (Survived(e)) { }
    }

    public SendOrPostCallback Wrap(SendOrPostCallback callback) => state => Run(() => callback(state));

    bool Survived(Exception e)
    {
        record(e);
        if (!survive || !limit.Allow()) { return false; }
        log($"UI callback exception survived: {e.GetType().FullName} 0x{(uint)e.HResult:X8}");
        return true;
    }
}
