const PREFIX = 'agent-bridge.app.replies:';
const LOCK = 'agent-bridge.app.replies';
const storageLocks = new WeakMap();
export const replyAccount = (account) => String(account?.accountId ?? account?.login ?? '');
const prefix = (account) => `${PREFIX}${JSON.stringify(account)}:`;
const key = (account, entry) => `${prefix(account)}${JSON.stringify([entry.hostId, entry.sessionId, ''])}`;
export const REPLY_MEMORY_MS = 8 * 60 * 1000;
// The session a saved reply's key names, or null.
function slotOf(account, k) {
  try {
    const [hostId, sessionId, question, ...rest] = JSON.parse(k.slice(prefix(account).length));
    return typeof hostId === 'string' && typeof sessionId === 'string' && question === '' && rest.length === 0 ? { hostId, sessionId } : null;
  } catch { return null; }
}

export function withReplies(storage, action) {
  const locks = storageLocks.get(storage) ?? globalThis.navigator?.locks;
  return locks?.request ? locks.request(LOCK, action) : action();
}

export function clearReplies(account, storage) {
  const keys = Array.from({ length: storage.length }, (_, i) => storage.key(i));
  for (const k of keys) { if (k?.startsWith(prefix(account))) { storage.removeItem(k); } }
}

export class ReplyState {
  constructor({ storage, account, locks = globalThis.navigator?.locks, active, now }) {
    Object.assign(this, { storage, account, locks, active, now });
    if (storage && typeof storage === 'object') { storageLocks.set(storage, locks); }
  }
  read(entry) { return JSON.parse(this.storage.getItem(key(this.account, entry)) ?? 'null'); }
  expired(entry) { return this.now() - entry.firstSentAt > REPLY_MEMORY_MS; }
  // One saved reply that cannot be read holds only its own session (#7843 G20): it is replaced by a dated marker, and that session
  // takes no new reply until the host's memory of the first has lapsed, as an expired identity would. A key that names no session still
  // holds every reply, until sign-out clears it. A first send dated ahead of the clock (the clock was set back) counts from now.
  records() {
    try {
      const keys = Array.from({ length: this.storage.length }, (_, i) => this.storage.key(i)).filter((k) => k?.startsWith(prefix(this.account)));
      return keys.map((k) => {
        let entry;
        try {
          entry = JSON.parse(this.storage.getItem(k));
          if (entry === null) { return null; }
          if (entry.unreadable === true) { return this.#marker(k, entry); }
          if (!['hostId', 'sessionId', 'request', 'text'].every((p) => typeof entry[p] === 'string')
            || entry.questionId !== '' || !Array.isArray(entry.attachments) || entry.attachments.some((id) => typeof id !== 'string')
            || !Number.isFinite(entry.firstSentAt) || entry.firstSentAt < 0 || key(this.account, entry) !== k
            || (entry.unconfirmed !== undefined && typeof entry.unconfirmed !== 'string')) { throw new Error('invalid pending reply'); }
        } catch {
          if (!slotOf(this.account, k)) { throw new Error('unplaceable pending reply'); }
          this.storage.setItem(k, JSON.stringify({ unreadable: true, since: this.now() }));
          console.error('A saved reply could not be read. Its session takes no new reply until the first has lapsed.');
          return null;
        }
        if (entry.firstSentAt > this.now()) { entry.firstSentAt = this.now(); this.storage.setItem(k, JSON.stringify(entry)); }
        return entry;
      }).filter(Boolean);
    } catch {
      this.problem = new Error('Reply storage cannot be read safely. Nothing new will be sent; sign out to clear it.');
      console.error(this.problem.message);
      return [];
    }
  }
  // A marker past the host's memory goes; one dated ahead of the clock counts from now.
  #marker(k, m) {
    if (!Number.isFinite(m.since) || m.since > this.now()) { this.storage.setItem(k, JSON.stringify({ unreadable: true, since: this.now() })); }
    else if (this.now() - m.since > REPLY_MEMORY_MS) { this.storage.removeItem(k); }
    return null;
  }
  // replace: the request of a reply this tab knows was settled unconfirmed, which a new send replaces as it would a queued one.
  async claim(entry, uuid, replace = null) {
    if (this.problem) { throw this.problem; }
    if (!this.locks?.request) { throw new Error('This browser needs Web Locks to send replies safely. Nothing was sent.'); }
    try {
      return await this.locks.request(LOCK, () => {
        let saved = this.read(entry);
        if (!this.active()) { throw Object.assign(new Error('The account changed. The reply was not sent.'), { accountChanged: true }); }
        if (saved?.unreadable === true) {
          const left = Math.max(0, (Number.isFinite(saved.since) ? saved.since : this.now()) + REPLY_MEMORY_MS - this.now());
          if (left > 0) {
            throw Object.assign(new Error(`A reply saved for this session can't be read, and it may have arrived. Nothing was sent: check the conversation. A new reply can go in ${Math.ceil(left / 60000)} min.`), { held: true });
          }
          this.storage.removeItem(key(this.account, entry));
          saved = null;
        }
        // A queued one is the host's to type now: a new send replaces it, with its own request. So does an unconfirmed one (#8908), which
        // nothing sends again: the new send is a new reply.
        if (saved && !saved.queued && saved.unconfirmed === undefined && saved.request !== replace) { return saved; }
        const record = {
          hostId: entry.hostId, sessionId: entry.sessionId, questionId: '', request: uuid(),
          text: entry.text, attachments: entry.attachments.map((file) => file.id), firstSentAt: this.now(),
          // #6850: always said, so a record from before urgent (none; it was sent as steer) reads as urgent.
          urgent: entry.urgent === true,
        };
        this.storage.setItem(key(this.account, entry), JSON.stringify(record));
        return record;
      });
    } catch (error) {
      if (error.accountChanged || error.held) { throw error; }
      throw new Error(error.name === 'QuotaExceededError'
        ? 'Local storage is full. The reply was not sent.'
        : 'Local storage is unavailable. The reply was not sent.');
    }
  }
  async check(entry) {
    try {
      return await this.locks.request(LOCK, () => {
        const saved = this.read(entry);
        if (this.active() && saved?.request === entry.request && saved.text === entry.answer.text
          && JSON.stringify(saved.attachments) === JSON.stringify(entry.answer.attachments.map((file) => file.id)) && !this.expired(saved)) { return; }
        throw new Error('identity changed');
      });
    } catch { throw Object.assign(new Error('The saved reply cannot be retried safely. Check the conversation before sending again.'), { fromHost: true }); }
  }
  async settle(entry, discard = false) {
    try {
      if (!this.locks?.request) { throw new Error('Web Locks unavailable'); }
      await this.locks.request(LOCK, () => {
        const saved = this.read(entry);
        // A queued reply keeps its identity too: asked about again, the host answers from its record of it.
        if (saved?.request === entry.request && (discard || !['unconfirmed', 'queued'].includes(entry.outcome) || this.expired(saved))) {
          this.storage.removeItem(key(this.account, entry));
        }
        else if (saved?.request === entry.request && entry.outcome === 'queued' && !saved.queued) {
          this.storage.setItem(key(this.account, entry), JSON.stringify({ ...saved, queued: true }));
        }
        // Unconfirmed with no stage is terminal (#5796): nothing asks the host about it again, so a reload must not either. Its reason is
        // kept, and it comes back as it was, with its identity still held until the host's memory of it lapses.
        else if (saved?.request === entry.request && entry.outcome === 'unconfirmed' && entry.detail?.stage == null && saved.unconfirmed === undefined) {
          this.storage.setItem(key(this.account, entry), JSON.stringify({ ...saved, unconfirmed: entry.reason ?? '' }));
        }
      });
    } catch { console.error('The saved reply could not be cleared; its identity is still required before another send.'); }
  }
}
