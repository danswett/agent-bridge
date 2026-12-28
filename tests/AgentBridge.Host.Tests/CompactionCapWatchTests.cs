using AgentBridge.Host;
using AgentBridge.Protocol;
using Microsoft.Extensions.Time.Testing;
using Xunit;

// #10391 S1: the host, not the agent, watches the compaction cap, and what it saw outlives a restart.
public sealed class CompactionCapWatchTests : IDisposable
{
    readonly string folder = Directory.CreateTempSubdirectory("ab-compaction-cap-").FullName;
    readonly FakeTimeProvider time = new(new DateTimeOffset(2026, 12, 27, 12, 0, 0, TimeSpan.Zero));
    readonly List<string> changed = [];
    readonly List<string> lines = [];

    public void Dispose() => Directory.Delete(folder, true);

    string Ledger => Path.Combine(folder, CompactionCapWatch.FileName);

    CompactionCapWatch Watch() => new(Ledger, time, lines.Add) { Changed = id => { changed.Add(id); return Task.CompletedTask; } };

    Session At(string id, int? compactions, SessionStatus status = SessionStatus.Working, DriverKind? driver = DriverKind.Person) => new()
    {
        Id = id, Agent = AgentKind.Copilot, Status = status, StatusSince = time.GetUtcNow(), UpdatedAt = time.GetUtcNow(),
        Driver = driver, Activity = new() { Compactions = compactions },
    };

    [Fact]
    public async Task The_cap_is_flagged_once_it_is_reached_and_not_before()
    {
        var watch = Watch();
        await watch.SweepAsync([At("a", 14), At("b", null)]);
        Assert.Null(watch.Get("a"));
        Assert.Empty(changed);
        await watch.SweepAsync([At("a", 15)]);
        Assert.Equal(new CompactionCap(15, 15, "reached", time.GetUtcNow()), watch.Get("a"));
        Assert.Equal(["a"], changed);
    }

    [Fact]
    public async Task A_compaction_past_the_cap_is_never_silent_and_updates_the_count()
    {
        var watch = Watch();
        var first = time.GetUtcNow();
        await watch.SweepAsync([At("a", 16)]);
        time.Advance(TimeSpan.FromMinutes(5));
        await watch.SweepAsync([At("a", 17)]);
        Assert.Equal(new CompactionCap(17, 15, "reached", first), watch.Get("a"));
        Assert.Equal(["a", "a"], changed);
    }

    [Fact]
    public async Task A_restarted_host_keeps_what_it_saw_and_does_not_act_again()
    {
        var first = time.GetUtcNow();
        await Watch().SweepAsync([At("a", 15)]);
        time.Advance(TimeSpan.FromHours(1));
        changed.Clear();
        var restarted = Watch();
        Assert.Equal(new CompactionCap(15, 15, "reached", first), restarted.Get("a"));
        await restarted.SweepAsync([At("a", 15)]);
        Assert.Empty(changed);
        Assert.Equal(first, restarted.Get("a")!.At);
    }

    [Fact]
    public async Task An_ending_session_seen_first_past_the_cap_is_not_acted_on()
    {
        var watch = Watch();
        await watch.SweepAsync([At("a", 30, SessionStatus.Ending)]);
        Assert.Null(watch.Get("a"));
        Assert.Empty(changed);
        Assert.False(File.Exists(Ledger));
    }

    [Fact]
    public async Task An_unreadable_ledger_acts_on_nothing_and_says_so()
    {
        File.WriteAllText(Ledger, "{not json");
        var watch = Watch();
        await watch.SweepAsync([At("a", 15)]);
        Assert.Null(watch.Get("a"));
        Assert.Empty(changed);
        Assert.Equal("{not json", File.ReadAllText(Ledger));
        Assert.Contains(lines, l => l.Contains(CompactionCapWatch.FileName, StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_long_capped_session_missing_from_one_sweep_is_not_forgotten_and_acted_on_again()
    {
        var watch = Watch();
        await watch.SweepAsync([At("a", 15)]);
        var first = time.GetUtcNow();
        time.Advance(TimeSpan.FromDays(29));
        await watch.SweepAsync([At("a", 15)]);
        time.Advance(TimeSpan.FromDays(2));
        await watch.SweepAsync([]);
        changed.Clear();
        var restarted = Watch();
        await restarted.SweepAsync([At("a", 15)]);
        Assert.Equal(first, restarted.Get("a")?.At);
        Assert.Empty(changed);
    }

    [Theory]
    [InlineData(DriverKind.Person)]
    [InlineData(DriverKind.Agent)]
    [InlineData(null)]
    public async Task Person_and_agent_driven_sessions_are_both_flagged(DriverKind? driver)
    {
        var watch = Watch();
        await watch.SweepAsync([At("a", 15, driver: driver)]);
        Assert.Equal("reached", watch.Get("a")?.Action);
    }
}
