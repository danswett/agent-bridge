using System.Text.Json;
using AgentBridge.Host;
using AgentBridge.Host.Lite;
using AgentBridge.Transport.Tests;
using Microsoft.Extensions.Time.Testing;
using Xunit;

public partial class AgentLiteSenderTests
{
    [WindowsFact("sender custody uses DPAPI")]
    public async Task A_lost_response_stays_in_custody_after_a_day_restart_and_unrelated_submit()
    {
        var profile = Path.Combine(Path.GetTempPath(), "ab-outbox-" + Guid.NewGuid().ToString("N"));
        try
        {
            using var rig = new Rig();
            var clock = new FakeTimeProvider(DateTimeOffset.UnixEpoch.AddDays(1));
            var outbox = new LiteSenderOutbox(profile, clock);
            rig.Link.Reply = async (_, ct) => { await Task.Delay(Timeout.Infinite, ct); return null!; };
            var sender = new AgentLiteSender(rig.Mode, new CustodialLiteLink(rig.Link, outbox, clock),
                _ => true, () => rig.Signer, OwnStatic, null, TimeSpan.FromMilliseconds(200), TimeSpan.FromMilliseconds(20));
            var request = Guid.NewGuid();

            var outcome = await sender.SendAsync(Caller,
                new LiteSendInput(Other, "agent-b2", "retained work", Request: request.ToString("D")), default);

            Assert.Equal(LiteKind.Unconfirmed, outcome.Kind);
            var held = Assert.Single(outbox.ReadAll());
            clock.Advance(TimeSpan.FromHours(24) + TimeSpan.FromTicks(1));
            var restarted = new LiteSenderOutbox(profile, clock);
            var unrelated = held with { Request = Guid.NewGuid(), Text = "unrelated", At = clock.GetUtcNow() };
            Assert.True(restarted.Hold(unrelated));
            Assert.Contains(held, new LiteSenderOutbox(profile, clock).ReadAll());
            Assert.Equal(LiteSenderOutbox.Reused,
                Assert.Throws<LiteCustodyException>(() => restarted.Hold(held with { Text = "rebound" })).Code);
        }
        finally { if (Directory.Exists(profile)) { Directory.Delete(profile, true); } }
    }

    [WindowsFact("sender custody uses DPAPI")]
    public void Corrupt_retained_custody_still_consumes_a_count_slot_after_restart()
    {
        var profile = Path.Combine(Path.GetTempPath(), "ab-outbox-" + Guid.NewGuid().ToString("N"));
        try
        {
            var item = new LiteCustodyItem(Guid.NewGuid(), Other, Account, "agent-b2", "agent-a1",
                "retained work", "normal", null, null, DateTimeOffset.UnixEpoch);
            new LiteSenderOutbox(profile, maxItems: 1).Hold(item);
            var file = Path.Combine(profile, "lite-outbox", item.Request.ToString("N") + ".bin");
            File.WriteAllText(file, "corrupt");
            var restarted = new LiteSenderOutbox(profile, maxItems: 1);

            Assert.Equal(LiteSenderOutbox.Full,
                Assert.Throws<LiteCustodyException>(() => restarted.Hold(item with { Request = Guid.NewGuid() })).Code);
            Assert.Equal("corrupt", File.ReadAllText(file));
            Assert.Empty(restarted.ReadAll());
            Assert.Equal((1, new FileInfo(file).Length), restarted.ReadUsage());
            var renamed = Path.Combine(profile, "lite-outbox", "unreadable.bin");
            File.Move(file, renamed);
            Assert.Equal((1, new FileInfo(renamed).Length), restarted.ReadUsage());
            Assert.Equal(LiteSenderOutbox.Full,
                Assert.Throws<LiteCustodyException>(() => restarted.Hold(item with { Request = Guid.NewGuid() })).Code);
        }
        finally { if (Directory.Exists(profile)) { Directory.Delete(profile, true); } }
    }

