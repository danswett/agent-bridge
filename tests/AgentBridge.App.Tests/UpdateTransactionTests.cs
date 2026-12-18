using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentBridge.App.Core;
using Microsoft.Extensions.Time.Testing;
using Xunit;
using Phase = AgentBridge.App.Core.UpdateTransaction.Phase;
using Record = AgentBridge.App.Core.UpdateTransaction.Record;

public sealed class UpdateTransactionTests : IDisposable
{
    readonly string root = Directory.CreateTempSubdirectory("update-txn-").FullName;
    readonly FakeTimeProvider time = new(new DateTimeOffset(2026, 12, 12, 23, 0, 0, TimeSpan.Zero));
    const string Txn = "0123456789abcdef0123456789abcdef";
    string File_ => Path.Combine(root, "update-txn.json");

    public void Dispose() => Directory.Delete(root, recursive: true);

    static SlotPointer.Target Target(string version, char fill) => new(new SlotPreparation.Prepared(
        $"slots/{version}-{new string(fill, 64)}", version, new(PackageDigest.Sha256, new string(fill, 64)), "identity"),
        $"packages/{version}.nupkg");

    WriterIntent.Record Intent(long generation = 3) => new(10, 20, Txn, generation, time.GetUtcNow(),
        time.GetUtcNow() + WriterIntent.UpdateBudget, time.GetUtcNow() + WriterIntent.WriterBudget);

    static Record Pending(WriterIntent.Record intent, SlotPointer.Target? previous = null) => new(intent.Transaction, intent.Generation,
        Phase.PendingHealth, "0.2.0", Target("0.2.0", 'a'), previous, new(100, 200, 101, 201), intent.UpdateDeadline);

    T Locked<T>(Func<WriterIntent.PackageLock, T> action)
    {
        using var held = new WriterIntent(root, time).Lock(TimeSpan.FromSeconds(5)) ?? throw new TimeoutException();
        return action(held);
    }

    void Locked(Action<WriterIntent.PackageLock> action) => Locked(held => { action(held); return 0; });

    [Fact]
    public void The_admitted_writer_publishes_once_and_a_fresh_reader_sees_it()
    {
        var intent = Intent();
        var record = Pending(intent, Target("0.1.0", 'b'));
        var txn = new UpdateTransaction(root, time);

        Locked(held => txn.Publish(held, intent, record));

        Assert.Equal(record, new UpdateTransaction(root, time).Read());
        Assert.Contains("\"pending-health\"", File.ReadAllText(File_));
        // Never replaces a record already there, even the writer's own.
        Assert.Throws<IOException>(() => Locked(held => txn.Publish(held, intent, record with { Previous = null })));
        Assert.Equal(record, txn.Read());
        Assert.Empty(Directory.GetFiles(root, ".update-txn-*"));
    }

    [Fact]
    public void Writes_need_the_package_lock_held_on_this_thread()
    {
        var intent = Intent();
        var txn = new UpdateTransaction(root, time);
        var held = new WriterIntent(root, time).Lock(TimeSpan.FromSeconds(5))!;
        try
        {
            var error = Assert.Throws<AggregateException>(() => Task.Run(() => txn.Publish(held, intent, Pending(intent))).Wait());
            Assert.Equal("package-lock-not-held", error.InnerException!.Message);
        }
        finally { held.Dispose(); }
        Assert.Null(txn.Read());
    }

    [Theory]
    [InlineData("transaction")]
    [InlineData("generation")]
    [InlineData("deadline")]
    [InlineData("expired")]
    [InlineData("phase")]
    public void Only_the_intents_transaction_before_its_deadline_is_published_pending_health(string change)
    {
        var intent = Intent();
        var record = Pending(intent);
        record = change switch
        {
            "transaction" => record with { Transaction = "fedcba9876543210fedcba9876543210" },
            "generation" => record with { Generation = 4 },
            "deadline" => record with { UpdateDeadline = record.UpdateDeadline.AddSeconds(1) },
            "phase" => record with { Phase = Phase.Aborting },
            _ => record,
        };
        if (change == "expired") { time.Advance(WriterIntent.UpdateBudget); }

        var error = Assert.ThrowsAny<Exception>(() => Locked(held => new UpdateTransaction(root, time).Publish(held, intent, record)));

        Assert.Equal(change switch { "phase" => "A transaction is first published pending health.", "expired" => "update-deadline-passed",
            _ => "writer-intent-mismatch" }, error.Message);

        Assert.False(File.Exists(File_));
    }

