using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using AgentBridge.Local;
using AgentBridge.Protocol;

namespace AgentBridge.App.Core;

public sealed record SessionPosition(double Offset, bool AtEnd, ScrollAnchor? Block = null, string? Turn = null, double TurnTop = 0, string? ResponseTurn = null);
public sealed record SessionReading(string Key, SessionPosition? Position);

// Only opaque session/turn keys and geometry, never transcript content.
public sealed class SessionRecovery
{
    readonly string? path;
    readonly Action<string> log;
    public SessionReading? Current { get; private set; }

    public SessionRecovery(string? path, Action<string> log)
    {
        this.path = path;
        this.log = log;
        try
        {
            if (path is not null && File.Exists(path))
            {
                var reading = JsonSerializer.Deserialize<SessionReading>(File.ReadAllText(path));
                if (reading is not null && string.IsNullOrEmpty(reading.Key)) { throw new JsonException("Missing session key."); }
                Current = reading;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            log($"session reading not loaded: {e.Message}");
        }
    }

    public void Remember(SessionReading? reading)
    {
        if (Current == reading) { return; }
        Current = reading;
        if (path is null) { return; }
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
            // A crash during the write leaves the previous complete record readable.
            File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(reading));
            File.Move(path + ".tmp", path, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            log($"session reading not saved: {e.Message}");
        }
    }
}

// Whether each session's card is folded, kept across restarts of the app (pwa/js/ui/
// fold-store.js). It also remembers which question last opened a card: a new question opens a
// folded card once, so it is never folded away unseen, but folding it again while the same
// question waits is respected.
public sealed class FoldStore
{
    readonly string? path;
    readonly Dictionary<string, Entry> entries;

    sealed record Entry(bool Folded, string? Question);

    public FoldStore(string? path)
    {
        this.path = path;
        entries = Load(path);
    }

    static Dictionary<string, Entry> Load(string? path)
    {
        try
        {
            if (path is not null && File.Exists(path)) { return JsonSerializer.Deserialize<Dictionary<string, Entry>>(File.ReadAllText(path)) ?? []; }
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { }
        return [];
    }

    public bool IsFolded(string id) => entries.GetValueOrDefault(id)?.Folded == true;

    public void SetFolded(string id, bool folded)
    {
        Write(id, (entries.GetValueOrDefault(id) ?? new Entry(false, null)) with { Folded = folded });
    }

    // Called with the pending question's id (or null). True if the card was folded and has
    // just been opened for a new question.
    public bool NoteQuestion(string id, string? question)
    {
        var e = entries.GetValueOrDefault(id);
        if (question is null || e?.Question == question) { return false; }
        Write(id, new Entry(false, question));
        return e?.Folded == true;
    }

    // Sessions that are gone are forgotten, so the file does not grow forever.
    public void Keep(IEnumerable<string> live)
    {
        var keep = live.ToHashSet(StringComparer.Ordinal);
        var gone = entries.Keys.Where(k => !keep.Contains(k)).ToList();
        if (gone.Count == 0) { return; }
        foreach (var k in gone) { entries.Remove(k); }
        Save();
    }

    void Write(string id, Entry e)
    {
        if (!e.Folded && e.Question is null) { entries.Remove(id); } else { entries[id] = e; }
        Save();
    }

    void Save()
    {
        if (path is null) { return; }
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, JsonSerializer.Serialize(entries));
        }
        // A nicety: the card still works without it.
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}

// When an update is ready on this machine (owner decision on #689, 6674007815; Product's names,
// 6674016765). Restart to update, for a machine a person uses: it waits for their press (#516). Install between turns, the
// default since the owner's Dec 14 ruling (machines take updates as often as they are offered).
// Install between turns, for a machine agents use: running turns never hold it, but a question
// waiting or an unread session still does (AutoUpdater, #6500).
[UnknownAs(RestartToUpdate)]
public enum UpdateWhenReady { RestartToUpdate, InstallBetweenTurns }

