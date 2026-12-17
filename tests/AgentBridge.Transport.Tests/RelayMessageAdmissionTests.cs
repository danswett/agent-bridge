using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentBridge.Relay;
using AgentBridge.Roster;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AgentBridge.Transport.Tests;

// S5: relay-authenticated admission evidence lands in the same queue write as the capsule.
public class RelayMessageAdmissionTests
{
    static readonly World World = Scenario();
    static World Scenario()
    {
        var w = new World { AccountId = "7" };
        w.Genesis(); w.Add("H", "G", "H", "G", kind: "host"); w.Add("T", "G", "T", "H", kind: "host");
        return w;
    }
    static readonly string Mailbox = "messages/v2/" + Convert.ToHexString(SHA256.HashData("7"u8));
    static string H => World.Id("H").ToLowerInvariant();
    static string T => World.Id("T").ToLowerInvariant();

    static async Task<(WebApplication App, RelayMessageIngress Ingress, Records Records)> Start(Store store)
    {
        var app = RelayApp.Build([], o =>
        {
            o.TokenKey = Convert.ToBase64String(new byte[32]);
            o.Messages.Enabled = true; o.Messages.Store = store; MessagePolicy.Set(o.Messages);
        }, b => b.Logging.ClearProviders());
        var roster = app.Services.GetRequiredService<DeviceRoster>();
        await roster.AppendAsync("7", new[] { "G", "H", "T" }.Select(l => World.Entry(l).Canonical()).ToArray());
        Assert.True(await roster.EnforceAsync("7", World.Id("G")));
        var records = new Records();
        return (app, new(store, roster, NullLogger<RelayMessageIngress>.Instance,
            NullLogger<RelayMessageQueue>.Instance, records), records);
    }

    static RelayMessageQueue.Offer Offer(Guid request, string session) =>
        new(request, H, "agent:sender", session, Convert.FromBase64String(Capsule(request, session)));
    static readonly System.Collections.Concurrent.ConcurrentDictionary<(Guid, string), string> Sealed = new();
    static string Capsule(Guid request, string session) => Sealed.GetOrAdd((request, session), _ => Convert.ToBase64String(DurableMessageCapsule.Seal(
        "opaque"u8, new(World.AccountId, H, "agent:sender", T, session, "instance", request), global::World.Keys("T").Dh.Public)));
    static JsonElement Put(Guid request, string session = "a") => JsonSerializer.SerializeToElement(new
    {
        t = "message-put", request, host = World.Id("T"), session, principal = "agent:sender", capsule = Capsule(request, session)
    });

    static async Task<(string? State, string? Error, RelayMessageAdmissionRecord Record)> Admit(
        RelayMessageIngress ingress, Records records, JsonElement put)
    {
        var before = records.Count;
        var reply = JsonSerializer.SerializeToElement(await ingress.HandleAsync("7", World.Id("H"), true, put, CancellationToken.None));
        var record = Assert.Single(records.Skip(before));
        return (reply.GetProperty("state").GetString(), reply.GetProperty("error").GetString(), record);
    }

    static async Task<JsonNode?> Stored(Store store, Guid request)
    {
        var body = (await store.Inner.ReadAsync(Mailbox, default))?.Body;
        return body is null ? null : JsonNode.Parse(body)!["Entries"]!.AsArray()
            .SingleOrDefault(e => e!["Request"]!.GetValue<Guid>() == request);
    }

