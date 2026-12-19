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

    TypedSendMarks Marks(Action? writing = null, string? at = null) => new(at ?? folder, ownsBy ?? (() => owns),
        pid => pid == 7 ? ["1a2b3c4d-0000-seven"] : pid == 9 ? Enumerable.Range(0, 9).Select(i => $"s{i}") : throw new InvalidOperationException("unknown"),
        time, m => { logging?.Invoke(); lock (logged) { logged.Add(m); } }) { Writing = writing };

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

    [Fact]
    public async Task A_send_whose_worker_fails_is_unmarked_too_and_fails_as_it_did()
    {
        var marks = Marks();
        var failed = new InjectorWorkerException(new IOException("worker"), Task.CompletedTask);

        var thrown = await Assert.ThrowsAsync<InjectorWorkerException>(() => marks.Over(new Typist(() => throw failed)).InjectAsync(7, Keys()));

        Assert.Same(failed, thrown);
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

        var send = Assert.Single(left);
        Assert.Equal((7, "1a2b3c4d-0000-seven", time.GetUtcNow().AddSeconds(-5)), (send.Pid, Assert.Single(send.Sessions), send.At));
        Assert.Equal("a typed message to session 1a2b3c4d may not have arrived: the host before this one ended while typing it (begun 20:01:02Z)", Assert.Single(logged));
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
        var next = Marks();

        await next.Over(new Typist(() => Task.FromResult(new InjectionResult(InjectionStatus.Typed, "typed")))).InjectAsync(9, Keys());

        Assert.Equal(7, Assert.Single(await next.Previous()).Pid);
    }

    [Fact]
    public async Task The_marks_are_bounded_however_many_sends_are_in_flight()
    {
        var never = new TaskCompletionSource<InjectionResult>();
        var marks = Marks();
        var typist = marks.Over(new Typist(() => never.Task));
        for (var i = 0; i < TypedSendMarks.Most + 6; i++) { _ = typist.InjectAsync(9, Keys()); }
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
        var writes = 0;
        var marks = Marks(writing: () => { if (Interlocked.Increment(ref writes) == 1) { release.Wait(); } });
        var typist = marks.Over(new Typist(() => Task.FromResult(new InjectionResult(InjectionStatus.Typed, "typed"))));

        for (var i = 0; i < 10; i++)
        {
            var sending = typist.InjectAsync(7, Keys());
            for (var spin = 0; !sending.IsCompleted && spin < 100; spin++) { time.Advance(TypedSendMarks.WriteWithin); await Task.Delay(10); }
        }
        release.Set();
        await Gone(marks);
        // Uncoalesced, ten sends would write about 21 times (an add and a removal each, and the hung one). How the last
        // removals fall around the released write is timing, so 4 or 5 are both seen; a ceiling of 4 failed about 1 in 7.
        Assert.InRange(writes, 2, 6);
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
    public async Task Marks_that_cannot_be_read_are_said_to_be_unknown_and_removed(string text)
    {
        File.WriteAllText(Mark, text);

        Assert.Empty(await Marks().Previous());

        Assert.Contains("is not known", Assert.Single(logged));
        Assert.False(File.Exists(Mark));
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
