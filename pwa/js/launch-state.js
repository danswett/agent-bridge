// A launch on its way, kept on this device (#7843 G20b), so that a page closed or killed while it was sending asks again
// with the same request once it loads, and starts nothing twice. Only the run of the host it went to remembers a
// request (hello's machine.instance, v1-sessions.md), so a launch is sent again only to that run. Best effort: storage
// that fails costs only that recovery, never the launch (Phase 1).
const PREFIX = 'agent-bridge.app.launches:';
const prefix = (account) => `${PREFIX}${JSON.stringify(account)}:`;

export function clearLaunches(account, storage) {
  const keys = Array.from({ length: storage.length }, (_, i) => storage.key(i));
  for (const k of keys) { if (k?.startsWith(prefix(account))) { storage.removeItem(k); } }
}

export class LaunchState {
  constructor({ storage, account, now = Date.now }) { Object.assign(this, { storage, account, now }); }

  #key(hostId) { return `${prefix(this.account)}${JSON.stringify(hostId)}`; }

  // The launches saved for this account. One that cannot be read is dropped: it can only be told as lost.
  records() {
    const keys = Array.from({ length: this.storage.length }, (_, i) => this.storage.key(i)).filter((k) => k?.startsWith(prefix(this.account)));
    return keys.map((k) => {
      try {
        const r = JSON.parse(this.storage.getItem(k));
        if (typeof r?.hostId === 'string' && this.#key(r.hostId) === k && typeof r.request === 'string' && r.launch && typeof r.launch === 'object'
          && (r.instance === null || typeof r.instance === 'string') && Number.isFinite(r.firstSentAt)) {
          return { ...r, firstSentAt: Math.min(r.firstSentAt, this.now()) };
        }
      } catch { /* dropped below */ }
      this.#remove(k);
      return null;
    }).filter(Boolean);
  }

  // Before it goes: { hostId, request, launch, instance, firstSentAt }.
  save(record) {
    try { this.storage.setItem(this.#key(record.hostId), JSON.stringify(record)); }
    catch (e) { console.error(`This launch could not be kept on this device (${e?.name ?? 'storage'}); it goes all the same.`); }
  }

  drop(hostId, request) {
    try { if (JSON.parse(this.storage.getItem(this.#key(hostId)) ?? 'null')?.request === request) { this.#remove(this.#key(hostId)); } }
    catch { this.#remove(this.#key(hostId)); }
  }

  #remove(k) { try { this.storage.removeItem(k); } catch { /* nothing more to do */ } }
}