    [Fact]
    public async Task A_queued_put_keeps_its_authenticated_evidence_in_the_same_write_as_its_capsule()
    {
        var store = new Store(); var (app, ingress, records) = await Start(store);
        await using var _ = app;
        var request = Guid.NewGuid();
        var writes = store.Inner.Writes;

        var queued = await Admit(ingress, records, Put(request));
        Assert.Equal(("queued", (string?)null), (queued.State, queued.Error));
        Assert.Equal(writes + 1, store.Inner.Writes);
        var entry = (await Stored(store, request))!;
        Assert.NotNull(entry["Capsule"]);
        var evidence = entry["Evidence"]!;
        Assert.Equal(("7", H, RelayMessageEvidence.HostSocketRoster), (evidence["Account"]!.GetValue<string>(),
            evidence["Device"]!.GetValue<string>(), evidence["Profile"]!.GetValue<string>()));
        Assert.DoesNotContain("agent:sender", evidence.ToJsonString());

        // A replay answers from custody and a same-ID conflict is refused; neither rewrites the evidence.
        var before = entry.ToJsonString();
        Assert.Equal("queued", (await Admit(ingress, records, Put(request))).State);
        var conflict = await Admit(ingress, records, Put(request, "changed"));
        Assert.Equal(("request-conflict", RelayMessageAdmissionReason.RequestConflict), (conflict.Error, conflict.Record.Reason));
        Assert.Equal((writes + 1, before), (store.Inner.Writes, (await Stored(store, request))!.ToJsonString()));

        // Retirement drops the ciphertext but keeps the binding and its evidence.
        await new RelayMessageQueue(store, NullLogger<RelayMessageQueue>.Instance).AcknowledgeAsync("7", T, request);
        entry = (await Stored(store, request))!;
        Assert.Null(entry["Capsule"]);
        Assert.Equal(evidence.ToJsonString(), entry["Evidence"]!.ToJsonString());
    }

    [Theory]
    [InlineData("Device")]
    [InlineData("Account")]
    [InlineData("Profile")]
    [InlineData("")]
    public async Task Misbound_evidence_fails_closed_and_legacy_entries_without_evidence_still_read(string field)
    {
        var store = new Store(); var (app, ingress, records) = await Start(store);
        await using var _ = app;
        var legacy = Guid.NewGuid();
        await new RelayMessageQueue(store, NullLogger<RelayMessageQueue>.Instance).AcceptAsync("7", T, Offer(legacy, "a"));
        // An entry without evidence keeps its legacy bytes, so old retirement reservations still hold.
        Assert.DoesNotContain("Evidence", (await Stored(store, legacy))!.ToJsonString());
        var request = Guid.NewGuid();
        Assert.Equal("queued", (await Admit(ingress, records, Put(request))).State);

        var stored = (await store.Inner.ReadAsync(Mailbox, default))!;
        var document = JsonNode.Parse(stored.Body)!;
        var evidence = document["Entries"]!.AsArray().Single(e => e!["Request"]!.GetValue<Guid>() == request)!["Evidence"]!.AsObject();
        if (field == "") { Assert.True(evidence.Remove("Profile")); }
        else { evidence[field] = field switch { "Device" => T, "Account" => "8", _ => "relay-visible-claim/1" }; }
        Assert.NotNull(await store.Inner.WriteAsync(Mailbox, JsonSerializer.SerializeToUtf8Bytes(document), stored.ETag, default));
        var writes = store.Inner.Writes;

        var refused = await Admit(ingress, records, Put(Guid.NewGuid()));
        Assert.Equal(((string?)null, "unavailable", false), (refused.State, refused.Error, refused.Record.Admitted));
        Assert.Equal(writes, store.Inner.Writes);
    }

    [Fact]
    public async Task A_previous_relay_writer_can_never_strip_evidence_so_it_reads_back_as_legacy()
    {
        var store = new Store(); var (app, ingress, records) = await Start(store);
        await using var _ = app;
        await new RelayMessageQueue(store, NullLogger<RelayMessageQueue>.Instance).AcceptAsync("7", T, Offer(Guid.NewGuid(), "a"));
        // A previous-version replica reads the mailbox, then this relay commits a put with evidence.
        var inFlight = (await store.Inner.ReadAsync(Mailbox, default))!;
        var request = Guid.NewGuid();
        Assert.Equal("queued", (await Admit(ingress, records, Put(request))).State);
        var custody = (await store.Inner.ReadAsync(Mailbox, default))!;

        // Its stale conditional write misses, its retry refuses the document, and a rollback cannot rewrite it.
        Assert.False(await PreviousRelayRewriteAsync(store.Inner, inFlight));
        Assert.False(await PreviousRelayRewriteAsync(store.Inner, custody));
        Assert.Equal(custody.Body, (await store.Inner.ReadAsync(Mailbox, default))!.Body);
        Assert.NotNull((await Stored(store, request))!["Evidence"]);
        Assert.Equal("queued", (await Admit(ingress, records, Put(Guid.NewGuid(), "b"))).State);

        // Evidence in a document the previous relay can rewrite was never fenced, so it is not custody.
        var fenced = (await store.Inner.ReadAsync(Mailbox, default))!;
        var document = JsonNode.Parse(fenced.Body)!; document["Version"] = 2;
        Assert.NotNull(await store.Inner.WriteAsync(Mailbox, JsonSerializer.SerializeToUtf8Bytes(document), fenced.ETag, default));
        Assert.Equal("unavailable", (await Admit(ingress, records, Put(Guid.NewGuid(), "c"))).Error);
    }

