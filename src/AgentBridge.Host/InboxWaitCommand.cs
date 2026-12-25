using System.Globalization;
using System.Text.Json;
using AgentBridge.Local;
using AgentBridge.Transport;

namespace AgentBridge.Host;

// #9085 S3: no doorbell is typed into an elevated session, so it waits on its own mailbox instead. This asks the host's
// inbox.unread every two seconds and prints the doorbell line once mail is unread; it reads and acks nothing.
public static class InboxWaitCommand
{
    public const string Usage = "agent-bridge-host inbox wait --session-id <id> [--timeout <seconds>] [--profile <name>]";
    public const int TimedOut = 32;
    const int DefaultTimeout = 600, MaxTimeout = 86400;
    static readonly TimeSpan Every = TimeSpan.FromSeconds(2);

    sealed record Options(string Session, TimeSpan Timeout, string Profile);

    public static async Task<int> RunAsync(IReadOnlyList<string> args, string root, TextWriter output, TextWriter error)
    {
        if (Parse(args) is not { } options) { error.WriteLine("usage: " + Usage); return InboxReadCommand.Exit.Usage; }
        var connected = false;
        LocalChannel? channel = null;
        try
        {
            var endpoint = LocalEndpoint.For(Path.Combine(root, options.Profile));
            // #9121 review: connecting and the hello spend the same timeout as the requests, so a host that stalls in either is 32.
            async Task Open(TimeSpan budget)
            {
                using var cut = new CancellationTokenSource(budget);
                try
                {
                    channel = await LocalClient.ConnectAsync(endpoint, budget, cut.Token);
                    connected = true;
                    await channel.HelloAsync(cut.Token);
                }
                catch (OperationCanceledException) when (cut.IsCancellationRequested) { throw new TimeoutException("inbox wait: the timeout ended while connecting"); }
            }
            return await ExecuteAsync(args, output, error, Open, (data, budget) => channel!.CallAsync(InboxReadOps.Unread, data, budget), TimeProvider.System,
                d => Task.Delay(d));
        }
        catch (Exception e) when (InboxReadCommand.Failure(e) || !connected && e is ArgumentException) { return Unreachable(error); }
        finally { if (channel is not null) { await channel.DisposeAsync(); } }
    }

    internal static async Task<int> ExecuteAsync(IReadOnlyList<string> args, TextWriter output, TextWriter error,
        Func<TimeSpan, Task> open, Func<object, TimeSpan, Task<JsonElement>> unread, TimeProvider time, Func<TimeSpan, Task> delay)
    {
        if (Parse(args) is not { } options) { error.WriteLine("usage: " + Usage); return InboxReadCommand.Exit.Usage; }
        var until = time.GetUtcNow() + options.Timeout;
        try { await open(options.Timeout); }
        catch (Exception e) when (InboxReadCommand.Failure(e)) { return time.GetUtcNow() >= until ? Expired(error) : Unreachable(error); }
        // #9085 S3d-2: the first ask proves the reader, as a read would, so mail held for an unproven elevated session is filed and can
        // wake this wait; later asks only look.
        var first = true;
        while (true)
        {
            // Each request is bounded by what is left of the timeout, and a reply that comes after it is not acted on.
            var left = until - time.GetUtcNow();
            if (left <= TimeSpan.Zero) { return Expired(error); }
            JsonElement reply;
            try { reply = await unread(first ? (object)new { session = options.Session, prove = "reader" } : new { session = options.Session }, left); first = false; }
            catch (Exception e) when (InboxReadCommand.Failure(e)) { return time.GetUtcNow() >= until ? Expired(error) : Unreachable(error); }
            if (time.GetUtcNow() > until) { return Expired(error); }
            if (reply.ValueKind == JsonValueKind.Object && reply.TryGetProperty("refused", out var refused))
            {
                var reason = refused.ValueKind == JsonValueKind.String ? refused.GetString()! : "";
                if (InboxReadCommand.Refusals.TryGetValue(reason, out var code)) { error.WriteLine($"inbox wait: refused {reason}"); return code; }
                error.WriteLine("inbox wait: refused (unknown reason)");
                return InboxReadCommand.Exit.Refused;
            }
            if (reply.ValueKind != JsonValueKind.Object || !reply.TryGetProperty("text", out var text) || text.ValueKind != JsonValueKind.String)
            { return Unreachable(error); }
            if (text.GetString() is { Length: > 0 } line)
            {
                try { output.WriteLine(line); output.Flush(); return InboxReadCommand.Exit.Ok; }
                catch (Exception e) when (e is IOException or ObjectDisposedException)
                { error.WriteLine("inbox wait: could not print the line"); return InboxReadCommand.Exit.PrintFailed; }
            }
            left = until - time.GetUtcNow();
            if (left <= TimeSpan.Zero) { return Expired(error); }
            await delay(left < Every ? left : Every);
        }
    }

    static Options? Parse(IReadOnlyList<string> args)
    {
        if (args.Count < 2 || args[0] != "inbox" || args[1] != "wait") { return null; }
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 2; i < args.Count; i += 2)
        {
            if (args[i] is not ("--session-id" or "--timeout" or "--profile") || i + 1 >= args.Count
                || args[i + 1].StartsWith("--", StringComparison.Ordinal) || string.IsNullOrWhiteSpace(args[i + 1])
                || args[i + 1].Length > 256 || !values.TryAdd(args[i], args[i + 1])) { return null; }
        }
        var profile = values.GetValueOrDefault("--profile", "default");
        var seconds = DefaultTimeout;
        if (!values.TryGetValue("--session-id", out var session) || !Identity.IsValidProfile(profile)
            || values.TryGetValue("--timeout", out var timeout) && !(int.TryParse(timeout, NumberStyles.None, CultureInfo.InvariantCulture, out seconds)
                && seconds is > 0 and <= MaxTimeout))
        { return null; }
        return new(session, TimeSpan.FromSeconds(seconds), profile);
    }

    static int Expired(TextWriter error)
    {
        error.WriteLine("inbox wait: no unread messages before the timeout");
        return TimedOut;
    }

    static int Unreachable(TextWriter error)
    {
        error.WriteLine("inbox wait: refused unavailable (the host could not be reached or did not answer as expected)");
        return InboxReadCommand.Exit.Unavailable;
    }
}
