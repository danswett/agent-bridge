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
            .Where(e => Sensitive.IsMatch((string)e.Key)).Select(e => (string?)e.Value ?? "")).Concat(spec.Arguments.Zip(spec.Arguments.Skip(1).Append("")).SelectMany(a => Assignments.Matches(a.First)
            .Where(m => Sensitive.IsMatch(Toml(m.Groups[1].Value))).SelectMany(m => Regex.Replace(m.Groups[2].Value.Trim(), @"^(""""""|'''|""|')([\s\S]*)\1$", "$2") is var v ? new[] { v, Toml(v) } : []).Append(a.First.Split('=', 2) is [var key, var value] ? Sensitive.IsMatch(key) ? value.Trim(' ', '"', '\'') : "" : a.First.StartsWith('-') && Sensitive.IsMatch(a.First) ? a.Second : "")));
        return ([.. spec.Arguments.SelectMany(value => Words.Matches(value).Select(m => m.Value)).Distinct(StringComparer.OrdinalIgnoreCase)], [.. credentials.Where(value => value.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase)]);
    }
    static string Toml(string v) => Controls().Replace(Regex.Replace(v, @"\\(?:[ \t]*\r?\n\s*|(?<pair>u[dD][89abAB][0-9A-Fa-f]{2}\\u[dD][c-fC-F][0-9A-Fa-f]{2})|u([0-9A-Fa-f]{4})|U([0-9A-Fa-f]{8})|x([0-9A-Fa-f]{2})|(.))", m => m.Groups["pair"].Success ? string.Concat((char)Convert.ToInt32(m.Value[2..6], 16), (char)Convert.ToInt32(m.Value[8..12], 16)) : m.Groups[4].Success ? m.Groups[4].Value switch { "t" => "\t", "n" => "\n", "b" or "f" or "r" or "e" => "", var c => c } : m.Value[1] is 'u' or 'U' or 'x' ? Convert.ToInt64(m.Value[2..], 16) is var n && n <= 0x10FFFF && n is < 0xD800 or > 0xDFFF ? char.ConvertFromUtf32((int)n) : m.Value : ""), ""); // Decode TOML basic-string and JSON (surrogate-pair) escapes, normalized like captured output.
    public static string? Describe((int? Code, string Output) exit, (string[] Words, string[] Values) privateOutput)
    {
        if (exit is { Code: null, Output.Length: 0 }) { return null; }
        var output = string.Join('\n', Controls().Replace(exit.Output, "").Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries));
        // Keep positions stable until known values and other credential spans are masked together.
        var hidden = new bool[output.Length];
        foreach (var m in privateOutput.Values.SelectMany(value => Regex.Matches(output, Wrapped(value), Ignore))) { Array.Fill(hidden, true, m.Index, m.Length); }
        output = PrivateKey.Replace(output, m => new string('\0', m.Length));
        output = OrphanPrivateKeyEnd.Replace(output, m => new string('\0', m.Length));
        output = UrlCredentials().Replace(output, m => m.Groups[1].Value + new string('\0', m.Length - m.Groups[1].Length - 1) + "@");
        foreach (Match m in SensitiveRows.Matches(output).Concat(Sensitive.Matches(Glued.Replace(output, "\u2028")))) { Array.Fill(hidden, true, m.Index, m.Length); } // A one-word row after a hard break continues a token.
        foreach (Match m in JwtCandidate.Matches(Glued.Replace(output, "\u2028")).Where(m => JwtHeader(m.Groups["h"].Value))) { Array.Fill(hidden, true, m.Groups["j"].Index, m.Groups["j"].Length); } // JSON whitespace changes a JWT header's prefix (eyA, ewo, IHs), so decode it.
        foreach (var m in privateOutput.Words.Where(word => word.Length >= 3).Distinct(StringComparer.OrdinalIgnoreCase)
            .SelectMany(word => Regex.Matches(output, Wrapped(word), Ignore)).Concat(Words.Matches(output).Where(m =>
                privateOutput.Words.Concat(privateOutput.Values).Any(word => word.Contains(m.Value, StringComparison.OrdinalIgnoreCase)))))
        { Array.Fill(hidden, true, m.Index, m.Length); }
        output = Regex.Replace(string.Concat(output.Select((c, i) => hidden[i] ? '\0' : c)), "\0+", "[redacted]");
        output = output.Replace("\u2028", "", StringComparison.Ordinal).Replace('\u2029', '\n');
        output = string.Join('\n', output.Split('\n').TakeLast(MaxLines));
        // Cut only complete UTF-8 scalars, keeping the final error rather than a banner.
        var runes = output.EnumerateRunes().ToArray();
        int bytes = 0, first = runes.Length;
        while (first > 0 && bytes + runes[first - 1].Utf8SequenceLength <= MaxBytes) { bytes += runes[--first].Utf8SequenceLength; }
        output = string.Concat(runes.Skip(first).Select(r => r.ToString()));
        return $"exit code {exit.Code?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "unavailable"}; console stdout/stderr:\n{output}";
    }
    static readonly Regex Words = new(@"[^\W_]+", RegexOptions.CultureInvariant), Assignments = new(@"((?:""(?:\\.|[^""\\])*""|'[^']*'|[^=:\s{}.,""']+)(?:\.(?:""(?:\\.|[^""\\])*""|'[^']*'|[^=:\s{}.,""']+))*)\s*[=:]\s*(?=(""""""(?:\\[\s\S]|[^\\])*?""""""|'''[\s\S]*?'''|""(?:\\.|[^""\\])*""|'[^']*'|[^,}]*))", RegexOptions.CultureInvariant), Glued = new(@"[\n\u2029](?=\S+(?:[\n\u2028\u2029]|$))", RegexOptions.CultureInvariant);
    static string Wrapped(string value) => string.Join(@"[\n\u2028\u2029]*", value.Select(c => char.IsWhiteSpace(c) ? @"\s*" : Regex.Escape(c.ToString())));
    static string KeyLine(string start) => Wrapped("-----" + start + " ") + @"[A-Z \n\u2028\u2029]*" + Wrapped("PRIVATE KEY") + "(?:" + Wrapped(" BLOCK") + @")?[\n\u2028\u2029]*" + Wrapped("-----");
    static readonly Regex PrivateKey = new(KeyLine("BEGIN") + @"[\s\S]*?(?:" + KeyLine("END") + "|$)");
    static readonly Regex OrphanPrivateKeyEnd = new(@"\A[\s\S]*?" + KeyLine("END"));
    const RegexOptions Ignore = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant; const string Row = @"(?:\u2028|\u2029(?![\u2028\u2029]))*"; // A narrower CLI wrap ends rows mid-token; only a blank row ends one.
    static readonly Regex Sensitive = new(string.Join('|', "token|secret|password|passwd|pwd|authorization|credential|api.key|access.key|private.key|connection.string|bearer|ghp_|gho_|ghu_|ghs_|ghr_|github_pat_|sk-".Split('|')
        .Select(value => Wrapped(value).Replace(@"\.", ".?", StringComparison.Ordinal))) + @"|[A-Za-z0-9+/=_-](?:" + Row + @"[A-Za-z0-9+/=_-]){47,}"
        + @"|e" + Row + "y" + Row + "J(?:" + Row + @"[A-Za-z0-9_-]){8,}(?:[\n\u2028\u2029]*\.[\n\u2028\u2029]*(?:" + Row + @"[A-Za-z0-9_-]){3,}){2}|" + Wrapped("basic") + @"[ \t\u2028\u2029]+(?=(?:" + Row + @"[A-Za-z])*?" + Row + @"(?-i:[0-9+/=]|[a-z]" + Row + @"[A-Z])|(?-i:(?:(?:" + Row + @"[A-Za-z0-9+/]){4})*" + Row + @"(?:O" + Row + @"[g-v]|[A-Za-z0-9+/]" + Row + @"[DTjz]" + Row + @"[o-r])))(?:" + Row + @"[A-Za-z0-9+/]){3,}", Ignore);
    // Captured padding is ambiguous: sensitive rows own continuations until a blank row.
    static readonly Regex SensitiveRows = new(@"(?:^|(?<=\u2029))[^\n\u2029]*(?:" + Sensitive + @")[^\n\u2029]*(?:\u2029[^\n\u2029]+)*(?:\n[ \t]*\S+[ \t]*(?=\n|$))*",
        RegexOptions.Multiline | Ignore);
    const string Segment = @"[A-Za-z0-9_-](?:" + Row + @"[A-Za-z0-9_-])*", Dot = @"[\n\u2028\u2029]*\.[\n\u2028\u2029]*";
    static readonly Regex JwtCandidate = new(@"(?<![A-Za-z0-9_-])(?=(?<j>(?<h>" + Segment + ")(?:" + Dot + "(?:" + Segment + ")?){2,4}))", RegexOptions.CultureInvariant); // Overlapping: a rejected "failed." must not hide a following JWT.
    // Candidates also start after each row marker (a wrap can glue text onto the header), so only a header whose first bytes open a JSON object is fully parsed.
    static bool JwtHeader(string header)
    {
        try { var text = Regex.Replace(header, @"[\n\u2028\u2029]", ""); return System.Buffers.Text.Base64Url.DecodeFromChars(text.AsSpan(0, Math.Min(4, text.Length))).SkipWhile(b => b is 9 or 10 or 13 or 32).Take(1).All(b => b == '{') && System.Text.Json.Nodes.JsonNode.Parse(System.Buffers.Text.Base64Url.DecodeFromChars(text)) is System.Text.Json.Nodes.JsonObject; }
        catch (Exception e) when (e is FormatException or System.Text.Json.JsonException or ArgumentException) { return false; }
    }
    [GeneratedRegex(@"(?<![\w+.-])([a-z](?:[\r\n\u2028\u2029]*[a-z0-9+.-]){0,31}[\r\n\u2028\u2029]*:[\r\n\u2028\u2029]*/[\r\n\u2028\u2029]*/)(?:[^\s/?#]|[\r\n\u2028\u2029])*@", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex UrlCredentials();
    [GeneratedRegex(@"\x1b\[[0-?]*[ -/]*[@-~]|[\x00-\x08\x0b\x0c\x0e-\x1f\x7f-\x9f]")]
    private static partial Regex Controls();
}
