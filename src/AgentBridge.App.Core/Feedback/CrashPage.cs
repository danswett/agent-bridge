namespace AgentBridge.App.Core.Feedback;

// #5847: which page the app was showing when it crashed or hung, as one of MainWindow.xaml's fixed nav tags.
// Never a title, session name, path or other text: anything outside the list is "other".
public static class CrashPage
{
    public const string Other = "other";
    public static readonly IReadOnlyList<string> Tags = ["sessions", "machines", "launch", "usage", "settings"];

    public static string? Of(string? tag) => string.IsNullOrEmpty(tag) ? null : Tags.Contains(tag, StringComparer.Ordinal) ? tag : Other;

    public static bool IsAllowed(string? page) => page is Other || Tags.Contains(page, StringComparer.Ordinal);
}
