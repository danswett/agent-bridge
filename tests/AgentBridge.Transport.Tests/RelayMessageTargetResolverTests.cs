using AgentBridge.Relay;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentBridge.Transport.Tests;

public class RelayMessageTargetResolverTests
{
    const string A = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", B = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";

    internal sealed class FakeRoster(params RelayMessageTargetEntry[] entries) : IRelayMessageTargetRoster
    {
        public RelayMessageTargetEntry[] Entries = entries;
        public Action? During;
        public bool Fail;
        public Exception? Throws;
        public int Reads;
        public TaskCompletionSource<IReadOnlyList<RelayMessageTargetEntry>>? Hold;
        public CancellationToken Token;
        public Task<IReadOnlyList<RelayMessageTargetEntry>> EntriesAsync(string account, CancellationToken ct)
        {
            Reads++; During?.Invoke(); Token = ct;
            if (Hold is not null) { return Hold.Task; }
            if (Throws is not null) { throw Throws; }
            return Fail ? throw new IOException() : Task.FromResult<IReadOnlyList<RelayMessageTargetEntry>>(Entries);
        }
    }

    internal static RelayMessageTargetResolver Resolver(FakeRoster roster) =>
        new(roster, NullLogger<RelayMessageTargetResolver>.Instance);

    static Task<RelayMessageTargetResolution> Resolve(FakeRoster roster, string? host, string? session,
        string? account = null) => Resolver(roster).ResolveAsync("7", account, host, session);

    [Theory]
    [InlineData(A)]
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    [InlineData(null)]
    public async Task A_named_or_session_only_target_resolves_to_the_one_roster_host_and_session(string? host)
    {
        var roster = new FakeRoster(new("7", A, "s1"), new("7", B, "s2"), new("7", A, "s1"));
        var resolved = await Resolve(roster, host, "s1", "7");
        Assert.Equal((A, "s1", RelayMessageTargetProblem.None, null),
            (resolved.Host, resolved.Session, resolved.Problem, resolved.Code));
    }

    [Theory]
    [InlineData(B, "s1")]
    [InlineData(A, "missing")]
    [InlineData(null, "missing")]
    [InlineData(null, "S1")]
    public async Task An_unknown_target_fails_typed_and_never_reroutes_to_the_host_listing_the_session(
        string? host, string session)
    {
        var resolved = await Resolve(new FakeRoster(new RelayMessageTargetEntry("7", A, "s1")), host, session);
        Assert.Equal((null, null, RelayMessageTargetProblem.Unknown, "target-unknown"),
            (resolved.Host, resolved.Session, resolved.Problem, resolved.Code));
    }

    [Fact]
    public async Task A_session_listed_on_two_hosts_is_ambiguous_unless_the_sender_names_the_host()
    {
        var roster = new FakeRoster(new("7", A, "s1"), new("7", B, "s1"));
        var resolved = await Resolve(roster, null, "s1");
        Assert.Equal((null, RelayMessageTargetProblem.Ambiguous, "target-ambiguous"),
            (resolved.Host, resolved.Problem, resolved.Code));
        Assert.Equal(B, (await Resolve(roster, B, "s1")).Host);
    }

    [Theory]
    [InlineData("8", null)]
    [InlineData("8", A)]
    [InlineData(null, null)]
    [InlineData(null, B)]
    public async Task A_target_on_another_account_fails_typed_and_its_rows_never_resolve(string? account, string? host)
    {
        var roster = new FakeRoster(new("7", A, "s1"), new("8", B, "s2"), new("8", A, "s2"));
        var resolved = await Resolve(roster, host, account is null ? "s2" : "s1", account);
        Assert.Equal((null, null, RelayMessageTargetProblem.OtherAccount, "target-other-account"),
            (resolved.Host, resolved.Session, resolved.Problem, resolved.Code));
    }

