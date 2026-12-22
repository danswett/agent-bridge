using System.Text;
using System.Text.Json;
using AgentBridge.Host;
using AgentBridge.Host.Fleet;
using AgentBridge.Local;
using AgentBridge.Protocol;
using AgentBridge.Transport;
using Microsoft.Extensions.Time.Testing;
using Xunit;

// review-records.md S4b-2: the reader's own verdict. The session is the credential's and the family the reading's; the CLI carries only the token.
public sealed class ReviewVerdictTests : IDisposable
{
    static readonly string Head = new('c', 40);
    static readonly DateTimeOffset Started = new(2026, 12, 14, 12, 0, 0, TimeSpan.Zero);
    readonly string root = Path.Combine(Path.GetTempPath(), "abverdict-" + Guid.NewGuid().ToString("N")[..8]);
    readonly AgentCredentials store;
    readonly Chan reader = new(), stranger = new();
    readonly List<JsonElement> sent = [];
    string? verdictReply;
    bool verdictLost, verdictSilent;

    public ReviewVerdictTests()
    {
        Directory.CreateDirectory(root);
        store = new AgentCredentials(root, "machine1");
        var token = store.Mint("sess-1", "launch-1", 100, Started, AgentProtocol.ScopeRead);
        store.Accept(reader, store.Check(token, new ProcessAncestry([new PeerProcess(100, Started, "agent.exe")], true)).Accepted!);
    }

    public void Dispose() { try { Directory.Delete(root, true); } catch (IOException) { } }

    // One claude reader, launched as sess-1 and handed the claim at once; its renewals run until the test cancels them.
    async Task<(ReviewReaders Readers, CancellationTokenSource Stop, Task Run)> Reading()
    {
        var readers = new ReviewReaders((message, _) =>
        {
            JsonElement m;
            lock (sent) { m = JsonSerializer.SerializeToElement(message(sent.Count + 1)); sent.Add(m); }
            var verdict = m.GetProperty("t").GetString() == "review-verdict";
            if (verdict && verdictLost) { throw new TimeoutException(); }
            var error = verdict ? verdictReply : null;
            return Task.FromResult<JsonElement?>(verdict && verdictSilent ? null : JsonSerializer.SerializeToElement(new { t = "review-result", id = 1, error }));
        }, (_, _) => Task.FromResult<string?>("sess-1"), s => s == "sess-1",
            new Dictionary<string, string> { ["gpt"] = "gpt-6.1-sol", ["claude"] = "claude-sonnet-5.5" }, new FakeTimeProvider());
        var stop = new CancellationTokenSource();
        var run = readers.RunAsync("danswett/agent-bridge", 7366, Head, "chief-1", ["claude"], stop.Token);
        for (var i = 0; i < 500 && readers.Of("sess-1") is null; i++) { await Task.Delay(10); }
        Assert.NotNull(readers.Of("sess-1"));
        return (readers, stop, run);
    }

    JsonElement[] Verdicts() { lock (sent) { return [.. sent.Where(m => m.GetProperty("t").GetString() == "review-verdict")]; } }

    static JsonElement Body(string repository = "Danswett/Agent-Bridge", int pr = 7366, string? head = null, string verdict = "NOT CLEAN",
        string? summary = "one finding\n\tline 2") => JsonSerializer.SerializeToElement(new { repository, pr, head = head ?? Head, verdict, summary });

    static string Error(object reply) => JsonSerializer.SerializeToElement(reply).GetProperty("error").GetString() ?? "";

