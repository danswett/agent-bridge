// Launching sessions (session.launch), each press to exactly one outcome: AnswerService's
// machinery (a fresh request UUID per press, resent with the same request after a lost response
// or a reconnect, until there is an outcome), with one launch on its way per machine at a time.
// No outcome is final: a press after any outcome is a new launch.
import { AnswerService } from './answer-service.js';
import { LaunchState } from './launch-state.js';

// Where an answer's entry keeps its session and question, a launch's keeps these.
const LAUNCH = 'launch';
// A launch that brings a session from another machine waits up to twelve minutes for its
// outcome (host-client.js), so it is resent for longer than other ops: past one lost response
// and its resend. A host taking transfers remembers a launch's outcome for 25 minutes after it
// settles (docs/protocol/v1-transfer.md), which is after the first send, so no resend in these
// 20 minutes finds it forgotten and runs the launch again.
export const TRANSFER_GIVE_UP_MS = 20 * 60000;
// Said of a launch that cannot be asked about again: another run of the host does not know its request.
const RESTARTED = 'the machine restarted before its outcome came back. Check the session list before launching again';
const LOST = 'this page closed before its outcome came back. Check the session list before launching again';

export class LaunchService extends AnswerService {
  #state;
  // Each request kept on this device, by request: the run of the host it first went to, and whether it came from storage.
  #sent = new Map();

  // persistence: { storage, account }, to keep a launch on its way across a reload (launch-state.js).
  constructor(options) {
    super({
      ...options,
      send: (client, data, entry) => this.#send(client, data, entry),
      payload: (e) => ({ ...e.answer, request: e.request }),
      final: () => false,
      resendOnBusy: false,
      giveUpFor: (e) => (e.answer?.transfer ? Math.max(TRANSFER_GIVE_UP_MS, options.giveUpMs ?? 0) : options.giveUpMs ?? 9 * 60000),
    });
    if (!options.persistence) { return; }
    this.#state = new LaunchState({ ...options.persistence, now: this.now });
    // Any outcome spends the request (a press after it is a new launch), and so does a failed send: Try again sends it anew.
    this.onAny((e) => { if (e.state === 'done' || e.state === 'failed') { this.#sent.delete(e.request); this.#state.drop(e.hostId, e.request); } });
    for (const r of this.#state.records()) {
      const lapsed = this.now() - r.firstSentAt > this.giveUpFor({ answer: r.launch });
      if (!lapsed) { this.#sent.set(r.request, { instance: r.instance, restored: true }); }
      this.restore({ hostId: r.hostId, sessionId: LAUNCH, questionId: '', answer: r.launch, request: r.request, firstSentAt: r.firstSentAt,
        outcome: lapsed ? 'unconfirmed' : null, reason: lapsed ? LOST : null });
    }
  }

  // Kept before it first goes. Sent again only to the run of the host that has it: to another, or to one that does not say
  // which run it is after a reload, it is told unconfirmed and nothing goes.
  #send(client, data, entry) {
    const sent = this.#sent.get(data.request);
    if (sent && (sent.instance !== (client.instance ?? null) || (sent.restored && sent.instance === null))) {
      return Promise.resolve({ outcome: 'unconfirmed', reason: RESTARTED, session: null, launched: null, trust: null });
    }
    if (!sent && this.#state) {
      this.#sent.set(data.request, { instance: client.instance ?? null, restored: false });
      this.#state.save({ hostId: entry.hostId, request: data.request, launch: entry.answer, instance: client.instance ?? null, firstSentAt: this.now() });
    }
    return client.launch(data);
  }

  get(hostId) { return super.get(hostId, LAUNCH, ''); }

  // Calls fn(entry) whenever this machine's launch changes.
  watch(hostId, fn) { return super.watch(hostId, LAUNCH, '', fn); }

  // Presses Launch with session.launch's settings (everything but request). While one is on
  // its way it is returned as is, and nothing more is sent. request: the press's own, when
  // something signed for it goes with the launch (a Bypass Permissions yes, #1008); else a new one.
  submit({ hostId, launch, request = null }) { return super.submit({ hostId, sessionId: LAUNCH, questionId: '', answer: launch, request }); }

  resend(hostId) { return super.resend(hostId, LAUNCH, ''); }
}
