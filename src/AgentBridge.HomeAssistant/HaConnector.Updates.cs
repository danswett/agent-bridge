using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentBridge.Host.Core.Updates;

namespace AgentBridge.HomeAssistant;

// Stage 6: the machine's update entity and its Install and Check buttons (docs/ha-connector.md,
// "Stage 6"), as agent-ha-bridge's Sync-DaemonUpdateStatus serves them for its own install
// (Fixtures/ha-update.json): a check every UpdateCheck and on a press of Check, a press of Install
// taken through checking, downloading and restarting into the new release, and how that ended
// said on the entity and in a notification once the host is back. What is checked and installed is
// this host's own product (design G2): the dashboard's update row for a migrated machine is about
// agent-bridge, never agent-ha-bridge.
public sealed partial class HaConnector
{
    readonly IHostUpdates? updates;
    readonly CancellationTokenSource updateCancel = new();
    readonly SemaphoreSlim updatePublish = new(1, 1);
    // Decided at start: whether this machine's update buttons are this connector's to serve.
    bool updateServing;
    DateTimeOffset nextUpdateCheck;
    Task<UpdateRelease?>? updateCheck;
    bool updateCheckPressed;
    // Once Check was requested here, Install must not return to the older background list.
    // Background checks still use the cache; an Install with no prior Check keeps its old path.
    bool updateInstallRevalidates;
    // A press of Check that came while a check was already under way: answered by a check of its
    // own once that one is done, not by one begun before it.
    bool updateCheckQueued;
    // Counts installs begun; a check begun before the latest one says nothing newer than what that
    // install's own check found, and is not laid over it, however late it answers.
    int installEpoch;
    int updateCheckEpoch;
    // What the last check found: latest unknown (null) when it could not be established.
    string? updateLatest;
    // Whether any check has answered, either way, since this host started: until one has, the
    // version installed stands in for the latest; after, only a check changes it.
    bool updateCheckAnswered;
    string updateNotes = "";
    string? updateUrl;
    // How the last attempt ended, while it is still news (Set-DaemonUpdateVerdict).
    (string Stage, string Detail, DateTimeOffset Until)? updateVerdict;
    // Where an install has got to while it runs.
    (string Stage, double? Proportion)? updateProgress;
    Task? installing;
    // The release this host is restarting into, kept in the ledger so the host that comes back
    // can say how it ended (Invoke-DaemonUpdateOutcome's outcome file).
    UpdateAttempt? updateAttempt;
    bool updateAttemptHere;
    // The newest notice answering a press, until Home Assistant has taken it: tried again until it
    // does or a newer one replaces it. They share one notification_id, so only the newest means
    // anything, and they are sent one at a time so an older one never lands after a newer one.
    long noticeSeq;
    (long Seq, string Title, string Message)? noticePending;
    DateTimeOffset nextNoticeTry;
    readonly SemaphoreSlim noticeSend = new(1, 1);
    string? updateSignature;

    sealed record UpdateAttempt(string Target, string Before, DateTimeOffset At, string? Url);

    string UpdateEntity(string key) => HaContract.MachineEntityId("button", key, Slug);

    // Asked of the updater once per start: it reads the package's files.
    string? updateInstalled;
    string Installed => updateInstalled ?? options.Version;

    // StartupAsync's part: the entity, and the buttons when they are served. The state is the
    // version running, as current, until the first check says otherwise: an entity without a
    // latest version reads unavailable, and the machine row with it.
    async Task UpdateStartupAsync(DateTimeOffset now, CancellationToken ct)
    {
        updateSignature = null;
        lock (gate)
        {
            if (!updateCheckAnswered) { updateLatest ??= Installed; }
            updateUrl ??= updates?.ReleasesUrl;
        }
        var (updateTopic, updateConfig) = HaContract.UpdateConfig(Slug, options.MachineName);
        await PublishAsync(updateTopic, updateConfig, true, ct);
        if (updateServing)
        {
            foreach (var (topic, config) in HaContract.UpdateButtonConfigs(Slug, options.MachineName)) { await PublishAsync(topic, config, true, ct); }
            AddPin($"agent_bridge_{Slug}_install_update", UpdateEntity("install_update"), now);
            AddPin($"agent_bridge_{Slug}_check_updates", UpdateEntity("check_updates"), now);
        }
        await PublishUpdateAsync(now, ct);
        AddPin($"agent_bridge_{Slug}_update", HaContract.MachineEntityId("update", "update", Slug), now);
    }

