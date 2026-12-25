using System.Runtime.Versioning;
using System.Security.Cryptography;
using Xunit;

namespace AgentBridge.Transport.Tests;

// Profiles and device keys (spike S6). Every test works in its own temporary root, never
// the real profile folder.
public sealed class IdentityTests : IDisposable
{
    readonly string root = Path.Combine(Path.GetTempPath(), $"agent-bridge-tests-{Guid.NewGuid():N}");

    public void Dispose()
    {
        if (OperatingSystem.IsWindows() && Directory.Exists(root))
        {
            // A TPM key lives outside the folder; deleting the folder alone would leak it.
            foreach (var folder in Directory.GetDirectories(root)) { DeviceKeys.Delete(folder); }
        }
        try { Directory.Delete(root, true); } catch (DirectoryNotFoundException) { }
    }

    [Fact]
    public void The_default_identity_folder_is_agent_bridges_own_and_never_agent_ha_bridges()
    {
        var expected = OperatingSystem.IsWindows()
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AgentBridge")
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".agent-bridge");

        Assert.Equal(expected, Identity.DefaultRoot);
        Assert.DoesNotContain("ha-bridge", Identity.DefaultRoot, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("")]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData("../escape")]
    [InlineData("a/b")]
    [InlineData("a\\b")]
    [InlineData("C:")]
    public void A_profile_name_that_is_a_path_is_refused_and_nothing_is_written(string profile)
    {
        Assert.Throws<ArgumentException>(() => Identity.Load(profile, KeyStorage.File, root));

        Assert.False(Directory.Exists(root));
    }

    [Fact]
    public void A_profile_keeps_its_key_and_account_across_loads()
    {
        var first = Identity.Load("p1", KeyStorage.File, root);
        var account = new SignInResult("token", "1", "octo");
        first.Save(account);

        var again = Identity.Load("p1", null, root);
        var other = Identity.Load("p2", KeyStorage.File, root);

        Assert.Equal(first.Key.Public, again.Key.Public);
        Assert.Equal(KeyStorage.File, again.Storage);
        Assert.Equal(account, again.Account);
        Assert.Equal(Path.Combine(root, "p1"), again.Folder);
        Assert.NotEqual(first.Key.Public, other.Key.Public);
        Assert.Null(other.Account);
    }

    [Fact]
    public void A_running_host_picks_up_a_sign_in_made_by_another_process()
    {
        var host = Identity.Load("p1", KeyStorage.File, root);
        Assert.False(host.ReloadAccount());

        Identity.Load("p1", null, root).Save(new SignInResult("token", "1", "octo"));

        Assert.True(host.ReloadAccount());
        Assert.Equal("octo", host.Account!.Login);
        Assert.False(host.ReloadAccount());
    }

    // #7808: account.json was written in place, so a crash mid-save left it cut short, and the next start threw reading it.
    [Theory]
    [InlineData(""), InlineData("{\"Token\":\"tok")]
    public void An_account_file_cut_short_reads_as_signed_out_and_the_next_sign_in_replaces_it(string cut)
    {
        var first = Identity.Load("p1", KeyStorage.File, root);
        first.Save(new SignInResult("token", "1", "octo"));
        File.WriteAllText(Path.Combine(first.Folder, "account.json"), cut);

        var again = Identity.Load("p1", null, root);
        Assert.Null(again.Account);
        Assert.Equal(first.Key.Public, again.Key.Public);

        again.Save(new SignInResult("token2", "1", "octo"));
        Assert.Equal("token2", Identity.Load("p1", null, root).Account!.Token);
    }

    // Off Windows a rename leaves the old file to whoever holds it open, which shows the save went to a new file. Windows replaces
    // the contents under an open reader either way, so the same read cannot tell the two apart there.
    [NotWindowsFact("an open handle keeps the replaced file only off Windows")]
    public void A_sign_in_is_saved_to_a_new_file_moved_over_the_old_one_which_a_reader_still_holds_whole()
    {
        if (OperatingSystem.IsWindows()) { return; }
        var id = Identity.Load("p1", KeyStorage.File, root);
        id.Save(new SignInResult("token", "1", "octo"));
        var file = Path.Combine(id.Folder, "account.json");
        var before = File.ReadAllText(file);

        using var reader = new StreamReader(new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
        id.Save(new SignInResult("a-much-longer-token-than-the-one-before", "1", "octo"));

        Assert.Equal(before, reader.ReadToEnd()); // written in place, this read the new text
        Assert.Contains("a-much-longer-token", File.ReadAllText(file));
    }

    [Fact]
    public void Saving_a_sign_in_leaves_no_temporary_file_beside_it()
    {
        var id = Identity.Load("p1", KeyStorage.File, root);
        id.Save(new SignInResult("token", "1", "octo"));
        id.Save(new SignInResult("token2", "1", "octo"));

        // account.lock is kept: the lock sign-in and renewal share (#7627), never a leftover.
        Assert.Equal(["account.json", "account.lock", "key.json"], Directory.GetFiles(id.Folder).Select(Path.GetFileName).Order());
        Assert.Equal("token2", Identity.Load("p1", null, root).Account!.Token);
    }

    [NotWindowsFact("Windows keeps the key in the TPM or DPAPI, under the user's own %LOCALAPPDATA%")]
    public void A_new_profile_off_Windows_keeps_its_key_and_token_where_only_the_owner_can_read_them()
    {
        if (OperatingSystem.IsWindows()) { return; }
        var id = Identity.Load("p", null, root);
        id.Save(new SignInResult("token", "1", "octo"));

        const UnixFileMode ownerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        Assert.Equal(KeyStorage.File, id.Storage);
        Assert.Equal(ownerOnly, File.GetUnixFileMode(Path.Combine(id.Folder, "key.json")));
        Assert.Equal(ownerOnly, File.GetUnixFileMode(Path.Combine(id.Folder, "account.json")));
        Assert.Equal(ownerOnly | UnixFileMode.UserExecute, File.GetUnixFileMode(id.Folder));
    }

    [NotWindowsFact("Windows has both; the DPAPI and TPM tests cover them")]
    public void A_device_key_protection_asked_for_by_name_where_it_does_not_exist_is_refused_not_quietly_stored_in_plaintext()
    {
        foreach (var storage in new[] { KeyStorage.Tpm, KeyStorage.Dpapi })
        {
            var profile = $"asked-{storage}";

            Assert.Throws<PlatformNotSupportedException>(() => Identity.Load(profile, storage, root));

            Assert.False(File.Exists(Path.Combine(root, profile, "key.json")));
        }
    }

    [WindowsFact("DPAPI exists only on Windows")]
    [SupportedOSPlatform("windows")]
    public void A_DPAPI_key_is_encrypted_on_disk_the_same_key_on_reload_and_a_tampered_file_is_refused()
    {
        var folder = Path.Combine(root, "dpapi");
        var made = DeviceKeys.LoadOrCreate(folder, KeyStorage.Dpapi);
        var again = DeviceKeys.LoadOrCreate(folder);
        using var peer = P256KeyPair.Generate();

        Assert.Equal(KeyStorage.Dpapi, made.Storage);
        Assert.Equal(made.Key.Public, again.Key.Public);
        Assert.Equal(peer.Dh(made.Key.Public), again.Key.Dh(peer.Public));
        var (d, _, _) = made.Key.Export();
        var onDisk = File.ReadAllBytes(Path.Combine(folder, "device-key.dpapi"));
        Assert.True(onDisk.AsSpan().IndexOf(d) < 0, "the private key is on disk in the clear");

        onDisk[^1] ^= 1;
        File.WriteAllBytes(Path.Combine(folder, "device-key.dpapi"), onDisk);
        Assert.ThrowsAny<CryptographicException>(() => DeviceKeys.LoadOrCreate(folder));
    }

    // #2673: a missing reference file is not proof that no protected key exists; a new key is never written over one.
    [WindowsFact("DPAPI exists only on Windows")]
    [SupportedOSPlatform("windows")]
    public void A_missing_reference_beside_a_protected_key_is_refused_and_the_key_is_left_alone()
    {
        var folder = Path.Combine(root, "orphan");
        var made = DeviceKeys.LoadOrCreate(folder, KeyStorage.Dpapi);
        var dpapi = Path.Combine(folder, "device-key.dpapi");
        var before = File.ReadAllBytes(dpapi);
        File.Delete(Path.Combine(folder, "device-key.json"));

        foreach (var prefer in new KeyStorage?[] { null, KeyStorage.Dpapi, KeyStorage.Tpm })
        {
            var refused = Assert.Throws<DeviceKeyConflictException>(() => DeviceKeys.LoadOrCreate(folder, prefer));
            Assert.Contains("device-key.dpapi", refused.Message);
            Assert.DoesNotContain("PowerShell", refused.Message, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("pwsh", refused.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(before, File.ReadAllBytes(dpapi));
            Assert.False(File.Exists(Path.Combine(folder, "device-key.json")), "a refusal must not write a new reference");
        }

        // Putting the reference back is the person's recovery, and the same key opens.
        File.WriteAllText(Path.Combine(folder, "device-key.json"), "{\"Storage\":\"dpapi\",\"Name\":null}");
        Assert.Equal(made.Key.Public, DeviceKeys.LoadOrCreate(folder).Key.Public);
    }

    [WindowsFact("DPAPI exists only on Windows")]
    [SupportedOSPlatform("windows")]
    public void An_empty_profile_still_creates_a_key_and_its_reference()
    {
        var folder = Path.Combine(root, "fresh");
        var made = DeviceKeys.LoadOrCreate(folder, KeyStorage.Dpapi);
        Assert.True(File.Exists(Path.Combine(folder, "device-key.dpapi")));
        Assert.True(File.Exists(Path.Combine(folder, "device-key.json")));
        Assert.Equal(made.Key.Public, DeviceKeys.LoadOrCreate(folder).Key.Public);
    }

    [WindowsFact("DPAPI exists only on Windows")]
    [SupportedOSPlatform("windows")]
    public async Task Two_creators_on_one_empty_profile_one_wins_and_the_other_is_refused_without_touching_the_winners_key()
    {
        var folder = Path.Combine(root, "race");
        using var loserReady = new ManualResetEventSlim();
        using var loserGo = new ManualResetEventSlim();
        var loser = Task.Run(() =>
        {
            DeviceKeys.BeforeDpapiWrite = _ => { loserReady.Set(); Assert.True(loserGo.Wait(TimeSpan.FromSeconds(30))); };
            try { DeviceKeys.LoadOrCreate(folder, KeyStorage.Dpapi); return (Exception?)null; }
            catch (Exception e) { return e; }
            finally { DeviceKeys.BeforeDpapiWrite = null; }
        });
        Assert.True(loserReady.Wait(TimeSpan.FromSeconds(30)));

        var winner = DeviceKeys.LoadOrCreate(folder, KeyStorage.Dpapi);
        var written = File.ReadAllBytes(Path.Combine(folder, "device-key.dpapi"));
        loserGo.Set();

        Assert.IsType<DeviceKeyConflictException>(await loser);
        Assert.Equal(written, File.ReadAllBytes(Path.Combine(folder, "device-key.dpapi")));
        Assert.Equal(winner.Key.Public, DeviceKeys.LoadOrCreate(folder).Key.Public);
    }
    [WindowsFact("the choice is between the TPM and DPAPI, which exist only on Windows")]
    [SupportedOSPlatform("windows")]
    public void A_new_profile_on_Windows_chooses_the_TPM_or_DPAPI_or_refuses_a_not_ready_provider_without_writing_a_key()
    {
        var folder = Path.Combine(root, "default-choice");
        Identity id;
        try { id = Identity.Load("default-choice", null, root); }
        catch (DeviceKeyNotReadyException e)
        {
            Assert.Equal(DeviceKeyNotReadyException.DeviceNotReady, e.HResult);
            Assert.Equal(DeviceKeyNotReadyException.StatusDetail, e.Message);
            foreach (var path in Directory.EnumerateFiles(folder))
            {
                Assert.Equal("device-key.json", Path.GetFileName(path));
                using var reference = System.Text.Json.JsonDocument.Parse(File.ReadAllText(path));
                Assert.Equal("tpm", reference.RootElement.GetProperty("Storage").GetString());
                Assert.False(string.IsNullOrWhiteSpace(reference.RootElement.GetProperty("Name").GetString()));
            }
            return;
        }
        Assert.Equal(TpmP256.IsAvailable(out _) ? KeyStorage.Tpm : KeyStorage.Dpapi, id.Storage);
        Assert.False(File.Exists(Path.Combine(id.Folder, "key.json")));
    }

    [TpmFact]
    [SupportedOSPlatform("windows")]
    public void A_TPM_key_reopens_as_the_same_key_agrees_like_software_ECDH_and_is_deleted_from_the_TPM_itself()
    {
        var folder = Path.Combine(root, "tpm");
        var made = DeviceKeys.LoadOrCreate(folder, KeyStorage.Tpm);
        var again = DeviceKeys.LoadOrCreate(folder);

        Assert.Equal(KeyStorage.Tpm, made.Storage);
        Assert.Equal(made.Key.Public, again.Key.Public);
        Assert.False(made.Key.IsExportable);
        for (int i = 0; i < 5; i++)
        {
            using var peer = P256KeyPair.Generate();
            Assert.Equal(peer.Dh(made.Key.Public), again.Key.Dh(peer.Public));
        }

        DeviceKeys.Delete(folder);

        Assert.False(TpmP256.Exists(made.TpmKeyName!));
    }
}
