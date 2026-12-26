using System.Security.Cryptography;
using System.Text;
using AgentBridge.Inbox.Contract;
using AgentBridge.Inbox.Store;
using Xunit;
using S = AgentBridge.Inbox.Contract.ReceiptState;

// N14 (#7791, #8288 row 14): a headless session whose keeper is gone is ended in one transaction. Its input is no longer inbox-owned, its
// queued work settles TargetEnded (ReferenceInbox.EndTarget), and the launch row keeps the session marked ended, so no late replay re-owns it.
public sealed class EndSessionTests : IDisposable
{
    static readonly Guid E1 = Guid.NewGuid();
    readonly string root = Path.Combine(AppContext.BaseDirectory, "end-session-tests", Guid.NewGuid().ToString("N"));
    readonly Guid request = Guid.NewGuid(), nonce = Guid.NewGuid(), stream = Guid.NewGuid();
    readonly string session = Guid.NewGuid().ToString("D");
    DateTimeOffset now = new(2026, 12, 16, 12, 0, 0, TimeSpan.Zero);
    InboxStore? store;
    long seq;

    public void Dispose()
    {
        store?.Dispose();
        if (Directory.Exists(root)) { Directory.Delete(root, true); }
    }

    InboxStore Open(StoreLimits? limits = null)
    {
        store?.Dispose();
        return store = OperatingSystem.IsWindows() ? InboxStore.Open(root, "acct", () => now, limits) : InboxStore.Open(root, "acct", () => now, (key, _) => key, limits);
    }

    InboxStore Named(StoreLimits? limits = null)
    {
        var s = Open(limits);
        Assert.Null(s.BeginLaunch(request, nonce));
        Assert.Null(s.Register(request, nonce, "keeper-1"));
        Assert.Null(s.NameSession(request, "keeper-1", session));
        return s;
    }

    Guid Admit(InboxStore s, Verb verb = Verb.Append)
    {
        var e = Mail(verb);
        Assert.NotNull(s.Admit(e).Receipt);
        return e.Fields.OperationId;
    }

    Envelope Mail(Verb verb = Verb.Append, int size = 0)
    {
        var bytes = verb == Verb.CancelTurn ? [] : size > 0 ? RandomNumberGenerator.GetBytes(size) : Encoding.UTF8.GetBytes("hi " + (seq + 1));
        seq++;
        return Envelope.Create(new(1, Guid.NewGuid(), "acct", new(session, AddressMode.Exact, E1), stream, 1, seq, verb, MessageClass.Normal,
            verb == Verb.CancelTurn ? Schedule.NextTurn : Schedule.NextEligibleBoundary, verb == Verb.CancelTurn ? "t1" : null, verb == Verb.CancelTurn ? 0 : null,
            null, "text/plain", bytes.Length, Convert.ToHexString(SHA256.HashData(bytes)), bytes, now, null, "c", null, null), new(OriginKind.Agent, "pc", "s1"));
    }

    // An append that saw the session inbox-owned before the end committed (its attachments still staging) is refused as a send to it now
    // is, never queued with no keeper to settle it; a retry of one admitted before the end still finds its settled receipt.
    [Fact]
    public void An_append_racing_the_end_is_refused_not_queued()
    {
        var s = Named();
        var (before, late) = (Mail(), Mail());
        Assert.NotNull(s.Admit(before).Receipt);
        Assert.Equal(1, s.EndSession(request, "keeper-1"));
        Assert.Equal((null, InboxStore.NotOwned), s.Admit(late));
        Assert.Null(s.Outcome(late.Fields.OperationId));
        Assert.Equal(S.TargetEnded, s.Admit(before).Receipt!.State);
    }

    // The fence outlives the ended launch row: MaxLaunches later launches prune it, and a late append is still refused, across an open.
    [Fact]
    public void A_late_append_is_refused_after_the_ended_launch_row_is_pruned()
    {
        var s = Named();
        Assert.Equal(0, s.EndSession(request, "keeper-1"));
        for (var i = 0; i < InboxStore.MaxLaunches; i++) { Assert.Null(s.BeginLaunch(Guid.NewGuid(), Guid.NewGuid())); }
        Assert.Null(s.Launch(request));
        Assert.Equal((null, InboxStore.NotOwned), s.Admit(Mail()));
        Assert.Equal((null, InboxStore.NotOwned), Open().Admit(Mail()));
    }

