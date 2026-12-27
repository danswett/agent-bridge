using System.Text.Json.Nodes;
using AgentBridge.Local.Updates;
using Xunit;

namespace AgentBridge.Local.Tests;

public sealed class InstallStateTests : IDisposable
{
    readonly string root = Directory.CreateTempSubdirectory("install-state-").FullName;
    static readonly DateTimeOffset Now = new(2026, 12, 18, 12, 0, 0, TimeSpan.Zero);
    static readonly VersionRef V1 = Ref("0.1.1", 'a'), V2 = Ref("0.1.2", 'b'), V3 = Ref("0.1.3", 'c');

    public void Dispose() => Directory.Delete(root, recursive: true);

    static VersionRef Ref(string version, char fill) => new(version, $"slots/{version}-{new string(fill, 64)}", new string(fill, 64));

    [Fact]
    public void The_third_failed_proof_holds_a_release_and_the_hold_expires_by_itself()
    {
        var state = new InstallState(V1).WithFailedProof("0.1.2", Now).WithFailedProof("0.1.2", Now.AddMinutes(1));
        Assert.Null(state.HeldUntil("0.1.2", Now.AddMinutes(2)));
        state = state.WithFailedProof("0.1.2", Now.AddMinutes(2)).WithFailedProof("0.1.3", Now.AddMinutes(2));
        var expiry = Now.AddMinutes(2) + InstallState.FailedProofExpiry;
        Assert.Equal(expiry, state.HeldUntil("0.1.2", Now.AddMinutes(3)));
        Assert.Equal(expiry, state.HeldUntil("0.1.2", expiry.AddTicks(-1)));
        Assert.Null(state.HeldUntil("0.1.3", Now.AddMinutes(3)));
        // Expired: the count starts again from nothing, and the stale entries leave the record.
        Assert.Null(state.HeldUntil("0.1.2", expiry));
        Assert.Equal(0, state.FailedProofsOf("0.1.2", expiry));
        Assert.Equal(new FailedProof("0.1.2", 1, expiry), Assert.Single(state.WithFailedProof("0.1.2", expiry).FailedProofs));
        // A clock set back leaves times in the future, which hold nothing.
        Assert.Null(state.HeldUntil("0.1.2", Now.AddDays(-30)));
    }

    [Fact]
    public void A_count_or_a_time_at_the_limit_the_record_accepts_neither_wraps_nor_throws()
    {
        var full = new InstallState(V1) with { FailedProofs = [new("0.1.2", int.MaxValue, Now)] };
        Assert.Equal(int.MaxValue, full.WithFailedProof("0.1.2", Now).FailedProofsOf("0.1.2", Now));
        var late = DateTimeOffset.MaxValue - TimeSpan.FromHours(1);
        var held = new InstallState(V1) with { FailedProofs = [new("0.1.2", 3, late)] };
        Assert.Equal(DateTimeOffset.MaxValue, held.HeldUntil("0.1.2", DateTimeOffset.MaxValue));
    }
    [Fact]
    public void A_newer_release_going_on_trial_ends_the_hold_on_older_ones_and_no_other()
    {
        var state = new InstallState(V1);
        foreach (var version in new[] { "0.1.2", "0.1.2", "0.1.2", "0.1.3", "0.1.9" }) { state = state.WithFailedProof(version, Now); }
        Assert.NotNull(state.OnTrial(V2).HeldUntil("0.1.2", Now));
        var trial = state.OnTrial(V3);
        Assert.Equal(V3, trial.Pending);
        Assert.Equal((0, 1, 1), (trial.FailedProofsOf("0.1.2", Now), trial.FailedProofsOf("0.1.3", Now), trial.FailedProofsOf("0.1.9", Now)));
    }

    [Theory]
    [InlineData("0.1.10", "0.1.9", 1)]
    [InlineData("0.1.15455", "0.1.15455", 0)]
    [InlineData("0.2.0", "0.10.0", -1)]
    [InlineData("0.1.5", "0.1.5-beta.1", 1)]
    [InlineData("0.1.5-alpha", "0.1.5-beta", -1)]
    [InlineData("0.1.5-beta.10", "0.1.5-beta.2", 1)]
    [InlineData("0.1.5-beta.2", "0.1.5-beta.2.1", -1)]
    [InlineData("9999999999.0.0", "0.1.0", 1)]
    [InlineData("4294967296.0.0", "4294967295.0.0", 1)]
    public void Releases_are_ordered_by_number_and_a_release_is_above_its_pre_releases(string a, string b, int order)
    {
        Assert.Equal(order, VersionRef.Order(a, b));
        Assert.Equal(-order, VersionRef.Order(b, a));
    }
}
