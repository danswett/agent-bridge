using System.Globalization;
using System.Text.Json;

namespace AgentBridge.Host;

// Why a credential stopped being live, kept so that whoever still holds its token, and the host log, can be told
// (design/agent-principals.md §3.4). A file of its own, never a field in the credential store: it admits nothing,
// accepting a token never reads it, and one that can't be read or written is dropped without faulting the store.
sealed class EndedCredentials
{
    public const string FileName = "agent-credentials-ended.json";
    public const int Max = 256;
    const int MaxBytes = 256 * 1024;

    // The log's own words for why a record was removed; Describe turns them into what the holder is told.
    public const string Expired = "expired";
    public const string ProcessEnded = "its session's process ended";
    public const string Replaced = "replaced by a newer credential for this session";
    public const string AdoptedAgain = "adopted again";
    public const string Rotated = "rotated after a successful fleet read";

    // Hash is the store's own SHA-256 of the token; At is the expiry, or when the host removed the record.
    public sealed record Entry(string Hash, string Id, string Principal, string Why, DateTimeOffset At);
    sealed record Saved(int Version, Entry[] Ended);

    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { MaxDepth = 8, RespectRequiredConstructorParameters = true };

    readonly List<Entry> entries = [];
    readonly string path;
    readonly Action<string> log;

    // The credential store calls in with its gate held, so this has no lock of its own.
    public EndedCredentials(string folder, Action<string> log)
    {
        path = Path.Combine(folder, FileName);
        this.log = log;
        if (!File.Exists(path)) { return; }
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (file.Length > MaxBytes) { throw new JsonException("over its byte bound"); }
            var saved = JsonSerializer.Deserialize<Saved>(file, Json);
            if (saved is not { Version: 1, Ended.Length: <= Max } || !saved.Ended.All(e => e is { Hash.Length: 64, Id: not null, Principal: not null, Why: not null }))
            { throw new JsonException("unsupported content"); }
            entries.AddRange(saved.Ended);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            log($"agent credentials: the record of why credentials ended could not be read ({e.GetType().Name}); it starts empty");
        }
    }

    public Entry? Find(string hash) => entries.LastOrDefault(e => e.Hash == hash);

    public void Add(IEnumerable<Entry> ended)
    {
        entries.AddRange(ended);
        if (entries.Count > Max) { entries.RemoveRange(0, entries.Count - Max); }
        try
        {
            var temp = path + ".tmp";
            File.WriteAllBytes(temp, JsonSerializer.SerializeToUtf8Bytes(new Saved(1, [.. entries]), Json));
            File.Move(temp, path, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            log($"agent credentials: the record of why credentials ended could not be saved ({e.GetType().Name}); it is kept for this run only");
        }
    }

    // Fixed words and a time: never the log's own reason, which can describe the person who revoked.
    public static string Describe(Entry entry)
    {
        var at = entry.At.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
        return entry.Why switch
        {
            Expired => $"it expired at {at}",
            ProcessEnded => $"its session's process had ended (noticed at {at})",
            Replaced or AdoptedAgain or Rotated => $"a newer credential replaced it at {at} (a resume, relaunch, adoption or rotation)",
            _ => $"it was revoked at {at}",
        };
    }
}
