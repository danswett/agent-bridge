using System.Net.WebSockets;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentBridge.Protocol;
using AgentBridge.Relay;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Xunit;

namespace AgentBridge.Transport.Tests;

[Trait("Category", "Network")]
public sealed class RegistryCapTests
{
    [Theory]
    [InlineData("{}", 16384)]
    [InlineData("""{"registry":null}""", 16384)]
    [InlineData("""{"registry":{"maxRecordBytes":"65536","maxFrameBytes":131072}}""", 16384)]
    [InlineData("""{"registry":{"maxRecordBytes":65536,"maxFrameBytes":16384}}""", 16384)]
    [InlineData("""{"registry":{"maxRecordBytes":65536}}""", 16384)]
    [InlineData("""{"registry":{"maxRecordBytes":-1,"maxFrameBytes":131072}}""", 16384)]
    [InlineData("""{"registry":{"maxRecordBytes":2147483648,"maxFrameBytes":131072}}""", 16384)]
    [InlineData("""{"registry":{"maxRecordBytes":65536,"maxFrameBytes":131072}}""", 65536)]
    [InlineData("""{"registry":{"maxRecordBytes":2147483647,"maxFrameBytes":2147483647}}""", 98304)]
    public void Missing_malformed_or_oversize_advertisements_never_expand_local_ceilings(string ready, int budget) =>
        Assert.Equal(budget, RegistryStreamProtocol.RecordBudget(JsonSerializer.Deserialize<JsonElement>(ready)));

