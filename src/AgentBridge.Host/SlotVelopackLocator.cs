using System.Runtime.Versioning;
using Velopack;
using Velopack.Locators;
using Velopack.Logging;

namespace AgentBridge.Host;

// D3b of update-coordinator.md (U3 of #6637): the installed identity of a process running from an immutable slot
// (root\slots\<version>-<sha256>\). Package, channel and app id stay the legacy installation's (its retained
// root\current manifest), while the version and content are the running slot's own, never the latest pointer's: a slot
// still running after a newer one was published reports what it is. Anything else running gets Velopack's own locator.
// A slot name that does not parse, or linked ancestry, fails closed rather than passing for an uninstalled copy.
// Not used by the app or host until D3c wires it behind the activation setting.
[SupportedOSPlatform("windows")]
public sealed class SlotVelopackLocator : WindowsVelopackLocator
{
    readonly IProcessImpl? actual;
    readonly string? content, entry;
    readonly SemanticVersion? version;

    SlotVelopackLocator(IProcessImpl process, IVelopackLogger log, string root, string content, string entry, SemanticVersion version)
        : base(new LegacyProcess(process, Path.Combine(root, "current", entry)), log)
    {
        if (!string.Equals(base.RootAppDir, root, StringComparison.OrdinalIgnoreCase) || base.CurrentlyInstalledVersion is null || base.AppId != "AgentBridgeApp")
        {
            throw new InvalidDataException("Slot installation has no matching retained legacy manifest.");
        }
        (actual, this.content, this.entry, this.version) = (process, content, entry, version);
    }

    public static IVelopackLocator Create(IProcessImpl? process = null, IVelopackLogger? log = null)
    {
        log ??= new NullVelopackLogger();
        process ??= new DefaultProcessImpl(log);
        var path = Path.GetFullPath(process.GetCurrentProcessPath());
        var content = new DirectoryInfo(Path.GetDirectoryName(path)!);
        if (!string.Equals(content.Parent?.Name, "slots", StringComparison.OrdinalIgnoreCase)) { return new WindowsVelopackLocator(process, log); }
        var name = content.Name;
        var dash = name.LastIndexOf('-');
        // SlotPreparation's name: the version, then the package's lowercase SHA-256 (also for a SHA-1 feed).
        if (dash <= 0 || name.Length - dash - 1 != 64 || !name[(dash + 1)..].All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f')
            || !SemanticVersion.TryParse(name[..dash], out var version)
            || Path.GetFileName(path) is not ("AgentBridge.exe" or "agent-bridge-host.exe" or "agent-bridge-hostw.exe"))
        {
            throw new InvalidDataException("Malformed running slot identity.");
        }
        for (var directory = content; directory is not null; directory = directory.Parent)
        {
            if ((directory.Attributes & FileAttributes.ReparsePoint) != 0) { throw new InvalidDataException("Slot locator refuses linked installation ancestry."); }
        }
        return new SlotVelopackLocator(process, log, content.Parent!.Parent!.FullName, content.FullName, Path.GetFileName(path), version);
    }

    public override string? AppContentDir => content ?? base.AppContentDir;
    public override SemanticVersion? CurrentlyInstalledVersion => version ?? base.CurrentlyInstalledVersion;
    public override IProcessImpl Process => actual ?? base.Process;
    public override string? ThisExeRelativePath => entry ?? base.ThisExeRelativePath;

    // The base locator finds the root and reads the legacy manifest as if this process ran from root\current.
    sealed class LegacyProcess(IProcessImpl process, string legacyPath) : IProcessImpl
    {
        public string GetCurrentProcessPath() => legacyPath;
        public uint GetCurrentProcessId() => process.GetCurrentProcessId();
        public void StartProcess(string file, IEnumerable<string> args, string workingDirectory, bool silent) => process.StartProcess(file, args, workingDirectory, silent);
        public void Exit(int code) => process.Exit(code);
    }
}
