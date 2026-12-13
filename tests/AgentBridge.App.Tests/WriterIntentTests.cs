using AgentBridge.App.Core;
using Microsoft.Extensions.Time.Testing;
using Xunit;

public sealed class WriterIntentTests : IDisposable
{
    readonly string root = Directory.CreateTempSubdirectory("writer-intent-").FullName;
    readonly FakeTimeProvider time = new(new DateTimeOffset(2026, 12, 12, 23, 0, 0, TimeSpan.Zero));
    const string Txn = "0123456789abcdef0123456789abcdef";
    string IntentFile => Path.Combine(root, "writer-intent.json");

    public void Dispose() => Directory.Delete(root, recursive: true);

    WriterIntent.Record Register(WriterIntent intent, Func<string?>? gates = null, int pid = 10, long started = 20, long generation = 3)
    {
        using var held = intent.Lock(TimeSpan.FromSeconds(5)) ?? throw new TimeoutException();
        return intent.Register(held, pid, started, Txn, generation, gates ?? (() => null));
    }

    [Fact]
    public void A_helper_cannot_lock_before_durable_admission()
    {
        var intent = new WriterIntent(root, time);
        Assert.Equal("no-writer-intent", intent.AdmitLock(10, 20, Txn, 3));

        var record = Register(intent);

        Assert.Equal(time.GetUtcNow() + TimeSpan.FromSeconds(60), record.UpdateDeadline);
        Assert.Equal(time.GetUtcNow() + TimeSpan.FromSeconds(5), record.WriterDeadline);
        // Durable: a fresh reader (another process after the observer died) sees the same admission.
        var reader = new WriterIntent(root, time);
        Assert.Equal(record, reader.Read());
        Assert.Null(reader.AdmitLock(10, 20, Txn, 3));
    }

    [Theory]
    [InlineData(11, 20, Txn, 3)]
    [InlineData(10, 21, Txn, 3)]
    [InlineData(10, 20, "fedcba9876543210fedcba9876543210", 3)]
    [InlineData(10, 20, Txn, 4)]
    public void Only_the_registered_helper_transaction_and_generation_are_admitted(int pid, long started, string txn, long generation)
    {
        var intent = new WriterIntent(root, time);
        Register(intent);
        Assert.Equal("writer-intent-mismatch", intent.AdmitLock(pid, started, txn, generation));
    }

    [Fact]
    public void The_writer_deadline_is_nonrenewable()
    {
        var intent = new WriterIntent(root, time);
        var first = Register(intent);
        time.Advance(TimeSpan.FromMilliseconds(4999));
        Assert.Null(intent.AdmitLock(10, 20, Txn, 3));

        var again = Assert.Throws<InvalidOperationException>(() => Register(intent));
        Assert.Equal("writer-intent-exists", again.Message);
        Assert.Equal(first, intent.Read());

        time.Advance(TimeSpan.FromMilliseconds(1));
        Assert.Equal("writer-deadline-passed", intent.AdmitLock(10, 20, Txn, 3));
    }

    [Fact]
    public void Slow_gates_do_not_spend_the_writer_budget()
    {
        var intent = new WriterIntent(root, time);
        var record = Register(intent, () => { time.Advance(TimeSpan.FromSeconds(5)); return null; });
        Assert.Equal(time.GetUtcNow(), record.StartedAt);
        Assert.Null(intent.AdmitLock(10, 20, Txn, 3));
    }

