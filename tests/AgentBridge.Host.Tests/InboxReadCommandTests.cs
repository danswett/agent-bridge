using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using AgentBridge.Host;
using AgentBridge.Transport;
using Xunit;

// #5919: the `agent-bridge-host inbox read` door over the inbox.read and inbox.commit pipe ops (docs/protocol/local-pipe.md).
public sealed class InboxReadCommandTests : IDisposable
{
    const string Session = "0f8e2c1a-3b4d-4e5f-8a9b-1c2d3e4f5a6b", Token = "p0123456789abcdef";
    const string Page = "[ab:section=owner]\nMessages from your user.\n\n[ab:from=owner|id=x|seq=m1|at=t|pri=normal|n=1] hi\n\n" +
        "[ab:section=agent]\nMessages from other agents.\n\n[ab:from=a|id=y|seq=m2|at=t|pri=normal|n=1] SECRET-BODY\n\n" +
        "end page=" + Token + " through=m2 more=false";
    readonly List<string> events = [];
    readonly List<JsonElement> sent = [];
    readonly string folder = Directory.CreateTempSubdirectory("ab-ingest-").FullName;

    public void Dispose() { InboxIngestLog.SyncDirectory.Value = null; Directory.Delete(folder, recursive: true); }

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

    Task<int> Ingest(string folder, Func<string, object?, Task<JsonElement>> host, TextWriter output, params string[] options) =>
        InboxReadCommand.ExecuteAsync(["inbox", "read", "--session-id", Session, .. options], output, TextWriter.Null, host, folder);
    static Func<string, object?, Task<JsonElement>> Lost(Func<string, object?, Task<JsonElement>> host) => (op, data) => op == "inbox.commit" ? throw new IOException("lost") : host(op, data);
    string Logged() => string.Concat(Directory.GetFiles(folder, "*.log", SearchOption.AllDirectories).Select(File.ReadAllText));

    [Theory, InlineData(false), InlineData(true)]
    public async Task A_crash_before_output_or_after_flush_replays_the_same_id_flagged_then_dedupes(bool afterFlush)
    {
        using var crashed = new CrashOutput(afterFlush);
        await Assert.ThrowsAsync<OperationCanceledException>(() => Ingest(folder, Host(Served(Page)), crashed));
        Assert.Equal(afterFlush, crashed.ToString().Contains("SECRET-BODY"));
        Assert.DoesNotContain("inbox.commit", events);
        using var replay = new StringWriter(); using var repeated = new StringWriter();
        Assert.Equal(InboxReadCommand.Exit.Uncommitted, await Ingest(folder, Lost(Host(Served(Page))), replay));
        Assert.Contains("|id=y|seq=m2|at=t|pri=normal|n=1|replay=true] SECRET-BODY", replay.ToString());
        Assert.Equal(InboxReadCommand.Exit.Empty, await Ingest(folder, Host(Served(Page)), repeated));
        Assert.DoesNotContain("SECRET-BODY", repeated.ToString());
    }

    sealed class CrashOutput(bool afterFlush) : StringWriter
    {
        public override void Write(string? value) { if (!afterFlush) { throw new OperationCanceledException("crash before output"); } base.Write(value); }
        public override void Flush() { base.Flush(); throw new OperationCanceledException("crash after flush"); }
    }

    [Fact]
    public async Task An_unconfirmed_whole_emission_flags_a_part_after_another_pages_commit_compacts_the_log()
    {
        await Assert.ThrowsAsync<OperationCanceledException>(() => Ingest(folder, Host(Served(Page)), new CrashOutput(true)));
        var agent = Page.IndexOf("[ab:section=agent]");
        Assert.Equal(InboxReadCommand.Exit.Ok, await Ingest(folder, Host(Served(Page[..agent] + "end page=" + Token)), TextWriter.Null));
        using var output = new StringWriter();
        Assert.Equal(InboxReadCommand.Exit.Ok, await Ingest(folder, Host(Served(Page[agent..].Replace("|n=1]", "|n=1|part=1/2]"))), output));
        Assert.Contains("|id=y|seq=m2|at=t|pri=normal|n=1|part=1/2|replay=true] SECRET-BODY", output.ToString());
    }

