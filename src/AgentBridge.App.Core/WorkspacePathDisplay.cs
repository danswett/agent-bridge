using System.Globalization;

namespace AgentBridge.App.Core;

public static class WorkspacePathDisplay
{
    const int MaxShownPath = 1024;

    // A line break, direction override or very long path could hide the approval warning.
    public static bool CanShow(string path) => path.Length <= MaxShownPath && !path.Any(Hidden);

    static bool Hidden(char c) => char.IsControl(c)
        || char.GetUnicodeCategory(c) is UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator or UnicodeCategory.PrivateUse;
}
