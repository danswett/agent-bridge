using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AgentBridge.Host.Core.Launch;
using AgentBridge.Protocol;

namespace AgentBridge.HomeAssistant;

// The host's launcher, as the connector drives it: whether launching is offered here now, what
// a launch can name, and one launch (launch.options and session.launch, docs/host-launch.md).
public sealed record HaLauncher(
    Func<bool> Available,
    Func<CancellationToken, Task<LaunchOptions>> Options,
    Func<LaunchRequest, CancellationToken, Task<LaunchResult>> Launch)
{
    // The host's record of agents' requests by id (#2743): with it, an id launches once across
    // restarts and its outcome is readable for the record's retention. Without it (and without a
    // problem), the in-memory dedupe of the daemon's design.
    public LaunchRequestStore? Requests { get; init; }
    // Why the record could not be opened: requests with an id are refused rather than launched
    // without it.
    public string? RequestsProblem { get; init; }
    public Action<string, LaunchRequest, LaunchResult>? PublishStatus { get; init; }
}

// Stage 5: the launch card (docs/ha-connector.md, "Stage 5"). agent-ha-bridge's
// Sync-DaemonNewSession: the card's controls from what the host's launcher offers, its selectors
// kept on a usable default, and a press of Launch taken as a person's (from the card) or an
// agent's (its request and settings in the prompt payload, #227), handed to the host's launcher,
// and what came of it said on the card's note and in the outcomes an agent reads
// (Fixtures/ha-launch.json).
public sealed partial class HaConnector
{
    readonly HaLauncher? launcher;
    // Decided at start: whether this machine's launch card is this connector's to serve.
    bool launchServing;
    LaunchOptions? launchOptions;
    DateTimeOffset launchOptionsAt = DateTimeOffset.MinValue;
    string? launchSignature;
    string? launchOptionsVersion;
    // The card last published, while a selector it was to set to its default did not exist yet:
    // Home Assistant names a discovered entity after it, and the pin onto the dashboard's id
    // follows a pass later.
    (LaunchOptions Offered, HaContract.LaunchCard Card, LaunchAgent? Selected)? launchDefaultsPending;
    DateTimeOffset launchDefaultsRetry;
    bool launchPressBaselined;
    string? launchPressHandled;
    LaunchHolder? launchHolder;
    bool launchBusy => launchHolder is not null;
    bool launchOutcomesRestored;
    // Busy ownership may expire before a dispatched request's outcome is settled.
    readonly HashSet<string> launchesUnsettled = new(StringComparer.Ordinal);
    // The press whose launch request could not be read, said once.
    string? launchPayloadUnreadable;
    int launchTouched;
    int launchAgentTouched;
    DateTimeOffset nextLaunchSweep;
    DateTimeOffset nextNoteCheck;
    readonly ConcurrentQueue<LaunchDone> launchesDone = new();
    // Requests served, by id, so one whose payload could not be cleared is never served twice.
    readonly List<string> launchRequestsHandled = [];
    DateTimeOffset launchConsumedPress = DateTimeOffset.MinValue;
    // The outcomes an agent reads, newest first (Set-DaemonLaunchOutcome).
    readonly List<JsonObject> launchOutcomes = [];
    Dictionary<string, (string Id, string Launcher)> resumeByLabel = new(StringComparer.Ordinal);
    // Sessions an agent's press launched, to show as the agent's from the moment they appear.
    readonly Dictionary<string, (DateTimeOffset At, string? Prompt, bool Resumed, string? Principal)> launchedByAgent = new(StringComparer.Ordinal);

    sealed record LaunchHolder(string RequestId, string Agent, string Folder, long At)
    {
        public bool CompletionGraceUsed;
    }

    sealed record LaunchDone(LaunchHolder Holder, LaunchRequest Request, string? RequestId, string Pressed, string Driver, string? Principal, JsonObject? Launched, Consumed? Prompt, LaunchResult Result);

    // What a card launch took its prompt from: the box as it read, and the payload's at stamp.
    sealed record Consumed(string? Box, string? PayloadAt);

    // A launch request read from the prompt payload (Get-DaemonLaunchRequest).
    sealed record PayloadRequest(string Kind, string? Id = null, string Text = "", IReadOnlyDictionary<string, string>? Settings = null, string Problem = "");

    static readonly string[] LaunchSettings = ["agent", "workspace", "profile", "resume", "model", "effort", "context", "permissions"];

    string LaunchEntity(string domain, string key) => HaContract.MachineEntityId(domain, key, Slug);

    // A change the watch reported on the card's Launch button or agent selector.
    bool LaunchHit(HaTrigger hit)
    {
        if (!launchServing) { return false; }
        if (hit.EntityId == LaunchEntity("button", "new_session")) { Interlocked.Exchange(ref launchTouched, 1); return true; }
        if (hit.EntityId == LaunchEntity("select", "new_agent")) { Interlocked.Exchange(ref launchAgentTouched, 1); return true; }
        return false;
    }

    IEnumerable<string> LaunchWatched() =>
        launchServing ? [LaunchEntity("button", "new_session"), LaunchEntity("select", "new_agent")] : [];

    async Task LaunchAsync(DateTimeOffset now, CancellationToken ct)
    {
        if (!launchServing) { return; }
        ExpireLaunchHolder();
        var agentMoved = Interlocked.Exchange(ref launchAgentTouched, 0) == 1;
        if (launchOptions is null || agentMoved || now - launchOptionsAt >= options.LaunchRefresh)
        {
            await LaunchControlsAsync(now, ct);
        }
        else if (launchDefaultsPending is { } pending && now >= launchDefaultsRetry)
        {
            launchDefaultsRetry = now + TimeSpan.FromSeconds(5);
            launchDefaultsPending = null;
            await LaunchDefaultsAsync(pending.Offered, pending.Card, pending.Selected, ct);
        }
        if (!options.ConsumeAnswers) { Interlocked.Exchange(ref launchTouched, 0); return; }
        var pressed = Interlocked.Exchange(ref launchTouched, 0) == 1;
        if (pressed || now >= nextLaunchSweep || !launchPressBaselined)
        {
            nextLaunchSweep = now + options.AnswerSweep;
            try { await LaunchPressAsync(now, ct); }
            catch { if (pressed) { Interlocked.Exchange(ref launchTouched, 1); } throw; }
        }
        // After the presses: one made while a launch was starting is busy, even when that launch
        // finished before this pass; the card said Starting... when it was made.
        await LaunchesDoneAsync(now, ct);
        if (now >= nextNoteCheck && !launchBusy)
        {
            nextNoteCheck = now + TimeSpan.FromSeconds(60);
            await ExpireLaunchNoteAsync(ct);
        }
    }