    [Fact]
    public async Task Pages_served_again_before_their_commit_landed_print_each_body_once()
    {
        using var first = new StringWriter(); using var second = new StringWriter();
        Assert.Equal(InboxReadCommand.Exit.Uncommitted, await Ingest(folder, Lost(Host(Served(Page))), first));
        Assert.Equal(Page + Environment.NewLine, first.ToString());
        Assert.Equal(InboxReadCommand.Exit.Held, await Ingest(folder, Host(Served(Page.Replace("end page=", "[ab:held=1|authority=1] Unread messages the host could not verify: not shown, still unread.\n\nend page="))), second));
        Assert.DoesNotContain("SECRET-BODY", second.ToString());
        Assert.StartsWith("[ab:held=1|authority=1] Unread", second.ToString());
        Assert.Equal(Json(new { session = Session, page = Token }).GetRawText(), sent[^1].GetRawText());
    }

    // #6669 slice 2: the compact pointer names no id. The host resolves it from the caller's ancestry; the command then takes that
    // session's ledger lock and reads by id, so reads of one session still fetch, print and commit in turn.
    [Fact]
    public async Task A_read_without_an_id_reads_and_commits_as_the_session_the_host_resolved()
    {
        var resolved = Json(new { text = Page, page = Token, through = "m2", more = false, session = Session });
        using var output = new StringWriter();
        Assert.Equal(InboxReadCommand.Exit.Ok, await InboxReadCommand.ExecuteAsync(["inbox", "read", "--through", "m2"], output, TextWriter.Null, Host(resolved), folder));
        Assert.Equal(Page + Environment.NewLine, output.ToString());
        Assert.Equal([Json(new { }).GetRawText(), Json(new { session = Session, through = "m2" }).GetRawText(),
            Json(new { session = Session, page = Token }).GetRawText()], sent.Select(s => s.GetRawText()));
        // #8847: the resolve asks for no page, and while another reader holds the session's ingest lock no page is requested.
        sent.Clear();
        using (new InboxIngestLog(folder, Session))
        {
            Assert.Equal(InboxReadCommand.Exit.Unavailable, await InboxReadCommand.ExecuteAsync(["inbox", "read", "--through", "m2"], TextWriter.Null, TextWriter.Null, Host(resolved), folder));
        }
        Assert.Equal([Json(new { }).GetRawText()], sent.Select(s => s.GetRawText()));
        (string Reply, int Code)[] refused = [("ancestry-ambiguous", InboxReadCommand.Exit.AncestryAmbiguous), ("ancestry-foreign", InboxReadCommand.Exit.AncestryForeign)];
        foreach (var (reason, code) in refused)
        {
            using var error = new StringWriter();
            Assert.Equal(code, await InboxReadCommand.ExecuteAsync(["inbox", "read"], TextWriter.Null, error, Host(Json(new { refused = reason })), folder));
            Assert.Contains("inbox read: refused " + reason, error.ToString());
            Assert.Contains("--session-id", error.ToString());
        }
        using var unnamed = new StringWriter();
        Assert.Equal(InboxReadCommand.Exit.Unavailable, await InboxReadCommand.ExecuteAsync(["inbox", "read"], unnamed, TextWriter.Null, Host(Served(Page)), folder));
        Assert.Empty(unnamed.ToString());
    }

