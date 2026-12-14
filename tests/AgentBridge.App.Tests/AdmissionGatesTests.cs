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
}
