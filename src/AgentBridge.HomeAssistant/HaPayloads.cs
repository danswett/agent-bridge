using System.Globalization;
using System.Text.Json.Nodes;
using AgentBridge.Protocol;

namespace AgentBridge.HomeAssistant;

// What goes into the state and attribute topics for a host's sessions, usage and machine, in
// the shapes agent-ha-bridge's daemon publishes them. Where the daemon builds a value from
// state the host keeps differently (it reads transcripts itself; the host has Session), the
// mapping is here and says which daemon function it stands in for.
public static class HaPayloads
{
    // ResponseMaxChars and ReasoningMaxChars (hooks/agent-bridge-daemon.ps1), and the activity
    // trail's depth, which doubles with Detailed activity because thoughts join it.
    public const int ResponseMaxChars = 6000;
    public const int ReasoningMaxChars = 4000;
    public const int HistoryDepth = 12;
    public const int HistoryDepthDetailed = 24;
    public const string TruncatedNote = "\n\n_(truncated - see terminal)_";
    // The subagents attribute (docs/design/subagents.md §7): the first entries of the session's
    // list, running ones first. Each is bounded by the protocol's own limits, so five stay a few
    // KiB, far inside Home Assistant's 16 KiB for a state's attributes, however many there are.
    public const int SubagentsShown = 5;

    // Remove-CopilotTemplateMarkup. A session's name comes from its task or its folder, which
    // anyone can choose, and Home Assistant renders templates in the text a dashboard shows:
    // the delimiters are broken with a zero-width space so the text reads the same but is inert.
    // After every "{" that a "{", "%" or "#" follows, not once per pair: string.Replace does not
    // overlap, so "{{{ states('person.me') }}" came out "{\u200B{{ …" with a live "{{" in it,
    // and a delegate's name reached a push title that way (#263's security review). The
    // daemon's function has the same gap, so such a name differs from its output here.
    public static string NeutraliseTemplates(string text)
    {
        if (string.IsNullOrEmpty(text)) { return text; }
        var b = new System.Text.StringBuilder(text.Length + 8);
        for (var i = 0; i < text.Length; i++)
        {
            b.Append(text[i]);
            if (text[i] == '{' && i + 1 < text.Length && text[i + 1] is '{' or '%' or '#') { b.Append('\u200B'); }
        }
        return b.ToString();
    }

    // Get-CopilotSessionDisplay, Get-ClaudeSessionDisplay and Get-CodexSessionDisplay: the
    // device name, which is also the card's title. Copilot's is its workspace name (the host's
    // title for it); Claude's and Codex's is their folder. Capped at 120 before neutralising.
    public static string SessionName(Session s)
    {
        var shortId = s.Id[..Math.Min(8, s.Id.Length)];
        var name = s.Agent switch
        {
            AgentKind.Claude => "Claude: " + (Leaf(s.Cwd) ?? shortId),
            AgentKind.Codex => "Codex: " + (Leaf(s.Cwd) ?? shortId),
            _ => "Copilot: " + (string.IsNullOrWhiteSpace(s.Title) ? shortId : s.Title.Trim().Trim('"', '\'')),
        };
        if (name.Length > 120) { name = name[..117] + "..."; }
        return NeutraliseTemplates(name);
    }