    // Publish-DaemonNewSessionControls and Set-DaemonNewSessionDefaults.
    async Task LaunchControlsAsync(DateTimeOffset now, CancellationToken ct)
    {
        var offered = await launcher!.Options(ct);
        launchOptions = offered;
        launchOptionsAt = now;
        var agentState = await StateOrNullAsync(LaunchEntity("select", "new_agent"), ct);
        var selected = AgentNamed(offered, agentState?.State) ?? DefaultAgent(offered);
        var card = Card(offered, selected);
        var signature = HaContract.Serialize(new JsonObject
        {
            ["w"] = new JsonArray([.. card.Workspaces.Select(x => (JsonNode)x)]),
            ["p"] = new JsonArray([.. card.Profiles.Select(x => (JsonNode)x)]),
            ["r"] = new JsonArray([.. card.Resumable.Select(x => (JsonNode)x)]),
            ["a"] = new JsonArray([.. card.Agents.Select(x => (JsonNode)x)]),
            ["t"] = new JsonArray([.. HaContract.TuningAxes.Select(t => (JsonNode)string.Join("|", card.Tuning[t.Axis]))]),
        });
        if (signature != launchSignature)
        {
            foreach (var (topic, config) in HaContract.LaunchConfigs(Slug, options.MachineName, card)) { await PublishAsync(topic, config, true, ct); }
            foreach (var (domain, key) in HaContract.LaunchEntities) { AddPin($"agent_bridge_{Slug}_{key}", LaunchEntity(domain, key), now); }
            launchSignature = signature;
            log($"Home Assistant connector published the launch card ({card.Workspaces.Count} workspace(s), agents: {(card.Agents.Count > 0 ? string.Join(", ", card.Agents) : "none")}, {card.Resumable.Count} resumable)");
        }
        await LaunchOptionsSensorAsync(offered, now, ct);
        await LaunchDefaultsAsync(offered, card, selected, ct);
    }

    // The read-only launch_options sensor: every agent's real lists, not the selected agent's.
    async Task LaunchOptionsSensorAsync(LaunchOptions offered, DateTimeOffset now, CancellationToken ct)
    {
        var payload = HaContract.LaunchOptionsPayload(offered);
        var version = payload["version"]!.GetValue<string>();
        if (version == launchOptionsVersion) { return; }
        var (topic, config) = HaContract.LaunchOptionsConfig(Slug, options.MachineName);
        await PublishAsync(topic, config, true, ct);
        await PublishAsync(HaContract.LaunchOptionsTopic(Slug), payload, true, ct);
        AddPin($"agent_bridge_{Slug}_launch_options", LaunchEntity("sensor", "launch_options"), now);
        launchOptionsVersion = version;
    }

    HaContract.LaunchCard Card(LaunchOptions offered, LaunchAgent? selected)
    {
        // The host's list is the daemon's already: newest first, cut to newSession.resumeCount.
        // A title does not identify a session, so every label here ends with its own session's id
        // start (some of the host's already do). Two sessions that still come out alike are not
        // offered.
        var resumable = new List<string>();
        var alike = new HashSet<string>(StringComparer.Ordinal);
        resumeByLabel = new(StringComparer.Ordinal);
        foreach (var r in offered.Resumable)
        {
            if (r.Title.Length == 0) { continue; }
            var suffix = $" ({r.Id[..Math.Min(8, r.Id.Length)]})";
            var label = r.Title.EndsWith(suffix, StringComparison.Ordinal) ? r.Title : r.Title + suffix;
            if (resumeByLabel.TryAdd(label, (r.Id, r.Launcher))) { resumable.Add(label); }
            else if (resumeByLabel[label].Id != r.Id) { alike.Add(label); }
        }
        resumable.RemoveAll(alike.Contains);
        foreach (var label in alike) { resumeByLabel.Remove(label); }
        return new HaContract.LaunchCard
        {
            Workspaces = [.. offered.Workspaces.Select(w => w.Label)],
            Profiles = Agency(offered)?.Profiles ?? [],
            Resumable = resumable,
            Agents = [.. offered.Agents.Select(a => a.Label)],
            Tuning = new Dictionary<string, IReadOnlyList<string>>
            {
                ["model"] = selected is null ? [] : [HaContract.TuningDefault, .. selected.Models],
                ["effort"] = selected is null ? [] : [HaContract.TuningDefault, .. selected.Efforts],
                ["context"] = selected is null ? [] : [HaContract.TuningDefault, .. selected.Contexts],
            },
        };
    }

    static LaunchAgent? Agency(LaunchOptions offered) => offered.Agents.FirstOrDefault(a => a.Id == "agency");

    // Resolve-BridgeLauncher: an agent by its label or its id, as PowerShell's -eq compares them.
    static LaunchAgent? AgentNamed(LaunchOptions offered, string? name) =>
        string.IsNullOrWhiteSpace(name) ? null
            : offered.Agents.FirstOrDefault(a => string.Equals(a.Label, name, StringComparison.OrdinalIgnoreCase) || string.Equals(a.Id, name, StringComparison.OrdinalIgnoreCase));

    static LaunchAgent? DefaultAgent(LaunchOptions offered) =>
        offered.Agents.FirstOrDefault(a => a.Id == offered.Defaults.Agent) ?? offered.Agents.FirstOrDefault();

    // A refused workspace is named by what the machine offers, never by the rejected value: it may itself be a path (#1901, #841).
    static string UnknownWorkspace(LaunchOptions offered) => $"Unknown workspace - this machine has {string.Join(", ", offered.Workspaces.Select(w => w.Label))}";

    static string AgentLabel(LaunchOptions offered, string id) => offered.Agents.FirstOrDefault(a => a.Id == id)?.Label ?? id;

    static bool Stale(string? state) => state is null or "" or "unknown" or "unavailable";

    async Task<HaState?> StateOrNullAsync(string entityId, CancellationToken ct)
    {
        try { return await ha.GetStateAsync(entityId, ct); }
        catch (Exception e) when (e is not (OperationCanceledException or AgentHaBridgeRunning)) { return null; }
    }

    // Set-DaemonNewSessionDefaults: optimistic selectors read unknown when created and after every
    // Home Assistant restart, so each is driven to the machine's default whenever it holds nothing
    // usable; a value someone chose is never overwritten.
    async Task LaunchDefaultsAsync(LaunchOptions offered, HaContract.LaunchCard card, LaunchAgent? selected, CancellationToken ct)
    {
        var missing = false;
        async Task Keep(string key, IReadOnlyList<string> valid, string? wanted)
        {
            if (valid.Count == 0 || string.IsNullOrEmpty(wanted)) { return; }
            var entity = LaunchEntity("select", key);
            var state = await StateOrNullAsync(entity, ct);
            if (state is null) { missing = true; return; }
            if (Stale(state.State) || !valid.Contains(state.State, StringComparer.Ordinal)) { await SelectAsync(entity, wanted, ct); }
        }

        await Keep("new_agent", card.Agents, DefaultAgent(offered)?.Label);
        await Keep("new_workspace", card.Workspaces, offered.Defaults.Workspace is { Length: > 0 } w && card.Workspaces.Contains(w) ? w : card.Workspaces.FirstOrDefault());
        var profile = Agency(offered)?.Defaults?.Profile;
        await Keep("new_profile", card.Profiles, profile is not null && card.Profiles.Contains(profile) ? profile : card.Profiles.FirstOrDefault());
        foreach (var (axis, _, _) in HaContract.TuningAxes)
        {
            var axisOptions = card.Tuning[axis];
            var wanted = axis switch { "model" => selected?.Defaults?.Model, "effort" => selected?.Defaults?.Effort, _ => selected?.Defaults?.Context };
            await Keep($"new_{axis}", axisOptions, wanted is not null && axisOptions.Contains(wanted) ? wanted : axisOptions.FirstOrDefault());
        }
        await Keep("new_resume", [HaContract.NewSessionOption, .. card.Resumable], HaContract.NewSessionOption);
        await Keep("new_permissions", HaContract.PermissionOptions, offered.Defaults.Permissions == LaunchProtocol.AllowAll ? HaContract.PermissionAllowAll : HaContract.PermissionAsk);
        // The prompt is optional: blank and inviting rather than "unknown".
        var prompt = LaunchEntity("text", "new_prompt");
        var promptState = await StateOrNullAsync(prompt, ct);
        if (promptState is null) { missing = true; }
        else if (promptState.State is "unknown" or "unavailable")
        {
            try { await ha.CallServiceAsync("text", "set_value", new JsonObject { ["entity_id"] = prompt, ["value"] = HaDecision.ReplyBlank }, ct); }
            catch (Exception e) when (e is not (OperationCanceledException or AgentHaBridgeRunning)) { }
        }
        launchDefaultsPending = missing ? (offered, card, selected) : null;
    }

