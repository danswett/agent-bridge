using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text.Json;
using AgentBridge.Protocol;
using AgentBridge.Roster;
using AgentBridge.Transport;

namespace AgentBridge.Relay;

// Routes opaque frames between the devices of one account. It sees routing ids, sizes and
// timing, and nothing a session says: payloads are Noise ciphertext end to end.
public sealed class RelayHub(RelayOptions options, Tokens tokens, PushGateway push, BlobService blobs, FeedbackService feedback, MachineRoster roster, DeviceRoster deviceRoster, ReleaseHintWatcher releaseHints, RelayMetrics metrics, ILogger<RelayHub> log, AccountRecordService records, RelayMessageSockets messages, LaunchClaimService claims, RoleSeatBackend seatBackend)
{
    static readonly HashSet<string> Kinds = ["host", "app", "pwa", "phone", "test"];
    // WebSocket 1013, try again later: a registry subscriber that stopped reading.
    const int SlowSubscriber = 1013;
    // The kinds a person uses. Only these may forget a machine: never a host, which is where an
    // agent acts, nor a test device, nor any kind added later until it is put here.
    static readonly HashSet<string> PersonKinds = ["app", "pwa", "phone"];
    static readonly JsonSerializerOptions RegistryJson = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    readonly ConcurrentDictionary<string, ConcurrentDictionary<string, Connection>> accounts = new();
    readonly SessionRegistry registry = new(options.Roster.Time);
    internal SessionRegistry Registry => registry;
    readonly ConcurrentDictionary<string, TokenBucket> registryReads = new();
    readonly LogSampler socketLog = new(log, options.LogLinesPerMinute, options.LogTime);
    readonly TokenRenewal tokenRenewal = new(options, tokens, options.LogTime, log);
    long presenceVersion;

    public int Online => accounts.Values.Sum(a => a.Count);
    public (PublicWorkingMetric Working, DateTimeOffset Generated) ReadPublicWorking(string account)
    {
        if (Draining || !accounts.TryGetValue(account, out var devices)) { return (PublicFleetStats.Missing(), options.Roster.Time.GetUtcNow()); }
        lock (devices)
        {
            return Stream(account).Capture((_, _) =>
            {
                // A rehydrated row no host has confirmed yet is not a current count.
                var records = registry.Read(account).Select(r => registry.IsStale(account, r.Machine) ? r with { Fresh = false } : r).ToList();
                var now = options.Roster.Time.GetUtcNow();
                return (PublicFleetStats.Reduce(records, now), now);
            });
        }
    }
    // Sockets by device kind, for the live-sockets gauge. Kinds only, never an account or device.
    // Every configured hostname (and other) x every kind is listed, zero included, so a hostname
    // that has emptied reads 0 rather than vanishing like a relay that is down.
    public IEnumerable<(string Kind, string Site, int Count)> OnlineByKind()
    {
        var live = accounts.Values.SelectMany(a => a.Values).GroupBy(c => (c.Kind, c.Site)).ToDictionary(g => g.Key, g => g.Count());
        var sites = options.Hostnames.Select(h => h.ToLowerInvariant()).Append("other").Distinct();
        return sites.SelectMany(s => Kinds.Select(k => (k, s, live.GetValueOrDefault((k, s))))).ToList();
    }

    // The Host header reduced to a configured name or "other": never free text, so a client
    // cannot mint metric labels by sending its own.
    public string SiteOf(string? host)
    {
        if (string.IsNullOrEmpty(host)) { return "other"; }
        var name = host.Split(":")[0].TrimEnd(".".ToCharArray());
        return options.Hostnames.FirstOrDefault(h => h.Equals(name, StringComparison.OrdinalIgnoreCase))?.ToLowerInvariant() ?? "other";
    }

    // Set when the process is told to stop. Readiness then fails and new sockets are refused,
    // so a device told to reconnect (1012) lands on a replica that is staying, not this one.
    public bool Draining { get; private set; }

    // The roster's last write comes after this, when the app stops its writer (RosterWriter).
    public Task DrainAsync()
    {
        Draining = true;
        lock (sweeperGate) { registrySweeper?.Dispose(); registrySweeper = null; }
        return TimedCloseAllAsync();
    }

    async Task TimedCloseAllAsync()
    {
        var start = Stopwatch.GetTimestamp();
        try { await CloseAllAsync(); }
        finally { metrics.Drained(Stopwatch.GetElapsedTime(start)); }
    }

    // Confirm removals from storage, explicit forgets, or admission's roster cap. Existing
    // hosts need two messages too, not only a new host's first complete roster (#206).
    public async Task RosterChangedAsync(string accountId)
    {
        await BroadcastPresenceAsync(accountId);
        await BroadcastPresenceAsync(accountId);
    }

    // On shutdown, tell every device to reconnect now. A rolling deploy otherwise leaves old
    // sockets on the draining replica for up to its drain timeout (about 90 s observed on
    // Container Apps) while new devices land on the new one, and neither half sees the other.
    public Task CloseAllAsync() => Task.WhenAll(accounts.Values.SelectMany(a => a.Values).Select(c => c.CloseAsync(CloseCodes.Restarting, "restarting")));

    sealed class Connection(WebSocket ws, Account account, string deviceId, string name, string kind, string site, string? start = null, bool releaseHint = false, int registryFrameMax = Wire.MaxFrame, bool registryStaleAware = false, bool registryPagesAware = false, bool registryShardsAware = false)
    {
        public string? Start => start;
        // What a host said in hello that it answers (PeerCaps, #9133); null for any other kind or when it said nothing known.
        public IReadOnlyList<string>? Caps { get; init; }
        // Whether this host sent caps itself, and so reads them in presence; no other reader is sent the member (Eng, #9133).
        public bool ReadsCaps { get; init; }
        public bool ReleaseHint => releaseHint;
        // The largest registry frame this device said it takes in hello (RosterFields.ReaderFrameMax).
        public int RegistryFrameMax => registryFrameMax;
        public bool RegistryStaleAware => registryStaleAware;
        public bool RegistryPagesAware => registryPagesAware;
        public bool RegistryShardsAware => registryShardsAware;
        // Correlates one socket's log lines. Random and meaningless outside this process, so
        // logs carry no account, device or name (design §5.10).
        public string Tag { get; } = Convert.ToHexString(RandomNumberGenerator.GetBytes(4)).ToLowerInvariant();
        // When the token it holds ends, the public key it proved at admission, whether its account knew it before, and the renewal
        // challenge it was last sent (TokenRenewal; one connection's frames are read in turn, so these are never raced).
        public DateTimeOffset TokenExpires { get; set; }
        public bool TokenRenewed { get; init; }
        // The device its token is bound to (TokenClaims.Device; checked against the proven key at admission), and whether it said in
        // hello that it understands bound tokens (boundTokens), so its renewals are bound and its app gets a token of its own.
        public string? TokenDevice { get; set; }
        // An app token's host device (TokenClaims.Host): the app connection lasts while that host is not removed.
        public string? TokenHost { get; init; }
        public bool BoundTokens { get; init; }
        public int AppTokensIssued { get; set; }
        public byte[] PublicKey { get; init; } = [];
        public bool KnownBefore { get; set; }
        public (long Id, P256KeyPair Eph, byte[] Nonce)? RenewChallenge { get; set; }
        readonly SemaphoreSlim sendLock = new(1, 1);
        public WebSocket Socket => ws;
        public Account Account => account;
        public string DeviceId => deviceId;
        public string Name => name;
        public string Kind => kind;
        public string Site => site;
        public DateTimeOffset Since { get; } = DateTimeOffset.UtcNow;
        public long FramesIn, FramesOut, BytesIn, BytesOut;
        public long WindowStart = Environment.TickCount64;
        public int WindowFrames;
        public int RosterInFlight;
        // Seat messages this socket has running.
        public int SeatsInFlight;
        // Enforce only: the key is not in the roster. No control messages, no presence; it answers only a device that sent to it first.
        public volatile bool Pending;
        public readonly ConcurrentDictionary<string, byte> HeardFrom = new();
        public TokenBucket? RegistryReads;
        public volatile bool RegistrySubscribed;
        public bool RegistryOffered;
        RegistryOutbox? registryOutbox;

        // Queued, in order, off the sender's receive loop; bounded, and closed with 1013 past the bound.
        public void EnqueueRegistry(byte[] data) =>
            LazyInitializer.EnsureInitialized(ref registryOutbox, () => new RegistryOutbox(
                d => SendAsync(d, WebSocketMessageType.Text), () => { RegistrySubscribed = false; _ = CloseRegistryAsync(SlowSubscriber, "slow-subscriber"); })).Enqueue(data);

        // Once overflowed, a later registry-subscribe on this socket is ignored.
        public bool RegistryClosed => registryOutbox?.Closed == true || RegistryRefused;
        // A deployed reader ignores new refusal messages; closing invalidates its cached snapshot.
        public volatile bool RegistryRefused;