    [Fact]
    public async Task A_verdict_is_written_as_the_credential_session_with_the_family_and_key_of_its_reading()
    {
        var (readers, stop, run) = await Reading();
        var lines = new List<string>();
        var reply = JsonSerializer.SerializeToElement(await ReviewVerdict.HandleAsync(store, readers, reader, Body(), lines.Add));
        Assert.True(reply.GetProperty("written").GetBoolean());
        var v = Assert.Single(Verdicts());
        Assert.Equal(("danswett/agent-bridge", 7366, Head, "claude", "sess-1", "NOT CLEAN", "one finding\n\tline 2"),
            (v.GetProperty("repository").GetString(), v.GetProperty("pr").GetInt32(), v.GetProperty("head").GetString(), v.GetProperty("family").GetString(),
             v.GetProperty("readerSession").GetString(), v.GetProperty("verdict").GetString(), v.GetProperty("summary").GetString()));
        Assert.DoesNotContain(lines, l => l.Contains("finding", StringComparison.Ordinal));

        verdictReply = "final";                                           // the relay's refusal comes back as its code
        Assert.Equal("final", Error(await ReviewVerdict.HandleAsync(store, readers, reader, Body(verdict: "CLEAN", summary: null))));
        Assert.Equal(JsonValueKind.Null, Verdicts()[1].GetProperty("summary").ValueKind);
        // Sent but unanswered is not a refusal: the relay may have written it.
        verdictSilent = true;
        Assert.Equal("unknown", Error(await ReviewVerdict.HandleAsync(store, readers, reader, Body())));
        (verdictSilent, verdictLost) = (false, true);
        Assert.Equal("unknown", Error(await ReviewVerdict.HandleAsync(store, readers, reader, Body())));
        (verdictLost, verdictReply) = (false, "unavailable");               // the relay says unavailable for a submit that may have landed
        Assert.Equal("unknown", Error(await ReviewVerdict.HandleAsync(store, readers, reader, Body())));
        Assert.Equal(5, Verdicts().Length);
        verdictReply = null;                                                // a log that throws leaves a written verdict written
        Assert.True(JsonSerializer.SerializeToElement(await ReviewVerdict.HandleAsync(store, readers, reader, Body(), _ => throw new IOException()))
            .GetProperty("written").GetBoolean());
        stop.Cancel();
        await run.ContinueWith(_ => { });
    }

    [Fact]
    public async Task Anything_but_the_reading_session_naming_its_own_head_is_refused_and_nothing_is_sent()
    {
        var (readers, stop, run) = await Reading();
        Assert.Equal("not-allowed", Error(await ReviewVerdict.HandleAsync(store, readers, stranger, Body())));
        Assert.Equal("not-allowed", Error(await ReviewVerdict.HandleAsync(null, readers, reader, Body())));
        Assert.Equal("unavailable", Error(await ReviewVerdict.HandleAsync(store, null, reader, Body())));
        Assert.Equal("not-reading", Error(await ReviewVerdict.HandleAsync(store, readers, reader, Body(head: new string('d', 40)))));
        Assert.Equal("not-reading", Error(await ReviewVerdict.HandleAsync(store, readers, reader, Body(pr: 7367))));
        Assert.Equal("not-reading", Error(await ReviewVerdict.HandleAsync(store, readers, reader, Body(repository: "danswett/other"))));
        foreach (var bad in new[]
        {
            Body(verdict: "clean"), Body(summary: new string('x', ReviewVerdict.MaxSummary + 1)), Body(summary: "bell\a"), Body(pr: 0),
            JsonSerializer.SerializeToElement(new { repository = "danswett/agent-bridge", pr = 7366, head = Head, verdict = "CLEAN", readerSession = "sess-2" }),
            JsonSerializer.SerializeToElement(new { repository = "danswett/agent-bridge", pr = 7366, head = Head, verdict = "CLEAN", family = "gpt" }),
            JsonSerializer.SerializeToElement(new { repository = "danswett/agent-bridge", pr = "7366", head = Head, verdict = "CLEAN" }),
        })
        { Assert.Equal("bad-request", Error(await ReviewVerdict.HandleAsync(store, readers, reader, bad))); }
        Assert.Empty(Verdicts());
        stop.Cancel();
        await run.ContinueWith(_ => { });
    }

    [Fact]
    public async Task The_pipe_routes_review_verdict_to_the_host_readers_and_answers_unavailable_while_dark()
    {
        var sessions = new SessionService(null!, new MachineInfo("machine1", "Test", "windows", "0.1.0"));
        var handle = LocalApi.Handler(sessions, null!, new FixedCallerGuard(new(CallerKind.Agent, "fixture")), credentials: store);
        Assert.Equal("unavailable", Error((await handle(reader, ReviewVerdict.Op, Body()))!));
        var (readers, stop, run) = await Reading();
        sessions.ReviewReaders = readers;
        Assert.True(JsonSerializer.SerializeToElement(await handle(reader, ReviewVerdict.Op, Body())).GetProperty("written").GetBoolean());
        Assert.Single(Verdicts());
        stop.Cancel();
        await run.ContinueWith(_ => { });
    }

