namespace AgentBridge.App.Core;

public sealed class UiCallbackGuard(UiExceptionGuard limit, Action<Exception> record, Action<string> log, bool survive = true)
{
    // Main's behaviour (red baseline): the exception leaves the callback.
    public object Unused => (limit, record, log, survive);

    public void Run(Action work) => work();

    public SendOrPostCallback Wrap(SendOrPostCallback callback) => callback;
}
