using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Threading.Channels;
using AgentBridge.Protocol;

namespace AgentBridge.Transport;

// Caps: what the host says it answers (PeerCaps), as the relay repeats it; null when it said nothing or the relay is older.
// FirstToken: the relay's mark on a host new to the account whose first token was renewed or nearly ended (FirstTokens).
public sealed record PresenceEntry(string Id, string Name, string Kind, DateTimeOffset Since, IReadOnlyList<string>? Caps = null,
    string? FirstToken = null);

// One of the account's machines that is not connected, as the relay's roster remembers it
// (docs/protocol/roster.md).
public sealed record KnownMachine(string Id, string Name, string Kind, DateTimeOffset LastSeen, string? Start = null, string? FirstToken = null)
{
    // The words for an offline machine whose start mode is recorded; "Offline" when it is not.
    public string StatusWords => StartModes.Words(Start);
}

// The relay's mark on a host new to the account (docs/protocol/roster.md, "firstToken"; Eng m201): its first connection came with a
// renewed token, or one near its end, which is what a token taken from another machine looks like. Anything else is no mark.
public static class FirstTokens
{
    public const string Renewed = "renewed", NearExpiry = "near-expiry";
    public static string? Clean(string? s) => s is Renewed or NearExpiry ? s : null;
    public static string? Words(string? s) => Clean(s) switch
    {
        Renewed => "First joined with a renewed sign-in, not a new one: make sure this machine is yours",
        NearExpiry => "First joined with a sign-in near its end, not a new one: make sure this machine is yours",
        _ => null,
    };
}

// How a host starts, as it declares it in hello (docs/protocol/roster.md): "boot" starts without
// anyone signed in, "logon" only when a person signs in. Anything else is not recorded.
public static class StartModes
{
    public const string Boot = "boot", Logon = "logon";
    public static string? Clean(string? s) => s is Boot or Logon ? s : null;
    public static string Words(string? s) => s switch
    {
        Boot => "Signed out: waiting for sign-in",
        Logon => "Logon only: starts when you sign in",
        _ => "Offline",
    };
}

// One presence message's lists, published together (#206), never mixed across messages.
public sealed record PresenceSnapshot(IReadOnlyList<PresenceEntry> Presence, IReadOnlyList<KnownMachine>? Known)
{
    // Exactly one preceding wire message, not a poll: older relays can omit a host transiently.
    // Its own Previous is null, so the latest snapshot does not retain an unbounded history.
    public PresenceSnapshot? Previous { get; init; }
}

public sealed record PushResult(int Status, string? Error);

public sealed class RelayRefusedException(WebSocketCloseStatus? status, string? reason)
    : Exception($"relay closed the connection: {(int?)status} {reason}")
{
    public int? Code => (int?)status;
    // As the relay sent it.
    public string? Reason => reason;
}

// One device's connection to the relay: sign in to it, prove the device key, then send
// and receive opaque frames addressed by device id.
public sealed class RelayClient : IAsyncDisposable, IRelayMessageSocket
{
    readonly ClientWebSocket ws;
    readonly SemaphoreSlim sendLock = new(1, 1);
    Task loop = Task.CompletedTask;
    Task dispatch = Task.CompletedTask;

    // Data can arrive before anyone is listening: peers learn of a device from presence,
    // which the relay sends before "ready", and the caller attaches its handler only after
    // ConnectAsync returns. A dropped Msg1 is never resent, so the channel attempt would
    // time out. Every data frame goes through this queue, in order, to one dispatcher that
    // starts once a handler is attached. Bounded so a client that never attaches one cannot
    // be made to hold unlimited data.
    readonly Channel<(string From, byte[] Payload)> inbound = Channel.CreateBounded<(string, byte[])>(
        new BoundedChannelOptions(1024) { SingleReader = true, SingleWriter = true, FullMode = BoundedChannelFullMode.DropWrite });
    readonly TaskCompletionSource<Func<string, byte[], Task>> handler = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public string DeviceId { get; }
    // The relay this connection is to; a blob URL is only followed to it or to Azure Storage.
    public Uri Relay { get; }
    public string AccountId { get; private set; } = "";
    // The largest blob (stored bytes) the relay's blob store takes, or 0 when it has none.
    public long BlobMaxBytes { get; private set; }
    // The largest feedback bundle (stored bytes) the relay takes, or 0 when it takes none.
    public long FeedbackMaxBytes { get; private set; }
    // The signed-record budget this connection's relay negotiated in ready; 16 KiB from one that did not.
    public int RegistryRecordMaxBytes { get; private set; } = RegistryStreamProtocol.LegacyMaxRecordBytes;
    // What the relay advertised in this connection's ready; empty from an older relay. A new
    // connection reads it afresh, so a reconnect to an older relay never keeps a capability.
    public IReadOnlySet<string> Capabilities { get; private set; } = new HashSet<string>();
    public static IReadOnlySet<string> ReadCapabilities(JsonElement ready) =>
        ready.TryGetProperty("capabilities", out var caps) && caps.ValueKind == JsonValueKind.Array
            ? caps.EnumerateArray().Where(c => c.ValueKind == JsonValueKind.String).Select(c => c.GetString()!).ToHashSet(StringComparer.Ordinal)
            : new HashSet<string>();
    public string Login { get; private set; } = "";
    // A fresh token for this account the relay gave this connection as it was admitted (TokenRenewal), to save like a sign-in.
    public (string Token, DateTimeOffset ExpiresAt)? Renewal { get; private set; }
    PresenceSnapshot snapshot = new([], null);
    // Both lists from the same presence message: read this, not Presence then Known, wherever the
    // two must agree (who the account's machines are).
    public PresenceSnapshot Snapshot => Volatile.Read(ref snapshot);
    public IReadOnlyList<PresenceEntry> Presence => Snapshot.Presence;
    // The account's machines that are offline, most recently seen first; null while the relay
    // keeps no roster (an older relay, or one with it off), so nothing can be forgotten either.
    public IReadOnlyList<KnownMachine>? Known => Snapshot.Known;
    public RelayRegistrySnapshot? RegistrySnapshot => registryStream.Snapshot;
    public string? RegistryStreamError => Volatile.Read(ref registryStreamCleanupError) ?? registryStream.Error;
    public event Action? RegistryChanged;
    readonly RelayRegistryStream registryStream;
    string? registryStreamCleanupError;
    public void StartRegistryStream() => registryStream.Start(Capabilities.Contains("registryStreamV1"));

