namespace AgentBridge.Host.Delivery;

internal enum DoorbellKeys { Submitted, Interrupted, Uncertain, NotTyped, Cleared }

// #6335: the one composer guard, the only code that decides to put words into a session's box. It sits beside the reply,
// answer and launch paths so they type through it (slices 3-5) instead of keeping their own idle, empty-box and one-row rules.
// The console side. SubmitOwnPrefix is PR #5527's proof: the same request's recorded typed text, its native write
// evidence and an exact composer prefix. Matching the [ab:inbox shape is never proof, since anyone can type it.
internal interface IDoorbellComposer
{
    bool CanType(string session, string text) => true;
    // #6412: false when a fresh read shows the text plus cursor cannot fit the composer's one row; null when unknown.
    bool? Fits(string session, string text) => null;
    // #5968: re-reads the console fresh and runs `paste` (the caller's full fence) right before paste. Before Enter it proves a fresh
    // read holds exactly its own complete text in the composer (never an Empty screen), then runs `enter` (cancellation, uncertainty,
    // target identity). NotTyped: no key landed; a refusal after any key is Interrupted or Uncertain. The caller holds the session's
    // claim and the typing slot.
    DoorbellKeys Type(string session, string text, Func<bool> paste, Func<bool> enter);
    // #5984: `enter` runs after the fresh own-prefix proof read, right before Enter; false refuses it with no key.
    bool? SubmitOwnPrefix(string session, string text, Func<bool> enter);
    // Owner P0 (Dec 14): text this incarnation's box took whole whose Enter was sent, still there on a fresh exact read (absorbed),
    // is entered once more; false (no key) without that evidence or that box. The ringer bounds how often it asks. `recovered` names a
    // journal ring's incarnation (pid, start ticks) after a restart: that same live incarnation stands in for the lost write evidence.
    bool? ReenterOwn(string session, string text, Func<bool> enter, (int Pid, long StartedAt)? recovered = null) => false;
    // Chief S54 P0 (Dec 16): the caller's own line, a start of it on one exact row of an idle box (cut short, or its Enter not taken),
    // is cleared with no Enter; false (no key) for any other box. `incarnation` names a journal ring's. True: read empty after; null: unknown.
    bool? ClearOwn(string session, string text, Func<bool> clear, (int Pid, long StartedAt)? incarnation = null) => false;
}
