using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json;
using AgentBridge.Host.Delivery.Launch;
using AgentBridge.Host.Delivery.Staging;

namespace AgentBridge.Host;

// What an agent's CLI runs as this profile's MCP server.
internal sealed record McpCommand(string Command, string[] Args)
{
    public static McpCommand Direct(string host) => new(host, ["mcp"]);
}

// #7455: Update.exe ends every process under the installation, the MCP servers agents' CLIs started included. So an installed
// host registers the MCP shim (src/AgentBridge.McpShim) instead, from a copy outside the installation: <profile>\runtime\mcp,
// a folder only this user can open, holds current\agent-bridge-mcp.exe, the one path every registration names, and host.json,
// the pointer to the host now serving and the hashes of its executable and assembly. #8935: the path never changes with the
// shim, so no update or sweep can leave a registration naming a copy that is gone; the hash-named folders older hosts
// registered stay while anything names them. The shim starts only that host, from inside the
// installation, and starts it again after an update ends it; or, preferred (#8417), the host's runtime copy outside the
// installation that the pointer also names, which an update neither waits for nor ends. A host not running from an installation (a build, a test)
// registers itself, as before.
internal static class McpShimStage
{
    public const string PointerFile = "host.json";
    public const string CurrentFolder = "current";
    // The fixed code every log line that registers the host itself in the shim's place starts with, a fallback or mcp.shim false.
    public const string DirectCode = "mcp-shim-direct";
    const string HostExe = "agent-bridge-host.exe";
    const string HostDll = "agent-bridge-host.dll";

    // The Velopack root a host in this folder runs from: root\current, or a slot's root\slots\<name>; null anywhere else.
    internal static string? InstallRoot(string hostFolder)
    {
        var folder = new DirectoryInfo(Path.TrimEndingDirectorySeparator(Path.GetFullPath(hostFolder)));
        var root = string.Equals(folder.Name, "current", StringComparison.OrdinalIgnoreCase) ? folder.Parent
            : string.Equals(folder.Parent?.Name, "slots", StringComparison.OrdinalIgnoreCase) ? folder.Parent!.Parent
            : null;
        return root is not null && File.Exists(Path.Combine(root.FullName, "Update.exe")) ? root.FullName : null;
    }

    // The command to register: the staged shim when this host is installed and staging works, else the host itself.
    // keep: what other registrations name (their ownership records' text), so a copy one of them still runs from stays.
    public static McpCommand Prepare(string profile, string hostFolder, IEnumerable<string?> keep, Action<string> log, Func<string?>? runtime = null,
        Action<string>? runtimeLog = null)
    {
        var host = Path.Combine(hostFolder, HostExe);
        if (!OperatingSystem.IsWindows() || InstallRoot(hostFolder) is not { } install) { return McpCommand.Direct(host); }
        try { return Stage(profile, hostFolder, install, keep, runtime, runtimeLog); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            log($"[{DirectCode}] The MCP shim could not be staged, so the host is registered as its own MCP server: {e.Message}");
            return McpCommand.Direct(host);
        }
    }