        public void RefuseRegistry()
        {
            RegistrySubscribed = false;
            RegistryRefused = true;
            _ = CloseRegistryAsync(CloseCodes.Restarting, RegistryStreamProtocol.UpdateNeeded);
        }

        // Abort after 2 s if the peer never answers: it must not keep its slot.
        async Task CloseRegistryAsync(int code, string reason)
        {
            try
            {
                await CloseAsync(code, reason);
                await Task.Delay(TimeSpan.FromSeconds(2));
                ws.Abort();
            }
            catch (Exception) { }
        }

        public async Task SendAsync(byte[] data, WebSocketMessageType type)
        {
            await sendLock.WaitAsync();
            try { await SendLockedAsync(data, type); }
            finally { sendLock.Release(); }
        }

        // The newest presence this device has been sent. Announcements are taken in order but
        // sent concurrently, so an older one could reach a device after a newer one and stay its
        // last word: a machine forgotten a moment earlier listed again (#151), or a device that
        // left listed as here. One older than what was sent is dropped instead.
        long presenceSent;
        bool rosterConfirmed;

        public async Task SendPresenceAsync(byte[] data, long version, bool hasRoster)
        {
            await sendLock.WaitAsync();
            try
            {
                if (version <= presenceSent) { return; }
                presenceSent = version;
                await SendLockedAsync(data, WebSocketMessageType.Text);
                // A returning host may have missed a forget while offline. Confirm its first
                // complete roster, including one loaded late, without weakening its two-frame guard.
                if (!hasRoster) { rosterConfirmed = false; }
                else if (Kind == "host" && !rosterConfirmed)
                {
                    await SendLockedAsync(data, WebSocketMessageType.Text);
                    rosterConfirmed = true;
                }
            }
            finally { sendLock.Release(); }
        }

        async Task SendLockedAsync(byte[] data, WebSocketMessageType type)
        {
            try
            {
                if (ws.State != WebSocketState.Open) { return; }
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                await ws.SendAsync(data, type, true, cts.Token);
            }
            catch (Exception e) when (e is WebSocketException or OperationCanceledException) { }
        }

        public Task SendJsonAsync(object message, JsonSerializerOptions? json = null) => SendAsync(JsonSerializer.SerializeToUtf8Bytes(message, json), WebSocketMessageType.Text);

        public async Task CloseAsync(int code, string reason)
        {
            await sendLock.WaitAsync();
            try { if (ws.State is WebSocketState.Open or WebSocketState.CloseReceived) { await ws.CloseOutputAsync((WebSocketCloseStatus)code, reason, default); } }
            catch (WebSocketException) { }
            finally { sendLock.Release(); }
        }
    }

    // A connection as message custody sees it: the proven account and device. Approval is read fresh from
    // the shared roster for every subscribe, offer and ACK, as put admission does, so a removal made through
    // another replica stops this socket too. A roster that cannot answer is unavailable, never approved.
    sealed class MessagePeer(Connection conn, DeviceRoster roster, CancellationToken disconnected) : IRelayMessagePeer
    {
        public string Account => conn.Account.Id;
        public string Device => conn.DeviceId;
        public string Kind => conn.Kind;
        public CancellationToken Disconnected => disconnected;
        public async Task<bool> ApprovedAsync(CancellationToken ct)
        {
            try { return await roster.HostsApprovedAsync(conn.Account.Id, conn.DeviceId, conn.DeviceId, ct); }
            catch (Exception e) when (!ct.IsCancellationRequested) { throw new IOException("device roster unavailable", e); }
        }
        public Task SendAsync(object control, CancellationToken ct) => conn.SendJsonAsync(control);
    }

    // early: the device asked for the challenge with the WebSocket's opening (?admit=1).
    public async Task RunAsync(WebSocket ws, CancellationToken aborted, bool early = false, string? host = null)
    {
        var opened = Stopwatch.GetTimestamp();
        using var handshakeTimeout = CancellationTokenSource.CreateLinkedTokenSource(aborted);
        handshakeTimeout.CancelAfter(TimeSpan.FromSeconds(15));
        Connection? conn;
        try { conn = await AdmitAsync(ws, early && options.EarlyChallenge, SiteOf(host), handshakeTimeout.Token); }
        catch (Exception e) when (e is OperationCanceledException or WebSocketException or JsonException or FormatException or KeyNotFoundException or InvalidOperationException or FrameTooLargeException)
        {
            await RefuseAsync(ws, CloseCodes.Protocol, "bad-hello");
            return;
        }
        if (conn is null) { return; }
        var admission = await deviceRoster.AdmissionAsync(conn.Account.Id, conn.DeviceId);
        if (admission == DeviceRoster.Admission.Removed)
        {
            metrics.Refused(CloseCodes.Removed);
            await conn.CloseAsync(CloseCodes.Removed, "removed");
            return;
        }
        // An app token whose host the account removed is a bad token now (Eng m210 (2)), refused as any bad token is.
        if (conn.TokenHost is { } tokenHost)
        {
            var hostAdmission = await deviceRoster.AdmissionAsync(conn.Account.Id, tokenHost);
            if (hostAdmission == DeviceRoster.Admission.Removed)
            {
                metrics.Refused(CloseCodes.AuthFailed);
                await conn.CloseAsync(CloseCodes.AuthFailed, "bad-token");
                return;
            }
            // The host's own read failing must not let a possibly removed host's app in: try again later.
            if (hostAdmission == DeviceRoster.Admission.Unavailable) { admission = DeviceRoster.Admission.Unavailable; }
        }
        // A latched account's store could not answer: turned away to try again, never served as if it were not in enforce.
        if (admission == DeviceRoster.Admission.Unavailable)
        {
            metrics.Refused(CloseCodes.Restarting);
            await conn.CloseAsync(CloseCodes.Restarting, "try-later");
            return;
        }
        conn.Pending = admission == DeviceRoster.Admission.Pending;

        var devices = accounts.GetOrAdd(conn.Account.Id, _ => new());
        // Check and register under one lock: two admissions racing near the cap must not
        // both see room.
        Connection? replaced;
        bool full;
        lock (devices)
        {
            full = !devices.TryGetValue(conn.DeviceId, out replaced) && devices.Count >= options.MaxDevicesPerAccount;
            // Enforce: at most MaxPending unapproved devices at once per account (design §4.4); the next is told too-many-devices.
            full |= conn.Pending && devices.Values.Count(d => d.Pending && d.DeviceId != conn.DeviceId) >= MaxPending;
            if (!full) { devices[conn.DeviceId] = conn; }
        }
        if (full)
        {
            metrics.Refused(CloseCodes.TooManyDevices);
            await conn.CloseAsync(CloseCodes.TooManyDevices, "too-many-devices");
            return;
        }
        if (replaced != null) { await replaced.CloseAsync(CloseCodes.Replaced, "replaced"); }
        // Whether the account knew this device before this connection (TokenRenewal).
        var knownBefore = conn.KnownBefore = roster.Known(conn.Account.Id, _ => false)?.Any(m => m.Id == conn.DeviceId) == true;
        // A host is recorded as itself: the id it proved and the name it gave, nothing a message says. One new to the account is marked
        // when its first token was a renewed or nearly ended one (the roster keeps the mark only for a machine it did not know).
        await roster.ConnectedAsync(conn.Account.Id, conn.DeviceId, conn.Name, conn.Kind, conn.Start,
            knownBefore ? null : tokenRenewal.FirstTokenMark(conn.TokenRenewed, conn.TokenExpires));

        metrics.Connected(conn.Kind, conn.Site);
        socketLog.Information("connect {Conn} {Kind}; {Count} online in account", conn.Tag, conn.Kind, devices.Count);
        // Announce before "ready", so peers learn of a device before it can send them anything.
        await RosterChangedAsync(conn.Account.Id);
        // blobs: present only with a blob store, so a device knows whether files over 256 KiB can go.
        // registry: the negotiated caps (docs/protocol/roster.md, "Negotiated registry caps").
        conn.RegistryOffered = RegistryFitsReader(conn);
        // A host past its token and key proof whose token ends within the window: its fresh token, in this frame only (TokenRenewal).
        var renewed = tokenRenewal.Offer(conn.Account, conn.DeviceId, conn.Kind, conn.TokenExpires, knownBefore, admission, conn.TokenDevice is not null || conn.BoundTokens);
        if (renewed is { } fresh) { conn.TokenExpires = fresh.ExpiresAt; if (conn.BoundTokens) { conn.TokenDevice = conn.DeviceId; } }
        var renewal = renewed is { } r ? new { token = r.Token, expiresAt = r.ExpiresAt } : null;
        await conn.SendJsonAsync(new { t = "ready", device = conn.DeviceId, account = conn.Account.Id, login = conn.Account.Login, blobs = blobs.Advertised, feedback = feedback.Advertised, registry = RosterFields.Advertised, renewal,
            capabilities = new[] { LaunchClaims.ReservationCapability, LaneErrors.RelayCapability, FleetSessionId.RelayCapability, SessionEvidence.RelayCapability, SessionRoles.RelayCapability, DisplayRoles.RelayCapability, RegistryStreamProtocol.RelayCapability, FleetLaunchOffers.RelayCapability, FleetLaunchOffers.SeatRolesCapability, MachineHealth.RelayCapability,
                RegistryStreamProtocol.MetadataCapability, RegistryStreamProtocol.DisplayRoleCapability, LaunchClaims.RelayCapability, RosterFieldObservedAt.RelayCapability, RosterFieldObservedAt.WidenedCapability, MachineHealth.LaneDeliveryCapability, RegistrySessionStates.RelayCapability, RosterModelContext.RelayCapability, MachineHealth.DevBoxKeepAwakeCapability, MachineHealth.HostBuildCapability, MachineHealth.HostStateCapability, MachineHealth.LoadBandCapability, MachineHealth.RosterStatsCapability, RosterScreenProof.RelayCapability, RegistryStreamProtocol.PagesCapability, RegistryStreamProtocol.DualViewCapability, RosterSessionHealth.RelayCapability, RosterDurableError.RelayCapability, RosterWait.RelayCapability, RegistryStreamProtocol.ShardsCapability, RoleSeatIngress.RelayCapability, RoleSeatIngress.CustodyCapability, RelayMessageIngress.RoleSendCapability, RosterExecutionIdentity.RelayCapability, RosterLaneHold.RelayCapability, RosterLastTool.RelayCapability, RosterTurn.RelayCapability, RosterTurnHold.RelayCapability, RosterReplaces.RelayCapability, RosterDoorbell.RelayCapability, LaunchIndexIngress.RelayCapability, RosterStopIntent.RelayCapability, RosterActivityTimes.RelayCapability }
                .Where(c => c != RegistryStreamProtocol.RelayCapability || conn.RegistryOffered)
                .Where(c => c is not (RoleSeatIngress.RelayCapability or RoleSeatIngress.CustodyCapability) || seatBackend.Store is not null)
                .Where(c => c != LaunchIndexIngress.RelayCapability || seatBackend.LaunchScopeKey is not null)
                .Where(c => c != RelayMessageIngress.RoleSendCapability || seatBackend.Store is not null && options.Messages.Enabled) });
        metrics.ConnectTime(conn.Kind, Stopwatch.GetElapsedTime(opened));

        string end = "closed";
        Exception? endedBy = null;
        // This socket's message custody: its worker offers only this device's own queued messages, and
        // the socket's end cancels and awaits it.
        using var gone = CancellationTokenSource.CreateLinkedTokenSource(aborted);
        var messageSocket = messages.Attach(new MessagePeer(conn, deviceRoster, gone.Token));
        try
        {
            using var hints = conn.ReleaseHint ? await releaseHints.SubscribeAsync(data => conn.SendAsync(data, WebSocketMessageType.Text)) : null;
            end = await ForwardAsync(conn, devices, messageSocket, aborted);
        }
        catch (Exception e) when (e is WebSocketException or OperationCanceledException) { end = "dropped"; endedBy = e; }
        finally
        {
            gone.Cancel();
            await messageSocket.DisposeAsync();
            // Update roster bookkeeping before removing the slot, under the broadcast lock.
            // Only remove this connection: a replacement may already hold the slot.
            lock (devices)
            {
                roster.Disconnected(conn.Account.Id, conn.DeviceId, conn.Kind);
                if (conn.Kind == "host" && devices.TryGetValue(conn.DeviceId, out var held) && ReferenceEquals(held, conn)) { lock (RegistryGate(conn.Account.Id)) { if (registry.Drop(conn.Account.Id, conn.DeviceId)) { NotifyRegistry(conn.Account.Id, new { t = "registry-changed", machine = conn.DeviceId, online = false, record = (object?)null }); } } }
                ((ICollection<KeyValuePair<string, Connection>>)devices).Remove(new(conn.DeviceId, conn));
            }
            // Read before our own close below: this is what the device sent, not our answer.
            var cause = DisconnectCause.Describe(endedBy, ws.CloseStatus);
            await conn.CloseAsync((int)WebSocketCloseStatus.NormalClosure, "");
            metrics.Disconnected(end);
            socketLog.Information("disconnect {Conn} ({End}) after {Seconds:F0}s; frames in {In} out {Out}, bytes in {BytesIn} out {BytesOut}; cause {Cause}",
                conn.Tag, end, (DateTimeOffset.UtcNow - conn.Since).TotalSeconds, conn.FramesIn, conn.FramesOut, conn.BytesIn, conn.BytesOut, cause);
            await BroadcastPresenceAsync(conn.Account.Id);
        }
    }