    [WindowsFact("sender custody uses DPAPI")]
    public void Oversized_unreadable_custody_applies_byte_backpressure_without_deletion()
    {
        var profile = Path.Combine(Path.GetTempPath(), "ab-outbox-" + Guid.NewGuid().ToString("N"));
        try
        {
            var item = new LiteCustodyItem(Guid.NewGuid(), Other, Account, "agent-b2", "agent-a1",
                "retained work", "normal", null, null, DateTimeOffset.UnixEpoch);
            new LiteSenderOutbox(profile).Hold(item);
            var file = Path.Combine(profile, "lite-outbox", item.Request.ToString("N") + ".bin");
            using (var stream = new FileStream(file, FileMode.Open, FileAccess.Write)) { stream.SetLength(64L * 1024 * 1024); }
            var restarted = new LiteSenderOutbox(profile);

            Assert.Equal(LiteSenderOutbox.Full,
                Assert.Throws<LiteCustodyException>(() => restarted.Hold(item with { Request = Guid.NewGuid() })).Code);
            Assert.Equal(64L * 1024 * 1024, new FileInfo(file).Length);
            Assert.Equal((1, new FileInfo(file).Length), restarted.ReadUsage());
        }
        finally { if (Directory.Exists(profile)) { Directory.Delete(profile, true); } }
    }

    [WindowsFact("sender custody uses DPAPI")]
    public void Byte_capacity_allows_the_same_request_and_is_freed_only_by_explicit_release()
    {
        var profile = Path.Combine(Path.GetTempPath(), "ab-outbox-" + Guid.NewGuid().ToString("N"));
        try
        {
            var item = new LiteCustodyItem(Guid.NewGuid(), Other, Account, "agent-b2", "agent-a1",
                "retained work", "normal", null, null, DateTimeOffset.UnixEpoch);
            var original = new LiteSenderOutbox(profile);
            original.Hold(item);
            var bytes = original.ReadUsage().Bytes;
            var capped = new LiteSenderOutbox(profile, maxBytes: bytes);
            var next = item with { Request = Guid.NewGuid() };

            Assert.False(capped.Hold(item));
            Assert.Equal(LiteSenderOutbox.Full, Assert.Throws<LiteCustodyException>(() => capped.Hold(next)).Code);
            Assert.Equal(item, Assert.Single(capped.ReadAll()));
            capped.Release(item.Request);
            Assert.True(capped.Hold(next));
            Assert.Equal((1, bytes), capped.ReadUsage());
        }
        finally { if (Directory.Exists(profile)) { Directory.Delete(profile, true); } }
    }

    // #6809: a person sees what the outbox holds, unreadable debt included, on host.status. Hold and Release refresh the cached counts.
    [Fact]
    public void Host_status_shows_held_and_unreadable_sender_custody()
    {
        var profile = Path.Combine(Path.GetTempPath(), "ab-outbox-" + Guid.NewGuid().ToString("N"));
        try
        {
            var outbox = new LiteSenderOutbox(profile);
            var control = new HostControl(new HostControlOptions
            {
                Profile = "test", Folder = profile, Version = "0.1.0", Machine = new("test", "Test", "windows", "0.1.0"),
                Running = new(true), SignIn = (_, _, _) => throw new NotSupportedException(), SignedIn = (_, _) => { },
                Stop = () => { }, Restart = () => { }, SenderCustody = outbox.StatusLine,
            });
            Assert.Null(control.Status().SenderCustody);
            outbox.ReadUsage();
            File.WriteAllBytes(Path.Combine(profile, "lite-outbox", "damaged.bin"), new byte[1536 * 1024]);
            const string Debt = "Sender outbox: 1 held (1.5 MB), 1 unreadable";
            Assert.Equal(Debt, control.Status().SenderCustody);
            var item = new LiteCustodyItem(Guid.NewGuid(), Other, Account, "agent-b2", "agent-a1", "held", "normal", null, null, DateTimeOffset.UnixEpoch);
            if (OperatingSystem.IsWindows())
            {
                Assert.True(outbox.Hold(item));
                Assert.StartsWith("Sender outbox: 2 held (1.5 MB), 1 unreadable", control.Status().SenderCustody);
                outbox.Release(item.Request);
            }
            else { Assert.Equal(LiteSenderOutbox.Unwritable, Assert.Throws<LiteCustodyException>(() => outbox.Hold(item)).Code); }
            Assert.Equal(Debt, control.Status().SenderCustody);
            Assert.Equal(Debt + "; full, cross-machine sends are refused", new LiteSenderOutbox(profile, maxItems: 1).StatusLine());
        }
        finally { if (Directory.Exists(profile)) { Directory.Delete(profile, true); } }
    }

