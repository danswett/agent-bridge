using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using AgentBridge.Relay;
using Xunit;

namespace AgentBridge.Transport.Tests;

public sealed class RegistryNegotiationTests
{
    [Theory]
    [InlineData("{}", 65561)]
    [InlineData("""{"registry":{"maxFrameBytes":"131072"}}""", 65561)]
    [InlineData("""{"registry":{"maxFrameBytes":1024}}""", 65561)]
    [InlineData("""{"registry":{"maxFrameBytes":100000}}""", 100000)]
    [InlineData("""{"registry":{"maxFrameBytes":2147483647}}""", 131072)]
    public void A_reader_that_does_not_advertise_keeps_the_legacy_frame(string hello, int max) =>
        Assert.Equal(max, RosterFields.ReaderFrameMax(JsonSerializer.Deserialize<JsonElement>(hello)));

    // #8996 N3: a host lists its metadata groups in every hello. A relay from before N2 reads hello.registry only by named
    // member, so the list changes nothing it reads; this test compiles and passes unchanged against that relay.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_metadata_group_list_leaves_every_older_hello_reading_unchanged(bool shards)
    {
        JsonElement Hello(bool metadata) => JsonSerializer.SerializeToElement(new Dictionary<string, object>
        {
            ["t"] = "hello", ["kind"] = "host", ["start"] = "boot", ["releaseHint"] = true,
            ["registry"] = new Dictionary<string, object> { ["maxFrameBytes"] = 131072, ["stale"] = true, ["pages"] = true, ["shards"] = shards }
                .Concat(metadata ? [KeyValuePair.Create("metadata", (object)new[] { "displayRole", "name", "lifecycle", "launch", "assignment", "queue", "usage", "machine" })] : [])
                .ToDictionary(),
        });
        static object Read(JsonElement h) => (RosterFields.ReaderFrameMax(h), RosterFields.ReaderHandlesStale(h), RosterFields.ReaderHandlesPages(h),
            RosterFields.ReaderHandlesShards(h), AgentBridge.Protocol.ReleaseHints.IsCapable(h));
        Assert.Equal((131072, true, true, shards, true), Read(Hello(metadata: true)));
        Assert.Equal(Read(Hello(metadata: false)), Read(Hello(metadata: true)));
    }

    [Theory]
    [InlineData(0, null)]
    [InlineData(1, "too-large")]
    public void A_whole_96_KiB_record_is_accepted_but_one_byte_more_is_refused(int extra, string? error)
    {
        var json = """{"v":1,"machine":"m","epoch":"0123456789abcdef","seq":1,"at":"2026-12-02T20:00:00Z","truncated":false,"sessions":[]}""";
        json = json.Insert(1, new string(' ', 98304 + extra - Encoding.UTF8.GetByteCount(json)));
        Assert.Equal(error, new SessionRegistry(TimeProvider.System).Put("a", "m", JsonSerializer.Deserialize<JsonElement>(json)));
    }

    [Theory]
    [InlineData("registry-put", 131072, false, false)]
    [InlineData("registry-put", 131073, false, true)]
    [InlineData("registry-get", 70000, false, true)]
    [InlineData("registry-put", 70000, true, true)]
    [InlineData("registry-put\",\"t\":\"push", 70000, false, true)]
    public async Task Only_registry_puts_receive_the_128_KiB_ingress_budget(string type, int size, bool binary, bool refused)
    {
        await using var relay = await TestRelay.StartAsync();
        await using var host = await relay.ConnectAsync(relay.TokenFor(1, "octo"), "publisher", "host");
        Assert.Equal(98304, host.Relay.RegistryRecordMaxBytes);
        var result = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        host.Relay.Unhandled += f => result.TrySetResult(f);
        var json = $$$"""{"t":"{{{type}}}","id":1,"record":{"v":1,"machine":"{{{host.Id}}}","epoch":"0123456789abcdef","seq":1,"at":"2026-12-02T20:00:00Z","truncated":false,"sessions":[]}}""";
        await host.Relay.SendRawAsync(Encoding.UTF8.GetBytes(json.PadRight(size)), binary ? WebSocketMessageType.Binary : WebSocketMessageType.Text);
        if (refused)
        {
            await host.Relay.Completion.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(CloseCodes.TooLarge, (int?)host.Relay.CloseStatus);
        }
        else { Assert.Equal(JsonValueKind.Null, (await result.Task.WaitAsync(TimeSpan.FromSeconds(10))).GetProperty("error").ValueKind); }
    }
}
