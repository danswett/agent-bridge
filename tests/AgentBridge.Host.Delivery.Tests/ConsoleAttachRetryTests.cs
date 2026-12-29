using AgentBridge.Host.Delivery.Windows;
using Xunit;

// #6168: the worker's second attach to one console, straight after its own detach, is sometimes
// refused with error 1. The policy is tested here with no console: the attempts are a script.
public sealed class ConsoleAttachRetryTests
{
    // Runs one attach against the scripted outcomes (null: attached), recording every wait.
    static (int? Error, int Retries, int Attempts, List<int> Pauses) Run(ConsoleAttachRetry retry, params int?[] outcomes)
    {
        var attempts = 0;
        var pauses = new List<int>();
        var error = retry.Attach(() => outcomes[Math.Min(attempts++, outcomes.Length - 1)], pauses.Add, out var retries);
        return (error, retries, attempts, pauses);
    }

    [Fact]
    public void An_attach_that_succeeds_at_once_waits_for_nothing()
    {
        var (error, retries, attempts, pauses) = Run(new ConsoleAttachRetry(), (int?)null);

        Assert.Null(error);
        Assert.Equal((0, 1), (retries, attempts));
        Assert.Empty(pauses);
    }

    [Fact]
    public void An_attach_refused_with_error_1_is_tried_again_after_each_step_until_it_succeeds()
    {
        var (error, retries, attempts, pauses) = Run(new ConsoleAttachRetry(), 1, 1, 1, null);

        Assert.Null(error);
        Assert.Equal((3, 4), (retries, attempts));
        Assert.Equal([ConsoleAttachRetry.StepMs, ConsoleAttachRetry.StepMs, ConsoleAttachRetry.StepMs], pauses);
    }

    [Theory]
    [InlineData(5)]   // access denied: the session is elevated
    [InlineData(6)]   // invalid handle: no console
    [InlineData(31)]  // the process is not attached to one yet
    [InlineData(87)]  // invalid parameter: no such process
    [InlineData(0)]   // a failure that names no error is still a failure
    [InlineData(2)]
    public void Any_other_error_fails_at_once_with_that_error(int code)
    {
        var (error, retries, attempts, pauses) = Run(new ConsoleAttachRetry(), code, null);

        Assert.Equal(code, error);
        Assert.Equal((0, 1), (retries, attempts));
        Assert.Empty(pauses);
    }

    [Fact]
    public void An_error_other_than_1_met_while_retrying_ends_the_retries_as_itself()
    {
        var (error, retries, attempts, _) = Run(new ConsoleAttachRetry(), 1, 1, 87, null);

        Assert.Equal(87, error);
        Assert.Equal((2, 3), (retries, attempts));
    }

    [Fact]
    public void An_attach_refused_for_the_whole_bound_fails_with_error_1_as_it_did_before()
    {
        var (error, retries, attempts, pauses) = Run(new ConsoleAttachRetry(), 1);

        Assert.Equal(ConsoleAttachRetry.RetryableError, error);
        Assert.Equal(ConsoleAttachRetry.AttachBoundMs / ConsoleAttachRetry.StepMs, retries);
        Assert.Equal(retries + 1, attempts);
        Assert.Equal(ConsoleAttachRetry.AttachBoundMs, pauses.Sum());
        Assert.All(pauses, pause => Assert.Equal(ConsoleAttachRetry.StepMs, pause));
    }

    [Fact]
    public void An_attach_that_succeeds_on_the_last_attempt_the_bound_allows_is_attached()
    {
        var last = ConsoleAttachRetry.AttachBoundMs / ConsoleAttachRetry.StepMs;
        var outcomes = Enumerable.Repeat<int?>(1, last).Append(null).ToArray();

        var (error, retries, _, _) = Run(new ConsoleAttachRetry(), outcomes);

        Assert.Null(error);
        Assert.Equal(last, retries);
    }

    [Fact]
    public void Each_attach_has_its_own_bound_and_the_process_one_bound_over_them_all()
    {
        var retry = new ConsoleAttachRetry();
        var waited = 0;
        var full = ConsoleAttachRetry.ProcessBoundMs / ConsoleAttachRetry.AttachBoundMs;
        for (var i = 0; i < full; i++)
        {
            // Each fresh attach may wait its whole bound again, however long the one before did.
            var (error, _, _, pauses) = Run(retry, 1);
            Assert.Equal(1, error);
            Assert.Equal(ConsoleAttachRetry.AttachBoundMs, pauses.Sum());
            waited += pauses.Sum();
        }
        Assert.Equal(ConsoleAttachRetry.ProcessBoundMs, waited);

        // The process's bound is spent: a refusal now fails at once, and a success is still one.
        var spent = Run(retry, 1, null);
        Assert.Equal((1, 0, 1), (spent.Error, spent.Retries, spent.Attempts));
        Assert.Empty(spent.Pauses);
        Assert.Null(Run(retry, (int?)null).Error);
    }

    [Fact]
    public void The_bounds_stay_far_inside_what_the_host_allows_a_worker()
    {
        // WorkerInjector gives a screen read, a widen and an identity 10 s, and a plan its own
        // pauses and 15 s more. A sleep may run a timer tick (about 16 ms) past each step.
        const int tickMs = 16;
        Assert.InRange(ConsoleAttachRetry.StepMs, 10, 20);
        Assert.Equal(500, ConsoleAttachRetry.AttachBoundMs);
        Assert.True(ConsoleAttachRetry.AttachBoundMs / ConsoleAttachRetry.StepMs * (ConsoleAttachRetry.StepMs + tickMs) < 10_000 / 2);
        Assert.True(ConsoleAttachRetry.ProcessBoundMs / ConsoleAttachRetry.StepMs * (ConsoleAttachRetry.StepMs + tickMs) < 15_000);
    }

    [Theory]
    [InlineData("note attach retried 2 40\n", "note attach retried 2 40")]
    [InlineData("note attach retried 1 20\r\nnote attach retried 25 500\n", "note attach retried 1 20|note attach retried 25 500")]
    [InlineData("", "")]
    [InlineData("Unhandled exception. System.IO.IOException: C:\\somewhere\\secret\n", "")]
    [InlineData("note attach retried two 40\n", "")]
    [InlineData("note attach retried 2 40 and more\n", "")]
    [InlineData("note something else 2 40\n", "")]
    [InlineData(" note attach retried 2 40\n", "")]
    public void The_host_logs_only_the_workers_retry_notes_from_its_stderr(string stderr, string notes)
    {
        Assert.Equal(notes.Split('|', StringSplitOptions.RemoveEmptyEntries), WorkerInjector.Notes(stderr));
    }
}
