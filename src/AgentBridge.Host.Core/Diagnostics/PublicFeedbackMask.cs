using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;

namespace AgentBridge.Host.Core.Diagnostics;

// Eng ruling m242 (owner u46): private feedback stays readable, and what identifies a person, a machine or a secret is masked with
// a typed placeholder, never deleted. The patterns are this check's own (#7456), applied word by word, plus the few it lacks
// (credential formats, IPs, ids). A masked word is replaced whole, and the punctuation around it stays, so the sentence still
// reads. A quoted path is masked whole. A word after a credential label ("token:", "Bearer") is a secret. The names the caller knows
// (the reporters' user and machine) are masked last, anywhere, in any case. Any failure throws; the caller then posts nothing.
public static partial class PublicFeedbackCheck
{
    public const int MaskMaxChars = 8000, MaskMaxWord = 256;

    public static string Mask(string text, IReadOnlyCollection<string> users, IReadOnlyCollection<string> machines)
    {
        if (text.Length > MaskMaxChars) { throw new ArgumentException("text too long to mask"); }
        // Placeholders the first passes write carry a sentinel (\u0001, never in the input: control characters other than line breaks
        // are dropped), so the word pass masks around them but never them.
        text = new string([.. text.Where(c => c is '\n' or '\t' || !char.IsControl(c))]);
        // A credential's whole quoted value first ("password": "a b c", or after "Bearer"), so a value with spaces or line breaks is never split into
        // words. Quoted spans have no length bound (the text has one), and a quote the note's end cuts off runs to that end, so a long
        // or cut-off value is still masked whole, never word by word.
        text = QuotedCredential().Replace(text, m => m.Groups["head"].Value + m.Value[m.Groups["head"].Length] + Mark("secret") + m.Groups["close"].Value);
        text = QuotedSpan().Replace(text, m =>
        {
            var close = m.Groups["close"].Value;
            var inside = m.Value[1..^close.Length];
            var kind = WindowsPath().IsMatch(inside) || PosixPath().IsMatch(inside) || inside.StartsWith("file:", StringComparison.OrdinalIgnoreCase) ? "path"
                // A quoted URL with a space in it ("https://x/My Files/a?sig=1") would split into words; it is masked whole.
                : UrlStart().IsMatch(inside.TrimStart()) && inside.Any(char.IsWhiteSpace) ? "url" : null;
            return kind is null ? m.Value : m.Value[0] + Mark(kind) + close;
        });
        var output = new StringBuilder(text.Length);
        var last = 0;
        string? previous = null;
        foreach (Match word in NonSpace().Matches(text))
        {
            output.Append(text, last, word.Index - last).Append(MaskWord(word.Value, previous));
            // A separator standing alone ("password = x") joins its label, so the next word is still the value.
            var current = word.Value.Trim("([{\"'`<.,;!?)]}>".ToCharArray());
            previous = current is "=" or ":" && previous is not null ? previous.TrimEnd('=', ':') + current : current;
            last = word.Index + word.Length;
        }
        return MaskNames(Marked().Replace(output.Append(text, last, text.Length - last).ToString(), "<$1>"), users, machines);
    }

    static string Mark(string kind) => "\u0001" + kind + "\u0001";

    // The known names, anywhere in any case (three letters or more; a shorter one only as a whole word, so "al" never eats "also").
    public static string MaskNames(string text, IReadOnlyCollection<string> users, IReadOnlyCollection<string> machines) =>
        Named(Named(text, machines, "<machine>"), users, "<user>");

