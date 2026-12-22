using System.Security.Cryptography;
using System.Text.Json;
using AgentBridge.AgentEnvelope;
using AgentBridge.Host;
using AgentBridge.Host.Delivery.Staging;
using AgentBridge.Host.Lite;
using AgentBridge.Protocol;
using AgentBridge.Transport;
using Xunit;

// Agent attachments, slice S2 (Chief m60): files an agent sends to another machine are sealed into the relay's blob store for that host,
// which fetches them into its own attachment store under the sender's principal before the message naming them is signed.
public partial class AgentLiteSenderTests
{
    // Plays the relay's blob store from both ends: what the sender seals, and what the target's store fetches.
    sealed class BlobRelay : ILiteBlobs, IBlobSource
    {
        public long MaxBytes { get; set; } = AttachmentLimits.BlobBytes;
        public readonly Dictionary<string, byte[]> Sealed = [];
        public readonly List<string> Forgotten = [];
        public Exception? FetchFails;
        public Func<byte[], bool> Fails = _ => true;
        public readonly List<string> Order = [];
        public int Puts;
        public int StallAt = -1;
        public TaskCompletionSource? ForgetGate;

        public async Task<BlobRef> PutAsync(string to, string path, string sha256, CancellationToken ct)
        {
            Assert.Equal(Other, to);
            if (Puts == StallAt) { await Task.Delay(Timeout.Infinite, ct); }
            var bytes = await File.ReadAllBytesAsync(path, ct);
            if (Attachments.Base64Url(SHA256.HashData(bytes)) != sha256) { throw new ArgumentException("changed"); }
            var id = Guid.NewGuid().ToString("N");
            lock (Sealed) { Sealed[id] = bytes; Order.Add(id); Puts++; }
            return new BlobRef { Id = id, Key = Attachments.Base64Url(RandomNumberGenerator.GetBytes(32)) };
        }

        public Task ForgetAsync(BlobRef blob) { lock (Forgotten) { Forgotten.Add(blob.Id); } return ForgetGate?.Task ?? Task.CompletedTask; }

        public async Task FetchAsync(BlobRef blob, long size, Stream output, Action<long> progress, CancellationToken cancellationToken)
        {
            byte[] bytes;
            lock (Sealed) { bytes = Sealed[blob.Id]; }
            // As the relay: a forgotten blob is deleted, whoever asked.
            lock (Forgotten) { if (Forgotten.Contains(blob.Id)) { throw new HttpRequestException("no such blob"); } }
            if (FetchFails is { } e && Fails(bytes)) { throw e; }
            await output.WriteAsync(bytes, cancellationToken);
            progress(bytes.Length);
        }
    }

    // The target host: its own attachment store fetching from the relay, and Op served over a channel from this (sending) host.
    sealed class Target : IFleetLaunchLink, IDisposable
    {
        public readonly string Folder = Directory.CreateTempSubdirectory("ab-att2-").FullName;
        public readonly AttachmentStore Store;
        public readonly Mode Mode = new();
        public LiteChannel Channel = new(AgentLiteSenderTests.Self, "host", OwnStatic, Other, AgentLiteSenderTests.Account, true);
        public Func<JsonElement, JsonElement>? Answer;
        public int Asked;
        // The file ids of the first ask.
        public List<string> FirstIds = [];
        public Target(BlobRelay relay) => Store = new(new AttachmentOptions { StagingRoot = Path.Combine(Folder, "staging") }, sweep: false, blobs: relay);
        public string Self => AgentLiteSenderTests.Self;
        public string Account => AgentLiteSenderTests.Account;
        public IReadOnlyList<PresenceEntry> Presence => [];
        public Task<JsonElement> RequestAsync(string peerId, string account, string op, JsonElement request, CancellationToken ct)
        {
            Assert.Equal((Other, LiteAttachments.Op), (peerId, op));
            if (Asked++ == 0 && request.TryGetProperty("files", out var sent)) { FirstIds = [.. sent.EnumerateArray().Select(f => f.GetProperty("id").GetString()!)]; }
            return Task.FromResult(Answer?.Invoke(request) ?? JsonSerializer.SerializeToElement(new LiteAttachments.Receiver(Mode, () => Store).Serve(Channel, request)));
        }
        public void Dispose() { Store.Dispose(); try { Directory.Delete(Folder, true); } catch (IOException) { } }
    }

    static AgentLiteSender Remote(Rig r, BlobRelay relay, Target target, TimeSpan? stageFor = null, TimeSpan? forgetFor = null) =>
        new(r.Mode, r.Link, _ => r.Live, () => { r.Signed++; return r.Signer; }, OwnStatic, null, TimeSpan.FromMilliseconds(200), TimeSpan.FromMilliseconds(20))
        { Blobs = relay, Requests = target, StagePoll = TimeSpan.FromMilliseconds(10), StageFor = stageFor ?? TimeSpan.FromMinutes(20), ForgetFor = forgetFor ?? TimeSpan.FromMinutes(1) };