    // Called in order, one frame at a time, so frames from one sender are handled in the
    // order they were sent, which Noise transport messages require. Set once.
    public Func<string, byte[], Task>? OnData
    {
        get => handler.Task.IsCompletedSuccessfully ? handler.Task.Result : null;
        set
        {
            ArgumentNullException.ThrowIfNull(value);
            if (!handler.TrySetResult(value)) { throw new InvalidOperationException("the data handler is already set"); }
        }
    }
    public event Action<IReadOnlyList<PresenceEntry>>? PresenceChanged;
    public event Action<string>? Undeliverable;

    readonly ConcurrentDictionary<long, TaskCompletionSource<PushResult>> pushes = new();
    long nextPush;
    readonly ConcurrentDictionary<long, TaskCompletionSource<JsonElement>> blobRequests = new();
    readonly ConcurrentDictionary<long, TaskCompletionSource<string?>> forgets = new();
    readonly ConcurrentDictionary<long, RegistryReply> registries = new();
    readonly ConcurrentDictionary<long, TaskCompletionSource<JsonElement>> registryPuts = new();
    // Match the publisher's record sizing; escaping valid '+' names can double the record.
    static readonly JsonSerializerOptions RegistryJson = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    readonly ConcurrentDictionary<long, TaskCompletionSource<JsonElement>> rosterReads = new();
    readonly ConcurrentDictionary<long, TaskCompletionSource<JsonElement>> seatRequests = new();
    readonly ConcurrentDictionary<long, TaskCompletionSource<JsonElement>> renewRequests = new();

    // Frames held for a handler that is not attached yet.
    internal int QueuedFrames => inbound.Reader.Count;

    // Asks the relay to deliver an already-encrypted Web Push body (WebPushCrypto) to a
    // subscription's endpoint. Status is the push service's HTTP status (201 accepted;
    // 404/410 mean the subscription is gone), or 0 with the relay's reason for refusing.
    public async Task<PushResult> PushAsync(string endpoint, byte[] body, int ttl = 3600, string urgency = "high", string? topic = null)
    {
        var id = Interlocked.Increment(ref nextPush);
        var tcs = new TaskCompletionSource<PushResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        pushes[id] = tcs;
        try
        {
            await SendTextAsync(new { t = "push", id, endpoint, body = Convert.ToBase64String(body), ttl, urgency, topic }, default);
            return await tcs.Task.WaitAsync(TimeSpan.FromSeconds(30));
        }
        finally { pushes.TryRemove(id, out _); }
    }

    // The blob store (docs/protocol/blobs.md): a write-once URL for one blob for the device
    // 	o, sized as BlobFormat.StoredSize says. The ticket names the blob from then on.
    public async Task<BlobSlot> BlobPutAsync(string to, long storedSize, CancellationToken ct = default)
    {
        var r = await BlobRequestAsync(id => new { t = "blob-put", id, to, size = storedSize }, ct);
        return new BlobSlot(r.GetProperty("blob").GetString()!, r.GetProperty("url").GetString()!, r.GetProperty("expires").GetDateTimeOffset());
    }

    // Beta feedback (docs/protocol/feedback.md): a create-only URL for one bundle already sealed
    // to the feedback key, sized to a bucket (BlobFormat.StoredSize). Nothing can be read back.
    public async Task<BlobSlot> FeedbackPutAsync(long storedSize, CancellationToken ct = default)
    {
        var r = await BlobRequestAsync(id => new { t = "feedback-put", id, size = storedSize }, ct);
        return new BlobSlot("", r.GetProperty("url").GetString()!, r.GetProperty("expires").GetDateTimeOffset());
    }

    // A short-lived read URL for a blob sent to this device, and its stored size.
    public async Task<BlobLocation> BlobGetAsync(string blob, CancellationToken ct = default)
    {
        var r = await BlobRequestAsync(id => new { t = "blob-get", id, blob }, ct);
        return new BlobLocation(r.GetProperty("url").GetString()!, r.GetProperty("size").GetInt64());
    }

