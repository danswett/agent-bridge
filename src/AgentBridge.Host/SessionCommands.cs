using System.Text.Json;
using System.Text.Json.Nodes;
using AgentBridge.Host.Core;
using AgentBridge.Local;
using AgentBridge.Protocol;
using AgentBridge.Transport;

namespace AgentBridge.Host;

public static class SessionCommands
{
    public static async Task<int?> TryRunAsync(IReadOnlyList<string> args, string root, TextWriter output, TextWriter error,
        CancellationToken ct = default, Func<LocalEndpoint, CancellationToken, Task<IClientChannel>>? connect = null)
    {
        var verb = args.FirstOrDefault();
        if (verb is not ("sessions" or "get" or "watch" or "usage" or "history" or "reply")) { return null; }
        int Fail(int code, string message) { error.WriteLine($"agent-bridge-host {verb}: {message}"); return code; }
        var words = new List<string>();
        var options = new Dictionary<string, string?>(StringComparer.Ordinal);
        for (var i = 1; i < args.Count; i++)
        {
            var arg = args[i];
            if (arg == "--") { words.AddRange(args.Skip(i + 1)); break; }
            if (!arg.StartsWith("--", StringComparison.Ordinal)) { words.Add(arg); continue; }
            var flag = arg == "--compact" || arg == "--json" && verb == "watch";
            var value = arg == "--profile" || arg == "--cursor" && verb == "sessions"
                || arg is ("--before" or "--limit") && verb == "history"
                || arg is ("--copilot-home" or "--claude-home" or "--codex-home") && verb is ("sessions" or "get" or "watch" or "usage");
            if (!flag && !value || options.ContainsKey(arg)) { return Fail(2, "invalid or repeated option"); }
            if (value && (++i >= args.Count || args[i].StartsWith("--", StringComparison.Ordinal))) { return Fail(2, "option needs a value"); }
            options.Add(arg, value ? args[i] : null);
        }
        string? Option(string name) => options.GetValueOrDefault(name);
        var profile = Option("--profile") ?? "default";
        if (!Identity.IsValidProfile(profile) || words.Count != (verb == "reply" ? 3 : verb is "get" or "history" ? 1 : 0)
            || words.Any(string.IsNullOrWhiteSpace))
        { return Fail(2, "invalid arguments or profile; see docs/protocol/local-pipe.md#command-line-doors"); }
        object data = new { };
        var op = verb switch
        {
            "sessions" => Ops.SessionsList, "get" => Ops.SessionGet, "watch" => Ops.SessionsSubscribe,
            "usage" => UsageProtocol.Get, "history" => HistoryProtocol.Op, _ => Ops.SessionReply,
        };
        if (verb == "sessions") { data = new { cursor = Option("--cursor") }; }
        if (verb == "get") { data = new { id = words[0] }; }
        if (verb == "history")
        {
            int? limit = null;
            if (Option("--limit") is { } count)
            {
                if (!int.TryParse(count, out var number)) { return Fail(2, "limit must be a whole number"); }
                limit = number;
            }
            var request = new HistoryRequest { Id = words[0], Before = Option("--before"), Limit = limit };
            if (HistoryProtocol.Check(request) is { } problem) { return Fail(2, problem); }
            data = request;
        }
        if (verb == "reply")
        {
            var request = new ReplyRequest { Id = words[0], Request = words[1], Text = words[2] };
            if (!Guid.TryParseExact(request.Request, "D", out var uuid) || uuid == Guid.Empty)
            { return Fail(2, "reply needs a nonempty request UUID"); }
            if (Replies.Check(request) is { } problem) { return Fail(2, problem); }
            data = request;
        }
        var submitted = false;
        try
        {
            IClientChannel channel;
            try
            {
                channel = await (connect ?? (async (endpoint, token) => await LocalClient.ConnectAsync(endpoint, ct: token)))(
                    LocalEndpoint.For(Path.Combine(root, profile)), ct);
            }
            // Only absence before hello permits the pre-existing offline readers, never a refusal or a lost host.
            catch (HostNotRunningException) when (verb is ("sessions" or "get" or "watch" or "usage") && !options.ContainsKey("--cursor"))
            { return null; }
            await using var owned = channel;
            var hello = await channel.HelloAsync(ct);
            if (verb == "history" && !hello.Capabilities.Contains(HistoryProtocol.Capability))
            { return Fail(1, "history unavailable from this host"); }
            if (verb == "watch")
            {
                var (_, before) = await channel.CallOrderedAsync(op, data, ct: ct);
                var sequence = Math.Max(before, 0);
                await foreach (var ev in channel.Events.ReadAllAsync(ct))
                {
                    if (ev.Seq <= before) { continue; }
                    if (ev.Seq != sequence + 1) { return Fail(1, "watch event gap; restart watch for a fresh snapshot"); }
                    sequence = ev.Seq;
                    if (ev.Name is not (Events.SessionUpsert or Events.SessionRemove or Events.SessionsSynced or Events.DiscoveryChanged)) { continue; }
                    object shown = ev.Name switch
                    {
                        Events.SessionUpsert => Received.Read<Session>(ev.Data),
                        Events.SessionRemove => Received.Read<SessionRemoved>(ev.Data),
                        Events.SessionsSynced => Received.Read<SessionsSynced>(ev.Data),
                        _ => ev.Data,
                    };
                    output.WriteLine(options.ContainsKey("--json") ? CliJson(new { ev = ev.Name, data = ev.Data }, ProtocolJson.Options)
                        : Describe(new SessionEvent(ev.Name, shown)));
                }
                ct.ThrowIfCancellationRequested();
                return Fail(1, "host disconnected; restart watch for a fresh snapshot");
            }
            submitted = verb == "reply";
            var result = await channel.CallAsync(op, data, timeout: TimeSpan.FromSeconds(60), ct: ct);
            if (result.ValueKind != JsonValueKind.Object) { throw new JsonException(); }
            output.WriteLine(CliJson(result, new JsonSerializerOptions(ProtocolJson.Options) { WriteIndented = !options.ContainsKey("--compact") }));
            if (verb == "reply")
            {
                var outcome = result.TryGetProperty("outcome", out var state) && state.ValueKind == JsonValueKind.String ? state.GetString() : null;
                return outcome switch
                {
                    "delivered" => 0, "refused" or "stale" or "busy" => Fail(4, outcome),
                    _ => Fail(3, "unconfirmed; do not retry with a new request UUID"),
                };
            }
            return result.TryGetProperty("missing", out var missing) && missing.ValueKind == JsonValueKind.True
                || result.TryGetProperty("stale", out var stale) && stale.ValueKind == JsonValueKind.True
                || result.TryGetProperty("unavailable", out _) ? Fail(1, "host result unavailable (see JSON)") : 0;
        }
        catch (OperationCanceledException) when (verb == "watch" && ct.IsCancellationRequested) { return 0; }
        catch (HostErrorException) { return Fail(verb == "reply" ? 4 : 1, "host refused the request"); }
        catch (Exception e) when (e is IOException or TimeoutException or UnauthorizedAccessException or JsonException or OperationCanceledException)
        { return Fail(submitted ? 3 : 1, submitted ? "unconfirmed; do not retry with a new request UUID" : "local host unavailable"); }
    }