    // An adoption at the cap prunes the ended row like a launch does, and the fence outlives it too.
    [Fact]
    public void A_late_append_is_refused_after_an_adoption_prunes_the_ended_launch_row()
    {
        var s = Named();
        Assert.Equal(0, s.EndSession(request, "keeper-1"));
        for (var i = 1; i < InboxStore.MaxLaunches; i++) { Assert.Null(s.BeginLaunch(Guid.NewGuid(), Guid.NewGuid())); }
        Assert.Null(s.Adopt(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid().ToString("D")));
        Assert.Null(s.Launch(request));
        Assert.Equal((null, InboxStore.NotOwned), s.Admit(Mail()));
    }

    // A reply's append (InboxReplies) needs the session inbox-owned when it commits, so a late one is refused even once the bounded
    // ended memory has dropped the session: MaxLaunches later ends evict it.
    [Fact]
    public void A_late_reply_append_is_refused_after_the_ended_memory_evicts_its_session()
    {
        var s = Named();
        Assert.Equal(0, s.EndSession(request, "keeper-1"));
        for (var i = 0; i <= InboxStore.MaxLaunches; i++)
        {
            var (r, n) = (Guid.NewGuid(), Guid.NewGuid());
            now = now.AddSeconds(1); // rows prune oldest first, so this session's is the first one remembered and the first one evicted
            Assert.Null(s.BeginLaunch(r, n));
            Assert.Null(s.Register(r, n, "k"));
            Assert.Null(s.NameSession(r, "k", Guid.NewGuid().ToString("D")));
            Assert.Equal(0, s.EndSession(r, "k"));
        }
        for (var i = 0; i < InboxStore.MaxLaunches; i++) { now = now.AddSeconds(1); Assert.Null(s.BeginLaunch(Guid.NewGuid(), Guid.NewGuid())); }
        var late = Mail();
        Assert.Equal((null, InboxStore.NotOwned), s.Admit(late, owned: true));
        Assert.Null(s.Outcome(late.Fields.OperationId));
    }

    [Fact]
    public void Ending_releases_the_session_and_settles_its_unclaimed_work_target_ended()
    {
        var s = Named();
        var (queued, cancel, claimed) = (Admit(s), Admit(s, Verb.CancelTurn), Admit(s));
        Assert.Null(s.Transition(claimed, 1, new Receipt(S.Queued, true, "dispatching")));
        Assert.Equal((request, "keeper-1"), Assert.Single(s.NamedLaunches()));
        Assert.Null(s.EndSession(request, "keeper-2")); // only the keeper the row holds
        Assert.Equal(2, s.EndSession(request, "keeper-1"));
        Assert.Equal(InputOwner.Legacy, s.OwnerOf(session));
        Assert.Equal((S.TargetEnded, 2L), (s.Outcome(queued)!.Value.Receipt.State, s.Outcome(queued)!.Value.Revision));
        Assert.Equal(S.TargetEnded, s.Outcome(cancel)!.Value.Receipt.State);
        Assert.Equal(new Receipt(S.Queued, true, "dispatching"), s.Outcome(claimed)!.Value.Receipt); // an effect gap stays reconciling
        var row = s.Launch(request)!;
        Assert.Equal((true, false, session), (row.Ended, row.Registered, row.Session));
        Assert.Equal(request, s.LaunchOf(session));
        Assert.Empty(s.NamedLaunches());
        Assert.Null(s.EndSession(request, "keeper-1")); // once
        // A late replay of the keeper's naming, a new keeper or a failed resume never takes the session back.
        Assert.Equal("session-released", s.NameSession(request, "keeper-1", session));
        Assert.Equal("stale-nonce", s.Register(request, Guid.NewGuid(), "keeper-2"));
        Assert.Equal(LaunchRow.EndedCode, s.Register(request, nonce, "keeper-2"));
        Assert.Equal("invalid-keeper", s.Register(request, nonce, "-"));
        Assert.False(s.FailResume(request, nonce));
        Assert.False(s.Resume(request, Guid.NewGuid()));
        Assert.Equal("session-named-elsewhere", s.Adopt(Guid.NewGuid(), Guid.NewGuid(), session));
        Assert.True(Open().Launch(request)!.Ended); // durable
    }

    // #9904 item 3: operations the end settles drop their metadata charge to their real size, as any settling transition does.
    [Fact]
    public void Ending_drops_the_settled_operations_metadata_charge()
    {
        var s = Named();
        for (var i = 0; i < 4; i++) { Admit(s); }
        Assert.True(s.Usage().Metadata >= 4 * InboxStore.MetaPerOp);
        Assert.Equal(4, s.EndSession(request, "keeper-1"));
        Assert.True(s.Usage().Metadata < InboxStore.MetaPerOp, $"metadata={s.Usage().Metadata}");
    }