    // The message reaches the target's receiver, judged on a channel from this host.
    static void ReceivingThere(Rig r, ILiteDeliver deliver)
    {
        var receiver = new LiteReceiver(new Mode(), deliver);
        var channel = new LiteChannel(Self, "host", OwnStatic, Other, Account, true);
        r.Link.Reply = (req, ct) => receiver.ReceiveAsync(channel, JsonSerializer.SerializeToElement(req), ct);
    }

    static bool HeldThere(Target target, IEnumerable<LiteFile> sent, string peer)
    {
        var (claim, _) = target.Store.Claim(peer, [.. sent.Select(f => new AttachmentRef { Id = f.Id })]);
        if (claim is null) { return false; }
        target.Store.Release(claim);
        return true;
    }

    [Fact]
    public async Task Files_to_another_machine_are_fetched_there_under_the_senders_principal_before_the_message_names_them()
    {
        using var r = new Rig();
        using var files = new Files();
        var relay = new BlobRelay();
        using var target = new Target(relay);
        var deliver = new FileDeliver(new LiteDelivery(true, null));
        ReceivingThere(r, deliver);
        var bytes = new byte[AttachmentLimits.Chunk * 3 + 1];
        new Random(5).NextBytes(bytes);

        var result = await Remote(r, relay, target).SendAsync(Caller, new LiteSendInput(Other, "agent-b2", "see this") { Files = [files.Put("log.txt", bytes), files.Put("b.png", [9])] }, default);

        Assert.True(result.Kind == LiteKind.Delivered, result.Code);
        Assert.Equal(["log.txt", "b.png"], deliver.Files!.Select(f => f.Name));
        Assert.Equal(deliver.Files, result.Files);
        Assert.Equal(2, relay.Puts);
        Assert.True(target.Asked >= 1);
        Assert.True(HeldThere(target, deliver.Files!, LiteAttachments.Peer(Self, Caller.Session)));
        Assert.False(HeldThere(target, deliver.Files!, LiteAttachments.Peer(Self, "another-session")));
        Assert.Equal(1, r.Link.Opened);
    }

    [Fact]
    public async Task A_fetch_that_fails_there_sends_nothing_and_forgets_the_sealed_blobs()
    {
        using var r = new Rig();
        using var files = new Files();
        var relay = new BlobRelay { FetchFails = new InvalidDataException("not what was sealed") };
        using var target = new Target(relay);

        var result = await Remote(r, relay, target).SendAsync(Caller, new LiteSendInput(Other, "agent-b2", "hi") { Files = [files.Put("a.txt", [1, 2])] }, default);

        Assert.Equal(LiteKind.Refused, result.Kind);
        Assert.StartsWith(LiteAttachments.Failed, result.Code);
        Assert.True(result.NothingSent);
        Assert.Equal(relay.Sealed.Keys, relay.Forgotten.Distinct());
        Assert.Equal(0, r.Link.Opened);
        // #8435: the files were read before the refusal, so the audit row keeps each one's size and sha256.
        Assert.Equal([("a.txt", 2L)], result.Files!.Select(f => (f.Name, f.Size)));
        Assert.Equal(Attachments.Base64Url(SHA256.HashData(new byte[] { 1, 2 })), result.Files![0].Sha256);
    }

    [Fact]
    public async Task A_target_host_offline_before_taking_the_files_forgets_the_sealed_blobs()
    {
        using var r = new Rig();
        using var files = new Files();
        var relay = new BlobRelay();
        using var target = new Target(relay) { Answer = _ => throw new LitePeerOfflineException("gone") };

        var result = await Remote(r, relay, target).SendAsync(Caller, new LiteSendInput(Other, "agent-b2", "hi") { Files = [files.Put("a.txt", [1]), files.Put("b.txt", [2])] }, default);

        Assert.Equal(LiteKind.Undeliverable, result.Kind);
        Assert.True(result.NothingSent);
        Assert.Equal(2, relay.Sealed.Count);
        Assert.Equal(relay.Sealed.Keys.Order(), relay.Forgotten.Distinct().Order());
        Assert.Equal(["a.txt", "b.txt"], result.Files!.Select(f => f.Name));
    }

