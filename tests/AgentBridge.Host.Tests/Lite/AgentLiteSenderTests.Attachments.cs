using System.Text.Json;
using System.Text.Json.Nodes;
using AgentBridge.AgentEnvelope;
using AgentBridge.Host;
using AgentBridge.Host.Delivery.Staging;
using AgentBridge.Host.Lite;
using AgentBridge.Protocol;
using Xunit;

// Agent attachments, slice S1 (Chief m59): files an agent sends go into this host's attachment store under the sender's principal, bound
// into the signed data, and only to a session on this machine.
public partial class AgentLiteSenderTests
{
    sealed class FileDeliver(LiteDelivery result) : ILiteDeliver
    {
        public IReadOnlyList<LiteFile>? Files;
        public Task<LiteDelivery> DeliverAsync(VerifiedEnvelope envelope, string text, CancellationToken ct) => DeliverAsync(envelope, text, [], ct);
        public Task<LiteDelivery> DeliverAsync(VerifiedEnvelope envelope, string text, IReadOnlyList<LiteFile> files, CancellationToken ct) { Files = files; return Task.FromResult(result); }
    }

    sealed class Files : IDisposable
    {
        public readonly string Folder = Directory.CreateTempSubdirectory("ab-att-").FullName;
        public readonly AttachmentStore Store;
        public Files() => Store = new(new AttachmentOptions { StagingRoot = Path.Combine(Folder, "staging") }, sweep: false);
        public string Put(string name, byte[] bytes) { var path = Path.Combine(Folder, name); File.WriteAllBytes(path, bytes); return path; }
        public void Dispose() { Store.Dispose(); try { Directory.Delete(Folder, true); } catch (IOException) { } }
    }

    static AgentLiteSender WithFiles(Rig r, Files files) =>
        new(r.Mode, r.Link, _ => r.Live, () => { r.Signed++; return r.Signer; }, OwnStatic, null, TimeSpan.FromMilliseconds(200), TimeSpan.FromMilliseconds(20)) { Files = () => files.Store };

    // The receiver on this host, judging a send to itself; `edit` changes the request on the wire first.
    static void ReceivingSelf(Rig r, ILiteDeliver deliver, Func<JsonObject, JsonObject>? edit = null)
    {
        var receiver = new LiteReceiver(new Mode(), deliver);
        var channel = new LiteChannel(Self, "host", OwnStatic, Self, Account, true);
        r.Link.Reply = (req, ct) =>
        {
            var json = JsonSerializer.SerializeToNode(req)!.AsObject();
            return receiver.ReceiveAsync(channel, JsonSerializer.SerializeToElement(edit?.Invoke(json) ?? json), ct);
        };
    }

    static bool Held(Files files, IEnumerable<LiteFile> sent, string peer)
    {
        var (claim, _) = files.Store.Claim(peer, [.. sent.Select(f => new AttachmentRef { Id = f.Id })]);
        if (claim is null) { return false; }
        files.Store.Release(claim);
        return true;
    }

    [Fact]
    public async Task Files_sent_to_a_session_here_are_held_under_the_senders_principal_and_named_to_the_receiver()
    {
        using var r = new Rig();
        using var files = new Files();
        var deliver = new FileDeliver(new LiteDelivery(true, null));
        ReceivingSelf(r, deliver);
        var bytes = new byte[AttachmentLimits.Chunk * 2 + 5];
        new Random(7).NextBytes(bytes);
        var a = files.Put("notes.txt", bytes);
        var b = files.Put("shot.png", [1, 2, 3]);

        var result = await WithFiles(r, files).SendAsync(Caller, new LiteSendInput(Self, "agent-b2", "see these") { Files = [a, b] }, default);

        Assert.Equal(LiteKind.Delivered, result.Kind);
        Assert.Equal(["notes.txt", "shot.png"], deliver.Files!.Select(f => f.Name));
        Assert.Equal([bytes.Length, 3L], deliver.Files!.Select(f => f.Size));
        Assert.Equal(Attachments.Base64Url(System.Security.Cryptography.SHA256.HashData(bytes)), deliver.Files![0].Sha256);
        Assert.Equal(deliver.Files, result.Files);
        Assert.True(Held(files, deliver.Files!, LiteAttachments.Peer(Self, Caller.Session)));
        Assert.False(Held(files, deliver.Files!, LiteAttachments.Peer(Self, "another-session")));
    }

