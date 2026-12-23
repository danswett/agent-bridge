using System.Text.Json;
using System.Text.RegularExpressions;

namespace AgentBridge.Host.Core.Diagnostics;

// #7456: the deterministic, fail-closed check on the exact final public text the feedback triage would post (title, body,
// labels, triager-written repro steps, opaque report id). Its answer is null (allow) or one fixed reason code (block); there is
// no partial allow, and anything it cannot read or did not expect blocks.
// * The body is fields only (version, OS, our frames, fixed codes): each line a fixed template below or blank, else it blocks.
// * The title, each repro step, each label and the Area, Symptom and Reason values are generic words: each rule below has its own
//   code, checked in order, then a character allowlist and a fixed vocabulary (PublicFeedbackWords), so an alias nobody listed, a
//   secret or anything encoded still cannot pass. Exception types and frames are our identifiers, each part a reviewed word.
// * Non-ASCII anywhere blocks, which takes Unicode lookalikes and invisible characters with it.
// * The report id is opaque (fb-<private issue number>): no reporter, host or path. The body's Report line must name it.
// Names (people, aliases, machines) the check cannot know come from the caller's private deny list; it adds this machine's.
public static partial class PublicFeedbackCheck
{
    public const int TitleMax = 120, BodyMax = 4000, StepMax = 200, StepsMax = 12, LabelsMax = 8;

    public static string? Refusal(string json, IReadOnlyCollection<string> denied, IReadOnlyCollection<string> knownIds)
    {
        try { return Check(json, denied, knownIds); }
        catch (Exception) { return "internal"; }
    }

