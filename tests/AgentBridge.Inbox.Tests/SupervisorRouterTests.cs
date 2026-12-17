using AgentBridge.Inbox.Update;
using Xunit;
using A = AgentBridge.Inbox.Update.Availability;
using O = AgentBridge.Inbox.Update.SupervisorOutcome;

// f-u3 (§6, §7.2): the supervisor passes everything to a running host, answers availability while it is stopped, and never takes custody.
public sealed class SupervisorRouterTests
{
    const string Account = "acct", Device = "dev-1";
    readonly DateTimeOffset now = new(2026, 12, 12, 12, 0, 0, TimeSpan.Zero);
    readonly Host host = new();
    readonly Generations store = new();
    bool killed;

    sealed class Generations : IUpdateGenerations
    {
        public UpdateGeneration? Current { get; private set; }
        public bool Commit(UpdateGeneration? expected, UpdateGeneration next) { if (Current != expected) { return false; } Current = next; return true; }
    }

    sealed class Host : ISupervisedHost
    {
        public bool Running { get; set; } = true;
        public Func<Exception?> Fail = () => null;
        public readonly List<SupervisorOp> Forwarded = [];
        public Task<ReadOnlyMemory<byte>> ForwardAsync(SupervisorRequest request, CancellationToken ct)
        {
            if (Fail() is { } error && error is HostUnreachableException) { throw error; }
            Forwarded.Add(request.Op);
            return Fail() is { } after ? throw after : Task.FromResult<ReadOnlyMemory<byte>>("host"u8.ToArray());
        }
    }

    SupervisorRouter Router() => new(host, new UpdateAvailability(store, Account, Device, () => now, () => killed));
    static SupervisorRequest R(SupervisorOp op) => new(Account, Device, op, "body"u8.ToArray());

    [Fact]
    public async Task A_running_host_answers_everything_itself()
    {
        foreach (var op in Enum.GetValues<SupervisorOp>())
        {
            var reply = await Router().HandleAsync(R(op), default);
            Assert.Equal((O.Answered, "host", (AvailabilityAnswer?)null), (reply.Outcome, System.Text.Encoding.UTF8.GetString(reply.Host.Span), reply.Availability));
        }
        Assert.Equal(3, host.Forwarded.Count);
    }

    [Fact]
    public async Task A_stopped_host_gets_availability_answered_and_sends_and_launches_not_accepted_with_it()
    {
        host.Running = false;
        Assert.Equal((O.Answered, A.Unknown), Tuple(await Router().HandleAsync(R(SupervisorOp.QueryAvailability), default))); // no generation: nothing fabricated
        new UpdateAvailability(store, Account, Device, () => now, () => killed).Begin(TimeSpan.FromSeconds(120));
        Assert.Equal((O.Answered, A.Updating), Tuple(await Router().HandleAsync(R(SupervisorOp.QueryAvailability), default)));
        Assert.Equal((O.NotAccepted, A.Updating), Tuple(await Router().HandleAsync(R(SupervisorOp.Send), default)));
        Assert.Equal((O.NotAccepted, A.Updating), Tuple(await Router().HandleAsync(R(SupervisorOp.Launch), default)));
        killed = true;
        Assert.Equal((O.NotAccepted, A.Refused), Tuple(await Router().HandleAsync(R(SupervisorOp.Send), default)));
        Assert.Empty(host.Forwarded);
    }

    // A forward that never reached the host is as if it were stopped; one that failed after it may have reached the host is unconfirmed.
    [Theory]
    [InlineData(true, SupervisorOp.Send, O.NotAccepted)]
    [InlineData(true, SupervisorOp.QueryAvailability, O.Answered)]
    [InlineData(false, SupervisorOp.Send, O.Unconfirmed)]
    [InlineData(false, SupervisorOp.Launch, O.Unconfirmed)]
    [InlineData(false, SupervisorOp.QueryAvailability, O.Answered)]
    public async Task A_failed_forward_is_not_accepted_only_when_nothing_reached_the_host(bool unreachable, SupervisorOp op, O outcome)
    {
        host.Fail = () => unreachable ? new HostUnreachableException("no pipe") : new IOException("pipe broke after the write");
        var reply = await Router().HandleAsync(R(op), default);
        Assert.Equal((outcome, outcome == O.Unconfirmed ? null : A.Unknown), (reply.Outcome, reply.Availability?.State));
    }

    static (O, A?) Tuple(SupervisorReply r) => (r.Outcome, r.Availability?.State);
}
