namespace AgentBridge.App.Core;

// A group's header in the Sessions list (ui.md Groups): its name and count, how many of its rows need you,
// and whether it shows its rows. Set: what the header tells when pressed (the group's id and the new state). Unread: a row folded
// away has news. Actions: its menu and focus (G6). Focus: the header is to take keyboard focus and say this ("" says nothing).
public sealed record GroupHeader(string Id, string Name, int Count, int Needs, bool Expanded, Action<string, bool>? Set = null,
    bool Unread = false, GroupActions? Actions = null)
{
    public string? Focus { get; init; }
    public string AutomationId => "GroupHeader-" + Id;  // from the id, never the name or place (ui.md 9.1 A2)
    public bool Empty => Count == 0;
    public string Title => $"{Name} · {Count}";
    // Collapsed: Needs you first, else the unread dot; expanded, the rows show their own.
    public bool Marked => !Expanded && Needs > 0;
    public string Mark => Marked ? $"{Needs} {(Needs == 1 ? "needs" : "need")} you" : "";
    public bool Dot => !Expanded && Needs == 0 && Unread;
    public string Text => Title + (Marked ? " · " + Mark : Dot ? " · unread" : "");
    public string Note => "Nothing here yet.";
    public float Angle => Expanded ? 90f : 0f;
    public void Toggle() => Set?.Invoke(Id, !Expanded);
}

// What a header's menu and focus do to its group (G6).
public sealed record GroupActions(MainViewModel Main, string Id)
{
    public bool FocusRequested => Main.HeaderFocusRequested(Id);
    public string? RenameProblem(string name) => Main.GroupNameProblem(name, Id);
    public void Rename(string name) { Main.RenameGroup(Id, name); Main.FocusHeader(Id, ""); }
    // Deletes the group and says what happened; focus goes where the view model says (DeleteGroupAndFocus).
    public string Delete() => Main.DeleteGroupAndFocus(Id);
    // Asked before Delete when rows would move; null deletes at once (#6852).
    public string? DeleteQuestion() => Main.DeleteGroupQuestion(Id);
    public string? TookFocus() => Main.HeaderTookFocus(Id);
    public void LostFocus() => Main.HeaderLostFocus(Id);
}
