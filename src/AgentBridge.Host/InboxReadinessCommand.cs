using System.Text.Json;
using System.Text.RegularExpressions;
using AgentBridge.Local;
using AgentBridge.Protocol;
using AgentBridge.Transport;

namespace AgentBridge.Host;

// Says whether this host could turn messageDelivery.mailbox on (#5943): its build, the setting, whether a mailbox
// route is wired behind the reader ops, whether those ops answer, its profile, and proven-reader state.
// Only the default profile on a writable host with lane delivery on mailboxes (LiteReplyGate.MailboxMode, LaneComposition.Enabled):
// a named profile's, a read-only host's (delivery.readOnly or G5) or a lane-off host's reader answers, but nothing is mailboxed.
// The probe is an inbox.read whose data is not an object: the host refuses it "request" before any read or commit
// when a route is wired, and "unavailable" when none is, so the probe reads and commits nothing.
// Every verdict has its own exit code; nothing the host says is echoed, only closed words.
public static partial class InboxReadinessCommand
{
    public const string Usage = "agent-bridge-host inbox readiness [--profile <name>]";
    const int MaxValue = 256;

    public static class Exit
    {
        public const int Ready = 0, Usage = 2, Off = 10, Inert = 11, UpdateFirst = 12, Unreadable = 20;
    }

    enum Route { Wired, NotWired, NotInBuild, Unknown }

    public static async Task<int> RunAsync(IReadOnlyList<string> args, string root, TextWriter output, TextWriter error,
        Func<LocalEndpoint, Task<LocalChannel>>? connect = null)
    {
        if (Parse(args) is not { } profile) { error.WriteLine("usage: " + Usage); return Exit.Usage; }
        var folder = Path.Combine(root, profile);
        var (settings, problem) = HostSettings.Load(folder);
        var mailbox = problem is null ? settings.MessageDelivery.Mailbox : null;
        var connected = false;
        try
        {
            var endpoint = LocalEndpoint.For(folder);
            await using var channel = await (connect is null ? LocalClient.ConnectAsync(endpoint) : connect(endpoint));
            connected = true;
            return await ExecuteAsync(args, output, error,
                async (op, data) => op == Ops.Hello ? JsonSerializer.SerializeToElement(await channel.HelloAsync()) : await channel.CallAsync(op, data),
                mailbox, settings.AgentMessaging.LaneDelivery);
        }
        // On Linux and macOS a socket path too long for the OS throws ArgumentOutOfRangeException from UnixDomainSocketEndPoint.
        catch (Exception e) when (Failure(e) || !connected && e is ArgumentException)
        {
            return Report(output, error, null, null, mailbox, true, Route.Unknown, profile);
        }
    }

    internal static async Task<int> ExecuteAsync(IReadOnlyList<string> args, TextWriter output, TextWriter error,
        Func<string, object?, Task<JsonElement>> request, string? mailbox, bool laneDelivery = true)
    {
        if (Parse(args) is not { } profile) { error.WriteLine("usage: " + Usage); return Exit.Usage; }
        try { await request(Ops.Hello, null); }
        catch (Exception e) when (Failure(e)) { return Report(output, error, null, null, mailbox, laneDelivery, Route.Unknown, profile); }
        string? build = null;
        bool? readOnly = null;
        try { var status = await request(HostOps.Status, null); build = Version(status); readOnly = ReadOnly(status); }
        catch (Exception e) when (Failure(e)) { }
        Route route;
        try
        {
            route = Refusal(await request(InboxReadOps.Read, Array.Empty<string>())) switch
            {
                "request" => Route.Wired,
                "unavailable" => Route.NotWired,
                _ => Route.Unknown,
            };
        }
        catch (HostErrorException e) when (e.Message.StartsWith("unknown op " + InboxReadOps.Read, StringComparison.Ordinal)) { route = Route.NotInBuild; }
        catch (Exception e) when (Failure(e)) { route = Route.Unknown; }
        return Report(output, error, build, readOnly, mailbox, laneDelivery, route, profile);
    }