    // CLI: (args, token) -> exit, with what reached the host.
    readonly List<(string Op, JsonElement? Data)> calls = [];
    Func<string, object?, Task<JsonElement>> Host(Func<string, JsonElement> answer) => (op, data) =>
    {
        calls.Add((op, data is null ? null : JsonSerializer.SerializeToElement(data, ProtocolJson.Options)));
        return Task.FromResult(answer(op));
    };

    async Task<(int Exit, string Out, string Err)> Cli(string[] args, string? token = "tok", Func<string, JsonElement>? answer = null)
    {
        var (output, error) = (new StringWriter(), new StringWriter());
        var exit = await ReviewVerdict.RunAsync(args, root, output, error, token,
            Host(answer ?? (op => JsonSerializer.SerializeToElement(op == ReviewVerdict.Op ? new { written = true } : new object()))));
        return (exit, output.ToString(), error.ToString());
    }

    static string[] Args(params string[] extra) =>
        ["review", "verdict", "--repository", "danswett/agent-bridge", "--pr", "7366", "--head", Head, .. extra];

    [Fact]
    public async Task The_cli_sends_only_the_validated_verdict_on_the_session_credential()
    {
        var file = Path.Combine(root, "summary.txt");
        File.WriteAllText(file, "\uFEFFfinding: none", new UTF8Encoding(false));
        var (exit, output, _) = await Cli(Args("--verdict", "NOT CLEAN", "--summary-file", file));
        Assert.Equal(ReviewVerdict.Exit.Written, exit);
        Assert.Contains("written (NOT CLEAN)", output);
        Assert.Equal([Ops.Hello, AgentProtocol.Hello, ReviewVerdict.Op], calls.Select(c => c.Op));
        Assert.Equal("tok", calls[1].Data!.Value.GetProperty("token").GetString());
        var body = calls[2].Data!.Value;
        Assert.Equal(["repository", "pr", "head", "verdict", "summary"], body.EnumerateObject().Select(p => p.Name));
        Assert.Equal("finding: none", body.GetProperty("summary").GetString());
        Assert.Equal(ReviewVerdict.Exit.Written, (await Cli(Args("--verdict", "CLEAN"))).Exit);
        Assert.False(calls[5].Data!.Value.TryGetProperty("summary", out _));
    }

    [Fact]
    public async Task The_cli_refuses_bad_arguments_and_a_missing_credential_before_reaching_the_host()
    {
        var big = Path.Combine(root, "big.txt");
        File.WriteAllBytes(big, Encoding.UTF8.GetBytes(new string('x', ReviewVerdict.MaxSummary + 1)));
        var latin = Path.Combine(root, "latin.txt");
        File.WriteAllBytes(latin, [0x66, 0xE9, 0x65]);
        foreach (var args in new[]
        {
            Args(), Args("--verdict", "clean"), Args("--verdict", "CLEAN", "--verdict", "CLEAN"), Args("--verdict", "CLEAN", "--summary-file", big),
            Args("--verdict", "CLEAN", "--summary-file", latin), Args("--verdict", "CLEAN", "--summary-file", Path.Combine(root, "missing.txt")),
            Args("--verdict", "CLEAN", "--session", "sess-2"), Args("--verdict", "CLEAN", "--profile", "../x"),
            ["review", "verdict", "--repository", "danswett/agent-bridge", "--pr", "+7366", "--head", Head, "--verdict", "CLEAN"],
            ["review", "verdict", "--repository", "danswett/agent-bridge", "--pr", "7366", "--head", Head.ToUpperInvariant(), "--verdict", "CLEAN"],
        })
        { Assert.Equal(ReviewVerdict.Exit.Usage, (await Cli(args)).Exit); }
        Assert.Equal(ReviewVerdict.Exit.NotAnAgent, (await Cli(Args("--verdict", "CLEAN"), token: " ")).Exit);
        Assert.Empty(calls);
    }