    async Task UpdatesAsync(DateTimeOffset now, CancellationToken ct)
    {
        bool retry;
        lock (gate) { retry = now >= nextNoticeTry && noticePending is not null; }
        if (retry) { await SendNoticeAsync(ct); }
        if (!updateServing)
        {
            await PublishUpdateAsync(now, ct);
            return;
        }
        if (updateCheck is { IsCompleted: true } done)
        {
            updateCheck = null;
            CheckDone(done, now);
        }
        if (updateCheckQueued && updateCheck is null)
        {
            updateCheckQueued = false;
            if (!UpdateBusy) { StartCheck(now, pressed: true); }
            else { log(PressedDuringUpdate); }
        }
        if (updateCheck is null && !UpdateBusy && now >= nextUpdateCheck) { StartCheck(now, pressed: false); }
        await PublishUpdateAsync(now, ct);
    }

    // A press of Check during an install, which looks for itself and says what it found.
    const string PressedDuringUpdate = "Home Assistant connector: update check pressed: not checked, as an update is under way here and reports what it finds";

    // Get-BridgeUpdateStatus, forced or on the interval. Run beside the passes: a release feed
    // that is slow to answer must hold up no session's card.
    void StartCheck(DateTimeOffset now, bool pressed)
    {
        if (pressed) { updateInstallRevalidates = true; }
        nextUpdateCheck = now + options.UpdateCheck;
        if (updateCheck is not null)
        {
            if (pressed) { updateCheckQueued = true; }
            return;
        }
        updateCheckPressed = pressed;
        updateCheckEpoch = installEpoch;
        updateCheck = Begin(() => updates!.CheckAsync(updateCancel.Token, pressed).WaitAsync(options.UpdateCheckTimeout, time));
    }

    static Task<T> Begin<T>(Func<Task<T>> start)
    {
        try { return start(); }
        catch (Exception e) { return Task.FromException<T>(e); }
    }

    void CheckDone(Task<UpdateRelease?> done, DateTimeOffset now)
    {
        var pressed = updateCheckPressed;
        updateCheckPressed = false;
        // An install looks for itself, and what it found is what the entity shows until it ends.
        // Cancelled only matters when the connector is stopping: otherwise it is a request that
        // timed out (HttpClient's timeout is a cancellation), and as much a failure as any other.
        if ((done.IsCanceled && updateCancel.IsCancellationRequested) || UpdateBusy)
        {
            if (pressed && !updateCancel.IsCancellationRequested) { log(PressedDuringUpdate); }
            return;
        }
        if (updateCheckEpoch != installEpoch)
        {
            // Begun before an install that has since looked for itself: older news. A press it was
            // to answer gets a check of its own.
            if (pressed) { updateCheckQueued = true; }
            return;
        }
        lock (gate) { updateCheckAnswered = true; }
        if (done.IsCanceled || done.Exception is not null)
        {
            var why = done.Exception is { } failed ? failed.InnerException?.Message ?? failed.Message : "the request timed out";
            Problem("update-check", $"Home Assistant connector update check failed: {why}");
            // Problem says a failure once; a press answers for itself whatever was said before (#3441).
            if (pressed) { log($"Home Assistant connector: update check pressed: failed: {why}"); }
            nextUpdateCheck = now + options.UpdateRetry;
            // Not "failed": a check that could not be made is not a failed update (#92). The
            // explanation goes in the notes, and the entity, with no latest version known, reads
            // as not established.
            lock (gate)
            {
                // "Already current" is no longer known.
                if (updateVerdict is { Stage: "current" }) { updateVerdict = null; }
                updateLatest = null;
                updateNotes = $"The latest release could not be established: {why}";
                updateUrl = updates!.ReleasesUrl;
            }
            return;
        }
        Resolved("update-check");
        var release = done.Result;
        var announce = false;
        lock (gate)
        {
            if (release is null)
            {
                updateLatest = Installed;
                updateNotes = "";
                updateUrl = updates!.ReleasesUrl;
                // A press has to answer for itself: "already current" changes nothing else on the
                // entity, and an identical publish is not a change Home Assistant shows.
                if (pressed && !UpdateBusy)
                {
                    updateVerdict = ("current", $"Checked just now; {Installed} is the latest release.", now + options.UpdateVerdict);
                }
            }
            else
            {
                // "Already current" is no longer true.
                if (updateVerdict is { Stage: "current" }) { updateVerdict = null; }
                announce = updateLatest != release.Version;
                updateLatest = release.Version;
                updateNotes = release.Notes ?? "";
                updateUrl = release.Url ?? updates!.ReleasesUrl;
            }
        }
        if (announce) { log($"Home Assistant connector: update available: {Installed} -> {release!.Version}"); }
        if (pressed)
        {
            log(release is null
                ? $"Home Assistant connector: update check pressed: no newer release; {Installed}, installed here, is the latest"
                : $"Home Assistant connector: update check pressed: {release.Version} is newer than {Installed}, installed here");
        }
    }

