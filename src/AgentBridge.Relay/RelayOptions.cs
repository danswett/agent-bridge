namespace AgentBridge.Relay;

public sealed class RelayOptions
{
    public string GitHubClientId { get; set; } = "";
    // Optional. With it the relay revokes each GitHub token as soon as it has read the
    // account id, so no GitHub credential outlives sign-in anywhere.
    public string? GitHubClientSecret { get; set; }
    public string GitHubBaseUrl { get; set; } = "https://github.com";
    public string GitHubApiUrl { get; set; } = "https://api.github.com";
    // Base64, 32 bytes. Without it tokens are signed with a per-process key and every
    // restart signs everyone out.
    public string? TokenKey { get; set; }
    public TimeSpan TokenLifetime { get; set; } = TimeSpan.FromDays(30);
    public int MaxFramesPerSecond { get; set; } = 200;
    public int MaxDevicesPerAccount { get; set; } = 32;
    // Per replica. Sized for the lean stamp (0.5 GiB); raise it with the replica's memory.
    public long MaxConnections { get; set; } = 10_000;
    // New sockets per client address per minute. Devices reconnect with backoff, so this
    // only bites a reconnect loop or abuse.
    public int MaxConnectsPerMinutePerIp { get; set; } = 120;
    // Per-socket connect and disconnect log lines let through each minute; the rest become one
    // summary line (LogSampler, #571). Metrics still count every socket. 0 logs every line.
    public int LogLinesPerMinute { get; set; } = 120;
    // Test hook: the clock the log sampler's one-minute windows run on.
    public TimeProvider LogTime { get; set; } = TimeProvider.System;
    // Admission in one flight (#603): to a device that asks (?admit=1), the challenge goes with the
    // WebSocket's opening, so its hello and proof leave together and ready comes back once. Off
    // plays a relay from before it, which every device still connects to.
    public bool EarlyChallenge { get; set; } = true;
    // The build that is serving, reported by /healthz so a deploy can check it. Set by the
    // deployment (infra/), never trusted for anything.
    public string? Version { get; set; }
    // Web origins allowed to call the sign-in API and open sockets, such as the PWA on
    // GitHub Pages. Native clients send no Origin and are unaffected.
    public string[] AllowedOrigins { get; set; } = [];
    // Hostnames this relay is served under. A socket is counted under the Host it arrived
    // on if it is listed here, else under "other", so the label set stays small and fixed.
    // The relay cannot otherwise tell which name a device used; this is how the retirement of
    // relay.bad-duck.com is measured.
    // Empty means the two production names; configuring any replaces them (the binder would
    // otherwise append to a default array and never let one be dropped).
    public string[] KnownHostnames { get; set; } = [];
    public IReadOnlyList<string> Hostnames => KnownHostnames.Length > 0 ? KnownHostnames : ["relay.slipgates.com", "relay.bad-duck.com"];
    // Production serves no app code: a relay that could change the PWA it serves could
    // read what the PWA decrypts. A dev stack can serve one same-origin from wwwroot. Off
    // unless asked for, and the product image ships no wwwroot (the spike defaulted to on).
    public bool ServePwa { get; set; }

    // Application Insights connection string for exporting the relay's meter (RelayTelemetry.cs).
    // Unset (and no APPLICATIONINSIGHTS_CONNECTION_STRING): nothing is exported. It is an app
    // setting supplied by the deployment, never kept in the repo.
    public string? ApplicationInsightsConnectionString { get; set; }

    // Web Push (spike S5). The relay signs and forwards pushes that hosts have already
    // encrypted to the browser; it cannot read them. Unset key: pushes are refused.
    public string? VapidPrivateKey { get; set; }
    public string VapidSubject { get; set; } = "https://github.com/danswett/agent-bridge";
    // The relay only ever POSTs to these push services (host or a subdomain of it), over
    // HTTPS, so a device cannot use it to reach anything else.
    public string[] PushHosts { get; set; } = ["web.push.apple.com", "fcm.googleapis.com", "push.services.mozilla.com", "notify.windows.com"];
    // Test only: allows http:// push endpoints, for a local fake push service.
    public bool AllowInsecurePush { get; set; }
    public int MaxPushesPerMinute { get; set; } = 30;

    // The blob store for files over 256 KiB (design §4.6; Blobs.cs). Off unless configured.
    public BlobOptions Blobs { get; set; } = new();

    // Beta feedback upload: write-only, to a container of its own (Feedback.cs). Off unless configured.
    public FeedbackOptions Feedback { get; set; } = new();

    // The account's machines, online or not (Roster.cs, docs/protocol/roster.md). In memory
    // unless a store is configured.
    public RosterOptions Roster { get; set; } = new();

