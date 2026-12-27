using AgentBridge.Inbox.Keeper;
using AgentBridge.Inbox.Launch;
using AgentBridge.Inbox.Store;
using Microsoft.Data.Sqlite;
using Xunit;

// f2 launch once (§7.6, §7 table rows f): one started runtime per request ID across registration crashes, host reattach and late originals.
public sealed class LaunchOnceTests : IDisposable
{
    readonly string root = Path.Combine(AppContext.BaseDirectory, "launch-once-tests", Guid.NewGuid().ToString("N"));
    readonly Spawner spawner = new();
    readonly Guid request = Guid.NewGuid();
    DateTimeOffset now = new(2026, 12, 12, 12, 0, 0, TimeSpan.Zero);
    HeadlessLaunch host = null!;
    InboxStore? store;
    int starts;

    public void Dispose()
    {
        store?.Dispose();
        if (Directory.Exists(root)) { Directory.Delete(root, true); }
    }

    // A host incarnation: the previous one's store is gone (disposed without completing anything), the keepers it spawned survive.
    HeadlessLaunch Restart()
    {
        store?.Dispose();
        store = OperatingSystem.IsWindows() ? InboxStore.Open(root, "acct", () => now) : InboxStore.Open(root, "acct", () => now, (key, _) => key);
        return host = new HeadlessLaunch(store, spawner, () => now);
    }

    // The keeper registers with whichever host is current, as its pipe would after a reattach.
    KeeperLaunch Keeper(Guid nonce, string identity = "keeper-1") =>
        new(request, nonce, identity, (r, n, k, _) => Task.FromResult(host.Register(r, n, k)), _ => { starts++; return Task.CompletedTask; });

    [Fact]
    public async Task A_crash_after_the_registration_commit_is_acked_on_retry_after_reattach_and_starts_once()
    {
        Restart();
        Assert.Equal(LaunchStatus.Starting, (await host.LaunchAsync(request)).Status);
        var keeper = Keeper(Assert.Single(spawner.Spawned).Nonce);
        store!.Fault = p => { if (p == "after-register") { throw new IOException("crash before ack"); } };
        await Assert.ThrowsAsync<IOException>(() => keeper.RegisterAsync());
        Assert.False(keeper.Started);
        Restart().Reattach();
        Assert.Null(await keeper.RegisterAsync());
        Assert.Null(await keeper.RegisterAsync()); // a replayed ack is not a new start
        Assert.Equal((true, 1), (keeper.Started, starts));
        var nonce = spawner.Spawned[0].Nonce;
        Assert.Equal(("stale-nonce", "wrong-keeper"), (host.Register(request, Guid.NewGuid(), "keeper-1"), host.Register(request, nonce, "keeper-2")));
        // #7424 (#7228 P3): the row joins the keeper and its session with a space, so a keeper identity with one is never registered.
        Assert.Equal("invalid-keeper", store.Register(request, nonce, "keeper 1"));
        // #7424 (#7313 P3): a store folder is the account's 32 hex digits, nothing else.
        Assert.True(InboxStore.IsStoreFolder("0123456789abcdef0123456789abcdef"));
        Assert.False(InboxStore.IsStoreFolder("0123456789abcdef0123456789abcde"));
        Assert.False(InboxStore.IsStoreFolder("0123456789abcdef0123456789abcdeg"));
        now += HeadlessLaunch.RegistrationGrace;
        Assert.Equal(0, await host.SweepAsync());
        Assert.Equal(LaunchStatus.Registered, (await host.LaunchAsync(request)).Status);
        Assert.Single(spawner.Spawned);
    }

