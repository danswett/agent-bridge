using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using AgentBridge.Protocol;

namespace AgentBridge.Inbox.Keeper;

// #8288 row 16 (inbox-contract §11.4a, N16a): the headless session's own transcript, as session.history turns. A headless runtime has no
// transcript the host can read, so the keeper keeps one per session, one file in Folder beside its stores. From ACP session/update:
// user_message_chunk is the prompt, agent_message_chunk a response, agent_thought_chunk reasoning, and a tool_call with its updates one tool
// part (by toolCallId). The running turn is held in memory; each completed turn is written whole, atomically, keeping the newest Kept turns,
// each fitted to its budget as a typed session's are. A session/load replay builds a fresh transcript, swapped in only once the load
// succeeds, so a replay never appends to (or duplicates) what was kept. Plan parts are N16b. Callers serialize Begin/Apply/End/replay.
public sealed partial class KeeperTranscript(string folder, Func<DateTimeOffset>? clock = null)
{
    public const string Folder = "transcripts";
    sealed class Building(string id, TurnKind kind, DateTimeOffset at, string? prompt)
    {
        public readonly string Id = id; public readonly TurnKind Kind = kind; public readonly DateTimeOffset At = at;
        public string? Prompt = prompt; public readonly bool Known = prompt is not null;
        public readonly List<HistoryPart> Parts = [];
    }
    readonly Func<DateTimeOffset> clock = clock ?? (() => DateTimeOffset.UtcNow);
    readonly Lock writes = new();
    List<HistoryTurn> kept = [];
    bool limited, replayLimited;
    Building? running;
    List<HistoryTurn>? replayed; // a load's replay, being built
    Building? replaying;
    Snapshot? pending; // the latest completed state, not yet written
    sealed record Snapshot(string Session, List<HistoryTurn> Turns, bool Limited);

    // A live turn: ours (its prompt known) or one the runtime started (Scheduled, its prompt read from user_message_chunk). Its id is the cursor,
    // unique across keeper restarts.
    public void Begin(TurnKind kind, string? prompt = null) => running = new(Guid.NewGuid().ToString("N"), kind, clock(), prompt);
    public bool Running => running is not null;
    public void Apply(JsonElement update)
    {
        if (running is not null) { Add(running, update, replay: false); }
    }
    // Completes the running turn; Flush then writes it, outside the caller's lock.
    public void End(string session)
    {
        if (running is null) { return; }
        Keep(kept, Finish(running));
        running = null;
        pending = new(session, [.. kept], limited);
    }
    public void BeginReplay() => (replayed, replaying) = ([], null);
    public void ApplyReplay(JsonElement update)
    {
        if (replayed is null) { return; }
        var kind = Text(update, "sessionUpdate");
        if (replaying is null || kind == "user_message_chunk" && replaying.Parts.Count > 0)
        {
            if (replaying is not null) { Keep(replayed, Finish(replaying)); }
            replaying = new(Guid.NewGuid().ToString("N"), TurnKind.User, clock(), null);
        }
        Add(replaying, update, replay: true);
    }
    // The load succeeded: its replay is the session's transcript, whatever was kept before.
    public void CommitReplay(string session)
    {
        if (replayed is null) { return; }
        if (replaying is not null) { Keep(replayed, Finish(replaying)); }
        (kept, replayed, replaying, running, limited, replayLimited) = (replayed, null, null, null, replayLimited, false);
        pending = new(session, [.. kept], limited);
    }
    public void AbortReplay() => (replayed, replaying, replayLimited) = (null, null, false);

