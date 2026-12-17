using System.Text.RegularExpressions;

namespace AgentBridge.App.Core.Feedback;

// The host log's state lines (Eng ruling m266: recent host state lines), for "Include additional diagnostic data". The host
// logs free text with accounts, device and machine names, ids and addresses in it, which masking cannot be trusted to find,
// so nothing of a line is kept but its time, a fixed label for the state it records, and the closed fields named here:
// when the host started serving, signed in or out, connected (and the reconnect count), lost its connection (minutes and
// close code) or failed to connect (the exception's type name), was taken over, restarted or stopped (and whether the app or the relay asked), whether hook intake
// is on or off, and when the local API is off. Every other line is dropped.
public static partial class HostStateLines
{
    public static string? Project(string line)
    {
        if (Stamp().Match(line) is not { Success: true } stamp) { return null; }
        var message = line[stamp.Length..];
        var label = message switch
        {
            _ when message.StartsWith("watching ", StringComparison.Ordinal) => "serving",
            _ when message.StartsWith("signed in as ", StringComparison.Ordinal) => "signed in by another process",
            _ when message.StartsWith("not signed in: ", StringComparison.Ordinal) => "not signed in",
            _ when Connected().Match(message) is { Success: true } m => m.Groups[1].Success ? $"connected, reconnect {m.Groups[1].Value}" : "connected",
            _ when Ended().Match(message) is { Success: true } m => $"connection ended after {m.Groups[1].Value}.{m.Groups[2].Value} min{(m.Groups[3].Success ? $": close code {m.Groups[3].Value}" : "")}",
            _ when Failed().Match(message) is { Success: true } m => $"connection failed: {m.Groups[1].Value}",
            _ when message.StartsWith("connection failed: ", StringComparison.Ordinal) => "connection failed",
            _ when message.StartsWith("another process took over this device on the relay", StringComparison.Ordinal) => "taken over by another process on the relay",
            _ when message.StartsWith("restarting: asked by a person's device", StringComparison.Ordinal) => "restarting, asked through the relay",
            "restarting: asked by the app" => "restarting, asked by the app",
            "stopping: asked by the app" => "stopping, asked by the app",
            _ when message.StartsWith("stopped from the ", StringComparison.Ordinal) => "stopped from the app while starting",
            "stopped" => "stopped",
            _ when message.StartsWith("the host could not prepare to stop", StringComparison.Ordinal) => "could not prepare to stop",
            _ when message.StartsWith("hook intake is on", StringComparison.Ordinal) => "hook intake on",
            _ when message.StartsWith("hook intake is off", StringComparison.Ordinal) => "hook intake off",
            _ when message.StartsWith("the local API is off", StringComparison.Ordinal) => "local API off",
            _ when message.StartsWith("Another host is already serving profile", StringComparison.Ordinal) => "another host is already serving this profile",
            _ => null,
        };
        return label is null ? null : $"{stamp.Groups[1].Value} {stamp.Groups[2].Value}:{stamp.Groups[3].Value}:{stamp.Groups[4].Value} {label}";
    }

    // HostLog: "<yyyy-MM-dd HH:mm:ss> <message>", where ':' is the culture's time separator ("10.31.08" in some); sent with ':'.
    [GeneratedRegex(@"^(\d{4}-\d\d-\d\d) (\d\d)[^\d\s]{1,3}(\d\d)[^\d\s]{1,3}(\d\d) ")]
    private static partial Regex Stamp();

    [GeneratedRegex(@"^connected as .*?(?:, reconnect (\d{1,9}))?$")]
    private static partial Regex Connected();

    // The host writes the minutes in its own culture: "1.5", "1,5", "1٫5"; sent with '.'.
    [GeneratedRegex(@"^connection ended after (\d{1,9})[^\d\s]{1,3}(\d) min: (\d{1,4})?(?: |$)")]
    private static partial Regex Ended();

    // The exception's type name alone (e.GetType().Name: no namespace), never its message.
    [GeneratedRegex(@"^connection failed: ([A-Z][A-Za-z0-9]{0,80}Exception): ")]
    private static partial Regex Failed();
}
