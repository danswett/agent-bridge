using System.Text.Json;

namespace AgentBridge.Quality.Tests;

public sealed class ThreadTriageCommandTests
{
    const string Head = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    const string Holder = "12345678-1234-1234-1234-123456789abc";
    static string[] Args(string action = "addressed", bool apply = true) =>
        ["--repo", "owner/repo", "--pr", "42", "--head", Head, "--thread", "PRRT_thread",
         "--role", "quality", "--holder-session-id", Holder, "--action", action, "--body-file", "reason.txt",
         .. apply ? new[] { "--apply" } : []];

    sealed class Surface
    {
        public readonly List<string> Effects = [];
        public int Reads;
        public string CurrentHead = Head;
        public bool More, Resolved, FailReply, FailResolve, MoveAfterReply, GraphErrors, MissingReply;
        public int SendExit;
        public string Thread = "PRRT_thread", State = "OPEN";
        public string ReplyUrl = "https://github.com/owner/repo/pull/42#discussion_r123";
        public string? Notification;
        public string Graph(string query, IReadOnlyDictionary<string, object> variables)
        {
            if (!query.StartsWith("mutation", StringComparison.Ordinal))
            {
                Reads++;
                var data = new
                {
                    repository = new
                    {
                        pullRequest = new
                        {
                            headRefOid = CurrentHead,
                            state = State,
                            reviewThreads = new
                            {
                                nodes = new[] { new { id = Thread, isResolved = Resolved } },
                                pageInfo = new { hasNextPage = More }
                            }
                        }
                    }
                };
                return GraphErrors ? JsonSerializer.Serialize(new { errors = new[] { new { message = "private details" } }, data })
                    : JsonSerializer.Serialize(new { data });
            }
            if (query.Contains("addPullRequestReviewThreadReply", StringComparison.Ordinal))
            {
                Effects.Add("reply");
                Assert.Contains(Head, (string)variables["body"]);
                if (FailReply) throw new InvalidOperationException("private transport details");
                if (MissingReply) return """{"data":{"addPullRequestReviewThreadReply":{"comment":{"url":null}}}}""";
                if (MoveAfterReply) CurrentHead = new string('b', 40);
                return JsonSerializer.Serialize(new { data = new { addPullRequestReviewThreadReply = new { comment = new { url = ReplyUrl } } } });
            }
            Effects.Add("resolve");
            if (FailResolve) return """{"data":{"resolveReviewThread":{"thread":{"id":"PRRT_thread","isResolved":false}}}}""";
            return """{"data":{"resolveReviewThread":{"thread":{"id":"PRRT_thread","isResolved":true}}}}""";
        }
        public int Send(string session, string text)
        {
            Assert.Equal(Holder, session);
            Assert.True(text.Length <= 4096, "Host text limit exceeded.");
            Effects.Add("send"); Notification = text;
            return SendExit;
        }
    }

    static (int Code, string Text) Run(Surface surface, string[]? args = null, string body = "Already fixed.")
    {
        using var output = new StringWriter();
        var code = ThreadTriageCommand.Run(args ?? Args(), output,
            (query, variables) => JsonDocument.Parse(surface.Graph(query, variables)), surface.Send, _ => body);
        return (code, output.ToString());
    }

    [Theory]
    [InlineData("addressed")]
    [InlineData("not-defect")]
    public void Quality_replies_before_resolving_a_thread_at_the_pinned_head(string action)
    {
        var surface = new Surface();
        Assert.Equal(0, Run(surface, Args(action)).Code);
        Assert.Equal(new[] { "reply", "resolve" }, surface.Effects);
        Assert.Equal(2, surface.Reads);
    }

    [Fact]
    public void A_real_defect_stays_unresolved_and_notifies_the_explicit_holder_with_a_pinned_FIX_request()
    {
        var surface = new Surface();
        Assert.Equal(0, Run(surface, Args("fix")).Code);
        Assert.Equal(new[] { "reply", "send" }, surface.Effects);
        Assert.Contains("FIX REQUEST", surface.Notification);
        Assert.Contains(Head, surface.Notification);
        Assert.Contains("https://github.com/owner/repo/pull/42#discussion_r123", surface.Notification);
    }

    [Fact]
    public void Dry_run_checks_evidence_but_never_posts_resolves_or_sends()
    {
        var surface = new Surface();
        Assert.Equal(0, Run(surface, Args("fix", false)).Code);
        Assert.Empty(surface.Effects);
        Assert.Equal(1, surface.Reads);
    }

