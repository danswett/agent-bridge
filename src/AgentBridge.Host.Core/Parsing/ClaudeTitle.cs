using System.Text;
using AgentBridge.Protocol;

namespace AgentBridge.Host.Core.Parsing;

// A Claude session's title as it is shown (#4795): its set name or Claude's own, read by the parser and the resume list alike.
// A control character (C0, DEL, C1: a line break, an escape sequence's ESC) shows as a space, a run of spaces as one, and a bidirectional control is dropped,
// so a name cannot restyle or reorder what is drawn around it; other format characters (an emoji's ZWJ) are kept. Null when
// nothing visible is left.
public static class ClaudeTitle
{
    public static string? Clean(string? title)
    {
        if (title is null || Invisible.Blank(title)) { return null; }
        var shown = new StringBuilder(title.Length);
        foreach (var r in title.EnumerateRunes())
        {
            if (Bidi(r.Value)) { continue; }
            if (Rune.IsControl(r) || Rune.IsWhiteSpace(r))
            {
                if (shown.Length > 0 && shown[^1] != ' ') { shown.Append(' '); }
            }
            else { shown.Append(r.ToString()); }
        }
        var text = shown.ToString().TrimEnd();
        return text.Length == 0 ? null : text;
    }

    // ALM, LRM, RLM, the embeddings and overrides (LRE..RLO) and the isolates (LRI..PDI).
    static bool Bidi(int c) => c is 0x061C or 0x200E or 0x200F or (>= 0x202A and <= 0x202E) or (>= 0x2066 and <= 0x2069);
}