    [Theory]
    [InlineData(true, "registry", 131072, true)]
    [InlineData(true, "registry-changed", 131072, true)]
    [InlineData(false, "registry", 131072, true)]
    [InlineData(true, "registry", 131073, false)]
    [InlineData(true, "other", 70000, false)]
    [InlineData(true, "roster\",\"t\":\"registry", 131072, false)]
    [InlineData(true, "roster\",\"t\":\"registry", 131073, false)]
    [InlineData(true, "roster\",\"t\":\"registry-changed", 131072, false)]
    [InlineData(true, "roster\",\"t\":\"registry-changed", 131073, false)]
    public async Task Readers_take_registry_frames_up_to_their_advertised_frame(bool advertised, string type, int size, bool accepted)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        await using var server = builder.Build();
        server.UseWebSockets();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var helloFrame = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        server.Map("/v1/ws", async (HttpContext ctx) =>
        {
            using var ws = await ctx.WebSockets.AcceptWebSocketAsync();
            var hello = JsonSerializer.Deserialize<JsonElement>((await Wire.ReceiveAsync(ws, Wire.MaxControl, default))!.Value.Data);
            helloFrame.TrySetResult(RosterFields.ReaderFrameMax(hello));
            using var key = P256KeyPair.Generate();
            await ws.SendAsync(JsonSerializer.SerializeToUtf8Bytes(new { t = "challenge", eph = Wire.Hex(key.Public), nonce = Wire.Hex(new byte[32]), account = "1" }), WebSocketMessageType.Text, true, default);
            await Wire.ReceiveAsync(ws, Wire.MaxControl, default);
            await ws.SendAsync(JsonSerializer.SerializeToUtf8Bytes(new { t = "ready", device = Wire.DeviceId(Wire.Unhex(hello.GetProperty("pub").GetString()!)), login = "x", registry = advertised ? RosterFields.Advertised : null }), WebSocketMessageType.Text, true, default);
            await release.Task;
            await ws.SendAsync(Encoding.UTF8.GetBytes($$"""{"t":"{{type}}"}""".PadRight(size)), WebSocketMessageType.Text, true, default);
            try { await Wire.ReceiveAsync(ws, Wire.MaxFrame, ctx.RequestAborted); } catch (WebSocketException) { }
        });
        await server.StartAsync();
        using var deviceKey = P256KeyPair.Generate();
        await using var client = await RelayClient.ConnectAsync(new Uri(server.Urls.First()), "t", deviceKey, "reader", "app");
        Assert.Equal(131072, await helloFrame.Task);
        var received = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.Unhandled += _ => received.TrySetResult();
        release.SetResult();
        if (accepted) { await received.Task.WaitAsync(TimeSpan.FromSeconds(10)); }
        else { await client.Completion.WaitAsync(TimeSpan.FromSeconds(10)); Assert.False(received.Task.IsCompleted); }
    }

    [Fact]
    public async Task A_reader_that_does_not_advertise_is_told_to_update_never_sent_an_oversized_frame()
    {
        await using var relay = await TestRelay.StartAsync();
        var token = relay.TokenFor(1, "octo");
        await using var host = await relay.ConnectAsync(token, "publisher", "host");
        await host.Relay.RegistryPutAsync(SmallRecord(host.Id));
        await using var early = await LegacyReader.ConnectAsync(relay, token);
        Assert.Contains(RegistryStreamProtocol.RelayCapability, early.Capabilities);
        early.Client.StartRegistryStream();
        await Wait.UntilAsync(() => early.Client.RegistrySnapshot is not null, "legacy baseline");
        Assert.Null(early.Client.RegistryStreamError);
        Assert.Single(early.Client.RegistrySnapshot!.Frames);

        var record = OversizeRecord(host.Id);
        Assert.InRange(Encoding.UTF8.GetByteCount(record.GetRawText()), Wire.MaxFrame + 1, RosterFields.MaxRecordBytes);
        await host.Relay.RegistryPutAsync(record);

        await early.Client.Completion.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(CloseCodes.Restarting, (int?)early.Client.CloseStatus);
        Assert.Equal(RegistryStreamProtocol.UpdateNeeded, early.Client.CloseReason);
        Assert.Null(early.Client.RegistrySnapshot);
        Assert.NotNull(early.Client.RegistryStreamError);

        // The replacement stays connected, explicitly unavailable, even if asked to subscribe again.
        await using var late = await LegacyReader.ConnectAsync(relay, token);
        Assert.DoesNotContain(RegistryStreamProtocol.RelayCapability, late.Capabilities);
        late.Client.StartRegistryStream();
        await late.SendAsync(new { t = "registry-subscribe" });
        await using var small = await relay.ConnectAsync(token, "small", "host");
        await small.Relay.RegistryPutAsync(SmallRecord(small.Id, 2));
        await host.Relay.RegistryPutAsync(OversizeRecord(host.Id, 3));
        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => late.Client.RegistryGetAsync());
        Assert.Equal("refused: " + RegistryStreamProtocol.UpdateNeeded, refused.Message);
        Assert.Null(late.Client.RegistrySnapshot);
        Assert.Equal("unsupported", late.Client.RegistryStreamError);
        Assert.False(late.Client.Completion.IsCompleted);

        // A reader that advertises the 128 KiB frame reads the whole record.
        await using var reader = await relay.ConnectAsync(token, "reader", "app");
        Assert.Contains(RegistryStreamProtocol.RelayCapability, reader.Relay.Capabilities);
        var machines = await reader.Relay.RegistryGetAsync();
        Assert.Equal(64, machines.Single(m => m.GetProperty("machine").GetString() == host.Id).GetProperty("record").GetProperty("sessions").GetArrayLength());
        await host.Relay.RegistryPutAsync(SmallRecord(host.Id, 4));
        var recovered = await late.Client.RegistryGetAsync();
        Assert.Equal(2, recovered.Single(m => m.GetProperty("machine").GetString() == small.Id).GetProperty("record").GetProperty("seq").GetInt32());
        Assert.False(late.Client.Completion.IsCompleted);
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(1, false)]
    [InlineData(RosterFields.FrameReserve + 1, false)]
    public async Task Legacy_stream_offers_measure_accepted_escaped_labels_at_the_encoded_boundary(int extra, bool offered)
    {
        await using var relay = await TestRelay.StartAsync();
        var token = relay.TokenFor(1, "octo");
        await using var host = await relay.ConnectAsync(token, "publisher", "host");
        var json = EscapedLabelRecord(host.Id, Wire.MaxFrame - RosterFields.FrameReserve + extra, out var label);
        var accepted = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        host.Relay.Unhandled += f => accepted.TrySetResult(f);
        await host.Relay.SendRawAsync(Encoding.UTF8.GetBytes("{\"t\":\"registry-put\",\"id\":1,\"record\":" + json + "}"), WebSocketMessageType.Text);
        Assert.Equal(JsonValueKind.Null, (await accepted.Task.WaitAsync(TimeSpan.FromSeconds(10))).GetProperty("error").ValueKind);
        await using var reader = await LegacyReader.ConnectAsync(relay, token);
        Assert.Equal(offered, reader.Capabilities.Contains(RegistryStreamProtocol.RelayCapability));
        reader.Client.StartRegistryStream();
        if (offered) { await Wait.UntilAsync(() => reader.Client.RegistrySnapshot is not null, "encoded boundary baseline"); }
        else { Assert.Equal("unsupported", reader.Client.RegistryStreamError); }
        if (extra > RosterFields.FrameReserve)
        {
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => reader.Client.RegistryGetAsync());
            Assert.Equal("refused: " + RegistryStreamProtocol.UpdateNeeded, error.Message);
        }
        else
        {
            var frames = await reader.Client.RegistryGetAsync();
            Assert.Equal(label + "0", Assert.Single(frames).GetProperty("record").GetProperty("launch").GetProperty("workspaces")[0].GetProperty("label").GetString());
        }
        Assert.False(reader.Client.Completion.IsCompleted);
    }

    [Fact]
    public async Task A_subscription_that_no_longer_fits_after_ready_invalidates_the_legacy_reader()
    {
        await using var relay = await TestRelay.StartAsync();
        var token = relay.TokenFor(1, "octo");
        await using var host = await relay.ConnectAsync(token, "publisher", "host");
        await using var reader = await LegacyReader.ConnectAsync(relay, token);
        Assert.Contains(RegistryStreamProtocol.RelayCapability, reader.Capabilities);
        var json = EscapedLabelRecord(host.Id, Wire.MaxFrame + 1, out _);
        var accepted = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        host.Relay.Unhandled += f => accepted.TrySetResult(f);
        await host.Relay.SendRawAsync(Encoding.UTF8.GetBytes("{\"t\":\"registry-put\",\"id\":9,\"record\":" + json + "}"), WebSocketMessageType.Text);
        Assert.Equal(JsonValueKind.Null, (await accepted.Task.WaitAsync(TimeSpan.FromSeconds(10))).GetProperty("error").ValueKind);
        reader.Client.StartRegistryStream();
        await reader.Client.Completion.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(RegistryStreamProtocol.UpdateNeeded, reader.Client.CloseReason);
        Assert.Null(reader.Client.RegistrySnapshot);
        Assert.NotNull(reader.Client.RegistryStreamError);
    }

    // #6394 dual view: a reader without registry.pages reads and streams a paged machine as its signed legacy companion,
    // bounded by the legacy record, rather than being refused update-needed for the whole account.
    [Fact]
    public async Task A_reader_without_page_sets_reads_and_streams_a_paged_machine_as_its_legacy_companion()
    {
        await using var relay = await TestRelay.StartAsync();
        var token = relay.TokenFor(1, "octo");
        await using var host = await relay.ConnectAsync(token, "publisher", "host");
        await using var other = await relay.ConnectAsync(token, "other", "host");
        await other.Relay.RegistryPutAsync(SmallRecord(other.Id));
        JsonElement Record(int seq, int? page, int rows) => JsonSerializer.SerializeToElement(new Dictionary<string, object?>
        {
            ["v"] = 1, ["machine"] = host.Id, ["epoch"] = "0123456789abcdef", ["seq"] = seq, ["at"] = $"2026-12-02T20:00:0{seq}Z",
            ["truncated"] = page is null, ["total"] = page is null ? 3 : null, ["page"] = page, ["pages"] = page is null ? null : 2,
            ["sessions"] = Enumerable.Range((page ?? 0) * 2, rows).Select(i => new { id = i.ToString("x16"), node = "agent_bridge_" + i.ToString("x16"), state = "idle", since = "2026-12-02T20:00:00Z" }),
        }.Where(p => p.Value is not null).ToDictionary());
        async Task Publish(int seq)
        {
            await host.Relay.RegistryPutAsync(Record(seq, 0, 2));
            await host.Relay.RegistryPutAsync(Record(seq, null, 1));
            await host.Relay.RegistryPutAsync(Record(seq, 1, 1));
        }
        await Publish(1);
        await using var reader = await LegacyReader.ConnectAsync(relay, token);
        Assert.Contains(RegistryStreamProtocol.RelayCapability, reader.Capabilities);
        var frames = await reader.Client.RegistryGetAsync();
        Assert.Equal(2, frames.Count);
        var companion = Assert.Single(frames, f => f.GetProperty("machine").GetString() == host.Id).GetProperty("record");
        Assert.Equal(Record(1, null, 1).GetRawText(), companion.GetRawText());
        reader.Client.StartRegistryStream();
        await Wait.UntilAsync(() => reader.Client.RegistrySnapshot is not null, "legacy baseline with a paged machine");
        await Publish(2);
        await Wait.UntilAsync(() => reader.Client.RegistrySnapshot?.Frames.SingleOrDefault(f => f.GetProperty("machine").GetString() == host.Id)
            is { ValueKind: JsonValueKind.Object } f && f.GetProperty("record").GetProperty("seq").GetInt32() == 2, "companion streamed");
        var streamed = reader.Client.RegistrySnapshot!.Frames.Single(f => f.GetProperty("machine").GetString() == host.Id).GetProperty("record");
        Assert.Equal(Record(2, null, 1).GetRawText(), streamed.GetRawText());
        Assert.Null(reader.Client.RegistryStreamError);
        Assert.False(reader.Client.Completion.IsCompleted);
    }

    // #8996 N2: a companion carrying metadata reaches a reader that advertised no groups as its signed base, read and streamed.
    [Fact]
    public async Task A_legacy_reader_gets_a_metadata_companion_as_its_signed_base()
    {
        await using var relay = await TestRelay.StartAsync();
        var token = relay.TokenFor(1, "octo");
        await using var host = await relay.ConnectAsync(token, "publisher", "host");
        JsonObject Companion(int seq)
        {
            var record = RegistryMetadataProjectionTests.Signed(host.Id, seq);
            record["sessions"] = new JsonArray(record["sessions"]![0]!.DeepClone());
            record["epoch"] = "0123456789abcdef";
            record["at"] = "2026-12-01T20:00:00Z";
            record["truncated"] = true;
            record["total"] = 3;
            return record;
        }
        JsonElement Page(int seq, int page) => JsonSerializer.SerializeToElement(new Dictionary<string, object?>
        {
            ["v"] = 1, ["machine"] = host.Id, ["epoch"] = "0123456789abcdef", ["seq"] = seq, ["at"] = "2026-12-01T20:00:00Z", ["truncated"] = false,
            ["page"] = page, ["pages"] = 2, ["sessions"] = new[] { new { id = $"{page + 5}123456789abcdef", node = $"agent_bridge_{page + 5}123456789abcdef", state = "idle", since = "2026-12-01T20:00:00Z" } },
        });
        async Task Publish(int seq)
        {
            await host.Relay.RegistryPutAsync(Page(seq, 0));
            await host.Relay.RegistryPutAsync(JsonSerializer.SerializeToElement(Companion(seq)));
            await host.Relay.RegistryPutAsync(Page(seq, 1));
        }
        await Publish(1);
        await using var reader = await LegacyReader.ConnectAsync(relay, token);
        RegistryMetadataProjectionTests.Base(Companion(1), Assert.Single(await reader.Client.RegistryGetAsync()).GetProperty("record"));
        reader.Client.StartRegistryStream();
        await Wait.UntilAsync(() => reader.Client.RegistrySnapshot is not null, "legacy baseline");
        await Publish(2);
        await Wait.UntilAsync(() => reader.Client.RegistrySnapshot?.Frames.SingleOrDefault(f => f.GetProperty("machine").GetString() == host.Id)
            is { ValueKind: JsonValueKind.Object } f && f.TryGetProperty("record", out var rec) && rec.ValueKind == JsonValueKind.Object && rec.GetProperty("seq").GetInt32() == 2, "companion streamed");
        RegistryMetadataProjectionTests.Base(Companion(2), reader.Client.RegistrySnapshot!.Frames.Single().GetProperty("record"));
        Assert.Null(reader.Client.RegistryStreamError);
        Assert.False(reader.Client.Completion.IsCompleted);
    }

    static JsonElement SmallRecord(string machine, int seq = 1) => JsonSerializer.SerializeToElement(
        new { v = 1, machine, epoch = "0123456789abcdef", seq, at = "2026-12-02T20:00:00Z", truncated = false, sessions = Array.Empty<object>() });

    static string EscapedLabelRecord(string machine, int target, out string label)
    {
        var record = JsonNode.Parse(OversizeRecord(machine).GetRawText())!.AsObject();
        var workspaceLabel = string.Concat(Enumerable.Repeat("\U0001f600", 58));
        label = workspaceLabel;
        record["launch"] = JsonSerializer.SerializeToNode(new
        {
            v = 1, launchRequest = true, agents = Array.Empty<object>(),
            workspaces = Enumerable.Range(0, 8).Select(i => new { label = workspaceLabel + i, isolate = true }),
        });
        var sessions = record["sessions"]!.AsArray();
        while (sessions.Count > 1)
        {
            var last = sessions[^1]!;
            sessions.RemoveAt(sessions.Count - 1);
            if (ProtocolJson.ByteCount(record) < target) { sessions.Add(last); break; }
        }
        var excess = ProtocolJson.ByteCount(record) - target;
        foreach (var session in sessions)
        {
            var shrink = Math.Min(excess, 128);
            session!["owner"]!["principal"] = new string('"', 128 - shrink) + new string('a', shrink);
            excess -= shrink;
            if (excess == 0) { break; }
        }
        Assert.Equal(target, ProtocolJson.ByteCount(record));
        var json = JsonSerializer.Serialize(record, ProtocolJson.Options).Replace("\\uD83D\\uDE00", "\U0001f600", StringComparison.Ordinal);
        Assert.InRange(Encoding.UTF8.GetByteCount(json), 1, Wire.MaxFrame - RosterFields.FrameReserve);
        return json;
    }

    // A valid 64-row record over the legacy frame. Backslashes and quotes keep their two-byte escapes
    // when the relay writes the record into a frame.
    static JsonElement OversizeRecord(string machine, int seq = 2)
    {
        const string At = "2026-12-02T20:00:00Z";
        const string Seen = "2026-12-02T20:00:00.1234567Z";
        var hash = new string('a', 64);
        var sessions = Enumerable.Range(0, 64).Select(i =>
        {
            var id = i.ToString("x16", System.Globalization.CultureInfo.InvariantCulture);
            return new Dictionary<string, object>
            {
                ["id"] = id, ["node"] = "agent_bridge_" + id, ["name"] = new string('\\', RosterFields.MaxNameLength), ["state"] = "working", ["since"] = At,
                ["stale"] = false, ["attention"] = new { kind = "permission" }, ["openAsks"] = int.MaxValue, ["unsentLength"] = int.MaxValue,
                ["unsentHash"] = hash, ["observedAt"] = Seen, ["lastReplyAt"] = Seen,
                ["provenance"] = new { source = "relay-supplied", sendMarker = false, unsentHash = hash }, ["senderVerified"] = "unknown",
                ["owner"] = new { state = "known", principal = new string('"', 128) }, ["pr"] = new { state = "known", number = int.MaxValue },
                ["finished"] = new { state = "known", value = false },
            };
        });
        return JsonSerializer.SerializeToElement(new { v = 1, machine, epoch = "0123456789abcdef", seq, at = At, truncated = false, sessions },
            new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
    }

    // Speaks the hello an older reader sends: no registry frame advert.
    sealed class LegacyReader : IAsyncDisposable
    {
        readonly ClientWebSocket ws = new();
        public IReadOnlySet<string> Capabilities { get; private set; } = new HashSet<string>();
        public RelayClient Client { get; private set; } = null!;

        public static async Task<LegacyReader> ConnectAsync(TestRelay relay, string token)
        {
            var reader = new LegacyReader();
            using var key = P256KeyPair.Generate();
            await reader.ws.ConnectAsync(RelayClient.SocketUri(relay.Url), default);
            await reader.SendAsync(new { t = "hello", token, pub = Wire.Hex(key.Public), name = "legacy", kind = "app" });
            var c = await reader.NextAsync("challenge");
            var mac = Wire.ProofMac(key.Dh(Wire.Unhex(c.GetProperty("eph").GetString()!)), Wire.Unhex(c.GetProperty("nonce").GetString()!), c.GetProperty("account").GetString()!);
            await reader.SendAsync(new { t = "proof", mac = Wire.Hex(mac) });
            reader.Capabilities = RelayClient.ReadCapabilities(await reader.NextAsync("ready"));
            // Only hello is legacy-specific; use the deployed receive loop and registry cache.
            const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
            reader.Client = Assert.IsType<RelayClient>(Activator.CreateInstance(typeof(RelayClient), Private, null,
                [reader.ws, Wire.DeviceId(key.Public), relay.Url], null));
            typeof(RelayClient).GetProperty(nameof(RelayClient.Capabilities))!.SetValue(reader.Client, reader.Capabilities);
            typeof(RelayClient).GetField("loop", Private)!.SetValue(reader.Client,
                typeof(RelayClient).GetMethod("RunAsync", Private)!.Invoke(reader.Client, null));
            return reader;
        }

        public Task SendAsync(object message) => ws.SendAsync(JsonSerializer.SerializeToUtf8Bytes(message), WebSocketMessageType.Text, true, default);

        // The next frame of this type, within the legacy frame bound: a larger one fails the read.
        public async Task<JsonElement> NextAsync(string type)
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            while (true)
            {
                var frame = await Wire.ReceiveAsync(ws, Wire.MaxFrame, cts.Token) ?? throw new InvalidOperationException("closed");
                if (frame.Type != WebSocketMessageType.Text) { continue; }
                var j = JsonSerializer.Deserialize<JsonElement>(frame.Data);
                if (j.TryGetProperty("t", out var t) && t.GetString() == type) { return j; }
            }
        }

        public ValueTask DisposeAsync() => Client.DisposeAsync();
    }
}