    // Offline `watch --json` (no host: this reads the CLIs' files itself).
    internal static string OfflineWatchJson(SessionEvent ev) => CliJson(new { ev = ev.Name, data = ev.Data }, ProtocolJson.Options);

    // All of this command line's JSON (sessions, get, history and watch --json, from the host or offline) leaves out an
    // approval's Input (Eng R6 on #8481): each question's input becomes inputLength, its length in UTF-16 code units, so a
    // script, its log or a file it writes learns only that there is one. `approve` shows the text to the person.
    internal static string CliJson(object? value, JsonSerializerOptions options)
    {
        var node = JsonSerializer.SerializeToNode(value, options);
        WithoutInput(node, false);
        return node?.ToJsonString(options) ?? "null";
    }

    static void WithoutInput(JsonNode? node, bool question)
    {
        if (node is JsonArray array) { foreach (var item in array) { WithoutInput(item, false); } return; }
        if (node is not JsonObject o) { return; }
        if (question && o.TryGetPropertyValue("input", out var input))
        {
            o.Remove("input");
            o["inputLength"] = input is JsonValue v && v.TryGetValue<string>(out var text) ? text.Length : 0;
        }
        foreach (var (name, child) in o.ToList()) { WithoutInput(child, name == "question"); }
    }

    internal static string Describe(SessionEvent ev) => ev.Data switch
    {
        Session s => $"{DateTimeOffset.UtcNow:HH:mm:ss.fff} upsert {s.Id} {s.Agent} {s.Status} since {s.StatusSince:HH:mm:ss} tool={s.Activity.CurrentTool?.Name ?? "-"} question={(s.Question is null ? "-" : s.Question.Kind.ToString())} \"{s.Title}\"",
        SessionRemoved r => $"{DateTimeOffset.UtcNow:HH:mm:ss.fff} remove {r.Id}",
        SessionsSynced y => $"{DateTimeOffset.UtcNow:HH:mm:ss.fff} synced revision {y.Revision}",
        _ => ev.Name,
    };
}
