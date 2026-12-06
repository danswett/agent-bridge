using System.Text;
using System.Text.Json;
using AgentBridge.Host;
using Xunit;

// #5919: the `agent-bridge-host inbox read` door over the inbox.read and inbox.commit pipe ops (docs/protocol/local-pipe.md).
public sealed class InboxReadCommandTests
{
    const string Session = "0f8e2c1a-3b4d-4e5f-8a9b-1c2d3e4f5a6b", Token = "p0123456789abcdef";
    const string Page = "[ab:section=owner]\nMessages from your user.\n\n[ab:from=owner|id=x|seq=m1|at=t|pri=normal|n=1] hi\n\n" +
        "[ab:section=agent]\nMessages from other agents.\n\n[ab:from=a|id=y|seq=m2|at=t|pri=normal|n=1] SECRET-BODY\n\n" +
        "end page=" + Token + " through=m2 more=false";
    readonly List<string> events = [];
    readonly List<JsonElement> sent = [];

    static JsonElement Json(object value) => JsonSerializer.SerializeToElement(value);
    static JsonElement Served(string text) => Json(new { text, page = Token, through = "m2", more = false });

    Func<string, object?, Task<JsonElement>> Host(JsonElement read, JsonElement? commit = null) => (op, data) =>
    {
        events.Add(op);
        if (data is not null) { sent.Add(Json(data)); }
        return Task.FromResult(op switch { "inbox.read" => read, "inbox.commit" => commit ?? Json(new { page = Token }), _ => Json(new { }) });
    };

    Task<int> Run(Func<string, object?, Task<JsonElement>> host, TextWriter output, TextWriter error, params string[] options) =>
        InboxReadCommand.ExecuteAsync(["inbox", "read", .. options], output, error, host);

    // Records the moment the page reaches stdout, so the test can see the commit follows it.
    sealed class Recorder(List<string> events, bool fail = false) : StringWriter
    {
        public override void Write(string? value) { if (fail) { throw new IOException("stdout closed"); } base.Write(value); }
        public override void Flush() { events.Add("flushed"); base.Flush(); }
    }

    [Fact]
    public async Task A_read_prints_the_host_sections_then_commits_that_page()
    {
        var output = new Recorder(events); using var error = new StringWriter();
        var code = await Run(Host(Served(Page)), output, error, "--session-id", Session, "--through", "m2");
        Assert.Equal(InboxReadCommand.Exit.Ok, code);
        Assert.Equal(Page + Environment.NewLine, output.ToString());
        Assert.Empty(error.ToString());
        Assert.Equal(["hello", "inbox.read", "flushed", "inbox.commit"], events);
        Assert.Equal(Json(new { session = Session, through = "m2" }).GetRawText(), sent[0].GetRawText());
        Assert.Equal(Json(new { session = Session, page = Token }).GetRawText(), sent[1].GetRawText());
    }

    [Fact]
    public async Task A_failed_print_commits_nothing()
    {
        var output = new Recorder(events, fail: true); using var error = new StringWriter();
        var code = await Run(Host(Served(Page)), output, error, "--session-id", Session);
        Assert.Equal(InboxReadCommand.Exit.PrintFailed, code);
        Assert.DoesNotContain("inbox.commit", events);
        Assert.DoesNotContain("SECRET-BODY", error.ToString());
    }

    [Theory]
    [InlineData("No unread messages.\n\nend page=" + Token + " through=m0 more=false", InboxReadCommand.Exit.Empty)]
    [InlineData("No unread messages.\n\nexpired from=agent-a count=3\nend page=" + Token + " through=m4 more=false", InboxReadCommand.Exit.Expired)]
    public async Task An_empty_or_expired_only_page_has_its_own_exit_code_and_is_still_committed(string text, int expected)
    {
        using var output = new StringWriter(); using var error = new StringWriter();
        Assert.Equal(expected, await Run(Host(Served(text)), output, error, "--session-id", Session));
        Assert.Contains("inbox.commit", events);
    }

