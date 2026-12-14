using System.Text.RegularExpressions;
using AgentBridge.Host.Core;
using AgentBridge.Local;

namespace AgentBridge.Host;

// U4b of #6367 (no-restart-update-architecture.md section 5 step 1): the old host's baseline for a switch, written before
// it leaves for it. Every live session it tracks, with its instance id and the process discovery bound it to, so the new
// host's health result can be held to all of them (SwitchHealth). Nothing is written unless every session is accounted
// for: discovery held, or a session whose process (id and start) is unknown, refuses, and a switch without a baseline
// fails its health gate. Null when written, otherwise why not.
static class SwitchBaseline
{
    public static string? Write(string? root, string transaction, long generation, string machine, ISessionSource sessions)
    {
        if (root is null) { return "no installation root"; }
        if (!Regex.IsMatch(transaction, @"\A[0-9a-f]{32}\z") || generation <= 0) { return "not a switch's transaction"; }
        if (sessions.Held is { } held) { return $"discovery cannot account for every session ({held})"; }
        var listed = new List<SwitchHealthFiles.Session>();
        foreach (var session in sessions.Snapshot())
        {
            if (sessions.ProcessOf(session.Id) is not { Id: > 0 } process || process.StartedAt is not { } started)
            {
                return $"session {session.Id}: its process is unknown";
            }
            var ticks = started.UtcTicks;
            listed.Add(new(session.Id, SessionInstance.Id(machine, session.Id, process.Id, ticks), process.Id, ticks));
        }
        SwitchHealthFiles.Write(root, SwitchHealthFiles.BaselineFile, new SwitchHealthFiles.Baseline(transaction, generation, listed));
        return null;
    }

    // The installation this host runs from: root\current (legacy) or root\slots\<slot>, with Update.exe in root.
    public static string? InstallRoot(string payload)
    {
        var folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(payload));
        var parent = Path.GetDirectoryName(folder);
        var root = string.Equals(Path.GetFileName(folder), "current", StringComparison.OrdinalIgnoreCase) ? parent
            : parent is not null && string.Equals(Path.GetFileName(parent), "slots", StringComparison.OrdinalIgnoreCase) ? Path.GetDirectoryName(parent) : null;
        return root is not null && File.Exists(Path.Combine(root, "Update.exe")) ? root : null;
    }
}