    static string? Leaf(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) { return null; }
        var trimmed = path.TrimEnd('/', '\\');
        var leaf = trimmed[(trimmed.LastIndexOfAny(['/', '\\']) + 1)..];
        return string.IsNullOrWhiteSpace(leaf) ? null : leaf;
    }

    // Get-DaemonEntryKind as published in a session descriptor.
    public static string Kind(AgentKind agent) => agent switch
    {
        AgentKind.Claude => "claude",
        AgentKind.Codex => "codex",
        _ => "copilot",
    };

    // The status sensor's state, from Set-CopilotMqttStatus's vocabulary. A session idle on its
    // own turn but still waiting for background agents or commands it started reads "agents"
    // or "shell", which the card shows in words and not as idle.
    //
    // Over it, what the host says is wrong with the session (Session.attention, #800), in the
    // words and order of the clients' status rules (App.Core StatusRules, AuthState): a session
    // whose agent needs sign-in, whose turn ended on an error or that has stopped answering is
    // never "idle" or "working" here. The host keeps its status truthful underneath (idle after a
    // failed turn), so on main HA read a signed-out session as idle beside the last turn's reply.
    // The card shows the state as it is, so these are the words a person reads.
    public static string Status(Session s)
    {
        var a = s.Attention;
        if (a is null || s.Status == SessionStatus.Ending) { return BaseStatus(s); }
        // The session's own question first (rule 1); a delegate's comes after sign-in (rule 2).
        if (s.Status == SessionStatus.Waiting && (s.WaitingOn ?? s.Question?.Agent) is null) { return "waiting"; }
        if (a.Kind == AttentionKind.SignInNeeded) { return a.Recovery == RecoveryState.Pending ? SignInConfirming : NeedsSignIn; }
        if (s.Status == SessionStatus.Waiting) { return "waiting"; }
        if (a.Kind == AttentionKind.NotResponding) { return NotResponding; }
        if (s.Status == SessionStatus.Working) { return "working"; }
        // Error, and a kind this connector does not know, which the protocol reads as an error.
        return ErrorWords(a.ErrorClass);
    }

    public const string NeedsSignIn = "Needs sign-in";
    public const string SignInConfirming = "Signed in · waiting for the session to confirm";
    public const string NotResponding = "Not responding";

    // AuthState.ErrorWords: a class without words of its own, or none, is "Agent error".
    public static string ErrorWords(ErrorClass? errorClass) => errorClass switch
    {
        Protocol.ErrorClass.Auth => "Not authorised",
        Protocol.ErrorClass.Rate => "Rate limited",
        _ => "Agent error",
    };

    // The status as the session's own state has it, without its attention: what End session
    // judges an idle session by, as the host itself does.
    public static string BaseStatus(Session s) => s.Status switch
    {
        SessionStatus.Working => "working",
        SessionStatus.Waiting => "waiting",
        SessionStatus.Ending => "ending",
        _ when s.Activity.Background is { Agents: > 0 } => "agents",
        _ when s.Activity.Background is { Shells: > 0 } => "shell",
        _ => "idle",
    };

    // The status sensor's attributes: Add-DaemonTuningAttributes over session, machine,
    // process_id and updated. Settings and counts that are empty or zero are left out, so the
    // card can tell "not known" from a value and never says "0 compactions". attention is added
    // only while the host sets it, so any other session's attributes are exactly the daemon's.
    public static JsonObject StatusAttributes(Session s, string sessionName, string machineName, DateTimeOffset now)
    {
        var a = new JsonObject
        {
            ["session"] = sessionName,
            ["machine"] = machineName,
        };
        if (s.ProcessId is { } pid) { a["process_id"] = pid; }
        if (s.TranscriptBytes is { } bytes) { a["transcript_bytes"] = bytes; }
        if (s.TranscriptBytesUnavailable is { } unavailable) { a["transcript_bytes_unavailable"] = unavailable; }
        if (s.TranscriptObservation is { } observation) { a["transcript_observation"] = System.Text.Json.JsonSerializer.SerializeToNode(observation, ProtocolJson.Options); }
        a["updated"] = Stamp(now);
        if (!string.IsNullOrWhiteSpace(s.Model)) { a["model"] = s.Model; }
        if (s.Activity.Background is { Agents: > 0 } b) { a["background_agents"] = b.Agents; }
        if (s.Activity.Background is { Shells: > 0 } sh) { a["background_shells"] = sh.Shells; }
        if (s.Activity.Compactions is > 0 and var c) { a["compactions"] = c; }
        if (Attention(s.Attention) is { } attention) { a["attention"] = attention; }
        // #8439 part 4: a headless session's keeper release (validated at registration), and why an older one is still running.
        if (s.Keeper is { } keeper)
        {
            a["keeper_release"] = keeper.Release ?? "unknown";
            if (keeper.WaitingForIdle) { a["keeper_refresh"] = "older release, waiting for idle"; }
            if (keeper.Deaf) { a["keeper_deaf"] = "turn open, nothing heard from the agent for 7+ min"; }
        }
        return a;
    }

    static readonly string[] Providers = ["github", "anthropic", "openai"];

    // Session.attention for an automation or a card to read: kind (sign_in_needed, error or
    // not_responding, §3 of #800's 6646501884), error_class for an error, provider for a sign-in,
    // the host's own sentence and when it began. Never the account, a sign-in code or URL, or the
    // agent's words: message is composed by the host from fixed templates (AgentErrors.Template,
    // #841). A value this connector does not know makes no claim, as on the clients: an unknown
    // kind is an error, an unknown class "other", and a provider not one of the three is left out.
    public static JsonObject? Attention(Attention? a)
    {
        if (a is null) { return null; }
        var o = new JsonObject
        {
            ["kind"] = a.Kind switch
            {
                AttentionKind.SignInNeeded => "sign_in_needed",
                AttentionKind.NotResponding => "not_responding",
                _ => "error",
            },
        };
        if (a.Kind is not (AttentionKind.SignInNeeded or AttentionKind.NotResponding))
        {
            o["error_class"] = a.ErrorClass switch
            {
                Protocol.ErrorClass.Auth => "auth",
                Protocol.ErrorClass.Rate => "rate",
                Protocol.ErrorClass.Quota => "quota",
                Protocol.ErrorClass.Model => "model",
                Protocol.ErrorClass.Network => "network",
                _ => "other",
            };
        }
        if (a.Kind == AttentionKind.SignInNeeded && a.Provider is { } provider && Providers.Contains(provider)) { o["provider"] = provider; }
        if (Message(a.Message) is { } message) { o["message"] = message; }
        o["since"] = Stamp(a.Since);
        return o;
    }

    // The host's sentence on one line, within the protocol's limit, its template markup broken as
    // a session's name is: Home Assistant renders templates in what a dashboard shows.
    static string? Message(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) { return null; }
        var one = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (one.Length > Limits.AttentionMessage) { one = SafeCut(one, Limits.AttentionMessage - 3) + "..."; }
        return NeutraliseTemplates(one);
    }

    // A session whose agent needs a person to sign it in again: not one signed in and waiting for
    // the session to confirm (recovery pending), which needs nobody.
    public static bool NeedsPerson(Session s) => s.Attention is { Kind: AttentionKind.SignInNeeded } a && a.Recovery != RecoveryState.Pending;

    // A session that looks stuck (#687), decided on data, never on how long it has been in error:
    // Not responding as the host already decides it, or the wedge the host recognised from Copilot
    // CLI's own "did not acknowledge/complete" error (AgentErrors.HostWedgeMessage). Any later event
    // or acknowledgement replaces the attention, so the session stops being stuck at once. Never one
    // with a question open: it is waiting on the person.
    public static bool Stuck(Session s) => s.Question is null && s.Attention is { } a && (a.Kind == AttentionKind.NotResponding || IsHostWedge(s));

    // Only the recognised wedge is one the CLI never recovers from by itself; Not responding may pass.
    public static bool IsHostWedge(Session s) =>
        s.Attention is { Kind: AttentionKind.Error } a && (a.Agent ?? s.Agent) == AgentKind.Copilot
        && string.Equals(a.Message, AgentBridge.Host.Core.Parsing.AgentErrors.HostWedgeMessage, StringComparison.Ordinal);

    // A turn that ended on an error or a failed sign-in did not finish (#845; PushNotifier.Failed):
    // the reply beside it is the turn before's. A kind not known here is an error.
    public static bool Failed(Session s) => s.Attention is { Kind: not AttentionKind.NotResponding };

    // The activity sensor's state: what the session is doing in a line, cut to Home Assistant's
    // 255 characters (Set-CopilotMqttActivity). "Running: <tool>" and a reply's first line are
    // the daemon's own wording (Get-ActivityFromEvents); "Thinking" is its word for a working
    // session with nothing newer to say.
    public static string ActivitySummary(Session s)
    {
        string summary;
        if (s.Activity.CurrentTool is { Status: ToolStatus.Running } tool) { summary = "Running: " + tool.Name; }
        else if (FirstLine(MainResponse(s.Activity)) is { } line) { summary = line; }
        else if (s.Status == SessionStatus.Working) { summary = "Thinking"; }
        else { summary = "Idle"; }
        return CapState(summary);
    }

    public static string CapState(string text) =>
        text.Length > HaContract.StateMaxChars ? SafeCut(text, HaContract.StateMaxChars - 3) + "..." : text;

    // The main agent's own response and reasoning (docs/design/subagents.md §5, §7): own's for a
    // field source attributes to a sub-agent, else the top-level text, else own's when the host
    // has the main agent's only from its skim. The card is the main agent's, so a delegate's line
    // never stands in for its answer; agent-ha-bridge's card shows whichever wrote last.
    public static string? MainResponse(Activity a)
    {
        // The budget dropped the main agent's reply, keeping only that it had one: said, never
        // left blank and never filled with the delegate's (#175). The connector reads sessions
        // before that budget, so this is a guard.
        var own = a.Own?.Response ?? (a.Own?.ResponseTruncated == true ? OwnResponseDropped : null);
        return a.Source?.Response is null ? a.Response ?? own : own;
    }

    public const string OwnResponseDropped = "_(the main agent's reply is too long to show here - see terminal)_";

    public static string? MainReasoning(Activity a) => a.Source?.Reasoning is null ? a.Reasoning ?? a.Own?.Reasoning : a.Own?.Reasoning;

    // Inline agents show their thinking in the reply stream, in order; anything else keeps a
    // separate reasoning expander (InlineReasoning in hooks/daemon-agents.ps1).
    public static bool InlineReasoning(AgentKind agent) => agent is AgentKind.Copilot or AgentKind.Claude or AgentKind.Codex;

    // The activity sensor's attributes for a session: the daemon's activity detail (session,
    // machine, verbose, updated, driver, history) with the card's text added as
    // Add-DaemonCardText does. driver is "human" until replies and launches arrive through
    // this host (docs/ha-connector.md, later PRs). thinking says the newest line is the
    // reasoning rather than the reply; the connector knows which changed last, and without it
    // the reasoning is newest only while there is no reply at all.
    public static JsonObject ActivityAttributes(Session full, string sessionName, string machineName, bool verbose, DateTimeOffset now, string driver = "human", bool? thinking = null, string? answerConsumedAt = null)
    {
        var detail = new JsonObject
        {
            ["session"] = sessionName,
            ["machine"] = machineName,
            ["verbose"] = verbose,
            ["updated"] = Stamp(now),
            ["driver"] = driver,
            ["history"] = History(full, verbose),
        };
        var response = MainResponse(full.Activity);
        var reasoning = MainReasoning(full.Activity);
        var isThinking = !string.IsNullOrWhiteSpace(reasoning) && (thinking ?? string.IsNullOrWhiteSpace(response));
        AddCardText(detail, InlineReasoning(full.Agent), verbose, response, isThinking ? reasoning : response, isThinking, reasoning);
        // Add-DaemonAnswerStamp: the reply-card publish last used, on every update, so a card
        // that sent it can tell it was.
        if (!string.IsNullOrWhiteSpace(answerConsumedAt)) { detail["answer_consumed_at"] = answerConsumedAt; }
        // The least the delegates take, an empty list and the count, is reserved before the card is
        // fitted: a card fitted to the budget alone left them over it (found in review). They then
        // take what room is left, and at worst come back to exactly this.
        if (SubagentCount(full) > 0) { detail["subagents"] = new JsonArray(); detail["subagents_more"] = SubagentCount(full); }
        FitCard(detail);
        AddSubagents(detail, full);
        return detail;
    }

    static int SubagentCount(Session s) => (s.Subagents?.Count ?? 0) + (s.SubagentsMore ?? 0);

    static int Bytes(JsonObject o) => System.Text.Encoding.UTF8.GetByteCount(HaContract.Serialize(o));

    // Home Assistant keeps no more than 16 KiB of a state's attributes, and agent-ha-bridge's own
    // layout can pass that: the reply goes in both response (to 6000 characters) and, its first
    // line whole, in the trail, and JSON escaping can double either (found in review, #175, once
    // the connector read sessions before the protocol budget). Only a card over the budget is
    // touched, so any other is exactly the daemon's. First the trail: its long lines cut as the
    // activity state is, since response already shows them, then its oldest lines; then the
    // reasoning expander; then the shown text itself, its start kept with the truncation note,
    // as the daemon cuts it.
    internal static void FitCard(JsonObject detail)
    {
        if (Bytes(detail) <= ActivityAttributesBudget) { return; }
        if (detail["history"] is JsonArray history)
        {
            var lines = history.Select(h => CapState(h!.GetValue<string>())).ToList();
            detail["history"] = new JsonArray([.. lines.Select(l => (JsonNode)l)]);
            // Then its oldest lines, the newest kept longest (found in review: 24 long multibyte
            // tool names fill the budget on their own).
            while (Bytes(detail) > ActivityAttributesBudget && lines.Count > 0)
            {
                lines.RemoveAt(0);
                detail["history"] = new JsonArray([.. lines.Select(l => (JsonNode)l)]);
            }
            if (Bytes(detail) <= ActivityAttributesBudget) { return; }
        }
        foreach (var (key, note) in new[] { ("reasoning", "\u2026"), ("response", TruncatedNote) })
        {
            if (detail[key]?.GetValue<string>() is not { } text) { continue; }
            var body = text.EndsWith(note, StringComparison.Ordinal) ? text[..^note.Length] : text;
            string Cut(int n) => SafeCut(body, n).TrimEnd() + note;
            // The longest start that fits, found by halving.
            int lo = 0, hi = body.Length;
            while (lo < hi)
            {
                var mid = (lo + hi + 1) / 2;
                detail[key] = Cut(mid);
                if (Bytes(detail) <= ActivityAttributesBudget) { lo = mid; } else { hi = mid - 1; }
            }
            detail[key] = Cut(lo);
            if (Bytes(detail) <= ActivityAttributesBudget) { return; }
        }
    }

    // The first n characters, never half a surrogate pair.
    static string SafeCut(string text, int n) =>
        n >= text.Length ? text : text[..(n > 0 && char.IsHighSurrogate(text[n - 1]) ? n - 1 : n)];

    // An addition to agent-ha-bridge's attributes, only on a session that has sub-agents: what
    // its delegates are doing, so the main agent's text can stay its own. subagents_more counts
    // the entries left out, here or by the host. The card draws neither yet.
    //
    // Budgeted against everything else the attributes carry, never at its cost: a 6000-character
    // reply in both response and history plus five delegates at their limits came to over 17 KiB
    // (found in review), and Home Assistant keeps no more than 16 KiB of a state's attributes. So
    // the lines go first, then entries from the end, each counted in subagents_more. A session
    // whose card text alone fills the budget publishes an empty list and the count, which still
    // says it has delegates.
    internal static void AddSubagents(JsonObject detail, Session full)
    {
        var list = full.Subagents ?? [];
        if (SubagentCount(full) == 0) { return; }
        var entries = new List<JsonObject>();
        foreach (var a in list.Take(SubagentsShown))
        {
            var entry = new JsonObject
            {
                // Cleaned again (#263): the host already has, but cards and automations that know
                // nothing of delegates read this, so it does not rely on where the session came from.
                ["name"] = NeutraliseTemplates(DelegateName.Clean(a.Name) ?? ""),
                ["status"] = a.Status.ToString().ToLowerInvariant(),
            };
            if (Limits.KeepEnd(Flatten(a.Line), Limits.SubagentLine).Text is { Length: > 0 } line) { entry["line"] = NeutraliseTemplates(line); }
            entries.Add(entry);
        }
        void Put()
        {
            detail["subagents"] = new JsonArray([.. entries.Select(e => (JsonNode)e.DeepClone())]);
            var more = list.Count - entries.Count + (full.SubagentsMore ?? 0);
            if (more > 0) { detail["subagents_more"] = more; } else { detail.Remove("subagents_more"); }
        }
        bool Fits() => System.Text.Encoding.UTF8.GetByteCount(HaContract.Serialize(detail)) <= ActivityAttributesBudget;
        Put();
        if (!Fits())
        {
            foreach (var e in entries) { e.Remove("line"); }
            Put();
        }
        while (!Fits() && entries.Count > 0)
        {
            entries.RemoveAt(entries.Count - 1);
            Put();
        }
    }

    // What the activity attributes may come to with the delegates in them: Home Assistant's 16 KiB,
    // less room for what is laid over them later (End session's hint) and the attributes Home
    // Assistant adds itself (friendly_name, icon).
    public const int ActivityAttributesBudget = 15 * 1024;

    static string Flatten(string? text) => string.IsNullOrWhiteSpace(text) ? "" : string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    // Add-DaemonCardText, from the remembered text: the response (or, for an inline agent with
    // Detailed activity on, the newest line of either kind, with response_kind saying which),
    // and for an agent that does not interleave, the reasoning expander when Detailed is on.
    internal static void AddCardText(JsonObject detail, bool inline, bool verbose, string? lastResponse, string? lastMessage, bool lastIsThinking, string? lastReasoning)
    {
        var shown = lastResponse ?? "";
        var kind = "text";
        if (inline && verbose && !string.IsNullOrWhiteSpace(lastMessage))
        {
            shown = lastMessage;
            if (lastIsThinking) { kind = "reasoning"; }
        }
        if (!string.IsNullOrWhiteSpace(shown))
        {
            if (shown.Length > ResponseMaxChars) { shown = shown[..ResponseMaxChars].TrimEnd() + TruncatedNote; }
            detail["response"] = shown;
            detail["response_kind"] = kind;
        }
        if (verbose && !inline && !string.IsNullOrWhiteSpace(lastReasoning))
        {
            var reasoning = lastReasoning;
            if (reasoning.Length > ReasoningMaxChars) { reasoning = reasoning[..ReasoningMaxChars].TrimEnd() + "\u2026"; }
            detail["reasoning"] = reasoning;
        }
    }

    // The activity trail, in the daemon's words: "Reading your message" when the turn began
    // with one, "Running: <tool>" per tool call, a thought line with Detailed activity on, and
    // the reply's first line. Newest last, as deep as the daemon keeps it.
    static JsonArray History(Session full, bool verbose)
    {
        var items = new List<string>();
        if (!string.IsNullOrWhiteSpace(full.Activity.UserMessage)) { items.Add("Reading your message"); }
        foreach (var tool in full.Activity.History ?? []) { items.Add("Running: " + tool.Name); }
        if (verbose && ThoughtLine(MainReasoning(full.Activity)) is { Length: > 0 } thought) { items.Add(thought); }
        if (FirstLine(MainResponse(full.Activity)) is { } line) { items.Add(line); }
        var depth = verbose ? HistoryDepthDetailed : HistoryDepth;
        return [.. items.Skip(Math.Max(0, items.Count - depth)).Select(i => (JsonNode)i)];
    }

    // Get-BridgeThoughtLine: a thought as one line of the trail, its heading markup off.
    public static string ThoughtLine(string? text, int maxChars = 120)
    {
        if (string.IsNullOrWhiteSpace(text)) { return ""; }
        var first = text.Replace("\r", "").Split('\n').FirstOrDefault(l => !string.IsNullOrWhiteSpace(l));
        if (first is null) { return ""; }
        var line = first.Trim();
        line = System.Text.RegularExpressions.Regex.Replace(line, @"^\s*#{1,6}\s+", "");
        line = System.Text.RegularExpressions.Regex.Replace(line, @"^\*\*(.+?)\*\*\s*$", "$1");
        line = line.Trim();
        if (line.Length == 0) { return ""; }
        if (line.Length > maxChars) { line = line[..Math.Max(1, maxChars - 1)].TrimEnd() + "\u2026"; }
        return "Thinking: " + line;
    }

    static string? FirstLine(string? text) =>
        string.IsNullOrWhiteSpace(text) ? null : text.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0);

    // What the launch card serves, for its capability flags: whether there is a card, and its
    // profile (Agency with profiles), resume (any agent) and agent (more than one) rows.
    public sealed record LaunchRows(bool Profile, bool Resume, bool Agent);

    // The capability flags a machine's session list carries (Get-DaemonLaunchCapabilities). A
    // peer rendering the shared dashboard draws only the rows a machine says it serves: the launch
    // card's when the host launches here, and the Detailed activity switch only when the helper is
    // there to draw. launchRequest says an agent's launch request (#227) is read: a number, so the
    // contract can change shape without an older reader taking it for the same thing.
    public static JsonObject Capabilities(bool detailed, bool dev, LaunchRows? launch = null) => new()
    {
        ["newSession"] = launch is not null,
        ["profile"] = launch?.Profile == true,
        ["resume"] = launch?.Resume == true,
        ["agent"] = launch?.Agent == true,
        ["tuning"] = launch is not null,
        ["permissions"] = launch is not null,
        ["launchRequest"] = launch is not null ? 1 : 0,
        ["detailed"] = detailed,
        ["resumeShare"] = false,
        ["dev"] = dev,
        ["fleet"] = "",
    };

    public sealed record Descriptor(string Name, string Machine, string Node, string Kind);

    // Publish-CopilotMqttGlobalStatus's attributes. discoveryHeld is what holds the host's
    // discovery, as Get-DaemonDiscoveryHoldSummary words it for the status line, or "".
    public static JsonObject GlobalAttributes(IEnumerable<Descriptor> sessions, string machineName, string slug, JsonObject     capabilities, DateTimeOffset now, string discoveryHeld = "", JsonObject? load = null)
    {
            var attributes = new JsonObject
            {
        ["sessions"] = new JsonArray([.. sessions.Select(d => (JsonNode)new JsonObject
        {
            ["name"] = d.Name,
            ["machine"] = d.Machine,
            ["node"] = d.Node,
            ["kind"] = d.Kind,
        })]),
        ["machine"] = machineName,
        ["machine_slug"] = slug,
        ["capabilities"] = capabilities,
        ["resumable"] = new JsonArray(),
        ["discovery_held"] = discoveryHeld,
        ["updated"] = Stamp(now),
        };
        if (load is not null) { attributes["load"] = load; }
        return attributes;
    }

    // The fleet load record's attributes (#1587): exactly the v1 keys, machine totals only. Unknown
    // figures are null, never 0; observedAt is the sample time, not the publish time.
    public static JsonObject FleetLoad(AgentBridge.Host.Core.Load.FleetLoadRecord r) => new()
    {
        ["version"] = r.Version,
        ["machine"] = r.Machine,
        ["observedAt"] = r.ObservedAt.ToString("o", System.Globalization.CultureInfo.InvariantCulture),
        ["cpuPercent"] = r.CpuPercent,
        ["cpuPeakPercent"] = r.CpuPeakPercent,
        ["cores"] = r.Cores,
        ["availableMemoryMiB"] = r.AvailableMemoryMiB,
        ["sessions"] = r.Sessions,
        ["runQueue"] = r.RunQueue,
        ["runQueueAvg"] = r.RunQueueAvg,
        ["runQueueMax"] = r.RunQueueMax,
    };

    // The sessions sensor's resource figures (#1150): counts, percentages and byte sizes only, keyed
    // by the node ids the sensor already lists. Unknown figures are null, never zero. Held back from
    // the sensor until Compliance clears it (HaConnectorOptions.PublishLoad).
    public static JsonObject Load(AgentBridge.Host.Core.Load.ProcessLoadReport report, IReadOnlyDictionary<string, string> nodeBySession)
    {
        var sessions = new JsonObject();
        foreach (var (id, s) in report.Sessions)
        {
            if (!nodeBySession.TryGetValue(id, out var node)) { continue; }
            sessions[node] = new JsonObject
            {
                ["state"] = s.State.ToString().ToLowerInvariant(),
                ["processes"] = s.Processes,
                ["cpu_percent"] = s.CpuPercent,
                ["working_set_bytes"] = s.WorkingSetBytes,
            };
        }
        return new JsonObject
        {
            ["sampled_at"] = Stamp(report.SampledAt),
            ["processors"] = report.Machine.Processors,
            ["machine_cpu_percent"] = report.Machine.CpuPercent,
            ["machine_available_memory_bytes"] = report.Machine.AvailableMemoryBytes,
            ["sessions"] = sessions,
        };
    }

    // New-BridgeUsageRecord and Get-BridgeUsageWindow, from the host's reading. Percent is how
    // much is gone; the state is the window closest to running out, or "unknown" when there is
    // no reading (an empty bar would read as nothing used).
    //
    // Key is the sensor it goes on: the client's, or for a further Copilot login copilot_<slot>
    // (Get-CopilotMqttUsageRecordKey), which has no sensor outside the slots there are.
    public static (string Client, string Key, string Label, string State, JsonObject Attributes)? Usage(AgentUsage u, string machineName, string slug, DateTimeOffset now)
    {
        var client = u.Agent switch { AgentKind.Copilot => "copilot", AgentKind.Claude => "claude", AgentKind.Codex => "codex", _ => null };
        if (client is null) { return null; }
        var key = client;
        if (u.Slot is { } slot)
        {
            key = $"{client}_{slot}";
            if (!HaContract.UsageSensorKeys.Contains(key)) { return null; }
        }
        var windows = new JsonArray();
        double? headline = null;
        foreach (var w in u.Windows)
        {
            var window = new JsonObject { ["key"] = w.Key, ["label"] = w.Label, ["percent"] = w.Percent };
            if (w.Used is { } used) { window["used"] = used; }
            if (w.Limit is { } limit) { window["limit"] = limit; }
            if (!string.IsNullOrEmpty(w.Unit)) { window["unit"] = w.Unit; }
            if (w.ResetsAt is { } resets) { window["resets_at"] = resets.ToUniversalTime().ToString("o", CultureInfo.InvariantCulture); }
            if (w.ResetsAt is { } r && w.StartsAt is { } s && r > s)
            {
                var span = (r - s).TotalSeconds;
                var gone = (now.ToUniversalTime() - s).TotalSeconds;
                window["elapsed"] = Math.Round(100.0 * Math.Min(1.0, Math.Max(0.0, gone / span)), 1);
            }
            windows.Add(window);
            if (headline is null || w.Percent > headline) { headline = w.Percent; }
        }
        var attributes = new JsonObject
        {
            ["client"] = client,
            ["label"] = u.Label,
            ["account"] = u.Account ?? "",
            ["account_id"] = u.AccountKey ?? "",
            ["plan"] = u.Plan ?? "",
            ["source"] = u.Source.ToString().ToLowerInvariant(),
            ["windows"] = windows,
            ["error"] = u.Error ?? "",
            ["measured_at"] = u.MeasuredAt.ToUniversalTime().ToString("o", CultureInfo.InvariantCulture),
            ["machine"] = machineName,
            ["machine_slug"] = slug,
            ["updated"] = Stamp(now),
        };
        var state = headline is { } h ? h.ToString(CultureInfo.InvariantCulture) : "unknown";
        return (client, key, u.Label, state, attributes);
    }

    // Publish-CopilotMqttUpdate's state and attributes, for a host that offers no update through
    // Home Assistant: the version it runs, reported as current, so the dashboard shows the version
    // and draws no install button (there is nothing here to press it).
    public static JsonObject UpdateState(string installedVersion) =>
        UpdateState(installedVersion, installedVersion, null, "", false, null);

    // The whole state. latest_version only when known: stock MQTT update rejects a null version,
    // and its absence is what takes the entity's availability away ("not established").
    // update_percentage always present, null when there is none, as an omitted key keeps the last
    // one shown. Notes capped as the daemon caps them, because the payload travels through MQTT.
    public static JsonObject UpdateState(string installedVersion, string? latestVersion, string? releaseUrl, string? notes, bool inProgress, double? proportion)
    {
        var summary = notes ?? "";
        if (summary.Length > 2000) { summary = summary[..1997] + "..."; }
        var state = new JsonObject
        {
            ["installed_version"] = installedVersion,
            ["title"] = HaContract.UpdateTitle,
            ["release_summary"] = summary,
            ["in_progress"] = inProgress,
            ["update_percentage"] = proportion is { } p ? Math.Round(p * 100, 0, MidpointRounding.ToEven) : null,
        };
        if (!string.IsNullOrWhiteSpace(latestVersion)) { state["latest_version"] = latestVersion; }
        if (!string.IsNullOrEmpty(releaseUrl)) { state["release_url"] = releaseUrl; }
        return state;
    }

    public static JsonObject UpdateAttributes(string stage = "", string detail = "") => new() { ["stage"] = stage, ["stage_detail"] = detail };

    // [DateTimeOffset]::Now.ToString('o'), as every daemon timestamp is written.
    public static string Stamp(DateTimeOffset now) => now.ToLocalTime().ToString("o", CultureInfo.InvariantCulture);
}
