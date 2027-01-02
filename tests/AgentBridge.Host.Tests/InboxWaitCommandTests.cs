using System.Text.Json;
using AgentBridge.Host;
using Microsoft.Extensions.Time.Testing;
using Xunit;

// #9085 S3: `agent-bridge-host inbox wait`, an elevated session's stand-in for the doorbell no one may type into it.
public sealed class InboxWaitCommandTests
{
    const string Session = "0f8e2c1a3b4d4e5f";
    const string Line = "[ab:inbox r=0 n=1 seq=m3-m3 run: agent-bridge-host inbox read --session-id 0f8e2c1a3b4d4e5f --through m3]";
    readonly FakeTimeProvider time = new(new DateTimeOffset(2026, 12, 17, 20, 0, 0, TimeSpan.Zero));
    readonly List<string> asked = [];

    Func<object, TimeSpan, Task<JsonElement>> Host(params object[] replies) => (data, _) =>
    {
        asked.Add(JsonSerializer.Serialize(data));
        return Task.FromResult(JsonSerializer.SerializeToElement(replies[Math.Min(asked.Count - 1, replies.Length - 1)]));
    };

    Task<int> Run(Func<object, TimeSpan, Task<JsonElement>> host, TextWriter output, TextWriter error, params string[] options) =>
        Open(_ => Task.CompletedTask, host, output, error, options);

    Task<int> Open(Func<TimeSpan, Task> open, Func<object, TimeSpan, Task<JsonElement>> host, TextWriter output, TextWriter error, params string[] options) =>
        InboxWaitCommand.ExecuteAsync(["inbox", "wait", .. options], output, error, open, host, time, d => { time.Advance(d); return Task.CompletedTask; });

    [Fact]
    public async Task It_waits_until_mail_is_unread_then_prints_the_doorbell_line_and_exits_0()
    {
        using var output = new StringWriter(); using var error = new StringWriter();
        Assert.Equal(0, await Run(Host(new { text = "" }, new { text = "" }, new { text = Line }), output, error, "--session-id", Session));
        Assert.Equal(Line + Environment.NewLine, output.ToString());
        Assert.Empty(error.ToString());
        Assert.Equal(3, asked.Count);
        // #9085 S3d-2: the first ask proves the reader, as a read would, so held mail is filed and can wake it; later asks only look.
        Assert.Equal($$"""{"session":"{{Session}}","prove":"reader"}""", asked[0]);
        Assert.All(asked.Skip(1), a => Assert.Equal($$"""{"session":"{{Session}}"}""", a));
    }

    [Fact]
    public async Task With_no_unread_mail_by_the_timeout_it_exits_32_and_prints_nothing()
    {
        using var output = new StringWriter(); using var error = new StringWriter();
        var from = time.GetUtcNow();
        Assert.Equal(InboxWaitCommand.TimedOut, await Run(Host(new { text = "" }), output, error, "--session-id", Session, "--timeout", "5"));
        Assert.Equal(32, InboxWaitCommand.TimedOut);
        Assert.Equal(TimeSpan.FromSeconds(5), time.GetUtcNow() - from);
        Assert.Empty(output.ToString());
        Assert.Equal("inbox wait: no unread messages before the timeout" + Environment.NewLine, error.ToString());
    }

    // #9121 review (G4MjP): the timeout bounds each request too. A reply later than the deadline is not printed, and a request the
    // deadline cut short is the timeout's 32, not unavailable's 20.
    [Theory, InlineData("late"), InlineData("stalled")]
    public async Task A_request_outlasting_the_timeout_exits_32_and_prints_nothing(string host)
    {
        using var output = new StringWriter(); using var error = new StringWriter();
        var budgets = new List<TimeSpan>();
        Task<JsonElement> Slow(object _, TimeSpan budget)
        {
            budgets.Add(budget);
            time.Advance(TimeSpan.FromSeconds(5));
            return host == "late" ? Task.FromResult(JsonSerializer.SerializeToElement(new { text = Line })) : throw new TimeoutException();
        }
        Assert.Equal(InboxWaitCommand.TimedOut, await Run(Slow, output, error, "--session-id", Session, "--timeout", "1"));
        Assert.Equal([TimeSpan.FromSeconds(1)], budgets);
        Assert.Empty(output.ToString());
        Assert.Equal("inbox wait: no unread messages before the timeout" + Environment.NewLine, error.ToString());
    }

    // #9121 review (HWndj): the timeout starts before the connection, so a host that accepts it but stalls in the hello is the
    // timeout's 32 too, and no request is sent after it.
    [Fact]
    public async Task A_connection_stalling_past_the_timeout_exits_32_and_asks_nothing()
    {
        using var output = new StringWriter(); using var error = new StringWriter();
        var budgets = new List<TimeSpan>();
        Task Stalled(TimeSpan budget) { budgets.Add(budget); time.Advance(TimeSpan.FromSeconds(5)); throw new TimeoutException(); }
        Assert.Equal(InboxWaitCommand.TimedOut, await Open(Stalled, Host(new { text = Line }), output, error, "--session-id", Session, "--timeout", "1"));
        Assert.Equal([TimeSpan.FromSeconds(1)], budgets);
        Assert.Empty(asked);
        Assert.Empty(output.ToString());
        Assert.Equal("inbox wait: no unread messages before the timeout" + Environment.NewLine, error.ToString());
    }

    [Fact]
    public async Task A_refusal_keeps_inbox_reads_exit_code_and_a_bad_option_is_usage()
    {
        using var error = new StringWriter();
        Assert.Equal(InboxReadCommand.Exit.SessionMismatch, await Run(Host(new { refused = "session-mismatch" }), TextWriter.Null, error, "--session-id", Session));
        Assert.Equal("inbox wait: refused session-mismatch" + Environment.NewLine, error.ToString());
        Assert.Equal(InboxReadCommand.Exit.Unavailable, await Run((_, _) => throw new IOException("gone"), TextWriter.Null, TextWriter.Null, "--session-id", Session));
        string[][] usage = [[], ["--session-id"], ["--session-id", Session, "--timeout", "0"], ["--session-id", Session, "--timeout", "x"],
            ["--session-id", Session, "--through", "m1"], ["--session-id", Session, "--timeout", "86401"]];
        foreach (var bad in usage)
        { Assert.Equal(InboxReadCommand.Exit.Usage, await Run(Host(new { text = Line }), TextWriter.Null, TextWriter.Null, bad)); }
    }
}
