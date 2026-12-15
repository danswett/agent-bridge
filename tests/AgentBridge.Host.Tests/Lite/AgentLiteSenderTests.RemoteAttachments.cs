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
        public TaskCompletionSource? Gate;
        public Func<byte[], bool>? PutFails;
        public int Puts, Started;

        public async Task<BlobRef> PutAsync(string to, string path, string sha256, CancellationToken ct)
        {
            Assert.Equal(Other, to);
            Interlocked.Increment(ref Started);
            if (Gate is { } gate) { await gate.Task.WaitAsync(ct); }
            var bytes = await File.ReadAllBytesAsync(path, ct);
            if (PutFails?.Invoke(bytes) == true) { throw new IOException("relay down"); }
            if (Attachments.Base64Url(SHA256.HashData(bytes)) != sha256) { throw new ArgumentException("changed"); }
            var id = Guid.NewGuid().ToString("N");
            lock (Sealed) { Sealed[id] = bytes; Puts++; }
            return new BlobRef { Id = id, Key = Attachments.Base64Url(RandomNumberGenerator.GetBytes(32)) };
        }

        public Task ForgetAsync(BlobRef blob) { lock (Forgotten) { Forgotten.Add(blob.Id); } return Task.CompletedTask; }

        public async Task FetchAsync(BlobRef blob, long size, Stream output, Action<long> progress, CancellationToken cancellationToken)
        {
            byte[] bytes;
            lock (Sealed) { bytes = Sealed[blob.Id]; }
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
        public Target(BlobRelay relay) => Store = new(new AttachmentOptions { StagingRoot = Path.Combine(Folder, "staging") }, sweep: false, blobs: relay);
        public string Self => AgentLiteSenderTests.Self;
        public string Account => AgentLiteSenderTests.Account;
        public IReadOnlyList<PresenceEntry> Presence => [];
        public Task<JsonElement> RequestAsync(string peerId, string account, string op, JsonElement request, CancellationToken ct)
        {
            Assert.Equal((Other, LiteAttachments.Op), (peerId, op));
            Asked++;
            return Task.FromResult(Answer?.Invoke(request) ?? JsonSerializer.SerializeToElement(new LiteAttachments.Receiver(Mode, () => Store).Serve(Channel, request)));
        }
        public void Dispose() { Store.Dispose(); try { Directory.Delete(Folder, true); } catch (IOException) { } }
    }

    static AgentLiteSender Remote(Rig r, BlobRelay relay, Target target) =>
        new(r.Mode, r.Link, _ => r.Live, () => { r.Signed++; return r.Signer; }, OwnStatic, null, TimeSpan.FromMilliseconds(200), TimeSpan.FromMilliseconds(20))
        { Blobs = relay, Requests = target, StagePoll = TimeSpan.FromMilliseconds(10) };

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
    }

    // gpt review: a retry after one file failed there re-seals only that one; the file the target already holds keeps its blob.
    [Fact]
    public async Task A_retry_after_one_file_failed_there_reseals_only_that_file_and_delivers()
    {
        using var r = new Rig();
        using var files = new Files();
        var relay = new BlobRelay { FetchFails = new InvalidDataException("not what was sealed"), Fails = bytes => bytes[0] == 2 };
        using var target = new Target(relay);
        ReceivingThere(r, new FileDeliver(new LiteDelivery(true, null)));
        var sender = Remote(r, relay, target);
        var input = new LiteSendInput(Other, "agent-b2", "hi", Request: Guid.NewGuid().ToString("D")) { Files = [files.Put("a.txt", [1]), files.Put("b.txt", [2])] };

        var first = await sender.SendAsync(Caller, input, default);
        relay.FetchFails = null;
        var again = await sender.SendAsync(Caller, input, default);

        Assert.StartsWith($"{LiteAttachments.Failed}: b.txt", first.Code);
        Assert.True(again.Kind == LiteKind.Delivered, again.Code);
        Assert.Equal(3, relay.Puts);
    }

    // gpt review round 2: a failed upload of one file forgets only what that attempt sealed, and a full cache still finds a retry's own
    // sealing, so the file the target holds keeps the blob it holds it by.
    [Fact]
    public async Task A_failed_upload_or_a_full_cache_never_reseals_a_file_the_target_holds()
    {
        using var r = new Rig();
        using var files = new Files();
        var relay = new BlobRelay { FetchFails = new InvalidDataException("not what was sealed"), Fails = bytes => bytes[0] == 2 };
        using var target = new Target(relay);
        ReceivingThere(r, new FileDeliver(new LiteDelivery(true, null)));
        var sender = new AgentLiteSender(r.Mode, r.Link, _ => r.Live, () => r.Signer, OwnStatic, null, TimeSpan.FromMilliseconds(200), TimeSpan.FromMilliseconds(20))
        { Blobs = relay, Requests = target, StagePoll = TimeSpan.FromMilliseconds(10), SealCap = 2 };
        var input = new LiteSendInput(Other, "agent-b2", "hi", Request: Guid.NewGuid().ToString("D")) { Files = [files.Put("a.txt", [1]), files.Put("b.txt", [2])] };

        var fetchFailed = await sender.SendAsync(Caller, input, default);
        relay.FetchFails = null;
        relay.PutFails = bytes => bytes[0] == 2;
        var putFailed = await sender.SendAsync(Caller, input, default);
        relay.PutFails = null;
        var delivered = await sender.SendAsync(Caller, input, default);
        var atCap = await sender.SendAsync(Caller, input, default);

        Assert.StartsWith($"{LiteAttachments.Failed}: b.txt", fetchFailed.Code);
        Assert.StartsWith(LiteAttachments.Failed, putFailed.Code);
        Assert.True(delivered.Kind == LiteKind.Delivered, delivered.Code);
        Assert.False(atCap.Code?.StartsWith(LiteAttachments.Failed, StringComparison.Ordinal) == true, atCap.Code);
        Assert.Equal(3, relay.Puts);
    }

    // gpt review round 3: a target that took the files and then turned off still holds them by their blobs; a retry offers the same.
    [Fact]
    public async Task A_target_that_turns_off_after_taking_the_files_finds_them_the_same_on_a_retry()
    {
        using var r = new Rig();
        using var files = new Files();
        var relay = new BlobRelay();
        using var target = new Target(relay);
        ReceivingThere(r, new FileDeliver(new LiteDelivery(true, null)));
        var sender = Remote(r, relay, target);
        var input = new LiteSendInput(Other, "agent-b2", "hi", Request: Guid.NewGuid().ToString("D")) { Files = [files.Put("a.txt", [1])] };
        target.Answer = request =>
        {
            var taken = JsonSerializer.SerializeToElement(new LiteAttachments.Receiver(target.Mode, () => target.Store).Serve(target.Channel, request));
            target.Answer = _ => JsonSerializer.SerializeToElement(new { refused = LiteReceiver.Off });
            return JsonSerializer.SerializeToElement(new { files = new[] { new { id = taken.GetProperty("files")[0].GetProperty("id").GetString(), received = 0, complete = false } } });
        };

        var off = await sender.SendAsync(Caller, input, default);
        target.Answer = null;
        var again = await sender.SendAsync(Caller, input, default);

        Assert.Equal((LiteKind.Refused, LiteReceiver.Off), (off.Kind, off.Code));
        Assert.True(again.Kind == LiteKind.Delivered, again.Code);
        Assert.Equal(1, relay.Puts);
    }

    // gpt review round 4: an attempt whose own ask is refused forgets no blob an overlapping attempt has offered and the target holds.
    [Fact]
    public async Task A_refused_attempt_forgets_no_blob_an_overlapping_attempt_offered()
    {
        using var r = new Rig();
        using var files = new Files();
        var relay = new BlobRelay();
        using var target = new Target(relay);
        ReceivingThere(r, new FileDeliver(new LiteDelivery(true, null)));
        var sender = Remote(r, relay, target);
        var input = new LiteSendInput(Other, "agent-b2", "hi", Request: Guid.NewGuid().ToString("D")) { Files = [files.Put("a.txt", [1])] };
        LiteOutcome? overlapping = null;
        target.Answer = _ =>
        {
            // The first attempt's ask: the overlapping retry runs and the target takes its files, then this ask is refused.
            target.Answer = null;
            overlapping = Task.Run(() => sender.SendAsync(Caller, input, default)).GetAwaiter().GetResult();
            return JsonSerializer.SerializeToElement(new { refused = LiteReceiver.Off });
        };

        var refused = await sender.SendAsync(Caller, input, default);
        var again = await sender.SendAsync(Caller, input, default);

        Assert.Equal(LiteReceiver.Off, refused.Code);
        Assert.True(overlapping!.Kind == LiteKind.Delivered, overlapping.Code);
        Assert.False(again.Code?.StartsWith(LiteAttachments.Failed, StringComparison.Ordinal) == true, again.Code);
        Assert.Equal(1, relay.Puts);
    }

    // gpt review: overlapping attempts of one request seal each file once and offer the target the same blob.
    [Fact]
    public async Task Overlapping_attempts_of_one_request_share_one_sealing_per_file()
    {
        using var r = new Rig();
        using var files = new Files();
        var relay = new BlobRelay { Gate = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        using var target = new Target(relay);
        ReceivingThere(r, new FileDeliver(new LiteDelivery(true, null)));
        var sender = Remote(r, relay, target);
        var input = new LiteSendInput(Other, "agent-b2", "hi", Request: Guid.NewGuid().ToString("D")) { Files = [files.Put("a.txt", [1])] };

        var one = sender.SendAsync(Caller, input, default);
        var two = sender.SendAsync(Caller, input, default);
        while (Volatile.Read(ref relay.Started) == 0) { await Task.Delay(5); }
        await Task.Delay(200);
        relay.Gate.SetResult();
        var results = await Task.WhenAll(one, two);

        Assert.Equal(1, relay.Puts);
        Assert.All(results, o => Assert.False(o.Code?.StartsWith(LiteAttachments.Failed, StringComparison.Ordinal) == true, o.Code));
    }

    // gpt review round 6: with every cached sealing held by an attempt, another file is refused unsealed, never sealed uncached (a blob no
    // retry could offer again); once that attempt stops, it goes.
    [Fact]
    public async Task A_cache_full_of_held_sealings_refuses_another_file_until_one_is_free()
    {
        using var r = new Rig();
        using var files = new Files();
        var relay = new BlobRelay { Gate = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        using var target = new Target(relay);
        ReceivingThere(r, new FileDeliver(new LiteDelivery(true, null)));
        var sender = new AgentLiteSender(r.Mode, r.Link, _ => r.Live, () => r.Signer, OwnStatic, null, TimeSpan.FromMilliseconds(200), TimeSpan.FromMilliseconds(20))
        { Blobs = relay, Requests = target, StagePoll = TimeSpan.FromMilliseconds(10), SealCap = 1 };
        var first = new LiteSendInput(Other, "agent-b2", "hi", Request: Guid.NewGuid().ToString("D")) { Files = [files.Put("a.txt", [1])] };
        var second = new LiteSendInput(Other, "agent-b2", "hi", Request: Guid.NewGuid().ToString("D")) { Files = [files.Put("b.txt", [2])] };

        var one = sender.SendAsync(Caller, first, default);
        while (Volatile.Read(ref relay.Started) == 0) { await Task.Delay(5); }
        var full = await sender.SendAsync(Caller, second, default);
        relay.Gate.SetResult();
        var delivered = await one;
        var later = await sender.SendAsync(Caller, second, default);

        Assert.StartsWith($"{LiteAttachments.Failed}: this host is sending 1 attachments already", full.Code);
        Assert.True(delivered.Kind == LiteKind.Delivered, delivered.Code);
        Assert.True(later.Kind == LiteKind.Delivered, later.Code);
        Assert.Equal(2, relay.Puts);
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
