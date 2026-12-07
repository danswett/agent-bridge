using System.Text;
using System.Text.RegularExpressions;

namespace AgentBridge.Host.Delivery.Launch;

internal static partial class LaunchExitDiagnostics
{
    public const int MaxLines = 20, MaxBytes = 4096;

    public static (string[] Words, string[] Values) PrivateOutput(StartSpec spec)
    {
        var credentials = (spec.Environment?.Where(e => Sensitive.IsMatch(e.Key)).Select(e => e.Value ?? "") ?? [])
            .Concat(Environment.GetEnvironmentVariables().Cast<System.Collections.DictionaryEntry>()
            .Where(e => Sensitive.IsMatch((string)e.Key)).Select(e => (string?)e.Value ?? ""))
            .Concat(ArgumentCredentials(spec.Arguments))
            // A value styled with escapes ("\e[31m...") is echoed as the console renders it, without them.
            .SelectMany(value => Controls().Replace(value, "") is var shown && shown != value ? new[] { value, shown } : [value]);
        return ([.. spec.Arguments.SelectMany(value => Words.Matches(value).Select(m => m.Value))], [.. credentials.Where(value => value.Any(c => !char.IsControl(c))).Distinct(StringComparer.OrdinalIgnoreCase)]);
    }

    // Reduced to words, a punctuation-only value such as -c ...env.API_KEY="!@#$%^&*" vanished and an
    // unlabeled echo of it was published. Only values named as credentials are kept whole, so
    // ordinary punctuation flags (-, --, .) never mask output.
    static IEnumerable<string> ArgumentCredentials(IReadOnlyList<string> arguments)
    {
        for (var i = 0; i < arguments.Count; i++)
        {
            var argument = arguments[i];
            // Every key = value is read: --config=...API_KEY="...", and each entry of an inline table
            // (env={API_KEY="...", TOKEN='...'}). Strings are skipped whole and a # comment ends the argument.
            for (int at = 0, key = 0; at < argument.Length; at++)
            {
                if (argument[at] == '#' && (at == key || char.IsWhiteSpace(argument[at - 1]))) { break; }
                if (argument[at] is '{' or ',' or '}') { key = at + 1; continue; }
                if (argument[at] != '=') { continue; }
                var (values, end) = Scalar(argument, at + 1, CredentialName(argument[key..at]), key > 0 && argument[key - 1] is '{' or ',');
                foreach (var value in values) { yield return value; }
                (key, at) = (end, end - 1);
            }
            if (!argument.Contains('=') && argument.StartsWith('-') && CredentialName(argument) && i + 1 < arguments.Count) { yield return arguments[++i]; }
        }
    }

    // The value at start ends at its closing quote, not at a table delimiter or comment; only a
    // credential's is returned. A TOML basic string ("...") is echoed decoded: "?\\%~" is ?\%~.
    static (List<string> Values, int End) Scalar(string argument, int start, bool credential, bool table)
    {
        while (start < argument.Length && argument[start] is ' ' or '\t') { start++; }
        var rest = argument[start..];
        var quote = rest.StartsWith("\"\"\"", StringComparison.Ordinal) || rest.StartsWith("'''", StringComparison.Ordinal) ? 3
            : rest.Length > 0 && rest[0] is '"' or '\'' ? 1 : 0;
        if (quote == 0)
        {
            var end = table && argument.IndexOfAny([',', '}'], start) is >= 0 and var stop ? stop : argument.Length;
            return credential ? ([argument[start..end].Trim()], end) : ([], start);
        }
        var close = rest[0] == '\'' ? rest.IndexOf(rest[..quote], quote, StringComparison.Ordinal) : BasicEnd(rest, quote);
        if (close < 0) { return (credential ? [rest.Trim(), rest[quote..]] : [], argument.Length); }
        var value = rest[quote..close];
        List<string> values = !credential ? [] : rest[0] == '"' ? [value, TomlEscape().Replace(value, Decoded)] : [value];
        // A raw flag value that only starts like a string (--password=""(){}) is echoed whole.
        if (credential && !table && rest[(close + quote)..].TrimStart() is [not '#', ..]) { values.Add(rest.Trim()); }
        return (values, start + close + quote);
        static int BasicEnd(string text, int quote)
        {
            for (var j = quote; j < text.Length; j++)
            {
                if (text[j] == '\\') { j++; }
                else if (string.CompareOrdinal(text, j, text, 0, quote) == 0) { return j; }
            }
            return -1;
        }
        static string Decoded(Match m) => m.Groups[3].Success
            ? m.Groups[3].Value switch { "b" => "\b", "t" => "\t", "n" => "\n", "f" => "\f", "r" => "\r", "e" => "\u001b", var c => c }
            : !m.Groups[1].Success && !m.Groups[2].Success ? ""
            : int.Parse(m.Groups[1].Value + m.Groups[2].Value, System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture) is var code
              && Rune.IsValid(code) ? char.ConvertFromUtf32(code) : m.Value;
    }

