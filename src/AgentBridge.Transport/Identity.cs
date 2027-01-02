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
        SignInResult? account;
        // #7808: an account file cut short (it was written in place, so a crash or power loss mid-save left it empty or half
        // there) threw here on every start, and the sign-in that would replace it loads the identity first. It reads as signed
        // out, as ReloadAccount already takes it; the device key above is never treated so (#2673: a key is never replaced).
        try { account = File.Exists(accountFile) ? JsonSerializer.Deserialize<SignInResult>(File.ReadAllText(accountFile)) : null; }
        catch (JsonException) { account = null; }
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
        using (LockAccount(Folder)) { WritePrivate(Path.Combine(Folder, "account.json"), JsonSerializer.Serialize(account)); }
        Account = account;
    }

    // #7627 review: a sign-in (the CLI's, another process) and a host's renewal both write account.json; each holds this across
    // its comparison and write, so a renewal never overwrites a sign-in that landed after it compared the file. FileShare.None
    // locks across processes on every platform (flock off Windows); the file is left in place, its contents unused.
    static FileStream LockAccount(string folder)
    {
        var options = new FileStreamOptions { Mode = FileMode.OpenOrCreate, Access = FileAccess.ReadWrite, Share = FileShare.None };
        if (!OperatingSystem.IsWindows()) { options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite; }
        var until = Environment.TickCount64 + 10_000;
        while (true)
        {
            try { return new FileStream(Path.Combine(folder, "account.lock"), options); }
            catch (IOException) when (Environment.TickCount64 < until) { Thread.Sleep(20); }
        }
    }

    // A renewed token for the sign-in a connection was made with (renewing: its token), from the relay's TokenRenewal: kept only while
    // that sign-in is still this profile's, held here and on disk (another process, the CLI's sign-in, may have replaced it since),
    // then written whole to a new file and moved over the old, so a failed or interrupted save leaves the token before it in place and
    // in use. False, and nothing changed, otherwise.
    // Tests: runs between the disk comparison and the write.
    internal Action? AfterRenewalCheck { get; set; }

    public bool SaveRenewal(string renewing, string token)
    {
        if (Account is not { } current || current.Token != renewing || string.IsNullOrEmpty(token)) { return false; }
        var renewed = current with { Token = token };
        var path = Path.Combine(Folder, "account.json");
        var temp = path + ".renew";
        try
        {
            using var held = LockAccount(Folder);
            if (JsonSerializer.Deserialize<SignInResult>(File.ReadAllText(path)) != current) { return false; }
            AfterRenewalCheck?.Invoke();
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
    // #7808: written whole to a new file, flushed, then moved over the old one, so a crash or power loss mid-save leaves the
    // file that was there, never half of the new one.
    static void WritePrivate(string path, string text)
    {
        var temp = $"{path}.{Guid.NewGuid():N}.tmp";
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows()) { options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite; }
        try
        {
            using (var fs = new FileStream(temp, options))
            {
                fs.Write(new System.Text.UTF8Encoding(false).GetBytes(text));
                fs.Flush(flushToDisk: true);
            }
            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            try { File.Delete(temp); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }
}
