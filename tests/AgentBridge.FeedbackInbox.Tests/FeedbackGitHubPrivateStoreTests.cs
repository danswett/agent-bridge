using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentBridge.FeedbackInbox;
using Xunit;

namespace AgentBridge.FeedbackInbox.Tests;

public sealed class FeedbackGitHubPrivateStoreTests
{
    const string Fingerprint = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";

    [Fact]
    public void Public_constructor_disables_http_redirects()
    {
        using var store = new FeedbackGitHubPrivateStore(new FakeTokens());
        var client = Assert.IsType<HttpClient>(typeof(FeedbackGitHubPrivateStore)
            .GetField("http", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(store));
        var handler = Assert.IsType<HttpClientHandler>(typeof(HttpMessageInvoker)
            .GetField("_handler", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(client));
        Assert.False(handler.AllowAutoRedirect);
    }

    [Fact]
    public async Task Private_records_are_chunked_and_replayed_without_duplicates()
    {
        var api = new FakeGitHub();
        using var store = new FeedbackGitHubPrivateStore(new FakeTokens(), api);
        var record = Record(new string('x', 100_000));
        api.FailCommentOnceAt = 3;
        await Assert.ThrowsAsync<FeedbackInboxTransientException>(
            () => store.UpsertClassifiedAsync(Fingerprint, record, CancellationToken.None));

        await store.UpsertClassifiedAsync(Fingerprint, record with { ReceivedAt = record.ReceivedAt.AddMinutes(1) }, CancellationToken.None);
        var count = api.Comments.Count;
        await store.UpsertClassifiedAsync(Fingerprint, record with { ReceivedAt = record.ReceivedAt.AddMinutes(1) }, CancellationToken.None);

        Assert.Single(api.Issues);
        Assert.Equal(5, count);
        Assert.Equal(count, api.Comments.Count);
        Assert.All(api.Comments, comment => Assert.True(comment.Length < 65536));
        var json = string.Concat(api.Comments.Skip(1).Take(3).Select(comment => comment[(comment.IndexOf("\n\n    ", StringComparison.Ordinal) + 6)..]));
        var saved = JsonSerializer.Deserialize<FeedbackPrivateRecord>(json);
        Assert.Equal(record.PrivateContent, saved!.PrivateContent);
        Assert.Equal(record.ReceivedAt, saved.ReceivedAt);
    }

    [Fact]
    public async Task Unclassified_feedback_is_idempotent_by_bundle_name()
    {
        var api = new FakeGitHub();
        using var store = new FeedbackGitHubPrivateStore(new FakeTokens(), api);
        var record = Record("private fixture");
        await store.StoreUnclassifiedAsync(record, CancellationToken.None);
        await store.StoreUnclassifiedAsync(record, CancellationToken.None);
        Assert.Single(api.Issues);
        Assert.Equal(3, api.Comments.Count);
        Assert.DoesNotContain("private fixture", api.Issues[0].Body);
    }

    [Fact]
    public async Task Rechecks_privacy_before_writing_any_content()
    {
        var api = new FakeGitHub { PublicAtPrivacyCheck = 3 };
        using var store = new FeedbackGitHubPrivateStore(new FakeTokens(), api);
        await Assert.ThrowsAsync<FeedbackInboxRepositoryNotPrivateException>(
            () => store.StoreUnclassifiedAsync(Record("private fixture"), CancellationToken.None));
        Assert.Single(api.Issues);
        Assert.Empty(api.Comments);
    }

    [Fact]
    public async Task Confirmed_public_repository_never_accepts_feedback()
    {
        var api = new FakeGitHub { PublicAtPrivacyCheck = 1 };
        using var store = new FeedbackGitHubPrivateStore(new FakeTokens(), api);
        await Assert.ThrowsAsync<FeedbackInboxRepositoryNotPrivateException>(
            () => store.StoreUnclassifiedAsync(Record("private fixture"), CancellationToken.None));
        Assert.Empty(api.Issues);
        Assert.Empty(api.Comments);
        Assert.Equal("/repos/danswett/slipgates-feedback", Assert.Single(api.RequestPaths));
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.NotFound)]
    public async Task Unavailable_repository_status_fails_closed(HttpStatusCode status)
    {
        var api = new FakeGitHub { RepositoryStatus = status };
        using var store = new FeedbackGitHubPrivateStore(new FakeTokens(), api);
        Assert.Null(await store.ConfirmRepositoryPrivateAsync(CancellationToken.None));
        await Assert.ThrowsAsync<FeedbackInboxTransientException>(
            () => store.StoreUnclassifiedAsync(Record("private fixture"), CancellationToken.None));
        Assert.Empty(api.Issues);
        Assert.Empty(api.Comments);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.NotFound)]
    public async Task Unavailable_issue_endpoint_is_retryable(HttpStatusCode status)
    {
        var api = new FakeGitHub { IssueStatus = status };
        using var store = new FeedbackGitHubPrivateStore(new FakeTokens(), api);
        await Assert.ThrowsAsync<FeedbackInboxTransientException>(
            () => store.StoreUnclassifiedAsync(Record("private fixture"), CancellationToken.None));
        Assert.Empty(api.Issues);
        Assert.Empty(api.Comments);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.NotFound)]
    public async Task Unavailable_comment_read_is_retryable_without_writing_feedback(HttpStatusCode status)
    {
        var api = new FakeGitHub { CommentGetStatus = status };
        using var store = new FeedbackGitHubPrivateStore(new FakeTokens(), api);
        await Assert.ThrowsAsync<FeedbackInboxTransientException>(
            () => store.StoreUnclassifiedAsync(Record("private fixture"), CancellationToken.None));
        Assert.Single(api.Issues);
        Assert.Empty(api.Comments);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.NotFound)]
    public async Task Unavailable_comment_write_is_retryable_without_marking_completion(HttpStatusCode status)
    {
        var api = new FakeGitHub { CommentPostStatus = status };
        using var store = new FeedbackGitHubPrivateStore(new FakeTokens(), api);
        await Assert.ThrowsAsync<FeedbackInboxTransientException>(
            () => store.StoreUnclassifiedAsync(Record("private fixture"), CancellationToken.None));
        Assert.Single(api.Issues);
        Assert.Empty(api.Comments);
    }

    [Fact]
    public async Task Unavailable_or_mismatched_repository_never_accepts_feedback()
    {
        var api = new FakeGitHub { RepositoryName = "another/repository" };
        using var store = new FeedbackGitHubPrivateStore(new FakeTokens(), api);
        Assert.Null(await store.ConfirmRepositoryPrivateAsync(CancellationToken.None));
        await Assert.ThrowsAsync<FeedbackInboxTransientException>(
            () => store.StoreUnclassifiedAsync(Record("private fixture"), CancellationToken.None));
        Assert.Empty(api.Issues);
    }

    [Fact]
    public async Task Public_links_are_idempotent_and_do_not_use_the_supplied_url()
    {
        var api = new FakeGitHub();
        using var store = new FeedbackGitHubPrivateStore(new FakeTokens(), api);
        await store.UpsertClassifiedAsync(Fingerprint, Record("fixture"), CancellationToken.None);
        var reference = new PublicFeedbackIssueReference(42, "https://invalid.example/private");
        await store.LinkPublicIssueAsync(Fingerprint, reference, CancellationToken.None);
        await store.LinkPublicIssueAsync(Fingerprint, reference, CancellationToken.None);
        Assert.Equal(4, api.Comments.Count);
        Assert.Contains("https://github.com/danswett/agent-bridge/issues/42", api.Comments[^1]);
        Assert.DoesNotContain("invalid.example", api.Comments[^1]);
    }

    [Fact]
    public async Task Rejects_invalid_group_identifiers_before_making_requests()
    {
        var api = new FakeGitHub();
        using var store = new FeedbackGitHubPrivateStore(new FakeTokens(), api);
        await Assert.ThrowsAsync<ArgumentException>(
            () => store.UpsertClassifiedAsync(Fingerprint + "\n", Record("fixture"), CancellationToken.None));
        Assert.Empty(api.Issues);
        Assert.Empty(api.Comments);
    }

    [Fact]
    public async Task Finds_existing_completion_on_later_comment_pages()
    {
        var api = new FakeGitHub();
        using var store = new FeedbackGitHubPrivateStore(new FakeTokens(), api);
        var record = Record("fixture");
        await store.StoreUnclassifiedAsync(record, CancellationToken.None);
        api.Comments.InsertRange(0, Enumerable.Repeat("unrelated", 100));
        var before = api.Comments.Count;
        await store.StoreUnclassifiedAsync(record, CancellationToken.None);
        Assert.Equal(before, api.Comments.Count);
    }

    [Fact]
    public async Task Failed_response_body_is_retried_without_writing_feedback()
    {
        var api = new FakeGitHub { FailRepositoryBodyOnce = true };
        using var store = new FeedbackGitHubPrivateStore(new FakeTokens(), api);
        var record = Record("private fixture");
        await Assert.ThrowsAsync<FeedbackInboxTransientException>(
            () => store.StoreUnclassifiedAsync(record, CancellationToken.None));
        Assert.Empty(api.Issues);
        await store.StoreUnclassifiedAsync(record, CancellationToken.None);
        Assert.Single(api.Issues);
    }

    [Fact]
    public async Task Duplicate_group_issues_stop_without_writing_feedback()
    {
        var api = new FakeGitHub();
        using var store = new FeedbackGitHubPrivateStore(new FakeTokens(), api);
        var record = Record("private fixture");
        await store.UpsertClassifiedAsync(Fingerprint, record, CancellationToken.None);
        api.Issues.Add(new FakeGitHub.Issue(2, api.Issues[0].Body));
        var comments = api.Comments.Count;
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => store.UpsertClassifiedAsync(Fingerprint, record, CancellationToken.None));
        Assert.Equal(comments, api.Comments.Count);
    }

    [Fact]
    public async Task Malformed_received_marker_stops_without_writing_feedback()
    {
        var api = new FakeGitHub();
        using var store = new FeedbackGitHubPrivateStore(new FakeTokens(), api);
        var record = Record("private fixture");
        await store.StoreUnclassifiedAsync(record, CancellationToken.None);
        api.Comments.Clear();
        api.Comments.Add($"<!-- slipgates-bundle-received:{BundleHash(record)}:invalid -->");
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => store.StoreUnclassifiedAsync(record, CancellationToken.None));
        Assert.Single(api.Comments);
    }

    [Fact]
    public async Task Forged_completion_and_mentions_remain_inert_during_retry()
    {
        var api = new FakeGitHub { FailCommentOnceAt = 3 };
        using var store = new FeedbackGitHubPrivateStore(new FakeTokens(), api);
        var baseRecord = Record("");
        var marker = $"<!-- slipgates-bundle-complete:{BundleHash(baseRecord)} -->";
        var record = baseRecord with { PrivateContent = $"text\n{marker}\n@synthetic-user" };
        await Assert.ThrowsAsync<FeedbackInboxTransientException>(
            () => store.StoreUnclassifiedAsync(record, CancellationToken.None));
        Assert.Equal(2, api.Comments.Count);
        Assert.DoesNotContain(marker, api.Comments[1]);
        var json = api.Comments[1][(api.Comments[1].IndexOf("\n\n    ", StringComparison.Ordinal) + 6)..];
        Assert.Equal($"<!-- slipgates-bundle-part:{BundleHash(record)}:{Hash(json)}:1:1 -->\n\n    {json}", api.Comments[1]);
        Assert.DoesNotContain('\n', json);
        Assert.DoesNotContain('\r', json);
        Assert.Contains("@synthetic-user", json);
        Assert.Equal(record.PrivateContent, JsonSerializer.Deserialize<FeedbackPrivateRecord>(json)!.PrivateContent);
        await store.StoreUnclassifiedAsync(record, CancellationToken.None);
        Assert.Equal(3, api.Comments.Count);
        Assert.Equal(marker, api.Comments[2]);
    }

    // Owner ask (Dec 14): a private issue says what it is: kind, version, run start, report time, exception and the person's note.
    [Fact]
    public async Task A_crash_report_issue_says_its_kind_version_times_and_exception()
    {
        var api = new FakeGitHub();
        using var store = new FeedbackGitHubPrivateStore(new FakeTokens(), api);
        var crash = """{"schema":"slipgates-feedback.v1","bundleId":"x","createdAt":"2026-12-15T05:09:12Z","recovery":{"Version":"0.1.13795","Stage":"crash","StartedAt":"2026-12-15T00:39:03Z","HangAt":null,"SecondsStalled":null,"ExceptionType":"System.Runtime.InteropServices.COMException","HResult":-2013261912,"UncleanExits":2}}""";
        await store.StoreUnclassifiedAsync(Record(crash), CancellationToken.None);
        var issue = Assert.Single(api.Issues);
        Assert.Equal("[crash] 0.1.13795 · 2026-12-15 05:09Z · COMException 0x88000FA8", issue.Title);
        Assert.StartsWith($"<!-- slipgates-feedback-group:unclassified-{BundleHash(Record(crash))} -->\n", issue.Body);
        foreach (var part in new[] { "the app crashed", "`0.1.13795`", "2026-12-15 00:39:03Z", "2026-12-15 05:09:12Z", "`System.Runtime.InteropServices.COMException`",
            "`0x88000FA8` (LAYOUT_CYCLE)", "**Unclean exits of this version on this profile:** 2", "**Note:** none" })
        { Assert.Contains(part, issue.Body); }
        // #6741: the count is every unclean exit of the version on that profile, not a streak.
        Assert.DoesNotContain("in a row", issue.Body);
        Assert.Equal(3, api.Comments.Count);
    }

    // #7765: what tells two crashes of one type and code apart is in the title and the header, not only in the record.
    [Fact]
    public void A_crash_reports_frames_are_listed_and_its_first_own_method_is_in_the_title()
    {
        var crash = """{"createdAt":"2026-12-16T05:09:12Z","recovery":{"Version":"0.1.14443","Stage":"crash","StartedAt":"2026-12-16T00:39:03Z","ExceptionType":"System.InvalidOperationException","HResult":-2146233079,"Frames":["[external]","AgentBridge.App.TranscriptView.<DrawEarlier>b__12_0","AgentBridge.App.TranscriptView.KeepPlace","[app]","[external]"]}}""";

        var (title, header) = FeedbackIssueSummary.Of(Record(crash));

        // The first named frame is a lambda, so the title takes nothing from it rather than a compiler's name.
        Assert.Equal("[crash] 0.1.14443 · 2026-12-16 05:09Z · InvalidOperationException 0x80131509", title);
        Assert.Contains("- **Frames:** 2 of the app's own methods, listed below", header);
        Assert.Contains("\n\n```text\n[external]\nAgentBridge.App.TranscriptView.<DrawEarlier>b__12_0\nAgentBridge.App.TranscriptView.KeepPlace\n[app]\n[external]\n```\n\n", header);

        var plain = FeedbackIssueSummary.Of(Record(crash.Replace("\"AgentBridge.App.TranscriptView.<DrawEarlier>b__12_0\",", "")));
        Assert.Equal("[crash] 0.1.14443 · 2026-12-16 05:09Z · InvalidOperationException 0x80131509 · at TranscriptView.KeepPlace", plain.Title);
        // No frames sent (an older app, or a crash with none of ours in it): nothing is said of them.
        Assert.DoesNotContain("Frames", FeedbackIssueSummary.Of(Record(crash[..crash.IndexOf(",\"Frames\"", StringComparison.Ordinal)] + "}}")).Header);
    }

    // #8430: the longest list the summary accepts (20 frames of 400 characters) is shown whole, never cut by the note's limit.
    [Fact]
    public void The_longest_frame_list_the_app_sends_is_listed_whole()
    {
        var frames = Enumerable.Range(0, 20).Select(i => $"AgentBridge.App.F{i:D2}" + new string('x', 400 - 19)).ToArray();
        var crash = """{"createdAt":"2026-12-16T05:09:12Z","recovery":{"Version":"0.1.14443","Stage":"crash","ExceptionType":"System.InvalidOperationException","Frames":FRAMES}}"""
            .Replace("FRAMES", "[" + string.Join(",", frames.Select(f => $"\"{f}\"")) + "]");

        var (_, header) = FeedbackIssueSummary.Of(Record(crash));

        Assert.All(frames, f => Assert.Equal(400, f.Length));
        Assert.Contains("\n\n```text\n" + string.Join("\n", frames) + "\n```\n\n", header);
        Assert.DoesNotContain("…", header);
    }

    // GitHub refuses a title over 256 characters; the longest fields the summary accepts would make one, so the method goes first.
    [Theory, InlineData(false), InlineData(true)]
    public void A_title_is_never_longer_than_GitHub_accepts(bool keepsMethod)
    {
        var version = "123456789.123456789.123456789.123456789-" + new string('a', 32);
        var type = "Ex" + new string('e', 62);
        var method = new string('T', 64) + "." + new string('M', 64);
        // The shorter case trims the method so the whole title is exactly 256 characters, the longest GitHub takes.
        if (keepsMethod) { method = method[..(method.Length - (313 - 256))]; }
        var crash = """{"createdAt":"2026-12-16T05:09:12Z","recovery":{"Version":"VER","Stage":"crash","ExceptionType":"System.TYPE","HResult":-2146233079,"Frames":["AgentBridge.App.METHOD"]}}"""
            .Replace("VER", version).Replace("TYPE", type).Replace("METHOD", method);

        var (title, _) = FeedbackIssueSummary.Of(Record(crash));

        var bare = $"[crash] {version} · 2026-12-16 05:09Z · {type} 0x80131509";
        Assert.Equal(keepsMethod ? bare + " · at " + method : bare, title);
        Assert.True(title.Length <= FeedbackIssueSummary.MaxTitle, $"{title.Length}");
        if (keepsMethod) { Assert.Equal(FeedbackIssueSummary.MaxTitle, title.Length); }
    }

    // Q2's case: masking a short machine name lengthens even the title without the method past 256, so the chosen title is cut last.
    [Fact]
    public void A_title_masking_lengthened_past_the_limit_is_cut_to_it()
    {
        var version = "123456789.123456789.123456789.123456789-" + new string('a', 32);
        var type = "Ex" + new string('e', 62);
        var crash = """{"createdAt":"2026-12-16T05:09:12Z","recovery":{"Version":"VER","Stage":"crash","ExceptionType":"System.TYPE","HResult":-2146233079,"Frames":["AgentBridge.App.Run"]}}"""
            .Replace("VER", version).Replace("TYPE", type);

        var (title, _) = FeedbackIssueSummary.Of(Record(crash), [], ["eee"]);

        Assert.Equal(FeedbackIssueSummary.MaxTitle, title.Length);
        Assert.StartsWith($"[crash] {version} · 2026-12-16 05:09Z · Ex", title);
        Assert.EndsWith("…", title);
        Assert.DoesNotContain("eee", title);
        Assert.DoesNotContain(" · at ", title);
    }
    public static TheoryData<string, string> FramesOutOfShape => new()
    {
        { "a path", """["AgentBridge.App.Run","C:\\Users\\someone\\secret.txt"]""" },
        { "markdown", """["AgentBridge.App.Run","[link](http://x)"]""" },
        { "a mention", """["AgentBridge.App.Run","@someone"]""" },
        { "a name that is not ours", """["System.IO.File.ReadAllText"]""" },
        { "a name with a space", """["AgentBridge.App.Run now"]""" },
        { "a backtick", """["AgentBridge.App.`Run"]""" },
        { "a segment that is a number", """["AgentBridge.App.Run","AgentBridge.123"]""" },
        { "a segment that starts with a digit", """["AgentBridge.App.Run","AgentBridge.App.9Run"]""" },
        { "a number", """["AgentBridge.App.Run",7]""" },
        { "not a list", "\"AgentBridge.App.Run\"" },
        { "an empty list", "[]" },
        { "more than the app sends", "[" + string.Join(",", Enumerable.Repeat("\"AgentBridge.App.Run\"", 21)) + "]" },
        { "an undecodable string", """["AgentBridge.App.Run","\uD800"]""" },
    };

    [Theory, MemberData(nameof(FramesOutOfShape))]
    public void Frames_not_in_the_shape_the_app_sends_show_none_of_their_text(string what, string frames)
    {
        var crash = """{"createdAt":"2026-12-16T05:09:12Z","recovery":{"Version":"0.1.14443","Stage":"crash","ExceptionType":"System.InvalidOperationException","Frames":FRAMES}}""".Replace("FRAMES", frames);

        var (title, header) = FeedbackIssueSummary.Of(Record(crash));

        Assert.True(title == "[crash] 0.1.14443 · 2026-12-16 05:09Z · InvalidOperationException", what);
        Assert.Contains("- **Frames:** present but not in the shape the app sends; see the record", header);
        Assert.DoesNotContain("AgentBridge.App.Run", header);
        Assert.DoesNotContain("```", header);
    }

    [Fact]
    public async Task A_note_is_fenced_and_no_sender_text_reaches_the_title()
    {
        var api = new FakeGitHub();
        using var store = new FeedbackGitHubPrivateStore(new FakeTokens(), api);
        var note = "it froze ```` then\n@someone [link] <b>";
        var sent = JsonSerializer.Serialize(new { schema = "slipgates-feedback.v1", createdAt = "2026-12-15T05:09:12Z",
            versions = new { app = "0.1.13795 <i>" }, note });
        await store.StoreUnclassifiedAsync(Record(sent), CancellationToken.None);
        var issue = Assert.Single(api.Issues);
        Assert.Equal("[feedback] unknown · 2026-12-15 05:09Z", issue.Title);
        Assert.Contains("\n\n`````text\nit froze ```` then\n@someone [link] <b>\n`````\n", issue.Body);
        Assert.Equal("[feedback] unreadable report (unclassified)",
            FeedbackIssueSummary.Of(Record("not json") with { UnclassifiedReason = "unclassified" }).Title);
        var hostile = """{"createdAt":"x","recovery":{"Version":"1.0](http://x)","Stage":"crash","ExceptionType":"a b","HResult":"0x1"}}""";
        var (title, header) = FeedbackIssueSummary.Of(Record(hostile));
        Assert.Equal("[crash] unknown", title);
        Assert.Contains("**Exception:** none recorded", header);
        Assert.DoesNotContain("http", header);
        // An undecodable string is no value, never an exception that would stop the sweep.
        var broken = FeedbackIssueSummary.Of(Record("""{"createdAt":"\uD800","note":"\uD800","recovery":{"Version":"\uD800","Stage":"\uD800","ExceptionType":"\uD800"}}"""));
        Assert.Equal("[unknown] unknown", broken.Title);
        var brokenTimes = FeedbackIssueSummary.Of(Record("""{"createdAt":"2026-01-01T00:00:00\uD800","recovery":{"Stage":"hang","StartedAt":"2026-01-01T00:00:00\uD800","HangAt":"2026-01-01T00:00:00\uD800"}}"""));
        Assert.Equal("[hang] unknown", brokenTimes.Title);
        Assert.Contains("**Run started:** unknown", brokenTimes.Header);
    }

    [Fact]
    public async Task An_issue_filed_with_only_its_hash_is_retitled_once()
    {
        var api = new FakeGitHub();
        using var store = new FeedbackGitHubPrivateStore(new FakeTokens(), api);
        var record = Record("""{"createdAt":"2026-12-15T05:09:12Z","recovery":{"Version":"0.1.1","Stage":"unclean-exit"}}""");
        var group = "unclassified-" + BundleHash(record);
        api.Issues.Add(new FakeGitHub.Issue(1, $"<!-- slipgates-feedback-group:{group} -->\nPrivate feedback.", "[feedback] " + group));
        await store.StoreUnclassifiedAsync(record, CancellationToken.None);
        await store.StoreUnclassifiedAsync(record, CancellationToken.None);
        Assert.Equal([1], api.Patched);
        Assert.Equal("[unclean-exit] 0.1.1 · 2026-12-15 05:09Z", api.Issues[0].Title);
        Assert.StartsWith($"<!-- slipgates-feedback-group:{group} -->\n- **What:**", api.Issues[0].Body);
        Assert.Equal(3, api.Comments.Count);
    }

    // Eng ruling m242: the note reads as the person wrote it, with paths, names, emails, secrets, addresses and ids masked by type.
    [Fact]
    public async Task A_notes_identifying_words_are_masked_by_type_and_its_sentence_still_reads()
    {
        var api = new FakeGitHub();
        using var store = new FeedbackGitHubPrivateStore(new FakeTokens(), api, ["zelda"], ["DESK7"]);
        var note = "It froze after I opened C:\\Users\\zelda\\repo\\a.txt on ZELDA-HOME. Mail dana@example.com; "
            + "Authorization: Bearer s3cr3tv4l; api_key=zz9; see https://x.test/a?sig=1 from 10.0.0.12, session 0f0e0d0c0b0a4908. zelda on desk7 too.";
        await store.StoreUnclassifiedAsync(Record(JsonSerializer.Serialize(new { createdAt = "2026-12-15T05:09:12Z", note })), CancellationToken.None);
        var body = Assert.Single(api.Issues).Body;
        Assert.Contains("It froze after I opened <path> on <machine>. Mail <email>; Authorization: Bearer <secret>; api_key=<secret>; "
            + "see <url> from <ip>, session <id>. <user> on <machine> too.", body);
        foreach (var original in new[] { "zelda", "ZELDA", "desk7", "DESK7", "dana@", "s3cr3t", "zz9", "sig=1", "10.0.0.12", "0f0e0d0c" })
        { Assert.DoesNotContain(original, body); }
        Assert.Contains("version 0.1.13795 at 2026-12-15 10:30:00",
            AgentBridge.Host.Core.Diagnostics.PublicFeedbackCheck.Mask("version 0.1.13795 at 2026-12-15 10:30:00", [], []));
    }

    [Theory]
    [InlineData("api_key: z9 then", "api_key: <secret> then")]
    [InlineData("(Bearer short-value)", "(Bearer <secret>)")]
    [InlineData("password: monkey, Bearer mysecrettoken", "password: <secret>, Bearer <secret>")]
    [InlineData("{\"password\": \"monkey\"} and password=\"correct horse battery staple\" ok", "{\"password\": \"<secret>\"} and password=\"<secret>\" ok")]
    [InlineData("\"token\": 12345 at 10:30, e.g.: ratio=2", "\"token\": <secret> at 10:30, e.g.: ratio=2")]
    [InlineData("{\"password\": \"correct horse's battery staple\"}, password= monkey, password = donkey", "{\"password\": \"<secret>\"}, password= <secret>, password = <secret>")]
    [InlineData("{\"password\":\"a \\\"b\\\" c\"} {\"password\":     \"x y\"} api_key =shortsecret", "{\"password\":\"<secret>\"} {\"password\":     \"<secret>\"} api_key =<secret>")]
    [InlineData("Authorization:Basic dXNlcjpwYXNz from [fd00::7]:443; I can't open \"C:\\John's Files\\Plan.docx\" today.", "Authorization:Basic <secret> from <ip>; I can't open \"<path>\" today.")]
    [InlineData("api_key:alphabeticvalue and \"api_key\":\"alphabeticvalue\"", "api_key:<secret> and \"api_key\":\"<secret>\"")]
    [InlineData("I opened path=/home/alice/Plans.txt and file:///C:/Users/x/a.txt", "I opened path=<path> and <path>")]
    [InlineData("Opened \"C:\\John's Files\\Confidential Plan.docx\" yesterday.", "Opened \"<path>\" yesterday.")]
    [InlineData("key AKIAABCDEFGHIJKLMNOP and ghp_abcdefghijklmnopqrstuvwxyzABCDEFGHIJ", "key <secret> and <secret>")]
    [InlineData("blob YWJjZGVmZ2g= here", "blob <secret> here")]
    [InlineData("Opened \"C:\\Program Files\\Private Plans.txt\" yesterday.", "Opened \"<path>\" yesterday.")]
    [InlineData("in /home/dana@example.com/private and dana@example.com/next", "in <path> and <email>")]
    [InlineData("from 1:2:3:4:5:6:7:8, fe80::1%12 and 2001:db8::.", "from <ip>, <ip> and <ip>.")]
    [InlineData("alice2 on myALICEhost at 10:30:00, version 0.1.13795", "<user>2 on my<machine> at 10:30:00, version 0.1.13795")]
    public void Each_identifying_shape_is_masked_and_the_sentence_reads(string note, string masked) =>
        Assert.Equal(masked, AgentBridge.Host.Core.Diagnostics.PublicFeedbackCheck.Mask(note, ["alice"], ["ALICEhost"]));

    // A quoted value is masked whole however long it is: at the old 256-character bound, one past it and far past it, no word of a
    // quoted path, URL or credential reaches the note, and an email in quotes is masked as the word it is.
    [Theory]
    [InlineData(256)]
    [InlineData(257)]
    [InlineData(1000)]
    public void A_quoted_value_past_the_bound_is_masked_whole(int inside)
    {
        static string Quoted(string head, string tail, int length) => "\"" + head + new string('a', length - head.Length - tail.Length) + tail + "\"";
        var cases = new (string Note, string[] Fragments)[]
        {
            ("I opened " + Quoted(@"C:\Users\zelda\", @"\Acme Merger Plan.docx", inside) + " today.", ["zelda", "Merger", "Plan.docx"]),
            ("Mail " + Quoted("me at zelda.quux@contoso-private.example about ", " ok", inside) + " please.", ["zelda.quux", "contoso-private"]),
            ("{\"password\": " + Quoted("horse battery staple ", " zzcorrect", inside) + "}", ["horse", "battery", "zzcorrect"]),
            ("See " + Quoted("https://contoso-private.example/share/My Files/", "/Merger Plan.docx?sig=zzsig", inside) + " now.",
                ["contoso-private", "Merger", "zzsig"]),
            ("See " + Quoted(" https://contoso-private.example/My ", " Merger Plan.docx?sig=zzsig", inside) + " now.",
                ["contoso-private", "Merger", "zzsig"]),
            ("password=" + Quoted("horse battery\nstaple ", " zzcorrect", inside) + " ok", ["horse", "battery", "staple", "zzcorrect"]),
            ("password:\n" + Quoted("correct horse battery ", " staple", inside) + " ok", ["horse", "battery", "staple"]),
            ("password\r\n=\r\n\t" + Quoted("correct horse battery ", " staple", inside) + " ok", ["horse", "battery", "staple"]),
            ("Authorization: Bearer " + Quoted("correct horse battery ", " staple", inside) + " ok", ["horse", "battery", "staple"]),
            ("Basic\n" + Quoted("correct horse battery ", " staple", inside) + " ok", ["horse", "battery", "staple"]),
            ("password:" + new string(' ', 64) + Quoted("correct horse battery ", " staple", inside) + " ok", ["horse", "battery", "staple"]),
            ("password" + new string(' ', 65) + ":" + new string(' ', 65) + Quoted("correct horse battery ", " staple", inside) + " ok", ["horse", "battery", "staple"]),
            ("'password': " + new string('\n', 65) + "'correct horse battery " + new string('a', inside) + " staple' ok", ["horse", "battery", "staple"]),
            ("Bearer" + new string('\n', 65) + Quoted("correct horse battery ", " staple", inside) + " ok", ["horse", "battery", "staple"]),
        };
        foreach (var (note, fragments) in cases)
        {
            var masked = AgentBridge.Host.Core.Diagnostics.PublicFeedbackCheck.Mask(note, [], []);
            foreach (var fragment in fragments) { Assert.DoesNotContain(fragment, masked); }
        }
    }

    [Fact]
    public void A_quoted_path_cut_by_the_note_limit_is_masked_whole()
    {
        var note = new string('x', 3900) + " \"C:\\Users\\zelda\\Acme Merger Plan " + new string('a', 200) + ".docx\"";
        var (_, header) = FeedbackIssueSummary.Of(Record(JsonSerializer.Serialize(new { createdAt = "2026-12-15T05:09:12Z", note })));
        Assert.DoesNotContain("zelda", header);
        Assert.DoesNotContain("Merger", header);
    }

    [Fact]
    public void Sender_fields_carry_no_name_and_a_long_note_masks_quickly()
    {
        var sent = JsonSerializer.Serialize(new { createdAt = "2026-12-15T05:09:12Z", versions = new { app = "alice", os = "ALICE-LAPTOP" },
            recovery = (object?)null });
        var (title, header) = FeedbackIssueSummary.Of(Record(sent), ["alice"], []);
        Assert.DoesNotContain("alice", title + header, StringComparison.OrdinalIgnoreCase);
        var (crashTitle, _) = FeedbackIssueSummary.Of(Record("""{"recovery":{"Stage":"crash","Version":"1.0","ExceptionType":"Contoso.aliceException"}}"""));
        Assert.Equal("[crash] 1.0", crashTitle);
        // #8029: the first call builds the patterns once per process; the bound is on the scan, which backtracking made ~100 ms
        // (and a 1 s regex timeout under CI load) and is now a few ms, so 2 s still catches a return to backtracking.
        var slow = string.Concat(Enumerable.Repeat("secret", 1300));
        AgentBridge.Host.Core.Diagnostics.PublicFeedbackCheck.Mask("warm", [], []);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        AgentBridge.Host.Core.Diagnostics.PublicFeedbackCheck.Mask(slow, [], []);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(2), clock.Elapsed.ToString());
    }

    [Fact]
    public async Task A_note_that_cannot_be_masked_posts_nothing()
    {
        var api = new FakeGitHub();
        using var store = new FeedbackGitHubPrivateStore(new FakeTokens(), api);
        FeedbackIssueSummary.FailMasking.Value = true;
        try
        {
            await Assert.ThrowsAsync<FeedbackRedactionException>(() =>
                store.StoreUnclassifiedAsync(Record("""{"createdAt":"2026-12-15T05:09:12Z","note":"C:\\Users\\someone"}"""), CancellationToken.None));
        }
        finally { FeedbackIssueSummary.FailMasking.Value = false; }
        Assert.Empty(api.Issues);
        Assert.Empty(api.Comments);
    }

    // slipgates-feedback#49: the screenshot goes to the run's artifact folder, named by the bundle's hash, and the issue links the run.
    [Fact]
    public async Task A_reports_screenshot_is_written_for_the_runs_artifact_and_linked_once()
    {
        var api = new FakeGitHub();
        var folder = Path.Combine(Path.GetTempPath(), "fbshots-" + Guid.NewGuid().ToString("N"));
        try
        {
            using var store = new FeedbackGitHubPrivateStore(new FakeTokens(), api, null, null,
                new FeedbackScreenshotDrop(folder, "https://github.com/danswett/slipgates-feedback/actions/runs/42"));
            byte[] png = [137, 80, 78, 71, 13, 10, 26, 10, 1, 2, 3];
            var record = Record(JsonSerializer.Serialize(new { createdAt = "2026-12-15T05:09:12Z", screenshotPng = Convert.ToBase64String(png) }));
            await store.StoreUnclassifiedAsync(record, CancellationToken.None);
            await store.StoreUnclassifiedAsync(record, CancellationToken.None);
            var file = BundleHash(record) + ".png";
            Assert.Equal([file], Directory.GetFiles(folder).Select(Path.GetFileName));
            Assert.Equal(png, File.ReadAllBytes(Path.Combine(folder, file)));
            var link = Assert.Single(api.Comments, body => body.StartsWith("<!-- slipgates-bundle-screenshot:", StringComparison.Ordinal));
            Assert.Contains($"`{file}` in the `feedback-screenshots` artifact of https://github.com/danswett/slipgates-feedback/actions/runs/42", link);
        }
        finally { if (Directory.Exists(folder)) { Directory.Delete(folder, true); } }
    }

    [Theory]
    [InlineData("""{"screenshotPng":"aGVsbG8="}""")]
    [InlineData("""{"screenshotPng":"not base64!"}""")]
    [InlineData("""{"inner":{"screenshotPng":"iVBORw0KGgoB"}}""")]
    [InlineData("""["iVBORw0KGgoB"]""")]
    [InlineData("not json")]
    public void Only_a_top_level_png_within_the_limit_is_a_screenshot(string content)
    {
        Assert.Null(FeedbackScreenshotDrop.Png(content));
        var big = new byte[FeedbackScreenshotDrop.MaxBytes + 1];
        new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }.CopyTo(big, 0);
        Assert.Null(FeedbackScreenshotDrop.Png(JsonSerializer.Serialize(new { screenshotPng = Convert.ToBase64String(big) })));
        Assert.NotNull(FeedbackScreenshotDrop.Png("""{"screenshotPng":"iVBORw0KGgoB"}"""));
    }

    [Fact]
    public void A_screenshot_folder_that_is_not_a_valid_path_skips_the_screenshot()
    {
        Assert.Null(new FeedbackScreenshotDrop("bad\0folder", "https://example.invalid/run").Write("ab12", """{"screenshotPng":"iVBORw0KGgoB"}"""));
    }

    static FeedbackPrivateRecord Record(string text) => new(
        "synthetic-bundle", DateTimeOffset.UnixEpoch, Fingerprint, "fixture", text, null, null);

    static string BundleHash(FeedbackPrivateRecord record) =>
        Hash(record.BundleName);

    static string Hash(string value) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    sealed class FakeTokens : IFeedbackGitHubTokenProvider
    {
        public Task<string> GetAsync(CancellationToken cancellationToken) => Task.FromResult("fixture");
    }

    sealed class FakeGitHub : HttpMessageHandler
    {
        public sealed record Issue(int Number, string Body, string Title = "");
        public List<int> Patched { get; } = [];
        public List<Issue> Issues { get; } = [];
        public List<string> Comments { get; } = [];
        public List<string> RequestPaths { get; } = [];
        public int? FailCommentOnceAt { get; set; }
        public int? PublicAtPrivacyCheck { get; set; }
        public string RepositoryName { get; set; } = "danswett/slipgates-feedback";
        public HttpStatusCode? RepositoryStatus { get; set; }
        public HttpStatusCode? IssueStatus { get; set; }
        public HttpStatusCode? CommentGetStatus { get; set; }
        public HttpStatusCode? CommentPostStatus { get; set; }
        public bool FailRepositoryBodyOnce { get; set; }
        int privacyChecks;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal("api.github.com", request.RequestUri!.Host);
            Assert.Equal("Bearer", request.Headers.Authorization!.Scheme);
            var path = request.RequestUri.AbsolutePath;
            RequestPaths.Add(path);
            if (path == "/repos/danswett/slipgates-feedback" && request.Method == HttpMethod.Get)
            {
                privacyChecks++;
                if (RepositoryStatus is { } repositoryStatus) { return new HttpResponseMessage(repositoryStatus); }
                if (FailRepositoryBodyOnce)
                {
                    FailRepositoryBodyOnce = false;
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new FailingContent() };
                }
                return Json(new { full_name = RepositoryName, @private = privacyChecks != PublicAtPrivacyCheck });
            }
            if (path == "/repos/danswett/slipgates-feedback/issues")
            {
                if (IssueStatus is { } issueStatus) { return new HttpResponseMessage(issueStatus); }
                if (request.Method == HttpMethod.Get)
                {
                    return Json(Page(request, Issues.Select(i => new { number = i.Number, body = i.Body, title = i.Title })));
                }
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
                var issue = new Issue(Issues.Count + 1, body.RootElement.GetProperty("body").GetString()!, body.RootElement.GetProperty("title").GetString()!);
                Issues.Add(issue);
                return Json(new { number = issue.Number });
            }
            if (path.StartsWith("/repos/danswett/slipgates-feedback/issues/", StringComparison.Ordinal) && request.Method == HttpMethod.Patch)
            {
                var number = int.Parse(path[(path.LastIndexOf('/') + 1)..]);
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
                var index = Issues.FindIndex(i => i.Number == number);
                Issues[index] = new Issue(number, body.RootElement.GetProperty("body").GetString()!, body.RootElement.GetProperty("title").GetString()!);
                Patched.Add(number);
                return Json(new { number });
            }
            if (path.EndsWith("/comments", StringComparison.Ordinal))
            {
                if (request.Method == HttpMethod.Get)
                {
                    if (CommentGetStatus is { } getStatus) { return new HttpResponseMessage(getStatus); }
                    return Json(Page(request, Comments.Select(body => new { body })));
                }
                if (CommentPostStatus is { } postStatus) { return new HttpResponseMessage(postStatus); }
                if (FailCommentOnceAt == Comments.Count + 1)
                {
                    FailCommentOnceAt = null;
                    return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
                }
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
                Comments.Add(body.RootElement.GetProperty("body").GetString()!);
                return Json(new { id = Comments.Count });
            }
            throw new InvalidOperationException("Unexpected fake GitHub request.");
        }

        static HttpResponseMessage Json<T>(T value) => new(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json")
        };

        static IEnumerable<T> Page<T>(HttpRequestMessage request, IEnumerable<T> values)
        {
            var page = int.Parse(request.RequestUri!.Query.Split("page=")[^1]);
            return values.Skip((page - 1) * 100).Take(100);
        }
    }

    sealed class FailingContent : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            throw new IOException("Synthetic response-body failure.");

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }
}
