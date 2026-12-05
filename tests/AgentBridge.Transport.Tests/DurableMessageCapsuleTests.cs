using System.Security.Cryptography;
using Xunit;

namespace AgentBridge.Transport.Tests;

public class DurableMessageCapsuleTests
{
    static DurableMessageBinding Binding(P256KeyPair target) => new("7", new string('b', 32), "agent:sender",
        Wire.DeviceId(target.Public), "session-a", "instance-a", Guid.NewGuid());
    static void Refuses(string code, Action operation) =>
        Assert.Equal(code, Assert.Throws<CapsuleException>(operation).Code);

    [Fact]
    public void Fresh_receiver_opens_independent_capsules_without_channel_state()
    {
        using var target = P256KeyPair.Generate(); var binding = Binding(target);
        var first = DurableMessageCapsule.Seal("hello"u8, binding, target.Public);
        var second = DurableMessageCapsule.Seal("hello"u8, binding, target.Public);
        Assert.NotEqual(first, second);
        var (d, x, y) = target.Export();
        using var reopened = P256KeyPair.FromParameters(d, x, y);
        CryptographicOperations.ZeroMemory(d);
        Assert.Equal("hello"u8.ToArray(), DurableMessageCapsule.Open(second, binding, reopened));
        Assert.Equal("hello"u8.ToArray(), DurableMessageCapsule.Open(first, binding, reopened));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(70)]
    [InlineData(102)]
    [InlineData(114)]
    [InlineData(134)]
    public void Opening_uses_the_validated_capsule_when_caller_storage_changes_during_key_agreement(int offset)
    {
        using var target = P256KeyPair.Generate(); var binding = Binding(target);
        var capsule = DurableMessageCapsule.Seal("hello"u8, binding, target.Public);
        var original = capsule.ToArray();
        var agreements = 0;
        using var provider = P256KeyPair.FromAgreement(target.Public.ToArray(), peer =>
        {
            agreements++;
            capsule[offset] ^= 1;
            return target.Dh(peer);
        });

        Assert.Equal("hello"u8.ToArray(), DurableMessageCapsule.Open(capsule, binding, provider));
        Assert.Equal(1, agreements);
        Assert.NotEqual(original, capsule);
    }

    [Theory]
    [InlineData("account")]
    [InlineData("sender-host")]
    [InlineData("principal")]
    [InlineData("target-host")]
    [InlineData("session")]
    [InlineData("instance")]
    [InlineData("request")]
    [InlineData("version")]
    public void Every_bound_field_rejects_tampering_and_cross_target_replay(string field)
    {
        using var target = P256KeyPair.Generate(); var binding = Binding(target);
        var capsule = DurableMessageCapsule.Seal("hello"u8, binding, target.Public);
        var changed = field switch
        {
            "account" => binding with { Account = "8" },
            "sender-host" => binding with { SenderHost = new string('c', 32) },
            "principal" => binding with { SenderPrincipal = "agent:other" },
            "target-host" => binding with { TargetHost = new string('d', 32) },
            "session" => binding with { TargetSession = "session-b" },
            "instance" => binding with { TargetInstance = "instance-b" },
            "request" => binding with { Request = Guid.NewGuid() },
            _ => binding with { Version = 2 },
        };
        Refuses(field == "version" ? "version" : field == "target-host" ? "key-changed" : "authentication",
            () => DurableMessageCapsule.Open(capsule, changed, target));
    }

    [Fact]
    public void Missing_changed_and_invalid_keys_refuse_visibly_without_resealing()
    {
        using var target = P256KeyPair.Generate(); using var other = P256KeyPair.Generate();
        var binding = Binding(target);
        var capsule = DurableMessageCapsule.Seal("hello"u8, binding, target.Public); var original = capsule.ToArray();
        Refuses("key-unavailable", () => DurableMessageCapsule.Seal("hello"u8, binding, null));
        Refuses("key-unavailable", () => DurableMessageCapsule.Open(capsule, binding, null));
        Refuses("key-unavailable", () => DurableMessageCapsule.Seal("hello"u8, binding, new byte[65]));
        Refuses("key-changed", () => DurableMessageCapsule.Seal("hello"u8, binding, other.Public));
        Refuses("key-changed", () => DurableMessageCapsule.Open(capsule, binding, other));
        Assert.Equal(original, capsule);
    }

    [Theory]
    [InlineData(0, "format")]
    [InlineData(4, "version")]
    [InlineData(5, "authentication")]
    [InlineData(70, "authentication")]
    [InlineData(102, "authentication")]
    [InlineData(114, "authentication")]
    [InlineData(134, "authentication")]
    public void Header_ciphertext_and_tag_corruption_never_release_plaintext(int offset, string code)
    {
        using var target = P256KeyPair.Generate(); var binding = Binding(target);
        var capsule = DurableMessageCapsule.Seal("hello"u8, binding, target.Public);
        capsule[offset] ^= 1;
        Refuses(code, () => DurableMessageCapsule.Open(capsule, binding, target));
    }

    [Fact]
    public void Capsule_bounds_and_invalid_bindings_refuse_before_allocation_or_key_agreement()
    {
        using var target = P256KeyPair.Generate(); var binding = Binding(target);
        var plain = new byte[DurableMessageCapsule.MaxPlaintextBytes];
        var capsule = DurableMessageCapsule.Seal(plain, binding, target.Public);
        Assert.Equal(DurableMessageCapsule.MaxBytes, capsule.Length);
        Assert.Equal(plain, DurableMessageCapsule.Open(capsule, binding, target));
        Refuses("size", () => DurableMessageCapsule.Seal(new byte[plain.Length + 1], binding, target.Public));
        Refuses("size", () => DurableMessageCapsule.Seal([], binding, target.Public));
        Refuses("size", () => DurableMessageCapsule.Open(new byte[130], binding, target));
        Refuses("size", () => DurableMessageCapsule.Open(new byte[DurableMessageCapsule.MaxBytes + 1], binding, target));
        Refuses("binding", () => DurableMessageCapsule.Seal("hello"u8, binding with { Account = "" }, target.Public));
        Refuses("binding", () => DurableMessageCapsule.Seal("hello"u8, binding with { Request = Guid.Empty }, target.Public));
        Refuses("binding", () => DurableMessageCapsule.Seal("hello"u8, binding with { SenderPrincipal = "\ud800" }, target.Public));
    }
}