    // An app update suspends a named keeper's row: its session stays the launch's and inbox-owned, the stopping keeper can never register
    // again, and only the keeper spawned at the resume's nonce takes the row back, re-acked for the same session. A failed load marks it.
    [Fact]
    public async Task A_suspended_launch_is_taken_back_only_by_the_resumed_keeper_and_a_failed_load_marks_it()
    {
        Restart();
        await host.LaunchAsync(request);
        var nonce = Assert.Single(spawner.Spawned).Nonce;
        var session = Guid.NewGuid().ToString("D");
        Assert.Null(await Keeper(nonce).RegisterAsync());
        Assert.False(store!.Suspend(request, "keeper-1")); // not named yet
        Assert.Null(store.NameSession(request, "keeper-1", session));
        Assert.False(store.Suspend(request, "keeper-2"));
        Assert.True(store.Suspend(request, "keeper-1"));
        Assert.Equal((true, false, session), (store.Launch(request)!.Suspended, store.Launch(request)!.Registered, store.Launch(request)!.Session));
        Assert.Equal((request, session), Assert.Single(store.SuspendedLaunches()));
        Assert.Equal([session], InboxStore.SuspendedSessions(Directory.GetFiles(root, "inbox.db", SearchOption.AllDirectories).Single()));
        Assert.Equal(request, store.LaunchOf(session));
        Assert.Equal("stale-nonce", store.Register(request, nonce, "keeper-1"));
        Assert.Equal(LaunchRow.SuspendedCode, store.NameSession(request, "keeper-1", session));
        Assert.Equal("invalid-keeper", store.Register(request, store.Launch(request)!.Nonce, "*"));
        var resumed = Guid.NewGuid();
        Assert.True(store.Resume(request, resumed));
        Assert.Null(store.Register(request, resumed, "keeper-3"));
        Assert.Null(store.Register(request, resumed, "keeper-3"));
        Assert.Equal("wrong-keeper", store.Register(request, resumed, "keeper-4"));
        Assert.Null(store.NameSession(request, "keeper-3", session));
        Assert.Equal("session-named", store.NameSession(request, "keeper-3", Guid.NewGuid().ToString("D")));
        Assert.False(store.Resume(request, Guid.NewGuid())); // registered again: not suspended
        Assert.True(store.Suspend(request, "keeper-3"));
        var again = Guid.NewGuid();
        Assert.True(store.Resume(request, again));
        Assert.False(store.FailResume(request, resumed));
        Assert.True(store.FailResume(request, again));
        Assert.Equal((true, session), (store.Launch(request)!.ResumeFailed, store.Launch(request)!.Session));
        Assert.Equal(LaunchRow.ResumeFailedCode, store.Register(request, again, "keeper-5"));
        Assert.Empty(store.SuspendedLaunches());
        // #6230: retention reads the store by path (any account's): a session failed to resume is still kept from archiving.
        Assert.Equal([session], InboxStore.SuspendedSessions(Directory.GetFiles(root, "inbox.db", SearchOption.AllDirectories).Single()));
        Assert.False(store.Resume(request, Guid.NewGuid()));
    }

    // #8458's threads: a stuck turn's suspension is undone only while it is exactly as taken. A resume that took the row meanwhile keeps its
    // nonce, and the old keeper is not registered again.
    [Fact]
    public async Task Undoing_a_suspension_never_takes_back_a_resume_started_meanwhile()
    {
        Restart();
        await host.LaunchAsync(request);
        var nonce = Assert.Single(spawner.Spawned).Nonce;
        Assert.Null(await Keeper(nonce).RegisterAsync());
        Assert.Null(store!.NameSession(request, "keeper-1", Guid.NewGuid().ToString("D")));
        Assert.True(store.Suspend(request, "keeper-1", out var suspended));
        var resumed = Guid.NewGuid();
        Assert.True(store.Resume(request, resumed));
        Assert.False(store.Unsuspend(request, "keeper-1", nonce, suspended));
        Assert.Equal((true, resumed), (store.Launch(request)!.Suspended, store.Launch(request)!.Nonce));
    }

    // Q8's P1-2 on #8458 over #8257: a resumed keeper that registered and never confirmed its load (loading) is suspended again at a fresh
    // nonce, so the next try resumes it and that keeper never registers again.
    [Fact]
    public async Task A_resume_whose_keeper_never_loaded_is_suspended_again()
    {
        Restart();
        await host.LaunchAsync(request);
        var nonce = Assert.Single(spawner.Spawned).Nonce;
        Assert.Null(await Keeper(nonce).RegisterAsync());
        Assert.Null(store!.NameSession(request, "keeper-1", Guid.NewGuid().ToString("D")));
        Assert.True(store.Suspend(request, "keeper-1"));
        var resumed = Guid.NewGuid();
        Assert.True(store.Resume(request, resumed));
        Assert.Null(store.Register(request, resumed, "keeper-2"));
        var fresh = Guid.NewGuid();
        Assert.True(store.Resuspend(request, resumed, fresh));
        Assert.Equal((true, fresh), (store.Launch(request)!.Suspended, store.Launch(request)!.Nonce));
        Assert.NotNull(store.Register(request, resumed, "keeper-2"));
        Assert.True(store.Resume(request, Guid.NewGuid()));
    }

    // #10271 review: a failed resume's cleanup re-nonces the suspended row only from the nonce it read, in the store's transaction, so it
    // never overwrites a newer attempt's nonce.
    [Fact]
    public async Task A_resume_from_a_stale_nonce_leaves_the_row_as_it_is()
    {
        Restart();
        await host.LaunchAsync(request);
        var nonce = Assert.Single(spawner.Spawned).Nonce;
        Assert.Null(await Keeper(nonce).RegisterAsync());
        Assert.Null(store!.NameSession(request, "keeper-1", Guid.NewGuid().ToString("D")));
        Assert.True(store.Suspend(request, "keeper-1"));
        var newer = Guid.NewGuid();
        Assert.True(store.Resume(request, newer));
        Assert.False(store.Resume(request, nonce, Guid.NewGuid()));
        Assert.Equal((true, newer), (store.Launch(request)!.Suspended, store.Launch(request)!.Nonce));
        var next = Guid.NewGuid();
        Assert.True(store.Resume(request, newer, next));
        Assert.Equal(next, store.Launch(request)!.Nonce);
    }

