using System.Text.Json;
using AgentBridge.Local;
using AgentBridge.Host.Delivery.Launch;
using AgentBridge.Protocol;
using AgentBridge.Transport;
namespace AgentBridge.Host;
public static class LaunchStatusCommands
{
    public static Task<int> RunAsync(IReadOnlyList<string> args, string root, TextWriter output, TextWriter error) =>
        args.ElementAtOrDefault(1) == "watch" ? AgentDoorCommands.RunAsync(args, root, output, error) :
        RunAsync(args, root, output, error, null, Environment.GetEnvironmentVariable("AGENT_BRIDGE_TOKEN"));
    internal static async Task<int> RunAsync(IReadOnlyList<string> args, string root, TextWriter output, TextWriter error,
        Func<LocalEndpoint, string, object, Task<JsonElement>>? call, string? token = null, TimeProvider? time = null,
        Func<LocalEndpoint, Task<IClientChannel>>? connect = null)
    {
        int Invalid() { error.WriteLine("usage: agent-bridge-host launches status --request <guid> [--wait [<seconds>]] | list [--since <minutes>] [--json] [--profile <name>]"); return 2; }
        if (args.Count < 2 || args[0] != "launches" || args[1] is not ("status" or "list")) { return Invalid(); }
        var list = args[1] == "list";
        var options = new Dictionary<string, string>();
        var json = false;
        TimeSpan? wait = null;
        for (var i = 2; i < args.Count; i++)
        {
            if (args[i] == "--json") { if (json) { return Invalid(); } json = true; continue; }
            if (args[i] == "--wait")
            {
                if (list || wait is not null) { return Invalid(); }
                var seconds = 600;
                if (i + 1 < args.Count && !args[i + 1].StartsWith("--", StringComparison.Ordinal)
                    && (!int.TryParse(args[++i], System.Globalization.NumberStyles.None,
                        System.Globalization.CultureInfo.InvariantCulture, out seconds) || seconds <= 0)) { return Invalid(); }
                wait = TimeSpan.FromSeconds(seconds);
                continue;
            }
            if (args[i] is not ("--profile" or "--request" or "--since") || i + 1 >= args.Count
                || !options.TryAdd(args[i], args[++i])) { return Invalid(); }
        }
        var profile = options.GetValueOrDefault("--profile", "default");
        var request = options.GetValueOrDefault("--request");
        var since = 15;
        if (!Identity.IsValidProfile(profile) || (list ? request is not null : !Guid.TryParseExact(request, "D", out _))
            || (!list && options.ContainsKey("--since")) || (options.TryGetValue("--since", out var value)
                && (!int.TryParse(value, out since) || since is < 0 or > 43200))) { return Invalid(); }
        var endpoint = LocalEndpoint.For(Path.Combine(root, profile));
        if (wait is not null)
        { return await WaitAsync(endpoint, Guid.Parse(request!), wait.Value, json, output, error, call, token, time ?? TimeProvider.System, connect); }
        call ??= async (where, op, data) =>
        {
            await using var channel = await LocalClient.ConnectAsync(where);
            await channel.HelloAsync();
            return await channel.CallAsync(op, data);
        };
        var stage = "connect/request";
        try
        {
            var response = await call(endpoint, list ? "launches.list" : "launches.status",
                list ? new { since } : (object)new { request = Guid.Parse(request!).ToString("D") });
            stage = "response";
            if (list && (response.ValueKind != JsonValueKind.Array || response.GetArrayLength() > LaunchStatusLedger.Capacity))
            { throw new JsonException("invalid launch list"); }
            var rows = list ? response.EnumerateArray().Select(Parse).ToArray() : [Parse(response)];
            if (!list && Guid.Parse(rows[0].Request) != Guid.Parse(request!)) { throw new JsonException("request id mismatch"); }
            if (json) { output.WriteLine(JsonSerializer.Serialize(list ? (object)rows : rows[0], ProtocolJson.Options)); }
            else { foreach (var r in rows) { output.WriteLine($"{r.Request} {r.Outcome} session={r.Session ?? "-"} permissions={r.Permissions ?? "-"} registered={r.Registered.ToString().ToLowerInvariant()} time={r.Time:o}"); } }
            return list ? 0 : rows[0].Outcome switch { "started" when rows[0].Registered => 0, "unknown" => 3, "failed" or "refused" => 5, _ => 7 };
        }
        catch (Exception e) when (e is IOException or TimeoutException or JsonException or HostErrorException or LocalRefusedException
            or InvalidOperationException or FormatException or ArgumentNullException)
        { error.WriteLine($"launches unavailable: stage={stage} reason={e.GetType().Name}: {e.Message}"); return 6; }
    }

