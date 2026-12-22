using System.Text.Json;
using AgentBridge.Host;
using AgentBridge.Host.Fleet;
using AgentBridge.Local;
using AgentBridge.Protocol;
using AgentBridge.Transport;
using Xunit;

// review-records.md S2c: a reader session claims, releases and writes its own record as itself; the family is the model this host
// launched it with, never a name the caller gives.
public sealed class ReviewRecordWriterTests : IDisposable
{
    readonly string root = Path.Combine(Path.GetTempPath(), "abreviewwrite-" + Guid.NewGuid().ToString("N")[..8]);
    static readonly DateTimeOffset Started = new(2026, 12, 14, 9, 0, 0, TimeSpan.Zero);
    static readonly string Head = new('a', 40);
    readonly AgentCredentials store;
    readonly List<JsonElement> sent = [];
    readonly Dictionary<string, string> launched = new() { ["sess-reader"] = "claude-sonnet-5.5", ["sess-builder"] = "claude-opus-5.5", ["sess-other"] = "o4-mini" };

    public ReviewRecordWriterTests()
    {
        Directory.CreateDirectory(root);
        store = new AgentCredentials(root, "machine1");
    }

    public void Dispose() { try { Directory.Delete(root, true); } catch (IOException) { } }

    sealed class Chan : IProtocolChannel
    {
        public string PeerId => "fixture";
        public string PeerName => "fixture";
        public string PeerKind => "fixture";
        public bool IsOpen => true;
        public Task Closed => Task.Delay(Timeout.Infinite);
        public Task<long> SendEventAsync(string name, object? data = null, CancellationToken ct = default) => Task.FromResult(0L);
    }

    Chan Hello(string session = "sess-reader", string scope = AgentProtocol.ScopeRead)
    {
        var chan = new Chan();
        var token = store.Mint(session, "launch-1", 100, Started, scope);
        store.Accept(chan, store.Check(token, new ProcessAncestry([new PeerProcess(100, Started, "agent.exe")], true)).Accepted!);
        return chan;
    }

    ReviewRecordWriter Writer(object? reply) => new(store, s => launched.GetValueOrDefault(s), (message, _) =>
    {
        var frame = JsonSerializer.SerializeToElement(message(7));
        sent.Add(frame);
        return Task.FromResult(reply is null ? (JsonElement?)null : JsonSerializer.SerializeToElement(reply));
    });

    static JsonElement Ask(object data) => JsonSerializer.SerializeToElement(data);

    AgentAuditLog Audit => new(root);

    static JsonElement Result(object? reply) => JsonSerializer.SerializeToElement(reply, ProtocolJson.Options);

    static readonly object Ok = new { t = "review-result", id = 7, error = (string?)null, record = new { family = "claude", revision = 1 } };

    [Fact]
    public async Task Each_write_goes_as_the_callers_own_session_with_its_launched_models_family()
    {
        var writer = Writer(Ok);
        var claim = Result(await writer.HandleAsync(Hello(), ReviewRecordWriter.ClaimOp, Ask(new { repository = "danswett/agent-bridge", pr = 7300, head = Head }), Audit));
        Assert.Equal(("claude", 1), (claim.GetProperty("family").GetString(), claim.GetProperty("record").GetProperty("revision").GetInt32()));
        await writer.HandleAsync(Hello(), ReviewRecordWriter.VerdictOp, Ask(new { repository = "danswett/agent-bridge", pr = 7300, head = Head, verdict = "NOT CLEAN", summary = "P1: x" }), Audit);
        await writer.HandleAsync(Hello(), ReviewRecordWriter.VerdictOp, Ask(new { repository = "danswett/agent-bridge", pr = 7300, head = Head, verdict = "CLEAN" }), Audit);
        await writer.HandleAsync(Hello(), ReviewRecordWriter.ReleaseOp, Ask(new { repository = "danswett/agent-bridge", pr = 7300, head = Head }), Audit);

        Assert.Equal(["review-claim", "review-verdict", "review-verdict", "review-release"], sent.Select(f => f.GetProperty("t").GetString()));
        Assert.All(sent, f => Assert.Equal(("sess-reader", "claude", Head), (f.GetProperty("readerSession").GetString(), f.GetProperty("family").GetString(), f.GetProperty("head").GetString())));
        Assert.Equal("claude-sonnet-5.5", sent[0].GetProperty("model").GetString());
        Assert.Equal(("NOT CLEAN", "P1: x"), (sent[1].GetProperty("verdict").GetString(), sent[1].GetProperty("summary").GetString()));
        Assert.False(sent[2].TryGetProperty("summary", out _));
        Assert.False(sent[3].TryGetProperty("model", out _));
        Assert.Equal("gpt", ReviewRecordWriter.FamilyOf("gpt-6.1-sol"));
    }

