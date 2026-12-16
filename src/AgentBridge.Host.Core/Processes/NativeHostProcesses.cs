using System.ComponentModel;
using System.Diagnostics;

namespace AgentBridge.Host.Core.Processes;

public static class NativeHostProcesses
{
    public sealed record Observed(int Pid, string? Image, string? CommandLine, DateTimeOffset? StartedAt);

    public static bool IsMcpClient(string? image, DateTimeOffset? startedAt, string? commandLine) =>
        image is not null && startedAt is not null && PlainArguments(commandLine) is ["mcp"];

    // Only a run that holds profile or package state blocks an update: a profile's host (serve), a keeper
    // holding a headless session, a migration or rollback mid-transaction, and a session's console or a
    // probe's custodian. Every other verb (send, inbox, fleet, status, mcp, ...) is a client of a host that
    // holds no profile, whatever quoted paths or text follow it. One that cannot be read, or whose verb is
    // not plain, still blocks: not knowing is not permission.
    public static bool IsClient(string? image, DateTimeOffset? startedAt, string? commandLine) =>
        image is not null && startedAt is not null && Verb(commandLine) is { } verb && !HoldsState.Contains(verb);

    static readonly HashSet<string> HoldsState = new(StringComparer.Ordinal)
    {
        "serve", "keeper", "migrate", "rollback", "migration", "--session-console", "--probe-custodian",
    };

    public static IEnumerable<Observed> Serving(string appFolder, IEnumerable<Observed> running)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(appFolder)) + Path.DirectorySeparatorChar;
        return running.Where(p => (p.Image is null || p.Image.StartsWith(root, StringComparison.OrdinalIgnoreCase))
            && !IsClient(p.Image, p.StartedAt, p.CommandLine));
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
    public static string? Verb(string? commandLine)
    {
        if (string.IsNullOrEmpty(commandLine) || commandLine[0] is ' ' or '\t') { return null; }
        var quoted = commandLine[0] == '"';
        var end = quoted ? commandLine.IndexOf('"', 1) + 1 : commandLine.IndexOfAny([' ', '\t']);
        if (quoted && end == 0) { return null; }
        if (end < 0 || (!quoted && commandLine.AsSpan(0, end).Contains('"'))) { return null; }
        var i = end;
        if (i >= commandLine.Length || commandLine[i] is not (' ' or '\t')) { return null; }
        while (i < commandLine.Length && commandLine[i] is ' ' or '\t') { i++; }
        var start = i;
        while (i < commandLine.Length && commandLine[i] is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '-') { i++; }
        if (i == start || (i < commandLine.Length && commandLine[i] is not (' ' or '\t'))) { return null; }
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
