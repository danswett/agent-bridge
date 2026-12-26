using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using AgentBridge.Local;

namespace AgentBridge.App.Core;

// D1 of #2869: the disabled pointer primitive. Nothing in the app, host or launcher calls it.
public sealed class SlotPointer(string root)
{
    public sealed record Target(SlotPreparation.Prepared Slot, string Package);
    // Every pointer change carries a strictly newer generation, so a reader that saw one can tell it changed.
    sealed record State(Target Current, Target? Previous, long Generation);
    sealed record StateLease(State State, FileStream File) : IDisposable { public void Dispose() => File.Dispose(); }
    readonly string root = Path.GetFullPath(root);
    string Pointer => Path.Combine(root, "active-slot.json");
    // The highest generation ever published, kept when a rollback restores the legacy layout (no pointer), so a later
    // publication never reuses one (no-restart-update-architecture.md section 5 step 7).
    string HighWaterFile => Path.Combine(root, "slot-generation.json");
    sealed record HighWaterMark(long Generation);
    static readonly JsonSerializerOptions Json = new() { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow };

    public sealed class Snapshot : IDisposable
    {
        internal readonly List<IDisposable> Held = [];
        public Target Target { get; }
        public string Directory { get; }
        public long? Generation { get; internal set; }
        internal Snapshot(Target target, string directory) { Target = target; Directory = directory; }
        public string EntryPoint(string name) =>
            name is "AgentBridge.exe" or "agent-bridge-host.exe" or "agent-bridge-hostw.exe"
                ? Path.Combine(Directory, name) : throw new InvalidDataException("Unknown slot entry point.");
        public void Dispose()
        {
            for (var i = Held.Count - 1; i >= 0; i--) { Held[i].Dispose(); }
            Held.Clear();
        }
    }

    public Snapshot? Read()
    {
        var held = LoadState();
        if (held is null) { return null; }
        try
        {
            var snapshot = Pin(held.State.Current);
            snapshot.Held.Add(held);
            snapshot.Generation = held.State.Generation;
            return snapshot;
        }
        catch { held.Dispose(); throw; }
    }

    // Launch reads (#7822): a slot that fails validation is extracted again from its digest-checked package, and an
    // unusable active slot falls back to the previous one. The coordinator keeps the strict Read above.
    internal Snapshot? Read(Action<string>? log)
    {
        var held = LoadState();
        if (held is null) { return null; }
        try
        {
            Snapshot snapshot;
            try { snapshot = Restore(held.State.Current, log); }
            // A busy active package is not an unusable slot: the launch waits for it (SlotEntry), never starts Previous (#8570).
            catch (Exception e) when (Damaged(e) && Busy(held.State.Current))
            { throw new PackageMismatchException($"Slot package busy: {e.Message}"); }
            catch (Exception e) when (Damaged(e) && held.State.Previous is { } previous)
            {
                log?.Invoke($"stable-entry fallback: active slot {held.State.Current.Slot.Version} is unusable "
                    + $"({e.GetType().Name}: {e.Message}); starting previous slot {previous.Slot.Version}");
                snapshot = Restore(previous, log);
            }
            snapshot.Held.Add(held);
            snapshot.Generation = held.State.Generation;
            return snapshot;
        }
        catch { held.Dispose(); throw; }
    }

    internal static bool Damaged(Exception e) => e is InvalidDataException or IOException or UnauthorizedAccessException;

