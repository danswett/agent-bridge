using System.Text.Json;
using AgentBridge.Host.Delivery;
using AgentBridge.Local.Updates;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentBridge.Host.Tests;

// #8403, decision D3: a host ended in the middle of a typed send writes nothing as it goes, so the send is marked before it
// starts and unmarked when it ends. "Ending the host" here is leaving a send unfinished.
public sealed class TypedSendMarksTests : IDisposable
{
    static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);
    readonly string folder = Directory.CreateTempSubdirectory("typed-sends-").FullName;
    readonly FakeTimeProvider time = new(new DateTimeOffset(2026, 12, 18, 20, 1, 2, TimeSpan.Zero));
    readonly List<string> logged = [];
    bool owns = true;

    string Mark => Path.Combine(folder, TypedSendMarks.FileName);

    public void Dispose() => Directory.Delete(folder, recursive: true);

    TypedSendMarks Marks(Action? writing = null, string? at = null) => new(at ?? folder, () => owns,
        pid => pid == 7 ? ["1a2b3c4d-0000-seven"] : pid == 9 ? Enumerable.Range(0, 9).Select(i => $"s{i}") : throw new InvalidOperationException("unknown"),
        time, m => { lock (logged) { logged.Add(m); } }) { Writing = writing };

    static KeyPlan Keys() => new([]);

    [Fact]
    public async Task A_typed_send_is_marked_before_its_worker_starts_and_unmarked_when_it_ends()
    {
        string? seen = null;
        var typist = new Typist(() => { seen = File.ReadAllText(Mark); return Task.FromResult(new InjectionResult(InjectionStatus.Typed, "typed")); });
        var marks = Marks();

        var result = await marks.Over(typist).InjectAsync(7, Keys());

        Assert.Equal(InjectionStatus.Typed, result.Status);
        Assert.Equal("{\"sends\":[{\"pid\":7,\"sessions\":[\"1a2b3c4d-0000-seven\"],\"at\":\"2026-12-18T20:01:02.000Z\"}]}", seen);
        await Settled(marks);
        Assert.False(File.Exists(Mark));
        Assert.Empty(logged);
    }

    // Q43: cancelled before its worker starts (here, while its mark is written), a send types nothing, so its mark goes.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_send_whose_worker_fails_or_that_is_cancelled_before_it_starts_is_unmarked(bool cancelled)
    {
        var (marks, typed) = (Marks(), 0);
        var failed = new InjectorWorkerException(new IOException("worker"), Task.CompletedTask);
        var thrown = await Assert.ThrowsAsync<InjectorWorkerException>(() => marks.Over(new Typist(() => { typed++; throw failed; })).InjectAsync(7, Keys(), new(cancelled)));

        Assert.Equal((cancelled ? 0 : 1, !cancelled), (typed, ReferenceEquals(failed, thrown)));
        await Settled(marks);
        Assert.False(File.Exists(Mark));
    }

    [Fact]
    public async Task The_marks_are_bounded_however_many_sends_are_in_flight()
    {
        var never = new TaskCompletionSource<InjectionResult>();
        var marks = Marks();
        var started = new SemaphoreSlim(0);
        var typist = marks.Over(new Typist(() => { started.Release(); return never.Task; }));
        // Copilot on #8508: each send has begun typing, so its mark is registered, before the next one and before the file
        // is looked at.
        for (var i = 0; i < TypedSendMarks.Most + 6; i++) { _ = typist.InjectAsync(9, Keys()); Assert.True(await started.WaitAsync(Patience)); }
        await Settled(marks);

        using (var file = JsonDocument.Parse(File.ReadAllBytes(Mark)))
        {
            var sends = file.RootElement.GetProperty("sends");
            Assert.Equal(TypedSendMarks.Most, sends.GetArrayLength());
            Assert.All(sends.EnumerateArray(), send => Assert.Equal(4, send.GetProperty("sessions").GetArrayLength()));
        }
    }

    // Dark: without the switch file a typed send touches no file, as before.
    [Fact]
    public async Task Nothing_is_written_where_updates_are_not_the_supervisors()
    {
        owns = false;
        var (existed, wrote) = (true, false);
        var marks = Marks(writing: () => wrote = true);

        await marks.Over(new Typist(() => { existed = File.Exists(Mark); return Task.FromResult(new InjectionResult(InjectionStatus.Typed, "typed")); })).InjectAsync(7, Keys());

        Assert.False(existed || wrote);
        Assert.Empty(Directory.GetFiles(folder));
    }

    // Never able to block or refuse a send: a disk that hangs, a folder that is not there, sessions that cannot be read.
    [Theory]
    [InlineData("write-hangs")]
    [InlineData("no-folder")]
    [InlineData("sessions-unreadable")]
    public async Task A_mark_that_cannot_be_written_or_filled_in_never_holds_or_refuses_the_send(string fault)
    {
        using var release = new ManualResetEventSlim();
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var marks = Marks(fault == "write-hangs" ? () => { held.TrySetResult(); release.Wait(); } : null, fault == "no-folder" ? Path.Combine(folder, "gone") : null);
        var typed = 0;

        var sending = marks.Over(new Typist(() => { typed++; return Task.FromResult(new InjectionResult(InjectionStatus.Typed, "typed")); })).InjectAsync(fault == "sessions-unreadable" ? 1 : 7, Keys());
        if (fault == "write-hangs") { await held.Task.WaitAsync(Patience); time.Advance(TypedSendMarks.WriteWithin); }
        var result = await sending.WaitAsync(Patience);

        Assert.Equal((InjectionStatus.Typed, 1), (result.Status, typed));
        release.Set();
        await Settled(marks);
        Assert.Equal(fault == "sessions-unreadable" ? 0 : 1, logged.Count(m => m.Contains("typed all the same")));
    }

    // Copilot on #8508: a write that hangs holds back the latest snapshot only, not one write per change.
    [Fact]
    public async Task Writes_queued_behind_a_hung_one_are_coalesced()
    {
        using var release = new ManualResetEventSlim();
        var writes = 0;
        var marks = Marks(writing: () => { if (Interlocked.Increment(ref writes) == 1) { release.Wait(); } });
        var typist = marks.Over(new Typist(() => Task.FromResult(new InjectionResult(InjectionStatus.Typed, "typed"))));

        for (var i = 0; i < 10; i++) { await Sent(typist.InjectAsync(7, Keys())); }
        // Copilot on #8508: twenty changes queued behind the held write start no write of their own. How many writes follow
        // the release is the scheduler's, so coalescing is asserted while the write is held.
        await Task.Delay(50);
        Assert.Equal(1, Volatile.Read(ref writes));
        release.Set();
        await Gone(marks);
    }

    // Copilot on #8508: a finished send leaves the bound while a write is stalled, so the bound holds only sends still
    // typing, and the one typing when the disk recovers is the one left marked.
    [Fact]
    public async Task Finished_sends_leave_the_bound_while_a_write_is_stalled()
    {
        using var release = new ManualResetEventSlim();
        var held = 0;
        var marks = Marks(writing: () => { if (Interlocked.Increment(ref held) == 1) { release.Wait(); } });
        var done = marks.Over(new Typist(() => Task.FromResult(new InjectionResult(InjectionStatus.Typed, "typed"))));
        for (var i = 0; i < TypedSendMarks.Most + 4; i++) { await Sent(done.InjectAsync(9, Keys())); }
        var typing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = marks.Over(new Typist(() => { typing.SetResult(); return new TaskCompletionSource<InjectionResult>().Task; })).InjectAsync(7, Keys());
        for (var spin = 0; !typing.Task.IsCompleted && spin < 300; spin++) { time.Advance(TypedSendMarks.WriteWithin); await Task.Delay(10); }
        await typing.Task.WaitAsync(Patience); // Copilot on #10797: the last send is typing, or the test fails here

        release.Set();
        await Settled(marks);

        using (var file = JsonDocument.Parse(File.ReadAllBytes(Mark))) { Assert.Equal(7, Assert.Single(file.RootElement.GetProperty("sends").EnumerateArray()).GetProperty("pid").GetInt32()); }
    }

    // A send whose mark is late answers once the fake clock passes WriteWithin.
    async Task Sent(Task<InjectionResult> sending)
    {
        for (var spin = 0; !sending.IsCompleted && spin < 300; spin++) { time.Advance(TypedSendMarks.WriteWithin); await Task.Delay(10); }
        Assert.Equal(InjectionStatus.Typed, (await sending.WaitAsync(Patience)).Status);
    }

    // Copilot on #8508: a worker whose exit is not yet known may still be typing, so its mark stays until it has gone.
    [Fact]
    public async Task A_failed_send_keeps_its_mark_until_its_worker_has_exited()
    {
        var exited = new TaskCompletionSource();
        var marks = Marks();
        await Assert.ThrowsAsync<InjectorWorkerException>(() => marks.Over(new Typist(() => throw new InjectorWorkerException(new IOException("w"), exited.Task))).InjectAsync(7, Keys()));
        await Settled(marks);
        Assert.True(File.Exists(Mark));
        exited.SetResult();
        await Gone(marks);
    }

    [Fact]
    public async Task Reading_a_screen_or_sizing_a_console_marks_nothing()
    {
        var wrote = false;
        var marks = Marks(writing: () => wrote = true);
        var typist = marks.Over(new Typist(() => throw new InvalidOperationException("nothing is typed")));

        await typist.ReadScreenAsync(7);
        await typist.WidenAsync(7, time.GetUtcNow(), 200);
        await typist.SizeForLaunchAsync(7, time.GetUtcNow(), 200);

        Assert.False(wrote);
        Assert.Empty(Directory.GetFiles(folder));
    }

    // The writes run one after another on the pool; this waits for the last one queued so far.
    static Task Settled(TypedSendMarks marks) => marks.Written.WaitAsync(Patience);

    async Task Gone(TypedSendMarks marks) // a late mark, or one kept for its worker, goes after the send answered
    {
        await Settled(marks);
        for (var i = 0; i < 300 && File.Exists(Mark); i++) { await Task.Delay(10); await Settled(marks); }
        Assert.False(File.Exists(Mark));
    }

    sealed class Typist(Func<Task<InjectionResult>> type) : IConsoleInjector
    {
        public Task<InjectionResult> InjectAsync(int processId, KeyPlan plan, CancellationToken cancellationToken = default) => type();
    }
}
