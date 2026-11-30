using System.Text.Json.Nodes;
using AgentBridge.Local;
using AgentBridge.Protocol;
using Xunit;

namespace AgentBridge.Host.Tests;

// Why a token is dead, told to whoever holds it and to the host log (design/agent-principals.md §3.4, #4287).
public sealed partial class AgentCredentialsTests
{
    const string None = "no live credential matches that token";
    readonly List<string> said = [];

    AgentCredentials Logged(TimeProvider clock, Func<int, DateTimeOffset, bool>? alive = null, Func<int, DateTimeOffset, bool>? gone = null) =>
        new(root, "machine1", clock, said.Add, alive, rootGone: gone);

    string EndedFile => Path.Combine(root, EndedCredentials.FileName);

    [Fact]
    public void An_expired_token_is_told_when_it_expired_and_the_log_names_the_credential_and_caller()
    {
        var clock = new Clock(Started);
        var store = Logged(clock);
        var token = store.Mint("sess-1", "launch-1", 100, Started, AgentProtocol.ScopeRead);
        var id = store.Check(token, Inside()).Accepted!.Id;
        clock.Now = Started.AddDays(8);

        var expected = $"{None}: it expired at 2026-11-14T12:00:00Z";
        Assert.Equal(expected, store.Check(token, Inside()).Refusal);
        Assert.Equal(expected, store.Check(token, Inside()).Refusal);
        Assert.Contains(said, l => l.Contains($"revoked {id} for agent:machine1/sess-1: expired"));
        Assert.Contains(said, l => l.Contains($"refused agent.hello: {expected}; credential {id}; principal agent:machine1/sess-1; caller chain 300 cli.exe <- 100 agent.exe"));
        Assert.DoesNotContain(said, l => l.Contains(token));
    }

    [Fact]
    public void A_replaced_token_is_told_so_and_the_replacement_is_logged()
    {
        var clock = new Clock(Started);
        var store = Logged(clock);
        var old = store.Mint("sess-1", "launch-1", 100, Started, AgentProtocol.ScopeRead);
        var id = store.Check(old, Inside()).Accepted!.Id;
        clock.Now = Started.AddHours(1);
        store.Mint("sess-1", "launch-2", 200, Started, AgentProtocol.ScopeRead);

        Assert.Equal($"{None}: a newer credential replaced it at 2026-11-07T13:00:00Z (a resume, relaunch, adoption or rotation)", store.Check(old, Inside()).Refusal);
        Assert.Contains(said, l => l.Contains($"revoked {id} for agent:machine1/sess-1: replaced by a newer credential for this session"));
    }

    [Fact]
    public void An_ended_sessions_token_and_a_revoked_one_are_told_which_without_who_revoked_it()
    {
        var alive = true;
        var store = Logged(new Clock(Started), (_, _) => alive);
        var ended = store.Mint("sess-1", "launch-1", 100, Started, AgentProtocol.ScopeRead);
        var revoked = store.Mint("sess-2", "launch-2", 101, Started, AgentProtocol.ScopeRead);
        store.Revoke("sess-2", "revoked by a person (private description)");
        alive = false;
        store.Check(ended, Inside());

        Assert.Equal($"{None}: its session's process had ended (noticed at 2026-11-07T12:00:00Z)", store.Check(ended, Inside()).Refusal);
        Assert.Equal($"{None}: it was revoked at 2026-11-07T12:00:00Z", store.Check(revoked, Inside()).Refusal);
    }

    [Fact]
    public void The_reason_survives_a_restart_in_its_own_file_and_the_store_gains_no_field()
    {
        var clock = new Clock(Started);
        var token = Logged(clock).Mint("sess-1", "launch-1", 100, Started, AgentProtocol.ScopeRead);
        Logged(clock).Mint("sess-1", "launch-2", 100, Started, AgentProtocol.ScopeRead);

        Assert.Contains("replaced it", Logged(clock).Check(token, Inside()).Refusal);
        Assert.DoesNotContain(token, File.ReadAllText(EndedFile));
        var saved = JsonNode.Parse(File.ReadAllText(Path.Combine(root, AgentCredentials.FileName)))!.AsObject();
        Assert.Equal(["records", "version"], saved.Select(p => p.Key).Order());
        Assert.Equal(["credential", "hash"], saved["records"]![0]!.AsObject().Select(p => p.Key).Order());
    }