public sealed record UpdateDeliveryRetry(string Release, string Source, int Attempts, DateTimeOffset RetryAt);
public sealed record UpdateJournal(UpdatePhase Phase, string? From, string? To, string? Request);
// An accepted install press (AutoUpdater.Ask): when it was pressed, its signed Update now terms
// (null for a plain Install), the device that pressed it, and the host it was accepted on; and,
// after its check or download lost the network (#6525), when they are tried again and how often they have been.
public sealed record UpdatePress(string Request, DateTimeOffset? At = null, UpdateNowAsk? Now = null, string? By = null, UpdateAcceptedOn? On = null,
    DateTimeOffset? RetryAt = null, int Retries = 0);
public sealed record UpdateAcceptedOn(string Request, string? Account, string? Relay, string Profile, string Folder, string Machine, string AppProfile);

// The app's own preferences, beside the host's data: what the app shows and does, never what
// the host may do (that is the host's config.json, changed through host.settings).
public sealed record AppPreferences
{
    // The old per-machine Detail toggle: reasoning and the tool history on cards.
    public bool ShowDetail { get; init; } = true;
    public bool ReturnSends { get; init; }
    // Launch's More options open or closed (ui.md 6.15 rule 1), for every machine; closed the first time.
    public bool LaunchMoreOpen { get; init; }
    // What Launch remembers on each machine, by its key (LaunchMemory, ui.md 6.15 rule 4).
    public IReadOnlyDictionary<string, LaunchMemory>? LaunchChoices { get; init; }
    public bool Toasts { get; init; } = true;
    public bool FinishedToasts { get; init; } = true;
    // Include pre-releases when checking for updates.
    public bool Prereleases { get; init; } = true;
    // Check for and download updates in the background (AutoUpdater).
    public bool AutoUpdate { get; init; } = true;
    // #742: a crash report (the app's previous run, the host's or the hook's) is sent as soon as its dialog opens, without a
    // click (owner ruling #6741, so on by default). Off, the person reviews it and chooses Send.
    public bool AutoSendCrashReports { get; init; } = true;
    // When an update is ready, for this machine and profile, as the person set it; unset, it is
    // DefaultWhenReady, so a later default (Product's, for agent machines) reaches every machine
    // nobody set.
    public UpdateWhenReady? WhenUpdateReady { get; init; }
    public static UpdateWhenReady DefaultWhenReady => UpdateWhenReady.InstallBetweenTurns;
    [JsonIgnore]
    public UpdateWhenReady WhenReady => WhenUpdateReady ?? DefaultWhenReady;
    // When what installs unasked goes (#4468): Install between turns and the host's version heal. Unset (the default, owner
    // Dec 13 10:27 PT), at any time; set by a person choosing the update window in Settings, only between these local
    // times (HH:mm) in this time zone. A person's press never waits for it. Unset reaches every machine nobody set.
    public string? InstallWindowStart { get; init; }
    public string? InstallWindowEnd { get; init; }
    public string? InstallWindowZone { get; init; }
    // A person's hold (Settings, #4468): nothing unasked installs at any hour until they turn it off; their press still does.
    // The hours above are kept meanwhile, for when it is off. Since #8409 Settings no longer offers it; one already saved
    // reads as At once (UpdateWhenMigration), and the supervisor may still set one.
    public bool InstallHold { get; init; }
    // The hours a person set, kept while At once is chosen (#8409) for when they choose Daily window again. The hours above
    // are unset meanwhile, so an older app slot reading these preferences installs at any hour too (#8782 review).
    public string? InstallWindowKeptStart { get; init; }
    public string? InstallWindowKeptEnd { get; init; }
    // UpdateWhenMigration has run on these preferences, so it never runs again.
    public bool UpdateWhenMigrated { get; init; }
    // Read, not saved: whenUpdateReady was the legacy restartToUpdate itself, for a migration Load could not save and
    // Settings finishes with the next edit (#8782 review).
    [JsonIgnore] public bool SavedRestartToUpdate { get; init; }
    // Read, not saved: Load decided the migration and could not save it. Every save finishes it (Settled), whatever else
    // it saves, so no edit writes the marker back unset (#8782 review).
    [JsonIgnore] public bool MigrationUnsaved { get; init; }

    // These preferences as they are saved: a migration Load could not save is finished.
    public AppPreferences Settled() => MigrationUnsaved && !UpdateWhenMigrated ? UpdateWhenMigration.Apply(this, SavedRestartToUpdate) : this;