    [Fact]
    public async Task The_cli_maps_refusals_to_their_closed_codes_and_an_unanswered_send_to_unconfirmed()
    {
        JsonElement Refused(string code) => JsonSerializer.SerializeToElement(new { written = false, error = code });
        var (exit, _, err) = await Cli(Args("--verdict", "CLEAN"), answer: op => op == ReviewVerdict.Op ? Refused("not-reading") : default);
        Assert.Equal((ReviewVerdict.Exit.Refused, "review verdict: refused not-reading"), (exit, err.Trim()));
        foreach (var code in new[] { "<b>spoof</b>", "", "Final" })           // outside the closed set: never echoed, never a refusal
        {
            (exit, _, err) = await Cli(Args("--verdict", "CLEAN"), answer: op => op == ReviewVerdict.Op ? Refused(code) : default);
            Assert.Equal(ReviewVerdict.Exit.Unconfirmed, exit);
            Assert.DoesNotContain("spoof", err);
        }
        Assert.Equal(ReviewVerdict.Exit.Refused, (await Cli(Args("--verdict", "CLEAN"), answer: op => op == ReviewVerdict.Op ? Refused("too-many") : default)).Exit);
        Assert.Equal(ReviewVerdict.Exit.Unavailable, (await Cli(Args("--verdict", "CLEAN"), answer: op => op == ReviewVerdict.Op ? Refused("busy") : default)).Exit);
        (exit, _, err) = await Cli(Args("--verdict", "CLEAN"), answer: op => op == ReviewVerdict.Op ? Refused("unknown") : default);
        Assert.Equal(ReviewVerdict.Exit.Unconfirmed, exit);
        Assert.Contains("unconfirmed", err);
        (exit, _, err) = await Cli(Args("--verdict", "CLEAN"), answer: op => op == ReviewVerdict.Op ? throw new TimeoutException() : default);
        Assert.Equal(ReviewVerdict.Exit.Unconfirmed, exit);
        Assert.Contains("unconfirmed", err);
        (exit, _, err) = await Cli(Args("--verdict", "CLEAN"), answer: op => op == ReviewVerdict.Op ? throw new HostErrorException("malformed reply") : default);
        Assert.Equal(ReviewVerdict.Exit.Unconfirmed, exit);
        Assert.Contains("unconfirmed", err);
        (exit, _, _) = await Cli(Args("--verdict", "CLEAN"), answer: op => op == AgentProtocol.Hello ? throw new HostErrorException("refused") : default);
        Assert.Equal(ReviewVerdict.Exit.NotAnAgent, exit);
        // A reply that is not plainly written or plainly refused may have been written.
        foreach (var odd in new[] { """{"written":true,"error":"unknown"}""", """{"written":false}""", "{}", """{"written":false,"error":"\uD800"}""", """{"written":"yes"}""" })
        { Assert.Equal(ReviewVerdict.Exit.Unconfirmed, (await Cli(Args("--verdict", "CLEAN"), answer: op => op == ReviewVerdict.Op ? JsonDocument.Parse(odd).RootElement : default)).Exit); }
    }

    [Theory]
    [InlineData("""{"t":"review-result","id":1,"error":null}""", null)]
    [InlineData("""{"t":"review-result","id":1,"error":"final"}""", "final")]
    [InlineData("""{"t":"review-result","id":1}""", "unknown")]
    [InlineData("""{"t":"review-result","id":1,"error":42}""", "unknown")]
    [InlineData("""{"t":"review-result","id":1,"error":""}""", "unknown")]
    [InlineData("""{"t":"review-result","id":1,"error":"no-such-code"}""", "unknown")]
    [InlineData("""{"t":"review-result","id":1,"error":"\uD800"}""", "unknown")]
    [InlineData("[]", "unknown")]
    public void A_relay_reply_that_is_neither_written_nor_a_code_is_unknown(string reply, string? expected) =>
        Assert.Equal(expected, ReviewReaders.Outcome(JsonDocument.Parse(reply).RootElement));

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
