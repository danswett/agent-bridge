using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace AgentBridge.FeedbackInbox;

// The scheduled inbox sweep, every PollInterval; Enabled (off by default) is the processor's kill switch. With a writer
// lock (#6309) a sweep goes ahead only while this worker alone holds it: another worker writing skips this sweep, and the
// next poll tries again.
public sealed class FeedbackInboxWorker(
    FeedbackInboxOptions options,
    FeedbackInboxProcessor processor,
    ILogger<FeedbackInboxWorker> logger,
    TimeProvider? timeProvider = null,
    IFeedbackInboxWriterLock? writerLock = null) : BackgroundService
{
    readonly TimeProvider time = timeProvider ?? TimeProvider.System;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(options.PollInterval, time);
        while (true)
        {
            try
            {
                // Disabled: nothing at all, not even the lock's file.
                using var writer = options.Enabled ? writerLock?.TryTakeWriter() : null;
                if (options.Enabled && writerLock is not null && writer is null)
                {
                    logger.LogWarning(
                        "Feedback inbox sweep skipped: another inbox worker is writing. Retrying after {PollInterval}.",
                        options.PollInterval);
                }
                else
                {
                    await processor.ProcessAsync(stoppingToken);
                }
            }
            catch (FeedbackInboxRepositoryNotPrivateException)
            {
                logger.LogError(
                    "Feedback inbox is paused because its configured repository is public; pending bundles are untouched. Rechecking after {PollInterval}.",
                    options.PollInterval);
            }
            catch (FeedbackInboxTransientException)
            {
                logger.LogWarning(
                    "Feedback inbox sweep failed transiently; pending bundles will be retried after {PollInterval}.",
                    options.PollInterval);
            }

            if (!await timer.WaitForNextTickAsync(stoppingToken)) { break; }
        }
    }
}
