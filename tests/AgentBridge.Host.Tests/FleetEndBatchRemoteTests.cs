using System.Collections.Immutable;
using AgentBridge.Host;
using AgentBridge.Host.Lite;
using Xunit;
using Batch = AgentBridge.Host.FleetEndBatchRemote;

public sealed class FleetEndBatchRemoteTests
{
    static readonly string A = new('a', 32), B = new('b', 32);
    static string Session(int n) => n.ToString("x16");
    static Batch.Target Target(int n, string machine) => new(Session(n), machine);
    static Batch.SessionResult Ended(string session) => new(session, Batch.State.Ended);
    static Batch.Reply Reply(Batch.Request request) =>
        new(request.Id, request.Machine, [.. request.Sessions.Select(Ended).Reverse()]);

    [Fact]
    public async Task Interleaved_targets_send_once_per_machine_and_merge_in_request_order()
    {
        var calls = new List<Batch.Request>();
        var id = Guid.NewGuid();
        var result = await Batch.RunAsync(id, [Target(1, A), Target(2, B), Target(3, A)], (request, _) =>
        {
            calls.Add(request);
            return Task.FromResult(Reply(request));
        });
        Assert.Equal(2, calls.Count);
        Assert.All(calls, r => Assert.Equal(id, r.Id));
        Assert.Equal(new[] { Session(1), Session(3) }, calls.Single(r => r.Machine == A).Sessions);
        Assert.Equal(new[] { Session(2) }, calls.Single(r => r.Machine == B).Sessions);
        Assert.Equal(new[] { Session(1), Session(2), Session(3) }, result.Sessions.Select(r => r.Session));
        Assert.All(result.Sessions, r => Assert.Equal(Batch.State.Ended, r.Outcome));
        Assert.Equal(new[] { A, B }, result.Machines.Select(r => r.Machine));
    }

    [Fact]
    public async Task Each_receiver_gates_its_own_sessions_and_retries_keep_the_same_request_binding()
    {
        var recorded = new Dictionary<(string, Guid), Batch.Reply>();
        var effects = 0;
        var calls = 0;
        Task<Batch.Reply> Receive(Batch.Request request, CancellationToken _)
        {
            calls++;
            if (recorded.TryGetValue((request.Machine, request.Id), out var old)) { return Task.FromResult(old); }
            var rows = request.Sessions.Select(s => s == Session(2)
                ? new Batch.SessionResult(s, Batch.State.Refused, "still-running")
                : s == Session(3) ? new(s, Batch.State.Refused, "scope")
                : s == Session(4) ? new(s, Batch.State.AlreadyEnded)
                : Ended(s)).ToImmutableArray();
            effects += rows.Count(r => r.Outcome == Batch.State.Ended);
            var reply = new Batch.Reply(request.Id, request.Machine, rows);
            recorded.Add((request.Machine, request.Id), reply);
            return Task.FromResult(reply);
        }
        var id = Guid.NewGuid();
        Batch.Target[] targets = [Target(1, A), Target(2, B), Target(3, A), Target(4, B)];
        var first = await Batch.RunAsync(id, targets, Receive);
        var again = await Batch.RunAsync(id, targets, Receive);
        Assert.Equal<Batch.SessionResult>(first.Sessions, again.Sessions);
        Assert.Equal(new[] { Batch.State.Ended, Batch.State.Refused, Batch.State.Refused, Batch.State.AlreadyEnded },
            first.Sessions.Select(r => r.Outcome));
        Assert.Equal(new[] { "still-running", "scope" }, first.Sessions.Where(r => r.Outcome == Batch.State.Refused).Select(r => r.Reason));
        Assert.Equal(1, effects);
        Assert.Equal(4, calls);
    }

