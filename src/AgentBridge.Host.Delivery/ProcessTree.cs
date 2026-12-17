using System.ComponentModel;

namespace AgentBridge.Host.Delivery;

internal sealed class ProcessTree(IHeldProcess root, Func<Dictionary<int, int>> parents,
    Func<int, HeldOpen> open, Func<int, int?> parentOf, Func<int, DateTimeOffset?> observedStart) : IHeldProcess
{
    readonly List<IHeldProcess> members = [root];
    Dictionary<int, int> snapshot = [];
    bool captured, complete = true;
    public int Id => root.Id;
    public DateTimeOffset StartedAt => root.StartedAt;
    public bool RootExited => root.RootExited;
    public string? Terminate() => root.Terminate();
    public ProcessTreeTermination CaptureTree()
    {
        captured = true;
        if (StartedAt == default) { complete = false; return new(false, "the root process identity is unknown"); }
        try
        {
            snapshot = parents();
            for (var index = 0; index < members.Count; index++)
            {
                var parent = members[index];
                foreach (var childId in snapshot.Where(p => p.Value == parent.Id).Select(p => p.Key))
                {
                    if (members.Any(p => p.Id == childId)) { continue; }
                    if (members.Count >= 1024) { complete = false; return new(false, "the process tree exceeds its safe bound"); }
                    var opened = open(childId);
                    if (opened.Process is not { } child)
                    {
                        complete = false;
                        return new(false, opened.Refusal ?? "a process exited before its descendants could be bound");
                    }
                    members.Add(child);
                    if (child.StartedAt == default || parent.StartedAt == default || parentOf(childId) != parent.Id)
                    { complete = false; return new(false, "the process tree changed while opening it"); }
                    if (child.StartedAt < parent.StartedAt) { members.Remove(child); child.Dispose(); }
                }
            }
            return new(complete, null);
        }
        catch (Win32Exception) { complete = false; return new(false, "the host could not read the process tree"); }
    }
    public ProcessTreeTermination TerminateTree(Func<bool> authorized)
    {
        var capture = CaptureTree();
        if (!capture.Complete || !authorized()) { return capture with { Complete = false }; }
        string? failure = null;
        foreach (var process in members) { failure = process.Terminate() ?? failure; }
        return new(true, failure);
    }
    public async Task<bool> WaitForExitAsync(TimeSpan timeout)
    {
        if (!captured) { return await root.WaitForExitAsync(timeout); }
        var began = Environment.TickCount64;
        foreach (var process in members)
        {
            var remaining = timeout - TimeSpan.FromMilliseconds(Environment.TickCount64 - began);
            if (!await process.WaitForExitAsync(remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero)) { return false; }
        }
        var count = members.Count;
        if (!CaptureTree().Complete || members.Count != count) { return false; }
        // A short-lived, unseen parent can leave an orphan. Only older unrelated processes
        // can be ruled out without launch-time containment; unreadable identities fail closed.
        return snapshot.Keys.Where(pid => pid > 0 && members.All(p => p.Id != pid))
            .All(pid => observedStart(pid) is { } at && at < StartedAt);
    }
    public void Dispose() { foreach (var process in members) { process.Dispose(); } }
}
