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
    // A switch restart's marks: the baseline, then (only once it is written) the profile's next host as the successor.
    public static string? ForSwitch(string profile, string? root, string transaction, long generation, string machine, ISessionSource sessions) =>
        Write(root, transaction, generation, machine, sessions) ?? SwitchHealthReport.MarkSuccessor(profile, transaction, generation);
    // self is this host's process (id, start in UTC ticks) and now the clock; both default to the real ones.
    public static string? Write(string? root, string transaction, long generation, string machine, ISessionSource sessions,
        (int Pid, long Started)? self = null, TimeProvider? time = null)
    {
        if (root is null) { return "no installation root"; }
        // Every input of a session's instance id must be known, or nothing is written.
        if (string.IsNullOrWhiteSpace(machine)) { return "no machine name"; }
        if (!Regex.IsMatch(transaction, @"\A[0-9a-f]{32}\z") || generation <= 0) { return "not a switch's transaction"; }
        var host = self ?? Self();
        time ??= TimeProvider.System;
        if (Pending(root, transaction, generation, host, time.GetUtcNow()) is { } notPending) { return notPending; }
        if (sessions.CaptureStopSafety() is not { } pass) { return "discovery has no complete pass"; }
        if (pass.Held is { } held) { return $"discovery cannot account for every session ({held})"; }
        var listed = new List<SwitchHealthFiles.Session>();
        foreach (var entry in pass.Sessions)
        {
            var (session, process, _, _, _) = entry;
            if (string.IsNullOrEmpty(session.Id)) { return "a session without an id"; }
            if (process is not { Id: > 0 } bound || bound.StartedAt is not { UtcTicks: > 0 } started)
            {
                return $"session {session.Id}: its process is unknown";
            }
            var ticks = started.UtcTicks;
            // How much of its transcript there was, so the new host can tell one that shrank or vanished since.
            listed.Add(new(session.Id, SessionInstance.Id(machine, session.Id, bound.Id, ticks), bound.Id, ticks) { TranscriptLength = entry.TranscriptLength });
        }
        SwitchHealthFiles.Write(root, SwitchHealthFiles.BaselineFile, new SwitchHealthFiles.Baseline(transaction, generation, listed));
        // Recovery or the deadline may have overtaken the switch while discovery was read: then the host does not leave
        // (the baseline left behind is for a switch no longer pending, which the health gate never judges).
        return Pending(root, transaction, generation, host, time.GetUtcNow());
    }

    static (int, long) Self()
    {
        using var process = System.Diagnostics.Process.GetCurrentProcess();
        return (process.Id, process.StartTime.ToUniversalTime().Ticks);
    }

    // Bound to this installation's durable switch transaction (update-txn.json): that id and generation, published,
    // pending health and before its update deadline, with this host as the old pair's host. A retried request reaching
    // the replacement host, or one arriving after recovery has taken over, writes nothing. Null when it is; otherwise why not.
    static string? Pending(string root, string transaction, long generation, (int Pid, long Started) self, DateTimeOffset now)
    {
        var file = new FileInfo(Path.Combine(root, "update-txn.json"));
        // Read only where recovery reads it (UpdateTransaction.Read refuses a reparse point on its path, SlotPointer.NoLinks):
        // a record reached through a link is not the one recovery judges.
        for (string? current = file.FullName; current is not null; current = Path.GetDirectoryName(current))
        {
            FileAttributes attributes;
            try { attributes = File.GetAttributes(current); }
            catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { continue; }
            if ((attributes & FileAttributes.ReparsePoint) != 0) { return "the pending switch cannot be read"; }
        }
        if (!file.Exists) { return "no pending switch"; }
        if (file.Length is <= 0 or > 64 * 1024) { return "the pending switch cannot be read"; }
        try
        {
            byte[] bytes;
            // Read without blocking recovery: sharing delete lets it still replace or clear the record (UpdateTransaction.Read).
            using (var stream = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
            {
                if (stream.Length is <= 0 or > 64 * 1024) { return "the pending switch cannot be read"; }
                bytes = new byte[stream.Length];
                stream.ReadExactly(bytes);
            }
            using var document = JsonDocument.Parse(bytes, new() { AllowDuplicateProperties = false, MaxDepth = 16 });
            var record = document.RootElement;
            if (!(record.ValueKind == JsonValueKind.Object
                && record.TryGetProperty("Transaction", out var id) && id.ValueKind == JsonValueKind.String && id.GetString() == transaction
                && record.TryGetProperty("Generation", out var number) && number.ValueKind == JsonValueKind.Number && number.TryGetInt64(out var g) && g == generation
                && record.TryGetProperty("Phase", out var phase) && phase.ValueKind == JsonValueKind.String && phase.GetString() == "pending-health"))
            {
                return "not this installation's pending switch";
            }
            if (!(record.TryGetProperty("OldPair", out var pair) && pair.ValueKind == JsonValueKind.Object
                && pair.TryGetProperty("HostPid", out var pid) && pid.ValueKind == JsonValueKind.Number && pid.TryGetInt32(out var p) && p == self.Pid
                && pair.TryGetProperty("HostStarted", out var started) && started.ValueKind == JsonValueKind.Number && started.TryGetInt64(out var s) && s == self.Started))
            {
                return "this host is not the pending switch's old host";
            }
            return record.TryGetProperty("UpdateDeadline", out var deadline) && deadline.ValueKind == JsonValueKind.String
                && deadline.TryGetDateTimeOffset(out var by) && now < by
                ? null : "the pending switch is past its update deadline";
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
