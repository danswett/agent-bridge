namespace AgentBridge.App.Core;

// The app's diagnostics journal (#737), one file per profile (#6731): a DiagnosticsJournal holds its records in memory and
// rewrites its file from them, so two profiles' apps sharing one file would each overwrite the other's records.
// The default profile keeps the file it always had.
public static class AppJournal
{
    public static string FileName(string profile) =>
        profile == "default" ? "diagnostics-journal.jsonl" : $"diagnostics-journal.{profile}.jsonl";
}
