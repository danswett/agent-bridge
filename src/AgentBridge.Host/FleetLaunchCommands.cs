using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AgentBridge.Blueprint.Briefs;
using AgentBridge.Host.Delivery.Launch;
using AgentBridge.Host.Fleet.Grants;
using AgentBridge.Local;
using AgentBridge.Protocol;
using AgentBridge.Transport;

namespace AgentBridge.Host;

public static class FleetLaunchCommands
{
    internal const string WatchOp = "fleet.launch.watch";
    // An ungranted launch the host answered unconfirmed (or whose answer was lost) is followed by its request id for this long: a watch never
    // launches, and a late registration (a host just restarted, a headless keeper warming up) settles the record as started (Chief, Dec 15).
    internal static readonly TimeSpan FollowWait = TimeSpan.FromSeconds(90);
    // #7799: how long a launch its target still calls starting is followed, in FollowWait rounds: the target's 10-minute start queue,
    // then its fetch (60 s), worktree (5 min), trust (120 s) and registration (60 s) waits, with margin.
    internal static readonly TimeSpan StartingFollow = TimeSpan.FromMinutes(20);
    sealed record Remaining(int Hour, int Day, int Live);
    sealed record View(Guid? Request = null, Guid? Grant = null, long? Generation = null, string? Target = null,
        string Outcome = "refused", string? Session = null, string? SessionId = null, string? Permissions = null,
        bool Registered = false, string? Reason = "bad-argument", bool Uncertain = false,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Remaining? Remaining = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? PlacementReason = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? State = null,
        // #7524: "pending" on a started launch whose audit proof the target could not read; the launch is not refused or uncertain.
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Audit = null,
        // #9088: a refusal's validated cause (Detail), beside its fixed reason code.
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Detail = null,
        // A bad-argument refusal's offending JSON field or flag, when one is known (launch P0, #7463).
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Field = null,
        // shared-launch-brief.md T2: the role, provider and digest of the launch brief the prompt was composed with.
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] LaunchBriefDigest? Brief = null)
    {
        public int Version => 1;
        public string Action => "launch";
        public string Time => DateTime.UtcNow.ToString("O");
    }
    internal static readonly string[] Reasons = ["grant-missing", "grant-expired", "grant-revoked", "grant-exhausted", "scope",
        "name-gate", "duplicate-id", "duplicate-store-full", "target-offline", "kill-switch", "peer-not-trusted",
        "person-required", "audit-unavailable", "policy", "settings", "account", "bad-argument", "unavailable", "diskLow", "warming-up", "queue-full", "queue-timeout",
        "caller-ended", "workspace", LaunchService.WorkspaceUnknownCode, "roster-unavailable", LaunchService.NotReadyCode, LaunchService.NotRegisteredCode, "unconfirmed", LaunchService.StartingCode,
        LaunchService.BusyCode, LaunchService.StartFailedCode, LaunchService.CredentialCode, LaunchService.CopilotAccountCode];

    // #9088: a Copilot account refusal's cause, shown beside its code: the target's account check text naming the credential, the
    // machine and GitHub's answer. Kept only when short, on one line and with nothing shaped like a token; otherwise there is none.
    internal static string? Detail(string? code, string? text) =>
        code == LaunchService.CopilotAccountCode && text is { Length: > 0 and <= 300 } && !text.Any(char.IsControl) && !TokenShaped.IsMatch(text) ? text : null;
    static readonly System.Text.RegularExpressions.Regex TokenShaped = new(@"gh[pousr]_|github_pat_|sk-|[A-Za-z0-9_-]{30,}");

    public static Task<int> RunAsync(IReadOnlyList<string> args, string root, TextWriter output, TextWriter error) =>
        RunAsync(args, root, output, error, Environment.GetEnvironmentVariable("AGENT_BRIDGE_TOKEN"), null, Console.In,
            standardInput: Console.OpenStandardInput);
    internal static async Task<int> RunAsync(IReadOnlyList<string> args, string root, TextWriter output, TextWriter error,
        string? token, Func<string, object?, Task<JsonElement>>? exchange, TextReader input,
        Func<string, Stream>? openPromptFile = null, Func<Stream>? standardInput = null,
        Func<LocalEndpoint, Task<IClientChannel>>? connect = null, TimeProvider? time = null)
    {
        time ??= TimeProvider.System;
        var view = new View();
        LaunchBriefDigest? brief = null;
        var exit = 2;
        var stage = "arguments";
        var sent = false;
        TimeSpan? wait = null;
        IClientChannel? channel = null;
        // #9072: --help (or -h) right after the command prints the usage, exits 0 and sends nothing.
        if (args.Count > 2 && args[2] is "--help" or "-h") { output.WriteLine(Usage); return 0; }
        try
        {
            var (launch, profile, requestedWait) = await ParseAsync(args, input, openPromptFile, standardInput, root);
            wait = requestedWait;
            view = view with { Request = launch.Request, Grant = launch.Grant, Target = launch.Target ?? "local" };
            brief = launch.Brief;
            if (string.IsNullOrWhiteSpace(token)) { view = view with { Reason = "person-required" }; exit = 4; }
            else
            {
                stage = "connect";
                var endpoint = LocalEndpoint.For(Path.Combine(root, profile));
                async Task<IClientChannel> Open() => connect is not null ? await connect(endpoint) : await LocalClient.ConnectAsync(endpoint);
                var piped = exchange is null;
                if (piped) { channel = await Open(); }
                // A launch without --wait holds out for the host's real answer, local, auto or remote alike (launch P0, Chief m62): the host
                // answers within its own queue, ready and registration waits, all well inside CallerWait, while the 15-second pipe default
                // reported a slow start or even a refusal as unconfirmed and left the host's reply nowhere to go.
                exchange ??= async (op, data) => op == Ops.Hello
                    ? JsonSerializer.SerializeToElement(await channel!.HelloAsync(), ProtocolJson.Options)
                    : await channel!.CallAsync(op, data, timeout: wait is not null && op is LaunchProtocol.Launch or WatchOp or LaunchWatch.Op ? Timeout.InfiniteTimeSpan
                        : op == LaunchProtocol.Launch ? AgentBridge.Host.Lite.FleetRemoteLaunchSender.CallerWait
                        // An ungranted watch runs until now + FollowWait, so its pipe call is held that long plus the reply budget.
                        : op == WatchOp ? FollowWait + AgentBridge.Host.Lite.FleetRemoteLaunchSender.RequestWait
                        : op == LaunchWatch.Op ? AgentBridge.Host.Lite.FleetRemoteLaunchSender.RequestWait : null);
                async Task Greet()
                {
                    stage = Ops.Hello;
                    await exchange(Ops.Hello, null);
                    stage = AgentProtocol.Hello;
                    await exchange(AgentProtocol.Hello, new AgentHelloRequest { Token = token });
                }
                await Greet();
                stage = LaunchProtocol.Launch;
                var deadline = time.GetUtcNow() + (wait ?? TimeSpan.Zero);
                sent = true;
                var submitting = exchange(LaunchProtocol.Launch, launch);
                var (lost, unplaced) = (false, false);
                try
                {
                    var response = wait is null ? await submitting : await LaunchWatch.UntilAsync(submitting, deadline, time);
                    (view, exit) = Received(launch, response);
                }
                catch (Exception e) when (e is IOException or TimeoutException)
                {
                    // Eng m47 step 2: the launch went out but its answer was lost (pipe broken or no reply in time). Ask once by this
                    // request id; a watch never launches, so a host that never got the request answers "not kept", never a second start.
                    // An auto launch's chosen machine came only in the lost answer, so it stays uncertain: resolve it on that machine.
                    (lost, unplaced, exit) = (launch.Target != "auto", launch.Target == "auto", 7);
                    error.WriteLine($"fleet launch: stage={stage} error={e.GetType().Name}" + (lost ? "; resolving by request id" : ""));
                    view = view with { Outcome = wait is null ? "unconfirmed" : "pending", Reason = "unavailable", Uncertain = true };
                    if (lost && piped && channel is { IsOpen: false })
                    {
                        await channel.DisposeAsync();
                        channel = null;
                        stage = "connect";
                        channel = await Open();
                        await Greet();
                    }
                }
                if ((wait is not null || lost || launch.Grant == Guid.Empty) && !unplaced && exit == 7)
                {
                    view = view with { Outcome = wait is null ? "unconfirmed" : "pending" };
                    stage = LaunchWatch.Op;
                    var ungranted = launch.Grant == Guid.Empty;
                    // Without --wait an ungranted launch is followed for FollowWait; a granted one's record is read as it is now. Each has
                    // its own reply budget from then.
                    var until = wait is not null ? deadline : ungranted ? time.GetUtcNow() + FollowWait : time.GetUtcNow();
                    var following = time.GetUtcNow() + StartingFollow;
                    var selected = launch with { Target = launch.Target is null ? null : view.Target, WatchUntil = until };
                    JsonElement status;
                    while (true)
                    {
                        var watching = ungranted ? exchange(WatchOp, selected)
                            : exchange(LaunchWatch.Op, new { request = launch.Request.ToString("D"), deadline = until });
                        status = await LaunchWatch.UntilAsync(watching, until + (wait is null
                            ? AgentBridge.Host.Lite.FleetRemoteLaunchSender.RequestWait : LaunchWatch.ReplyMargin), time);
                        // #7799: a launch the target says is still starting is followed again (a watch never launches), up to StartingFollow.
                        if (!ungranted || wait is not null || time.GetUtcNow() >= following
                            || ReadReceipt(status)?.Reason != LaunchService.StartingCode) { break; }
                        // A round answered before its deadline (a target clock ahead of this one) waits it out, so the follow never spins.
                        var early = until - time.GetUtcNow();
                        if (early > TimeSpan.Zero) { await Task.Delay(early, time); }
                        until = time.GetUtcNow() + FollowWait;
                        selected = selected with { WatchUntil = until };
                    }
                    // Keep the first receipt's machine and placement; a refusal with no reason code is the launch's recorded (terminal) outcome.
                    var placed = view.PlacementReason;
                    (view, exit) = ungranted ? Received(selected, status) : Watched(launch, view, status);
                    if (ungranted) { view = view with { PlacementReason = view.PlacementReason ?? placed }; }
                    if (ungranted && (view.Outcome == "unconfirmed" || (view.Outcome == "refused" && ReadReceipt(status)?.Reason is not null)))
                    { view = view with { Outcome = wait is null ? "unconfirmed" : "pending", Uncertain = true }; exit = 7; }
                    if (lost && exit == 7) { view = view with { Outcome = wait is null ? "unconfirmed" : "pending",
                        Reason = view.Reason == LaunchService.StartingCode ? view.Reason : "unconfirmed", Uncertain = true }; }
                    else if (ungranted && view.Outcome == "failed") { exit = 9; }
                    if (exit == 7 && view.Reason == LaunchService.StartingCode)
                    { error.WriteLine("fleet launch: still starting on the target; send the same request id again to follow it, never a new one"); }
                }
                else if (wait is not null && view.Outcome == "failed") { exit = 9; }
                stage = "complete";
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or ArgumentException or InvalidOperationException
            or HostErrorException or TimeoutException or System.Security.Cryptography.CryptographicException)
        {
            error.WriteLine($"fleet launch: stage={stage} error={e.GetType().Name}");
            if (e is ArgumentRefused) { error.WriteLine("fleet launch: " + e.Message); }
            var field = (e as FleetLaunchDenied)?.Field ?? (e as ArgumentRefused)?.Field;
            if (stage == "arguments" && field is not null) { error.WriteLine($"fleet launch: bad field {field}"); }
            if (stage != "complete")
            {
                var invalid = stage == "arguments" && e is JsonException or ArgumentException or FleetLaunchDenied;
                var caller = !sent && (e is LocalRefusedException || stage == AgentProtocol.Hello && e is HostErrorException);
                exit = sent ? 7 : invalid ? 2 : caller ? 4 : 6;
                view = view with { Outcome = sent ? wait is null ? "unconfirmed" : "pending" : invalid || caller ? "refused" : "failed",
                    Reason = invalid ? "bad-argument" : caller ? "person-required" : "unavailable", Uncertain = sent, Field = invalid ? field : null };
            }
        }
        finally
        {
            if (channel is not null) { await channel.DisposeAsync(); }
        }
        if (exit != 0) { error.WriteLine($"fleet launch: stage={stage} reason={view.Reason}"); }
        output.WriteLine(JsonSerializer.Serialize(view with { Brief = brief }, ProtocolJson.Options));
        return exit;
    }

    // A refusal before any send that names its argument; fleet end (#9072) uses it too.
    internal sealed class ArgumentRefused(string why, string? field = null) : ArgumentException(why)
    {
        public string? Field { get; } = field;
    }

    internal const string Usage = "usage: fleet launch [--grant <uuid>] --request <uuid>"
        + " (--name <name> --workspace <name|path> | --resume <session id> [--name <name>]) --agent <id>"
        + " [--target <node id>] [--replaces <session id>] [--role <class>] [--model <id>] [--effort <level>]"
        + " [--context <tier>] [--permissions <mode>] [--launch-profile <name>] [--display-role <role>] [--claim <text>]"
        + " [--prompt <text> | --prompt-file <path|->] [--isolated] [--end-when-idle] [--headless | --typed] [--wait [seconds]]"
        + " [--profile <name>]\n   or: fleet launch --json <file|-> [--profile <name>] [--wait [seconds]]";

    static async Task<(FleetLaunchInput Input, string Profile, TimeSpan? Wait)> ParseAsync(IReadOnlyList<string> args, TextReader input,
        Func<string, Stream>? openPromptFile, Func<Stream>? standardInput, string root)
    {
        // A known hyphenated flag is named by its trusted field name, since the refusal keeps only plain names; unknown flags stay sanitized.
        void Invalid(string? field = null) => throw new FleetLaunchDenied("bad-argument", field: field switch
        {
            "--prompt-file" => "promptFile", "--launch-profile" => "launchProfile", "--display-role" => "displayRole",
            "--end-when-idle" => "endWhenIdle", _ => field,
        });
        if (args.Count < 2 || args[0] != "fleet" || args[1] != "launch") { Invalid(); }
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var values = new Dictionary<string, object?> { ["version"] = 1 };
        var profile = "default";
        string? file = null;
        string? promptFile = null;
        string? role = null;
        string? briefRole = null;
        string? provider = null;
        TimeSpan? wait = null;
        for (var i = 2; i < args.Count; i++)
        {
            var flag = args[i];
            if (!seen.Add(flag)) { Invalid(flag); }
            if (flag == "--isolated") { values.Add("isolated", true); continue; }
            if (flag == "--end-when-idle") { values.Add("endWhenIdle", true); continue; }
            if (flag == "--headless") { if (!values.TryAdd("headless", true)) { Invalid("headless"); } continue; }
            // Headless is the default where the host can take it (owner, Dec 15); --typed opts out.
            if (flag == "--typed") { if (!values.TryAdd("headless", false)) { Invalid("headless"); } continue; }
            if (flag == "--wait")
            {
                var seconds = 600;
                if (i + 1 < args.Count && !args[i + 1].StartsWith("--", StringComparison.Ordinal))
                {
                    if (!int.TryParse(args[++i], System.Globalization.NumberStyles.None,
                        System.Globalization.CultureInfo.InvariantCulture, out seconds) || seconds <= 0) { Invalid(flag); }
                }
                wait = TimeSpan.FromSeconds(seconds);
                continue;
            }
            if (i + 1 >= args.Count) { Invalid(flag); }
            var value = args[++i];
            if (flag == "--profile") { profile = value; }
            else if (flag == "--role") { role = value; }
            else if (flag == "--brief-role") { briefRole = value; }
            else if (flag == "--provider") { provider = value; }
            else if (flag == "--json") { if (value.Length == 0 || value.Contains('\0')) { Invalid(flag); } file = value; }
            else if (flag == "--prompt-file")
            {
                if (value.Length == 0 || value.Contains('\0')) { Invalid(flag); }
                promptFile = value;
            }
            else if (flag is "--request" or "--grant" or "--target" or "--name" or "--workspace" or "--agent" or "--resume" or "--replaces"
                or "--model" or "--launch-profile" or "--effort" or "--context" or "--permissions" or "--prompt" or "--display-role" or "--claim")
            { values.Add(flag switch { "--launch-profile" => "launchProfile", "--display-role" => "displayRole", _ => flag[2..] }, value); }
            else { Invalid(flag); }
        }
        if (file is null)
        {
            // Phase 1 is grantless (#6381): no --grant is the all-zero grant. A missing required flag is named, not a bare JsonException.
            values.TryAdd("grant", Guid.Empty);
            // --resume (owner, Dec 15) reopens a stored session in its own folder: no --workspace, and --name is optional (never a fleet name).
            if (values.GetValueOrDefault("resume") is string resumed)
            {
                if (values.ContainsKey("workspace")) { throw new ArgumentRefused("--resume reopens the session in its own folder; leave out --workspace", "resume"); }
                values["workspace"] = "";
                values.TryAdd("name", "resume " + resumed);
            }
            if (new[] { "request", "name", "workspace", "agent" }.FirstOrDefault(k => !values.ContainsKey(k)) is { } missing) { throw new ArgumentRefused($"missing --{missing}", "--" + missing); }
        }
        if (!Identity.IsValidProfile(profile)) { Invalid("--profile"); }
        if (file is not null && (values.Count != 1 || promptFile is not null || role is not null || briefRole is not null || provider is not null)) { Invalid("--json"); }
        if (promptFile is not null && values.ContainsKey("prompt")) { Invalid("--prompt"); }
        FleetRoleLaunch? roleLaunch = null;
        if (role is not null)
        {
            string? Given(string key) => values.GetValueOrDefault(key) as string;
            var (settings, problem) = FleetRoleCatalog.ForLaunch(Path.Combine(root, profile), role, Given("agent"), Given("model"),
                Given("effort"), Given("context"), Given("displayRole"));
            if (settings is null) { throw new ArgumentRefused(problem!, "--role"); }
            (values["model"], values["effort"], values["context"], values["displayRole"]) = (settings.Model, settings.Effort, settings.Context, settings.Kind);
            // A lead takes its seat on this host only: a target host that predates seatRole refuses the whole launch.
            if (settings.Seat is { } seat && !values.ContainsKey("target")) { values["seatRole"] = seat; }
            roleLaunch = settings;
        }
        if (promptFile is not null)
        {
            using var promptReader = promptFile == "-" ? null
                : new StreamReader(openPromptFile?.Invoke(promptFile) ?? File.OpenRead(promptFile),
                    new UTF8Encoding(false, true), false);
            using var stdin = promptFile == "-" && standardInput is not null
                ? new StreamReader(standardInput(), new UTF8Encoding(false, true), false, leaveOpen: true) : null;
            var reader = promptReader ?? stdin ?? input;
            // Reserve an optional UTF-8 BOM and one overflow character without switching decoders.
            var buffer = new char[LaunchProtocol.MaxPrompt + 2];
            var count = await reader.ReadBlockAsync(buffer.AsMemory());
            var start = count > 0 && buffer[0] == '\ufeff' ? 1 : 0;
            var prompt = new string(buffer, start, count - start);
            if (Encoding.UTF8.GetByteCount(prompt) > LaunchProtocol.MaxPrompt) { Invalid("--prompt-file"); }
            values.Add("prompt", prompt);
        }
        if (roleLaunch?.Brief is { Length: > 0 })
        {
            var (composed, tooLong) = FleetRoleCatalog.WithBrief(roleLaunch, values.GetValueOrDefault("prompt") as string);
            if (tooLong is not null) { throw new ArgumentRefused(tooLong); }
            values["prompt"] = composed!;
        }
        var (briefed, digest, briefProblem) = LaunchBriefFor(role, roleLaunch, briefRole, provider, values.ContainsKey("resume"),
            values.GetValueOrDefault("prompt") as string, k => "--" + k);
        if (briefProblem is not null) { throw new ArgumentRefused(briefProblem); }
        // Composed once, before the request is bound, so its hash covers the brief.
        if (digest is not null) { (values["prompt"], values["brief"]) = (briefed!, digest); }
        JsonElement data;
        if (file is null) { data = JsonSerializer.SerializeToElement(values, ProtocolJson.Options); }
        else
        {
            var reader = file == "-" ? input : File.OpenText(file);
            try
            {
                var buffer = new char[LaunchProtocol.MaxRequest + 1];
                var count = await reader.ReadBlockAsync(buffer.AsMemory());
                if (count > LaunchProtocol.MaxRequest) { Invalid("--json"); }
                JsonDocument document;
                try { document = JsonDocument.Parse(new string(buffer, 0, count)); }
                catch (JsonException) { throw new FleetLaunchDenied("bad-argument", field: "--json"); }
                using (document) { data = Defaulted(document.RootElement); }
            }
            finally { if (file != "-") { reader.Dispose(); } }
        }
        var launch = FleetGrantLaunch.Parse(data);
        if (launch.Target is { } target && !(target == "auto" || target.Length == 32 && target.All(char.IsAsciiHexDigit)
            || target.Length == 29 && target.StartsWith("agent_bridge_", StringComparison.Ordinal)
                && target[13..].All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f'))) { Invalid("target"); }
        return (launch, profile, wait);
    }

    // shared-launch-brief.md T2 (Eng R3 ruling), one rule for both doors and the review relaunch: the brief role is the stated one or the
    // catalog class's briefRole, which must agree; the provider is always stated with it; exactly one brief, no fallback, and a resume (not a
    // new assignment) takes none. flag spells an argument as the door does.
    internal static (string? Prompt, LaunchBriefDigest? Brief, string? Problem) LaunchBriefFor(string? role, FleetRoleLaunch? launch,
        string? briefRole, string? provider, bool resume, string? prompt, Func<string, string> flag)
    {
        if (briefRole is not null && launch?.BriefRole is { } classBrief && classBrief != briefRole)
        { return (null, null, $"role {role} launches with brief role {classBrief}, not {briefRole}"); }
        if (briefRole is not null && launch?.Brief is not null) { return (null, null, $"{flag("brief-role")} takes no catalog role brief; launch with one brief"); }
        var launchBrief = briefRole ?? launch?.BriefRole;
        if ((launchBrief is not null || provider is not null) && resume)
        { return (null, null, $"{flag("resume")} reopens a session, not a new assignment; leave out the launch brief and {flag("provider")}"); }
        if (launchBrief is not null && provider is null) { return (null, null, $"a launch brief needs {flag("provider")} github or ado"); }
        if (launchBrief is null && provider is not null) { return (null, null, $"{flag("provider")} goes with {flag("brief-role")} or a catalog role that has a briefRole"); }
        if (launchBrief is null) { return (prompt, null, null); }
        var (brief, problem) = LaunchBrief.Compose(launchBrief, provider!, prompt ?? "");
        return brief is null ? (null, null, problem) : (brief.Prompt, new LaunchBriefDigest(brief.Role, brief.Provider, brief.Digest), null);
    }

    // A --json launch takes the same defaults as flags (launch P0, #7463): no "version" is 1 and no "grant" is the all-zero (grantless) grant.
    // Every member is copied as written, duplicates included, so Parse still refuses them by name.
    static JsonElement Defaulted(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object || root.TryGetProperty("version", out _) && root.TryGetProperty("grant", out _)) { return root.Clone(); }
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            if (!root.TryGetProperty("version", out _)) { writer.WriteNumber("version", 1); }
            if (!root.TryGetProperty("grant", out _)) { writer.WriteString("grant", Guid.Empty.ToString("D")); }
            foreach (var member in root.EnumerateObject()) { member.WriteTo(writer); }
            writer.WriteEndObject();
        }
        using var document = JsonDocument.Parse(buffer.ToArray());
        return document.RootElement.Clone();
    }

    static (View View, int Exit) Watched(FleetLaunchInput input, View view, JsonElement data)
    {
        var status = ReadWatchStatus(data, input.Request, view.SessionId);
        var session = status.Session is null ? null : Guid.Parse(status.Session).ToString("D");
        // The request store cannot prove the grant's process-bound registration and counter commit.
        var pending = status.State is "queued" or "launching" or "starting" or "following" or "launched" || status.Code == "unconfirmed";
        var refused = status.State == "refused";
        return (view with
        {
            Outcome = pending ? "pending" : status.State, State = status.State, Registered = false, Uncertain = pending,
            SessionId = session, Session = session is null ? null : Guid.Parse(session).ToString("N")[..16],
            Reason = status.State == "launched" ? "unconfirmed" : status.State == "waiting-on-person" ? "person-required" : status.Code ?? (refused ? "policy" : null)
        }, pending ? 7 : status.State == "waiting-on-person" ? 8 : refused
            ? status.Code is "audit-unavailable" or "unavailable" or "roster-unavailable" ? 6 : status.Code == "bad-argument" ? 2 : 5 : 9);
    }

    internal static AgentLaunchStatus ReadWatchStatus(JsonElement data, Guid expectedRequest, string? expectedSession = null)
    {
        if (!HasFields(data, "request", "state", "queuedAt", "changedAt")) { throw new JsonException("invalid launch status"); }
        var json = new JsonSerializerOptions(ProtocolJson.Options);
        json.Converters.Insert(0, new LaunchDeadlineConverter());
        var status = data.Deserialize<AgentLaunchStatus>(json) ?? throw new JsonException("missing launch status");
        if (!Guid.TryParseExact(status.Request, "D", out var request) || request != expectedRequest
            || status.QueuedAt == default || status.ChangedAt < status.QueuedAt || status.KeptUntil < status.ChangedAt
            || status.State is not ("queued" or "launching" or "starting" or "following" or "launched" or "waiting-on-person" or "refused" or "failed")
            || status.Code is { } code && !Reasons.Contains(code, StringComparer.Ordinal)
                && code is not ("process-exited" or "not-ready-in-time" or "not-registered-in-time" or "abort-unverified" or "restarted" or "queue-timeout" or "failed" or "unconfirmed" or "busy" or "refused"))
        { throw new JsonException("invalid launch status fields"); }
        string? session = null;
        if (status.Session is { } full)
        {
            if (!Guid.TryParseExact(full, "D", out var id) || id == Guid.Empty) { throw new JsonException("invalid session"); }
            session = id.ToString("D");
            if (expectedSession is not null && expectedSession != session) { throw new JsonException("session mismatch"); }
        }
        if (status.State == "launched" && session is null) { throw new JsonException("missing session"); }
        return status;
    }

    static (View View, int Exit) Received(FleetLaunchInput input, JsonElement data)
    {
        var receipt = ReadReceipt(data);
        if (receipt is null || receipt.Request != input.Request || receipt.Grant != input.Grant || receipt.Result is null
            || !Enum.IsDefined(receipt.Result.Outcome) || receipt.Generation < 0
            || receipt.Permissions is not (null or "ask" or "allowAll")
            || input.Target == "auto" && (receipt.Target is not null && !Wire.IsDeviceId(receipt.Target)
                || receipt.Registered && (receipt.Target is null || string.IsNullOrWhiteSpace(receipt.PlacementReason)))
            || receipt.PlacementReason is { } placement && (placement.Length > 200 || placement.Any(char.IsControl))
            || receipt.Reason is { } reason && !Reasons.Contains(reason, StringComparer.Ordinal)
            || receipt.Caps is { } caps && (!GrantValidator.Positive(caps) || caps.Hourly > 1000 || caps.Daily > 5000 || caps.Live > 100)
            || receipt.Usage is { } usage && (usage.Hourly < 0 || usage.Daily < 0 || usage.Live < 0))
        { throw new JsonException("invalid receipt fields"); }
        string? session = null;
        if (receipt.Result.Session is { } full)
        {
            if ((!Guid.TryParseExact(full, "D", out var id) && !Guid.TryParseExact(full, "N", out id)) || id == Guid.Empty)
            { throw new JsonException("invalid session"); }
            session = id.ToString("D");
        }
        var confirmed = receipt.Result.Outcome == LaunchOutcome.Started && receipt.Registered;
        // Legacy grant replays keep their recorded session and permissions without inventing caps or remaining capacity.
        var legacy = receipt.Caps is null && receipt.Reason == "policy";
        if (receipt.Registered && (!confirmed || session is null || receipt.Permissions is null
            || input.Grant != Guid.Empty && (receipt.Generation <= 0 || receipt.Caps is null && !legacy || receipt.Usage is null)
            || input.Permissions is not null && input.Permissions != receipt.Permissions))
        { throw new JsonException("invalid registration"); }
        var outcome = confirmed ? "started" : receipt.Result.Outcome switch
        { LaunchOutcome.Refused or LaunchOutcome.Busy => "refused", LaunchOutcome.Failed => "failed", _ => "unconfirmed" };
        var uncertain = outcome == "unconfirmed";
        var remaining = receipt.Caps is { } limit && receipt.Usage is { } spent
            ? new Remaining(Math.Max(0, limit.Hourly - spent.Hourly), Math.Max(0, limit.Daily - spent.Daily), Math.Max(0, limit.Live - spent.Live)) : null;
        return (new(input.Request, input.Grant, receipt.Generation > 0 ? receipt.Generation : null,
            input.Target == "auto" ? receipt.Target ?? "auto" : input.Target ?? "local",
            outcome, session is null ? null : Guid.Parse(session).ToString("N")[..16], session, receipt.Permissions,
            confirmed, confirmed ? null : receipt.Reason ?? (uncertain ? "unconfirmed" : "policy"), uncertain, remaining, receipt.PlacementReason,
            Audit: confirmed && receipt.Reason == FleetGrantLaunch.AuditPending ? "pending" : null, Detail: confirmed ? null : Detail(receipt.Reason, receipt.Result.Reason)),
            confirmed ? 0 : uncertain ? 7 : receipt.Reason is "audit-unavailable" or "unavailable" or "roster-unavailable" ? 6 : receipt.Reason == "bad-argument" ? 2 : 5);
    }

    internal static FleetLaunchReceipt? ReadReceipt(JsonElement data)
    {
        // Check the raw peer fields before normalization can turn missing fields into explicit defaults.
        if (!HasFields(data, "result") || !HasFields(data.EnumerateObject()
                .Single(p => p.Name.Equals("result", StringComparison.OrdinalIgnoreCase)).Value, "outcome")
            || data.EnumerateObject().Any(p => p.Name.Equals("usage", StringComparison.OrdinalIgnoreCase)
                && p.Value.ValueKind != JsonValueKind.Null && !HasFields(p.Value, "hourly", "daily", "live")))
        { throw new JsonException("invalid receipt"); }
        return data.Deserialize<FleetLaunchReceipt>(ProtocolJson.Options);
    }

    static bool HasFields(JsonElement data, params string[] fields) =>
        data.ValueKind == JsonValueKind.Object && fields.All(field => data.EnumerateObject()
            .Any(p => p.Name.Equals(field, StringComparison.OrdinalIgnoreCase)))
        && !data.EnumerateObject().GroupBy(p => p.Name, StringComparer.OrdinalIgnoreCase).Any(g => g.Count() != 1);
}