    // hello, challenge, proof, ready: two round trips after the WebSocket opens. With early, the
    // challenge is sent as soon as it opens, before hello: it arrives with the opening, the device
    // sends its hello and its proof together, and ready is one round trip later (#603). It carries
    // no account, since none is known before the token, and the proof is the early one, which
    // leaves the account out (Wire.EarlyProofMac). Either way the relay's ephemeral key and nonce
    // are this connection's alone, so a proof is good for nothing else.
    async Task<Connection?> AdmitAsync(WebSocket ws, bool early, string site, CancellationToken ct)
    {
        using var eph = P256KeyPair.Generate();
        var nonce = RandomNumberGenerator.GetBytes(32);
        if (early) { await SendJsonAsync(ws, new { t = "challenge", eph = Wire.Hex(eph.Public), nonce = Wire.Hex(nonce), early = true }, ct); }
        var hello = await ReceiveControlAsync(ws, ct);
        if (hello.GetProperty("t").GetString() != "hello") { await RefuseAsync(ws, CloseCodes.Protocol, "expected-hello"); return null; }
        var account = tokens.Validate(hello.GetProperty("token").GetString(), out TokenClaims? claims);
        if (account is null || claims is null) { await RefuseAsync(ws, CloseCodes.AuthFailed, "bad-token"); return null; }
        var pub = Wire.Unhex(hello.GetProperty("pub").GetString()!);
        try { P256KeyPair.AssertOnCurve(pub); }
        catch (CryptographicException) { await RefuseAsync(ws, CloseCodes.Protocol, "bad-key"); return null; }
        var kind = hello.GetProperty("kind").GetString() ?? "";
        if (!Kinds.Contains(kind)) { await RefuseAsync(ws, CloseCodes.Protocol, "bad-kind"); return null; }
        // A bound token is only for the device its key derives (the proof below proves that key), and an app's only for kind app:
        // anything else is refused as a bad token is, before any challenge, so a refusal says nothing of the device it is bound to.
        if (claims.Device is { } bound && bound != Wire.DeviceId(pub) || claims.App && kind != "app") { await RefuseAsync(ws, CloseCodes.AuthFailed, "bad-token"); return null; }
        var name = Clean(hello.GetProperty("name").GetString());
        // Only a host records how it starts, and only the two known words are kept.
        var start = kind == "host" && hello.TryGetProperty("start", out var st) && st.ValueKind == JsonValueKind.String ? st.GetString() : null;
        if (start is not ("boot" or "logon")) { start = null; }

        if (!early) { await SendJsonAsync(ws, new { t = "challenge", eph = Wire.Hex(eph.Public), nonce = Wire.Hex(nonce), account = account.Id }, ct); }
        var proof = await ReceiveControlAsync(ws, ct);
        var mac = proof.GetProperty("t").GetString() == "proof" ? Wire.Unhex(proof.GetProperty("mac").GetString()!) : [];
        var expected = early ? Wire.EarlyProofMac(eph.Dh(pub), nonce) : Wire.ProofMac(eph.Dh(pub), nonce, account.Id);
        if (!CryptographicOperations.FixedTimeEquals(mac, expected))
        {
            await RefuseAsync(ws, CloseCodes.ProofFailed, "proof-failed");
            return null;
        }
        return new Connection(ws, account, Wire.DeviceId(pub), name, kind, site, start, kind == "host" && ReleaseHints.IsCapable(hello), RosterFields.ReaderFrameMax(hello), RosterFields.ReaderHandlesStale(hello), RosterFields.ReaderHandlesPages(hello), RosterFields.ReaderHandlesShards(hello))
        {
            Caps = kind == "host" && hello.TryGetProperty("caps", out var cp) ? PeerCaps.Clean(cp) : null,
            ReadsCaps = kind == "host" && hello.TryGetProperty("caps", out var rc) && rc.ValueKind == JsonValueKind.Array,
            TokenExpires = claims.Expires,
            TokenRenewed = claims.Renewed,
            TokenDevice = claims.Device,
            TokenHost = claims.Host,
            PublicKey = pub,
            BoundTokens = kind == "host" && hello.TryGetProperty("boundTokens", out var boundTokens) && boundTokens.ValueKind == JsonValueKind.True,
        };
    }

