using System.Diagnostics;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AgentBridge.Quality;

static class ResolveBotThreadsCommand
{
    internal const string Usage = """
          resolve-bot-threads --pr N [--repo owner/name] [--apply] [--rule-file FILE] [--parse-rule-only]
              Dry-run bot-only review threads; applying requires two successful distinct-family receipts.

        """;
    const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
    static readonly string[] Bots = ["copilot-pull-request-reviewer", "copilot", "chatgpt-codex-connector", "codex"];
    const string Query = """
        query($owner:String!,$name:String!,$pr:Int!,$after:String){
          repository(owner:$owner,name:$name){ pullRequest(number:$pr){
            headRefOid
            reviewThreads(first:50,after:$after){
              pageInfo{hasNextPage endCursor}
              nodes{ id isResolved path
                comments(first:100){ pageInfo{hasNextPage} nodes{ author{ login __typename } } } } } } } }
        """;
    [QualityCommand("resolve-bot-threads", Usage)]
    static int Dispatch(IReadOnlyList<string> args, TextWriter output) => Run(args, output, Gh);

    internal static int Run(IReadOnlyList<string> args, TextWriter output, Func<string[], string> gh)
    {
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["repo"] = "danswett/agent-bridge" };
        var apply = false; var parseOnly = false;
        for (var i = 0; i < args.Count; i++)
        {
            var option = args[i].TrimStart('-').Replace("-", "", StringComparison.Ordinal).ToLowerInvariant();
            if (option == "apply") { apply = true; continue; }
            if (option == "parseruleonly") { parseOnly = true; continue; }
            var key = option == "rulefile" ? "rule-file" : option;
            if (key is not ("pr" or "repo" or "rule-file") || ++i == args.Count)
                throw new ArgumentException("Unknown option or missing value.");
            values[key] = args[i];
        }
        if (!values.TryGetValue("pr", out var number) || !int.TryParse(number, out var pr))
            throw new ArgumentException("A numeric --pr is required.");
        var repo = values["repo"]; var pair = repo.Split('/', 2);
        if (pair.Length != 2) throw new ArgumentException("A repository must be owner/name.");
        var file = values.GetValueOrDefault("rule-file") ??
            Path.Combine(ChangedFiles.RepoRoot(AppContext.BaseDirectory), "quality", "merge-rule.yml");
        var rule = File.ReadAllText(file);
        string Section(string name) => Regex.Match(rule, $@"(?m)^{name}:[ \t]*\r?\n((?:[ \t]+[^\r\n]*\r?\n?|[ \t]*\r?\n)*)", Options).Groups[1].Value;
        var review = Section("independent_review");
        var posterMatch = Regex.Match(review, @"(?m)^[ \t]+posters:[ \t]*\[([^\]\r\n]*)\][ \t]*(#.*)?\r?$", Options);
        if (!posterMatch.Success) throw new ArgumentException("quality/merge-rule.yml has no independent_review.posters.");
        var posters = posterMatch.Groups[1].Value.Split(',').Select(s => s.Trim().Trim('"', '\'')).Where(s => s.Length > 0).ToArray();
        if (!Regex.IsMatch(review, @"(?m)^[ \t]+context:[ \t]*independent-review[ \t]*(#.*)?\r?$", Options))
            throw new ArgumentException("quality/merge-rule.yml has no independent_review.context of exactly independent-review.");
        if (!Regex.IsMatch(Section("copilot_waiver"), @"(?m)^[ \t]+second_review:[ \t]*independent-review-2[ \t]*(#.*)?\r?$", Options))
            throw new ArgumentException("quality/merge-rule.yml has no copilot_waiver.second_review of exactly independent-review-2.");
        if (parseOnly)
        {
            object? parsed = posters.Length switch { 0 => null, 1 => posters[0], _ => posters };
            output.WriteLine(JsonSerializer.Serialize(new { posters = parsed, second = "independent-review-2" },
                new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
            return 0;
        }
        ReadThreads(gh, pair, pr, repo, out var threads, out var head);
        using var statuses = JsonDocument.Parse(gh(["api", "--paginate", "--slurp", $"repos/{repo}/commits/{head}/statuses?per_page=100"]));
        JsonElement? Receipt(string context) => statuses.RootElement.EnumerateArray().SelectMany(page => page.EnumerateArray())
            .Where(s => Equal(Text(s, "context"), context) && s.GetProperty("creator") is { ValueKind: JsonValueKind.Object } creator &&
                posters.Contains(Text(creator, "login") is var login && login.EndsWith("[bot]", StringComparison.OrdinalIgnoreCase)
                    ? (creator.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String && Equal(type.GetString()!, "Bot") ? login[..^5] : "") : login, StringComparer.OrdinalIgnoreCase))
            .Select(s => (JsonElement?)s).FirstOrDefault();
        var first = Receipt("independent-review"); var second = Receipt("independent-review-2");
        var problems = new List<string>();
        bool Success(JsonElement? receipt) => receipt is { } r && Equal(Text(r, "state"), "success");
        if (!Success(first)) problems.Add($"no success independent-review receipt on {head}");
        if (!Success(second)) problems.Add($"no success independent-review-2 receipt on {head}");
        if (Success(first) && Success(second))
        {
            string[] Families(JsonElement receipt) => Regex.Matches(Text(receipt, "description"),
                @"(?<![a-z0-9])(claude|gpt|gemini|grok|mai|llama|mistral|qwen|deepseek)(?=[-\s.\d]|$)", Options)
                .Select(m => m.Groups[1].Value.ToLowerInvariant()).Distinct().ToArray();
            var a = Families(first!.Value); var b = Families(second!.Value);
            if (a.Length == 0 || b.Length == 0 || a.Intersect(b).Any())
                problems.Add("the two receipts must each name a model, from different families");
        }
        if (problems.Count > 0)
        {
            output.WriteLine($"Refusing to resolve threads on #{pr} ({head}): {string.Join("; ", problems)}.");
            return 1;
        }
        var mine = threads.Where(t => !t.GetProperty("isResolved").GetBoolean() &&
            !t.GetProperty("comments").GetProperty("pageInfo").GetProperty("hasNextPage").GetBoolean() &&
            t.GetProperty("comments").GetProperty("nodes").GetArrayLength() > 0 &&
            t.GetProperty("comments").GetProperty("nodes").EnumerateArray().All(c =>
                c.GetProperty("author") is { ValueKind: JsonValueKind.Object } author && Equal(Text(author, "__typename"), "Bot") &&
                Bots.Contains(Regex.Replace(Text(author, "login"), @"\[bot\]$", "", Options), StringComparer.OrdinalIgnoreCase))).ToArray();
        if (mine.Length == 0) { output.WriteLine($"#{pr} ({head}): no unresolved bot-only threads."); return 0; }
        foreach (var thread in mine)
        {
            var id = Text(thread, "id"); var label = $"{id} ({Text(thread, "path")})";
            if (apply)
            {
                using var result = Graph(gh, ["api", "graphql", "-f",
                    "query=mutation($id:ID!){ resolveReviewThread(input:{threadId:$id}){ thread{ id isResolved } } }", "-F", $"id={id}"]);
                output.WriteLine($"Resolved {label}");
            }
            else output.WriteLine($"Would resolve {label}");
        }
        if (!apply) output.WriteLine($"Dry run: {mine.Length} thread(s). Re-run with -Apply to resolve.");
        return 0;
    }

    static void ReadThreads(Func<string[], string> gh, string[] pair, int pr, string repo, out List<JsonElement> threads, out string head)
    {
        threads = []; head = ""; string? after = null;
        do
        {
            var args = new List<string> { "api", "graphql", "-f", $"query={Query}", "-F", $"owner={pair[0]}", "-F", $"name={pair[1]}", "-F", $"pr={pr}" };
            if (after is not null) args.AddRange(["-F", $"after={after}"]);
            using var doc = Graph(gh, args.ToArray());
            var pull = doc.RootElement.GetProperty("data").GetProperty("repository").GetProperty("pullRequest");
            if (pull.ValueKind == JsonValueKind.Null) throw new ArgumentException($"PR #{pr} not found in {repo}.");
            head = Text(pull, "headRefOid");
            var page = pull.GetProperty("reviewThreads");
            threads.AddRange(page.GetProperty("nodes").EnumerateArray().Select(t => t.Clone()));
            after = page.GetProperty("pageInfo").GetProperty("hasNextPage").GetBoolean() ? Text(page.GetProperty("pageInfo"), "endCursor") : null;
        } while (after is not null);
    }

    static JsonDocument Graph(Func<string[], string> gh, string[] args)
    {
        var doc = JsonDocument.Parse(gh(args));
        if (doc.RootElement.TryGetProperty("errors", out var errors) && errors.GetArrayLength() > 0)
        {
            doc.Dispose();
            throw new InvalidOperationException("GitHub's GraphQL API answered with errors.");
        }
        return doc;
    }
    static string Text(JsonElement element, string property) => element.GetProperty(property).GetString() ?? "";
    static bool Equal(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    // Inherit exactly the caller's gh login / process environment; mutations are never retried.
    static string Gh(string[] args)
    {
        var start = new ProcessStartInfo("gh") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Couldn't start gh.");
        var error = process.StandardError.ReadToEndAsync();
        var text = process.StandardOutput.ReadToEnd();
        process.WaitForExit(); _ = error.GetAwaiter().GetResult();
        if (process.ExitCode != 0) throw new InvalidOperationException($"gh failed ({process.ExitCode}); any attempted effect is unconfirmed. Do not retry blindly.");
        return text;
    }
}
