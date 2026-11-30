using AgentBridge.Local;
using AgentBridge.Protocol;
using AgentBridge.Transport;
using Xunit;

namespace AgentBridge.Host.Tests;

public sealed partial class AgentCredentialsTests
{
    readonly List<AgentCredential> audited = [];

    AgentCredentials Renewing(Clock clock, Func<ProcessAncestry>? now = null, Func<int?>? days = null, Func<bool>? alive = null) =>
        new(root, "machine1", clock, said.Add, (_, _) => alive?.Invoke() ?? true, reread: _ => now?.Invoke() ?? Inside(), renewalDays: days);

    static (string Token, FakeChannel Channel, AgentCredential Held) Connected(AgentCredentials store, string scope = AgentProtocol.ScopeRead)
    {
        var token = store.Mint("sess-1", "launch-1", 100, Started, scope);
        var channel = new FakeChannel();
        var held = store.Check(token, Inside()).Accepted!;
        store.Accept(channel, held);
        return (token, channel, held);
    }

    AgentRenewDecision Renew(AgentCredentials store, IProtocolChannel channel) => store.Renew(channel, Inside(), audited.Add);
    byte[] StoreBytes() => File.ReadAllBytes(Path.Combine(root, AgentCredentials.FileName));

    [Fact]
    public void A_session_extends_its_own_credential_and_nothing_but_the_expiry_changes()
    {
        var clock = new Clock(Started);
        var store = Renewing(clock);
        store.Mint("sess-0", "launch-0", 100, Started, AgentProtocol.ScopeRead); // listed first, never the one renewed
        var (token, channel, held) = Connected(store);
        clock.Now = Started.AddDays(6);
        Assert.Equal(new AgentRenewDecision(held with { ExpiresAt = Started.AddDays(13) }, true, null), Renew(store, channel));
        Assert.Equal(held.Id, Assert.Single(audited).Id);
        Assert.Contains(said, l => l.Contains($"renewed {held.Id} for agent:machine1/sess-1: expiry 2026-11-14T12:00:00Z -> 2026-11-20T12:00:00Z; caller chain 300 cli.exe <- 100 agent.exe"));
        Assert.DoesNotContain(said, l => l.Contains(token[AgentProtocol.TokenPrefix.Length..]) || l.Contains(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.ASCII.GetBytes(token)))));
        clock.Now = Started.AddDays(12);
        Assert.Equal(held.Id, Renewing(clock).Check(token, Inside()).Accepted!.Id);
    }

    [Fact]
    public void Repeating_it_never_reaches_past_seven_days_from_now_and_under_a_day_of_gain_writes_nothing()
    {
        var clock = new Clock(Started);
        Func<int?> days = () => 7;
        var store = Renewing(clock, days: () => days());
        var (_, channel, _) = Connected(store);
        clock.Now = Started.AddDays(6);
        Renew(store, channel);
        var saved = StoreBytes();
        foreach (var hours in new[] { 0, 1, 23 })
        {
            clock.Now = Started.AddDays(6).AddHours(hours);
            var again = Renew(store, channel);
            Assert.Equal((false, (DateTimeOffset?)Started.AddDays(13)), (again.Renewed, again.Credential?.ExpiresAt));
        }
        Assert.Equal(saved, StoreBytes());
        Assert.Single(audited);
        clock.Now = Started.AddDays(8); // a renewal landing during one with nothing to gain: the answer is the record as it now stands
        days = () => { days = () => 7; Renew(store, channel); return 1; };
        Assert.Equal(Started.AddDays(15), Renew(store, channel).Credential!.ExpiresAt);
    }

    [Fact]
    public void A_shorter_policy_shortens_the_extension_and_never_the_credential()
    {
        var clock = new Clock(Started);
        int? days = 1;
        var store = Renewing(clock, days: () => days);
        var (_, channel, _) = Connected(store);
        Assert.Equal(Started.AddDays(7), Renew(store, channel).Credential!.ExpiresAt);
        clock.Now = Started.AddDays(7).AddHours(-13);
        Assert.False(Renew(store, channel).Renewed);
        clock.Now = Started.AddDays(7).AddHours(-11);
        Assert.Equal(clock.Now.AddDays(1), Renew(store, channel).Credential!.ExpiresAt);
        days = 30;
        Assert.Equal(clock.Now.AddDays(7), Renew(store, channel).Credential!.ExpiresAt);
        days = null;
        Assert.Equal("the renewal policy could not be read", Renew(store, channel).Refusal);
    }

    [Theory]
    [InlineData("no hello", "this connection has no agent credential")]
    [InlineData("expired", "the credential is no longer live")]
    [InlineData("revoked", "the credential is no longer live")]
    [InlineData("unreadable caller", "the caller could not be read again")]
    [InlineData("reused caller pid", "the caller could not be read again")]
    [InlineData("partial ancestry", "the caller's ancestry could only be read in part")]
    [InlineData("outside", "the session's process isn't among the caller's ancestors")]
    [InlineData("reused root pid", "the process with the session's id is not the one that started it")]
    [InlineData("root gone", "the session's process has ended or could not be read")]
    [InlineData("faulted", "the credential store is unavailable")]
    public void A_binding_or_record_that_cannot_be_verified_is_refused_and_nothing_changes(string what, string why)
    {
        var clock = new Clock(Started);
        var now = Inside();
        var alive = true;
        var store = Renewing(clock, () => now, alive: () => alive);
        var (_, channel, _) = Connected(store);
        clock.Now = Started.AddDays(6);
        var caller = Inside().Processes[0];
        switch (what)
        {
            case "no hello": channel = new FakeChannel(); break;
            case "expired": clock.Now = Started.AddDays(7); break;
            case "revoked": store.RevokeSession("sess-1", "stopped"); break;
            case "unreadable caller": now = ProcessAncestry.Unknown; break;
            case "reused caller pid": now = new([caller with { StartedAt = Started.AddHours(1) }, .. Inside().Processes.Skip(1)], true); break;
            case "partial ancestry": now = Inside(complete: false); break;
            case "outside": now = new([caller], true); break;
            case "reused root pid": now = Inside(started: Started.AddHours(3)); break;
            case "faulted": Fault(store); break;
            default: alive = false; break;
        }
        var (saved, count) = (StoreBytes(), store.Count);
        Assert.Equal(new AgentRenewDecision(null, false, why), Renew(store, channel));
        Assert.Empty(audited);
        Assert.Equal(saved, StoreBytes());
        Assert.Equal(count, store.Count);
        Assert.Contains(said, l => l.Contains($"refused agent.renew: {why}"));
    }

    [Fact]
    public void Only_a_read_or_read_and_reply_session_credential_renews()
    {
        var clock = new Clock(Started);
        var store = Renewing(clock);
        var (_, launching, _) = Connected(store, AgentProtocol.ScopeReadReplyLaunch);
        clock.Now = Started.AddDays(6);
        Assert.Equal("this scope is not renewable", Renew(store, launching).Refusal);
        var (_, replying, _) = Connected(store, AgentProtocol.ScopeReadReply);
        clock.Now = clock.Now.AddDays(6);
        Assert.True(Renew(store, replying).Renewed);
        var script = new FakeChannel();
        var (_, credential) = ScriptRecord();
        WriteCredential(credential);
        var scripts = Renewing(new Clock(Started));
        scripts.Accept(script, System.Text.Json.JsonSerializer.Deserialize<AgentCredential>(credential.ToJsonString(), new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web))!);
        Assert.Equal("script credentials do not renew", Renew(scripts, script).Refusal);
    }

    [Theory]
    [InlineData("revoke", true, "the credential is no longer live")]
    [InlineData("resume", true, "the credential is no longer live")]
    [InlineData("expiry", true, "the credential is no longer live")]
    [InlineData("fault", true, "the credential store is unavailable")]
    [InlineData("root ends", true, "the session's process has ended or could not be read")]
    [InlineData("revoke", false, "the credential is no longer live")]
    [InlineData("resume", false, "the credential is no longer live")]
    [InlineData("fault", false, "the credential store is unavailable")]
    [InlineData("root ends", false, "the session's process has ended or could not be read")]
    public void Whatever_lands_while_a_renewal_is_under_way_wins(string what, bool gain, string why)
    {
        var clock = new Clock(Started);
        var alive = true;
        byte[] after = [];
        Action meanwhile = () => { };
        var store = Renewing(clock, days: () => { if (!gain) { meanwhile(); } return 7; }, alive: () => alive);
        var (_, channel, _) = Connected(store);
        clock.Now = Started.AddDays(gain ? 6 : 0);
        meanwhile = () =>
        {
            if (what == "revoke") { store.RevokeSession("sess-1", "stopped"); }
            if (what == "resume") { store.Mint("sess-1", "launch-2", 100, Started, AgentProtocol.ScopeRead); }
            if (what == "expiry") { clock.Now = Started.AddDays(7); }
            if (what == "fault") { Fault(store); }
            alive = what != "root ends";
            after = StoreBytes();
        };
        Assert.Equal(new AgentRenewDecision(null, false, why), store.Renew(channel, Inside(), _ => meanwhile()));
        Assert.Equal(after, StoreBytes());
    }

    void Fault(AgentCredentials store)
    {
        store.Mint("sess-2", "launch-9", 101, Started, AgentProtocol.ScopeRead);
        Directory.CreateDirectory(Path.Combine(root, AgentCredentials.FileName + ".tmp"));
        store.RevokeSession("sess-2", "stopped");
        Assert.NotNull(store.Problem);
    }

    [Fact]
    public void A_caller_that_only_the_session_job_places_inside_renews()
    {
        var clock = new Clock(Started);
        var member = false;
        var store = new AgentCredentials(root, "machine1", clock, said.Add, (_, _) => true, reread: _ => new([Inside().Processes[0]], true), jobs: new RenewJobs(() => member));
        var (_, channel, _) = Connected(store);
        clock.Now = Started.AddDays(6);
        Assert.Equal("the session's process isn't among the caller's ancestors", Renew(store, channel).Refusal);
        member = true;
        Assert.True(Renew(store, channel).Renewed);
    }

    // Absent, the root check would say alive and the policy 7 days: the host must pass both.
    [Fact]
    public void The_host_gives_the_credential_store_its_root_check_and_its_renewal_policy()
    {
        var at = new DirectoryInfo(AppContext.BaseDirectory);
        while (!Directory.Exists(Path.Combine(at.FullName, "src", "AgentBridge.Host"))) { at = at.Parent!; }
        var program = File.ReadAllText(Path.Combine(at.FullName, "src", "AgentBridge.Host", "Program.cs"));
        var made = Assert.Single(System.Text.RegularExpressions.Regex.Matches(program, @"new AgentCredentials\([\s\S]*?: null;")).Value;
        Assert.Contains("rootAlive: AgentCredentials.SameProcessAlive", made);
        Assert.Contains("renewalDays: () => HostSettings.CurrentAgents(identity.Folder) is { Problem: null, Policy: var policy } ? policy.CredentialDays : null", made);
    }

    sealed class RenewJobs(Func<bool> member) : ISessionJobs
    { public void Enroll(string k, int p, DateTimeOffset s) { } public void Release(string k) { }
      public bool Contains(string k, int root, DateTimeOffset rootAt, int p, DateTimeOffset? s) => member(); }

    [Fact]
    public void Nothing_changes_when_the_audit_or_the_save_fails()
    {
        var clock = new Clock(Started);
        var store = Renewing(clock);
        var (token, channel, _) = Connected(store);
        clock.Now = Started.AddDays(6);
        var saved = StoreBytes();
        Assert.Throws<InvalidOperationException>(() => store.Renew(channel, Inside(), _ => throw new InvalidOperationException("audit down")));
        var blocked = Directory.CreateDirectory(Path.Combine(root, AgentCredentials.FileName + ".tmp"));
        Assert.Equal("the renewal could not be saved", Renew(store, channel).Refusal);
        Assert.Null(store.Problem);
        Assert.Equal(saved, StoreBytes());
        Assert.Equal(Started.AddDays(7), store.Check(token, Inside()).Accepted!.ExpiresAt);
        blocked.Delete();
        Assert.True(Renew(store, channel).Renewed);
    }
}