    // Token renewal on an open connection (TokenRenewal; Eng m197): token-renew is answered with a fresh challenge (a new ephemeral and
    // nonce, never the admission's), which only the key the connection proved at admission can answer (Wire.RenewProofMac); a proof
    // spends its challenge. The device's roster admission is read again, then TokenRenewal's own rules decide. Refusals are fixed codes.
    async Task<object> RenewTokenAsync(Connection conn, string type, JsonElement m)
    {
        if (!m.TryGetProperty("id", out var idElement) || !idElement.TryGetInt64(out var id)) { return new { t = "token-renew-result", refused = "bad-request" }; }
        object Refused(string code) => new { t = "token-renew-result", id, refused = code };
        if (conn.Kind != "host") { return Refused("not-host"); }
        if (type == "token-renew")
        {
            conn.RenewChallenge?.Eph.Dispose();
            var eph = P256KeyPair.Generate();
            var nonce = RandomNumberGenerator.GetBytes(32);
            conn.RenewChallenge = (id, eph, nonce);
            return new { t = "token-challenge", id, eph = Wire.Hex(eph.Public), nonce = Wire.Hex(nonce) };
        }
        if (conn.RenewChallenge is not { } challenge || challenge.Id != id) { return Refused("no-challenge"); }
        conn.RenewChallenge = null;
        using (challenge.Eph)
        {
            byte[] mac;
            try { mac = m.TryGetProperty("mac", out var macElement) && macElement.ValueKind == JsonValueKind.String ? Wire.Unhex(macElement.GetString()!) : []; }
            catch (FormatException) { mac = []; }
            if (!CryptographicOperations.FixedTimeEquals(mac, Wire.RenewProofMac(challenge.Eph.Dh(conn.PublicKey), challenge.Nonce, conn.Account.Id))) { return Refused("proof-failed"); }
        }
        var admission = await deviceRoster.AdmissionAsync(conn.Account.Id, conn.DeviceId);
        if (tokenRenewal.Offer(conn.Account, conn.DeviceId, conn.Kind, conn.TokenExpires, conn.KnownBefore, admission, conn.TokenDevice is not null || conn.BoundTokens) is not { } renewed) { return Refused("not-renewed"); }
        conn.TokenExpires = renewed.ExpiresAt;
        // The token it now holds is bound to it (Offer binds for such a host), so its app may have one of its own at once.
        if (conn.BoundTokens) { conn.TokenDevice = conn.DeviceId; }
        return new { t = "token-renew-result", id, token = renewed.Token, expiresAt = renewed.ExpiresAt };
    }

    // A token for the app beside this host (TokenRenewal.AppToken; A3): app-token {id, device} from a host whose own token is bound to
    // it, answered app-token-result {id, token, expiresAt} or a fixed refused code. At most MaxAppTokens per connection.
    const int MaxAppTokens = 16;

    async Task<object> AppTokenAsync(Connection conn, JsonElement m)
    {
        if (!m.TryGetProperty("id", out var idElement) || !idElement.TryGetInt64(out var id)) { return new { t = "app-token-result", refused = "bad-request" }; }
        object Refused(string code) => new { t = "app-token-result", id, refused = code };
        if (conn.Kind != "host") { return Refused("not-host"); }
        if (conn.TokenDevice is null) { return Refused("not-bound"); }
        // The app's public key, from which its device id is derived here (Eng m210 (1)): never a device id the host names.
        string? device = null;
        try
        {
            if (m.TryGetProperty("pub", out var pubElement) && pubElement.ValueKind == JsonValueKind.String && Wire.Unhex(pubElement.GetString()!) is var appPub)
            { P256KeyPair.AssertOnCurve(appPub); device = Wire.DeviceId(appPub); }
        }
        catch (Exception e) when (e is FormatException or CryptographicException) { device = null; }
        if (device is null) { return Refused("bad-request"); }
        if (conn.AppTokensIssued >= MaxAppTokens) { return Refused("rate-limited"); }
        var admission = await deviceRoster.AdmissionAsync(conn.Account.Id, conn.DeviceId);
        if (tokenRenewal.AppToken(conn.Account, conn.DeviceId, conn.TokenDevice, conn.TokenExpires, device, admission, out var why) is not { } issued) { return Refused(why); }
        conn.AppTokensIssued++;
        return new { t = "app-token-result", id, token = issued.Token, expiresAt = issued.ExpiresAt };
    }