    static string Named(string text, IReadOnlyCollection<string> names, string placeholder) =>
        names.Select(n => n.Trim()).Where(n => n.Length > 0).OrderByDescending(n => n.Length).Aggregate(text, (t, name) =>
            Regex.Replace(t, name.Length >= 3 ? Regex.Escape(name) : $@"(?<![A-Za-z0-9]){Regex.Escape(name)}(?![A-Za-z0-9])", placeholder,
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1)));

    static string MaskWord(string word, string? previous)
    {
        if (word.Length > MaskMaxWord) { return "<secret>"; }
        // Around a first-pass placeholder, each other piece is still masked on its own.
        if (word.Contains('\u0001')) { return string.Concat(Marked().Split(word).Select((piece, i) => i % 2 == 1 ? Mark(piece) : piece.Length == 0 ? piece : MaskWord(piece, null))); }
        if (BracketedIp().Match(word) is { Success: true } endpoint && IPAddress.TryParse(endpoint.Groups[1].Value.Split('%')[0], out _))
        { return word.Replace(endpoint.Value, "<ip>"); }
        // An IPv6 address keeps its colons: it is read before the trailing punctuation goes.
        var bare = word.Trim("([{\"'`<.,;!?)]}>".ToCharArray());
        if (bare.Count(c => c == ':') >= 2 && IPAddress.TryParse(bare.Split('%')[0].Trim('[', ']'), out var v6) && v6.AddressFamily == AddressFamily.InterNetworkV6)
        { return word.Replace(bare, "<ip>"); }
        // Leading and trailing punctuation stays outside the placeholder: "(see C:\x)." reads "(see <path>).".
        var start = 0;
        var end = word.Length;
        while (start < end && "([{\"'`<".Contains(word[start])) { start++; }
        while (end > start && ".,;:!?)]}\"'`>".Contains(word[end - 1])) { end--; }
        var core = word[start..end];
        return core.Length == 0 ? word : word[..start] + Kind(core, previous) + word[end..];
    }

    // "Bearer", "Basic", or a label whose value is one ("Authorization:Basic"): the next word is the credential.
    static bool Scheme(string? word) => word is not null && word.Split(':', '=')[^1] is var last
        && (last.Equals("bearer", StringComparison.OrdinalIgnoreCase) || last.Equals("basic", StringComparison.OrdinalIgnoreCase));

    static string Kind(string core, string? previous)
    {
        // The word after "Bearer", or after a credential label ending in ":", is a secret whatever it looks like ("password: monkey");
        // only "Authorization: Bearer" keeps the scheme word, so the value after it is the secret.
        if (Scheme(previous)) { return "<secret>"; }
        if (previous is not null && (previous.EndsWith(':') || previous.EndsWith('=')) && CredentialLabel().IsMatch(previous.TrimEnd(':', '=').Trim('"', '\''))) { return Scheme(core) ? core : "<secret>"; }
        if (previous is not null && core.Length > 1 && core[0] is '=' or ':' && CredentialLabel().IsMatch(previous.Trim('"', '\''))) { return core[0] + "<secret>"; }
        if (Scheme(core) || CredentialLabel().IsMatch(core.TrimEnd('=', ':').Trim('"', '\''))) { return core; }
        // An inline pair, "=" or ":" and its key quoted or not ("api_key=x", "api_key:x", "\"token\":\"x\""): a credential's value is
        // a secret and a path value is a path, the key and separator kept.
        var separator = core.IndexOfAny(['=', ':']);
        // A key of one character is a drive letter ("C:\..."), a path, not a pair.
        if (separator > 1 && separator < core.Length - 1)
        {
            var (key, value) = (core[..separator].Trim('"', '\''), core[(separator + 1)..].Trim('"', '\''));
            if (CredentialLabel().IsMatch(key)) { return core[..(separator + 1)] + "<secret>"; }
            if (!Url().IsMatch(core) && (WindowsPath().IsMatch(value) || PosixPath().IsMatch(value))) { return core[..(separator + 1)] + "<path>"; }
        }
        if (core.StartsWith("file:", StringComparison.OrdinalIgnoreCase)) { return "<path>"; }
        if (Url().IsMatch(core))
        {
            return Uri.TryCreate(core, UriKind.Absolute, out var uri) && uri.Query.Length <= 1 && uri.UserInfo.Length == 0 && uri.Fragment.Length <= 1
                && !EmailSpan().IsMatch(core) ? core : "<url>";
        }
        if (WindowsPath().IsMatch(core) || PosixPath().IsMatch(core)) { return "<path>"; }
        if (EmailSpan().IsMatch(core)) { return "<email>"; }
        if (Ip().IsMatch(core)) { return "<ip>"; }
        if (Guid().IsMatch(core) || HexId().IsMatch(core)) { return "<id>"; }
        if (MachineName().IsMatch(core)) { return "<machine>"; }
        if (Credential().IsMatch(core)) { return "<secret>"; }
        if (core.Length >= 16 && core.Any(char.IsAsciiDigit) && !DateTimeOffset.TryParse(core, System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AssumeUniversal, out _)) { return "<secret>"; }
        return core;
    }


    [GeneratedRegex(@"\S+")] private static partial Regex NonSpace();
    [GeneratedRegex(@"\[([0-9A-Fa-f:.%]{2,64})\](:\d{1,5})?")] private static partial Regex BracketedIp();
    [GeneratedRegex("\u0001([a-z]+)\u0001")] private static partial Regex Marked();
    [GeneratedRegex(@"""[^""\n]+(?<close>""|\z)|(?<![A-Za-z])'[^'\n]+(?<close>'|\z)")] private static partial Regex QuotedSpan();
    [GeneratedRegex(@"^[A-Za-z][A-Za-z0-9+.-]*://|^www\.", RegexOptions.IgnoreCase)] private static partial Regex UrlStart();
    // The label and its separator, or "Bearer"/"Basic", then any whitespace, line breaks included, before the quoted value.
    // Linear-time: backtracking retried the bounded label at every offset, ~100 ms on a long note and past the 1 s timeout under load (#8029).
    [GeneratedRegex(@"(?<head>(?:[""']?[A-Za-z_-]{0,32}(token|key|secret|password|passwd|pwd|auth|authorization|sig|signature|credential|credentials)[A-Za-z_-]{0,16}[""']?\s*[:=]|\b(?:bearer|basic))\s*)(""(?:\\[\s\S]|[^""\\])*(?<close>""|\z)|'(?:\\[\s\S]|[^'\\])*(?<close>'|\z))",
        RegexOptions.IgnoreCase | RegexOptions.NonBacktracking, 1000)]
    private static partial Regex QuotedCredential();
    [GeneratedRegex(@"^[A-Za-z_-]{0,32}(token|key|secret|password|passwd|pwd|auth|authorization|sig|signature|credential|credentials)[A-Za-z_-]{0,16}$",
        RegexOptions.IgnoreCase | RegexOptions.NonBacktracking)]
    private static partial Regex CredentialLabel();
    [GeneratedRegex(@"[^@\s/\\<>()""']+@[^@\s/\\<>()""']+\.[A-Za-z]{2,}", RegexOptions.NonBacktracking)] private static partial Regex EmailSpan();
    [GeneratedRegex(@"^(\d{1,3}\.){3}\d{1,3}(:\d{1,5})?$")] private static partial Regex Ip();
    [GeneratedRegex(@"^(agent_bridge_)?[0-9a-fA-F]{16}$|^[0-9a-fA-F]{32}$")] private static partial Regex HexId();
    // Known credential shapes with or without digits: AWS keys, GitHub and Slack tokens, sk- keys, JWTs, padded base64, long mixed-case runs.
    [GeneratedRegex(@"^(AKIA|ASIA)[0-9A-Z]{16}$|^(gh[pousr]_|github_pat_)\w{20,}$|^xox[abprs]-[\w-]{10,}$|^sk-[\w-]{16,}$|^eyJ[\w-]+\.[\w-]+(\.[\w-]+)?$|^[A-Za-z0-9+/_-]{8,}={1,2}$|^(?=[^a-z]*[a-z])(?=[^A-Z]*[A-Z])[A-Za-z0-9_+/-]{24,}$",
        RegexOptions.None, 1000)]
    private static partial Regex Credential();
}
