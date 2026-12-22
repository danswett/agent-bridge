using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using AgentBridge.Protocol;

namespace AgentBridge.Inbox.Keeper;

// #8288 row 16 (inbox-contract §11.4a, N16a): the headless session's own transcript, as session.history turns. A headless runtime has no
// transcript the host can read, so the keeper keeps one per session, one file in Folder beside its stores. From ACP session/update:
// user_message_chunk is the prompt, agent_message_chunk a response, agent_thought_chunk reasoning, and a tool_call with its updates one tool
// part (by toolCallId). The running turn is served as it goes, marked running; each completed turn is written whole, atomically, keeping the
// newest Kept turns, each fitted to its budget as a typed session's are. A session/load replay builds a fresh transcript, merged in only once
// the load succeeds, so a replay never appends to (or duplicates) what was kept, nor shrinks it. A `plan` update is the turn's one Plan part, its latest entries, replaced and never appended (N16b). Callers serialize Begin/Apply/End/replay.
public sealed partial class KeeperTranscript(string folder, Func<DateTimeOffset>? clock = null)
{
    public const string Folder = "transcripts";
    // Bounded as it is built, so a long turn never holds more than its limits keep: the prompt keeps its start, each text part its end,
    // and each kind of part its newest. PromptCut and Dropped remember what went.
    sealed class Building(TurnKind kind, DateTimeOffset at, string? prompt, UserMessageFrom? from = null)
    {
        public readonly TurnKind Kind = kind; public readonly DateTimeOffset At = at; public readonly UserMessageFrom? From = from;
        public string? Prompt = prompt; public readonly bool Known = prompt is not null;
        public readonly List<HistoryPart> Parts = [];
        public bool PromptCut; public int Dropped, Added;
    }
    readonly Func<DateTimeOffset> clock = clock ?? (() => DateTimeOffset.UtcNow);
    readonly Lock writes = new();
    List<HistoryTurn> kept = [];
    int first; // kept[0]'s position in the session, for turn ids
    string? owner; // the session kept is loaded for
    bool limited, replayLimited;
    Building? running;
    DateTimeOffset shown;
    List<HistoryTurn>? replayed; // a load's replay, being built
    Building? replaying;
    Snapshot? pending; // the latest state, not yet written
    sealed record Snapshot(string Session, List<HistoryTurn> Turns, bool Limited, int First);

