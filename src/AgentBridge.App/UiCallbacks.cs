using AgentBridge.App.Core;
using Microsoft.UI.Dispatching;

namespace AgentBridge.App;

// #3782: what the app posts to its UI thread runs inside UiCallbackGuard, so an exception thrown there (a layout
// cycle from an explicit UpdateLayout above all) meets the app's last-chance rule instead of leaving the callback,
// which CoreMessagingXP ends the process for with 0xC000027B whatever App.UnhandledException decided.
// Its own limit, apart from App's: one layout cycle is seen by both, and must not use up both allowances.
static class UiCallbacks
{
    internal static UiCallbackGuard Guard { get; private set; } = Create(survive: false);

    // The self-test survives nothing: an exception there ends the run as before.
    public static void Start(bool survive) => Guard = Create(survive);

    public static DispatcherQueueHandler Guarded(Action work) => () => Guard.Run(work);

    static UiCallbackGuard Create(bool survive) => new(new UiExceptionGuard(TimeProvider.System), CrashLog.Write, AppLog.Write, survive);
}

// Await continuations and async void exceptions on the UI thread are posted through the synchronization context.
sealed class GuardedSynchronizationContext : DispatcherQueueSynchronizationContext
{
    readonly DispatcherQueue queue;

    public GuardedSynchronizationContext(DispatcherQueue queue) : base(queue) => this.queue = queue;

    public override void Post(SendOrPostCallback d, object? state) => base.Post(UiCallbacks.Guard.Wrap(d), state);

    public override SynchronizationContext CreateCopy() => new GuardedSynchronizationContext(queue);
}
