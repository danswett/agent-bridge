// An approval's Input (P6a, docs/protocol/v1-sessions.md "inputShown"): what Approve lets run, as the
// agent gave it. A host that offers sessions.approveInput takes Approve of an approval with Input only
// with inputShown naming the Input this device drew; Deny, and an approval without Input, need none.
// The app's twin is QuestionViewModel.WithInputShown (src/AgentBridge.App.Core).
import { shownDigest } from './escaped.js';

export const INPUT_CAPABILITY = 'sessions.approveInput';

// inputShown: SHA-256, lower-case hex, of the Input's UTF-8 exactly as sent, never normalised. The
// same digest an escaped approval's confirmation names (shownDigest), so one helper serves both.
export const inputDigest = (input) => shownDigest(input);

// Whether this answer must name the Input it approves: Approve of an approval that carries Input, to a
// host that asks for it. An older host (without the capability) gets the answer as before.
export function needsInputShown(q, answer, capabilities) {
  return q?.kind === 'approval' && typeof q.input === 'string' && (capabilities ?? []).includes(INPUT_CAPABILITY)
    && answer?.fields?.decision === 'approve';
}

// The answer as it goes: with inputShown when needsInputShown, given the Input's digest.
export function withInputShown(q, answer, capabilities, digest) {
  return needsInputShown(q, answer, capabilities) ? { ...answer, inputShown: digest } : answer;
}
