using System.Net;
using AgentBridge.App.Core;
using AgentBridge.Host.Core.Updates;
using Microsoft.Extensions.Time.Testing;
using Xunit;

// U5: the halt policy gates admission. A known halt refuses even when the policy is stale; without a fresh verified policy
// nothing is admitted.
public sealed class AdmissionGatesTests
{
    static HaltPolicySnapshot Policy(bool fresh, params string[] halted) =>
        new(new VerifiedHaltPolicy(1, "{}", halted), DateTimeOffset.UnixEpoch, fresh);

    [Fact]
    public void A_fresh_policy_admits_a_release_it_does_not_halt() => Assert.Null(AdmissionGates.Halt(Policy(true, "0.1.0"), "0.2.0"));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_halted_release_is_refused_fresh_or_not(bool fresh) =>
        Assert.Equal("release-halted", AdmissionGates.Halt(Policy(fresh, "0.2.0"), "0.2.0"));

    [Fact]
    public void A_stale_or_missing_policy_admits_nothing()
    {
        Assert.Equal("halt-policy-unavailable", AdmissionGates.Halt(Policy(false), "0.2.0"));
        Assert.Equal("halt-policy-unavailable", AdmissionGates.Halt(new HaltPolicySnapshot(null, null, false), "0.2.0"));
        Assert.Equal("halt-policy-unavailable", AdmissionGates.Halt(new HaltPolicySnapshot(null, null, true), "0.2.0"));
    }

