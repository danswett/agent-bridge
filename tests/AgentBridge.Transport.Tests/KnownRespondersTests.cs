using Xunit;

namespace AgentBridge.Transport.Tests;

public class KnownRespondersTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Constructing_a_responder_snapshots_the_key_and_operations(bool mutateKey)
    {
        using var key = P256KeyPair.Generate();
        var point = key.Public.ToArray();
        var early = new[] { "ping" };
        var responder = new KnownResponders.Responder(point, early);

        if (mutateKey) { point[0] ^= 1; }
        else { early[0] = "echo"; }

        Assert.Equal(key.Public, responder.Static);
        Assert.Equal(new[] { "ping" }, responder.Early);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Learning_retains_the_validated_key_and_early_operations(bool mutateKey)
    {
        using var key = P256KeyPair.Generate();
        var id = Wire.DeviceId(key.Public);
        var point = key.Public.ToArray();
        var early = new[] { "ping" };
        var cache = new KnownResponders();
        cache.Learn(id, point, early);

        if (mutateKey) { point[0] ^= 1; }
        else { early[0] = "echo"; }

        var learned = Assert.IsType<KnownResponders.Responder>(cache.Find(id));
        Assert.Equal(id, Wire.DeviceId(learned.Static));
        Assert.Equal(new[] { "ping" }, learned.Early);
    }

    [Fact]
    public void Finding_a_responder_does_not_expose_its_cached_key_or_mutable_operations()
    {
        using var key = P256KeyPair.Generate();
        var id = Wire.DeviceId(key.Public);
        var cache = new KnownResponders();
        cache.Learn(id, key.Public, ["ping"]);
        var learned = Assert.IsType<KnownResponders.Responder>(cache.Find(id));

        learned.Static[0] ^= 1;
        if (learned.Early is IList<string> operations)
        {
            Assert.Throws<NotSupportedException>(() => operations[0] = "echo");
        }

        Assert.Same(learned, cache.Find(id));
        Assert.Equal(id, Wire.DeviceId(learned.Static));
        Assert.Equal(new[] { "ping" }, learned.Early);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Record_initializers_snapshot_their_replacement_inputs(bool mutateKey)
    {
        using var key = P256KeyPair.Generate();
        var original = new KnownResponders.Responder(key.Public, ["ping"]);
        var point = key.Public.ToArray();
        var early = new[] { "echo" };
        var replacement = original with { Static = point, Early = early };

        if (mutateKey) { point[0] ^= 1; }
        else { early[0] = "changed"; }

        var (actualKey, actualEarly) = replacement;
        Assert.Equal(key.Public, actualKey);
        Assert.Equal(new[] { "echo" }, actualEarly);
        Assert.Equal(new[] { "ping" }, original.Early);
    }

    [Fact]
    public void Mismatched_learning_refuses_and_conditional_forgetting_preserves_a_relearned_entry()
    {
        using var key = P256KeyPair.Generate();
        using var other = P256KeyPair.Generate();
        var id = Wire.DeviceId(key.Public);
        var cache = new KnownResponders();
        var point = key.Public;
        var early = new[] { "ping" };
        cache.Learn(id, point, early);
        var old = Assert.IsType<KnownResponders.Responder>(cache.Find(id));
        Assert.Throws<PeerMismatchException>(() => cache.Learn(id, other.Public, ["echo"]));
        Assert.Same(old, cache.Find(id));

        cache.Learn(id, point, early);
        var current = Assert.IsType<KnownResponders.Responder>(cache.Find(id));
        cache.Forget(id, old);
        Assert.Same(current, cache.Find(id));
        cache.Forget(id, current);
        Assert.Null(cache.Find(id));
        cache.Learn(id, key.Public, []);
        cache.Forget(id);
        Assert.Null(cache.Find(id));
    }

    [Fact]
    public void Learning_validates_the_owned_key_not_input_changed_while_copying_operations()
    {
        using var key = P256KeyPair.Generate();
        var point = key.Public.ToArray();
        var id = Wire.DeviceId(point);
        var cache = new KnownResponders();
        cache.Learn(id, point, new ChangingOperations(() => point[0] ^= 1));

        var learned = Assert.IsType<KnownResponders.Responder>(cache.Find(id));
        Assert.Equal(key.Public, learned.Static);
        Assert.Equal(new[] { "ping" }, learned.Early);
    }

    sealed class ChangingOperations(Action change) : IReadOnlyList<string>
    {
        public int Count => 1;
        public string this[int index] => index == 0 ? "ping" : throw new ArgumentOutOfRangeException(nameof(index));
        public IEnumerator<string> GetEnumerator()
        {
            change();
            yield return "ping";
        }
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
