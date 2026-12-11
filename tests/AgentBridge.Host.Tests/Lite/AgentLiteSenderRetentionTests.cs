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
}
