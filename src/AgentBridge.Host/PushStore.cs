using System.Text.Json;
using AgentBridge.Protocol;
using AgentBridge.Transport;

namespace AgentBridge.Host;

// A device this host notifies: its browser's push subscription, which only that browser
// can decrypt for, and where a tap should open the app.
public sealed record PushSubscriber(string Device, string Name, string Endpoint, string P256dh, string Auth, string App, DateTimeOffset Since,
    TrustedPeerLease? Grant = null, PushNotify? Notify = null)
{
    // A device with no filters is told of everything, as before, except failures: that kind is off unless it was asked for.
    public bool Wants(NoticeKind kind, string session) => Notify?.Wants(kind, session) ?? kind != NoticeKind.Failures;

    public PushSubscription Subscription => new(Endpoint, P256dh, Auth);
}

public sealed record ApnsRegistration(string Device, string Name, string Target, string Token, string KeyId, string P256dh, string Auth,
    DateTimeOffset Since, TrustedPeerLease? Grant = null)
{
    public override string ToString() => $"ApnsRegistration {{ Device = {Device}, Target = {Target} }}";
}

// The push subscriptions this host holds, kept in the profile's own folder
// (push-subscriptions.json beside the device key), never agent-ha-bridge's. They persist so
// a host that restarts can still reach a phone whose app is closed: the phone has no reason
// to register again until it is next opened.
//
// They belong to one account. A push goes straight to a phone, around the relay's
// account-scoped routing, so a subscription kept across a change of account would deliver
// the new account's sessions to the old account's phones (spike S5 finding 4). The file
// names its account, and one written for any other is ignored and replaced.
public sealed class PushStore
{
    // A phone that reinstalls the app comes back as a new device; the oldest go past this.
    public const int MaxSubscribers = 16;

    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    readonly string? path;
    readonly Action<string> log;
    readonly object gate = new();
    readonly Dictionary<string, PushSubscriber> byDevice = new(StringComparer.Ordinal);
    readonly Dictionary<(string Device, string Target), ApnsRegistration> apns = [];
    // When each sign-in notice (PushNotice.SignInKey, which names no account) last went, so a host
    // that restarts while sessions still need sign-in keeps to the hourly repeat: a machine stopped
    // on a 401 reads idle, takes every update, and re-alerted every phone with each one.
    readonly Dictionary<string, DateTimeOffset> signIns = new(StringComparer.Ordinal);
    string? account;

    sealed record Saved(string? Account, List<PushSubscriber>? Subscribers, Dictionary<string, DateTimeOffset>? SignIns = null,
        List<ApnsRegistration>? Apns = null);

    PushStore(string? path, string? account, Action<string>? log)
    {
        this.path = path;
        this.account = account;
        this.log = log ?? (_ => { });
    }