    [Theory]
    [InlineData(Phase.PendingHealth, Phase.Aborting, true)]
    [InlineData(Phase.PendingHealth, Phase.Recovering, true)]
    [InlineData(Phase.Recovering, Phase.FailedRecovery, true)]
    [InlineData(Phase.Aborting, Phase.Recovering, false)]
    [InlineData(Phase.Aborting, Phase.PendingHealth, false)]
    [InlineData(Phase.Recovering, Phase.PendingHealth, false)]
    [InlineData(Phase.Recovering, Phase.Aborting, false)]
    [InlineData(Phase.FailedRecovery, Phase.Recovering, false)]
    [InlineData(Phase.PendingHealth, Phase.PendingHealth, false)]
    public void Phases_only_move_forward_and_an_abort_is_never_overwritten(Phase from, Phase to, bool allowed)
    {
        static Record As(Record r, Phase phase) => r with
        {
            Phase = phase,
            RecoveryGeneration = phase is Phase.Recovering or Phase.FailedRecovery ? 4 : null,
            Reason = phase == Phase.FailedRecovery ? "rollback failed health" : null,
        };
        var intent = Intent();
        var txn = new UpdateTransaction(root, time);
        var start = As(Pending(intent), from);
        Locked(held => txn.Publish(held, intent, Pending(intent)));
        if (from != Phase.PendingHealth)
        {
            var mid = from == Phase.FailedRecovery ? As(Pending(intent), Phase.Recovering) : null;
            Locked(held => { if (mid is not null) { txn.Advance(held, Pending(intent), mid); txn.Advance(held, mid, start); } else txn.Advance(held, Pending(intent), start); });
        }
        Assert.Equal(start, txn.Read());

        var next = As(start, to);
        if (allowed)
        {
            Locked(held => txn.Advance(held, start, next));
            Assert.Equal(next, txn.Read());
        }
        else
        {
            Assert.Throws<InvalidOperationException>(() => Locked(held => txn.Advance(held, start, next)));
            Assert.Equal(start, txn.Read());
        }
    }

    [Fact]
    public void A_failed_recovery_returns_to_recovering_only_at_its_step_with_more_time()
    {
        var intent = Intent();
        var txn = new UpdateTransaction(root, time);
        var pending = Pending(intent);
        var recovering = pending with { Phase = Phase.Recovering, RecoveryGeneration = 4 };
        var stopped = recovering with { RecoverySteps = 1 };
        var failed = stopped with { Phase = Phase.FailedRecovery, Reason = "recovery-deadline-passed" };
        Locked(held => { txn.Publish(held, intent, pending); txn.Advance(held, pending, recovering); txn.Advance(held, recovering, stopped); txn.Advance(held, stopped, failed); });
        var later = intent.UpdateDeadline + TimeSpan.FromSeconds(20);

        foreach (var refused in new[]
        {
            stopped,
            stopped with { RecoveryDeadline = intent.UpdateDeadline + TimeSpan.FromTicks(1), RecoverySteps = 0 },
            stopped with { RecoveryDeadline = later, RecoveryGeneration = 5 },
            stopped with { RecoveryDeadline = later, Interrupted = true },
        })
        {
            Assert.Throws<InvalidOperationException>(() => Locked(held => txn.Advance(held, failed, refused)));
        }
        // A deadline not after the update deadline is not a recovery deadline at all.
        Assert.Throws<InvalidDataException>(() => Locked(held => txn.Advance(held, failed, stopped with { RecoveryDeadline = intent.UpdateDeadline })));
        Assert.Equal(failed, txn.Read());

        var retried = stopped with { RecoveryDeadline = later };
        Locked(held => txn.Advance(held, failed, retried));
        Assert.Equal(retried, new UpdateTransaction(root, time).Read());
        // Once set, a later failure cannot shorten it, and a pending record never carries one.
        Assert.Throws<InvalidOperationException>(() => Locked(held => txn.Advance(held, retried,
            retried with { Phase = Phase.FailedRecovery, Reason = "recovery-deadline-passed", RecoveryDeadline = later - TimeSpan.FromTicks(1) })));
        Assert.Throws<InvalidDataException>(() => Locked(held => txn.Advance(held, pending, pending with { Phase = Phase.Aborting, RecoveryDeadline = later })));
    }