    static int Report(TextWriter output, TextWriter error, string? build, bool? readOnly, string? mailbox, bool laneDelivery, Route route, string profile)
    {
        var named = profile != "default";
        // What would leave a wired mailbox inert on this host, first match only.
        var blocked = named ? "only the default profile is mailboxed, so this profile's messages stay typed"
            : readOnly == true ? "this host is read-only (delivery.readOnly or agent-ha-bridge), so it mailboxes nothing"
            : !laneDelivery ? "agentMessaging.laneDelivery is off, so no message reaches the lane that mailboxes"
            : null;
        var (code, verdict, next) =
            mailbox is null ? (Exit.Unreadable, "unreadable", "next: fix config.json so the host can read messageDelivery.mailbox")
            : route == Route.Unknown ? (Exit.Unreadable, "unreadable", "next: start the host, or update it if it is not answering as expected, and check again")
            : route == Route.NotInBuild ? (Exit.UpdateFirst, "update-first", "next: update this host; its build has no reader ops, so a mailbox could not be read")
            : mailbox == MessageDeliverySettings.Off ? (Exit.Off, "off", route != Route.Wired
                ? "next: turning messageDelivery.mailbox on would leave it inert; this build wires no mailbox route"
                : blocked is not null ? "next: turning messageDelivery.mailbox on would leave it inert; " + blocked
                : readOnly is null ? "next: messageDelivery.mailbox is off; a route is wired, but whether this host is read-only is unknown"
                : "next: messageDelivery.mailbox is off; a route is wired, so turning it on would deliver to mailboxes")
            : route == Route.NotWired ? (Exit.Inert, "inert", "next: messageDelivery.mailbox is on but inert; this build wires no mailbox route, so messages keep their old path")
            : blocked is not null ? (Exit.Inert, "inert", "next: messageDelivery.mailbox is on but inert; " + blocked)
            : readOnly is null ? (Exit.Unreadable, "unreadable", "next: check again; the host did not say whether it is read-only, which would leave the mailbox inert")
            : (Exit.Ready, "ready", "next: nothing on this host blocks messageDelivery.mailbox");
        output.WriteLine($"build: {build ?? "unknown"}");
        output.WriteLine($"messageDelivery.mailbox: {mailbox ?? "unreadable"}");
        output.WriteLine("mailbox route: " + route switch { Route.Wired => "wired", Route.NotWired => "not wired", Route.NotInBuild => "not wired", _ => "unknown" });
        output.WriteLine("reader ops: " + route switch { Route.Wired => "answering", Route.NotWired => "not answering", Route.NotInBuild => "not in this build", _ => "unknown" });
        output.WriteLine("profile routing: " + (named ? "named profile, never mailboxed" : "default profile"));
        output.WriteLine("read-only: " + readOnly switch { true => "yes", false => "no", _ => "unknown" });
        output.WriteLine("agentMessaging.laneDelivery: " + (laneDelivery ? "on" : "off"));
        output.WriteLine("proven readers: not checked (this command does not query the host's reader adverts)");
        output.WriteLine("readiness: " + verdict);
        output.WriteLine(next);
        if (code == Exit.Unreadable && mailbox is not null)
        {
            error.WriteLine("inbox readiness: the host could not be reached or did not answer as expected");
        }
        return code;
    }

    // host.status names why the host is read-only, absent or null when it is writable; the reason is never echoed.
    static bool? ReadOnly(JsonElement status) =>
        status.ValueKind != JsonValueKind.Object ? null
        : !status.TryGetProperty("readOnly", out var v) || v.ValueKind == JsonValueKind.Null ? false
        : v.ValueKind == JsonValueKind.String ? true : null;

    // Only a dotted numeric version (optional -prerelease and +build) is printed; anything else
    // the host says, words or a trailing newline included, reads as unknown.
    static string? Version(JsonElement status) =>
        status.ValueKind == JsonValueKind.Object && status.TryGetProperty("version", out var v) && v.ValueKind == JsonValueKind.String
            && v.GetString() is { Length: <= 64 } s && VersionShape().IsMatch(s) ? s : null;

    [GeneratedRegex(@"\A[0-9]+(\.[0-9]+){1,3}(-[0-9A-Za-z-]+(\.[0-9A-Za-z-]+)*)?(\+[0-9A-Za-z-]+(\.[0-9A-Za-z-]+)*)?\z", RegexOptions.CultureInvariant)]
    private static partial Regex VersionShape();

    static string? Parse(IReadOnlyList<string> args)
    {
        if (args.Count < 2 || args[0] != "inbox" || args[1] != "readiness") { return null; }
        string? profile = null;
        for (var i = 2; i < args.Count; i += 2)
        {
            if (args[i] != "--profile" || profile is not null || i + 1 >= args.Count || args[i + 1].StartsWith("--", StringComparison.Ordinal)
                || string.IsNullOrWhiteSpace(args[i + 1]) || args[i + 1].Length > MaxValue) { return null; }
            profile = args[i + 1];
        }
        profile ??= "default";
        return Identity.IsValidProfile(profile) ? profile : null;
    }

    // An oversized request throws MessageTooLargeException, which the shared list omits; it must not crash the CLI.
    static bool Failure(Exception e) => SessionsFindCommands.Failure(e) || e is MessageTooLargeException;

    static string? Refusal(JsonElement reply) =>
        reply.ValueKind == JsonValueKind.Object && reply.TryGetProperty("refused", out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}