    [Theory]
    [InlineData("offline", "target-offline", true)]
    [InlineData("untrusted", "peer-not-trusted", true)]
    [InlineData("lost", "unavailable", false)]
    [InlineData("timeout", "unavailable", false)]
    [InlineData("cancelled", "unavailable", false)]
    [InlineData("invalid-operation", "unavailable", false)]
    [InlineData("unauthorized", "unavailable", false)]
    [InlineData("invalid-data", "unavailable", false)]
    [InlineData("http", "unavailable", false)]
    [InlineData("socket", "unavailable", false)]
    [InlineData("websocket", "unavailable", false)]
    public async Task A_failed_machine_affects_only_its_sessions_and_never_retries(string failure, string reason, bool refused)
    {
        var outcome = refused ? Batch.State.Refused : Batch.State.Unproved;
        var sends = 0;
        var result = await Batch.RunAsync(Guid.NewGuid(), [Target(1, A), Target(2, B), Target(3, A)], (request, _) =>
        {
            sends++;
            if (request.Machine == B) { return Task.FromResult(Reply(request)); }
            throw failure switch
            {
                "offline" => new LitePeerOfflineException("private transport detail"),
                "untrusted" => new LitePeerNotTrustedException("private transport detail"),
                "timeout" => new TimeoutException("private transport detail"),
                "cancelled" => new OperationCanceledException("private transport detail"),
                "invalid-operation" => new InvalidOperationException("private transport detail"),
                "unauthorized" => new UnauthorizedAccessException("private transport detail"),
                "invalid-data" => new InvalidDataException("private transport detail"),
                "http" => new HttpRequestException("private transport detail"),
                "socket" => new System.Net.Sockets.SocketException((int)System.Net.Sockets.SocketError.ConnectionReset),
                "websocket" => new System.Net.WebSockets.WebSocketException("private transport detail"),
                _ => new IOException("private transport detail")
            };
        });
        Assert.Equal(2, sends);
        Assert.Equal(new[] { outcome, Batch.State.Ended, outcome }, result.Sessions.Select(r => r.Outcome));
        Assert.Equal(reason, result.Machines[0].Reason);
        Assert.All(result.Machines[0].Sessions, r => Assert.Equal(outcome == Batch.State.Refused ? reason : null, r.Reason));
        Assert.Null(result.Machines[1].Reason);
    }

    [Fact]
    public async Task A_waiting_receiver_does_not_block_dispatch_to_another_machine()
    {
        var waiting = new TaskCompletionSource<Batch.Reply>(TaskCreationOptions.RunContinuationsAsynchronously);
        Batch.Request? first = null;
        var secondSent = false;
        Batch.Target[] targets = [Target(1, A), Target(2, B)];
        var result = Batch.RunAsync(Guid.NewGuid(), targets, (request, _) =>
        {
            if (request.Machine == A) { first = request; return waiting.Task; }
            secondSent = true;
            return Task.FromResult(Reply(request));
        });
        try
        {
            Assert.True(secondSent);
            Assert.False(result.IsCompleted);
            targets[0] = Target(9, B);
        }
        finally { waiting.SetResult(Reply(Assert.IsType<Batch.Request>(first))); }
        var completed = await result;
        Assert.Equal(new[] { Session(1), Session(2) }, completed.Sessions.Select(r => r.Session));
        Assert.All(completed.Sessions, r => Assert.Equal(Batch.State.Ended, r.Outcome));
    }

    [Fact]
    public async Task The_full_bounded_batch_is_sent_and_an_explicit_unproved_result_is_preserved()
    {
        var sends = 0;
        var targets = Enumerable.Range(1, 200).Select(n => Target(n, n % 2 == 0 ? A : B)).ToArray();
        var result = await Batch.RunAsync(Guid.NewGuid(), targets, (request, _) =>
        {
            sends++;
            Assert.Equal(100, request.Sessions.Length);
            return Task.FromResult(new Batch.Reply(request.Id, request.Machine,
                [.. request.Sessions.Select(s => s == Session(1) ? new(s, Batch.State.Unproved) : Ended(s))]));
        });
        Assert.Equal(2, sends);
        Assert.Equal(200, result.Sessions.Length);
        Assert.Equal(Batch.State.Unproved, result.Sessions[0].Outcome);
        Assert.Equal(targets.Select(t => t.Session), result.Sessions.Select(r => r.Session));
    }