    [Fact]
    public void A_suspended_or_unnamed_launch_is_not_ended()
    {
        var s = Open();
        Assert.Null(s.BeginLaunch(request, nonce));
        Assert.Null(s.Register(request, nonce, "keeper-1"));
        Assert.Empty(s.NamedLaunches());
        Assert.Null(s.EndSession(request, "keeper-1")); // unnamed: the launch watch gives it up
        Assert.Null(s.NameSession(request, "keeper-1", session));
        Assert.True(s.Suspend(request, "keeper-1"));
        Assert.Null(s.EndSession(request, "keeper-1")); // an update's suspend keeps the session for the resume
        Assert.Equal(InputOwner.Inbox, s.OwnerOf(session));
    }

    [Fact]
    public void A_crash_inside_the_end_changes_nothing()
    {
        var s = Named();
        var queued = Admit(s);
        s.Fault = p => { if (p == "after-end-settle") { throw new IOException("crash"); } };
        Assert.Throws<IOException>(() => s.EndSession(request, "keeper-1"));
        s.Fault = null;
        s = Open();
        Assert.Equal(InputOwner.Inbox, s.OwnerOf(session));
        Assert.Equal((S.Queued, 1L), (s.Outcome(queued)!.Value.Receipt.State, s.Outcome(queued)!.Value.Revision));
        Assert.True(s.Launch(request)!.Registered);
        Assert.Equal(1, s.EndSession(request, "keeper-1"));
    }

    // #8306 fix 4: the end settles every open operation of the session in one transaction, so its WAL waits for EndWalFor them, not one
    // transition's ProgressWal. The worst case is a session full to its caps: most body bytes freed, or most operations settled.
    [Theory]
    [InlineData((256 << 10) - 1024)]
    [InlineData(0)]
    public void The_worst_case_end_stays_within_its_wal_reservation(int size)
    {
        var s = Named(StoreLimits.Default with { Wal = 1L << 30, WalBackpressure = 1L << 30, CheckpointAbove = 1L << 30 });
        var n = 0;
        string? why = null;
        while (n < 1000 && (why = s.Admit(Mail(size: size)).Refused) is null) { n++; }
        Assert.True(n is > 1 and < 1000, $"n={n} why={why}");
        Assert.True(s.Checkpoint());
        var wal = Directory.GetFiles(root, "inbox.db", SearchOption.AllDirectories).Single() + "-wal";
        var before = File.Exists(wal) ? new FileInfo(wal).Length : 0;
        Assert.Equal(n, s.EndSession(request, "keeper-1"));
        var grew = new FileInfo(wal).Length - before;
        Assert.True(grew > InboxStore.ProgressWal, $"n={n} grew={grew}");
        Assert.InRange(grew, 1, InboxStore.EndWalFor(n));
    }

    // #8306: in a populated store the session's open rows are scattered among other maximum-envelope rows (settled and acked, still kept),
    // so each settles on pages of its own. The end's WAL stays within its reservation for that many open operations.
    [Theory]
    [InlineData(16, (256 << 10) - 1024)]
    [InlineData(16, 0)]
    [InlineData(1, 0)]
    public void An_end_among_scattered_maximum_envelope_rows_stays_within_its_wal_reservation(int between, int size)
    {
        var s = Named(StoreLimits.Default with { Wal = 1L << 30, WalBackpressure = 1L << 30, CheckpointAbove = 1L << 30 });
        var pad = new string('c', 3300);
        Envelope Big(int bytes) => Mail(size: bytes) is var e ? Envelope.Create(e.Fields with { CorrelationId = pad }, e.Origin) : null!;
        var (n, fillers) = (0, 0);
        string? why = null;
        while (n < 1000)
        {
            for (var i = 0; i < between; i++)
            {
                var filler = Big(0);
                if (s.Admit(filler).Refused is not null) { break; }
                Assert.Null(s.Transition(filler.Fields.OperationId, 1, new Receipt(S.Queued).Move(S.Withdrawn)));
                fillers++;
            }
            s.AckAllSettled();
            if ((why = s.Admit(Big(size)).Refused) is not null) { break; }
            n++;
        }
        Assert.True(n is > 1 and < 1000, $"n={n} why={why}");
        Assert.True(s.Checkpoint());
        var wal = Directory.GetFiles(root, "inbox.db", SearchOption.AllDirectories).Single() + "-wal";
        var before = File.Exists(wal) ? new FileInfo(wal).Length : 0;
        Assert.Equal(n, s.EndSession(request, "keeper-1"));
        var grew = new FileInfo(wal).Length - before;
        Assert.True(fillers >= n, $"n={n} fillers={fillers}");
        Assert.InRange(grew, 1, InboxStore.EndWalFor(n));
    }
}