    [Fact]
    public async Task A_target_that_cannot_take_them_or_does_not_know_the_op_refuses_and_nothing_is_sent()
    {
        using var r = new Rig();
        using var files = new Files();
        var relay = new BlobRelay();
        using var target = new Target(relay);
        var path = files.Put("a.txt", [1]);

        target.Mode.On = false;
        var off = await Remote(r, relay, target).SendAsync(Caller, new LiteSendInput(Other, "agent-b2", "hi") { Files = [path] }, default);
        target.Mode.On = true;
        target.Channel = target.Channel with { InPresence = false };
        var untrusted = await Remote(r, relay, target).SendAsync(Caller, new LiteSendInput(Other, "agent-b2", "hi") { Files = [path] }, default);
        target.Channel = target.Channel with { InPresence = true };
        target.Answer = _ => throw new IOException("the peer did not answer the launch");
        var older = await Remote(r, relay, target).SendAsync(Caller, new LiteSendInput(Other, "agent-b2", "hi") { Files = [path] }, default);

        Assert.Equal((LiteKind.Refused, LiteReceiver.Off), (off.Kind, off.Code));
        Assert.Equal((LiteKind.Refused, LiteReceiver.NotSameAccount), (untrusted.Kind, untrusted.Code));
        Assert.Equal(LiteKind.Refused, older.Kind);
        Assert.StartsWith(LiteAttachments.Unsupported, older.Code);
        Assert.All(new[] { off, untrusted, older }, o => Assert.True(o.NothingSent));
        Assert.Equal(0, target.Store.Count);
        Assert.Equal(0, r.Link.Opened);
    }

