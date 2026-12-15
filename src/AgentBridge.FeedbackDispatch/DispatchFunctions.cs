using AgentBridge.FeedbackInbox;
using Azure.Messaging.EventGrid;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Extensions.Logging;

namespace AgentBridge.FeedbackDispatch;

// The triggers. A bundle arriving in the feedback container starts the inbox sweep; the subscription filters to that container and
// this checks it again. The event's contents are never sent anywhere: only "something arrived". A failed dispatch throws, so Event
// Grid retries it (capped, then dead-lettered). The inbox sweep is idempotent and single-writer, so a repeat does nothing.
public sealed class DispatchFunctions(GitHubWorkflowDispatch dispatch, ILogger<DispatchFunctions> log)
{
    public const string FeedbackPrefix = "/blobServices/default/containers/feedback/";

    [Function("feedback-arrived")]
    public async Task Arrived([EventGridTrigger] EventGridEvent e, CancellationToken ct)
    {
        if (!GitHubWorkflowDispatch.IsFeedbackArrival(e.EventType, e.Subject)) { log.LogWarning("feedback-arrived: ignored an event that is not a feedback bundle"); return; }
        await dispatch.DispatchAsync(GitHubWorkflowDispatch.Inbox, ct);
        log.LogInformation("feedback-arrived: inbox dispatched");
    }

    // Every 15 minutes: publish-pending (its own cron is shed by GitHub).
    [Function("publish-pending-timer")]
    public async Task PublishPending([TimerTrigger("0 */15 * * * *")] TimerInfo timer, CancellationToken ct)
    {
        await dispatch.DispatchAsync(GitHubWorkflowDispatch.PublishPending, ct);
        log.LogInformation("publish-pending-timer: dispatched");
    }

    // Hourly: the inbox backstop, for an event that was lost or dead-lettered.
    [Function("inbox-backstop-timer")]
    public async Task InboxBackstop([TimerTrigger("0 7 * * * *")] TimerInfo timer, CancellationToken ct)
    {
        await dispatch.DispatchAsync(GitHubWorkflowDispatch.Inbox, ct);
        log.LogInformation("inbox-backstop-timer: dispatched");
    }
}