    // #8417: this host's runtime copy outside the installation (SessionConsoleImage, as keepers use), which the shim starts in the
    // installed host's place so an update neither waits for nor ends the MCP server; null (said) when it cannot be prepared, or when
    // hostFolder is not this host's own folder (the copy is of this host).
    public static string? RuntimeCopy(string hostFolder, Action<string> log)
    {
        if (!string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(hostFolder)), Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory),
            StringComparison.OrdinalIgnoreCase)) { return null; }
        using var image = SessionConsoleImage.TryPrepare("MCP host", log);
        return image?.Executable;
    }

    static McpCommand Stage(string profile, string hostFolder, string install, IEnumerable<string?> keep, Func<string?>? runtime, Action<string>? runtimeLog)
    {
        var source = Path.Combine(hostFolder, CallerGuard.McpShimExecutable);
        if (!File.Exists(source)) { throw new IOException("the installation has no MCP shim"); }
        var folder = PrivateFolder.Ensure(Path.Combine(profile, "runtime", "mcp"), "the MCP shim folder", "the shim is not staged");
        var hash = Hash(source);
        var copyFolder = PrivateFolder.Ensure(Path.Combine(folder, CurrentFolder), "the MCP shim copy's folder", "the shim is not staged");
        var copy = Path.Combine(copyFolder, CallerGuard.McpShimExecutable);
        var exists = File.Exists(copy);
        var trusted = exists && new FileInfo(copy).LinkTarget is null && OnlyMine(copy);
        if (!trusted || Hash(copy) != hash)
        {
            // One rename puts the new shim in place, so the path names a shim at every moment. While a CLI runs the copy the
            // rename fails and the older shim stays: it still starts the host the pointer names, and the next start retries.
            // A copy that is a link or that someone else may write is never used: if it cannot be replaced, the host registers itself.
            var temp = Path.Combine(copyFolder, $".{Guid.NewGuid():N}.tmp");
            try
            {
                PrivateFolder.CopyNew(source, temp);
                MakeMine(temp);
                if (Hash(temp) != hash) { throw new InvalidDataException("the MCP shim changed while it was copied"); }
                File.Move(temp, copy, overwrite: true);
            }
            catch (Exception e) when (exists && e is IOException or UnauthorizedAccessException)
            {
                if (!trusted) { throw new InvalidDataException("the staged MCP shim is not private, and cannot be replaced"); }
            }
            finally { File.Delete(temp); }
        }
        var pointer = Path.Combine(folder, PointerFile);
        WritePointer(pointer, Path.Combine(hostFolder, HostExe), Hashes(hostFolder), Runtime(runtime, hostFolder, runtimeLog));
        Sweep(folder, keep);
        return new(copy, ["--pointer", pointer, "--install", install]);
    }

    // The copy is held to the installed files' hashes, never its own, so a copy altered before it was staged is passed over; its
    // startup configuration too (a startup hook could be named there). Without a copy, the pointer names only the installed host, as before.
    static (string Host, Dictionary<string, string> Hashes)? Runtime(Func<string?>? runtime, string hostFolder, Action<string>? log)
    {
        if (runtime?.Invoke() is not { } own) { return null; }
        try
        {
            var hashes = Hashes(hostFolder);
            foreach (var name in new[] { "agent-bridge-host.deps.json", "agent-bridge-host.runtimeconfig.json" })
            {
                if (File.Exists(Path.Combine(hostFolder, name))) { hashes[name] = Hash(Path.Combine(hostFolder, name)); }
            }
            return (own, hashes);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            log?.Invoke($"MCP host runtime copy left out of the shim's pointer: the installed files could not be hashed: {e.Message}");
            return null;
        }
    }

    static Dictionary<string, string> Hashes(string folder) => new()
    {
        [HostExe] = Hash(Path.Combine(folder, HostExe)),
        [HostDll] = Hash(Path.Combine(folder, HostDll)),
    };

    static void WritePointer(string path, string host, Dictionary<string, string> hashes, (string Host, Dictionary<string, string> Hashes)? runtime)
    {
        var content = new Dictionary<string, object> { ["host"] = host, ["sha256"] = hashes };
        if (runtime is { } copy) { content["runtime"] = new Dictionary<string, object> { ["host"] = copy.Host, ["sha256"] = copy.Hashes }; }
        var bytes = JsonSerializer.SerializeToUtf8Bytes(content);
        if (File.Exists(path) && new FileInfo(path).LinkTarget is null && OnlyMine(path) && File.ReadAllBytes(path).AsSpan().SequenceEqual(bytes)) { return; }
        var temp = Path.Combine(Path.GetDirectoryName(path)!, $".{Guid.NewGuid():N}.tmp");
        try
        {
            PrivateFolder.WriteNew(temp, bytes);
            // A shim reading the pointer holds it for a moment without delete sharing.
            for (var attempt = 1; ; attempt++)
            {
                try { File.Move(temp, path, overwrite: true); break; }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException && attempt < 20) { Thread.Sleep(50); }
            }
        }
        finally { File.Delete(temp); }
    }

    // The hash-named copies older hosts registered go once nothing names them; one a CLI still runs stays until a later start.
    static void Sweep(string folder, IEnumerable<string?> keep)
    {
        var records = keep.ToArray();
        // An ownership record that could not be read may name any copy.
        if (records.Any(r => r is null)) { return; }
        var named = string.Join("\n", records);
        foreach (var old in Directory.EnumerateDirectories(folder))
        {
            var name = Path.GetFileName(old);
            if (name.Length != 64 || !name.All(char.IsAsciiHexDigitLower) || named.Contains(name, StringComparison.OrdinalIgnoreCase)) { continue; }
            if (new DirectoryInfo(old).Attributes.HasFlag(FileAttributes.ReparsePoint)) { continue; }
            try { Directory.Delete(old, recursive: true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    // An elevated host's new files are owned by Administrators (its token's default owner), so OnlyMine would never trust the
    // copy and a CLI holding it would leave the host registering itself (#9563). The folder's rule lets this user take it.
    static void MakeMine(string path)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var me = WindowsIdentity.GetCurrent().User!;
        if (Owner(path) is not { } owner || !me.Equals(owner)) { (Owners.Value ?? RealOwners).Set(path, me); }
    }

    // Owned by this user, with every access rule (inherited from the private folder, or explicit) this user's.
    static bool OnlyMine(string path)
    {
        if (!OperatingSystem.IsWindows()) { return true; }
        var me = WindowsIdentity.GetCurrent().User!;
        if (Owner(path) is not { } owner || !me.Equals(owner)) { return false; }
        var security = new FileInfo(path).GetAccessControl(AccessControlSections.Access);
        foreach (FileSystemAccessRule rule in security.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier)))
        {
            if (!me.Equals(rule.IdentityReference)) { return false; }
        }
        return true;
    }

    static SecurityIdentifier? Owner(string path) => (Owners.Value ?? RealOwners).Get(path);

    // Test seam: a test host cannot elevate, so a test stands in the owners an elevated token gives its new files.
    internal interface IOwners
    {
        SecurityIdentifier? Get(string path);
        void Set(string path, SecurityIdentifier owner);
    }

    internal static readonly AsyncLocal<IOwners?> Owners = new();

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    sealed class FileOwners : IOwners
    {
        public SecurityIdentifier? Get(string path) =>
            new FileInfo(path).GetAccessControl(AccessControlSections.Owner).GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier;

        public void Set(string path, SecurityIdentifier owner)
        {
            var file = new FileInfo(path);
            var security = file.GetAccessControl(AccessControlSections.Owner);
            security.SetOwner(owner);
            file.SetAccessControl(security);
        }
    }

    static readonly IOwners RealOwners = OperatingSystem.IsWindows() ? new FileOwners() : null!;

    static string Hash(string path)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        return Convert.ToHexStringLower(SHA256.HashData(file));
    }
}
