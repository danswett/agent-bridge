using System.Text.Json;
using AgentBridge.Host;
using AgentBridge.Local;
using AgentBridge.Protocol;
using AgentBridge.Transport;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentBridge.Host.Tests;

[Trait("Category", "Network")]
public sealed class SessionQueueReadTests
{
    const string Session = "88888888-8888-4888-8888-888888888888";
    static readonly DateTimeOffset QueuedAt = DateTimeOffset.Parse("2026-12-01T08:00:00Z");

    [Fact]
    public async Task The_app_reads_journal_messages_and_passes_the_opaque_cursor()
    {
        var journal = new Journal();
        await ThroughPipe(async channel =>
        {
            var result = await channel.CallAsync<SessionQueuePage>("session.queue", new { id = Session, cursor = "next-page" });
            Assert.Equal(Session, result.Session);
            Assert.Equal(2, result.TotalCount);
            Assert.Equal("following-page", result.NextCursor);
            var message = Assert.Single(result.Messages);
            Assert.Equal("message-1", message.Id);
            Assert.Equal(new QueueSender("session", "Lead", "fixture-node"), message.Sender);
            Assert.Equal(QueuedAt, message.QueuedAt);
            Assert.Equal("fyi", message.Priority);
            Assert.Equal("First line\r\nFull text", message.Text);
            Assert.Equal(("First line", 21), (message.Preview, message.SizeBytes));
        }, journal);
        Assert.Equal(Session, journal.Last?.Session);
        Assert.Equal("next-page", journal.Last?.Cursor);
    }

    [Theory]
    [InlineData(CallerKind.Agent)]
    [InlineData(CallerKind.Other)]
    [InlineData(CallerKind.HostCli)]
    public async Task Non_app_callers_cannot_read_message_bodies(CallerKind kind)
    {
        var journal = new Journal();
        await ThroughPipe(async channel =>
        {
            var error = await Assert.ThrowsAsync<HostErrorException>(() => channel.CallAsync("session.queue", new { id = Session }));
            Assert.Contains("only the local app", error.Message);
        }, journal, kind);
        Assert.Null(journal.Last);
    }

    [Fact]
    public async Task An_app_classification_does_not_admit_a_non_local_channel()
    {
        var journal = new Journal();
        var handler = LocalApi.Handler(null!, null!, new Callers(CallerKind.App), queueJournal: journal);
        await Assert.ThrowsAsync<InvalidOperationException>(() => handler(null!, "session.queue",
            JsonSerializer.SerializeToElement(new { id = Session })));
        Assert.Null(journal.Last);
    }

    [Theory]
    [InlineData(false, "live")]
    [InlineData(false, "expired")]
    [InlineData(false, "revoked")]
    [InlineData(true, "live")]
    [InlineData(true, "expired")]
    [InlineData(true, "revoked")]
    public async Task Credentialed_app_channels_never_read_the_journal(bool script, string state)
    {
        var journal = new Journal();
        var clock = new FakeTimeProvider(QueuedAt);
        await ThroughPipe(async channel =>
        {
            var error = await Assert.ThrowsAsync<HostErrorException>(() => channel.CallAsync("session.queue", new { id = Session }));
            Assert.Contains("refused", error.Message);
        }, journal, credentialSetup: (credentials, channel) =>
        {
            AgentCredential credential;
            if (script) { credential = credentials.MintScript("queue", TimeSpan.FromHours(1)).Credential; }
            else
            {
                var token = credentials.Mint(Session, "launch", 100, QueuedAt, AgentProtocol.ScopeRead, lifetime: TimeSpan.FromHours(1));
                credential = Assert.IsType<AgentCredential>(credentials.Check(token,
                    new ProcessAncestry([new PeerProcess(100, QueuedAt, "agent.exe")], true)).Accepted);
            }
            credentials.Accept(channel, credential);
            Assert.NotNull(credentials.Of(channel));
            if (state == "expired") { clock.Advance(TimeSpan.FromHours(2)); }
            if (state == "revoked")
            {
                Assert.True(script ? credentials.RevokeScript("queue") : credentials.Revoke(Session, "fixture revocation"));
            }
            Assert.Equal(state == "live", credentials.Of(channel) is not null);
        }, time: clock);
        Assert.Null(journal.Last);
    }

    [Fact]
    public async Task An_unwired_journal_is_unavailable_not_an_empty_queue()
    {
        await ThroughPipe(async channel =>
        {
            var error = await Assert.ThrowsAsync<HostErrorException>(() => channel.CallAsync("session.queue", new { id = Session }));
            Assert.Contains("durable queue journal is unavailable", error.Message);
        }, null);
    }

    [Fact]
    public async Task A_journal_failure_is_not_reported_as_an_empty_queue()
    {
        await ThroughPipe(async channel =>
            await Assert.ThrowsAsync<HostErrorException>(() => channel.CallAsync("session.queue", new { id = Session })),
            new FailedJournal());
    }