    // The previous relay's codec: its entry has no Evidence member, and any non-version-2 document is unavailable.
    sealed record PreviousEntry(Guid Request, string TargetHost, string SenderHost, string Principal, string Session,
        string Digest, byte[]? Capsule, DateTimeOffset AcceptedAt, string State, DateTimeOffset? TerminalAt = null);
    sealed record PreviousDocument(int Version, List<PreviousEntry> Entries);
    static async Task<bool> PreviousRelayRewriteAsync(IRosterStore store, StoredRoster snapshot)
    {
        var document = JsonSerializer.Deserialize<PreviousDocument>(snapshot.Body);
        if (document is not { Version: 2, Entries: not null }) { return false; }
        return await store.WriteAsync(Mailbox, JsonSerializer.SerializeToUtf8Bytes(document), snapshot.ETag, default) is not null;
    }

    [Fact]
    public async Task Foreign_account_evidence_is_refused_before_expiry_or_retention_rewrites_the_mailbox()
    {
        var store = new Store(); var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider();
        var queue = new RelayMessageQueue(store, NullLogger<RelayMessageQueue>.Instance, clock,
            messageTtl: TimeSpan.FromMinutes(1), receiptRetention: TimeSpan.FromMinutes(1));
        var evidence = new RelayMessageEvidence("7", H, RelayMessageEvidence.HostSocketRoster);
        var queued = Guid.NewGuid(); var retired = Guid.NewGuid();
        await queue.AcceptAsync("7", T, Offer(queued, "a"), evidence);
        await queue.AcceptAsync("7", T, Offer(retired, "b"), evidence);
        await queue.AcknowledgeAsync("7", T, retired);

        var stored = (await store.Inner.ReadAsync(Mailbox, default))!;
        var document = JsonNode.Parse(stored.Body)!;
        document["Entries"]!.AsArray().Single(e => e!["Request"]!.GetValue<Guid>() == queued)!["Evidence"]!["Account"] = "8";
        Assert.NotNull(await store.Inner.WriteAsync(Mailbox, JsonSerializer.SerializeToUtf8Bytes(document), stored.ETag, default));
        var (writes, before) = (store.Inner.Writes, document.ToJsonString());
        // Both the queued TTL and the retired entry's retention have elapsed, so a read would rewrite the document.
        clock.Advance(TimeSpan.FromMinutes(2));

        foreach (var read in new Func<Task>[]
        {
            () => queue.PendingAsync("7", T), () => queue.LookupAsync("7", T, H, "agent:sender", queued),
            () => queue.AcknowledgeAsync("7", T, queued), () => queue.AcceptAsync("7", T, Offer(Guid.NewGuid(), "c"), evidence),
        })
        { Assert.Equal("unavailable", (await Assert.ThrowsAsync<RelayQueueException>(read)).Code); }
        Assert.Equal(writes, store.Inner.Writes);
        Assert.Equal(before, JsonNode.Parse((await store.Inner.ReadAsync(Mailbox, default))!.Body)!.ToJsonString());
    }