    // Writes the latest completed state, whole, through a temporary file. A failed write leaves the last good file; the next turn rewrites all.
    public void Flush()
    {
        lock (writes)
        {
            if (Interlocked.Exchange(ref pending, null) is not { } p || !Named(p.Session)) { return; }
            var path = Path.Combine(folder, p.Session + ".json");
            var temp = path + ".tmp";
            try
            {
                Directory.CreateDirectory(folder);
                File.WriteAllBytes(temp, JsonSerializer.SerializeToUtf8Bytes(new TranscriptFile(p.Limited, p.Turns), TranscriptJson.Default.TranscriptFile));
                File.Move(temp, path, overwrite: true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    void Add(Building turn, JsonElement update, bool replay)
    {
        var content = update.ValueKind == JsonValueKind.Object && update.TryGetProperty("content", out var c) ? Text(c, "text") : null;
        switch (Text(update, "sessionUpdate"))
        {
            case "user_message_chunk" when content is not null && (replay || !turn.Known): turn.Prompt += content; break;
            case "agent_message_chunk" when content is not null: Append(turn, HistoryPartKind.Response, content); break;
            case "agent_thought_chunk" when content is not null: Append(turn, HistoryPartKind.Reasoning, content); break;
            case "tool_call" or "tool_call_update" when Text(update, "toolCallId") is { } id:
                var at = turn.Parts.FindIndex(p => p.Kind == HistoryPartKind.Tool && p.Id == id);
                var old = at >= 0 ? turn.Parts[at].Tool : null;
                var status = Text(update, "status") switch { "completed" => ToolStatus.Done, "failed" => ToolStatus.Failed, null => old?.Status ?? ToolStatus.Running, _ => ToolStatus.Running };
                var now = clock();
                var tool = new ToolCall
                {
                    Id = id, Name = Text(update, "title") ?? old?.Name ?? Text(update, "kind") ?? "tool", Status = status, StartedAt = old?.StartedAt ?? now,
                    EndedAt = status == ToolStatus.Running ? null : old?.EndedAt ?? now,
                };
                var part = new HistoryPart { Id = id, Kind = HistoryPartKind.Tool, At = old?.StartedAt ?? now, Tool = tool };
                if (at >= 0) { turn.Parts[at] = part; } else { turn.Parts.Add(part); }
                break;
        }
    }
    // Consecutive chunks of one kind are one part.
    void Append(Building turn, HistoryPartKind kind, string text)
    {
        if (turn.Parts.Count > 0 && turn.Parts[^1] is { } last && last.Kind == kind) { turn.Parts[^1] = last with { Text = last.Text + text }; return; }
        turn.Parts.Add(new() { Id = $"{turn.Id}-{turn.Parts.Count}", Kind = kind, At = clock(), Text = text });
    }
    // The per-field and per-turn limits of session.history, then the turn's byte budget.
    static HistoryTurn Finish(Building turn)
    {
        var parts = new List<HistoryPart>();
        foreach (var p in turn.Parts)
        {
            var max = p.Kind == HistoryPartKind.Response ? HistoryLimits.Response : HistoryLimits.Reasoning;
            var (text, cut) = p.Kind == HistoryPartKind.Tool ? (p.Text, false) : Limits.KeepEnd(p.Text, max);
            parts.Add(cut ? p with { Text = text, Truncated = true } : p);
        }
        var dropped = 0;
        foreach (var (kind, cap) in new[] { (HistoryPartKind.Tool, HistoryLimits.ToolsPerTurn), (HistoryPartKind.Response, HistoryLimits.TextsPerTurn), (HistoryPartKind.Reasoning, HistoryLimits.TextsPerTurn) })
        {
            while (parts.Count(p => p.Kind == kind) > cap) { parts.RemoveAt(parts.FindIndex(p => p.Kind == kind)); dropped++; }
        }
        var prompt = turn.Prompt is { } words ? Limits.KeepStart(words, HistoryLimits.Prompt)! : null;
        return HistoryBudget.Fit(new HistoryTurn
        {
            Kind = turn.Kind, Id = turn.Id, At = turn.At, Parts = parts, PartsMore = dropped > 0 ? dropped : null, Truncated = dropped > 0 ? true : null,
            Prompt = prompt is null ? null : new() { Text = prompt, Truncated = prompt.Length < turn.Prompt!.Length ? true : null },
        });
    }
    void Keep(List<HistoryTurn> turns, HistoryTurn turn)
    {
        turns.Add(turn);
        if (turns.Count <= HistoryLimits.Kept) { return; }
        turns.RemoveRange(0, turns.Count - HistoryLimits.Kept);
        if (ReferenceEquals(turns, kept)) { limited = true; } else { replayLimited = true; }
    }

    // session.history for a headless session: the newest turns before the cursor (a turn id) that fit one page, oldest first. Missing when
    // the keeper never wrote one; a cursor no longer kept is stale.
    public static HistoryResult Read(string folder, string session, string? before, int limit)
    {
        if (!Named(session)) { return HistoryResult.Gone; }
        TranscriptFile? file;
        try
        {
            using var stream = new FileStream(Path.Combine(folder, session + ".json"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            file = JsonSerializer.Deserialize(stream, TranscriptJson.Default.TranscriptFile);
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return HistoryResult.Gone; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return HistoryResult.NotAvailable("keeper transcript unreadable: " + e.GetType().Name); }
        if (file?.Turns is not { } all) { return HistoryResult.NotAvailable("keeper transcript unreadable"); }
        var end = before is null ? all.Count : all.FindIndex(t => t.Id == before);
        if (end < 0) { return HistoryResult.StaleCursor; }
        var newestFirst = all.Take(end).Reverse().Take(Math.Clamp(limit, 1, HistoryLimits.MaxTurns)).ToList();
        var page = newestFirst.Take(newestFirst.Count == 0 ? 0 : HistoryBudget.FitsInPage(newestFirst)).Reverse().ToList();
        return end - page.Count > 0 ? new() { Turns = page, Before = page[0].Id }
            : new() { Turns = page, Start = new() { At = all.FirstOrDefault()?.At, Limited = file.Limited ? true : null } };
    }
    [GeneratedRegex("^[A-Za-z0-9_.-]{1,128}$")] private static partial Regex SessionName();
    static bool Named(string session) => SessionName().IsMatch(session) && session.Trim('.').Length > 0;
    static string? Text(JsonElement e, string name) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}

internal sealed record TranscriptFile(bool Limited, List<HistoryTurn> Turns);

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull, UseStringEnumConverter = true)]
[JsonSerializable(typeof(TranscriptFile))]
internal sealed partial class TranscriptJson : JsonSerializerContext;
