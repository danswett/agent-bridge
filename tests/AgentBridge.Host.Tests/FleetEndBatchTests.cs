using System.Text.Json;
using AgentBridge.Host;
using AgentBridge.Host.Core;
using AgentBridge.Protocol;
using AgentBridge.Transport;
using Xunit;
using FleetEndBatch = AgentBridge.Host.FleetEndBatch;
using FleetEndBatchRequest = AgentBridge.Host.FleetEndBatchRequest;

public sealed class FleetEndBatchTests : IDisposable
{
    readonly Fixture fixture = new();
    readonly List<FleetStopInput> calls = [];
    readonly AgentCredential caller = new("credential-id", Guid.NewGuid().ToString("D"), "launch", 100,
        DateTimeOffset.UtcNow, AgentProtocol.ScopeReadReplyLaunch, 0, [], DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddDays(1));
    readonly string[] ids = Enumerable.Range(0, 5).Select(_ => Guid.NewGuid().ToString("D")).ToArray();
    string? denied;
    long generation = 1;
    bool chief;
    string Folder => Path.Combine(fixture.Root, "default");
    static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    FleetEndBatchRequest Request(Guid? request = null) => new(request ?? Guid.NewGuid(), Guid.NewGuid(), ids);
    FleetEndBatch Open(Func<FleetStopInput, Task<FleetStopReceipt>>? end = null, AgentAuditLog? audit = null, Action<string, Task>? leaseAttempted = null) =>
        new(Folder, audit ?? new(Folder), (_, input) =>
        {
            lock (calls) { calls.Add(input); }
            return end?.Invoke(input) ?? Task.FromResult(new FleetStopReceipt(input.Request, input.Grant, 1, "ended", null));
        }, (_, _) => (denied, generation, chief), _ => "agent:fixture/caller") { LeaseAttempted = leaseAttempted };
    public FleetEndBatchTests() => Directory.CreateDirectory(Folder);
    public void Dispose() => fixture.Dispose();

    // #10511 (r5081108003): a batch admitted for the Chief ends each item only as the Chief's, so a role withdrawn while an item waits
    // for its lease refuses that item (chief-override) instead of letting it run under the caller's ordinary standing.
    [Fact]
    public async Task Every_item_of_a_batch_admitted_for_the_chief_goes_as_the_chiefs()
    {
        chief = true;
        await Open().HandleAsync(caller, new(Guid.NewGuid(), Guid.Empty, ids));
        Assert.Equal(ids.Length, calls.Count);
        Assert.All(calls, input => Assert.True(input.ChiefOverride));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_blocked_stop_does_not_hold_independent_items_or_another_batch(bool synchronousPreparation)
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = Open(async input =>
        {
            if (input.Session == ids[0])
            {
                if (synchronousPreparation) { release.Task.GetAwaiter().GetResult(); }
                else { await release.Task; }
            }
            return new(input.Request, input.Grant, 1, "ended", null);
        });
        var first = Task.Run(() => handler.HandleAsync(caller, Request() with { Sessions = ids[..2] }));
        Task<FleetEndBatchReceipt>? other = null;
        try
        {
            await HostWait.UntilAsync(() => { lock (calls) { return calls.Count == 2; } }, "independent preparation");
            Assert.False(first.IsCompleted);
            other = handler.HandleAsync(caller, Request() with { Sessions = [ids[2]] });
            Assert.Equal("ended", (await other.WaitAsync(TimeSpan.FromSeconds(15))).Results.Single().Outcome);
        }
        finally
        {
            release.TrySetResult();
            await first;
            if (other is not null) { await other; }
        }
    }

    [Fact]
    public async Task Independent_batches_share_eight_execution_slots_without_refusing_excess_items()
    {
        var (release, allAttempted) = (Signal(), Signal());
        var targets = Enumerable.Range(0, 20).Select(_ => Guid.NewGuid().ToString("D")).ToArray();
        var attempts = new List<Task>();
        void Attempted(string domain, Task task)
        {
            if (domain != "dispatch") { return; }
            lock (attempts) { attempts.Add(task); if (attempts.Count == targets.Length) { allAttempted.TrySetResult(); } }
        }
        async Task<FleetStopReceipt> Stop(FleetStopInput input)
        {
            await release.Task;
            return new(input.Request, input.Grant, 1, "ended", null);
        }
        var first = Open(Stop, leaseAttempted: Attempted).HandleAsync(caller, Request() with { Sessions = targets[..10] });
        var second = Open(Stop, leaseAttempted: Attempted).HandleAsync(caller, Request() with { Sessions = targets[10..] });
        try
        {
            await allAttempted.Task.WaitAsync(TimeSpan.FromSeconds(15));
            Assert.Equal((8, 12), (attempts.Count(task => task.IsCompletedSuccessfully), attempts.Count(task => !task.IsCompleted)));
        }
        finally { release.TrySetResult(); await Task.WhenAll(first, second); }
        Assert.Equal(20, calls.Count);
        Assert.All((await first).Results.Concat((await second).Results), row => Assert.Equal("ended", row.Outcome));
    }