    // #8257 review: a resumed keeper's registration is persisted as loading until its keeper.session confirms the load, so after a host
    // restart the row is neither reported running nor named; recovery lists it, and a failed load is still marked from the resume's nonce.
    [Fact]
    public async Task A_resumed_keepers_load_stays_unconfirmed_across_a_restart_until_its_session_is_named()
    {
        Restart();
        await host.LaunchAsync(request);
        var nonce = Assert.Single(spawner.Spawned).Nonce;
        var session = Guid.NewGuid().ToString("D");
        Assert.Null(await Keeper(nonce).RegisterAsync());
        Assert.Null(store!.NameSession(request, "keeper-1", session));
        Assert.True(store.Suspend(request, "keeper-1"));
        var resumed = Guid.NewGuid();
        Assert.True(store.Resume(request, resumed));
        Assert.Equal("invalid-keeper", store.Register(request, resumed, "+keeper-2"));
        Assert.Null(store.Register(request, resumed, "keeper-2"));
        Restart();
        var row = store!.Launch(request)!;
        Assert.Equal((true, false, "keeper-2", session), (row.Loading, row.Registered, row.Keeper, row.Session));
        Assert.Equal(request, Assert.Single(store.LoadingLaunches()).Request);
        Assert.Empty(store.NamedKeepers());
        Assert.Equal(request, store.LaunchOf(session));
        Assert.Equal(LaunchStatus.Registered, host.Status(request).Status);
        Assert.Null(store.Register(request, resumed, "keeper-2"));
        Assert.Equal("wrong-keeper", store.NameSession(request, "keeper-3", session));
        Assert.Null(store.NameSession(request, "keeper-2", session));
        Assert.Equal((false, true), (store.Launch(request)!.Loading, store.Launch(request)!.Registered));
        Assert.Empty(store.LoadingLaunches());
        Assert.Equal([(request, "keeper-2", session)], store.NamedKeepers());
        Assert.True(store.Suspend(request, "keeper-2"));
        var again = Guid.NewGuid();
        Assert.True(store.Resume(request, again));
        Assert.Null(store.Register(request, again, "keeper-4"));
        Assert.True(store.FailResume(request, again));
        Assert.Equal((true, session), (store.Launch(request)!.ResumeFailed, store.Launch(request)!.Session));
        Assert.Empty(store.LoadingLaunches());
    }

    // Quality on #7642: a resume failure is marked only from a nonce a resume gave out, so a launch never suspended keeps its keeper; the
    // keeper a resume registered can be failed from that nonce. A suspended launch answers registered, a failed one resume-failed.
    [Fact]
    public async Task Only_a_resumes_nonce_fails_a_registered_launch()
    {
        Restart();
        await host.LaunchAsync(request);
        var nonce = Assert.Single(spawner.Spawned).Nonce;
        var session = Guid.NewGuid().ToString("D");
        Assert.Null(await Keeper(nonce).RegisterAsync());
        Assert.Null(store!.NameSession(request, "keeper-1", session));
        Assert.False(store.FailResume(request, nonce));
        Assert.True(store.Launch(request)!.Registered);
        Assert.True(store.Suspend(request, "keeper-1"));
        Assert.Equal(LaunchStatus.Registered, host.Status(request).Status);
        var resumed = Guid.NewGuid();
        Assert.True(store.Resume(request, resumed));
        Assert.Null(store.Register(request, resumed, "keeper-2"));
        Assert.True(store.FailResume(request, resumed));
        Assert.Equal((LaunchStatus.Refused, LaunchRow.ResumeFailedCode), (host.Status(request).Status, host.Status(request).Refused));
    }