    // Read with no request: a machine whose hosts never renewed the policy has none, so nothing is admitted.
    [Fact]
    public void A_machine_with_no_shared_policy_has_none()
    {
        var folder = Directory.CreateTempSubdirectory("admission-gates-").FullName;
        try
        {
            using var discovery = new ReleaseDiscovery(folder);
            Assert.Equal("halt-policy-unavailable", AdmissionGates.Halt(discovery.CachedHaltPolicy(), "0.2.0"));
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    // The observer gates on the policy its hosts renew: the release-discovery folder beside the profiles, read again on
    // every admission, so a halt another host renews is seen on the next read and a policy past its freshness admits nothing.
    [Fact]
    public async Task The_observer_gates_on_the_hosts_shared_policy_as_it_is_renewed()
    {
        var root = Directory.CreateTempSubdirectory("admission-gates-").FullName;
        try
        {
            var profile = Path.Combine(root, "profile");
            var app = Path.Combine(root, "app");
            using var github = new ListAnswer();
            var time = new FakeTimeProvider(DateTimeOffset.UtcNow - TimeSpan.FromHours(2));
            using (var first = new ReleaseDiscovery(app, github, time, random: () => 0, cdn: false))
            { await first.ReadHaltPolicyAsync((_, _) => Task.FromResult(new VerifiedHaltPolicy(1, "{}", ["0.1.1"]))); }
            Assert.Null(AgentBridge.HostLauncher.ObserverMode.HaltOf(profile, "0.1.2"));
            Assert.Equal("release-halted", AgentBridge.HostLauncher.ObserverMode.HaltOf(profile, "0.1.1"));

            time.Advance(ReleaseDiscovery.PolicyInterval + TimeSpan.FromMinutes(30));
            using (var other = new ReleaseDiscovery(app, github, time, random: () => 0, cdn: false))
            { await other.ReadHaltPolicyAsync((_, _) => Task.FromResult(new VerifiedHaltPolicy(2, "{}", ["0.1.1", "0.1.2"]))); }
            Assert.Equal("release-halted", AgentBridge.HostLauncher.ObserverMode.HaltOf(profile, "0.1.2"));
            Assert.Null(AgentBridge.HostLauncher.ObserverMode.HaltOf(profile, "0.1.3"));

            var stale = new FakeTimeProvider(DateTimeOffset.UtcNow - TimeSpan.FromHours(7));
            Directory.Delete(app, recursive: true);
            using (var old = new ReleaseDiscovery(app, github, stale, random: () => 0, cdn: false))
            { await old.ReadHaltPolicyAsync((_, _) => Task.FromResult(new VerifiedHaltPolicy(1, "{}", ["0.1.1"]))); }
            Assert.Equal("halt-policy-unavailable", AgentBridge.HostLauncher.ObserverMode.HaltOf(profile, "0.1.3"));
            Assert.Equal("release-halted", AgentBridge.HostLauncher.ObserverMode.HaltOf(profile, "0.1.1"));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    sealed class ListAnswer : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("[]"), RequestMessage = request });
    }

    // The trigger's eligibility against the profile's settings, at 03:00 Pacific (11:00 UTC in December).
    static readonly DateTimeOffset Night = new(2026, 12, 14, 11, 0, 0, TimeSpan.Zero), Noon = new(2026, 12, 14, 20, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(UpdateRequest.Explicit, """{"installHold":true}""", false, null)]
    [InlineData(UpdateRequest.Explicit, "{damaged", false, null)]
    [InlineData(UpdateRequest.Window, null, false, null)]
    [InlineData(UpdateRequest.Window, """{"installWindowStart":"02:00","installWindowEnd":"05:00"}""", false, null)]
    [InlineData(UpdateRequest.Window, """{"installWindowStart":"02:00","installWindowEnd":"05:00"}""", true, "outside-install-window")]
    [InlineData(UpdateRequest.Window, """{"installHold":true}""", false, "updates-held")]
    [InlineData(UpdateRequest.Window, "{damaged", false, "settings-unreadable")]
    [InlineData(UpdateRequest.Window, "null", false, "settings-unreadable")]
    [InlineData(UpdateRequest.Window, "<unreachable>", false, "settings-unreadable")]
    [InlineData("later", null, false, "trigger-unknown")]
    public void A_trigger_is_held_by_the_window_only_when_the_window_started_it(string trigger, string? settings, bool noon, string? refused)
    {
        var folder = Directory.CreateTempSubdirectory("admission-window-").FullName;
        try
        {
            var file = Path.Combine(folder, "work-settings.json");
            // One that cannot be reached (here a folder where the file should be) is never taken for absent.
            if (settings == "<unreachable>") { Directory.CreateDirectory(file); }
            else if (settings is not null) { File.WriteAllText(file, settings); }
            Assert.Equal(refused, AdmissionGates.Window(trigger, file, new FakeTimeProvider(noon ? Noon : Night)));
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    // The window is judged at a time taken once the settings are read, not before: here, asking the time removes the file,
    // so a time taken first would read the defaults (any time) and admit at noon.
    sealed class RemovesWhenAsked(string file) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() { File.Delete(file); return Noon; }
    }

    [Fact]
    public void The_window_is_judged_after_the_settings_are_read()
    {
        var folder = Directory.CreateTempSubdirectory("admission-window-").FullName;
        try
        {
            var file = Path.Combine(folder, "work-settings.json");
            File.WriteAllText(file, """{"installWindowStart":"02:00","installWindowEnd":"05:00"}""");
            Assert.Equal("outside-install-window", AdmissionGates.Window(UpdateRequest.Window, file, new RemovesWhenAsked(file)));
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    // A reader of the settings never blocks the app's atomic replacement of them.
    [Fact]
    public void Reading_the_settings_lets_the_app_replace_them()
    {
        var folder = Directory.CreateTempSubdirectory("admission-window-").FullName;
        try
        {
            var file = Path.Combine(folder, "work-settings.json");
            new AppPreferences().Save(file);
            using (AppPreferences.OpenShared(file))
            {
                new AppPreferences { InstallHold = true }.Save(file);
            }
            Assert.True(AppPreferences.TryLoad(file)!.InstallHold);
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    [Fact]
    public void The_observer_reads_the_profiles_app_settings() =>
        Assert.Equal(Path.Combine(Path.GetTempPath(), "app", "work-settings.json"), AgentBridge.HostLauncher.ObserverMode.SettingsOf(Path.Combine(Path.GetTempPath(), "work"), "work"));

    // Two failed activations of one release lock it out; a lost history counts as one; another release's failures do not.
    [Theory]
    [InlineData(null, null)]
    [InlineData("0.2.0", null)]
    [InlineData("0.2.0,0.2.0", "release-failed-twice")]
    [InlineData("0.3.0,0.3.0", null)]
    [InlineData("lost:0.2.0", "release-failed-twice")]
    [InlineData("lost:", null)]
    [InlineData("{damaged", null)]
    public void A_release_that_failed_twice_is_locked_out(string? journal, string? refused)
    {
        var root = Directory.CreateTempSubdirectory("admission-lockout-").FullName;
        try
        {
            var path = Path.Combine(root, ObserverRecovery.FailuresFile);
            if (journal == "{damaged") { File.WriteAllText(path, journal); }
            else if (journal is not null)
            {
                var lost = journal.StartsWith("lost:", StringComparison.Ordinal);
                var releases = (lost ? journal[5..] : journal).Split(',', StringSplitOptions.RemoveEmptyEntries);
                File.WriteAllText(path, System.Text.Json.JsonSerializer.Serialize(new ObserverRecovery.Journal(lost,
                    [.. releases.Select((r, i) => new ObserverRecovery.Failure(r, i + 1, DateTimeOffset.UnixEpoch.AddDays(1)))])));
            }
            Assert.Equal(refused, AdmissionGates.Lockout(root, "0.2.0"));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    // A journal that is there but cannot be read yet is not a lost history: it may record two failures, so admission is
    // refused until it can be read, never let through on the one failure a lost history counts.
    [Fact]
    public void A_failure_journal_that_cannot_be_read_refuses_admission()
    {
        // Holding a file open without sharing blocks its read only on Windows.
        if (!OperatingSystem.IsWindows()) { return; }

        var root = Directory.CreateTempSubdirectory("admission-lockout-").FullName;
        try
        {
            var path = Path.Combine(root, ObserverRecovery.FailuresFile);
            File.WriteAllText(path, System.Text.Json.JsonSerializer.Serialize(new ObserverRecovery.Journal(false,
                [new ObserverRecovery.Failure("0.2.0", 1, DateTimeOffset.UnixEpoch.AddDays(1)),
                    new ObserverRecovery.Failure("0.2.0", 2, DateTimeOffset.UnixEpoch.AddDays(1))])));
            using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                Assert.Equal("failure-journal-unreadable", AdmissionGates.Lockout(root, "0.2.0"));
            }
            Assert.Equal("release-failed-twice", AdmissionGates.Lockout(root, "0.2.0"));
        }
        finally { Directory.Delete(root, recursive: true); }
    }
}