    // Test-DaemonNewSessionPressed, Use-DaemonLaunchRequest and Resolve-DaemonLaunchRequest.
    async Task LaunchPressAsync(DateTimeOffset now, CancellationToken ct)
    {
        var press = await ObserveAsync(LaunchEntity("button", "new_session"), ct);
        if (!launchPressBaselined)
        {
            // Once Home Assistant has the card on its ids (the pins land a pass or two after the
            // configs): before that there is nothing to press, nor outcomes to read back.
            if (press.Kind == "unknown" || press.Snapshot is null) { return; }
            if (!await RestoreOutcomesAsync(ct)) { return; }
            launchPressHandled = press.Present ? press.Value : null;
            launchPressBaselined = true;
            return;
        }
        if (!press.Present || press.Value == launchPressHandled) { return; }
        // The prompt payload first: a read that throws is not "no request", which would launch an
        // agent's press with the card's settings (Allow all, say, for a request that asked to be
        // asked), so the press waits for the next pass. A sensor that answers as missing or
        // unavailable does not wait: an agent's press is refused below.
        HaState? payload;
        try { payload = await ha.GetStateAsync(LaunchEntity("sensor", "new_prompt_payload"), ct); }
        catch (Exception e) when (e is not (OperationCanceledException or AgentHaBridgeRunning))
        {
            if (launchPayloadUnreadable != press.Value) { log($"Home Assistant connector: a Launch press waits, its launch request unreadable: {Describe(e)}"); }
            launchPayloadUnreadable = press.Value;
            Interlocked.Exchange(ref launchTouched, 1);
            return;
        }
        launchPayloadUnreadable = null;
        launchPressHandled = press.Value;
        if (!DateTimeOffset.TryParse(press.Value, CultureInfo.InvariantCulture, DateTimeStyles.None, out var pressedAt)) { return; }
        var driver = DriverOf(press.Snapshot?.UserId);
        var principal = PrincipalOf(press.Snapshot?.UserId);
        var pressed = Instant(pressedAt);

        var read = ReadLaunchRequest(payload, pressedAt);
        var payloadSkip = false;
        switch (read.Kind)
        {
            case "newer":
                log("Home Assistant connector left a Launch press alone: a launch request published after it is waiting for its own press");
                return;
            case "malformed":
                await ClearPromptPayloadAsync(ct);
                await LaunchNoteAsync("Launch refused: the request carried an id that is not valid, so nothing was started.", ct);
                return;
            case "stale" or "handled":
                log($"Home Assistant connector: a Launch press ignored a {read.Kind} launch request left in the prompt payload");
                await ClearPromptPayloadAsync(ct);
                payloadSkip = true;
                break;
        }

        if (read.Kind != "fresh")
        {
            if (driver == "agent")
            {
                var since = (pressedAt - launchConsumedPress).TotalSeconds;
                if (launchConsumedPress != DateTimeOffset.MinValue && since is >= 0 and <= 10)
                {
                    log($"Home Assistant connector: Launch pressed by an agent {since:F1} s after another press used the launch request waiting; nothing launched");
                    return;
                }
            }
            if (launchBusy)
            {
                LogLaunchHolder("busy", launchHolder!);
                return;
            }
            // An agent's request may ask for less than the card allows, so its press launches from
            // the card only when the payload was read and holds no request that went unused.
            if (driver == "agent" && (read.Kind == "stale" ? StaleRequest : PayloadWasRead(payload) ? null : UnreadRequest) is { } closed)
            {
                log($"Home Assistant connector: an agent's Launch press refused: {closed}");
                await LaunchNoteAsync(closed, ct);
                return;
            }
            await LaunchFromCardAsync(pressed, payloadSkip ? null : payload, driver, principal, now, ct);
            return;
        }

        // An agent's request: answered before the slot is cleared, so it is always in one place or
        // the other, then taken (Use-DaemonLaunchRequest).
        var id = read.Id!;
        if (Durable && await HeldAsync(read, pressedAt, ct)) { return; }
        await OutcomeAsync(id, "starting", "Received; checking its settings before launching.", pressed: pressed, ct: ct);
        await ClearPromptPayloadAsync(ct);
        if (!Durable)
        {
            launchRequestsHandled.Insert(0, id);
            if (launchRequestsHandled.Count > 50) { launchRequestsHandled.RemoveAt(50); }
        }
        launchConsumedPress = pressedAt;
        log($"Home Assistant connector: launch request {id} received ({(read.Settings!.Count > 0 ? string.Join(", ", read.Settings.OrderBy(k => k.Key, StringComparer.Ordinal).Select(k => k.Key == "workspace" ? "workspace=(named)" : $"{k.Key}={k.Value}")) : "machine defaults")}; prompt of {read.Text.Length} chars)");
        var refusal = read.Problem;
        if (refusal.Length == 0 && time.GetUtcNow() - pressedAt > TimeSpan.FromMinutes(5))
        {
            refusal = "Launch refused: the request waited more than 5 minutes for this machine, so it was not started late.";
        }
        if (refusal.Length == 0 && launchBusy)
        {
            LogLaunchHolder("busy", launchHolder!);
            refusal = "Busy: another launch on this machine is still starting, so nothing was launched. Try again in a moment.";
            await OutcomeAsync(id, "busy", refusal, ct: ct);
            return;
        }
        if (refusal.Length > 0)
        {
            await LaunchNoteAsync(refusal, ct);
            await OutcomeAsync(id, "refused", refusal, ct: ct);
            return;
        }
        var (request, launched, why) = RequestedLaunch(read, pressed);
        if (request is null)
        {
            await LaunchNoteAsync(why!, ct);
            await OutcomeAsync(id, "refused", why!, ct: ct);
            return;
        }
        await LaunchNoteAsync(StartingNote(launched!), ct);
        // Launching on the record before the launch starts: a restart from here on reads it as
        // unconfirmed, never as one to start.
        try { launcher!.Requests?.Begin(id); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            log($"Home Assistant connector: launch request {id} refused, the launch request record could not be written: {e.Message}");
            await LaunchNoteAsync(RecordUnusable, ct);
            await OutcomeAsync(id, "refused", RecordUnusable, ct: ct);
            return;
        }
        Dispatch(request, id, pressed, driver, principal, launched, null);
    }

    const string UnreadRequest = "Launch refused: this machine could not read the launch request, so nothing was started. Publish it again and press Launch.";
    const string StaleRequest = "Launch refused: the launch request was not published just before this press, so nothing was started. Publish it again and press Launch.";

    // Positively read: the sensor answered with its attributes, and is neither unavailable nor
    // empty. A cleared slot then passes; a request on a payload with no stamp (state unknown) does not.
    static bool PayloadWasRead(HaState? payload) =>
        payload is { State: not ("" or "unavailable"), Attributes.ValueKind: JsonValueKind.Object }
        && (payload.State != "unknown" || (!Holds(payload.Attributes, "request") && !Holds(payload.Attributes, "settings")));

    static bool Holds(JsonElement attributes, string name) => attributes.TryGetProperty(name, out var v) && v.ValueKind != JsonValueKind.Null;

    const string RecordUnusable = "Launch refused: this machine's record of launch requests (launch-requests.json) can't be used, so no request with an id is launched; see the host's log.";