    // Convert to headless: a typed session whose console has exited is adopted as a launch born suspended and inbox-owned, resumed like an
    // update's. A session any launch holds, or the inbox owns, is never adopted.
    [Fact]
    public async Task A_typed_session_is_adopted_suspended_once_and_resumed_like_an_updates()
    {
        Restart();
        var session = Guid.NewGuid().ToString("D");
        var adopt = Guid.NewGuid();
        Assert.Equal("bad-session", store!.Adopt(request, adopt, "not-a-session"));
        Assert.Null(store.Adopt(request, adopt, session));
        Assert.Equal((true, session, adopt), (store.Launch(request)!.Suspended, store.Launch(request)!.Session, store.Launch(request)!.Nonce));
        Assert.Equal(InputOwner.Inbox, store.OwnerOf(session));
        Assert.Equal((request, session), Assert.Single(store.SuspendedLaunches()));
        Assert.Equal("known-request", store.Adopt(request, Guid.NewGuid(), Guid.NewGuid().ToString("D")));
        Assert.Equal("session-named-elsewhere", store.Adopt(Guid.NewGuid(), Guid.NewGuid(), session));
        await host.LaunchAsync(request); // a known request: never spawned by a launch, only by its resume
        Assert.Empty(spawner.Spawned);

        var resumed = Guid.NewGuid();
        Assert.True(store.Resume(request, resumed));
        Assert.NotNull(store.Register(request, adopt, "keeper-0")); // resumed: the adopt nonce turned over
        Assert.Null(store.Register(request, resumed, "keeper-1"));
        Assert.Null(store.NameSession(request, "keeper-1", session));
        Assert.Equal(request, store.LaunchOf(session));

        var owned = Guid.NewGuid().ToString("D");
        Assert.Null(store.SetOwner(owned, InputOwner.Legacy, InputOwner.Inbox));
        Assert.Equal("session-owned", store.Adopt(Guid.NewGuid(), Guid.NewGuid(), owned));
    }

    // Headless resume of an ended headless session (ruling A, Eng m827 conditions 1, 3, 4): Adopt source the source launch gives it up and
    // births the new row suspended in one transaction, compared with the source's keeper column exactly as read. The input stays inbox-owned
    // and one launch names the session throughout. The old keeper is refused given-up; the new one is named only for the same session.
    [Fact]
    public async Task An_ended_headless_session_is_adopted_from_its_launch_in_one_transaction()
    {
        Restart();
        var session = await Named();
        var source = new AdoptSource(request, $"keeper-1 {session}");
        var resume = Guid.NewGuid();
        var nonce = Guid.NewGuid();
        Assert.Equal("stale-source", store!.Adopt(resume, nonce, session, source with { Keeper = $"keeper-2 {session}" }));
        Assert.Equal("stale-source", store.Adopt(resume, nonce, session, source with { Request = Guid.NewGuid() }));
        Assert.Equal("known-request", store.Adopt(request, nonce, session, source));
        Assert.Null(store.Launch(resume));

        Assert.Null(store.Adopt(resume, nonce, session, source));
        Assert.Equal((true, true, session), (store.Launch(request)!.GivenUp, store.Launch(resume)!.Suspended, store.Launch(resume)!.Session));
        Assert.Equal((resume, InputOwner.Inbox), (store.LaunchOf(session), store.OwnerOf(session)));
        Assert.Equal("stale-source", store.Adopt(Guid.NewGuid(), Guid.NewGuid(), session, source)); // given up: a second resume of it loses
        Assert.Equal(("given-up", "given-up"), (store.Register(request, spawner.Spawned[0].Nonce, "keeper-1"), store.NameSession(request, "keeper-1", session)));
        var resumed = Guid.NewGuid();
        Assert.True(store.Resume(resume, resumed));
        Assert.Null(store.Register(resume, resumed, "keeper-3"));
        Assert.Equal("session-named", store.NameSession(resume, "keeper-3", Guid.NewGuid().ToString("D")));
        Assert.Null(store.NameSession(resume, "keeper-3", session));
        Assert.Equal(resume, store.LaunchOf(session));

        var released = await Named(Guid.NewGuid());
        Assert.Null(store.SetOwner(released.Session, InputOwner.Inbox, InputOwner.Legacy));
        Assert.Equal("session-released", store.Adopt(Guid.NewGuid(), Guid.NewGuid(), released.Session, new(released.Request, $"keeper-1 {released.Session}")));
    }

    // Crash safety (m827 condition 3): a host stop before the adopt commits leaves the source launch as it was, still named and resumable; one
    // after it leaves the new row suspended with the session, which a later incarnation lists for resume. Never unowned, never named twice.
    [Fact]
    public async Task A_crash_on_either_side_of_the_adopt_commit_leaves_the_session_resumable_or_adopted()
    {
        Restart();
        var session = await Named();
        var source = new AdoptSource(request, $"keeper-1 {session}");
        var resume = Guid.NewGuid();
        store!.Fault = p => { if (p == "before-adopt-commit") { throw new IOException("host killed"); } };
        Assert.Throws<IOException>(() => store.Adopt(resume, Guid.NewGuid(), session, source));
        Restart();
        Assert.Equal((true, session, request), (store.Launch(request)!.Registered, store.Launch(request)!.Session, store.LaunchOf(session)));
        Assert.Null(store.Launch(resume));
        Assert.Equal(InputOwner.Inbox, store.OwnerOf(session));

        var nonce = Guid.NewGuid();
        store.Fault = p => { if (p == "after-adopt") { throw new IOException("host killed"); } };
        Assert.Throws<IOException>(() => store.Adopt(resume, nonce, session, source));
        Restart().Reattach();
        Assert.Equal((true, true, nonce), (store.Launch(request)!.GivenUp, store.Launch(resume)!.Suspended, store.Launch(resume)!.Nonce));
        Assert.Equal((resume, InputOwner.Inbox), (store.LaunchOf(session), store.OwnerOf(session)));
        Assert.Equal((resume, session), Assert.Single(store.SuspendedLaunches()));
        Assert.Equal("stale-source", store.Adopt(Guid.NewGuid(), Guid.NewGuid(), session, source));
    }

