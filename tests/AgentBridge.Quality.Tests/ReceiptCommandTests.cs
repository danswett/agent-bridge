using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AgentBridge.Quality.Tests;

public sealed class ReceiptCommandTests
{
    const string Head = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    const string Comment = "https://github.com/danswett/agent-bridge/pull/7#issuecomment-123";
    static readonly string Pem = MakePem();
    static string MakePem() { using var rsa = RSA.Create(2048); return rsa.ExportRSAPrivateKeyPem(); }
    readonly StringWriter output = new();
    readonly List<(string Method, string Path, string Body)> calls = [];

    // A null value drops the option; "dry-run" and "clean" are flags.
    int Run(string?[]? changes = null, Func<HttpRequestMessage, HttpResponseMessage>? respond = null,
        string? environmentPin = null, Func<string, string>? readKey = null)
    {
        var options = new Dictionary<string, string>
        {
            ["pr"] = "7", ["head"] = Head, ["comment-url"] = Comment,
            ["receipt"] = "independent-review=gpt-6.1-sol,independent-review-2=claude-sonnet-5.5", ["tier"] = "FULL", ["clean"] = ""
        };
        for (var i = 0; i < (changes?.Length ?? 0); i += 2)
            if (changes![i + 1] is { } value) options[changes[i]!] = value; else options.Remove(changes[i]!);
        using var http = new HttpClient(new Fake(request =>
        {
            Assert.Equal("https", request.RequestUri!.Scheme);
            Assert.Equal("api.github.com", request.RequestUri.Host);
            calls.Add((request.Method.Method, request.RequestUri.AbsolutePath,
                request.Content?.ReadAsStringAsync().GetAwaiter().GetResult() ?? ""));
            return respond?.Invoke(request) ?? Reply(request);
        }));
        return ReceiptCommand.Run(options.SelectMany(p => p.Key is "dry-run" or "clean" ? new[] { "--" + p.Key } : new[] { "--" + p.Key, p.Value }).ToArray(),
            output, http, _ => environmentPin, readKey ?? (path => path == "fixture.pem" ? Pem : throw new IOException()));
    }

    static HttpResponseMessage Reply(HttpRequestMessage request)
    {
        var path = request.RequestUri!.AbsolutePath;
        var (status, body) = path switch
        {
            "/repos/danswett/agent-bridge/installation" => (200, """{"id":42}"""),
            "/app/installations/42/access_tokens" => (201, """{"token":"fixture-token"}"""),
            "/repos/danswett/agent-bridge/pulls/7" => (200, JsonSerializer.Serialize(new { state = "open", head = new { sha = Head } })),
            "/installation/token" => (204, ""),
            _ => (201, """{"creator":{"login":"agent-bridge-receipts[bot]"}}""")
        };
        return new((HttpStatusCode)status) { Content = new StringContent(body) };
    }

