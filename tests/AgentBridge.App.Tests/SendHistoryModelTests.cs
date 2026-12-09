using AgentBridge.App.Core;
using AgentBridge.Host.Core.Usage;
using Microsoft.Extensions.Time.Testing;
using Xunit;

// Settings > Agent send history (#5413): this PC's per sender-receiver pair history, read from the host beside the app
// (`sends list --json`, the same audit reader as the command line). The host is a fake: nothing runs.
public sealed class SendHistoryModelTests
{
    static readonly InstallLayout Layout = new(Path.Combine(Path.GetTempPath(), "abs-app"), Path.Combine(Path.GetTempPath(), "abs-data"), "work");

    sealed class FakeCommands(CommandResult result) : ICommandRunner
    {
        public CommandResult Result = result;
        public string? Program;
        public IReadOnlyList<string>? Arguments;
        public Task<CommandResult> RunAsync(string program, IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken cancellationToken = default)
        {
            Program = program;
            Arguments = arguments;
            return Task.FromResult(Result);
        }
    }

    const string Report = """
        {"complete":true,"counts":{"delivered":3,"refused":1},"pairs":[
        {"principal":"builder-a","target":"lead","counts":{"attempted":2,"delivered":2},"first":"2026-12-07T09:00:00-08:00","last":"2026-12-07T09:30:00-08:00"},
        {"principal":"builder-b","target":null,"counts":{"refused":1},"first":"2026-12-07T08:00:00-08:00","last":"2026-12-07T08:00:00-08:00"},
        {"principal":"lead","target":"builder-a","counts":{"delivered":1},"first":"2026-12-06T10:00:00-08:00","last":"2026-12-07T11:00:00-08:00"}],
        "records":[]}
        """;

    [Fact]
    public async Task Reads_this_PCs_pairs_from_the_host_beside_the_app_most_recent_first()
    {
        var commands = new FakeCommands(new CommandResult(true, false, 0, Report));
        var now = new DateTimeOffset(2026, 12, 8, 20, 0, 0, TimeSpan.FromHours(-8));
        var model = new SendHistoryModel(commands, Layout, new FakeTimeProvider(now));

        await model.RefreshAsync();

        Assert.Equal(Layout.HostExe, commands.Program);
        Assert.Equal(["sends", "list", "--json", "--profile", "work", "--since", now.ToUniversalTime().AddHours(-24).ToString("O")], commands.Arguments);
        Assert.Null(model.Notice);
        Assert.Equal(["lead to builder-a: delivered 1", "builder-a to lead: attempted 2, delivered 2", "builder-b (target not recorded): refused 1"],
            model.Pairs.Select(p => p.Summary));
        Assert.Equal(DateTimeOffset.Parse("2026-12-06T10:00:00-08:00"), model.Pairs[0].First);
        Assert.Equal(DateTimeOffset.Parse("2026-12-07T11:00:00-08:00"), model.Pairs[0].Last);
    }

    [Fact]
    public void Names_use_the_machine_and_session_together_and_follow_the_current_roster()
    {
        var model = new SendHistoryModel(new FakeCommands(new(false, false, -1, "")), Layout)
        {
            Roster = () => [new("m1", "12345678-1234-1234-1234-123456789abc", "Builder", "Build PC"), new("m2", "12345678-1234-1234-1234-123456789abc", "Lead", "Other PC")],
        };
        Assert.Equal("Builder on Build PC", model.NameFor("agent:m1/12345678-1234-1234-1234-123456789abc"));
        Assert.Equal("Lead on Other PC", model.NameFor("m2/agent_bridge_1234567812341234"));
        Assert.Equal("Session no longer in roster on Build PC", model.NameFor("m1/ended"));
        Assert.Equal("Target not recorded", model.NameFor(null));
        Assert.Equal("Script dispatcher on Build PC", model.NameFor("script:m1/dispatcher"));
        model.Roster = () => [new("m1", "12345678-1234-1234-1234-123456789abc", "Builder", "Build PC"), new("m1", "12345678-1234-1234-5678-123456789abc", "Other", "Build PC")];
        Assert.Equal("Session no longer in roster on Build PC", model.NameFor("m1/agent_bridge_1234567812341234"));
        model.Roster = () => [];
        Assert.Equal("Script dispatcher on an unknown machine", model.NameFor("script:m1/dispatcher"));
        Assert.Equal("Session no longer in roster on an unknown machine", model.NameFor("agent:m1/12345678-1234-1234-1234-123456789abc"));
    }

    [Fact]
    public async Task An_incomplete_audit_log_still_shows_its_pairs_and_says_so()
    {
        var model = new SendHistoryModel(new FakeCommands(new CommandResult(true, false, 1, Report.Replace("\"complete\":true", "\"complete\":false"))), Layout);

        await model.RefreshAsync();

        Assert.Equal(3, model.Pairs.Count);
        Assert.Equal(SendHistoryModel.Incomplete, model.Notice);
    }

    [Theory]
    [InlineData(false, false, -1, "", SendHistoryModel.NoHost)]
    [InlineData(true, true, -1, "", SendHistoryModel.TooSlow)]
    [InlineData(true, false, 2, "", SendHistoryModel.Unreadable)]
    [InlineData(true, false, 0, "{\"complete\":true,\"pairs\":[{\"principal\":7}]}", SendHistoryModel.Unreadable)]
    [InlineData(true, false, 0, "not json", SendHistoryModel.Unreadable)]
    public async Task A_failed_read_clears_the_pairs_and_gives_a_plain_notice(bool ran, bool timedOut, int exitCode, string output, string notice)
    {
        var commands = new FakeCommands(new CommandResult(true, false, 0, Report));
        var model = new SendHistoryModel(commands, Layout);
        await model.RefreshAsync();
        Assert.NotEmpty(model.Pairs);

        commands.Result = new CommandResult(ran, timedOut, exitCode, output);
        await model.RefreshAsync();

        Assert.Empty(model.Pairs);
        Assert.Equal(notice, model.Notice);
    }

    [Fact]
    public async Task No_sends_is_an_empty_list_not_a_failure()
    {
        var model = new SendHistoryModel(new FakeCommands(new CommandResult(true, false, 0, "{\"complete\":true,\"counts\":{},\"pairs\":[],\"records\":[]}")), Layout);
        Assert.False(model.Read);

        await model.RefreshAsync();

        Assert.True(model.Read);
        Assert.Empty(model.Pairs);
        Assert.Null(model.Notice);
    }
}
