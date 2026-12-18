using System.Text.Json;
using AgentBridge.App.Core;
using AgentBridge.Host.Core;
using AgentBridge.Local;
using AgentBridge.Protocol;
using Xunit;

// Why the host refused to stop (HostStatus.StopRefused): the words, and what an app and a host of different releases make of it.
public sealed partial class HostManagerTests
{
    const string TurnSession = "8a9ba650-0000-4000-8000-000000000001";

    [Theory]
    [InlineData(StopRefusalKind.HeadlessTurn, TurnSession, "Harbor", "headless session Harbor (8a9ba650) is in a turn", "Waiting for Harbor to finish its turn before updating")]
    [InlineData(StopRefusalKind.HeadlessTurn, TurnSession, null, "headless session 8a9ba650 is in a turn", "Waiting for session 8a9ba650 to finish its turn before updating")]
    [InlineData(StopRefusalKind.HeadlessTurn, null, null, "headless session (not named) is in a turn", "Waiting for session (not named) to finish its turn before updating")]
    [InlineData(StopRefusalKind.Delivery, null, null, "a delivery or typing is still in progress", "Waiting for a delivery or typing to finish before updating")]
    [InlineData(StopRefusalKind.WorkerUncertain, null, null, "a typing worker that failed may still be sending keys, and its end cannot be confirmed",
        "Waiting until a typing worker that failed is confirmed gone before updating")]
    [InlineData(StopRefusalKind.KeepersNotSuspended, null, null, "headless keepers could not be suspended", "Waiting for this machine's headless sessions to pause before updating")]
    [InlineData(StopRefusalKind.StopUnderWay, null, null, "another stop of the host is already under way", "Waiting for another stop of the host to finish before updating")]
    [InlineData(StopRefusalKind.Other, null, null, "the host is busy", "Waiting for the host to be ready before updating")]
    public void A_refusal_says_what_was_busy_for_the_log_and_for_the_person(StopRefusalKind kind, string? session, string? name, string log, string person)
    {
        var why = new StopRefusal(kind, Make.T0, session, name);
        Assert.Equal((log, person), (why.Says(), why.Waiting()));
    }

    // A newer host with an older app: the status carries a field (and here a kind) the app does not know. An older host with a
    // newer app: the field is absent. Neither fails the read; an unknown kind is a wait the app words generally.
    [Fact]
    public void A_status_from_a_newer_or_an_older_host_still_reads()
    {
        var status = JsonSerializer.SerializeToNode(FakeHost.StatusOf(), ProtocolJson.Options)!.AsObject();
        Assert.Null(status.Deserialize<HostStatus>(ProtocolJson.Options)!.StopRefused);

        status["stopRefused"] = Node("""{ "kind": "pendingUpdate", "at": "2026-12-18T10:00:00+00:00", "session": "s", "until": "later" }""");
        status["aFieldFromTheFuture"] = Node("""{ "x": 1 }""");
        var read = status.Deserialize<HostStatus>(ProtocolJson.Options)!.StopRefused!;
        Assert.Equal((StopRefusalKind.Other, "s"), (read.Kind, read.Session));
        Assert.Equal("Waiting for the host to be ready before updating", read.Waiting());

        static System.Text.Json.Nodes.JsonNode Node(string json) => System.Text.Json.Nodes.JsonNode.Parse(json)!;
    }

    // Review of #8389: the 1 s bound began only once the request was sent. Deaf: a channel that never sends or answers, whatever it is given.
    [Fact]
    public async Task The_reason_is_given_up_at_its_bound_though_the_host_never_takes_the_request() =>
        Assert.Null(await HostManager.StopRefusedAsync(new Deaf(), "r", TimeSpan.FromMilliseconds(300), CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10)));

    sealed class Deaf : AgentBridge.Transport.IClientChannel
    {
        public string PeerId => "deaf"; public string PeerName => "deaf"; public string PeerKind => "local"; public bool IsOpen => true; public Task Closed => Task.Delay(Timeout.Infinite); public Exception? CloseReason => null;
        public System.Threading.Channels.ChannelReader<AgentBridge.Transport.ChannelEvent> Events { get; } = System.Threading.Channels.Channel.CreateUnbounded<AgentBridge.Transport.ChannelEvent>().Reader;
        public Task<long> SendEventAsync(string name, object? data = null, CancellationToken ct = default) => Task.FromResult(0L); public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        public Task<JsonElement> RequestAsync(string op, object? data = null, TimeSpan? timeout = null, CancellationToken ct = default, Action<JsonElement>? progress = null) => new TaskCompletionSource<JsonElement>().Task;
        public Task<(JsonElement Response, long EventsBefore)> RequestOrderedAsync(string op, object? data = null, TimeSpan? timeout = null, CancellationToken ct = default, Action<JsonElement>? progress = null) => new TaskCompletionSource<(JsonElement, long)>().Task;
    }

    // The refusal's own words are what every app matches to keep its install (#6493), so they stay; what was busy is read after
    // them, on the same pipe, and a host that does not say, or a status that cannot be read then, leaves the refusal as it was.
    [Theory]
    [InlineData("says")]
    [InlineData("silent")]
    [InlineData("unreadable")]
    // Review of #8389: another caller's reason is not this stop's; a slow status must not hold up the marker's clean-up.
    [InlineData("anothers")]
    [InlineData("slow")]
    public async Task A_stop_refused_as_busy_keeps_its_words_and_carries_what_the_host_said_was_busy(string hostStatus)
    {
        var turn = new StopRefusal(StopRefusalKind.HeadlessTurn, Make.T0, TurnSession, "Harbor");
        var refused = false;
        host.On(HostOps.Status, _ =>
        {
            if (refused && hostStatus == "slow") { Thread.Sleep(TimeSpan.FromSeconds(4)); }
            return refused && hostStatus == "unreadable" ? throw new InvalidOperationException("the status cannot be read now") : host.Status;
        });
        host.On(HostOps.Stop, asked =>
        {
            refused = true;
            if (hostStatus != "silent") { host.Status = host.Status with { StopRefused = turn with { Request = hostStatus == "anothers" ? "someone-else" : asked.GetProperty("request").GetString() } }; }
            throw new InvalidOperationException(HostStopRequest.DeliveryBusy);
        });
        host.Start();

        var began = System.Diagnostics.Stopwatch.StartNew();
        var thrown = await Assert.ThrowsAsync<HostRefusedException>(() => manager.StopAsync());
        Assert.True(hostStatus != "slow" || began.Elapsed < TimeSpan.FromSeconds(3), $"the refusal waited {began.Elapsed.TotalSeconds:0.0} s on the reason");

        Assert.Equal(HostStopRequest.DeliveryBusy, thrown.Message);
        // Released apps compare the refusal with exactly this.
        Assert.Equal("a delivery or typing is still in progress; the host was not stopped, try again later", HostStopRequest.DeliveryBusy);
        Assert.Equal(hostStatus == "says" ? turn : null, thrown.Stop is { } said ? said with { Request = null } : null);
        Assert.Single(host.Sent(HostOps.Stop));
        Assert.False(File.Exists(Path.Combine(manager.Layout.ProfileFolder, HostLauncherContract.StopMarker)));
    }
}
