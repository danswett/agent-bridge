using System.Text.Json;
using AgentBridge.Host.Fleet;
using Microsoft.Extensions.Time.Testing;
using Xunit;

// S4b-1: one reader per claimed family, the coordinator's claim handed to it once it is published, renewed as the reader until final.
public sealed class ReviewReadersTests
{
    static readonly string Head = new('b', 40);
    readonly FakeTimeProvider time = new();
    readonly List<JsonElement> sent = [];
    readonly List<ReviewReaders.Launch> launched = [];
    readonly HashSet<string> alive = ["reader-gpt"];
    Func<JsonElement, string?> reply = _ => null;
    Func<ReviewReaders.Launch, string?> started = l => "reader-" + l.Family;

    ReviewReaders Readers() => new((message, _) =>
    {
        JsonElement m;
        lock (sent) { m = JsonSerializer.SerializeToElement(message(sent.Count + 1)); sent.Add(m); }
        return Task.FromResult<JsonElement?>(JsonSerializer.SerializeToElement(new { t = "review-result", id = 1, error = reply(m) }));
    }, (l, _) => { launched.Add(l); return Task.FromResult(started(l)); }, alive.Contains,
        new Dictionary<string, string> { ["gpt"] = "gpt-6.1-sol", ["claude"] = "claude-sonnet-5.5" }, time);

    string[] Ops() { lock (sent) { return [.. sent.Select(m => $"{m.GetProperty("t").GetString()}:{m.GetProperty("readerSession").GetString()}")]; } }

    async Task Until(Func<bool> done)
    {
        for (var i = 0; i < 500 && !done(); i++) { await Task.Delay(10); }
        Assert.True(done());
    }

    // The loop arms its next delay after a step's sends, so advance in steps until the expected effect shows.
    async Task AdvanceUntil(TimeSpan step, Func<bool> done)
    {
        for (var i = 0; i < 500 && !done(); i++) { time.Advance(step); await Task.Delay(10); }
        Assert.True(done());
    }

    [Fact]
    public async Task A_reader_is_handed_the_claim_once_published_and_renewed_as_itself_until_its_record_is_final()
    {
        var published = false;
        reply = m => m.GetProperty("t").GetString() switch
        {
            "review-handover" => published ? null : "not-allowed",
            "review-claim" => Ops().Count(o => o == "review-claim:reader-gpt") >= 2 ? "final" : null,
            _ => "unexpected",
        };
        var readers = Readers();
        var run = readers.RunAsync("danswett/agent-bridge", 7304, Head, "chief-1", ["gpt"]);
        await Until(() => Ops().Length == 1);
        var launch = Assert.Single(launched);
        Assert.Equal(("gpt", "gpt-6.1-sol"), (launch.Family, launch.Model));
        Assert.Contains($"--repository danswett/agent-bridge --pr 7304 --head {Head}", launch.Prompt);
        Assert.DoesNotContain("--profile", launch.Prompt);
        Assert.Contains($"--head {Head} --profile work --verdict CLEAN", ReviewReaders.Prompt("danswett/agent-bridge", 7304, Head, "gpt", "work"));
        Assert.Equal("reader-gpt", sent[0].GetProperty("toSession").GetString());
        Assert.Null(readers.Of("reader-gpt"));
        published = true;
        await AdvanceUntil(ReviewReaders.Retry, () => readers.Of("reader-gpt") is not null);
        Assert.Equal(new ReviewReaders.Reading("danswett/agent-bridge", 7304, Head, "gpt"), readers.Of("reader-gpt"));
        Assert.Equal(3, Ops().Length);                                  // renewed at once: the handover kept the coordinator's lease
        Assert.Equal("gpt-6.1-sol", sent[2].GetProperty("model").GetString());
        Assert.False(sent[2].TryGetProperty("handover", out _));
        await AdvanceUntil(ReviewReaders.Renewal, () => run.IsCompleted);
        await run;
        Assert.Equal(["review-handover:chief-1", "review-handover:chief-1", "review-claim:reader-gpt", "review-claim:reader-gpt"], Ops());
        Assert.Null(readers.Of("reader-gpt"));
    }

