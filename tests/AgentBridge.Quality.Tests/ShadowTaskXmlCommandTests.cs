using System.Text;
using System.Xml.Linq;
using AgentBridge.Quality;

namespace AgentBridge.Quality.Tests;

public sealed class ShadowTaskXmlCommandTests
{
    const string Launcher = @"C:\shadow bin\agent-bridge-hostw.exe";
    const string User = @"TEST\shadow-user";
    const string Description = "Agent Bridge shadow comparison";
    static readonly XNamespace Ns = "http://schemas.microsoft.com/windows/2004/02/mit/task";

    static (int Code, string Text) Run(params string[] args)
    {
        using var output = new StringWriter();
        return (Program.Run(["shadow-task-xml", .. args], output), output.ToString());
    }

    static string[] Options =>
        ["--user", User, "--launcher", Launcher, "--description", Description];

    [Fact]
    public void Utf8_stdout_bytes_parse_and_preserve_xml_text()
    {
        const string description = "caf\u00e9 \u96ea";
        using var bytes = new MemoryStream();
        using (var output = new StreamWriter(bytes, new UTF8Encoding(false), leaveOpen: true))
        {
            Assert.Equal(0, Program.Run(["shadow-task-xml", "--user", User, "--launcher", Launcher,
                "--description", description], output));
        }
        bytes.Position = 0;
        var task = XDocument.Load(bytes);
        Assert.Equal("UTF-8", task.Declaration?.Encoding);
        Assert.Equal(description, task.Descendants(Ns + "Description").Single().Value);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void Host_and_comparison_tasks_preserve_every_legacy_xml_line(bool relay, bool comparison)
    {
        string[] arguments = comparison
            ? ["shadow", "run", "--profile", "shadow", "--interval", "15", "--grace", "60",
                "--agent-ha-bridge-home", @"C:\legacy home"]
            : ["serve", "--profile", "shadow", relay ? "--relay" : "--local-only"];
        var (code, text) = Run([.. Options, .. comparison ? new[] { "--delay", "PT1M" } : [],
            "--", .. arguments]);
        var expectedArguments = comparison
            ? "shadow run --profile shadow --interval 15 --grace 60 --agent-ha-bridge-home &quot;C:\\legacy home&quot;"
            : $"serve --profile shadow {(relay ? "--relay" : "--local-only")}";
        var delay = comparison ? "<Delay>PT1M</Delay>" : "";
        var expected = $$"""
            <?xml version="1.0" encoding="UTF-16"?>
            <Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
              <RegistrationInfo><Description>Agent Bridge shadow comparison</Description></RegistrationInfo>
              <Triggers><LogonTrigger><Enabled>true</Enabled><UserId>TEST\shadow-user</UserId>{{delay}}</LogonTrigger></Triggers>
              <Principals><Principal id="Author"><UserId>TEST\shadow-user</UserId><LogonType>InteractiveToken</LogonType><RunLevel>LeastPrivilege</RunLevel></Principal></Principals>
              <Settings>
                <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
                <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
                <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
                <AllowHardTerminate>true</AllowHardTerminate>
                <StartWhenAvailable>true</StartWhenAvailable>
                <RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable>
                <IdleSettings><StopOnIdleEnd>false</StopOnIdleEnd><RestartOnIdle>false</RestartOnIdle></IdleSettings>
                <AllowStartOnDemand>true</AllowStartOnDemand>
                <Enabled>true</Enabled>
                <Hidden>true</Hidden>
                <RunOnlyIfIdle>false</RunOnlyIfIdle>
                <WakeToRun>false</WakeToRun>
                <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
                <Priority>7</Priority>
                <RestartOnFailure><Interval>PT1M</Interval><Count>3</Count></RestartOnFailure>
              </Settings>
              <Actions Context="Author"><Exec><Command>"C:\shadow bin\agent-bridge-hostw.exe"</Command><Arguments>{{expectedArguments}}</Arguments></Exec></Actions>
            </Task>
            """;
        Assert.Equal(0, code);
        Assert.Equal(expected.ReplaceLineEndings(Environment.NewLine) + Environment.NewLine, text);
    }

    [Theory]
    [InlineData("plain", "plain")]
    [InlineData("two words", "\"two words\"")]
    [InlineData("tab\there", "\"tab\there\"")]
    [InlineData("line\nbreak", "\"line\nbreak\"")]
    [InlineData("a\"b", "\"a\\\"b\"")]
    [InlineData("C:\\space dir\\", "\"C:\\space dir\\\"")]
    [InlineData("", "")]
    [InlineData("<&>'", "<&>'")]
    public void Argument_quoting_and_xml_escaping_match_the_shadow_script(string argument, string expected)
    {
        var (code, text) = Run([.. Options, "--", "before", argument, "after"]);
        Assert.Equal(0, code);
        Assert.Equal($"before {expected} after",
            XDocument.Parse(text).Descendants(Ns + "Arguments").Single().Value);
    }

    [Fact]
    public void User_description_and_launcher_are_xml_text_not_markup()
    {
        const string special = "<&>\"'";
        var (code, text) = Run("--user", special, "--description", special, "--launcher", special);
        Assert.Equal(0, code);
        var task = XDocument.Parse(text);
        Assert.All(task.Descendants(Ns + "UserId"), user => Assert.Equal(special, user.Value));
        Assert.Equal(special, task.Descendants(Ns + "Description").Single().Value);
        Assert.Equal($"\"{special}\"", task.Descendants(Ns + "Command").Single().Value);
        Assert.Empty(task.Descendants(Ns + "Arguments").Single().Value);
    }

    [Theory]
    [InlineData("PT1M")]
    [InlineData("")]
    [InlineData("</Delay><Enabled>false</Enabled><Delay>")]
    public void Optional_delay_cannot_inject_task_elements(string delay)
    {
        var (code, text) = Run([.. Options, "--delay", delay]);
        Assert.Equal(0, code);
        var trigger = XDocument.Parse(text).Descendants(Ns + "LogonTrigger").Single();
        Assert.Equal(string.IsNullOrEmpty(delay) ? null : delay, trigger.Element(Ns + "Delay")?.Value);
        Assert.Single(trigger.Elements(Ns + "Enabled"));
        Assert.Equal("true", trigger.Element(Ns + "Enabled")?.Value);
    }

    [Theory]
    [InlineData("missing-required")]
    [InlineData("duplicate")]
    [InlineData("unknown")]
    [InlineData("missing-value")]
    [InlineData("empty-required")]
    [InlineData("no-separator")]
    public void Invalid_options_fail_before_any_xml_is_emitted(string scenario)
    {
        string[] args = scenario switch
        {
            "missing-required" => ["--user", User],
            "duplicate" => [.. Options, "--user", User],
            "unknown" => [.. Options, "--unknown", "value"],
            "missing-value" => [.. Options, "--delay"],
            "empty-required" => ["--user", "", "--launcher", Launcher, "--description", Description],
            _ => [.. Options, "serve"]
        };
        var error = Assert.Throws<ArgumentException>(() => Run(args));
        Assert.Contains("shadow-task-xml", error.Message);
    }

    [Fact]
    public void Registered_help_works_without_a_catalog_or_windows()
    {
        var (code, text) = Run("--help");
        Assert.Equal(0, code);
        Assert.Contains("never registers or starts", text);
        using var output = new StringWriter();
        Assert.Equal(0, Program.Run(["--help"], output));
        Assert.Contains("shadow-task-xml", output.ToString());
    }
}
