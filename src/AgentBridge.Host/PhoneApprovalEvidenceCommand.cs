using System.Text.Json;
using AgentBridge.Transport;

namespace AgentBridge.Host;

internal static class PhoneApprovalEvidenceCommand
{
    internal const string Usage = "usage: agent-bridge-host audit phone --client <32-hex device id> [--client <id> ...] [--profile <name>] [--json]";

    internal static int Run(IReadOnlyList<string> args, string profileRoot, TextWriter output, TextWriter error)
    {
        var clients = new HashSet<string>(StringComparer.Ordinal);
        string? profile = null;
        var json = false;
        for (var i = 2; i < args.Count; i++)
        {
            if (args[i] == "--json" && !json) { json = true; continue; }
            if (i + 1 >= args.Count) { return Invalid(error); }
            var value = args[i + 1];
            if (args[i] == "--profile" && profile is null && !value.StartsWith('-') && Identity.IsValidProfile(value)) { profile = value; }
            else if (args[i] == "--client" && value.Length == 32 && value.All(char.IsAsciiHexDigit))
            { clients.Add(value.ToLowerInvariant()); }
            else { return Invalid(error); }
            i++;
        }
        if (clients.Count == 0) { return Invalid(error); }

        var report = PhoneApprovalEvidence.Read(Path.Combine(profileRoot, profile ?? "default"), clients);
        if (json)
        {
            output.WriteLine(JsonSerializer.Serialize(new
            {
                clients = report.Clients, missing = report.Missing, complete = report.Complete, passed = report.Passed,
            }, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        }
        else
        {
            foreach (var client in report.Clients)
            {
                output.WriteLine($"client {JsonSerializer.Serialize(client.Client)}: delivered={client.Delivered} answered={client.Answered} answered-away={client.AnsweredAway} asked={client.Asked}");
            }
            foreach (var client in report.Missing) { output.WriteLine($"missing: {client}"); }
            output.WriteLine(report.Passed ? "verdict: PASS" : "verdict: FAIL");
            output.WriteLine("Delivered means push-service acceptance, not a confirmed phone receipt.");
        }
        if (!report.Complete) { error.WriteLine("audit phone: incomplete audit history; check failed."); }
        return report.Passed ? 0 : 1;
    }

    static int Invalid(TextWriter error)
    {
        error.WriteLine(Usage);
        return 2;
    }
}