    [Theory]
    [InlineData("--role", "builder")]
    [InlineData("--role", "reviewer")]
    [InlineData("--holder-session-id", "SG Quality Lead")]
    [InlineData("--holder-session-id", "")]
    [InlineData("--holder-session-id", "12345678-1234-1234-1234-123456789ABC")]
    [InlineData("--holder-session-id", "12345678-1234-1234-1234-123456789aBc")]
    [InlineData("--holder-session-id", "00000000-0000-0000-0000-000000000000")]
    [InlineData("--head", "aaaa")]
    [InlineData("--action", "merge")]
    [InlineData("--pr", "-1")]
    [InlineData("--repo", "../repo")]
    public void Invalid_role_routing_or_scope_is_refused_before_any_GitHub_read(string flag, string value)
    {
        var args = Args(); args[Array.IndexOf(args, flag) + 1] = value;
        var surface = new Surface();
        Assert.Equal(2, Run(surface, args).Code);
        Assert.Equal(0, surface.Reads);
        Assert.Empty(surface.Effects);
    }

    [Theory]
    [InlineData("moved")]
    [InlineData("closed")]
    [InlineData("partial")]
    [InlineData("missing")]
    [InlineData("resolved")]
    public void Stale_or_incomplete_thread_evidence_prevents_effects(string problem)
    {
        var surface = new Surface();
        if (problem == "moved") surface.CurrentHead = new string('b', 40);
        if (problem == "closed") surface.State = "CLOSED";
        if (problem == "partial") surface.More = true;
        if (problem == "missing") surface.Thread = "other";
        if (problem == "resolved") surface.Resolved = true;
        Assert.Equal(2, Run(surface).Code);
        Assert.Empty(surface.Effects);
    }

    [Theory]
    [InlineData("reply")]
    [InlineData("resolve")]
    [InlineData("moved")]
    public void A_partial_failure_is_explicit_and_no_effect_is_retried(string failure)
    {
        var surface = new Surface { FailReply = failure == "reply", FailResolve = failure == "resolve", MoveAfterReply = failure == "moved" };
        var result = Run(surface);
        Assert.Equal(2, result.Code);
        Assert.Contains("Do not retry", result.Text);
        Assert.DoesNotContain("private transport details", result.Text);
        Assert.Equal(failure == "resolve" ? new[] { "reply", "resolve" } : new[] { "reply" }, surface.Effects);
    }

    [Theory]
    [InlineData(6, 6)]
    [InlineData(1, 2)]
    [InlineData(2, 2)]
    public void Notification_queue_refusal_and_uncertainty_never_claim_delivery_or_resend(int sendExit, int expected)
    {
        var surface = new Surface { SendExit = sendExit };
        Assert.Equal(expected, Run(surface, Args("fix")).Code);
        Assert.Equal(new[] { "reply", "send" }, surface.Effects);
    }

    [Theory]
    [InlineData("")]
    [InlineData("\u001bprivate")]
    public void A_missing_or_invalid_rationale_prevents_reads_and_effects(string body)
    {
        var surface = new Surface();
        Assert.Equal(2, Run(surface, body: body).Code);
        Assert.Equal(0, surface.Reads);
        Assert.Empty(surface.Effects);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void GraphQL_errors_or_missing_reply_confirmation_stop_without_leaking_or_followup_effects(bool reply)
    {
        var surface = new Surface { GraphErrors = !reply, MissingReply = reply };
        var result = Run(surface);
        Assert.Equal(2, result.Code);
        Assert.DoesNotContain("private details", result.Text);
        Assert.Equal(reply ? new[] { "reply" } : Array.Empty<string>(), surface.Effects);
    }

    [Fact]
    public void A_detailed_FIX_request_uses_a_bounded_notification_and_accepts_canonical_repository_case()
    {
        var surface = new Surface { ReplyUrl = "https://github.com/OWNER/Repo/pull/42#discussion_r123" };
        var body = new string('x', 50000);
        Assert.Equal(0, Run(surface, Args("fix", false), body).Code);
        Assert.Empty(surface.Effects);
        Assert.Equal(0, Run(surface, Args("fix"), body).Code);
        Assert.Equal(new[] { "reply", "send" }, surface.Effects);
        Assert.Contains(surface.ReplyUrl, surface.Notification);
        Assert.DoesNotContain(body, surface.Notification);
    }

    [Fact]
    public void GitHub_payload_uses_typed_JSON_stdin_not_large_or_private_command_line_arguments()
    {
        var body = new string('"', 50000);
        using var result = ThreadTriageCommand.Graph("mutation", new Dictionary<string, object> { ["body"] = body, ["pr"] = 42 },
            (program, args, input) =>
            {
                Assert.Equal("gh", program);
                Assert.Equal(new[] { "api", "-X", "POST", "graphql", "--input", "-" }, args);
                using var json = JsonDocument.Parse(input);
                Assert.Equal(body, json.RootElement.GetProperty("variables").GetProperty("body").GetString());
                Assert.Equal(42, json.RootElement.GetProperty("variables").GetProperty("pr").GetInt32());
                return (0, "{}");
            });
    }
}