    async Task<string> ForwardAsync(Connection conn, ConcurrentDictionary<string, Connection> devices, RelayMessageSocket messageSocket, CancellationToken aborted)
    {
        var ws = conn.Socket;
        while (ws.State == WebSocketState.Open)
        {
            (WebSocketMessageType Type, byte[] Data)? frame;
            try { frame = await Wire.ReceiveAsync(ws, RosterFields.MaxFrameBytes, RosterFields.MaxFrameBytes, aborted, false, "records.put"); }
            catch (FrameTooLargeException)
            {
                await CloseAndDrainAsync(conn, CloseCodes.TooLarge, "frame-too-large");
                return "frame too large";
            }
            if (frame is null) { return "closed"; }
            var (type, data) = frame.Value;
            // These append/put messages have separate text bounds; other controls and binary do not.
            if (data.Length > Wire.MaxFrame && !(type == WebSocketMessageType.Text
                && (data.AsSpan().StartsWith("{\"t\":\"records.put\""u8) || conn.Kind == "host" && data.AsSpan().StartsWith("{\"t\":\"registry-put\""u8)
                    || data.Length <= DeviceRoster.MaxAppendFrameBytes && data.AsSpan().StartsWith("{\"t\":\"roster-append\""u8))))
            {
                await CloseAndDrainAsync(conn, CloseCodes.TooLarge, "frame-too-large");
                return "frame too large";
            }
            if (type == WebSocketMessageType.Text)
            {
                // The control messages a device sends after admission: forward a push, or ask the
                // blob store for a URL (Blobs.cs). Each counts against the frame rate.
                if (!WithinRate(conn))
                {
                    metrics.RateLimited("frames");
                    await CloseAndDrainAsync(conn, CloseCodes.RateLimited, "rate-limited");
                    return "rate limited";
                }
                JsonElement m;
                try { m = JsonDocument.Parse(data).RootElement; } catch (JsonException) { continue; }
                // Dispatch reads the last duplicate t, so the prefix alone is not enough.
                var limit = m.ValueKind == JsonValueKind.Object && m.TryGetProperty("t", out var largeType) && largeType.ValueKind == JsonValueKind.String
                    ? largeType.GetString() switch { "records.put" => Wire.MaxRecordFrame, "roster-append" => DeviceRoster.MaxAppendFrameBytes, "registry-put" when conn.Kind == "host" => RosterFields.MaxFrameBytes, _ => Wire.MaxFrame }
                    : Wire.MaxFrame;
                if (data.Length > limit)
                {
                    await CloseAndDrainAsync(conn, CloseCodes.TooLarge, "frame-too-large");
                    return "frame too large";
                }
                if (m.ValueKind == JsonValueKind.Object && m.TryGetProperty("t", out var renewType)
                    && renewType.ValueKind == JsonValueKind.String && renewType.GetString() is "token-renew" or "token-proof")
                {
                    await conn.SendJsonAsync(await RenewTokenAsync(conn, renewType.GetString()!, m));
                    continue;
                }
                if (m.ValueKind == JsonValueKind.Object && m.TryGetProperty("t", out var appTokenType) && appTokenType.ValueKind == JsonValueKind.String && appTokenType.GetString() == "app-token")
                {
                    await conn.SendJsonAsync(await AppTokenAsync(conn, m));
                    continue;
                }
                if (m.ValueKind == JsonValueKind.Object && m.TryGetProperty("t", out var recordType)
                    && recordType.ValueKind == JsonValueKind.String && recordType.GetString() is "records.get" or "records.put")
                {
                    // A pending device (enforce) is refused needs-device-approval before any read.
                    await conn.SendJsonAsync(await records.HandleAsync(conn.Account.Id, conn.DeviceId, PersonKinds.Contains(conn.Kind) && !conn.Pending, m, aborted));
                    continue;
                }
                if (m.ValueKind == JsonValueKind.Object && m.TryGetProperty("t", out var messageType)
                    && messageType.ValueKind == JsonValueKind.String && messageType.GetString() is "message-put" or "message-subscribe" or "message-ack" or "message-outcome")
                {
                    await messageSocket.HandleAsync(data, aborted);
                    continue;
                }
                if (m.ValueKind == JsonValueKind.Object && m.TryGetProperty("t", out var claimType)
                    && claimType.ValueKind == JsonValueKind.String && claimType.GetString() is "claim-reserve" or "claim-renew" or "claim-release")
                {
                    await conn.SendJsonAsync(await claims.HandleAsync(conn.Account.Id, conn.DeviceId, conn.Kind == "host" && !conn.Pending, m, aborted));
                    continue;
                }
                // roleSeatsV1: answered for a pending device too, which is refused needs-device-approval before any read.
                if (seatBackend.Store is { } seats && m.TryGetProperty("t", out var seatType) && seatType.GetString() is { } seatOp
                    && (seatOp.StartsWith("seat-", StringComparison.Ordinal) || seatOp.StartsWith("custody-", StringComparison.Ordinal)))
                {
                    var seatMessage = m.Clone();
                    SeatMessage(conn, seatOp.StartsWith("custody-", StringComparison.Ordinal) ? "custody-result" : "seat-result", seatMessage, () => new RoleSeatIngress(seats, registry.HostsSession, (account, device, _) => SeatAdmittedAsync(conn, account, device))
                        .HandleAsync(conn.Account.Id, conn.DeviceId, conn.Kind, conn.Pending, seatMessage));
                    continue;
                }
                // launchIndexV1: the launch-request index, on the seat table; dark unless configured.
                if (seatBackend.Store is { } launches && seatBackend.LaunchScopeKey is { } scopeKey && m.TryGetProperty("t", out var launchType)
                    && launchType.GetString() is { } launchOp && launchOp.StartsWith("launch-index-", StringComparison.Ordinal))
                {
                    var launchMessage = m.Clone();
                    SeatMessage(conn, "launch-index-result", launchMessage, () => new LaunchIndexIngress(launches, scopeKey, (account, device, _) => SeatAdmittedAsync(conn, account, device))
                        .HandleAsync(conn.Account.Id, conn.DeviceId, conn.Kind, conn.Pending, launchMessage));
                    continue;
                }
                // A pending device (enforce) gets no push, blobs, feedback, roster, forget or registry.
                if (conn.Pending) { continue; }
                if (m.TryGetProperty("t", out var et) && et.GetString() == "roster-enforce")
                {
                    var eid = m.TryGetProperty("id", out var eip) && eip.TryGetInt64(out var en) ? en : 0;
                    var done = PersonKinds.Contains(conn.Kind) && await deviceRoster.EnforceAsync(conn.Account.Id, conn.DeviceId);
                    await conn.SendJsonAsync(done ? new { t = "roster-enforce-result", id = eid, mode = (string?)DeviceRoster.Enforce, error = (string?)null }
                        : new { t = "roster-enforce-result", id = eid, mode = (string?)null, error = (string?)"not-approved" });
                    if (done) { await ReclassifyAsync(conn.Account.Id); await RevokeSeatsAsync(conn.Account.Id); }
                    continue;
                }
                if (m.TryGetProperty("t", out var t) && t.GetString() == "push" && m.TryGetProperty("id", out var pid) && pid.TryGetInt64(out var id))
                {
                    var c = conn;
                    _ = Task.Run(async () =>
                    {
                        var r = await push.SendAsync(c.Account.Id, m);
                        metrics.Pushed(r);
                        await c.SendJsonAsync(new { t = "push-result", id, status = r.Status, error = r.Error });
                    });
                }
                else if (m.TryGetProperty("t", out var bt) && bt.GetString() is "blob-put" or "blob-get" or "blob-delete")
                {
                    var c = conn;
                    var kind = bt.GetString()!;
                    var message = m.Clone();
                    _ = Task.Run(async () => await c.SendJsonAsync(await blobs.HandleAsync(c.Account, c.DeviceId, kind, message)));
                }
                else if (m.TryGetProperty("t", out var fbt) && fbt.GetString() == "feedback-put")
                {
                    var c = conn;
                    var message = m.Clone();
                    _ = Task.Run(async () => await c.SendJsonAsync(await feedback.HandleAsync(c.Account, message)));
                }
                else if (m.TryGetProperty("t", out var rt) && rt.GetString() is "roster-get" or "roster-append")
                {
                    var c = conn;
                    var message = m.Clone();
                    var replyType = rt.GetString() == "roster-get" ? "roster" : "roster-append-result";
                    var rid = m.TryGetProperty("id", out var ridp) && ridp.TryGetInt64(out var rn) ? rn : 0;
                    if (Interlocked.Increment(ref c.RosterInFlight) > MaxRosterInFlight)
                    {
                        Interlocked.Decrement(ref c.RosterInFlight);
                        _ = Task.Run(async () => await c.SendJsonAsync(new { t = replyType, id = rid, error = "unavailable" }));
                        continue;
                    }
                    _ = Task.Run(async () =>
                    {
                        object reply;
                        try { reply = await RosterMessageAsync(c, message); }
                        catch (Exception e)
                        {
                            log.LogWarning(e, "roster message failed");
                            reply = new { t = replyType, id = rid, error = "unavailable" };
                        }
                        finally { Interlocked.Decrement(ref c.RosterInFlight); }
                        try { await c.SendJsonAsync(reply); } catch (Exception) { }
                    });
                }
                else if (m.TryGetProperty("t", out var ft) && ft.GetString() == "forget")
                {
                    await ForgetAsync(conn, devices, m);
                }
                else if (m.TryGetProperty("t", out var gt) && gt.GetString() is "registry-put" or "registry-get")
                {
                    await RegistryAsync(conn, devices, m, gt.GetString() == "registry-put");
                }
                else if (m.TryGetProperty("t", out var st) && st.GetString() == "registry-subscribe")
                {
                    lock (RegistryGate(conn.Account.Id))
                    {
                        if (!conn.RegistryClosed && RegistryFitsReader(conn)) { conn.RegistrySubscribed = true; }
                        else if (!conn.RegistryClosed && conn.RegistryOffered) { conn.RefuseRegistry(); }
                    }
                    EnsureRegistrySweeper();
                }
                continue;
            }
            if (type != WebSocketMessageType.Binary) { continue; }
            if (!WithinRate(conn))
            {
                metrics.RateLimited("frames");
                await CloseAndDrainAsync(conn, CloseCodes.RateLimited, "rate-limited");
                return "rate limited";
            }
            if (data.Length <= 1 + Wire.IdBytes || data[0] != Wire.DataFrame) { continue; }
            var received = Stopwatch.GetTimestamp();
            conn.FramesIn++;
            conn.BytesIn += data.Length;
            var to = Wire.Hex(data.AsSpan(1, Wire.IdBytes));
            var from = conn.DeviceId;
            if (options.Route is { } route) { (from, to) = route(from, to); }
            var payload = data[(1 + Wire.IdBytes)..];
            options.Tap?.Invoke(from, to, payload);
            // Routing never leaves the sender's account.
            if (!devices.TryGetValue(to, out var target))
            {
                metrics.Undeliverable();
                await conn.SendJsonAsync(new { t = "undeliverable", to });
                continue;
            }
            // Enforce: a pending device answers only a device that has sent to it; only a person's approved device may start.
            if (conn.Pending && !conn.HeardFrom.ContainsKey(to)) { continue; }
            if (target.Pending)
            {
                if (conn.Pending || !PersonKinds.Contains(conn.Kind)) { continue; }
                target.HeardFrom[from] = 0;
            }
            var outFrame = new byte[data.Length];
            outFrame[0] = Wire.DataFrame;
            Wire.Unhex(from).CopyTo(outFrame, 1);
            payload.CopyTo(outFrame, 1 + Wire.IdBytes);
            await target.SendAsync(outFrame, WebSocketMessageType.Binary);
            Interlocked.Increment(ref target.FramesOut);
            Interlocked.Add(ref target.BytesOut, outFrame.Length);
            metrics.Forwarded(outFrame.Length);
            metrics.ForwardLatency(conn.Kind, Stopwatch.GetElapsedTime(received));
        }
        return "closed";
    }

