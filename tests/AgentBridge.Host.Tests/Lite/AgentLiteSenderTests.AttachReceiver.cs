using System.Security.Cryptography;
using System.Text.Json;
using AgentBridge.Host.Delivery.Staging;
using AgentBridge.Host.Lite;
using AgentBridge.Protocol;
using Xunit;

// Agent attachments, slice S2, the target side (LiteAttachments.Receiver): another host of this account asks this one to fetch its agent's
// files from the relay's blob store under that agent's principal, and asks again to learn how far each has got.
public partial class AgentLiteSenderTests
{
    sealed class FetchRelay : IBlobSource
    {
        public long MaxBytes { get; set; } = AttachmentLimits.BlobBytes;
        public readonly Dictionary<string, byte[]> Sealed = [];
        public Exception? FetchFails;

        public BlobRef Seal(byte[] bytes)
        {
            var id = Guid.NewGuid().ToString("N");
            Sealed[id] = bytes;
            return new BlobRef { Id = id, Key = Attachments.Base64Url(RandomNumberGenerator.GetBytes(32)) };
        }

        public async Task FetchAsync(BlobRef blob, long size, Stream output, Action<long> progress, CancellationToken cancellationToken)
        {
            if (FetchFails is { } e) { throw e; }
            await output.WriteAsync(Sealed[blob.Id], cancellationToken);
            progress(Sealed[blob.Id].Length);
        }

        public Task ForgetAsync(BlobRef blob) => Task.CompletedTask;
    }

    sealed class Fetching : IDisposable
    {
        readonly string folder = Directory.CreateTempSubdirectory("ab-attr-").FullName;
        public readonly FetchRelay Relay = new();
        public readonly AttachmentStore Store;
        public readonly Mode Mode = new();
        public Fetching() => Store = new(new AttachmentOptions { StagingRoot = Path.Combine(folder, "staging") }, sweep: false, blobs: Relay);
        public void Dispose() { Store.Dispose(); try { Directory.Delete(folder, true); } catch (IOException) { } }
    }

    static LiteChannel FromOwnHost => new(Self, "host", OwnStatic, Other, Account, true);

    static (LiteFile File, BlobRef Blob) Sealed(FetchRelay relay, string name, byte[] bytes) =>
        (new(Guid.NewGuid().ToString("D"), name, bytes.Length, Attachments.Base64Url(SHA256.HashData(bytes))), relay.Seal(bytes));

    static JsonElement Ask(LiteAttachments.Receiver receiver, LiteChannel channel, object request) =>
        JsonSerializer.SerializeToElement(receiver.Serve(channel, JsonSerializer.SerializeToElement(request)));

    static async Task<JsonElement> AskUntil(LiteAttachments.Receiver receiver, object request, Func<JsonElement, bool> done)
    {
        for (var i = 0; i < 500; i++)
        {
            var answer = Ask(receiver, FromOwnHost, request);
            if (done(answer)) { return answer; }
            await Task.Delay(10);
        }
        throw new TimeoutException("the receiver never got there");
    }

    [Fact]
    public async Task The_target_fetches_the_files_under_the_sending_hosts_agent_and_says_when_each_is_complete()
    {
        using var there = new Fetching();
        var receiver = new LiteAttachments.Receiver(there.Mode, () => there.Store);
        var files = new[] { Sealed(there.Relay, "log.txt", [1, 2, 3]), Sealed(there.Relay, "b.png", [9]) };
        var request = LiteAttachments.Stage(Caller.Session, files);

        var answer = await AskUntil(receiver, request, a => a.GetProperty("files").EnumerateArray().All(f => f.GetProperty("complete").GetBoolean()));

        Assert.Equal(files.Select(f => f.File.Id), answer.GetProperty("files").EnumerateArray().Select(f => f.GetProperty("id").GetString()));
        var refs = files.Select(f => new AttachmentRef { Id = f.File.Id }).ToList();
        Assert.Null(there.Store.Claim(LiteAttachments.Peer(Self, "another-session"), refs).Item1);
        Assert.Null(there.Store.Claim(LiteAttachments.Peer(Other, Caller.Session), refs).Item1);
        Assert.NotNull(there.Store.Claim(LiteAttachments.Peer(Self, Caller.Session), refs).Item1);
    }

    [Fact]
    public async Task A_fetch_that_fails_is_that_files_error_on_the_next_ask()
    {
        using var there = new Fetching();
        there.Relay.FetchFails = new InvalidDataException("not what was sealed");
        var receiver = new LiteAttachments.Receiver(there.Mode, () => there.Store);
        var request = LiteAttachments.Stage(Caller.Session, [Sealed(there.Relay, "a.txt", [1])]);

        var answer = await AskUntil(receiver, request, a => a.GetProperty("files")[0].TryGetProperty("error", out _));

        Assert.False(answer.GetProperty("files")[0].TryGetProperty("complete", out _));
    }

    [Fact]
    public void An_untrusted_channel_messaging_off_no_blob_store_or_a_malformed_ask_starts_nothing()
    {
        using var there = new Fetching();
        var receiver = new LiteAttachments.Receiver(there.Mode, () => there.Store);
        var good = Sealed(there.Relay, "a.txt", [1]);
        var request = LiteAttachments.Stage(Caller.Session, [good]);
        string? Refused(JsonElement a) => a.TryGetProperty("refused", out var r) ? r.GetString() : null;

        var untrusted = Ask(receiver, FromOwnHost with { InPresence = false }, request);
        there.Mode.On = false;
        var off = Ask(receiver, FromOwnHost, request);
        there.Mode.On = true;
        there.Relay.MaxBytes = 0;
        var noStore = Ask(receiver, FromOwnHost, request);
        there.Relay.MaxBytes = AttachmentLimits.BlobBytes;
        var noBlob = Ask(receiver, FromOwnHost, new { session = Caller.Session, files = new[] { new { id = good.File.Id, name = "a.txt", size = 1, sha256 = good.File.Sha256 } } });
        var badSession = Ask(receiver, FromOwnHost, LiteAttachments.Stage("a\nb", [good]));
        var noFiles = Ask(receiver, FromOwnHost, new { session = Caller.Session });

        Assert.Equal(LiteReceiver.NotSameAccount, Refused(untrusted));
        Assert.Equal(LiteReceiver.Off, Refused(off));
        Assert.Equal(LiteAttachments.Unsupported, Refused(noStore));
        Assert.All(new[] { noBlob, badSession, noFiles }, a => Assert.Equal(LiteReceiver.Malformed, Refused(a)));
        Assert.Equal(0, there.Store.Count);
    }
}