    [Fact]
    public async Task A_body_ingested_but_never_printed_is_printed_when_the_host_serves_its_page_again()
    {
        Assert.Equal(InboxReadCommand.Exit.PrintFailed, await Ingest(folder, Host(Served(Page)), new Recorder(events, fail: true)));
        using (var recovered = new InboxIngestLog(folder, Session))
        {
            using var held = new FileStream(Directory.GetFiles(folder, "*.log", SearchOption.AllDirectories).Single(), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            Assert.Throws<IOException>(() => recovered.Admit(Page));
        }
        Assert.DoesNotContain("inbox.commit", events);
        using var output = new StringWriter();
        Assert.Equal(InboxReadCommand.Exit.Ok, await Ingest(folder, Host(Served(Page)), output));
        var text = output.ToString();
        Assert.True(text.IndexOf("[ab:section=owner]") < text.IndexOf("] hi") && text.IndexOf("] hi") < text.IndexOf("[ab:section=agent]")
            && text.IndexOf("[ab:section=agent]") < text.IndexOf("] SECRET-BODY"), text);
    }

    // The host acks only the committed page's messages, so a confirmed commit drops just those frames and a read never reloads them.
    [Fact]
    public async Task A_confirmed_commit_drops_only_its_own_frames_from_the_log()
    {
        Assert.Equal(InboxReadCommand.Exit.Uncommitted, await Ingest(folder, Host(Served(Page), Json(new { refused = "page" })), TextWriter.Null));
        var agent = Page.IndexOf("[ab:section=agent]");
        Assert.Equal(InboxReadCommand.Exit.Empty, await Ingest(folder, Host(Served(Page[..agent] + "end page=" + Token + " through=m1 more=true")), TextWriter.Null));
        Assert.True(!Logged().Contains("id=x") && Logged().Contains("SECRET-BODY"), Logged());
        using var output = new StringWriter();
        Assert.Equal(InboxReadCommand.Exit.Empty, await Ingest(folder, Host(Served(Page[agent..])), output));
        Assert.DoesNotContain("SECRET-BODY", output + Logged());
    }

    [Theory, InlineData(false), InlineData(true)]
    public async Task Every_body_is_durably_published_before_output_and_a_failed_barrier_prints_and_commits_nothing(bool fail)
    {
        var profile = Path.Combine(folder, "new", "profile");
        var synced = new List<string>();
        InboxIngestLog.SyncDirectory.Value = dir => { synced.Add(dir); if (fail) { throw new IOException("publication failed"); } };
        var output = new Recorder(events, onFlush: () =>
        {
            foreach (var dir in new[] { Path.Combine(profile, "inbox-ingest"), profile, folder }) { Assert.Contains(dir, synced); }
            if (!OperatingSystem.IsWindows()) { Assert.Contains(Path.GetPathRoot(folder)!, synced); }
            Assert.Contains("SECRET-BODY", Logged());
        });
        Assert.Equal(fail ? InboxReadCommand.Exit.Unavailable : InboxReadCommand.Exit.Ok, await Ingest(profile, Host(Served(Page)), output));
        Assert.Equal(!fail, events.Contains("inbox.commit"));
        if (fail) { Assert.Empty(output.ToString()); } else { Assert.True(events.IndexOf("flushed") < events.IndexOf("inbox.commit")); }
    }

    [Fact]
    public async Task A_page_replay_is_neither_deduplicated_nor_logged()
    {
        using var first = new StringWriter(); using var replay = new StringWriter();
        Assert.Equal(InboxReadCommand.Exit.Ok, await Ingest(folder, Host(Served(Page)), first));
        Assert.Equal(InboxReadCommand.Exit.Ok, await Ingest(folder, Host(Served(Page)), replay, "--page", "last"));
        Assert.Equal(Page + Environment.NewLine, replay.ToString());
    }

    // A larger expiry summary can make the host split a message already printed whole; its parts are not shown again.
    [Fact]
    public async Task Parts_of_a_message_already_printed_whole_are_not_printed_again()
    {
        Assert.Equal(InboxReadCommand.Exit.Uncommitted, await Ingest(folder, Lost(Host(Served(Page))), TextWriter.Null));
        using var output = new StringWriter();
        var split = "[ab:section=agent]\nMessages from other agents.\n\n[ab:from=a|id=y|seq=m2|at=t|pri=normal|n=1|part=1/2] SECRET\n\n" +
            "end page=" + Token + " through=m2 more=true";
        Assert.Equal(InboxReadCommand.Exit.Empty, await Ingest(folder, Host(Served(split)), output));
        Assert.DoesNotContain("SECRET", output.ToString());
        new InboxIngestLog(folder, Session, new Microsoft.Extensions.Time.Testing.FakeTimeProvider(DateTimeOffset.UtcNow.AddDays(8))).Dispose();
        Assert.DoesNotContain("SECRET", Logged()); // the whole message's record outlives its committed part only until it expires
    }

    [Fact]
    public async Task A_page_whose_print_could_not_be_recorded_is_not_committed()
    {
        FileStream? held = null;
        var output = new Recorder(events, onFlush: () => held = new FileStream(Directory.GetFiles(folder, "*.log", SearchOption.AllDirectories).Single(),
            FileMode.Open, FileAccess.ReadWrite, FileShare.None));
        try { Assert.Equal(InboxReadCommand.Exit.Uncommitted, await Ingest(folder, Host(Served(Page)), output)); }
        finally { held?.Dispose(); }
        Assert.DoesNotContain("inbox.commit", events);
    }

    [Fact]
    public async Task A_read_while_another_read_of_the_session_is_printing_prints_nothing()
    {
        using var other = new StringWriter();
        var code = 0;
        var output = new Recorder(events, onFlush: () => code = Ingest(folder, Host(Served(Page)), other).GetAwaiter().GetResult());
        Assert.Equal(InboxReadCommand.Exit.Ok, await Ingest(folder, Host(Served(Page)), output));
        Assert.Equal(InboxReadCommand.Exit.Unavailable, code);
        Assert.Equal("", other.ToString());
        Assert.Single(events, "inbox.read");
    }

    [Fact]
    public void A_read_by_the_short_id_shares_the_full_ids_lock_and_ledger()
    {
        using (new InboxIngestLog(folder, Session)) { Assert.Throws<IOException>(() => new InboxIngestLog(folder, "0f8e2c1a3b4d4e5f")); }
        new InboxIngestLog(folder, "0f8e2c1a3b4d4e5f").Dispose();
        Assert.Single(Directory.GetFiles(folder, "*.lock", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task A_ledger_keyed_by_the_full_id_before_the_short_id_key_still_dedupes_what_it_printed()
    {
        Assert.Equal(InboxReadCommand.Exit.Uncommitted, await Ingest(folder, Lost(Host(Served(Page))), TextWriter.Null));
        var log = Directory.GetFiles(folder, "*.log", SearchOption.AllDirectories).Single();
        var legacy = Path.Combine(Path.GetDirectoryName(log)!, Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(Session)))[..32] + ".log");
        File.Move(log, legacy);
        var synced = new List<string>(); InboxIngestLog.SyncDirectory.Value = synced.Add;
        new InboxIngestLog(folder, Session).Dispose();
        Assert.Contains(Path.GetDirectoryName(log)!, synced);
        var again = new StringWriter();
        await Ingest(folder, Host(Served(Page)), again);
        Assert.DoesNotContain("SECRET-BODY", again.ToString()); Assert.False(File.Exists(legacy));
    }

    // A session never read again never reopens its log, so a read of another session drops it, and any rewrite temp a crash left, once idle past retention.
    [Fact]
    public async Task A_read_deletes_another_sessions_log_and_abandoned_temp_once_idle_past_seven_days()
    {
        Assert.Equal(InboxReadCommand.Exit.Ok, await Ingest(folder, Host(Served(Page)), TextWriter.Null));
        var old = Directory.GetFiles(folder, "*.log", SearchOption.AllDirectories).Single();
        File.Copy(old, old + ".tmp");
        foreach (var f in new[] { old, old + ".tmp" }) { File.SetLastWriteTimeUtc(f, DateTime.UtcNow.AddDays(-6)); }
        new InboxIngestLog(folder, "another-session").Dispose();
        Assert.True(File.Exists(old) && File.Exists(old + ".tmp"));
        foreach (var f in new[] { old, old + ".tmp" }) { File.SetLastWriteTimeUtc(f, DateTime.UtcNow.AddDays(-8)); }
        using (new FileStream(old + ".lock", FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { new InboxIngestLog(folder, "another-session").Dispose(); }
        Assert.True(File.Exists(old + ".tmp"));
        new InboxIngestLog(folder, "another-session").Dispose();
        Assert.False(File.Exists(old) || File.Exists(old + ".tmp"));
    }

    // Records the moment the page reaches stdout, so the test can see the commit follows it.
    sealed class Recorder(List<string> events, bool fail = false, Action? onFlush = null) : StringWriter
    {
        public override void Write(string? value) { if (fail) { throw new IOException("stdout closed"); } base.Write(value); }
        public override void Flush() { events.Add("flushed"); base.Flush(); onFlush?.Invoke(); }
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

    // The runtime's console stream reports a write to a closed pipe as success (EPIPE, ERROR_NO_DATA), so a page
    // nobody received would be committed. The redirected writer must surface it.
    [Fact, Trait("Category", "Network")]
    public async Task A_page_written_to_a_pipe_whose_reader_closed_is_a_print_failure_and_commits_nothing()
    {
        using var pipe = new AnonymousPipeServerStream(PipeDirection.Out);
        pipe.DisposeLocalCopyOfClientHandle();
        using var output = InboxReadCommand.Redirected(pipe.SafePipeHandle.DangerousGetHandle()); using var error = new StringWriter();
        Assert.Equal(InboxReadCommand.Exit.PrintFailed, await Run(Host(Served(Page)), output, error, "--session-id", Session));
        Assert.DoesNotContain("inbox.commit", events);
    }

    [Fact, Trait("Category", "Network")]
    public async Task A_page_written_to_an_open_pipe_arrives_exactly_then_is_committed()
    {
        var pipe = new AnonymousPipeServerStream(PipeDirection.Out);
        using var reader = new AnonymousPipeClientStream(PipeDirection.In, pipe.ClientSafePipeHandle);
        using var error = new StringWriter();
        using (pipe)
        {
            using var output = InboxReadCommand.Redirected(pipe.SafePipeHandle.DangerousGetHandle());
            var read = new StreamReader(reader, new UTF8Encoding(false), false).ReadToEndAsync();
            Assert.Equal(InboxReadCommand.Exit.Ok, await Run(Host(Served(Page)), output, error, "--session-id", Session));
            pipe.Dispose();
            Assert.Equal(Page + Environment.NewLine, await read);
        }
        Assert.Contains("inbox.commit", events);
    }

    // Without a usable stdout handle Console.Out is a null writer that reports success, so a page nobody saw was committed.
    [Theory, InlineData(0), InlineData(-1)]
    public async Task A_redirected_stdout_without_a_usable_handle_is_a_print_failure_and_commits_nothing(int handle)
    {
        using var error = new StringWriter();
        var output = InboxReadCommand.Stdout(redirected: true, handle);
        Assert.Equal(InboxReadCommand.Exit.PrintFailed, await Run(Host(Served(Page)), output, error, "--session-id", Session));
        Assert.DoesNotContain("inbox.commit", events);
    }

    [Theory]
    [InlineData("No unread messages.\n\nend page=" + Token + " through=m0 more=false", InboxReadCommand.Exit.Empty)]
    [InlineData("No unread messages.\n\nexpired from=agent-a count=3\nend page=" + Token + " through=m4 more=false", InboxReadCommand.Exit.Expired)]
    [InlineData("[ab:held=1|authority=1] Unread messages the host could not verify: not shown, still unread.\n\nend page=" + Token + " through=m1 more=false", InboxReadCommand.Exit.Held)]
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
    [InlineData("--page", "last")]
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

    // A 66,000-character value once passed parsing, overflowed the pipe frame and crashed the CLI.
    [Theory, InlineData("--session-id"), InlineData("--through"), InlineData("--page")]
    public async Task An_oversized_option_value_is_a_usage_error_and_reaches_no_host(string option)
    {
        using var output = new StringWriter(); using var error = new StringWriter();
        string[] options = option == "--session-id" ? [option, new string('s', 66_000)] : ["--session-id", Session, option, new string('m', 66_000)];
        Assert.Equal(InboxReadCommand.Exit.Usage, await Run(Host(Served(Page)), output, error, options));
        Assert.Empty(events);
    }

    [Fact]
    public async Task A_request_too_large_for_the_pipe_is_unavailable_rather_than_a_crash()
    {
        using var output = new StringWriter(); using var error = new StringWriter();
        Task<JsonElement> TooLarge(string op, object? data) => throw new MessageTooLargeException(66_000);
        Assert.Equal(InboxReadCommand.Exit.Unavailable, await Run(TooLarge, output, error, "--session-id", Session));
        var host = Host(Served(Page));
        Func<string, object?, Task<JsonElement>> commitTooLarge = (op, data) => op == "inbox.commit" ? throw new MessageTooLargeException(66_000) : host(op, data);
        Assert.Equal(InboxReadCommand.Exit.Uncommitted, await Run(commitTooLarge, output, error, "--session-id", Session));
    }

    [Fact]
    public async Task A_socket_path_too_long_to_connect_is_unavailable_rather_than_a_crash()
    {
        using var output = new StringWriter(); using var error = new StringWriter();
        var code = await InboxReadCommand.RunAsync(["inbox", "read", "--session-id", Session], Path.GetTempPath(), output, error,
            _ => throw new ArgumentOutOfRangeException("path", "SECRET-BODY"));
        Assert.Equal(InboxReadCommand.Exit.Unavailable, code);
        Assert.DoesNotContain("SECRET-BODY", error.ToString());
    }
}
