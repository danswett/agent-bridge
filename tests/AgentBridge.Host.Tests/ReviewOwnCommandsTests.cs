using System.Text.Json;
using AgentBridge.Host;
using AgentBridge.Host.Core;
using AgentBridge.Local;
using AgentBridge.Protocol;
using AgentBridge.Transport;
using Xunit;

namespace AgentBridge.Host.Tests;

// S5c-1 (review-records.md S5): `review own` binds or releases a PR as the caller's own session; the request carries no other session.
public sealed class ReviewOwnCommandsTests
{
    static JsonElement Json(object o) => JsonSerializer.SerializeToElement(o);

    [Fact]
    public async Task The_relay_request_names_only_the_callers_own_session_and_the_answer_is_its_own_view()
    {
        var sent = new List<JsonElement>();
        Task<JsonElement?> Send(Func<long, object> message, CancellationToken _)
        {
            sent.Add(Json(message(7)));
            return Task.FromResult<JsonElement?>(Json(new { t = "review-result", id = 7, error = (string?)null,
                owner = new { repository = "danswett/agent-bridge", pr = 7336, generation = 2, expiresAt = "2026-12-28T17:00:00+00:00", bound = true } }));
        }

        var answer = Json(await ReviewOwnCommands.HandleAsync("session-a", Json(new { version = 1, repository = "danswett/agent-bridge", pr = 7336 }), Send));
        Assert.Equal(("review-owner", "session-a", 7336), (sent[0].GetProperty("t").GetString(), sent[0].GetProperty("readerSession").GetString(), sent[0].GetProperty("pr").GetInt32()));
        Assert.Equal(["t", "id", "repository", "pr", "readerSession"], sent[0].EnumerateObject().Select(p => p.Name));
        Assert.True(answer.GetProperty("bound").GetBoolean());
        Assert.Equal(2, answer.GetProperty("generation").GetInt64());

        await ReviewOwnCommands.HandleAsync("session-a", Json(new { version = 1, repository = "danswett/agent-bridge", pr = 7336, release = true }), Send);
        Assert.Equal("review-owner-release", sent[1].GetProperty("t").GetString());
    }

    [Fact]
    public async Task Bad_requests_send_nothing_and_relay_refusals_and_odd_replies_come_back_as_refusals()
    {
        var sends = 0;
        JsonElement? reply = null;
        Task<JsonElement?> Send(Func<long, object> _, CancellationToken __) { sends++; return Task.FromResult(reply); }
        string? Error(object o) => Json(o).TryGetProperty("error", out var e) ? e.GetString() : null;

        foreach (var bad in new object[]
        {
            new { version = 1, repository = "danswett/agent-bridge", pr = 7336, readerSession = "someone-else" },
            new { version = 1, repository = "not a repo", pr = 7336 },
            new { version = 1, repository = "danswett/agent-bridge", pr = 0 },
            new { version = 2, repository = "danswett/agent-bridge", pr = 7336 },
            new { version = 1, repository = "danswett/agent-bridge", pr = 7336, release = "yes" },
            new { version = 1, repository = "danswett/agent-bridge", pr = "7336" },
        })
        { Assert.Equal("bad-request", Error(await ReviewOwnCommands.HandleAsync("session-a", Json(bad), Send))); }
        Assert.Equal(0, sends);

        var good = Json(new { version = 1, repository = "danswett/agent-bridge", pr = 7336 });
        Assert.Equal("unavailable", Error(await ReviewOwnCommands.HandleAsync("session-a", good, null)));
        Assert.Equal("unavailable", Error(await ReviewOwnCommands.HandleAsync("session-a", good, Send)));      // no reply
        reply = Json(new { t = "review-result", id = 7, error = "held" });
        Assert.Equal("held", Error(await ReviewOwnCommands.HandleAsync("session-a", good, Send)));
        reply = Json(new { t = "review-result", id = 7, error = "Some free text from afar" });
        Assert.Equal("unavailable", Error(await ReviewOwnCommands.HandleAsync("session-a", good, Send)));
        reply = Json(new { t = "review-result", id = 7, owner = new { generation = "two" } });
        Assert.Equal("unavailable", Error(await ReviewOwnCommands.HandleAsync("session-a", good, Send)));
    }

    [Theory]
    [InlineData("review own --repo danswett/agent-bridge --pr 7336", true)]
    [InlineData("review own --repo danswett/agent-bridge --pr 7336 --release --json --profile default", true)]
    [InlineData("review own --repo danswett/agent-bridge", false)]
    [InlineData("review own --repo danswett/agent-bridge --pr -1", false)]
    [InlineData("review own --repo danswett/agent-bridge --pr 7336 --session other", false)]
    [InlineData("review own --repo danswett/agent-bridge --pr 7336 --pr 7337", false)]
    public void The_command_line_names_a_repository_and_pr_never_a_session(string line, bool valid) =>
        Assert.Equal(valid, ReviewOwnCommands.Parse(line.Split(' ')) is not null);

