using System.Text.Json;

namespace AgentBridge.Transport;

// A profile folder: the device key, and the account it signed in to. On Windows the key is
// kept in the TPM, or with DPAPI without one (spike S6); elsewhere, until P5 brings the
// Keychain and Secure Enclave, in a key.json only its owner can read.
//
// The folder is the product's own: %LOCALAPPDATA%\AgentBridge\<profile> on Windows,
// ~/.agent-bridge/<profile> elsewhere. Never agent-ha-bridge's, which may be running
// alongside on the same machine.
public sealed class Identity
{
    public string Folder { get; }
    public P256KeyPair Key { get; }
    public KeyStorage Storage { get; }
    public SignInResult? Account { get; private set; }

    Identity(string folder, P256KeyPair key, KeyStorage storage, SignInResult? account) { Folder = folder; Key = key; Storage = storage; Account = account; }

    public static string DefaultRoot => ProfileFolders.DefaultRoot;

    public static bool IsValidProfile(string? profile) => ProfileFolders.IsValidProfile(profile);

    public static string PrepareFolder(string profile, string? root = null)
    {
        if (!IsValidProfile(profile)) { throw new ArgumentException($"\"{profile}\" is not a profile name: use letters, digits, '-', '_' and '.'", nameof(profile)); }
        root ??= DefaultRoot;
        CreatePrivateDirectory(root);
        var folder = Path.Combine(root, profile);
        CreatePrivateDirectory(folder);
        return folder;
    }

    public static Identity Load(string profile, KeyStorage? prefer = null, string? root = null) =>
        Load(profile, prefer, root, DeviceKeys.LoadOrCreate);

    internal static Identity Load(string profile, KeyStorage? prefer, string? root, Func<string, KeyStorage?, DeviceKey> loadDevice)
    {
        var folder = PrepareFolder(profile, root);
        var keyFile = Path.Combine(folder, "key.json");
        P256KeyPair key;
        KeyStorage storage;
        if (File.Exists(keyFile))
        {
            var k = JsonDocument.Parse(File.ReadAllText(keyFile)).RootElement;
            key = P256KeyPair.FromParameters(Wire.Unhex(k.GetProperty("d").GetString()!), Wire.Unhex(k.GetProperty("x").GetString()!), Wire.Unhex(k.GetProperty("y").GetString()!));
            storage = KeyStorage.File;
        }
        // Asked for by name, TPM or DPAPI goes through DeviceKeys, which refuses a platform
        // without them; only an unspecified choice off Windows falls back to a plain file.
        else if (DeviceKeys.Exists(folder) || prefer is KeyStorage.Tpm or KeyStorage.Dpapi || (prefer is null && OperatingSystem.IsWindows()))
        {
            var dk = loadDevice(folder, prefer);
            (key, storage) = (dk.Key, dk.Storage);
        }
        else
        {
            key = P256KeyPair.Generate();
            var (d, x, y) = key.Export();
            WritePrivate(keyFile, JsonSerializer.Serialize(new { d = Wire.Hex(d), x = Wire.Hex(x), y = Wire.Hex(y) }));
            storage = KeyStorage.File;
        }
        var accountFile = Path.Combine(folder, "account.json");
        var account = File.Exists(accountFile) ? JsonSerializer.Deserialize<SignInResult>(File.ReadAllText(accountFile)) : null;
        return new Identity(folder, key, storage, account);
    }

    public static Task<Identity> LoadWhenReadyAsync(string profile, Action<string?> state, TimeProvider? time = null, CancellationToken ct = default) =>
        LoadWhenReadyAsync(() => Load(profile), state, time ?? TimeProvider.System, ct);

    internal static async Task<Identity> LoadWhenReadyAsync(Func<Identity> load, Action<string?> state, TimeProvider time, CancellationToken ct)
    {
        var delay = TimeSpan.FromSeconds(1);
        var waiting = false;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var identity = load();
                if (waiting) { state(null); }
                return identity;
            }
            catch (DeviceKeyNotReadyException e)
            {
                waiting = true;
                var retry = Task.Delay(delay, time, ct);
                state(e.Message);
                await retry;
                delay = TimeSpan.FromSeconds(Math.Min(30, delay.TotalSeconds * 2));
            }
        }
    }

    // The account token is a bearer credential for the relay, so it is as private as the key.
    public void Save(SignInResult account)
    {
        Account = account;
        WritePrivate(Path.Combine(Folder, "account.json"), JsonSerializer.Serialize(account));
    }

    // A renewed token for the sign-in a connection was made with (renewing: its token), from the relay's TokenRenewal: kept only while
    // that sign-in is still this profile's, held here and on disk (another process, the CLI's sign-in, may have replaced it since),
    // then written whole to a new file and moved over the old, so a failed or interrupted save leaves the token before it in place and
    // in use. False, and nothing changed, otherwise.
    public bool SaveRenewal(string renewing, string token)
    {
        if (Account is not { } current || current.Token != renewing || string.IsNullOrEmpty(token)) { return false; }
        var renewed = current with { Token = token };
        var path = Path.Combine(Folder, "account.json");
        var temp = path + ".renew";
        try
        {
            if (JsonSerializer.Deserialize<SignInResult>(File.ReadAllText(path)) != current) { return false; }
            WritePrivate(temp, JsonSerializer.Serialize(renewed));
            File.Move(temp, path, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            try { File.Delete(temp); } catch (Exception d) when (d is IOException or UnauthorizedAccessException) { }
            return false;
        }
        Account = renewed;
        return true;
    }

    // Reads account.json again, for a long-running host: another process (the CLI's sign-in)
    // may have signed this profile in since. True when the account changed.
    public bool ReloadAccount()
    {
        SignInResult? now;
        try
        {
            var file = Path.Combine(Folder, "account.json");
            now = File.Exists(file) ? JsonSerializer.Deserialize<SignInResult>(File.ReadAllText(file)) : null;
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { return false; }
        if (now is null || now == Account) { return false; }
        Account = now;
        return true;
    }

    static void CreatePrivateDirectory(string path)
    {
        if (OperatingSystem.IsWindows()) { Directory.CreateDirectory(path); }
        else { Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute); }
    }

    // Off Windows the file is created owner-only, rather than made and then narrowed, so
    // there is no moment at which another user can open it. %LOCALAPPDATA% is already the
    // user's own.
    static void WritePrivate(string path, string text)
    {
        if (OperatingSystem.IsWindows()) { File.WriteAllText(path, text); return; }
        const UnixFileMode ownerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        using (var fs = new FileStream(path, new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write, UnixCreateMode = ownerOnly }))
        using (var w = new StreamWriter(fs)) { w.Write(text); }
        File.SetUnixFileMode(path, ownerOnly);
    }
}
