using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using static AgentBridge.Quality.PrResultReuseCommand;

namespace AgentBridge.Quality;

internal static class PrResultCi
{
    const string Repo = "danswett/agent-bridge", Producer = ".github/workflows/pr-result-attest.yml";
    internal static readonly string[] Names = ["plan", "product-complete", "quality-gate",
        .. from os in new[] { "ubuntu-latest", "windows-latest" } from shard in Enumerable.Range(1, CiPlan.ProductShards(os)) select $"product ({os}, {shard}/{CiPlan.ProductShards(os)})"];
    static string Text(JsonElement value, string name) => value.GetProperty(name).GetString() ?? "";
    static void Require(bool condition) { if (!condition) throw new InvalidDataException("CI result is not proved."); }
    static bool Hash(string value) => Regex.IsMatch(value, @"\A[0-9a-f]{40}\z", RegexOptions.CultureInvariant);
    internal static bool FirstPass(IReadOnlyList<ProductTrxCase> rows) => rows.Any(row => row.Outcome == "Passed")
        && rows.All(row => row.Outcome is "Passed" or "NotExecuted");
    static JsonElement Api(Func<string, string[], string> execute, string path)
    {
        using var json = JsonDocument.Parse(execute("gh", ["api", $"repos/{Repo}/{path}"]),
            new JsonDocumentOptions { AllowDuplicateProperties = false });
        return json.RootElement.Clone();
    }
    static JsonElement[] Complete(JsonElement root, string field)
    {
        var rows = root.GetProperty(field).EnumerateArray().ToArray();
        Require(rows.Length < 100 && root.GetProperty("total_count").GetInt32() == rows.Length);
        return rows;
    }
    static string Digest(Func<string, string[], string> execute, string sha)
    {
        var rows = execute("git", ["ls-tree", "-r", sha, "-z"]).Split('\0', StringSplitOptions.RemoveEmptyEntries);
        Require(rows.All(row => row.Contains('\t') && !Regex.IsMatch(row[(row.IndexOf('\t') + 1)..], @"[\x00-\x1f\x7f]")));
        var policy = rows.Where(row => Regex.IsMatch(row,
            @"\t(?:(?:\.github|quality|tools|build|\.config|tests/AgentBridge\.Quality\.Tests)/|src/AgentBridge\.Transport/ProfileFolders\.cs$|src/AgentBridge\.App\.Core/SelfTestShard\.cs$|.*(?:\.csproj|\.slnx?|\.props|\.targets|global\.json|nuget\.config)$)",
            RegexOptions.CultureInvariant)).ToArray();
        Require(policy.Length > 0);
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', policy))));
    }
    internal static PrResultReuseCommand.ResultRecord Collect(long runId, Func<string, string[], string> execute, long? pullRequest = null)
    {
        Require(runId > 0);
        var run = Api(execute, $"actions/runs/{runId}");
        var head = Text(run, "head_sha");
        Require(Hash(head) && run.GetProperty("id").GetInt64() == runId && Text(run, "event") == "pull_request"
            && Text(run, "path") == ".github/workflows/ci.yml" && run.GetProperty("run_attempt").GetInt32() == 1
            && Text(run, "status") == "completed" && Text(run, "conclusion") == "success"
            && Text(run.GetProperty("head_repository"), "full_name") == Repo);
        var number = pullRequest ?? run.GetProperty("pull_requests").EnumerateArray().Single().GetProperty("number").GetInt64();
        var pr = Api(execute, $"pulls/{number}");
        Require(number > 0 && pr.GetProperty("number").GetInt64() == number && !pr.GetProperty("draft").GetBoolean() && Text(pr.GetProperty("head"), "sha") == head
            && Text(pr.GetProperty("head").GetProperty("repo"), "full_name") == Repo
            && Text(pr.GetProperty("base").GetProperty("repo"), "full_name") == Repo && Text(pr.GetProperty("base"), "ref") == "main");
        var branch = Uri.EscapeDataString(Text(pr.GetProperty("head"), "ref"));
        Require(Text(Api(execute, $"git/ref/heads/{branch}").GetProperty("object"), "sha") == head);
        execute("git", ["fetch", "--no-tags", "--depth=1", "origin", head]);
        var tree = execute("git", ["rev-parse", $"{head}^{{tree}}"]).Trim();
        var digest = Digest(execute, "HEAD");
        Require(Hash(tree) && digest == Digest(execute, head));
        var jobs = Complete(Api(execute, $"actions/runs/{runId}/attempts/1/jobs?per_page=100"), "jobs");
        var checks = Names.Select(name =>
        {
            var job = jobs.Single(j => Text(j, "name") == name);
            Require(Text(job, "head_sha") == head && job.GetProperty("run_attempt").GetInt32() == 1
                && Text(job, "status") == "completed" && Text(job, "conclusion") == "success");
            if (name.StartsWith("product (", StringComparison.Ordinal))
                Require(job.GetProperty("steps").EnumerateArray().Single(s => Text(s, "name") == "Prove reusable head tests")
                    .GetProperty("conclusion").GetString() == "success");
            return new Check(name, head, runId, 1, "completed", "success");
        }).ToArray();
        var completed = DateTimeOffset.Parse(Text(run, "updated_at"), CultureInfo.InvariantCulture);
        return new(1, false, Repo, Repo, number, head, head, tree, digest, runId, 1, 1,
            "pull_request", "completed", "success", completed.ToString("O"), completed.AddHours(24).ToString("O"), checks);
    }
    internal static int Run(IReadOnlyList<string> args, TextWriter output,
        Func<string, string[], string>? execute = null, Func<string, string?>? env = null)
    {
        execute ??= Execute; env ??= Environment.GetEnvironmentVariable;
        var producing = args is ["--ci-produce", _];
        try
        {
            Require(env("GITHUB_REPOSITORY") == Repo);
            if (args is ["--ci-prove"])
            {
                var head = env("PR_HEAD") ?? "";
                Require(Hash(head) && env("WHOLE_SOLUTION") == "true" && string.IsNullOrEmpty(env("TEST_FILTER"))
                    && execute("git", ["rev-parse", "HEAD"]).Trim() == head);
                var rows = Directory.GetFiles("TestResults", "*.trx", SearchOption.AllDirectories)
                    .Select(Path.GetDirectoryName).Distinct().SelectMany(dir => ProductTrx.Read(dir!)).ToArray();
                Require(FirstPass(rows));
                return 0;
            }
            if (producing)
            {
                Require(env("GITHUB_EVENT_NAME") == "workflow_run" && env("GITHUB_WORKFLOW_REF") == $"{Repo}/{Producer}@refs/heads/main");
                var record = Collect(long.Parse(args[1], CultureInfo.InvariantCulture), execute);
                File.WriteAllText("result.json", JsonSerializer.Serialize(record));
                return 0;
            }
            Require(args is ["--ci-shadow"]);
            if (env("AB_CI_RESULT_REUSE") != "shadow" || env("AB_CI_RESULT_REUSE_KILL_SWITCH") != "clear")
            { output.WriteLine("""{"Result":"full-run","Reason":"disabled"}"""); return 0; }
            Require(env("GITHUB_EVENT_NAME") == "push" && env("GITHUB_REF") == "refs/heads/main");
            var sha = env("GITHUB_SHA") ?? "";
            Require(Hash(sha) && execute("git", ["rev-parse", "HEAD"]).Trim() == sha);
            var associated = Api(execute, $"commits/{sha}/pulls?per_page=100").EnumerateArray().ToArray();
            Require(associated.Length == 1);
            var merged = associated.Single();
            Require(merged.GetProperty("merged_at").ValueKind == JsonValueKind.String && Text(merged, "merge_commit_sha") == sha);
            var headSha = Text(merged.GetProperty("head"), "sha");
            Require(Hash(headSha));
            var run = Complete(Api(execute, $"actions/workflows/ci.yml/runs?event=pull_request&head_sha={headSha}&per_page=100"), "workflow_runs")
                .OrderByDescending(candidate => candidate.GetProperty("id").GetInt64()).First();
            var id = run.GetProperty("id").GetInt64();
            var observed = Collect(id, execute, merged.GetProperty("number").GetInt64());
            Require(observed.PullRequest == merged.GetProperty("number").GetInt64() && observed.Head == headSha);
            var artifact = Complete(Api(execute, $"actions/artifacts?name=pr-result-{id}&per_page=100"), "artifacts").Single();
            Require(!artifact.GetProperty("expired").GetBoolean());
            var producerId = artifact.GetProperty("workflow_run").GetProperty("id").GetInt64();
            var producer = Api(execute, $"actions/runs/{producerId}");
            var signer = Text(producer, "head_sha");
            Require(Hash(signer) && Text(producer, "path") == Producer && Text(producer, "event") == "workflow_run"
                && Text(producer, "head_branch") == "main" && Text(producer, "status") == "completed"
                && Text(producer, "conclusion") == "success" && producer.GetProperty("run_attempt").GetInt32() == 1);
            var directory = Path.Combine(Path.GetTempPath(), $"pr-result-{Guid.NewGuid():N}");
            Directory.CreateDirectory(directory);
            try
            {
                execute("gh", ["run", "download", producerId.ToString(CultureInfo.InvariantCulture), "--repo", Repo,
                    "--name", $"pr-result-{id}", "--dir", directory]);
                var file = Path.Combine(directory, "result.json");
                execute("gh", ["attestation", "verify", file, "--repo", Repo, "--signer-workflow", $"{Repo}/{Producer}",
                    "--source-ref", "refs/heads/main", "--signer-digest", signer, "--source-digest", signer, "--deny-self-hosted-runners"]);
                var recorded = JsonSerializer.Deserialize<ResultRecord>(File.ReadAllText(file), Json);
                Require(JsonSerializer.Serialize(recorded) == JsonSerializer.Serialize(observed));
                var context = new Context(Repo, observed.PullRequest, execute("git", ["rev-parse", "HEAD^{tree}"]).Trim(),
                    headSha, observed.Head, observed.WorkflowDigest, Names, DateTimeOffset.UtcNow.ToString("O"), "shadow", true, true);
                output.WriteLine(JsonSerializer.Serialize(new { Main = sha, observed.Head, observed.Tree, observed.RunId,
                    observed.WorkflowDigest, Decision = Evaluate(context, [observed with { AttestationVerified = true }]) }));
            }
            finally
            {
                foreach (var file in Directory.GetFiles(directory)) File.Delete(file);
                Directory.Delete(directory);
            }
            return 0;
        }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or JsonException or InvalidOperationException
            or KeyNotFoundException or FormatException or ArgumentException or System.Xml.XmlException or TimeoutException
            or System.ComponentModel.Win32Exception)
        {
            output.WriteLine("""{"Result":"full-run","Reason":"unproved-ci-evidence"}""");
            return producing || args is ["--ci-prove"] ? 2 : 0;
        }
    }

    static string Execute(string tool, string[] args)
    {
        var start = new ProcessStartInfo(tool) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var process = Process.Start(start) ?? throw new IOException("CI evidence command did not start.");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(60_000)) { process.Kill(true); throw new TimeoutException("CI evidence command timed out."); }
        Task.WaitAll(stdout, stderr);
        Require(process.ExitCode == 0);
        return stdout.Result;
    }
}