    // Idempotent replay (m827 condition 2): the same resume request while its row is still suspended turns the nonce over and spawns again; once
    // its keeper registered it answers registered; once failed, resume-failed. A different session under the same request is stale.
    [Fact]
    public async Task A_replayed_headless_resume_respawns_only_while_suspended()
    {
        Restart();
        var session = await Named();
        var source = new AdoptSource(request, $"keeper-1 {session}");
        var resume = Guid.NewGuid();
        var (first, nonce) = await host.ResumeEndedAsync(resume, session, source);
        Assert.Equal((LaunchStatus.Starting, nonce), (first.Status, spawner.Spawned[^1].Nonce));
        var (again, renewed) = await host.ResumeEndedAsync(resume, session, source);
        Assert.Equal((LaunchStatus.Starting, renewed, 3), (again.Status, spawner.Spawned[^1].Nonce, spawner.Spawned.Count));
        Assert.NotEqual(nonce, renewed);
        Assert.Equal("stale-nonce", store!.Register(resume, nonce!.Value, "keeper-3"));
        Assert.Equal("stale-source", (await host.ResumeEndedAsync(resume, Guid.NewGuid().ToString("D"), source)).Reply.Refused);
        Assert.Null(store.Register(resume, renewed!.Value, "keeper-3"));
        var registered = await host.ResumeEndedAsync(resume, session, source);
        Assert.Equal((LaunchStatus.Registered, (Guid?)null), (registered.Reply.Status, registered.Nonce));
        Assert.Equal(3, spawner.Spawned.Count);
        Assert.Null(store.NameSession(resume, "keeper-3", session));
        Assert.True(store.Suspend(resume, "keeper-3"));
        var failing = Guid.NewGuid();
        Assert.True(store.Resume(resume, failing));
        Assert.True(store.FailResume(resume, failing));
        var failed = (await host.ResumeEndedAsync(resume, session, source)).Reply;
        Assert.Equal((LaunchStatus.Refused, LaunchRow.ResumeFailedCode), (failed.Status, failed.Refused));
    }

    // The first keeper of an adopted resume registers at the adopt nonce before its session/load: if it then exits without keeper.session,
    // the row is marked resume-failed, so a replay never reports it as started.
    [Fact]
    public async Task An_adopted_resume_whose_keeper_registered_then_failed_to_load_is_marked_failed()
    {
        Restart();
        var session = await Named();
        var resume = Guid.NewGuid();
        var (_, nonce) = await host.ResumeEndedAsync(resume, session, new AdoptSource(request, $"keeper-1 {session}"));
        Assert.Null(store!.Register(resume, nonce!.Value, "keeper-2"));
        Assert.True(store.FailResume(resume, nonce.Value));
        var replay = (await host.ResumeEndedAsync(resume, session, new AdoptSource(request, $"keeper-1 {session}"))).Reply;
        Assert.Equal((LaunchStatus.Refused, LaunchRow.ResumeFailedCode), (replay.Status, replay.Refused));
    }

    // A headless launch at a fresh request whose keeper registered and named a session; its input is inbox-owned source the start.
    async Task<string> Named()
    {
        await host.LaunchAsync(request);
        Assert.Null(await Keeper(spawner.Spawned[^1].Nonce).RegisterAsync());
        var session = Guid.NewGuid().ToString("D");
        Assert.Null(store!.NameSession(request, "keeper-1", session));
        Assert.Equal(InputOwner.Inbox, store.OwnerOf(session));
        return session;
    }

    async Task<(Guid Request, string Session)> Named(Guid other)
    {
        await host.LaunchAsync(other);
        Assert.Null(store!.Register(other, spawner.Spawned[^1].Nonce, "keeper-1"));
        var session = Guid.NewGuid().ToString("D");
        Assert.Null(store.NameSession(other, "keeper-1", session));
        return (other, session);
    }