    [Fact]
    public async Task An_empty_durable_queue_is_a_successful_empty_page()
    {
        await ThroughPipe(async channel =>
        {
            var result = await channel.CallAsync<SessionQueuePage>("session.queue", new { id = Session });
            Assert.Empty(result.Messages);
            Assert.Equal(0, result.TotalCount);
            Assert.Null(result.NextCursor);
        }, new Journal { Page = new(Session, 0, []) });
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task An_initial_page_cannot_hide_pending_messages_without_a_cursor(int returned)
    {
        var journal = new Journal();
        await ThroughPipe(async channel =>
        {
            var error = await Assert.ThrowsAsync<HostErrorException>(() => channel.CallAsync("session.queue", new { id = Session }));
            Assert.Contains("invalid durable queue page", error.Message);
        }, new Journal { Page = new(Session, returned + 1, journal.Page.Messages.Take(returned).ToArray()) });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Session_keys_preserve_case_and_reject_a_different_case_page(bool wrongCase)
    {
        const string upper = "ABCDEFAB-1234-4567-89AB-ABCDEFABCDEF";
        var journal = new Journal { Page = new(upper, 0, []) };
        if (wrongCase) { journal = new Journal { Page = journal.Page with { Session = upper.ToLowerInvariant() } }; }
        await ThroughPipe(async channel =>
        {
            if (wrongCase)
            {
                var error = await Assert.ThrowsAsync<HostErrorException>(() => channel.CallAsync("session.queue", new { id = upper }));
                Assert.Contains("invalid durable queue page", error.Message);
            }
            else
            {
                var result = await channel.CallAsync<SessionQueuePage>("session.queue", new { id = upper });
                Assert.Equal(upper, result.Session);
            }
        }, journal);
        Assert.Equal(upper, journal.Last?.Session);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"id\":\"not-a-session\"}")]
    [InlineData("{\"id\":\"88888888-8888-4888-8888-888888888888\",\"cursor\":3}")]
    [InlineData("{\"id\":\"88888888-8888-4888-8888-888888888888\",\"discard\":true}")]
    [InlineData("{\"id\":\"88888888-8888-4888-8888-888888888888\",\"id\":\"88888888-8888-4888-8888-888888888888\"}")]
    public async Task Invalid_requests_never_reach_the_journal(string json)
    {
        var journal = new Journal();
        await ThroughPipe(async channel =>
            await Assert.ThrowsAsync<HostErrorException>(() => channel.CallAsync("session.queue", JsonDocument.Parse(json).RootElement)),
            journal);
        Assert.Null(journal.Last);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Wrong_session_or_oversized_pages_are_refused(bool wrongSession)
    {
        var journal = new Journal
        {
            Page = new(wrongSession ? Guid.NewGuid().ToString() : Session, 1,
                [new("message-1", new("person"), QueuedAt, "normal",
                    wrongSession ? "private" : new string('x', ProtocolJson.MaxMessageBytes + 1))])
        };
        await ThroughPipe(async channel =>
            await Assert.ThrowsAsync<HostErrorException>(() => channel.CallAsync("session.queue", new { id = Session })),
            journal);
    }

    static async Task ThroughPipe(Func<LocalChannel, Task> action, IQueuedMessageJournal? journal, CallerKind kind = CallerKind.App,
        Action<AgentCredentials, IProtocolChannel>? credentialSetup = null, TimeProvider? time = null)
    {
        var folder = Path.Combine(Path.GetTempPath(), "abq-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(folder);
        try
        {
            var credentials = credentialSetup is null ? null : new AgentCredentials(folder, "fixture", time);
            var handler = LocalApi.Handler(null!, null!, new Callers(kind), credentials: credentials, queueJournal: journal);
            await using var server = LocalServer.Start(LocalEndpoint.For(folder), (channel, op, data) =>
            {
                credentialSetup?.Invoke(credentials!, channel);
                return handler(channel, op, data);
            });
            await using var channel = await LocalClient.ConnectAsync(LocalEndpoint.For(folder), TimeSpan.FromSeconds(10));
            await action(channel);
        }
        finally { Directory.Delete(folder, true); }
    }

    sealed class Callers(CallerKind kind) : ICallerGuard
    {
        public Caller Classify(IProtocolChannel channel, bool fresh = false)
        {
            Assert.True(fresh);
            return new(kind, "fixture");
        }
    }

    sealed class Journal : IQueuedMessageJournal
    {
        public (string Session, string? Cursor)? Last { get; private set; }
        public SessionQueuePage Page { get; init; } = new(Session, 2,
            [new("message-1", new("session", "Lead", "fixture-node"), QueuedAt, "fyi", "First line\r\nFull text")],
            "following-page");
        public Task<SessionQueuePage> ReadAsync(string session, string? cursor, CancellationToken ct)
        {
            Last = (session, cursor);
            return Task.FromResult(Page);
        }
    }

    sealed class FailedJournal : IQueuedMessageJournal
    {
        public Task<SessionQueuePage> ReadAsync(string session, string? cursor, CancellationToken ct) =>
            throw new InvalidDataException("fixture journal unavailable");
    }
}
