using System.Security.Cryptography;
using System.Text.Json;

namespace AgentBridge.Quality;

static class ReadingArchiveInputCommand
{
    internal const string Usage = """
          reading-archive-input roster --expected FILE
          reading-archive-input copy --file PATH --name NAME [--file PATH --name NAME ...]
              Offline legacy expected-ID and byte-copy input hygiene only. No authenticated
              membership, full gate PASS, no-RDP acceptance or observer retirement.
              JSON: INPUT-ONLY on valid inputs; empty-roster/INCOMPLETE, bad-id/FAIL.
              Copy reports the first prior identical nonempty file; zero-byte files are ignored.
              Exit 0 = input primitives completed, 1 = invalid/unreadable input, 2 = incomplete/arguments.
        """;

    static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    [QualityCommand("reading-archive-input", Usage)]
    internal static int Run(IReadOnlyList<string> args, TextWriter output)
    {
        if (args is ["--help"] or ["-h"]) { output.WriteLine(Usage); return 0; }
        try
        {
            if (args is ["roster", "--expected", var path] && IsValue(path))
                return Roster(path, output);
            if (args.Count > 1 && args[0] == "copy")
            {
                var files = new List<(string Path, string Name)>();
                for (var i = 1; i < args.Count; i += 4)
                {
                    if (i + 3 >= args.Count || args[i] != "--file" || args[i + 2] != "--name" ||
                        !IsValue(args[i + 1]) || !IsValue(args[i + 3]))
                        return Write(output, new { Code = "bad-arguments", Verdict = "FAIL" }, 2);
                    files.Add((args[i + 1], args[i + 3]));
                }
                return Copies(files, output);
            }
            return Write(output, new { Code = "bad-arguments", Verdict = "FAIL" }, 2);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            // File APIs can include raw paths in their messages; only the closed code leaves here.
            return Write(output, new { Code = "input-error", Verdict = "FAIL" }, 1);
        }
    }

    static bool IsValue(string text) => text.Length > 0 && !text.StartsWith("--", StringComparison.Ordinal);
    static bool SafeCharacter(char c) => c is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9' or '.' or '_' or '-';
    static string SafeName(string name) => new(name.Take(64).Select(c => SafeCharacter(c) ? c : '?').ToArray());

    static int Roster(string path, TextWriter output)
    {
        var comparer = StringComparer.CurrentCultureIgnoreCase;
        var entries = File.ReadLines(path).Select(line => line.Trim())
            .Where(line => line.Length > 0 && !line.StartsWith('#'))
            .ToArray();
        var code = entries.Length == 0 ? "empty-roster"
            : entries.Any(id => id.Length > 64 || !id.All(SafeCharacter)) ? "bad-id" : "ok";
        var ids = entries.OrderBy(id => id, comparer).Distinct(comparer).ToArray();
        return Write(output, new
        {
            Code = code,
            Verdict = code == "empty-roster" ? "INCOMPLETE" : code == "bad-id" ? "FAIL" : "INPUT-ONLY",
            Ids = ids.Select(SafeName).ToArray()
        }, code == "empty-roster" ? 2 : code == "bad-id" ? 1 : 0);
    }

    static int Copies(List<(string Path, string Name)> files, TextWriter output)
    {
        var seen = new Dictionary<string, string>(StringComparer.Ordinal);
        var results = new List<object>();
        foreach (var (path, name) in files)
        {
            using var stream = File.OpenRead(path);
            string? prior = null;
            if (stream.Length > 0)
            {
                var hash = Convert.ToHexString(SHA256.HashData(stream));
                if (!seen.TryGetValue(hash, out prior)) seen.Add(hash, name);
            }
            results.Add(new { Name = SafeName(name), Copy = prior is not null, Of = prior is null ? null : SafeName(prior) });
        }
        return Write(output, new { Code = "ok", Verdict = "INPUT-ONLY", Files = results }, 0);
    }

    static int Write<T>(TextWriter output, T result, int exit)
    {
        output.WriteLine(JsonSerializer.Serialize(result, Json));
        return exit;
    }
}