    // The keeper reconnect (Dec 14): a row a host restart left starting is given up after the grace, never replaced (its spawn parameters are
    // not persisted). Its late original is refused, its request answers host-restarted, and this incarnation's own launch is untouched.
    [Fact]
    public async Task A_row_left_starting_by_a_restart_is_given_up_after_the_grace_and_its_late_original_refused()
    {
        Restart();
        await host.LaunchAsync(request);
        var original = Keeper(spawner.Spawned[0].Nonce);
        var t0 = now;
        Restart().Reattach();
        var mine = Guid.NewGuid();
        await host.LaunchAsync(mine);
        now = t0 + HeadlessLaunch.RegistrationGrace - TimeSpan.FromTicks(1);
        Assert.Equal(0, await host.SweepAsync());
        now = t0 + HeadlessLaunch.RegistrationGrace;
        Assert.Equal(1, await host.SweepAsync());
        Assert.Equal(0, await host.SweepAsync());
        Assert.Equal(2, spawner.Spawned.Count);
        Assert.Equal(("given-up", false, 0), (await original.RegisterAsync(), original.Started, starts));
        Assert.Equal((LaunchStatus.Refused, "host-restarted"), (host.Status(request).Status, host.Status(request).Refused));
        Assert.Equal(LaunchStatus.Starting, host.Status(mine).Status);
    }

    [Fact]
    public async Task A_registration_before_the_grace_is_adopted_a_failed_spawn_keeps_one_row_and_launches_are_bounded()
    {
        Restart();
        spawner.Fail = true;
        Assert.Equal(LaunchStatus.Starting, (await host.LaunchAsync(request)).Status);
        spawner.Fail = false;
        Assert.Equal(LaunchStatus.Starting, (await host.LaunchAsync(request)).Status);
        Assert.Single(spawner.Spawned);
        Restart().Reattach();
        Assert.Null(await Keeper(spawner.Spawned[0].Nonce).RegisterAsync()); // registers before the grace ends
        now += HeadlessLaunch.RegistrationGrace;
        Assert.Equal((0, 1), (await host.SweepAsync(), spawner.Spawned.Count));
        Assert.Null(store!.LaunchRoom());
        for (var i = 1; i < InboxStore.MaxLaunches; i++) { Assert.Equal(LaunchStatus.Starting, (await host.LaunchAsync(Guid.NewGuid())).Status); }
        // #7634: a caller reads the cap before it persists anything, as BeginLaunch then refuses.
        Assert.Equal("backpressure: launches", store.LaunchRoom());
        Assert.Equal(new LaunchReply(LaunchStatus.Refused, "backpressure: launches"), await host.LaunchAsync(Guid.NewGuid()));
    }

    // Owner (Dec 15): a launch is never refused for the store's bookkeeping. At the cap the oldest finished row (a session released, or a
    // given-up start) is pruned to make room; a row whose session the inbox still owns, or one still starting, is never pruned.
    [Fact]
    public async Task A_full_store_prunes_its_oldest_finished_row_and_refuses_only_when_every_row_is_live()
    {
        Restart();
        var ids = new List<Guid>();
        for (var i = 0; i < InboxStore.MaxLaunches; i++)
        {
            now += TimeSpan.FromSeconds(1);
            ids.Add(Guid.NewGuid());
            Assert.Equal(LaunchStatus.Starting, (await host.LaunchAsync(ids[^1])).Status);
        }
        string Named(int i, string keeper)
        {
            var session = Guid.NewGuid().ToString("D");
            Assert.Null(store!.Register(ids[i], spawner.Spawned[i].Nonce, keeper));
            Assert.Null(store.NameSession(ids[i], keeper, session));
            return session;
        }
        Named(0, "keeper-a");                                                                      // oldest, still inbox-owned: live
        Assert.Null(store!.SetOwner(Named(1, "keeper-b"), InputOwner.Inbox, InputOwner.Legacy));   // released: finished
        Assert.True(store.GiveUpStarting(ids[2], spawner.Spawned[2].Nonce));                        // given up: finished
        Assert.Null(store.LaunchRoom());
        Assert.Equal(LaunchStatus.Starting, (await host.LaunchAsync(Guid.NewGuid())).Status);
        Assert.Equal((true, false, true), (store.Launch(ids[0]) is not null, store.Launch(ids[1]) is not null, store.Launch(ids[2]) is not null));
        Assert.Equal(LaunchStatus.Starting, (await host.LaunchAsync(Guid.NewGuid())).Status);
        Assert.Null(store.Launch(ids[2]));
        Assert.Equal("backpressure: launches", store.LaunchRoom());
        Assert.Equal(new LaunchReply(LaunchStatus.Refused, "backpressure: launches"), await host.LaunchAsync(Guid.NewGuid()));
        Assert.NotNull(store.Launch(ids[0]));
    }

