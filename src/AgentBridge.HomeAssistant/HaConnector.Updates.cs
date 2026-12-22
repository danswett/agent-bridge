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
    // A press of Check that came while a check was already under way: answered by a check of its
    // own once that one is done, not by one begun before it.
    bool updateCheckQueued;
    // What the last check found: latest unknown (null) when it could not be established.
    string? updateLatest;
    // Whether any check has answered, either way, since this host started: until one has, the
    // version installed stands in for the latest; after, only a check changes it.
    bool updateCheckAnswered;
    string updateNotes = "";
    string? updateUrl;
    // How the last attempt ended, while it is still news (Set-DaemonUpdateVerdict).
    (string Stage, string Detail, DateTimeOffset Until)? updateVerdict;
    string? updateSignature;

    string UpdateEntity(string key) => HaContract.MachineEntityId("button", key, Slug);

    // Asked of the updater once per start: it reads the package's files. Known whether or not
    // checks are on, so an update's outcome is told even after they were turned off.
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
            StartCheck(now, pressed: true);
        }
        if (updateCheck is null && now >= nextUpdateCheck) { StartCheck(now, pressed: false); }
        await PublishUpdateAsync(now, ct);
    }

    // Get-BridgeUpdateStatus, forced or on the interval. Run beside the passes: a release feed
    // that is slow to answer must hold up no session's card.
    void StartCheck(DateTimeOffset now, bool pressed)
    {
        nextUpdateCheck = now + options.UpdateCheck;
        if (updateCheck is not null)
        {
            if (pressed) { updateCheckQueued = true; }
            return;
        }
        updateCheckPressed = pressed;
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
        // Cancelled only matters when the connector is stopping: otherwise it is a request that
        // timed out (HttpClient's timeout is a cancellation), and as much a failure as any other.
        if (done.IsCanceled && updateCancel.IsCancellationRequested) { return; }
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
                if (pressed)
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
                var (stage, detail) = updateVerdict is { } verdict ? (verdict.Stage, verdict.Detail) : ("", "");
                state = updateServing
                    ? HaPayloads.UpdateState(Installed, updateLatest, updateUrl, updateNotes, false, null)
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
        try { if (updateCheck is { } c) { await c; } } catch (Exception) { }
    }
}
