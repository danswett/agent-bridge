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
        var output = string.Join('\n', Controls().Replace(exit.Output, "").Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries));
        output = PrivateKey.Replace(output, "[redacted]");
        output = OrphanPrivateKeyEnd.Replace(output, "[redacted]");
        output = UrlCredentials().Replace(output, "$1[redacted]@");
        foreach (var value in privateWords.Where(value => value.Any(c => !char.IsLetterOrDigit(c))).OrderByDescending(value => value.Length))
        { output = Regex.Replace(output, Wrapped(value), "[redacted]", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant); }
        output = SensitiveRows.Replace(output, "[redacted]");
        output = Words().Replace(output, m => privateWords.Any(word =>
            word.Contains(m.Value, StringComparison.OrdinalIgnoreCase)) ? "[redacted]" : m.Value);
        output = string.Join('\n', output.Split('\n').TakeLast(MaxLines));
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
    static string Wrapped(string value) => string.Join(@"\n*", value.Select(c => c == ' ' ? @"[ \n]*" : Regex.Escape(c.ToString())));
    static readonly string KeyEnd = Wrapped("-----END ") + @"[A-Z \n]*" + Wrapped("PRIVATE KEY-----");
    static readonly Regex PrivateKey = new(Wrapped("-----BEGIN ") + @"[A-Z \n]*" + Wrapped("PRIVATE KEY-----") + @"[\s\S]*?(?:" + KeyEnd + "|$)");
    static readonly Regex OrphanPrivateKeyEnd = new(@"\A[\s\S]*?" + KeyEnd);
    // A sensitive row owns all following token-only rows; ordinary spaced error text ends it.
    static readonly Regex SensitiveRows = new(@"^[^\n]*(?:" + Sensitive() + @")[^\n]*(?:\n[ \t]*\S+[ \t]*(?=\n|$))*",
        RegexOptions.Multiline | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    [GeneratedRegex(@"(?<![\w+.-])([a-z](?:[\r\n]*[a-z0-9+.-]){0,31}[\r\n]*:[\r\n]*/[\r\n]*/)(?:[^\s/?#]|[\r\n])*@", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex UrlCredentials();
    [GeneratedRegex(@"token|secret|password|passwd|authorization|credential|api.?key|private.?key|connection.?string|bearer|gh[pousr]_|github_pat_|sk-|[A-Za-z0-9+/=_-]{48,}", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Sensitive();
    [GeneratedRegex(@"\x1b\[[0-?]*[ -/]*[@-~]|[\x00-\x08\x0b\x0c\x0e-\x1f\x7f-\x9f]")]
    private static partial Regex Controls();
}
