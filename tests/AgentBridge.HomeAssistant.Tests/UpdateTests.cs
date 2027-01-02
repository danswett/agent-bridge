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
    }, ha, sessions, () => null, log: m => { lock (log) { log.Add(m); } onLog?.Invoke(m); }, time: time, updates: noUpdater ? null : updater ?? updates);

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
