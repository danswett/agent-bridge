using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AgentBridge.Quality;

// Whether an agent may end a session it started, as far as GitHub is concerned (#2741). The host's fleet.end gate refuses
// person-started sessions and unpushed work but makes no GitHub call (docs/host-launch.md, Stopping), so the open pull
// request part is the caller's: it runs this first and does not end the session unless it exits 0.
static class EndCheckCommand
{
    const string Usage = """
          end-check --repository OWNER/REPO --folder PATH
              Before an agent ends a session an agent started (#2741): reads the folder's branch
              and its upstream branch name with git, then asks GitHub in one GraphQL read for open
              pull requests whose head branch has either name, from any fork. Exit 0 when there are
              none (a detached HEAD owns no branch); exit 1 when one is open or git or GitHub
              cannot answer, so the session is not ended; exit 2/HOLD on invalid arguments.

        """;

    const string Query = """
        query($owner: String!, $name: String!, $local: String!, $upstream: String!) {
          repository(owner: $owner, name: $name) {
            local: pullRequests(states: OPEN, headRefName: $local, first: 20) { totalCount nodes { number } }
            upstream: pullRequests(states: OPEN, headRefName: $upstream, first: 20) { totalCount nodes { number } }
          }
        }
        """;

    static readonly TimeSpan GitBound = TimeSpan.FromSeconds(10);

    [QualityCommand("end-check", Usage)]
    static int Dispatch(IReadOnlyList<string> args, TextWriter output) => Run(args, output, GhCli.Instance);

    // inherited: variables added to the git child's environment, so a test can prove the GIT_* scrub without setting its own.
    internal static int Run(IReadOnlyList<string> args, TextWriter output, IGitHub github, IReadOnlyDictionary<string, string>? inherited = null)
    {
        string repository, folder;
        try { (repository, folder) = Parse(args); }
        catch (ArgumentException e) { return Write(output, 2, "HOLD", e.Message, []); }

        (string Local, string? Upstream)? branch;
        try { branch = Branch(folder, inherited); }
        catch (Exception e) when (e is InvalidOperationException or Win32Exception or IOException)
        { return Write(output, 1, "refused", $"git cannot read the folder's branch: {e.Message}", []); }
        if (branch is not { } names)
            return Write(output, 0, "allowed", "Detached HEAD: no branch, so no pull request owns this folder.", []);

        try
        {
            var slug = repository.Split('/');
            using var answer = github.GraphQL(Query, new Dictionary<string, object>
            {
                ["owner"] = slug[0], ["name"] = slug[1], ["local"] = names.Local, ["upstream"] = names.Upstream ?? names.Local,
            });
            var found = answer.RootElement.GetProperty("data").GetProperty("repository");
            var open = 0;
            var numbers = new SortedSet<int>();
            foreach (var side in new[] { "local", "upstream" })
            {
                var list = found.GetProperty(side);
                open += list.GetProperty("totalCount").GetInt32();
                foreach (var node in list.GetProperty("nodes").EnumerateArray()) numbers.Add(node.GetProperty("number").GetInt32());
            }
            return open == 0
                ? Write(output, 0, "allowed", "No open pull request has this folder's branch as its head.", [])
                : Write(output, 1, "refused", "An open pull request has this folder's branch as its head.", [.. numbers]);
        }
        catch (Exception e) when (e is InvalidOperationException or JsonException or KeyNotFoundException or FormatException or Win32Exception or IOException)
        { return Write(output, 1, "refused", $"GitHub cannot say whether a pull request is open: {e.Message}", []); }
    }

    static (string Repository, string Folder) Parse(IReadOnlyList<string> args)
    {
        const string expected = "Expected end-check --repository OWNER/REPO --folder PATH.";
        var options = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i < args.Count; i += 2)
        {
            if (args[i] is not ("--repository" or "--folder") || i + 1 >= args.Count ||
                string.IsNullOrWhiteSpace(args[i + 1]) || args[i + 1].StartsWith("--", StringComparison.Ordinal) ||
                !options.TryAdd(args[i], args[i + 1]))
                throw new ArgumentException(expected);
        }
        if (options.Count != 2) throw new ArgumentException(expected);
        if (!Regex.IsMatch(options["--repository"], @"\A[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+\z", RegexOptions.CultureInvariant))
            throw new ArgumentException("Repository must be OWNER/REPO.");
        return (options["--repository"], options["--folder"]);
    }

    // null for a detached HEAD. The upstream is the branch's name on its remote, which is the name a pull request's head carries.
    static (string Local, string? Upstream)? Branch(string folder, IReadOnlyDictionary<string, string>? inherited)
    {
        var head = Git(folder, inherited, "rev-parse", "--symbolic-full-name", "HEAD");
        if (head == "HEAD") return null;
        if (!head.StartsWith("refs/heads/", StringComparison.Ordinal)) throw new InvalidOperationException($"HEAD is {head}.");
        var upstream = Git(folder, inherited, "for-each-ref", "--format=%(upstream:remoteref)", head);
        return (head["refs/heads/".Length..],
            upstream.StartsWith("refs/heads/", StringComparison.Ordinal) ? upstream["refs/heads/".Length..] : null);
    }

    static string Git(string folder, IReadOnlyDictionary<string, string>? inherited, params string[] args)
    {
        if (!Directory.Exists(folder)) throw new InvalidOperationException($"{folder} is not a folder.");
        var info = new ProcessStartInfo("git")
        {
            RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true,
            // Ref names are UTF-8 bytes; the console code page would garble a non-ASCII branch and miss its pull request.
            StandardOutputEncoding = System.Text.Encoding.UTF8, StandardErrorEncoding = System.Text.Encoding.UTF8,
        };
        foreach (var (name, value) in inherited ?? new Dictionary<string, string>()) info.Environment[name] = value;
        // The folder names the repository: an inherited GIT_DIR or GIT_WORK_TREE would point git at another one.
        foreach (var name in info.Environment.Keys.Where(k => k.StartsWith("GIT_", StringComparison.OrdinalIgnoreCase)).ToList())
            info.Environment.Remove(name);
        info.Environment["GIT_OPTIONAL_LOCKS"] = "0";
        info.Environment["GIT_TERMINAL_PROMPT"] = "0";
        foreach (var a in (string[])["-C", folder, "-c", "core.fsmonitor=false", .. args]) info.ArgumentList.Add(a);
        using var git = Process.Start(info) ?? throw new InvalidOperationException("git did not start.");
        var output = git.StandardOutput.ReadToEndAsync();
        var error = git.StandardError.ReadToEndAsync();
        // Exit and both pipes under the one bound: a descendant that keeps a pipe open must not hold the caller past it.
        bool done;
        try { done = Task.WhenAll(output, error, git.WaitForExitAsync()).Wait(GitBound); }
        catch (AggregateException) { done = false; }
        if (!done)
        {
            try { git.Kill(entireProcessTree: true); } catch (InvalidOperationException) { /* already gone */ }
            throw new InvalidOperationException("git did not answer in time.");
        }
        // Only git's line ending: a branch name may end in other whitespace, and a trimmed name would miss its pull request.
        return git.ExitCode == 0 ? output.Result.TrimEnd('\r', '\n') : throw new InvalidOperationException(error.Result.Trim());
    }

    static int Write(TextWriter output, int code, string end, string reason, int[] pullRequests)
    {
        output.WriteLine(JsonSerializer.Serialize(new { End = end, Reason = reason, PullRequests = pullRequests }));
        return code;
    }
}
