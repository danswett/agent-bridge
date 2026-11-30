namespace AgentBridge.App.Core;

// A group's header in the Sessions list (ui.md Groups): its name and count, how many of its rows need you,
// and whether it shows its rows. Set: what the header tells when pressed (the group's id and the new state).
public sealed record GroupHeader(string Id, string Name, int Count, int Needs, bool Expanded, Action<string, bool>? Set = null)
{
    public string AutomationId => "GroupHeader-" + Id;  // from the id, never the name or place (ui.md 9.1 A2)
    public bool Empty => Count == 0;
    public string Text => $"{Name} · {Count}" + (Expanded || Needs == 0 ? "" : $" · {Needs} {(Needs == 1 ? "needs" : "need")} you");
    public string Note => "Nothing here yet.";
    public float Angle => Expanded ? 90f : 0f;
    public void Toggle() => Set?.Invoke(Id, !Expanded);
}
