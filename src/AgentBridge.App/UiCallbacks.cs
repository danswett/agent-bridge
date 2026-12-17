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

    // Every callback the app queues goes through these (HOME P0, Dec 14): a layout cycle raised by a queued callback's explicit
    // layout (a Measure, an UpdateLayout, a focus or scroll that lays out) left an unguarded callback and ended the process,
    // though App.UnhandledException had marked it handled. A source test keeps raw TryEnqueue and timer ticks out of the app.
    public static bool TryEnqueueGuarded(this DispatcherQueue queue, DispatcherQueueHandler work) => queue.TryEnqueue(Guarded(() => work()));

    public static bool TryEnqueueGuarded(this DispatcherQueue queue, DispatcherQueuePriority priority, DispatcherQueueHandler work) =>
        queue.TryEnqueue(priority, Guarded(() => work()));

    public static Windows.Foundation.TypedEventHandler<DispatcherQueueTimer, object> Ticks(Windows.Foundation.TypedEventHandler<DispatcherQueueTimer, object> tick) =>
        (timer, args) => Guard.Run(() => tick(timer, args));

    // A XAML DispatcherTimer's tick: a queued callback too.
    public static EventHandler<object> TimerTicks(EventHandler<object> tick) => (timer, args) => Guard.Run(() => tick(timer, args));

    // Told of a layout cycle a queued callback survived, as App.UnhandledException tells the window of one it saw.
    internal static Action? LayoutCycled { get; set; }

    static UiCallbackGuard Create(bool survive) => new(new UiExceptionGuard(TimeProvider.System), Record, AppLog.Write, survive);

    static void Record(Exception error)
    {
        CrashLog.Write(error);
        if (LayoutReset.IsLayoutCycle(error)) { LayoutCycled?.Invoke(); }
    }
}

// Await continuations and async void exceptions on the UI thread are posted through the synchronization context.
sealed class GuardedSynchronizationContext : DispatcherQueueSynchronizationContext
{
    readonly DispatcherQueue queue;

    public GuardedSynchronizationContext(DispatcherQueue queue) : base(queue) => this.queue = queue;

    public override void Post(SendOrPostCallback d, object? state) => base.Post(UiCallbacks.Guard.Wrap(d), state);

    public override SynchronizationContext CreateCopy() => new GuardedSynchronizationContext(queue);
}
