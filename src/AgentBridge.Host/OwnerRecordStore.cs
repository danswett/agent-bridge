using System.Security;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentBridge.Protocol;
using AgentBridge.Transport;

namespace AgentBridge.Host;

public sealed record OwnerRecord(string Session, string LauncherDevice, string LauncherSession,
    DateTimeOffset LaunchedAt, Guid? GrantId = null, DateTimeOffset? EndedAt = null);

public sealed class OwnerRecordStore(string folder, P256KeyPair key, Action<string> log)
{
    readonly object gate = new();
    readonly string directory = Path.Combine(folder, "owner-records");
    static ReadOnlySpan<byte> Domain => "agent-bridge/session-owner/v1"u8;

    public void Record(string session, string principal, DateTimeOffset launchedAt, Guid? grantId = null)
    {
        if (!Id(session)) { return; }
        lock (gate)
        {
            if (principal.Length is < 40 or > 167 ||
                !principal.StartsWith("agent:", StringComparison.Ordinal) || principal[38] != '/' ||
                !Wire.IsDeviceId(principal[6..38]) || !Id(principal[39..]))
            {
                try { File.Delete(FileOf(session)); }
                catch (DirectoryNotFoundException) { }
                catch (Exception e) when (Unavailable(e)) { log("owner record could not be cleared"); }
                return;
            }
            Save(new(session, principal[6..38], principal[39..], launchedAt, grantId));
        }
    }

    public OwnerRecord? Read(string session, DateTimeOffset launchedAt)
    {
        if (!Id(session)) { return null; }
        // A failed resume write can leave a valid file from a different process incarnation.
        lock (gate) { return ReadFile(FileOf(session), session) is { } record && record.LaunchedAt == launchedAt ? record : null; }
    }

    // The session watch's owner (#6584): the trusted agent that launched this exact process, while its record is open.
    public string? OwnerOf(string session, DateTimeOffset launchedAt) =>
        Read(session, launchedAt) is { EndedAt: null } r ? $"agent:{r.LauncherDevice}/{r.LauncherSession}" : null;

    public void Ended(string session, DateTimeOffset launchedAt, DateTimeOffset at)
    {
        lock (gate)
        {
            if (Read(session, launchedAt) is { EndedAt: null } record && at >= record.LaunchedAt)
            { Save(record with { EndedAt = at }); }
        }
    }

    public void Prune(DateTimeOffset now)
    {
        lock (gate)
        {
            try
            {
                foreach (var path in Directory.EnumerateFiles(directory, "*.bin"))
                {
                    if (ReadFile(path) is { EndedAt: { } ended } && now - ended >= TimeSpan.FromDays(7))
                    { File.Delete(path); }
                }
            }
            catch (DirectoryNotFoundException) { }
            catch (Exception e) when (Unavailable(e)) { log("owner record retention could not be completed"); }
        }
    }

    OwnerRecord? ReadFile(string path, string? session = null)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (stream.Length is < 33 or > 16384) { throw new InvalidDataException(); }
            var bytes = new byte[(int)stream.Length];
            stream.ReadExactly(bytes);
            var body = bytes[32..];
            if (!CryptographicOperations.FixedTimeEquals(bytes.AsSpan(0, 32), DeviceMacFile.Mac(body, key, Domain)))
            { throw new InvalidDataException(); }
            var record = JsonSerializer.Deserialize<OwnerRecord>(body);
            if (record is null || !Id(record.Session) || !Wire.IsDeviceId(record.LauncherDevice) ||
                !Id(record.LauncherSession) || (session is not null && record.Session != session) ||
                !string.Equals(FileOf(record.Session), path, StringComparison.Ordinal) ||
                record.EndedAt < record.LaunchedAt) { throw new InvalidDataException(); }
            return record;
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
        catch (Exception e) when (Unavailable(e) || e is JsonException or InvalidDataException)
        { log("owner record could not be verified or read"); return null; }
    }

    void Save(OwnerRecord record)
    {
        try
        {
            var body = JsonSerializer.SerializeToUtf8Bytes(record);
            DeviceMacFile.Write(FileOf(record.Session), [.. DeviceMacFile.Mac(body, key, Domain), .. body], log, writeThrough: true);
        }
        catch (Exception e) when (Unavailable(e)) { log("owner record could not be saved"); }
    }

    string FileOf(string session) => Path.Combine(directory,
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(session))) + ".bin");
    static bool Id(string? id) => id is { Length: > 0 and <= 128 } &&
        id.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-');
    static bool Unavailable(Exception e) => e is IOException or UnauthorizedAccessException or
        CryptographicException or SecurityException;
}
