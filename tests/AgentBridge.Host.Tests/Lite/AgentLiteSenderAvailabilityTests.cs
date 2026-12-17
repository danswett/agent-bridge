using AgentBridge.Host.Lite;
using Xunit;

// e-s (inbox-contract §7.2): a send to an absent host its supervisor reports updating is held in custody and answered pending
// host-updating; any other answer, a failing or slow responder, or none keeps today's refusal and never fabricates updating.
public partial class AgentLiteSenderTests
{
    sealed class Supervisor(Func<CancellationToken, Task<LiteAvailabilityAnswer>> answer) : ILiteAvailability
    {
        public readonly List<(string Account, string Device)> Asked = [];
        public Task<LiteAvailabilityAnswer> QueryAsync(string account, string targetDevice, CancellationToken ct) { Asked.Add((account, targetDevice)); return answer(ct); }
    }

    static AgentLiteSender Supervised(Rig rig, Custody custody, ILiteAvailability? supervisor) =>
        new(rig.Mode, new CustodialLiteLink(rig.Link, custody), _ => rig.Live, () => rig.Signer, OwnStatic, null, TimeSpan.FromMilliseconds(200),
            TimeSpan.FromMilliseconds(20)) { Availability = supervisor };

    [Fact]
    public async Task An_absent_host_its_supervisor_reports_updating_is_held_and_answered_pending_host_updating()
    {
        using var rig = new Rig();
        var custody = new Custody();
        var supervisor = new Supervisor(_ => Task.FromResult(new LiteAvailabilityAnswer(LiteAvailability.Updating)));
        rig.Link.Present = false;
        var request = Guid.NewGuid();

        var held = await Supervised(rig, custody, supervisor).SendAsync(Caller, Held(request), default);

        Assert.Equal((LiteKind.Pending, AgentLiteSender.HostUpdating, request.ToString("D")), (held.Kind, held.Code, held.Request));
        Assert.Equal((0, true), (rig.Link.Opened, custody.IsIdle(request))); // held for resend, nothing opened
        Assert.Equal((rig.Link.Account, Other), Assert.Single(supervisor.Asked));
        Assert.Null(held.RetryAfter); // the supervisor named no deadline, so none is invented
    }

    // retryAfter is the supervisor's own deadline, in whole seconds rounded up and never past the 120 s restart window; zero or negative is none.
    [Theory]
    [InlineData(37.2, 38), InlineData(1, 1), InlineData(0.001, 1), InlineData(120, 120), InlineData(600, 120), InlineData(0, null), InlineData(-5, null)]
    public async Task A_held_updating_send_carries_the_supervisors_retry_after_bounded_by_the_restart_window(double seconds, int? expected)
    {
        using var rig = new Rig();
        var custody = new Custody();
        var supervisor = new Supervisor(_ => Task.FromResult(new LiteAvailabilityAnswer(LiteAvailability.Updating, TimeSpan.FromSeconds(seconds))));
        rig.Link.Present = false;
        var request = Guid.NewGuid();

        var held = await Supervised(rig, custody, supervisor).SendAsync(Caller, Held(request), default);

        Assert.Equal((LiteKind.Pending, AgentLiteSender.HostUpdating, expected), (held.Kind, held.Code, held.RetryAfter));
        Assert.True(custody.IsIdle(request));
    }

    public static TheoryData<string> NotUpdating => ["unknown", "overdue", "refused", "throws", "undefined", "none"];

    [Theory, MemberData(nameof(NotUpdating))]
    public async Task Any_other_supervisor_answer_or_none_keeps_the_absent_host_refusal_and_holds_nothing(string answer)
    {
        using var rig = new Rig();
        var custody = new Custody();
        var supervisor = answer == "none" ? null : new Supervisor(_ => answer switch
        {
            "unknown" => Task.FromResult(new LiteAvailabilityAnswer(LiteAvailability.Unknown)),
            "overdue" => Task.FromResult(new LiteAvailabilityAnswer(LiteAvailability.Overdue, TimeSpan.FromSeconds(30))),
            "refused" => Task.FromResult(new LiteAvailabilityAnswer(LiteAvailability.Refused)),
            "undefined" => Task.FromResult(new LiteAvailabilityAnswer((LiteAvailability)42, TimeSpan.FromSeconds(30))),
            _ => throw new IOException("responder gone"),
        });
        rig.Link.Present = false;

        var outcome = await Supervised(rig, custody, supervisor).SendAsync(Caller, Held(Guid.NewGuid()), default);

        Assert.Equal((LiteKind.Refused, true), (outcome.Kind, outcome.NothingSent));
        Assert.Contains(AgentLiteSender.NoSuchMachine, outcome.Code);
        Assert.Empty(custody.Held);
    }

    [Fact]
    public async Task A_supervisor_that_never_answers_is_unknown_after_its_limit_not_updating()
    {
        using var rig = new Rig();
        var custody = new Custody();
        var supervisor = new Supervisor(_ => new TaskCompletionSource<LiteAvailabilityAnswer>().Task);
        rig.Link.Present = false;

        var started = DateTimeOffset.UtcNow;
        var outcome = await Supervised(rig, custody, supervisor).SendAsync(Caller, Held(Guid.NewGuid()), default);

        Assert.Equal(LiteKind.Refused, outcome.Kind);
        Assert.Empty(custody.Held);
        Assert.InRange(DateTimeOffset.UtcNow - started, TimeSpan.FromSeconds(1.9), TimeSpan.FromSeconds(6)); // its 2 s limit, not the send's
    }
}