    [Fact]
    public void A_pending_transaction_or_a_refused_gate_registers_nothing()
    {
        var intent = new WriterIntent(root, time);
        Assert.Equal("halted", Assert.Throws<InvalidOperationException>(() => Register(intent, () => "halted")).Message);
        Assert.False(File.Exists(IntentFile));

        File.WriteAllText(Path.Combine(root, "update-txn.json"), "{}");
        var gateAsked = false;
        Assert.Equal("transaction-pending", Assert.Throws<InvalidOperationException>(() => Register(intent, () => { gateAsked = true; return null; })).Message);
        Assert.False(gateAsked);
        Assert.False(File.Exists(IntentFile));
        Assert.Equal("no-writer-intent", intent.AdmitLock(10, 20, Txn, 3));
        Assert.Empty(Directory.GetFiles(root, "*.tmp"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("{")]
    [InlineData("""{"Pid":10,"Started":20,"Transaction":"0123456789abcdef0123456789abcdef","Generation":3,"StartedAt":"2026-12-12T23:00:00+00:00","UpdateDeadline":"2026-12-12T23:01:00+00:00","WriterDeadline":"2026-12-12T23:00:30+00:00"}""")]
    [InlineData("""{"Pid":10,"Started":20,"Transaction":"0123456789abcdef0123456789abcdef","Generation":3,"StartedAt":"2026-12-12T23:00:00+00:00","UpdateDeadline":"2026-12-12T23:01:00+00:00","WriterDeadline":"2026-12-12T23:00:05+00:00","Extra":1}""")]
    [InlineData("""{"Pid":10,"Started":20,"Transaction":"0123456789abcdef0123456789abcdef","Generation":3,"StartedAt":"2026-12-12T23:00:00+00:00","UpdateDeadline":"2026-12-12T23:01:00+00:00","WriterDeadline":"2026-12-12T23:00:05+00:00","StartedAt":"2026-12-12T23:00:30+00:00","UpdateDeadline":"2026-12-12T23:01:30+00:00","WriterDeadline":"2026-12-12T23:00:35+00:00"}""")]
    [InlineData("""{"Pid":10,"Started":20,"Transaction":"0123456789abcdef0123456789abcdef","Generation":3,"StartedAt":"9999-12-31T23:59:59+00:00","UpdateDeadline":"9999-12-31T23:59:59+00:00","WriterDeadline":"9999-12-31T23:59:59+00:00"}""")]
    public void A_damaged_intent_admits_no_helper_and_stagers_still_yield(string content)
    {
        File.WriteAllText(IntentFile, content);
        var intent = new WriterIntent(root, time);
        Assert.Equal("writer-intent-unreadable", intent.AdmitLock(10, 20, Txn, 3));
        using var held = intent.Lock(TimeSpan.FromSeconds(5))!;
        Assert.True(intent.StagerMustYield(held));
        Assert.Equal("writer-intent-exists", Assert.Throws<InvalidOperationException>(() => intent.Register(held, 10, 20, Txn, 3, () => null)).Message);
    }

    [Fact]
    public void Stagers_yield_to_an_intent_or_a_pending_transaction()
    {
        var intent = new WriterIntent(root, time);
        using (var held = intent.Lock(TimeSpan.FromSeconds(5))!) { Assert.False(intent.StagerMustYield(held)); }
        File.WriteAllText(Path.Combine(root, "update-txn.json"), "{}");
        using (var held = intent.Lock(TimeSpan.FromSeconds(5))!) { Assert.True(intent.StagerMustYield(held)); }
        File.Delete(Path.Combine(root, "update-txn.json"));
        Register(intent);
        using (var held = intent.Lock(TimeSpan.FromSeconds(5))!) { Assert.True(intent.StagerMustYield(held)); }
    }

    [Fact]
    public void Registration_needs_the_package_lock_held_by_the_caller()
    {
        var intent = new WriterIntent(root, time);
        var held = intent.Lock(TimeSpan.FromSeconds(5))!;
        // Another writer cannot take it meanwhile.
        WriterIntent.PackageLock? stolen = null;
        var thief = new Thread(() => stolen = intent.Lock(TimeSpan.Zero));
        thief.Start();
        thief.Join();
        Assert.Null(stolen);
        held.Dispose();
        Assert.Equal("package-lock-not-held", Assert.Throws<InvalidOperationException>(() => intent.Register(held, 10, 20, Txn, 3, () => null)).Message);
        using var other = new WriterIntent(Path.Combine(root, "other")).Lock(TimeSpan.FromSeconds(5))!;
        Assert.Equal("package-lock-not-held", Assert.Throws<InvalidOperationException>(() => intent.Register(other, 10, 20, Txn, 3, () => null)).Message);
        Assert.False(File.Exists(IntentFile));
    }

    [Fact]
    public void Only_the_owning_thread_can_release_the_lock()
    {
        var intent = new WriterIntent(root, time);
        var held = intent.Lock(TimeSpan.FromSeconds(5))!;
        Exception? foreign = null;
        var other = new Thread(() => { try { held.Dispose(); } catch (Exception e) { foreign = e; } });
        other.Start();
        other.Join();
        Assert.Equal("package-lock-not-held", Assert.IsType<InvalidOperationException>(foreign).Message);
        held.Dispose();
        using var again = intent.Lock(TimeSpan.Zero);
        Assert.NotNull(again);
    }

    [Fact]
    public void An_abandoned_lock_stays_out_of_ordinary_writers_hands()
    {
        var intent = new WriterIntent(root, time);
        var dead = new Thread(() => intent.Lock(TimeSpan.FromSeconds(5)));
        dead.Start();
        dead.Join();

        Assert.Equal("package-lock-abandoned", Assert.Throws<InvalidOperationException>(() => intent.Lock(TimeSpan.FromSeconds(5))).Message);
        Assert.Equal("package-lock-abandoned", Assert.Throws<InvalidOperationException>(() => intent.Lock(TimeSpan.Zero)).Message);
        Exception? stolen = null;
        var thief = new Thread(() => { try { intent.Lock(TimeSpan.Zero); } catch (Exception e) { stolen = e; } });
        thief.Start();
        thief.Join();
        Assert.Equal("package-lock-abandoned", Assert.IsType<InvalidOperationException>(stolen).Message);
    }
}