    [Theory]
    [InlineData("head", "abc1234")]
    [InlineData("head", "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    [InlineData("pr", "0")]
    [InlineData("repo", "bad/repo/extra")]
    [InlineData("comment-url", "https://github.com/danswett/agent-bridge/pull/8#issuecomment-1")]
    [InlineData("comment-url", "https://github.com/evil/agent-bridge/pull/7#issuecomment-1")]
    [InlineData("receipt", "merge-rule=claude-sonnet-5.5")]
    [InlineData("receipt", "independent-review=a,independent-review=b")]
    [InlineData("receipt", "independent-review=claude sonnet")]
    [InlineData("receipt", "")]
    [InlineData("summary", "read in full, no findings")]
    [InlineData("app-id", "../42")]
    [InlineData("unknown", "value")]
    public void Invalid_arguments_refuse_before_reading_any_key_or_sending(string name, string value)
    {
        Assert.Equal(2, Run([name, value], readKey: _ => throw new Xunit.Sdk.XunitException("key read")));
        Assert.Empty(calls);
    }

    const string Old = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb", OldBase = "cccccccccccccccccccccccccccccccccccccccc", NewBase = "dddddddddddddddddddddddddddddddddddddddd";

    // #10089: readers never type receipt text, so anything arm-check would not count is refused before any key or network use.
    [Theory]
    [InlineData("clean", null)]
    [InlineData("tier", null)]
    [InlineData("tier", "full")]
    [InlineData("tier", "PARTIAL")]
    [InlineData("tier", "CARRY")]
    [InlineData("tier", "DELTA")]
    [InlineData("from", Old)]
    [InlineData("tier", "DELTA", "from", "bbbbbbb")]
    [InlineData("tier", "DELTA", "from", "BBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBB")]
    [InlineData("tier", "DELTA", "from", Head)]
    [InlineData("receipt", "independent-review=claude-sonnet-5.5")]
    [InlineData("receipt", "independent-review-2=gpt-6.1-sol")]
    [InlineData("receipt", "independent-review-2=claude-haiku-4.5")]
    [InlineData("receipt", "independent-review-2=claude-opus-")]
    [InlineData("receipt", "independent-review=copilot-gpt-6")]
    [InlineData("receipt", "independent-review=gpt-6-own")]
    [InlineData("receipt", "independent-review=gpt-6-PARTIAL")]
    [InlineData("receipt", "independent-review=gpt-6-REMERGE")]
    public void A_read_arm_check_would_not_count_as_clean_is_refused_before_any_key_or_network(params string?[] changes)
    {
        Assert.Equal(2, Run(changes, readKey: _ => throw new Xunit.Sdk.XunitException("key read")));
        Assert.Empty(calls);
        Assert.StartsWith("post-receipt: ", output.ToString(), StringComparison.Ordinal);
    }

    // Round trip: what post-receipt writes is exactly what arm-check's own parser accepts, and nothing looser.
    [Theory]
    [InlineData("FULL", "gpt-6.1-sol", "claude-sonnet-5.5")]
    [InlineData("FULL", "gpt-5.3-codex", "claude-opus-5.6")]
    [InlineData("DELTA", "gpt-6.2-astra", "claude-opus-5.5")]
    [InlineData("DELTA", "gpt-6.1-sol", "claude-sonnet-5.6")]
    public void Every_posted_description_round_trips_through_arm_check(string tier, string gpt, string claude)
    {
        Assert.Equal(0, Run(["key-path", "fixture.pem", "tier", tier, "from", tier == "DELTA" ? Old : null,
            "receipt", $"independent-review={gpt},independent-review-2={claude}"]));
        var posted = calls.Where(c => c.Path == "/repos/danswett/agent-bridge/statuses/" + Head)
            .Select(c => JsonSerializer.Deserialize<JsonElement>(c.Body))
            .Select(b => new StatusFact(b.GetProperty("context").GetString()!, b.GetProperty("state").GetString()!,
                b.GetProperty("description").GetString(), "agent-bridge-receipts", DateTimeOffset.UnixEpoch, b.GetProperty("target_url").GetString()))
            .ToList();
        Assert.Equal(["independent-review", "independent-review-2"], posted.Select(p => p.Context));
        Assert.Equal(tier == "FULL" ? [$"{gpt}: CLEAN FULL {Head}", $"{claude}: CLEAN FULL {Head}"]
            : [$"{gpt}: CLEAN DELTA {Old}..{Head}", $"{claude}: CLEAN DELTA {Old}..{Head}"], posted.Select(p => p.Description));
        var arm = new AutoArmConfig();
        List<(string, StatusFact)> pair = [(Old, new("independent-review", "success", $"{gpt}: CLEAN FULL {Old}", "danswett", DateTimeOffset.UnixEpoch)),
            (Old, new("independent-review-2", "success", $"{claude}: CLEAN FULL {Old}", "danswett", DateTimeOffset.UnixEpoch))];
        Assert.All(posted, p =>
        {
            Assert.Equal(tier == "FULL", arm.Clean(p, Head));
            Assert.True(arm.Clean(p, Head, pair));
            Assert.False(arm.Clean(p, NewBase, pair));
            Assert.False(arm.Clean(p with { Context = p.Context == "independent-review" ? "independent-review-2" : "independent-review" }, Head, pair));
        });
        if (tier == "DELTA") Assert.All(posted, p => Assert.False(arm.Clean(p, Head, [])));
    }

    [Theory]
    [InlineData(null, null, 2)]
    [InlineData(null, "missing.pem", 2)]
    [InlineData("missing.pem", "fixture.pem", 2)]
    [InlineData(null, "fixture.pem", 0)]
    [InlineData("fixture.pem", "missing.pem", 0)]
    public void Only_an_explicit_or_environment_pin_is_used(string? key, string? env, int expected)
    {
        var changes = key is null ? Array.Empty<string>() : new[] { "key-path", key };
        Assert.Equal(expected, Run(changes, environmentPin: env));
        Assert.DoesNotContain("PRIVATE KEY", output.ToString());
        Assert.DoesNotContain("fixture-token", output.ToString());
        if (expected != 0) Assert.Empty(calls);
    }

    [Fact]
    public void Dry_run_signs_offline_without_disclosing_the_key()
    {
        Assert.Equal(0, Run(["key-path", "fixture.pem", "dry-run", ""]));
        Assert.Empty(calls);
        Assert.Contains("jwt ok: 3 parts", output.ToString());
        Assert.Contains($"independent-review-2 = success: claude-sonnet-5.5: CLEAN FULL {Head}", output.ToString());
        Assert.Contains("aaaaaaaa (PR 7)", output.ToString());
        Assert.DoesNotContain(Pem, output.ToString());
        Assert.DoesNotContain("PRIVATE KEY", output.ToString());
    }

    [Fact]
    public void Invalid_key_material_is_refused_without_network_or_material_in_errors()
    {
        Assert.Equal(2, Run(["key-path", "fixture.pem"], readKey: _ => "invalid-private-material"));
        Assert.Empty(calls);
        Assert.DoesNotContain("invalid-private-material", output.ToString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_missing_or_directory_pin_is_refused_without_environment_fallback_or_network(bool directory)
    {
        var pin = directory ? AppContext.BaseDirectory : Path.Combine(AppContext.BaseDirectory, $"{Guid.NewGuid():N}.pem");
        using var http = new HttpClient(new Fake(_ => throw new Xunit.Sdk.XunitException("network")));
        Assert.Equal(2, ReceiptCommand.Run(["--pr", "7", "--head", Head, "--comment-url", Comment,
            "--receipt", "independent-review=gpt-6.1-sol", "--tier", "FULL", "--clean", "--key-path", pin], output, http,
            _ => throw new Xunit.Sdk.XunitException("environment fallback")));
        Assert.Contains("the explicit pin must name an existing file; no fallback", output.ToString());
    }

    [Fact]
    public void Revocation_failure_alone_makes_successful_posts_fail_the_command()
    {
        Assert.Equal(1, Run(["key-path", "fixture.pem"], request =>
            request.Method == HttpMethod.Delete ? new(HttpStatusCode.Forbidden) : Reply(request)));
        Assert.Equal(2, calls.Count(c => c.Path.Contains("/statuses/", StringComparison.Ordinal)));
        Assert.Contains("token revocation FAILED", output.ToString());
    }

    [Fact]
    public void Successful_publication_signs_a_JWT_posts_both_exact_head_receipts_and_revokes()
    {
        Assert.Equal(0, Run(["key-path", "fixture.pem"], request =>
        {
            var auth = request.Headers.Authorization!;
            Assert.Equal("Bearer", auth.Scheme);
            if (calls.Count == 1)
            {
                var parts = auth.Parameter!.Split('.');
                using var rsa = RSA.Create(); rsa.ImportFromPem(Pem);
                static byte[] Decode(string s) => Convert.FromBase64String(s.Replace('-', '+').Replace('_', '/').PadRight((s.Length + 3) / 4 * 4, '='));
                Assert.True(rsa.VerifyData(Encoding.ASCII.GetBytes(parts[0] + "." + parts[1]), Decode(parts[2]), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
                using var payload = JsonDocument.Parse(Decode(parts[1]));
                Assert.Equal("5676335", payload.RootElement.GetProperty("iss").GetString());
                Assert.Equal(600, payload.RootElement.GetProperty("exp").GetInt64() - payload.RootElement.GetProperty("iat").GetInt64());
            }
            else if (calls.Count > 2) Assert.Equal("fixture-token", auth.Parameter);
            return Reply(request);
        }));
        Assert.Equal(6, calls.Count);
        Assert.Contains("\"repositories\":[\"agent-bridge\"]", calls[1].Body);
        Assert.Contains("\"statuses\":\"write\"", calls[1].Body);
        Assert.All(calls.Skip(3).Take(2), (call, index) =>
        {
            Assert.Equal(("POST", "/repos/danswett/agent-bridge/statuses/" + Head), (call.Method, call.Path));
            var context = index == 0 ? "independent-review" : "independent-review-2";
            var model = index == 0 ? "gpt-6.1-sol" : "claude-sonnet-5.5";
            Assert.Equal(JsonSerializer.Serialize(new { state = "success", context,
                description = $"{model}: CLEAN FULL {Head}", target_url = Comment }), call.Body);
        });
        Assert.Equal(("DELETE", "/installation/token"), (calls[^1].Method, calls[^1].Path));
        Assert.DoesNotContain("fixture-token", output.ToString());
    }

    [Theory]
    [InlineData("stale")]
    [InlineData("closed")]
    [InlineData("malformed")]
    [InlineData("http")]
    public void A_bad_pull_response_posts_nothing_and_still_revokes(string failure)
    {
        Assert.NotEqual(0, Run(["key-path", "fixture.pem"], request => request.RequestUri!.AbsolutePath.EndsWith("/pulls/7", StringComparison.Ordinal)
            ? new HttpResponseMessage(failure == "http" ? HttpStatusCode.Forbidden : HttpStatusCode.OK)
            { Content = new StringContent(failure == "malformed" ? "not-json" : JsonSerializer.Serialize(new { state = failure == "closed" ? "closed" : "open", head = new { sha = failure == "closed" ? Head : "old" } })) }
            : Reply(request)));
        Assert.DoesNotContain(calls, c => c.Path.Contains("/statuses/", StringComparison.Ordinal));
        Assert.Equal("DELETE", calls[^1].Method);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Failed_or_uncertain_posts_are_not_retried_and_revocation_failure_is_not_success(bool uncertain)
    {
        Assert.NotEqual(0, Run(["key-path", "fixture.pem"], request =>
        {
            if (request.RequestUri!.AbsolutePath.Contains("/statuses/", StringComparison.Ordinal))
            {
                if (uncertain) throw new HttpRequestException("fixture-token");
                return new(HttpStatusCode.Forbidden);
            }
            return request.Method == HttpMethod.Delete ? new(HttpStatusCode.Forbidden) : Reply(request);
        }));
        Assert.Equal(uncertain ? 1 : 2, calls.Count(c => c.Path.Contains("/statuses/", StringComparison.Ordinal)));
        Assert.Equal("DELETE", calls[^1].Method);
        Assert.DoesNotContain("fixture-token", output.ToString());
    }

    sealed class Fake(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }

    static object Status(string context, string state, string description, string url, string login = "danswett", int minute = 0) =>
        new { context, state, description, target_url = url, creator = new { login }, created_at = $"2026-12-16T10:{minute:00}:00Z" };

    int Carry(string[]? extra = null, bool samePatch = true, object[]? oldStatuses = null, object[]? newStatuses = null, string baseSha = NewBase,
        object[]? oldBaseStatuses = null, string fork = "", string? notAncestor = null)
    {
        oldBaseStatuses ??= [Status("independent-review", "success", "parent read", Comment), Status("independent-review-2", "success", "parent read", Comment)];
        oldStatuses ??= [Status("independent-review", "success", "gpt-6.1-sol CLEAN FULL exact head", Comment),
            Status("independent-review-2", "failure", "claude-sonnet-5.5 P1", Comment, minute: 1),
            Status("independent-review-2", "success", "claude-sonnet-5.5 CLEAN FULL exact head", Comment, "agent-bridge-receipts[bot]", 2),
            Status("independent-review", "failure", "spoof", Comment, "someone-else", 3)];
        using var http = new HttpClient(new Fake(request =>
        {
            calls.Add((request.Method.Method, request.RequestUri!.AbsolutePath, request.Content?.ReadAsStringAsync().GetAwaiter().GetResult() ?? ""));
            var path = request.RequestUri.AbsolutePath;
            var body = path == "/repos/danswett/agent-bridge/pulls/7" ? JsonSerializer.Serialize(new { state = "open", head = new { sha = Head }, @base = new { sha = baseSha } })
                : path.EndsWith($"/commits/{Old}/statuses", StringComparison.Ordinal) ? JsonSerializer.Serialize(oldStatuses)
                : path.EndsWith($"/commits/{Head}/statuses", StringComparison.Ordinal) ? JsonSerializer.Serialize(newStatuses ?? [])
                : path.EndsWith($"/commits/{OldBase}/statuses", StringComparison.Ordinal) ? JsonSerializer.Serialize(oldBaseStatuses)
                : null;
            return body is null ? Reply(request) : new(HttpStatusCode.OK) { Content = new StringContent(body) };
        }));
        ReceiptCarry.Git git = (args, input) => args.Contains("diff") ? (0, args[^2] == OldBase || samePatch ? "diff A" : "diff B")
            : args[0] == "patch-id" ? (0, (input == "diff A" ? new string('1', 40) : new string('2', 40)) + " " + new string('0', 40))
            : args[0] == "merge-base" && args[1] == "--is-ancestor" && args[2] == notAncestor ? (1, "")
            : args[0] == "merge-base" && args[1] != "--is-ancestor" ? (0, fork + "\n")
            : (0, "");
        string[] args = ["--pr", "7", "--head", Head, "--carry-from", Old, "--old-base", OldBase, "--new-base", NewBase, "--key-path", "fixture.pem", .. extra ?? []];
        return ReceiptCommand.Run(args, output, http, _ => null, path => path == "fixture.pem" ? Pem : throw new IOException(),
            _ => git, _ => ["danswett", "agent-bridge-receipts"]);
    }

    [Fact]
    public void An_unchanged_layer_diff_carries_the_old_heads_latest_poster_receipts_with_their_links()
    {
        Assert.Equal(0, Carry());
        var posts = calls.Where(c => c.Method == "POST" && c.Path.Contains("/statuses/", StringComparison.Ordinal)).ToList();
        Assert.Equal(2, posts.Count);
        Assert.All(posts, p => Assert.Equal("/repos/danswett/agent-bridge/statuses/" + Head, p.Path));
        Assert.Equal(JsonSerializer.Serialize(new { state = "success", context = "independent-review",
            description = "gpt-6.1-sol CLEAN FULL exact head (carried from bbbbbbbb)", target_url = Comment }), posts[0].Body);
        Assert.Contains("claude-sonnet-5.5 CLEAN FULL exact head (carried from bbbbbbbb)", posts[1].Body);
        Assert.Equal("DELETE", calls[^1].Method);
    }

    [Theory]
    [InlineData("diff")]
    [InlineData("failure")]
    [InlineData("other-pr")]
    [InlineData("new-has-receipt")]
    [InlineData("base")]
    [InlineData("none")]
    [InlineData("unread-base")]
    public void A_changed_diff_or_unsafe_receipts_carry_nothing(string why)
    {
        var other = "https://github.com/danswett/agent-bridge/pull/8#issuecomment-1";
        object[]? old = why switch
        {
            "failure" => [Status("independent-review", "success", "gpt-6.1-sol CLEAN FULL exact head", Comment), Status("independent-review-2", "failure", "P1", Comment)],
            "other-pr" => [Status("independent-review", "success", "gpt-6.1-sol CLEAN FULL exact head", other)],
            "none" => [Status("independent-review", "success", "gpt-6.1-sol CLEAN FULL exact head", Comment, "someone-else")],
            _ => null
        };
        object[]? fresh = why == "new-has-receipt" ? [Status("independent-review-2", "failure", "P1 at new head", Comment)] : null;
        object[]? baseRead = why == "unread-base" ? [Status("independent-review", "success", "half read", Comment),
            Status("independent-review-2", "success", "spoof", Comment, "someone-else")] : null;
        Assert.Equal(2, Carry(samePatch: why != "diff", oldStatuses: old, newStatuses: fresh, baseSha: why == "base" ? OldBase : NewBase,
            oldBaseStatuses: baseRead, fork: NewBase));
        Assert.DoesNotContain(calls, c => c.Method == "POST" && c.Path.Contains("/statuses/", StringComparison.Ordinal));
        if (why == "diff") Assert.Empty(calls); else Assert.Equal("DELETE", calls[^1].Method);
        Assert.Contains("nothing carried", output.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    // PR #10091 review: a structured receipt names its head, so a carry rebinds it to the new head; arm-check then counts it there
    // and still refuses it anywhere else.
    [Theory]
    [InlineData("FULL")]
    [InlineData("DELTA")]
    public void A_carried_structured_receipt_names_the_new_head_and_passes_arm_check_there(string tier)
    {
        var earlier = new string('e', 40);
        string Read(string model) => tier == "FULL" ? $"{model}: CLEAN FULL {Old}" : $"{model}: CLEAN DELTA {earlier}..{Old}";
        Assert.Equal(0, Carry(oldStatuses: [Status("independent-review", "success", Read("gpt-6.1-sol"), Comment),
            Status("independent-review-2", "success", Read("claude-sonnet-5.5"), Comment)]));
        var posted = calls.Where(c => c.Method == "POST" && c.Path == "/repos/danswett/agent-bridge/statuses/" + Head)
            .Select(c => JsonSerializer.Deserialize<JsonElement>(c.Body))
            .Select(b => new StatusFact(b.GetProperty("context").GetString()!, "success", b.GetProperty("description").GetString(), "danswett", DateTimeOffset.UnixEpoch))
            .ToList();
        Assert.Equal(2, posted.Count);
        var arm = new AutoArmConfig();
        List<(string, StatusFact)> pair = [(earlier, new("independent-review", "success", $"gpt-6.1-sol: CLEAN FULL {earlier}", "danswett", DateTimeOffset.UnixEpoch)),
            (earlier, new("independent-review-2", "success", $"claude-sonnet-5.5: CLEAN FULL {earlier}", "danswett", DateTimeOffset.UnixEpoch))];
        Assert.All(posted, p =>
        {
            Assert.EndsWith(" (carried from bbbbbbbb)", p.Description, StringComparison.Ordinal);
            Assert.True(arm.Clean(p, Head, pair, [earlier, Old]));
            Assert.False(arm.Clean(p, Old, pair, [earlier, Old]));
        });
    }

    // PR #10091 review: a second carry replaces the first carry's suffix instead of stacking it, so arm-check still counts it.
    [Fact]
    public void A_receipt_carried_twice_keeps_one_suffix_and_passes_arm_check()
    {
        Assert.Equal(0, Carry(oldStatuses: [Status("independent-review", "success", $"gpt-6.1-sol: CLEAN FULL {Old} (carried from cccccccc)", Comment),
            Status("independent-review-2", "success", $"claude-sonnet-5.5: CLEAN FULL {Old} (carried from cccccccc)", Comment)]));
        var posted = calls.Where(c => c.Method == "POST" && c.Path == "/repos/danswett/agent-bridge/statuses/" + Head)
            .Select(c => JsonSerializer.Deserialize<JsonElement>(c.Body).GetProperty("description").GetString()!).ToList();
        Assert.Equal(2, posted.Count);
        Assert.All(posted, d =>
        {
            Assert.Single(Regex.Matches(d, "carried from"));
            Assert.EndsWith($"CLEAN FULL {Head} (carried from bbbbbbbb)", d, StringComparison.Ordinal);
        });
    }

    // PR #10091 review: a DELTA from a commit the rebased head no longer contains, or a structured read of another head, is not carried.
    [Theory]
    [InlineData("rebased-delta")]
    [InlineData("other-head")]
    public void A_structured_receipt_that_would_not_hold_on_the_new_head_is_not_carried(string why)
    {
        var earlier = new string('e', 40);
        var other = new string('d', 40);
        string Read(string model) => why == "rebased-delta" ? $"{model}: CLEAN DELTA {earlier}..{Old}" : $"{model}: CLEAN FULL {other}";
        Assert.Equal(2, Carry(oldStatuses: [Status("independent-review", "success", Read("gpt-6.1-sol"), Comment),
            Status("independent-review-2", "success", Read("claude-sonnet-5.5"), Comment)], notAncestor: earlier));
        Assert.DoesNotContain(calls, c => c.Method == "POST" && c.Path.Contains("/statuses/", StringComparison.Ordinal));
        Assert.Contains("nothing carried", output.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void A_bottom_layer_whose_old_base_is_the_trunk_fork_point_carries_without_base_receipts()
    {
        Assert.Equal(0, Carry(oldBaseStatuses: [], fork: OldBase));
        Assert.Equal(2, calls.Count(c => c.Method == "POST" && c.Path.Contains("/statuses/", StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData("--receipt", "independent-review=gpt-6.1-sol")]
    [InlineData("--comment-url", Comment)]
    [InlineData("--tier", "FULL")]
    [InlineData("--from", Old)]
    [InlineData("--old-base", "short")]
    public void Carry_mode_refuses_review_options_and_bad_bases_before_any_key_or_network(string name, string value)
    {
        string[] args = name == "--old-base" ? ["--pr", "7", "--head", Head, "--carry-from", Old, "--old-base", value, "--new-base", NewBase]
            : ["--pr", "7", "--head", Head, "--carry-from", Old, "--old-base", OldBase, "--new-base", NewBase, name, value];
        using var http = new HttpClient(new Fake(_ => throw new Xunit.Sdk.XunitException("network")));
        Assert.Equal(2, ReceiptCommand.Run(args, output, http, _ => null, _ => throw new Xunit.Sdk.XunitException("key read"),
            _ => (_, _) => throw new Xunit.Sdk.XunitException("git")));
    }

    [Fact]
    public void Patch_id_check_passes_a_rebased_layer_and_refuses_one_whose_own_diff_changed()
    {
        var dir = Directory.CreateTempSubdirectory("carry-").FullName;
        try
        {
            var git = ReceiptCarry.Runner(dir);
            string Run(params string[] args) { var r = git(args); Assert.Equal(0, r.Code); return r.Output.Trim(); }
            string Commit(string file, string text, string message)
            {
                File.WriteAllText(Path.Combine(dir, file), text);
                Run("add", file);
                Run("-c", "user.name=t", "-c", "user.email=t@t", "commit", "-q", "-m", message);
                return Run("rev-parse", "HEAD");
            }
            Run("init", "-q", "-b", "main");
            var oldBase = Commit("a.txt", "one\ntwo\nthree\n", "base");
            var oldHead = Commit("a.txt", "one\nTWO\nthree\n", "layer");
            Run("checkout", "-q", "-b", "parent", oldBase);
            var newBase = Commit("b.txt", "parent work\n", "parent moved");
            var newHead = Commit("a.txt", "one\nTWO\nthree\n", "layer rebased");
            Assert.Null(ReceiptCarry.CheckDiff(git, oldBase, oldHead, newBase, newHead));
            var changed = Commit("a.txt", "one\nTWO \nthree\n", "whitespace only");
            Assert.Contains("fresh reads", ReceiptCarry.CheckDiff(git, oldBase, oldHead, newBase, changed));
            Assert.Contains("not an ancestor", ReceiptCarry.CheckDiff(git, newBase, oldHead, newBase, newHead));
            var rule = File.ReadAllText(Path.Combine(ChangedFiles.RepoRoot(AppContext.BaseDirectory), "quality", "merge-rule.yml"));
            Directory.CreateDirectory(Path.Combine(dir, "quality"));
            Run("update-ref", "refs/remotes/origin/main", Commit("quality/merge-rule.yml", rule, "trusted rule"));
            File.WriteAllText(Path.Combine(dir, "quality", "merge-rule.yml"), rule.Replace("posters: [danswett, agent-bridge-receipts, slipgates-reviewers]", "posters: [mallory]", StringComparison.Ordinal));
            Assert.Equal(["danswett", "agent-bridge-receipts", "slipgates-reviewers"], ReceiptCarry.Posters(git));
        }
        finally
        {
            foreach (var file in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories)) File.SetAttributes(file, FileAttributes.Normal);
            Directory.Delete(dir, true);
        }
    }
}
