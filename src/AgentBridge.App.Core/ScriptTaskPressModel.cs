using AgentBridge.Local;

namespace AgentBridge.App.Core;

// The two launcher files, read without elevation. Offered is the one shipped beside the app, or null when none ships.
public interface ILauncherFiles
{
    LauncherFile? Offered();
    LauncherFile? Installed();
}

// Install is the launcher to put in place, or null to leave the installed one; the task of the plan is registered either way.
public sealed record ElevatedRequest(ScriptTaskPlan Plan, LauncherFile? Install);

// The ONE thing that shows the Windows allow-changes prompt. Only ScriptTaskPressModel.ConfirmAsync calls it, for a person's Confirm (owner answer Q-run-3, 2026-11-24).
public interface IScriptTaskElevation
{
    Task<ElevatedResult> RunAsync(ElevatedRequest request, CancellationToken ct);
}

// What the person is shown before confirming, and what that Confirm is for.
public sealed record ScriptTaskPreview(ScriptTaskPlan Plan, LauncherChange Change, LauncherFile Offered, LauncherFile? Installed, string Text);

// The app's task-bound mint press (design/script-credentials-run.md sections 4 and 8): preview, one Confirm, the elevated step, then the host's mint of exactly what was shown.
// It has no timer, refresh or startup path, and it never sees a token.
public sealed class ScriptTaskPressModel(HostConnection host, ILauncherFiles launchers, IScriptTaskElevation elevation, string userSid, string interpreter, string installPath)
{
    // Previews made here and not yet confirmed, by reference: a Confirm is for exactly one of them, once.
    readonly HashSet<ScriptTaskPreview> shown = new(ReferenceEqualityComparer.Instance);
    int running;

    public bool Available => host.State == LinkState.Connected && host.Can(HostOps.ScriptCredentialsCapability) && launchers.Offered() is not null;
    public string? Notice { get; private set; }

    public ScriptTaskPreview? Preview(string name, string script, IReadOnlyList<string> extra, int everyMinutes)
    {
        Notice = null;
        if (!Available || launchers.Offered() is not { } offered) { return Say("Scheduled scripts are not available on this PC."); }
        if (!ScriptTaskPlan.TryCreate(name, userSid, installPath, interpreter, script, extra, everyMinutes, out var plan, out var why)) { return Say(why); }
        var installed = launchers.Installed();
        var change = ScriptLauncherRules.Decide(installed, offered);
        var launcher = change switch
        {
            LauncherChange.Install => $"The launcher version {offered.Version} will be installed.",
            LauncherChange.Keep => $"The installed launcher, version {offered.Version}, is kept.",
            LauncherChange.Replace => $"The launcher will be replaced: version {installed!.Version} by {offered.Version}. Every other scheduled script bound to the old launcher will stop until you confirm it again here.",
            _ => null,
        };
        if (launcher is null)
        {
            return Say(change switch
            {
                LauncherChange.Older => $"The installed launcher ({installed!.Version}) is newer than this app's ({offered.Version}); it is never replaced by an older one. Update the app.",
                LauncherChange.Conflict => $"The installed launcher has the same version but a different file from this app's ({offered.Version}); nothing is changed.",
                _ => "A launcher file could not be read, so nothing is changed.",
            });
        }
        var preview = new ScriptTaskPreview(plan!, change, offered, installed,
            $"{plan!.Summary}\n{launcher}\nWhen you confirm, Windows asks you to allow changes, then a credential bound to this task is created.");
        shown.Add(preview);
        return preview;
    }

    // The person's Confirm of one preview. True only when the host minted the credential.
    public async Task<bool> ConfirmAsync(ScriptTaskPreview preview, CancellationToken ct = default)
    {
        // A second press while a prompt may be up does nothing at all.
        if (Interlocked.Exchange(ref running, 1) != 0) { return false; }
        try
        {
            Notice = null;
            if (!shown.Remove(preview)) { return Fail("Review what will run again before confirming."); }
            if (!Available) { return Fail("The host is not available; nothing was changed."); }
            if (launchers.Offered() != preview.Offered || launchers.Installed() != preview.Installed) { return Fail("The launcher changed since it was shown; nothing was changed. Review it again."); }
            var swap = preview.Change != LauncherChange.Keep;
            ElevatedResult result;
            try { result = await elevation.RunAsync(new(preview.Plan, swap ? preview.Offered : null), ct); }
            catch (Exception e) when (e is IOException or InvalidOperationException or System.ComponentModel.Win32Exception) { result = ElevatedResult.Failed; }
            if (result != ElevatedResult.Done) { return Fail(Explain(result)); }
            try
            {
                var asked = await host.CallAsync(HostOps.ScriptConfirm, new { op = HostOps.ScriptAdd, name = preview.Plan.Name });
                await host.CallAsync(HostOps.ScriptAdd, new
                {
                    name = preview.Plan.Name, confirm = asked.GetProperty("confirm").GetString(), task = preview.Plan.Task, files = preview.Plan.Extra, shown = preview.Plan.Files,
                });
                return true;
            }
            catch (Exception e) when (e is InvalidOperationException or IOException or TimeoutException or HostErrorException)
            {
                return Fail($"The task is set up, but no credential was created: {e.Message}"
                    + (preview.Change == LauncherChange.Replace ? " The launcher was replaced, so scheduled scripts bound to the old one stay stopped until they are confirmed here." : ""));
            }
        }
        finally { Volatile.Write(ref running, 0); }
    }

    static string Explain(ElevatedResult result) => result switch
    {
        ElevatedResult.Cancelled => "Nothing was changed: Windows was not allowed to make the changes.",
        ElevatedResult.OlderLauncher => "A newer launcher is already installed; it was not replaced.",
        ElevatedResult.ChangedSinceShown => "A file changed since it was shown; review it again.",
        ElevatedResult.NotLocked => "A file or folder can be changed without administrator rights, so the credential was not created.",
        ElevatedResult.TaskNotOurs => "A task of that name exists and was not made by this app; it was left alone.",
        _ => "The setup step did not finish. No credential was created; review it and try again.",
    };

    ScriptTaskPreview? Say(string notice) { Notice = notice; return null; }
    bool Fail(string notice) { Notice = notice; return false; }
}