    [Theory]
    [InlineData("release")]
    [InlineData("previous")]
    [InlineData("pair")]
    [InlineData("deadline")]
    [InlineData("generation")]
    [InlineData("recovery-generation")]
    public void A_transactions_identity_and_inherited_deadline_never_change(string change)
    {
        var intent = Intent();
        var txn = new UpdateTransaction(root, time);
        var pending = Pending(intent);
        Locked(held => txn.Publish(held, intent, pending));
        var recovering = pending with { Phase = Phase.Recovering, RecoveryGeneration = 4 };
        Locked(held => txn.Advance(held, pending, recovering));
        var next = recovering with { Phase = Phase.FailedRecovery, Reason = "rollback failed health" };
        next = change switch
        {
            "release" => next with { Release = "0.3.0", Next = Target("0.3.0", 'a') },
            "previous" => next with { Previous = Target("0.1.0", 'b') },
            "pair" => next with { OldPair = next.OldPair with { HostStarted = 201 } },
            "deadline" => next with { UpdateDeadline = next.UpdateDeadline.AddMinutes(1) },
            "generation" => next with { Generation = 5, RecoveryGeneration = 6 },
            _ => next with { RecoveryGeneration = 5 },
        };

        var error = Assert.ThrowsAny<Exception>(() => Locked(held => txn.Advance(held, recovering, next)));

        Assert.Equal(change == "recovery-generation" ? typeof(InvalidOperationException) : typeof(InvalidDataException), error.GetType());

        Assert.Equal(recovering, txn.Read());
    }

    [Fact]
    public void A_stale_writer_cannot_move_a_record_it_did_not_last_read()
    {
        var intent = Intent();
        var txn = new UpdateTransaction(root, time);
        var pending = Pending(intent);
        Locked(held => txn.Publish(held, intent, pending));
        var aborting = pending with { Phase = Phase.Aborting };
        Locked(held => txn.Advance(held, pending, aborting));

        var late = Assert.Throws<InvalidOperationException>(() =>
            Locked(held => txn.Advance(held, pending, pending with { Phase = Phase.Recovering, RecoveryGeneration = 4 })));

        Assert.Equal("transaction-changed", late.Message);
        Assert.Equal(aborting, txn.Read());
    }

    [Fact]
    public void Clearing_removes_only_the_expected_record_and_keeps_terminal_failure()
    {
        var intent = Intent();
        var txn = new UpdateTransaction(root, time);
        var pending = Pending(intent);
        Assert.Equal("no-transaction", Locked(held => txn.Clear(held, pending)));
        Locked(held => txn.Publish(held, intent, pending));
        var recovering = pending with { Phase = Phase.Recovering, RecoveryGeneration = 4 };
        Locked(held => txn.Advance(held, pending, recovering));

        // Late candidate health cannot clear a transaction that entered recovery.
        Assert.Equal("transaction-changed", Locked(held => txn.Clear(held, pending)));
        var failed = recovering with { Phase = Phase.FailedRecovery, Reason = "rollback failed health" };
        Locked(held => txn.Advance(held, recovering, failed));
        Assert.Equal("transaction-failed-recovery", Locked(held => txn.Clear(held, failed)));
        Assert.Equal(failed, txn.Read());

        File.Delete(File_);
        Locked(held => txn.Publish(held, intent, pending));
        Assert.Null(Locked(held => txn.Clear(held, pending)));
        Assert.Null(txn.Read());
    }

    [Theory]
    [InlineData("phase-number", typeof(JsonException))]
    [InlineData("unknown-member", typeof(JsonException))]
    [InlineData("duplicate", typeof(JsonException))]
    [InlineData("reason", typeof(InvalidDataException))]
    [InlineData("recovery-generation", typeof(InvalidDataException))]
    [InlineData("release", typeof(InvalidDataException))]
    [InlineData("outside-slot", typeof(InvalidDataException))]
    [InlineData("no-phase", typeof(JsonException))]
    [InlineData("composite-phase", typeof(JsonException))]
    [InlineData("no-deadline", typeof(JsonException))]
    [InlineData("no-previous", typeof(JsonException))]
    public void A_damaged_record_is_refused_not_trusted(string damage, Type refusal)
    {
        var intent = Intent();
        var txn = new UpdateTransaction(root, time);
        Locked(held => txn.Publish(held, intent, Pending(intent)));
        var json = File.ReadAllText(File_);
        var node = JsonNode.Parse(json)!.AsObject();
        switch (damage)
        {
            case "phase-number": node["Phase"] = 0; break;
            case "unknown-member": node["Extra"] = 1; break;
            case "reason": node["Reason"] = "not failed"; break;
            case "recovery-generation": node["RecoveryGeneration"] = 4; break;
            case "release": node["Release"] = "0.3.0"; break;
            case "no-phase": node.Remove("Phase"); break;
            case "composite-phase": node["Phase"] = "pending-health,aborting"; break;
            case "no-deadline": node.Remove("UpdateDeadline"); break;
            case "no-previous": node.Remove("Previous"); break;
            case "outside-slot": node["Next"]!["Slot"]!["RelativePath"] = "..\\outside"; break;
        }
        File.WriteAllText(File_, damage == "duplicate" ? json.Insert(1, $"\"Transaction\":\"{Txn}\",") : node.ToJsonString(),
            new UTF8Encoding(false));

        Assert.IsType(refusal, Xunit.Record.Exception(() => txn.Read()));
        Assert.Equal("transaction-unreadable", Locked(held => txn.Clear(held, Pending(intent))));
        Assert.True(File.Exists(File_));
    }