    [Fact]
    public async Task A_session_not_launched_as_a_reader_or_naming_its_family_or_session_is_refused_before_the_relay()
    {
        var writer = Writer(Ok);
        var record = new { repository = "danswett/agent-bridge", pr = 1, head = Head };
        await Assert.ThrowsAsync<InvalidOperationException>(() => writer.HandleAsync(new Chan(), ReviewRecordWriter.ClaimOp, Ask(record), Audit));
        await Assert.ThrowsAsync<InvalidOperationException>(() => writer.HandleAsync(Hello("sess-other"), ReviewRecordWriter.ClaimOp, Ask(record), Audit));
        await Assert.ThrowsAsync<InvalidOperationException>(() => writer.HandleAsync(Hello("sess-unlaunched"), ReviewRecordWriter.ClaimOp, Ask(record), Audit));
        await Assert.ThrowsAsync<ArgumentException>(() => writer.HandleAsync(Hello(), ReviewRecordWriter.ClaimOp, Ask(new { repository = "danswett/agent-bridge", pr = 1, head = Head, family = "gpt" }), Audit));
        await Assert.ThrowsAsync<ArgumentException>(() => writer.HandleAsync(Hello(), ReviewRecordWriter.ClaimOp, Ask(new { repository = "danswett/agent-bridge", pr = 1, head = Head, readerSession = "x" }), Audit));
        await Assert.ThrowsAsync<ArgumentException>(() => writer.HandleAsync(Hello(), ReviewRecordWriter.ReleaseOp, Ask(new { repository = "danswett/agent-bridge", pr = 1, head = Head, verdict = "CLEAN" }), Audit));
        await Assert.ThrowsAsync<ArgumentException>(() => writer.HandleAsync(Hello(), ReviewRecordWriter.VerdictOp, Ask(new { repository = "danswett/agent-bridge", pr = 1, head = Head, verdict = "MAYBE" }), Audit));
        await Assert.ThrowsAsync<ArgumentException>(() => writer.HandleAsync(Hello(), ReviewRecordWriter.VerdictOp,
            Ask(new { repository = "danswett/agent-bridge", pr = 1, head = Head, verdict = "CLEAN", summary = new string('x', ReviewRecordWriter.MaxSummary + 1) }), Audit));
        await Assert.ThrowsAsync<ArgumentException>(() => writer.HandleAsync(Hello(), ReviewRecordWriter.ClaimOp, Ask(new { repository = "danswett/agent-bridge", pr = 1, head = Head.ToUpperInvariant() }), Audit));
        Assert.Empty(sent);
        Assert.Equal(["claude"], new[] { "claude-opus-5.5" }.Select(ReviewRecordWriter.FamilyOf));    // a builder's model is a family too; the relay's conflict keeps reads apart
    }

    [Theory]
    [InlineData(ReviewRecordWriter.ClaimOp), InlineData(ReviewRecordWriter.ReleaseOp), InlineData(ReviewRecordWriter.VerdictOp)]
    public async Task A_credential_without_read_scope_or_an_unwritable_audit_is_refused_before_the_relay(string op)
    {
        var writer = Writer(Ok);
        var ask = op == ReviewRecordWriter.VerdictOp ? Ask(new { repository = "danswett/agent-bridge", pr = 1, head = Head, verdict = "CLEAN" })
            : Ask(new { repository = "danswett/agent-bridge", pr = 1, head = Head });
        var low = await Assert.ThrowsAsync<InvalidOperationException>(() => writer.HandleAsync(Hello(scope: AgentProtocol.ScopeNone), op, ask, Audit));
        Assert.Contains("needs at least 'read'", low.Message);
        await Assert.ThrowsAnyAsync<Exception>(() => writer.HandleAsync(Hello(), op, ask, audit: null));
        Assert.Empty(sent);
    }

    [Fact]
    public void A_summary_files_byte_order_mark_is_not_part_of_the_findings_or_the_limit()
    {
        byte[] bom = [0xEF, 0xBB, 0xBF];
        Assert.Equal("P1: x", ReviewWriteCommands.Summary([.. bom, .. "P1: x"u8]));
        Assert.Equal(ReviewRecordWriter.MaxSummary, ReviewWriteCommands.Summary([.. bom, .. new byte[ReviewRecordWriter.MaxSummary]])!.Length);
        Assert.Null(ReviewWriteCommands.Summary(new byte[ReviewRecordWriter.MaxSummary + 1]));
        Assert.Throws<System.Text.DecoderFallbackException>(() => ReviewWriteCommands.Summary([0xFF]));
    }