    // #8433: before the target has taken the files, no blob is any use to it, however the send ends.
    [Fact]
    public async Task An_older_target_or_a_caller_giving_up_before_the_files_are_taken_forgets_the_sealed_blobs()
    {
        using var r = new Rig();
        using var files = new Files();
        var relay = new BlobRelay();
        using var target = new Target(relay) { Answer = _ => throw new IOException("the peer did not answer the launch") };
        var older = await Remote(r, relay, target).SendAsync(Caller, new LiteSendInput(Other, "agent-b2", "hi") { Files = [files.Put("a.txt", [1])] }, default);
        Assert.StartsWith(LiteAttachments.Unsupported, older.Code);
        Assert.Equal(relay.Sealed.Keys.Order(), relay.Forgotten.Distinct().Order());

        using var gaveUp = new CancellationTokenSource();
        target.Answer = _ => { gaveUp.Cancel(); throw new OperationCanceledException(gaveUp.Token); };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Remote(r, relay, target).SendAsync(Caller, new LiteSendInput(Other, "agent-b2", "hi") { Files = [files.Put("b.txt", [2])] }, gaveUp.Token));
        Assert.Equal(relay.Sealed.Keys.Order(), relay.Forgotten.Distinct().Order());
        Assert.Equal(0, r.Link.Opened);
    }

    // #8433: the host's own deadline covers sealing too, so a stalled upload ends the send (nothing sent) without the caller's timeout.
    [Fact]
    public async Task A_stalled_upload_ends_at_the_hosts_deadline_sends_nothing_and_forgets_what_was_sealed()
    {
        using var r = new Rig();
        using var files = new Files();
        var relay = new BlobRelay { StallAt = 1 };
        using var target = new Target(relay);
        var sender = Remote(r, relay, target, stageFor: TimeSpan.FromMilliseconds(300));

        var result = await sender.SendAsync(Caller, new LiteSendInput(Other, "agent-b2", "hi") { Files = [files.Put("a.txt", [1]), files.Put("b.txt", [2])] }, default)
            .WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(LiteKind.Refused, result.Kind);
        Assert.StartsWith(LiteAttachments.Failed, result.Code);
        Assert.True(result.NothingSent);
        Assert.Equal(relay.Sealed.Keys, relay.Forgotten.Distinct());
        Assert.Equal((0, 0), (target.Asked, r.Link.Opened));
    }

    // #8433: forgetting is bounded too, so slow deletes after the deadline still answer within the caller's wait.
    [Fact]
    public async Task Slow_forgets_after_the_deadline_do_not_hold_the_answer_past_the_forget_budget()
    {
        using var r = new Rig();
        using var files = new Files();
        var relay = new BlobRelay { StallAt = 2, ForgetGate = new() };
        using var target = new Target(relay);
        var sender = Remote(r, relay, target, stageFor: TimeSpan.FromMilliseconds(300), forgetFor: TimeSpan.FromMilliseconds(200));
        try
        {
            var result = await sender.SendAsync(Caller, new LiteSendInput(Other, "agent-b2", "hi") { Files = [files.Put("a.txt", [1]), files.Put("b.txt", [2]), files.Put("c.txt", [3])] }, default)
                .WaitAsync(TimeSpan.FromSeconds(10));

            Assert.Equal(LiteKind.Refused, result.Kind);
            Assert.True(result.NothingSent);
            Assert.Equal(relay.Sealed.Keys.Order(), relay.Forgotten.Distinct().Order());
        }
        finally { relay.ForgetGate.TrySetResult(); }
    }

    [Fact]
    public async Task Files_to_an_absent_machine_or_without_a_blob_store_are_refused_before_anything_is_sealed()
    {
        using var r = new Rig();
        using var files = new Files();
        var relay = new BlobRelay();
        using var target = new Target(relay);
        var path = files.Put("a.txt", [1]);

        r.Link.Present = false;
        var absent = await Remote(r, relay, target).SendAsync(Caller, new LiteSendInput(Other, "agent-b2", "hi") { Files = [path] }, default);
        r.Link.Present = true;
        relay.MaxBytes = 0;
        var noStore = await Remote(r, relay, target).SendAsync(Caller, new LiteSendInput(Other, "agent-b2", "hi") { Files = [path] }, default);

        Assert.Equal(LiteKind.Refused, absent.Kind);
        Assert.Contains(AgentLiteSender.NoSuchMachine, absent.Code);
        Assert.Equal(LiteKind.Refused, noStore.Kind);
        Assert.StartsWith(LiteAttachments.Unsupported, noStore.Code);
        Assert.Equal((0, 0, 0, 0), (relay.Puts, target.Asked, r.Link.Opened, r.Signed));
        Assert.Null(noStore.Files);
    }

    // gpt review of D2: a retry seals every file afresh and the target matches what it holds by content, not blob. One it still holds is
    // not fetched again (the fresh blob is deleted); one it lost (expired, or the host restarted) comes from the fresh blob, never from
    // the first attempt's, which the target deleted once it had fetched it.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_retry_after_one_file_failed_there_delivers_whether_the_target_still_holds_the_other(bool lost)
    {
        using var r = new Rig();
        using var files = new Files();
        var relay = new BlobRelay { FetchFails = new InvalidDataException("not what was sealed"), Fails = bytes => bytes[0] == 2 };
        using var target = new Target(relay);
        var deliver = new FileDeliver(new LiteDelivery(true, null));
        ReceivingThere(r, deliver);
        var sender = Remote(r, relay, target);
        var input = new LiteSendInput(Other, "agent-b2", "hi", Request: Guid.NewGuid().ToString("D")) { Files = [files.Put("a.txt", [1]), files.Put("b.txt", [2])] };
        var peer = LiteAttachments.Peer(Self, Caller.Session);

        var first = await sender.SendAsync(Caller, input, default);
        await UntilAsync(() => { lock (relay.Forgotten) { return relay.Forgotten.Contains(relay.Order[0]); } });
        if (lost) { target.Store.Discard(peer, target.FirstIds[0]); }
        relay.FetchFails = null;
        var again = await sender.SendAsync(Caller, input, default);

        Assert.StartsWith($"{LiteAttachments.Failed}: b.txt", first.Code);
        Assert.True(again.Kind == LiteKind.Delivered, again.Code);
        Assert.Equal(["a.txt", "b.txt"], deliver.Files!.Select(f => f.Name));
        Assert.True(HeldThere(target, deliver.Files!, peer));
        Assert.Equal(4, relay.Puts);
        // The retry's blob for a.txt: deleted by the sender when the target already had it, by the target once fetched when it had not.
        await UntilAsync(() => { lock (relay.Forgotten) { return relay.Forgotten.Contains(relay.Order[2]); } });
    }

    static async Task UntilAsync(Func<bool> done)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
        while (!done()) { Assert.True(DateTime.UtcNow < deadline, "timed out"); await Task.Delay(10); }
    }

    // A resend re-seals the text alone and the files were staged for one attempt: a message with them is never held for resend.
    [Fact]
    public async Task A_message_with_files_whose_host_goes_offline_is_not_held_for_resend()
    {
        using var r = new Rig();
        using var files = new Files();
        var relay = new BlobRelay();
        using var target = new Target(relay);
        var custody = new Custody();
        r.Link.Reply = (_, _) => throw new LitePeerOfflineException("gone");
        var sender = new AgentLiteSender(r.Mode, new CustodialLiteLink(r.Link, custody), _ => r.Live, () => r.Signer, OwnStatic, null, TimeSpan.FromMilliseconds(200), TimeSpan.FromMilliseconds(20))
        { Blobs = relay, Requests = target, StagePoll = TimeSpan.FromMilliseconds(10) };

        var result = await sender.SendAsync(Caller, new LiteSendInput(Other, "agent-b2", "hi") { Files = [files.Put("a.txt", [1])] }, default);

        Assert.NotEqual(LiteKind.Pending, result.Kind);
        Assert.Empty(custody.Held);
        Assert.Equal(1, r.Link.Opened);
    }
}