    Record Recovering()
    {
        var intent = Intent();
        var txn = new UpdateTransaction(root, time);
        var pending = Pending(intent);
        Locked(held => txn.Publish(held, intent, pending));
        var recovering = pending with { Phase = Phase.Recovering, RecoveryGeneration = 4 };
        Locked(held => txn.Advance(held, pending, recovering));
        return recovering;
    }

    [Fact]
    public void Recovery_records_each_step_once_in_order()
    {
        var txn = new UpdateTransaction(root, time);
        var current = Recovering();
        Assert.False(UpdateTransaction.Done(current, UpdateTransaction.RecoveryStep.FailedPairStopped));

        foreach (var step in Enum.GetValues<UpdateTransaction.RecoveryStep>())
        {
            Assert.ThrowsAny<Exception>(() => Locked(held => txn.Advance(held, current, current with { RecoverySteps = current.RecoverySteps + 2 })));
            Assert.Equal(current, txn.Read());
            var next = current with { RecoverySteps = (int)step };
            Locked(held => txn.Advance(held, current, next));
            Assert.Equal(next, txn.Read());
            Assert.True(UpdateTransaction.Done(next, step));
            current = next;
        }
        Assert.ThrowsAny<Exception>(() => Locked(held => txn.Advance(held, current, current with { RecoverySteps = current.RecoverySteps + 1 })));
        Assert.Throws<InvalidOperationException>(() => Locked(held => txn.Advance(held, current, current with { RecoverySteps = 1 })));
        Assert.Equal(current, txn.Read());
    }

    [Fact]
    public void Terminal_failure_keeps_the_steps_recovery_completed()
    {
        var txn = new UpdateTransaction(root, time);
        var recovering = Recovering();
        var stopped = recovering with { RecoverySteps = 1 };
        Locked(held => txn.Advance(held, recovering, stopped));

        Assert.Throws<InvalidOperationException>(() => Locked(held =>
            txn.Advance(held, stopped, stopped with { Phase = Phase.FailedRecovery, Reason = "rollback failed health", RecoverySteps = 2 })));
        var failed = stopped with { Phase = Phase.FailedRecovery, Reason = "rollback failed health" };
        Locked(held => txn.Advance(held, stopped, failed));

        Assert.Equal(failed, txn.Read());
    }

    [Fact]
    public void Recovery_starts_with_no_step_done()
    {
        var intent = Intent();
        var txn = new UpdateTransaction(root, time);
        var pending = Pending(intent);
        Locked(held => txn.Publish(held, intent, pending));

        Assert.Throws<InvalidOperationException>(() => Locked(held =>
            txn.Advance(held, pending, pending with { Phase = Phase.Recovering, RecoveryGeneration = 4, RecoverySteps = 1 })));
        Assert.Equal(pending, txn.Read());
    }

    [Theory]
    [InlineData("pending", 1)]
    [InlineData("recovering", 5)]
    [InlineData("recovering", -1)]
    public void Steps_outside_recovery_or_its_range_are_refused(string phase, int steps)
    {
        var intent = Intent();
        Locked(held => new UpdateTransaction(root, time).Publish(held, intent, Pending(intent)));
        var node = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(File_))!.AsObject();
        if (phase == "recovering") { node["Phase"] = "recovering"; node["RecoveryGeneration"] = 4; }
        node["RecoverySteps"] = steps;
        File.WriteAllText(File_, node.ToJsonString(), new UTF8Encoding(false));

        Assert.IsType<InvalidDataException>(Xunit.Record.Exception(() => new UpdateTransaction(root, time).Read()));
    }

    [Fact]
    public void A_recovery_is_cleared_only_once_every_step_is_done()
    {
        var txn = new UpdateTransaction(root, time);
        var current = Recovering();
        for (var steps = 1; steps <= 4; steps++)
        {
            Assert.Equal("recovery-incomplete", Locked(held => txn.Clear(held, current)));
            Assert.Equal(current, txn.Read());
            var next = current with { RecoverySteps = steps };
            Locked(held => txn.Advance(held, current, next));
            current = next;
        }

        Assert.Null(Locked(held => txn.Clear(held, current)));
        Assert.Null(txn.Read());
    }
}
