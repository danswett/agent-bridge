using System.Text.Json;
using AgentBridge.Host;
using AgentBridge.Roster;
using Xunit;

// #55 R3b (#1359): which peers security.roster "enforce" lets run an op. The channel side (the refusal, XX, IK and early
// requests) is AgentBridge.Transport.Tests.RosterGateTests; this is the roster's answer to it.
public sealed class HostRosterGateTests
{
    readonly World w = new();

    public HostRosterGateTests() { w.Genesis(); w.Add("B", "G", "B", "G"); }

    [Fact]
    public void With_no_roster_every_device_is_refused()
    {
        var gate = new HostRosterGate(() => null);
        Assert.False(gate.Allows(w.Id("G"), "hello"));
        Assert.False(gate.Allows(w.Id("B"), "sessions.list"));
    }

    [Fact]
    public void A_device_the_roster_does_not_list_is_refused_and_a_listed_one_is_served()
    {
        var gate = new HostRosterGate(() => w.Verifier("G", "B"));
        Assert.True(gate.Allows(w.Id("G"), "sessions.list"));
        Assert.True(gate.Allows(w.Id("B"), "sessions.list"));
        Assert.False(gate.Allows(w.Id("X"), "sessions.list"));
        Assert.False(gate.Allows("not-a-device-id", "hello"));
    }

    [Fact]
    public void A_removed_device_is_refused()
    {
        w.Remove("R", "G", "B", "B");
        var gate = new HostRosterGate(() => w.Verifier());
        Assert.True(gate.Allows(w.Id("G"), "hello"));
        Assert.False(gate.Allows(w.Id("B"), "hello"));
    }

    [Fact]
    public void Default_folder_trust_requires_a_pinned_person_past_probation_and_ends_on_removal()
    {
        w.Add("H", "G", "H", "B", kind: "host");
        var verifier = w.Verifier();
        var gate = new HostRosterGate(() => verifier);
        Assert.True(gate.IsPerson(w.Id("G")));
        Assert.False(gate.IsPerson(w.Id("B")));
        w.Now += RosterVerifier.Probation + TimeSpan.FromHours(1);
        Assert.True(gate.IsPerson(w.Id("B")));
        Assert.False(gate.IsPerson(w.Id("H")));
        Assert.False(new HostRosterGate(() => null).IsPerson(w.Id("G")));
        w.Remove("R", "G", "B", "H");
        w.Feed(verifier, "R");
        Assert.False(gate.IsPerson(w.Id("B")));
    }

    [Fact]
    public void Default_folder_trust_refuses_a_person_after_an_accepted_sibling_add_shares_its_key()
    {
        var verifier = new RosterVerifier(w.AccountId, w.GenerationId, () => w.Now) { AcceptHostSign = true };
        Assert.All(w.Feed(verifier, "G", "B"), result => Assert.Equal(Verdict.Accepted, result.Verdict));
        var gate = new HostRosterGate(() => verifier);
        w.Now += RosterVerifier.Probation + TimeSpan.FromHours(1);
        Assert.True(gate.IsPerson(w.Id("B")));

        w.AddHostV2("H", "G", "H", "G", hostSignOf: "B");
        Assert.Equal(Verdict.Accepted, Assert.Single(w.Feed(verifier, "H")).Verdict);
        Assert.True(verifier.State.Active.ContainsKey(w.Id("B")));
        Assert.True(verifier.State.Active.ContainsKey(w.Id("H")));
        Assert.DoesNotContain(w.Id("B"), verifier.Held);
        Assert.False(gate.IsPerson(w.Id("B")));
        Assert.True(gate.IsPerson(w.Id("G")));
        Assert.True(gate.Allows(w.Id("B"), "sessions.list"));
    }

    [Fact]
    public async Task An_authorization_waits_for_a_roster_refresh_and_observes_its_removal()
    {
        var verifier = w.Verifier();
        using var entered = new ManualResetEventSlim();
        using var completed = new ManualResetEventSlim();
        var gate = new HostRosterGate(() => { entered.Set(); return verifier; });
        var peer = w.Id("B");
        Task<bool> check;
        bool completedDuringRefresh;
        lock (verifier)
        {
            check = Task.Run(() => { var result = gate.Allows(peer, "sessions.list"); completed.Set(); return result; });
            Assert.True(entered.Wait(TimeSpan.FromSeconds(10)));
            completedDuringRefresh = completed.Wait(TimeSpan.FromMilliseconds(100));
            w.Remove("R", "G", "B", "B");
            Assert.Equal(Verdict.Accepted, Assert.Single(w.Feed(verifier, "R")).Verdict);
        }
        var allowed = await check.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.False(completedDuringRefresh, "authorization read the verifier while a roster refresh held its lock");
        Assert.False(allowed);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Default_folder_trust_refuses_accepted_sibling_adds_with_colliding_keys(bool personFirst)
    {
        w.AddV3("P", "G", "P", "B", World.Keys("Q").Sign);
        w.Add("Q", "G", "Q", "B");
        var verifier = new RosterVerifier(RosterFixture.Account, RosterFixture.Generation, () => w.Now) { AcceptHostSign = true };
        Assert.All(w.Feed(verifier, personFirst ? ["G", "B", "P", "Q"] : ["G", "B", "Q", "P"]),
            offered => Assert.Equal(Verdict.Accepted, offered.Verdict));
        w.Now += RosterVerifier.Probation + TimeSpan.FromHours(1);
        var gate = new HostRosterGate(() => verifier);
        Assert.True(gate.IsPerson(w.Id("G")));
        Assert.True(gate.IsPerson(w.Id("B")));
        Assert.False(gate.IsPerson(w.Id("P")));
        Assert.False(gate.IsPerson(w.Id("Q")));
    }

    [Fact]
    public void A_device_on_probation_is_refused_an_op_that_needs_a_senior_device_and_served_the_rest()
    {
        var verifier = w.Verifier("G", "B");  // its clock is w.Now, read as each question is asked
        var gate = new HostRosterGate(() => verifier, new HashSet<string> { "senior.op" });
        Assert.False(gate.Allows(w.Id("B"), "senior.op"));
        Assert.True(gate.Allows(w.Id("B"), "sessions.list"));
        Assert.True(gate.Allows(w.Id("G"), "senior.op"));
        w.Now += RosterVerifier.Probation + TimeSpan.FromHours(1);
        Assert.True(gate.Allows(w.Id("B"), "senior.op"));
    }

    [Theory]
    [InlineData("enforce", "enforce", 0)]
    [InlineData("observe", "observe", 0)]
    [InlineData("off", "off", 0)]
    [InlineData("always", "off", 1)]
    public void The_enforce_mode_is_read_only_when_named_and_anything_else_is_off(string value, string mode, int problems)
    {
        var (settings, said) = SecuritySettings.Read(JsonDocument.Parse($"{{\"roster\":\"{value}\"}}").RootElement);
        Assert.Equal(mode, settings.Roster);
        Assert.Equal(problems, said.Count);
        Assert.Equal("off", SecuritySettings.Read(null).Settings.Roster);
    }
}