    [Fact]
    public async Task Files_to_another_machine_without_a_blob_store_or_from_a_script_are_refused_before_anything_is_read_or_sent()
    {
        using var r = new Rig();
        using var files = new Files();
        var path = files.Put("a.txt", [1]);
        var script = AgentCredential.Script("fixture-credential", Self, "collector", DateTimeOffset.UtcNow);

        var remote = await WithFiles(r, files).SendAsync(Caller, new LiteSendInput(Other, "agent-b2", "hi") { Files = [path] }, default);
        var scripted = await WithFiles(r, files).SendAsync(script, new LiteSendInput(Self, "agent-b2", "hi") { Files = [path] }, default);
        var unwired = await r.Sender().SendAsync(Caller, new LiteSendInput(Self, "agent-b2", "hi") { Files = [path] }, default);

        foreach (var refused in new[] { remote, scripted, unwired })
        {
            Assert.Equal(LiteKind.Refused, refused.Kind);
            Assert.StartsWith(LiteAttachments.Unsupported, refused.Code);
            Assert.True(refused.NothingSent);
        }
        Assert.Equal(0, r.Link.Opened);
        Assert.Equal(0, r.Signed);
    }

    // A receiver that takes no files (an older deliverer, or a typed session) refuses them, and the sender takes its copies back.
    [Fact]
    public async Task A_receiver_that_takes_no_files_refuses_them_and_the_sender_discards_its_copies()
    {
        using var r = new Rig();
        using var files = new Files();
        var plain = new Deliver(new LiteDelivery(true, null));
        ReceivingSelf(r, plain);
        IReadOnlyList<LiteFile> sent = [];
        r.Link.Reply = WrapCapture(r.Link.Reply, json => sent = LiteAttachments.Read(JsonSerializer.SerializeToElement(json))!);

        var result = await WithFiles(r, files).SendAsync(Caller, new LiteSendInput(Self, "agent-b2", "hi") { Files = [files.Put("a.txt", [1, 2])] }, default);

        Assert.Equal((LiteKind.Refused, LiteAttachments.Unsupported), (result.Kind, result.Code));
        Assert.Null(plain.Text);
        Assert.Single(sent);
        Assert.False(Held(files, sent, LiteAttachments.Peer(Self, Caller.Session)));
    }

    // gpt review: reading up to ten large files takes a while; a credential revoked meanwhile signs nothing and the copies go.
    [Fact]
    public async Task A_credential_revoked_while_the_files_are_read_sends_nothing_and_discards_them()
    {
        using var r = new Rig();
        using var files = new Files();
        var deliver = new FileDeliver(new LiteDelivery(true, null));
        ReceivingSelf(r, deliver);
        var checks = 0;
        var sender = new AgentLiteSender(r.Mode, r.Link, _ => ++checks <= 2, () => r.Signer, OwnStatic, null, TimeSpan.FromMilliseconds(200), TimeSpan.FromMilliseconds(20))
        { Files = () => files.Store };

        var result = await sender.SendAsync(Caller, new LiteSendInput(Self, "agent-b2", "hi") { Files = [files.Put("a.txt", [1, 2])] }, default);

        Assert.Equal((LiteKind.Refused, AgentLiteSender.NoCredential), (result.Kind, result.Code));
        Assert.Equal(3, checks);
        Assert.Equal(0, r.Link.Opened);
        Assert.Equal(0, files.Store.Count);
    }

    static Func<object, CancellationToken, Task<LiteAck>> WrapCapture(Func<object, CancellationToken, Task<LiteAck>> inner, Action<JsonObject> seen) =>
        (req, ct) => { seen(JsonSerializer.SerializeToNode(req)!.AsObject()); return inner(req, ct); };

