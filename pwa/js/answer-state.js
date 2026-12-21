// An answer on its way, kept on this device (#7843 G20), so that a page closed or killed while it was sending asks again
// with the same request once it loads, and the host types it at most once. Only the run of the host it went to remembers
// a request (hello's machine.instance), so a kept answer is sent again only to that run, as a launch is (launch-state.js).
// Best effort: storage that fails costs only that recovery, never the answer (Phase 1).
const PREFIX = 'agent-bridge.app.answers:';
const prefix = (account) => `${PREFIX}${JSON.stringify(account)}:`;
// Said of an answer that cannot be asked about again: another run of the host does not know its request.
const RESTARTED = 'the machine restarted before its outcome came back. Check the session before answering again';
const LOST = 'this page closed before its outcome came back. Check the session before answering again';

export function clearAnswers(account, storage) {
  const keys = Array.from({ length: storage.length }, (_, i) => storage.key(i));
  for (const k of keys) { if (k?.startsWith(prefix(account))) { storage.removeItem(k); } }
}

const text = (v) => typeof v === 'string';

class AnswerState {
  constructor({ storage, account, now }) { Object.assign(this, { storage, account, now }); }

  #key(r) { return `${prefix(this.account)}${JSON.stringify([r.hostId, r.sessionId, r.questionId])}`; }

  // The answers saved for this account. One that cannot be read is dropped: it can only be told as lost.
  records() {
    const keys = Array.from({ length: this.storage.length }, (_, i) => this.storage.key(i)).filter((k) => k?.startsWith(prefix(this.account)));
    return keys.map((k) => {
      try {
        const r = JSON.parse(this.storage.getItem(k));
        if (text(r?.hostId) && text(r.sessionId) && text(r.questionId) && this.#key(r) === k && text(r.request) && r.answer && typeof r.answer === 'object'
          && (r.instance === null || text(r.instance)) && Number.isFinite(r.firstSentAt)) {
          return { ...r, firstSentAt: Math.min(r.firstSentAt, this.now()) };
        }
      } catch { /* dropped below */ }
      this.#remove(k);
      return null;
    }).filter(Boolean);
  }

  // Before it goes: { hostId, sessionId, questionId, request, answer, instance, firstSentAt }.
  save(record) {
    try { this.storage.setItem(this.#key(record), JSON.stringify(record)); }
    catch (e) { console.error(`This answer could not be kept on this device (${e?.name ?? 'storage'}); it goes all the same.`); }
  }

  drop(entry) {
    const k = this.#key(entry);
    try { if (JSON.parse(this.storage.getItem(k) ?? 'null')?.request === entry.request) { this.#remove(k); } }
    catch { this.#remove(k); }
  }

  #remove(k) { try { this.storage.removeItem(k); } catch { /* nothing more to do */ } }
}

// Keeps service's answers (an AnswerService) on their way in storage for account, and restores those a closed page left.
export function keepAnswers(service, { storage, account }) {
  const state = new AnswerState({ storage, account, now: service.now });
  // Each request kept on this device, by request: the run of the host it first went to, and whether it came from storage.
  const sent = new Map();
  const send = service.send;
  // Kept before it first goes. Sent again only to the run of the host that has it: to another, or to one that does not say
  // which run it is after a reload, it is told unconfirmed and nothing goes. A settled one asked about again is not kept.
  service.send = (client, data, entry, ...rest) => {
    if (entry.state !== 'sending') { return send(client, data, entry, ...rest); }
    const was = sent.get(data.request), instance = client.instance ?? null;
    if (was && (was.instance !== instance || (was.restored && was.instance === null))) {
      return Promise.resolve({ outcome: 'unconfirmed', reason: RESTARTED });
    }
    if (!was) {
      sent.set(data.request, { instance, restored: false });
      state.save({ hostId: entry.hostId, sessionId: entry.sessionId, questionId: entry.questionId, request: data.request, answer: entry.answer, instance, firstSentAt: service.now() });
    }
    return send(client, data, entry, ...rest);
  };
  // Any outcome spends the request (answering again is a new one), and so does a failed send.
  service.onAny((e) => { if (e.state === 'done' || e.state === 'failed') { sent.delete(e.request); state.drop(e); } });
  for (const r of state.records()) {
    const lapsed = service.now() - r.firstSentAt > service.giveUpFor({ answer: r.answer });
    if (!lapsed) { sent.set(r.request, { instance: r.instance, restored: true }); }
    service.restore({ hostId: r.hostId, sessionId: r.sessionId, questionId: r.questionId, answer: r.answer, request: r.request, firstSentAt: r.firstSentAt,
      outcome: lapsed ? 'unconfirmed' : null, reason: lapsed ? LOST : null });
  }
  return service;
}