    [Fact]
    public async Task Malformed_roster_rows_are_never_candidates()
    {
        var roster = new FakeRoster(new("7", "not-a-host", "s1"), new("7", A, ""), new("7", B, new string('s', 257)),
            new(null!, A, "s3"), new("", A, "s3"), new("x8", B, "s3"), new("08", B, "s3"));
        Assert.Equal(RelayMessageTargetProblem.Unknown, (await Resolve(roster, null, "s1")).Problem);
        Assert.Equal(RelayMessageTargetProblem.Unknown, (await Resolve(roster, B, new string('s', 256))).Problem);
        Assert.Equal(RelayMessageTargetProblem.Unknown, (await Resolve(roster, null, "s3")).Problem);
    }

    [Theory]
    [InlineData("7", "not-an-account")]
    [InlineData("7", "7\n")]
    [InlineData("7", "07")]
    [InlineData("not-an-account", null)]
    [InlineData("7\n", "7\n")]
    public async Task A_malformed_authenticated_or_requested_account_is_refused_without_reading_the_roster(
        string account, string? requested)
    {
        var roster = new FakeRoster(new RelayMessageTargetEntry(account, A, "s1"));
        var resolved = await Resolver(roster).ResolveAsync(account, requested, A, "s1");
        Assert.Equal((RelayMessageTargetProblem.BadRequest, 0), (resolved.Problem, roster.Reads));
    }

    [Fact]
    public async Task Caller_cancellation_during_a_synchronous_roster_read_propagates_rather_than_resolving()
    {
        using var caller = new CancellationTokenSource();
        var roster = new FakeRoster(new RelayMessageTargetEntry("7", A, "s1")) { During = caller.Cancel };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Resolver(roster).ResolveAsync("7", null, A, "s1", caller.Token));
        Assert.Equal(1, roster.Reads);
    }

    [Theory]
    [InlineData("not-a-host", "s1")]
    [InlineData("", "s1")]
    [InlineData(A, " ")]
    [InlineData(A, null)]
    [InlineData(null, "s1\n")]
    public async Task A_malformed_request_is_refused_without_reading_the_roster(string? host, string? session)
    {
        var roster = new FakeRoster(new RelayMessageTargetEntry("7", A, "s1"));
        var resolved = await Resolve(roster, host, session);
        Assert.Equal((null, RelayMessageTargetProblem.BadRequest, "bad-request"), (resolved.Host, resolved.Problem, resolved.Code));
        Assert.Equal(0, roster.Reads);
    }

    [Fact]
    public async Task An_unreadable_roster_is_unavailable_rather_than_a_guess_and_caller_cancellation_propagates()
    {
        var roster = new FakeRoster(new RelayMessageTargetEntry("7", A, "s1")) { Fail = true };
        var resolved = await Resolve(roster, A, "s1");
        Assert.Equal((null, RelayMessageTargetProblem.Unavailable, "unavailable"), (resolved.Host, resolved.Problem, resolved.Code));
        roster.Fail = false; roster.Entries = null!;
        Assert.Equal(RelayMessageTargetProblem.Unavailable, (await Resolve(roster, A, "s1")).Problem);
        roster.Throws = new System.Text.Json.JsonException();
        Assert.Equal(RelayMessageTargetProblem.Unavailable, (await Resolve(roster, A, "s1")).Problem);
        using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Resolver(new FakeRoster(new RelayMessageTargetEntry("7", A, "s1"))).ResolveAsync("7", null, A, "s1", cancelled.Token));
    }

    [Fact]
    public async Task A_roster_read_still_pending_at_the_deadline_is_unavailable_and_its_token_is_cancelled()
    {
        var time = new FakeTimeProvider(DateTimeOffset.UnixEpoch);
        var roster = new FakeRoster(new RelayMessageTargetEntry("7", A, "s1")) { Hold = new() };
        var resolving = new RelayMessageTargetResolver(roster, NullLogger<RelayMessageTargetResolver>.Instance, time)
            .ResolveAsync("7", null, A, "s1");
        time.Advance(TimeSpan.FromSeconds(5) - TimeSpan.FromTicks(1));
        Assert.False(resolving.IsCompleted || roster.Token.IsCancellationRequested);
        time.Advance(TimeSpan.FromTicks(1));
        Assert.True(roster.Token.IsCancellationRequested);
        Assert.Equal(RelayMessageTargetProblem.Unavailable, (await resolving).Problem);
    }
}
