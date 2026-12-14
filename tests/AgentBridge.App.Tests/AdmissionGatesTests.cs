using AgentBridge.App.Core;
using AgentBridge.Host.Core.Updates;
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

    // The observer gates on the policy its hosts renew: the release-discovery folder beside the profiles.
    [Fact]
    public void The_observer_reads_the_hosts_shared_policy()
    {
        var repo = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(repo.FullName, "AgentBridge.slnx"))) { repo = repo.Parent ?? throw new IOException("repository root not found"); }
        var mode = File.ReadAllText(Path.Combine(repo.FullName, "src", "AgentBridge.HostLauncher", "ObserverMode.cs"));

        Assert.Contains("Halt = release => HaltOf(profileFolder, release)", mode);
        Assert.Contains("new AgentBridge.Host.Core.Updates.ReleaseDiscovery(Path.Combine(Path.GetDirectoryName(Path.GetFullPath(profileFolder))!, \"app\"))", mode);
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
            Assert.Equal(refused, AdmissionGates.Window(trigger, file, noon ? Noon : Night));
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
}

