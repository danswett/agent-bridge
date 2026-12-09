using System.Security.Cryptography;
using System.Text;
using AgentBridge.Host;
using AgentBridge.Transport;
using AgentBridge.Transport.Tests;
using Xunit;

public sealed class RelayMessageOutboxTests : IDisposable
{
    const string WindowsOnly = "The relay sender outbox requires Windows DPAPI.";
    readonly string folder = Path.Combine(Path.GetTempPath(), "ab-relay-outbox-" + Guid.NewGuid().ToString("N"));
    readonly P256KeyPair target = P256KeyPair.Generate();
    static readonly byte[] Body = "private durable relay message"u8.ToArray();
    RelayMessageOutbox Open(Action<string, byte[]>? write = null) => new(folder, Assert.Fail, write);
    DurableMessageBinding Binding() => new("123", new string('a', 32), "agent@sender",
        Wire.DeviceId(target.Public), "target-session", "target-instance", Guid.NewGuid());
    (byte[], long) Resolve() => (target.Public, 7);
    static (byte[], long) NoResolve() => throw new InvalidOperationException("A retry must not resolve or reseal.");
    public void Dispose()
    {
        target.Dispose();
        if (Directory.Exists(folder)) { Directory.Delete(folder, recursive: true); }
    }

    [WindowsTheory(WindowsOnly)]
    [InlineData("before-put")]
    [InlineData("after-put")]
    [InlineData("lost-receipt")]
    public void Restart_retains_binding_id_and_ciphertext_across_put_and_lost_receipt(string crash)
    {
        var binding = Binding();
        RelayOutboxMessage original;
        var relay = new FakeRelay();
        using (var outbox = Open())
        {
            original = outbox.Prepare(binding, Body, Resolve);
            Assert.Equal(Body, DurableMessageCapsule.Open(original.Capsule, binding, target));
            if (crash == "after-put") { relay.Put(original); }
            if (crash == "lost-receipt") { Assert.Throws<IOException>(() => relay.Put(original, loseReceipt: true)); }
        }
        using var restarted = Open();
        var pending = Assert.Single(restarted.Pending());
        var retry = restarted.Prepare(binding, Body, NoResolve);
        Assert.Equal(binding, pending.Binding);
        Assert.Equal(original.KeyVersion, pending.KeyVersion);
        Assert.Equal(original.Capsule, pending.Capsule);
        Assert.Equal(original.Capsule, retry.Capsule);
        relay.Put(retry);
        Assert.Equal(original.Capsule, Assert.Single(relay.Capsules.Values));
        Assert.Single(restarted.Pending()); // Even a receipt does not erase sender custody in this slice.
        var bytes = retry.Capsule;
        bytes[0] ^= 1;
        Assert.Equal(original.Capsule, Assert.Single(restarted.Pending()).Capsule);
    }

    [WindowsTheory(WindowsOnly)]
    [InlineData("account")]
    [InlineData("sender")]
    [InlineData("principal")]
    [InlineData("host")]
    [InlineData("session")]
    [InlineData("instance")]
    [InlineData("version")]
    [InlineData("body")]
    public void A_conflicting_retry_is_refused_before_any_new_key_lookup_or_seal(string changed)
    {
        var binding = Binding();
        using (var outbox = Open()) { outbox.Prepare(binding, Body, Resolve); }
        var other = changed switch
        {
            "account" => binding with { Account = "456" },
            "sender" => binding with { SenderHost = new string('b', 32) },
            "principal" => binding with { SenderPrincipal = "agent@other" },
            "host" => binding with { TargetHost = new string('c', 32) },
            "session" => binding with { TargetSession = "other" },
            "instance" => binding with { TargetInstance = "other" },
            "version" => binding with { Version = 2 },
            _ => binding,
        };
        using var restarted = Open();
        var error = Assert.Throws<CapsuleException>(() => restarted.Prepare(other,
            changed == "body" ? "different"u8.ToArray() : Body, NoResolve));
        Assert.Equal("binding", error.Code);
        Assert.Equal(binding, Assert.Single(restarted.Pending()).Binding);
        Assert.Equal(Body, DurableMessageCapsule.Open(restarted.Prepare(binding, Body, NoResolve).Capsule, binding, target));
    }

    [WindowsTheory(WindowsOnly)]
    [InlineData(false)]
    [InlineData(true)]
    public void Local_commit_failure_is_explicit_and_an_uncertain_commit_recovers_without_resealing(bool committed)
    {
        var binding = Binding();
        byte[]? persisted = null;
        using (var outbox = Open((path, bytes) =>
        {
            if (committed) { DeviceMacFile.Write(path, bytes, Assert.Fail, writeThrough: true); persisted = bytes; }
            throw new IOException("fake commit failure");
        }))
        {
            Assert.Throws<IOException>(() => outbox.Prepare(binding, Body, Resolve));
        }
        using var restarted = Open();
        if (committed)
        {
            var recovered = restarted.Prepare(binding, Body, NoResolve);
            Assert.Equal(Assert.Single(restarted.Pending()).Capsule, recovered.Capsule);
            Assert.NotNull(persisted);
        }
        else
        {
            Assert.Empty(restarted.Pending());
            Assert.Equal(binding, restarted.Prepare(binding, Body, Resolve).Binding);
        }
    }