    // Pin, or once the slot fails validation, extract it again from its package and pin that. Repairs of one slot are
    // serialized and hold it pinned before the lock is let go, so no later repair moves a healthy slot aside.
    internal Snapshot Restore(Target target, Action<string>? log)
    {
        try { return Launch(target, log); }
        catch (Exception e) when (Damaged(e))
        {
            using var owner = RepairLock(target);
            try { return Pin(target); }
            catch (Exception again) when (Damaged(again)) { }
            log?.Invoke($"stable-entry repair: slot {target.Slot.Version} failed validation ({e.GetType().Name}: {e.Message}); extracting it again");
            try { Repair(target); }
            catch (Exception failure) when (Damaged(failure))
            {
                // Another launcher may have repaired the slot and now hold it, so the move aside fails against a healthy slot.
                try { return Pin(target); }
                catch (Exception again) when (Damaged(again)) { System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failure); }
            }
            return Pin(target);
        }
    }

    FileStream RepairLock(Target target)
    {
        var slots = Path.GetDirectoryName(Path.Combine(root, target.Slot.RelativePath))!;
        var file = Path.Combine(slots, ".repair-" + Path.GetFileName(target.Slot.RelativePath) + ".lock");
        NoLinks(file);
        Directory.CreateDirectory(slots);
        for (var tries = 0; ; tries++)
        {
            try { return new FileStream(file, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException && tries < 600) { Thread.Sleep(50); }
        }
    }

    // The package must still match its release digest before the damaged folder is touched. The folder is moved aside
    // first, which fails while any process holds one of its files, so a slot in use is never replaced.
    void Repair(Target target)
    {
        CheckReference(target);
        var slot = target.Slot;
        var directory = Path.Combine(root, slot.RelativePath);
        NoLinks(directory);
        var package = Path.Combine(root, target.Package.Replace('/', Path.DirectorySeparatorChar));
        NoLinks(package);
        using (var held = DownloadMark.Hold(package, slot.Digest))
        { if (held is null) { throw new PackageMismatchException("Slot package no longer matches its release digest."); } }
        if (Directory.Exists(directory))
        {
            string? aside = Path.Combine(Path.GetDirectoryName(directory)!, ".damaged-" + Guid.NewGuid().ToString("N"));
            try { Directory.Move(directory, aside); }
            catch (DirectoryNotFoundException) { aside = null; }
            if (aside is not null)
            {
                try { Directory.Delete(aside, recursive: true); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            }
        }
        if (SlotPreparation.Prepare(root, slot.Version, package, slot.Digest, UpdateVersions.Identity, reserve: false) != slot)
        { throw new InvalidDataException("Slot receipt differs from the verified package."); }
    }

    // AgentBridge.Local's SlotLayout.PointerShape is an aligned copy of what this accepts (installed hosts read the pointer
    // with it, #8485): a change to either must be made to both. The shape is frozen for hosts in the field; new state goes
    // in a new file.
    StateLease? LoadState()
    {
        NoLinks(Pointer);
        FileStream pointer;
        try { pointer = new(Pointer, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
        try
        {
            if (pointer.Length is <= 0 or > 8192) { throw new InvalidDataException("Invalid slot pointer size."); }
            using var document = JsonDocument.Parse(pointer, new() { AllowDuplicateProperties = false, MaxDepth = 8 });
            var state = document.RootElement.Deserialize<State>(Json);
            if (state?.Current is null) { throw new InvalidDataException("Missing current slot reference."); }
            if (state.Generation <= 0) { throw new InvalidDataException("Invalid slot pointer generation."); }
            CheckReference(state.Current);
            if (state.Previous is not null) { CheckReference(state.Previous); }
            return new(state, pointer);
        }
        catch { pointer.Dispose(); throw; }
    }

    // The pointer's generation, from its strict metadata only (no payload is pinned); null without a pointer.
    public long? Generation()
    {
        using var held = LoadState();
        return held?.State.Generation;
    }

    // The slot folders the pointer names (current and previous), from its strict metadata only; null without a pointer.
    internal HashSet<string>? Kept()
    {
        using var held = LoadState();
        return held is null ? null
            : new(new[] { held.State.Current, held.State.Previous }.OfType<Target>().Select(Folder), StringComparer.OrdinalIgnoreCase);
    }

    // Every target the pointer names (current, then previous), from its strict metadata only; none without a pointer.
    internal Target[] Targets()
    {
        using var held = LoadState();
        return held is null ? [] : [.. new[] { held.State.Current, held.State.Previous }.OfType<Target>()];
    }

    // A package the pointer names that is there but can't be opened to read just now.
    internal bool Busy() => Targets().Any(Busy);

    internal bool Busy(Target target)
    {
        var package = Path.Combine(root, target.Package.Replace('/', Path.DirectorySeparatorChar));
        try { using var file = new FileStream(package, FileMode.Open, FileAccess.Read, FileShare.Read); return false; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return e is not (FileNotFoundException or DirectoryNotFoundException); }
    }

    internal static string Folder(Target target) => target.Slot.RelativePath.Replace('\\', '/').Split('/')[1];

    // The generation high-water mark a legacy restoration left; null when none. Damaged is refused, never read as none.
    public long? HighWater()
    {
        NoLinks(HighWaterFile);
        byte[] bytes;
        try
        {
            using var file = new FileStream(HighWaterFile, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (file.Length is <= 0 or > 256) { throw new InvalidDataException("Invalid slot generation mark size."); }
            bytes = new byte[file.Length];
            file.ReadExactly(bytes);
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
        HighWaterMark? mark;
        // Every kind of damage is one refusal, so callers that handle a damaged pointer handle this too.
        try { mark = JsonSerializer.Deserialize<HighWaterMark>(bytes, MarkJson); }
        catch (JsonException e) { throw new InvalidDataException("Damaged slot generation mark.", e); }
        return mark is { Generation: > 0 } ? mark.Generation : throw new InvalidDataException("Invalid slot generation mark.");
    }

    static readonly JsonSerializerOptions MarkJson = new()
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, AllowDuplicateProperties = false, RespectRequiredConstructorParameters = true,
    };

    // Recovery's legacy rollback: under the writer lock, only while the pointer still carries the failed generation and
    // legacy current is there to run, record the rollback generation as the high-water mark, then remove the pointer
    // (legacy current resolves again). Done already (no pointer, mark at that generation) is a no-op.
    public void RestoreLegacy(long expectedGeneration, long restoredGeneration)
    {
        NoLinks(root);
        var lockPath = Path.Combine(root, ".active-slot.lock");
        NoLinks(lockPath);
        using var writer = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var mark = HighWater();
        using (var old = LoadState())
        {
            if (old is null)
            {
                if (mark == restoredGeneration) { return; }
                throw new InvalidOperationException("pointer-changed");
            }
            if (old.State.Generation != expectedGeneration) { throw new InvalidOperationException("pointer-changed"); }
        }
        // A mark already at this generation is this restoration's, interrupted before the pointer went: finish it.
        var marked = mark == restoredGeneration;
        if (!marked && restoredGeneration <= Math.Max(expectedGeneration, mark ?? 0)) { throw new InvalidOperationException("pointer-generation-not-newer"); }
        var legacy = Path.Combine(root, "current", "AgentBridge.exe");
        NoLinks(legacy);
        if (!File.Exists(legacy)) { throw new InvalidDataException("Legacy current is missing."); }
        if (marked) { File.Delete(Pointer); return; }
        var staging = Path.Combine(root, ".slot-generation-" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            using (var file = new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            { file.Write(JsonSerializer.SerializeToUtf8Bytes(new HighWaterMark(restoredGeneration), MarkJson)); file.Flush(flushToDisk: true); }
            NoLinks(HighWaterFile);
            File.Move(staging, HighWaterFile, overwrite: true);
        }
        finally { File.Delete(staging); }
        // The mark is durable first, so the generation is never reused even if this stops here.
        File.Delete(Pointer);
    }

    // Generation null takes the next one; a given generation must be newer than the pointer's and the high-water mark.
    public void Publish(Target target, Action? beforeCommit = null, long? generation = null) => Commit(target, false, beforeCommit, generation);
    public void Rollback(Action? beforeCommit = null, long? generation = null) => Commit(null, true, beforeCommit, generation);

    void Commit(Target? target, bool rollback, Action? beforeCommit, long? generation)
    {
        NoLinks(root);
        var lockPath = Path.Combine(root, ".active-slot.lock");
        NoLinks(lockPath);
        using var writer = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        // Only the strict metadata of the current pointer is loaded; its (possibly damaged) payload is never resolved.
        using var old = LoadState();
        target = rollback ? old?.State.Previous ?? throw new InvalidDataException("No previous slot to restore.") : target;
        using var next = Pin(target ?? throw new InvalidDataException("Missing target slot."));
        var current = Math.Max(old?.State.Generation ?? 0, HighWater() ?? 0);
        if (generation is { } given && given <= current) { throw new InvalidOperationException("pointer-generation-not-newer"); }
        if (current == long.MaxValue) { throw new InvalidDataException("Slot pointer generation exhausted."); }
        Write(new State(next.Target, old?.State.Current, generation ?? current + 1), old is not null, beforeCommit);
    }

    // A relocation of the packages the pointer names (SlotMigration.Relocate), never a switch: the same slots in the same
    // places under the same generation, so nothing that compares generations (recovery, launch pinning) sees one. Under
    // the writer lock, by the same replace as a publication; each new name must pass the reference rule, and moved
    // answers with a new name only for a file it has checked against the slot's digest.
    internal void Relocate(Func<Target, Target> moved)
    {
        NoLinks(root);
        var lockPath = Path.Combine(root, ".active-slot.lock");
        NoLinks(lockPath);
        using var writer = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        using var old = LoadState();
        if (old is null) { return; }
        var next = old.State with { Current = moved(old.State.Current), Previous = old.State.Previous is { } previous ? moved(previous) : null };
        if (next == old.State) { return; }
        CheckReference(next.Current);
        if (next.Previous is not null) { CheckReference(next.Previous); }
        if (next.Current.Slot != old.State.Current.Slot || next.Previous?.Slot != old.State.Previous?.Slot)
        { throw new InvalidDataException("A package relocation names the same slots."); }
        Write(next, replace: true, null);
    }

    void Write(State state, bool replace, Action? beforeCommit)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(state, Json);
        if (bytes.Length > 8192) { throw new InvalidDataException("Slot pointer exceeds its limit."); }
        var staging = Path.Combine(root, ".active-slot-" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            using (var file = new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            { file.Write(bytes); file.Flush(flushToDisk: true); }
            beforeCommit?.Invoke();
            NoLinks(Pointer);
            // ReplaceFileW on Windows; initial same-directory rename must not overwrite a winner.
            if (replace) { File.Replace(staging, Pointer, null); }
            else { File.Move(staging, Pointer); }
        }
        finally { File.Delete(staging); }
    }

    internal static void CheckReference(Target target)
    {
        if (target?.Slot is not { RelativePath: not null, Version: not null, Digest.Hex: not null, ManifestIdentity: not null } slot
            || !Regex.IsMatch(slot.Version, @"\A[0-9]+\.[0-9]+\.[0-9]+(?:-[0-9A-Za-z]+(?:[.-][0-9A-Za-z]+)*)?\z")
            || !Regex.IsMatch(slot.Digest.Hex, slot.Digest.Algorithm switch
                { PackageDigest.Sha256 => @"\A[0-9a-fA-F]{64}\z", PackageDigest.Sha1 => @"\A[0-9a-fA-F]{40}\z", _ => @"\b\B" })
            || target.Package is null || !SlotPayloadRules.SafeRelative(target.Package)
            || target.Package.Split('/') is not ["packages", _]
            || slot.RelativePath.Replace('\\', '/').Split('/') is not ["slots", { Length: > 0 } name] || !SlotPayloadRules.SafeRelative("slots/" + name))
        { throw new InvalidDataException("Invalid relative slot/package reference."); }
    }

    // Leases the package and every payload file read-only, then verifies the leased bytes against the
    // digest-checked package; a constructed receipt proves nothing.
    internal Snapshot Pin(Target target)
    {
        CheckReference(target);
        var slot = target.Slot;
        var directory = Path.Combine(root, slot.RelativePath);
        NoLinks(directory);
        if (!Directory.Exists(directory)) { throw new InvalidDataException("Prepared slot is missing."); }
        var snapshot = new Snapshot(target, directory);
        try
        {
            var package = Path.Combine(root, target.Package.Replace('/', Path.DirectorySeparatorChar));
            NoLinks(package);
            var held = DownloadMark.Hold(package, slot.Digest)
                ?? throw new PackageMismatchException("Slot package no longer matches its release digest.");
            snapshot.Held.Add(held);
            // Preparation would create a missing canonical slot, so any other receipt is refused first: pinning only reads.
            var sha256 = slot.Digest.Algorithm == PackageDigest.Sha256 ? slot.Digest.Hex : Convert.ToHexString(SHA256.HashData(held));
            held.Position = 0;
            if (slot.RelativePath != Path.Combine("slots", $"{slot.Version.ToLowerInvariant()}-{sha256.ToLowerInvariant()}"))
            { throw new InvalidDataException("Slot receipt differs from the verified package."); }
            SlotPreparation.BoundArchive(held);
            using var zip = new ZipArchive(held, ZipArchiveMode.Read, leaveOpen: true);
            var (files, identity, _, _, required) = SlotPreparation.Payload(zip, slot.Version, UpdateVersions.Identity);
            if (identity != slot.ManifestIdentity) { throw new InvalidDataException("Slot receipt differs from the verified package."); }
            var pending = new Stack<string>([directory]);
            var count = 0;
            var verified = new List<VerifiedFile>();
            while (pending.TryPop(out var folder))
            {
                NoLinks(folder);
                foreach (var path in Directory.EnumerateFileSystemEntries(folder))
                {
                    NoLinks(path);
                    var name = Path.GetRelativePath(directory, path);
                    if (Directory.Exists(path))
                    {
                        if (!files.Keys.Any(n => n.StartsWith(name + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)))
                        { throw new InvalidDataException($"Slot has an unexpected directory: {name}"); }
                        pending.Push(path); continue;
                    }
                    if (!files.TryGetValue(name, out var entry) || ++count > files.Count)
                    { throw new InvalidDataException($"Slot has an unexpected file: {name}"); }
                    var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                    snapshot.Held.Add(file);
                    using var source = entry.Open();
                    var hash = SHA256.HashData(file);
                    if (file.Length != entry.Length || !SHA256.HashData(source).AsSpan().SequenceEqual(hash))
                    { throw new InvalidDataException($"Slot payload differs from the verified package: {name}"); }
                    verified.Add(new(name.Replace(Path.DirectorySeparatorChar, '/'), file.Length, Convert.ToHexString(hash)));
                }
            }
            if (count != files.Count) { throw new InvalidDataException("Slot payload is incomplete."); }
            // With every lease held, the slot must be exactly what preparation makes of this package: its
            // canonical place (SHA-256 of the package, whatever digest the receipt carries) and every check
            // preparation applies (runtime closure, bundled launcher, native images), not bytes alone.
            if (SlotPreparation.Prepare(root, slot.Version, package, slot.Digest, UpdateVersions.Identity) != slot)
            { throw new InvalidDataException("Slot receipt differs from the verified package."); }
            Remember(target, held.Length, verified, required);
            return snapshot;
        }
        catch { snapshot.Dispose(); throw; }
    }

    // #7823: a full Pin decompresses and hashes the package twice. Once one has passed, its result is kept beside the slot
    // (never inside it, where older bootstraps refuse any extra file), and a launch leases and hashes each payload file
    // once against it. It is bound to the exact receipt and package length; missing, damaged or different, the launch
    // takes the full Pin. Everything here sits in the same install root as the pointer and its receipts.
    sealed record VerifiedFile(string Name, long Length, string Sha256);
    sealed record Verified(Target Target, long PackageLength, VerifiedFile[] Files, string[] Required);
    static readonly JsonSerializerOptions VerifiedJson = new()
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, AllowDuplicateProperties = false, RespectRequiredConstructorParameters = true,
    };
    const int VerifiedLimit = 1 << 20;

    string VerifiedFileFor(Target target) => Path.Combine(root, target.Slot.RelativePath) + ".verified.json";

    void Remember(Target target, long packageLength, List<VerifiedFile> files, IEnumerable<string> required)
    {
        var file = VerifiedFileFor(target);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new Verified(target, packageLength, [.. files],
            [.. required.Select(n => n.Replace(Path.DirectorySeparatorChar, '/')).Order(StringComparer.Ordinal)]), VerifiedJson);
        if (bytes.Length > VerifiedLimit) { return; }
        var staging = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            NoLinks(file);
            if (File.Exists(file) && new FileInfo(file).Length == bytes.Length
                && File.ReadAllBytes(file).AsSpan().SequenceEqual(bytes)) { return; }
            using (var output = new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            { output.Write(bytes); output.Flush(flushToDisk: true); }
            File.Move(staging, file, overwrite: true);
        }
        catch (Exception e) when (Damaged(e)) { }
        finally
        {
            try { File.Delete(staging); }
            catch (Exception e) when (Damaged(e)) { }
        }
    }

    Verified? Recall(Target target)
    {
        var file = VerifiedFileFor(target);
        try
        {
            NoLinks(file);
            using var input = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (input.Length is <= 0 or > VerifiedLimit) { return null; }
            var verified = JsonSerializer.Deserialize<Verified>(input, VerifiedJson);
            if (verified is not { Files: { Length: > 0 } files, Required: { } required } || verified.Target != target || verified.PackageLength <= 0
                || required.Any(n => n is null || !SlotPayloadRules.SafeRelative(n))) { return null; }
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var f in files)
            {
                if (f is not { Name: not null, Sha256: not null } || f.Length < 0 || !SlotPayloadRules.SafeRelative(f.Name)
                    || !Regex.IsMatch(f.Sha256, @"\A[0-9A-F]{64}\z") || !names.Add(f.Name)) { return null; }
            }
            return verified;
        }
        catch (Exception e) when (Damaged(e) || e is JsonException) { return null; }
    }

    // SlotMigration.Relocate renamed a slot's package (*.nupkg to its kept name, the same digest-checked bytes), and the
    // kept verification is bound to the whole target: it is rewritten for the new name, so the host and a lost package
    // still find it (#8485). Only a record in the slot's own write custody is carried over; best effort.
    internal void Rebind(Target to)
    {
        if (!to.Package.EndsWith(SlotMigration.Kept, StringComparison.OrdinalIgnoreCase) || Recall(to) is not null
            || Recall(to with { Package = Path.ChangeExtension(to.Package, ".nupkg") }) is not { } verified) { return; }
        try { SlotPreparation.NoLinks(VerifiedFileFor(to), custody: true); }
        catch (Exception e) when (Damaged(e)) { return; }
        Remember(to, verified.PackageLength, [.. verified.Files], verified.Required);
    }

    // The launch pin: the remembered result of a full Pin when there is one, otherwise a full Pin.
    internal Snapshot Launch(Target target, Action<string>? log = null)
    {
        CheckReference(target);
        if (Recall(target) is not { } verified) { return Pin(target); }
        try { return PinVerified(target, verified, log); }
        catch (Exception e) when (Damaged(e)) { return Pin(target); }
    }

    // The strict pin, or, only when the package file itself is gone, the kept verification (SlotMigration.Prepare's
    // check of the first bootstrap). A package that is there and differs is still refused.
    internal Snapshot PinOrVerified(Target target)
    {
        try { return Pin(target); }
        catch (PackageMismatchException) when (!File.Exists(Path.Combine(root, target.Package.Replace('/', Path.DirectorySeparatorChar)))
            && Recall(target) is { } verified) { return PinVerified(target, verified, null); }
    }

    // A package that is gone (Dec 18, 2026: Velopack's download deleted it) leaves the kept verification as the one
    // record of what a full Pin proved: every file must still hash to it, exactly as with the package there, and the
    // record must be in the slot's own write custody. Nothing can be extracted again until the package is back, so
    // any difference fails closed.
    Snapshot PinVerified(Target target, Verified verified, Action<string>? log)
    {
        var directory = Path.Combine(root, target.Slot.RelativePath);
        NoLinks(directory);
        if (!Directory.Exists(directory)) { throw new InvalidDataException("Prepared slot is missing."); }
        var matched = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var files = verified.Files.ToDictionary(f => f.Name.Replace('/', Path.DirectorySeparatorChar), StringComparer.OrdinalIgnoreCase);
        var snapshot = new Snapshot(target, directory);
        try
        {
            var package = Path.Combine(root, target.Package.Replace('/', Path.DirectorySeparatorChar));
            NoLinks(package);
            try
            {
                var held = new FileStream(package, FileMode.Open, FileAccess.Read, FileShare.Read);
                snapshot.Held.Add(held);
                if (held.Length != verified.PackageLength) { throw new PackageMismatchException("Slot package changed since it was verified."); }
            }
            catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
            {
                SlotPreparation.NoLinks(VerifiedFileFor(target), custody: true);
                log?.Invoke($"stable-entry: slot {target.Slot.Version} has lost its package ({target.Package}); it starts from its kept verification and cannot be repaired until the package is back");
            }
            // Preparation's checks on an existing slot (SlotPreparation.Validate), but against the kept hashes: write
            // custody of every entry, one match per expected file, and every canonical and required path resolving.
            var pending = new Stack<string>([directory]);
            var count = 0;
            while (pending.TryPop(out var folder))
            {
                SlotPreparation.NoLinks(folder, custody: true);
                foreach (var path in Directory.EnumerateFileSystemEntries(folder))
                {
                    SlotPreparation.NoLinks(path, custody: true);
                    var name = Path.GetRelativePath(directory, path);
                    if (Directory.Exists(path))
                    {
                        if (!files.Keys.Any(n => n.StartsWith(name + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)))
                        { throw new InvalidDataException($"Slot has an unexpected directory: {name}"); }
                        pending.Push(path); continue;
                    }
                    if (!files.TryGetValue(name, out var expected) || !matched.Add(name) || ++count > files.Count)
                    { throw new InvalidDataException($"Slot has an unexpected file: {name}"); }
                    var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                    snapshot.Held.Add(file);
                    if (file.Length != expected.Length || Convert.ToHexString(SHA256.HashData(file)) != expected.Sha256)
                    { throw new InvalidDataException($"Slot payload differs from its verified copy: {name}"); }
                }
            }
            if (count != files.Count || matched.Count != files.Count) { throw new InvalidDataException("Slot payload is incomplete."); }
            foreach (var name in files.Keys.Concat(verified.Required.Select(n => n.Replace('/', Path.DirectorySeparatorChar))))
            { if (!File.Exists(Path.Combine(directory, name))) { throw new InvalidDataException($"Slot canonical path is missing: {name}"); } }
            return snapshot;
        }
        catch { snapshot.Dispose(); throw; }
    }

    internal static void NoLinks(string path)
    {
        for (string? current = path; current is not null; current = Path.GetDirectoryName(current))
        {
            FileAttributes attributes;
            try { attributes = File.GetAttributes(current); }
            catch (FileNotFoundException) { continue; }
            catch (DirectoryNotFoundException) { continue; }
            if ((attributes & FileAttributes.ReparsePoint) != 0)
            { throw new InvalidDataException($"Slot pointer refuses reparse points: {current}"); }
        }
    }
}