    static string? Check(string json, IReadOnlyCollection<string> denied, IReadOnlyCollection<string> knownIds)
    {
        using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { AllowTrailingCommas = false, CommentHandling = JsonCommentHandling.Disallow });
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object) { return "malformed"; }
        // A known id is exempt from the word rules, so an entry that is not an id (a name, a word) is refused, never trusted.
        if (knownIds.Any(id => !KnownId().IsMatch(id))) { return "known-id"; }
        string[] fields = ["title", "body", "labels", "repro", "reportId"];
        var names = root.EnumerateObject().Select(p => p.Name).ToList();
        if (names.Count != fields.Length || names.Distinct(StringComparer.Ordinal).Count() != names.Count || !fields.All(names.Contains)) { return "malformed"; }
        if (Strings(root.GetProperty("labels")) is not { } labels || Strings(root.GetProperty("repro")) is not { } repro
            || root.GetProperty("title").ValueKind != JsonValueKind.String || root.GetProperty("body").ValueKind != JsonValueKind.String
            || root.GetProperty("reportId").ValueKind != JsonValueKind.String) { return "malformed"; }
        var (title, body, reportId) = (root.GetProperty("title").GetString()!, root.GetProperty("body").GetString()!, root.GetProperty("reportId").GetString()!);

        if (title.Length is 0 or > TitleMax || body.Length is 0 or > BodyMax || repro.Count > StepsMax || labels.Count is 0 or > LabelsMax
            || repro.Any(s => s.Length is 0 or > StepMax)) { return "length"; }
        if (new[] { title, body, reportId }.Concat(labels).Concat(repro).Any(s => s.Any(c => c > 0x7E || c < 0x20 && c != '\n'))) { return "non-ascii"; }
        if (!ReportId().IsMatch(reportId)) { return "report-id"; }
        if (labels.Any(l => !Label().IsMatch(l))) { return "label"; }
        foreach (var text in repro.Prepend(title).Concat(labels))
        {
            if (Words(text, denied, knownIds) is { } why) { return why; }
        }
        // A listed number of four or more digits never rides in the digits of the public text, padded or split across fields.
        var digits = string.Concat(new[] { title, body }.Concat(repro).Concat(labels).SelectMany(s => s.Where(char.IsAsciiDigit)));
        if (denied.Select(d => d.Trim()).Any(d => d.Length >= 4 && d.All(char.IsAsciiDigit) && digits.Contains(d, StringComparison.Ordinal)))
        {
            return "name";
        }
        return Body(body, reportId, denied, knownIds);
    }

    static List<string>? Strings(JsonElement e) =>
        e.ValueKind == JsonValueKind.Array && e.EnumerateArray().All(x => x.ValueKind == JsonValueKind.String)
            ? [.. e.EnumerateArray().Select(x => x.GetString()!)] : null;

    static string? Words(string text, IReadOnlyCollection<string> denied, IReadOnlyCollection<string> knownIds)
    {
        if (Quote().IsMatch(text)) { return "quoted-text"; }
        if (Url().IsMatch(text)) { return "url"; }
        if (WindowsPath().IsMatch(text) || PosixPath().IsMatch(text)) { return "path"; }
        if (text.Contains('@')) { return "email"; }
        foreach (Match m in Guid().Matches(text))
        {
            if (!knownIds.Contains(m.Value, StringComparer.OrdinalIgnoreCase)) { return "foreign-guid"; }
        }
        if (Denied(text, denied)) { return "name"; }
        var tokens = Token().Matches(text).Select(m => m.Value).Where(t => !knownIds.Contains(t, StringComparer.OrdinalIgnoreCase)).ToList();
        if (tokens.Any(t => MachineName().IsMatch(t))) { return "machine-name"; }
        if (tokens.Any(t => t.Length >= 16 && t.Any(char.IsAsciiDigit))) { return "opaque-token"; }
        if (!Generic().IsMatch(text)) { return "character"; }
        var plain = knownIds.Aggregate(text, (t, id) => id.Length > 0 ? t.Replace(id, " ", StringComparison.OrdinalIgnoreCase) : t);
        // A number in prose, its digit groups joined (731 942 is one), is at most three digits: a longer one may be a code or an id.
        return Digits().Matches(plain).Any(m => m.Value.Count(char.IsAsciiDigit) > 3)
            || Word().Matches(plain).Any(m => !m.Value.All(char.IsAsciiDigit) && !PublicFeedbackWords.Prose.Contains(m.Value.ToLowerInvariant()))
            ? "unknown-word" : null;
    }

    // A listed name as whole words, in any case ("dswett", "Dana Example"); a listed number anywhere outside a longer one, even split.
    static bool Denied(string text, IReadOnlyCollection<string> denied) => denied.Any(d => d.Trim().Length > 0 && Regex.IsMatch(text,
        d.Trim().All(char.IsAsciiDigit) ? $@"(?<!\d)(?:0[ .,-]*)*{string.Join("[ .,-]*", d.Trim().ToCharArray())}(?!\d)" : $@"(?<![A-Za-z0-9]){Regex.Escape(d.Trim())}(?![A-Za-z0-9])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1)));

    static bool Identifier(string dotted) => dotted.Split('.').All(segment => Part().Matches(segment) is { Count: > 0 } parts
        && string.Concat(parts.Select(p => p.Value)) == segment
        && parts.All(p => PublicFeedbackWords.Prose.Contains(p.Value.ToLowerInvariant()) || PublicFeedbackWords.Code.Contains(p.Value.ToLowerInvariant())));

    // Parts run together in an identifier (System.MayException), so a listed name is checked against them as separate words.
    static string? IdentifierRefusal(string dotted, IReadOnlyCollection<string> denied) =>
        Denied(string.Join(' ', dotted.Split('.').SelectMany(s => Part().Matches(s).Select(p => p.Value))), denied) ? "name"
        : Identifier(dotted) ? null : "unknown-word";

    static string? Body(string body, string reportId, IReadOnlyCollection<string> denied, IReadOnlyCollection<string> knownIds)
    {
        // Every line, the fixed fields included: a listed name or number never rides in a version, an OS or a count.
        if (Denied(body, denied)) { return "name"; }
        var reports = 0;
        foreach (var line in body.Split('\n'))
        {
            if (line.Length == 0 || Heading().IsMatch(line)) { continue; }
            if (Field().IsMatch(line))
            {
                var value = line[(line.IndexOf(':') + 2)..];
                if (line.StartsWith("Exception: ", StringComparison.Ordinal)) { if (IdentifierRefusal(value, denied) is { } why) { return why; } }
                else if (line.StartsWith("Area: ", StringComparison.Ordinal) || line.StartsWith("Symptom: ", StringComparison.Ordinal)
                    || line.StartsWith("Reason: ", StringComparison.Ordinal))
                {
                    if (Words(value, denied, knownIds) is { } why) { return why; }
                }
                continue;
            }
            if (line.StartsWith("at ", StringComparison.Ordinal))
            {
                if (!Frame().IsMatch(line)) { return "foreign-frame"; }
                if (IdentifierRefusal(line[3..], denied) is { } why) { return why; }
                continue;
            }
            if (line.StartsWith("Report: ", StringComparison.Ordinal))
            {
                if (line != "Report: " + reportId) { return "report-id"; }
                reports++;
                continue;
            }
            return "body-line";
        }
        return reports == 1 ? null : "report-id";
    }

    [GeneratedRegex(@"^fb-[1-9][0-9]{0,8}\z")] private static partial Regex ReportId();
    [GeneratedRegex(@"^(fb-[1-9][0-9]{0,8}|[0-9a-fA-F]{8}-?[0-9a-fA-F]{4}-?[0-9a-fA-F]{4}-?[0-9a-fA-F]{4}-?[0-9a-fA-F]{12})\z")] private static partial Regex KnownId();
    [GeneratedRegex(@"^[a-z0-9][a-z0-9:-]{0,49}\z")] private static partial Regex Label();
    [GeneratedRegex(@"[""'`]|^\s*>")] private static partial Regex Quote();
    [GeneratedRegex(@"://|\bwww\.", RegexOptions.IgnoreCase)] private static partial Regex Url();
    [GeneratedRegex(@"(?<![A-Za-z])[A-Za-z]:(?=[^\s])|\\|%[A-Za-z_]+%|\$env:|\$HOME\b|~[\\/]", RegexOptions.IgnoreCase)] private static partial Regex WindowsPath();
    [GeneratedRegex(@"(^|[\s(])\.{0,2}/[A-Za-z0-9_.-]+")] private static partial Regex PosixPath();
    [GeneratedRegex(@"\b[0-9a-fA-F]{8}-?[0-9a-fA-F]{4}-?[0-9a-fA-F]{4}-?[0-9a-fA-F]{4}-?[0-9a-fA-F]{12}\b")] private static partial Regex Guid();
    [GeneratedRegex(@"[A-Za-z0-9_-]+")] private static partial Regex Token();
    [GeneratedRegex(@"^(?=[A-Za-z0-9-]*\d)[A-Za-z][A-Za-z0-9]*(-[A-Za-z0-9]+)+$|^[A-Z][A-Z0-9]+(-[A-Z0-9]+)+$")] private static partial Regex MachineName();
    [GeneratedRegex(@"^[A-Za-z0-9 .,:;()?!+-]+\z")] private static partial Regex Generic();
    [GeneratedRegex(@"[A-Za-z0-9]+")] private static partial Regex Word();
    [GeneratedRegex(@"\d+(?:[ .,-]+\d+)*")] private static partial Regex Digits();
    [GeneratedRegex(@"[A-Z]{2,}(?![a-z])|[A-Z][a-z0-9]*|[a-z0-9]+")] private static partial Regex Part();
    [GeneratedRegex(@"^## (Summary|Details|Frames|Report)$")] private static partial Regex Heading();
    [GeneratedRegex(@"^(Version: [0-9]{1,4}(\.[0-9]{1,6}){1,3}(-(alpha|beta|preview)(\.?[0-9]{1,6})?)?|OS: (Windows|macOS|Linux|iOS|Android)( [0-9]{1,2})?( (x64|arm64))?|Area: [a-z][a-z -]{0,39}|Reason: [a-z0-9][a-z0-9-]{0,59}|Symptom: [a-z][a-z -]{0,59}|Exception: (System|AgentBridge|Microsoft)(\.[A-Za-z][A-Za-z0-9_]*)*\.[A-Za-z][A-Za-z0-9_]*Exception|Count: [0-9]{1,5})$")]
    private static partial Regex Field();
    [GeneratedRegex(@"^at AgentBridge(\.[A-Za-z_][A-Za-z0-9_]*){2,8}$")] private static partial Regex Frame();
}