    // Set just before an update is applied, and cleared by the new version's first start, which
    // announces it: the version updated from, and the new one's release notes.
    public string? UpdatedFrom { get; init; }
    public string? UpdateNotes { get; init; }
    // The window was open when that update was handed over (#1167): the next start opens it again,
    // with Updated or why it couldn't install there rather than a toast. Never set by an update
    // started while the window was closed, so an unattended machine never gets a window (#1159).
    public bool UpdateWindowOpen { get; init; }
    // Update.exe started for that update (AutoUpdater.HandedOver): an install was attempted. Unset,
    // a next start still on this version says nothing to the person (#1167).
    public bool UpdateHandedOver { get; init; }
    // The press from another device that update answers, if one asked for it (#51), and how the
    // last update asked for or installed ended, for the host to tell the account's devices.
    public string? UpdateRequest { get; init; }
    // Installs that failed in a row, and when the next may be tried by itself (UpdateBackoff):
    // kept because a failed update restarts the app.
    public int? UpdateFailures { get; init; }
    public DateTimeOffset? UpdateRetryAt { get; init; }
    // The release those failures were of: a different release pending is not held by them.
    public string? UpdateFailedRelease { get; init; }
    public UpdateDownloadTarget? UpdateDownloadTarget { get; init; }
    // Delivery-busy is a safe deferral, not an install failure or permission to resume an old press.
    public UpdateDeliveryRetry? UpdateDeliveryRetry { get; init; }
    public UpdateResult? LastUpdate { get; init; }
    // Phase boundaries only, never live progress, feed locations or authority to replay a press.
    public UpdateJournal? UpdateInProgress { get; init; }
    // The last observed return on the recorded target, kept independently of later press results.
    public UpdateBack? UpdateReturned { get; init; }
    // The presses from other devices this app has taken on, the latest last: one the host still
    // lists after the app restarts (its report that it took them lost) is not carried out twice.
    public IReadOnlyList<string>? UpdateTaken { get; init; }
    // The install press from another device being carried out (AutoUpdater), the one record of it:
    // saved with its acceptance, and carried out by the next start if the app stops first (D2).
    public UpdatePress? UpdateInstallPress { get; init; }
    [JsonIgnore]
    public string? UpdateInstallAsked => UpdateInstallPress?.Request;
    // What an older app saved for its install press, its request only: the next start ends it as
    // that app did (AutoUpdater.Resume), never carries it out.
    [JsonPropertyName("updateInstallAsked")]
    public string? LegacyInstallAsked { get; init; }
    // A check pressed on another device: one the app had not finished when it last stopped is
    // reported as such by its next start.
    public string? UpdateCheckAsked { get; init; }
    public string? Relay { get; init; }
    // Send feedback (#738): a staging override of the compiled-in recipient (key id and base64url
    // public key), used only when both are set; otherwise FeedbackSenderFactory's production key applies.
    public string? FeedbackKeyId { get; init; }
    public string? FeedbackPublicKey { get; init; }
    // Turning this off makes feedback unavailable, whatever else is set.
    public bool FeedbackUpload { get; init; } = true;
    // The installed app's first run turned on starting at sign-in (the host's logon task and
    // the app's Run entry); after that they are the person's to turn off and stay off.
    public bool SetUp { get; init; }
    // Set only by a first install (no settings file yet), cleared when Settings has opened on Get
    // started (#384). Never set for an upgrader, whose file already exists.
    public bool GuidePending { get; init; }

    // A missing file is a first run, and so is one holding only the migration's marker, which a first start saves before
    // anything else (#8782 review). An unreadable one is not: it belongs to someone who has used the app.
    public static bool IsFirstRun(string path)
    {
        if (!File.Exists(path)) { return true; }
        try
        {
            return JsonNode.Parse(File.ReadAllText(path)) is JsonObject { Count: 1 } file
                && file.Single() is var only
                && string.Equals(only.Key, JsonNamingPolicy.CamelCase.ConvertName(nameof(UpdateWhenMigrated)), StringComparison.OrdinalIgnoreCase)
                && only.Value?.GetValueKind() == JsonValueKind.True;
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException or ArgumentException or InvalidOperationException) { return false; }
    }

