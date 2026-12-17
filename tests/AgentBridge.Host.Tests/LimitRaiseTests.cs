using System.Text.Json;
using AgentBridge.Host;
using AgentBridge.Host.Delivery.Launch;
using Xunit;

// #2768: the owner may raise the FLEET caps temporarily. The raise is a block in the host's config at the machine (never a wire request); the serving host stamps its
// first read of a given block, so the 4 hours are stored: a restart keeps them, a different block starts new ones, and the config holds no expiry.
public sealed class LimitRaiseTests : IDisposable
{
    readonly string folder = Directory.CreateTempSubdirectory("ab-limit-raise-").FullName;
    static readonly DateTimeOffset T0 = new(2026, 11, 24, 10, 0, 0, TimeSpan.Zero);
    public void Dispose() => Directory.Delete(folder, true);

    static AgentLaunchLimits Limits(string agents) => HostSettings.Parse("{\"agents\":" + agents + "}", "config.json").Settings.Agents.Limits.Launch;
    static AgentLaunchLimits Raised(int perHour = 20, int live = 12, string basis = "") =>
        Limits("{\"enabled\":true,\"limits\":{" + basis + "\"raise\":{\"fleetPerHour\":" + perHour + ",\"liveFleetWorkers\":" + live + "}}}");
    string[] Rows() => Directory.Exists(Path.Combine(folder, AgentAuditLog.FolderName))
        ? Directory.GetFiles(Path.Combine(folder, AgentAuditLog.FolderName), "agents-*.jsonl").SelectMany(File.ReadAllLines).Where(r => r.Contains("fleet.limit.raise")).ToArray() : [];

    [Fact]
    public void A_temporary_raise_lapses_after_four_hours_and_the_refusal_names_the_limit_in_force()
    {
        var audit = new AgentAuditLog(folder);
        var raised = Raised();
        var now = LimitRaise.Effective(folder, raised, T0, audit);
        Assert.Equal((20, 12), (now.PerHour, now.Live));
        Assert.Contains("temporary raise until 14:00 UTC", now.Note);
        var late = LimitRaise.Effective(folder, raised, T0 + TimeSpan.FromHours(4) - TimeSpan.FromSeconds(1), audit);
        Assert.Equal((20, 12), (late.PerHour, late.Live));
        var lapsed = LimitRaise.Effective(folder, raised, T0 + TimeSpan.FromHours(4), audit);
        Assert.Equal((8, 6, null), (lapsed.PerHour, lapsed.Live, lapsed.Note));
        // The cap refusal says which limits were in force, and the raise while it lasted.
        var store = new LaunchProvenance(Path.Combine(folder, "p.json"), _ => { });
        Assert.Null(store.ReserveFleet(Guid.NewGuid(), "one", null, new(1, 60, "temporary raise until 14:00 UTC"), T0, _ => null));
        var refusal = store.ReserveFleet(Guid.NewGuid(), "two", null, new(1, 60, "temporary raise until 14:00 UTC"), T0, _ => null);
        Assert.Contains("limits in force: 1 an hour, 60 live; temporary raise until 14:00 UTC", refusal);
    }

    [Fact]
    public void A_restart_keeps_the_expiry_and_a_lapsed_raise_is_never_extended_by_reading_it_again()
    {
        var raised = Raised();
        Assert.Equal(20, LimitRaise.Effective(folder, raised, T0, null).PerHour);
        Assert.Equal(20, LimitRaise.Effective(folder, raised, T0 + TimeSpan.FromHours(3), null).PerHour); // a fresh read after a restart: same 4 hours
        Assert.Equal(8, LimitRaise.Effective(folder, raised, T0 + TimeSpan.FromHours(5), null).PerHour);
        Assert.Equal(8, LimitRaise.Effective(folder, raised, T0 + TimeSpan.FromHours(6), null).PerHour);
    }

    [Fact]
    public void An_edited_block_starts_a_new_four_hours()
    {
        LimitRaise.Effective(folder, Raised(), T0, null);
        Assert.Equal(8, LimitRaise.Effective(folder, Raised(), T0 + TimeSpan.FromHours(5), null).PerHour);
        var edited = LimitRaise.Effective(folder, Raised(perHour: 30), T0 + TimeSpan.FromHours(5), null);
        Assert.Equal(30, edited.PerHour);
        Assert.Contains("until 19:00 UTC", edited.Note);
    }

