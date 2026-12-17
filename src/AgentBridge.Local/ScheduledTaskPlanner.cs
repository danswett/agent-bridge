namespace AgentBridge.Local;

public sealed record ScheduledTaskDefinition(string Xml, string SecurityDescriptor, bool Enabled);
public sealed record ScheduledTaskDesired(string Path, ScheduledTaskDefinition Definition, bool Running);
public sealed record ScheduledTaskSnapshot(string Path, ScheduledTaskDefinition? Definition, bool Running, bool Known = true);
public enum ScheduledTaskOperation { Register, Delete, Start, Stop, Enable, Disable }
public enum ScheduledTaskFailure { Unchanged, Applied, Unknown }
public sealed record ScheduledTaskEffect(ScheduledTaskOperation Operation, string Path, ScheduledTaskDefinition? Definition = null);
public sealed record ScheduledTaskStep(ScheduledTaskEffect Forward, ScheduledTaskEffect Undo);
public sealed record ScheduledTaskRollback(IReadOnlyList<ScheduledTaskEffect> Steps, bool RequiresReconciliation);

public sealed class ScheduledTaskInstallPlan
{
    public IReadOnlyList<ScheduledTaskStep> Steps { get; }

    internal ScheduledTaskInstallPlan(IEnumerable<ScheduledTaskStep> steps) =>
        Steps = Array.AsReadOnly(steps.ToArray());

    // A failed effect is included only if applied or uncertain. Unknown is a candidate
    // recovery plan, NOT permission to execute it before the adapter reconciles the effect.
    public ScheduledTaskRollback Rollback(int completedSteps, ScheduledTaskFailure failure = ScheduledTaskFailure.Unchanged)
    {
        if (!Enum.IsDefined(failure)) { throw new ArgumentOutOfRangeException(nameof(failure)); }
        if (completedSteps < 0 || completedSteps > Steps.Count
            || (completedSteps == Steps.Count && failure != ScheduledTaskFailure.Unchanged))
        { throw new ArgumentOutOfRangeException(nameof(completedSteps)); }
        var count = completedSteps + (failure == ScheduledTaskFailure.Unchanged ? 0 : 1);
        return new(Array.AsReadOnly(Steps.Take(count).Reverse().Select(s => s.Undo).ToArray()),
            failure == ScheduledTaskFailure.Unknown);
    }
}

// Data-only lifecycle seam (powershell-retirement-map.md, step 6). XML/ACL payloads
// are retained verbatim; scheduler validation, authorization and execution belong
// to the later adapter. Snapshots must be collected before any effect is attempted.
public static class ScheduledTaskPlanner
{
    public static ScheduledTaskInstallPlan Build(IReadOnlyList<ScheduledTaskDesired> desired,
        IReadOnlyList<ScheduledTaskSnapshot> observed)
    {
        ArgumentNullException.ThrowIfNull(desired);
        ArgumentNullException.ThrowIfNull(observed);
        var wanted = desired.ToArray();
        var snapshots = new Dictionary<string, ScheduledTaskSnapshot>(StringComparer.OrdinalIgnoreCase);
        foreach (var snapshot in observed)
        {
            ArgumentNullException.ThrowIfNull(snapshot);
            ValidatePath(snapshot.Path);
            if (snapshot.Definition is { } definition) { ValidateDefinition(definition); }
            if (snapshot.Running && snapshot.Definition is null)
            { throw new ArgumentException("An absent task cannot be running.", nameof(observed)); }
            if (!snapshots.TryAdd(snapshot.Path, snapshot))
            { throw new ArgumentException("Duplicate observed task identity.", nameof(observed)); }
        }
        var identities = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var task in wanted)
        {
            ArgumentNullException.ThrowIfNull(task);
            ValidatePath(task.Path);
            ValidateDefinition(task.Definition);
            if (!identities.Add(task.Path))
            { throw new ArgumentException("Duplicate desired task identity.", nameof(desired)); }
            if (!snapshots.TryGetValue(task.Path, out var snapshot) || !snapshot.Known)
            { throw new InvalidOperationException($"Task snapshot unavailable: {task.Path}"); }
        }

        var steps = new List<ScheduledTaskStep>();
        void ChangeRunning(string path, bool start, bool enabled)
        {
            // A disabled task may still be running. Enable around the transition so
            // the inverse can restart it, then restore the original enabled state.
            if (!enabled)
            { steps.Add(new(new(ScheduledTaskOperation.Enable, path), new(ScheduledTaskOperation.Disable, path))); }
            steps.Add(start
                ? new(new(ScheduledTaskOperation.Start, path), new(ScheduledTaskOperation.Stop, path))
                : new(new(ScheduledTaskOperation.Stop, path), new(ScheduledTaskOperation.Start, path)));
            if (!enabled)
            { steps.Add(new(new(ScheduledTaskOperation.Disable, path), new(ScheduledTaskOperation.Enable, path))); }
        }
        foreach (var task in wanted)
        {
            var snapshot = snapshots[task.Path];
            var path = snapshot.Path;
            var changing = snapshot.Definition != task.Definition;
            var running = snapshot.Running;
            if (running && snapshot.Definition is { } previous && (changing || !task.Running))
            {
                ChangeRunning(path, false, previous.Enabled);
                running = false;
            }
            if (changing)
            {
                var undo = snapshot.Definition is null
                    ? new ScheduledTaskEffect(ScheduledTaskOperation.Delete, path)
                    : new ScheduledTaskEffect(ScheduledTaskOperation.Register, path, snapshot.Definition);
                steps.Add(new(new(ScheduledTaskOperation.Register, path, task.Definition), undo));
            }
            if (task.Running && !running)
            {
                ChangeRunning(path, true, task.Definition.Enabled);
            }
        }
        return new(steps);
    }

    static void ValidateDefinition(ScheduledTaskDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        if (string.IsNullOrWhiteSpace(definition.Xml) || string.IsNullOrWhiteSpace(definition.SecurityDescriptor))
        { throw new ArgumentException("Task XML and security descriptor must be supplied.", nameof(definition)); }
    }

    static void ValidatePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || path[0] != '\\' || path.Any(char.IsControl)
            || path.IndexOfAny(['/', '*', '?', ':', '"', '<', '>', '|']) >= 0
            || path[1..].Split('\\').Any(p => p.Length == 0 || p is "." or ".." || p != p.Trim()))
        { throw new ArgumentException("Task identity must be an absolute canonical scheduler path.", nameof(path)); }
    }
}
