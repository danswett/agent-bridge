using System.Text.Json;
using AgentBridge.Host;
using AgentBridge.Host.Core;
using AgentBridge.Host.Delivery.Launch;
using AgentBridge.Host.Fleet;
using AgentBridge.Protocol;
using Xunit;

// Owner 13:4x (Dec 12): a fleet launch naming a catalog seat role claims that seat once its session registers on this host.
public sealed class RoleSeatLaunchHookTests
{
    sealed class Launcher : ISessionLauncher
    {
        public event Action<Guid, string>? RequestRegistered;
        public event Action<Guid>? RequestFailed;
        public event Action<Guid, string?>? RequestFollowingEnded;
        public void Register(Guid key, string session) => RequestRegistered?.Invoke(key, session);
        public void Fail(Guid key) => RequestFailed?.Invoke(key);
        public void EndFollowing(Guid key) => RequestFollowingEnded?.Invoke(key, null);
        public bool Available => true;
        public Task<LaunchOptions> OptionsAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<LaunchResult> LaunchAsync(LaunchRequest request, string peer, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    sealed class Seats
    {
        public readonly List<(string Role, string Class, string Session, string Activation)> Claims = [];
        public Func<(string? Error, int Epoch)> Answer = () => (null, 1);
        public Task<(string? Error, int Epoch)> ClaimAsync(string roleName, string roleClass, string sessionId, string activationId, CancellationToken ct)
        { lock (Claims) { Claims.Add((roleName, roleClass, sessionId, activationId)); } return Task.FromResult(Answer()); }
        public int Recovered;
        public Task<(string? Error, int Epoch)> RecoverAsync(string roleName, string roleClass, string sessionId, string activationId, CancellationToken ct)
        { Interlocked.Increment(ref Recovered); return ClaimAsync(roleName, roleClass, sessionId, activationId, ct); }
    }

    const string Session = "77777777-7777-4777-8777-777777777777";

    [Theory]
    [InlineData("started")]
    [InlineData("late")]
    [InlineData("follow-ended")]
    [InlineData("failed")]
    [InlineData("unseated")]
    [InlineData("unavailable")]
    public async Task A_seat_role_is_claimed_once_for_the_session_that_registered_and_never_fails_the_launch(string mode)
    {
        var (launcher, seats, log) = (new Launcher(), new Seats(), new List<string>());
        if (mode == "unavailable") { seats.Answer = () => throw new IOException("relay down"); }
        if (mode == "unseated") { seats.Answer = () => ("held", 0); }
        var key = Guid.NewGuid();
        var request = new LaunchRequest { Request = key.ToString("D"), Agent = "copilot", FleetName = "w", SeatRole = "lane-native", SeatClass = "builder" };
        var hook = new RoleSeatLaunchHook(launcher, seats.ClaimAsync, l => { lock (log) { log.Add(l); } }, _ => Task.CompletedTask);
        var result = await hook.Wrap((_, _, start) => start())(request, "agent:x", () => Task.FromResult(mode switch
        {
            "late" or "follow-ended" => new LaunchResult(LaunchOutcome.Unconfirmed) { Session = Session },
            "failed" => new LaunchResult(LaunchOutcome.Failed, "closed"),
            _ => new LaunchResult(LaunchOutcome.Started) { Session = Session },
        }));
        Assert.Equal(mode switch { "late" or "follow-ended" => LaunchOutcome.Unconfirmed, "failed" => LaunchOutcome.Failed, _ => LaunchOutcome.Started }, result.Outcome);
        if (mode is "late" or "follow-ended") { Assert.Empty(seats.Claims); }
        // Following ended unregistered: a registration seen later is not this launch's, so it claims nothing.
        if (mode == "follow-ended") { launcher.EndFollowing(key); }
        launcher.Register(key, Session);   // a second (or late) registration claims nothing more
        if (mode is "failed" or "follow-ended") { Assert.Empty(seats.Claims); return; }
        // An unavailable claim is retried (it may have committed), always with the one activation.
        var only = mode == "unavailable" ? seats.Claims[^1] : Assert.Single(seats.Claims);
        if (mode == "unavailable") { Assert.Equal(12, seats.Claims.Count); Assert.Single(seats.Claims.Distinct()); }
        Assert.Equal(("lane-native", "builder", Session), (only.Role, only.Class, only.Session));
        // A canonical v4 activation id of its own, never the (possibly derived) launch key.
        Assert.True(Guid.TryParseExact(only.Activation, "D", out var activation) && activation.Version == 4 && activation != key);
        lock (log)
        {
            Assert.Single(log, l => l.StartsWith("role seat: role=lane-native session=77777777", StringComparison.Ordinal)
                && l.Contains(mode switch { "unseated" => "not claimed (held)", "unavailable" => "not claimed (unavailable", _ => "claimed epoch=1" }, StringComparison.Ordinal));
        }
    }

    // The relay refuses "not-allowed" until the host's registry publishes the session, so the hook retries; it gives up unseated.
    [Theory]
    [InlineData(3, "claimed epoch=1", 3)]
    [InlineData(99, "not claimed (not-allowed)", 12)]
    public async Task A_claim_refused_until_the_session_is_published_is_retried(int refusals, string logged, int claims)
    {
        var (launcher, seats, log, waits) = (new Launcher(), new Seats(), new List<string>(), new List<TimeSpan>());
        var answered = 0;
        seats.Answer = () => ++answered < refusals ? ("not-allowed", 0) : (null, 1);
        var key = Guid.NewGuid();
        var hook = new RoleSeatLaunchHook(launcher, seats.ClaimAsync, log.Add, wait => { waits.Add(wait); return Task.CompletedTask; });
        var result = await hook.Wrap((_, _, start) => start())(
            new LaunchRequest { Request = key.ToString("D"), FleetName = "w", SeatRole = "sre", SeatClass = "lead" }, "agent:x",
            () => Task.FromResult(new LaunchResult(LaunchOutcome.Started) { Session = Session }));
        Assert.Equal(LaunchOutcome.Started, result.Outcome);
        Assert.Equal(claims, seats.Claims.Count);
        Assert.All(waits, w => Assert.Equal(RoleSeatLaunchHook.RetryEvery, w));
        Assert.Single(seats.Claims.Select(c => c.Activation).Distinct());
        Assert.Contains(logged, Assert.Single(log), StringComparison.Ordinal);
    }

    // Succession (roster-seats-phase1.md): the seat a session took here is ended once that exact process ends, and resent until
    // the relay confirms; a refused claim, or a session with no exact process, never sends an end.
    [Theory]
    [InlineData("confirmed", null, 1)]
    [InlineData("resent", null, 3)]
    [InlineData("already-gone", "stale", 1)]
    [InlineData("unseated", null, 0)]
    [InlineData("no-process", null, 0)]
    [InlineData("exits-while-claiming", null, 1)]
    public async Task A_claimed_seat_is_ended_when_its_exact_process_ends_and_resent_until_confirmed(string mode, string? last, int ends)
    {
        var (launcher, seats, log, waits) = (new Launcher(), new Seats(), new List<string>(), new List<TimeSpan>());
        if (mode == "unseated") { seats.Answer = () => ("held", 0); }
        var bound = new SessionProcess(4242, DateTimeOffset.UnixEpoch.AddDays(1));
        var checks = 0;
        var ended = new List<(string Role, string Session)>();
        var answers = mode == "resent" ? new Queue<string?>(["unavailable", "not-allowed", last]) : new Queue<string?>([last]);
        var done = new TaskCompletionSource();
        var hook = new RoleSeatLaunchHook(launcher, seats.ClaimAsync, l => { lock (log) { log.Add(l); } if (l.Contains("seat ended", StringComparison.Ordinal) || l.Contains("no exact process", StringComparison.Ordinal)) { done.TrySetResult(); } },
            wait => { lock (waits) { waits.Add(wait); } return Task.CompletedTask; },
            end: (role, session, _, _) => { ended.Add((role, session)); return Task.FromResult(answers.Dequeue()); },
            // exits-while-claiming: the session's process is gone from lookup once the claim is under way, yet its end is still reported.
            processOf: id => mode == "no-process" || id != Session || (mode == "exits-while-claiming" && seats.Claims.Count > 0) ? null : bound,
            processEnded: p => { Assert.Equal(bound, p); return ++checks >= 3; });
        var key = Guid.NewGuid();
        await hook.Wrap((_, _, start) => start())(new LaunchRequest { Request = key.ToString("D"), FleetName = "w", SeatRole = "sre", SeatClass = "lead" }, "agent:x",
            () => Task.FromResult(new LaunchResult(LaunchOutcome.Started) { Session = Session }));
        if (mode != "unseated") { await done.Task.WaitAsync(TimeSpan.FromSeconds(10)); }
        Assert.Equal(ends, ended.Count);
        Assert.All(ended, e => Assert.Equal(("sre", Session), e));
        if (ends == 0) { return; }
        lock (waits) { Assert.Equal(2, waits.Count(w => w == RoleSeatLaunchHook.WatchEvery)); Assert.Equal(ends - 1, waits.Count(w => w == RoleSeatLaunchHook.RetryEvery)); }
        lock (log) { Assert.Single(log, l => l.Contains($"seat ended ({last ?? "confirmed"})", StringComparison.Ordinal)); }
    }

    // A claim whose reply is lost ("unavailable") may have committed: it is retried with the same activation (the client adopts a
    // committed claim), and if it never settles the exact process is still watched, its end bound to that activation.
    [Theory]
    [InlineData(2, "claimed epoch=1", "unavailable")]
    [InlineData(99, "not claimed (unavailable)", "unavailable")]
    [InlineData(99, "not claimed (unknown)", "unknown")]
    public async Task A_claim_with_a_lost_reply_is_retried_and_its_exit_still_ends_the_seat(int lost, string logged, string refusal)
    {
        var (launcher, seats, log) = (new Launcher(), new Seats(), new List<string>());
        var answered = 0;
        seats.Answer = () => ++answered <= lost ? (refusal, 0) : (null, 1);
        var ended = new List<string>();
        var done = new TaskCompletionSource();
        var bound = new SessionProcess(4242, DateTimeOffset.UnixEpoch.AddDays(1));
        var hook = new RoleSeatLaunchHook(launcher, seats.ClaimAsync, l => { lock (log) { log.Add(l); } if (l.Contains("seat ended", StringComparison.Ordinal)) { done.TrySetResult(); } },
            _ => Task.CompletedTask, end: (_, _, activation, _) => { ended.Add(activation); return Task.FromResult<string?>(null); },
            processOf: _ => bound, processEnded: _ => true);
        await hook.Wrap((_, _, start) => start())(new LaunchRequest { Request = Guid.NewGuid().ToString("D"), FleetName = "w", SeatRole = "sre", SeatClass = "lead" }, "agent:x",
            () => Task.FromResult(new LaunchResult(LaunchOutcome.Started) { Session = Session }));
        await done.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(Math.Min(lost + 1, 12), seats.Claims.Count);
        var activation = Assert.Single(seats.Claims.Select(c => c.Activation).Distinct());
        Assert.Equal([activation], ended);
        lock (log) { Assert.Single(log, l => l.Contains(logged, StringComparison.Ordinal)); }
    }

    [Fact]
    public async Task A_launch_without_a_seat_role_claims_nothing()
    {
        var (launcher, seats) = (new Launcher(), new Seats());
        var key = Guid.NewGuid();
        var hook = new RoleSeatLaunchHook(launcher, seats.ClaimAsync, _ => { });
        await hook.Wrap((_, _, start) => start())(new LaunchRequest { Request = key.ToString("D"), FleetName = "w" }, "agent:x",
            () => Task.FromResult(new LaunchResult(LaunchOutcome.Started) { Session = Session }));
        launcher.Register(key, Session);
        Assert.Empty(seats.Claims);
    }

    // #8601: the seat a launch took here is recorded in the host's profile folder, so a restarted host restores it. A session still
    // running is claimed again under its own activation (the client renews it, or retakes a merely lapsed binding) and its exit is
    // watched; one whose exact process ended while the host was down is ended, never claimed. Never a record of another host or a
    // damaged file, and never an end inferred from absence (the restarted host has not discovered the session yet). A claim the
    // relay refuses for good (another activation holds the seat) drops the record and ends nothing. A record without its process's exact
    // start time is never trusted (the file is kept, nothing restored or ended), and a claim whose reply was lost when the host stopped is
    // already recorded, so the restart claims it again and watches its exit. A restart only recovers (#8628 D9/D14): its own binding
    // quiesced for a handoff keeps the record and the exit watch; one the relay reports gone drops it, even after a lost reply.
    [Theory]
    [InlineData("no-start-time")]
    [InlineData("lost-reply")]
    [InlineData("running")]
    [InlineData("exited")]
    [InlineData("other-host")]
    [InlineData("other-activation")]
    [InlineData("damaged")]
    [InlineData("other-account")]
    [InlineData("inconclusive-exited")]
    [InlineData("slow-publish")]
    [InlineData("moved-before-end")]
    [InlineData("quiesced")]
    [InlineData("gone-after-lost")]
    public async Task A_restarted_host_restores_the_seats_its_launches_claimed(string mode)
    {
        var folder = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var seats = new Seats();
            var ended = new List<string>();
            var bound = new SessionProcess(4242, DateTimeOffset.UnixEpoch.AddDays(1));
            var exited = false;
            if (mode is "lost-reply" or "gone-after-lost") { seats.Answer = () => ("unavailable", 0); }
            var signedIn = "acct-a https://relay-a/";
            RoleSeatLaunchHook.End end = (_, _, activation, _) => { lock (ended) { ended.Add(activation); } return Task.FromResult<string?>(null); };
            var before = new RoleSeatLaunchHook(new Launcher(), seats.ClaimAsync, _ => { }, _ => new TaskCompletionSource().Task,
                end: end, processOf: _ => bound, processEnded: _ => exited, records: new RoleSeatRecords(folder, _ => { }), device: "dev-a", scope: () => signedIn);
            await before.Wrap((_, _, start) => start())(
                new LaunchRequest { Request = Guid.NewGuid().ToString("D"), FleetName = "w", SeatRole = "engineering", SeatClass = "engineering" }, "agent:x",
                () => Task.FromResult(new LaunchResult(LaunchOutcome.Started) { Session = Session }));
            var activation = Assert.Single(seats.Claims).Activation;
            Assert.Equal(new RoleSeatRecord("engineering", "engineering", Session, activation, "dev-a", mode is "lost-reply" or "gone-after-lost" ? 0 : 1, 4242, bound.StartedAt!.Value, "acct-a https://relay-a/"),
                Assert.Single(new RoleSeatRecords(folder, _ => { }).All()));
            var file = Path.Combine(folder, RoleSeatRecords.FileName);
            if (mode == "damaged") { File.WriteAllText(file, "[{\"role\":"); }
            if (mode == "no-start-time")
            {
                var rows = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(file))!.AsArray();
                rows[0]!.AsObject().Remove("startedAt");
                File.WriteAllText(file, rows.ToJsonString());
            }
            var kept = File.ReadAllText(file);

            // The host restarts: a new hook over the same folder; the old one's watch is gone with its process.
            exited = mode == "exited";
            if (mode == "other-account") { signedIn = "acct-b https://relay-a/"; }
            var answered = 0;
            // slow-publish: the relay refuses "not-allowed" well past a launch's retry window before the session is published.
            seats.Answer = mode == "other-activation" ? () => ("held", 0) : mode == "quiesced" ? () => ("quiesced", 0)
                : mode == "gone-after-lost" ? () => ++answered == 1 ? ("unavailable", 0) : ("gone", 0) : mode == "slow-publish" ? () => ++answered <= 15 ? ("not-allowed", 0) : (null, 2) : () => (null, 2);
            var (log, probes, waits) = (new List<string>(), 0, 0);
            var after = new RoleSeatLaunchHook(new Launcher(), seats.ClaimAsync, l => { lock (log) { log.Add(l); } }, _ =>
                {
                    if (mode == "moved-before-end") { signedIn = "acct-b https://relay-a/"; }
                    // gone-after-lost: the process keeps running; a bound only so a wrongly kept watch ends rather than spins.
                    if (mode is not ("slow-publish" or "gone-after-lost") || seats.Claims.Count > 16 || ++waits > 50) { exited = true; }
                    return Task.CompletedTask;
                },
                // A different start time is another process: the one recorded has ended, as ProcessEnded answers. An inconclusive
                // probe (access denied) is neither.
                end: end, processOf: _ => null, processEnded: p => mode == "inconclusive-exited" && probes++ < 2 ? null : p == bound ? exited : true,
                records: new RoleSeatRecords(folder, l => { lock (log) { log.Add(l); } }), device: mode == "other-host" ? "dev-b" : "dev-a", scope: () => signedIn,
                recover: seats.RecoverAsync);
            await after.RestoreAsync().WaitAsync(TimeSpan.FromSeconds(10));

            Assert.Equal(mode switch { "running" or "other-activation" or "lost-reply" or "moved-before-end" or "quiesced" => 2, "gone-after-lost" => 3, "slow-publish" => 17, _ => 1 }, seats.Claims.Count);
            Assert.Equal(seats.Claims.Count - 1, seats.Recovered);
            Assert.All(seats.Claims, c => Assert.Equal(activation, c.Activation));
            Assert.Equal(mode is "running" or "exited" or "lost-reply" or "inconclusive-exited" or "slow-publish" or "quiesced" ? [activation] : [], ended);
            if (mode is "other-host" or "damaged" or "no-start-time" or "other-account") { Assert.Equal(kept, File.ReadAllText(file)); }
            else if (mode == "moved-before-end") { Assert.Single(new RoleSeatRecords(folder, _ => { }).All()); }
            else { Assert.Empty(new RoleSeatRecords(folder, _ => { }).All()); }
            lock (log)
            {
                Assert.Contains(log, l => l.Contains(mode switch
                {
                    "running" or "lost-reply" or "exited" or "slow-publish" or "quiesced" => "seat ended (confirmed)", "gone-after-lost" => "not claimed (gone)", "other-host" => "another host",
                    "other-activation" => "not claimed (held)", "other-account" => "another account or relay", "inconclusive-exited" => "process check inconclusive",
                    "moved-before-end" => "seat end left for its own", _ => "kept as found",
                }, StringComparison.Ordinal));
            }
        }
        finally { Directory.Delete(folder, recursive: true); }
    }
    // A claim whose exact process cannot be saved first (no process, or a full record file, never evicted for it) is never sent:
    // a restart could neither renew it nor report its holder's exit.
    [Theory]
    [InlineData("full")]
    [InlineData("no-process")]
    public async Task A_launch_whose_process_cannot_be_recorded_is_not_seated(string mode)
    {
        var folder = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var stamp = DateTimeOffset.UnixEpoch.AddDays(1);
            var records = new RoleSeatRecords(folder, _ => { });
            for (var i = 0; mode == "full" && i < 64; i++) { Assert.True(records.Put(new("r" + i, "lead", "s" + i, Guid.NewGuid().ToString("D"), "dev-a", 1, 100 + i, stamp, "acct-a relay"))); }
            var (seats, log) = (new Seats(), new List<string>());
            var hook = new RoleSeatLaunchHook(new Launcher(), seats.ClaimAsync, l => { lock (log) { log.Add(l); } }, _ => Task.CompletedTask,
                end: (_, _, _, _) => Task.FromResult<string?>(null), processOf: _ => mode == "no-process" ? null : new SessionProcess(4242, stamp),
                processEnded: _ => true, records: records, device: "dev-a", scope: () => "acct-a relay");
            await hook.Wrap((_, _, start) => start())(new LaunchRequest { Request = Guid.NewGuid().ToString("D"), FleetName = "w", SeatRole = "sre", SeatClass = "lead" }, "agent:x",
                () => Task.FromResult(new LaunchResult(LaunchOutcome.Started) { Session = Session }));
            Assert.Empty(seats.Claims);
            Assert.Equal(mode == "full" ? 64 : 0, records.All().Count);
            Assert.DoesNotContain(records.All(), r => r.Session == Session);
            lock (log) { Assert.Contains(log, l => l.Contains("its process could not be recorded", StringComparison.Ordinal)); }
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    // #8634: a claim still uncertain after its Attempts (the relay down at startup) keeps its record and is retried with backoff while
    // its exact process runs; retries stop once that process ends, and its end is still sent.
    [Theory]
    [InlineData(14, "claimed epoch=4 (settled late)", 15)]
    [InlineData(99, "process ended before the claim settled", 15)]
    public async Task An_uncertain_claim_is_retried_with_backoff_while_its_process_runs(int refusals, string logged, int claims)
    {
        var folder = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var bound = new SessionProcess(4242, DateTimeOffset.UnixEpoch.AddDays(1));
            var (seats, log, waits, ended, done) = (new Seats(), new List<string>(), new List<TimeSpan>(), new List<string>(), new TaskCompletionSource());
            var (settled, answered) = (false, 0);
            seats.Answer = () =>
            {
                if (++answered <= refusals) { return ("unavailable", 0); }
                settled = true;
                return (null, 4);
            };
            var hook = new RoleSeatLaunchHook(new Launcher(), seats.ClaimAsync, l => { lock (log) { log.Add(l); } if (l.Contains("seat ended", StringComparison.Ordinal)) { done.TrySetResult(); } },
                wait => { lock (waits) { waits.Add(wait); } return Task.CompletedTask; },
                end: (_, _, activation, _) => { lock (ended) { ended.Add(activation); } return Task.FromResult<string?>(null); },
                processOf: id => id == Session ? bound : null,
                // Runs until claimed; never claimed, it ends after the 15th claim.
                processEnded: p => p != bound || settled || seats.Claims.Count >= 15,
                records: new RoleSeatRecords(folder, _ => { }), device: "dev-a", scope: () => "acct-a relay");
            await hook.Wrap((_, _, start) => start())(new LaunchRequest { Request = Guid.NewGuid().ToString("D"), FleetName = "w", SeatRole = "sre", SeatClass = "lead" }, "agent:x",
                () => Task.FromResult(new LaunchResult(LaunchOutcome.Started) { Session = Session }));
            await done.Task.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.Equal(claims, seats.Claims.Count);
            var activation = Assert.Single(seats.Claims.Select(c => c.Activation).Distinct());
            Assert.Equal([activation], ended);
            Assert.Empty(new RoleSeatRecords(folder, _ => { }).All());
            var every = RoleSeatLaunchHook.RetryEvery;
            lock (waits)
            {
                TimeSpan[] backoff = refusals == 14 ? [every * 2, every * 4, every * 8] : [every * 2, every * 4, every * 8, every * 16];
                Assert.Equal([.. Enumerable.Repeat(every, 11), .. backoff], waits);
            }
            lock (log) { Assert.Contains(log, l => l.Contains(logged, StringComparison.Ordinal)); }
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    // #8679: an uncertain claim (the relay down at startup) that the relay then refuses for good while it settles late drops its
    // record at once, as a first refusal does: no end is sent, and a host restart while its process still runs would not restore it.
    [Fact]
    public async Task A_settling_claim_refused_for_good_drops_its_record_at_once()
    {
        var folder = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var bound = new SessionProcess(4242, DateTimeOffset.UnixEpoch.AddDays(1));
            var (seats, ended, done) = (new Seats(), new List<string>(), new TaskCompletionSource());
            var answered = 0;
            // Polled through the hook's own records, whose lock keeps a read from racing its file replace.
            var records = new RoleSeatRecords(folder, _ => { });
            seats.Answer = () => ++answered <= 13 ? ("unavailable", 0) : ("conflict", 0);
            var hook = new RoleSeatLaunchHook(new Launcher(), seats.ClaimAsync, l => { if (l.Contains("not claimed (conflict)", StringComparison.Ordinal)) { done.TrySetResult(); } },
                _ => Task.Delay(1),
                end: (_, _, activation, _) => { lock (ended) { ended.Add(activation); } return Task.FromResult<string?>(null); },
                processOf: id => id == Session ? bound : null,
                processEnded: p => p != bound,
                records: records, device: "dev-a", scope: () => "acct-a relay");
            await hook.Wrap((_, _, start) => start())(new LaunchRequest { Request = Guid.NewGuid().ToString("D"), FleetName = "w", SeatRole = "sre", SeatClass = "lead" }, "agent:x",
                () => Task.FromResult(new LaunchResult(LaunchOutcome.Started) { Session = Session })).WaitAsync(TimeSpan.FromSeconds(10));
            await done.Task.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.Equal(14, seats.Claims.Count);
            // Polled without blocking a pool thread, which the hook's remove may still be waiting for under a loaded run.
            for (var until = DateTime.UtcNow.AddSeconds(10); records.All().Count > 0 && DateTime.UtcNow < until;) { await Task.Delay(10); }
            Assert.Empty(records.All());
            Assert.Empty(ended);
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    // #8634: removing a record that is not there leaves the file untouched.
    [Fact]
    public void Records_skip_a_remove_that_changes_nothing()
    {
        var folder = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var records = new RoleSeatRecords(folder, _ => { });
            Assert.True(records.Put(new("role-0", "lead", Session, Guid.NewGuid().ToString("D"), "dev-a", 1, 4242, DateTimeOffset.UnixEpoch.AddDays(1), "acct-a relay")));
            var file = Path.Combine(folder, RoleSeatRecords.FileName);
            var old = DateTime.UtcNow.AddDays(-1);
            File.SetLastWriteTimeUtc(file, old);
            records.Remove("role-0", Session, Guid.NewGuid().ToString("D"));
            Assert.Equal(old, File.GetLastWriteTimeUtc(file));
            Assert.Single(records.All());
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    // A sign-in to another account or relay mid-claim: that relay holds none of this binding, so the claim stops and its record stays.
    [Fact]
    public async Task A_claim_stops_retrying_once_the_host_signs_in_elsewhere()
    {
        var folder = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var (seats, log, signedIn) = (new Seats(), new List<string>(), "acct-a relay");
            seats.Answer = () => ("unavailable", 0);
            var records = new RoleSeatRecords(folder, _ => { });
            var hook = new RoleSeatLaunchHook(new Launcher(), seats.ClaimAsync, l => { lock (log) { log.Add(l); } }, _ => { signedIn = "acct-b relay"; return Task.CompletedTask; },
                end: (_, _, _, _) => Task.FromResult<string?>(null), processOf: _ => new SessionProcess(4242, DateTimeOffset.UnixEpoch.AddDays(1)),
                processEnded: _ => true, records: records, device: "dev-a", scope: () => signedIn);
            await hook.Wrap((_, _, start) => start())(new LaunchRequest { Request = Guid.NewGuid().ToString("D"), FleetName = "w", SeatRole = "sre", SeatClass = "lead" }, "agent:x",
                () => Task.FromResult(new LaunchResult(LaunchOutcome.Started) { Session = Session }));
            Assert.Single(seats.Claims);
            Assert.Equal("acct-a relay", Assert.Single(records.All()).Scope);
            lock (log) { Assert.Contains(log, l => l.Contains("not claimed (moved)", StringComparison.Ordinal)); }
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    // The wire: seatRole is a role name and needs its catalog kind (displayRole); absent, the input binds exactly as before.
    [Theory]
    [InlineData(null, null, true)]
    [InlineData("lane-native", "builder", true)]
    [InlineData("lane-native", null, false)]
    [InlineData("not a role", "builder", false)]
    public void A_fleet_launch_input_carries_a_seat_role_only_with_its_kind(string? seat, string? kind, bool valid)
    {
        var input = new FleetLaunchInput(1, Guid.NewGuid(), Guid.Empty, "w", "App", "copilot", DisplayRole: kind, SeatRole: seat);
        var json = JsonSerializer.SerializeToElement(input, ProtocolJson.Options);
        Assert.Equal(seat is not null, json.TryGetProperty("seatRole", out _));
        if (valid) { Assert.Equal(seat, FleetGrantLaunch.Parse(json).SeatRole); }
        else { Assert.Null(FleetGrantLaunch.TryParse(json)); }
    }
}