    bool Durable => launcher is { Requests: not null } or { RequestsProblem: not null };

    // The host's record decides first (#2743): an id it holds is never launched again, whatever
    // its state, and what the record says is what the request hears. True when the press is
    // answered without a launch.
    async Task<bool> HeldAsync(PayloadRequest read, DateTimeOffset pressedAt, CancellationToken ct)
    {
        var id = read.Id!;
        var problem = launcher!.RequestsProblem;
        EnqueueResult held = default;
        // The request as a whole, settings too: the same id for another launch is not a repeat.
        var text = HaContract.Serialize(new JsonObject
        {
            ["text"] = read.Text,
            ["settings"] = new JsonObject(read.Settings!.OrderBy(k => k.Key, StringComparer.Ordinal).Select(k => KeyValuePair.Create(k.Key, (JsonNode?)k.Value))),
            ["problem"] = read.Problem,
        });
        try { if (problem is null) { held = launcher.Requests!.Enqueue(id, text); } }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { problem = e.Message; }
        if (problem is null && held.Status == EnqueueStatus.Added) { return false; }
        await ClearPromptPayloadAsync(ct);
        launchConsumedPress = pressedAt;
        if (problem is not null)
        {
            log($"Home Assistant connector: launch request {id} refused: {problem}");
            await OutcomeAsync(id, "refused", RecordUnusable, record: false, ct: ct);
        }
        else if (held.Status == EnqueueStatus.Existing)
        {
            log($"Home Assistant connector: launch request {id} was received already ({held.Record!.State.ToString().ToLowerInvariant()}); not launched again");
            var told = Told(held.Record!, OutcomeShown(id));
            await OutcomeAsync(id, told["outcome"]!.ToString(), told["note"]!.ToString(), session: told["session"]!.ToString(), record: false, ct: ct);
        }
        else if (held.Status == EnqueueStatus.Conflict)
        {
            log($"Home Assistant connector: launch request {id} refused, its id was used already for a different launch");
            await OutcomeAsync(id, "refused", $"Launch refused: the id {id} was used already for a different launch, so this one was not started.", record: false, ct: ct);
        }
        else
        {
            log($"Home Assistant connector: launch request {id} refused, its id was used already and its outcome is no longer kept");
            await OutcomeAsync(id, "refused", $"Launch refused: the id {id} was used already and its outcome is no longer kept, so it is not launched again.", record: false, ct: ct);
        }
        return true;
    }

    JsonObject? OutcomeShown(string id) => launchOutcomes.FirstOrDefault(o => o["request"]?.ToString() == id);

    // What a request on the record is told: the record's outcome, with what Home Assistant last
    // showed of it (its note when the outcome is the same, what was launched, when pressed).
    static JsonObject Told(LaunchRequestRecord r, JsonObject? shown)
    {
        var (outcome, note, session) = r.State switch
        {
            LaunchRequestState.Launched => ("started", "", r.Session!),
            LaunchRequestState.Refused when r.Code == "busy" => ("busy", "Busy: another launch on this machine is still starting, so nothing was launched. Try again in a moment.", ""),
            LaunchRequestState.Refused => ("refused", "Launch refused.", ""),
            LaunchRequestState.Failed when r.Code == "failed" => ("failed", "Launch failed.", ""),
            LaunchRequestState.Failed => ("unconfirmed", RestartedNote, ""),
            _ => ("starting", "Received; checking its settings before launching.", ""),
        };
        return new JsonObject
        {
            ["request"] = r.Id,
            ["outcome"] = outcome,
            ["session"] = session,
            ["note"] = shown?["outcome"]?.ToString() == outcome ? shown["note"]?.DeepClone() : (JsonNode)note,
            ["pressed"] = shown?["pressed"]?.DeepClone() ?? "",
            ["at"] = r.ChangedAt.ToString("o", CultureInfo.InvariantCulture),
            ["launched"] = shown?["launched"]?.DeepClone(),
        };
    }

    const string RestartedNote = "This machine's bridge restarted while the launch was starting, so whether it started is not known; check the machine.";

    // Every outcome a request hears goes on the record too, which a restart reads back. Moves the
    // record does not allow (a later word on a finished request) change nothing.
    void Record(string id, string outcome, string session)
    {
        if (launcher?.Requests is not { } store) { return; }
        try
        {
            _ = outcome switch
            {
                "started" => store.Launched(id, session.Length > 0 ? session : "unreported"),
                "busy" or "refused" => store.Refuse(id, outcome),
                "failed" or "unconfirmed" => store.Fail(id, outcome),
                _ => false,
            };
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            log($"Home Assistant connector: the launch request record could not keep {id} {outcome}: {e.Message}");
        }
    }

    // A person's press, or an agent's without a request: everything from the card.
    async Task LaunchFromCardAsync(string pressed, HaState? payload, string driver, string? principal, DateTimeOffset now, CancellationToken ct)
    {
        var offered = launchOptions!;
        var agentName = await CardChoiceAsync("agent", ct);
        if (agentName is null) { return; }
        if (Stale(agentName)) { agentName = DefaultAgent(offered)?.Label; }
        var agent = AgentNamed(offered, agentName);
        if (agent is null && offered.Agents.Count > 0)
        {
            await LaunchNoteAsync($"Unknown agent '{agentName}'", ct);
            return;
        }

        string? resume = null;
        string? resumeLabel = null;
        var resumeState = await CardChoiceAsync("resume", ct);
        if (resumeState is null) { return; }
        if (!Stale(resumeState) && resumeState != HaContract.NewSessionOption)
        {
            if (!resumeByLabel.TryGetValue(resumeState!, out var chosen))
            {
                await LaunchNoteAsync("That session is no longer resumable", ct);
                return;
            }
            resume = chosen.Id;
            resumeLabel = resumeState;
            agent = offered.Agents.FirstOrDefault(a => a.Id == chosen.Launcher) ?? agent;
        }

        string? workspace = null;
        if (resume is null)
        {
            workspace = await CardChoiceAsync("workspace", ct);
            if (workspace is null) { return; }
            if (Stale(workspace)) { workspace = offered.Defaults.Workspace; }
            if (offered.Workspaces.Count > 0 && !offered.Workspaces.Any(w => w.Label == workspace))
            {
                await LaunchNoteAsync(UnknownWorkspace(offered), ct);
                return;
            }
        }

        if (await CardPromptAsync(payload, ct) is not { } words) { return; }
        var (prompt, box) = words;

        string? profile = null;
        var profiles = Agency(offered)?.Profiles ?? [];
        if (agent?.Id == "agency" && profiles.Count > 0)
        {
            profile = await CardChoiceAsync("profile", ct);
            if (profile is null) { return; }
            if (Stale(profile)) { profile = Agency(offered)?.Defaults?.Profile ?? profiles[0]; }
            if (!profiles.Contains(profile!, StringComparer.Ordinal))
            {
                await LaunchNoteAsync($"Unknown profile '{profile}' - this machine has {string.Join(", ", profiles)}", ct);
                return;
            }
        }

        // A value the selected agent does not offer is one left from another agent: the machine's
        // default then, as an untouched card would be. Agent default is the agent's own.
        var tuning = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var (axis, _, _) in HaContract.TuningAxes)
        {
            var value = await CardChoiceAsync(axis, ct);
            if (value is null) { return; }
            var offeredValues = agent is null ? [] : axis switch { "model" => agent.Models, "effort" => agent.Efforts, _ => agent.Contexts };
            tuning[axis] = value == HaContract.TuningDefault ? "" : offeredValues.Contains(value, StringComparer.Ordinal) ? value : null;
        }