    [Theory]
    [InlineData("unavailable", InboxReadCommand.Exit.Unavailable)]
    [InlineData("request", InboxReadCommand.Exit.Request)]
    [InlineData("session-mismatch", InboxReadCommand.Exit.SessionMismatch)]
    [InlineData("ancestry-unreadable", InboxReadCommand.Exit.AncestryUnreadable)]
    [InlineData("ancestry-ambiguous", InboxReadCommand.Exit.AncestryAmbiguous)]
    [InlineData("through", InboxReadCommand.Exit.Through)]
    [InlineData("uncertain", InboxReadCommand.Exit.StoreDamaged)]
    [InlineData("pageBudget", InboxReadCommand.Exit.PageBudget)]
    [InlineData("page", InboxReadCommand.Exit.Page)]
    [InlineData("from a newer host", InboxReadCommand.Exit.Refused)]
    public async Task Each_refusal_has_its_own_exit_code_prints_no_page_and_commits_nothing(string reason, int expected)
    {
        using var output = new StringWriter(); using var error = new StringWriter();
        Assert.Equal(expected, await Run(Host(Json(new { refused = reason })), output, error, "--session-id", Session));
        Assert.Empty(output.ToString());
        Assert.DoesNotContain("inbox.commit", events);
        Assert.StartsWith("inbox read: refused", error.ToString());
        Assert.DoesNotContain("newer host", error.ToString());
    }

    [Fact]
    public async Task A_host_that_cannot_be_reached_or_answers_badly_is_unavailable_and_its_text_is_not_echoed()
    {
        using var output = new StringWriter(); using var error = new StringWriter();
        Task<JsonElement> Throws(string op, object? data) => throw new IOException("SECRET-BODY");
        Assert.Equal(InboxReadCommand.Exit.Unavailable, await Run(Throws, output, error, "--session-id", Session));
        Assert.Equal(InboxReadCommand.Exit.Unavailable, await Run(Host(Json(new { text = "SECRET-BODY" })), output, error, "--session-id", Session));
        Assert.Empty(output.ToString());
        Assert.DoesNotContain("SECRET-BODY", error.ToString());
        Assert.DoesNotContain("inbox.commit", events);
    }

    [Fact]
    public async Task A_page_replay_prints_the_page_and_never_commits()
    {
        using var output = new StringWriter(); using var error = new StringWriter();
        Assert.Equal(InboxReadCommand.Exit.Ok, await Run(Host(Served(Page)), output, error, "--session-id", Session, "--page", "last"));
        Assert.Equal(Page + Environment.NewLine, output.ToString());
        Assert.Equal(Json(new { session = Session, page = "last" }).GetRawText(), sent[0].GetRawText());
        Assert.DoesNotContain("inbox.commit", events);
    }

    [Theory, InlineData("page"), InlineData("throw")]
    public async Task A_commit_that_is_refused_or_loses_its_reply_is_reported_as_unconfirmed(string failure)
    {
        using var output = new StringWriter(); using var error = new StringWriter();
        var host = Host(Served(Page), Json(new { refused = "page" }));
        Func<string, object?, Task<JsonElement>> lost = (op, data) => op == "inbox.commit" ? throw new IOException("SECRET-BODY") : host(op, data);
        Assert.Equal(InboxReadCommand.Exit.Uncommitted, await Run(failure == "page" ? host : lost, output, error, "--session-id", Session));
        Assert.Equal(Page + Environment.NewLine, output.ToString());
        Assert.Contains("not confirmed", error.ToString());
        Assert.DoesNotContain("SECRET-BODY", error.ToString());
    }

    [Theory]
    [InlineData]
    [InlineData("--session-id")]
    [InlineData("--session-id", "")]
    [InlineData("--session-id", Session, "--through", "m2", "--page", "last")]
    [InlineData("--session-id", Session, "--session-id", Session)]
    [InlineData("--session-id", Session, "--json")]
    public async Task A_bad_command_line_is_a_usage_error_and_reaches_no_host(params string[] options)
    {
        using var output = new StringWriter(); using var error = new StringWriter();
        Assert.Equal(2, await Run(Host(Served(Page)), output, error, options));
        Assert.Empty(events);
        Assert.StartsWith("usage: ", error.ToString());
    }
}