    // The session registry (docs/protocol/roster.md): a host puts its own machine's snapshot, any
    // device of the account gets every machine's. Nothing here leaves the sender's account.
    async Task RegistryAsync(Connection conn, ConcurrentDictionary<string, Connection> devices, JsonElement m, bool put)
    {
        var id = m.TryGetProperty("id", out var i) && i.TryGetInt64(out var n) ? n : 0;
        var account = conn.Account.Id;
        if (put)
        {
            string? error;
            // Put and announce together, per account, so frames leave in the order the registry changed.
            lock (RegistryGate(account))
            {
                if (conn.Kind != "host") { error = "not-allowed"; }
                else if (!m.TryGetProperty("record", out var rec)) { error = "bad-record"; }
                else
                {
                    error = registry.Put(account, conn.DeviceId, rec, out var committed);
                    // A whole page set goes out as one registry-changed frame per page, in page order, to readers that assemble
                    // sets (#6394); any other subscriber gets the set's legacy companion on each of those revisions (dual view),
                    // or is refused without one, never shown one page. A shard set goes only to shard-aware readers, one frame per
                    // page on consecutive stream revisions, so its coverage is contiguous; any other subscriber gets the set's
                    // legacy companion on each of those revisions (registryShardsV1), or is refused without one (cut 4).
                    // Only a committed record is known to be an object; a refused one may be any JSON value.
                    if (committed > 0 && rec.TryGetProperty("view", out _))
                    {
                        var companion = registry.Legacy(account, conn.DeviceId) is { } json ? JsonDocument.Parse(json).RootElement : (JsonElement?)null;
                        foreach (var page in registry.Read(account).Where(r => r.Machine == conn.DeviceId))
                        {
                            NotifyRegistry(account, new { t = "registry-changed", machine = conn.DeviceId, online = true, record = JsonDocument.Parse(page.Json).RootElement }, shard: true,
                                legacy: companion is { } whole ? new { t = "registry-changed", machine = conn.DeviceId, online = true, record = whole } : null);
                        }
                    }
                    else if (committed > 1)
                    {
                        var companion = registry.Legacy(account, conn.DeviceId) is { } json ? JsonDocument.Parse(json).RootElement : (JsonElement?)null;
                        foreach (var page in registry.Read(account).Where(r => r.Machine == conn.DeviceId))
                        {
                            NotifyRegistry(account, new { t = "registry-changed", machine = conn.DeviceId, online = true, record = JsonDocument.Parse(page.Json).RootElement }, paged: true,
                                legacy: companion is { } whole ? new { t = "registry-changed", machine = conn.DeviceId, online = true, record = whole } : null);
                        }
                    }
                    else if (committed > 0) { NotifyRegistry(account, new { t = "registry-changed", machine = conn.DeviceId, online = true, record = rec }); }
                }
            }
            // Only the outcome is logged, never the record.
            log.LogInformation("registry-put {Conn}: {Outcome}", conn.Tag, error ?? "ok");
            await conn.SendJsonAsync(new { t = "registry-result", id, error });
            return;
        }
        // Socket burst first, then the account's shared ceiling (RegistryReadLimit, #1396).
        var time = options.Roster.Time;
        conn.RegistryReads ??= new TokenBucket(RegistryReadLimit.SocketBurst, RegistryReadLimit.SocketRefillPerSecond, time);
        var accountReads = registryReads.GetOrAdd(account, _ => new TokenBucket(RegistryReadLimit.AccountBurst, RegistryReadLimit.AccountRefillPerSecond, time));
        if (!conn.RegistryReads.TryTake() || !accountReads.TryTake()) { await conn.SendJsonAsync(new { t = "registry", id, error = "slow-down" }); return; }
        var parts = new List<Dictionary<string, object?>>();
        var legacy = new Dictionary<string, string>(StringComparer.Ordinal);
        object[] known = [];
        (string Generation, long Revision) watermark;
        // Disconnect and forget take devices before the registry gate. Capture metadata in
        // that same order, but never hold either gate while writing to a socket.
        lock (devices)
        {
            watermark = Stream(account).Capture((generation, revision) =>
            {
                var withheld = new HashSet<string>();
                foreach (var (machine, json, lastSeen, fresh) in RegistryView(conn))
                {
                    var host = devices.TryGetValue(machine, out var d) && d.Kind == "host" ? d : null;
                    // Legacy readers ignore stale: never give them an unconfirmed record to promote through presence.
                    var stale = registry.IsStale(account, machine);
                    if (stale && !conn.RegistryStaleAware && !withheld.Add(machine)) { continue; }
                    var online = fresh && (stale ? conn.RegistryStaleAware : host is not null);
                    parts.Add(new() { ["t"] = "registry", ["id"] = id, ["machine"] = machine, ["name"] = host?.Name, ["online"] = online, ["lastSeen"] = lastSeen, ["record"] = online ? JsonDocument.Parse(json).RootElement : null });
                    if (stale && online) { parts[^1]["stale"] = true; }
                    if (online && conn.RegistryPagesAware && registry.Legacy(account, machine) is { } companion) { legacy[machine] = companion; }
                }
                known = (roster.Known(account, _ => false) ?? [])
                    .Select(k => (object)new { machine = k.Id, name = k.Name, lastSeen = k.LastSeen, online = devices.ContainsKey(k.Id) }).ToArray();
                return (generation, revision);
            });
        }
        var terminal = JsonSerializer.SerializeToUtf8Bytes(new { t = "registry", id, known, generation = watermark.Generation, revision = watermark.Revision }, RegistryJson);
        var frames = conn.RegistryPagesAware ? FitRead(parts, legacy, watermark, conn.RegistryFrameMax, terminal.Length, conn.RegistryShardsAware)
            : RegistryFrames(parts, watermark, conn.RegistryFrameMax);
        // A reader that cannot take every frame gets one terminal refusal, never a partial or trimmed read.
        // So do page sets for a reader that cannot assemble them (#6394): one machine, one frame.
        if (frames is null)
        {
            await conn.SendJsonAsync(new { t = "registry", id, error = RegistryStreamProtocol.UpdateNeeded });
            return;
        }
        foreach (var f in frames) { await conn.SendAsync(f, WebSocketMessageType.Text); }
        await conn.SendAsync(terminal, WebSocketMessageType.Text);
    }

    // A page-aware read is bounded at the reader (RegistryStreamProtocol.MaxReadFrames / MaxReadBytes, terminal frame included).
    // Past it, paged machines are read as their host-signed legacy companion instead of their set, in machine id order, so
    // every machine still reads, truncated, rather than the whole read failing (#6394). Nothing is re-signed or trimmed.
    static List<byte[]>? FitRead(List<Dictionary<string, object?>> parts, IReadOnlyDictionary<string, string> legacy,
        (string Generation, long Revision) watermark, int frameMax, int terminal, bool shards = false)
    {
        var frames = RegistryFrames(parts, watermark, frameMax, pages: true, shards: shards);
        if (frames is null) { return null; }
        var count = frames.Count + 1;
        var bytes = frames.Sum(f => (long)f.Length) + terminal;
        var swaps = new Dictionary<string, Dictionary<string, object?>?>(StringComparer.Ordinal);
        foreach (var machine in legacy.Keys.Order(StringComparer.Ordinal))
        {
            if (count <= RegistryStreamProtocol.MaxReadFrames && bytes <= RegistryStreamProtocol.MaxReadBytes) { break; }
            var set = Enumerable.Range(0, parts.Count).Where(i => Equals(parts[i]["machine"], machine)).ToArray();
            if (set.Length < 2) { continue; }
            // The copy keeps this read's part/of widths; fewer frames only shrink them, so the estimate never undercounts.
            var swap = new Dictionary<string, object?>(parts[set[0]]) { ["record"] = JsonDocument.Parse(legacy[machine]).RootElement };
            count -= set.Length - 1;
            bytes += JsonSerializer.SerializeToUtf8Bytes(swap, RegistryJson).Length - set.Sum(i => (long)frames[i].Length);
            swaps[machine] = swap;
        }
        if (swaps.Count == 0) { return frames; }
        var kept = new List<Dictionary<string, object?>>(parts.Count);
        foreach (var part in parts)
        {
            var machine = (string)part["machine"]!;
            if (!swaps.TryGetValue(machine, out var swap)) { kept.Add(part); }
            else if (swap is not null) { kept.Add(swap); swaps[machine] = null; }
        }
        return RegistryFrames(kept, watermark, frameMax, pages: true, shards: shards);
    }

    static List<byte[]>? RegistryFrames(List<Dictionary<string, object?>> parts, (string Generation, long Revision) watermark, int frameMax, bool pages = false, bool shards = false)
    {
        if (!pages && parts.DistinctBy(p => p["machine"]).Count() != parts.Count) { return null; }
        if (!shards && parts.Any(p => p.TryGetValue("record", out var record) && record is JsonElement r
            && r.ValueKind == JsonValueKind.Object && r.TryGetProperty("view", out _))) { return null; }
        var frames = new List<byte[]>(parts.Count);
        for (var p = 0; p < parts.Count; p++)
        {
            parts[p]["part"] = p + 1;
            parts[p]["of"] = parts.Count;
            parts[p]["generation"] = watermark.Generation;
            parts[p]["revision"] = watermark.Revision;
            frames.Add(JsonSerializer.SerializeToUtf8Bytes(parts[p], RegistryJson));
        }
        return frames.Any(f => f.Length > frameMax) ? null : frames;
    }

