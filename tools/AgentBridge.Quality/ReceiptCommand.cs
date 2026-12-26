using System.Globalization;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AgentBridge.Quality;

static class ReceiptCommand
{
    internal const string Usage = """
          post-receipt --pr N --head SHA --comment-url URL --receipt context=model[,context=model]
                       --tier FULL|DELTA --clean [--from OLD-SHA]
                       [--key-path FILE] [--app-id ID] [--repo owner/name] [--dry-run]
              Writes exactly '{model}: CLEAN FULL {head}' or '{model}: CLEAN DELTA {old}..{head}'
              (--from is DELTA's OLD), and refuses any read arm-check would not count as clean.
              Explicit key pin or AGENT_BRIDGE_RECEIPTS_KEY_PATH required. Dry run signs offline.
              Records approved reviews only; never judges, arms or merges. No effect is retried.
          post-receipt --pr N --head SHA --carry-from OLD-HEAD --old-base SHA --new-base SHA [--git-dir DIR]
                       [--key-path FILE] [--app-id ID] [--repo owner/name] [--dry-run]
              After a stack rebase: re-posts OLD-HEAD's clean receipts on SHA, marked carried, only
              when the layer's own diff has the same verbatim patch-id. DIR (default .) holds all four
              commits and a fetched origin/main (posters come from its quality/merge-rule.yml); the new
              base must be the PR's base now, and the old base a reviewed parent head or the fork point.
        """;

