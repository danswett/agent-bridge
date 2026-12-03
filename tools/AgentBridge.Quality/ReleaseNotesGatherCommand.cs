using System.ComponentModel;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AgentBridge.Quality;

static class ReleaseNotesGatherCommand
{
    internal static int Run(string[] args, TextWriter output,
        Func<IReadOnlyList<string>, (int Exit, string Out, string Err)>? execute = null)
    {
        if (args is ["--help"] or ["-h"]) { output.WriteLine(ReleaseNotesRenderCommand.Usage); return 0; }
        try
        {
            var options = new Dictionary<string, string>(StringComparer.Ordinal);
            for (var i = 0; i < args.Length; i++)
            {
                var name = args[i];
                if (name is not ("--repository" or "--commit" or "--snapshot") ||
                    ++i == args.Length || string.IsNullOrWhiteSpace(args[i]) ||
                    args[i].StartsWith("--", StringComparison.Ordinal) || !options.TryAdd(name, args[i]))
                    throw new FormatException("Expected --repository, --commit and --snapshot, each once with a value.");
            }
            string Need(string name) => options.GetValueOrDefault(name) ??
                throw new FormatException("Gather requires --repository, --commit and --snapshot.");
            var repository = Need("--repository");
            var commit = Need("--commit");
            var snapshot = Path.GetFullPath(Need("--snapshot"));
            if (!Regex.IsMatch(repository, @"\A[a-zA-Z0-9_.-]+/[a-zA-Z0-9_.-]+\z",
                    RegexOptions.CultureInvariant) || repository.Split('/').Any(s => s is "." or "..") ||
                commit.Contains('\r') || commit.Contains('\n'))
                throw new FormatException("Repository must be OWNER/REPO and commit must be a single line.");

            string[]? Read(string source, params string[] arguments)
            {
                try
                {
                    var result = execute is null ? GhCli.RunProcess(arguments, null) : execute(arguments);
                    if (result.Exit != 0)
                    {
                        output.WriteLine($"release-notes gather: {source} unavailable (gh exit {result.Exit}).");
                        return null;
                    }
                    var lines = new List<string>();
                    using var reader = new StringReader(result.Out);
                    while (reader.ReadLine() is { } line)
                        if (line.Length > 0) lines.Add(line);
                    return [.. lines];
                }
                catch (Exception e) when (IsExpectedReadFailure(e))
                {
                    output.WriteLine($"release-notes gather: {source} unavailable (cannot complete gh read).");
                    return null;
                }
            }
            var latestTag = Read("latest tag", "release", "list", "-R", repository, "-L", "1",
                "--exclude-drafts", "--json", "tagName", "--jq", ".[0].tagName")?.FirstOrDefault();
            var compareSubjects = latestTag is null ? null : Read("compare", "api",
                $"repos/{repository}/compare/{latestTag}...{commit}", "--jq",
                ".commits[].commit.message | split(\"\\n\")[0]");
            var commitSubject = compareSubjects is { Length: > 0 } ? null : Read("commit", "api",
                $"repos/{repository}/commits/{commit}", "--jq",
                ".commit.message | split(\"\\n\")[0]")?.FirstOrDefault();
            Directory.CreateDirectory(Path.GetDirectoryName(snapshot)!);
            File.WriteAllText(snapshot, JsonSerializer.Serialize(new { latestTag, compareSubjects, commitSubject }),
                new UTF8Encoding(false, true));
            output.WriteLine("release-notes gather: wrote snapshot; render reports any degraded fallback.");
            return 0;
        }
        catch (FormatException e)
        {
            output.WriteLine($"release-notes gather: {e.Message}");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            output.WriteLine("release-notes gather: Cannot write snapshot; check path and access.");
        }
        return 2;
    }

    static bool IsExpectedReadFailure(Exception error) =>
        error is AggregateException aggregate
            ? aggregate.Flatten().InnerExceptions is { Count: > 0 } errors && errors.All(IsExpectedReadFailure)
            : error is Win32Exception or IOException or InvalidOperationException or TimeoutException;
}
