using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;

namespace AgentBridge.Quality;

/// <summary>
/// Main's open flaky issues, read once by the plan job and handed to the Linux product shards, which
/// have no token, so a test that fails there is retried once only when every failed test is a known
/// flake (quality/README.md §5). Each issue is cut down to the dotted words of its title and body: a
/// test name is dotted and made of word characters, '+' and '.', and everything dropped is a character
/// the matcher only ever reads as a boundary, so a name matches the list exactly where
/// rerun-known-flakes would match the whole issue.
/// </summary>
static class KnownFlakes
{
    const string Usage = """
          known-flakes [--repository OWNER/REPO]
              List main's trusted open flaky issues as the plan job's known-flakes
              output, for the known-flake retry on the Linux product shards.
        """;
    public const string Variable = "AB_KNOWN_FLAKES";
    public const int MaxRetried = 5;
    const int Limit = 1000;
    // Under Linux's 128 KiB limit on one environment string, which the shard step's env is.
    const int MaxEncoded = 100_000;
    const int MaxDecoded = 4 << 20;
    static readonly Regex Boundary = new(@"[^\w+.:/-]+", RegexOptions.CultureInvariant);
    static readonly Regex Line = new(@"\A(?<n>[1-9][0-9]{0,9})\t(?<words>[^\t]*)\z", RegexOptions.CultureInvariant);

    [QualityCommand("known-flakes", Usage)]
    static int Dispatch(IReadOnlyList<string> args, TextWriter output) =>
        Run(args, output, RerunKnownFlakesCommand.ExecuteGh, Environment.GetEnvironmentVariable);

    internal static int Run(IReadOnlyList<string> args, TextWriter output, Func<IReadOnlyList<string>, string> gh, Func<string, string?> env)
    {
        if (args is ["--help"] or ["-h"]) { output.WriteLine(Usage); return 0; }
        try
        {
            var repository = args switch { [] => env("GITHUB_REPOSITORY") ?? "", ["--repository", var value] => value,
                _ => throw new ArgumentException("Expected only --repository OWNER/REPO.") };
            if (!Regex.IsMatch(repository, @"\A[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+\z"))
                throw new ArgumentException("Give --repository OWNER/REPO (or GITHUB_REPOSITORY).");
            var destination = env("GITHUB_OUTPUT");
            if (string.IsNullOrEmpty(destination)) throw new ArgumentException("GITHUB_OUTPUT is required.");
            var issues = OpenIssue.Parse(gh(["issue", "list", "--repo", repository, "--label", FlakeReport.FlakyLabel, "--state", "open",
                "--limit", Limit.ToString(CultureInfo.InvariantCulture), "--json", "number,title,body,author"]));
            if (issues.Count >= Limit) throw new InvalidDataException($"{issues.Count} open flaky issues: the list could be cut short.");
            var trusted = issues.Where(i => RerunKnownFlakesCommand.Trusted(i.Author)).ToArray();
            var encoded = Encode(trusted);
            if (encoded.Length > MaxEncoded) throw new InvalidDataException($"The list is {encoded.Length} characters, over {MaxEncoded}.");
            File.AppendAllText(destination, $"known-flakes={encoded}\n");
            output.WriteLine($"Listed {trusted.Length} trusted open flaky issue(s) of {issues.Count} for the known-flake retry ({encoded.Length} characters).");
            return 0;
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or System.Text.Json.JsonException or IOException or
            UnauthorizedAccessException or InvalidDataException or System.ComponentModel.Win32Exception)
        { output.WriteLine($"known-flakes: {e.Message} No known-flake retry on this run."); return 1; }
    }

    internal static string Encode(IEnumerable<OpenIssue> issues)
    {
        var text = string.Join("\n", issues.Select(i => i.Number.ToString(CultureInfo.InvariantCulture) + "\t" +
            string.Join(" ", Boundary.Split(i.Title + "\n" + i.Body).Where(w => w.Contains('.')).Distinct(StringComparer.Ordinal))));
        using var buffer = new MemoryStream();
        using (var zip = new GZipStream(buffer, CompressionLevel.SmallestSize))
            zip.Write(Encoding.UTF8.GetBytes(text));
        return Convert.ToBase64String(buffer.ToArray());
    }

    /// <summary>The list's issues, in the order gh gave them; any malformed part throws InvalidDataException.</summary>
    internal static IReadOnlyList<(int Number, string Words)> Decode(string encoded)
    {
        byte[] bytes;
        try { bytes = Convert.FromBase64String(encoded); }
        catch (FormatException) { throw new InvalidDataException("The known-flake list is not base64."); }
        using var zip = new GZipStream(new MemoryStream(bytes), CompressionMode.Decompress);
        using var text = new MemoryStream();
        var chunk = new byte[81920];
        for (int read; (read = zip.Read(chunk)) > 0;)
        {
            if (text.Length + read > MaxDecoded) throw new InvalidDataException("The known-flake list is too large.");
            text.Write(chunk, 0, read);
        }
        var lines = Encoding.UTF8.GetString(text.ToArray()).Split('\n');
        return lines is [""] ? [] : lines.Select(line => Line.Match(line) is { Success: true } m
            ? (int.Parse(m.Groups["n"].Value, CultureInfo.InvariantCulture), m.Groups["words"].Value)
            : throw new InvalidDataException("The known-flake list has a malformed line.")).ToArray();
    }

    /// <summary>The first listed issue naming the test as rerun-known-flakes would, or null.</summary>
    internal static int? Find(string test, IReadOnlyList<(int Number, string Words)> issues) =>
        issues.Where(i => RerunKnownFlakesCommand.Names(test, i.Words)).Select(i => (int?)i.Number).FirstOrDefault();
}
