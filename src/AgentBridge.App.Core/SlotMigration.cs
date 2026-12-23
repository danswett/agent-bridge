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

    // Staging for a host-only switch (U4): under the package writer's lock and Velopack's install lock, deferred while a
    // writer intent or a transaction is pending (WriterIntent.StagerMustYield); both are let go before the switch is asked
    // for, since the observer takes the writer's lock to admit it. Refused while slots are off, checked under the install
    // lock that turning slots off also holds (#7820), as Activate does. The staged slot comes back pinned (its package and
    // payload leased), so SlotPrune cannot delete it once the locks are let go; the caller holds it until the switch ends.
    public Staged Stage(string package, string version, PackageDigest digest, TimeSpan wait)
    {
        var intents = new WriterIntent(root);
        using var held = intents.Lock(wait) ?? throw new StagingDeferredException("the package lock is held");
        if (intents.StagerMustYield(held)) { throw new StagingDeferredException("an update is pending"); }
        var packages = Path.Combine(root, "packages");
        SlotPreparation.NoLinks(packages);
        Directory.CreateDirectory(packages);
        var gate = Path.Combine(packages, ".velopack_lock");
        SlotPreparation.NoLinks(gate);
        using var installer = File.Open(gate, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        if (!SlotActivation.IsOn(root)) { throw new InvalidOperationException("slots were turned off; no slot is staged"); }
        var target = Prepare(package, version, digest);
        return new(target, new SlotPointer(root).Pin(target));
    }

    // A staged slot and the pin that keeps it from being pruned; disposing lets the pin go.
    public sealed class Staged(SlotPointer.Target target, IDisposable pin) : IDisposable
    {
        public SlotPointer.Target Target { get; } = target;
        public void Dispose() => pin.Dispose();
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
        var name = $"slot-{digest.Algorithm}-{digest.Hex.ToLowerInvariant()}{Kept}";
        // Room for the cached package and its slot before either is written (#6842); SlotPreparation checks again.
        if (!File.Exists(Path.Combine(cache, name))) { SlotDiskBudget.Check(root, source.Length + SlotDiskBudget.Expanded(source)); }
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
        // The first verified bootstrap stays immutable while root images may be running. Its package may be gone (a
        // download's sweep, Dec 18, 2026): its slot is then held to its kept verification, so the update still installs.
        using var retained = pointers.PinOrVerified(origin);
        using var image = Image(retained);
        var imageDigest = new PackageDigest(PackageDigest.Sha256, Convert.ToHexString(SHA256.HashData(image)));
        Copy(image, Path.Combine(root, "agent-bridge-hostw.exe"), imageDigest);
        checkpoint?.Invoke("host-alias");
        Copy(image, Path.Combine(root, "AgentBridge.exe"), imageDigest,
            replaceLegacy: !File.Exists(Path.Combine(root, "active-slot.json")));
        checkpoint?.Invoke("app-alias");
        return target;
    }

    // Velopack's download ends by deleting every *.nupkg in packages\ but the one it fetched (UpdateManager's
    // CleanPackagesExcept, 1.2.161), and a slot's cached package was one (Dec 18, 2026: the active slot could then be
    // neither verified nor repaired, and no update installed). Cached packages keep this extension instead, in the same
    // folder: a root alias is the first bootstrap's image for good, and takes only packages/<name> from a pointer.
    internal const string Kept = ".slotpkg";

    // Before a download: every package the pointer (current, previous) or the ledger still names as *.nupkg is copied
    // to its kept name, checked against the slot's digest, and only then is what names it replaced (the pointer as it is
    // published, the ledger by rename), so each names a file that is there whenever this stops. The old file is left for
    // the sweep. A copy an earlier run made is taken up even after the old file went. Locks in the order Activate takes
    // them, and nothing takes them in another: packages\.velopack_lock (the committer's, so no commit records an old
    // name meanwhile), .migration.lock, then the pointer's writer lock (SlotPointer.Relocate), which is held only for
    // the replace: copies and digests come before it. Null when nothing a sweep could take is left, or the pointer
    // can't be read at all; otherwise why nothing may be downloaded now, said to the person and logged.
    internal const string Unfinished = "an earlier update is recorded as unfinished (update-txn.json in the installation folder), or its record can't be read. Nothing in this release finishes or clears that record, so nothing is downloaded until the app is reinstalled from its Setup";
    public static string? Relocate(string root, Action<string>? log = null, Action<string>? checkpoint = null)
    {
        root = Path.GetFullPath(root);
        var pointers = new SlotPointer(root);
        var ledger = Path.Combine(root, "stable-entry.json");
        string Refused(string why) { log?.Invoke($"slot packages: not moved out of the downloader's reach yet ({why})"); return why; }
        string At(SlotPointer.Target target, string extension) =>
            Path.Combine(root, Path.ChangeExtension(target.Package, extension).Replace('/', Path.DirectorySeparatorChar));
        FileStream Gate(string file) { SlotPreparation.NoLinks(file); return new FileStream(file, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        SlotPointer.Target Moved(SlotPointer.Target target)
        {
            if (!target.Package.EndsWith(".nupkg", StringComparison.OrdinalIgnoreCase)) { return target; }
            var kept = At(target, Kept);
            SlotPreparation.NoLinks(kept);
            if (!target.Slot.Digest.Matches(kept))
            {
                // Not there: nothing to keep. One that is there but can't be opened or read (a scanner's or a backup's
                // hold, access denied) is not gone: that failure goes up, and nothing is downloaded this time (#8385).
                FileStream source;
                try { source = new FileStream(At(target, ".nupkg"), FileMode.Open, FileAccess.Read, FileShare.Read); }
                catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return target; }
                using var held = source;
                if (!target.Slot.Digest.Matches(source)) { log?.Invoke($"slot packages: {target.Package} is no longer its slot's bytes, so it is not kept"); return target; }
                SlotDiskBudget.Check(root, source.Length);
                Copy(source, kept, target.Slot.Digest, replaceLegacy: true);
                checkpoint?.Invoke("copied");
            }
            return target with { Package = Path.ChangeExtension(target.Package, Kept) };
        }
        try
        {
            SlotPreparation.NoLinks(ledger);
            SlotPointer.Target[]? Named()
            {
                try { return [.. pointers.Targets(), .. File.Exists(ledger) ? new[] { Ledger(ledger) } : []]; }
                catch (Exception e) when (SlotPointer.Damaged(e) || e is JsonException)
                { log?.Invoke($"slot packages: not looked at, the pointer or ledger can't be read ({e.Message})"); return null; }
            }
            bool Exposed(SlotPointer.Target[] named) => named.Any(t => t.Package.EndsWith(".nupkg", StringComparison.OrdinalIgnoreCase)
                && (File.Exists(At(t, ".nupkg")) || File.Exists(At(t, Kept))));
            // A cheap first look, so a check with nothing to move takes no lock; what is moved is decided under them.
            var named = Named();
            if (named is null || !Exposed(named)) { return Rebind(named); }
            checkpoint?.Invoke("looked");
            using var install = Gate(Path.Combine(root, "packages", ".velopack_lock"));
            using var writer = Gate(Path.Combine(root, ".migration.lock"));
            try { if (new UpdateTransaction(root).Read() is not null) { return Refused(Unfinished); } }
            catch (Exception e) when (e is InvalidDataException or JsonException) { return Refused(Unfinished); }
            var locked = Named();
            if (locked is null || !Exposed(locked)) { return Rebind(locked); }
            var moved = locked.Distinct().ToDictionary(t => t, Moved);
            // The pointer's writer lock is not held until the replace: a target published meanwhile is not moved, so
            // this refuses rather than leave the sweep a package the pointer names.
            pointers.Relocate(t => moved.TryGetValue(t, out var to) ? to
                : t.Package.EndsWith(".nupkg", StringComparison.OrdinalIgnoreCase)
                    ? throw new IOException("the pointer changed while its packages were moved") : t);
            checkpoint?.Invoke("pointer");
            if (File.Exists(ledger) && moved.TryGetValue(Ledger(ledger), out var origin) && origin != Ledger(ledger)) { WriteLedger(root, origin); }
            if (moved.Any(m => m.Key != m.Value)) { log?.Invoke("slot packages: moved out of the downloader's reach"); }
            return Rebind(moved.Values.ToArray());
        }
        catch (Exception e) when (SlotPointer.Damaged(e) || e is JsonException)
        { return Refused($"the installed slot's package could not be put out of the downloader's reach just now ({e.Message}); the next check tries again"); }

        // #8485: a slot's kept verification is bound to the package name, so it follows the move (also one a stopped run made).
        string? Rebind(SlotPointer.Target[]? named)
        {
            foreach (var target in (named ?? []).Distinct()) { pointers.Rebind(target); }
            return null;
        }
    }

    static void WriteLedger(string root, SlotPointer.Target target)
    {
        var staging = Path.Combine(root, ".bootstrap-" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            using (var output = new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            { output.Write(JsonSerializer.SerializeToUtf8Bytes(target, Json)); output.Flush(flushToDisk: true); }
            File.Move(staging, Path.Combine(root, "stable-entry.json"), overwrite: true);
        }
        finally { File.Delete(staging); }
    }

    internal static SlotPointer.Target Ledger(string ledger)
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
    // interrupted re-bootstrap) or the ledger is missing or cannot be read. It says so in the update banner; it never trusts an image.
    public bool Older(string installedHostw)
    {
        try
        {
            using var installed = new FileStream(installedHostw, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (!CoordinatorImage.HasSlotRepairV1(installed, metadata)) { return false; }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException) { return false; }
        if (!File.Exists(Path.Combine(root, "active-slot.json"))) { return false; }
        if (!File.Exists(Path.Combine(root, "stable-entry.json"))) { return true; }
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
    const string StartupLock = ".startup.lock";

    // #7990: a slot launcher holds it shared until it ends; Rebootstrap alone from its holder check through the swap, so no host
    // starts unseen. A launcher waits out a press, then starts anyway (logged), never a host left down. Null outside a slot.
    public static FileStream? HoldForStart(string payload, TimeSpan wait, Action<string>? log = null)
    {
        var until = DateTime.UtcNow + wait;
        try
        {
            if (SlotEntry.RootForPayload(payload) is not { } root) { return null; }
            var file = Path.Combine(root, StartupLock);
            SlotPreparation.NoLinks(file);
            while (true)
            {
                try { return new FileStream(file, FileMode.OpenOrCreate, FileAccess.Read, FileShare.ReadWrite); }
                catch (IOException) when (DateTime.UtcNow < until) { Thread.Sleep(100); }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException)
        { log?.Invoke($"started without the startup lock: {e.Message}"); return null; }
    }
    static string Refused(string why, string action) => $"{why}. {action}.";
    static string Reinstall => $"Reinstall {AgentBridge.Protocol.Product.Name} from its installer";

    // #7990: the one supported re-bootstrap, only for a person's press. The root aliases and the ledger come from the
    // active slot through the checks a normal update's preparation makes (Pin: the digest-checked cached package and every
    // payload file; Image: the closed bundle and its markers), never weaker. Refused, naming the one action, while an
    // install holds the lock, an update transaction is recorded or unreadable, a launcher holds the startup lock or a host
    // that holds state (or its launcher) runs from this installation (stateHolder), or the pointer, the ledger or an alias
    // cannot be proven: each alias must be the ledger's verified image or already the new one, whatever lies beside it. A running alias is never overwritten: each is renamed aside once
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
                var startupLock = Path.Combine(root, StartupLock); SlotPreparation.NoLinks(startupLock); FileStream starts;
                try { starts = new FileStream(startupLock, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
                catch (IOException) { return Refused("a bridge host runs or is starting from this installation", "Stop the host in Settings, then try again"); }
                using var _ = starts;
                if (stateHolder() is { } running) { return Refused(running, "Stop the host in Settings, then try again"); }
                var ledger = Path.Combine(root, "stable-entry.json");
                SlotPreparation.NoLinks(ledger);
                var pointers = new SlotPointer(root);
                using var active = pointers.Read();
                if (active is null) { return Refused("this installation doesn't run from slots", "Install the next update, then try again"); }
                if (!File.Exists(ledger)) { return Refused("the record of this installation's startup files is missing", "Install the next update, then try again"); }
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
                        // A backup beside it proves only what the backup holds, never what the alias is.
                        if (!previous.Matches(existing)) { return Refused("this installation's startup files differ from their record", Reinstall); }
                    }
                    Swap(image, alias, digest);
                    checkpoint?.Invoke(name);
                }
                if (origin != active.Target) { WriteLedger(root, active.Target); }
                checkpoint?.Invoke("ledger");
                return null;
            }
        }
        catch (Exception e) when (e is InvalidDataException or JsonException or PackageMismatchException)
        { return Refused($"the installed release can't be verified against its package ({e.Message})", Reinstall); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        { return Refused($"a startup file couldn't be checked or replaced ({e.Message})", "Restart Windows, then try again"); }
    }

    // A running image cannot be overwritten but can be renamed, and File.Replace (ReplaceFile) renames it to its backup
    // and the verified copy into its name in one step, so the alias is always the old image or the verified new one. The
    // names beside it are fixed (<alias>.rebootstrap-new, <alias>.rebootstrap-old) so a later press or the stable entry
    // (RestoreAliases) can find what an interrupted swap left. A copy that does not verify once in place is replaced by
    // the old image again, never deleted first; a replace that lost the alias (ERROR_UNABLE_TO_MOVE_REPLACEMENT_2) puts
    // the backup back. Sharing violations (a scanner) are retried a few times. The old image is removed once the new one
    // verifies, unless it still runs.
    internal Action<string, string, string> replace = (staged, alias, backup) => File.Replace(staged, alias, backup, ignoreMetadataErrors: true);
    internal Action<string, string> move = (from, to) => File.Move(from, to);

    void Swap(Stream source, string alias, PackageDigest digest)
    {
        var staging = alias + ".rebootstrap-new";
        var aside = alias + ".rebootstrap-old";
        SlotPreparation.NoLinks(staging);
        SlotPreparation.NoLinks(aside);
        Retry(() => File.Delete(staging), () => File.Exists(staging));
        // One that still runs from an earlier press cannot be a backup again; it is renamed out of the way.
        if (File.Exists(aside))
        {
            try { File.Delete(aside); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { File.Move(aside, aside + "-" + Guid.NewGuid().ToString("N") + ".tmp"); }
        }
        try
        {
            source.Position = 0;
            using (var output = new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { source.CopyTo(output); output.Flush(flushToDisk: true); }
            if (!digest.Matches(staging)) { throw new PackageMismatchException("Bootstrap copy differs from its verified source."); }
            if (!File.Exists(alias)) { Retry(() => move(staging, alias), () => File.Exists(staging) && !File.Exists(alias)); }
            else
            {
                try { Retry(() => replace(staging, alias, aside), () => File.Exists(staging) && File.Exists(alias)); }
                catch when (!File.Exists(alias) && File.Exists(aside)) { Retry(() => move(aside, alias), () => File.Exists(aside) && !File.Exists(alias)); throw; }
            }
            if (!digest.Matches(alias))
            {
                if (File.Exists(aside)) { Retry(() => replace(aside, alias, staging), () => File.Exists(aside) && File.Exists(alias)); }
                throw new PackageMismatchException("Bootstrap alias differs from its verified source.");
            }
        }
        finally { Quietly(() => File.Delete(staging)); }
        Quietly(() => File.Delete(aside));
        foreach (var old in Directory.EnumerateFiles(Path.GetDirectoryName(alias)!, Path.GetFileName(aside) + "-*.tmp")) { Quietly(() => File.Delete(old)); }
    }

    static void Retry(Action act, Func<bool> unchanged)
    {
        for (var attempt = 1; ; attempt++)
        {
            try { act(); return; }
            catch (IOException e) when (e is not (FileNotFoundException or DirectoryNotFoundException) && attempt < 5 && unchanged()) { Thread.Sleep(100 * attempt); }
        }
    }

    static void Quietly(Action act)
    {
        try { act(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    // #7990: from the root stable entry, before anything else. An alias that an interrupted swap left missing is put back
    // from what it left beside it, only when that is the image the ledger records or the running root launcher's own
    // (both aliases are copies of one image); anything else is left for the person's Update startup files.
    public static void RestoreAliases(string root, string runningImage, Action<string>? log = null)
    {
        var missing = Aliases.Where(name => !File.Exists(Path.Combine(root, name))).ToList();
        if (missing.Count == 0 || !File.Exists(Path.Combine(root, "stable-entry.json"))) { return; }
        var known = new List<PackageDigest>();
        foreach (var image in new[] { Path.Combine(root, Ledger(Path.Combine(root, "stable-entry.json")).Slot.RelativePath, "agent-bridge-hostw.exe"), runningImage })
        {
            if (!File.Exists(image)) { continue; }
            using var file = new FileStream(image, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            known.Add(new(PackageDigest.Sha256, Convert.ToHexString(SHA256.HashData(file))));
        }
        foreach (var name in missing)
        {
            var alias = Path.Combine(root, name);
            var left = new[] { alias + ".rebootstrap-old", alias + ".rebootstrap-new" }
                .Concat(Directory.EnumerateFiles(root, name + ".rebootstrap-old-*.tmp"));
            foreach (var candidate in left)
            {
                SlotPreparation.NoLinks(candidate);
                if (!File.Exists(candidate) || !known.Any(d => d.Matches(candidate))) { continue; }
                File.Move(candidate, alias);
                log?.Invoke($"stable-entry restored {name} from {Path.GetFileName(candidate)}");
                break;
            }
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

public sealed class StagingDeferredException(string message) : IOException("staging-deferred: " + message);
