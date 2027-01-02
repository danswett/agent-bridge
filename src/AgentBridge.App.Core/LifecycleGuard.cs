using AgentBridge.Host.Core.Processes;
using AgentBridge.Local;
using AgentBridge.Protocol;

namespace AgentBridge.App.Core;

// Velopack runs the app's install hooks for whoever starts AgentBridge.exe with their arguments,
// so `AgentBridge.exe --veloapp-uninstall` from an agent session stopped the host and took away
// its logon task, and `--veloapp-updated` started it again: the host's own pipe guard bypassed
// through the app (design §6.3 invariant 13; the 2026-10-29 review of #67). The hooks ask this
// first, as the host's command line does: refused inside a session the host launched, under any
// agent CLI the ancestry shows, or when the ancestry cannot be read in full. A person's install,
// update or uninstall runs under Velopack's Update.exe, which is none of those.
public static class LifecycleGuard
{
    // Why this process may not stop, start or unregister the host, or null when it may.
    public static string? Refusal() => Refusal(Environment.GetEnvironmentVariable(AgentAncestry.SessionVariable));

    // The same, with the session the host launched this process in named rather than read from the environment: what
    // Refusal() decides, for a test that must not set a variable every test in its process shares (#4104, #4447).
    public static string? Refusal(string? session) =>
        AgentAncestry.Inside(session, ProcessChain.Read(Environment.ProcessId), () => Running(new SystemProcessInspector()));

    // Every agent CLI running now, whichever runtime it is in: what the host's KnownAgents.Running
    // gives its own command line.
    public static IReadOnlyList<KnownProcess> Running(IProcessInspector inspector) =>
        [.. new[] { AgentKind.Copilot, AgentKind.Claude, AgentKind.Codex }.SelectMany(k => inspector.GetAgentProcesses(k).Select(p => new KnownProcess(p.Id, p.StartedAt, $"a {k.ToString().ToLowerInvariant()} process")))];

    // The same for a caller that must fail closed on doubt, as the update supervisor's control ops do (#8783 review): null
    // when any agent's processes could not be listed in full, and a runtime that could not be read (a Node or Bun whose
    // script is unknown, Unidentified) counts as an agent's, since it may be one (Copilot on #8783).
    public static IReadOnlyList<KnownProcess>? Scan(IProcessInspector inspector)
    {
        var found = new List<KnownProcess>();
        foreach (var k in new[] { AgentKind.Copilot, AgentKind.Claude, AgentKind.Codex })
        {
            var seen = inspector.Observe(k);
            if (!seen.Listed || !seen.Known) { return null; }
            var which = k.ToString().ToLowerInvariant();
            found.AddRange(seen.Processes.Select(p => new KnownProcess(p.Id, p.StartedAt, $"a {which} process")));
            found.AddRange(seen.Unidentified.Select(p => new KnownProcess(p.Id, p.StartedAt, $"a process that may be {which}'s")));
        }
        return found;
    }
}
