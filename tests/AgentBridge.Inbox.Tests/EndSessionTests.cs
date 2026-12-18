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
    readonly DateTimeOffset now = new(2026, 12, 16, 12, 0, 0, TimeSpan.Zero);
    InboxStore? store;
    long seq;

    public void Dispose()
    {
        store?.Dispose();
        if (Directory.Exists(root)) { Directory.Delete(root, true); }
    }

    InboxStore Open()
    {
        store?.Dispose();
        return store = OperatingSystem.IsWindows() ? InboxStore.Open(root, "acct", () => now) : InboxStore.Open(root, "acct", () => now, (key, _) => key);
    }

    InboxStore Named()
    {
        var s = Open();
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

    Envelope Mail(Verb verb = Verb.Append)
    {
        var bytes = verb == Verb.CancelTurn ? [] : Encoding.UTF8.GetBytes("hi " + ++seq);
        if (verb == Verb.CancelTurn) { seq++; }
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
}
