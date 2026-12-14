using System.Text.Json;
using System.Text.RegularExpressions;
using AgentBridge.Host.Core;
using AgentBridge.Local;

namespace AgentBridge.Host;

// U4b of #6367 (no-restart-update-architecture.md section 5 step 1): the old host's baseline for a switch, written before
// it leaves for it. Every live session it tracks, with its instance id and the process discovery bound it to, so the new
// host's health result can be held to all of them (SwitchHealth). All of it from one coherent discovery pass
// (CaptureStopSafety), never separate reads a pass could change between. Nothing is written unless every session is
// accounted for: no complete pass, discovery held, or a session whose process (id and start) is unknown, refuses, and a
// switch without a baseline fails its health gate. Null when written, otherwise why not.
static class SwitchBaseline
{
    public static string? Write(string? root, string transaction, long generation, string machine, ISessionSource sessions)
    {
        if (root is null) { return "no installation root"; }
        // Every input of a session's instance id must be known, or nothing is written.
        if (string.IsNullOrWhiteSpace(machine)) { return "no machine name"; }
        if (!Regex.IsMatch(transaction, @"\A[0-9a-f]{32}\z") || generation <= 0) { return "not a switch's transaction"; }
        if (Pending(root, transaction, generation) is { } notPending) { return notPending; }
        if (sessions.CaptureStopSafety() is not { } pass) { return "discovery has no complete pass"; }
        if (pass.Held is { } held) { return $"discovery cannot account for every session ({held})"; }
        var listed = new List<SwitchHealthFiles.Session>();
        foreach (var (session, process, _, _) in pass.Sessions)
        {
            if (string.IsNullOrEmpty(session.Id)) { return "a session without an id"; }
            if (process is not { Id: > 0 } bound || bound.StartedAt is not { UtcTicks: > 0 } started)
            {
                return $"session {session.Id}: its process is unknown";
            }
            var ticks = started.UtcTicks;
            listed.Add(new(session.Id, SessionInstance.Id(machine, session.Id, bound.Id, ticks), bound.Id, ticks));
        }
        SwitchHealthFiles.Write(root, SwitchHealthFiles.BaselineFile, new SwitchHealthFiles.Baseline(transaction, generation, listed));
        return null;
    }

    // Bound to this installation's durable switch transaction (update-txn.json): that id and generation, published and
    // pending health. Null when it is; otherwise why not.
    static string? Pending(string root, string transaction, long generation)
    {
        var file = new FileInfo(Path.Combine(root, "update-txn.json"));
        if (!file.Exists) { return "no pending switch"; }
        if (file.Length is <= 0 or > 64 * 1024) { return "the pending switch cannot be read"; }
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllBytes(file.FullName), new() { AllowDuplicateProperties = false, MaxDepth = 16 });
            var record = document.RootElement;
            return record.ValueKind == JsonValueKind.Object
                && record.TryGetProperty("Transaction", out var id) && id.ValueKind == JsonValueKind.String && id.GetString() == transaction
                && record.TryGetProperty("Generation", out var number) && number.ValueKind == JsonValueKind.Number && number.TryGetInt64(out var g) && g == generation
                && record.TryGetProperty("Phase", out var phase) && phase.ValueKind == JsonValueKind.String && phase.GetString() == "pending-health"
                ? null : "not this installation's pending switch";
        }
        catch (JsonException) { return "the pending switch cannot be read"; }
    }

    // The installation this host runs from: root\current (legacy) or root\slots\<slot>, with Update.exe in root. App.Core's
    // SlotEntry.RootForPayload, which the host cannot reference; the files written here refuse a reparse point themselves.
    public static string? InstallRoot(string payload)
    {
        var folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(payload));
        var parent = Path.GetDirectoryName(folder);
        var root = string.Equals(Path.GetFileName(folder), "current", StringComparison.OrdinalIgnoreCase) ? parent
            : parent is not null && string.Equals(Path.GetFileName(parent), "slots", StringComparison.OrdinalIgnoreCase) ? Path.GetDirectoryName(parent) : null;
        return root is not null && File.Exists(Path.Combine(root, "Update.exe")) ? root : null;
    }
}
