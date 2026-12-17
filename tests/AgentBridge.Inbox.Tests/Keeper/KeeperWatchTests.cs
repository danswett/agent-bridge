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
}