    [Fact]
    public async Task A_failed_or_uncertain_commit_never_reports_acceptance_and_its_retry_is_idempotent()
    {
        var store = new Store { Fail = true }; var (app, ingress, records) = await Start(store);
        await using var _ = app;
        var failed = await Admit(ingress, records, Put(Guid.NewGuid()));
        Assert.Equal(((string?)null, "unavailable", false), (failed.State, failed.Error, failed.Record.Admitted));
        Assert.Null(await store.Inner.ReadAsync(Mailbox, default));

        // The write landed but its answer was lost: the sender sees no acceptance and retries the same ID.
        store.Fail = false; store.FailAfterCommit = true;
        var request = Guid.NewGuid();
        var lost = await Admit(ingress, records, Put(request));
        Assert.Equal(((string?)null, "unavailable", false), (lost.State, lost.Error, lost.Record.Admitted));
        store.FailAfterCommit = false;
        var writes = store.Inner.Writes;
        Assert.Equal(RelayMessageAdmissionReason.Queued, (await Admit(ingress, records, Put(request))).Record.Reason);
        Assert.Equal(writes, store.Inner.Writes);
        Assert.Equal(H, (await Stored(store, request))!["Evidence"]!["Device"]!.GetValue<string>());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_cas_race_is_reevaluated_and_never_accepts_on_a_stale_read(bool sameRequest)
    {
        var store = new Store(); var (app, ingress, records) = await Start(store);
        await using var _ = app;
        var request = Guid.NewGuid(); var rival = sameRequest ? request : Guid.NewGuid();
        // Another replica commits between this put's read and its conditional write.
        store.Race = () => new RelayMessageQueue(store.Inner, NullLogger<RelayMessageQueue>.Instance)
            .AcceptAsync("7", T, Offer(rival, "rival"));

        var raced = await Admit(ingress, records, Put(request));
        Assert.Null(store.Race);
        if (sameRequest)
        {
            Assert.Equal(((string?)null, "request-conflict"), (raced.State, raced.Error));
            var kept = (await Stored(store, request))!;
            Assert.Equal("rival", kept["Session"]!.GetValue<string>());
            Assert.Null(kept["Evidence"]);
        }
        else
        {
            Assert.Equal(("queued", RelayMessageAdmissionReason.Queued), (raced.State, raced.Record.Reason));
            Assert.NotNull((await Stored(store, request))!["Evidence"]);
            Assert.Null((await Stored(store, rival))!["Evidence"]);
        }

        // Persistent conditional-write misses exhaust the retries without custody.
        store.Miss = true;
        var missed = Guid.NewGuid();
        var refused = await Admit(ingress, records, Put(missed));
        Assert.Equal(((string?)null, "unavailable", false), (refused.State, refused.Error, refused.Record.Admitted));
        Assert.Null(await Stored(store, missed));
    }

    [Fact]
    public async Task An_offline_or_busy_target_is_queued_never_refused()
    {
        var store = new Store(); var (app, ingress, records) = await Start(store);
        await using var _ = app;
        // T never connected, and its session already holds an unacknowledged head.
        var first = Guid.NewGuid(); var second = Guid.NewGuid();
        foreach (var request in new[] { first, second })
        {
            var put = await Admit(ingress, records, Put(request));
            Assert.Equal(("queued", (string?)null, RelayMessageAdmissionReason.Queued), (put.State, put.Error, put.Record.Reason));
        }
        var pending = await new RelayMessageQueue(store, NullLogger<RelayMessageQueue>.Instance).PendingAsync("7", T);
        Assert.Equal(first, Assert.Single(pending).Message.Request);
        Assert.NotNull((await Stored(store, second))!["Evidence"]);
    }

    sealed class Records : List<RelayMessageAdmissionRecord>, IRelayMessageAdmissionLog
    {
        public void Record(RelayMessageAdmissionRecord record) { lock (this) { Add(record); } }
    }

    sealed class Store : IRosterStore
    {
        public readonly MemoryRosterStore Inner = new();
        public bool Fail, FailAfterCommit, Miss;
        public Func<Task>? Race;
        public Task<StoredRoster?> ReadAsync(string name, CancellationToken ct) => Inner.ReadAsync(name, ct);
        public async Task<string?> WriteAsync(string name, byte[] body, string? etag, CancellationToken ct)
        {
            if (!name.StartsWith("messages/", StringComparison.Ordinal)) { return await Inner.WriteAsync(name, body, etag, ct); }
            if (Fail) { throw new IOException(); }
            if (Miss) { return null; }
            if (Interlocked.Exchange(ref Race, null) is { } race) { await race(); }
            var written = await Inner.WriteAsync(name, body, etag, ct);
            if (FailAfterCommit) { throw new IOException(); }
            return written;
        }
        public Task<bool> DeleteAsync(string name, string etag, CancellationToken ct) => Inner.DeleteAsync(name, etag, ct);
    }
}