    // A press of Install: refused while an update runs (#196), otherwise the spinner at once and
    // the update beside the passes.
    async Task InstallPressedAsync(DateTimeOffset now, CancellationToken ct)
    {
        log("Home Assistant connector: install update requested from Home Assistant");
        if (UpdateBusy)
        {
            string detail;
            lock (gate)
            {
                detail = updateProgress is { } p
                    ? $"an update to {updateLatest ?? "the latest release"} is already {Doing(p.Stage)} here"
                    : "an update is already under way here";
            }
            log($"Home Assistant connector: install press not acted on: {detail}");
            await TellAsync($"Bridge update already running on {options.MachineName}",
                $"This press did not start an update: {detail}. That update reports here when it finishes.", ct);
            return;
        }
        installEpoch++;
        lock (gate)
        {
            updateVerdict = null;
            updateProgress = ("checking", null);
            var revalidate = updateInstallRevalidates;
            installing = Task.Run(() => InstallAsync(updateCancel.Token, revalidate), CancellationToken.None);
        }
        await PublishUpdateAsync(now, ct);
    }

    // An install running, or one handed to the updater whose host has not exited yet.
    bool UpdateBusy
    {
        get { lock (gate) { return installing is { IsCompleted: false } || updateAttemptHere; } }
    }

    static string Doing(string stage) => stage switch
    {
        "checking" => "being checked",
        "downloading" => "downloading",
        "restarting" => "restarting into it",
        _ => stage,
    };

    // Invoke-BridgeSelfUpdate, in the host: the release looked for again (Install acts on what is
    // newest now, not on what the last check found), downloaded, and handed to the updater, which
    // replaces the host once it has exited and starts it again.
    async Task InstallAsync(CancellationToken ct, bool revalidate)
    {
        string? target = null;
        try
        {
            var release = await updates!.CheckAsync(ct, pressed: revalidate).WaitAsync(options.UpdateCheckTimeout, time, ct);
            if (release is null)
            {
                var detail = $"{Installed} is already installed, and it is the latest release";
                lock (gate)
                {
                    updateLatest = Installed;
                    updateNotes = "";
                    updateProgress = null;
                    updateVerdict = ("current", detail, time.GetUtcNow() + options.UpdateVerdict);
                }
                log($"Home Assistant connector: self-update: {detail}");
                await SayAsync(() => PublishUpdateAsync(time.GetUtcNow(), ct), "say there is no newer release", ct);
                await TellAsync($"No newer bridge release on {options.MachineName}", $"The bridge update did not start: {detail}", ct);
                return;
            }
            target = release.Version;
            lock (gate)
            {
                updateLatest = release.Version;
                updateNotes = release.Notes ?? "";
                updateUrl = release.Url ?? updates.ReleasesUrl;
                updateProgress = ("downloading", 0);
            }
            log($"Home Assistant connector: self-update: downloading {release.Version}");
            await updates.DownloadAsync(release, percent =>
            {
                lock (gate) { if (updateProgress is { Stage: "downloading" }) { updateProgress = ("downloading", Math.Clamp(percent, 0, 100) / 100.0); } }
            }, ct);
            ct.ThrowIfCancellationRequested();
            // Waited for while the entity still says downloading: a usage probe tied to this host
            // or another in the package finishing (#238). One that cannot be confirmed refuses the
            // update, said on the entity like any other failure to start.
            log($"Home Assistant connector: self-update: {release.Version} downloaded; making sure nothing it would end is mid-refresh");
            await updates.ReadyAsync(ct);
            ct.ThrowIfCancellationRequested();
            lock (gate)
            {
                updateProgress = ("restarting", null);
                updateAttempt = new UpdateAttempt(release.Version, Installed, time.GetUtcNow(), updateUrl);
                updateAttemptHere = true;
            }
            // Recorded, or not handed over: the host that comes back has nothing else to go on.
            if (!SaveLedger())
            {
                throw new IOException($"the update could not be recorded in {options.StateFile}, so how it ended could not be told after the restart");
            }
            await SayAsync(() => PublishUpdateAsync(time.GetUtcNow(), ct), "show the restart", ct);
            log($"Home Assistant connector: self-update: restarting into {release.Version}");
            await updates.ApplyAndRestartAsync(release);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception e)
        {
            var why = e.Message;
            lock (gate)
            {
                updateProgress = null;
                updateAttempt = null;
                updateAttemptHere = false;
                updateVerdict = ("failed", why, time.GetUtcNow() + options.UpdateVerdict);
            }
            SaveLedger();
            log($"Home Assistant connector: self-update{(target is null ? "" : $" to {target}")} did not start: {why}");
            await SayAsync(() => PublishUpdateAsync(time.GetUtcNow(), ct), "say the update did not start", ct);
            await TellAsync($"Bridge update failed on {options.MachineName}", $"The bridge update did not start: {why}", ct);
        }
    }

