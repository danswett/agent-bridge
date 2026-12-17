using System.Collections.Concurrent;
using System.Text.Json;
using AgentBridge.Host.Core;
using AgentBridge.Local;
using AgentBridge.Protocol;
using Xunit;

namespace AgentBridge.Host.Tests;

// #7427 through the pipe handler: agents are told the host attributes by ancestry, a tokenless hello from inside a discovered Copilot
// session is accepted and audited once per incarnation, an undiscovered Copilot CLI is pending, and a Claude session is not attributed.
public sealed class AncestryHelloTests : IDisposable
{
    readonly string root = Path.Combine(Path.GetTempPath(), "abancestry-" + Guid.NewGuid().ToString("N")[..8]);
    static readonly DateTimeOffset Started = new(2026, 11, 7, 12, 0, 0, TimeSpan.Zero);
    const string Copilot = "11111111-1111-4111-8111-111111111111";
    const string Claude = "22222222-2222-4222-8222-222222222222";
    static readonly JsonElement Empty = JsonSerializer.SerializeToElement(new { });

    public AncestryHelloTests() => Directory.CreateDirectory(root);
    public void Dispose() { try { Directory.Delete(root, true); } catch (IOException) { } }

    static ProcessAncestry Under(int pid, string image) =>
        new([new PeerProcess(300, Started.AddMinutes(1), "agent-bridge-host.exe"), new PeerProcess(pid, Started, image)], true);

    [Fact]
    public async Task A_tokenless_hello_is_attributed_audited_once_pending_while_undiscovered_and_refused_for_other_agents()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var source = new Source();
        source.Add(Copilot, AgentKind.Copilot, 100);
        source.Add(Claude, AgentKind.Claude, 200);
        var store = new AgentCredentials(root, "machine1");
        var audit = new AgentAuditLog(root);
        var handle = LocalApi.Handler(new SessionService(source, new("machine1", "Fixture", "windows", "0.1.0")), null!,
            new FixedCallerGuard(new Caller(CallerKind.Agent, "agent")), credentials: store, audit: audit);

        var hello = Assert.IsType<HelloResult>(await handle(ScriptCallerTests.Local(Under(100, "copilot.exe")), Ops.Hello, Empty));
        Assert.Contains(AgentProtocol.AncestryHelloCapability, hello.Capabilities);

        var accepted = Assert.IsType<AgentHelloResult>(await handle(ScriptCallerTests.Local(Under(100, "copilot.exe")), AgentProtocol.Hello, Empty));
        Assert.Equal(($"agent:machine1/{Copilot}", AgentProtocol.ScopeReadReplyLaunch), (accepted.Principal, accepted.Scope));
        Assert.IsType<AgentHelloResult>(await handle(ScriptCallerTests.Local(Under(100, "copilot.exe")), AgentProtocol.Hello, Empty));
        Assert.Single(Directory.GetFiles(Path.Combine(root, AgentAuditLog.FolderName), "agents-*.jsonl").SelectMany(File.ReadAllLines).Skip(1));

        var pending = Assert.IsType<AgentHelloPending>(await handle(ScriptCallerTests.Local(Under(400, "copilot.exe")), AgentProtocol.Hello, Empty));
        Assert.Equal(AgentCredentials.PendingRetryMs, pending.RetryAfterMs);

        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => handle(ScriptCallerTests.Local(Under(200, "claude.exe")), AgentProtocol.Hello, Empty));
        Assert.Equal("refused: outside-session", refused.Message);
        Assert.Equal(1, store.Count);
    }

    sealed class Source : ISessionSource
    {
        readonly ConcurrentDictionary<string, Session> sessions = new();
        readonly ConcurrentDictionary<string, SessionProcess> processes = new();
        public void Add(string id, AgentKind agent, int pid)
        {
            sessions[id] = new Session { Id = id, Agent = agent, Status = SessionStatus.Idle, StatusSince = Started, UpdatedAt = Started, StartedAt = Started, ProcessId = pid, Activity = new() };
            processes[id] = new(pid, Started);
        }
        public long Revision => 0;
        public event EventHandler<SessionChange>? Changed { add { } remove { } }
        public IReadOnlyList<Session> Snapshot() => sessions.Values.ToArray();
        public SessionList List(string? cursor = null) => new(Snapshot(), 0);
        public Session? Get(string id) => sessions.GetValueOrDefault(id);
        public SessionProcess? ProcessOf(string id) => processes.GetValueOrDefault(id);
        public SessionSubscription Subscribe() => throw new NotSupportedException();
        public Task RefreshAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