    // A live turn: ours (its prompt known) or one the runtime started (Scheduled, its prompt read from user_message_chunk). From: the prompt's
    // sender, from the envelope's authenticated origin; absent only for the person (a scheduled turn's is the schedule).
    public void Begin(TurnKind kind, string? prompt = null, UserMessageFrom? from = null) =>
        (running, shown) = (new(kind, clock(), prompt, from ?? (kind == TurnKind.Scheduled ? UserMessageFrom.Schedule : null)), DateTimeOffset.MinValue);
    public bool Running => running is not null;
    // The running turn is served as it goes (marked running), at most once a second; Flush writes it.
    public void Apply(JsonElement update, string? session = null)
    {
        if (running is null) { return; }
        Add(running, update, replay: false);
        if (session is null || clock() - shown < TimeSpan.FromSeconds(1)) { return; }
        Own(session);
        shown = clock();
        pending = new(session, [.. kept, Finish(running, first + kept.Count) with { Running = true }], limited, first);
    }
    // Completes the running turn; Flush then writes it, outside the caller's lock.
    public void End(string session)
    {
        if (running is null) { return; }
        Own(session);
        Keep(kept, Finish(running, first + kept.Count));
        running = null;
        pending = new(session, [.. kept], limited, first);
    }
    // A turn's id (its cursor) is its position in the session and its prompt, so the same turn has the same id when a load rebuilds it.
    static string IdOf(int ordinal, string? prompt) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{ordinal}\n{prompt}")))[..32];
    // What was written for the session, loaded once (a keeper restart starts empty), so a new turn or a shorter replay never drops it.
    void Own(string session)
    {
        if (owner == session) { return; }
        var file = Load(folder, session, out _);
        (owner, kept, first, limited) = (session, file?.Turns ?? [], file?.First ?? 0, file?.Limited ?? false);
    }
    public void BeginReplay() => (replayed, replaying) = ([], null);
    public void ApplyReplay(JsonElement update)
    {
        if (replayed is null) { return; }
        var kind = Text(update, "sessionUpdate");
        if (replaying is null || kind == "user_message_chunk" && replaying.Parts.Count > 0)
        {
            if (replaying is not null) { Keep(replayed, Finish(replaying, replayed.Count)); }
            replaying = new(TurnKind.User, clock(), null);
        }
        Add(replaying, update, replay: true);
    }
    // The load succeeded: its replay replaces the turns it covers. Saved turns older than its first (a compacted session replays less) stay,
    // a matching turn keeps its kind and start, and every turn its id.
    public void CommitReplay(string session)
    {
        if (replayed is null) { return; }
        if (replaying is not null) { Keep(replayed, Finish(replaying, replayed.Count)); }
        Own(session);
        var lowest = Math.Max(0, kept.Count - replayed.Count);
        var at = Enumerable.Range(lowest, kept.Count - lowest).Cast<int?>().FirstOrDefault(i => kept.Skip(i!.Value).Zip(replayed).All(z => z.First.Prompt?.Text == z.Second.Prompt?.Text)) ?? kept.Count;
        // With no overlap established the replay follows every saved turn: it never replaces one it was not shown to cover.
        var merged = kept[..at];
        foreach (var turn in replayed)
        {
            var same = merged.Count < kept.Count && kept[merged.Count].Prompt?.Text == turn.Prompt?.Text ? kept[merged.Count] : null;
            // A replay carries no sender: a matching saved turn keeps its prompt's provenance (none for the person's own); one never saved
            // (a crash before its turn was written) is unknown, so it is never shown as the person's words.
            var prompt = turn.Prompt is not { } words ? null
                : same?.Prompt is { } saved ? words with { From = saved.From, Label = saved.Label } : words with { From = UserMessageFrom.Other };
            merged.Add(turn with { Id = IdOf(first + merged.Count, turn.Prompt?.Text), Kind = same?.Kind ?? turn.Kind, At = same?.At ?? turn.At, Prompt = prompt });
        }
        var over = Math.Max(0, merged.Count - HistoryLimits.Kept);
        merged.RemoveRange(0, over);
        (kept, first, limited, replayed, replaying, running, replayLimited) = (merged, first + over, limited || replayLimited || over > 0, null, null, null, false);
        pending = new(session, [.. kept], limited, first);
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
                File.WriteAllBytes(temp, JsonSerializer.SerializeToUtf8Bytes(new TranscriptFile(p.Limited, p.Turns, p.First), TranscriptJson.Default.TranscriptFile));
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
            case "user_message_chunk" when content is not null && (replay || !turn.Known):
                // Finish keeps at most Prompt bytes from the start, never more chars than that, so more is never held.
                if (turn.PromptCut) { break; }
                turn.Prompt += content;
                if (turn.Prompt.Length > HistoryLimits.Prompt) { (turn.Prompt, turn.PromptCut) = (turn.Prompt[..HistoryLimits.Prompt], true); }
                break;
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
                if (at >= 0) { turn.Parts[at] = part; } else { Add(turn, part); }
                break;
            case "plan" when update.TryGetProperty("entries", out var entries) && entries.ValueKind == JsonValueKind.Array:
                var plan = new List<PlanEntry>();
                var cut = entries.GetArrayLength() > HistoryLimits.PlanEntries;
                foreach (var e in entries.EnumerateArray().Take(HistoryLimits.PlanEntries))
                {
                    var words = Text(e, "content") ?? "";
                    var kept = Limits.KeepStart(words, HistoryLimits.PlanEntry)!;
                    cut |= kept.Length != words.Length;
                    plan.Add(new()
                    {
                        Content = kept,
                        Priority = Text(e, "priority") switch { "high" => PlanEntryPriority.High, "medium" => PlanEntryPriority.Medium, "low" => PlanEntryPriority.Low, null => null, _ => PlanEntryPriority.Unknown },
                        Status = Text(e, "status") switch { "pending" => PlanEntryStatus.Pending, "in_progress" => PlanEntryStatus.InProgress, "completed" => PlanEntryStatus.Completed, null => null, _ => PlanEntryStatus.Unknown },
                    });
                }
                // The turn's one plan part, replaced in place by each update, never appended.
                var was = turn.Parts.FindIndex(p => p.Kind == HistoryPartKind.Plan);
                var planned = new HistoryPart { Id = "plan", Kind = HistoryPartKind.Plan, At = was >= 0 ? turn.Parts[was].At : clock(), Plan = plan, Truncated = cut ? true : null };
                if (was >= 0) { turn.Parts[was] = planned; } else { turn.Parts.Add(planned); }
                break;
        }
    }
    // Consecutive chunks of one kind are one part. Finish keeps at most max bytes from its end, never more chars than that, so a part holds
    // at most twice that and each chunk copies a bounded string.
    void Append(Building turn, HistoryPartKind kind, string text)
    {
        if (turn.Parts.Count > 0 && turn.Parts[^1] is { } last && last.Kind == kind)
        {
            var max = kind == HistoryPartKind.Response ? HistoryLimits.Response : HistoryLimits.Reasoning;
            var whole = last.Text + text;
            if (whole.Length <= 2 * max) { turn.Parts[^1] = last with { Text = whole }; return; }
            var start = whole.Length - max;
            if (char.IsLowSurrogate(whole[start])) { start++; }
            turn.Parts[^1] = last with { Text = whole[start..], Truncated = true };
            return;
        }
        Add(turn, new() { Id = $"r{turn.Added}", Kind = kind, At = clock(), Text = text });
    }
    // A new part. Past its kind's cap the oldest of that kind goes, counted.
    static void Add(Building turn, HistoryPart part)
    {
        turn.Parts.Add(part);
        turn.Added++;
        var cap = part.Kind == HistoryPartKind.Tool ? HistoryLimits.ToolsPerTurn : HistoryLimits.TextsPerTurn;
        if (turn.Parts.Count(p => p.Kind == part.Kind) <= cap) { return; }
        turn.Parts.RemoveAt(turn.Parts.FindIndex(p => p.Kind == part.Kind));
        turn.Dropped++;
    }
    // The per-field and per-turn limits of session.history, then the turn's byte budget.
    static HistoryTurn Finish(Building turn, int ordinal)
    {
        var parts = new List<HistoryPart>();
        foreach (var p in turn.Parts)
        {
            var max = p.Kind == HistoryPartKind.Response ? HistoryLimits.Response : HistoryLimits.Reasoning;
            var (text, cut) = p.Kind is HistoryPartKind.Tool or HistoryPartKind.Plan ? (p.Text, false) : Limits.KeepEnd(p.Text, max);
            parts.Add(cut ? p with { Text = text, Truncated = true } : p);
        }
        var dropped = turn.Dropped;
        foreach (var (kind, cap) in new[] { (HistoryPartKind.Tool, HistoryLimits.ToolsPerTurn), (HistoryPartKind.Response, HistoryLimits.TextsPerTurn), (HistoryPartKind.Reasoning, HistoryLimits.TextsPerTurn) })
        {
            while (parts.Count(p => p.Kind == kind) > cap) { parts.RemoveAt(parts.FindIndex(p => p.Kind == kind)); dropped++; }
        }
        var prompt = turn.Prompt is { } words ? Limits.KeepStart(words, HistoryLimits.Prompt)! : null;
        return HistoryBudget.Fit(new HistoryTurn
        {
            Kind = turn.Kind, Id = IdOf(ordinal, prompt), At = turn.At, Parts = parts, PartsMore = dropped > 0 ? dropped : null, Truncated = dropped > 0 ? true : null,
            Prompt = prompt is null ? null : new() { Text = prompt, Truncated = turn.PromptCut || prompt.Length < turn.Prompt!.Length ? true : null, From = turn.From },
        });
    }
    void Keep(List<HistoryTurn> turns, HistoryTurn turn)
    {
        turns.Add(turn);
        if (turns.Count <= HistoryLimits.Kept) { return; }
        var over = turns.Count - HistoryLimits.Kept;
        turns.RemoveRange(0, over);
        if (ReferenceEquals(turns, kept)) { (limited, first) = (true, first + over); } else { replayLimited = true; }
    }

    // session.history for a headless session: the newest turns before the cursor (a turn id) that fit one page, oldest first. Missing when
    // the keeper never wrote one; a cursor no longer kept is stale.
    public static HistoryResult Read(string folder, string session, string? before, int limit)
    {
        if (!Named(session)) { return HistoryResult.Gone; }
        if (Load(folder, session, out var failed) is not { Turns: { } all } file) { return failed ?? HistoryResult.NotAvailable("keeper transcript unreadable"); }
        var end = before is null ? all.Count : all.FindIndex(t => t.Id == before);
        if (end < 0) { return HistoryResult.StaleCursor; }
        var newestFirst = all.Take(end).Reverse().Take(Math.Clamp(limit, 1, HistoryLimits.MaxTurns)).ToList();
        var page = newestFirst.Take(newestFirst.Count == 0 ? 0 : HistoryBudget.FitsInPage(newestFirst)).Reverse().ToList();
        return end - page.Count > 0 ? new() { Turns = page, Before = page[0].Id }
            : new() { Turns = page, Start = new() { At = all.FirstOrDefault()?.At, Limited = file.Limited ? true : null } };
    }
    static TranscriptFile? Load(string folder, string session, out HistoryResult? failed)
    {
        failed = null;
        try
        {
            using var stream = new FileStream(Path.Combine(folder, session + ".json"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return JsonSerializer.Deserialize(stream, TranscriptJson.Default.TranscriptFile);
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { failed = HistoryResult.Gone; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { failed = HistoryResult.NotAvailable("keeper transcript unreadable: " + e.GetType().Name); }
        return null;
    }
    [GeneratedRegex("^[A-Za-z0-9_.-]{1,128}$")] private static partial Regex SessionName();
    static bool Named(string session) => SessionName().IsMatch(session) && session.Trim('.').Length > 0;
    static string? Text(JsonElement e, string name) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}

internal sealed record TranscriptFile(bool Limited, List<HistoryTurn> Turns, int First = 0);

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull, UseStringEnumConverter = true)]
[JsonSerializable(typeof(TranscriptFile))]
internal sealed partial class TranscriptJson : JsonSerializerContext;
