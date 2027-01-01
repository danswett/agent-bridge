using AgentBridge.Host;
using Microsoft.Extensions.Time.Testing;
using Xunit;

// S59 (owner, Jan 1, 2027 15:05 PT): the host wakes the seated Chief every agents.chiefWake minutes with one queued host mail.
public sealed class ChiefWakeTests : IDisposable
{
    const string Chief = "8b2c3d4e-5f60-4a7b-9c8d-0e1f2a3b4c5d", Next = "1a2b3c4d-5e6f-4a7b-8c9d-0e1f2a3b4c5d";
    static readonly DateTimeOffset Started = new(2027, 1, 1, 20, 0, 0, TimeSpan.Zero);
    readonly string folder = Directory.CreateTempSubdirectory("ab-chiefwake-").FullName;
    readonly FakeTimeProvider time = new(new DateTimeOffset(2027, 1, 1, 23, 0, 0, TimeSpan.Zero));
    readonly List<(string To, Guid Request, string Text)> sent = [];
    readonly List<string> log = [];
    readonly HashSet<string> live = [Chief, Next];
    readonly HashSet<Guid> read = [];
    int minutes = 15;

    public void Dispose() => Directory.Delete(folder, true);

    ChiefWake Wake() => new(time, log.Add)
    {
        Minutes = () => minutes,
        Holder = () => ChiefWake.Seated(folder, "chief", (session, pid, started) => live.Contains(session) && pid == 7100 && started == Started),
        Send = (to, request, text) => { sent.Add((to, request, text)); return Task.FromResult(true); },
        Pending = (_, request) => !read.Contains(request),
    };

    void Seat(string session, string role = "chief") =>
        Assert.True(ChiefSeat.Write(folder, new(ChiefSeat.Version, role, session, Started, "person", 7100, Started)));

    async Task Pass(ChiefWake wake, int by)
    {
        time.Advance(TimeSpan.FromMinutes(by));
        await wake.TickAsync();
    }

    void ReadAll() => sent.ForEach(s => read.Add(s.Request));

    [Fact]
    public async Task A_seated_chief_gets_a_wake_every_interval()
    {
        Seat(Chief);
        var wake = Wake();
        await Pass(wake, 14);
        Assert.Empty(sent);
        await Pass(wake, 1);
        var (to, _, text) = Assert.Single(sent);
        Assert.Equal(Chief, to);
        Assert.Equal("WAKE 15:15 PT (host chiefWake every 15 min): check releases, open PRs, reviewers, host health; update the owner.", text);
        Assert.Equal(["chief wake -> 8b2c3d4e"], log);
        ReadAll();
        await Pass(wake, 15);
        Assert.Equal(2, sent.Count);
    }

    [Fact]
    public async Task The_wake_follows_the_seat_to_a_new_chief()
    {
        Seat(Chief);
        var wake = Wake();
        await Pass(wake, 15);
        Seat(Next);
        await Pass(wake, 15);
        Assert.Equal([Chief, Next], sent.Select(s => s.To));
    }

    [Fact]
    public async Task No_wake_is_sent_when_no_chief_is_seated_or_it_is_not_live()
    {
        var wake = Wake();
        await Pass(wake, 15);
        Seat(Chief, role: "engineering-lead");
        await Pass(wake, 15);
        Seat(Chief);
        live.Remove(Chief);
        await Pass(wake, 15);
        File.WriteAllText(Path.Combine(folder, ChiefSeat.FileName), "{ not a seat");
        live.Add(Chief);
        await Pass(wake, 15);
        Assert.Empty(sent);
        Assert.Empty(log);
    }

    [Fact]
    public async Task An_unread_wake_is_not_queued_again()
    {
        Seat(Chief);
        var wake = Wake();
        await Pass(wake, 15);
        await Pass(wake, 15);
        await Pass(wake, 15);
        Assert.Single(sent);
        ReadAll();
        await Pass(wake, 15);
        Assert.Equal(2, sent.Count);
        Assert.Equal(2, log.Count);
    }

    [Fact]
    public async Task The_wake_is_off_unless_configured()
    {
        Assert.Equal(0, HostSettings.Parse("""{ "agents": { "enabled": true } }""", "config.json").Settings.Agents.ChiefWake);
        var set = HostSettings.Parse("""{ "agents": { "enabled": true, "chiefWake": 15 } }""", "config.json").Settings;
        Assert.Empty(set.AgentsProblems);
        Assert.Equal(15, set.Agents.ChiefWake);
        Assert.Empty(HostSettings.Parse("""{ "agents": { "enabled": true, "chiefWake": 0 } }""", "config.json").Settings.AgentsProblems);
        foreach (var bad in new[] { "4", "121", "\"15\"", "7.5" })
        {
            var s = HostSettings.Parse("{ \"agents\": { \"enabled\": true, \"chiefWake\": " + bad + " } }", "config.json").Settings;
            Assert.Contains(s.AgentsProblems, p => p.Contains("agents.chiefWake", StringComparison.Ordinal));
            Assert.Equal(0, s.Agents.ChiefWake);
        }
        Seat(Chief);
        minutes = 0;
        var wake = Wake();
        await Pass(wake, 120);
        Assert.Empty(sent);
        Assert.Equal(0, ConfigCommands.Run(["config", "set", "agents.chiefWake", "15"], folder, TextWriter.Null, TextWriter.Null));
        Assert.Equal(15, HostSettings.Load(folder).Settings.Agents.ChiefWake);
    }
}
