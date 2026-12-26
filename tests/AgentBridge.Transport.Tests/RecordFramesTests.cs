using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentBridge.Relay;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace AgentBridge.Transport.Tests;

public sealed class RecordFramesTests
{
    static P256KeyPair Key(string name)
    {
        var k = World.Keys(name).Dh;
        var d = k.D.ToByteArray(isUnsigned: true, isBigEndian: true);
        return P256KeyPair.FromParameters([.. new byte[32 - d.Length], .. d], k.Public[1..33], k.Public[33..65]);
    }

    static JsonObject Get() => new() { ["t"] = "records.get", ["request"] = 17, ["kind"] = "order", ["id"] = "default" };
    static JsonObject Put(byte[]? body = null, long version = 0)
    {
        var m = Get();
        m["t"] = "records.put";
        m["expectedVersion"] = version;
        m["body"] = Convert.ToBase64String(body ?? [0, 255, 128]);
        return m;
    }

    static async Task<JsonElement> Ask(Device device, JsonObject message)
    {
        var reply = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        void Receive(JsonElement frame) { if (frame.GetProperty("t").GetString() is "records.get-result" or "records.put-result") { reply.TrySetResult(frame); } }
        device.Relay.Unhandled += Receive;
        try
        {
            await device.Relay.SendRawAsync(JsonSerializer.SerializeToUtf8Bytes(message), WebSocketMessageType.Text);
            return await reply.Task.WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally { device.Relay.Unhandled -= Receive; }
    }

    static async Task<World> Seed(TestRelay relay, string account = "1")
    {
        var w = new World { AccountId = account };
        w.Genesis();
        var roster = relay.App.Services.GetRequiredService<DeviceRoster>();
        await roster.AppendAsync(account, [w.Entry("G").Canonical()]);
        Assert.True(await roster.EnforceAsync(account, w.Id("G")));
        return w;
    }

    [Fact]
    public async Task Approved_people_read_opaque_records_and_CAS_conflicts_preserve_the_winner_in_their_own_account()
    {
        await using var relay = await TestRelay.StartAsync();
        await Seed(relay);
        await Seed(relay, "2");
        var person = await relay.ConnectAsync(relay.TokenFor(1, "octo"), "phone", "phone", Key("G"));
        var other = await relay.ConnectAsync(relay.TokenFor(2, "other"), "phone", "phone", Key("G"));
        Assert.Equal("not-found", (await Ask(person, Get())).GetProperty("error").GetString());
        var put = await Ask(person, Put());
        Assert.Null(put.GetProperty("error").GetString());
        Assert.Equal("records.put-result", put.GetProperty("t").GetString());
        Assert.Equal(17, put.GetProperty("request").GetInt64());
        Assert.Equal(1, put.GetProperty("version").GetInt64());
        var conflict = await Ask(person, Put([99]));
        Assert.Equal("conflict", conflict.GetProperty("error").GetString());
        Assert.Equal(1, conflict.GetProperty("version").GetInt64());
        var get = await Ask(person, Get());
        Assert.Equal(new byte[] { 0, 255, 128 }, get.GetProperty("body").GetBytesFromBase64());
        Assert.Equal(3, get.GetProperty("size").GetInt32());
        Assert.True(get.GetProperty("time").TryGetDateTimeOffset(out _));
        var forged = Get();
        forged["accountId"] = "1";
        Assert.Equal("not-found", (await Ask(other, forged)).GetProperty("error").GetString());
        Assert.Equal(2, (await Ask(person, Put([9], 1))).GetProperty("version").GetInt64());
    }

    [Fact]
    public async Task Records_stay_dark_when_the_relay_keeps_no_device_roster()
    {
        await using var relay = await TestRelay.StartAsync(o => o.Roster.Backend = "off");
        var person = await relay.ConnectAsync(relay.TokenFor(1, "octo"), "phone", "phone", Key("G"));
        foreach (var m in new[] { Get(), Put() }) { Assert.Equal("needs-device-approval", (await Ask(person, m)).GetProperty("error").GetString()); }
    }

    // Phase 1 (#759) is grantless: before the roster is enforced, any of the account's own person
    // sockets uses its sealed records, rostered or not, and no other account's; host and test
    // sockets never do. Enforcing the roster then shuts out the unapproved person device.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Before_enforce_the_accounts_own_people_share_records_and_enforce_closes_them_to_unapproved_devices(bool rostered)
    {
        await using var relay = await TestRelay.StartAsync();
        var w = new World { AccountId = "1" };
        w.Genesis();
        var roster = relay.App.Services.GetRequiredService<DeviceRoster>();
        if (rostered) { await roster.AppendAsync("1", [w.Entry("G").Canonical()]); }
        var phone = await relay.ConnectAsync(relay.TokenFor(1, "octo"), "phone", "phone", Key("G"));
        var pwa = await relay.ConnectAsync(relay.TokenFor(1, "octo"), "pwa", "pwa", Key("X"));
        Assert.Equal(1, (await Ask(phone, Put())).GetProperty("version").GetInt64());
        Assert.Equal(new byte[] { 0, 255, 128 }, (await Ask(pwa, Get())).GetProperty("body").GetBytesFromBase64());
        Assert.Equal(2, (await Ask(pwa, Put([7], 1))).GetProperty("version").GetInt64());
        var other = await relay.ConnectAsync(relay.TokenFor(2, "other"), "phone", "phone", Key("G"));
        Assert.Equal("not-found", (await Ask(other, Get())).GetProperty("error").GetString());
        foreach (var kind in new[] { "host", "test" })
        {
            var device = await relay.ConnectAsync(relay.TokenFor(1, "octo"), kind, kind, Key("H"));
            Assert.Equal("needs-device-approval", (await Ask(device, Get())).GetProperty("error").GetString());
        }
        if (!rostered) { return; }
        Assert.True(await roster.EnforceAsync("1", w.Id("G")));
        Assert.Equal(new byte[] { 7 }, (await Ask(phone, Get())).GetProperty("body").GetBytesFromBase64());
        foreach (var m in new[] { Get(), Put([8], 2) }) { Assert.Equal("needs-device-approval", (await Ask(pwa, m)).GetProperty("error").GetString()); }
    }

    // Enforce latches: a roster that later goes missing or back to observe never reopens records, and a pending socket is refused.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Latched_enforce_keeps_records_closed_when_the_roster_goes_missing_or_back_to_observe(bool missing)
    {
        var store = new MemoryRosterStore();
        await using var relay = await TestRelay.StartAsync(o => o.Roster.DevicesStore = store);
        await Seed(relay);
        var phone = await relay.ConnectAsync(relay.TokenFor(1, "octo"), "phone", "phone", Key("G"));
        var pwa = await relay.ConnectAsync(relay.TokenFor(1, "octo"), "pwa", "pwa", Key("X"));
        Assert.Equal(1, (await Ask(phone, Put())).GetProperty("version").GetInt64());
        Assert.Equal("needs-device-approval", (await Ask(pwa, Get())).GetProperty("error").GetString());
        foreach (var name in store.Names.ToList())
        {
            var read = (await store.ReadAsync(name, default))!;
            if (missing) { Assert.True(await store.DeleteAsync(name, read.ETag, default)); continue; }
            var body = JsonNode.Parse(read.Body)!;
            body["mode"] = DeviceRoster.Observe;
            Assert.NotNull(await store.WriteAsync(name, Encoding.UTF8.GetBytes(body.ToJsonString()), read.ETag, default));
        }
        foreach (var device in new[] { pwa, phone })
        {
            foreach (var m in new[] { Get(), Put([8], 1) }) { Assert.Equal("needs-device-approval", (await Ask(device, m)).GetProperty("error").GetString()); }
        }
    }

    [Fact]
    public async Task Pending_removed_host_and_script_keys_cannot_claim_a_persons_identity_or_read_existing_records()
    {
        await using var relay = await TestRelay.StartAsync();
        var w = await Seed(relay);
        var roster = relay.App.Services.GetRequiredService<DeviceRoster>();
        w.Add("host", "G", "H", "G", kind: "host");
        w.Add("person", "G", "B", "host");
        w.Add("held", "B", "C", "person");
        await roster.AppendAsync("1", [w.Entry("host").Canonical(), w.Entry("person").Canonical(), w.Entry("held").Canonical()]);
        var approved = await relay.ConnectAsync(relay.TokenFor(1, "octo"), "phone", "phone", Key("G"));
        await Ask(approved, Put());
        foreach (var (key, kind) in new[] { ("X", "app"), ("H", "app"), ("C", "app"), ("G", "host"), ("B", "test") })
        {
            var device = await relay.ConnectAsync(relay.TokenFor(1, "octo"), "untrusted", kind, Key(key));
            foreach (var m in new[] { Get(), Put() })
            {
                m["deviceId"] = w.Id("G");
                Assert.Equal("needs-device-approval", (await Ask(device, m)).GetProperty("error").GetString());
            }
        }
        w.Remove("remove", "G", "person", "person");
        await roster.AppendAsync("1", [w.Entry("remove").Canonical()]);
        Assert.False(await relay.App.Services.GetRequiredService<IRecordAdmission>().AdmitAsync("1", w.Id("B"), default));
    }

    [Theory]
    [InlineData("text")]
    [InlineData("binary")]
    [InlineData("duplicate-type")]
    public async Task The_record_frame_extension_never_enlarges_binary_or_unrelated_control_frames(string type)
    {
        await using var relay = await TestRelay.StartAsync();
        var device = await relay.ConnectAsync(relay.TokenFor(1, "octo"), "client");
        var prefix = type == "duplicate-type" ? "{\"t\":\"records.put\",\"t\":\"push\",\"padding\":\"" : "{\"t\":\"push\",\"padding\":\"";
        var data = type == "binary" ? new byte[Wire.MaxFrame + 1] : Encoding.UTF8.GetBytes(prefix + new string('x', Wire.MaxFrame) + "\"}");
        await device.Relay.SendRawAsync(data, type == "binary" ? WebSocketMessageType.Binary : WebSocketMessageType.Text);
        await device.Relay.Completion.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(CloseCodes.TooLarge, (int?)device.Relay.CloseStatus);
    }

    [Theory]
    [InlineData(true, 128)]
    [InlineData(true, Wire.MaxRecordFrame + 1)]
    [InlineData(false, Wire.MaxRecordFrame + 1)]
    [InlineData(false, Wire.MaxRecordFrame)]
    public async Task Record_replies_reject_duplicate_types_and_obey_their_own_bound(bool duplicate, int size)
    {
        var send = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        await using var relay = builder.Build();
        relay.UseWebSockets();
        relay.Map("/v1/ws", async (HttpContext ctx) =>
        {
            using var ws = await ctx.WebSockets.AcceptWebSocketAsync();
            using var hello = JsonDocument.Parse((await Wire.ReceiveAsync(ws, Wire.MaxControl, default))!.Value.Data);
            using var eph = P256KeyPair.Generate();
            await ws.SendAsync(JsonSerializer.SerializeToUtf8Bytes(new { t = "challenge", eph = Wire.Hex(eph.Public), nonce = Wire.Hex(new byte[32]), account = "1" }), WebSocketMessageType.Text, true, default);
            await Wire.ReceiveAsync(ws, Wire.MaxControl, default);
            var device = Wire.DeviceId(Wire.Unhex(hello.RootElement.GetProperty("pub").GetString()!));
            await ws.SendAsync(JsonSerializer.SerializeToUtf8Bytes(new { t = "ready", device, account = "1", login = "x" }), WebSocketMessageType.Text, true, default);
            await send.Task;
            var prefix = (duplicate ? "{\"t\":\"roster\"," : "{") + "\"t\":\"records.get-result\",\"padding\":\"";
            await ws.SendAsync(Encoding.UTF8.GetBytes(prefix + new string('x', size - prefix.Length - 2) + "\"}"), WebSocketMessageType.Text, true, default);
            await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, null, default);
        });
        await relay.StartAsync();
        using var key = P256KeyPair.Generate();
        await using var client = await RelayClient.ConnectAsync(new Uri(relay.Urls.First()), "t", key, "client", "app");
        var received = false;
        client.Unhandled += _ => received = true;
        send.SetResult();
        await client.Completion.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(!duplicate && size <= Wire.MaxRecordFrame, received);
    }