    // A crash mid-publish leaves a temp file: the next open reclaims it, and it never counts toward the caps.
    [Fact]
    public void An_orphan_temp_file_is_reclaimed_on_open_and_never_counts()
    {
        var profile = Path.Combine(Path.GetTempPath(), "ab-outbox-" + Guid.NewGuid().ToString("N"));
        try
        {
            new LiteSenderOutbox(profile).ReadUsage();
            var orphan = Path.Combine(profile, "lite-outbox", Guid.NewGuid().ToString("N") + ".bin." + Guid.NewGuid().ToString("N") + ".tmp");
            File.WriteAllBytes(orphan, new byte[1024]);
            var restarted = new LiteSenderOutbox(profile, maxItems: 1, maxBytes: 1024);

            Assert.Equal((0, 0L), restarted.ReadUsage());
            Assert.False(File.Exists(orphan));
            Assert.Null(restarted.StatusLine());
        }
        finally { if (Directory.Exists(profile)) { Directory.Delete(profile, true); } }
    }

    // #9847: an aged item is archived (never deleted) to make room, an in-flight or young item never is, and an unsettled idle one
    // tells its sender. The tick archives only at or above 75%, so a lone old item stays held (the test above).
    static LiteCustodyItem Aged(LiteSenderOutbox outbox, string profile, TimeSpan age, bool idle = false)
    {
        var item = new LiteCustodyItem(Guid.NewGuid(), Other, Account, "agent-b2", "agent-a1", "old", "normal", null, null, DateTimeOffset.UnixEpoch);
        Assert.True(outbox.Hold(item));
        if (idle) { outbox.Idle(item.Request); }
        File.SetLastWriteTimeUtc(Path.Combine(profile, "lite-outbox", item.Request.ToString("N") + ".bin"), DateTime.UtcNow - age);
        return item;
    }

    [WindowsFact("sender custody uses DPAPI")]
    public void A_full_outbox_archives_aged_items_and_tells_the_sender_of_an_abandoned_one()
    {
        var profile = Path.Combine(Path.GetTempPath(), "ab-outbox-" + Guid.NewGuid().ToString("N"));
        try
        {
            List<string> log = [];
            List<LiteCustodyItem> told = [];
            var outbox = new LiteSenderOutbox(profile, new FakeTimeProvider(DateTimeOffset.UtcNow), maxItems: 3) { Log = log.Add, Archived = told.Add };
            var kept = Aged(outbox, profile, TimeSpan.FromHours(25));
            var idle = Aged(outbox, profile, TimeSpan.FromDays(8), idle: true);
            var young = Aged(outbox, profile, TimeSpan.FromDays(6), idle: true);

            Assert.True(outbox.Hold(kept with { Request = Guid.NewGuid() }));
            Assert.Equal(2, outbox.ReadUsage().Count);
            Assert.True(outbox.IsIdle(young.Request));
            Assert.Equal(2, Directory.GetFiles(Path.Combine(profile, "lite-outbox-archive"), "*.bin").Length);
            Assert.Equal(idle.Request, Assert.Single(told).Request);
            Assert.Equal(2, log.Count(l => l.Contains("archived")));
            Assert.Contains(log, l => l.Contains(idle.Request.ToString("D")) && l.Contains("unsettled"));
            Assert.Contains("2 archived (1 abandoned)", outbox.StatusLine());

            var (output, error) = (new StringWriter(), new StringWriter());
            Assert.Equal(0, OutboxCommands.Run(["outbox", "status", "--json", "--profile", Path.GetFileName(profile)], Path.GetTempPath(), output, error));
            using var status = JsonDocument.Parse(output.ToString());
            Assert.Equal(2, status.RootElement.GetProperty("held").GetInt32());
            Assert.Equal(2, status.RootElement.GetProperty("archived").GetInt32());
            Assert.Equal(1, status.RootElement.GetProperty("abandoned").GetInt32());
            Assert.False(status.RootElement.GetProperty("full").GetBoolean());
        }
        finally { if (Directory.Exists(profile)) { Directory.Delete(profile, true); } }
    }