    // registry-changed to the account's subscribed sockets. Callers hold the account's RegistryGate, so the
    // order frames are queued is the order the registry changed; nothing here waits on a socket.
    void NotifyRegistry(string account, object frame, bool paged = false, bool shard = false, object? legacy = null)
    {
        var bytes = Stream(account).Changed(frame, RegistryJson, legacy, out var legacyBytes);
        if (!accounts.TryGetValue(account, out var devices)) { return; }
        foreach (var c in devices.Values)
        {
            if (!c.RegistrySubscribed || c.RegistryRefused) { continue; }
            if (shard ? c.RegistryShardsAware && bytes.Length <= c.RegistryFrameMax
                : (!paged || c.RegistryPagesAware) && bytes.Length <= c.RegistryFrameMax) { c.EnqueueRegistry(bytes); }
            else if ((shard ? !c.RegistryShardsAware : paged && !c.RegistryPagesAware) && legacyBytes is not null && legacyBytes.Length <= c.RegistryFrameMax) { c.EnqueueRegistry(legacyBytes); }
            else { c.RefuseRegistry(); }
        }
    }

    // A reader without registry.pages sees each paged machine as its signed legacy companion (dual view, #6394). A set
    // without one (recovered after a relay restart) reads offline to it until the host's next publish brings one, so a
    // reader that cannot assemble sets keeps its stream rather than being refused for the connection's lifetime. A reader
    // without registry.shards sees a shard view the same way, by its companion (registryShardsV1), never update-needed.
    List<(string Machine, string Json, DateTimeOffset LastSeen, bool Fresh)> RegistryView(Connection conn)
    {
        var account = conn.Account.Id;
        var held = registry.Read(account);
        return conn.RegistryPagesAware && conn.RegistryShardsAware ? held : [.. held.GroupBy(r => r.Machine).SelectMany(g =>
            (conn.RegistryPagesAware || g.Count() == 1) && (conn.RegistryShardsAware || !registry.IsShardView(account, g.Key)) ? g.AsEnumerable()
            : [registry.Legacy(account, g.Key) is { } companion ? g.First() with { Json = companion } : g.First() with { Json = """{"truncated":true}""", Fresh = false }])];
    }

    // An older reader treats a refused baseline read as a failure and reconnects, so a reader is not
    // offered the stream while any visible record could need a frame past what it takes, or while any
    // visible machine holds a multi-page set it cannot assemble. Withheld recovery rows are small offline/null projections.
    bool RegistryFitsReader(Connection conn) => RegistryView(conn)
        .Where(r => conn.RegistryStaleAware || !registry.IsStale(conn.Account.Id, r.Machine)).ToList() is var held && (conn.RegistryPagesAware || held.DistinctBy(r => r.Machine).Count() == held.Count)
        && (conn.RegistryShardsAware || held.All(r => !JsonSerializer.Deserialize<JsonElement>(r.Json).TryGetProperty("view", out _)))
        && (conn.RegistryFrameMax >= RosterFields.MaxFrameBytes
            || held.All(r => JsonSerializer.SerializeToUtf8Bytes(JsonSerializer.Deserialize<JsonElement>(r.Json), RegistryJson).Length <= conn.RegistryFrameMax - RosterFields.FrameReserve));

    // One gate per account, so one account's puts never wait on another's.
    readonly ConcurrentDictionary<string, RegistryStream> registryStreams = new();
    RegistryStream Stream(string account) => registryStreams.GetOrAdd(account, _ => new RegistryStream());
    object RegistryGate(string account) => Stream(account).Gate;
    readonly object sweeperGate = new();
    ITimer? registrySweeper;