    [Fact]
    public void A_raise_above_60_is_60_and_a_raise_below_the_base_never_lowers_it()
    {
        var high = LimitRaise.Effective(folder, Raised(perHour: 70, live: 61), T0, null);
        Assert.Equal((60, 60), (high.PerHour, high.Live));
        var low = LimitRaise.Effective(folder, Raised(perHour: 5, live: 4, basis: "\"fleetPerHour\":10,\"liveFleetWorkers\":9,"), T0, null);
        Assert.Equal((10, 9), (low.PerHour, low.Live));
    }

    [Fact]
    public void A_raise_whose_stamp_cannot_be_written_is_ignored_and_a_clock_that_moves_back_ignores_it()
    {
        var absent = Path.Combine(folder, "no-such-folder"); // no stamp to read, and none can be written
        Assert.Equal((8, 6), (LimitRaise.Effective(absent, Raised(), T0, null).PerHour, LimitRaise.Effective(absent, Raised(), T0, null).Live));
        Assert.Equal(20, LimitRaise.Effective(folder, Raised(), T0, null).PerHour);
        Assert.Equal(8, LimitRaise.Effective(folder, Raised(), T0 - TimeSpan.FromHours(2), null).PerHour);
    }

    [Theory]
    [InlineData("")]
    [InlineData("{")]
    [InlineData("null")]
    [InlineData("{}")]
    public void A_damaged_stamp_ignores_the_raise_and_is_never_replaced_by_a_new_four_hours(string damaged)
    {
        var stamp = Path.Combine(folder, "limit-raise.json");
        File.WriteAllText(stamp, damaged);
        Assert.Equal(8, LimitRaise.Effective(folder, Raised(), T0, null).PerHour);
        Assert.Equal(damaged, File.ReadAllText(stamp));
    }

    [Fact]
    public void A_lapsed_raise_stays_lapsed_when_the_clock_is_set_back_inside_its_four_hours()
    {
        LimitRaise.Effective(folder, Raised(), T0, null);
        Assert.Equal(8, LimitRaise.Effective(folder, Raised(), T0 + TimeSpan.FromHours(4), null).PerHour);
        Assert.Equal(8, LimitRaise.Effective(folder, Raised(), T0 + TimeSpan.FromHours(1), null).PerHour);
    }

    [Theory]
    [InlineData("0001-01-01T00:00:00+00:00")]
    [InlineData("9999-12-31T23:59:59+00:00")]
    public void A_stamp_with_an_impossible_start_leaves_the_base_limits_instead_of_failing(string start)
    {
        var stamp = Path.Combine(folder, "limit-raise.json");
        LimitRaise.Effective(folder, Raised(), T0, null);
        File.WriteAllText(stamp, System.Text.RegularExpressions.Regex.Replace(File.ReadAllText(stamp), "\"startedAt\":\"[^\"]*\"", $"\"startedAt\":\"{start}\""));
        Assert.Contains(start[..4], File.ReadAllText(stamp));
        Assert.Equal(8, LimitRaise.Effective(folder, Raised(), T0, null).PerHour);
    }

    [Fact]
    public void Starting_and_lapsing_are_each_audited_once()
    {
        var audit = new AgentAuditLog(folder);
        var raised = Raised();
        for (var i = 0; i < 3; i++) { LimitRaise.Effective(folder, raised, T0 + TimeSpan.FromMinutes(i), audit); }
        LimitRaise.Effective(folder, raised, T0 + TimeSpan.FromHours(4), audit);
        LimitRaise.Effective(folder, raised, T0 + TimeSpan.FromHours(5), audit);
        var rows = Rows();
        Assert.Equal(2, rows.Length);
        Assert.Contains("started", rows[0]);
        Assert.Contains("fleetPerHour 20", rows[0]);
        Assert.Contains("lapsed", rows[1]);
    }

    sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = T0;
        public volatile bool FailOnce;
        public int Reads;
        public override DateTimeOffset GetUtcNow()
        {
            Interlocked.Increment(ref Reads);
            if (FailOnce) { FailOnce = false; throw new InvalidOperationException("no time"); }
            return Now;
        }
        public async Task AnotherRead()
        {
            var seen = Volatile.Read(ref Reads);
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            while (Volatile.Read(ref Reads) == seen) { await Task.Delay(5, limit.Token); }
        }
    }

    void Config(string agents) => File.WriteAllText(Path.Combine(folder, HostSettings.FileName), "{\"version\":1,\"agents\":" + agents + "}");

    [Fact]
    public async Task The_watch_starts_the_four_hours_at_its_first_read_and_records_the_lapse_with_no_launch_ever_asked()
    {
        Config("""{"limits":{"raise":{"fleetPerHour":20}}}"""); // the route is off: no launch will ever be checked
        var clock = new Clock();
        var logged = new List<string>();
        using var stop = new CancellationTokenSource();
        var watch = LimitRaise.WatchAsync(folder, TimeSpan.FromMilliseconds(10), clock, new AgentAuditLog(folder), logged.Add, stop.Token);
        Assert.True(File.Exists(Path.Combine(folder, "limit-raise.json"))); // stamped before the call returned
        clock.FailOnce = true; // one failed read does not end the watch
        await clock.AnotherRead();
        clock.Now = T0 + TimeSpan.FromHours(4);
        await clock.AnotherRead();
        stop.Cancel();
        await watch;
        var rows = Rows();
        Assert.Equal(2, rows.Length);
        Assert.Contains("started", rows[0]);
        Assert.Contains("lapsed", rows[1]);
        Assert.Contains(logged, l => l.Contains("InvalidOperationException"));
    }

    [Fact]
    public void A_config_with_a_problem_gives_a_launch_no_limits_but_its_block_still_starts_the_four_hours()
    {
        Config("""{"unknown":1,"limits":{"raise":{"fleetPerHour":20}}}""");
        Assert.Null(LimitRaise.Admission(folder, T0, null));
        Config("""{"limits":{"raise":{"fleetPerHour":20}}}""");
        Assert.Equal(20, LimitRaise.Admission(folder, T0 + TimeSpan.FromHours(3), null)?.PerHour);
        Assert.Equal(8, LimitRaise.Admission(folder, T0 + TimeSpan.FromHours(4), null)?.PerHour);
    }

    [Fact]
    public void Serve_watches_the_raise_every_minute_and_each_fleet_launch_reads_it_the_same_way()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(root.FullName, "AgentBridge.slnx"))) { root = root.Parent ?? throw new IOException("repository root not found"); }
        var program = File.ReadAllText(Path.Combine(root.FullName, "src", "AgentBridge.Host", "Program.cs"));
        // At the start of a line, so a call that is commented out does not count.
        Assert.Matches(@"(?m)^\s*_ = LimitRaise\.WatchAsync\(identity\.Folder, LimitRaise\.ReadEvery, hostMeter\.Time\.For\(""LimitRaise""\), agentAudit, Log, stop\.Token\);", program);
        Assert.Matches(@"(?m)^\s*FleetAdmission = \(\) => serveFolder is null \? null : LimitRaise\.Admission\(serveFolder, DateTimeOffset\.UtcNow, audit\),", program);
        Assert.Equal(TimeSpan.FromMinutes(1), LimitRaise.ReadEvery);
    }

    [Fact]
    public void No_raise_block_means_the_base_limits_and_no_stamp()
    {
        var plain = Limits("{\"enabled\":true,\"limits\":{\"fleetPerHour\":12}}");
        var effective = LimitRaise.Effective(folder, plain, T0, null);
        Assert.Equal((12, 6, null), (effective.PerHour, effective.Live, effective.Note));
        Assert.False(File.Exists(Path.Combine(folder, "limit-raise.json")));
    }

    [Fact]
    public void The_raise_is_set_only_in_the_config_file_never_through_config_set()
    {
        var output = new StringWriter();
        var error = new StringWriter();
        File.WriteAllText(Path.Combine(folder, HostSettings.FileName), "{\"version\":1}");
        foreach (var key in new[] { "agents.limits.raise.fleetPerHour", "agents.limits.raise", "agents.limits.fleetPerHour", "agents.fleetLaunch.enabled" })
        {
            Assert.NotEqual(0, ConfigCommands.Run(["config", "set", key, "60"], folder, output, error));
        }
        Assert.DoesNotContain("raise", File.ReadAllText(Path.Combine(folder, HostSettings.FileName)));
    }

    [Fact]
    public void A_valid_raise_block_reports_no_problem_so_the_route_stays_on()
    {
        var parsed = HostSettings.Parse("""{"agents":{"enabled":true,"limits":{"raise":{"fleetPerHour":20,"liveFleetWorkers":12}}}}""", "config.json").Settings;
        Assert.True(parsed.Agents.Limits.Launch.HasRaise);
        Assert.Empty(parsed.AgentsProblems);
    }

    [Fact]
    public void The_raise_block_is_read_with_unknown_keys_said_and_invalid_values_ignored()
    {
        var parsed = HostSettings.Parse("""{"agents":{"enabled":true,"limits":{"raise":{"fleetPerHour":"many","liveFleetWorkers":0,"other":1}}}}""", "config.json").Settings;
        Assert.False(parsed.Agents.Limits.Launch.HasRaise);
        Assert.Contains(parsed.AgentsProblems, p => p.Contains("raise.other"));
    }
}
