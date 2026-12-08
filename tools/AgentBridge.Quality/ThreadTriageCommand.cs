using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AgentBridge.Quality;

static class ThreadTriageCommand
{
    internal const string Usage = """
          thread-triage --repo owner/name --pr N --head SHA --thread ID --role quality
                        --holder-session-id UUID --action addressed|not-defect|fix --body-file FILE [--apply]
              Quality publisher only; role/holder inputs are declarations, not authentication.
              Dry run by default. Replies then resolves addressed/non-defect threads; FIX stays
              unresolved and notifies the explicit current holder through generic host send.
              No arm/merge authority. Exit 2 refuses or reports partial/unconfirmed effects;
              exit 6 means notification queued, not delivered. Never retry effects blindly.

        """;
    const string Query = """
        query($owner:String!,$name:String!,$pr:Int!){
          repository(owner:$owner,name:$name){pullRequest(number:$pr){
            state headRefOid reviewThreads(first:100){
              pageInfo{hasNextPage} nodes{id isResolved}}}}}
        """;

    [QualityCommand("thread-triage", Usage)]
    static int Dispatch(IReadOnlyList<string> args, TextWriter output) =>
        Run(args, output, (q, v) => Graph(q, v), Send, path => File.ReadAllText(path, new UTF8Encoding(false, true)));

    internal static int Run(IReadOnlyList<string> args, TextWriter output,
        Func<string, IReadOnlyDictionary<string, object>, JsonDocument> graph,
        Func<string, string, int> send, Func<string, string> readBody)
    {
        var attempted = false;
        try
        {
            var options = new Dictionary<string, string>(StringComparer.Ordinal);
            for (var i = 0; i < args.Count; i++)
            {
                var key = args[i];
                if (key == "--apply")
                {
                    if (!options.TryAdd(key, "")) throw new Refusal("duplicate option");
                    continue;
                }
                if (key is not ("--repo" or "--pr" or "--head" or "--thread" or "--role" or "--holder-session-id" or "--action" or "--body-file") ||
                    ++i == args.Count || string.IsNullOrWhiteSpace(args[i]) || args[i].StartsWith("--", StringComparison.Ordinal) ||
                    !options.TryAdd(key, args[i])) throw new Refusal("invalid options");
            }
            string Need(string key) => options.GetValueOrDefault(key) ?? throw new Refusal("missing required option");
            var repo = Need("--repo"); var head = Need("--head"); var thread = Need("--thread");
            var holder = Need("--holder-session-id"); var action = Need("--action");
            if (Need("--role") != "quality") throw new Refusal("Quality publisher required; workers cannot post");
            if (repo.Length > 200 || !Matches(repo, @"\A[A-Za-z0-9_-][A-Za-z0-9_.-]*/[A-Za-z0-9_-][A-Za-z0-9_.-]*\z") ||
                !int.TryParse(Need("--pr"), NumberStyles.None, CultureInfo.InvariantCulture, out var pr) || pr <= 0 ||
                !Matches(head, @"\A[0-9a-f]{40}\z") || !Matches(thread, @"\A[A-Za-z0-9_=-]{1,200}\z") ||
                !Guid.TryParseExact(holder, "D", out var id) || id == Guid.Empty || id.ToString("D") != holder ||
                action is not ("addressed" or "not-defect" or "fix"))
                throw new Refusal("invalid repository, PR, head, thread, holder session or action");
            var body = readBody(Need("--body-file"));
            if (string.IsNullOrWhiteSpace(body) || body.Length > 50000 ||
                body.Any(c => char.IsControl(c) && c is not ('\r' or '\n' or '\t')))
                throw new Refusal("empty, oversized or invalid rationale");
            var pair = repo.Split('/');
            var variables = new Dictionary<string, object> { ["owner"] = pair[0], ["name"] = pair[1], ["pr"] = pr };
            void CheckHead()
            {
                using var doc = Checked(graph(Query, variables));
                var pull = doc.RootElement.GetProperty("data").GetProperty("repository").GetProperty("pullRequest");
                if (pull.ValueKind != JsonValueKind.Object || pull.GetProperty("state").GetString() != "OPEN" ||
                    pull.GetProperty("headRefOid").GetString() != head)
                    throw new Refusal("PR closed, missing or head moved");
                var threads = pull.GetProperty("reviewThreads");
                if (threads.GetProperty("pageInfo").GetProperty("hasNextPage").GetBoolean())
                    throw new Refusal("incomplete thread evidence; no effects allowed");
                var matches = threads.GetProperty("nodes").EnumerateArray()
                    .Where(t => t.GetProperty("id").GetString() == thread).ToArray();
                if (matches.Length != 1 || matches[0].GetProperty("isResolved").GetBoolean())
                    throw new Refusal("thread missing, ambiguous or already resolved");
            }
            CheckHead();
            var url = $"https://github.com/{repo}/pull/{pr}";
            var disposition = action == "fix" ? "FIX REQUEST" : action == "addressed" ? "ADDRESSED" : "NOT A DEFECT";
            var message = $"{disposition}: {url} at head {head}\nThread: {thread}\n{body}";
            if (!options.ContainsKey("--apply"))
            {
                output.WriteLine($"Dry run: {disposition} on {url} at {head}; no effects.");
                return 0;
            }
            attempted = true;
            using var reply = Checked(graph("""
                mutation($thread:ID!,$body:String!){
                  addPullRequestReviewThreadReply(input:{pullRequestReviewThreadId:$thread,body:$body}){
                    comment{url}}}
                """, new Dictionary<string, object> { ["thread"] = thread, ["body"] = message }));
            var replyUrl = reply.RootElement.GetProperty("data").GetProperty("addPullRequestReviewThreadReply")
                .GetProperty("comment").GetProperty("url").GetString() ?? "";
            if (!Regex.IsMatch(replyUrl, @"\A" + Regex.Escape(url) + @"#discussion_r[1-9][0-9]*\z",
                RegexOptions.CultureInvariant | RegexOptions.IgnoreCase))
                throw new Refusal("reply confirmation missing");
            output.WriteLine($"Reply confirmed: {replyUrl}");
            // A reply can race a push; do not resolve or notify against newly stale evidence.
            CheckHead();
            if (action == "fix")
            {
                var exit = send(holder, $"FIX REQUEST: {url} at head {head}\nThread: {thread}\nDetails: {replyUrl}");
                if (exit == 0) { output.WriteLine("FIX notification delivered; thread remains unresolved."); return 0; }
                if (exit == 6) { output.WriteLine("FIX notification queued, not delivered; do not resend."); return 6; }
                throw new Refusal("FIX notification refused or unconfirmed; thread remains unresolved");
            }
            using var resolution = Checked(graph("""
                mutation($thread:ID!){resolveReviewThread(input:{threadId:$thread}){thread{id isResolved}}}
                """, new Dictionary<string, object> { ["thread"] = thread }));
            var resolved = resolution.RootElement.GetProperty("data").GetProperty("resolveReviewThread").GetProperty("thread");
            if (resolved.GetProperty("id").GetString() != thread || !resolved.GetProperty("isResolved").GetBoolean())
                throw new Refusal("resolution not confirmed");
            output.WriteLine($"Resolution confirmed at head {head}.");
            return 0;
        }
        catch (Refusal e) { output.WriteLine($"thread-triage: {e.Message}. {Warning(attempted)}"); return 2; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or JsonException or
            InvalidOperationException or KeyNotFoundException or System.ComponentModel.Win32Exception)
        {
            output.WriteLine($"thread-triage: input, transport or response failure. {Warning(attempted)}");
            return 2;
        }
    }