    // Started by the first subscriber, once: nothing runs for a relay that nobody watches. Disposed on drain.
    void EnsureRegistrySweeper()
    {
        lock (sweeperGate)
        {
            if (registrySweeper is null && !Draining) { registrySweeper = options.Roster.Time.CreateTimer(_ => SweepRegistry(), null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1)); }
        }
    }

    void SweepRegistry()
    {
        try
        {
            // Marked and announced under the account's gate, where a fresher put wins.
            foreach (var (account, machine) in registry.Expired())
            {
                lock (RegistryGate(account))
                {
                    if (registry.MarkExpired(account, machine)) { NotifyRegistry(account, new { t = "registry-changed", machine, online = false, record = (object?)null }); }
                }
            }
        }
        catch (Exception e) { log.LogWarning(e, "registry sweep failed"); }
    }

    // A person's device forgetting one of the account's machines that is gone (docs/protocol/roster.md).
    async Task ForgetAsync(Connection conn, ConcurrentDictionary<string, Connection> devices, JsonElement m)
    {
        var id = m.TryGetProperty("id", out var i) && i.TryGetInt64(out var n) ? n : 0;
        var machine = m.TryGetProperty("machine", out var mm) && mm.ValueKind == JsonValueKind.String ? mm.GetString() : null;
        string? error;
        if (!PersonKinds.Contains(conn.Kind))
        {
            metrics.Roster("forget", "not-allowed");
            error = "not-allowed";
        }
        else
        {
            // Announced inside the same lock as the forget: a machine that reconnects right after cannot
            // be followed by a stale removed.
            lock (devices)
            {
                error = roster.Forget(conn.Account.Id, machine, devices.ContainsKey);
                if (error is null)
                {
                    lock (RegistryGate(conn.Account.Id))
                    {
                        // A rehydrated row has no socket to drop it; forgetting the machine does.
                        registry.Drop(conn.Account.Id, machine!.ToLowerInvariant());
                        NotifyRegistry(conn.Account.Id, new { t = "registry-changed", machine = machine!.ToLowerInvariant(), removed = true });
                    }
                }
            }
        }
        log.LogInformation("forget {Conn} {Kind}: {Outcome}", conn.Tag, conn.Kind, error ?? "ok");
        await conn.SendJsonAsync(new { t = "forget-result", id, machine = Wire.IsDeviceId(machine) ? machine!.ToLowerInvariant() : null, error });
        if (error is null) { await RosterChangedAsync(conn.Account.Id); }
    }

    // The signed device roster (docs/protocol/devices.md): read it, or offer entries to it. Open to
    // every kind of device, host included, because a host needs the log to verify it. The relay
    // only stores; it enforces nothing.
    async Task<object> RosterMessageAsync(Connection c, JsonElement m)
    {
        var id = m.TryGetProperty("id", out var idp) && idp.TryGetInt64(out var n) ? n : 0;
        if (m.GetProperty("t").GetString() == "roster-get")
        {
            var s = await deviceRoster.GetAsync(c.Account.Id);
            return s is null
                ? new { t = "roster", id, error = "unavailable" }
                : (object)new { t = "roster", id, mode = s.Mode, generation = s.Generation, entries = s.Entries };
        }
        if (!m.TryGetProperty("entries", out var arr) || arr.ValueKind != JsonValueKind.Array
            || arr.GetArrayLength() is 0 or > DeviceRoster.MaxPerAppend
            || arr.EnumerateArray().Any(e => e.ValueKind != JsonValueKind.String))
        {
            return new { t = "roster-append-result", id, error = "bad-request" };
        }
        var results = await deviceRoster.AppendAsync(c.Account.Id, [.. arr.EnumerateArray().Select(e => e.GetString()!)]);
        // An approval or a removal changes who is pending or removed (a no-op while the account is in observe).
        if (results is not null && results.Any(r => r.Verdict is "accepted" or "quarantined")) { await ReclassifyAsync(c.Account.Id); }
        // Every persisted append (a retried duplicate too) reconciles seats with the roster's removed hosts.
        if (results is not null) { await RevokeSeatsAsync(c.Account.Id); }
        return results is null
            ? new { t = "roster-append-result", id, error = "unavailable" }
            : DeviceRoster.AppendReply(id, results);
    }

    // Re-tags the account's connected devices after a roster change: an approved one stops being pending, a removed one is closed.
    async Task ReclassifyAsync(string accountId)
    {
        if (!accounts.TryGetValue(accountId, out var devices)) { return; }
        foreach (var c in devices.Values.ToArray())
        {
            var admission = await deviceRoster.AdmissionAsync(accountId, c.DeviceId);
            // A failed read keeps every current tag.
            if (admission == DeviceRoster.Admission.Unavailable) { continue; }
            c.Pending = admission == DeviceRoster.Admission.Pending;
            if (admission == DeviceRoster.Admission.Removed) { await c.CloseAsync(CloseCodes.Removed, "removed"); }
            // An app on its host's token pair goes with its host.
            else if (c.TokenHost is { } tokenHost && await deviceRoster.AdmissionAsync(accountId, tokenHost) == DeviceRoster.Admission.Removed)
            { await c.CloseAsync(CloseCodes.AuthFailed, "bad-token"); }
        }
        await BroadcastPresenceAsync(accountId);
    }

    // Roster requests one connection may have running at once; more get "unavailable" at once.
    const int MaxRosterInFlight = 2;

    // roleSeatsV1 (docs/design/roster-seats-phase1.md). Admission is asked of the message's own socket each time (before any
    // read, and after F is captured in each fenced attempt): still open, not pending and the device's connection, and the shared
    // device roster, read fresh so another replica's removal counts, says Open or Approved. A host acts only for a session its
    // own held registry record carries.
    // In enforce the kind the device named in its hello must be the signed roster's (a host, or a person kind for a person).
    async Task<bool> SeatAdmittedAsync(Connection c, string account, string device)
    {
        if (account != c.Account.Id || device != c.DeviceId || c.Pending || c.Socket.State != WebSocketState.Open
            || !accounts.TryGetValue(account, out var devices) || !devices.TryGetValue(device, out var current) || !ReferenceEquals(current, c)) { return false; }
        var (admission, kind) = await deviceRoster.KindedAdmissionAsync(account, device);
        return admission == DeviceRoster.Admission.Open || admission == DeviceRoster.Admission.Approved && kind is not null
            && (c.Kind == RosterKinds.Host ? kind == RosterKinds.Host : RosterKinds.IsPerson(c.Kind) && RosterKinds.IsPerson(kind));
    }

    // After a roster append (a retried duplicate too) or the switch to enforce is persisted: every removed host (connected here,
    // elsewhere or not at all) has its seats vacated and F advanced, so a claim racing the removal re-verifies and is refused
    // (roster-seats-phase1.md, "Host revoked"). Revoking every removed host each time also retries one that failed; a removed
    // host cannot renew, so a binding a failed revocation leaves lapses by its lease meanwhile.
    async Task RevokeSeatsAsync(string account)
    {
        if (seatBackend.Store is not { } seats || await deviceRoster.RemovedHostsAsync(account) is not { } removed) { return; }
        foreach (var host in removed)
        {
            if ((await seats.RevokeHostAsync(account, host)).Error is { } failed) { log.LogWarning("seat revocation for a removed host: {Outcome}", failed); }
        }
    }

    void SeatMessage(Connection c, string resultType, JsonElement message, Func<Task<JsonElement>> handle)
    {
        var id = message.TryGetProperty("id", out var ip) && ip.ValueKind == JsonValueKind.Number && ip.TryGetInt64(out var n) && n > 0 ? n : 0;
        object Unavailable() => new { t = resultType, id, error = "unavailable" };
        if (Interlocked.Increment(ref c.SeatsInFlight) > MaxRosterInFlight)
        {
            Interlocked.Decrement(ref c.SeatsInFlight);
            _ = Task.Run(async () => { try { await c.SendJsonAsync(Unavailable()); } catch (Exception) { } });
            return;
        }
        _ = Task.Run(async () =>
        {
            object reply;
            try
            {
                reply = await handle();
            }
            catch (Exception e)
            {
                log.LogWarning(e, "seat message failed");
                reply = Unavailable();
            }
            finally { Interlocked.Decrement(ref c.SeatsInFlight); }
            try { await c.SendJsonAsync(reply); } catch (Exception) { }
        });
    }
    // Pending devices an account in enforce may have connected at once.
    public const int MaxPending = 8;

    bool WithinRate(Connection c)
    {
        var now = Environment.TickCount64;
        if (now - c.WindowStart >= 1000) { c.WindowStart = now; c.WindowFrames = 0; }
        return ++c.WindowFrames <= options.MaxFramesPerSecond;
    }

    // Ending the request straight after a close frame resets the TCP connection while the
    // client is still sending, and the reset discards the close frame before the client
    // reads it, so it never learns why. Read and discard until it answers, briefly.
    static async Task CloseAndDrainAsync(Connection conn, int code, string reason)
    {
        await conn.CloseAsync(code, reason);
        var buffer = new byte[16 * 1024];
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try
        {
            while (conn.Socket.State == WebSocketState.CloseSent)
            {
                if ((await conn.Socket.ReceiveAsync(buffer, cts.Token)).MessageType == WebSocketMessageType.Close) { break; }
            }
        }
        catch (Exception e) when (e is WebSocketException or OperationCanceledException) { }
    }

    async Task BroadcastPresenceAsync(string accountId)
    {
        if (!accounts.TryGetValue(accountId, out var devices)) { return; }
        byte[] message, withCaps;
        long version;
        bool hasRoster;
        Connection[] to;
        // Taken and numbered under the lock admission and removal hold, so a higher number is
        // always a later view of the account (Connection.SendPresenceAsync).
        lock (devices)
        {
            version = Interlocked.Increment(ref presenceVersion);
            to = [.. devices.Values];
            var firsts = to.Select(c => roster.FirstToken(accountId, c.DeviceId)).ToArray();
            object Entry(int i, bool withCaps) => (firsts[i], withCaps ? to[i].Caps : null) switch
            {
                ({ } first, { } caps) => new { id = to[i].DeviceId, name = to[i].Name, kind = to[i].Kind, since = to[i].Since, caps, firstToken = first },
                ({ } first, null) => new { id = to[i].DeviceId, name = to[i].Name, kind = to[i].Kind, since = to[i].Since, firstToken = first },
                (null, { } caps) => new { id = to[i].DeviceId, name = to[i].Name, kind = to[i].Kind, since = to[i].Since, caps },
                _ => new { id = to[i].DeviceId, name = to[i].Name, kind = to[i].Kind, since = to[i].Since },
            };
            object[] list = [.. to.Select((_, i) => Entry(i, false))];
            // caps only to a host that sent its own, and only where a host listed one: every other reader's frame is unchanged.
            object[] listCaps = [.. to.Select((_, i) => Entry(i, true))];
            // known: the account's machines that are not here, with when each was last seen. Only
            // with a roster; older clients read devices alone and ignore it.
            var known = roster.Known(accountId, devices.ContainsKey);
            hasRoster = known is not null;
            var knownList = known?.Select(k => k.FirstToken is { } first
                ? (object)new { id = k.Id, name = k.Name, kind = k.Kind, lastSeen = k.LastSeen, start = k.Start, firstToken = first }
                : new { id = k.Id, name = k.Name, kind = k.Kind, lastSeen = k.LastSeen, start = k.Start }).ToArray();
            object Snapshot(object devicesList) => knownList is not null
                ? new { t = "presence", devices = devicesList, known = knownList }
                : new { t = "presence", devices = devicesList };
            message = JsonSerializer.SerializeToUtf8Bytes(Snapshot(list));
            withCaps = to.Any(c => c.ReadsCaps) && to.Any(c => c.Caps is not null) ? JsonSerializer.SerializeToUtf8Bytes(Snapshot(listCaps)) : message;
        }
        // A pending device (enforce) is told nothing of the account but that it is pending.
        var pending = JsonSerializer.SerializeToUtf8Bytes(new { t = "presence", devices = Array.Empty<object>(), pending = true });
        await Task.WhenAll(to.Select(c => c.SendPresenceAsync(c.Pending ? pending : c.ReadsCaps ? withCaps : message, version, hasRoster && !c.Pending)));
    }

    static string Clean(string? name)
    {
        var s = new string((name ?? "").Where(ch => !char.IsControl(ch)).ToArray()).Trim();
        return s.Length > 64 ? s[..64] : s.Length == 0 ? "unnamed" : s;
    }

    static async Task<JsonElement> ReceiveControlAsync(WebSocket ws, CancellationToken ct)
    {
        var frame = await Wire.ReceiveAsync(ws, Wire.MaxControl, ct) ?? throw new WebSocketException("closed during hello");
        if (frame.Type != WebSocketMessageType.Text) { throw new InvalidOperationException("expected a text frame"); }
        return JsonDocument.Parse(frame.Data).RootElement;
    }

    static Task SendJsonAsync(WebSocket ws, object message, CancellationToken ct) =>
        ws.SendAsync(JsonSerializer.SerializeToUtf8Bytes(message), WebSocketMessageType.Text, true, ct);

    async Task RefuseAsync(WebSocket ws, int code, string reason)
    {
        metrics.Refused(code);
        await CloseAsync(ws, code, reason);
        // A device answering an early challenge sends its proof with its hello, so it is still
        // sending when its hello is refused; returning now would reset the socket and discard the
        // close frame before it reads why (4001, which stops a host retrying). As CloseAndDrainAsync.
        var buffer = new byte[Wire.MaxControl];
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try
        {
            while (ws.State == WebSocketState.CloseSent)
            {
                if ((await ws.ReceiveAsync(buffer, cts.Token)).MessageType == WebSocketMessageType.Close) { break; }
            }
        }
        catch (Exception e) when (e is WebSocketException or OperationCanceledException) { }
    }

    static async Task CloseAsync(WebSocket ws, int code, string reason)
    {
        try
        {
            // CloseOutputAsync: a refused client gets the code at once, without the relay
            // waiting on its close reply.
            if (ws.State == WebSocketState.Open) { await ws.CloseOutputAsync((WebSocketCloseStatus)code, reason, default); }
        }
        catch (WebSocketException) { }
    }
}
