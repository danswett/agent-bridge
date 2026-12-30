using AgentBridge.Protocol;
using Microsoft.Extensions.Time.Testing;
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

    // What was answered at an older version can be answered again at a newer one: the asker is sent it whole, with the version now.
    [Fact]
    public async Task An_ask_naming_an_older_version_whose_answer_came_back_gets_the_whole_answer()
    {
        Serve(Config());
        var (first, other) = (await OpenAsync(), await OpenAsync());
        var version = (await RequestAsync(first, LaunchProtocol.Options, new { })).GetProperty("version").GetInt32();
        var copilot = locator.Installed["copilot"];
        locator.Installed.Remove("copilot");
        await RequestAsync(other, LaunchProtocol.Options, new { });
        locator.Installed["copilot"] = copilot;
        var now = (await RequestAsync(other, LaunchProtocol.Options, new { })).GetProperty("version").GetInt32();

        var again = await RequestAsync(first, LaunchProtocol.Options, new { ifVersion = version });

        Assert.False(again.TryGetProperty("unchanged", out _));
        Assert.Equal(now, again.GetProperty("version").GetInt32());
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

    // #10068.5 (Q36's probe): the mark read the store in full, a change let the read after it pass a session over, and the next full
    // mark matched the one held, so the partial read was kept and told unchanged. A read the store moved under is not held.
    [Fact]
    public async Task A_read_the_store_moved_under_after_its_mark_is_not_told_unchanged()
    {
        Resumable(Newest, app, "Newest", DateTimeOffset.UtcNow.AddHours(-1));
        var launcher = Launcher(Config(), time: new FakeTimeProvider(DateTimeOffset.UtcNow));
        launcher.Watched(1);
        FileStream? blocked = null;
        var scans = 0;
        launcher.Resumable.Scanned = agent =>
        {
            if (agent != "copilot" || Interlocked.Increment(ref scans) != 1) { return; }
            launcher.Resumable.Changed("copilot");
            blocked = new FileStream(Path.Combine(f.CopilotHome, "session-state", Newest, "workspace.yaml"), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        };
        try
        {
            var partial = await launcher.OptionsAsync();
            Assert.Empty(partial.Resumable);
            blocked!.Dispose();
            blocked = null;

            var next = await launcher.OptionsSinceAsync(partial.Version!.Value);

            Assert.Contains(Newest, Assert.IsType<LaunchOptions>(next).Resumable.Select(r => r.Id));
        }
        finally
        {
            blocked?.Dispose();
            launcher.Watched(0);
        }
    }

    // r5085309578: the store changed and changed back with no read failing: the read between saw a session with no folder and left it
    // out, and the next mark matched the one before it. A read the store changed under is not held, failed or not.
    [Fact]
    public async Task A_read_the_store_changed_and_changed_back_under_is_not_told_unchanged()
    {
        Resumable(Newest, app, "Newest", DateTimeOffset.UtcNow.AddHours(-1));
        var yaml = Path.Combine(f.CopilotHome, "session-state", Newest, "workspace.yaml");
        var whole = File.ReadAllText(yaml);
        var launcher = Launcher(Config(), time: new FakeTimeProvider(DateTimeOffset.UtcNow));
        launcher.Watched(1);
        var scans = 0;
        launcher.Resumable.Scanned = agent =>
        {
            if (agent != "copilot") { return; }
            var scan = Interlocked.Increment(ref scans);
            if (scan > 2) { return; }
            File.WriteAllText(yaml, scan == 1 ? $"id: {Newest}\nsummary: Newest\n" : whole);
            launcher.Resumable.Changed("copilot");
        };
        try
        {
            var partial = await launcher.OptionsAsync();
            Assert.Empty(partial.Resumable);

            var next = await launcher.OptionsSinceAsync(partial.Version!.Value);

            Assert.Contains(Newest, Assert.IsType<LaunchOptions>(next).Resumable.Select(r => r.Id));
        }
        finally { launcher.Watched(0); }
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
