using System.Text.Json;
using AgentBridge.Host.Delivery;
using AgentBridge.Local.Updates;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentBridge.Host.Tests;

// #8403, decision D3: a host ended in the middle of a typed send writes nothing as it goes, so the send is marked before it
// starts and unmarked when it ends. "Ending the host" here is leaving a send unfinished and starting again over the folder.
public sealed class TypedSendMarksTests : IDisposable
{
    static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);
    readonly string folder = Directory.CreateTempSubdirectory("typed-sends-").FullName;
    readonly FakeTimeProvider time = new(new DateTimeOffset(2026, 12, 18, 20, 1, 2, TimeSpan.Zero));
    readonly List<string> logged = [];
    bool owns = true;

    string Mark => Path.Combine(folder, TypedSendMarks.FileName);

    public void Dispose() => Directory.Delete(folder, recursive: true);

    Func<bool>? ownsBy;
    Action? logging;
    Action? reading;

    TypedSendMarks Marks(Action? writing = null, string? at = null) => new(at ?? folder, ownsBy ?? (() => owns),
        pid => pid == 5 ? Held(reading) : pid == 7 ? ["1a2b3c4d-0000-seven"] : pid == 9 ? Enumerable.Range(0, 9).Select(i => $"s{i}") : throw new InvalidOperationException("unknown"),
        time, m => { logging?.Invoke(); lock (logged) { logged.Add(m); } }) { Writing = writing };

    static KeyPlan Keys() => new([]);

    static IEnumerable<string> Held(Action? reading) { reading?.Invoke(); return ["5"]; }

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
    public async Task The_host_after_one_ended_mid_send_says_which_session_may_have_missed_a_message_and_keeps_no_mark()
    {
        var cut = new TaskCompletionSource<InjectionResult>();
        var typing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = Marks().Over(new Typist(() => { typing.SetResult(); return cut.Task; })).InjectAsync(7, Keys());
        await typing.Task.WaitAsync(Patience);
        time.Advance(TimeSpan.FromSeconds(5));
        var next = Marks();

        var left = await next.Previous();
        await Settled(next);

        var send = Assert.Single(left);
        Assert.Equal((7, "1a2b3c4d-0000-seven", time.GetUtcNow().AddSeconds(-5)), (send.Pid, Assert.Single(send.Sessions), send.At));
        Assert.Equal("a typed message to session 1a2b3c4d may not have arrived: the host before this one ended while typing it (begun 2026-12-18 20:01:02Z)", Assert.Single(logged));
        Assert.False(File.Exists(Mark));
        Assert.Same(left, await next.Previous()); // read once: asking again reads nothing and says nothing more
        Assert.Empty(await Marks().Previous());
    }

    [Fact]
    public async Task This_hosts_first_send_does_not_erase_what_the_last_host_left()
    {
        var cut = new TaskCompletionSource<InjectionResult>();
        var typing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = Marks().Over(new Typist(() => { typing.SetResult(); return cut.Task; })).InjectAsync(7, Keys());
        await typing.Task.WaitAsync(Patience);
        TypedSendMarks? next = null;
        var readFirst = true;
        next = Marks(writing: () => readFirst &= next!.Previous().IsCompleted);

        await next.Over(new Typist(() => Task.FromResult(new InjectionResult(InjectionStatus.Typed, "typed")))).InjectAsync(9, Keys());

        Assert.Equal(7, Assert.Single(await next.Previous()).Pid);
        await Settled(next);
        Assert.True(readFirst); // no write of this host's began before the last host's marks were read
    }

    [Fact]
    public async Task The_marks_are_bounded_however_many_sends_are_in_flight()
    {
        var never = new TaskCompletionSource<InjectionResult>();
        var marks = Marks();
        var started = new SemaphoreSlim(0);
        var typist = marks.Over(new Typist(() => { started.Release(); return never.Task; }));
        // Copilot on #8508: each send is typing (its mark registered) before the next one and before the file is looked at.
        for (var i = 0; i < TypedSendMarks.Most + 6; i++) { _ = typist.InjectAsync(9, Keys()); Assert.True(await started.WaitAsync(Patience)); }
        await Settled(marks);

        using (var file = JsonDocument.Parse(File.ReadAllBytes(Mark)))
        {
            var sends = file.RootElement.GetProperty("sends");
            Assert.Equal(TypedSendMarks.Most, sends.GetArrayLength());
            Assert.All(sends.EnumerateArray(), send => Assert.Equal(4, send.GetProperty("sessions").GetArrayLength()));
        }
        // And a file some other release wrote longer is read no further than the bound.
        File.WriteAllText(Mark, "{\"sends\":[" + string.Join(",", Enumerable.Repeat("{\"pid\":3,\"sessions\":[\"a\",\"b\",\"c\",\"d\",\"e\"]}", 40)) + "]}");
        var left = await Marks().Previous();
        Assert.Equal(TypedSendMarks.Most, left.Count);
        Assert.All(left, send => Assert.Equal(4, send.Sessions.Count));
    }

    // Q43: reaching the bound is said, and one failure said does not silence a different one later: each is said once.
    [Fact]
    public async Task The_bound_and_a_failed_write_are_each_said_once()
    {
        var never = new TaskCompletionSource<InjectionResult>();
        var marks = Marks(at: Path.Combine(folder, "gone"));
        var started = new SemaphoreSlim(0);
        var typist = marks.Over(new Typist(() => { started.Release(); return never.Task; }));

        for (var i = 0; i < TypedSendMarks.Most + 3; i++) { _ = typist.InjectAsync(9, Keys()); Assert.True(await started.WaitAsync(Patience)); }
        await Settled(marks);

        Assert.Single(logged, m => m.Contains("typed sends are not being marked"));
        Assert.Single(logged, m => m.Contains($"{TypedSendMarks.Most} typed sends are already marked"));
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

    // Copilot on #8508: the switch file's read is bounded too, and so is the log that says the mark was late.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_switch_file_or_a_log_that_hangs_never_holds_the_send(bool logHangs)
    {
        using var release = new ManualResetEventSlim();
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ownsBy = () => { held.TrySetResult(); release.Wait(); return true; };
        if (logHangs) { logging = release.Wait; }
        var marks = Marks();
        var sending = Task.Run(() => marks.Over(new Typist(() => Task.FromResult(new InjectionResult(InjectionStatus.Typed, "typed")))).InjectAsync(7, Keys()));
        await held.Task.WaitAsync(Patience);
        time.Advance(TypedSendMarks.WriteWithin);
        Assert.Equal(InjectionStatus.Typed, (await sending.WaitAsync(Patience)).Status);
        release.Set();
        await Gone(marks); // the mark that landed late is taken out as well
    }

    // Copilot on #8508: a write that hangs holds back the latest snapshot only, not one write per change.
    [Fact]
    public async Task Writes_queued_behind_a_hung_one_are_coalesced()
    {
        using var release = new ManualResetEventSlim();
        var (writes, held) = (0, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
        var marks = Marks(writing: () => { if (Interlocked.Increment(ref writes) == 1) { held.SetResult(); release.Wait(); } });
        var typist = marks.Over(new Typist(() => Task.FromResult(new InjectionResult(InjectionStatus.Typed, "typed"))));

        for (var i = 0; i < 10; i++) { await Sent(typist.InjectAsync(7, Keys())); }
        // Copilot on #8508: changes queued behind the held write start none of their own; Q43: counted once it is held.
        await held.Task.WaitAsync(Patience);
        Assert.Equal(1, Volatile.Read(ref writes));
        release.Set();
        await Gone(marks);
    }

    // Copilot on #8508: a switch file or a session read that hangs holds a bounded number of reads, not one per send.
    [Theory]
    [InlineData("switch")]
    [InlineData("sessions")]
    public async Task Reads_that_hang_are_bounded_however_many_sends_follow(string hangs)
    {
        using var release = new ManualResetEventSlim();
        var reads = 0;
        if (hangs == "switch") { ownsBy = () => { Interlocked.Increment(ref reads); release.Wait(); return true; }; }
        else { reading = () => { Interlocked.Increment(ref reads); release.Wait(); }; }
        var marks = Marks();
        var typed = 0;
        var typist = marks.Over(new Typist(() => { Interlocked.Increment(ref typed); return Task.FromResult(new InjectionResult(InjectionStatus.Typed, "typed")); }));

        for (var i = 0; i < 3 * TypedSendMarks.Most; i++) { await Sent(typist.InjectAsync(5, Keys())); }

        Assert.Equal(3 * TypedSendMarks.Most, typed);
        Assert.InRange(Volatile.Read(ref reads), 1, hangs == "switch" ? 1 : TypedSendMarks.Most);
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

        Assert.Equal(7, Assert.Single(await Marks().Previous()).Pid);
    }

    // Copilot on #8508: a log that hangs keeps one task outstanding, not a chain that grows with every late mark.
    [Fact]
    public async Task A_log_that_hangs_keeps_one_task_outstanding_however_many_marks_are_late()
    {
        using var release = new ManualResetEventSlim();
        logging = release.Wait;
        var marks = Marks(writing: release.Wait);
        var typist = marks.Over(new Typist(() => Task.FromResult(new InjectionResult(InjectionStatus.Typed, "typed"))));

        for (var i = 0; i < 20; i++) { await Sent(typist.InjectAsync(7, Keys())); }
        for (var spin = 0; marks.Outstanding > 1 && spin < 300; spin++) { await Task.Delay(10); }

        Assert.Equal(1, marks.Outstanding);
        release.Set();
        await Gone(marks);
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

    [Theory]
    [InlineData("{\"sends\":[{\"pid\":")]
    [InlineData("{\"sends\":[{\"pid\":7,\"sessions\":[],\"at\":\"not a time\"}]}")]
    [InlineData("{\"sends\":[{\"pid\":7,\"sessions\":[],\"at\":5}]}")] // Copilot on #10798: a number is no time either
    public async Task Marks_that_cannot_be_read_are_said_to_be_unknown_and_removed(string text)
    {
        File.WriteAllText(Mark, text);
        var marks = Marks();

        Assert.Empty(await marks.Previous());

        await Settled(marks);
        Assert.Contains("is not known", Assert.Single(logged));
        Assert.False(File.Exists(Mark));
    }

    // Copilot on #10798: a mark with no time is still said, its time not known, never dropped with the file unreported.
    [Fact]
    public async Task A_mark_with_no_time_is_still_said_with_its_time_unknown()
    {
        File.WriteAllText(Mark, "{\"sends\":[{\"pid\":7,\"sessions\":[\"1a2b3c4d-0000-seven\"],\"at\":null}]}");
        var marks = Marks();

        Assert.Null(Assert.Single(await marks.Previous()).At);

        await Settled(marks);
        Assert.Equal("a typed message to session 1a2b3c4d may not have arrived: the host before this one ended while typing it (begun at a time not known)", Assert.Single(logged));
        Assert.False(File.Exists(Mark));
    }

    // Copilot on #10798: the report is said off the read, so a log that hangs neither keeps the last host's file nor holds this host's marks.
    [Fact]
    public async Task A_log_that_hangs_holds_neither_the_last_hosts_marks_nor_this_hosts()
    {
        using var release = new ManualResetEventSlim();
        File.WriteAllText(Mark, "{\"sends\":[{\"pid\":3,\"sessions\":[],\"at\":\"2026-12-18T20:01:02.000Z\"}]}");
        logging = () => release.Wait(Patience);
        var marks = Marks();
        string? seen = null;

        Assert.Single(await marks.Previous().WaitAsync(TimeSpan.FromSeconds(5)));
        await marks.Over(new Typist(() => { seen = File.ReadAllText(Mark); return Task.FromResult(new InjectionResult(InjectionStatus.Typed, "typed")); })).InjectAsync(7, Keys()).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Contains("\"pid\":7", seen);
        release.Set();
    }

    // Copilot on #10798: a write failure is said off the writer, so a log that hangs after it does not stop later marks.
    [Fact]
    public async Task A_log_that_hangs_after_a_failed_write_does_not_stop_later_marks()
    {
        // Q43: the log hangs until the end, never by a bound of its own, so the old synchronous say fails this rather than passing slowly.
        var (release, hanging) = (new ManualResetEventSlim(), new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
        logging = () => { hanging.TrySetResult(); release.Wait(); };
        var writes = 0;
        var marks = Marks(writing: () => { if (Interlocked.Increment(ref writes) == 1) { throw new IOException("disk"); } });
        string? seen = null;

        try
        {
            await Sent(marks.Over(new Typist(() => Task.FromResult(new InjectionResult(InjectionStatus.Typed, "typed")))).InjectAsync(7, Keys()));
            await hanging.Task.WaitAsync(Patience); // the first write failed and its log hangs before the next send
            // No clock advance: the second mark must be written, not timed out.
            await (marks.Over(new Typist(() => { seen = File.Exists(Mark) ? File.ReadAllText(Mark) : null; return Task.FromResult(new InjectionResult(InjectionStatus.Typed, "typed")); })).InjectAsync(9, Keys())).WaitAsync(Patience);
        }
        finally { release.Set(); }

        Assert.Contains("\"pid\":9", seen);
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

    // The writes run one after another on the pool; the last one queued has run once a read of the marks answers.
    static async Task Settled(TypedSendMarks marks)
    {
        await marks.Previous();
        await marks.Written.WaitAsync(Patience);
    }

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
