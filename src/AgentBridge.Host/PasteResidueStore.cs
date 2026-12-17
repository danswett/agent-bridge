using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text.Json;
using AgentBridge.Host.Delivery;
using AgentBridge.Host.Delivery.Staging;

namespace AgentBridge.Host;

// #6401: the host's own interrupted-paste words (PasteResidue), one DPAPI CurrentUser file per request under <host>\paste-residue, so a
// restart can still take them back out of the same process's box. Written through a temp file and a move; a record older than Kept, or one
// that cannot be read, is removed and never restored. The words are message text, so the files are bound to this Windows user.
internal sealed class PasteResidueStore : IPasteResidues
{
    static readonly byte[] Entropy = "agent-bridge paste residue v1"u8.ToArray();
    internal static readonly TimeSpan Kept = TimeSpan.FromDays(7);
    const int MaxFileBytes = 64 * 1024;
    readonly string folder;
    readonly Func<byte[], bool, byte[]> protect;
    readonly TimeProvider time;
    readonly Action<string> log;
    sealed record Saved(string Session, int ProcessId, long ProcessStarted, string Request, string Words, long At);

    [SupportedOSPlatform("windows")]
    internal PasteResidueStore(string hostFolder, Action<string> log) : this(hostFolder, Dpapi, TimeProvider.System, log) { }

    // Test seam for the protection, so the store logic also runs off Windows.
    internal PasteResidueStore(string hostFolder, Func<byte[], bool, byte[]> protect, TimeProvider time, Action<string> log)
    {
        folder = PrivateFolder.Ensure(Path.Combine(hostFolder, "paste-residue"), "the paste-residue folder", "no interrupted paste outlives a restart");
        (this.protect, this.time, this.log) = (protect, time, log);
    }

    [SupportedOSPlatform("windows")]
    static byte[] Dpapi(byte[] data, bool unprotect) => unprotect
        ? ProtectedData.Unprotect(data, Entropy, DataProtectionScope.CurrentUser)
        : ProtectedData.Protect(data, Entropy, DataProtectionScope.CurrentUser);

    string FileOf(string request) => Path.Combine(folder, Guid.ParseExact(request, "D").ToString("N") + ".bin");

    public void Save(PasteResidue residue)
    {
        var plain = JsonSerializer.SerializeToUtf8Bytes(new Saved(residue.Session, residue.ProcessId, residue.ProcessStarted.UtcTicks, residue.Request,
            residue.Words, time.GetUtcNow().UtcTicks));
        try
        {
            var file = FileOf(residue.Request);
            var temp = file + ".tmp";
            using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                stream.Write(protect(plain, false));
                stream.Flush(true);
            }
            File.Move(temp, file, true);
        }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    public void Drop(string session, string request)
    {
        if (!Guid.TryParseExact(request, "D", out _)) { return; }
        var file = FileOf(request);
        if (Read(file) is { } saved && saved.Session != session) { return; }
        File.Delete(file);
    }

    public IReadOnlyList<PasteResidue> All()
    {
        var kept = new List<PasteResidue>();
        foreach (var file in Directory.EnumerateFiles(folder, "*.bin"))
        {
            var saved = Read(file);
            if (saved is null || time.GetUtcNow().UtcTicks - saved.At > Kept.Ticks
                || Path.GetFileNameWithoutExtension(file) != Guid.ParseExact(saved.Request, "D").ToString("N"))
            {
                log($"lane resume: removed a kept proof that {(saved is null ? "could not be read" : "was stale")}");
                File.Delete(file);
                continue;
            }
            kept.Add(new(saved.Session, saved.ProcessId, new DateTimeOffset(saved.ProcessStarted, TimeSpan.Zero), saved.Request, saved.Words));
        }
        return kept;
    }

    Saved? Read(string file)
    {
        byte[] bytes;
        try
        {
            if ((File.GetAttributes(file) & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0) { return null; }
            bytes = File.ReadAllBytes(file);
        }
        catch (FileNotFoundException) { return null; }
        if (bytes.Length is < 1 or > MaxFileBytes) { return null; }
        byte[] plain;
        try { plain = protect(bytes, true); }
        catch (CryptographicException) { return null; }
        try
        {
            var saved = JsonSerializer.Deserialize<Saved>(plain);
            return saved is { Session.Length: > 0, ProcessId: > 0, Words.Length: > 0 } && Guid.TryParseExact(saved.Request, "D", out _) ? saved : null;
        }
        catch (JsonException) { return null; }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }
}