    // The signed data binds each file's name, size and sha256: a request whose file list was changed on the way is not the one signed.
    [Theory]
    [InlineData("name")]
    [InlineData("size")]
    [InlineData("sha256")]
    [InlineData("drop")]
    public async Task A_changed_file_list_is_refused_as_data_the_envelope_did_not_sign(string change)
    {
        using var r = new Rig();
        using var files = new Files();
        var deliver = new FileDeliver(new LiteDelivery(true, null));
        ReceivingSelf(r, deliver, json =>
        {
            var list = json["attachments"]!.AsArray();
            var first = list[0]!.AsObject();
            switch (change)
            {
                case "name": first["name"] = "other.txt"; break;
                case "size": first["size"] = 3; break;
                case "sha256": first["sha256"] = Attachments.Base64Url(new byte[32]); break;
                default: json.Remove("attachments"); break;
            }
            return json;
        });

        var result = await WithFiles(r, files).SendAsync(Caller, new LiteSendInput(Self, "agent-b2", "hi") { Files = [files.Put("a.txt", [1, 2])] }, default);

        // Refused before the request is verified, so the sender cannot tell it from a lost answer.
        Assert.NotEqual(LiteKind.Delivered, result.Kind);
        Assert.Null(deliver.Files);
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("""[{"id":"not-a-uuid","name":"a","size":1,"sha256":"AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA"}]""")]
    [InlineData("""[{"id":"0b8e5b52-4f1e-4c0e-9d0a-111111111111","name":"a\nb","size":1,"sha256":"AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA"}]""")]
    [InlineData("""[{"id":"0b8e5b52-4f1e-4c0e-9d0a-111111111111","name":"a","size":0,"sha256":"AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA"}]""")]
    [InlineData("""[{"id":"0b8e5b52-4f1e-4c0e-9d0a-111111111111","name":"a","size":1,"sha256":"AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA"},{"id":"0b8e5b52-4f1e-4c0e-9d0a-111111111111","name":"b","size":1,"sha256":"AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA"}]""")]
    [InlineData("""{"id":"0b8e5b52-4f1e-4c0e-9d0a-111111111111"}""")]
    public void A_malformed_file_list_is_unreadable(string list) =>
        Assert.Null(LiteAttachments.Read(JsonDocument.Parse($$"""{"attachments":{{list}}}""").RootElement));

    // A share or a device is never opened for a file an agent names: the host would reach out as the person, or read a device.
    [Theory]
    [InlineData(@"\\server\share\a.txt")]
    [InlineData(@"\\?\C:\a.txt")]
    [InlineData(@"\\.\PhysicalDrive0")]
    [InlineData("//server/share/a.txt")]
    [InlineData(@"\/server\share\a.txt")]
    public async Task A_share_or_device_path_is_refused_before_anything_is_opened_or_sent(string path)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        using var r = new Rig();
        using var files = new Files();
        var deliver = new FileDeliver(new LiteDelivery(true, null));
        ReceivingSelf(r, deliver);

        var result = await WithFiles(r, files).SendAsync(Caller, new LiteSendInput(Self, "agent-b2", "hi") { Files = [path] }, default);