    [Fact]
    public async Task The_relays_code_is_passed_on_and_anything_else_is_unavailable()
    {
        var record = Ask(new { repository = "danswett/agent-bridge", pr = 1, head = Head });
        Assert.Equal("held", Result(await Writer(new { t = "review-result", id = 7, error = "held" }).HandleAsync(Hello(), ReviewRecordWriter.ClaimOp, record, Audit)).GetProperty("error").GetString());
        Assert.Equal("unavailable", Result(await Writer(null).HandleAsync(Hello(), ReviewRecordWriter.ClaimOp, record, Audit)).GetProperty("error").GetString());
        Assert.Equal("unavailable", Result(await Writer(new { t = "seat-result", id = 7, error = (string?)null }).HandleAsync(Hello(), ReviewRecordWriter.ClaimOp, record, Audit)).GetProperty("error").GetString());
        Assert.Equal("unavailable", Result(await Writer(new { t = "review-result", id = 7, error = (string?)null }).HandleAsync(Hello(), ReviewRecordWriter.ClaimOp, record, Audit)).GetProperty("error").GetString());
    }

    [Fact]
    public void The_command_parses_each_verb_and_refuses_a_verdict_where_it_does_not_belong()
    {
        Assert.Equal(("claim", 7300, (string?)null), ReviewWriteCommands.Parse(["review", "claim", "--repo", "a/b", "--pr", "7300", "--head", Head]) is { } c ? (c.Verb, c.Pr, c.Verdict) : default);
        Assert.Equal("NOT CLEAN", ReviewWriteCommands.Parse(["review", "verdict", "--repo", "a/b", "--pr", "1", "--head", Head, "--verdict", "NOT CLEAN", "--summary-file", "f.txt"])!.Verdict);
        Assert.Null(ReviewWriteCommands.Parse(["review", "verdict", "--repo", "a/b", "--pr", "1", "--head", Head]));
        Assert.Null(ReviewWriteCommands.Parse(["review", "claim", "--repo", "a/b", "--pr", "1", "--head", Head, "--verdict", "CLEAN"]));
        Assert.Null(ReviewWriteCommands.Parse(["review", "release", "--repo", "a/b", "--pr", "0", "--head", Head]));
        Assert.Null(ReviewWriteCommands.Parse(["review", "read", "--repo", "a/b", "--pr", "1", "--head", Head]));
    }
    // The host binds the family to the restore record's launch, dispatches the three ops, and routes the command.
    [Fact]
    public void The_host_wires_the_writer_to_its_launches_its_pipe_and_its_command()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(root.FullName, "AgentBridge.slnx"))) { root = root.Parent ?? throw new IOException("repository root not found"); }
        string Source(string file) => File.ReadAllText(Path.Combine(root.FullName, "src", "AgentBridge.Host", file));
        Assert.Matches(@"new AgentBridge\.Host\.Fleet\.ReviewRecordWriter\(agentCredentials, restore\.LaunchedModelOf\)", Source("Program.cs"));
        Assert.Matches(@"reviewWrites: reviewWriter\)", Source("Program.cs"));
        Assert.Matches(@"reviewWriter\.Attach\(relay\);", Source("Program.cs"));
        Assert.Matches(@"if \(ReviewWriteCommands\.Handles\(args\)\)", Source("Program.cs"));
        Assert.Matches(@"if \(AgentBridge\.Host\.Fleet\.ReviewRecordWriter\.Handles\(op\)\) \{ return await \(reviewWrites \?\?", Source("LocalApi.cs"));
    }
    // An oversized summary file is refused before anything connects, reading no more than one byte past the limit.
    [Fact]
    public async Task An_oversized_summary_file_is_refused_before_the_host_is_asked()
    {
        var file = Path.Combine(root, "summary.txt");
        await File.WriteAllBytesAsync(file, new byte[ReviewRecordWriter.MaxSummary * 64]);
        var connected = false;
        var error = new StringWriter();
        var code = await ReviewWriteCommands.RunAsync(["review", "verdict", "--repo", "a/b", "--pr", "1", "--head", Head, "--verdict", "CLEAN", "--summary-file", file],
            root, new StringWriter(), error, _ => { connected = true; throw new IOException("no host"); }, "token");
        Assert.Equal((2, false), (code, connected));
        Assert.Contains("over 4096 bytes", error.ToString());
    }
}