    // What the update beside the passes says about itself: best effort, as the update must not
    // depend on Home Assistant (or on agent-ha-bridge not having started meanwhile, which refuses
    // the write).
    // A request that timed out is one of those failures (HttpClient's timeout is a cancellation);
    // only the update itself stopping is not.
    async Task SayAsync(Func<Task> say, string what, CancellationToken ct)
    {
        try { await say(); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception e) { log($"Home Assistant connector could not {what}: {Describe(e)}"); }
    }

    // A notice answering a press: sent now, or kept and tried again with the passes until Home
    // Assistant takes it, so a failure it reports is not lost to a moment's refusal. Never throws but
    // for the connector stopping.
    async Task TellAsync(string title, string message, CancellationToken ct)
    {
        lock (gate) { noticePending = (++noticeSeq, title, message); }
        await SendNoticeAsync(ct);
    }

    // Sends whichever notice is newest when its turn comes, so one queued behind a newer one is
    // never sent after it.
    async Task SendNoticeAsync(CancellationToken ct)
    {
        await noticeSend.WaitAsync(ct);
        try
        {
            (long Seq, string Title, string Message)? pending;
            lock (gate) { pending = noticePending; }
            if (pending is not { } n) { return; }
            try
            {
                await NoticeAsync(n.Title, n.Message, ct);
                lock (gate) { if (noticePending?.Seq == n.Seq) { noticePending = null; } }
                Resolved("update-notice");
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception e)
            {
                lock (gate) { nextNoticeTry = time.GetUtcNow() + options.ButtonsRetry; }
                Problem("update-notice", $"Home Assistant connector could not send \"{n.Title}\": {Describe(e)}; trying again");
            }
        }
        finally { noticeSend.Release(); }
    }

    // The update notices all replace one another (notification_id agent_bridge_update_<slug>).
    Task NoticeAsync(string title, string message, CancellationToken ct) =>
        ha.CallServiceAsync("persistent_notification", "create", new JsonObject
        {
            ["title"] = title,
            ["message"] = message,
            ["notification_id"] = $"agent_bridge_update_{Slug}",
        }, ct);

    // The entity as things stand, published when that differs from what was published last. Shared
    // by the passes and the update beside them, so neither publishes over the other with older news.
    async Task PublishUpdateAsync(DateTimeOffset now, CancellationToken ct)
    {
        await updatePublish.WaitAsync(ct);
        try
        {
            JsonObject state, attributes;
            lock (gate)
            {
                if (updateVerdict is { } v && now >= v.Until) { updateVerdict = null; }
                var running = updateServing && updateProgress is not null && (installing is { IsCompleted: false } || updateAttemptHere);
                // Without the buttons the entity still says how an update ended (its outcome).
                var (stage, proportion, detail) = running ? (updateProgress!.Value.Stage, updateProgress.Value.Proportion, "")
                    : updateVerdict is { } verdict ? (verdict.Stage, (double?)null, verdict.Detail) : ("", (double?)null, "");
                state = updateServing
                    ? HaPayloads.UpdateState(Installed, updateLatest, updateUrl, updateNotes, running, proportion)
                    : HaPayloads.UpdateState(options.Version);
                attributes = HaPayloads.UpdateAttributes(stage, detail);
            }
            var signature = HaContract.Serialize(state) + HaContract.Serialize(attributes);
            if (signature == updateSignature) { return; }
            await PublishAsync(HaContract.UpdateStateTopic(Slug), state, true, ct);
            await PublishAsync(HaContract.UpdateAttributesTopic(Slug), attributes, true, ct);
            updateSignature = signature;
        }
        finally { updatePublish.Release(); }
    }

    async Task StopUpdatesAsync()
    {
        await updateCancel.CancelAsync();
        try { if (installing is { } i) { await i; } } catch (Exception e) when (e is OperationCanceledException or AgentHaBridgeRunning) { }
        try { if (updateCheck is { } c) { await c; } } catch (Exception) { }
    }
}
