using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentBridge.Host.Migration;
using AgentBridge.Transport;

namespace AgentBridge.Host;

// Only an authenticated person-command adapter may supply authorize; this seam never authenticates an agent.
internal sealed class HostConfigChanges
{
    internal sealed record Result(string Outcome, HostConfigEvent? Event = null, string? Problem = null);
    readonly string folder;
    readonly HostConfigJournal journal;
    readonly Action<string> log;

    internal HostConfigChanges(string folder, P256KeyPair key, Action<string> log, HostConfigJournal? journal = null)
    { this.folder = folder; this.log = log; this.journal = journal ?? new(folder, key, log); }

    internal Result Apply(Guid request, string device, string payload, string revision, bool? value, Func<string?> authorize) =>
        Execute(request, device, payload, revision, value, null, authorize);
    internal Result Undo(Guid request, string device, string payload, string revision, Guid change, Func<string?> authorize) =>
        Execute(request, device, payload, revision, null, change, authorize);

    Result Execute(Guid request, string device, string payload, string revision, bool? value, Guid? undoOf, Func<string?> authorize)
    {
        var prepared = false; var attempted = false;
        FileStream? held = null;
        try
        {
            held = HostConfigFile.Lock(folder);
            if (authorize() is { } refusal) { return Refuse(refusal); }
            var history = journal.History();
            if (history.Problem is { } unavailable) { return Refuse(unavailable); }
            var events = history.Events!;
            var prior = events.LastOrDefault(e => e.Intent.Request == request);
            if (prior is not null)
            {
                var intent = prior.Intent;
                if (intent.Device != device || intent.PayloadSha256 != payload || intent.BeforeRevision != revision
                    || intent.UndoOf != undoOf || undoOf is null && intent.Value != value)
                { return Refuse("request-conflict"); }
                return prior.Phase switch
                {
                    "applied" => new("applied", prior),
                    "failed" => new("refused", prior, "change-failed"),
                    _ => new("unconfirmed", prior, "change-unconfirmed"),
                };
            }
            HostConfigEvent? target = null;
            if (undoOf is { } change)
            {
                target = events.LastOrDefault(e => e.Intent.Request == change);
                if (target is not { Phase: "applied", Intent.UndoOf: null }
                    || events.LastOrDefault(e => e.Phase == "applied")?.Intent.Request != change)
                { return Refuse("undo-conflict"); }
                value = target.Intent.Before;
            }
            var plan = LaneDeliveryConfig.Prepare(folder, revision, value,
                target is not null && !target.Intent.ParentPresent, target is not null && !target.Intent.FilePresent);
            var current = plan.Before;
            if (target is not null && current.Value != target.Intent.Value) { return Refuse("undo-conflict"); }
            var next = new HostConfigIntent(request, device, payload, current.Revision, current.FilePresent,
                current.ParentPresent, current.Value, value, DateTimeOffset.UtcNow, undoOf);
            var intentResult = journal.Prepare(next);
            if (intentResult.Problem is { } problem) { return Refuse(problem); }
            prepared = true;
            if (authorize() is { } changedPolicy) { return Close("refused", "failed", changedPolicy); }
            attempted = true;
            LaneDeliveryConfig.Commit(folder, plan);
            var terminal = journal.Complete(request, "applied", plan.AfterRevision);
            return terminal.Problem is null ? new("applied", terminal.Event)
                : new("unconfirmed", intentResult.Event, "change-unconfirmed");
        }
        catch (DurableFile.ChangedMeanwhileException)
        {
            return prepared ? Close("refused", "failed", "config-conflict") : Refuse("config-conflict");
        }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException
            or CryptographicException or JsonException or DecoderFallbackException or System.Security.SecurityException)
        {
            log($"host config transaction unavailable ({e.GetType().Name}); no successful change is claimed");
            return prepared ? Close(attempted ? "unconfirmed" : "refused", attempted ? "unconfirmed" : "failed", "config-unavailable")
                : new("refused", Problem: "config-unavailable");
        }
        finally { held?.Dispose(); }

        Result Close(string outcome, string phase, string problem)
        {
            var terminal = journal.Complete(request, phase);
            log("host config transaction did not complete as requested");
            return new(terminal.Problem is null ? outcome : "unconfirmed", terminal.Event, terminal.Problem ?? problem);
        }
    }

    Result Refuse(string problem)
    {
        log("host config change refused; no config effect was attempted");
        return new("refused", Problem: problem);
    }
}
