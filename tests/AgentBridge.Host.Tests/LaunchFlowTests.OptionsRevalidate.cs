using AgentBridge.Protocol;
using Xunit;

// #7697 H2: a client holding an answer read on this link asks again with its version, and is told it is unchanged only while what
// the host would answer now is exactly what it answered at that version; anything else gets the whole answer.
public sealed partial class LaunchFlowTests
{
    [Fact]
    public async Task An_ask_naming_the_version_it_holds_is_told_unchanged_while_nothing_moved()
    {
        Serve(Config());
        var ch = await OpenAsync();
        var version = (await RequestAsync(ch, LaunchProtocol.Options, new { })).GetProperty("version").GetInt32();

        var again = await RequestAsync(ch, LaunchProtocol.Options, new { ifVersion = version });

        Assert.True(again.GetProperty("unchanged").GetBoolean());
        Assert.Equal(version, again.GetProperty("version").GetInt32());
        Assert.False(again.TryGetProperty("agents", out _));
    }

    [Fact]
    public async Task An_ask_naming_a_version_the_answer_moved_past_gets_the_whole_answer()
    {
        Serve(Config());
        var ch = await OpenAsync();
        var version = (await RequestAsync(ch, LaunchProtocol.Options, new { })).GetProperty("version").GetInt32();
        locator.Installed.Remove("copilot");

        var again = await RequestAsync(ch, LaunchProtocol.Options, new { ifVersion = version });

        Assert.False(again.TryGetProperty("unchanged", out _));
        Assert.NotEqual(version, again.GetProperty("version").GetInt32());
        Assert.DoesNotContain(again.GetProperty("agents").EnumerateArray(), a => a.GetProperty("id").GetString() == "copilot");
    }

    // A restarted host numbers its answers from the start again, so a version it has not answered in this run is never unchanged.
    [Fact]
    public async Task A_first_ask_naming_a_version_this_run_has_not_answered_gets_the_whole_answer()
    {
        var launcher = Launcher(Config());

        Assert.NotNull(await launcher.OptionsSinceAsync(1));
    }

    // A restarted host numbers its answers from the start again and every link to it is new, so a version is only ever unchanged on the
    // link it was sent on: another link (another device, or one from before a restart) naming it gets the whole answer.
    [Fact]
    public async Task An_ask_naming_a_version_sent_on_another_link_gets_the_whole_answer()
    {
        Serve(Config());
        var first = await OpenAsync();
        var version = (await RequestAsync(first, LaunchProtocol.Options, new { })).GetProperty("version").GetInt32();
        var other = await OpenAsync();
        Assert.NotSame(first, other);

        var again = await RequestAsync(other, LaunchProtocol.Options, new { ifVersion = version });

        Assert.False(again.TryGetProperty("unchanged", out _));
        Assert.Equal(version, again.GetProperty("version").GetInt32());
    }

    [Theory]
    [InlineData("\"1\"")]
    [InlineData("1.5")]
    [InlineData("null")]
    public async Task An_if_version_that_is_not_a_whole_number_gets_the_whole_answer(string ifVersion)
    {
        Serve(Config());
        var ch = await OpenAsync();
        await RequestAsync(ch, LaunchProtocol.Options, new { });

        var again = await RequestAsync(ch, LaunchProtocol.Options, System.Text.Json.Nodes.JsonNode.Parse($"{{\"ifVersion\":{ifVersion}}}")!);

        Assert.False(again.TryGetProperty("unchanged", out _));
        Assert.True(again.TryGetProperty("agents", out _));
    }
}