    // Hourly request counts and latency per route group (HourlyStats.cs), kept in the roster's store.
    public StatsOptions Stats { get; set; } = new();
    public PublicFleetOptions PublicFleet { get; set; } = new();
    public RelayMessageOptions Messages { get; set; } = new();
    // Role seats (roleSeatsV1, docs/design/roster-seats-phase1.md): off unless enabled; then advertised and served.
    public RoleSeatOptions RoleSeats { get; set; } = new();
    public ReviewRecordOptions ReviewRecords { get; set; } = new();
    public GitHubWebhookOptions GitHubWebhook { get; set; } = new();

    // Test hooks. Tap observes every forwarded payload; Route lets a test play a hostile
    // relay that redirects or forges routing.
    public Action<string, string, byte[]>? Tap { get; set; }
    public Func<string, string, (string From, string To)>? Route { get; set; }
}

public sealed class RelayMessageOptions
{
    public bool Enabled { get; set; }
    // The store-and-forward policy (#7847; docs/design/relay-store-and-forward.md). Unset keeps every message, receipt and request
    // binding forever, so a mailbox fills for good: Enabled refuses to start without the three durations (Validate).
    public TimeSpan? MessageTtl { get; set; }
    public TimeSpan? ReceiptRetention { get; set; }
    // How long after acceptance a request id stays bound to its first text; an elapsed receipt's tombstone is then deleted, and a
    // retry under that id is a new message. It must outlast every sender's retry horizon, and at least MessageTtl + ReceiptRetention.
    public TimeSpan? RequestBindingLifetime { get; set; }
    // Admission bounds (RelayMessageBounds); each unset is unbounded.
    public int? TargetCount { get; set; }
    public int? TargetBytes { get; set; }
    public int? SenderCount { get; set; }
    public int? SenderBytes { get; set; }
    public int? SenderSharePercent { get; set; }
    public int? AccountCount { get; set; }
    public int? AccountBytes { get; set; }

    public void Validate()
    {
        if (!Enabled) { return; }
        if (MessageTtl is not { } ttl || ReceiptRetention is not { } retention || RequestBindingLifetime is not { } binding)
        { throw new InvalidOperationException("Relay:Messages:Enabled needs MessageTtl, ReceiptRetention and RequestBindingLifetime set"); }
        if (binding < ttl + retention)
        { throw new InvalidOperationException("Relay:Messages:RequestBindingLifetime must be at least MessageTtl + ReceiptRetention"); }
    }

    public RelayMessageQueue Queue(IRosterStore store, ILogger<RelayMessageQueue> log, TimeProvider? time = null) =>
        new(store, log, time, MessageTtl, Bounds(), ReceiptRetention, RequestBindingLifetime);

    RelayMessageBounds? Bounds() =>
        new int?[] { TargetCount, TargetBytes, SenderCount, SenderBytes, SenderSharePercent, AccountCount, AccountBytes }.All(b => b is null) ? null
            : new(SenderCount, SenderBytes, TargetCount, TargetBytes, SenderSharePercent, AccountCount, AccountBytes);
    public string? AccountUrl { get; set; }
    public string Container { get; set; } = "messages";
    public string? ManagedIdentityClientId { get; set; }
    // Test only: shared conditional storage without Azure or a listening relay.
    public IRosterStore? Store { get; set; }
}

// The GitHub App webhook (review-records.md S3): off unless Secret is set (SRE, from Key Vault; never logged). Installations
// maps "installationId:owner/name=accountId" entries, separated by ';'; anything unmapped is acknowledged and dropped.
public sealed class GitHubWebhookOptions
{
    public string? Secret { get; set; }
    public string? Installations { get; set; }
}

// Durable review records (docs/design/review-records.md), in their own table; off unless Enabled.
public sealed class ReviewRecordOptions
{
    public bool Enabled { get; set; }
    public string? TableEndpoint { get; set; }
    public string TableName { get; set; } = "reviewrecords";
    public string? ManagedIdentityClientId { get; set; }
    // Comma-separated catalog roles whose active seat holder reads every family at a head (Eng ruling). Absent: chief and
    // quality; empty, or any malformed entry, grants nobody. A string, so configuration replaces it rather than appending.
    public string? ReadAllRoles { get; set; }
    // Test only: an in-memory table in place of Azure.
    internal ISessionLogTable? Table { get; set; }
}

public sealed class RoleSeatOptions
{
    public bool Enabled { get; set; }
    // https://<account>.table.core.windows.net, and the table, for the Azure Table backend.
    public string? TableEndpoint { get; set; }
    public string TableName { get; set; } = "roleseats";
    // The launch-request index on the same table (launchIndexV1, roster-launch-request-index.md); needs Enabled.
    public bool LaunchIndex { get; set; }
    // The user-assigned identity to sign in as. Unset: DefaultAzureCredential (a dev machine).
    public string? ManagedIdentityClientId { get; set; }
    // Test only: an in-memory table in place of Azure.
    internal ISessionLogTable? Table { get; set; }
}
