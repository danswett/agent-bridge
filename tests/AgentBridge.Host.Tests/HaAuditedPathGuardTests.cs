using System.Text.RegularExpressions;
using Xunit;

// Quality on #4019: since HA retirement H3 (#7686) the Home Assistant connector has no answer, stop or launch delegate,
// so nothing under the HA files may reach those services. A direct call there would be an unaudited path: this scan turns red on it.
public sealed class HaAuditedPathGuardTests
{
    static readonly (string What, Regex Pattern)[] Forbidden =
    [
        // No audited wrapper is exempt any more (#7686 review): the connector has no answer, stop or launch path at all, so a
        // member access matches with or without a call, which also catches a delegate binding such as stops.StopAsync.
        ("an answer", new(@"\.Answer(?:Audited)?Async\b")),
        ("a stop", new(@"\.Stop(?:Audited)?Async\b")),
        ("a launch", new(@"\.LaunchAsync\b")),
        ("another launch entry", new(@"\b(?:LaunchGateAsync|LaunchFleetAsync|LaunchAuditedAsync)\b")),
        ("a SessionService start", new(@"\bSessionService\s*\.\s*Start|\bnew\s+SessionService\b")),
    ];

    static string Strip(string text) => Regex.Replace(Regex.Replace(text, @"/\*.*?\*/", "", RegexOptions.Singleline), @"//[^\r\n]*", "");

    // The problems in one source file. No HA file names a sender any more (#7686).
    internal static List<string> Check(string path, string text)
    {
        var code = Strip(text);
        var problems = Forbidden.Where(f => f.Pattern.IsMatch(code)).Select(f => $"{path}: {f.What}").ToList();
        if (Regex.IsMatch(code, @"\bsender:")) { problems.Add($"{path}: a direct sender"); }
        return problems;
    }

    static string SourceRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "src", "AgentBridge.Host", "HaRunning.cs"))) { return Path.Combine(dir.FullName, "src"); }
        }
        throw new DirectoryNotFoundException("the source tree is not beside the tests");
    }

    static IEnumerable<string> HaFiles(string src) =>
        Directory.GetFiles(Path.Combine(src, "AgentBridge.HomeAssistant"), "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar) && !f.Contains(Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar))
            .Append(Path.Combine(src, "AgentBridge.Host", "HaRunning.cs"));

    [Fact]
    public void The_HA_files_reach_the_answer_stop_and_launch_services_only_through_the_composed_audited_delegates()
    {
        var src = SourceRoot();
        var problems = HaFiles(src).SelectMany(f => Check(Path.GetRelativePath(src, f), File.ReadAllText(f))).ToList();
        Assert.Empty(problems);
    }

    [Theory]
    [InlineData("answers.AnswerAsync(request, ct, sender: \"home-assistant\");")]
    [InlineData("return stops.StopAsync(request, ct);")]
    [InlineData("return launcher.LaunchAsync(request, \"home-assistant\", ct);")]
    [InlineData("return launcher.LaunchGateAsync(request, peer, prepare, ct);")]
    [InlineData("var s = new SessionService(source, machine);")]
    [InlineData("SessionService.StartSomething();")]
    [InlineData("return StopAudit.StopAsync(stops, audit, request, ct);")]
    [InlineData("return GateLaunchAudit.LaunchAsync(launcher, audit, request, ct);")]
    [InlineData("return audit is null ? launcher.LaunchAsync(request, \"home-assistant\", dispatch, ct)")]
    [InlineData("return answers.AnswerAuditedAsync(request, audit, ct);")]
    [InlineData("return stops.StopAuditedAsync(request, audit, ct);")]
    [InlineData("Func<StopRequest, CancellationToken, Task<StopResult>> stop = stops.StopAsync;")]
    public void A_planted_direct_call_in_HaRunning_turns_the_guard_red(string planted)
    {
        var real = File.ReadAllText(Path.Combine(SourceRoot(), "AgentBridge.Host", "HaRunning.cs"));
        Assert.Empty(Check("AgentBridge.Host/HaRunning.cs", real));
        Assert.NotEmpty(Check("AgentBridge.Host/HaRunning.cs", real + "\n" + planted + "\n"));
    }

    [Theory]
    [InlineData("var r = await answers.AnswerAsync(request, ct);")]
    [InlineData("await stopper.StopAsync(request, ct);")]
    [InlineData("var r = await launcher.LaunchAsync(request, \"x\", ct);")]
    [InlineData("answers.AnswerAuditedAsync(request, prepare, ct, sender: \"home-assistant\");")]
    public void A_planted_direct_call_in_the_HA_connector_project_turns_the_guard_red(string planted) =>
        Assert.NotEmpty(Check("AgentBridge.HomeAssistant/HaConnector.cs", "class C { void M() { " + planted + " } }"));
}
