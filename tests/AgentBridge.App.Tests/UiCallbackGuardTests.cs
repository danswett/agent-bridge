using System.Runtime.InteropServices;
using AgentBridge.App.Core;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentBridge.App.Tests;

// A fake UI queue: what the app posts is held, then run as the DispatcherQueue would run it. An exception
// leaving one of these callbacks is what CoreMessagingXP fail-fasts on with 0xC000027B (#3782).
public sealed class UiCallbackGuardTests
{
    readonly FakeTimeProvider time = new();
    readonly List<Exception> recorded = [];
    readonly List<string> log = [];
    readonly Queue<Action> queue = new();

    UiCallbackGuard Guard(bool survive = true) => new(new UiExceptionGuard(time), recorded.Add, log.Add, survive);

    static COMException LayoutCycle() => new("layout cycle", unchecked((int)0x802B0014));

    void Post(UiCallbackGuard guard, Action work) => queue.Enqueue(() => guard.Run(work));

    [Fact]
    public void A_layout_cycle_thrown_in_a_queued_callback_is_recorded_and_does_not_leave_the_callback()
    {
        var guard = Guard();
        var cycle = LayoutCycle();
        Post(guard, () => throw cycle);

        queue.Dequeue()();

        Assert.Same(cycle, Assert.Single(recorded));
        Assert.Equal("UI callback exception survived: System.Runtime.InteropServices.COMException 0x802B0014", Assert.Single(log));
    }

    [Fact]
    public void A_fourth_exception_within_ten_seconds_leaves_the_callback_unchanged_as_before()
    {
        var guard = Guard();
        for (var i = 0; i < 3; i++) { Post(guard, () => throw LayoutCycle()); queue.Dequeue()(); time.Advance(TimeSpan.FromSeconds(1)); }
        var fourth = LayoutCycle();
        Post(guard, () => throw fourth);

        Assert.Same(fourth, Assert.Throws<COMException>(queue.Dequeue()));
        Assert.Equal(4, recorded.Count);
        Assert.Equal(3, log.Count);
    }

    [Fact]
    public void In_the_self_test_an_exception_is_recorded_and_still_ends_the_callback()
    {
        var guard = Guard(survive: false);
        var error = new InvalidOperationException();
        Post(guard, () => throw error);

        Assert.Same(error, Assert.Throws<InvalidOperationException>(queue.Dequeue()));
        Assert.Same(error, Assert.Single(recorded));
        Assert.Empty(log);
    }

    [Fact]
    public void An_await_continuation_posted_through_the_context_is_guarded_and_keeps_its_state()
    {
        var guard = Guard();
        object? seen = null;
        SendOrPostCallback continuation = state => { seen = state; throw new NullReferenceException(); };

        var posted = guard.Wrap(continuation);
        queue.Enqueue(() => posted("state"));
        queue.Dequeue()();

        Assert.Equal("state", seen);
        Assert.IsType<NullReferenceException>(Assert.Single(recorded));
        Assert.Single(log);
    }
}
