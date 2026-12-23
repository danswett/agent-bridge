using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace AgentBridge.Host.Core;

// A session's node id: "agent_bridge_" and at most 16 of its id's letters and digits, lowercased; an id with none gets the first 12
// hex digits of its SHA-256, so distinct ids stay distinct. Fleet records and lite sends address sessions by it. It began as the
// retired connector's per-session node (#7687) and keeps that output byte for byte, case-insensitive match included (it keeps the
// Kelvin sign, which lowercases to k), so a node already published or bound still names the same session.
public static partial class SessionNodeId
{
    [GeneratedRegex("[^a-zA-Z0-9]", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Strip();

    public static string For(string sessionId)
    {
        var clean = Strip().Replace(sessionId, "");
        if (string.IsNullOrWhiteSpace(clean))
        {
            clean = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sessionId)))[..12];
        }
        if (clean.Length > 16) { clean = clean[..16]; }
        return "agent_bridge_" + clean.ToLowerInvariant();
    }
}