    // A headless resume at the cap prunes the oldest finished row like a launch does, never its own live source row.
    [Fact]
    public async Task A_resume_at_the_cap_prunes_a_finished_row_and_keeps_its_source()
    {
        Restart();
        var session = await Named();
        var ids = new List<Guid>();
        for (var i = 1; i < InboxStore.MaxLaunches; i++)
        {
            now += TimeSpan.FromSeconds(1);
            ids.Add(Guid.NewGuid());
            Assert.Equal(LaunchStatus.Starting, (await host.LaunchAsync(ids[^1])).Status);
        }
        var source = new AdoptSource(request, $"keeper-1 {session}");
        Assert.Equal("backpressure: launches", store!.Adopt(Guid.NewGuid(), Guid.NewGuid(), session, source));
        Assert.True(store.GiveUpStarting(ids[0], spawner.Spawned[1].Nonce));
        var resume = Guid.NewGuid();
        Assert.Null(store.Adopt(resume, Guid.NewGuid(), session, source));
        Assert.Equal((false, true, true), (store.Launch(ids[0]) is not null, store.Launch(request)!.GivenUp, store.Launch(resume)!.Suspended));
    }

    // A sweep that fails after a give-up commits resumes on the next call, and gives each row up once.
    [Fact]
    public async Task A_sweep_failing_after_a_give_up_resumes_and_gives_each_row_up_once()
    {
        Restart();
        await host.LaunchAsync(request);
        var second = Guid.NewGuid();
        await host.LaunchAsync(second);
        Restart().Reattach();
        now += HeadlessLaunch.RegistrationGrace;
        store!.Fault = p => { if (p == "after-give-up") { throw new IOException("store failed"); } };
        await Assert.ThrowsAsync<IOException>(() => host.SweepAsync());
        store.Fault = null;
        Assert.Equal(1, await host.SweepAsync());
        Assert.Equal(0, await host.SweepAsync());
        Assert.Equal(("host-restarted", "host-restarted"), (host.Status(request).Refused, host.Status(second).Refused));
        Assert.Equal(2, spawner.Spawned.Count);
    }

    // The v2-to-v3 migration charges the larger bootstrap; a store it would push over the DB cap stays version 2, unopened.
    [Fact]
    public void A_migration_past_the_db_cap_is_refused_and_the_store_stays_version_2()
    {
        Restart();
        var db = store!.Usage().Db;
        store.Dispose();
        store = null;
        var file = Directory.GetFiles(root, "inbox.db", SearchOption.AllDirectories).Single();
        object? Sql(string text)
        {
            using var c = new SqliteConnection($"Data Source={file};Pooling=False");
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = text;
            return cmd.ExecuteScalar();
        }
        Sql("DROP TABLE launches; PRAGMA user_version=2;");
        var tight = StoreLimits.Default with { Db = db - 1 };
        Assert.Equal("backpressure: migration", Assert.Throws<StoreBackpressureException>(() => OperatingSystem.IsWindows()
            ? InboxStore.Open(root, "acct", () => now, tight) : InboxStore.Open(root, "acct", () => now, (key, _) => key, tight)).Message);
        Assert.Equal(2L, Sql("PRAGMA user_version"));
    }

    // New launch custody backpressures at the admission threshold: a pinned reader holding the WAL there refuses it with no row and no spawn.
    [Fact]
    public async Task A_new_launch_under_wal_pressure_is_refused_with_no_row_and_no_spawn()
    {
        Restart();
        store!.Dispose();
        var file = Directory.GetFiles(root, "inbox.db", SearchOption.AllDirectories).Single();
        var limits = StoreLimits.Default with { WalBackpressure = 256L << 10 };
        store = OperatingSystem.IsWindows() ? InboxStore.Open(root, "acct", () => now, limits) : InboxStore.Open(root, "acct", () => now, (key, _) => key, limits);
        host = new HeadlessLaunch(store, spawner, () => now);
        using (var reader = new SqliteConnection($"Data Source={file};Pooling=False"))
        {
            reader.Open();
            using var snapshot = reader.BeginTransaction(deferred: true);
            using (var q = reader.CreateCommand()) { (q.Transaction, q.CommandText) = (snapshot, "SELECT count(*) FROM operations"); q.ExecuteScalar(); }
            using (var w = new SqliteConnection($"Data Source={file};Pooling=False"))
            { w.Open(); using var cmd = w.CreateCommand(); cmd.CommandText = "CREATE TABLE pad(x BLOB); INSERT INTO pad VALUES(randomblob(300000));"; cmd.ExecuteNonQuery(); }
            Assert.Equal(new LaunchReply(LaunchStatus.Refused, "backpressure: wal"), await host.LaunchAsync(request));
            Assert.Equal((0, (LaunchRow?)null), (spawner.Spawned.Count, store.Launch(request)));
        }
        Assert.True(SpinWait.SpinUntil(() => store.Usage().Wal < limits.WalBackpressure - InboxStore.LaunchWal, 5_000)); // the retried checkpoint
        Assert.Equal(LaunchStatus.Starting, (await host.LaunchAsync(request)).Status);
        Assert.Single(spawner.Spawned);
    }

