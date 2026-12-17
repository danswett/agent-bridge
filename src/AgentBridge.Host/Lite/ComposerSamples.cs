using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using AgentBridge.Host.Delivery.Copilot;

namespace AgentBridge.Host.Lite;

// #6307 requirement 3: the screen a failed Copilot composer check read, kept on this machine so the cause can be proven
// later. It lives under the host's log folder and is never sent over the wire. Redaction is structural rather than by
// pattern: every letter and digit is masked unless, on the footer row, its whole part is one of the CLI's own fixed labels,
// so a reply, a draft, a token or a path with a user name keeps only its shape. Rows, row length and files are capped (200 files: 20 rolled over in hours on a busy machine, Dec 16; the
// oldest file goes first), and each session keeps at most one sample a minute.
internal sealed partial class ComposerSamples(string folder, TimeProvider time, string? copilotHome = null, Action<string>? log = null)
{
    internal const int MaxFiles = 200, MaxRows = 80, MaxRowChars = 240;
    static readonly TimeSpan Every = TimeSpan.FromMinutes(1);
    static readonly HashSet<string> Labels = new([.. CopilotInputBoxReader.FooterSigns, .. CopilotInputBoxReader.UnsafeFooter, "\u2190 open sidebar"], StringComparer.Ordinal);
    readonly Dictionary<string, long> written = new(StringComparer.Ordinal);

    public void Note(string session, IReadOnlyList<string> rows, string anchor)
    {
        lock (written)
        {
            foreach (var stale in written.Where(e => time.GetElapsedTime(e.Value) >= Every).Select(e => e.Key).ToList()) { written.Remove(stale); }
            if (written.ContainsKey(session)) { return; }
            written[session] = time.GetTimestamp();
            // The sample is evidence only: nothing in it may throw into the lane's read and change what delivery sees (the CLI
            // version probe throws on a transcript whose first line is JSON but not an object).
            try
            {
                var target = Target(session);
                var kept = rows.Skip(Math.Max(0, rows.Count - MaxRows)).ToList();
                var footer = FooterRow(kept);
                var text = new StringBuilder()
                    .Append(CultureInfo.InvariantCulture, $"composer sample v1\nat={time.GetUtcNow():O}\ntarget={target}\ncli={Cli(session) ?? "unknown"}\n")
                    .Append(CultureInfo.InvariantCulture, $"anchor={string.Concat(anchor.Take(64).Where(c => char.IsAsciiLetterOrDigit(c) || c is ' ' or '='))}\n")
                    .Append(CultureInfo.InvariantCulture, $"rowsRead={rows.Count} longestRow={(rows.Count == 0 ? 0 : rows.Max(r => r.Length))} rowsKept={kept.Count}\n---\n");
                for (var i = 0; i < kept.Count; i++) { text.Append(Mask(kept[i], footer: i == footer)).Append('\n'); }
                Directory.CreateDirectory(folder);
                // Room is made first, so a file that cannot be deleted stops new samples rather than the cap.
                var old = Directory.GetFiles(folder, "*.txt").Order(StringComparer.Ordinal).ToList();
                foreach (var file in old.Take(old.Count - (MaxFiles - 1))) { File.Delete(file); }
                if (Directory.GetFiles(folder, "*.txt").Length >= MaxFiles) { log?.Invoke("composer sample not kept: full"); return; }
                File.WriteAllText(Path.Combine(folder, $"{time.GetUtcNow():yyyyMMdd'T'HHmmssfff'Z'}-{target}.txt"), text.ToString());
            }
            catch (Exception e) when (e is not OutOfMemoryException) { log?.Invoke($"composer sample not kept: {e.GetType().Name}"); }
        }
    }

    // Labels are kept only on the row under a whole box ('╹' under a '┃' row, or a rule, a prompt row and a rule) that is not
    // itself drawn like a box row; labels anywhere else could be someone's words, so with no such box no row keeps any.
    static int FooterRow(List<string> rows)
    {
        static bool Starts(string row, params char[] first) => row.TrimStart(' ') is [var c, ..] && first.Contains(c);
        static bool Rule(string row) => row.Trim(' ') is { Length: > 0 } t && t.All(c => c == '\u2500');
        for (var e = rows.Count - 2; e >= 1; e--)
        {
            if ((Starts(rows[e], '\u2579') && Starts(rows[e - 1], '\u2503')) || (e >= 2 && Rule(rows[e]) && Starts(rows[e - 1], '\u276F', '!') && Rule(rows[e - 2])))
            {
                return Starts(rows[e + 1], '\u2503', '\u276F', '!') ? -1 : e + 1;
            }
        }
        return -1;
    }

    // A Copilot session id is a GUID; any other name could be a person's, so only a digest of it is kept.
    static string Target(string session) => Guid.TryParseExact(session, "D", out var id) ? id.ToString("D")
        : "h" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(session)))[..16];

    string? Cli(string session) => copilotHome is not null && Guid.TryParseExact(session, "D", out _)
        && CopilotAnswerTrace.CliOf(Path.Combine(copilotHome, "session-state", session, "events.jsonl")) is { } cli && Version().IsMatch(cli) ? cli : null;

    internal static string Mask(string row, bool footer = false)
    {
        var shown = new StringBuilder();
        foreach (var piece in Separators().Split(row))
        {
            if (footer && Labels.Contains(piece.Trim())) { shown.Append(piece); continue; }
            foreach (var rune in piece.EnumerateRunes())
            {
                shown.Append(Rune.IsLetter(rune) ? "x" : Rune.IsNumber(rune) ? "9" : Rune.IsControl(rune) ? "?" : rune.ToString());
            }
        }
        var masked = shown.ToString();
        return masked.Length <= MaxRowChars ? masked : masked[..(char.IsHighSurrogate(masked[MaxRowChars - 1]) ? MaxRowChars - 1 : MaxRowChars)];
    }

    // The footer's own separators (ScreenParts), kept so each part is judged whole.
    [GeneratedRegex("(\u00B7| {2,})")]
    private static partial Regex Separators();

    [GeneratedRegex(@"\A[0-9]{1,6}(\.[0-9]{1,6}){1,3}\z")]
    private static partial Regex Version();
}
