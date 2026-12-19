using System.Text.Json;
using System.Threading.Channels;
using AgentBridge.Host;
using AgentBridge.Inbox.Contract;
using AgentBridge.Transport;
using Xunit;

// headless ask_user Q3, the keeper's side of keeper.question: each form its runtime opens is reported with the keeper's epoch and the form's
// turn, a report that failed is tried again while the form is open, and every connection the session is named on hears the forms still open.
public sealed class KeeperQuestionReportsTests
{
    sealed class Conn(bool fails = false) : IClientChannel
    {
        public readonly List<JsonElement> Reports = [];
        public bool Fails = fails;
        public string PeerId => "host";
        public string PeerName => "host";
        public string PeerKind => "host";
        public bool IsOpen => true;
        public Task Closed => Task.Delay(Timeout.Infinite);
        public ChannelReader<ChannelEvent> Events => Channel.CreateUnbounded<ChannelEvent>().Reader;
        public Exception? CloseReason => null;
        public Task<long> SendEventAsync(string name, object? data = null, CancellationToken ct = default) => Task.FromResult(0L);
        public Task<JsonElement> RequestAsync(string op, object? data = null, TimeSpan? timeout = null, CancellationToken ct = default, Action<JsonElement>? progress = null)
        {
            if (Fails) { throw new IOException("the host went"); }
            Assert.Equal(KeeperQuestionOp.Op, op);
            lock (Reports) { Reports.Add(JsonSerializer.SerializeToElement(data)); }
            return Task.FromResult(JsonSerializer.SerializeToElement(new { ok = true, result = new { result = "recorded" } }));
        }
        public Task<(JsonElement Response, long EventsBefore)> RequestOrderedAsync(string op, object? data = null, TimeSpan? timeout = null, CancellationToken ct = default, Action<JsonElement>? progress = null) =>
            throw new NotSupportedException();
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        public string[] Questions() { lock (Reports) { return [.. Reports.Where(r => r.TryGetProperty("question", out _)).Select(r => r.GetProperty("question").GetString()!)]; } }
        public string[] Refusals() { lock (Reports) { return [.. Reports.Where(r => r.TryGetProperty("state", out _)).Select(r => r.GetProperty("reason").GetString()!)]; } }
    }

    // L2: a form the runtime cancelled is told once, with its reason only; one before the naming waits for it, and a reconnect never repeats it.
    [Fact]
    public async Task A_refused_form_is_reported_once_with_its_reason_and_one_before_the_naming_waits_for_it()
    {
        var (request, epoch) = (Guid.NewGuid(), Guid.NewGuid());
        string? named = null;
        var current = new Conn();
        var reports = new KeeperQuestionReports(request, () => named, epoch, () => current, _ => { }) { Retry = TimeSpan.FromMilliseconds(10) };
        var events = Channel.CreateUnbounded<RuntimeEvent>();
        using var stop = new CancellationTokenSource();
        var running = reports.RunAsync(events.Reader.ReadAllAsync(), stop.Token);

        events.Writer.TryWrite(new(1, "question-refused:forms-off", null, "acp-turn-1", null, null));
        await Task.Delay(50);
        Assert.Empty(current.Reports);
        named = "sess_1";
        await reports.ReportAllAsync(current, default);
        Assert.Equal(["forms-off"], current.Refusals());
        var report = current.Reports[0];
        Assert.Equal((request.ToString("D"), "sess_1", epoch.ToString("D"), "refused", 5),
            (report.GetProperty("request").GetString(), report.GetProperty("session").GetString(), report.GetProperty("epoch").GetString(),
             report.GetProperty("state").GetString(), report.EnumerateObject().Count()));

        events.Writer.TryWrite(new(2, "question-refused:unreadable", null, "acp-turn-1", Guid.NewGuid(), null));
        await Until(() => current.Refusals().Length == 2);
        Assert.Equal(["forms-off", "unreadable"], current.Refusals());
        var renamed = new Conn();
        await reports.ReportAllAsync(renamed, default);
        Assert.Empty(renamed.Reports);

        stop.Cancel();
        await running;
    }

    [Fact]
    public async Task Each_open_form_is_reported_retried_while_open_and_reported_again_to_a_newly_named_connection()
    {
        var (request, epoch) = (Guid.NewGuid(), Guid.NewGuid());
        var (first, second, closed) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var current = new Conn(fails: true);
        var log = new List<string>();
        var reports = new KeeperQuestionReports(request, () => "sess_1", epoch, () => current, line => { lock (log) { log.Add(line); } })
        { Retry = TimeSpan.FromMilliseconds(10) };
        var events = Channel.CreateUnbounded<RuntimeEvent>();
        using var stop = new CancellationTokenSource();
        var running = reports.RunAsync(events.Reader.ReadAllAsync(), stop.Token);

        events.Writer.TryWrite(new(1, "question", null, "acp-turn-1", first, null));
        events.Writer.TryWrite(new(2, "question", null, "acp-turn-1", closed, null));
        events.Writer.TryWrite(new(3, "question-closed", null, null, closed, null));
        await Until(() => { lock (log) { return log.Count >= 2; } });
        current.Fails = false; // the host is back: the open form's report goes through, the closed one's never does
        await Until(() => current.Questions().Length > 0);
        Assert.Equal([first.ToString("D")], current.Questions());
        var report = current.Reports[0];
        Assert.Equal((request.ToString("D"), "sess_1", epoch.ToString("D"), "acp-turn-1"),
            (report.GetProperty("request").GetString(), report.GetProperty("session").GetString(), report.GetProperty("epoch").GetString(), report.GetProperty("turn").GetString()));

        events.Writer.TryWrite(new(4, "question", null, "acp-turn-1", second, null));
        events.Writer.TryWrite(new(5, "question-resolved", null, null, first, null));
        await Until(() => current.Questions().Length == 2);
        var renamed = new Conn();
        await reports.ReportAllAsync(renamed, default);
        Assert.Equal([second.ToString("D")], renamed.Questions());

        stop.Cancel();
        await running;
    }

    static async Task Until(Func<bool> done)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!done()) { Assert.True(DateTime.UtcNow < deadline, "timed out"); await Task.Delay(5); }
    }
}
