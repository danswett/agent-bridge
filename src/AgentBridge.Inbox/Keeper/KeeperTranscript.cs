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
        public readonly List<Building> Steers = []; // steering admitted into this turn, kept after it at its end
        public bool Steered; // a steer came since the last text part, so the next is a part of its own (#10386)
        public string[]? Before; // a steer's: the ids of the parts its turn held when it was admitted, so what followed is told by order (#10768)
    }
    readonly Func<DateTimeOffset> clock = clock ?? (() => DateTimeOffset.UtcNow);
    readonly Lock writes = new();
    List<HistoryTurn> kept = [];
    int first; // kept[0]'s position in the session, for turn ids
    string? owner; // the session kept is loaded for
    string? unreadable; // a session whose file could not be read, so never written over
    bool limited, replayLimited;
    Building? running;
    DateTimeOffset shown;
    List<HistoryTurn>? replayed; // a load's replay, being built
    Building? replaying;
    Snapshot? pending; // the latest state, not yet written
    Dictionary<string, SteerMark> marks = []; // by steer turn id: the turn it went into and what that held at its admission (#10768)
    sealed record Snapshot(string Session, List<HistoryTurn> Turns, bool Limited, int First, Dictionary<string, SteerMark>? Marks);
    Snapshot Snap(string session, List<HistoryTurn> turns, bool limited, int first)
    {
        marks = marks.Where(m => turns.Any(t => t.Id == m.Key)).ToDictionary();
        return new(session, turns, limited, first, marks.Count > 0 ? new(marks) : null);
    }
    // A turn and the steers admitted into it, each marked with the turn it went into and the parts that turn held then (#10768 review).
    List<HistoryTurn> WithSteers(Building turn, int ordinal)
    {
        var done = Finish(turn, ordinal);
        List<HistoryTurn> turns = [done];
        foreach (var steer in turn.Steers)
        {
            turns.Add(Finish(steer, ordinal + turns.Count));
            marks[turns[^1].Id] = new(done.Id, steer.Before ?? []);
        }
        return turns;
    }

    // A live turn: ours (its prompt known) or one the runtime started (Scheduled, its prompt read from user_message_chunk). From: the prompt's
    // sender, from the envelope's authenticated origin; absent only for the person (a scheduled turn's is the schedule).
    // A prompt longer than Finish keeps is cut here, so the running turn never holds more (#8316 review).
    public void Begin(TurnKind kind, string? prompt = null, UserMessageFrom? from = null)
    {
        var (words, cut) = Head(prompt, HistoryLimits.Prompt);
        (running, shown) = (new(kind, clock(), words, from ?? (kind == TurnKind.Scheduled ? UserMessageFrom.Schedule : null)) { PromptCut = cut }, DateTimeOffset.MinValue);
    }
    public bool Running => running is not null;
    // The running turn is served as it goes (marked running), at most once a second; Flush writes it.
    public void Apply(JsonElement update, string? session = null)
    {
        if (running is null) { return; }
        Add(running, update, replay: false);
        if (session is null || clock() - shown < TimeSpan.FromSeconds(1)) { return; }
        Serve(session);
    }
    // Serves the running turn now, whatever the throttle: before a wait (a permission request) its last chunks are never held back for the
    // whole wait (#9828). Flush writes it.
    public void Serve(string session)
    {
        if (running is null) { return; }
        Own(session);
        shown = clock();
        // The snapshot keeps the newest Kept turns too, running one included, so a page never serves one outside them (#8316 review).
        // Its steering follows it, as End keeps it, so a page reads what was said after a steer as the steer's while it runs (#10386).
        var now = WithSteers(running, first + kept.Count);
        List<HistoryTurn> turns = [.. kept, now[0] with { Running = true }, .. now.Skip(1)];
        var skip = Math.Max(0, turns.Count - HistoryLimits.Kept);
        pending = Snap(session, turns[skip..], limited || skip > 0, first + skip);
    }
    // Steering admitted into the running turn (#8316 review): a notification turn with its sender, kept right after the turn it went into
    // (so the running turn's id never moves), or now when no turn runs. Admission is all it records: it is never runtime evidence.
    public void Steered(string session, string? text, UserMessageFrom? from)
    {
        var (words, cut) = Head(text, HistoryLimits.Prompt);
        var steer = new Building(TurnKind.Notification, clock(), words, from) { PromptCut = cut };
        if (running is not null)
        {
            steer.Before = [.. running.Parts.Select(p => p.Id)];
            running.Steers.Add(steer);
            running.Steered = true;
            if (running.Steers.Count > HistoryLimits.TextsPerTurn) { running.Steers.RemoveAt(0); }
            // Saved at once, so a keeper restarted mid-turn still knows where it came (#10768 review).
            Serve(session);
            return;
        }
        Own(session);
        Keep(kept, Finish(steer, first + kept.Count));
        pending = Snap(session, [.. kept], limited, first);
    }
    // Completes the running turn; Flush then writes it, outside the caller's lock.
    public void End(string session)
    {
        if (running is null) { return; }
        Own(session);
        foreach (var turn in WithSteers(running, first + kept.Count)) { Keep(kept, turn); }
        running = null;
        pending = Snap(session, [.. kept], limited, first);
    }
    // Drops the running turn without keeping it: a prompt that errored before any content goes again, and its retry begins it anew (#9600
    // review). Steering admitted into it is still kept. Once Apply has served it as running, the saved file is rewritten without it.
    public void Abandon(string session)
    {
        if (running is null) { return; }
        var steers = running.Steers;
        running = null;
        if (steers.Count == 0 && shown == DateTimeOffset.MinValue) { return; }
        Own(session);
        foreach (var steer in steers) { Keep(kept, Finish(steer, first + kept.Count)); }
        pending = Snap(session, [.. kept], limited, first);
    }
    // A turn's id (its cursor) is its position in the session and its prompt, so the same turn has the same id when a load rebuilds it.
    static string IdOf(int ordinal, string? prompt) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{ordinal}\n{prompt}")))[..32];
    // What was written for the session, loaded once (a keeper restart starts empty), so a new turn or a shorter replay never drops it.
    void Own(string session)
    {
        if (owner == session) { return; }
        var file = Load(folder, session, out var failed);
        // A file there but unreadable now is never taken for an empty one: nothing is written over it, and the next turn reads it again (#9599 review).
        if (file is null && !ReferenceEquals(failed, HistoryResult.Gone)) { (owner, unreadable, kept, first, limited, marks) = (null, session, [], 0, false, []); return; }
        (owner, unreadable, kept, first, limited, marks) = (session, null, file?.Turns ?? [], file?.First ?? 0, file?.Limited ?? false, file?.Steers ?? []);
    }
    public void BeginReplay() => (replayed, replaying) = ([], null);
    public void ApplyReplay(JsonElement update)
    {
        if (replayed is null) { return; }
        var kind = Text(update, "sessionUpdate");
        // Only history content (a plan included, N16b) makes a turn: a load's commands or usage update never saves an empty one (#9600 review).
        if (kind is not ("user_message_chunk" or "agent_message_chunk" or "agent_thought_chunk" or "tool_call" or "tool_call_update" or "plan")) { return; }
        if (replaying is null || kind == "user_message_chunk" && replaying.Parts.Count > 0)
        {
            if (replaying is not null) { Keep(replayed, Finish(replaying, replayed.Count)); }
            replaying = new(TurnKind.User, clock(), null);
        }
        Add(replaying, update, replay: true);
    }
    // The load succeeded: its replay replaces the turns it covers. Saved turns older than its first (a compacted session replays less) stay,
    // a matching turn keeps its kind, start, sender and id, and every other turn takes its id from its position.
    public void CommitReplay(string session)
    {
        if (replayed is null) { return; }
        if (replaying is not null) { Keep(replayed, Finish(replaying, replayed.Count)); }
        Own(session);
        // Admitted steering is the keeper's own turn: the runtime never replays one, so the overlap is matched on the other turns, and each kept
        // steer stays where it was among them (#9828). A runtime notification (a system notice) has a response, so it is replayed and matched.
        var real = Enumerable.Range(0, kept.Count).Where(i => !Steer(kept[i])).ToList();
        var lowest = Math.Max(0, real.Count - replayed.Count);
        // A turn matches only by its prompt and its response together, and the overlap only where exactly one offset matches: a newer turn
        // with the same prompt, or an ambiguous replay, never overwrites a saved turn (#8316 review). With none the replay follows every saved turn.
        var offsets = Enumerable.Range(lowest, real.Count - lowest).Where(i => real.Skip(i).Zip(replayed).All(z => Same(kept[z.First], z.Second))).Take(2).ToList();
        var at = offsets.Count == 1 ? real[offsets[0]] : kept.Count;
        var merged = kept[..at];
        foreach (var turn in replayed)
        {
            for (; at < kept.Count && Steer(kept[at]); at++) { merged.Add(kept[at]); }
            var same = at < kept.Count && Same(kept[at], turn) ? kept[at] : null;
            if (same is not null) { at++; }
            // A replay carries no sender: a matching saved turn keeps its prompt's provenance (none for the person's own); one never saved
            // (a crash before its turn was written) is unknown, so it is never shown as the person's words.
            var prompt = turn.Prompt is not { } words ? null
                : same?.Prompt is { } saved ? words with { From = saved.From, Label = saved.Label } : words with { From = UserMessageFrom.Other };
            // A matching turn keeps its id: Finish hashed its prompt before the byte budget could shorten it (#8316 review). One a steer went
            // into keeps its saved parts, whose ids say where the steer came (#10768 review).
            var steered = same is not null && marks.Values.Any(m => m.Source == same.Id);
            merged.Add((steered ? Extended(same!, turn, [.. marks.Values.Where(m => m.Source == same!.Id).SelectMany(m => m.Before)]) : turn) with
            {
                Id = same?.Id ?? IdOf(first + merged.Count, turn.Prompt?.Text), Kind = same?.Kind ?? turn.Kind, At = same?.At ?? turn.At, Prompt = prompt,
            });
        }
        for (; at < kept.Count && Steer(kept[at]); at++) { merged.Add(kept[at]); }
        var over = Math.Max(0, merged.Count - HistoryLimits.Kept);
        merged.RemoveRange(0, over);
        (kept, first, limited, replayed, replaying, running, replayLimited) = (merged, first + over, limited || replayLimited || over > 0, null, null, null, false);
        pending = Snap(session, [.. kept], limited, first);
    }
    // One turn, saved and replayed: the same prompt, the same tool calls and the same response. Only what the keeper is known to have cut
    // may differ: a turn saved while running holds the start of both, and a turn that lost parts or a cut response holds less, in order
    // (#8316 review). A cut reasoning part changes neither, so it still needs the same response. So an answer merely containing the saved
    // one ("NOT OK" holding "OK"), or a tool-only turn calling other tools, is never taken for it.
    // A steer: the keeper's notification turn, which never holds a response of its own.
    static bool Steer(HistoryTurn turn) => turn.Kind == TurnKind.Notification && turn.Parts.Count == 0;
    static bool Same(HistoryTurn saved, HistoryTurn replay)
    {
        if (saved.Prompt?.Text != replay.Prompt?.Text) { return false; }
        string[] savedTools = Tools(saved), replayTools = Tools(replay);
        string said = Said(saved), heard = Said(replay);
        if (saved.Running == true) { return replayTools.Take(savedTools.Length).SequenceEqual(savedTools) && heard.StartsWith(said, StringComparison.Ordinal); }
        // Lost parts relax only what may be among them: tools or responses at their cap, or what the byte budget dropped from a turn big
        // enough to be fitted. The budget drops the oldest tools, then reasoning, then earlier responses, so a kept tool or reasoning part
        // means every response is whole. Lost reasoning alone relaxes nothing, so "NOT OK" still never replaces "OK" (#9599 review).
        // Every lost part is counted in PartsMore; Truncated also marks a turn whose prompt or a part was only cut, which loses no part.
        var lost = saved.PartsMore > 0;
        var fitted = lost && ProtocolJson.ByteCount(saved) * 2 >= HistoryLimits.MaxTurnBytes;
        // The budget drops every tool before any other kind, so a fitted turn that still kept a tool lost only tools. One that kept none
        // may have lost only reasoning, and one whose reasoning or responses sit at their cap may have lost only that kind, so its tools
        // stay strict; a mismatch then appends the replay, which may repeat a turn but never overwrites one (#9599 review). Only a cut
        // response, or responses at their cap, relax the answer.
        var lostTools = lost && savedTools.Length >= HistoryLimits.ToolsPerTurn
            || fitted && savedTools.Length > 0
                && Count(saved, HistoryPartKind.Reasoning) < HistoryLimits.TextsPerTurn && Count(saved, HistoryPartKind.Response) < HistoryLimits.TextsPerTurn;
        // A fitted turn that kept no tool and no reasoning may have lost only reasoning, its responses whole, so it does not relax them
        // either (#9815). PartsMore does not say which kind the cap dropped, so responses at their cap count as lost only when no other
        // kind is at its cap too. When it is ambiguous, stay strict: a mismatch appends the replay, which may duplicate but never overwrites.
        var lostSaid = lost && Count(saved, HistoryPartKind.Response) >= HistoryLimits.TextsPerTurn
                && Count(saved, HistoryPartKind.Reasoning) < HistoryLimits.TextsPerTurn && savedTools.Length < HistoryLimits.ToolsPerTurn
            || saved.Parts.Any(p => p.Kind == HistoryPartKind.Response && p.Truncated == true);
        var toolsMatch = lostTools ? Within(savedTools, replayTools) : savedTools.SequenceEqual(replayTools);
        // A finished turn's plan is its last, so the replay ends on the same one; only the budget may have dropped it (#8331 review).
        if (PlanOf(saved) is { } savedPlan ? PlanOf(replay) is not { } replayPlan || !savedPlan.SequenceEqual(replayPlan) : PlanOf(replay) is not null && !fitted)
        {
            return false;
        }
        if (lostSaid)
        {
            return toolsMatch && (said.Length > 0 ? heard.Contains(said, StringComparison.Ordinal) : savedTools.Length > 0 || heard.Length == 0);
        }
        return toolsMatch && said == heard;
    }
    static IReadOnlyList<PlanEntry>? PlanOf(HistoryTurn turn) => turn.Parts.FirstOrDefault(p => p.Kind == HistoryPartKind.Plan)?.Plan;
    static int Count(HistoryTurn turn, HistoryPartKind kind) => turn.Parts.Count(p => p.Kind == kind);
    static string Said(HistoryTurn turn) => string.Concat(turn.Parts.Where(p => p.Kind == HistoryPartKind.Response).Select(p => p.Text));
    static string[] Tools(HistoryTurn turn) => [.. turn.Parts.Where(p => p.Tool is not null).Select(p => p.Tool!.Id)];
    // Every saved tool call, in order, among the replayed ones.
    static bool Within(string[] saved, string[] replay)
    {
        var at = 0;
        foreach (var id in replay) { if (at < saved.Length && saved[at] == id) { at++; } }
        return at == saved.Length;
    }
    // A turn a steer went into, as saved, with only what its replay holds past that: every tool call and its plan, updated, and the words it
    // adds after the saved ones. All of that came after the save, so after each steer saved with it; a new part takes an id no part and no
    // steer's mark (before) holds. Words that go on from a reply begun after every steer, with nothing new between, are that reply.
    static HistoryTurn Extended(HistoryTurn saved, HistoryTurn replay, HashSet<string> before)
    {
        var plan = replay.Parts.LastOrDefault(q => q.Plan is not null);
        var parts = saved.Parts.Select(p => p.Tool is { } t && replay.Parts.FirstOrDefault(q => q.Tool?.Id == t.Id) is { } q ? q with { Id = p.Id, At = p.At }
            : p.Plan is not null && plan is not null ? plan with { Id = p.Id, At = p.At } : p).ToList();
        string Free(string id)
        {
            var free = id;
            for (var i = 1; parts.Any(p => p.Id == free) || before.Contains(free); i++) { free = $"{id}~{i}"; }
            return free;
        }
        foreach (var q in replay.Parts.Where(q => q.Tool is { } t ? !saved.Parts.Any(p => p.Tool?.Id == t.Id) : q == plan && !saved.Parts.Any(p => p.Plan is not null)))
        {
            parts.Add(q with { Id = Free(q.Id) });
        }
        var (dropped, added) = (saved.PartsMore ?? 0, parts.Count > saved.Parts.Count);
        foreach (var (kind, max) in new[] { (HistoryPartKind.Response, HistoryLimits.Response), (HistoryPartKind.Reasoning, HistoryLimits.Reasoning) })
        {
            string Of(HistoryTurn t) => string.Concat(t.Parts.Where(p => p.Kind == kind).Select(p => p.Text));
            var (had, has) = (Of(saved), Of(replay));
            if (has.Length <= had.Length || !has.StartsWith(had, StringComparison.Ordinal)) { continue; }
            if (!added && parts.Count > 0 && parts[^1] is { } last && last.Kind == kind && !before.Contains(last.Id))
            {
                var (whole, over) = Limits.KeepEnd(last.Text + has[had.Length..], max);
                parts[^1] = last with { Text = whole, Truncated = over || last.Truncated == true ? true : null };
                continue;
            }
            var (text, cut) = Limits.KeepEnd(has[had.Length..], max);
            parts.Add(new() { Id = Free("replay"), Kind = kind, At = replay.Parts.Last(p => p.Kind == kind).At, Text = text, Truncated = cut ? true : null });
            added = true;
            if (parts.Count(p => p.Kind == kind) > HistoryLimits.TextsPerTurn) { parts.RemoveAt(parts.FindIndex(p => p.Kind == kind)); dropped++; }
        }
        var truncated = saved.Truncated == true || dropped > 0 || parts.Any(p => p.Truncated == true);
        return HistoryBudget.Fit(saved with { Parts = parts, PartsMore = dropped > 0 ? dropped : null, Truncated = truncated ? true : null, Running = null });
    }
    public void AbortReplay() => (replayed, replaying, replayLimited) = (null, null, false);

    // Writes the latest completed state, whole, through a temporary file. A failed write leaves the last good file; the next turn rewrites all.
    public void Flush()
    {
        lock (writes)
        {
            if (Interlocked.Exchange(ref pending, null) is not { } p || !Named(p.Session) || p.Session == unreadable) { return; }
            var path = Path.Combine(folder, p.Session + ".json");
            var temp = path + ".tmp";
            try
            {
                Directory.CreateDirectory(folder);
                File.WriteAllBytes(temp, JsonSerializer.SerializeToUtf8Bytes(new TranscriptFile(p.Limited, p.Turns, p.First, p.Marks), TranscriptJson.Default.TranscriptFile));
                File.Move(temp, path, overwrite: true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                try { File.Delete(temp); } catch (Exception gone) when (gone is IOException or UnauthorizedAccessException) { }
            }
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
                // Only the part that fits is copied, so a huge chunk is never concatenated whole.
                (var more, turn.PromptCut) = Head(content, HistoryLimits.Prompt - (turn.Prompt?.Length ?? 0));
                turn.Prompt += more;
                break;
            case "agent_message_chunk" when content is not null: Append(turn, HistoryPartKind.Response, content); break;
            case "agent_thought_chunk" when content is not null: Append(turn, HistoryPartKind.Reasoning, content); break;
            case "tool_call" or "tool_call_update" when Text(update, "toolCallId") is { } id:
                var at = turn.Parts.FindIndex(p => p.Kind == HistoryPartKind.Tool && p.Tool?.Id == id);
                var old = at >= 0 ? turn.Parts[at].Tool : null;
                var status = Text(update, "status") switch { "completed" => ToolStatus.Done, "failed" => ToolStatus.Failed, null => old?.Status ?? ToolStatus.Running, _ => ToolStatus.Running };
                var now = clock();
                // ACP's title is the whole command, which drawn as the name filled a phone's screen (#10499): the name is the call's kind, its
                // one line only the agent's description. The title is never kept: history holds no command text.
                var input = update.ValueKind == JsonValueKind.Object && update.TryGetProperty("rawInput", out var raw) ? raw : default;
                var tool = new ToolCall
                {
                    Id = id, Name = Text(update, "kind") ?? old?.Name ?? "tool", Status = status, StartedAt = old?.StartedAt ?? now,
                    Summary = Line(Text(input, "description"), Limits.ToolSummary) ?? old?.Summary,
                    EndedAt = status == ToolStatus.Running ? null : old?.EndedAt ?? now,
                };
                var part = new HistoryPart { Id = at >= 0 ? turn.Parts[at].Id : Unique(turn, id), Kind = HistoryPartKind.Tool, At = old?.StartedAt ?? now, Tool = tool };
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
                // Its own id, so a tool call named "plan" never shares it (#8331 review).
                var planned = new HistoryPart { Id = was >= 0 ? turn.Parts[was].Id : Unique(turn, "plan"), Kind = HistoryPartKind.Plan, At = was >= 0 ? turn.Parts[was].At : clock(), Plan = plan, Truncated = cut ? true : null };
                if (was >= 0) { turn.Parts[was] = planned; } else { turn.Parts.Add(planned); }
                break;
        }
    }
    // Consecutive chunks of one kind are one part. Finish keeps at most max bytes from its end, never more chars than that, so a part holds
    // at most twice that and each chunk copies a bounded string.
    void Append(Building turn, HistoryPartKind kind, string text)
    {
        var steered = turn.Steered;
        turn.Steered = false;
        if (!steered && turn.Parts.Count > 0 && turn.Parts[^1] is { } last && last.Kind == kind)
        {
            var max = kind == HistoryPartKind.Response ? HistoryLimits.Response : HistoryLimits.Reasoning;
            var whole = last.Text + text;
            if (whole.Length <= 2 * max) { turn.Parts[^1] = last with { Text = whole }; return; }
            turn.Parts[^1] = last with { Text = Tail(whole, max), Truncated = true };
            return;
        }
        // A first chunk is bounded as a later one is (#8316 review).
        var cap = kind == HistoryPartKind.Response ? HistoryLimits.Response : HistoryLimits.Reasoning;
        var big = text.Length > 2 * cap;
        Add(turn, new() { Id = Unique(turn, $"r{turn.Added}"), Kind = kind, At = clock(), Text = big ? Tail(text, cap) : text, Truncated = big ? true : null });
    }
    static string Tail(string text, int max)
    {
        var start = text.Length - max;
        if (char.IsLowSurrogate(text[start])) { start++; }
        return text[start..];
    }
    static (string? Text, bool Cut) Head(string? text, int max)
    {
        if (text is null || text.Length <= max) { return (text, false); }
        var end = Math.Max(0, max);
        if (end > 0 && char.IsHighSurrogate(text[end - 1])) { end--; }
        return (text[..end], true);
    }
    // Text parts are numbered and tool parts take the runtime's id; neither may take an id another part of the turn holds.
    static string Unique(Building turn, string id)
    {
        var candidate = id;
        for (var i = 1; turn.Parts.Exists(p => p.Id == candidate); i++) { candidate = $"{id}~{i}"; }
        return candidate;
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
        var promptCut = prompt is not null && (turn.PromptCut || prompt.Length < turn.Prompt!.Length);
        // A turn missing any of its text is truncated, not only one that lost parts (v1-history; #9599 review).
        var truncated = dropped > 0 || promptCut || parts.Any(p => p.Truncated == true);
        return HistoryBudget.Fit(new HistoryTurn
        {
            Kind = turn.Kind, Id = IdOf(ordinal, prompt), At = turn.At, Parts = parts, PartsMore = dropped > 0 ? dropped : null, Truncated = truncated ? true : null,
            Prompt = prompt is null ? null : new() { Text = prompt, Truncated = promptCut ? true : null, From = turn.From },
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
        if (Load(folder, session, out var failed) is not { Turns: { } saved } file) { return failed ?? HistoryResult.NotAvailable("keeper transcript unreadable"); }
        // A steer is kept as a notification turn (Steer), but one with no sender is the person's own message typed while the turn ran: it
        // is served as the person's prompt, never as a notification from an agent.
        var all = Split(saved, file.Steers).Select((t, i) => Steer(saved[i]) && saved[i].Prompt is { From: null or UserMessageFrom.Person } ? t with { Kind = TurnKind.User } : t).ToList();
        var end = before is null ? all.Count : all.FindIndex(t => t.Id == before);
        if (end < 0) { return HistoryResult.StaleCursor; }
        var newestFirst = all.Take(end).Reverse().Take(Math.Clamp(limit, 1, HistoryLimits.MaxTurns)).ToList();
        var page = newestFirst.Take(newestFirst.Count == 0 ? 0 : HistoryBudget.FitsInPage(newestFirst)).Reverse().ToList();
        // Partial: a turn on the page is missing some of its text, as HistoryReader marks it.
        bool? partial = page.Any(t => t.Truncated == true || t.Unreadable == true) ? true : null;
        return end - page.Count > 0 ? new() { Turns = page, Before = page[0].Id, Partial = partial }
            : new() { Turns = page, Start = new() { At = all.FirstOrDefault()?.At, Limited = file.Limited ? true : null }, Partial = partial };
    }
    // The runtime takes a steer into the running turn, but activity starts its next turn there (a user.message, CopilotParser), so what the
    // turn said after the steer's admission is the steer's turn's: otherwise a client draws that reply twice, once above the steer in the turn
    // it went into and once under it as activity's (#10386). What came after is told by order, by the parts the turn held at the steer's
    // admission (its mark), never by time (#10768 review). Split when read, so the saved turn still matches its replay. Several steers in one
    // turn each take what followed them. A turn with no marked steer after it is unchanged.
    static List<HistoryTurn> Split(List<HistoryTurn> saved, Dictionary<string, SteerMark>? marks)
    {
        var turns = saved.ToList();
        if (marks is not { Count: > 0 }) { return turns; }
        for (var i = 0; i < turns.Count; i++)
        {
            var end = i + 1;
            while (end < turns.Count && Steer(turns[end])) { end++; }
            for (var s = end - 1; s > i; s--)
            {
                var (source, steer) = (turns[i], turns[s]);
                if (!marks.TryGetValue(steer.Id, out var mark) || mark.Source != source.Id) { continue; }
                var moved = source.Parts.Where(p => !mark.Before.Contains(p.Id)).ToList();
                if (moved.Count == 0) { continue; }
                turns[i] = source with { Parts = [.. source.Parts.Where(p => mark.Before.Contains(p.Id))] };
                // What its turn lost may have been the steer's, so it says so too; and it fits with its own prompt (#10768 review).
                turns[s] = HistoryBudget.Fit(steer with
                {
                    Parts = moved, Running = source.Running, PartsMore = source.PartsMore,
                    Truncated = steer.Truncated == true || source.Truncated == true || moved.Any(p => p.Truncated == true) ? true : null,
                });
            }
            i = end - 1;
        }
        return turns;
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
    static string? Kept(string? text, int max) => string.IsNullOrWhiteSpace(text) ? null : Limits.KeepStart(text, max);
    static string? Line(string? text, int max) => Kept(string.Join(' ', (text ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)), max);
}

internal sealed record TranscriptFile(bool Limited, List<HistoryTurn> Turns, int First = 0, Dictionary<string, SteerMark>? Steers = null);
// A steer admitted into a running turn: that turn's id and the ids of the parts it held then; what it says after is the steer's (#10768).
internal sealed record SteerMark(string Source, string[] Before);

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull, UseStringEnumConverter = true)]
[JsonSerializable(typeof(TranscriptFile))]
internal sealed partial class TranscriptJson : JsonSerializerContext;
