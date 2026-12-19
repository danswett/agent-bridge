using System.Text.Json.Nodes;
using AgentBridge.HomeAssistant;
using AgentBridge.Host.Core.Updates;
using Microsoft.Extensions.Time.Testing;
using Xunit;

// #8411: no update is checked for, offered, started or reported through Home Assistant. What an
// earlier bridge or an older state file still carries of that path gets the same answer every time:
// the buttons are taken away, a press of one is read by nothing, and a recorded attempt is dropped
// untold. The machine's update entity stays, saying only which version runs.
public sealed class UpdatePathRemovedTests : IDisposable
{
    static readonly string Machine = Contract.Machine;
    static readonly string Slug = Contract.Slug;

    readonly string folder = Path.Combine(Path.GetTempPath(), "abhr-" + Guid.NewGuid().ToString("N"));
    readonly FakeHomeAssistant ha = new();
    readonly FakeSessions sessions = new();
    readonly FakeTimeProvider time = new(FakeSessions.T0);
    readonly List<string> log = [];

    public void Dispose()
    {
        if (Directory.Exists(folder)) { Directory.Delete(folder, true); }
    }

    string StateFile => Path.Combine(folder, "ha-connector.json");

    // Given the updater serve handed it before, with an installed copy and a newer release to offer: it is asked nothing.
    readonly Updater updater = new();

    HaConnector Connector() => new(new HaConnectorOptions { MachineName = Machine, Version = "0.1.0", StateFile = StateFile },
        ha, sessions, () => null, log: m => { lock (log) { log.Add(m); } }, time: time, updates: updater);

    sealed class Updater : IHostUpdates
    {
        public int Asked;
        T Ask<T>(T answer) { Interlocked.Increment(ref Asked); return answer; }
        public string? Installed => Ask("0.0.9");
        public string? ReleasesUrl => Ask("https://example.invalid/releases");
        public Task<UpdateRelease?> CheckAsync(CancellationToken cancellationToken) => Ask(Task.FromResult<UpdateRelease?>(new("0.2.0", null, null)));
        public Task DownloadAsync(UpdateRelease release, Action<int> progress, CancellationToken cancellationToken) => Ask(Task.CompletedTask);
        public void ApplyAndRestart(UpdateRelease release) => Ask(0);
    }

    async Task Run(HaConnector c, int seconds)
    {
        for (var t = 0; t < seconds; t++)
        {
            time.Advance(TimeSpan.FromSeconds(1));
            await c.TickAsync();
        }
    }

    // The daemon's own Install and Check buttons, as its contract records them after the entity.
    static IReadOnlyList<Published> DaemonButtons => [.. Contract.Publications("update").Skip(3)];
    static string Button(string key) => HaContract.MachineEntityId("button", key, Slug);

    JsonObject State => JsonNode.Parse(ha.Retained[HaContract.UpdateStateTopic(Slug)])!.AsObject();

    void AssertNothingWasStarted()
    {
        Assert.Equal(0, updater.Asked);
        Assert.Empty(ha.NotifiedNow());
        Assert.DoesNotContain(ha.Services, s => s.Service.StartsWith("persistent_notification", StringComparison.Ordinal));
        lock (log) { Assert.DoesNotContain(log, l => l.Contains("update", StringComparison.OrdinalIgnoreCase)); }
        // Said once, at the start, and never again: the version this host runs, as current, with nothing in progress.
        Assert.Single(ha.To(HaContract.UpdateStateTopic(Slug)));
        Assert.Equal("0.1.0", State["installed_version"]!.GetValue<string>());
        Assert.Equal("0.1.0", State["latest_version"]!.GetValue<string>());
        Assert.False(State["in_progress"]!.GetValue<bool>());
        Assert.False(State.ContainsKey("release_url"));
        Assert.Equal(HaContract.Serialize(HaPayloads.UpdateAttributes()), ha.Retained[HaContract.UpdateAttributesTopic(Slug)]);
    }

    [Fact]
    public async Task The_machine_reports_the_version_it_runs_as_current_and_watches_for_no_press()
    {
        await using var c = Connector();
        await Run(c, 120);

        Assert.True(ha.Exists(HaContract.MachineEntityId("update", "update", Slug)));
        Assert.DoesNotContain(c.WatchedEntities(), e => e.Contains("update", StringComparison.Ordinal));
        Assert.Equal(0, ha.ReadsOf(Button("install_update")) + ha.ReadsOf(Button("check_updates")));
        AssertNothingWasStarted();
    }

    [Fact]
    public async Task The_buttons_an_earlier_bridge_left_are_withdrawn_and_a_press_of_one_starts_nothing()
    {
        Assert.Equal(["install_update", "check_updates"], DaemonButtons.Select(b => b.Topic.Split('/')[3]));
        foreach (var button in DaemonButtons) { ha.Seed(button.Topic, button.Payload); }
        // Wherever Home Assistant put them: the daemon pins them onto the dashboard's ids, a fresh broker does not.
        var install = ha.Registry[$"agent_bridge_{Slug}_install_update"];
        var check = ha.Registry[$"agent_bridge_{Slug}_check_updates"];
        // Pressed while nothing ran, and again once this host has started: an older peer's or a person's.
        var before = new[] { ha.Press(install), ha.Press(check, "agent-user") };

        await using var c = Connector();
        foreach (var press in before) { c.Observe(press); }
        await Run(c, 10);

        foreach (var button in DaemonButtons) { Assert.False(ha.Retained.ContainsKey(button.Topic), button.Topic); }
        Assert.DoesNotContain(ha.Registry.Keys, id => id.EndsWith("_install_update", StringComparison.Ordinal) || id.EndsWith("_check_updates", StringComparison.Ordinal));
        // A press that still arrives (a watch that reports it late) is read by nothing, each time.
        foreach (var press in before) { c.Observe(press); }
        await Run(c, 60);
        Assert.Equal(0, new[] { install, check, Button("install_update"), Button("check_updates") }.Sum(ha.ReadsOf));
        AssertNothingWasStarted();
    }

    [Fact]
    public async Task An_update_attempt_an_older_host_recorded_is_dropped_without_a_notice()
    {
        Directory.CreateDirectory(folder);
        File.WriteAllText(StateFile, $$"""
            {"update":{"target":"0.1.0","before":"0.0.9","at":"{{FakeSessions.T0.AddMinutes(-1):o}}","url":"https://example.invalid/releases"},"retiring":[],"starting":[]}
            """);

        await using (var c = Connector()) { await Run(c, 60); }

        AssertNothingWasStarted();
        var kept = JsonNode.Parse(File.ReadAllText(StateFile))!.AsObject();
        Assert.False(kept.ContainsKey("update"));
        Assert.True(kept.ContainsKey("retiring"));
    }
}
