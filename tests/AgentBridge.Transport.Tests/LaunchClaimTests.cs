using System.Text.Json;
using System.Text.Json.Nodes;
using AgentBridge.Relay;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentBridge.Transport.Tests;

public sealed class LaunchClaimTests
{
    const string Key = "agent-bridge#5556|builder";
    static readonly string Request = Guid.NewGuid().ToString();
    readonly FakeTimeProvider clock = new(DateTimeOffset.Parse("2026-12-10T12:00:00-08:00"));
    LaunchClaimService Make(IRosterStore? store, bool approved = true, TimeProvider? time = null) =>
        new(store, (_, _, _) => Task.FromResult(approved), NullLogger<LaunchClaimService>.Instance, time ?? clock);
    static JsonElement Frame(string op = "reserve", string? reservation = null, bool legacy = false,
        string key = Key, string? sessionId = null, string? requestId = null) =>
        JsonSerializer.SerializeToElement(new { t = $"claim-{op}", id = 17, key, requestId = requestId ?? Request, reservation, legacy, sessionId });
    static string? Error(JsonElement reply) => reply.GetProperty("error").GetString();
    static string Fence(JsonElement reply) => reply.GetProperty("holder").GetProperty("reservation").GetString()!;

    [Fact]
    public async Task Simultaneous_devices_on_separate_replicas_have_exactly_one_durable_winner()
    {
        var store = new RaceStore();
        var results = await Task.WhenAll(Make(store).HandleAsync("1", "a", true, Frame()),
            Make(store).HandleAsync("1", "b", true, Frame()));
        var winner = Assert.Single(results, r => Error(r) is null);
        var loser = Assert.Single(results, r => Error(r) == "claim-held");
        Assert.Equal(Fence(winner), Fence(loser));
        Assert.Equal(17, winner.GetProperty("id").GetInt64());
        Assert.Equal("claim-result", winner.GetProperty("t").GetString());
        Assert.Equal(1, store.Inner.Writes);
        Assert.Equal("claim-held", Error(await Make(store.Inner).HandleAsync("1", "c", true, Frame())));
        Assert.Null(Error(await Make(store.Inner).HandleAsync("2", "c", true, Frame())));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Expiry_and_restart_keep_native_and_legacy_holders_unknown_and_blocking(bool legacy)
    {
        var store = new MemoryRosterStore();
        var held = await Make(store).HandleAsync("1", "a", true, Frame(legacy: legacy));
        Assert.Null(Error(held));
        clock.Advance(TimeSpan.FromDays(365));
        var blocked = await Make(store).HandleAsync("1", "b", true, Frame());
        Assert.Equal("claim-held", Error(blocked));
        Assert.Equal("unknown", blocked.GetProperty("holder").GetProperty("state").GetString());
        Assert.Equal(legacy, blocked.GetProperty("holder").GetProperty("legacy").GetBoolean());
        Assert.Equal(1, store.Writes);
    }

    [Fact]
    public async Task Only_the_fenced_owner_can_renew_bind_once_and_release_and_stale_releases_cannot_clear_a_successor()
    {
        var store = new MemoryRosterStore();
        var service = Make(store);
        var held = await service.HandleAsync("1", "a", true, Frame());
        var fence = Fence(held);
        foreach (var op in new[] { "renew", "release" })
        {
            Assert.Equal("not-holder", Error(await service.HandleAsync("1", "b", true, Frame(op, fence))));
            Assert.Equal("not-holder", Error(await service.HandleAsync("1", "a", true, Frame(op, fence, requestId: Guid.NewGuid().ToString()))));
            Assert.Equal("not-holder", Error(await service.HandleAsync("1", "a", true, Frame(op, Guid.NewGuid().ToString("N")))));
        }
        var session = Guid.NewGuid().ToString();
        clock.Advance(TimeSpan.FromMinutes(10));
        Assert.Null(Error(await service.HandleAsync("1", "a", true, Frame("renew", fence, sessionId: session))));
        Assert.Equal("conflict", Error(await service.HandleAsync("1", "a", true, Frame("renew", fence, sessionId: Guid.NewGuid().ToString()))));
        Assert.Null(Error(await service.HandleAsync("1", "a", true, Frame("release", fence))));
        var next = await service.HandleAsync("1", "a", true, Frame());
        Assert.Null(Error(next));
        Assert.NotEqual(fence, Fence(next));
        Assert.Equal("not-holder", Error(await service.HandleAsync("1", "a", true, Frame("release", fence))));
        Assert.Equal(Fence(next), Fence(await service.HandleAsync("1", "b", true, Frame())));
    }

    [Fact]
    public async Task A_clock_rollback_during_renewal_never_corrupts_the_durable_account()
    {
        var store = new MemoryRosterStore();
        var service = Make(store);
        var ahead = Make(store, time: new FakeTimeProvider(clock.GetUtcNow() + TimeSpan.FromHours(1)));
        var held = await ahead.HandleAsync("1", "a", true, Frame());
        Assert.Null(Error(await service.HandleAsync("1", "a", true, Frame("renew", Fence(held)))));
        Assert.Equal("claim-held", Error(await Make(store).HandleAsync("1", "b", true, Frame())));
        Assert.Null(Error(await Make(store).HandleAsync("1", "a", true, Frame("release", Fence(held)))));
    }

    [Fact]
    public async Task Unapproved_non_host_invalid_and_unavailable_requests_never_create_a_claim()
    {
        var store = new MemoryRosterStore();
        Assert.Equal("needs-device-approval", Error(await Make(store, false).HandleAsync("1", "a", true, Frame())));
        Assert.Equal("needs-device-approval", Error(await Make(store).HandleAsync("1", "a", false, Frame())));
        foreach (var frame in new[] { Frame(key: ""), Frame(key: new string('x', 201)), Frame("unknown"),
            JsonSerializer.SerializeToElement(new { t = "claim-reserve", id = 17, key = Key, requestId = "bad" }),
            JsonSerializer.SerializeToElement(new { t = "claim-reserve", id = 17, key = Key, requestId = Request, legacy = "true" }) })
        {
            Assert.Equal("bad-request", Error(await Make(store).HandleAsync("1", "a", true, frame)));
        }
        Assert.Equal("unavailable", Error(await Make(null).HandleAsync("1", "a", true, Frame())));
        Assert.Empty(store.Names);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Corrupt_or_failed_storage_preserves_the_hold_and_never_discloses_exception_text(bool writeFailure)
    {
        var store = new RaceStore { Race = false };
        var held = await Make(store).HandleAsync("1", "a", true, Frame());
        Assert.Null(Error(held));
        store.FailRead = !writeFailure;
        store.FailWrite = writeFailure;
        var failed = await Make(store).HandleAsync("1", "a", true, Frame("release", Fence(held)));
        Assert.Equal("unavailable", Error(failed));
        Assert.DoesNotContain("private", failed.GetRawText());
        store.FailRead = store.FailWrite = false;
        var name = Assert.Single(store.Inner.Names);
        var previous = (await store.Inner.ReadAsync(name, default))!;
        await store.Inner.WriteAsync(name, "{}"u8.ToArray(), previous.ETag, default);
        Assert.Equal("unavailable", Error(await Make(store).HandleAsync("1", "b", true, Frame())));
        Assert.Equal(2, store.Inner.Writes);
    }

    [Fact]
    public async Task A_full_account_keeps_existing_holders_renewable_but_refuses_a_new_key()
    {
        var store = new MemoryRosterStore();
        var service = Make(store);
        var held = await service.HandleAsync("1", "a", true, Frame());
        Assert.Equal(Fence(held), Fence(await service.HandleAsync("1", "a", true, Frame())));
        Assert.Equal(1, store.Writes);
        var name = Assert.Single(store.Names);
        var stored = (await store.ReadAsync(name, default))!;
        var document = JsonNode.Parse(stored.Body)!;
        var claims = document["claims"]!.AsObject();
        var template = claims[Key]!;
        foreach (var n in Enumerable.Range(1, 255)) { claims[$"key{n}"] = template.DeepClone(); }
        await store.WriteAsync(name, JsonSerializer.SerializeToUtf8Bytes(document), stored.ETag, default);
        Assert.Equal("claim-full", Error(await service.HandleAsync("1", "a", true, Frame(key: "new"))));
        Assert.Null(Error(await service.HandleAsync("1", "a", true, Frame("renew", Fence(held)))));
    }

    [Fact]
    public async Task Signed_roster_admission_refuses_people_observe_mode_and_revoked_hosts()
    {
        var world = new World { AccountId = "1" };
        world.Genesis();
        world.Add("host", "G", "H", "G", kind: "host");
        var store = new MemoryRosterStore();
        await using var app = RelayApp.Build([], o =>
        {
            o.TokenKey = Convert.ToBase64String(new byte[32]);
            o.Roster.DevicesStore = store;
            o.Roster.Time = clock;
        });
        var roster = app.Services.GetRequiredService<DeviceRoster>();
        await roster.AppendAsync(world.AccountId, [world.Entry("G").Canonical(), world.Entry("host").Canonical()]);
        var service = app.Services.GetRequiredService<LaunchClaimService>();
        Assert.Equal("needs-device-approval", Error(await service.HandleAsync(world.AccountId, world.Id("H"), true, Frame())));
        Assert.True(await roster.EnforceAsync(world.AccountId, world.Id("G")));
        Assert.Equal("needs-device-approval", Error(await service.HandleAsync(world.AccountId, world.Id("G"), true, Frame())));
        var held = await service.HandleAsync(world.AccountId, world.Id("H"), true, Frame());
        Assert.Null(Error(held));
        world.Remove("remove", "G", "host", "host");
        await roster.AppendAsync(world.AccountId, [world.Entry("remove").Canonical()]);
        Assert.Equal("needs-device-approval", Error(await service.HandleAsync(world.AccountId, world.Id("H"), true, Frame("release", Fence(held)))));
    }

    sealed class RaceStore : IRosterStore
    {
        public readonly MemoryRosterStore Inner = new();
        readonly TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Race = true, FailRead, FailWrite;
        int reads;
        public async Task<StoredRoster?> ReadAsync(string name, CancellationToken ct)
        {
            if (FailRead) { throw new IOException("private storage path"); }
            var snapshot = await Inner.ReadAsync(name, ct);
            if (Race && Interlocked.Increment(ref reads) <= 2)
            {
                if (reads == 2) { release.TrySetResult(); }
                await release.Task.WaitAsync(ct);
            }
            return snapshot;
        }
        public Task<string?> WriteAsync(string name, byte[] body, string? etag, CancellationToken ct) =>
            FailWrite ? throw new IOException("private storage path") : Inner.WriteAsync(name, body, etag, ct);
        public Task<bool> DeleteAsync(string name, string etag, CancellationToken ct) => Inner.DeleteAsync(name, etag, ct);
    }
}