    // A scripted relay: after the handshake, script talks to the client's socket directly.
    static async Task<(WebApplication Relay, RelayClient Client)> Scripted(Func<WebSocket, Task> script)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        var relay = builder.Build();
        relay.UseWebSockets();
        relay.Map("/v1/ws", async (HttpContext ctx) =>
        {
            using var ws = await ctx.WebSockets.AcceptWebSocketAsync();
            using var hello = JsonDocument.Parse((await Wire.ReceiveAsync(ws, Wire.MaxControl, default))!.Value.Data);
            using var eph = P256KeyPair.Generate();
            await ws.SendAsync(JsonSerializer.SerializeToUtf8Bytes(new { t = "challenge", eph = Wire.Hex(eph.Public), nonce = Wire.Hex(new byte[32]), account = "1" }), WebSocketMessageType.Text, true, default);
            await Wire.ReceiveAsync(ws, Wire.MaxControl, default);
            var device = Wire.DeviceId(Wire.Unhex(hello.RootElement.GetProperty("pub").GetString()!));
            await ws.SendAsync(JsonSerializer.SerializeToUtf8Bytes(new { t = "ready", device, account = "1", login = "x" }), WebSocketMessageType.Text, true, default);
            await script(ws);
        });
        await relay.StartAsync();
        using var key = P256KeyPair.Generate();
        return (relay, await RelayClient.ConnectAsync(new Uri(relay.Urls.First()), "t", key, "client", "phone"));
    }

    static async Task<(byte[] Raw, JsonElement Frame)> Next(WebSocket ws)
    {
        var data = (await Wire.ReceiveAsync(ws, Wire.MaxRecordFrame, default))!.Value.Data;
        return (data, JsonDocument.Parse(data).RootElement);
    }

    static Task Reply(WebSocket ws, object frame) => ws.SendAsync(JsonSerializer.SerializeToUtf8Bytes(frame), WebSocketMessageType.Text, true, default);

    [Fact, Trait("Category", "Network")]
    public async Task RecordGetAsync_returns_the_relays_version_and_body()
    {
        var (relay, client) = await Scripted(async ws =>
        {
            var (_, get) = await Next(ws);
            Assert.Equal(("records.get", "order", "default"), (get.GetProperty("t").GetString(), get.GetProperty("kind").GetString(), get.GetProperty("id").GetString()));
            await Reply(ws, new { t = "records.get-result", request = get.GetProperty("request").GetInt64(), error = (string?)null, version = 3, size = 4, body = "AAECAw==" });
            await Wire.ReceiveAsync(ws, Wire.MaxControl, default);
        });
        await using var _ = relay;
        await using var __ = client;
        var r = await client.RecordGetAsync("order", "default");
        Assert.Null(r.Error);
        Assert.Equal(3, r.Version);
        Assert.Equal(new byte[] { 0, 1, 2, 3 }, r.Body);
    }

    [Fact, Trait("Category", "Network")]
    public async Task RecordPutAsync_leads_with_its_type_and_returns_a_conflicts_current_version()
    {
        var (relay, client) = await Scripted(async ws =>
        {
            var (raw, put) = await Next(ws);
            Assert.StartsWith("{\"t\":\"records.put\",", Encoding.UTF8.GetString(raw));
            Assert.Equal(2, put.GetProperty("expectedVersion").GetInt64());
            Assert.Equal(new byte[] { 0, 255, 128 }, put.GetProperty("body").GetBytesFromBase64());
            await Reply(ws, new { t = "records.put-result", request = put.GetProperty("request").GetInt64(), error = "conflict", version = 5, body = (string?)null });
            await Wire.ReceiveAsync(ws, Wire.MaxControl, default);
        });
        await using var _ = relay;
        await using var __ = client;
        Assert.Equal(new RecordResult("conflict", 5, null), await client.RecordPutAsync("order", "default", 2, [0, 255, 128]));
    }

    [Fact, Trait("Category", "Network")]
    public async Task A_record_reply_of_the_wrong_type_is_ignored_and_odd_fields_read_leniently()
    {
        var (relay, client) = await Scripted(async ws =>
        {
            var request = (await Next(ws)).Frame.GetProperty("request").GetInt64();
            await Reply(ws, new { t = "records.put-result", request, error = (string?)null, version = 9 });
            await Reply(ws, new { t = "records.get-result", request, error = 7, version = -4, body = "not-base64" });
            await Wire.ReceiveAsync(ws, Wire.MaxControl, default);
        });
        await using var _ = relay;
        await using var __ = client;
        var stray = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        client.Unhandled += j => stray.TrySetResult(j.GetProperty("t").GetString());
        Assert.Equal(new RecordResult(null, 0, null), await client.RecordGetAsync("order", "default"));
        Assert.Equal("records.put-result", await stray.Task.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    // Copilot review (#8197): the deadline covers the send too, so a send held up (here by pacing) still times out.
    [Fact, Trait("Category", "Network")]
    public async Task A_record_request_whose_send_is_held_up_times_out_within_its_deadline()
    {
        var (relay, client) = await Scripted(async ws => { await Wire.ReceiveAsync(ws, Wire.MaxRecordFrame, default); await Wire.ReceiveAsync(ws, Wire.MaxControl, default); });
        await using var _ = relay;
        await using var __ = client;
        client.MaxFramesPerSecond = 1;
        client.PaceWindowOverride = TimeSpan.FromHours(1);
        client.RecordRequestFor = TimeSpan.FromMilliseconds(200);
        using var stop = new CancellationTokenSource();
        var hold = client.SendAsync(client.DeviceId, [1], stop.Token);
        var get = client.RecordGetAsync("order", "default");
        Assert.Same(get, await Task.WhenAny(get, Task.Delay(TimeSpan.FromSeconds(10))));
        stop.Cancel();
        await Assert.ThrowsAsync<TimeoutException>(() => get);
    }

    [Fact, Trait("Category", "Network")]
    public async Task Pending_record_requests_fail_when_the_connection_ends()
    {
        var (relay, client) = await Scripted(async ws =>
        {
            await Next(ws);
            await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, null, default);
        });
        await using var _ = relay;
        await using var __ = client;
        await Assert.ThrowsAsync<IOException>(() => client.RecordGetAsync("order", "default").WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_full_64_KiB_body_round_trips_but_bad_fields_and_oversize_writes_leave_it_unchanged(bool plusHeavy)
    {
        await using var relay = await TestRelay.StartAsync();
        await Seed(relay);
        var person = await relay.ConnectAsync(relay.TokenFor(1, "octo"), "phone", "phone", Key("G"));
        byte[] pattern = plusHeavy ? [0xfb, 0xef, 0xbe] : [255];
        var body = Enumerable.Range(0, AccountRecordService.MaxBodyBytes).Select(i => pattern[i % pattern.Length]).ToArray();
        Assert.Null((await Ask(person, Put(body))).GetProperty("error").GetString());
        var badVersion = Put();
        badVersion["expectedVersion"] = "0";
        var badBody = Put();
        badBody["body"] = "not-base64";
        var badId = Get();
        badId["id"] = "../default";
        foreach (var m in new[] { badVersion, badBody, badId }) { Assert.Equal("bad-request", (await Ask(person, m)).GetProperty("error").GetString()); }
        Assert.Equal("too-large", (await Ask(person, Put(new byte[65537], 1))).GetProperty("error").GetString());
        var read = await Ask(person, Get());
        Assert.Equal(body, read.GetProperty("body").GetBytesFromBase64());
        Assert.True(Encoding.UTF8.GetByteCount(read.GetRawText()) <= Wire.MaxRecordFrame);
    }

    [Fact]
    public async Task Corrupt_unsigned_or_unavailable_rosters_never_admit_records_and_errors_disclose_no_storage_text()
    {
        var store = new FaultStore();
        await using var relay = await TestRelay.StartAsync(o =>
        {
            o.TokenKey = Convert.ToBase64String(new byte[32]);
            o.Roster.DevicesStore = store;
        });
        await Seed(relay);
        var person = await relay.ConnectAsync(relay.TokenFor(1, "octo"), "phone", "phone", Key("G"));
        var admission = relay.App.Services.GetRequiredService<IRecordAdmission>();
        var name = Assert.Single(store.Inner.Names);
        var original = JsonNode.Parse((await store.ReadAsync(name, default))!.Body)!;
        var entry = original["entries"]![0]!.GetValue<string>();
        original["entries"]![0] = entry.Replace("\"sig\":\"", "\"sig\":\"AAAA", StringComparison.Ordinal);
        foreach (var corrupt in new[] { "{}", "not-json", original.ToJsonString() })
        {
            var current = (await store.ReadAsync(name, default))!;
            await store.WriteAsync(name, Encoding.UTF8.GetBytes(corrupt), current.ETag, default);
            Assert.False(await admission.AdmitAsync("1", Wire.DeviceId(Key("G").Public), default));
        }
        store.Broken = true;
        var result = await Ask(person, Put());
        Assert.Equal("unavailable", result.GetProperty("error").GetString());
        Assert.DoesNotContain("private-storage", result.GetRawText());
        Assert.DoesNotContain(relay.Logs, line => line.Contains("private-storage", StringComparison.Ordinal));
    }

    sealed class FaultStore : IRosterStore
    {
        public readonly MemoryRosterStore Inner = new();
        public bool Broken;
        public Task<StoredRoster?> ReadAsync(string name, CancellationToken ct) => Broken ? throw new IOException("private-storage") : Inner.ReadAsync(name, ct);
        public Task<string?> WriteAsync(string name, byte[] body, string? etag, CancellationToken ct) => Inner.WriteAsync(name, body, etag, ct);
        public Task<bool> DeleteAsync(string name, string etag, CancellationToken ct) => Inner.DeleteAsync(name, etag, ct);
    }
}
