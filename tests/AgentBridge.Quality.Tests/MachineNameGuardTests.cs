using System.Text.RegularExpressions;

namespace AgentBridge.Quality.Tests;

// #2923: production code and comments never name a real machine; membership comes only from the relay roster,
// and an example uses a neutral name ("machine-a"). Fixtures are allowed, so only these production files are scanned.
public class MachineNameGuardTests
{
    static readonly string[] Files =
    [
        "src/AgentBridge.Host.Core/Parsing/CopilotParser.cs",
        "src/AgentBridge.Host/Program.cs",
        "src/AgentBridge.App.Core/StatusRules.cs",
        "src/AgentBridge.App.Core/SignInBanners.cs",
        "src/AgentBridge.App.Core/MainViewModel.SignIn.cs",
        "src/AgentBridge.App.Core/DelegateLabel.cs",
        "src/AgentBridge.App/SelfTest.Code.cs",
        "pwa/js/status.js",
        "pwa/js/attribution.js",
        "pwa/js/ui/sign-in-view.js",
    ];

    static readonly Regex MachineName = new(@"VM[1-9]|DSWET[T]-|AR[M]8", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    [Fact]
    public void Production_files_name_no_real_machine()
    {
        var root = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(root, "AgentBridge.slnx"))) { root = Path.GetDirectoryName(root) ?? throw new InvalidOperationException("No AgentBridge.slnx above the test's output."); }
        var hits = Files.SelectMany(file => File.ReadAllLines(Path.Combine(root, file))
                .Select((line, i) => (file, line: i + 1, text: line))
                .Where(l => MachineName.IsMatch(l.text)))
            .Select(h => $"{h.file}:{h.line}: {h.text.Trim()}")
            .ToList();

        Assert.True(hits.Count == 0, "machine names in production files (#2923):\n" + string.Join("\n", hits));
    }
}