    // Deletes a blob this device sent or received; true if it was there.
    public async Task<bool> BlobDeleteAsync(string blob, CancellationToken ct = default)
    {
        var r = await BlobRequestAsync(id => new { t = "blob-delete", id, blob }, ct);
        return r.TryGetProperty("deleted", out var d) && d.ValueKind == JsonValueKind.True;
    }

    // How long a blob request waits for the relay's answer. Test use: shorter.
    internal TimeSpan BlobRequestFor { get; set; } = TimeSpan.FromSeconds(30);

    async Task<JsonElement> BlobRequestAsync(Func<long, object> message, CancellationToken ct)
    {
        var id = Interlocked.Increment(ref nextPush);
        var tcs = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        blobRequests[id] = tcs;
        try
        {
            await SendTextAsync(message(id), ct);
            var r = await tcs.Task.WaitAsync(BlobRequestFor, ct);
            if (r.TryGetProperty("error", out var e) && e.GetString() is { } why) { throw new BlobRefusedException(why); }
            return r;
        }
        finally { blobRequests.TryRemove(id, out _); }
    }

    // Asks the relay to forget one of the account's machines that is offline: null when it has,
    // or the relay's reason (not-allowed, online, not-found, rate-limited, disabled). Only a
    // person's device (app, pwa, phone) may; the relay refuses any other.
    public async Task<string?> ForgetAsync(string machine, CancellationToken ct = default)
    {
        if (Known is null) { return "unsupported"; }
        var id = Interlocked.Increment(ref nextPush);
        var tcs = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        forgets[id] = tcs;
        try
        {
            await SendTextAsync(new { t = "forget", id, machine }, ct);
            return await tcs.Task.WaitAsync(TimeSpan.FromSeconds(30), ct);
        }
        finally { forgets.TryRemove(id, out _); }
    }

    // A full snapshot for this host alone; the relay binds it to the authenticated device.
    public async Task RegistryPutAsync(JsonElement record, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var id = Interlocked.Increment(ref nextPush);
        var done = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        registryPuts[id] = done;
        try
        {
            await SendTextAsync(new { t = "registry-put", id, record }, ct, RegistryJson);
            var result = await done.Task.WaitAsync(TimeSpan.FromSeconds(30), ct);
            if (result.TryGetProperty("error", out var error) && error.GetString() is { } why)
            {
                throw new RegistryPublicationRefusedException(why);
            }
        }
        finally { registryPuts.TryRemove(id, out _); }
    }

    // Asks the relay for the account's session registry (docs/protocol/roster.md): one frame per
    // machine, as the relay sent it. Throws with the relay's reason when it refuses (slow-down).
    public Task<IReadOnlyList<JsonElement>> RegistryGetAsync(CancellationToken ct = default) => RegistryGetAsync(includeKnown: false, ct: ct);

    public async Task<IReadOnlyList<JsonElement>> RegistryGetAsync(bool includeKnown, CancellationToken ct = default)
    {
        var id = Interlocked.Increment(ref nextPush);
        var entry = new RegistryReply(includeKnown);
        registries[id] = entry;
        try
        {
            await SendTextAsync(new { t = "registry-get", id }, ct);
            return await entry.Done.Task.WaitAsync(TimeSpan.FromSeconds(30), ct);
        }
        finally { registries.TryRemove(id, out _); }
    }

