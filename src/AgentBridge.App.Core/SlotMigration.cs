using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using AgentBridge.Local;

namespace AgentBridge.App.Core;

public sealed class SlotMigration
{
    readonly string root, runtime;
    readonly Func<Stream, string?>? metadata;
    static readonly JsonSerializerOptions Json = new() { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow };
    public SlotMigration(string root, string runtime) : this(root, runtime, null) { }
    internal SlotMigration(string root, string runtime, Func<Stream, string?>? metadata)
    { this.root = Path.GetFullPath(root); this.runtime = runtime; this.metadata = metadata; }

    public SlotPointer.Target Activate(string package, string version, PackageDigest digest,
        Action? beforeCommit = null, CancellationToken cancel = default)
    {
        cancel.ThrowIfCancellationRequested();
        var packages = Path.Combine(root, "packages");
        SlotPreparation.NoLinks(packages);
        Directory.CreateDirectory(packages);
        var gate = Path.Combine(packages, ".velopack_lock");
        SlotPreparation.NoLinks(gate);
        using var writer = File.Open(gate, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        // Under the install lock that turning slots off also holds (#7820): an apply admitted before that cannot then
        // publish a slot over it.
        if (!SlotActivation.IsOn(root)) { throw new InvalidOperationException("slots were turned off; no slot is activated"); }
        var target = Prepare(package, version, digest);
        new SlotPointer(root).Publish(target, () => { beforeCommit?.Invoke(); cancel.ThrowIfCancellationRequested(); });
        return target;
    }

    public SlotPointer.Target Prepare(string package, string version, PackageDigest digest, Action<string>? checkpoint = null)
    {
        if (digest is not { Hex: not null } || digest.Hex.Length != (digest.Algorithm switch
            { PackageDigest.Sha256 => 64, PackageDigest.Sha1 => 40, _ => -1 }) || !digest.Hex.All(Uri.IsHexDigit))
        { throw new InvalidDataException("Invalid migration package digest."); }
        SlotPreparation.NoLinks(root);
        SlotPreparation.NoLinks(package = Path.GetFullPath(package));
        using var source = DownloadMark.Hold(package, digest)
            ?? throw new PackageMismatchException("Migration package differs from the verified release.");
        digest = new(PackageDigest.Sha256, Convert.ToHexString(SHA256.HashData(source)));
        var gate = Path.Combine(root, ".migration.lock");
        SlotPreparation.NoLinks(gate);
        using var writer = new FileStream(gate, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var cache = Path.Combine(root, "packages");
        SlotPreparation.NoLinks(cache);
        Directory.CreateDirectory(cache);
        var name = $"slot-{digest.Algorithm}-{digest.Hex.ToLowerInvariant()}.nupkg";
        Copy(source, Path.Combine(cache, name), digest);
        version = UpdateVersions.Identity(version) ?? throw new InvalidDataException("Missing migration release identity.");
        var target = new SlotPointer.Target(SlotPreparation.Prepare(root, version, Path.Combine(cache, name),
            digest, UpdateVersions.Identity), "packages/" + name);
        var pointers = new SlotPointer(root);
        using var prepared = pointers.Pin(target);
        using (var candidate = Image(prepared)) { }
        var ledger = Path.Combine(root, "stable-entry.json");
        SlotPreparation.NoLinks(ledger);
        SlotPointer.Target origin;
        if (File.Exists(ledger)) { origin = Ledger(ledger); }
        else
        {
            origin = target;
            var bytes = JsonSerializer.SerializeToUtf8Bytes(origin, Json);
            using var input = new MemoryStream(bytes, writable: false);
            Copy(input, ledger, new(PackageDigest.Sha256, Convert.ToHexString(SHA256.HashData(bytes))));
        }
        checkpoint?.Invoke("ledger");
        // The first verified bootstrap stays immutable while root images may be running.
        using var retained = pointers.Pin(origin);
        using var image = Image(retained);
        var imageDigest = new PackageDigest(PackageDigest.Sha256, Convert.ToHexString(SHA256.HashData(image)));
        Copy(image, Path.Combine(root, "agent-bridge-hostw.exe"), imageDigest);
        checkpoint?.Invoke("host-alias");
        Copy(image, Path.Combine(root, "AgentBridge.exe"), imageDigest,
            replaceLegacy: !File.Exists(Path.Combine(root, "active-slot.json")));
        checkpoint?.Invoke("app-alias");
        return target;
    }

    static SlotPointer.Target Ledger(string ledger)
    {
        using var file = new FileStream(ledger, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (file.Length is <= 0 or > 8192) { throw new InvalidDataException("Invalid bootstrap provenance size."); }
        using var document = JsonDocument.Parse(file, new() { AllowDuplicateProperties = false, MaxDepth = 8 });
        var origin = document.RootElement.Deserialize<SlotPointer.Target>(Json) ?? throw new InvalidDataException("Missing bootstrap provenance.");
        SlotPointer.CheckReference(origin);
        return origin;
    }

    // #7990: an installation activated by an older release keeps the root aliases of its first bootstrap (the ledger),
    // which lack the stable entry's repair and fallback (#7822, slot-repair-v1). Older: slots are in use, the running
    // slot's hostw carries slot-repair-v1, and an alias is missing, lacks it, or differs from the ledger's image (an
    // interrupted re-bootstrap) or the ledger cannot be read. It says so in the update banner; it never trusts an image.
    public bool Older(string installedHostw)
    {
        try
        {
            using var installed = new FileStream(installedHostw, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (!CoordinatorImage.HasSlotRepairV1(installed, metadata)) { return false; }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException) { return false; }
        if (!File.Exists(Path.Combine(root, "stable-entry.json")) || !File.Exists(Path.Combine(root, "active-slot.json"))) { return false; }
        try
        {
            var origin = Ledger(Path.Combine(root, "stable-entry.json"));
            byte[] expected;
            using (var image = File.OpenRead(Path.Combine(root, origin.Slot.RelativePath, "agent-bridge-hostw.exe"))) { expected = SHA256.HashData(image); }
            foreach (var name in Aliases)
            {
                using var alias = new FileStream(Path.Combine(root, name), FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                if (!CoordinatorImage.HasSlotRepairV1(alias, metadata)) { return true; }
                alias.Position = 0;
                if (!SHA256.HashData(alias).AsSpan().SequenceEqual(expected)) { return true; }
            }
            return false;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or JsonException) { return true; }
    }

    static readonly string[] Aliases = ["agent-bridge-hostw.exe", "AgentBridge.exe"];
    static string Refused(string why, string action) => $"{why}. {action}.";
    static string Reinstall => $"Reinstall {AgentBridge.Protocol.Product.Name} from its installer";

    // #7990: the one supported re-bootstrap, only for a person's press. The root aliases and the ledger come from the
    // active slot through the checks a normal update's preparation makes (Pin: the digest-checked cached package and every
    // payload file; Image: the closed bundle and its markers), never weaker. Refused, naming the one action, while an
    // install holds the lock, an update transaction is recorded or unreadable, a host that holds state (or its launcher)
    // runs from this installation (stateHolder), or the pointer, the ledger or an alias cannot be proven: an alias must be
    // the ledger's verified image or already the new one. A running alias is never overwritten: each is renamed aside once
    // its verified replacement is staged and put back if the replacement does not verify. The ledger is rewritten last, so
    // an interrupted run is still Older and pressing again finishes it. Profile, store and session state are never touched.
    // Null once done, or when there was nothing to do; otherwise why not.
    public string? Rebootstrap(Func<string?> stateHolder, Func<string?>? guard = null, Action<string>? checkpoint = null)
    {
        if ((guard ?? LifecycleGuard.Refusal)() is { } who) { return Refused($"startup files are updated only by a person ({who})", "Update them from the app yourself"); }
        try
        {
            SlotPreparation.NoLinks(root);
            var packages = Path.Combine(root, "packages");
            SlotPreparation.NoLinks(packages);
            Directory.CreateDirectory(packages);
            var gate = Path.Combine(packages, ".velopack_lock");
            SlotPreparation.NoLinks(gate);
            FileStream install;
            try { install = new FileStream(gate, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException) { return Refused("an update is being installed", "Try again once it is done"); }
            using (install)
            {
                var migration = Path.Combine(root, ".migration.lock");
                SlotPreparation.NoLinks(migration);
                using var writer = new FileStream(migration, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                try { if (new UpdateTransaction(root).Read() is not null) { return Refused("an update is under way", "Try again once it is done"); } }
                catch (Exception e) when (e is InvalidDataException or JsonException)
                { return Refused("the update record can't be read, so an update may be under way", "Try again once it is done"); }
                if (stateHolder() is { } running) { return Refused(running, "Stop the host in Settings, then try again"); }
                var ledger = Path.Combine(root, "stable-entry.json");
                SlotPreparation.NoLinks(ledger);
                var pointers = new SlotPointer(root);
                using var active = pointers.Read();
                if (active is null || !File.Exists(ledger)) { return Refused("this installation doesn't run from slots", "Install the next update, then try again"); }
                SlotPointer.Target origin;
                try { origin = Ledger(ledger); }
                catch (Exception e) when (e is InvalidDataException or JsonException)
                { return Refused("the record of this installation's startup files can't be read", Reinstall); }
                using var image = Image(active);
                PackageDigest previous;
                bool repairs;
                using (var retained = pointers.Pin(origin))
                using (var old = File.OpenRead(retained.EntryPoint("agent-bridge-hostw.exe")))
                { previous = new(PackageDigest.Sha256, Convert.ToHexString(SHA256.HashData(old))); repairs = CoordinatorImage.HasSlotRepairV1(old, metadata); }
                // A current bootstrap stays as it is: later targets never replace root images that are already current.
                if (repairs && Aliases.All(name => previous.Matches(Path.Combine(root, name)))) { return null; }
                if (!CoordinatorImage.HasSlotRepairV1(image, metadata)) { return Refused("the installed release has no newer startup files", "Install the next update, then try again"); }
                image.Position = 0;
                var digest = new PackageDigest(PackageDigest.Sha256, Convert.ToHexString(SHA256.HashData(image)));
                foreach (var name in Aliases)
                {
                    var alias = Path.Combine(root, name);
                    SlotPreparation.NoLinks(alias);
                    if (File.Exists(alias))
                    {
                        using var existing = new FileStream(alias, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                        if (digest.Matches(existing)) { continue; }
                        existing.Position = 0;
                        if (!previous.Matches(existing)) { return Refused("this installation's startup files differ from their record", Reinstall); }
                    }
                    Swap(image, alias, digest);
                    checkpoint?.Invoke(name);
                }
                if (origin != active.Target)
                {
                    var bytes = JsonSerializer.SerializeToUtf8Bytes(active.Target, Json);
                    var staging = Path.Combine(root, ".bootstrap-" + Guid.NewGuid().ToString("N") + ".tmp");
                    try
                    {
                        using (var output = new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { output.Write(bytes); output.Flush(flushToDisk: true); }
                        File.Move(staging, ledger, overwrite: true);
                    }
                    finally { File.Delete(staging); }
                }
                checkpoint?.Invoke("ledger");
                return null;
            }
        }
        catch (Exception e) when (e is InvalidDataException or JsonException or PackageMismatchException)
        { return Refused($"the installed release can't be verified against its package ({e.Message})", Reinstall); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        { return Refused($"a startup file couldn't be checked or replaced ({e.Message})", "Restart Windows, then try again"); }
    }

    // A running image cannot be overwritten but can be renamed: the verified copy is staged beside the alias first, the
    // alias set aside, the copy moved in and checked again, and the old alias put back if that fails. Only once the new
    // alias verifies are its aside copies removed, except one something still runs, which a later re-bootstrap removes.
    static void Swap(Stream source, string alias, PackageDigest digest)
    {
        var folder = Path.GetDirectoryName(alias)!;
        var staging = Path.Combine(folder, ".bootstrap-" + Guid.NewGuid().ToString("N") + ".tmp");
        var prefix = $".bootstrap-previous-{Path.GetFileName(alias)}-";
        var aside = Path.Combine(folder, prefix + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            source.Position = 0;
            using (var output = new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { source.CopyTo(output); output.Flush(flushToDisk: true); }
            if (!digest.Matches(staging)) { throw new PackageMismatchException("Bootstrap copy differs from its verified source."); }
            var had = File.Exists(alias);
            if (had) { File.Move(alias, aside); }
            try
            {
                File.Move(staging, alias);
                if (!digest.Matches(alias)) { throw new PackageMismatchException("Bootstrap alias differs from its verified source."); }
            }
            catch
            {
                if (had) { File.Delete(alias); File.Move(aside, alias); }
                throw;
            }
        }
        finally { File.Delete(staging); }
        foreach (var old in Directory.EnumerateFiles(folder, prefix + "*.tmp"))
        {
            try { File.Delete(old); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    FileStream Image(SlotPointer.Snapshot slot)
    {
        var image = File.OpenRead(slot.EntryPoint("agent-bridge-hostw.exe"));
        try
        {
            var digest = new PackageDigest(PackageDigest.Sha256, Convert.ToHexString(SHA256.HashData(image)));
            HostwBundle.Verify(image, digest, runtime);
            CoordinatorImage.RequireSlotApplyV1(image, metadata);
            image.Position = 0;
            return image;
        }
        catch { image.Dispose(); throw; }
    }

    static void Copy(Stream source, string destination, PackageDigest digest, bool replaceLegacy = false)
    {
        SlotPreparation.NoLinks(destination);
        if (File.Exists(destination))
        {
            using var existing = new FileStream(destination, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (digest.Matches(existing)) { return; }
            if (!replaceLegacy) { throw new InvalidDataException("Existing bootstrap/cache differs from verified provenance."); }
        }
        var staging = Path.Combine(Path.GetDirectoryName(destination)!, ".bootstrap-" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            source.Position = 0;
            using (var output = new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                source.CopyTo(output);
                output.Flush(flushToDisk: true);
            }
            if (!digest.Matches(staging)) { throw new PackageMismatchException("Bootstrap/cache copy differs from its verified source."); }
            SlotPreparation.NoLinks(destination);
            if (replaceLegacy && File.Exists(destination)) { File.Replace(staging, destination, null); }
            else { File.Move(staging, destination); }
        }
        finally { File.Delete(staging); }
    }
}
