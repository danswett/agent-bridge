using System.Text;
using System.Text.RegularExpressions;

namespace AgentBridge.Host.Delivery.Launch;

internal static partial class LaunchExitDiagnostics
{
    public const int MaxLines = 20, MaxBytes = 4096;

    public static string[] PrivateWords(StartSpec spec)
    {
        var credentials = (spec.Environment?.Where(e => Sensitive().IsMatch(e.Key)).Select(e => e.Value ?? "") ?? [])
            .Concat(Environment.GetEnvironmentVariables().Cast<System.Collections.DictionaryEntry>()
            .Where(e => Sensitive().IsMatch((string)e.Key)).Select(e => (string?)e.Value ?? ""));
        return [.. credentials.Concat(spec.Arguments.Concat(credentials).SelectMany(value => Words().Matches(value).Select(m => m.Value)))
            .Where(value => value.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase)];
    }

    public static string? Describe((int? Code, string Output) exit, string[] privateWords)
    {
        if (exit is { Code: null, Output.Length: 0 }) { return null; }
        var output = PrivateKey().Replace(Controls().Replace(exit.Output, ""), "[redacted]");
        output = OrphanPrivateKeyEnd().Replace(output, "[redacted]");
        output = UrlCredentials().Replace(output, "$1[redacted]@");
        foreach (var value in privateWords.Where(value => value.Any(c => !char.IsLetterOrDigit(c))).OrderByDescending(value => value.Length))
        { output = output.Replace(value, "[redacted]", StringComparison.OrdinalIgnoreCase); }
        var continuing = false;
        var lines = output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).Select(line =>
        {
            // A token can wrap onto several rows; ordinary spaced error text ends that context.
            var sensitive = Sensitive().IsMatch(line);
            var redact = sensitive || (continuing && Continuation().IsMatch(line));
            continuing = (redact && !sensitive) || WrappedCredential().IsMatch(line);
            return redact ? "[redacted]" : Words().Replace(line, m => privateWords.Any(word =>
                word.Contains(m.Value, StringComparison.OrdinalIgnoreCase)) ? "[redacted]" : m.Value);
        }).TakeLast(MaxLines);
        output = string.Join('\n', lines);
        // Cut only complete UTF-8 scalars, keeping the final error rather than a banner.
        var runes = output.EnumerateRunes().ToArray();
        var bytes = 0;
        var first = runes.Length;
        while (first > 0 && bytes + runes[first - 1].Utf8SequenceLength <= MaxBytes) { bytes += runes[--first].Utf8SequenceLength; }
        output = string.Concat(runes.Skip(first).Select(r => r.ToString()));
        return $"exit code {exit.Code?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "unavailable"}; console stdout/stderr:\n{output}";
    }

    [GeneratedRegex(@"[^\W_]+", RegexOptions.CultureInvariant)]
    private static partial Regex Words();
    [GeneratedRegex(@"-----BEGIN [A-Z ]*PRIVATE KEY-----[\s\S]*?(?:-----END [A-Z ]*PRIVATE KEY-----|$)")]
    private static partial Regex PrivateKey();
    [GeneratedRegex(@"\A[\s\S]*?-----END [A-Z ]*PRIVATE KEY-----")]
    private static partial Regex OrphanPrivateKeyEnd();
    [GeneratedRegex(@"^\s*\S+\s*$", RegexOptions.CultureInvariant)]
    private static partial Regex Continuation();
    [GeneratedRegex(@"bearer\s*$|gh[pousr]_|github_pat_|sk-", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex WrappedCredential();
    [GeneratedRegex(@"(?<![\w+.-])([a-z](?:[\r\n]*[a-z0-9+.-]){0,31}[\r\n]*:[\r\n]*/[\r\n]*/)(?:[^\s/?#]|[\r\n])*@", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex UrlCredentials();
    [GeneratedRegex(@"token|secret|password|passwd|authorization|credential|api.?key|private.?key|connection.?string|bearer|gh[pousr]_|github_pat_|sk-|[A-Za-z0-9+/=_-]{48,}", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Sensitive();
    [GeneratedRegex(@"\x1b\[[0-?]*[ -/]*[@-~]|[\x00-\x08\x0b\x0c\x0e-\x1f\x7f-\x9f]")]
    private static partial Regex Controls();
}