    [Theory]
    [InlineData("{ not json")]
    [InlineData("""{"version":1,"ended":[null]}""")]
    [InlineData("""{"version":1,"ended":[{"hash":"short","id":"a","principal":"p","why":"expired","at":"2026-11-07T12:00:00Z"}]}""")]
    public void An_unreadable_reason_file_is_dropped_and_never_faults_the_store(string content)
    {
        File.WriteAllText(EndedFile, content);
        var store = Logged(new Clock(Started));
        Assert.Null(store.Problem);
        var token = store.Mint("sess-1", "launch-1", 100, Started, AgentProtocol.ScopeRead);
        Assert.NotNull(store.Check(token, Inside()).Accepted);
        Assert.Equal(None, store.Check(AgentProtocol.TokenPrefix + new string('A', 43), Inside()).Refusal);
        Assert.Contains(said, l => l.Contains("why credentials ended could not be read"));
    }

    [Fact]
    public void A_reason_file_that_cannot_be_written_changes_nothing_about_who_is_admitted()
    {
        Directory.CreateDirectory(EndedFile);
        var store = Logged(new Clock(Started));
        var old = store.Mint("sess-1", "launch-1", 100, Started, AgentProtocol.ScopeRead);
        var token = store.Mint("sess-1", "launch-2", 100, Started, AgentProtocol.ScopeRead);
        Assert.Null(store.Problem);
        Assert.Null(store.Check(old, Inside()).Accepted);
        Assert.NotNull(store.Check(token, Inside()).Accepted);
    }

    [Fact]
    public void Only_the_newest_reasons_are_kept()
    {
        var store = Logged(new Clock(Started));
        var tokens = Enumerable.Range(0, EndedCredentials.Max + 2)
            .Select(i => store.Mint("sess-1", $"launch-{i}", 100, Started, AgentProtocol.ScopeRead)).ToList();
        Assert.Equal(None, store.Check(tokens[0], Inside()).Refusal);
        Assert.Contains("replaced it", store.Check(tokens[1], Inside()).Refusal);
        Assert.Equal(EndedCredentials.Max, JsonNode.Parse(File.ReadAllText(EndedFile))!["ended"]!.AsArray().Count);
    }

    [Fact]
    public void A_token_nothing_is_known_about_gets_the_plain_refusal_and_its_caller_chain_is_logged()
    {
        var store = Logged(new Clock(Started));
        Assert.Equal(None, store.Check(AgentProtocol.TokenPrefix + new string('A', 43), Inside()).Refusal);
        Assert.Contains(said, l => l.EndsWith($"refused agent.hello: {None}; caller chain 300 cli.exe <- 100 agent.exe"));
    }

    [Fact]
    public void A_hello_result_says_when_the_credential_expires()
    {
        var store = Logged(new Clock(Started));
        var token = store.Mint("sess-1", "launch-1", 100, Started, AgentProtocol.ScopeRead);
        var result = store.Accept(new FakeChannel(), store.Check(token, Inside()).Accepted!);
        Assert.Equal(Started.AddDays(AgentCredentials.DefaultDays), result.ExpiresAt);
    }

    [Fact]
    public void A_session_process_that_cannot_be_read_is_refused_without_losing_its_credential()
    {
        bool alive = true, gone = false;
        var store = Logged(new Clock(Started), (_, _) => alive, (_, _) => gone);
        var token = store.Mint("sess-1", "launch-1", 100, Started, AgentProtocol.ScopeRead);
        var channel = new FakeChannel();
        var credential = store.Check(token, Inside()).Accepted!;
        store.Accept(channel, credential);
        alive = false;

        Assert.Equal("credential presented from outside its session: the session's process could not be read", store.Check(token, Inside()).Refusal);
        Assert.Null(store.Of(channel));
        Assert.False(store.IsLive(credential));
        store.Mint("sess-2", "launch-2", 101, Started, AgentProtocol.ScopeRead);
        Assert.Equal(2, store.Count);
        alive = true;
        Assert.NotNull(store.Check(token, Inside()).Accepted);

        (alive, gone) = (false, true);
        Assert.Equal("credential presented from outside its session: the session's process has ended", store.Check(token, Inside()).Refusal);
        Assert.Contains("had ended", store.Check(token, Inside()).Refusal);
    }

    [Fact]
    public void A_process_is_gone_only_when_its_id_is_free_or_belongs_to_a_later_process()
    {
        using var self = System.Diagnostics.Process.GetCurrentProcess();
        var started = new DateTimeOffset(self.StartTime.ToUniversalTime());
        Assert.False(AgentCredentials.ProcessGone(self.Id, started));
        Assert.True(AgentCredentials.ProcessGone(self.Id, started.AddHours(-1)));
        Assert.True(AgentCredentials.ProcessGone(int.MaxValue, started));
    }
}