    static string Warning(bool attempted) => attempted
        ? "Earlier effects may have succeeded. Do not retry; reconcile the pinned thread and host outcome."
        : "No effects attempted.";
    static bool Matches(string value, string pattern) => Regex.IsMatch(value, pattern, RegexOptions.CultureInvariant);
    sealed class Refusal(string message) : Exception(message);

    static JsonDocument Checked(JsonDocument doc)
    {
        if (doc.RootElement.TryGetProperty("errors", out var errors) && errors.GetArrayLength() != 0)
        {
            doc.Dispose();
            throw new Refusal("GitHub GraphQL errors");
        }
        return doc;
    }

    internal static JsonDocument Graph(string query, IReadOnlyDictionary<string, object> variables,
        Func<string, IReadOnlyList<string>, string, (int Exit, string Output)>? execute = null)
    {
        // Stdin avoids Windows' command-line limit and keeps rationale off the argument list.
        var result = (execute ?? Execute)("gh", ["api", "-X", "POST", "graphql", "--input", "-"],
            JsonSerializer.Serialize(new { query, variables }));
        if (result.Exit != 0) throw new Refusal("GitHub request failed");
        return JsonDocument.Parse(result.Output);
    }

    static int Send(string holder, string message) =>
        Execute("agent-bridge-host", ["send", "--session-id", holder, "--text-file", "-"], message).Exit;

    static (int Exit, string Output) Execute(string executable, IReadOnlyList<string> args, string input)
    {
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false)
        };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var process = Process.Start(start) ?? throw new Refusal("transport could not start");
        var stdout = process.StandardOutput.ReadToEndAsync(); var stderr = process.StandardError.ReadToEndAsync();
        process.StandardInput.Write(input); process.StandardInput.Close();
        process.WaitForExit(); Task.WhenAll(stdout, stderr).GetAwaiter().GetResult();
        return (process.ExitCode, stdout.Result);
    }
}
