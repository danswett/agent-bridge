using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using AgentBridge.HomeAssistant;
using AgentBridge.Host.Core.Updates;
using Microsoft.Extensions.Time.Testing;
using Xunit;

// The machine's update entity and its Install and Check buttons, against an in-process Home
// Assistant and a stand-in for the host's updater: what is published is what the daemon's
// Publish-CopilotMqttUpdate published for the same moments (Fixtures/ha-update.json), and a press
// takes the host through a check, a download and the hand-over to its updater.
public sealed class UpdateTests : IDisposable
{
    static readonly string Machine = Contract.Machine;
    const string Releases = "https://github.com/danswett/agent-bridge/releases";
    static readonly string Slug = HaContract.MachineSlug(Machine);

    static readonly Lazy<JsonObject> Loaded = new(() =>
        (JsonObject)JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "ha-update.json")))!);
    static JsonObject Fixture => Loaded.Value;

    readonly string folder = Path.Combine(Path.GetTempPath(), "abhu-" + Guid.NewGuid().ToString("N"));
    readonly FakeHomeAssistant ha = new();
    readonly FakeSessions sessions = new();
    readonly FakeTimeProvider time = new(FakeSessions.T0);
    readonly List<string> log = [];
    readonly FakeUpdates updates = new();
    string? daemon;

    public void Dispose()
    {
        if (Directory.Exists(folder)) { Directory.Delete(folder, true); }
    }

    string StateFile => Path.Combine(folder, "ha-connector.json");

    const string AgentUser = "agent-user";
    // No updater at all: what serve passes for a read-only host.
    bool noUpdater;

    HaConnector Connector(bool check = true, IHostUpdates? updater = null, Action<string>? onLog = null) => new(new HaConnectorOptions
    {
        MachineName = Machine,
        Version = "0.0.9-host",
        StateFile = StateFile,
        CheckForUpdates = check,
        AgentUserIds = [AgentUser],
    }, ha, sessions, () => daemon, log: m => { lock (log) { log.Add(m); } onLog?.Invoke(m); }, time: time, updates: noUpdater ? null : updater ?? updates);

    async Task Pass(HaConnector c, double seconds = 1)
    {
        time.Advance(TimeSpan.FromSeconds(seconds));
        await c.TickAsync();
    }

    // Started, the buttons pinned onto the dashboard's ids, and the first check taken.
    async Task<HaConnector> Ready(bool check = true, Action<string>? onLog = null)
    {
        var c = Connector(check, onLog: onLog);
        await Pass(c);
        await Pass(c, 2);
        await Pass(c, 6);
        return c;
    }

    static string Button(string key) => HaContract.MachineEntityId("button", key, Slug);

    async Task Press(HaConnector c, string key)
    {
        c.Observe(ha.Press(Button(key)));
        await Pass(c, 0.01);
    }

    // The background update has finished what it can do now (a gate holds it, or it is done).
    // Ends as soon as it has: the time allowed is only for a runner under load, where the update's
    // own thread can be held up for seconds (a full solution run, #466).
    async Task Settle(HaConnector c, Func<bool> until, [CallerMemberName] string phase = "")
    {
        var started = DateTime.UtcNow;
        var deadline = started + TimeSpan.FromSeconds(10);
        long longestGap = 0;
        var last = Stopwatch.GetTimestamp();
        while (!until() && DateTime.UtcNow < deadline)
        {
            await Task.Delay(10);
            var now = Stopwatch.GetTimestamp();
            longestGap = Math.Max(longestGap, now - last);
            last = now;
        }
        Assert.True(until(), Diagnosis("Settle", phase, started, longestGap));
        await Pass(c, 0.01);
    }

    // Passes until what the passes publish shows the update beside them has got there.
    async Task PassUntil(HaConnector c, Func<bool> until, [CallerMemberName] string phase = "")
    {
        var started = DateTime.UtcNow;
        long longestGap = 0;
        var last = Stopwatch.GetTimestamp();
        for (var i = 0; i < 200 && !until(); i++)
        {
            await Task.Delay(10);
            await Pass(c, 0.01);
            var now = Stopwatch.GetTimestamp();
            longestGap = Math.Max(longestGap, now - last);
            last = now;
        }
        Assert.True(until(), Diagnosis("PassUntil", phase, started, longestGap));
    }

    string[] LogSnapshot()
    {
        lock (log) { return [.. log]; }
    }

    // What a failed wait reports, so a flip on a runner names its own cause (#409).
    string Diagnosis(string wait, string phase, DateTime started, long longestGapTicks)
    {
        ThreadPool.GetAvailableThreads(out var workers, out _);
        ThreadPool.GetMaxThreads(out var maxWorkers, out _);
        var lines = LogSnapshot();
        return $"the update beside the passes did not get there ({wait} in {phase}, waited {(DateTime.UtcNow - started).TotalSeconds:0.0} s, "
            + $"longest gap between looks {TimeSpan.FromSeconds((double)longestGapTicks / Stopwatch.Frequency).TotalMilliseconds:0} ms, "
            + $"thread pool busy {maxWorkers - workers} of {maxWorkers}, queued {ThreadPool.PendingWorkItemCount}, "
            + $"applied {updates.Applied.Count}, downloaded {updates.Downloaded.Count}). "
            + $"Connector log ({lines.Length}, last 20):{Environment.NewLine}{string.Join(Environment.NewLine, lines.TakeLast(20))}";
    }

    JsonObject State => JsonNode.Parse(ha.Retained[HaContract.UpdateStateTopic(Slug)])!.AsObject();
    JsonObject Attributes => JsonNode.Parse(ha.Retained[HaContract.UpdateAttributesTopic(Slug)])!.AsObject();
    string Stage => Attributes["stage"]!.GetValue<string>();

    static IReadOnlyList<Published> Recorded(string name) =>
        [.. Fixture["updates"]![name]!.AsArray().Select(p => Published.FromFixture(p!.AsObject()))];

    // The state and attributes publications of a recorded moment.
    static (Published State, Published Attributes) Moment(string name)
    {
        var recorded = Recorded(name);
        return (recorded.Single(p => p.Topic == HaContract.UpdateStateTopic(Slug)), recorded.Single(p => p.Topic == HaContract.UpdateAttributesTopic(Slug)));
    }

    void AssertMoment(string name)
    {
        var (state, attributes) = Moment(name);
        Contract.Equal(state, new Published(state.Topic, ha.Retained[state.Topic], true));
        Contract.Equal(attributes, new Published(attributes.Topic, ha.Retained[attributes.Topic], true));
    }

    static UpdateRelease Release(string version = "0.2.0") => new(version, Fixture["notes"]!.GetValue<string>(), Releases);

    [Fact]
    public void The_entity_and_its_buttons_are_the_daemons_at_every_moment_of_an_update()
    {
        var notes = Fixture["notes"]!.GetValue<string>();
        var moments = new (string Name, JsonObject State, JsonObject Attributes)[]
        {
            ("available", HaPayloads.UpdateState("0.1.0", "0.2.0", Releases, notes, false, null), HaPayloads.UpdateAttributes()),
            ("checking", HaPayloads.UpdateState("0.1.0", "0.2.0", Releases, "", true, null), HaPayloads.UpdateAttributes("checking")),
            ("downloading", HaPayloads.UpdateState("0.1.0", "0.2.0", Releases, "", true, 0.424), HaPayloads.UpdateAttributes("downloading")),
            ("unknown", HaPayloads.UpdateState("0.1.0", null, null, "The latest release could not be established: rate limited", false, null), HaPayloads.UpdateAttributes()),
            ("current", HaPayloads.UpdateState("0.1.0", "0.1.0", null, "", false, null), HaPayloads.UpdateAttributes("current", "Checked just now; 0.1.0 is the latest release.")),
            ("completed", HaPayloads.UpdateState("0.2.0", "0.2.0", Releases, "", false, null), HaPayloads.UpdateAttributes("completed", "Updated to 0.2.0")),
        };
        var (updateTopic, updateConfig) = HaContract.UpdateConfig(Slug, Machine);
        foreach (var (name, state, attributes) in moments)
        {
            Contract.Equal(Recorded(name),
            [
                new Published(updateTopic, HaContract.Serialize(updateConfig), true),
                new Published(HaContract.UpdateStateTopic(Slug), HaContract.Serialize(state), true),
                new Published(HaContract.UpdateAttributesTopic(Slug), HaContract.Serialize(attributes), true),
                .. HaContract.UpdateButtonConfigs(Slug, Machine).Select(b => new Published(b.Topic, HaContract.Serialize(b.Config), true)),
            ]);
        }
        Assert.Equal(2000, HaPayloads.UpdateState("0.1.0", "0.2.0", null, notes, false, null)["release_summary"]!.GetValue<string>().Length);
    }

    [Fact]
    public async Task A_copy_its_updater_did_not_install_reports_its_version_and_offers_no_buttons()
    {
        foreach (var button in HaContract.UpdateButtonConfigs(Slug, Machine)) { ha.Seed(button.Topic, HaContract.Serialize(button.Config)); }
        updates.Installed = null;
        await using var c = await Ready();
        foreach (var button in HaContract.UpdateButtonConfigs(Slug, Machine)) { Assert.False(ha.Retained.ContainsKey(button.Topic), button.Topic); }
        Assert.Equal("0.0.9-host", State["latest_version"]!.GetValue<string>());
        Assert.Equal("0.0.9-host", State["installed_version"]!.GetValue<string>());
        Assert.Equal(0, updates.Checks);
        Assert.DoesNotContain(c.WatchedEntities(), e => e.Contains("update", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_read_only_host_given_no_updater_withdraws_both_buttons_and_looks_nothing_up()
    {
        foreach (var button in HaContract.UpdateButtonConfigs(Slug, Machine)) { ha.Seed(button.Topic, HaContract.Serialize(button.Config)); }
        noUpdater = true;
        await using var c = await Ready();
        foreach (var button in HaContract.UpdateButtonConfigs(Slug, Machine)) { Assert.False(ha.Retained.ContainsKey(button.Topic), button.Topic); }
        Assert.Equal("0.0.9-host", State["latest_version"]!.GetValue<string>());
        Assert.Equal(0, updates.Checks);
    }

    [Fact]
    public async Task An_agents_press_of_Install_starts_nothing_and_says_a_person_must_press_it()
    {
        updates.Newer = Release();
        await using var c = await Ready();
        c.Observe(ha.Press(Button("install_update"), AgentUser));
        await Pass(c, 0.01);
        await Pass(c);
        var (_, data) = Assert.Single(ha.NotifiedNow());
        Assert.Equal($"Bridge update not started on {Machine}", data["title"]!.GetValue<string>());
        Assert.Contains("A person must press Install", data["message"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Equal($"agent_bridge_update_{Slug}", data["notification_id"]!.GetValue<string>());
        Assert.Equal(1, updates.Checks);
        Assert.Empty(updates.Downloaded);
        Assert.Empty(updates.Applied);
        Assert.Equal("", Stage);
        // An agent may still ask for a check; and a person's press goes ahead.
        c.Observe(ha.Press(Button("check_updates"), AgentUser));
        await Pass(c, 0.01);
        await Pass(c);
        Assert.Equal(2, updates.Checks);
        await Press(c, "install_update");
        await Settle(c, () => updates.Applied.Count == 1);
    }

    [Fact]
    public async Task Update_checks_turned_off_look_nothing_up_and_offer_no_buttons()
    {
        await using var c = await Ready(check: false);
        foreach (var button in HaContract.UpdateButtonConfigs(Slug, Machine)) { Assert.False(ha.Retained.ContainsKey(button.Topic), button.Topic); }
        Assert.Equal("0.0.9-host", State["latest_version"]!.GetValue<string>());
        await Pass(c, TimeSpan.FromHours(2).TotalSeconds);
        Assert.Equal(0, updates.Checks);
    }

    [Fact]
    public async Task An_installed_host_serves_both_buttons_on_the_dashboards_ids_and_says_what_the_check_found()
    {
        updates.Newer = Release();
        await using var c = await Ready();
        foreach (var key in new[] { "install_update", "check_updates" }) { Assert.True(ha.Exists(Button(key)), key); }
        // Never withdrawn on the way: Home Assistant would drop the entity, and the dashboard's id with it.
        foreach (var button in HaContract.UpdateButtonConfigs(Slug, Machine)) { Assert.DoesNotContain(ha.Log, p => p.Topic == button.Topic && p.Payload.Length == 0); }
        Assert.Contains(Button("install_update"), c.WatchedEntities());
        AssertMoment("available");
        Assert.Equal(1, updates.Checks);
    }

    [Fact]
    public async Task Until_the_first_check_answers_the_version_installed_is_reported_as_current()
    {
        var gate = updates.CheckGate = new TaskCompletionSource<UpdateRelease?>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var c = await Ready();
        Assert.Equal("0.1.0", State["installed_version"]!.GetValue<string>());
        Assert.Equal("0.1.0", State["latest_version"]!.GetValue<string>());
        gate.SetResult(Release());
        await PassUntil(c, () => State["latest_version"]!.GetValue<string>() == "0.2.0");
    }

    [Fact]
    public async Task The_feed_is_asked_on_the_interval_and_sooner_after_it_could_not_be_reached()
    {
        await using var c = await Ready();
        Assert.Equal(1, updates.Checks);
        await Pass(c, TimeSpan.FromMinutes(29).TotalSeconds);
        Assert.Equal(1, updates.Checks);
        await Pass(c, TimeSpan.FromMinutes(2).TotalSeconds);
        Assert.Equal(2, updates.Checks);

        updates.CheckFails = new HttpRequestException("rate limited");
        await Pass(c, TimeSpan.FromMinutes(31).TotalSeconds);
        await Pass(c);
        Assert.Equal(3, updates.Checks);
        await Pass(c, TimeSpan.FromMinutes(6).TotalSeconds);
        Assert.Equal(4, updates.Checks);
    }

    [Fact]
    public async Task A_check_that_never_answers_counts_as_one_that_could_not_reach_the_feed()
    {
        updates.CheckGate = new TaskCompletionSource<UpdateRelease?>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var c = await Ready();
        Assert.Equal(1, updates.Checks);
        await Pass(c, TimeSpan.FromMinutes(2).TotalSeconds);
        await Pass(c);
        Assert.False(State.ContainsKey("latest_version"));
        Assert.StartsWith("The latest release could not be established", State["release_summary"]!.GetValue<string>(), StringComparison.Ordinal);
        await Pass(c, TimeSpan.FromMinutes(6).TotalSeconds);
        await Pass(c);
        Assert.Equal(2, updates.Checks);
        Assert.Equal("0.1.0", State["latest_version"]!.GetValue<string>());
    }

    [Fact]
    public async Task A_check_whose_request_timed_out_is_one_that_could_not_reach_the_feed()
    {
        await using var c = await Ready();
        updates.CheckCancels = true;
        await Press(c, "check_updates");
        await Pass(c);
        Assert.False(State.ContainsKey("latest_version"));
        Assert.Equal("The latest release could not be established: the request timed out", State["release_summary"]!.GetValue<string>());
        updates.CheckCancels = false;
        await Pass(c, TimeSpan.FromMinutes(6).TotalSeconds);
        await Pass(c);
        Assert.Equal("0.1.0", State["latest_version"]!.GetValue<string>());
    }

    [Fact]
    public async Task A_press_of_Check_during_a_check_already_under_way_is_answered_by_a_check_of_its_own()
    {
        var gate = updates.CheckGate = new TaskCompletionSource<UpdateRelease?>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var c = await Ready();
        await Press(c, "check_updates");
        await Pass(c);
        Assert.Equal(1, updates.Checks);
        gate.SetResult(null);
        await PassUntil(c, () => updates.Checks == 2);
        await Pass(c);
        Assert.Equal("current", Stage);
    }

    [Fact]
    public async Task A_check_that_could_not_reach_the_feed_still_says_so_after_agent_ha_bridge_had_the_machine()
    {
        updates.CheckFails = new HttpRequestException("rate limited");
        await using var c = await Ready();
        Assert.False(State.ContainsKey("latest_version"));
        daemon = "agent-ha-bridge's daemon (pid 4321)";
        await Pass(c);
        daemon = null;
        await Pass(c);
        Assert.True(c.Started);
        Assert.False(State.ContainsKey("latest_version"));
        Assert.Equal("The latest release could not be established: rate limited", State["release_summary"]!.GetValue<string>());
    }

    [Fact]
    public async Task A_check_begun_before_an_install_answering_after_it_ended_is_not_laid_over_what_the_install_found()
    {
        var gate = updates.CheckGate = new TaskCompletionSource<UpdateRelease?>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var c = await Ready();
        updates.Newer = Release();
        updates.DownloadFails = new IOException("disk full");
        await Press(c, "install_update");
        await Settle(c, () => Stage == "failed");
        Assert.Equal("0.2.0", State["latest_version"]!.GetValue<string>());
        // The check begun at start, before the install, answers only now, with older news.
        gate.SetResult(null);
        await Pass(c);
        await Pass(c);
        Assert.Equal("0.2.0", State["latest_version"]!.GetValue<string>());
    }

    [Fact]
    public async Task A_check_that_cannot_reach_the_feed_says_why_and_is_not_called_a_failed_update()
    {
        updates.ReleasesUrl = null;
        updates.CheckFails = new HttpRequestException("rate limited");
        await using var c = await Ready();
        await Press(c, "check_updates");
        await Pass(c);
        AssertMoment("unknown");
        Assert.Empty(ha.NotifiedNow());
    }

    // #3441: a press that reused a stale release list missed a release, and one that found nothing
    // newer, or failed as the last check had, printed no result line.
    [Fact]
    public async Task A_press_of_Check_revalidates_and_reports_a_release_a_background_check_did_not_see()
    {
        updates.NewerOnPress = Release("0.2.0");
        await using var c = await Ready();
        await Pass(c, TimeSpan.FromHours(7).TotalSeconds);
        Assert.Equal((0, "0.1.0"), (updates.Pressed, State["latest_version"]!.GetValue<string>()));

        await Press(c, "check_updates");
        await PassUntil(c, () => State["latest_version"]?.GetValue<string>() == "0.2.0");

        Assert.Equal(1, updates.Pressed);
        Assert.Contains("Home Assistant connector: update check pressed: 0.2.0 is newer than 0.1.0, installed here", LogSnapshot());
    }

    [Fact]
    public async Task Check_then_Install_installs_the_release_only_revalidation_can_see()
    {
        var fresh = updates.NewerOnPress = Release();
        await using var c = await Ready();
        await Press(c, "check_updates");
        await PassUntil(c, () => State["latest_version"]?.GetValue<string>() == fresh.Version);

        await Press(c, "install_update");
        await Settle(c, () => updates.Applied.Count == 1 || Stage == "current");

        Assert.Same(fresh, Assert.Single(updates.Downloaded));
        Assert.Same(fresh, Assert.Single(updates.Applied));
        Assert.Equal(2, updates.Pressed);
        Assert.Contains("Home Assistant connector: self-update: restarting into 0.2.0", LogSnapshot());
        Assert.DoesNotContain(LogSnapshot(), m => m.Contains("is already installed", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_background_recheck_after_Check_keeps_the_cache_but_Install_still_revalidates()
    {
        var fresh = updates.NewerOnPress = Release();
        await using var c = await Ready();
        await Press(c, "check_updates");
        await PassUntil(c, () => State["latest_version"]?.GetValue<string>() == fresh.Version);
        var checks = updates.Checks;

        await Pass(c, TimeSpan.FromHours(1).TotalSeconds);
        await PassUntil(c, () => State["latest_version"]?.GetValue<string>() == updates.Installed);

        Assert.Equal(checks + 1, updates.Checks);
        Assert.Equal(1, updates.Pressed);
        await Press(c, "install_update");
        await Settle(c, () => updates.Applied.Count == 1 || Stage == "current");
        Assert.Same(fresh, Assert.Single(updates.Applied));
        Assert.Equal(2, updates.Pressed);
        Assert.Contains("Home Assistant connector: self-update: restarting into 0.2.0", LogSnapshot());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Install_without_a_prior_Check_keeps_the_cached_path_and_reports_its_result(bool cachedNewer)
    {
        updates.NewerOnPress = Release("0.3.0");
        updates.Newer = cachedNewer ? Release() : null;
        await using var c = await Ready();

        await Press(c, "install_update");
        await Settle(c, () => cachedNewer ? updates.Applied.Count == 1 : ha.NotifiedNow().Count == 1);

        Assert.Equal(0, updates.Pressed);
        Assert.Equal(2, updates.Checks);
        if (cachedNewer)
        {
            Assert.Same(updates.Newer, Assert.Single(updates.Applied));
            Assert.Contains("Home Assistant connector: self-update: restarting into 0.2.0", LogSnapshot());
        }
        else
        {
            Assert.Empty(updates.Downloaded);
            Assert.Empty(updates.Applied);
            Assert.Contains("Home Assistant connector: self-update: 0.1.0 is already installed, and it is the latest release", LogSnapshot());
            Assert.Contains(ha.NotifiedNow(), n => n.Data["title"]!.GetValue<string>() == $"No newer bridge release on {Machine}");
        }
    }

    [Fact]
    public async Task A_press_of_Check_that_finds_nothing_newer_says_so_in_the_log()
    {
        await using var c = await Ready();
        await Press(c, "check_updates");
        await Pass(c);

        Assert.Contains("Home Assistant connector: update check pressed: no newer release; 0.1.0, installed here, is the latest", LogSnapshot());
    }

    [Fact]
    public async Task A_press_of_Check_that_fails_as_the_last_check_did_still_says_so_in_the_log()
    {
        updates.CheckFails = new HttpRequestException("rate limited");
        await using var c = await Ready();
        Assert.Contains("Home Assistant connector update check failed: rate limited", LogSnapshot());

        await Press(c, "check_updates");
        await Pass(c);

        Assert.Contains("Home Assistant connector: update check pressed: failed: rate limited", LogSnapshot());
    }

    [Fact]
    public async Task A_press_of_Check_during_an_install_says_in_the_log_why_it_was_not_checked()
    {
        updates.Newer = Release();
        updates.DownloadGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var c = await Ready();
        await Press(c, "install_update");
        await Settle(c, () => updates.Downloaded.Count == 1);

        await Press(c, "check_updates");

        Assert.Contains("Home Assistant connector: update check pressed: not checked, as an update is under way here and reports what it finds", LogSnapshot());
        updates.DownloadGate.SetResult();
        await Settle(c, () => updates.Applied.Count == 1);
    }

    [Fact]
    public async Task A_Check_queued_behind_a_background_check_that_finishes_during_an_install_still_reports_why_it_was_not_checked()
    {
        var check = updates.CheckGate = new TaskCompletionSource<UpdateRelease?>(TaskCreationOptions.RunContinuationsAsynchronously);
        updates.Newer = Release();
        updates.DownloadGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var c = await Ready();
        await Press(c, "check_updates");
        Assert.Equal(1, updates.Checks);
        await Press(c, "install_update");
        await Settle(c, () => updates.Downloaded.Count == 1);

        check.SetResult(null);
        await PassUntil(c, () => LogSnapshot().Any(m => m.Contains("update check pressed: not checked", StringComparison.Ordinal)));

        Assert.Equal(2, updates.Checks);
        Assert.Contains("Home Assistant connector: update check pressed: not checked, as an update is under way here and reports what it finds", LogSnapshot());
        updates.DownloadGate.SetResult();
        await Settle(c, () => updates.Applied.Count == 1);
    }

    [Fact]
    public async Task A_press_of_Check_on_a_current_host_answers_for_itself_for_ten_minutes()
    {
        updates.ReleasesUrl = null;
        await using var c = await Ready();
        Assert.Equal("", Stage);
        await Press(c, "check_updates");
        await Pass(c);
        Assert.Equal(2, updates.Checks);
        AssertMoment("current");
        await Pass(c, TimeSpan.FromMinutes(9).TotalSeconds);
        Assert.Equal("current", Stage);
        await Pass(c, TimeSpan.FromMinutes(2).TotalSeconds);
        Assert.Equal("", Stage);
    }

    [Fact]
    public async Task A_check_that_finds_a_newer_release_after_one_that_found_none_is_no_longer_current()
    {
        await using var c = await Ready();
        await Press(c, "check_updates");
        await Pass(c);
        Assert.Equal("current", Stage);
        updates.Newer = Release();
        await Press(c, "check_updates");
        await Pass(c);
        Assert.Equal("", Stage);
        Assert.Equal("0.2.0", State["latest_version"]!.GetValue<string>());
    }

    [Fact]
    public async Task A_check_that_cannot_reach_the_feed_after_one_that_found_none_is_no_longer_current()
    {
        await using var c = await Ready();
        await Press(c, "check_updates");
        await Pass(c);
        Assert.Equal("current", Stage);
        updates.CheckFails = new HttpRequestException("rate limited");
        await Press(c, "check_updates");
        await Pass(c);
        Assert.Equal("", Stage);
        Assert.False(State.ContainsKey("latest_version"));
    }
}

// The host's updater, standing in: what it finds, and gates to hold a check or a download where a
// test wants to look.
internal sealed class FakeUpdates : IHostUpdates
{
    public string? Installed { get; set; } = "0.1.0";
    public string? ReleasesUrl { get; set; } = "https://github.com/danswett/agent-bridge/releases";
    public UpdateRelease? Newer { get; set; }
    public Exception? CheckFails { get; set; }
    // Ends cancelled, as an HttpClient timeout does.
    public bool CheckCancels { get; set; }
    public TaskCompletionSource<UpdateRelease?>? CheckGate { get; set; }
    public TaskCompletionSource? DownloadGate { get; set; }
    public Exception? DownloadFails { get; set; }
    public Exception? ApplyFails { get; set; }
    public int Checks;
    // What only a check that revalidates the release list finds (#3441): a release published
    // since the copy a background check may reuse.
    public UpdateRelease? NewerOnPress { get; set; }
    public int Pressed;
    public volatile bool Reported;
    public List<UpdateRelease> Downloaded { get; } = [];
    public List<UpdateRelease> Applied { get; } = [];

    public Task<UpdateRelease?> CheckAsync(CancellationToken cancellationToken, bool pressed)
    {
        if (!pressed || NewerOnPress is not { } fresh) { return CheckAsync(cancellationToken); }
        Interlocked.Increment(ref Checks);
        Interlocked.Increment(ref Pressed);
        return Task.FromResult<UpdateRelease?>(fresh);
    }

    public Task<UpdateRelease?> CheckAsync(CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref Checks);
        if (CheckGate is { } gate)
        {
            CheckGate = null;
            return gate.Task.WaitAsync(cancellationToken);
        }
        if (CheckCancels) { return Task.FromCanceled<UpdateRelease?>(new CancellationToken(true)); }
        return CheckFails is { } e ? Task.FromException<UpdateRelease?>(e) : Task.FromResult(Newer);
    }

    public async Task DownloadAsync(UpdateRelease release, Action<int> progress, CancellationToken cancellationToken)
    {
        lock (Downloaded) { Downloaded.Add(release); }
        if (DownloadFails is { } e) { throw e; }
        progress(42);
        Reported = true;
        if (DownloadGate is { } gate) { await gate.Task.WaitAsync(cancellationToken); }
        progress(100);
    }

    // Whether what the update would end is safe to end: held until released, or refused.
    public TaskCompletionSource? ReadyGate { get; set; }
    public Exception? NotReady { get; set; }
    public int ReadyAsked;

    public async Task ReadyAsync(CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref ReadyAsked);
        if (ReadyGate is { } gate) { await gate.Task.WaitAsync(cancellationToken); }
        if (NotReady is { } e) { throw e; }
    }

    public void ApplyAndRestart(UpdateRelease release)
    {
        if (ApplyFails is { } e) { throw e; }
        lock (Applied) { Applied.Add(release); }
    }
}