    [Fact]
    public async Task The_command_needs_the_sessions_own_credential()
    {
        var error = new StringWriter();
        Assert.Equal(3, await ReviewOwnCommands.RunAsync(["review", "own", "--repo", "danswett/agent-bridge", "--pr", "7336"], Path.GetTempPath(), TextWriter.Null, error, null, token: null));
        Assert.Contains("no session credential", error.ToString(), StringComparison.Ordinal);
    }

    // The pipe: only a live agent session credential reaches it, and the attempt is audited before anything is asked of the relay.
    [Fact]
    public async Task The_pipe_takes_only_a_live_agent_session_credential_and_audits_the_attempt_first()
    {
        var folder = Directory.CreateTempSubdirectory("ab-review-own-").FullName;
        try
        {
            var credentials = new AgentCredentials(folder, "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa");
            var started = DateTimeOffset.UtcNow;
            var caller = credentials.Check(credentials.Mint(Guid.NewGuid().ToString(), "person-launch", 100, started, AgentProtocol.ScopeReadReplyLaunch, 0),
                new([new PeerProcess(100, started, "agent.exe")], true)).Accepted!;
            var agent = new Chan();
            credentials.Accept(agent, caller);
            var body = Json(new { version = 1, repository = "danswett/agent-bridge", pr = 7336 });
            string[] Rows() => Directory.Exists(Path.Combine(folder, "audit"))
                ? [.. Directory.GetFiles(Path.Combine(folder, "audit"), "agents-*.jsonl").SelectMany(File.ReadAllLines).Where(r => r.Contains("review.own"))] : [];
            // The relay, recorded: what the audit held at the moment each request left.
            var sentWithRows = new List<string[]>();
            using var seats = new AgentBridge.Host.Fleet.RoleSeatClient(null, null, (message, _) =>
            {
                sentWithRows.Add(Rows());
                return Task.FromResult<JsonElement?>(Json(new { t = "review-result", id = 1, error = (string?)null,
                    owner = new { repository = "danswett/agent-bridge", pr = 7336, generation = 1, expiresAt = "2026-12-28T17:00:00+00:00", bound = true } }));
            });
            var fleet = new AgentBridge.Host.Fleet.FleetList(credentials, null) { Seats = seats };
            var asAgent = LocalApi.Handler(null!, null!, new FixedCallerGuard(new Caller(CallerKind.Agent, "fixture")), credentials: credentials, fleet: fleet,
                audit: new AgentAuditLog(folder));

            Assert.True(Json((await asAgent(agent, ReviewOwnCommands.Op, body))!).GetProperty("bound").GetBoolean());
            var atSend = Assert.Single(sentWithRows);
            Assert.Contains("attempted", Assert.Single(atSend));                        // audited before the relay was asked
            var rows = Rows();
            Assert.Equal(2, rows.Length);
            Assert.Contains("done", rows[1]);
            Assert.All(rows, r => Assert.Contains("danswett/agent-bridge#7336", r));

            // No audit log: refused, and nothing is sent.
            var unaudited = LocalApi.Handler(null!, null!, new FixedCallerGuard(new Caller(CallerKind.Agent, "fixture")), credentials: credentials, fleet: fleet);
            await Assert.ThrowsAnyAsync<Exception>(() => unaudited(agent, ReviewOwnCommands.Op, body));
            Assert.Single(sentWithRows);

            // No relay connection: refused as unavailable, after its attempt was audited.
            var noRelay = LocalApi.Handler(null!, null!, new FixedCallerGuard(new Caller(CallerKind.Agent, "fixture")), credentials: credentials, audit: new AgentAuditLog(folder));
            Assert.Equal("unavailable", Json((await noRelay(agent, ReviewOwnCommands.Op, body))!).GetProperty("error").GetString());
            Assert.Contains("refused", Rows()[^1]);

            var script = new Chan();
            credentials.Accept(script, credentials.MintScript("dispatcher").Credential);
            await Assert.ThrowsAsync<InvalidOperationException>(() => asAgent(script, ReviewOwnCommands.Op, body));
            var app = LocalApi.Handler(null!, null!, new FixedCallerGuard(new Caller(CallerKind.App, "fixture")), credentials: credentials, fleet: fleet, audit: new AgentAuditLog(folder));
            await Assert.ThrowsAsync<InvalidOperationException>(() => app(agent, ReviewOwnCommands.Op, body));
            Assert.Single(sentWithRows);
        }
        finally { Directory.Delete(folder, true); }
    }

    sealed class Chan : IProtocolChannel
    {
        public string PeerId => "fixture";
        public string PeerName => "fixture";
        public string PeerKind => "fixture";
        public bool IsOpen => true;
        public Task Closed => Task.Delay(Timeout.Infinite);
        public Task<long> SendEventAsync(string name, object? data = null, CancellationToken ct = default) => Task.FromResult(0L);
    }
}