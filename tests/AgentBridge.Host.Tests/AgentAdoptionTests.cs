using System.Text.Json;
using AgentBridge.Host.Core;
using AgentBridge.Local;
using AgentBridge.Protocol;
using AgentBridge.Transport;
using Xunit;

namespace AgentBridge.Host.Tests;

public sealed class AgentAdoptionTests : IDisposable
{
    readonly string root = Path.Combine(Path.GetTempPath(), "abadopt-" + Guid.NewGuid().ToString("N")[..8]);
    readonly List<string> lines = [];
    static readonly DateTimeOffset Started = new(2026, 11, 7, 12, 0, 0, TimeSpan.Zero);

    public AgentAdoptionTests() => Directory.CreateDirectory(root);

    public void Dispose() { try { Directory.Delete(root, true); } catch (IOException) { } }

    AgentCredentials Store(TimeProvider? time = null) => new(root, "machine1", time, lines.Add, (_, _) => true);

    static ProcessAncestry Inside(int rootPid = 100, DateTimeOffset? started = null, bool complete = true) =>
        new([new PeerProcess(300, Started.AddMinutes(5), "cli.exe"), new PeerProcess(rootPid, started ?? Started, "agent.exe")], complete);

    [Fact]
    public void Nothing_is_issued_until_a_person_adopts_the_session()
    {
        var store = Store();
        var claim = store.Claim(Inside());
        Assert.Null(claim.Token);
        Assert.Equal(0, store.Count);
    }

    [Fact]
    public void An_adopted_session_gets_a_working_credential_when_it_asks_from_inside_itself()
    {
        var store = Store();
        store.Adopt("sess-1", 100, Started, AgentProtocol.ScopeRead);
        var claim = store.Claim(Inside());
        Assert.NotNull(claim.Token);
        Assert.NotNull(store.Check(claim.Token, Inside()).Accepted);
        Assert.Equal("sess-1", claim.Credential!.Session);
    }

    [Fact]
    public void A_claim_works_once_and_a_second_ask_gets_nothing()
    {
        var store = Store();
        store.Adopt("sess-1", 100, Started, AgentProtocol.ScopeRead);
        Assert.NotNull(store.Claim(Inside()).Token);
        Assert.Null(store.Claim(Inside()).Token);
    }

    [Theory]
    [InlineData("")]
    [InlineData("../invalid")]
    public void Unmatched_revoke_identifiers_leave_credentials_and_pending_adoptions_unchanged(string session)
    {
        var store = Store();
        store.Adopt("sess-1", 100, Started, AgentProtocol.ScopeRead);
        var token = store.Claim(Inside()).Token!;
        store.Adopt("sess-2", 200, Started, AgentProtocol.ScopeRead);
        Assert.False(store.Revoke(session, "not a matching session"));
        Assert.NotNull(store.Check(token, Inside()).Accepted);
        Assert.NotNull(store.Claim(Inside(200)).Token);
    }

    [Fact]
    public void A_save_failure_refuses_the_claim_and_faults_the_store_without_retaining_a_credential()
    {
        var store = Store();
        store.Adopt("sess-1", 100, Started, AgentProtocol.ScopeRead);
        Directory.CreateDirectory(Path.Combine(root, AgentCredentials.FileName + ".tmp"));
        var claim = store.Claim(Inside());
        Assert.Null(claim.Token);
        Assert.NotNull(claim.Refusal);
        Assert.NotNull(store.Problem);
        Assert.Equal(0, store.Count);
        Assert.Null(store.Claim(Inside()).Token);
    }

