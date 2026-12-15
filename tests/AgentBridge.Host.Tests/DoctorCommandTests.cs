using AgentBridge.Host;
using Xunit;

// #1528 S1: `agent-bridge-host doctor` reports every Slipgates, Fleet or agent-bridge scheduled task that can open a console window, and the
// old agent-ha-bridge tasks, from the tasks' own definitions; anything else on the machine is not its business.
public sealed class DoctorCommandTests
{
    static string Xml(params (string Command, string Arguments)[] actions) =>
        """<?xml version="1.0" encoding="UTF-16"?><Task version="1.4" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task"><Actions Context="Author">"""
        + string.Concat(actions.Select(a => $"<Exec><Command>{System.Security.SecurityElement.Escape(a.Command)}</Command><Arguments>{System.Security.SecurityElement.Escape(a.Arguments)}</Arguments></Exec>"))
        + "</Actions></Task>";

    static DoctorCommand.ScheduledTaskEntry Task(string path, string command, string arguments = "", bool enabled = true) =>
        new(path, enabled, Xml((command, arguments)));

    // A fleet machine's tasks as Task Scheduler gives them (a snapshot of Dec 15 05:30 PT).
    static readonly DoctorCommand.ScheduledTaskEntry[] Machine =
    [
        Task(@"\AgentBridgeHost_default_c11137fd", @"""C:\Users\u\AppData\Local\AgentBridgeApp\current\agent-bridge-hostw.exe""", "serve --profile default"),
        Task(@"\SlipgatesFleetCounts", "pwsh.exe", @"-NoProfile -WindowStyle Hidden -File ""C:\x\Run-W.ps1"""),
        Task(@"\SlipgatesFleetStallAlarm", "pwsh.exe", "-NoProfile -Command x", enabled: false),
        Task(@"\SlipgatesFleetPumpLive", "pythonw.exe", "-m fleet_pump run"),
        Task(@"\Fleet-Telemetry-collector", "wscript.exe", @"//B //Nologo ""C:\x\collector.vbs"""),
        Task(@"\SlipgatesMeterSampler", @"C:\Windows\System32\wscript.exe", "//B x.vbs"),
        Task(@"\HardwareFaultWatchdog", "conhost.exe", "--headless pwsh -File x.ps1"),
        Task(@"\SG-HwinfoForwarder", "conhost.exe", "--headless pwsh -File x.ps1"),
        Task(@"\SG-Shadow", "conhost.exe", "pwsh -File x.ps1"),
        Task(@"\Fleet-Dispatcher-shadow", "cmd.exe", "/c start /min pwsh x.ps1"),
        Task(@"\AgentBridgeDaemon_71610d", "pwsh.exe", "-File daemon.ps1", enabled: false),
        Task(@"\1ES Telemetry", "cmd.exe", "start /min /c powershell.exe x"),
        Task(@"\OneDrive Startup Task", "OneDriveLauncher.exe", "/startInstances"),
    ];

    [Fact]
    public void Only_owned_tasks_that_can_open_a_console_and_old_bridge_tasks_are_findings()
    {
        var (count, findings) = DoctorCommand.Check(Machine);

        Assert.Equal(10, count);
        Assert.Equal(
        [
            ("visible", @"\SlipgatesFleetCounts", "pwsh.exe"),
            ("visible", @"\SG-Shadow", "conhost.exe"),
            ("visible", @"\Fleet-Dispatcher-shadow", "cmd.exe"),
            ("leftover", @"\AgentBridgeDaemon_71610d", null),
        ], findings.Select(f => (f.Kind, f.Task, f.Program)));
    }

    // A program it does not know is a finding (fails closed), as is an owned task whose definition cannot be read; every action counts.
    [Fact]
    public void An_unknown_program_any_console_action_and_an_unreadable_definition_are_findings()
    {
        var (_, findings) = DoctorCommand.Check(
        [
            Task(@"\SlipgatesNew", "SomeTool"),
            new(@"\Fleet\SlipgatesTwo", true, Xml(("wscript.exe", "//B a.vbs"), ("python.exe", "b.py"))),
            new(@"\SlipgatesBroken", true, "<Task"),
            new(@"\SlipgatesDenied", false, null), // its definition could not be read at all
            Task(@"\SG-Child", "conhost.exe", "cmd.exe /k echo --headless"), // --headless is the child's argument, not conhost's
            Task(@"\SG-Wide", "conhost.exe", "--width 80 --headless pwsh x.ps1"), // a valued option ends the scan: fails closed
        ]);

        Assert.Equal(
        [
            ("visible", @"\SlipgatesNew", "SomeTool.exe"),
            ("visible", @"\Fleet\SlipgatesTwo", "python.exe"),
            ("unreadable", @"\SlipgatesBroken", null),
            ("unreadable", @"\SlipgatesDenied", null),
            ("visible", @"\SG-Child", "conhost.exe"),
            ("visible", @"\SG-Wide", "conhost.exe"),
        ], findings.Select(f => (f.Kind, f.Task, f.Program)));
    }

    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 0)]
    public void It_exits_1_on_any_finding_and_0_when_clean_in_text_or_json(bool clean, int exit)
    {
        var tasks = clean ? Machine.Where(t => t.Path is @"\SlipgatesFleetPumpLive" or @"\Fleet-Telemetry-collector").ToArray() : Machine;
        foreach (var json in new[] { false, true })
        {
            var output = new StringWriter();
            var error = new StringWriter();
            Assert.Equal(exit, DoctorCommand.Run(json ? ["doctor", "--json"] : ["doctor"], output, error, () => tasks));
            Assert.Empty(error.ToString());
            if (json)
            {
                var reply = System.Text.Json.JsonDocument.Parse(output.ToString()).RootElement;
                Assert.Equal(clean ? 2 : 10, reply.GetProperty("checked").GetInt32());
                Assert.Equal(clean ? 0 : 4, reply.GetProperty("findings").GetArrayLength());
            }
            else
            {
                Assert.Contains(clean ? "doctor: clean (2 Slipgates tasks checked)" : "visible: \\SlipgatesFleetCounts starts pwsh.exe", output.ToString());
            }
        }
    }

    [Fact]
    public void A_bad_argument_or_an_unreadable_scheduler_exits_2()
    {
        var error = new StringWriter();
        Assert.Equal(2, DoctorCommand.Run(["doctor", "--fix"], new StringWriter(), error, () => Machine));
        Assert.Contains("usage: agent-bridge-host doctor", error.ToString());
        error = new StringWriter();
        Assert.Equal(2, DoctorCommand.Run(["doctor"], new StringWriter(), error, () => throw new UnauthorizedAccessException()));
        Assert.Contains("could not be read (UnauthorizedAccessException)", error.ToString());
    }
}
