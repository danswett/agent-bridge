using System.Text.RegularExpressions;

namespace AgentBridge.Quality.Tests;

// #2924: tests and specs name no real machine; a fixture uses a neutral name ("Desktop", "Laptop"). The specs that
// assert demo.js's shadow machine label move with that fixture (#2870), so they are not scanned here yet.
public class SpecMachineNameGuardTests
{
    static readonly string[] Files =
    [
        "tests/AgentBridge.HomeAssistant.Tests/AnswerTests.cs",
        "tests/AgentBridge.HomeAssistant.Tests/ContractTests.cs",
        "tests/AgentBridge.HomeAssistant.Tests/AuthBackoffTests.cs",
        "tests/AgentBridge.HomeAssistant.Tests/ClientTests.cs",
        "pwa/test/sign-in.spec.mjs",
        "pwa/test/code-copy-real.spec.mjs",
        "pwa/test/panes.spec.mjs",
        "pwa/test/queue-deferral.spec.mjs",
        "pwa/test/history.spec.mjs",
        "pwa/test/history-earlier.spec.mjs",
        "pwa/test/history-perf.spec.mjs",
        "pwa/test/history-fill.spec.mjs",
        "pwa/test/message-time.spec.mjs",
        "pwa/test/missing-reply.spec.mjs",
        "pwa/test/order-turns.spec.mjs",
        "pwa/test/scroll-hang.spec.mjs",
    ];

    static readonly Regex MachineName = new(@"VM[1-9]|DSWET[T]-|AR[M]8|dswett_dev_v[m]", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    [Fact]
    public void Tests_and_specs_name_no_real_machine()
    {
        var root = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(root, "AgentBridge.slnx"))) { root = Path.GetDirectoryName(root) ?? throw new InvalidOperationException("No AgentBridge.slnx above the test's output."); }
        var hits = Files.SelectMany(file => File.ReadAllLines(Path.Combine(root, file))
                .Select((line, i) => (file, line: i + 1, text: line))
                .Where(l => MachineName.IsMatch(l.text)))
            .Select(h => $"{h.file}:{h.line}: {h.text.Trim()}")
            .ToList();

        Assert.True(hits.Count == 0, "machine names in tests and specs (#2924):\n" + string.Join("\n", hits));
    }

    // #9629 review: a change to a scanned spec or Home Assistant test alone selects this guard; neither selects quality-tool.
    [Theory]
    [InlineData("pwa/test/sign-in.spec.mjs")]
    [InlineData("tests/AgentBridge.HomeAssistant.Tests/ClientTests.cs")]
    public void A_scanned_file_change_selects_this_guard(string file)
    {
        var root = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(root, "AgentBridge.slnx"))) { root = Path.GetDirectoryName(root) ?? throw new InvalidOperationException("No AgentBridge.slnx above the test's output."); }
        var selector = new Selector(Catalog.Load(Path.Combine(root, "quality", "catalog.yml")), ProjectGraph.Load(root));

        Assert.Contains(selector.Select([file], ring: 1).Suites, s => s.Suite.Command?.Contains("FullyQualifiedName~SpecMachineNameGuardTests", StringComparison.Ordinal) == true);
    }
}
