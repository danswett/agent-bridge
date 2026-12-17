using AgentBridge.Host;
using AgentBridge.Host.Delivery;
using Microsoft.Extensions.Time.Testing;
using Xunit;

// #6401: the kept proof of an interrupted paste is protected, removed when spent, and never restored once stale or unreadable.
public sealed class PasteResidueStoreTests : IDisposable
{
    readonly string root = Path.Combine(Path.GetTempPath(), "paste-residue-" + Guid.NewGuid().ToString("N")[..8]);
    readonly FakeTimeProvider time = new(new DateTimeOffset(2026, 12, 13, 12, 0, 0, TimeSpan.Zero));
    readonly List<string> logs = [];

    public void Dispose() { try { Directory.Delete(root, true); } catch (IOException) { } }

    // Reversible, so the test sees that nothing is written in the clear.
    static byte[] Flip(byte[] data, bool _) => [.. data.Select(b => (byte)~b)];
    PasteResidueStore Open() => new(root, Flip, time, logs.Add);
    static PasteResidue Residue(string words = "the host's own words") =>
        new("99999999-9999-4999-8999-999999999995", 100, new DateTimeOffset(2026, 12, 13, 11, 0, 0, TimeSpan.Zero), Guid.NewGuid().ToString("D"), words);

    [Fact]
    public void A_kept_proof_is_read_back_after_a_restart_and_removed_when_spent_by_its_own_session_only()
    {
        var residue = Residue();
        Open().Save(residue);
        var file = Assert.Single(Directory.GetFiles(Path.Combine(root, "paste-residue"), "*.bin"));
        Assert.Equal(-1, File.ReadAllBytes(file).AsSpan().IndexOf("own words"u8));
        Assert.Equal(residue, Assert.Single(Open().All()));
        Open().Drop("another-session", residue.Request);
        Assert.Single(Open().All());
        Open().Drop(residue.Session, residue.Request);
        Assert.Empty(Open().All());
    }

    [Fact]
    public void A_stale_or_unreadable_proof_is_removed_and_never_restored()
    {
        var store = Open();
        var stale = Residue("stale");
        store.Save(stale);
        time.Advance(PasteResidueStore.Kept + TimeSpan.FromMinutes(1));
        var fresh = Residue("fresh");
        store.Save(fresh);
        File.WriteAllBytes(Path.Combine(root, "paste-residue", Guid.NewGuid().ToString("N") + ".bin"), [1, 2, 3]);
        Assert.Equal(fresh, Assert.Single(store.All()));
        Assert.Single(Directory.GetFiles(Path.Combine(root, "paste-residue"), "*.bin"));
        Assert.Equal(2, logs.Count(l => l.StartsWith("lane resume: removed a kept proof", StringComparison.Ordinal)));
    }
}