    [Fact]
    public async Task A_claim_never_handed_over_is_released_as_the_coordinator()
    {
        started = l => l.Family == "gpt" ? null : "reader-claude";      // gpt never started; claude's handover is refused for good
        reply = m => m.GetProperty("t").GetString() == "review-handover" ? "stale" : null;
        await Readers().RunAsync("danswett/agent-bridge", 7304, Head, "chief-1", ["gpt", "claude"]);
        Assert.Equal(2, launched.Count);
        Assert.Equal(["review-handover:chief-1", "review-release:chief-1", "review-release:chief-1"], Ops().Order(StringComparer.Ordinal));

        sent.Clear();
        started = l => "reader-" + l.Family;
        reply = _ => "not-allowed";                                     // never published within the window
        var run = Readers().RunAsync("danswett/agent-bridge", 7304, Head, "chief-1", ["gpt"]);
        await AdvanceUntil(ReviewReaders.Retry, () => run.IsCompleted);
        await run;
        Assert.Equal("review-release:chief-1", Ops()[^1]);
        Assert.Equal(ReviewReaders.HandoverWindow / ReviewReaders.Retry, Ops().Count(o => o.StartsWith("review-handover", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task A_malformed_head_or_a_full_host_launches_nothing_and_releases()
    {
        await Readers().RunAsync("danswett/agent bridge", 7304, Head, "chief-1", ["gpt"]);
        await Readers().RunAsync("danswett/agent-bridge", 7304, "B" + Head[1..], "chief-1", ["gpt"]);
        Assert.Empty(launched);
        Assert.Equal(["review-release:chief-1", "review-release:chief-1"], Ops());

        sent.Clear();
        alive.Clear();
        var hold = new TaskCompletionSource<string?>();
        var launches = 0;
        var full = new ReviewReaders((message, _) => Task.FromResult<JsonElement?>(JsonSerializer.SerializeToElement(new { t = "review-result", id = 1, error = (string?)null })),
            (_, _) => { launches++; return hold.Task; }, alive.Contains, new Dictionary<string, string> { ["gpt"] = "g" }, time);
        var waiting = Enumerable.Range(1, ReviewReaders.MaxReaders).Select(pr => full.RunAsync("danswett/agent-bridge", pr, Head, "chief-1", ["gpt"])).ToList();
        Assert.True(full.RunAsync("danswett/agent-bridge", 99, Head, "chief-1", ["gpt"]).IsCompleted);   // the ninth: no launch to wait on
        Assert.Equal(ReviewReaders.MaxReaders, launches);
        hold.SetResult(null);
        await Task.WhenAll(waiting);
    }

    [Fact]
    public async Task Renewal_stops_once_the_reader_is_gone_and_nothing_is_released()
    {
        var readers = Readers();
        var run = readers.RunAsync("danswett/agent-bridge", 7304, Head, "chief-1", ["gpt"]);
        await Until(() => readers.Of("reader-gpt") is not null);
        alive.Clear();
        time.Advance(ReviewReaders.Renewal);
        await run;
        Assert.Equal(["review-handover:chief-1", "review-claim:reader-gpt"], Ops());
        Assert.Null(readers.Of("reader-gpt"));
    }

    [Fact]
    public async Task Stopping_before_the_handover_still_releases_the_coordinator_claim()
    {
        reply = _ => "not-allowed";
        using var stop = new CancellationTokenSource();
        var run = Readers().RunAsync("danswett/agent-bridge", 7304, Head, "chief-1", ["gpt"], stop.Token);
        await Until(() => Ops().Length == 1);
        stop.Cancel();
        await run;
        Assert.Equal(["review-handover:chief-1", "review-release:chief-1"], Ops());
    }

    [Fact]
    public async Task A_stale_handover_after_an_unanswered_one_is_settled_by_the_reader_renewal()
    {
        // The first reply is lost after the relay moved the claim, so the retry finds it already handed (stale).
        reply = m => m.GetProperty("t").GetString() switch
        {
            "review-handover" => Ops().Length == 1 ? "unavailable" : "stale",
            _ => null,
        };
        var readers = Readers();
        var run = readers.RunAsync("danswett/agent-bridge", 7304, Head, "chief-1", ["gpt"]);
        await Until(() => Ops().Length == 1);
        await AdvanceUntil(ReviewReaders.Retry, () => readers.Of("reader-gpt") is not null);
        Assert.Equal(["review-handover:chief-1", "review-handover:chief-1", "review-claim:reader-gpt"], Ops());
        alive.Clear();
        await AdvanceUntil(ReviewReaders.Renewal, () => run.IsCompleted);
        Assert.DoesNotContain("review-release:chief-1", Ops());

        sent.Clear();
        alive.Add("reader-gpt");
        reply = m => m.GetProperty("t").GetString() switch
        {
            "review-handover" => Ops().Length == 1 ? "unavailable" : "stale",
            "review-claim" => "held",                                   // it did not land: the coordinator's claim is let go
            _ => null,
        };
        run = readers.RunAsync("danswett/agent-bridge", 7304, Head, "chief-1", ["gpt"]);
        await Until(() => Ops().Length == 1);
        await AdvanceUntil(ReviewReaders.Retry, () => run.IsCompleted);
        Assert.Equal("review-release:chief-1", Ops()[^1]);
        Assert.Null(readers.Of("reader-gpt"));

        sent.Clear();
        reply = m => m.GetProperty("t").GetString() switch
        {
            "review-handover" => Ops().Length == 1 ? "unavailable" : "stale",
            "review-claim" => Ops().Length == 3 ? "unavailable" : null,  // the settling renewal is itself unanswered once
            _ => null,
        };
        run = readers.RunAsync("danswett/agent-bridge", 7304, Head, "chief-1", ["gpt"]);
        await Until(() => Ops().Length == 1);
        await AdvanceUntil(ReviewReaders.Retry, () => readers.Of("reader-gpt") is not null);
        Assert.Equal(["review-handover:chief-1", "review-handover:chief-1", "review-claim:reader-gpt", "review-claim:reader-gpt"], Ops());
        alive.Clear();
        await AdvanceUntil(ReviewReaders.Renewal, () => run.IsCompleted);
        Assert.DoesNotContain("review-release:chief-1", Ops());
    }

    // .NET's `$` also matches before a final newline; the relay refuses such a value, so it must launch nothing here either.
    [Fact]
    public async Task A_repository_or_head_with_a_trailing_newline_launches_nothing()
    {
        await Readers().RunAsync("danswett/agent-bridge\n", 7304, Head, "chief-1", ["gpt"]).WaitAsync(TimeSpan.FromSeconds(5));
        await Readers().RunAsync("danswett/agent-bridge", 7304, Head + "\n", "chief-1", ["gpt"]).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Empty(launched);
        Assert.Equal(["review-release:chief-1", "review-release:chief-1"], Ops());
    }

    // busy is contention and unknown may have committed: both are retried, and after an unknown one a stale handover is settled by renewal.
    [Fact]
    public async Task Busy_and_unknown_handovers_are_retried_and_settled_by_the_reader_renewal()
    {
        reply = m => m.GetProperty("t").GetString() switch
        {
            "review-handover" => Ops().Length switch { 1 => "busy", 2 => "unknown", _ => "stale" },
            _ => null,
        };
        var readers = Readers();
        var run = readers.RunAsync("danswett/agent-bridge", 7304, Head, "chief-1", ["gpt"]);
        await Until(() => Ops().Length == 1);
        await AdvanceUntil(ReviewReaders.Retry, () => readers.Of("reader-gpt") is not null);
        Assert.Equal(["review-handover:chief-1", "review-handover:chief-1", "review-handover:chief-1", "review-claim:reader-gpt"], Ops());
        alive.Clear();
        await AdvanceUntil(ReviewReaders.Renewal, () => run.IsCompleted);
        Assert.DoesNotContain("review-release:chief-1", Ops());
    }

    // A handover that landed unanswered, with the coordinator then gone: every retry is not-allowed, so the reader probes its own claim.
    [Fact]
    public async Task A_not_allowed_handover_after_an_unanswered_one_is_settled_by_the_reader_renewal()
    {
        reply = m => m.GetProperty("t").GetString() switch
        {
            "review-handover" => Ops().Length == 1 ? "unavailable" : "not-allowed",
            _ => null,
        };
        var readers = Readers();
        var run = readers.RunAsync("danswett/agent-bridge", 7304, Head, "chief-1", ["gpt"]);
        await Until(() => Ops().Length == 1);
        await AdvanceUntil(ReviewReaders.Retry, () => readers.Of("reader-gpt") is not null);
        Assert.Equal(["review-handover:chief-1", "review-handover:chief-1", "review-claim:reader-gpt"], Ops());
        alive.Clear();
        await AdvanceUntil(ReviewReaders.Renewal, () => run.IsCompleted);
        Assert.DoesNotContain("review-release:chief-1", Ops());

        // The reader is merely unpublished (its probe is refused too): retries stay bounded by the window, then the claim is released.
        sent.Clear();
        alive.Add("reader-gpt");
        reply = m => m.GetProperty("t").GetString() switch
        {
            "review-handover" => Ops().Length == 1 ? "unavailable" : "not-allowed",
            "review-claim" => "not-allowed",
            _ => null,
        };
        run = readers.RunAsync("danswett/agent-bridge", 7304, Head, "chief-1", ["gpt"]);
        await Until(() => Ops().Length == 1);
        await AdvanceUntil(ReviewReaders.Retry, () => run.IsCompleted);
        Assert.Equal("review-release:chief-1", Ops()[^1]);
        Assert.Null(readers.Of("reader-gpt"));
    }

    // #7366 review: a handover still unanswered when the window closes may have landed, so the reader's own claim settles it before any
    // release; a probe the reader does not own (a handover that never landed) still releases.
    [Fact]
    public async Task A_handover_unanswered_at_the_window_end_is_settled_by_the_reader_before_any_release()
    {
        reply = m => m.GetProperty("t").GetString() == "review-handover" ? "unavailable" : null;
        var readers = Readers();
        var run = readers.RunAsync("danswett/agent-bridge", 7304, Head, "chief-1", ["gpt"]);
        await Until(() => Ops().Length == 1);
        await AdvanceUntil(ReviewReaders.Retry, () => readers.Of("reader-gpt") is not null || run.IsCompleted);
        Assert.Equal(new ReviewReaders.Reading("danswett/agent-bridge", 7304, Head, "gpt"), readers.Of("reader-gpt"));
        Assert.Equal("review-claim:reader-gpt", Ops()[^1]);
        alive.Clear();
        await AdvanceUntil(ReviewReaders.Renewal, () => run.IsCompleted);
        Assert.DoesNotContain("review-release:chief-1", Ops());

        sent.Clear();
        alive.Add("reader-gpt");
        reply = m => m.GetProperty("t").GetString() switch { "review-handover" => "unknown", "review-claim" => "not-allowed", _ => null };
        run = readers.RunAsync("danswett/agent-bridge", 7304, Head, "chief-1", ["gpt"]);
        await Until(() => Ops().Length == 1);
        await AdvanceUntil(ReviewReaders.Retry, () => run.IsCompleted);
        Assert.Equal(["review-claim:reader-gpt", "review-release:chief-1"], Ops()[^2..]);
        Assert.Null(readers.Of("reader-gpt"));
    }

    // #7366 review: the reader probe at the window end can itself go unanswered; it is retried within the coordinator's lease, never
    // read as non-ownership, so a claim the reader may hold is not released.
    [Fact]
    public async Task An_unanswered_reader_probe_at_the_window_end_is_retried_before_any_release()
    {
        var probes = 0;
        reply = m => m.GetProperty("t").GetString() switch
        {
            "review-handover" => "unavailable",
            "review-claim" => ++probes == 1 ? "unavailable" : null,
            _ => null,
        };
        var readers = Readers();
        var run = readers.RunAsync("danswett/agent-bridge", 7304, Head, "chief-1", ["gpt"]);
        await Until(() => Ops().Length == 1);
        await AdvanceUntil(ReviewReaders.Retry, () => readers.Of("reader-gpt") is not null || run.IsCompleted);
        Assert.NotNull(readers.Of("reader-gpt"));
        Assert.DoesNotContain("review-release:chief-1", Ops());
        alive.Clear();
        await AdvanceUntil(ReviewReaders.Renewal, () => run.IsCompleted);
        Assert.DoesNotContain("review-release:chief-1", Ops());
    }

    // #7366 review: the three-hour lifetime runs from the reader's start, so the handover window is spent from it, not added to it.
    [Fact]
    public async Task A_reader_is_renewed_no_later_than_three_hours_after_it_starts()
    {
        var start = time.GetUtcNow();
        var last = start;
        reply = m =>
        {
            last = time.GetUtcNow();
            return m.GetProperty("t").GetString() == "review-handover" && last - start < TimeSpan.FromMinutes(9) ? "not-allowed" : null;
        };
        var readers = Readers();
        var run = readers.RunAsync("danswett/agent-bridge", 7304, Head, "chief-1", ["gpt"]);
        await Until(() => Ops().Length == 1);
        await AdvanceUntil(ReviewReaders.Retry, () => readers.Of("reader-gpt") is not null);
        await AdvanceUntil(ReviewReaders.Renewal, () => run.IsCompleted);
        Assert.True(last - start < ReviewReaders.Longest, $"{last - start}");
    }

    // The handover kept the coordinator's lease, so an unanswered first renewal is retried promptly, not five minutes on.
    [Fact]
    public async Task An_acknowledged_handover_retries_an_unanswered_first_renewal_promptly()
    {
        reply = m => m.GetProperty("t").GetString() switch
        {
            "review-claim" => Ops().Length == 2 ? "unavailable" : null,
            _ => null,
        };
        var readers = Readers();
        var start = time.GetUtcNow();
        var run = readers.RunAsync("danswett/agent-bridge", 7304, Head, "chief-1", ["gpt"]);
        await Until(() => Ops().Length == 2);
        await AdvanceUntil(ReviewReaders.Retry, () => Ops().Length == 3);
        Assert.True(time.GetUtcNow() - start < ReviewReaders.Renewal, $"{time.GetUtcNow() - start}");
        Assert.NotNull(readers.Of("reader-gpt"));
        alive.Clear();
        await AdvanceUntil(ReviewReaders.Renewal, () => run.IsCompleted);
    }

    // busy, unknown and not-allowed (a registry republication) are passing: the reader keeps renewing; final ends it.
    [Fact]
    public async Task Renewal_rides_out_recoverable_refusals_and_stops_on_final()
    {
        string[] renewals = [null!, "busy", "unknown", "not-allowed", "final"];
        reply = m => m.GetProperty("t").GetString() switch
        {
            "review-claim" => renewals[Ops().Count(o => o == "review-claim:reader-gpt") - 1],
            _ => null,
        };
        var readers = Readers();
        var run = readers.RunAsync("danswett/agent-bridge", 7304, Head, "chief-1", ["gpt"]);
        await Until(() => readers.Of("reader-gpt") is not null);
        await AdvanceUntil(ReviewReaders.Renewal, () => Ops().Length == 5);
        Assert.NotNull(readers.Of("reader-gpt"));
        await AdvanceUntil(ReviewReaders.Renewal, () => run.IsCompleted);
        Assert.Equal(6, Ops().Length);
        Assert.Null(readers.Of("reader-gpt"));
        Assert.DoesNotContain("review-release:chief-1", Ops());
    }

    [Fact]
    public async Task A_reader_left_running_after_a_failed_handover_still_counts_against_the_cap()
    {
        started = _ => $"reader-{launched.Count}";
        reply = m => m.GetProperty("t").GetString() == "review-handover" ? "stale" : null;
        var readers = Readers();
        for (var pr = 1; pr <= ReviewReaders.MaxReaders; pr++)
        {
            alive.Add($"reader-{pr}");
            await readers.RunAsync("danswett/agent-bridge", pr, Head, "chief-1", ["gpt"]);
        }
        await readers.RunAsync("danswett/agent-bridge", 99, Head, "chief-1", ["gpt"]);
        Assert.Equal(ReviewReaders.MaxReaders, launched.Count);
        alive.Remove("reader-3");
        await readers.RunAsync("danswett/agent-bridge", 100, Head, "chief-1", ["gpt"]);
        Assert.Equal(ReviewReaders.MaxReaders + 1, launched.Count);
    }
}