    // \ at a line end in a """ string joins the next non-blank text.
    [GeneratedRegex(@"\\(?:[ \t]*\r?\n\s*|u([0-9A-Fa-f]{4})|U([0-9A-Fa-f]{8})|(.))")]
    private static partial Regex TomlEscape();

    // Exact suffixes (API_KEY, --access-key), as FeedbackRedactor names them: max_tokens is not a credential.
    static bool CredentialName(string name) =>
        new string([.. name.Where(char.IsLetterOrDigit)]).ToLowerInvariant() is var n && CredentialNames.Any(c => n.EndsWith(c, StringComparison.Ordinal));
    static readonly string[] CredentialNames = ["password", "passwd", "pwd", "secret", "token", "apikey", "accesskey", "authorization", "privatekey", "credential", "credentials", "connectionstring"];

    public static string? Describe((int? Code, string Output) exit, (string[] Words, string[] Values) privateOutput)
    {
        if (exit is { Code: null, Output.Length: 0 }) { return null; }
        var output = string.Join('\n', Controls().Replace(exit.Output, "").Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries));
        // Every redaction is a range of this one text, replaced together: replacing any first split a
        // known credential (a token row, URL userinfo or key block inside it) and its prefix was
        // published. Each detector reads a copy with earlier ranges blanked, as it once read them replaced.
        var ranges = new List<(int Start, int End)>();
        var detect = output.ToCharArray();
        void Find(Regex pattern, string part = "0")
        {
            foreach (var found in pattern.Matches(new string(detect)).Select(m => m.Groups[part]).Where(g => g.Length > 0).ToList())
            {
                ranges.Add((found.Index, found.Index + found.Length));
                for (var i = found.Index; i < found.Index + found.Length; i++) { if (detect[i] is not ('\n' or '\u2028' or '\u2029')) { detect[i] = '\0'; } }
            }
        }
        Find(PrivateKey); Find(OrphanPrivateKeyEnd); Find(UrlCredentials(), "info");
        ranges.AddRange(privateOutput.Values.SelectMany(value => Regex.Matches(output, Wrapped(value), Ignore))
            .Where(m => m.Length > 0).Select(m => (m.Index, m.Index + m.Length)));
        Find(SensitiveRows);
        output = RedactUnion(output, ranges);
        foreach (var value in privateOutput.Words.Where(word => word.Length >= 3).OrderByDescending(value => value.Length))
        { output = Regex.Replace(output, Wrapped(value), "[redacted]", Ignore); }
        output = Words.Replace(output, m => privateOutput.Words.Concat(privateOutput.Values).Any(word =>
            word.Contains(m.Value, StringComparison.OrdinalIgnoreCase)) ? "[redacted]" : m.Value);
        output = output.Replace("\u2028", "", StringComparison.Ordinal).Replace('\u2029', '\n');
        output = string.Join('\n', output.Split('\n').TakeLast(MaxLines));
        // Cut only complete UTF-8 scalars, keeping the final error rather than a banner.
        var runes = output.EnumerateRunes().ToArray();
        int bytes = 0, first = runes.Length;
        while (first > 0 && bytes + runes[first - 1].Utf8SequenceLength <= MaxBytes) { bytes += runes[--first].Utf8SequenceLength; }
        output = string.Concat(runes.Skip(first).Select(r => r.ToString()));
        return $"exit code {exit.Code?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "unavailable"}; console stdout/stderr:\n{output}";
    }

    static string RedactUnion(string text, IEnumerable<(int Start, int End)> ranges)
    {
        var builder = new StringBuilder();
        int at = 0, open = -1;
        foreach (var (start, end) in ranges.OrderBy(range => range.Start))
        {
            if (open >= 0 && start <= at) { at = Math.Max(at, end); continue; }
            if (open >= 0) { builder.Append("[redacted]"); }
            builder.Append(text, at, start - at); (open, at) = (start, end);
        }
        if (open >= 0) { builder.Append("[redacted]"); }
        return builder.Append(text, at, text.Length - at).ToString();
    }

    const RegexOptions Ignore = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
    static readonly Regex Words = new(@"[^\W_]+", RegexOptions.CultureInvariant);
    // A control character in a value (a decoded \n or \t) is a row break, expanded blanks or nothing on the console.
    static string Wrapped(string value) => string.Join(@"[\n\u2028\u2029]*", value.Select(c => c == ' ' || char.IsControl(c) ? @"[ \t\n\u2028\u2029]*" : Regex.Escape(c.ToString())));
    static readonly string KeyEnd = Wrapped("-----END ") + @"[A-Z \n\u2028\u2029]*" + Wrapped("PRIVATE KEY-----");
    static readonly Regex PrivateKey = new(Wrapped("-----BEGIN ") + @"[A-Z \n\u2028\u2029]*" + Wrapped("PRIVATE KEY-----") + @"[\s\S]*?(?:" + KeyEnd + "|$)");
    static readonly Regex OrphanPrivateKeyEnd = new(@"\A[\s\S]*?" + KeyEnd);
    // Dots split a JWT into runs too short for the 48-character detector, so it has its own shape: an
    // eyJ header, then two segments of at least 3 (e30 is an empty payload). Like that detector it
    // follows only soft wraps: a JWT has no spaces, so it always fills the rows it wraps across, and
    // allowing hard row ends let the last segment swallow the next line.
    const string Jwt = @"e\u2028*y\u2028*J(?:\u2028*[A-Za-z0-9_-]){8,}(?:\u2028*\.(?:\u2028*[A-Za-z0-9_-]){3,}){2}";
    static readonly Regex Sensitive = new(string.Join('|', "token|secret|password|passwd|pwd|authorization|credential|api.key|access.key|private.key|connection.string|bearer|ghp_|gho_|ghu_|ghs_|ghr_|github_pat_|sk-".Split('|')
        .Select(value => Wrapped(value).Replace(@"\.", ".?", StringComparison.Ordinal))) + "|" + Jwt + @"|[A-Za-z0-9+/=_-](?:\u2028*[A-Za-z0-9+/=_-]){47,}",
        Ignore);
    // Captured padding is ambiguous: sensitive rows own continuations until a blank row.
    static readonly Regex SensitiveRows = new(@"(?:^|(?<=\u2029))[^\n\u2029]*(?:" + Sensitive + @")[^\n\u2029]*(?:\u2029[^\n\u2029]+)*(?:\n[ \t]*\S+[ \t]*(?=\n|$))*",
        RegexOptions.Multiline | Ignore);
    [GeneratedRegex(@"(?<![\w+.-])([a-z](?:[\r\n\u2028\u2029]*[a-z0-9+.-]){0,31}[\r\n\u2028\u2029]*:[\r\n\u2028\u2029]*/[\r\n\u2028\u2029]*/)(?<info>(?:[^\s/?#]|[\r\n\u2028\u2029])*)@", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex UrlCredentials();
    [GeneratedRegex(@"\x1b\[[0-?]*[ -/]*[@-~]|[\x00-\x08\x0b\x0c\x0e-\x1f\x7f-\x9f]")]
    private static partial Regex Controls();
}