    [Fact]
    public void Outbox_status_reads_without_creating_a_folder_and_refuses_bad_arguments()
    {
        var root = Path.Combine(Path.GetTempPath(), "ab-outbox-" + Guid.NewGuid().ToString("N"));
        var (output, error) = (new StringWriter(), new StringWriter());

        Assert.Equal(0, OutboxCommands.Run(["outbox", "status", "--profile", "absent"], root, output, error));
        Assert.Contains("Held: 0/", output.ToString());
        Assert.Contains("Oldest held: none", output.ToString());
        Assert.False(Directory.Exists(root));
        Assert.Equal(2, OutboxCommands.Run(["outbox", "status", "--bogus"], root, output, error));
        Assert.Equal(2, OutboxCommands.Run(["outbox", "status", "--profile", "../x"], root, output, error));
        Assert.Contains("usage: " + OutboxCommands.Usage, error.ToString());
    }

    [WindowsFact("sender custody uses DPAPI")]
    public void A_full_outbox_never_archives_an_in_flight_or_young_item_and_still_refuses()
    {
        var profile = Path.Combine(Path.GetTempPath(), "ab-outbox-" + Guid.NewGuid().ToString("N"));
        try
        {
            var outbox = new LiteSenderOutbox(profile, new FakeTimeProvider(DateTimeOffset.UtcNow), maxItems: 3);
            var flying = Aged(outbox, profile, TimeSpan.FromDays(30));
            Aged(outbox, profile, TimeSpan.FromDays(6), idle: true);
            Aged(outbox, profile, TimeSpan.FromHours(23));
            outbox.InFlight = id => id == flying.Request;

            Assert.Equal(LiteSenderOutbox.Full,
                Assert.Throws<LiteCustodyException>(() => outbox.Hold(flying with { Request = Guid.NewGuid() })).Code);
            Assert.Equal(3, outbox.ReadUsage().Count);
            Assert.False(Directory.Exists(Path.Combine(profile, "lite-outbox-archive")));
        }
        finally { if (Directory.Exists(profile)) { Directory.Delete(profile, true); } }
    }

    [WindowsFact("sender custody uses DPAPI")]
    public void Crossing_three_quarters_warns_once_and_the_tick_archives_only_above_it()
    {
        var profile = Path.Combine(Path.GetTempPath(), "ab-outbox-" + Guid.NewGuid().ToString("N"));
        try
        {
            List<string> log = [];
            var outbox = new LiteSenderOutbox(profile, new FakeTimeProvider(DateTimeOffset.UtcNow), maxItems: 4) { Log = log.Add };
            var old = Aged(outbox, profile, TimeSpan.FromHours(25));
            Aged(outbox, profile, TimeSpan.FromHours(1));
            outbox.Reap();
            Assert.Equal(2, outbox.ReadUsage().Count);
            Assert.DoesNotContain("nearly full", outbox.StatusLine());

            Aged(outbox, profile, TimeSpan.FromHours(1));
            Assert.Contains("; nearly full (3/4)", outbox.StatusLine());
            Assert.Single(log, l => l.Contains("nearly full"));
            outbox.Reap();
            Assert.False(outbox.Holds(old.Request));
            Assert.Equal(2, outbox.ReadUsage().Count);
            Aged(outbox, profile, TimeSpan.FromHours(1));
            Assert.Equal(2, log.Count(l => l.Contains("nearly full")));
        }
        finally { if (Directory.Exists(profile)) { Directory.Delete(profile, true); } }
    }