    static LaunchStatus Parse(JsonElement data)
    {
        if (data.ValueKind != JsonValueKind.Object || data.EnumerateObject().GroupBy(p => p.Name).Any(g => g.Count() != 1)
            || new[] { "request", "outcome", "session", "permissions", "registered", "time" }.Any(k => !data.TryGetProperty(k, out _))
            || data.GetProperty("registered").ValueKind is not (JsonValueKind.True or JsonValueKind.False))
        { throw new JsonException("invalid launch status shape"); }
        var row = data.Deserialize<LaunchStatus>(ProtocolJson.Options) ?? throw new JsonException("missing launch status");
        if (!LaunchStatusLedger.Valid(row, wire: true)) { throw new JsonException("invalid launch status fields"); }
        return row;
    }

    static async Task<int> WaitAsync(LocalEndpoint endpoint, Guid request, TimeSpan wait, bool json,
        TextWriter output, TextWriter error, Func<LocalEndpoint, string, object, Task<JsonElement>>? call,
        string? token, TimeProvider time, Func<LocalEndpoint, Task<IClientChannel>>? connect)
    {
        if (string.IsNullOrWhiteSpace(token)) { error.WriteLine("launches refused: own session credential required"); return 4; }
        var stage = "connect";
        var watching = false;
        try
        {
            await using var channel = call is not null ? null : connect is not null
                ? await connect(endpoint) : await LocalClient.ConnectAsync(endpoint);
            call ??= async (_, op, data) => op == Ops.Hello
                ? JsonSerializer.SerializeToElement(await channel!.HelloAsync(), ProtocolJson.Options)
                : await channel!.CallAsync(op, data, timeout: op == LaunchWatch.Op ? Timeout.InfiniteTimeSpan : null);
            stage = Ops.Hello; await call(endpoint, Ops.Hello, new { });
            stage = AgentProtocol.Hello; await call(endpoint, AgentProtocol.Hello, new AgentHelloRequest { Token = token });
            var deadline = time.GetUtcNow() + wait;
            stage = LaunchWatch.Op;
            watching = true;
            var response = await LaunchWatch.UntilAsync(call(endpoint, LaunchWatch.Op, new { request = request.ToString("D"), deadline }),
                deadline + LaunchWatch.ReplyMargin, time);
            stage = "response";
            var status = FleetLaunchCommands.ReadWatchStatus(response, request);
            LaunchStatus? registration = null;
            if (status.State == "launched")
            {
                // A retained request is not current registration evidence. Read the live projection once and match its session.
                stage = "registration";
                var fresh = await LaunchWatch.UntilAsync(call(endpoint, "launches.status", new { request = request.ToString("D") }),
                    deadline + LaunchWatch.ReplyMargin, time);
                stage = "response";
                registration = Parse(fresh);
                if (Guid.Parse(registration.Request) != request || registration.Session is { } session
                    && session != Guid.Parse(status.Session!).ToString("N")[..16])
                { throw new JsonException("registration mismatch"); }
            }
            var confirmed = registration is { Outcome: "started", Registered: true, Permissions: not null };
            var pending = !confirmed && (status.State is "queued" or "launching" or "starting" or "following" or "launched" || status.Code == "unconfirmed");
            var outcome = confirmed ? "started" : pending ? "pending" : status.State;
            var view = new { request = status.Request, outcome, state = status.State, session = status.Session,
                registered = confirmed, permissions = confirmed ? registration!.Permissions : null, uncertain = pending,
                code = status.Code, status.QueuedAt, status.ChangedAt, status.KeptUntil };
            output.WriteLine(json ? JsonSerializer.Serialize(view, ProtocolJson.Options)
                : $"{status.Request} {outcome} state={status.State} session={status.Session ?? "-"} registered={confirmed.ToString().ToLowerInvariant()}");
            return confirmed ? 0 : pending ? 7 : status.State == "waiting-on-person" ? 8 : status.State == "failed" ? 9
                : status.Code is "audit-unavailable" or "unavailable" or "roster-unavailable" ? 6 : status.Code == "bad-argument" ? 2 : 5;
        }
        catch (Exception e) when (watching && (e is TimeoutException || e is IOException and not LocalRefusedException))
        {
            error.WriteLine($"launches pending: stage={stage} reason={e.GetType().Name}");
            output.WriteLine(json ? JsonSerializer.Serialize(new { request, outcome = "pending", registered = false, uncertain = true }, ProtocolJson.Options)
                : $"{request:D} pending");
            return 7;
        }
        catch (Exception e) when (e is IOException or TimeoutException or JsonException or HostErrorException or LocalRefusedException
            or InvalidOperationException or FormatException or ArgumentException)
        {
            error.WriteLine($"launches unavailable: stage={stage} reason={e.GetType().Name}");
            return !watching && e is HostErrorException or LocalRefusedException ? 4 : 6;
        }
    }
}
