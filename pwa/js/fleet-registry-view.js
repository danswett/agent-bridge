// The PWA as a registry reader (docs/design/fleet-session-registry.md, slice 6): the JS port of the host's
// FleetRegistryReader (slice RC). Pure state, no sockets: relay frames in, a snapshot of the account's
// machines out. `verify(machineId, record)` is the seam for hostSign (#1776): without it a record is never
// `verified`; with it, only a synchronous `true` keeps a record. fleet-registry-reader.js stays the
// signature-only reader for when roster v2 is live; this one shows unsigned records, labelled unverified.
// Where it is deliberately stricter than the C#: a held copy reads live again only once a record arrives
// after a get, an offline change or offline(); a record needs a sessions list; a time is an ISO 8601
// instant (no offset reads as UTC, as the C# does) compared in whole milliseconds; held records are frozen.
export const LIVE_WINDOW_MS = 60_000;
export const CACHE_AGE_MS = 24 * 3600_000;

const isObject = (v) => v !== null && typeof v === 'object' && !Array.isArray(v);
const text = (f, name) => (isObject(f) && typeof f[name] === 'string' ? f[name] : null);
const flag = (f, name) => isObject(f) && f[name] === true;
const idOf = (f) => { const id = text(f, 'machine'); return id && id.length <= 64 ? id : null; };
const ISO = /^(\d{4}-\d{2}-\d{2})(?:T((?:[01]\d|2[0-3]):[0-5]\d(?::[0-5]\d)?)(\.\d+)?(Z|[+-](?:[01]\d|2[0-3]):[0-5]\d)?)?$/;
// Date.parse rolls 2026-02-30 over to March on some engines, so the day must exist in its month.
const realDate = (ymd) => {
  const [y, mo, d] = ymd.split('-').map(Number);
  const t = new Date(0);
  t.setUTCFullYear(y, mo - 1, d);
  return t.getUTCFullYear() === y && t.getUTCMonth() === mo - 1 && t.getUTCDate() === d;
};
const timeOf = (f, name) => {
  const s = text(f, name);
  const m = s && s.length <= 40 ? ISO.exec(s) : null;
  if (!m || !realDate(m[1])) { return null; }
  const t = Date.parse(m[2] ? `${m[1]}T${m[2]}${(m[3] ?? '').slice(0, 4)}${m[4] ?? 'Z'}` : m[1]);
  return Number.isFinite(t) ? t : null;
};
const frozen = (v) => { if (v && typeof v === 'object') { Object.values(v).forEach(frozen); Object.freeze(v); } return v; };
const slot = () => ({ listed: false, online: false, name: null, lastSeen: null, held: null });

export class FleetRegistryView {
  #machines = new Map();

  // now: wall clock in ms (the 60 s window); mono: monotonic ms (the 24 h cache).
  constructor({ now = () => Date.now(), mono = () => performance.now(), verify = null } = {}) {
    Object.assign(this, { now, mono, verify });
  }

