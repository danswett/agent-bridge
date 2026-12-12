using System.Xml;
using System.Xml.Linq;

namespace AgentBridge.Quality.Tests;

// The watchdog cases quality/test-product-retry.ps1 asserted that TestReportTests did not, with the script's expectations.
public sealed class TestReportWatchdogGapTests : IDisposable
{
    readonly string root = Fixture.ScratchFolder();
    public void Dispose() => Fixture.Delete(root);
    const string Killed = "Data collector 'Blame' message: The specified inactivity time of 5 minutes has elapsed. Collecting hang dumps from testhost and its child processes.";
    const string Console = Killed + "\nThe active test run was aborted. Reason: Test host process crashed\nTest Run Aborted.";
    const string Says = "killed by the inactivity watchdog after 5 minutes: last test running: ";
    const string Unpaired = " (not paired: no results file shows which host the watchdog killed)";
    const string None = Says + "unknown (the killed host's results file lists no readable sequence log with an unfinished test)";
    string Sequence(string directory, string assembly, (string Name, bool Done, string? Display)[] tests, string? file = null)
    {
        file ??= $"Sequence_{Guid.NewGuid():N}.xml";
        Directory.CreateDirectory(Path.Combine(root, directory));
        new XElement("TestSequence", tests.Select(t => new XElement("Test", new XAttribute("Name", t.Name), new XAttribute("DisplayName", t.Display ?? t.Name),
            new XAttribute("Source", $@"C:\work\bin\{assembly}.dll"), new XAttribute("Completed", t.Done ? "True" : "False"))))
            .Save(Path.Combine(root, directory, file));
        return file;
    }
    void Stopped(string name, bool watchdog, string? log = null, string? assembly = null)
    {
        XNamespace ns = "http://microsoft.com/schemas/VisualStudio/TeamTest/2010";
        new XElement(ns + "TestRun",
            assembly is null ? null : new XElement(ns + "TestDefinitions", new XElement(ns + "UnitTest", new XElement(ns + "TestMethod", new XAttribute("codeBase", $@"C:\work\bin\{assembly}.dll")))),
            new XElement(ns + "ResultSummary", new XAttribute("outcome", "Failed"), new XElement(ns + "RunInfos",
                watchdog ? new XElement(ns + "RunInfo", new XElement(ns + "Text", Killed)) : null,
                new XElement(ns + "RunInfo", new XElement(ns + "Text", "The active test run was aborted. Reason: Test host process crashed"))),
                log is null ? null : new XElement(ns + "CollectorDataEntries", new XElement(ns + "Collector", new XElement(ns + "UriAttachments",
                    new XElement(ns + "UriAttachment", new XElement(ns + "A", new XAttribute("href", $@"runner\{log}"))))))))
            .Save(Path.Combine(root, name + ".trx"));
    }
    string[] Kills(string console = "")
    {
        var runs = new List<XDocument>();
        foreach (var file in Directory.Exists(root) ? Directory.EnumerateFiles(root, "*.trx", SearchOption.AllDirectories) : [])
            try { runs.Add(XDocument.Load(file)); } catch (XmlException) { }
        return [.. TestReport.Watchdog(runs, root, console).Order(StringComparer.Ordinal)];
    }
    [Fact]
    public void A_sequence_log_the_TRX_logger_copied_is_counted_once()
    {
        var file = Sequence("a", "Example.Tests", [("Example.Tests.Done", true, null), ("Example.Tests.Stuck", false, null)]);
        Sequence(Path.Combine("run", "In", "runner"), "Example.Tests", [("Example.Tests.Stuck", false, null)], file);
        Assert.Equal([$"{Says}Example.Tests.Stuck [Example.Tests]{Unpaired}"], Kills(Console));
    }
    [Fact]
    public void A_damaged_copy_of_a_sequence_log_does_not_hide_the_good_one()
    {
        var file = Sequence("b-good", "Example.Tests", [("Example.Tests.Stuck", false, null)]);
        Directory.CreateDirectory(Path.Combine(root, "a-damaged"));
        File.WriteAllText(Path.Combine(root, "a-damaged", file), "<TestSequence><Test");
        var kill = Assert.Single(Kills(Console));
        Assert.StartsWith(Says + "Example.Tests.Stuck", kill);
    }
    [Fact]
    public void Long_case_names_are_cut_and_a_long_list_is_counted_while_damaged_logs_and_finished_hosts_add_nothing()
    {
        Sequence("many", "Example.Tests", [.. Enumerable.Range(1, 7).Select(n => ("Example.Tests.Row", false, (string?)$"Example.Tests.Row({n}{new string('x', 400)})"))]);
        Sequence("clean", "Clean.Tests", [("Clean.Tests.Done", true, null)]);
        File.WriteAllText(Path.Combine(root, "broken.trx"), "<broken>");
        File.WriteAllText(Path.Combine(root, "Sequence_broken.xml"), "<TestSequence><Test");
        var kill = Assert.Single(Kills(Console));
        Assert.StartsWith(Says + "Example.Tests.Row(7", kill);
        Assert.True(kill.Length < 2200);
        Assert.Contains("x... [Example.Tests]", kill);
        Assert.Contains(" and 1 more (not paired", kill);
    }
    [Fact]
    public void With_the_console_alone_every_stopped_host_is_listed_and_none_is_claimed_to_be_the_killed_one()
    {
        Sequence("a", "Example.Tests", [("Example.Tests.Stuck", false, null)]);
        Sequence("b", "Other.Tests", [("Other.Tests.First", false, null), ("Other.Tests.Row", false, "Other.Tests.Row(text: \"50%\nnext\")")]);
        var kills = Kills(Console);
        Assert.Equal(2, kills.Length);
        Assert.All(kills, kill => Assert.EndsWith(Unpaired, kill));
        Assert.Contains(kills, kill => kill.StartsWith(Says + "Other.Tests.Row(text: \"50% next\") [Other.Tests]; also unfinished: Other.Tests.First", StringComparison.Ordinal));
    }
    [Fact]
    public void Two_killed_hosts_are_each_paired_with_their_own_test_and_a_crash_is_never_named()
    {
        var hung = Sequence("hung", "Hung.Tests", [("Hung.Tests.Stuck", false, null)]);
        Sequence("crashed", "Other.Tests", [("Other.Tests.CrashedHere", false, null)]);
        Stopped("hung", true, hung);
        Stopped("crashed", false);
        Assert.Equal([$"{Says}Hung.Tests.Stuck [Hung.Tests]"], Kills(Console));
        Stopped("second", true, Sequence("second", "Second.Tests", [("Second.Tests.Stuck", false, null)]));
        Assert.Equal([$"{Says}Hung.Tests.Stuck [Hung.Tests]", $"{Says}Second.Tests.Stuck [Second.Tests]"], Kills());
        // The retired script's wording differed; the native wording is the accepted one.
        var kills = Kills(string.Join("\n", Killed, Killed, Killed));
        Assert.Equal(3, kills.Length);
        Assert.Single(kills, kill => kill == "killed by the inactivity watchdog: unknown (1 more in the console log than in readable results files)");
    }
    [Fact]
    public void A_kill_with_no_logs_at_all_is_unknown_never_another_hosts_test()
    {
        Assert.Equal([Says + "unknown (no blame sequence log names an unfinished test)"], Kills(Console));
        Sequence("hung", "Hung.Tests", [("Hung.Tests.Stuck", false, null)]);
        Sequence("crashed", "Other.Tests", [("Other.Tests.CrashedHere", false, null)]);
        Stopped("crashed", false);
        Stopped("hung", true);
        Assert.Equal([None], Kills(Console));
        Assert.Equal([None], Kills());
        Stopped("hung", true, assembly: "Hung.Tests");
        Assert.StartsWith(Says + "unknown [Hung.Tests] (", Assert.Single(Kills()));
    }
}
