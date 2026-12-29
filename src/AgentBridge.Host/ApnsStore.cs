using System.Text.Json;
using AgentBridge.Transport;

namespace AgentBridge.Host;

// An iPhone this host may notify through APNs (#2439): its OS token for one configured target and
// the keys its notification extension decrypts with. Generation names this registration, so a
// late failure for one that was replaced never removes its renewal.
public sealed record ApnsRegistration(string Device, string Name, string Target, string Token, string KeyId, string P256dh, string Auth,
    DateTimeOffset Since, TrustedPeerLease? Grant = null, long Generation = 0);

// Native registrations, kept apart from Web Push (apns-subscriptions.json) and bound to one
// account like PushStore: a file written for another account is ignored and replaced.
public sealed class ApnsStore
{
    public const int MaxRegistrations = 16;

    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    readonly string? path;
    readonly Action<string> log;
    readonly object gate = new();
    readonly Dictionary<(string Device, string Target), ApnsRegistration> entries = [];
    string? account;
    long generation;

    sealed record Saved(string? Account, List<ApnsRegistration>? Registrations, long Generation = 0);

    ApnsStore(string? path, string? account, Action<string>? log)
    {
        this.path = path;
        this.account = account;
        this.log = log ?? (_ => { });
    }

    public static ApnsStore Load(string? path, string? account, Action<string>? log = null)
    {
        var store = new ApnsStore(path, account, log);
        if (path is null || !File.Exists(path)) { return store; }
        Saved? saved = null;
        try { saved = JsonSerializer.Deserialize<Saved>(File.ReadAllText(path), Json); }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException)
        {
            store.log($"native push registrations unreadable ({e.Message}); starting with none");
        }
        if (saved?.Account is { } a && a == account)
        {
            foreach (var r in saved.Registrations ?? [])
            {
                if (r is { Device.Length: > 0, Target.Length: > 0, Token.Length: > 0 }) { store.entries[(r.Device, r.Target)] = r; }
            }
            // Never reused across a restart.
            store.generation = Math.Max(saved.Generation, store.entries.Values.Select(r => r.Generation).DefaultIfEmpty().Max());
        }
        else if (saved is not null)
        {
            store.log("native push registrations belong to another account; ignoring them");
        }
        return store;
    }

    public string? Account { get { lock (gate) { return account; } } }

    public int Count { get { lock (gate) { return entries.Count; } } }

    public IReadOnlyList<ApnsRegistration> All { get { lock (gate) { return [.. entries.Values.OrderBy(r => r.Since)]; } } }

    public ApnsRegistration? Get(string device, string target) { lock (gate) { return entries.GetValueOrDefault((device, target)); } }

    // Registrations for any other account are dropped: returns how many.
    public int Bind(string accountId)
    {
        lock (gate)
        {
            if (account == accountId) { return 0; }
            var dropped = entries.Count;
            entries.Clear();
            account = accountId;
            Save();
            return dropped;
        }
    }

    // One per device and target, and one per OS token: an app that registers again from a new
    // device id is still the same phone. Returns the registration with its new generation, or null
    // when the store is no longer bound to the account the request was authorized for.
    public ApnsRegistration? Put(ApnsRegistration r, string authorizedAccount)
    {
        lock (gate)
        {
            if (account != authorizedAccount) { return null; }
            r = r with { Generation = ++generation };
            foreach (var key in entries.Where(e => e.Value.Token == r.Token && e.Value.Target == r.Target).Select(e => e.Key).ToList()) { entries.Remove(key); }
            entries[(r.Device, r.Target)] = r;
            while (entries.Count > MaxRegistrations)
            {
                entries.Remove(entries.Where(e => e.Value != r).MinBy(e => e.Value.Since).Key);
            }
            Save();
            return r;
        }
    }

    public bool Remove(string device, string target, string authorizedAccount)
    {
        lock (gate)
        {
            if (account != authorizedAccount || !entries.Remove((device, target))) { return false; }
            Save();
            return true;
        }
    }

    // Only if it is still this registration: a renewal since then is kept.
    public bool RemoveIfGeneration(string device, string target, long expected)
    {
        lock (gate)
        {
            if (entries.GetValueOrDefault((device, target))?.Generation != expected) { return false; }
            entries.Remove((device, target));
            Save();
            return true;
        }
    }

    void Save()
    {
        if (path is null) { return; }
        try
        {
            var text = JsonSerializer.Serialize(new Saved(account, [.. entries.Values.OrderBy(r => r.Since)], generation), Json);
            // Whole, then moved into place; owner-only, since a token is a capability to notify that phone.
            var temp = path + ".tmp";
            if (OperatingSystem.IsWindows()) { File.WriteAllText(temp, text); }
            else
            {
                const UnixFileMode ownerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite;
                using (var fs = new FileStream(temp, new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write, UnixCreateMode = ownerOnly }))
                using (var w = new StreamWriter(fs)) { w.Write(text); }
                File.SetUnixFileMode(temp, ownerOnly);
            }
            File.Move(temp, path, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            log($"could not save native push registrations: {e.Message}");
        }
    }
}