        Assert.Equal(LiteKind.Refused, result.Kind);
        Assert.Contains("this machine's own disks", result.Code);
        Assert.Equal(0, r.Link.Opened);
        Assert.Equal(0, files.Store.Count);
        Assert.True(LiteAttachments.LocalPath(@"C:\a.txt"));
    }

    // #8435: a DOS device name (with any extension) is refused as a device, before it is opened as one.
    [Theory]
    [InlineData("NUL")]
    [InlineData("con.txt")]
    [InlineData("COM1")]
    [InlineData("lpt9.log")]
    [InlineData("AUX .md")]
    [InlineData("CONOUT$")]
    [InlineData("NUL:foo")]
    [InlineData("CON::$DATA")]
    public async Task A_dos_device_name_is_refused_as_a_device_before_it_is_opened(string name)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        using var r = new Rig();
        using var files = new Files();
        var deliver = new FileDeliver(new LiteDelivery(true, null));
        ReceivingSelf(r, deliver);

        var result = await WithFiles(r, files).SendAsync(Caller, new LiteSendInput(Self, "agent-b2", "hi") { Files = [Path.Combine(files.Folder, name)] }, default);

        Assert.Equal(LiteKind.Refused, result.Kind);
        Assert.Contains("a Windows device", result.Code);
        Assert.Equal(0, files.Store.Count);
        Assert.Null(LiteAttachments.Refusal(Path.Combine(files.Folder, "console.txt")));
    }

    // #8705 review: a full path too long for Windows, with a short name, is refused as a send's other bad paths are, not thrown.
    [Fact]
    public async Task A_path_too_long_to_resolve_is_refused_before_it_is_opened()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        using var r = new Rig();
        using var files = new Files();
        ReceivingSelf(r, new FileDeliver(new LiteDelivery(true, null)));
        var path = Path.Combine(files.Folder, string.Join('\\', Enumerable.Repeat(new string('d', 200), 170)), "a.txt");

        var result = await WithFiles(r, files).SendAsync(Caller, new LiteSendInput(Self, "agent-b2", "hi") { Files = [path] }, default);

        Assert.Equal(LiteKind.Refused, result.Kind);
        Assert.Contains("cannot be read as a path", result.Code);
        Assert.Equal(0, files.Store.Count);
    }

    // #8435: a drive letter mapped to a share, or a link on a local disk to a share, is refused before anything is opened.
    [Fact]
    public void A_mapped_drive_or_a_link_to_a_share_is_refused_and_a_local_link_is_not()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        Assert.Contains("network", LiteAttachments.Refusal(@"Z:\notes.txt", root => root == @"Z:\"));
        Assert.Null(LiteAttachments.Refusal(@"C:\notes.txt", root => root == @"Z:\"));

        using var files = new Files();
        var local = files.Put("a.txt", [1]);
        string share, near;
        try
        {
            share = Directory.CreateSymbolicLink(Path.Combine(files.Folder, "share"), @"\\agent-bridge.invalid\share").FullName;
            near = Directory.CreateSymbolicLink(Path.Combine(files.Folder, "near"), files.Folder).FullName;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return; } // no symlink privilege here
        Assert.Contains("network", LiteAttachments.Refusal(Path.Combine(share, "notes.txt")));
        Assert.Contains("network", LiteAttachments.Refusal(Path.Combine(near, "share", "notes.txt")));
        Assert.Null(LiteAttachments.Refusal(Path.Combine(near, "a.txt")));
        Assert.Null(LiteAttachments.Refusal(local));
    }

    // #8705: the open is checked by the handle it got, so a path swapped for a link to a share after Refusal is still refused before a byte is read.
    [Fact]
    public void An_opened_file_on_a_share_is_refused_by_its_handles_final_path()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        Assert.Contains("network", LiteAttachments.OpenedRefusal(@"\\?\UNC\agent-bridge.invalid\share\notes.txt"));
        Assert.Contains("network", LiteAttachments.OpenedRefusal(@"\\?\Z:\notes.txt", root => root == @"Z:\"));
        Assert.Contains("cannot tell", LiteAttachments.OpenedRefusal(null));
        Assert.Contains("cannot tell", LiteAttachments.OpenedRefusal(@"\\?\GLOBALROOT\Device\Mup\x"));
        Assert.Null(LiteAttachments.OpenedRefusal(@"\\?\C:\notes.txt", _ => false));
        Assert.Null(LiteAttachments.OpenedRefusal(@"\\?\Volume{00000000-0000-0000-0000-000000000000}\notes.txt"));

        using var files = new Files();
        using var opened = File.OpenHandle(files.Put("a.txt", [1]));
        Assert.Null(LiteAttachments.OpenedRefusal(LiteAttachments.FinalPath(opened)));
    }

    // #8737: a link to a local volume (\\?\Volume{...}\...) proves nothing about what is beneath it: a later link to a share is still
    // refused; so is a link to a share by its NT name (\\?\GLOBALROOT\Device\Mup\...), and an extended path to a mapped drive (\\?\Z:\).
    [Fact]
    public void A_link_to_a_share_beneath_a_local_volume_target_is_still_refused()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        Assert.Contains("network", LiteAttachments.Refusal(@"\\?\Z:\notes.txt", root => root == @"Z:\"));

        using var files = new Files();
        var local = files.Put("a.txt", [1]);
        var guid = new System.Text.StringBuilder(64);
        Assert.True(GetVolumeNameForVolumeMountPoint(Path.GetPathRoot(files.Folder)!, guid, guid.Capacity));
        string volume, mup;
        try
        {
            Directory.CreateSymbolicLink(Path.Combine(files.Folder, "share"), @"\\agent-bridge.invalid\share");
            volume = Directory.CreateSymbolicLink(Path.Combine(files.Folder, "volume"), guid + files.Folder[Path.GetPathRoot(files.Folder)!.Length..]).FullName;
            mup = Directory.CreateSymbolicLink(Path.Combine(files.Folder, "mup"), @"\\?\GLOBALROOT\Device\Mup\agent-bridge.invalid\share").FullName;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return; } // no symlink privilege here
        Assert.Contains("network", LiteAttachments.Refusal(Path.Combine(volume, "share", "notes.txt")));
        Assert.Contains("network", LiteAttachments.Refusal(Path.Combine(mup, "notes.txt")));
        Assert.Null(LiteAttachments.Refusal(Path.Combine(volume, Path.GetFileName(local))));
    }

    // A folder whose attributes cannot be read may still be passed through to a link beneath it: the path is refused, not let through
    // unchecked. Only a part that is not there (opening it fails) ends the walk with nothing to refuse.
    [Fact]
    public void A_path_whose_folders_cannot_be_checked_is_refused_and_a_missing_one_is_not()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        Assert.Contains("cannot tell", LiteAttachments.Refusal(@"C:\locked\share\notes.txt", _ => false,
            p => p == @"C:\locked" ? throw new UnauthorizedAccessException() : FileAttributes.Directory));
        Assert.Contains("cannot tell", LiteAttachments.Refusal(@"C:\busy\notes.txt", _ => false,
            p => p == @"C:\busy" ? throw new IOException("sharing violation") : FileAttributes.Directory));
        Assert.Null(LiteAttachments.Refusal(@"C:\gone\notes.txt", _ => false, _ => throw new DirectoryNotFoundException()));
        Assert.Null(LiteAttachments.Refusal(@"C:\here\notes.txt", _ => false, p => p.EndsWith(".txt") ? throw new FileNotFoundException() : FileAttributes.Directory));
    }

    // A drive whose kind cannot be read (no such root, Unknown, or the lookup fails) may be mapped to a share by the time the file is
    // opened: it is refused, not taken as local.
    [Fact]
    public void A_drive_whose_kind_cannot_be_read_is_refused()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var used = DriveInfo.GetDrives().Select(d => char.ToUpperInvariant(d.Name[0])).ToHashSet();
        // With every letter in use there is no real missing root to try; the seam below still proves the rule.
        var free = Enumerable.Range('D', 23).Select(c => (char)c).FirstOrDefault(c => !used.Contains(c));
        if (free != default) { Assert.Contains("cannot tell", LiteAttachments.Refusal($@"{free}:\notes.txt")); }
        Assert.Contains("cannot tell", LiteAttachments.Refusal(@"C:\notes.txt", _ => null));
    }

    [System.Runtime.InteropServices.DllImport("kernel32", EntryPoint = "GetVolumeNameForVolumeMountPointW", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
    static extern bool GetVolumeNameForVolumeMountPoint(string mountPoint, System.Text.StringBuilder volume, int size);
    [Fact]
    public void Files_bind_unambiguously_and_none_bind_the_text_alone()
    {
        LiteFile F(string name) => new(Guid.NewGuid().ToString("D"), name, 1, Attachments.Base64Url(new byte[32]));
        Assert.Equal("hi"u8.ToArray(), LiteAttachments.Bind("hi", []));
        // A name that holds what looks like the next entry does not bind as two files.
        var one = LiteAttachments.Bind("x", [F($"a 1 1 b\n{Attachments.Base64Url(new byte[32])} 1 1 c")]);
        var two = LiteAttachments.Bind("x", [F("a 1 1 b"), F("c")]);
        Assert.NotEqual(one, two);
        Assert.Equal(0xFF, one[0]);
        // Ids are not bound, so a retry that puts the same files again under new ids is the same signed data.
        Assert.Equal(LiteAttachments.Bind("x", [F("a")]), LiteAttachments.Bind("x", [F("a")]));
    }
}
