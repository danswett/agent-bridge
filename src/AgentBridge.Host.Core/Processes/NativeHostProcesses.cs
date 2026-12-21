using System.ComponentModel;
using System.Diagnostics;

namespace AgentBridge.Host.Core.Processes;

public static class NativeHostProcesses
{
    public sealed record Observed(int Pid, string? Image, string? CommandLine, DateTimeOffset? StartedAt);

    public static bool IsMcpClient(string? image, DateTimeOffset? startedAt, string? commandLine) =>
        image is not null && startedAt is not null && PlainArguments(commandLine) is ["mcp"];

    // Only a run that may hold or write profile or package state blocks an update; its first argument says
    // which. Every other verb (send, inbox, fleet, status, mcp, ...) is a client of a host, whatever quoted paths
    // or text follow it: what it changes, the host it talks to changes. One that cannot be read, or whose verb
    // is not plain, still blocks: not knowing is not permission. A keeper is told apart (IsKeeper).
    public static bool IsClient(string? image, DateTimeOffset? startedAt, string? commandLine) =>
        image is not null && startedAt is not null && Leading(commandLine) is [{ Length: > 0 } verb, var next]
        && !HoldsState.Contains(verb)
        // audit reads, except archive, which rewrites the audit log; a second word that is not plain may be it.
        && !(verb == "audit" && next is null or "archive");

    static readonly HashSet<string> HoldsState = new(StringComparer.Ordinal)
    {
        // A profile's host, a keeper holding a headless session, a session's console, a probe's custodian.
        "serve", "keeper", "--session-console", "--probe-custodian",
        // Transactions under migration.lock: migration and rollback, and hook installs, removals and cleanups.
        "migrate", "rollback", "migration", "hooks",
        // Written by the command itself, often after a person's typed confirmation, not through a host. whoami loads
        // the identity, which makes a device key when there is none; agents lite kill writes its epoch and config.json.
        "sign-in", "whoami", "config", "workspace", "peers", "roster-pin", "host-sign", "grants", "agents", "shadow",
        "setup-unattended", "disable-unattended",
    };

    // A readable keeper holding a headless session (`keeper ...`; its working folder may be quoted, so only the first argument is read). It
    // is no serving host: its host's update stop suspends and ends it (inbox-contract §7.6), and the update waits for it to exit (Keepers).
    public static bool IsKeeper(string? image, DateTimeOffset? startedAt, string? commandLine) =>
        image is not null && startedAt is not null && FirstArgument(commandLine) == "keeper";

    public static IEnumerable<Observed> Serving(string appFolder, IEnumerable<Observed> running)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(appFolder)) + Path.DirectorySeparatorChar;
        return running.Where(p => (p.Image is null || p.Image.StartsWith(root, StringComparison.OrdinalIgnoreCase))
            && !IsClient(p.Image, p.StartedAt, p.CommandLine) && !IsKeeper(p.Image, p.StartedAt, p.CommandLine));
    }

    public static IEnumerable<Observed> Keepers(string appFolder, IEnumerable<Observed> running)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(appFolder)) + Path.DirectorySeparatorChar;
        return running.Where(p => p.Image is not null && p.Image.StartsWith(root, StringComparison.OrdinalIgnoreCase) && IsKeeper(p.Image, p.StartedAt, p.CommandLine));
    }

    static string? FirstArgument(string? commandLine)
    {
        if (string.IsNullOrEmpty(commandLine) || commandLine[0] is ' ' or '\t') { return null; }
        var end = commandLine[0] == '"' ? commandLine.IndexOf('"', 1) + 1 : commandLine.IndexOfAny([' ', '\t']);
        if (end <= 0 || end >= commandLine.Length || commandLine[end] is not (' ' or '\t') || commandLine.AsSpan(0, end)[1..^1].Contains('"')) { return null; }
        var rest = commandLine.AsSpan(end).TrimStart(" \t");
        var stop = rest.IndexOfAny(' ', '\t');
        return (stop < 0 ? rest : rest[..stop]).ToString();
    }

    public static IEnumerable<Observed> Running()
    {
        foreach (var p in Process.GetProcessesByName("agent-bridge-host"))
        {
            using (p)
            {
                string? image;
                DateTimeOffset? started = null;
                try
                {
                    _ = p.SafeHandle;
                    started = new DateTimeOffset(p.StartTime.ToUniversalTime(), TimeSpan.Zero);
                    image = p.MainModule?.FileName;
                }
                catch (InvalidOperationException) { continue; }
                catch (Exception e) when (e is Win32Exception or NotSupportedException) { image = null; }
                yield return new(p.Id, image, SystemProcessInspector.ReadCommandLine(p.Id), started);
            }
        }
    }

    // The first argument alone, as Windows reads it, when it is a plain verb (lowercase letters, digits and
    // hyphens) after the image; null when absent or written any other way. Whatever follows it is not read.
    public static string? Verb(string? commandLine) => Leading(commandLine) is [{ Length: > 0 } verb, _] ? verb : null;

    // The first two arguments after the image: each plain, "" when there is none, null when written any other
    // way (and nothing after it is read). Null when the image itself is not plainly delimited.
    static string?[]? Leading(string? commandLine)
    {
        if (string.IsNullOrEmpty(commandLine) || commandLine[0] is ' ' or '\t') { return null; }
        var quoted = commandLine[0] == '"';
        var end = quoted ? commandLine.IndexOf('"', 1) + 1 : commandLine.IndexOfAny([' ', '\t']);
        if (quoted && end == 0) { return null; }
        if (end < 0 || (!quoted && commandLine.AsSpan(0, end).Contains('"'))) { return null; }
        if (end >= commandLine.Length || commandLine[end] is not (' ' or '\t')) { return null; }
        var i = end;
        var first = Word(commandLine, ref i);
        return [first, first is { Length: > 0 } ? Word(commandLine, ref i) : null];
    }

    static string? Word(string commandLine, ref int i)
    {
        while (i < commandLine.Length && commandLine[i] is ' ' or '\t') { i++; }
        var start = i;
        while (i < commandLine.Length && commandLine[i] is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '-') { i++; }
        if (i < commandLine.Length && commandLine[i] is not (' ' or '\t')) { return null; }
        return commandLine[start..i];
    }

    // Accept only the plain argument form our launches use; ambiguous Windows quoting is unknown.
    public static string[]? PlainArguments(string? commandLine)
    {
        if (string.IsNullOrEmpty(commandLine) || commandLine[0] is ' ' or '\t') { return null; }
        var quoted = commandLine[0] == '"';
        var end = quoted ? commandLine.IndexOf('"', 1) + 1 : commandLine.IndexOfAny([' ', '\t']);
        if (quoted && end == 0) { return null; }
        if (end < 0) { end = commandLine.Length; }
        var rest = commandLine.AsSpan(end);
        if ((!quoted && commandLine.AsSpan(0, end).Contains('"')) || rest.Contains('"')
            || (rest.Length > 0 && rest[0] is not (' ' or '\t'))) { return null; }
        foreach (var c in rest) { if (char.IsWhiteSpace(c) && c is not (' ' or '\t')) { return null; } }
        return rest.ToString().Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
    }
}
