using AgentBridge.Inbox.Contract;
using AgentBridge.Inbox.State;
using Xunit;
using A = AgentBridge.Inbox.State.RuntimeActivity;

namespace AgentBridge.Inbox.Tests.State;

public sealed class RuntimeStateTests
{
    readonly RuntimeState state = new();
    long cursor;

    RuntimeEvent Event(string kind, string? turn = null, long? at = null) => new(at ?? ++cursor, kind, null, turn, null, null);
    (A, string?, long) Now => (state.Activity, state.Turn, state.Cursor);

    [Fact]
    public void Idle_needs_the_transport_negotiated_and_the_end_of_the_turn_known_to_run()
    {
        Assert.Equal((A.Unknown, null, 0), Now);
        state.Apply(Event("negotiated"));
        Assert.Equal((A.Idle, null, 1), Now);
        state.Apply(Event("turn-start", "t1"));
        state.Apply(Event("ingested", "t1"));
        state.Apply(Event("turn-end:end_turn", "t2"));
        Assert.Equal((A.Busy, "t1", 4), Now);
        state.Apply(Event("turn-end:cancelled", "t1"));
        Assert.Equal((A.Idle, null, 5), Now);
        state.Apply(Event("turn-start", "t2"));
        Assert.Equal((A.Busy, "t2", 6), Now);
    }

    [Fact]
    public void A_turn_before_negotiation_or_a_fold_with_a_gap_is_never_idle()
    {
        state.Apply(Event("turn-start", "t1"));
        state.Apply(Event("turn-end:end_turn", "t1"));
        Assert.Equal(A.Unknown, state.Activity);
        var late = new RuntimeState();
        late.Apply(new(2, "turn-start", null, "t2", null, null));
        late.Apply(new(3, "negotiated", null, null, null, null));
        late.Apply(new(4, "turn-end:end_turn", null, "t2", null, null));
        Assert.Equal(A.Unknown, late.Activity);
    }

    [Fact]
    public void A_lost_stream_stays_unknown_and_never_reads_as_ended()
    {
        state.Apply(Event("negotiated"));
        state.Apply(Event("turn-start", "t1"));
        state.Apply(Event("unknown", "t1"));
        state.Apply(Event("negotiated"));
        state.Apply(Event("turn-end:end_turn", "t1"));
        Assert.Equal((A.Unknown, null, 5), Now);
    }

    [Fact]
    public void Process_exit_is_final()
    {
        state.Apply(Event("negotiated"));
        state.Apply(Event("ended"));
        state.Apply(Event("turn-start", "t1"));
        Assert.Equal((A.Ended, null, 2), Now);
    }

    [Fact]
    public void An_event_is_applied_once_and_never_out_of_cursor_order()
    {
        state.Apply(Event("negotiated"));
        state.Apply(Event("turn-start", "t1"));
        state.Apply(Event("turn-end:end_turn", "t1"));
        state.Apply(Event("turn-start", "t1", at: 2));
        state.Apply(Event("ended", at: 3));
        Assert.Equal((A.Idle, null, 3), Now);
    }
}