    // Reads what was saved for this account; anything saved for another, or unreadable, is
    // ignored and replaced at the next change.
    public static PushStore Load(string? path, string? account, Action<string>? log = null)
    {
        var store = new PushStore(path, account, log);
        if (path is null || !File.Exists(path)) { return store; }
        Saved? saved = null;
        try { saved = JsonSerializer.Deserialize<Saved>(File.ReadAllText(path), Json); }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException)
        {
            store.log($"push subscriptions unreadable ({e.Message}); starting with none");
        }
        if (saved?.Account is { } a && a == account)
        {
            foreach (var s in saved.Subscribers ?? [])
            {
                if (s is { Device: { Length: > 0 }, Endpoint: { Length: > 0 } }) { store.byDevice[s.Device] = s; }
            }
            foreach (var s in saved.Apns ?? [])
            {
                if (s is { Device: { Length: > 0 }, Target: { Length: > 0 }, Token: { Length: > 0 }, KeyId: { Length: > 0 } })
                {
                    store.apns[(s.Device, s.Target)] = s;
                }
            }
            foreach (var (key, at) in saved.SignIns ?? []) { store.signIns[key] = at; }
        }
        else if (saved is not null)
        {
            store.log("push subscriptions belong to another account; ignoring them");
            // A known new account forgets the old one's registrations on disk now: Bind sees
            // no change and never saves, so a later start as the old account would bring them back.
            if (account is not null) { lock (store.gate) { store.SaveOrForget(); } }
        }
        return store;
    }

    public string? Account { get { lock (gate) { return account; } } }

    public int Count { get { lock (gate) { return byDevice.Count; } } }

    public int ApnsCount { get { lock (gate) { return apns.Count; } } }

    public IReadOnlyList<PushSubscriber> All { get { lock (gate) { return [.. byDevice.Values.OrderBy(s => s.Since)]; } } }

    public IReadOnlyList<ApnsRegistration> AllApns { get { lock (gate) { return [.. apns.Values.OrderBy(s => s.Since)]; } } }

    public PushSubscriber? Get(string device) { lock (gate) { return byDevice.GetValueOrDefault(device); } }

    public IReadOnlyDictionary<string, DateTimeOffset> SignIns { get { lock (gate) { return new Dictionary<string, DateTimeOffset>(signIns, StringComparer.Ordinal); } } }

    // A sign-in notice made at this time, or (null) one whose sessions no longer need sign-in.
    public void SignIn(string key, DateTimeOffset? at)
    {
        lock (gate)
        {
            if (at is { } t) { signIns[key] = t; }
            else if (!signIns.Remove(key)) { return; }
            Save();
        }
    }

    // The account the host is signed in as now. Subscriptions from any other are dropped:
    // returns how many.
    public int Bind(string accountId)
    {
        lock (gate)
        {
            if (account == accountId) { return 0; }
            var dropped = byDevice.Count + apns.Count;
            byDevice.Clear();
            apns.Clear();
            signIns.Clear();
            account = accountId;
            SaveOrForget();
            return dropped;
        }
    }

    // One subscription per device, and per endpoint: a device that subscribes again replaces
    // its own, and an endpoint registered again from a reinstalled app replaces the old one.
    public void Put(PushSubscriber s)
    {
        lock (gate)
        {
            foreach (var old in byDevice.Values.Where(o => o.Endpoint == s.Endpoint && o.Device != s.Device).ToList()) { byDevice.Remove(old.Device); }
            byDevice[s.Device] = s;
            while (byDevice.Count > MaxSubscribers)
            {
                byDevice.Remove(byDevice.Values.Where(o => o.Device != s.Device).MinBy(o => o.Since)!.Device);
            }
            Save();
        }
    }

    // The device's subscription, and any with the given endpoint.
    public bool Remove(string device, string? endpoint = null)
    {
        lock (gate)
        {
            var gone = byDevice.Values.Where(o => o.Device == device || (endpoint is not null && o.Endpoint == endpoint)).Select(o => o.Device).ToList();
            foreach (var d in gone) { byDevice.Remove(d); }
            if (gone.Count > 0) { Save(); }
            return gone.Count > 0;
        }
    }

    // The device's subscription only if it is still the one at this endpoint: checked and
    // removed under the lock a registration takes, so a newer one is never lost.
    public bool RemoveIfEndpoint(string device, string endpoint)
    {
        lock (gate)
        {
            if (byDevice.GetValueOrDefault(device)?.Endpoint != endpoint) { return false; }
            byDevice.Remove(device);
            Save();
            return true;
        }
    }

    public void PutApns(ApnsRegistration registration)
    {
        lock (gate)
        {
            var before = new Dictionary<(string Device, string Target), ApnsRegistration>(apns);
            apns[(registration.Device, registration.Target)] = registration;
            while (apns.Count > MaxSubscribers)
            {
                var oldest = apns.Values.Where(s => s != registration).MinBy(s => s.Since)!;
                apns.Remove((oldest.Device, oldest.Target));
            }
            SaveApnsOrRestore(before);
        }
    }

    public bool RemoveApns(string device, string target)
    {
        lock (gate)
        {
            var before = new Dictionary<(string Device, string Target), ApnsRegistration>(apns);
            if (!apns.Remove((device, target))) { return false; }
            SaveApnsOrRestore(before);
            return true;
        }
    }

    public bool RemoveApns(ApnsRegistration registration)
    {
        lock (gate)
        {
            var key = (registration.Device, registration.Target);
            if (apns.GetValueOrDefault(key) != registration) { return false; }
            var before = new Dictionary<(string Device, string Target), ApnsRegistration>(apns);
            apns.Remove(key);
            SaveApnsOrRestore(before);
            return true;
        }
    }

    // Removes these registrations, each only if it is still the one saved, in one save:
    // returns how many. Restored and thrown like any other APNs change when not saved.
    public int RemoveApnsMany(IEnumerable<ApnsRegistration> registrations)
    {
        lock (gate)
        {
            var before = new Dictionary<(string Device, string Target), ApnsRegistration>(apns);
            var removed = 0;
            foreach (var registration in registrations)
            {
                var key = (registration.Device, registration.Target);
                if (apns.GetValueOrDefault(key) == registration && apns.Remove(key)) { removed++; }
            }
            if (removed > 0) { SaveApnsOrRestore(before); }
            return removed;
        }
    }

    // Another account's registrations must not survive on disk: when the new account cannot
    // be saved, the old file goes, so a later start as the old account cannot bring them back.
    void SaveOrForget()
    {
        if (Save() || path is null) { return; }
        try { File.Delete(path); return; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            log($"could not remove the other account's push subscriptions ({e.Message})");
        }
        // Held open without delete sharing: emptied in place, it loads as none.
        try { using (new FileStream(path, FileMode.Truncate, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete)) { } }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            log($"could not empty the other account's push subscriptions ({e.Message})");
        }
    }

    // A person's own APNs change is reported done only once it is on disk: otherwise the
    // registrations go back to what they were and the person is told to try again.
    void SaveApnsOrRestore(Dictionary<(string Device, string Target), ApnsRegistration> before)
    {
        if (Save()) { return; }
        apns.Clear();
        foreach (var (key, value) in before) { apns[key] = value; }
        throw new InvalidOperationException("could not save the notification registration; try again");
    }

    bool Save()
    {
        if (path is null) { return true; }
        try
        {
            var text = JsonSerializer.Serialize(new Saved(account, [.. byDevice.Values.OrderBy(s => s.Since)],
                signIns.Count > 0 ? new(signIns, StringComparer.Ordinal) : null, apns.Count > 0 ? [.. apns.Values.OrderBy(s => s.Since)] : null), Json);
            // Written whole and then moved into place, so a crash mid-write never leaves a
            // half file that would lose every subscription. Owner-only: an endpoint is a
            // capability to notify that phone.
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
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            log($"could not save push subscriptions: {e.Message}");
            return false;
        }
    }
}