    // The relay's copy of the account's signed device roster (docs/protocol/devices.md), as the
    // relay sent it and nothing more: the entries are untrusted text the caller must verify itself.
    // Null when the relay has no roster to give (an older relay, or its store is unavailable).
    public async Task<RelayRoster?> GetRosterAsync(CancellationToken ct = default)
    {
        var id = Interlocked.Increment(ref nextPush);
        var tcs = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        rosterReads[id] = tcs;
        try
        {
            await SendTextAsync(new { t = "roster-get", id }, ct);
            var r = await tcs.Task.WaitAsync(TimeSpan.FromSeconds(30), ct);
            if (r.TryGetProperty("error", out _) || !r.TryGetProperty("entries", out var entries) || entries.ValueKind != JsonValueKind.Array) { return null; }
            return new RelayRoster(
                r.TryGetProperty("mode", out var mode) && mode.ValueKind == JsonValueKind.String ? mode.GetString()! : "unknown",
                r.TryGetProperty("generation", out var g) && g.ValueKind == JsonValueKind.String ? g.GetString() : null,
                [.. entries.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!)]);
        }
        finally { rosterReads.TryRemove(id, out _); }
    }

    // Asks the relay to move the account to enforce (devices.md, "The relay's enforce mode"): honoured only for an active person
    // device, one way. True when it is now in enforce.
    public async Task<bool> EnforceRosterAsync(CancellationToken ct = default)
    {
        var id = Interlocked.Increment(ref nextPush);
        var tcs = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        rosterReads[id] = tcs;
        try
        {
            await SendTextAsync(new { t = "roster-enforce", id }, ct);
            var r = await tcs.Task.WaitAsync(TimeSpan.FromSeconds(30), ct);
            return !r.TryGetProperty("error", out var e) || e.ValueKind == JsonValueKind.Null;
        }
        finally { rosterReads.TryRemove(id, out _); }
    }

    // One roleSeatsV1 request (docs/design/roster-seats-phase1.md "Wire"): message builds the frame from its id; the reply is
    // the relay's seat-result. Callers check the roleSeatsV1 capability first; an older relay never answers.
    public async Task<JsonElement> SeatRequestAsync(Func<long, object> message, CancellationToken ct = default)
    {
        var id = Interlocked.Increment(ref nextPush);
        var tcs = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        seatRequests[id] = tcs;
        try
        {
            await SendTextAsync(message(id), ct);
            return await tcs.Task.WaitAsync(TimeSpan.FromSeconds(30), ct);
        }
        finally { seatRequests.TryRemove(id, out _); }
    }

    // Asks the relay to renew this connection's account token (TokenRenewal on an open connection): it answers with a fresh challenge,
    // which this device proves with its key (Wire.RenewProofMac), then with the token or a refusal. Null when refused, not due, or
    // unanswered (an older relay never answers); the token travels only on this connection.
    public async Task<(string Token, DateTimeOffset ExpiresAt)?> RenewTokenAsync(P256KeyPair key, CancellationToken ct = default)
    {
        var id = Interlocked.Increment(ref nextPush);
        try
        {
            var challenge = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
            renewRequests[id] = challenge;
            await SendTextAsync(new { t = "token-renew", id }, ct);
            var c = await challenge.Task.WaitAsync(TimeSpan.FromSeconds(30), ct);
            if (c.GetProperty("t").GetString() != "token-challenge") { return null; }
            var eph = Wire.Unhex(c.GetProperty("eph").GetString()!);
            P256KeyPair.AssertOnCurve(eph);
            var nonce = Wire.Unhex(c.GetProperty("nonce").GetString()!);
            if (nonce.Length != 32) { return null; }
            var result = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
            renewRequests[id] = result;
            await SendTextAsync(new { t = "token-proof", id, mac = Wire.Hex(Wire.RenewProofMac(key.Dh(eph), nonce, AccountId)) }, ct);
            var r = await result.Task.WaitAsync(TimeSpan.FromSeconds(30), ct);
            return r.TryGetProperty("token", out var token) && token.ValueKind == JsonValueKind.String && token.GetString() is { Length: > 0 and <= 4096 } fresh
                && r.TryGetProperty("expiresAt", out var until) && until.ValueKind == JsonValueKind.String && until.TryGetDateTimeOffset(out var at) ? (fresh, at) : null;
        }
        catch (Exception e) when (e is TimeoutException or KeyNotFoundException or InvalidOperationException or FormatException or System.Security.Cryptography.CryptographicException) { return null; }
        finally { renewRequests.TryRemove(id, out _); }
    }

    // A token for the app beside this host, bound to the app's device id (A3; the relay's TokenRenewal.AppToken): only for a host whose
    // own token is bound. Null when refused or unanswered (an older relay never answers).
    // appPub: the app's public key; the relay derives the device id it binds the token to from it.
    public async Task<(string Token, DateTimeOffset ExpiresAt)?> AppTokenAsync(byte[] appPub, CancellationToken ct = default)
    {
        var id = Interlocked.Increment(ref nextPush);
        try
        {
            var result = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
            renewRequests[id] = result;
            await SendTextAsync(new { t = "app-token", id, pub = Wire.Hex(appPub) }, ct);
            var r = await result.Task.WaitAsync(TimeSpan.FromSeconds(30), ct);
            return r.TryGetProperty("token", out var token) && token.ValueKind == JsonValueKind.String && token.GetString() is { Length: > 0 and <= 4096 } fresh
                && r.TryGetProperty("expiresAt", out var until) && until.ValueKind == JsonValueKind.String && until.TryGetDateTimeOffset(out var at) ? (fresh, at) : null;
        }
        catch (Exception e) when (e is TimeoutException or InvalidOperationException) { return null; }
        finally { renewRequests.TryRemove(id, out _); }
    }

    // Ends, never faults, when the connection does; the caller then reconnects.
    public Task Completion => loop;
    public WebSocketCloseStatus? CloseStatus => ws.CloseStatus;
    public string? CloseReason => ws.CloseStatusDescription;

    RelayClient(ClientWebSocket ws, string deviceId, Uri relay)
    {
        this.ws = ws; DeviceId = deviceId; Relay = relay;
        registryStream = new(ct => SendTextAsync(new { t = "registry-subscribe" }, ct),
            ct => RegistryGetAsync(includeKnown: true, ct: ct), _ => RegistryChanged?.Invoke(), retryOnFailure: true);
        registryStream.Changed += () => RegistryChanged?.Invoke();
    }

    public static Uri SocketUri(Uri relay) => new UriBuilder(relay)
    {
        Scheme = relay.Scheme == "https" ? "wss" : "ws",
        Path = "/v1/ws",
    }.Uri;

    // kind is one of the relay's device kinds: host, app, pwa, phone or test.
    // boundTokens: a host that gives its app a token of the app's own (AppTokenAsync), so the relay binds its renewals to it (A3).
    public static async Task<RelayClient> ConnectAsync(Uri relay, string token, P256KeyPair key, string name, string kind, CancellationToken ct = default, string? start = null, bool streamRegistry = false, bool registryShards = false, IReadOnlyList<string>? caps = null, bool boundTokens = false)
    {
        var ws = new ClientWebSocket();
        // Keeps NATs, proxies and the hosting ingress from timing out an idle host. The timeout
        // makes it a ping that must be answered: a relay replica that vanished without a close
        // frame otherwise leaves the socket open, and the host unreachable, indefinitely.
        ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
        ws.Options.KeepAliveTimeout = TimeSpan.FromSeconds(30);
        RelayClient c;
        try
        {
            // admit=1 asks for the challenge with the opening (#603): it is then already here when
            // the hello has gone, and the proof follows at once. A relay from before it sends the
            // challenge after the hello, as always.
            await ws.ConnectAsync(new UriBuilder(SocketUri(relay)) { Query = "admit=1" }.Uri, ct);
            c = new RelayClient(ws, Wire.DeviceId(key.Public), relay);
            var hello = JsonSerializer.SerializeToNode(new { t = "hello", token, pub = Wire.Hex(key.Public), name, kind, start = StartModes.Clean(start),
                // Shard-carrier pages (cut 4, #6128) only for a reader that says it assembles them: the host's serving connection (cut 6).
                registry = registryShards ? (object)new { maxFrameBytes = RegistryStreamProtocol.MaxFrameBytes, stale = true, pages = true, shards = true }
                    : new { maxFrameBytes = RegistryStreamProtocol.MaxFrameBytes, stale = true, pages = true } })!.AsObject();
            // caps (#9133) only when there are some, so every other hello is as before.
            if (caps is { Count: > 0 }) { hello["caps"] = JsonSerializer.SerializeToNode(caps); }
            if (boundTokens) { hello["boundTokens"] = true; }
            await c.SendTextAsync(hello, ct);
            var challenge = await c.ReceiveControlAsync("challenge", ct);
            var eph = Wire.Unhex(challenge.GetProperty("eph").GetString()!);
            var nonce = Wire.Unhex(challenge.GetProperty("nonce").GetString()!);
            var early = challenge.TryGetProperty("early", out var e) && e.ValueKind == JsonValueKind.True;
            var mac = early ? Wire.EarlyProofMac(key.Dh(eph), nonce) : Wire.ProofMac(key.Dh(eph), nonce, challenge.GetProperty("account").GetString()!);
            await c.SendTextAsync(new { t = "proof", mac = Wire.Hex(mac) }, ct);
            var ready = await c.ReceiveControlAsync("ready", ct);
            if (ready.GetProperty("device").GetString() != c.DeviceId) { throw new CryptographicException("relay assigned a different device id"); }
            c.AccountId = early ? ready.GetProperty("account").GetString()! : challenge.GetProperty("account").GetString()!;
            c.Login = ready.GetProperty("login").GetString() ?? "";
            // A renewed token (the relay's TokenRenewal), only from this admitted connection's ready; absent or malformed is none.
            if (ready.TryGetProperty("renewal", out var renewal) && renewal.ValueKind == JsonValueKind.Object
                && renewal.TryGetProperty("token", out var renewedToken) && renewedToken.ValueKind == JsonValueKind.String && renewedToken.GetString() is { Length: > 0 and <= 4096 } fresh
                && renewal.TryGetProperty("expiresAt", out var renewedUntil) && renewedUntil.ValueKind == JsonValueKind.String && renewedUntil.TryGetDateTimeOffset(out var until))
            { c.Renewal = (fresh, until); }
            c.Capabilities = ReadCapabilities(ready);
            c.RegistryRecordMaxBytes = RegistryStreamProtocol.RecordBudget(ready);
            if (ready.TryGetProperty("feedback", out var fb) && fb.ValueKind == JsonValueKind.Object && fb.TryGetProperty("max", out var fmax) && fmax.TryGetInt64(out var fm)) { c.FeedbackMaxBytes = Math.Max(0, fm); }
            // Absent from a relay without a blob store, and from one that predates it.
            if (ready.TryGetProperty("blobs", out var blobs) && blobs.ValueKind == JsonValueKind.Object && blobs.TryGetProperty("max", out var max) && max.TryGetInt64(out var m)) { c.BlobMaxBytes = Math.Max(0, m); }
        }
        catch
        {
            ws.Dispose();
            throw;
        }
        c.loop = Task.Run(c.RunAsync);
        c.dispatch = Task.Run(c.DispatchAsync);
        if (streamRegistry) { c.StartRegistryStream(); }
        return c;
    }

    void Enqueue(byte[] data)
    {
        if (data.Length > 1 + Wire.IdBytes && data[0] == Wire.DataFrame)
        {
            inbound.Writer.TryWrite((Wire.Hex(data.AsSpan(1, Wire.IdBytes)), data[(1 + Wire.IdBytes)..]));
        }
    }

    async Task DispatchAsync()
    {
        var h = await handler.Task;
        await foreach (var (from, payload) in inbound.Reader.ReadAllAsync())
        {
            // One frame the handler cannot cope with must not stop delivery of the rest.
            try { await h(from, payload); }
            catch (Exception) { }
        }
    }

    public Task SendAsync(string peerId, byte[] payload, CancellationToken ct = default) => SendAsync(peerId, () => payload, ct);

    // payload is called only once this frame's turn has come: after the lock and the
    // pacing, both of which ct can cancel. A channel encrypts there, so a send cancelled
    // while it waits spends no Noise nonce. Once the frame is made it is written whole,
    // never cut off part way, which would corrupt the socket for every other channel.
    internal async Task SendAsync(string peerId, Func<byte[]> payload, CancellationToken ct)
    {
        if (!Wire.IsDeviceId(peerId)) { throw new ArgumentException("not a device id", nameof(peerId)); }
        await sendLock.WaitAsync(ct);
        try
        {
            await PaceAsync(ct);
            var frame = Wire.DataFrameBytes(peerId, payload());
            await ws.SendAsync(frame, WebSocketMessageType.Binary, true, CancellationToken.None);
        }
        finally { sendLock.Release(); }
    }

    // The relay closes a connection that sends more than its limit in a second (4008, 200
    // by default). The spike never came near it; a host sending a subscription's snapshot,
    // one event per session, does. So sends wait rather than burst: at most this many in
    // any PaceWindow, under the relay's limit. Zero turns pacing off.
    public int MaxFramesPerSecond { get; set; } = 150;
    // Longer than the relay's second because the relay counts a frame when it reads it, in
    // fixed one-second windows, not when it was sent. A burst it reads late (its read loop
    // held up on a busy machine, or the frames held up on the way) lands in the same window
    // as the next burst, read on time. Pacing to N in every second of the sender's own let
    // one of the relay's windows hold up to 2N, and busy CI runners were cut off with 4008
    // mid-burst. The frames the relay reads in one of its windows were sent within that
    // second plus how much later the earliest of them was read than the latest, so spacing N
    // over 1.5 s keeps every window to N while that lag stays under half a second.
    internal static readonly TimeSpan PaceWindow = TimeSpan.FromMilliseconds(1500);
    // Test use: a window held open, so a send that must wait for it cannot be let through by a
    // slow machine running past the real one.
    internal TimeSpan? PaceWindowOverride { get; set; }
    readonly Queue<long> recentSends = new();

    // Called under sendLock, so waiting here holds back every later send, in order.
    async Task PaceAsync(CancellationToken ct)
    {
        while (Pace(recentSends, Environment.TickCount64, MaxFramesPerSecond, PaceWindowOverride) is { } wait) { await Task.Delay(wait, ct); }
    }

    // How long the next send must wait, given when the latest ones went (oldest first); null
    // when it may go now, and then it is counted as sent.
    internal static TimeSpan?     Pace(Queue<long> recentSends, long now, int limit, TimeSpan? windowOverride = null)
    {
        if (limit <= 0) { return null; }
            var window = (long)(windowOverride ?? PaceWindow).TotalMilliseconds;
        while (recentSends.Count > 0 && now - recentSends.Peek() >= window) { recentSends.Dequeue(); }
        if (recentSends.Count < limit) { recentSends.Enqueue(now); return null; }
        return TimeSpan.FromMilliseconds(window - (now - recentSends.Peek()) + 1);
    }

    // Test use: what the keep-alive does when no pong comes back, to a receive already waiting.
    internal void AbortSocket() => ws.Abort();
    internal Task Receiving => receiving.Task;
    readonly TaskCompletionSource receiving = new(TaskCreationOptions.RunContinuationsAsynchronously);

    // Test use: control frames this client has no case for, such as the session registry's.
    internal event Action<JsonElement>? Unhandled;

    // Store-and-forward replies for RelayMessageConnection (X0), which sends only message-* controls.
    event Action<JsonElement>? messageControl;
    event Action<JsonElement>? IRelayMessageSocket.MessageControl { add => messageControl += value; remove => messageControl -= value; }
    // Relaxed escaping keeps base64 '+' one byte, so a full capsule stays within Wire.MaxFrame.
    Task IRelayMessageSocket.SendMessageControlAsync(object control, CancellationToken ct) => SendTextAsync(control, ct, RegistryJson);

    // Test use: send raw bytes the relay must refuse.
    internal async Task SendRawAsync(byte[] data, WebSocketMessageType type)
    {
        await sendLock.WaitAsync();
        try { await ws.SendAsync(data, type, true, default); }
        finally { sendLock.Release(); }
    }

    async Task SendTextAsync(object message, CancellationToken ct, JsonSerializerOptions? options = null)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(message, options);
        await sendLock.WaitAsync(ct);
        try
        {
            await PaceAsync(ct);
            await ws.SendAsync(bytes, WebSocketMessageType.Text, true, ct);
        }
        finally { sendLock.Release(); }
    }

    async Task<JsonElement> ReceiveControlAsync(string expected, CancellationToken ct)
    {
        while (true)
        {
            var frame = await Wire.ReceiveAsync(ws, Wire.MaxFrame, ct)
                ?? throw new RelayRefusedException(ws.CloseStatus, ws.CloseStatusDescription);
            if (frame.Type != WebSocketMessageType.Text) { Enqueue(frame.Data); continue; }
            var j = JsonDocument.Parse(frame.Data).RootElement;
            var t = j.GetProperty("t").GetString();
            if (t == expected) { return j; }
            if (t == "presence") { ApplyPresence(j); }
        }
    }

    async Task RunAsync()
    {
        try
        {
            while (ws.State == WebSocketState.Open)
            {
                // This client advertised RegistryStreamProtocol.MaxFrameBytes in its hello; only
                // registry and registry-changed text may use it (and the roster reply its own bound).
                var pending = Wire.ReceiveAsync(ws, RegistryStreamProtocol.MaxFrameBytes, Wire.MaxRosterFrame, default, discardOversizeText: true, recordType: "records.get-result");
                if (!pending.IsCompleted) { receiving.TrySetResult(); }
                var frame = await pending;
                if (frame is null) { break; }
                var (type, data) = frame.Value;
                if (type != WebSocketMessageType.Text && data.Length > Wire.MaxFrame) { throw new FrameTooLargeException(); }
                if (type == WebSocketMessageType.Text)
                {
                    // Empty: a text frame past even the roster's bound, dropped on the way in.
                    if (data.Length == 0) { continue; }
                    var j = JsonDocument.Parse(data).RootElement;
                    if (j.EnumerateObject().Count(p => p.NameEquals("t")) != 1) { throw new JsonException("invalid control type"); }
                    var messageType = j.GetProperty("t").GetString();
                    // Registry, sealed records and the roster have separate bounded control frames.
                    var bound = messageType switch { "roster" => Wire.MaxRosterFrame, "records.get-result" => Wire.MaxRecordFrame, "registry" or "registry-changed" => RegistryStreamProtocol.MaxFrameBytes, _ => Wire.MaxFrame };
                    if (data.Length > bound) { throw new FrameTooLargeException(); }
                    switch (messageType)
                    {
                        case "presence": ApplyPresence(j); break;
                        case "undeliverable": Undeliverable?.Invoke(j.GetProperty("to").GetString()!); break;
                        case "push-result":
                            if (pushes.TryRemove(j.GetProperty("id").GetInt64(), out var p))
                            {
                                p.TrySetResult(new PushResult(j.GetProperty("status").GetInt32(), j.TryGetProperty("error", out var err) ? err.GetString() : null));
                            }
                            break;
                        case "blob-result":
                        case "feedback-result":
                            if (blobRequests.TryRemove(j.GetProperty("id").GetInt64(), out var b)) { b.TrySetResult(j.Clone()); }
                            break;
                        case "token-challenge" or "token-renew-result" or "app-token-result":
                            if (j.TryGetProperty("id", out var renewId) && renewId.TryGetInt64(out var renewKey) && renewRequests.TryGetValue(renewKey, out var renew)) { renew.TrySetResult(j.Clone()); }
                            break;
                        // A custody message is answered as custody-result (subjectCustodyV1), on the same request IDs.
                        case "seat-result" or "custody-result":
                            if (j.TryGetProperty("id", out var sid) && sid.TryGetInt64(out var skey) && seatRequests.TryRemove(skey, out var seat)) { seat.TrySetResult(j.Clone()); }
                            else { Unhandled?.Invoke(j.Clone()); }
                            break;
                        case "roster" or "roster-enforce-result":
                            if (rosterReads.TryRemove(j.GetProperty("id").GetInt64(), out var rr)) { rr.TrySetResult(j.Clone()); }
                            break;
                        case "forget-result":
                            if (forgets.TryRemove(j.GetProperty("id").GetInt64(), out var f))
                            {
                                f.TrySetResult(j.TryGetProperty("error", out var why) && why.ValueKind == JsonValueKind.String ? why.GetString() : null);
                            }
                            break;
                        case "registry-result":
                            if (j.TryGetProperty("id", out var pid) && pid.TryGetInt64(out var pkey) && registryPuts.TryRemove(pkey, out var put)) { put.TrySetResult(j.Clone()); }
                            else { Unhandled?.Invoke(j.Clone()); }
                            break;
                        case "registry":
                            if (j.TryGetProperty("id", out var rid) && rid.TryGetInt64(out var rkey) && registries.TryGetValue(rkey, out var r))
                            {
                                // Keep this wording: the fleet tools retry a registry-rate refusal by matching it (reply-session.ps1). It names the old
                                // 2 s rule; change both together.
                                if (j.TryGetProperty("error", out var rerr)) { r.Done.TrySetException(new InvalidOperationException(rerr.GetString() == "slow-down" ? "refused: the relay allows one registry read every 2 seconds; try again in a few seconds" : "refused: " + rerr.GetString())); }
                                else if (j.TryGetProperty("known", out _))
                                {
                                    if (r.IncludeKnown) { r.Add(j); }
                                    r.Done.TrySetResult(r.Machines);
                                }
                                else { r.Add(j); }
                            }
                            else { Unhandled?.Invoke(j.Clone()); }
                            break;
                        case "registry-changed":
                            registryStream.ApplyChanged(j);
                            Unhandled?.Invoke(j.Clone());
                            break;
                        case "message-result" or "message-deliver": messageControl?.Invoke(j.Clone()); break;
                        default: Unhandled?.Invoke(j.Clone()); break;
                    }
                }
                else { Enqueue(data); }
            }
        }
        // The receive passes no token, so a cancellation here is the socket aborting itself: a
        // keep-alive pong that never came throws OperationCanceledException ("Aborted"), not a
        // WebSocketException, and faulted Completion with it. The host awaits Completion and
        // disposes this, and the fault crashed it minutes after a relay deploy (#40).
        catch (Exception e) when (e is WebSocketException or OperationCanceledException or IOException or ObjectDisposedException) { }
        // An oversized frame is a relay protocol violation: end this connection cleanly so
        // the caller reconnects, rather than faulting Completion and taking the host down.
        catch (FrameTooLargeException)
        {
            try { await ws.CloseOutputAsync((WebSocketCloseStatus)CloseCodes.TooLarge, "frame-too-large", default); } catch (WebSocketException) { }
        }
        // A malformed control message from the relay ends the connection; the caller reconnects.
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException or FormatException) { }
        registryStream.Stop();
        inbound.Writer.TryComplete();
        // Lets the dispatcher finish even if nobody ever attached a handler.
        handler.TrySetResult((_, _) => Task.CompletedTask);
        foreach (var p in pushes.Values) { p.TrySetException(new IOException("relay connection ended")); }
        foreach (var b in blobRequests.Values) { b.TrySetException(new IOException("relay connection ended")); }
        foreach (var f in forgets.Values) { f.TrySetException(new IOException("relay connection ended")); }
        foreach (var r in registries.Values) { r.Done.TrySetException(new IOException("relay connection ended")); }
        foreach (var p in registryPuts.Values) { p.TrySetException(new IOException("relay connection ended before registry publication completed")); }
        foreach (var r in rosterReads.Values) { r.TrySetException(new IOException("relay connection ended")); }
        foreach (var s in seatRequests.Values) { s.TrySetException(new IOException("relay connection ended")); }
        if (ws.State is WebSocketState.Open or WebSocketState.CloseReceived)
        {
            try { await ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, default); }
            catch (Exception e) when (e is WebSocketException or OperationCanceledException or IOException or ObjectDisposedException) { }
        }
    }

    void ApplyPresence(JsonElement j)
    {
        IReadOnlyList<PresenceEntry> presence = [.. j.GetProperty("devices").EnumerateArray().Select(d => new PresenceEntry(
            d.GetProperty("id").GetString()!, d.GetProperty("name").GetString()!,
            d.GetProperty("kind").GetString()!, d.GetProperty("since").GetDateTimeOffset(),
            d.TryGetProperty("caps", out var cp) ? PeerCaps.Clean(cp) : null, FirstTokenOf(d)))];
        IReadOnlyList<KnownMachine>? known = j.TryGetProperty("known", out var k) && k.ValueKind == JsonValueKind.Array
            ? [.. k.EnumerateArray().Select(d => new KnownMachine(
                d.GetProperty("id").GetString()!, d.GetProperty("name").GetString()!,
                d.GetProperty("kind").GetString()!, d.GetProperty("lastSeen").GetDateTimeOffset(),
                d.TryGetProperty("start", out var st) && st.ValueKind == JsonValueKind.String ? StartModes.Clean(st.GetString()) : null, FirstTokenOf(d)))]
            : null;
        var previous = Snapshot with { Previous = null };
        Volatile.Write(ref snapshot, new PresenceSnapshot(presence, known) { Previous = previous });
        PresenceChanged?.Invoke(presence);
    }

    static string? FirstTokenOf(JsonElement d) =>
        d.TryGetProperty("firstToken", out var f) && f.ValueKind == JsonValueKind.String ? FirstTokens.Clean(f.GetString()) : null;

    public async Task<PresenceEntry> WaitForPeerAsync(Func<PresenceEntry, bool> match, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            var hit = Presence.FirstOrDefault(p => p.Id != DeviceId && match(p));
            if (hit != null) { return hit; }
            await Task.Delay(50);
        }
        throw new TimeoutException("peer did not appear");
    }

    public async ValueTask DisposeAsync()
    {
        registryStream.Stop();
        if (ws.State == WebSocketState.Open)
        {
            try
            {
                // CloseOutputAsync, not CloseAsync: the receive loop owns the receive side,
                // and sees the relay's close frame itself.
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, cts.Token);
            }
            catch (Exception e) when (e is WebSocketException or OperationCanceledException or InvalidOperationException) { }
        }
        // Disposal is cleanup, called from a finally: a loop that faulted anyway must not throw
        // here and replace whatever the caller was handling.
        try { await loop.WaitAsync(TimeSpan.FromSeconds(2)); } catch (Exception) { }
        try { await dispatch.WaitAsync(TimeSpan.FromSeconds(2)); } catch (Exception) { }
        try { await registryStream.Completion; }
        catch (OperationCanceledException) when (registryStream.Completion.IsCanceled) { }
        catch (Exception e) { Volatile.Write(ref registryStreamCleanupError, e.Message); }
        finally { ws.Dispose(); }
    }
}

// What the relay says its roster copy is: untrusted until a host verifies it.
public sealed record RelayRoster(string Mode, string? Generation, IReadOnlyList<string> Entries);