    [Fact]
    public async Task An_inflight_replay_reports_committed_results_without_waiting_or_redispatching()
    {
        var request = Request() with { Sessions = ids[..2] };
        var (release, entered) = (Signal(), Signal());
        var first = Open(async input =>
        {
            if (input.Session == ids[0]) { entered.TrySetResult(); await release.Task; }
            return new(input.Request, input.Grant, 1, "ended", null);
        }).HandleAsync(caller, request);
        Task<FleetEndBatchReceipt>? replay = null;
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(15));
            await HostWait.UntilAsync(() => GateAuditProjection.Load(Folder).Rows.Any(row => row.Target == ids[1]), "committed independent result");
            replay = Open().HandleAsync(caller, request);
            var receipt = await replay.WaitAsync(TimeSpan.FromSeconds(15));
            Assert.Null(receipt.Reason);
            Assert.Equal(["unproved", "ended"], receipt.Results.Select(row => row.Outcome));
            Assert.Equal(2, calls.Count);
        }
        finally { release.TrySetResult(); await first; if (replay is not null) { await replay; } }
        Assert.Equal((await first).Results, (await Open().HandleAsync(caller, request)).Results);
        Assert.Equal(2, calls.Count);
    }

    [Fact]
    public async Task A_mixed_batch_keeps_order_and_each_refusal_or_uncertainty_does_not_stop_its_followers()
    {
        var request = Request();
        var result = await Open(input => Task.FromResult(new FleetStopReceipt(input.Request, input.Grant, 1,
            input.Session == ids[0] || input.Session == ids[4] ? "ended" : input.Session == ids[3] ? "unconfirmed" : "refused",
            input.Session == ids[1] ? "person-required" : input.Session == ids[2] ? "scope" : input.Session == ids[3] ? "still-running" : null)))
            .HandleAsync(caller, request);
        Assert.Null(result.Reason);
        Assert.Equal(ids, result.Results.Select(r => r.Session));
        Assert.Equal(["ended", "refused", "refused", "unproved", "ended"], result.Results.Select(r => r.Outcome));
        Assert.Equal([null, "person-required", "scope", "still-running", null], result.Results.Select(r => r.Reason));
        Assert.Equal(5, calls.Select(c => c.Request).Distinct().Count());
    }

    [Fact]
    public async Task A_restart_replays_even_refused_results_without_the_single_end_gate_but_only_while_standing()
    {
        var request = Request();
        var first = await Open(input => Task.FromResult(new FleetStopReceipt(input.Request, input.Grant, 1, "refused", "scope")))
            .HandleAsync(caller, request);
        Assert.Equal(first.Results, (await Open().HandleAsync(caller, request)).Results);
        denied = "grant-revoked";
        Assert.Equal("grant-revoked", (await Open().HandleAsync(caller, request)).Reason);
        Assert.Equal("grant-revoked", (await Open().HandleAsync(caller, Request())).Reason);
        Assert.Single(GateAuditProjection.Load(Folder).Rows, r => r.Outcome == "reserved");
        Assert.Equal(ids.Length, calls.Count);
    }

    [Theory]
    [InlineData("sessions")]
    [InlineData("order")]
    [InlineData("grant")]
    [InlineData("target")]
    [InlineData("caller")]
    [InlineData("generation")]
    public async Task A_request_id_cannot_be_reused_for_a_changed_payload_or_principal(string change)
    {
        var request = Request();
        await Open().HandleAsync(caller, request);
        var next = change switch
        {
            "sessions" => request with { Sessions = [ids[0]] },
            "order" => request with { Sessions = ids.Reverse().ToArray() },
            "grant" => request with { Grant = Guid.NewGuid() },
            "target" => request with { Target = "another-receiver" },
            _ => request
        };
        generation = change == "generation" ? 2 : 1;
        var result = await Open().HandleAsync(change == "caller" ? caller with { Id = "another-credential" } : caller, next);
        Assert.Equal("duplicate-id", result.Reason);
        Assert.Empty(result.Results);
        Assert.Equal(ids.Length, calls.Count);
    }

    [Fact]
    public async Task A_lost_result_stays_unproved_on_replay_and_never_dispatches_again()
    {
        var request = Request();
        var audit = new AgentAuditLog(Folder);
        var failed = new AgentAuditLog(Folder) { OpenAppendStream = (path, options) => calls.Count > 0 ? throw new IOException("fixture result write") : new(path, options) };
        var slots = await Task.WhenAll(Enumerable.Range(0, 7).Select(_ => FleetEndGates.EnterAsync(Folder, "end-batch-dispatch", permits: 8)));
        FleetEndBatchReceipt first;
        try { first = await Open(audit: failed).HandleAsync(caller, request); }
        finally { foreach (var slot in slots) { slot.Dispose(); } }
        Assert.Equal(ids.Select(_ => "unproved"), first.Results.Select(r => r.Outcome));
        var replay = await Open(audit: audit).HandleAsync(caller, request);
        Assert.Equal(ids.Select(_ => "unproved"), replay.Results.Select(r => r.Outcome));
        Assert.Single(calls);
    }

    [Fact]
    public async Task A_result_lock_failure_after_a_stop_is_not_a_whole_batch_refusal()
    {
        var request = Request();
        FileStream? held = null;
        var slots = await Task.WhenAll(Enumerable.Range(0, 7).Select(_ => FleetEndGates.EnterAsync(Folder, "end-batch-dispatch", permits: 8)));
        FleetEndBatchReceipt result;
        try
        {
            result = await Open(input =>
            {
                held = AgentAuditLog.Lock(Path.Combine(Folder, "fleet-end-batch"));
                return Task.FromResult(new FleetStopReceipt(input.Request, input.Grant, 1, "ended", null));
            }).HandleAsync(caller, request);
        }
        finally { held?.Dispose(); foreach (var slot in slots) { slot.Dispose(); } }
        Assert.Null(result.Reason);
        Assert.All(result.Results, row => Assert.Equal("unproved", row.Outcome));
        Assert.Equal(result.Results, (await Open().HandleAsync(caller, request)).Results);
        Assert.Single(calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_result_commit_failure_cancels_pending_dispatch_before_logging_releases_a_waiter(bool appendFailure)
    {
        var request = Request() with { Sessions = ids[..2] };
        var pending = await FleetEndGates.SessionAsync(Folder, ids[1]);
        var (logged, releaseLog, releaseStop, waiterQueued) = (Signal(), Signal(), Signal(), Signal());
        FileStream? held = null;
        var audit = new AgentAuditLog(Folder, log: line =>
        {
            if (!line.Contains(appendFailure ? "append open attempt" : "result commit unavailable", StringComparison.Ordinal)) { return; }
            logged.TrySetResult();
            releaseLog.Task.GetAwaiter().GetResult();
        }) { OpenAppendStream = (path, options) => appendFailure && calls.Count > 0
            ? throw new IOException("fixture result write") : new(path, options) };
        var batch = Open(async input =>
        {
            if (input.Session == ids[0])
            {
                await waiterQueued.Task;
                if (!appendFailure) { held = AgentAuditLog.Lock(Path.Combine(Folder, "fleet-end-batch")); }
            }
            else { await releaseStop.Task; }
            return new(input.Request, input.Grant, 1, "ended", null);
        }, audit, (domain, task) => { if (domain == "session" && !task.IsCompleted) { waiterQueued.TrySetResult(); } }).HandleAsync(caller, request);
        Task<IDisposable>? reacquire = null;
        try
        {
            await logged.Task.WaitAsync(TimeSpan.FromSeconds(15));
            pending.Dispose();
            reacquire = FleetEndGates.SessionAsync(Folder, ids[1]);
            using var lease = await reacquire.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Single(calls);
        }
        finally
        {
            held?.Dispose();
            pending.Dispose();
            releaseLog.TrySetResult();
            releaseStop.TrySetResult();
            waiterQueued.TrySetResult();
            await batch.WaitAsync(TimeSpan.FromSeconds(15));
            if (reacquire is not null) { (await reacquire).Dispose(); }
        }
        Assert.All((await batch).Results, row => Assert.Equal("unproved", row.Outcome));
    }

    [Fact]
    public async Task A_failed_commit_releases_pending_lease_waiters_without_dispatching_them()
    {
        var request = Request() with { Sessions = ids[..2] };
        var held = await FleetEndGates.SessionAsync(Folder, ids[1]);
        var failed = new AgentAuditLog(Folder) { OpenAppendStream = (path, options) =>
            calls.Count > 0 ? throw new IOException("fixture result write") : new(path, options) };
        var batch = Open(audit: failed).HandleAsync(caller, request);
        try
        {
            var result = await batch.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.All(result.Results, row => Assert.Equal("unproved", row.Outcome));
            Assert.Single(calls);
        }
        finally { held.Dispose(); await batch.WaitAsync(TimeSpan.FromSeconds(10)); }
        using var reacquired = await FleetEndGates.SessionAsync(Folder, ids[1]).WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task A_failed_intent_or_incomplete_journal_dispatches_nothing()
    {
        var request = Request();
        Assert.Equal("audit-unavailable", (await Open(audit: new(Folder, maxBytes: 0)).HandleAsync(caller, request)).Reason);
        Assert.Empty(calls);
        await Open().HandleAsync(caller, request);
        var file = Directory.GetFiles(Path.Combine(Folder, AgentAuditLog.FolderName), "agents-*.jsonl").Single();
        File.AppendAllText(file, "{");
        Assert.Equal("audit-unavailable", (await Open().HandleAsync(caller, Request())).Reason);
        Assert.Equal("audit-unavailable", (await Open().HandleAsync(caller, request)).Reason);
        Assert.Equal(ids.Length, calls.Count);
    }

    [Fact]
    public async Task Concurrent_receivers_share_one_durable_request_binding()
    {
        var request = Request();
        var results = await Task.WhenAll(Task.Run(() => Open().HandleAsync(caller, request)),
            Task.Run(() => Open().HandleAsync(caller, request)));
        Assert.All(results, r => Assert.Null(r.Reason));
        Assert.All(results, r => Assert.Equal(ids, r.Results.Select(row => row.Session)));
        Assert.All((await Open().HandleAsync(caller, request)).Results, row => Assert.Equal("ended", row.Outcome));
        Assert.Equal(ids.Length, calls.Count);
    }

    [Fact]
    public async Task An_exclusively_held_batch_lock_refuses_without_dispatch()
    {
        using var held = AgentAuditLog.Lock(Path.Combine(Folder, "fleet-end-batch"));
        Assert.Equal("audit-unavailable", (await Open().HandleAsync(caller, Request())).Reason);
        Assert.Empty(calls);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(201)]
    public async Task An_invalid_batch_never_reaches_the_single_end_gate(int count)
    {
        var request = Request() with { Sessions = Enumerable.Range(0, count).Select(_ => Guid.NewGuid().ToString("D")).ToArray() };
        Assert.Equal("bad-argument", (await Open().HandleAsync(caller, request)).Reason);
        Assert.Empty(calls);
    }

    [Fact]
    public async Task The_maximum_batch_returns_one_result_for_all_200_distinct_targets()
    {
        var targets = Enumerable.Range(0, 200).Select(_ => Guid.NewGuid().ToString("D")).ToArray();
        var result = await Open().HandleAsync(caller, Request() with { Sessions = targets });
        Assert.Null(result.Reason);
        Assert.Equal(targets, result.Results.Select(r => r.Session));
        Assert.Equal(200, calls.Count);
    }

    [Fact]
    public async Task Duplicates_alias_pairs_invalid_ids_and_grantless_derived_ids_are_refused_before_dispatch()
    {
        var request = Request();
        Assert.Equal("bad-argument", (await Open().HandleAsync(caller, request with { Request = Guid.Empty })).Reason);
        Assert.Equal("bad-argument", (await Open().HandleAsync(caller, request with { Sessions = [ids[0], ids[0]] })).Reason);
        Assert.Equal("bad-argument", (await Open().HandleAsync(caller, request with { Sessions = [ids[0], ids[0].Replace("-", "")[..16]] })).Reason);
        Assert.Equal("bad-argument", (await Open().HandleAsync(caller, request with { Sessions = ["not-a-session"] })).Reason);
        Assert.Equal("bad-argument", (await Open().HandleAsync(caller, request with { Grant = Guid.Empty, Sessions = [ids[0][..8] + ids[1][..8]] })).Reason);
        Assert.Empty(calls);
    }

    [Fact]
    public async Task Batch_history_without_its_durable_head_is_never_replayed_or_adopted()
    {
        var request = Request();
        await Open().HandleAsync(caller, request);
        File.Delete(Path.Combine(Folder, AgentAuditLog.FolderName, "agents.head"));
        Assert.Equal("audit-unavailable", (await Open().HandleAsync(caller, request)).Reason);
        Assert.False(new AgentAuditLog(Folder).Bootstrap());
        Assert.Equal(ids.Length, calls.Count);
    }

    [Fact]
    public void An_unanchored_row_whose_differently_cased_action_alias_names_the_batch_is_never_trusted_or_adopted()
    {
        Assert.True(new AgentAuditLog(Folder).Append(new("local", "", "agent:fixture", [], "agent.reply", "", "delivered")));
        var file = Directory.GetFiles(Path.Combine(Folder, AgentAuditLog.FolderName), "agents-*.jsonl").Single();
        File.WriteAllText(file, File.ReadAllText(file).Replace("\"action\":\"agent.reply\"", $"\"Action\":\"{FleetEndBatch.Op}\",\"action\":\"agent.reply\""));
        Assert.Equal("audit-incomplete", AgentAuditLog.Continuity(Folder, false, _ => { }));
        Assert.False(new AgentAuditLog(Folder).Bootstrap());
        Assert.Contains("batch replay", new AgentAuditLog(Folder).RotateForFirstGrant(P256KeyPair.Generate(), Guid.NewGuid()));
    }

    [Fact]
    public async Task A_single_end_failure_or_mismatched_receipt_is_unproved_and_the_batch_continues()
    {
        var request = Request();
        var result = await Open(input => input.Session == ids[0] ? throw new IOException("fixture single-end failure")
            : Task.FromResult(new FleetStopReceipt(input.Session == ids[1] ? Guid.NewGuid() : input.Request,
                input.Grant, 1, "ended", null))).HandleAsync(caller, request);
        Assert.Equal(["unproved", "unproved", "ended", "ended", "ended"], result.Results.Select(r => r.Outcome));
        Assert.Equal(result.Results, (await Open().HandleAsync(caller, request)).Results);
        Assert.Equal(ids.Length, calls.Count);
    }

    sealed class Clock(DateTimeOffset now) : TimeProvider { public DateTimeOffset Now = now; public override DateTimeOffset GetUtcNow() => Now; }
    [Fact]
    public async Task Retention_and_explicit_archive_cannot_remove_batch_replay_bindings()
    {
        var clock = new Clock(DateTimeOffset.UtcNow.AddDays(-AgentAuditLog.KeepDays - 3));
        var audit = new AgentAuditLog(Folder, time: clock);
        var request = Request();
        var first = await Open(audit: audit).HandleAsync(caller, request);
        clock.Now = DateTimeOffset.UtcNow.AddDays(-1);
        Assert.True(audit.Append(new("local", "", "agent:fixture", [], "agent.reply", "", "delivered")));
        clock.Now = DateTimeOffset.UtcNow;
        Assert.True(audit.Append(new("local", "", "agent:fixture", [], "agent.reply", "", "delivered")));
        var (output, error) = (new StringWriter(), new StringWriter());
        Assert.Equal(0, AuditCommands.Run(["audit", "archive", "--profile", "default"], fixture.Root, output, error));
        Assert.Contains("Archived 0", output.ToString());
        Assert.Equal(first.Results, (await Open().HandleAsync(caller, request)).Results);
        Assert.Equal(ids.Length, calls.Count);
    }

    [Fact]
    public async Task First_grant_rotation_refuses_to_erase_batch_replay_history_until_rebind_is_available()
    {
        using var key = P256KeyPair.Generate();
        var audit = new AgentAuditLog(Folder);
        var request = Request();
        var first = await Open(audit: audit).HandleAsync(caller, request);
        Assert.Contains("batch replay history", audit.RotateForFirstGrant(key, Guid.NewGuid()));
        Assert.Equal(first.Results, (await Open().HandleAsync(caller, request)).Results);
        Assert.Equal(ids.Length, calls.Count);
    }

    [Fact]
    public async Task A_full_journal_refuses_new_work_instead_of_discarding_request_bindings()
    {
        var folder = Directory.CreateDirectory(Path.Combine(Folder, AgentAuditLog.FolderName)).FullName;
        var previous = JsonSerializer.Serialize(new { v = 1, previousSha256 = new string('0', 64) });
        var text = new System.Text.StringBuilder(previous + "\n");
        for (var n = 0; n < 4096; n++)
        {
            var link = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(previous))).ToLowerInvariant();
            previous = JsonSerializer.Serialize(new { v = 1, at = DateTimeOffset.UtcNow, request = Guid.NewGuid().ToString(),
                principal = "agent:fixture/caller", action = FleetEndBatch.Op, target = Guid.NewGuid().ToString(),
                outcome = "reserved", reason = new string('a', 64), previousSha256 = link });
            text.Append(previous).Append('\n');
        }
        File.WriteAllText(Path.Combine(folder, $"agents-{DateTime.UtcNow:yyyy-MM-dd}.jsonl"), text.ToString());
        typeof(AgentAuditLog).GetMethod("WriteHead", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!
            .Invoke(null, [folder, false, null, 0L, "none", false]);
        AgentAuditLog.Lock(folder).Dispose();
        Assert.Equal("journal-full", (await Open().HandleAsync(caller, Request())).Reason);
        Assert.Empty(calls);
    }
}

public sealed partial class FleetStopTests
{
    [Fact]
    public async Task Waiters_for_one_session_cannot_consume_independent_batch_slots() =>
        await CheckIndependentTargetAsync(false, batches: true);

    string AddIndependentTarget()
    {
        var secondId = Guid.NewGuid().ToString("D");
        var events = f.CopilotSession(secondId, 701);
        Fixture.Append(events, Copilot.User("go", 1), Copilot.TurnStart(2), Copilot.Assistant("Done.", 3), Copilot.TurnEnd(4));
        source.Sessions.Add(source.Sessions[0] with { Id = secondId, ProcessId = 701 });
        source.Binding = session => new(session == id ? 700 : 701, started);
        f.Processes.Run(AgentKind.Copilot, 701, startedAt: started);
        return secondId;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Independent_single_end_targets_do_not_share_a_stop_wait(bool useGrant) =>
        await CheckIndependentTargetAsync(useGrant);

    async Task CheckIndependentTargetAsync(bool useGrant, bool batches = false)
    {
        var secondId = AddIndependentTarget();
        // The second target's process runs on after the first one's exits (#10752: an exited one would end as already gone).
        control.Running.Add(701);
        if (useGrant)
        {
            grant = grant with { Id = Guid.NewGuid(), StopTargets = [Target, new(secondId, new(701, started))] };
            Assert.True(store.Issue(grant).Usable);
        }
        var (release, entered) = (new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously), new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
        control.BeforeExit = pid => { if (pid != 700) { return Task.CompletedTask; } entered.TrySetResult(); return release.Task; };
        var handler = Provenance((_, _) => true);
        var first = useGrant ? End(handler) : EndByRecord(handler);
        Task<FleetEndBatchReceipt>[] waiters = [];
        Task<string>? second = null;
        async Task<string> EndSecondAsync() => batches
            ? (await handler.HandleBatchAsync(caller, new(Guid.NewGuid(), Guid.Empty, [secondId]))).Results.Single().Outcome
            : (await (useGrant ? End(handler, session: secondId) : EndByRecord(handler, secondId))).Outcome;
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(15));
            Assert.False(first.IsCompleted);
            if (batches) { waiters = Enumerable.Range(0, 8).Select(_ => handler.HandleBatchAsync(caller, new(Guid.NewGuid(), Guid.Empty, [id]))).ToArray(); }
            second = EndSecondAsync();
            // A held slot would block until release; 15 s only absorbs slow runners' serial batch bindings.
            Assert.Equal("ended", await second.WaitAsync(TimeSpan.FromSeconds(15)));
            Assert.Equal((2, 0), (injector.Calls, control.Terminations));
        }
        finally
        {
            release.TrySetResult();
            await first;
            await Task.WhenAll(waiters);
            if (second is not null) { await second; }
        }
    }

    [Fact]
    public async Task Concurrent_handlers_cannot_bind_one_request_to_different_sessions()
    {
        var secondId = AddIndependentTarget();
        var request = Guid.NewGuid();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        source.BeforeEnding = () => release.Task;
        JsonElement Data(string session) => JsonSerializer.SerializeToElement(
            new FleetStopInput(1, request, Guid.Empty, session), ProtocolJson.Options);
        var first = Provenance((_, _) => true).HandleAsync(caller, Data(id));
        Task<FleetStopReceipt>? second = null;
        try
        {
            second = Provenance((_, _) => true).HandleAsync(caller, Data(secondId));
            Assert.False(second.IsCompleted);
        }
        finally
        {
            release.TrySetResult();
            await first;
            if (second is not null) { await second; }
        }
        Assert.Equal("duplicate-id", (await second!).Reason);
        Assert.Equal(1, injector.Calls);
    }

    JsonElement BatchData(Guid request, params string[] targets) => JsonSerializer.SerializeToElement(
        new { version = 1, request, grant = Guid.Empty, sessions = targets }, ProtocolJson.Options);
    async Task<JsonElement> ReceiveBatch(FleetStopCommands handler, JsonElement data) =>
        JsonSerializer.SerializeToElement(await handler.HandleBatchRequestAsync(caller, data), ProtocolJson.Options);

    [Fact]
    public async Task Batch_contract_preserves_mixed_single_end_policy_results_and_durable_replay()
    {
        string busy = Guid.NewGuid().ToString("D"), lead = Guid.NewGuid().ToString("D"),
            person = Guid.NewGuid().ToString("D"), unknown = Guid.NewGuid().ToString("D");
        var events = f.CopilotSession(busy, 701);
        Fixture.Append(events, Copilot.User("go", 1), Copilot.TurnStart(2));
        source.Sessions.Add(source.Sessions[0] with { Id = busy, ProcessId = 701, Status = SessionStatus.Working });
        source.Sessions.Add(source.Sessions[0] with { Id = lead, ProcessId = 702 });
        source.Sessions.Add(source.Sessions[0] with { Id = person, ProcessId = 703 });
        foreach (var pid in new[] { 701, 702, 703 }) { f.Processes.Run(AgentKind.Copilot, pid, startedAt: started); }
        source.Binding = session => new(session == busy ? 701 : session == lead ? 702 : session == person ? 703 : 700, started);
        var data = BatchData(Guid.NewGuid(), busy, lead, person, unknown, id);
        FleetStopCommands Receiver() => Provenance((session, _) => session != person && session != lead);
        var result = await ReceiveBatch(Receiver(), data);
        Assert.Equal(data.GetProperty("request").GetGuid(), result.GetProperty("request").GetGuid());
        Assert.Equal([busy, lead, person, unknown, id], result.GetProperty("results").EnumerateArray().Select(r => r.GetProperty("session").GetString()));
        var rows = result.GetProperty("results").Deserialize<AgentBridge.Protocol.FleetEndBatchResult[]>(ProtocolJson.Options)!;
        // Owner (Dec 15): only the working session is refused for itself; a lead's and a person's go to the stop (this fixture's one
        // process control ends one of them), never refused for provenance or standing; an unknown id is not found.
        Assert.Equal((("refused", "working"), ("refused", "target-not-found")), ((rows[0].Outcome, rows[0].Reason), (rows[3].Outcome, rows[3].Reason)));
        Assert.All(new[] { rows[1], rows[2], rows[4] }, r => Assert.DoesNotContain(r.Reason, new[] { "scope", "standing", "person-required" }));
        Assert.Contains(rows, r => r.Outcome == "ended");
        Assert.Equal(result.GetRawText(), (await ReceiveBatch(Receiver(), data)).GetRawText());
    }

    [Theory]
    [InlineData("empty")]
    [InlineData("too-many")]
    [InlineData("duplicate")]
    [InlineData("alias")]
    [InlineData("zero")]
    [InlineData("null")]
    [InlineData("unknown")]
    [InlineData("wrong-case")]
    [InlineData("duplicate-field")]
    [InlineData("version")]
    [InlineData("string-version")]
    [InlineData("zero-request")]
    [InlineData("oversized")]
    public async Task Batch_contract_refuses_malformed_input_before_reservation_or_dispatch(string invalid)
    {
        var request = Guid.NewGuid();
        var data = BatchData(request, id).GetRawText();
        data = invalid switch
        {
            "empty" => data.Replace($"[\"{id}\"]", "[]"),
            "too-many" => BatchData(Guid.NewGuid(), Enumerable.Range(0, 201).Select(_ => Guid.NewGuid().ToString("D")).ToArray()).GetRawText(),
            "duplicate" => BatchData(Guid.NewGuid(), id, id).GetRawText(),
            "alias" => BatchData(Guid.NewGuid(), id, id.Replace("-", "")[..16]).GetRawText(),
            "zero" => BatchData(Guid.NewGuid(), Guid.Empty.ToString("D")).GetRawText(),
            "null" => data.Replace($"[\"{id}\"]", "null"),
            "unknown" => data.Replace("\"version\":1", "\"version\":1,\"force\":true"),
            "wrong-case" => data.Replace("\"sessions\"", "\"Sessions\""),
            "duplicate-field" => data.Replace("\"version\":1", "\"version\":1,\"version\":1"),
            "version" => data.Replace("\"version\":1", "\"version\":2"),
            "string-version" => data.Replace("\"version\":1", "\"version\":\"1\""),
            "zero-request" => data.Replace(request.ToString("D"), Guid.Empty.ToString("D")),
            "oversized" => data.Replace("\"version\":1", "\"version\":1,\"target\":\"" + new string('a', 17000) + "\""),
            _ => throw new InvalidOperationException()
        };
        using var parsed = JsonDocument.Parse(data);
        var result = await ReceiveBatch(Provenance((_, _) => true), parsed.RootElement);
        Assert.Equal("bad-argument", result.GetProperty("reason").GetString());
        Assert.Empty(result.GetProperty("results").EnumerateArray());
        Assert.DoesNotContain(GateAuditProjection.Load(Folder).Rows, row => row.Action == FleetEndBatch.Op);
        Assert.Equal(0, injector.Calls);
    }

    [Fact]
    public async Task Batch_contract_keeps_uncertainty_reasonless_on_the_wire_and_rechecks_standing_on_replay()
    {
        control.ExitOnTyping = false;
        control.ExitOnTermination = false;
        var data = BatchData(Guid.NewGuid(), id);
        var result = await ReceiveBatch(Provenance((_, _) => true), data);
        var row = result.GetProperty("results").Deserialize<AgentBridge.Protocol.FleetEndBatchResult[]>(ProtocolJson.Options)!.Single();
        Assert.Equal("unproved", row.Outcome);
        Assert.Null(row.Reason);
        var calls = injector.Calls;
        Assert.Equal(result.GetRawText(), (await ReceiveBatch(Provenance((_, _) => true), data)).GetRawText());
        File.WriteAllText(Path.Combine(Folder, HostSettings.FileName),
            JsonSerializer.Serialize(new { agents = new { enabled = false } }));
        Assert.Equal("kill-switch", (await ReceiveBatch(Open(), data)).GetProperty("reason").GetString());
        Assert.Equal(calls, injector.Calls);
    }

    [Fact]
    public async Task A_receiving_batch_uses_real_single_end_provenance_idle_and_person_protection_gates()
    {
        string busy = Guid.NewGuid().ToString("D"), person = Guid.NewGuid().ToString("D"), unknown = Guid.NewGuid().ToString("D");
        var events = f.CopilotSession(busy, 701);
        Fixture.Append(events, Copilot.User("go", 1), Copilot.TurnStart(2));
        source.Sessions.Add(source.Sessions[0] with { Id = busy, ProcessId = 701, Status = SessionStatus.Working });
        source.Sessions.Add(source.Sessions[0] with { Id = person, ProcessId = 702 });
        f.Processes.Run(AgentKind.Copilot, 701, startedAt: started);
        f.Processes.Run(AgentKind.Copilot, 702, startedAt: started);
        source.Binding = session => new(session == busy ? 701 : session == person ? 702 : 700, started);
        var handler = Provenance((session, _) => session != person);
        var request = new FleetEndBatchRequest(Guid.NewGuid(), Guid.Empty, [busy, person, unknown, id]);
        var result = await handler.HandleBatchAsync(caller, request);
        Assert.Null(result.Reason);
        var rows = result.Results;
        Assert.Equal((("refused", "working"), ("refused", "target-not-found")), ((rows[0].Outcome, rows[0].Reason), (rows[2].Outcome, rows[2].Reason)));
        Assert.All(new[] { rows[1], rows[3] }, r => Assert.DoesNotContain(r.Reason, new[] { "scope", "standing", "person-required" }));
        Assert.Contains(rows, r => r.Outcome == "ended");
        var calls = injector.Calls;
        Assert.Equal(result.Results, (await handler.HandleBatchAsync(caller, request)).Results);
        Assert.Equal(calls, injector.Calls);
    }

    // Owner (Dec 15): no row is standing any more; every idle row ends. A batch still has no includeStanding field.
    [Fact]
    public async Task A_batch_ends_every_idle_row_and_has_no_include_standing_field()
    {
        var other = AddIndependentTarget();
        var handler = Provenance((_, _) => true);
        var included = await handler.HandleBatchRequestAsync(caller, JsonSerializer.SerializeToElement(
            new { version = 1, request = Guid.NewGuid(), grant = Guid.Empty, sessions = new[] { other }, includeStanding = true }, ProtocolJson.Options));
        Assert.Equal(("bad-argument", 0, 0), (included.Reason, included.Results.Count, injector.Calls));
        var result = await handler.HandleBatchAsync(caller, new(Guid.NewGuid(), Guid.Empty, [other, id]));
        // Neither is standing; both go to the stop (this fixture's one process control ends one of them).
        Assert.All(result.Results, r => Assert.NotEqual("standing", r.Reason));
        Assert.Contains(result.Results, r => r.Outcome == "ended");
    }

    [Fact]
    public async Task A_batch_checks_caller_grant_and_kill_switch_before_reserving_and_again_before_replay()
    {
        var path = Path.Combine(Folder, HostSettings.FileName); // #6392: restrictions "on" refuses a nested or adopted read+reply caller here; off, it ends by record
        File.WriteAllText(path, File.ReadAllText(path).Replace("\"agents\":{", "\"agents\":{\"restrictions\":\"on\","));
        foreach (var ineligible in new[] { caller with { Depth = 1 }, caller with { Kind = "script" },
            caller with { Scope = AgentProtocol.ScopeRead }, caller with { LaunchId = AgentCredentials.AdoptedLaunch, Scope = AgentProtocol.ScopeReadReply } })
        { Assert.Equal("caller", (await Open().HandleBatchAsync(ineligible, new(Guid.NewGuid(), Guid.Empty, [id]))).Reason); }
        Assert.DoesNotContain(GateAuditProjection.Load(Folder).Rows, r => r.Action == FleetEndBatch.Op);
        Settings();
        Own();
        var handler = Open();
        var request = new FleetEndBatchRequest(Guid.NewGuid(), grant.Id, [id]);
        Assert.Equal("ended", (await handler.HandleBatchAsync(caller, request)).Results.Single().Outcome);
        File.WriteAllText(Path.Combine(Folder, HostSettings.FileName),
            JsonSerializer.Serialize(new { agents = new { enabled = false }, launch = new { workspaces = new[] { new { label = "repo", path = f.Root, isolate = true } } } }));
        Assert.Equal("kill-switch", (await handler.HandleBatchAsync(caller, request)).Reason);
        Settings();
        Assert.True(store.Revoke(grant.Id, 1).Usable);
        Assert.Equal("grant-revoked", (await handler.HandleBatchAsync(caller, request)).Reason);
        Assert.Equal(1, injector.Calls);
    }

    [Fact]
    public async Task An_adopted_read_reply_launch_caller_ends_under_restrictions()
    {
        // #10155: a person may adopt a session (the Chief) at read+reply+launch; it then ends sessions like a launch would.
        Settings();
        Own();
        var path = Path.Combine(Folder, HostSettings.FileName);
        File.WriteAllText(path, File.ReadAllText(path).Replace("\"agents\":{", "\"agents\":{\"restrictions\":\"on\","));
        var adopted = caller with { LaunchId = AgentCredentials.AdoptedLaunch };
        // By record (empty grant), so the restrictions adopted-caller check is what decides.
        Assert.Equal("ended", (await Open().HandleBatchAsync(adopted, new(Guid.NewGuid(), Guid.Empty, [id]))).Results.Single().Outcome);
    }

    [Fact]
    public async Task A_low_scope_batch_by_record_is_refused_before_reserving_with_restrictions_off()
    {
        // #10262 (after #10240): restrictions off, only read+reply+launch ends by record; a refused caller leaves no reservation.
        Settings();
        Own();
        foreach (var low in new[] { caller with { Scope = AgentProtocol.ScopeRead }, caller with { Scope = AgentProtocol.ScopeReadReply },
            caller with { LaunchId = AgentCredentials.AdoptedLaunch, Scope = AgentProtocol.ScopeReadReply } })
        {
            var receipt = await Open().HandleBatchAsync(low, new(Guid.NewGuid(), Guid.Empty, [id]));
            Assert.Equal("policy", receipt.Reason);
            Assert.Empty(receipt.Results);
        }
        Assert.DoesNotContain(GateAuditProjection.Load(Folder).Rows, r => r.Action == FleetEndBatch.Op);
        Assert.Equal(0, injector.Calls);
    }
}
