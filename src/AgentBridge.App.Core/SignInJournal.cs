using AgentBridge.Host.Core.Diagnostics;
using AgentBridge.Local;
using AgentBridge.Protocol;

namespace AgentBridge.App.Core;

// #7608: how a device-flow sign-in ended, in the app's diagnostics journal, the one a feedback report carries (the host's is
// never in it). A closed outcome and, for a relay's HTTP refusal, its status: never the code, the account or the error's text.
// Once per sign-in, by the host run's attempt number: statuses are pushed coalesced, so an attempt that started and failed between
// two pushes is still one that ended. What had ended before this reader's first status is not this run's to say; a host run this
// reader had not seen (hostRun, its start) numbers its attempts from 1, all after that first status.
public sealed class SignInJournal(IDiagnosticsJournal journal)
{
    readonly Lock gate = new();
    // The newest attempt of the host run recorded, or ended before the first status; null before that status.
    int? last;
    DateTimeOffset run;

    public void Observe(SignInStatus? signIn, DateTimeOffset hostRun)
    {
        if (signIn is null) { return; }
        JournalEntry? entry;
        lock (gate)
        {
            if (last is null) { (last, run) = (signIn.State == SignInState.Pending ? signIn.Attempt - 1 : signIn.Attempt, hostRun); return; }
            if (hostRun != run) { (last, run) = (0, hostRun); }
            if (signIn.State == SignInState.Pending || signIn.Attempt <= last) { return; }
            last = signIn.Attempt;
            entry = Entry(signIn);
        }
        try { journal.Record(entry); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    public static JournalEntry Entry(SignInStatus signIn) => signIn.State != SignInState.Failed
        ? JournalContract.Draft(JournalKind.SignInEnded, JournalOutcome.Ok)
        : (signIn.Failure ?? SignInFailure.Other) switch
        {
            SignInFailure.Unreachable => JournalContract.Draft(JournalKind.SignInEnded, JournalOutcome.Unavailable),
            SignInFailure.Refused => JournalContract.Draft(JournalKind.SignInEnded, JournalOutcome.Refused, signIn.HttpStatus),
            SignInFailure.Denied => JournalContract.Draft(JournalKind.SignInEnded, JournalOutcome.Refused),
            SignInFailure.Expired => JournalContract.Draft(JournalKind.SignInEnded, JournalOutcome.TimedOut),
            SignInFailure.Cancelled => JournalContract.Draft(JournalKind.SignInEnded, JournalOutcome.Cancelled),
            _ => JournalContract.Draft(JournalKind.SignInEnded, JournalOutcome.Failed),
        };
}
