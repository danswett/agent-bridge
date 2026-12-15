using AgentBridge.App.Core;
using AgentBridge.Host.Core.Diagnostics;
using AgentBridge.Local;
using AgentBridge.Protocol;
using Xunit;

// #7608: a feedback report says how a sign-in ended, from the app's own journal: a closed outcome and an HTTP status, never text.
public sealed class SignInJournalTests
{
    readonly DiagnosticsJournal journal = new();
    static readonly DateTimeOffset Run = new(2026, 12, 15, 9, 0, 0, TimeSpan.Zero);

    IReadOnlyList<(JournalOutcome Outcome, int? Code)> Ended() => journal.Read(JournalContract.MaxEntries, JournalContract.MaxTotalBytes).Entries
        .Where(e => e.Kind == JournalKind.SignInEnded).Reverse().Select(e => (e.Outcome, e.Code)).ToList();

    [Fact]
    public void Each_sign_in_is_journalled_once_by_its_attempt_and_never_with_its_text()
    {
        var sink = new SignInJournal(journal);
        sink.Observe(new SignInStatus(SignInState.Idle), Run);
        sink.Observe(new SignInStatus(SignInState.Pending, Attempt: 1), Run);
        sink.Observe(new SignInStatus(SignInState.Pending, "ABCD-1234", "https://github.com/login/device", Attempt: 1), Run);
        var refused = new SignInStatus(SignInState.Failed, Error: "Response status code does not indicate success: 503 (dana@relay.example).",
            Failure: SignInFailure.Refused, HttpStatus: 503, Attempt: 1);
        sink.Observe(refused, Run);
        sink.Observe(refused, Run);
        // Started and failed between two pushes: the app never saw it pending.
        sink.Observe(new SignInStatus(SignInState.Failed, Error: "x", Failure: SignInFailure.Unreachable, Attempt: 2), Run);
        sink.Observe(new SignInStatus(SignInState.Pending, Attempt: 3), Run);
        sink.Observe(new SignInStatus(SignInState.Idle, Attempt: 3), Run);
        sink.Observe(new SignInStatus(SignInState.Idle, Attempt: 3), Run);

        Assert.Equal([(JournalOutcome.Refused, 503), (JournalOutcome.Unavailable, null), (JournalOutcome.Ok, null)], Ended());
        Assert.Equal(JournalFamily.SignIn, journal.Read(JournalContract.MaxEntries, JournalContract.MaxTotalBytes).Entries[0].Family);
        var text = System.Text.Json.JsonSerializer.Serialize(journal.Read(JournalContract.MaxEntries, JournalContract.MaxTotalBytes).Entries);
        Assert.DoesNotContain("dana", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("ABCD", text, StringComparison.Ordinal);
    }

    [Fact]
    public void What_ended_before_the_first_status_is_not_recorded_and_a_restarted_hosts_attempts_are()
    {
        var sink = new SignInJournal(journal);
        sink.Observe(new SignInStatus(SignInState.Failed, Error: "x", Failure: SignInFailure.Denied, Attempt: 4), Run);
        // The host restarted, and its first attempt began and failed before the app saw either it or the new run idle.
        sink.Observe(new SignInStatus(SignInState.Failed, Error: "x", Failure: SignInFailure.Expired, Attempt: 1), Run.AddMinutes(5));
        sink.Observe(new SignInStatus(SignInState.Pending, Attempt: 2), Run.AddMinutes(5));
        // Restarted again, its first status a pending attempt 1 below the last one seen.
        sink.Observe(new SignInStatus(SignInState.Pending, Attempt: 1), Run.AddMinutes(9));
        sink.Observe(new SignInStatus(SignInState.Failed, Error: "x", Failure: SignInFailure.Cancelled, Attempt: 1), Run.AddMinutes(9));
        Assert.Equal([(JournalOutcome.TimedOut, null), (JournalOutcome.Cancelled, null)], Ended());
    }

    [Theory]
    [InlineData(SignInFailure.Unreachable, null, JournalOutcome.Unavailable, null)]
    [InlineData(SignInFailure.Refused, 403, JournalOutcome.Refused, 403)]
    [InlineData(SignInFailure.Denied, null, JournalOutcome.Refused, null)]
    [InlineData(SignInFailure.Expired, null, JournalOutcome.TimedOut, null)]
    [InlineData(SignInFailure.Cancelled, null, JournalOutcome.Cancelled, null)]
    [InlineData(SignInFailure.Other, null, JournalOutcome.Failed, null)]
    [InlineData(null, null, JournalOutcome.Failed, null)]
    public void A_failure_is_journalled_by_its_closed_reason(SignInFailure? failure, int? status, JournalOutcome outcome, int? code)
    {
        var entry = SignInJournal.Entry(new SignInStatus(SignInState.Failed, Error: "x", Failure: failure, HttpStatus: status));
        Assert.Equal((JournalKind.SignInEnded, outcome, code), (entry.Kind, entry.Outcome, entry.Code));
    }
}