    [Theory]
    [InlineData("request")]
    [InlineData("machine")]
    [InlineData("missing")]
    [InlineData("extra")]
    [InlineData("duplicate")]
    [InlineData("unknown-state")]
    [InlineData("unknown-reason")]
    [InlineData("reason-on-ended")]
    [InlineData("no-refusal-reason")]
    public async Task An_unbound_or_malformed_receipt_is_unproved_for_that_machine_only(string defect)
    {
        var result = await Batch.RunAsync(Guid.NewGuid(), [Target(1, A), Target(2, B), Target(3, A)], (request, _) =>
        {
            var reply = Reply(request);
            if (request.Machine == B) { return Task.FromResult(reply); }
            reply = defect switch
            {
                "request" => reply with { Id = Guid.NewGuid() },
                "machine" => reply with { Machine = B },
                "missing" => reply with { Sessions = [Ended(Session(1))] },
                "extra" => reply with { Sessions = [.. reply.Sessions, Ended(Session(9))] },
                "duplicate" => reply with { Sessions = [Ended(Session(1)), Ended(Session(1))] },
                "unknown-state" => reply with { Sessions = [new(Session(1), (Batch.State)999), Ended(Session(3))] },
                "unknown-reason" => reply with { Sessions = [new(Session(1), Batch.State.Refused, "private peer text"), Ended(Session(3))] },
                "reason-on-ended" => reply with { Sessions = [new(Session(1), Batch.State.Ended, "policy"), Ended(Session(3))] },
                _ => reply with { Sessions = [new(Session(1), Batch.State.Refused), Ended(Session(3))] }
            };
            return Task.FromResult(reply);
        });
        Assert.Equal(new[] { Batch.State.Unproved, Batch.State.Ended, Batch.State.Unproved }, result.Sessions.Select(r => r.Outcome));
        Assert.Equal("bad-argument", result.Machines[0].Reason);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Noncanonical_machine_casing_is_rejected_before_any_dispatch(bool allUpper)
    {
        var machine = allUpper ? A.ToUpperInvariant() : "A" + A[1..];
        await Assert.ThrowsAsync<FleetLaunchDenied>(() => Batch.RunAsync(Guid.NewGuid(), [Target(1, A), Target(2, machine)],
            (_, _) => throw new Xunit.Sdk.XunitException("must not send")));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(201)]
    public async Task Invalid_batches_are_rejected_before_any_machine_is_contacted(int count)
    {
        var targets = Enumerable.Range(1, count).Select(n => Target(n, A)).ToArray();
        await Assert.ThrowsAsync<FleetLaunchDenied>(() => Batch.RunAsync(Guid.NewGuid(), targets,
            (_, _) => throw new Xunit.Sdk.XunitException("must not send")));
    }

    [Fact]
    public async Task Duplicate_or_invalid_identity_and_pre_cancelled_calls_send_nothing()
    {
        foreach (Batch.Target[] targets in new Batch.Target[][] {
            [Target(1, A), Target(1, B)], [new("not-a-session", A)], [new(Session(1), "not-a-device")] })
        {
            await Assert.ThrowsAsync<FleetLaunchDenied>(() => Batch.RunAsync(Guid.NewGuid(), targets,
                (_, _) => throw new Xunit.Sdk.XunitException("must not send")));
        }
        await Assert.ThrowsAsync<FleetLaunchDenied>(() => Batch.RunAsync(Guid.Empty, [Target(1, A)],
            (_, _) => throw new Xunit.Sdk.XunitException("must not send")));
        await Assert.ThrowsAsync<OperationCanceledException>(() => Batch.RunAsync(Guid.NewGuid(), [Target(1, A)],
            (_, _) => throw new Xunit.Sdk.XunitException("must not send"), new CancellationToken(true)));
    }
}
