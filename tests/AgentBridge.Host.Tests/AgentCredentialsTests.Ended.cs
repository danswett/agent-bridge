using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using AgentBridge.Local;
using AgentBridge.Protocol;
using Xunit;

namespace AgentBridge.Host.Tests;

// Why a token is dead goes to the host log alone; the caller is told what it always was (design/agent-principals.md §3.4, #4287).
public sealed partial class AgentCredentialsTests
{
    const string None = "no live credential matches that token";
    readonly List<string> said = [];

    AgentCredentials Logged(TimeProvider clock, Func<int, DateTimeOffset, bool>? alive = null, Func<int, DateTimeOffset, bool>? gone = null) =>
        new(root, "machine1", clock, said.Add, alive, rootGone: gone);

    string EndedFile => Path.Combine(root, EndedCredentials.FileName);

    // The caller always gets the same decision as for an unknown token; what the host knows is in the line it logs.
    string Dead(AgentCredentials store, string token)
    {
        said.Clear();
        Assert.Equal(new AgentHelloDecision(null, None), store.Check(token, Inside()));
        return Assert.Single(said, l => l.Contains("refused agent.hello"));
    }

    [Fact]
    public void A_dead_tokens_caller_learns_no_more_than_for_an_unknown_one_and_only_the_log_says_how_it_ended()
    {
        var clock = new Clock(Started);
        var alive = true;
        var store = Logged(clock, (pid, _) => alive || pid != 101);
        var replaced = store.Mint("sess-1", "launch-1", 100, Started, AgentProtocol.ScopeRead);
        var id = store.Check(replaced, Inside()).Accepted!.Id;
        store.Mint("sess-1", "launch-2", 100, Started, AgentProtocol.ScopeRead);
        var ended = store.Mint("sess-2", "launch-3", 101, Started, AgentProtocol.ScopeRead);
        var revoked = store.Mint("sess-3", "launch-4", 102, Started, AgentProtocol.ScopeRead);
        var expired = store.Mint("sess-4", "launch-5", 103, Started, AgentProtocol.ScopeRead);
        Assert.Contains(said, l => l.Contains($"revoked {id} for agent:machine1/sess-1: replaced by a newer credential for this session"));
        store.Revoke("sess-3", "revoked by a person (private description)");
        alive = false;
        store.Check(ended, Inside(101));
        clock.Now = Started.AddDays(8);

        Assert.EndsWith($"refused agent.hello: {None}; a newer credential replaced it at 2026-11-07T12:00:00Z (a resume, relaunch, adoption or rotation); credential {id}; principal agent:machine1/sess-1; caller chain 300 cli.exe <- 100 agent.exe", Dead(store, replaced));
        Assert.Contains("its session's process had ended (noticed at 2026-11-07T12:00:00Z)", Dead(store, ended));
        var line = Dead(store, revoked);
        Assert.Contains("it was revoked at 2026-11-07T12:00:00Z", line);
        Assert.DoesNotContain("private description", line);
        Assert.Contains("it expired at 2026-11-14T12:00:00Z", Dead(store, expired));
        Assert.Contains("it expired at", Dead(store, expired));
        Assert.EndsWith($"refused agent.hello: {None}; caller chain 300 cli.exe <- 100 agent.exe", Dead(store, AgentProtocol.TokenPrefix + new string('A', 43)));
    }

    [Fact]
    public void No_log_line_and_no_hello_answer_carries_a_token_or_its_hash()
    {
        var clock = new Clock(Started);
        var store = Logged(clock);
        var first = store.Mint("sess-1", "launch-1", 100, Started, AgentProtocol.ScopeRead);
        var answers = new List<string> { System.Text.Json.JsonSerializer.Serialize(store.Accept(new FakeChannel(), store.Check(first, Inside()).Accepted!), ProtocolJson.Options) };
        var second = store.Mint("sess-1", "launch-2", 100, Started, AgentProtocol.ScopeRead);
        store.Check(first, Inside());
        store.Check(second, new ProcessAncestry([new PeerProcess(300, Started, "other.exe")], true));
        clock.Now = Started.AddDays(8);
        store.Check(second, Inside());
        store.Check(second, Inside());
        Logged(clock).Check(first, Inside());

        foreach (var secret in new[] { first, second }.SelectMany(t => new[] { t, t[AgentProtocol.TokenPrefix.Length..], Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(t))) }))
        {
            Assert.DoesNotContain(said.Concat(answers), l => l.Contains(secret, StringComparison.OrdinalIgnoreCase));
        }
        Assert.Contains(said, l => l.Contains("replaced"));
    }

    [Fact]
    public void The_reason_survives_a_restart_in_its_own_file_and_the_store_gains_no_field()
    {
        var clock = new Clock(Started);
        var token = Logged(clock).Mint("sess-1", "launch-1", 100, Started, AgentProtocol.ScopeRead);
        Logged(clock).Mint("sess-1", "launch-2", 100, Started, AgentProtocol.ScopeRead);

        Assert.Contains("replaced it", Dead(Logged(clock), token));
        Assert.DoesNotContain(token, File.ReadAllText(EndedFile));
        var saved = JsonNode.Parse(File.ReadAllText(Path.Combine(root, AgentCredentials.FileName)))!.AsObject();
        Assert.Equal(["records", "version"], saved.Select(p => p.Key).Order());
        Assert.Equal(["credential", "hash"], saved["records"]![0]!.AsObject().Select(p => p.Key).Order());
    }

    [Theory]
    [InlineData("{ not json")]
    [InlineData("""{"version":1,"ended":[null]}""")]
    [InlineData("""{"version":1,"ended":[{"hash":"short","id":"a","principal":"p","why":"expired","at":"2026-11-07T12:00:00Z"}]}""")]
    [InlineData("""{"version":1,"ended":[{"hash":"zz00000000000000000000000000000000000000000000000000000000000000","id":"a","principal":"p","why":"expired","at":"2026-11-07T12:00:00Z"}]}""")]
    [InlineData("""{"version":1,"ended":[{"hash":"0000000000000000000000000000000000000000000000000000000000000000","id":"a","principal":"p\nforged line","why":"expired","at":"2026-11-07T12:00:00Z"}]}""")]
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
        Assert.DoesNotContain("replaced it", Dead(store, tokens[0]));
        Assert.Contains("replaced it", Dead(store, tokens[1]));
        Assert.Equal(EndedCredentials.Max, JsonNode.Parse(File.ReadAllText(EndedFile))!["ended"]!.AsArray().Count);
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
        Assert.Contains("had ended", Dead(store, token));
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