    [QualityCommand("post-receipt", Usage, 12)]
    static int Dispatch(IReadOnlyList<string> args, TextWriter output)
    {
        using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(30) };
        return Run([.. args], output, http);
    }

    internal static int Run(string[] args, TextWriter output, HttpClient http,
        Func<string, string?>? environment = null, Func<string, string>? readKey = null,
        Func<string, ReceiptCarry.Git>? git = null, Func<string, IReadOnlyCollection<string>>? posters = null)
    {
        try
        {
            return Publish(args, output, http, environment ?? Environment.GetEnvironmentVariable, readKey ?? ReadKey,
                git ?? ReceiptCarry.Runner, posters ?? (dir => ReceiptCarry.Posters((git ?? ReceiptCarry.Runner)(dir))));
        }
        catch (Refusal e) { output.WriteLine($"post-receipt: {e.Message}"); return 2; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or CryptographicException
            or ArgumentException or HttpRequestException or OperationCanceledException or JsonException
            or InvalidOperationException or KeyNotFoundException or FormatException or OverflowException)
        {
            output.WriteLine("post-receipt: key, transport or response failure; any attempted effect is unconfirmed. Do not retry blindly.");
            return 2;
        }
    }

    static int Publish(string[] args, TextWriter output, HttpClient http, Func<string, string?> environment, Func<string, string> readKey,
        Func<string, ReceiptCarry.Git> git, Func<string, IReadOnlyCollection<string>> posterList)
    {
        var options = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i < args.Length; i++)
        {
            var name = args[i];
            if (name is "--dry-run" or "--clean") { if (!options.TryAdd(name[2..], "")) throw new Refusal("Duplicate option."); continue; }
            if (name is not ("--pr" or "--head" or "--comment-url" or "--receipt" or "--key-path" or "--app-id" or "--repo" or "--tier" or "--from"
                    or "--carry-from" or "--old-base" or "--new-base" or "--git-dir")
                || ++i == args.Length) throw new Refusal("Unknown option or missing value.");
            if (!options.TryAdd(name[2..], args[i])) throw new Refusal("Duplicate option.");
        }
        string Need(string name) => options.GetValueOrDefault(name) ?? throw new Refusal($"Missing --{name}.");
        static bool Matches(string value, string pattern) => Regex.IsMatch(value, pattern, RegexOptions.CultureInvariant);
        const string Sha = "\\A[0-9a-f]{40}\\z";
        var head = Need("head");
        var repo = options.GetValueOrDefault("repo") ?? "danswett/agent-bridge";
        var appId = options.GetValueOrDefault("app-id") ?? "5676335";
        var carry = options.GetValueOrDefault("carry-from");
        if (carry is null && new[] { "old-base", "new-base", "git-dir" }.Any(options.ContainsKey)
            || carry is not null && new[] { "comment-url", "receipt", "tier", "clean", "from" }.Any(options.ContainsKey))
            throw new Refusal("--carry-from takes --old-base and --new-base instead of --comment-url, --receipt, --tier, --clean and --from.");
        var comment = carry is null ? Need("comment-url") : "";
        if (!int.TryParse(Need("pr"), NumberStyles.None, CultureInfo.InvariantCulture, out var pr) || pr <= 0
            || !Matches(head, Sha) || !Matches(repo, "\\A[A-Za-z0-9._-]+/[A-Za-z0-9._-]+\\z") || !Matches(appId, "\\A[0-9]+\\z")
            || carry is null && !Matches(comment, "\\Ahttps://github\\.com/" + Regex.Escape(repo) + "/pull/" + pr + "#issuecomment-[0-9]+\\z")
            || carry is not null && !new[] { carry, Need("old-base"), Need("new-base") }.All(s => Matches(s, Sha)))
            throw new Refusal("Invalid PR, full lowercase head or base, repository, App ID or exact-PR comment URL.");
        // #10089: readers never type receipt text. Only a clean FULL or DELTA read is a receipt; findings go in the PR thread.
        var from = options.GetValueOrDefault("from");
        if (carry is null)
        {
            if (!options.ContainsKey("clean")) throw new Refusal("Only a clean read is a receipt (--clean); post findings in the PR thread instead.");
            if (Need("tier") is not ("FULL" or "DELTA") || (options["tier"] == "DELTA") != (from is not null))
                throw new Refusal("--tier must be FULL, or DELTA with --from OLD-SHA.");
            if (from is not null && (!Matches(from, Sha) || from == head)) throw new Refusal("--from must be an earlier full lowercase head.");
        }
        var posts = new List<(string Context, string Description, string Url)>();
        IReadOnlyCollection<string> posters = [];
        if (carry is not null)
        {
            var dir = options.GetValueOrDefault("git-dir") ?? ".";
            if (ReceiptCarry.CheckDiff(git(dir), Need("old-base"), carry, Need("new-base"), head) is { } why)
                throw new Refusal($"nothing carried: {why}.");
            posters = posterList(dir);
        }
        var arm = new AutoArmConfig();
        foreach (var receipt in carry is null ? Need("receipt").Split(',') : [])
        {
            var pair = receipt.Split('=');
            if (pair.Length != 2 || pair[0] is not ("independent-review" or "independent-review-2")
                || !Matches(pair[1], "\\A[A-Za-z0-9._-]{1,40}\\z") || posts.Any(p => p.Context == pair[0]))
                throw new Refusal("Receipts must name each allowed context once with a valid model.");
            if (!arm.AllowedModel(pair[0], pair[1])) throw new Refusal($"{pair[1]} is not an allowed reader model for {pair[0]} (arm-check's allowlist).");
            var description = from is null ? $"{pair[1]}: CLEAN FULL {head}" : $"{pair[1]}: CLEAN DELTA {from}..{head}";
            if (description.Length > 140) throw new Refusal("Receipt description exceeds 140 characters.");
            // Round trip through arm-check's own parser: exactly a FULL read of the head, or a DELTA read of OLD..HEAD.
            var fact = new StatusFact(pair[0], "success", description, null, DateTimeOffset.UnixEpoch);
            if (from is null ? !arm.Clean(fact, head) : arm.Clean(fact, head) || !arm.DeltaRead(fact, head, out var named) || named != from)
                throw new Refusal($"Arm-check would not count '{description}' as clean; nothing posted.");
            posts.Add((pair[0], description, comment));
        }
        var key = options.GetValueOrDefault("key-path") ?? environment("AGENT_BRIDGE_RECEIPTS_KEY_PATH");
        if (string.IsNullOrWhiteSpace(key)) throw new Refusal("An App key must be pinned explicitly with --key-path or AGENT_BRIDGE_RECEIPTS_KEY_PATH.");
        using var rsa = RSA.Create();
        rsa.ImportFromPem(readKey(key));
        static string B64(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var unsigned = B64(Encoding.UTF8.GetBytes("""{"alg":"RS256","typ":"JWT"}""")) + "." +
            B64(JsonSerializer.SerializeToUtf8Bytes(new { iat = now - 60, exp = now + 540, iss = appId }));
        var jwt = unsigned + "." + B64(rsa.SignData(Encoding.ASCII.GetBytes(unsigned), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
        if (options.ContainsKey("dry-run"))
        {
            output.WriteLine($"jwt ok: 3 parts. Would post on {repo} @ {head[..8]} (PR {pr}):");
            if (carry is not null) output.WriteLine($"  the layer's own diff is unchanged; {carry[..8]}'s receipts are read and carried live");
            foreach (var post in posts) output.WriteLine($"  {post.Context} = success: {post.Description} -> {post.Url}");
            return 0;
        }

        HttpResponseMessage Send(HttpMethod method, string path, string credential, object? body = null)
        {
            using var request = new HttpRequestMessage(method, new Uri("https://api.github.com" + path));
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", credential);
            request.Headers.Accept.ParseAdd("application/vnd.github+json");
            request.Headers.Add("X-GitHub-Api-Version", "2022-11-28");
            request.Headers.UserAgent.ParseAdd("agent-bridge-receipts");
            if (body is not null) request.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
            return http.SendAsync(request).GetAwaiter().GetResult();
        }
        JsonElement Read(HttpMethod method, string path, string credential, int expected, object? body = null)
        {
            using var response = Send(method, path, credential, body);
            if ((int)response.StatusCode != expected) throw new Refusal($"GitHub request refused: HTTP {(int)response.StatusCode}; no automatic retry.");
            using var json = JsonDocument.Parse(response.Content.ReadAsStringAsync().GetAwaiter().GetResult());
            return json.RootElement.Clone();
        }
        var installation = Read(HttpMethod.Get, $"/repos/{repo}/installation", jwt, 200).GetProperty("id").GetInt64();
        var token = Read(HttpMethod.Post, $"/app/installations/{installation}/access_tokens", jwt, 201,
            new { repositories = new[] { repo.Split('/')[1] }, permissions = new { statuses = "write", pull_requests = "read", metadata = "read" } })
            .GetProperty("token").GetString();
        if (string.IsNullOrWhiteSpace(token)) throw new Refusal("Token mint response missing token; mint outcome unconfirmed.");
        var failed = false;
        try
        {
            var pull = Read(HttpMethod.Get, $"/repos/{repo}/pulls/{pr}", token, 200);
            if (pull.GetProperty("state").GetString() != "open" || pull.GetProperty("head").GetProperty("sha").GetString() != head)
                throw new Refusal("PR is closed or head changed; no receipt posted.");
            if (carry is not null)
            {
                if (pull.GetProperty("base").GetProperty("sha").GetString() != Need("new-base"))
                    throw new Refusal("The PR's base is not --new-base; nothing carried.");
                if (ReceiptCarry.CheckOldBase(git(options.GetValueOrDefault("git-dir") ?? "."),
                        Read(HttpMethod.Get, $"/repos/{repo}/commits/{Need("old-base")}/statuses?per_page=100", token, 200),
                        posters, Need("old-base"), carry, Need("new-base")) is { } baseWhy)
                    throw new Refusal($"nothing carried: {baseWhy}.");
                var plan = ReceiptCarry.Plan(Read(HttpMethod.Get, $"/repos/{repo}/commits/{carry}/statuses?per_page=100", token, 200),
                    Read(HttpMethod.Get, $"/repos/{repo}/commits/{head}/statuses?per_page=100", token, 200), posters, repo, pr, carry, head,
                    git(options.GetValueOrDefault("git-dir") ?? "."));
                posts = plan.Posts ?? throw new Refusal($"nothing carried: {plan.Refusal}.");
            }
            foreach (var post in posts)
            {
                using var response = Send(HttpMethod.Post, $"/repos/{repo}/statuses/{head}", token,
                    new { state = "success", context = post.Context, description = post.Description, target_url = post.Url });
                if ((int)response.StatusCode != 201)
                {
                    failed = true;
                    output.WriteLine($"{post.Context}: FAILED, HTTP {(int)response.StatusCode}; not retried.");
                }
                else output.WriteLine($"{post.Context}: posted on {head[..8]} (PR {pr})");
            }
        }
        finally
        {
            try
            {
                using var response = Send(HttpMethod.Delete, "/installation/token", token);
                if (response.StatusCode != System.Net.HttpStatusCode.NoContent)
                {
                    failed = true;
                    output.WriteLine($"token revocation FAILED, HTTP {(int)response.StatusCode}.");
                }
            }
            catch (Exception e) when (e is HttpRequestException or OperationCanceledException or IOException)
            {
                failed = true;
                output.WriteLine("token revocation unconfirmed; do not retry receipt effects.");
            }
        }
        return failed ? 1 : 0;
    }

    static string ReadKey(string path) => File.Exists(path) ? File.ReadAllText(path)
        : throw new Refusal("No App key found: the explicit pin must name an existing file; no fallback.");

    sealed class Refusal(string message) : Exception(message);
}