  // A registry-get reply: one frame per machine holding a record, then `known`. A machine in neither is gone.
  applyGet(frames) {
    const listed = new Set();
    for (const f of frames.filter((x) => idOf(x) !== null)) {
      const id = idOf(f);
      listed.add(id);
      const e = this.#entry(id);
      e.listed = true;
      e.name = text(f, 'name') ?? e.name;
      e.lastSeen = timeOf(f, 'lastSeen') ?? e.lastSeen;
      e.online = flag(f, 'online');
      if (e.held) { e.held.live = false; }
      if (e.online && 'record' in f) { this.#accept(id, e, f.record); }
    }
    // A machine's own frame wins; known-only presence never revives a cached record.
    for (const k of frames.filter((x) => isObject(x) && Array.isArray(x.known)).flatMap((x) => x.known)) {
      const id = idOf(k);
      if (id === null || listed.has(id)) { continue; }
      listed.add(id);
      const e = this.#entry(id);
      e.listed = true;
      e.name = text(k, 'name') ?? e.name;
      e.lastSeen = timeOf(k, 'lastSeen') ?? e.lastSeen;
      e.online = flag(k, 'online');
      if (e.held) { e.held.live = false; }
    }
    for (const id of [...this.#machines.keys()]) { if (!listed.has(id)) { this.#machines.delete(id); } }
  }

  // One registry-changed frame: a record, offline, or removed.
  applyChanged(frame) {
    const id = idOf(frame);
    if (id === null) { return; }
    if (flag(frame, 'removed')) { this.#machines.delete(id); return; }
    const old = this.#machines.get(id);
    const e = old ?? slot();
    if (!flag(frame, 'online')) { e.online = false; if (e.held) { e.held.live = false; } return; }
    if ('record' in frame && this.#accept(id, e, frame.record)) {
      e.online = true;
      if (!old) { this.#machines.set(id, e); }
    }
  }

  // The socket that said so is gone (connection.js): nothing reads as live until the next get.
  offline() { for (const e of this.#machines.values()) { e.online = false; if (e.held) { e.held.live = false; } } }

  // Forget everything, as on sign-out.
  clear() { this.#machines.clear(); }

  // [{ id, name, online, lastSeen, record, live, verified }]: live needs the relay's online flag, a record
  // taken since then, and its `at` within 60 s of this clock; anything else is a stale copy, or none.
  snapshot() {
    const wall = this.now();
    this.#expire();
    return [...this.#machines].map(([id, e]) => ({
      id, name: e.name, online: e.online, lastSeen: e.lastSeen, record: e.held?.record ?? null,
      live: this.#live(e, wall), verified: e.held?.verified ?? false,
    }));
  }

  // Milliseconds until a snapshot would read differently by time alone (a copy going stale or
  // being dropped), or Infinity: when to redraw a visible fleet without a frame arriving.
  nextExpiry() {
    const wall = this.now();
    const mono = this.mono();
    this.#expire();
    let delay = Infinity;
    for (const e of this.#machines.values()) {
      if (!e.held) { continue; }
      delay = Math.min(delay, CACHE_AGE_MS - (mono - e.held.seen));
      if (this.#live(e, wall)) { delay = Math.min(delay, e.held.at + LIVE_WINDOW_MS + 1 - wall); }
      // A wall clock set back puts a copy's `at` ahead of it; it reads live again once back in the window.
      else if (e.online && e.held.live && e.held.at - wall > LIVE_WINDOW_MS) { delay = Math.min(delay, e.held.at - LIVE_WINDOW_MS - wall); }
    }
    return delay;
  }

  #live(e, wall) { return e.online && e.held !== null && e.held.live && Math.abs(e.held.at - wall) <= LIVE_WINDOW_MS; }

  #expire() {
    const mono = this.mono();
    for (const [id, e] of [...this.#machines]) {
      if (e.held && mono - e.held.seen >= CACHE_AGE_MS) { e.held = null; }
      if (!e.held && !e.listed) { this.#machines.delete(id); }
    }
  }

  #entry(id) {
    let e = this.#machines.get(id);
    if (!e) { e = slot(); this.#machines.set(id, e); }
    return e;
  }

  // Schema of what the order rule needs, then the 60 s rule, then order, then the verifier. A refused
  // record leaves the last accepted one in place, stale in time.
  #accept(id, e, rec) {
    const at = timeOf(rec, 'at');
    if (!isObject(rec) || rec.machine !== id || typeof rec.epoch !== 'string' || !/^[0-9a-f]{16}$/.test(rec.epoch)
      || !Array.isArray(rec.sessions) || !Number.isSafeInteger(rec.seq) || rec.seq < 1
      || at === null || Math.abs(at - this.now()) > LIVE_WINDOW_MS) { return false; }
    // Equal is accepted: the relay serves the same snapshot until the host's next heartbeat.
    const old = e.held;
    if (old && (old.epoch === rec.epoch ? rec.seq < old.seq : at <= old.at)) { return false; }
    if (this.verify && this.verify(id, rec) !== true) { return false; }
    e.held = { epoch: rec.epoch, seq: rec.seq, at, record: frozen(structuredClone(rec)), live: true, verified: this.verify !== null, seen: this.mono() };
    return true;
  }
}
