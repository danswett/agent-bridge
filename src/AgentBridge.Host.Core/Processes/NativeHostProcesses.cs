using System.ComponentModel;
using System.Diagnostics;

namespace AgentBridge.Host.Core.Processes;

public static class NativeHostProcesses
{
    public sealed record Observed(int Pid, string? Image, string? CommandLine, DateTimeOffset? StartedAt);

    public static bool IsMcpClient(string? image, DateTimeOffset? startedAt, string? commandLine) =>
        image is not null && startedAt is not null && PlainArguments(commandLine) is ["mcp"];

    // A readable run of a command that only talks to a host (send, inbox read, fleet list or end, mcp) holds no
    // profile, so an update neither holds nor refuses for it. Anything else (serve, a keeper holding a headless
    // session, a migration mid-transaction) still blocks.
    public static bool IsClient(string? image, DateTimeOffset? startedAt, string? commandLine) =>
        image is not null && startedAt is not null
        && PlainArguments(commandLine) is ["mcp", ..] or ["send", ..] or ["inbox", "read", ..] or ["fleet", "list" or "end", ..];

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
