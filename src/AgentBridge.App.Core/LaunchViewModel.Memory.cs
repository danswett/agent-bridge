namespace AgentBridge.App.Core;

// What Launch remembers, per machine, as the person picks (ui.md 6.15 rule 4, #7711): Workspace, Agent and Permissions for the
// machine; Profile, Model, Effort and Context for the machine and that agent. Kept in the app's settings, ids and names only: never a
// credential, a credit figure or a prompt. One machine's choices are never used for another.
public sealed record LaunchMemory
{
    public string? Workspace { get; init; }
    public string? Agent { get; init; }
    public string? AgentLabel { get; init; }
    public string? Permissions { get; init; }
    public IReadOnlyDictionary<string, LaunchAgentMemory>? Agents { get; init; }
}

// Profile is the offered id only (#7711 L7e, Q6): never the account behind it, its credits or a credential.
public sealed record LaunchAgentMemory(string? Model = null, string? Effort = null, string? Context = null, string? Profile = null);

public sealed partial class LaunchViewModel
{
    // A remembered value put in place before the machine's choices were read, by the control it is for: one no longer offered
    // falls back to the default, says so at its control, and is never sent.
    readonly Dictionary<string, Choice> seeded = new(StringComparer.Ordinal);
    readonly Dictionary<string, string> gone = new(StringComparer.Ordinal);
    // A machine newly shown, with nothing picked on it yet: its memory is read once its choices are (Prefs is set after the constructor).
    bool fresh;

    public string AgentNote => gone.GetValueOrDefault(nameof(Agent), "");
    public string WorkspaceNote => gone.GetValueOrDefault(nameof(Workspace), "");
    public string ProfileNote => gone.GetValueOrDefault(nameof(Profile), "");
    public string ModelNote => gone.GetValueOrDefault(nameof(Model), "");
    public string EffortNote => gone.GetValueOrDefault(nameof(Effort), "");
    public string ContextNote => gone.GetValueOrDefault(nameof(Context), "");
    public string PermissionsNote => gone.GetValueOrDefault(nameof(Permissions), "");

    LaunchMemory? Memory(Machine? m) => m is null ? null : Prefs?.Invoke().LaunchChoices?.GetValueOrDefault(m.Key);

    Choice? Seed(string control, string? value, string? label = null)
    {
        if (value is null) { return null; }
        var c = new Choice(value, label ?? value);
        seeded[control] = c;
        return c;
    }

    // A new machine shown: what was remembered there, else nothing (Draw puts each control's default). The choices it held
    // (B2) may have been drawn before Prefs was set, with defaults the person did not pick: those give way too.
    void SeedMachine(Machine? m)
    {
        seeded.Clear();
        gone.Clear();
        resume = profile = model = effort = context = null;
        scope = "";
        var mem = Memory(m);
        agent = Seed(nameof(Agent), mem?.Agent, mem?.AgentLabel);
        workspace = Seed(nameof(Workspace), mem?.Workspace);
        permissions = PermissionChoices.FirstOrDefault(p => p.Value == mem?.Permissions);
        permissionsSet = permissions is not null;
        // The app offers a fixed pair: a remembered value outside it (an older or newer app's) is named here and Allow all is used.
        if (mem?.Permissions is { } was && permissions is null) { gone[nameof(Permissions)] = $"{was} is no longer offered on {Name}. Using the default."; }
    }

    // Another agent shown: that agent's remembered values on this machine, else its defaults.
    (Choice? Model, Choice? Effort, Choice? Context, Choice? Profile) SeedAgent(string? id)
    {
        foreach (var c in new[] { nameof(Model), nameof(Effort), nameof(Context), nameof(Profile) }) { seeded.Remove(c); gone.Remove(c); }
        var t = id is null ? null : Memory(machine)?.Agents?.GetValueOrDefault(id);
        return (Seed(nameof(Model), t?.Model), Seed(nameof(Effort), t?.Effort), Seed(nameof(Context), t?.Context), Seed(nameof(Profile), t?.Profile));
    }

    // After every draw: a remembered or picked value that did not survive is named at its control. One that did survive
    // stays checked, so a later answer that drops it falls back with its note too (ui.md 6.15 rules 3 and 4).
    void Checked(string control, Choice? now, bool applies = true)
    {
        if (!seeded.TryGetValue(control, out var was)) { return; }
        if (applies && now?.Value == was.Value) { return; }
        seeded.Remove(control);
        if (applies) { gone[control] = $"{was.Label} is no longer offered on {Name}. Using the default."; }
    }

    static readonly HashSet<string> CheckedControls = [nameof(Agent), nameof(Workspace), nameof(Profile), nameof(Model), nameof(Effort), nameof(Context)];

    // The person picked: kept for this machine (and, for Profile, Model, Effort and Context, its agent), and that control's note goes.
    void Remember(string? control, Choice value)
    {
        if (control is null) { return; }
        if (CheckedControls.Contains(control)) { seeded[control] = value; } else { seeded.Remove(control); }
        if (gone.Remove(control)) { Raise($"{control}Note"); }
        if (machine is not { } m || Prefs?.Invoke() is not { } p || SavePrefs is not { } save) { return; }
        var mem = p.LaunchChoices?.GetValueOrDefault(m.Key) ?? new LaunchMemory();
        var tuning = agent?.Value is { } a ? mem.Agents?.GetValueOrDefault(a) ?? new LaunchAgentMemory() : null;
        LaunchMemory? next = control switch
        {
            nameof(Agent) => mem with { Agent = value.Value, AgentLabel = value.Label },
            nameof(Workspace) => mem with { Workspace = value.Value },
            nameof(Permissions) => mem with { Permissions = value.Value },
            nameof(Profile) when tuning is not null => Tuned(mem, tuning with { Profile = value.Value }),
            nameof(Model) when tuning is not null => Tuned(mem, tuning with { Model = value.Value }),
            nameof(Effort) when tuning is not null => Tuned(mem, tuning with { Effort = value.Value }),
            nameof(Context) when tuning is not null => Tuned(mem, tuning with { Context = value.Value }),
            _ => null,
        };
        if (next is null) { return; }
        save(p with { LaunchChoices = new Dictionary<string, LaunchMemory>(p.LaunchChoices ?? new Dictionary<string, LaunchMemory>(), StringComparer.Ordinal) { [m.Key] = next } });
    }

    LaunchMemory Tuned(LaunchMemory mem, LaunchAgentMemory t) =>
        mem with { Agents = new Dictionary<string, LaunchAgentMemory>(mem.Agents ?? new Dictionary<string, LaunchAgentMemory>(), StringComparer.Ordinal) { [agent!.Value] = t } };
}
