using System.Security.Cryptography;
using System.Text;
using AgentBridge.Inbox.Adapters.Claude;
using AgentBridge.Inbox.Contract;
using AgentBridge.Inbox.Keeper;
using Xunit;
using static ClaudeClientTests;

// R3 (F2): the Claude adapter's open turn, as the keeper watches it and reports it to its host, against the in-memory peer.
public sealed class ClaudeTurnReportTests
{
    readonly FakeClaude claude = new();
    readonly ClaudeStreamJsonAdapter adapter;
    DateTimeOffset now = new(2026, 12, 18, 17, 0, 0, TimeSpan.Zero);
    public ClaudeTurnReportTests() => adapter = new(new ClaudeClient(claude), Session) { Clock = () => now };
    // turn: a steer naming that turn; null: a send.
    static Envelope Env(string? turn = null, MessageClass cls = MessageClass.Normal) => Encoding.UTF8.GetBytes("mail") is var bytes
        ? Envelope.Create(new(1, Guid.NewGuid(), "acct", new("ls", AddressMode.SuccessorAllowed, null), Guid.Empty, 1, 1, turn is null ? Verb.Append : Verb.Steer, cls,
            Schedule.NextTurn, turn, turn is null ? null : 0, null, "text/plain", bytes.Length, Convert.ToHexString(SHA256.HashData(bytes)), bytes, DateTimeOffset.UtcNow, null,
            "corr", null, null), new(OriginKind.Person, "pc", null)) : null!;
    static string Uuid(Envelope env) => env.Fields.OperationId.ToString("D");
    // Sent (or steered), written, and named queued by the runtime.
    async Task<string> Queued(Envelope env)
    {
        var admission = env.Fields.Verb == Verb.Steer ? adapter.SteerAsync(env, default) : adapter.SendAsync(env, default);
        await claude.Next();
        claude.Lifecycle(Uuid(env), "queued");
        await admission.WaitAsync(Within);
        return Uuid(env);
    }
    async Task<KeeperTurn?> Report() { await claude.Handled(); return adapter.TurnReport; }

    [Fact]
    public async Task The_open_turn_is_reported_from_its_start_with_the_sends_waiting_behind_it_and_none_between_turns_or_once_down()
    {
        var negotiate = adapter.NegotiateAsync(default);
        claude.Answer(await claude.Next());
        await negotiate.WaitAsync(Within);
        Assert.Equal((null, null), (await Report(), adapter.Running));

        var first = await Queued(Env());
        Assert.Null(await Report()); // queued is not started: no turn is open yet
        var opened = now;
        claude.Lifecycle(first, "started");
        Assert.Equal(new KeeperTurn(first, opened, 0, 0, adapter.RuntimeEpoch), await Report());

        // Sends wait for the turn's end ("later"), so they are held behind it, urgent ones counted; a steer joins this turn and is not.
        now = now.AddMinutes(3);
        var behind = await Queued(Env());
        await Queued(Env(cls: MessageClass.Urgent));
        var steer = await Queued(Env(first, MessageClass.Urgent));
        Assert.Equal(new KeeperTurn(first, opened, 2, 1, adapter.RuntimeEpoch), await Report());
        Assert.Equal((first, opened, 2), adapter.Running);
        claude.Lifecycle(steer, "started"); // read into the open turn at a tool boundary
        Assert.Equal(new KeeperTurn(first, opened, 2, 1, adapter.RuntimeEpoch), await Report());

        claude.Result("success", [first, steer]);
        Assert.Equal((null, null), (await Report(), adapter.Running));

        // The runtime then starts the next queued send, in a turn of its own, with the urgent one still behind it.
        claude.Lifecycle(behind, "started");
        Assert.Equal(new KeeperTurn(behind, now, 1, 1, adapter.RuntimeEpoch), await Report());

        claude.Close();
        for (var i = 0; i < 1000 && adapter.TurnReport is not null; i++) { await Task.Delay(5); }
        Assert.Equal((null, null), (await Report(), adapter.Running));
    }

    [Fact]
    public async Task A_cancel_named_from_the_report_writes_one_interrupt_and_a_reported_turn_that_has_ended_is_never_interrupted()
    {
        var negotiate = adapter.NegotiateAsync(default);
        claude.Answer(await claude.Next());
        await negotiate.WaitAsync(Within);
        var turn = await Queued(Env());
        claude.Lifecycle(turn, "started");
        var report = Assert.IsType<KeeperTurn>(await Report());

        var cancel = adapter.CancelAsync(Guid.NewGuid(), report.Epoch!.Value, report.Turn, 0, CancelScope.Turn, default);
        Assert.Contains("\"subtype\":\"interrupt\"", await claude.Next());
        claude.Result("error_during_execution", [turn], isError: true, reason: "aborted_tools");
        Assert.Equal(Outcome.CancelUnknown, (await cancel.WaitAsync(Within)).Outcome);
        Assert.Null(await Report());

        // A report that was read before the turn ended names a turn that is over: a cancel of it writes nothing more.
        var next = await Queued(Env());
        claude.Lifecycle(next, "started");
        Assert.Equal(Outcome.CancelUnknown, (await adapter.CancelAsync(Guid.NewGuid(), report.Epoch.Value, report.Turn, 0, CancelScope.Turn, default).WaitAsync(Within)).Outcome);
        Assert.Equal(Outcome.Stale, (await adapter.CancelAsync(Guid.NewGuid(), Guid.NewGuid(), next, 0, CancelScope.Turn, default).WaitAsync(Within)).Outcome);
        Assert.True(await claude.Silent());
        Assert.Equal(1, claude.Written.Count(l => l.Contains("interrupt")));
    }
}