        // Only the exact Allow all allows all (Test-BridgePermissionAllowsAll). A selector holding
        // no value asks: the machine's own setting may allow all.
        var permissionState = await CardChoiceAsync("permissions", ct);
        if (permissionState is null) { return; }
        var permissions = permissionState.Trim() == HaContract.PermissionAllowAll ? LaunchProtocol.AllowAll : LaunchProtocol.Ask;

        var request = new LaunchRequest
        {
            Request = RequestId(Slug, "launch", pressed),
            Agent = agent?.Id,
            Workspace = workspace,
            Resume = resume,
            Profile = profile,
            Model = tuning["model"],
            Effort = tuning["effort"],
            Context = tuning["context"],
            Permissions = permissions,
            Prompt = prompt.Length > 0 ? prompt : null,
        };
        var launched = Launched(offered, request, resumeLabel);
        await LaunchNoteAsync(StartingNote(launched), ct);
        Dispatch(request, null, pressed, driver, principal, launched, prompt.Length > 0 ? new Consumed(box, PayloadStamp(payload)) : null);
    }

    // What a card selector holds for a press. A read that fails or times out, or an entity missing
    // or unavailable, is not an unset selector: the press is refused, said on the note, and null.
    // So is a resume selector holding no value: it does not say a new session was chosen.
    async Task<string?> CardChoiceAsync(string key, CancellationToken ct)
    {
        string? state = null;
        // The client's own time limit ends a read as a cancellation; only the connector's stop is one.
        try { state = (await ha.GetStateAsync(LaunchEntity("select", $"new_{key}"), ct))?.State; }
        catch (Exception e) when (e is not AgentHaBridgeRunning && !ct.IsCancellationRequested) { }
        if (state is not (null or "" or "unavailable") && !(key == "resume" && state == "unknown")) { return state; }
        var refusal = $"Launch refused: the card's {key} selector could not be read, so nothing was started. Press Launch again.";
        log($"Home Assistant connector: {refusal}");
        await LaunchNoteAsync(refusal, ct);
        return null;
    }

    // Get-DaemonLaunchPrompt: the payload's whole prompt when it has one, else the box's; and
    // what the box held, so only that is cleared once the launch is done with it. Null when the
    // box's read ran out of time: the press is refused, said on the note.
    async Task<(string Prompt, string? Box)?> CardPromptAsync(HaState? payload, CancellationToken ct)
    {
        string? typed = null;
        try { typed = (await ha.GetStateAsync(LaunchEntity("text", "new_prompt"), ct))?.State; }
        // The client's two time limits: a cancellation when no answer came, a TimeoutException
        // when the answer stalled. Only the connector's stop is a cancellation of its own.
        catch (Exception e) when (e is TimeoutException or OperationCanceledException && !ct.IsCancellationRequested)
        {
            const string refusal = "Launch refused: the card's prompt box could not be read in time, so nothing was started. Press Launch again.";
            log($"Home Assistant connector: {refusal}");
            await LaunchNoteAsync(refusal, ct);
            return null;
        }
        catch (Exception e) when (e is not (OperationCanceledException or AgentHaBridgeRunning)) { }
        if (payload is not null && !Stale(payload.State) && payload.Attributes is { ValueKind: JsonValueKind.Object } a
            && a.TryGetProperty("text", out var t) && t.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(t.GetString()))
        {
            return (t.GetString()!.Trim(), typed);
        }
        return (Stale(typed) ? "" : typed!.Trim(), typed);
    }

    // Get-DaemonLaunchRequest: the request and settings riding on the prompt payload, and whether
    // they belong to the press at pressedAt. Both times are Home Assistant's.
    PayloadRequest ReadLaunchRequest(HaState? state, DateTimeOffset pressedAt)
    {
        if (state is null || Stale(state.State) || state.Attributes.ValueKind != JsonValueKind.Object) { return new("none"); }
        var a = state.Attributes;
        var hasId = a.TryGetProperty("request", out var idElement) && idElement.ValueKind != JsonValueKind.Null;
        var hasSettings = a.TryGetProperty("settings", out var settings) && settings.ValueKind != JsonValueKind.Null;
        if (!hasId && !hasSettings) { return new("none"); }
        var age = state.LastUpdated is { } published ? (pressedAt - published).TotalSeconds : double.PositiveInfinity;
        if (age < 0) { return new("newer"); }
        if (age > 60) { return new("stale"); }
        var id = idElement.ValueKind == JsonValueKind.String ? idElement.GetString() : null;
        if (id is null || !RequestIdPattern().IsMatch(id)) { return new("malformed"); }
        if (launchRequestsHandled.Contains(id, StringComparer.Ordinal)) { return new("handled"); }

        var parsed = new Dictionary<string, string>(StringComparer.Ordinal);
        var problem = "";
        if (hasSettings)
        {
            if (settings.ValueKind != JsonValueKind.Object) { problem = "Launch refused: its settings were not a set of named values."; }
            else
            {
                foreach (var pair in settings.EnumerateObject())
                {
                    // sessionRole (#4745) is the host's own setting, so the daemon's recorded list and words stay as they are.
                    if (!LaunchSettings.Contains(pair.Name, StringComparer.Ordinal) && pair.Name != "sessionRole")
                    {
                        problem = $"Launch refused: unknown setting '{pair.Name}' - a launch takes {string.Join(", ", LaunchSettings)}.";
                        break;
                    }
                    if (pair.Value.ValueKind == JsonValueKind.Null) { continue; }
                    if (pair.Value.ValueKind != JsonValueKind.String)
                    {
                        problem = $"Launch refused: the {pair.Name} setting has to be text.";
                        break;
                    }
                    var value = pair.Value.GetString()!.Trim();
                    if (value.Length > 0) { parsed[pair.Name] = value; }
                }
            }
        }
        if (problem.Length > 0) { parsed.Clear(); }
        var text = problem.Length == 0 && a.TryGetProperty("text", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString()!.Trim() : "";
        return new("fresh", id, text, parsed, problem);
    }

    [GeneratedRegex("^[A-Za-z0-9-]{8,64}$")]
    private static partial Regex RequestIdPattern();

    // Resolve-DaemonRequestedLaunch: every setting from the request, none from the card; one left
    // out takes the machine's default, and one this machine does not offer is refused, naming
    // what it does offer.
    (LaunchRequest? Request, JsonObject? Launched, string? Refusal) RequestedLaunch(PayloadRequest read, string pressed)
    {
        var offered = launchOptions!;
        var s = read.Settings!;
        string Get(string key) => s.TryGetValue(key, out var v) ? v : "";
        var agentName = Get("agent");
        var agent = AgentNamed(offered, agentName.Length > 0 ? agentName : DefaultAgent(offered)?.Label);
        if (agent is null)
        {
            if (offered.Agents.Count > 0) { return (null, null, $"Unknown agent '{(agentName.Length > 0 ? agentName : DefaultAgent(offered)?.Label)}' - this machine has {string.Join(", ", offered.Agents.Select(x => x.Label))}"); }
            if (agentName.Length > 0) { return (null, null, $"Unknown agent '{agentName}' - no agent is installed on this machine"); }
        }

        string? resume = null;
        string? resumeLabel = null;
        var wantedResume = Get("resume");
        if (wantedResume.Length > 0)
        {
            if (Get("workspace").Length > 0) { return (null, null, "A resumed session reopens in its own folder - name a workspace or a session to resume, not both"); }
            // A full id, or the label that ends with its start, in any case; never a title alone,
            // and never the first of several.
            var matches = resumeByLabel.Where(r => string.Equals(r.Key, wantedResume, StringComparison.OrdinalIgnoreCase)
                || string.Equals(r.Value.Id, wantedResume, StringComparison.OrdinalIgnoreCase)).Take(2).ToList();
            if (matches.Count == 0) { return (null, null, $"No resumable session '{wantedResume}' on this machine - it is not on its resume list"); }
            if (matches.Count > 1) { return (null, null, $"'{wantedResume}' names more than one session on this machine, so none was resumed"); }
            var match = matches[0];
            resumeLabel = match.Key;
            var theirs = offered.Agents.FirstOrDefault(x => x.Id == match.Value.Launcher);
            if (agentName.Length > 0 && agent?.Id != match.Value.Launcher)
            {
                var theirLabel = AgentLabel(offered, match.Value.Launcher);
                return (null, null, $"'{resumeLabel}' is a {theirLabel} session, so it resumes in {theirLabel}, not {agent?.Label}");
            }
            if (theirs is null) { return (null, null, $"{AgentLabel(offered, match.Value.Launcher)} is not installed here, so that session can't be resumed"); }
            agent = theirs;
            resume = match.Value.Id;
        }

        string? workspace = null;
        var wantedWorkspace = Get("workspace");
        if (wantedWorkspace.Length > 0)
        {
            var known = offered.Workspaces.FirstOrDefault(w => string.Equals(w.Label, wantedWorkspace, StringComparison.OrdinalIgnoreCase));
            if (known is null)
            {
                return (null, null, UnknownWorkspace(offered));
            }
            workspace = known.Label;
        }

        string? profile = null;
        var wantedProfile = Get("profile");
        var profiles = Agency(offered)?.Profiles ?? [];
        if (agent?.Id == "agency" && profiles.Count > 0)
        {
            if (wantedProfile.Length > 0)
            {
                profile = profiles.FirstOrDefault(p => string.Equals(p, wantedProfile, StringComparison.OrdinalIgnoreCase));
                if (profile is null) { return (null, null, $"Unknown profile '{wantedProfile}' - this machine has {string.Join(", ", profiles)}"); }
            }
        }
        else if (wantedProfile.Length > 0)
        {
            var why = agent?.Id != "agency" ? $"a profile applies only to Agency, and this launch is {agent?.Label}" : "this machine's Agency has no profiles";
            return (null, null, $"Profile '{wantedProfile}' refused: {why}");
        }

        var tuning = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var (axis, label, _) in HaContract.TuningAxes)
        {
            var wanted = Get(axis);
            if (wanted.Length == 0) { tuning[axis] = null; continue; }
            if (string.Equals(wanted, HaContract.TuningDefault, StringComparison.OrdinalIgnoreCase)) { tuning[axis] = ""; continue; }
            IReadOnlyList<string> values = agent is null ? [] : axis switch { "model" => agent.Models, "effort" => agent.Efforts, _ => agent.Contexts };
            var offeredValue = values.FirstOrDefault(v => string.Equals(v, wanted, StringComparison.OrdinalIgnoreCase));
            if (offeredValue is null)
            {
                var all = (IReadOnlyList<string>)[HaContract.TuningDefault, .. values];
                var name = label.ToLowerInvariant();
                return (null, null, all.Count > 1 ? $"Unknown {name} '{wanted}' for {agent?.Label} - it offers {string.Join(", ", all)}"
                    : $"{agent?.Label} has no {name} to choose here, so '{wanted}' can't be used");
            }
            tuning[axis] = offeredValue;
        }

        string? permissions = null;
        var wantedPermissions = Get("permissions");
        if (wantedPermissions.Length > 0)
        {
            if (!HaContract.PermissionOptions.Contains(wantedPermissions, StringComparer.Ordinal))
            {
                return (null, null, $"Unknown permissions '{wantedPermissions}' - use '{string.Join("' or '", HaContract.PermissionOptions)}'");
            }
            permissions = wantedPermissions == HaContract.PermissionAllowAll ? LaunchProtocol.AllowAll : LaunchProtocol.Ask;
        }

        var request = new LaunchRequest
        {
            Request = RequestId(Slug, "launch", $"{read.Id}#{pressed}"),
            Agent = agent?.Id,
            Workspace = workspace,
            Resume = resume,
            Profile = profile,
            Model = tuning["model"],
            Effort = tuning["effort"],
            Context = tuning["context"],
            Permissions = permissions,
            SessionRole = Get("sessionRole") is { Length: > 0 } sessionRole ? sessionRole : null,
            Prompt = read.Text.Length > 0 ? read.Text : null,
        };
        return (request, Launched(offered, request, resumeLabel), null);
    }

    // What a launch is about, before the host has filled in its defaults; the host's own account
    // replaces it once it answers.
    JsonObject Launched(LaunchOptions offered, LaunchRequest request, string? resumeLabel)
    {
        var agent = offered.Agents.FirstOrDefault(a => a.Id == (request.Agent ?? offered.Defaults.Agent));
        return new JsonObject
        {
            ["agent"] = agent?.Label ?? request.Agent ?? "",
            ["workspace"] = request.Resume is null ? request.Workspace ?? offered.Defaults.Workspace ?? "" : "",
            ["resume"] = resumeLabel ?? "",
            ["profile"] = request.Profile ?? "",
            ["model"] = request.Model ?? "",
            ["effort"] = request.Effort ?? "",
            ["context"] = request.Context ?? "",
            ["permissions"] = (request.Permissions ?? offered.Defaults.Permissions) == LaunchProtocol.AllowAll ? HaContract.PermissionAllowAll : HaContract.PermissionAsk,
            ["resumed"] = request.Resume is not null,
        };
    }

    // What Start-DaemonLaunch says while it starts.
    static string StartingNote(JsonObject launched)
    {
        if (launched["resumed"]!.GetValue<bool>()) { return $"Resuming {launched["resume"]!.GetValue<string>()}..."; }
        var profile = launched["profile"]!.GetValue<string>();
        return $"Starting {launched["agent"]!.GetValue<string>()} in {launched["workspace"]!.GetValue<string>()}{(profile.Length > 0 ? $" ({profile})" : "")}...";
    }

    // The launch, beside the passes: the host follows it to registration, up to a minute.
    void Dispatch(LaunchRequest request, string? requestId, string pressed, string driver, string? principal, JsonObject? launched, Consumed? prompt)
    {
        var folder = request.Resume is { } resume
            ? launchOptions?.Resumable.FirstOrDefault(r => r.Id == resume)?.Workspace ?? "(resumed folder)"
            : launched?["workspace"]?.GetValue<string>();
        var holder = new LaunchHolder(requestId ?? request.Request, request.Agent ?? launchOptions?.Defaults.Agent ?? "default",
            LaunchProtocol.Flatten(folder), time.GetTimestamp());
        launchHolder = holder;
        if (requestId is not null)
        {
            launchesUnsettled.Add(requestId);
            PublishLaunchStatus(requestId, request, new LaunchResult(LaunchOutcome.Unconfirmed));
        }
        var cancel = replyStop.Token;
        log($"Home Assistant connector: launch {request.Request[..8]} handed to the host ({request.Agent ?? "default agent"}{(request.Resume is null ? $" in {request.Workspace ?? "the default workspace"}" : ", resuming")})");
        Track(Task.Run(async () =>
        {
            LaunchResult result;
            try { result = await launcher!.Launch(request, cancel); }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested) { result = new LaunchResult(LaunchOutcome.Unconfirmed, "the host stopped while the launch was starting; check the machine"); }
            catch (Exception e) { result = new LaunchResult(LaunchOutcome.Failed, $"Launch failed: {e.GetType().Name}"); }
            if (requestId is not null) { PublishLaunchStatus(requestId, request, result); }
            launchesDone.Enqueue(new LaunchDone(holder, request, requestId, pressed, driver, principal, launched, prompt, result));
        }, CancellationToken.None));
    }

    void PublishLaunchStatus(string id, LaunchRequest request, LaunchResult result)
    {
        try { launcher!.PublishStatus?.Invoke(id, request, result); }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            log($"Home Assistant connector: launch status publication failed for {id}: {e.GetType().Name}");
        }
    }

    void ExpireLaunchHolder()
    {
        if (launchHolder is not { } held || time.GetElapsedTime(held.At) < options.LaunchHolderTimeout) { return; }
        // Give a queued completion one publication pass, not unbounded grace if that pass fails.
        if (!held.CompletionGraceUsed && launchesDone.Any(d => ReferenceEquals(d.Holder, held)))
        {
            held.CompletionGraceUsed = true;
            return;
        }
        launchHolder = null;
        LogLaunchHolder("expired", held);
    }

    void LogLaunchHolder(string reason, LaunchHolder held) =>
        log(FormattableString.Invariant($"Home Assistant connector: launch holder {reason} request={held.RequestId} agent={held.Agent} folder={held.Folder} ageSeconds={time.GetElapsedTime(held.At).TotalSeconds:0.#}"));

    // The card's note and the request's published outcome note for a finished launch: only the reason reaches
    // Home Assistant, never the result's code. Started: the note goes, as it does once the daemon sees the session register.
    public static string LaunchNote(LaunchResult result) => result.Outcome == LaunchOutcome.Started ? ""
        : result.Reason ?? (result.Outcome == LaunchOutcome.Failed ? "Launch failed." : "Launch refused.");

    // What came of each launch: the card's note and the request's outcome.
    async Task LaunchesDoneAsync(DateTimeOffset now, CancellationToken ct)
    {
        while (launchesDone.TryPeek(out var done))
        {
            var result = done.Result;
            var outcome = result.Outcome switch
            {
                LaunchOutcome.Started => "started",
                LaunchOutcome.Busy => "busy",
                LaunchOutcome.Refused => "refused",
                LaunchOutcome.Failed => "failed",
                _ => "unconfirmed",
            };
            var launched = done.Launched;
            if (result.Launched is { } with && launchOptions is { } offered)
            {
                launched = new JsonObject
                {
                    ["agent"] = AgentLabel(offered, with.Agent),
                    ["workspace"] = with.Resume is null ? with.Workspace ?? "" : "",
                    ["resume"] = done.Launched?["resume"]?.GetValue<string>() ?? "",
                    ["profile"] = with.Profile ?? "",
                    ["model"] = with.Model ?? "",
                    ["effort"] = with.Effort ?? "",
                    ["context"] = with.Context ?? "",
                    ["permissions"] = with.Permissions == LaunchProtocol.AllowAll ? HaContract.PermissionAllowAll : HaContract.PermissionAsk,
                    ["resumed"] = with.Resume is not null,
                };
            }
            var note = LaunchNote(result);
            done.Holder.CompletionGraceUsed = true;
            // A late result still gets its own outcome, not the next holder's card note or turn.
            if (launchHolder is null || ReferenceEquals(launchHolder, done.Holder)) { await LaunchNoteAsync(note, ct, strict: true); }
            if (done.RequestId is { } id)
            {
                await OutcomeAsync(id, outcome, note, session: result.Session ?? "", launched: launched, ct: ct);
            }
            if (result.Outcome is LaunchOutcome.Started or LaunchOutcome.Unconfirmed)
            {
                // The prompt that started a session is not left to start the next one; an agent's
                // was taken from the payload already, and the box is a person's.
                if (done.Prompt is { } consumed) { await ClearPromptsAsync(consumed, ct); }
                // The selectors were re-read on the next refresh: what is resumable has changed.
                launchOptionsAt = DateTimeOffset.MinValue;
                if (done.Driver == "agent" && result.Session is { Length: > 0 } session) { ArmLaunchedDriver(session, now, done.Request, done.Principal); }
            }
            launchesDone.TryDequeue(out _);
            if (done.RequestId is { } settled) { launchesUnsettled.Remove(settled); }
            if (ReferenceEquals(launchHolder, done.Holder)) { launchHolder = null; }
            log($"Home Assistant connector: launch {done.Request.Request[..8]} {outcome}{(result.Session is { } sid ? $" as {sid[..Math.Min(8, sid.Length)]}" : "")}{(note.Length > 0 ? $": {note}" : "")}");
        }
    }

    void ArmLaunchedDriver(string sessionId, DateTimeOffset now, LaunchRequest request, string? principal)
    {
        lock (gate)
        {
            // Already published, as a launch that registered before it was reported is: its
            // activity is published again with the agent as its driver.
            if (published.TryGetValue(sessionId, out var p)) { p.ArmLaunch(now, request.Prompt, request.Resume is not null, principal); dirty.Add(sessionId); return; }
            launchedByAgent[sessionId] = (now, request.Prompt, request.Resume is not null, principal);
        }
    }

    // The launch card's rows, for the capability flags; none when it is not served here.
    HaPayloads.LaunchRows? LaunchCapabilities()
    {
        if (!launchServing) { return null; }
        var offered = launchOptions;
        return new HaPayloads.LaunchRows(
            Profile: offered is not null && (Agency(offered)?.Profiles?.Count ?? 0) > 0,
            Resume: offered is not null && offered.Agents.Count > 0,
            Agent: offered is not null && offered.Agents.Count > 1);
    }

    // Called under gate when a session is first published.
    void ApplyLaunchedDriver(string sessionId, Published p, DateTimeOffset now)
    {
        if (launchedByAgent.Remove(sessionId, out var arm) && now - arm.At < options.DriverArm) { p.ArmLaunch(arm.At, arm.Prompt, arm.Resumed, arm.Principal); }
    }

    // Set-CopilotMqttNewSessionResult. Best effort where a press has been taken already: a note
    // that could not be shown must not stop the launch it describes, or leave an agent's outcome
    // at starting. Strict for what a launch came to, which the next pass then tries again.
    async Task LaunchNoteAsync(string text, CancellationToken ct, bool strict = false)
    {
        try { await ha.PublishAsync(HaContract.LaunchResultTopic(Slug), HaContract.LaunchNote(text), true, ct); }
        catch (Exception e) when (!strict && e is not (OperationCanceledException or AgentHaBridgeRunning))
        {
            log($"Home Assistant connector could not show the launch note ({text}): {Describe(e)}");
        }
    }

    // Set-DaemonLaunchOutcome: newest first; never throws, since the launch it describes has
    // happened either way.
    async Task OutcomeAsync(string request, string outcome, string note, string session = "", JsonObject? launched = null, string pressed = "", bool record = true, CancellationToken ct = default)
    {
        if (record) { Record(request, outcome, session); }
        var previous = launchOutcomes.FirstOrDefault(o => o["request"]!.GetValue<string>() == request);
        if (previous is not null)
        {
            launched ??= previous["launched"]?.DeepClone().AsObject();
            if (pressed.Length == 0) { pressed = previous["pressed"]!.GetValue<string>(); }
            launchOutcomes.Remove(previous);
        }
        launchOutcomes.Insert(0, new JsonObject
        {
            ["request"] = request,
            ["outcome"] = outcome,
            ["session"] = session,
            ["note"] = note,
            ["pressed"] = pressed,
            ["at"] = time.GetUtcNow().ToString("o", CultureInfo.InvariantCulture),
            ["launched"] = launched?.DeepClone(),
        });
        TrimOutcomes();
        await PublishOutcomesAsync($"the launch outcome for {request}", ct);
    }

    async Task PublishOutcomesAsync(string what, CancellationToken ct)
    {
        try
        {
            await PublishAsync(HaContract.LaunchOutcomeTopic(Slug), new JsonObject { ["recent"] = new JsonArray([.. launchOutcomes.Select(o => (JsonNode)o.DeepClone())]) }, true, ct);
        }
        catch (Exception e) when (e is not (OperationCanceledException or AgentHaBridgeRunning))
        {
            log($"Home Assistant connector: {what} could not be published: {Describe(e)}");
        }
    }

    // Without the host's record, the latest five, as the daemon keeps. With it, every outcome of
    // the last 24 hours (the record's retention) and of any request not finished, newest first,
    // up to what the sensor's attributes can carry (HaContract.LaunchOutcomesPublished).
    void TrimOutcomes()
    {
        if (launcher?.Requests is not { } store)
        {
            while (launchOutcomes.Count > HaContract.LaunchOutcomesKept) { launchOutcomes.RemoveAt(launchOutcomes.Count - 1); }
            return;
        }
        var now = time.GetUtcNow();
        launchOutcomes.RemoveAll(o => store.Get(o["request"]!.ToString()) is null
            && !(DateTimeOffset.TryParse(o["at"]?.ToString(), CultureInfo.InvariantCulture, DateTimeStyles.None, out var at) && now - at < LaunchRequestStore.Retention));
        var bytes = 0;
        for (var i = 0; i < launchOutcomes.Count; i++)
        {
            bytes += System.Text.Encoding.UTF8.GetByteCount(HaContract.Serialize(launchOutcomes[i])) + 1;
            if (i < HaContract.LaunchOutcomesPublished && bytes <= HaContract.LaunchOutcomesBytes) { continue; }
            launchOutcomes.RemoveRange(i, launchOutcomes.Count - i);
        }
    }

    // What the outcomes say when this connector takes the machine (at start, and again after
    // agent-ha-bridge had it meanwhile), taken back before any press is: the requests they name
    // were served, so a payload that could not be cleared is not served again, and the history
    // agents read goes on rather than starting over or being overwritten with an older one. One
    // left at starting, other than this connector's own unsettled launches, was cut off;
    // whether it started is not known, so it is said to be unconfirmed rather than launched
    // again. False while the record cannot be read.
    async Task<bool> RestoreOutcomesAsync(CancellationToken ct)
    {
        if (launchOutcomesRestored) { return true; }
        HaState? state;
        try { state = await ha.GetStateAsync(LaunchEntity("sensor", "new_session_result"), ct); }
        catch (Exception e) when (e is not (OperationCanceledException or AgentHaBridgeRunning)) { return false; }
        launchOutcomesRestored = true;
        var store = launcher?.Requests;
        var recent = state?.Attributes is { ValueKind: JsonValueKind.Object } a && a.TryGetProperty("recent", out var r) && r.ValueKind == JsonValueKind.Array ? r : (JsonElement?)null;
        if (recent is null && store is null) { return true; }
        // What Home Assistant holds is the newest account, whoever wrote it; with the host's
        // record, the record's own requests are told as it says.
        launchOutcomes.Clear();
        var cut = store is not null;
        var shown = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        foreach (var item in recent?.EnumerateArray().Take(store is null ? HaContract.LaunchOutcomesKept : HaContract.LaunchOutcomesPublished) ?? [])
        {
            if (JsonNode.Parse(item.GetRawText()) is not JsonObject o || o["request"] is not JsonValue v0 || !v0.TryGetValue<string>(out var id)) { continue; }
            if (store?.Get(id) is not null) { shown.TryAdd(id, o); continue; }
            if (o["outcome"] is JsonValue v && v.TryGetValue<string>(out var outcome) && outcome == "starting" && !launchesUnsettled.Contains(id))
            {
                o["outcome"] = "unconfirmed";
                o["note"] = RestartedNote;
                cut = true;
            }
            launchOutcomes.Add(o);
            if (!launchRequestsHandled.Contains(id, StringComparer.Ordinal)) { launchRequestsHandled.Add(id); }
        }
        foreach (var held in store?.All() ?? [])
        {
            // Queued or launching, and not this connector's unsettled launch: cut off, so said to
            // be unconfirmed rather than started (again).
            if (!held.Finished && !launchesUnsettled.Contains(held.Id)) { Record(held.Id, "unconfirmed", ""); }
            launchOutcomes.Add(Told(store!.Get(held.Id) ?? held, shown.GetValueOrDefault(held.Id)));
        }
        if (store is not null)
        {
            launchOutcomes.Sort((x, y) => string.CompareOrdinal(y["at"]?.ToString(), x["at"]?.ToString()));
            TrimOutcomes();
        }
        if (cut) { await PublishOutcomesAsync("the launch outcomes", ct); }
        return true;
    }

    // Format-DaemonInstant.
    static string Instant(DateTimeOffset at) => at.UtcDateTime.ToString("o", CultureInfo.InvariantCulture);

    // Clear-CopilotMqttNewSessionPrompt.
    async Task ClearPromptPayloadAsync(CancellationToken ct)
    {
        try { await ha.PublishAsync(HaContract.PromptPayloadTopic(Slug), "{}", true, ct); }
        catch (Exception e) when (e is not (OperationCanceledException or AgentHaBridgeRunning)) { log($"Home Assistant connector could not clear the launch prompt payload: {Describe(e)}"); }
    }

    // Clear-DaemonLaunchPrompt: both boxes, each only while it still holds what the launch took.
    // The launch is done a while after the press, and a person's next prompt or an agent's next
    // request written meanwhile is not this launch's to clear.
    async Task ClearPromptsAsync(Consumed consumed, CancellationToken ct)
    {
        var box = LaunchEntity("text", "new_prompt");
        if (!Stale(consumed.Box) && consumed.Box != HaDecision.ReplyBlank && (await StateOrNullAsync(box, ct))?.State == consumed.Box)
        {
            try { await ha.CallServiceAsync("text", "set_value", new JsonObject { ["entity_id"] = box, ["value"] = HaDecision.ReplyBlank }, ct); }
            catch (Exception e) when (e is not (OperationCanceledException or AgentHaBridgeRunning)) { }
        }
        if (consumed.PayloadAt is { } stamp && PayloadStamp(await StateOrNullAsync(LaunchEntity("sensor", "new_prompt_payload"), ct)) == stamp)
        {
            await ClearPromptPayloadAsync(ct);
        }
    }

    // Which publish of the prompt payload a state is: its state is the at the card and agents
    // stamp each publish with (value_template), and nothing once it is cleared.
    static string? PayloadStamp(HaState? payload) => payload is null || Stale(payload.State) ? null : payload.State;

    // Clear-DaemonStaleNote: a note is what the last press came to; once old, it only sits there.
    async Task ExpireLaunchNoteAsync(CancellationToken ct)
    {
        var state = await StateOrNullAsync(LaunchEntity("sensor", "new_session_result"), ct);
        if (state is null || Stale(state.State) || state.LastChanged is not { } changed) { return; }
        if (time.GetUtcNow() - changed < HaContract.LaunchNoteExpiry) { return; }
        await LaunchNoteAsync("", ct);
        log($"Home Assistant connector cleared the launch note: {state.State}");
    }
}
