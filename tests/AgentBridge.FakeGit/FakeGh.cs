using System.Diagnostics;
using System.Globalization;

namespace AgentBridge.FakeGit;

static class FakeGh
{
    public static int Run(string[] args, string folder)
    {
        if (!args.SequenceEqual(new[] { "api", "-i", "repos/offline/fixture" }) ||
            Environment.GetEnvironmentVariable("GH_TOKEN") is not null ||
            Environment.GetEnvironmentVariable("GITHUB_TOKEN") is not null ||
            Environment.GetEnvironmentVariable("MERGE_RULE_POST_TOKEN") is not null)
        {
            Console.Error.WriteLine("Fake gh rejected the child arguments or credentials.");
            return 7;
        }
        using var self = Process.GetCurrentProcess();
        File.WriteAllLines(Path.Combine(folder, "child"), [
            self.Id.ToString(CultureInfo.InvariantCulture),
            self.StartTime.ToUniversalTime().Ticks.ToString(CultureInfo.InvariantCulture)]);
        // Natural completion bounds even a regression that removes the production timeout.
        Thread.Sleep(Environment.GetEnvironmentVariable("FAKE_GH_BLOCK") == "1" ? 12000 : 100);
        File.WriteAllText(Path.Combine(folder, "completed"), "");
        Console.Out.Write("HTTP/2 200\n\nfixture stdout\n");
        Console.Error.Write("fixture stderr\n");
        return 23;
    }
}
