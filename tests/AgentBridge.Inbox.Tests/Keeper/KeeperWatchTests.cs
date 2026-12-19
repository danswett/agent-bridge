using AgentBridge.Inbox.Keeper;
using Xunit;

// A turn that never ends holds every later prompt (ACP takes one per turn): reported once it has run After with prompts held, then each time
// its age doubles; never while nothing waits behind it, and afresh for a later turn.
public sealed class KeeperWatchTests
{
    static readonly DateTimeOffset T0 = new(2026, 12, 16, 12, 0, 0, TimeSpan.Zero);
    static readonly TimeSpan After = TimeSpan.FromMinutes(30);

    [Fact]
    public void A_long_turn_with_prompts_held_is_reported_at_the_bound_then_as_its_age_doubles()
    {
        (string? Turn, TimeSpan Age) reported = (null, TimeSpan.Zero);
        string? At(int minutes, int held = 3, string turn = "acp-turn-2", int started = 0) =>
            KeeperWatch.Check((turn, T0.AddMinutes(started), held), T0.AddMinutes(minutes), After, ref reported);

        Assert.Null(At(29));
        Assert.Null(At(45, held: 0)); // nothing waits behind it: a long turn alone is not a wedge
        var first = At(31)!;
        Assert.Equal($"{KeeperWatch.Code} turn acp-turn-2 has run 31 min with 3 prompt(s) held behind it;", first[..(first.IndexOf(';') + 1)]);
        Assert.Null(At(32));
        Assert.Null(At(61));
        Assert.Contains("has run 62 min", At(62));
        Assert.Null(At(100));
        Assert.Contains("has run 124 min", At(124));
        // A later turn is its own: reported from its own start, at the bound again.
        Assert.Null(At(150, turn: "acp-turn-3", started: 130));
        Assert.Contains("turn acp-turn-3 has run 30 min", At(160, turn: "acp-turn-3", started: 130));
        Assert.Null(KeeperWatch.Check(null, T0.AddDays(1), After, ref reported));
    }

    // #8600 (Eng R7b): the alarm names the oldest op waiting behind the turn and how long it has waited, so a reader can find it in the store.
    [Fact]
    public void The_report_names_the_oldest_waiting_op_and_its_wait()
    {
        (string? Turn, TimeSpan Age) reported = (null, TimeSpan.Zero);
        var op = Guid.NewGuid();
        var line = KeeperWatch.Check(("acp-turn-9", T0, 17), T0.AddMinutes(123), After, ref reported, (op, T0.AddMinutes(-5)))!;
        Assert.Contains($"has run 123 min with 17 prompt(s) held behind it; the oldest, op {op:D}, has waited 128 min;", line);
    }

    // #8600 (Eng R7b): mail queued past the bound is warned of once per op, whether or not a turn is running; report-only.
    [Fact]
    public void An_op_queued_past_the_bound_is_warned_of_once_whatever_the_turn()
    {
        var warned = new List<Guid>();
        var (a, b) = (Guid.NewGuid(), Guid.NewGuid());
        string? At(int minutes, Guid? op, int since = 0) =>
            KeeperWatch.CheckOldest(op is { } o ? (o, T0.AddMinutes(since)) : null, T0.AddMinutes(minutes), After, warned);

        Assert.Null(At(29, a));
        Assert.Null(At(40, null));
        Assert.Equal($"{KeeperWatch.OldCode} op {a:D} has been queued 30 min without delivery. "
            + "End or restart the session if it is stuck.", At(30, a));
        Assert.Equal([a], warned);
        Assert.Null(At(90, a));
        // Once a is delivered, the next oldest gets its own warning at its own bound.
        Assert.Null(At(100, b, since: 80));
        Assert.Contains($"op {b:D} has been queued 31 min", At(111, b, since: 80));
        Assert.Null(At(200, b, since: 80));
    }

    // Q17 on #8657: an op that stops being the oldest and becomes it again (unsupported, then retried) is not warned of twice.
    [Fact]
    public void An_op_that_is_oldest_again_is_not_warned_of_twice()
    {
        var warned = new List<Guid>();
        var (a, b) = (Guid.NewGuid(), Guid.NewGuid());
        Assert.NotNull(KeeperWatch.CheckOldest((a, T0), T0.AddMinutes(31), After, warned));
        Assert.NotNull(KeeperWatch.CheckOldest((b, T0.AddMinutes(1)), T0.AddMinutes(32), After, warned));
        Assert.Null(KeeperWatch.CheckOldest((a, T0), T0.AddMinutes(33), After, warned));
        // Bounded: the earliest warned are forgotten first.
        for (var i = 0; i < KeeperWatch.Remembered; i++) { KeeperWatch.CheckOldest((Guid.NewGuid(), T0), T0.AddMinutes(40), After, warned); }
        Assert.Equal(KeeperWatch.Remembered, warned.Count);
        Assert.DoesNotContain(a, warned);
    }

    // r4988423201 on #8657: the watch itself warns of overdue mail on an idle keeper (no turn running), once across many ticks.
    [Fact]
    public async Task The_watch_warns_of_overdue_mail_with_no_turn_running_once()
    {
        var op = Guid.NewGuid();
        var lines = new List<string>();
        var ticks = 0;
        using var cts = new CancellationTokenSource();
        DateTimeOffset Clock() { if (++ticks == 5) { cts.Cancel(); } return T0.AddMinutes(30 + ticks); }

        await KeeperWatch.RunAsync(() => null, Clock, lines.Add, TimeSpan.FromMilliseconds(1), After, cts.Token, () => (op, T0));

        Assert.Equal(5, ticks);
        var only = Assert.Single(lines);
        Assert.StartsWith($"{KeeperWatch.OldCode} op {op:D} has been queued 31 min", only);
    }
}
