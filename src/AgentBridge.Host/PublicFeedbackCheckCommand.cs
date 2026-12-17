using AgentBridge.Host.Core.Diagnostics;

namespace AgentBridge.Host;

// #7456: agent-bridge-host feedback-check --file <json> [--deny <file>] [--known-ids <file>]. The JSON is the exact final public
// text (title, body, labels, repro, reportId); --deny names people, aliases and machines (one per line, a private list never put in
// the repo), to which this machine's own name and user are added; --known-ids lists our ids a public text may carry. Exit 0 and
// "allow", or exit 1 and "block <code>". Anything unexpected, a usage error included, blocks.
static class PublicFeedbackCheckCommand
{
    public const string Usage = "agent-bridge-host feedback-check --file <json> [--deny <file>] [--known-ids <file>]  (allow, or block <code>; fails closed)";

    public static int Run(IReadOnlyList<string> arguments, TextWriter output, TextWriter error, Func<string, string>? read = null)
    {
        read ??= File.ReadAllText;
        string? Option(string name)
        {
            var at = arguments.ToList().IndexOf(name);
            return at > 0 && at + 1 < arguments.Count ? arguments[at + 1] : null;
        }
        string? why;
        try
        {
            var known = new HashSet<string>(StringComparer.Ordinal) { "--file", "--deny", "--known-ids" };
            var options = arguments.Skip(1).Where((_, i) => i % 2 == 0).ToList();
            if (Option("--file") is not { } file || arguments.Count % 2 == 0 || options.Any(o => !known.Contains(o)) || options.Distinct().Count() != options.Count)
            {
                error.WriteLine("usage: " + Usage);
                why = "usage";
            }
            else
            {
                static List<string> Lines(string text) => [.. text.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0)];
                var denied = Option("--deny") is { } d ? Lines(read(d)) : [];
                denied.Add(Environment.MachineName);
                denied.Add(Environment.UserName);
                var ids = Option("--known-ids") is { } k ? Lines(read(k)) : [];
                why = PublicFeedbackCheck.Refusal(read(file), denied, ids);
            }
        }
        catch (Exception) { why = "internal"; }
        output.WriteLine(why is null ? "allow" : "block " + why);
        return why is null ? 0 : 1;
    }
}