    [WindowsFact(WindowsOnly)]
    public void Protected_storage_damage_is_explicit_and_never_treated_as_an_absent_request()
    {
        var binding = Binding();
        using (var outbox = Open()) { outbox.Prepare(binding, Body, Resolve); }
        var file = Assert.Single(Directory.GetFiles(Path.Combine(folder, "relay-message-outbox"), "*.bin"));
        Assert.DoesNotContain(Encoding.UTF8.GetString(Body), Encoding.UTF8.GetString(File.ReadAllBytes(file)));
        File.WriteAllBytes(file, [1, 2, 3]);
        using var restarted = Open();
        Assert.ThrowsAny<CryptographicException>(() => restarted.Prepare(binding, Body, NoResolve));
        Assert.ThrowsAny<CryptographicException>(() => restarted.Pending());
    }

    [WindowsFact(WindowsOnly)]
    public void A_record_replaced_by_a_directory_is_explicit_damage_and_never_omitted_from_pending()
    {
        var binding = Binding();
        using (var outbox = Open()) { outbox.Prepare(binding, Body, Resolve); }
        var file = Assert.Single(Directory.GetFiles(Path.Combine(folder, "relay-message-outbox"), "*.bin"));
        File.Delete(file);
        Directory.CreateDirectory(file);
        using var restarted = Open();
        Assert.Throws<InvalidDataException>(() => restarted.Pending());
        Assert.Throws<InvalidDataException>(() => restarted.Prepare(binding, Body, NoResolve));
    }

    [WindowsFact(WindowsOnly)]
    public void A_record_moved_to_another_request_cannot_be_retried_under_that_id()
    {
        var binding = Binding();
        using (var outbox = Open()) { outbox.Prepare(binding, Body, Resolve); }
        var file = Assert.Single(Directory.GetFiles(Path.Combine(folder, "relay-message-outbox"), "*.bin"));
        var other = binding with { Request = Guid.NewGuid() };
        File.Move(file, Path.Combine(Path.GetDirectoryName(file)!, other.Request.ToString("N") + ".bin"));
        using var restarted = Open();
        Assert.Throws<InvalidDataException>(() => restarted.Prepare(other, Body, NoResolve));
    }

    [WindowsTheory(WindowsOnly)]
    [InlineData(0)]
    [InlineData(DurableMessageCapsule.MaxPlaintextBytes + 1)]
    public void Invalid_body_size_is_refused_without_key_lookup_or_storage(int length)
    {
        using var outbox = Open();
        Assert.Equal("size", Assert.Throws<CapsuleException>(() => outbox.Prepare(Binding(), new byte[length], NoResolve)).Code);
        Assert.Empty(outbox.Pending());
    }

    [WindowsFact(WindowsOnly)]
    public void The_maximum_capsule_round_trips_and_an_invalid_key_version_never_commits()
    {
        using var outbox = Open();
        var binding = Binding();
        Assert.Equal("key-unavailable", Assert.Throws<CapsuleException>(() =>
            outbox.Prepare(binding, Body, () => (target.Public, 0))).Code);
        Assert.Empty(outbox.Pending());
        var body = new byte[DurableMessageCapsule.MaxPlaintextBytes];
        var prepared = outbox.Prepare(binding, body, Resolve);
        Assert.Equal(body, DurableMessageCapsule.Open(prepared.Capsule, binding, target));
        Assert.Equal(prepared.Capsule, outbox.Prepare(binding, body, NoResolve).Capsule);
    }

    [WindowsFact(WindowsOnly)]
    public void A_second_writer_is_refused_and_disposed_instances_cannot_resume_writes()
    {
        var outbox = Open();
        using (outbox)
        {
            Assert.Throws<IOException>(() => { using var other = Open(); });
        }
        Assert.Throws<ObjectDisposedException>(() => outbox.Prepare(Binding(), Body, Resolve));
        using var restarted = Open();
        var body = Body.ToArray();
        var binding = Binding();
        var prepared = restarted.Prepare(binding, body, () => { Array.Fill(body, (byte)0); return Resolve(); });
        Assert.Equal(Body, DurableMessageCapsule.Open(prepared.Capsule, binding, target));
        Assert.Equal(prepared.Capsule, restarted.Prepare(binding, Body, NoResolve).Capsule);
    }

    sealed class WindowsTheoryAttribute : TheoryAttribute
    {
        public WindowsTheoryAttribute(string why) { if (!OperatingSystem.IsWindows()) { Skip = why; } }
    }

    sealed class FakeRelay
    {
        internal Dictionary<Guid, byte[]> Capsules { get; } = [];
        internal void Put(RelayOutboxMessage message, bool loseReceipt = false)
        {
            if (Capsules.TryGetValue(message.Binding.Request, out var saved)) { Assert.Equal(saved, message.Capsule); }
            Capsules[message.Binding.Request] = message.Capsule;
            if (loseReceipt) { throw new IOException("fake lost acceptance receipt"); }
        }
    }
}