    // The v2-to-v3 step takes the maintenance WAL reservation like a migration batch: a pinned reader blocking the checkpoint refuses it.
    [Fact]
    public void A_migration_without_maintenance_wal_headroom_is_refused_and_the_store_stays_version_2()
    {
        Restart();
        store!.Dispose();
        store = null;
        var file = Directory.GetFiles(root, "inbox.db", SearchOption.AllDirectories).Single();
        object? Sql(SqliteConnection c, string text) { using var cmd = c.CreateCommand(); cmd.CommandText = text; return cmd.ExecuteScalar(); }
        using (var c = new SqliteConnection($"Data Source={file};Pooling=False")) { c.Open(); Sql(c, "DROP TABLE launches; PRAGMA user_version=2;"); }
        var limits = StoreLimits.Default with { WalBackpressure = InboxStore.MaintenanceWal + (256L << 10) };
        InboxStore Open() => OperatingSystem.IsWindows() ? InboxStore.Open(root, "acct", () => now, limits) : InboxStore.Open(root, "acct", () => now, (key, _) => key, limits);
        using (var reader = new SqliteConnection($"Data Source={file};Pooling=False"))
        {
            reader.Open();
            using var snapshot = reader.BeginTransaction(deferred: true);
            using (var q = reader.CreateCommand()) { (q.Transaction, q.CommandText) = (snapshot, "SELECT count(*) FROM operations"); q.ExecuteScalar(); }
            using (var w = new SqliteConnection($"Data Source={file};Pooling=False")) { w.Open(); Sql(w, "CREATE TABLE pad(x BLOB); INSERT INTO pad VALUES(randomblob(600000));"); }
            Assert.Equal("backpressure: migration", Assert.Throws<StoreBackpressureException>(Open).Message);
            using var check = new SqliteConnection($"Data Source={file};Pooling=False");
            check.Open();
            Assert.Equal((2L, 0L), ((long)Sql(check, "PRAGMA user_version")!, (long)Sql(check, "SELECT count(*) FROM sqlite_schema WHERE name = 'launches'")!));
        }
        using var migrated = Open();
        Assert.Equal((object)6L, migrated.Pragma("user_version"));
    }

    // The keeper reconnect (MESSAGING and LANE-NATIVE, Dec 14): a row still starting at a host restart is given up, never replaced, since its
    // spawn parameters are not persisted. The row stays, so the request never starts again, and a late original is refused.
    [Fact]
    public async Task A_row_given_up_after_a_restart_refuses_its_request_its_late_original_and_a_second_give_up()
    {
        Restart();
        await host.LaunchAsync(request);
        var nonce = spawner.Spawned[0].Nonce;
        Restart().Reattach();
        Assert.True(store!.GiveUpStarting(request, nonce));
        Assert.False(store.GiveUpStarting(request, nonce));
        Assert.Equal((LaunchStatus.Refused, "host-restarted"), ((await host.LaunchAsync(request)).Status, host.Status(request).Refused));
        Assert.Single(spawner.Spawned);
        Assert.Equal(("given-up", "given-up"), (host.Register(request, nonce, "keeper-1"), host.CommitSession(request, "keeper-1", Guid.NewGuid().ToString("D"))));
        Assert.Empty(store.StartingLaunches());
        Restart().Reattach(); // persisted: a later incarnation neither sweeps it nor forgets it
        Assert.Equal("host-restarted", host.Status(request).Refused);
    }

    [Fact]
    public async Task A_registration_or_a_replaced_nonce_wins_over_a_give_up()
    {
        Restart();
        await host.LaunchAsync(request);
        var nonce = spawner.Spawned[0].Nonce;
        Assert.False(store!.GiveUpStarting(request, Guid.NewGuid()));
        Assert.Null(host.Register(request, nonce, "keeper-1"));
        Assert.False(store.GiveUpStarting(request, nonce));
        Assert.Equal(LaunchStatus.Registered, host.Status(request).Status);
        var other = Guid.NewGuid();
        await host.LaunchAsync(other);
        var old = spawner.Spawned[1].Nonce;
        Assert.True(store.ReplaceNonce(other, old, Guid.NewGuid()));
        Assert.False(store.GiveUpStarting(other, old));
        Assert.Equal(LaunchStatus.Starting, host.Status(other).Status);
    }

    sealed class Spawner : IKeeperSpawner
    {
        public readonly List<(Guid Request, Guid Nonce)> Spawned = [];
        public bool Fail;
        public Task SpawnAsync(Guid requestId, Guid nonce, CancellationToken ct)
        {
            Spawned.Add((requestId, nonce));
            return Fail ? throw new IOException("spawn failed") : Task.CompletedTask;
        }
    }
}