    [WindowsFact("sender custody uses DPAPI")]
    public async Task A_send_still_in_flight_through_the_custodial_link_is_never_archived()
    {
        var profile = Path.Combine(Path.GetTempPath(), "ab-outbox-" + Guid.NewGuid().ToString("N"));
        using var cut = new CancellationTokenSource();
        try
        {
            using var rig = new Rig();
            var outbox = new LiteSenderOutbox(profile, maxItems: 1);
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            rig.Link.Reply = async (_, ct) => { entered.TrySetResult(); await Task.Delay(Timeout.Infinite, ct); return null!; };
            var sender = new AgentLiteSender(rig.Mode, new CustodialLiteLink(rig.Link, outbox),
                _ => true, () => rig.Signer, OwnStatic, null, TimeSpan.FromSeconds(60), TimeSpan.FromMilliseconds(20));
            var request = Guid.NewGuid();
            var send = sender.SendAsync(Caller, new LiteSendInput(Other, "agent-b2", "flying", Request: request.ToString("D")), cut.Token);
            Assert.Same(entered.Task, await Task.WhenAny(entered.Task, send).WaitAsync(TimeSpan.FromSeconds(30)));
            File.SetLastWriteTimeUtc(Path.Combine(profile, "lite-outbox", request.ToString("N") + ".bin"), DateTime.UtcNow - TimeSpan.FromDays(30));

            var item = new LiteCustodyItem(Guid.NewGuid(), Other, Account, "agent-b2", "agent-a1", "next", "normal", null, null, DateTimeOffset.UnixEpoch);
            Assert.Equal(LiteSenderOutbox.Full, Assert.Throws<LiteCustodyException>(() => outbox.Hold(item)).Code);
            Assert.True(outbox.Holds(request));
            cut.Cancel();
            try { await send; } catch (OperationCanceledException) { }
        }
        finally { cut.Cancel(); if (Directory.Exists(profile)) { Directory.Delete(profile, true); } }
    }

    [WindowsFact("sender custody uses DPAPI")]
    public async Task The_resend_tick_archives_aged_items_once_the_outbox_is_three_quarters_full()
    {
        var profile = Path.Combine(Path.GetTempPath(), "ab-outbox-" + Guid.NewGuid().ToString("N"));
        try
        {
            using var rig = new Rig();
            var outbox = new LiteSenderOutbox(profile, maxItems: 4);
            for (var i = 0; i < 3; i++) { Aged(outbox, profile, TimeSpan.FromHours(25)); }

            await new LiteSenderResend(Custodial(rig, outbox), () => [], reap: outbox.Reap).RunOnceAsync(default);
            Assert.Equal(0, outbox.ReadUsage().Count);
        }
        finally { if (Directory.Exists(profile)) { Directory.Delete(profile, true); } }
    }

    [WindowsFact("sender custody uses DPAPI")]
    public void A_payload_past_the_remaining_bytes_archives_an_aged_item_to_make_room()
    {
        var profile = Path.Combine(Path.GetTempPath(), "ab-outbox-" + Guid.NewGuid().ToString("N"));
        try
        {
            var old = Aged(new LiteSenderOutbox(profile), profile, TimeSpan.FromHours(25));
            var bytes = new LiteSenderOutbox(profile).ReadUsage().Bytes;
            var outbox = new LiteSenderOutbox(profile, maxBytes: bytes * 2 - 1);

            Assert.True(outbox.Hold(old with { Request = Guid.NewGuid() }));
            Assert.False(outbox.Holds(old.Request));
        }
        finally { if (Directory.Exists(profile)) { Directory.Delete(profile, true); } }
    }

    [WindowsFact("sender custody uses DPAPI")]
    public void A_full_outbox_archives_an_aged_unnamed_file_past_one_it_cannot_move()
    {
        var profile = Path.Combine(Path.GetTempPath(), "ab-outbox-" + Guid.NewGuid().ToString("N"));
        try
        {
            var outbox = new LiteSenderOutbox(profile, maxItems: 2);
            var locked = Aged(outbox, profile, TimeSpan.FromDays(30));
            var named = Aged(outbox, profile, TimeSpan.FromDays(30));
            var folder = Path.Combine(profile, "lite-outbox");
            var unnamed = Path.Combine(folder, "unreadable.bin"); // sorts after every hex name
            File.Move(Path.Combine(folder, named.Request.ToString("N") + ".bin"), unnamed);
            File.SetLastWriteTimeUtc(unnamed, DateTime.UtcNow - TimeSpan.FromDays(30));

            using (File.Open(Path.Combine(folder, locked.Request.ToString("N") + ".bin"), FileMode.Open, FileAccess.Read, FileShare.None))
            {
                Assert.True(outbox.Hold(locked with { Request = Guid.NewGuid() }));
            }
            Assert.False(File.Exists(unnamed));
            Assert.True(File.Exists(Path.Combine(profile, "lite-outbox-archive", "unreadable.bin")));
            Assert.True(outbox.Holds(locked.Request));
        }
        finally { if (Directory.Exists(profile)) { Directory.Delete(profile, true); } }
    }
}