    [Theory]
    [Trait("Category", "Network")]
    [InlineData(CallerKind.App)]
    [InlineData(CallerKind.HostCli)]
    public async Task Only_a_person_can_open_and_withdraw_an_adoption_for_a_discovered_process(CallerKind kind)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        using var fixture = new Fixture();
        const string id = "88888888-8888-4888-8888-888888888888";
        fixture.CopilotSession(id, 100);
        fixture.Processes.Run(AgentKind.Copilot, 100);
        await using var source = new SessionSource(fixture.Options(), fixture.Processes, TimeProvider.System);
        await source.RefreshAsync();
        var store = Store();
        var handler = LocalApi.Handler(new SessionService(source, new("machine1", "Fixture", "windows", "0.1.0")),
            null!, new FixedCallerGuard(new Caller(kind, "person")), credentials: store);
        await using var server = LocalServer.Start(LocalEndpoint.For(root), handler);
        await using var channel = await LocalClient.ConnectAsync(LocalEndpoint.For(root));
        var adopted = await channel.CallAsync<AgentAdoptResult>(AgentProtocol.Adopt, new AgentAdoptRequest { Session = id });
        Assert.Equal(AgentProtocol.ScopeRead, adopted.Scope);
        Assert.Equal(0, store.Count);
        var revoked = await channel.CallAsync<AgentRevokeResult>(AgentProtocol.Revoke, new AgentRevokeRequest { Session = id });
        Assert.True(revoked.Revoked);
        await Assert.ThrowsAsync<HostErrorException>(() => channel.CallAsync(AgentProtocol.Adopt, new { session = "missing" }));
        var wider = await channel.CallAsync<AgentAdoptResult>(AgentProtocol.Adopt, new AgentAdoptRequest { Session = id, Scope = AgentProtocol.ScopeReadReply });
        Assert.Equal(AgentProtocol.ScopeReadReply, wider.Scope);
        var launch = await channel.CallAsync<AgentAdoptResult>(AgentProtocol.Adopt, new AgentAdoptRequest { Session = id, Scope = AgentProtocol.ScopeReadReplyLaunch });
        Assert.Equal(AgentProtocol.ScopeReadReplyLaunch, launch.Scope);
        foreach (var invalid in new[] { "../invalid", "", new string('a', 37) })
        {
            var error = await Assert.ThrowsAsync<HostErrorException>(() => channel.CallAsync(AgentProtocol.Revoke, new { session = invalid }));
            Assert.Contains("refused:", error.Message);
        }
    }

    [Theory]
    [Trait("Category", "Network")]
    [InlineData(AgentProtocol.Adopt)]
    [InlineData(AgentProtocol.Revoke)]
    public async Task Adoption_management_rechecks_callers_and_refuses_agents_and_untraced_processes(string op)
    {
        var store = Store();
        foreach (var kind in new[] { CallerKind.Agent, CallerKind.Other })
        {
            var handler = LocalApi.Handler(null!, null!, new FreshCaller(kind), credentials: store);
            // Its own endpoint per caller kind: a server started on the name the previous one just closed can still find
            // an old pipe instance alive under load, and fail as EndpointInUse (#2558). The folder must exist first: on
            // Linux and macOS the socket is <folder>/host.sock, and Bind does not create its folder.
            var endpoint = LocalEndpoint.For(Directory.CreateDirectory(Path.Combine(root, kind.ToString())).FullName);
            await using var server = LocalServer.Start(endpoint, handler);
            await using var channel = await LocalClient.ConnectAsync(endpoint);
            var error = await Assert.ThrowsAsync<HostErrorException>(() => channel.CallAsync(op, new { session = "sess-1" }));
            Assert.Contains(OperatingSystem.IsWindows() ? "for the person at this machine" : "isn't available", error.Message);
        }
        Assert.Equal(0, store.Count);
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task Claims_without_OS_peer_ancestry_or_from_an_authenticated_connection_are_refused()
    {
        var store = Store();
        store.Adopt("sess-1", 100, Started, AgentProtocol.ScopeRead);
        var handler = LocalApi.Handler(null!, null!, new FixedCallerGuard(new(CallerKind.Agent, "agent")), credentials: store);
        var channel = new FakeChannel();
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => handler(channel, AgentProtocol.Credential, Body(new { })));
        Assert.Contains("refused:", error.Message);
        if (!OperatingSystem.IsWindows()) { Assert.Contains("isn't available", error.Message); return; }
        using var process = System.Diagnostics.Process.GetCurrentProcess();
        var token = store.Mint("sess-1", AgentCredentials.AdoptedLaunch, process.Id, process.StartTime.ToUniversalTime(), AgentProtocol.ScopeRead);
        await using var server = LocalServer.Start(LocalEndpoint.For(root), handler);
        await using var pipe = await LocalClient.ConnectAsync(LocalEndpoint.For(root));
        await pipe.CallAsync(AgentProtocol.Hello, new AgentHelloRequest { Token = token });
        var authenticated = await Assert.ThrowsAsync<HostErrorException>(() => pipe.CallAsync(AgentProtocol.Credential));
        Assert.Contains("already has an agent credential", authenticated.Message);
    }

    [Theory]
    [InlineData(AgentProtocol.Adopt)]
    [InlineData(AgentProtocol.Revoke)]
    [InlineData(AgentProtocol.Credential)]
    public async Task Relay_session_handlers_never_serve_adoption_operations(string op)
    {
        var result = await new SessionService(null!, new("machine1", "Fixture", "windows", "0.1.0"))
            .HandleAsync(new FakeChannel(), op, Body(new { session = "sess-1" }));
        Assert.Null(result);
    }

    static JsonElement Body(object value) => JsonSerializer.SerializeToElement(value, ProtocolJson.Options);

    [Fact]
    [Trait("Category", "Network")]
    public async Task The_real_pipe_delivers_a_token_once_and_refuses_expired_and_authenticated_claims()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var time = new Clock(DateTimeOffset.UtcNow);
        var store = Store(time);
        var handler = LocalApi.Handler(null!, null!, new FixedCallerGuard(new(CallerKind.Agent, "agent")), credentials: store);
        await using var server = LocalServer.Start(LocalEndpoint.For(root), handler);
        await using var channel = await LocalClient.ConnectAsync(LocalEndpoint.For(root));
        using var process = System.Diagnostics.Process.GetCurrentProcess();
        store.Adopt("sess-1", process.Id, process.StartTime.ToUniversalTime(), AgentProtocol.ScopeRead);
        var claim = await channel.CallAsync<AgentCredentialResult>(AgentProtocol.Credential);
        var refused = await Assert.ThrowsAsync<HostErrorException>(() => channel.CallAsync(AgentProtocol.Credential));
        Assert.Contains("refused:", refused.Message);
        await channel.CallAsync(AgentProtocol.Hello, new AgentHelloRequest { Token = claim.Token });
        refused = await Assert.ThrowsAsync<HostErrorException>(() => channel.CallAsync(AgentProtocol.Credential));
        Assert.Contains("already has an agent credential", refused.Message);
        store.Revoke("sess-1", "test");
        store.Adopt("sess-1", process.Id, process.StartTime.ToUniversalTime(), AgentProtocol.ScopeRead);
        time.Now += TimeSpan.FromMinutes(AgentProtocol.AdoptionMinutes);
        refused = await Assert.ThrowsAsync<HostErrorException>(() => channel.CallAsync(AgentProtocol.Credential));
        Assert.Contains("no adopted session covers this caller", refused.Message);
        store.Adopt("sess-1", process.Id, process.StartTime.ToUniversalTime(), AgentProtocol.ScopeRead);
        Directory.CreateDirectory(Path.Combine(root, AgentCredentials.FileName + ".tmp"));
        refused = await Assert.ThrowsAsync<HostErrorException>(() => channel.CallAsync(AgentProtocol.Credential));
        Assert.Equal("refused: the credential store is unavailable", refused.Message);
        Assert.Equal(0, store.Count);
        Assert.DoesNotContain(lines, l => l.Contains(claim.Token));
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task A_revoke_that_cannot_be_saved_reports_refusal_and_leaves_the_store_faulted()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var store = Store();
        store.Adopt("sess-1", 100, Started, AgentProtocol.ScopeRead);
        var token = store.Claim(Inside()).Token!;
        Directory.CreateDirectory(Path.Combine(root, AgentCredentials.FileName + ".tmp"));
        var handler = LocalApi.Handler(null!, null!, new FixedCallerGuard(new(CallerKind.App, "person")), credentials: store);
        await using var server = LocalServer.Start(LocalEndpoint.For(root), handler);
        await using var channel = await LocalClient.ConnectAsync(LocalEndpoint.For(root));
        var error = await Assert.ThrowsAsync<HostErrorException>(() =>
            channel.CallAsync(AgentProtocol.Revoke, new { session = "sess-1" }));
        Assert.Equal("refused: the credential store is unavailable", error.Message);
        Assert.NotNull(store.Problem);
        Assert.Null(store.Check(token, Inside()).Accepted);
    }

    sealed class FreshCaller(CallerKind kind) : ICallerGuard
    {
        public Caller Classify(IProtocolChannel channel, bool fresh = false) => new(fresh ? kind : CallerKind.App, "fixture");
    }

    [Fact]
    public void An_adoption_lapses_after_ten_minutes()
    {
        var time = new Clock(Started);
        var store = Store(time);
        store.Adopt("sess-1", 100, Started, AgentProtocol.ScopeRead);
        time.Now = Started.AddMinutes(AgentProtocol.AdoptionMinutes + 1);
        Assert.Null(store.Claim(Inside()).Token);
    }

    [Fact]
    public void A_partial_ancestry_an_outside_caller_and_a_recycled_pid_are_all_refused()
    {
        var store = Store();
        store.Adopt("sess-1", 100, Started, AgentProtocol.ScopeRead);
        Assert.Null(store.Claim(Inside(complete: false)).Token);
        Assert.Null(store.Claim(new ProcessAncestry([new PeerProcess(300, Started, "other.exe")], true)).Token);
        Assert.Null(store.Claim(Inside(started: Started.AddHours(3))).Token);
        Assert.Null(store.Claim(ProcessAncestry.Unknown).Token);
        Assert.Equal(0, store.Count);
    }

    [Fact]
    public void A_claim_after_the_adopted_process_has_ended_is_refused_and_the_adoption_is_dropped()
    {
        var alive = true;
        var store = new AgentCredentials(root, "machine1", null, lines.Add, (_, _) => alive);
        store.Adopt("sess-1", 100, Started, AgentProtocol.ScopeRead);
        alive = false;
        Assert.Null(store.Claim(Inside()).Token);
        alive = true;
        Assert.Null(store.Claim(Inside()).Token);
    }

    [Fact]
    public void A_claim_with_the_credential_store_full_is_refused_not_thrown()
    {
        var store = Store();
        for (var i = 0; i < AgentCredentials.MaxCredentials; i++) { store.Mint("s" + i, "l", 0, default, AgentProtocol.ScopeRead); }
        store.Adopt("sess-x", 100, Started, AgentProtocol.ScopeRead);
        var claim = store.Claim(Inside());
        Assert.Null(claim.Token);
        Assert.NotNull(claim.Refusal);
    }

    [Fact]
    public void A_session_id_in_the_environment_does_not_count_so_only_the_process_tree_decides()
    {
        var store = Store();
        store.Adopt("sess-1", 100, Started, AgentProtocol.ScopeRead);
        Environment.SetEnvironmentVariable("AGENT_BRIDGE_SESSION", "sess-1");
        try { Assert.Null(store.Claim(new ProcessAncestry([new PeerProcess(300, Started, "other.exe")], true)).Token); }
        finally { Environment.SetEnvironmentVariable("AGENT_BRIDGE_SESSION", null); }
    }

    [Fact]
    public void A_claim_covered_by_two_adoptions_is_refused()
    {
        var store = Store();
        store.Adopt("sess-1", 100, Started, AgentProtocol.ScopeRead);
        store.Adopt("sess-2", 100, Started, AgentProtocol.ScopeRead);
        Assert.Null(store.Claim(Inside()).Token);
    }

    [Fact]
    public void Adopting_again_replaces_the_first_adoption_instead_of_adding_a_second()
    {
        var store = Store();
        store.Adopt("sess-1", 100, Started, AgentProtocol.ScopeRead);
        store.Adopt("sess-1", 100, Started, AgentProtocol.ScopeReadReply);
        Assert.Equal(AgentProtocol.ScopeReadReply, store.Claim(Inside()).Credential!.Scope);
    }

    [Theory]
    [InlineData(200, 0, AgentProtocol.ScopeRead, false)]
    [InlineData(100, 1, AgentProtocol.ScopeRead, false)]
    [InlineData(100, 0, AgentProtocol.ScopeReadReply, false)]
    [InlineData(200, 0, AgentProtocol.ScopeRead, true)]
    [InlineData(100, 1, AgentProtocol.ScopeRead, true)]
    [InlineData(100, 0, AgentProtocol.ScopeReadReply, true)]
    public void App_retry_preservation_does_not_reuse_a_different_process_or_scope(int pid, int startOffset, string scope, bool claimed)
    {
        var store = Store();
        store.Adopt("sess-1", 100, Started, AgentProtocol.ScopeRead);
        var old = claimed ? store.Claim(Inside()).Token! : null;
        var started = Started.AddMinutes(startOffset);

        store.Adopt("sess-1", pid, started, scope, preserveExisting: true);

        if (claimed) { Assert.Null(store.Check(old, Inside()).Accepted); }
        var next = store.Claim(Inside(pid, started));
        Assert.NotNull(next.Token);
        Assert.Equal(scope, next.Credential!.Scope);
        Assert.Equal((pid, started), (next.Credential.RootPid, next.Credential.RootStartUtc));
    }

    [Fact]
    public void Scopes_beyond_read_reply_launch_cannot_be_adopted()
    {
        var store = Store();
        Assert.Throws<ArgumentException>(() => store.Adopt("sess-1", 100, Started, "admin"));
    }

    [Fact]
    public void A_session_the_host_launched_cannot_be_adopted()
    {
        var store = Store();
        store.Mint("sess-1", "launch-1", 100, Started, AgentProtocol.ScopeRead);
        Assert.Throws<InvalidOperationException>(() => store.Adopt("sess-1", 100, Started, AgentProtocol.ScopeRead));
    }

    [Fact]
    public void An_unreadable_store_refuses_adoption_and_claims()
    {
        File.WriteAllText(Path.Combine(root, AgentCredentials.FileName), "{ not json");
        var store = Store();
        Assert.ThrowsAny<Exception>(() => store.Adopt("sess-1", 100, Started, AgentProtocol.ScopeRead));
        Assert.Null(store.Claim(Inside()).Token);
    }

    [Fact]
    public void Revoking_kills_the_credential_and_any_adoption_still_waiting()
    {
        var store = Store();
        store.Adopt("sess-1", 100, Started, AgentProtocol.ScopeRead);
        var token = store.Claim(Inside()).Token!;
        store.Adopt("sess-1", 100, Started, AgentProtocol.ScopeRead);
        Assert.True(store.Revoke("sess-1", "test"));
        Assert.Null(store.Check(token, Inside()).Accepted);
        Assert.Null(store.Claim(Inside()).Token);
    }

    [Fact]
    public void Adopting_again_after_a_resume_gives_a_new_credential_and_the_old_one_is_dead()
    {
        var store = Store();
        store.Adopt("sess-1", 100, Started, AgentProtocol.ScopeRead);
        var old = store.Claim(Inside()).Token!;
        store.Adopt("sess-1", 200, Started, AgentProtocol.ScopeRead);
        var fresh = store.Claim(Inside(200)).Token!;
        Assert.Null(store.Check(old, Inside()).Accepted);
        Assert.NotNull(store.Check(fresh, Inside(200)).Accepted);
    }

    [Fact]
    public void No_token_ever_reaches_the_log()
    {
        var store = Store();
        store.Adopt("sess-1", 100, Started, AgentProtocol.ScopeRead);
        var token = store.Claim(Inside()).Token!;
        store.Revoke("sess-1", "test");
        Assert.NotEmpty(lines);
        Assert.DoesNotContain(lines, l => l.Contains(token) || l.Contains(AgentProtocol.TokenPrefix));
    }

    [Fact]
    public void Adopting_again_ends_the_earlier_credential_and_its_open_connection_at_once()
    {
        var store = Store();
        store.Adopt("sess-1", 100, Started, AgentProtocol.ScopeReadReply);
        var claim = store.Claim(Inside());
        var channel = new FakeChannel();
        store.Accept(channel, claim.Credential!);
        Assert.NotNull(store.Of(channel));

        store.Adopt("sess-1", 100, Started, AgentProtocol.ScopeRead);

        Assert.Null(store.Check(claim.Token, Inside()).Accepted);
        Assert.Null(store.Of(channel));
    }

    // Known gap (#721 AP3a): the credential is bound to a process tree, so a session nested inside
    // an adopted one is covered by the same adoption and can claim it during the window. The
    // window and the single claim bound it; narrowing it needs the pipe op's confirmation (AP3b).
    [Fact]
    public void Known_gap_a_session_nested_inside_an_adopted_one_can_claim_during_the_window()
    {
        var store = Store();
        store.Adopt("sess-1", 100, Started, AgentProtocol.ScopeRead);
        var nested = new ProcessAncestry([new PeerProcess(900, Started.AddMinutes(2), "nested-agent.exe"), new PeerProcess(300, Started.AddMinutes(1), "cli.exe"), new PeerProcess(100, Started, "agent.exe")], true);
        Assert.NotNull(store.Claim(nested).Token);
    }

    sealed class FakeChannel : IProtocolChannel
    {
        public string PeerId => "fixture";
        public string PeerName => "fixture";
        public string PeerKind => "fixture";
        public bool IsOpen => true;
        public Task Closed => Task.Delay(Timeout.Infinite);
        public void Close() { }
        public Task<long> SendEventAsync(string name, object? data = null, CancellationToken ct = default) => Task.FromResult(0L);
    }

    sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