    // Not now on the card for an agent installed after the bridge (#231): the version each agent
    // was dismissed at, by agent id. A different version is a new offer; the row's own Set up stays.
    public IReadOnlyDictionary<string, string>? AgentOffersDismissed { get; init; }

    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        // LastUpdate's outcome as the protocol's string, read back tolerantly.
        Converters = { new TolerantEnumConverterFactory() },
    };

    // Tests only: called with the full path just before the migration's write.
    internal static event Action<string>? BeforeMigrationSave;

    public static AppPreferences Load(string path)
    {
        // A bare file name is the current directory's (#8782 review).
        if (path.Length > 0) { path = Path.GetFullPath(path); }
        for (var attempt = 1; ; attempt++)
        {
            AppPreferences read;
            string? text;
            var explicitRestart = false;
            try
            {
                text = File.Exists(path) ? File.ReadAllText(path) : null;
                read = text is null ? new() : JsonSerializer.Deserialize<AppPreferences>(text, Json) ?? new();
                explicitRestart = text is not null && read.WhenUpdateReady == UpdateWhenReady.RestartToUpdate && SavesRestartToUpdate(text);
            }
            catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { return UpdateWhenMigration.Apply(new(), savedRestartToUpdate: false); }
            var migrated = UpdateWhenMigration.Apply(read, explicitRestart);
            // The marker is saved the moment the migration is decided, even when nothing else changed and there is no file
            // yet: a hold set in the file after this start (the supervisor's, #8401) is then never migrated away by a later
            // one (#8782 Q2, review).
            if (read.UpdateWhenMigrated) { return migrated; }
            // Not saved, not in effect: what the file holds still applies, the next save of any setting finishes the
            // migration (Settled), and the next load tries again (#8782 review).
            var unsaved = read with { SavedRestartToUpdate = explicitRestart, MigrationUnsaved = true };
            try
            {
                // The read again, the comparison and the write are one step to every other app session's load and save
                // (#8782 review).
                using var exclusive = Exclusive(path);
                if (exclusive is null) { return unsaved; }
                BeforeMigrationSave?.Invoke(path);
                if (text is null)
                {
                    // Only the marker and what the migration changed from the defaults, so a later version's defaults
                    // still apply. A file that appeared meanwhile is read and migrated instead.
                    if (File.Exists(path)) { if (attempt < 3) { continue; } return unsaved; }
                    Write(path, Patched("{}", read, migrated), replace: false);
                    return migrated;
                }
                // Another app session (one per Windows session, docs/app-windows.md) saved since this read: migrate what it
                // saved rather than write over it (#8782 review).
                if (File.ReadAllText(path) != text) { if (attempt < 3) { continue; } return unsaved; }
                Write(path, Patched(text, read, migrated));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return unsaved; }
            return migrated;
        }
    }

    // Only what changed from what was read to what is written goes into the file as read, so a value this version does not
    // know (a later whenUpdateReady, which reads as RestartToUpdate, or a field it has no property for) is kept for a version
    // that does (#8782 review). A file that is not one JSON object with distinct names is written as read by this version.
    static byte[] Patched(string text, AppPreferences read, AppPreferences migrated)
    {
        try
        {
            if (JsonNode.Parse(text) is JsonObject file)
            {
                var before = JsonSerializer.SerializeToNode(read, Json)!.AsObject();
                var after = JsonSerializer.SerializeToNode(migrated, Json)!.AsObject();
                foreach (var name in before.Select(p => p.Key).Union(after.Select(p => p.Key)).ToList())
                {
                    if (JsonNode.DeepEquals(before[name], after[name])) { continue; }
                    foreach (var same in file.Select(p => p.Key).Where(k => string.Equals(k, name, StringComparison.OrdinalIgnoreCase)).ToList()) { file.Remove(same); }
                    if (after[name] is { } value) { file[name] = value.DeepClone(); }
                }
                return JsonSerializer.SerializeToUtf8Bytes(file, Json);
            }
        }
        catch (Exception e) when (e is JsonException or ArgumentException or InvalidOperationException) { }
        return JsonSerializer.SerializeToUtf8Bytes(migrated, Json);
    }

    // Whether whenUpdateReady is the legacy restartToUpdate itself, not a value this version does not know, which also
    // reads as RestartToUpdate ([UnknownAs]) and must keep waiting for a press (#8782 review). The last one wins, as it
    // does for the reader.
    static bool SavesRestartToUpdate(string text)
    {
        using var doc = JsonDocument.Parse(text);
        if (doc.RootElement.ValueKind != JsonValueKind.Object) { return false; }
        string? saved = null;
        foreach (var property in doc.RootElement.EnumerateObject())
        {
            if (string.Equals(property.Name, "whenUpdateReady", StringComparison.OrdinalIgnoreCase))
            { saved = property.Value.ValueKind == JsonValueKind.String ? property.Value.GetString() : null; }
        }
        return saved == JsonNamingPolicy.CamelCase.ConvertName(nameof(UpdateWhenReady.RestartToUpdate));
    }

    // As settled, and one at a time with every other app session's save and migration (#8782 review). Only what this save
    // changes is written into the file as it is under that lock: what changed since `from`, the preferences as this session
    // last loaded or saved them, so a setting another session saved meanwhile is kept; without it, what differs from the file.
    // Either way a value this version does not know is kept (a later whenUpdateReady, which reads as RestartToUpdate, or a
    // field it has no property for), as the migration's write keeps it.
    public void Save(string path, AppPreferences? from = null)
    {
        var settled = Settled();
        using var exclusive = Exclusive(path);
        var text = File.Exists(path) ? File.ReadAllText(path) : null;
        Write(path, text is not null && (from ?? Read(text)) is { } before ? Patched(text, before, settled) : JsonSerializer.SerializeToUtf8Bytes(settled, Json));
    }

    static AppPreferences? Read(string text)
    {
        try { return JsonSerializer.Deserialize<AppPreferences>(text, Json); }
        catch (JsonException) { return null; }
    }

    // One writer of a preferences file at a time, across this person's app sessions (one per Windows session), by a name
    // derived from its full path; the supervisor (#8401) can take the same name to write the file. Waited for briefly: a save
    // that cannot have it in time still goes ahead, as every save did before; a migration then waits for the next load.
    internal static IDisposable? Exclusive(string path)
    {
        var key = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(Path.GetFullPath(path).ToUpperInvariant())));
        Mutex mutex;
        try { mutex = new Mutex(false, $@"Global\AgentBridge.Preferences.{key}"); }
        catch (Exception e) when (e is UnauthorizedAccessException or IOException or WaitHandleCannotBeOpenedException) { return null; }
        try
        {
            if (mutex.WaitOne(TimeSpan.FromSeconds(5))) { return new Held(mutex); }
        }
        catch (AbandonedMutexException) { return new Held(mutex); }
        mutex.Dispose();
        return null;
    }

    sealed class Held(Mutex mutex) : IDisposable
    {
        public void Dispose() { mutex.ReleaseMutex(); mutex.Dispose(); }
    }

    static void Write(string path, byte[] bytes, bool replace = true)
    {
        path = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }
            if (replace && File.Exists(path)) { File.Replace(temp, path, null); }
            // Not over a file that appeared meanwhile.
            else { File.Move(temp, path, overwrite: false); }
        }
        finally { File.Delete(temp); }
    }
}

// The app's preferences and the file they are saved in (#8782 review). What is published is what was saved: a migration
// Load could not save is published only once a save has written it, so the hold the file still holds keeps holding while
// the file cannot be written. Each save writes what changed since the last one, into the file as it is then.
public sealed class PreferencesFile(string path, AppPreferences loaded)
{
    AppPreferences saved = loaded;
    public AppPreferences Current { get; private set; } = loaded;

    // Throws what the write throws, and publishes nothing then.
    public void Save(AppPreferences next)
    {
        next.Save(path, saved);
        Current = saved = next.Settled();
    }

    // A save that fails still publishes the edit, unsettled, and the next save writes it.
    public void SaveOrKeep(AppPreferences next, Action<string> log)
    {
        try { Save(next); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Current = next;
            log($"settings not saved: {e.Message}");
        }
    }
}
