// Your order roams (#759 S6s): the sealed account-record transport and sealer that order-sync.js
// takes, keyed by the Phase 1 keyring (account-key.md §6). Trust is the relay's same-account
// person admission; Phase 2 adds roster admission in the keyring, not here. Nothing here talks to
// a socket or storage directly: records and the floor store are passed in.
import { Keyring, P1, addHash, manifestHash, readManifest } from './account-keyring.js';
import { deriveRecordKey, unwrapEpochKey } from './account-key.js';
import { chainFields, open, seal } from './record-seal.js';
import { createOrderSync } from './order-sync.js';
import { hex, tryBase64Url } from './roster/codec.js';

const RECORD = Object.freeze({ kind: 'order', id: 'p1' });
const unhex = (text) => Uint8Array.from(text.match(/../g), (b) => parseInt(b, 16));

// records: relay.js recordGet/recordPut as { get(kind, id), put(kind, id, version, bytes) }.
export function orderTransport(records) {
  return Object.freeze({
    async get() {
      try {
        const r = await records.get(RECORD.kind, RECORD.id);
        if (r?.error === 'not-found') { return { status: 'ok', version: 0, body: null }; }
        if (r?.error === 'needs-device-approval') { return { status: 'waiting' }; }
        return r?.error ? { status: 'error', reason: r.error } : { status: 'ok', version: r.version, body: r.body };
      } catch { return { status: 'error', reason: 'transport' }; }
    },
    async put({ version, body }) {
      try {
        const r = await records.put(RECORD.kind, RECORD.id, version, body);
        if (r?.error === 'conflict') { return { status: 'conflict' }; }
        return r?.error ? { status: 'error', reason: r.error } : { status: 'ok', version: r.version };
      } catch { return { status: 'error', reason: 'transport' }; }
    },
  });
}

// Each floor read-modify-write runs alone under a Web Lock per account, whatever store handle
// it uses; without Web Locks it fails closed. Within one context it also runs in order per store.
const chains = new WeakMap();
function exclusive(floors, account, fn, { lockless = false } = {}) {
  // A stop needs no Web Lock where there are none: no floor update can run there.
  const run = () => {
    if (globalThis.navigator?.locks) { return navigator.locks.request(`order-roam-floors/${account}`, fn); }
    if (lockless) { return fn(); }
    throw Object.assign(new Error('no-lock'), { code: 'no-lock' });
  };
  const done = (chains.get(floors) ?? Promise.resolve()).then(run, run);
  chains.set(floors, done.catch(() => {}));
  return done;
}
// Each stop bumps its account's generation, whatever handles it was given; work begun under an
// older one does not persist. Kept-key operations a start began are tracked, so a stop drains them.
// Other tabs share only the stores, so a stop also marks the floor store (stop) and sealers check it.
const stops = new Map();
const generation = (account) => stops.get(account) ?? 0;
const refuseStopped = () => { throw Object.assign(new Error('stopped'), { code: 'stopped' }); };
const inFlight = new Map();
const stopping = new Map();
// Accounts whose first create may have committed a key this device holds the only copy of: every stop
// keeps that key until a later start shows it is recoverable. The hold is also kept in the shared floor
// store, so a stop from another tab or after a reload keeps it too (#8193 review). The stored hold names
// the start that owns it: a later start takes it over, and only its owner releases it or forgets the key.
// The store also names the last start that took it (last), kept after release, so an older start never
// reclaims a hold a later one took over and released (#9560 review). holds maps an account to its owning
// start's token, the fallback for when the stored hold could not be written.
const holds = new Map();
const held = async (floors) => !!(await floors.get())?.hold;
const own = (floors, account, token, take, expect) => exclusive(floors, account, async () => {
  const s = (await floors.get()) ?? {};
  if (take && expect !== undefined && (s.stop ?? 0) !== expect) { return s.stop ?? 0; }
  if (take) { await floors.put({ ...s, ...(s.hold ? { hold: token } : {}), last: token }); }
  else if (!s.hold && (s.last ?? token) === token) { await floors.put({ ...s, hold: token, last: token }); }
  return s.stop ?? 0;
});
// Given a stop mark, the hold goes only while that mark is still stored: a stop that lands first leaves it
// for the overtaken create's cleanup, which forgets the key under the same lock (#10316).
const release = (floors, account, token, mark) => exclusive(floors, account, async () => {
  const { hold: was, ...s } = (await floors.get()) ?? {};
  if (was === token && (mark === undefined || (s.stop ?? 0) === mark)) { await floors.put(s); }
});
function tracked(account, op) {
  const all = inFlight.get(account) ?? new Set();
  const settled = Promise.resolve(op).catch(() => {});
  inFlight.set(account, all.add(settled));
  settled.then(() => all.delete(settled));
}
const marked = async (floors) => (await floors.get())?.stop ?? 0;
function fenced(target, names, account, began, track = false, open = () => false) {
  return Object.fromEntries(names.map((name) => [name, (...args) => {
    if (generation(account) !== began && !open(...args)) { refuseStopped(); }
    const op = target[name](...args);
    if (track) { tracked(account, op); }
    return op;
  }]));
}

const highest = (a, b) => (b !== undefined && BigInt(b) > BigInt(a ?? '0') ? b : a);

// floors: { get(), put(value) } keeping { next, seen, stop } per account and epoch. next is this
// device's spent counter reservation and stop its count of stops, both kept across epochs and stops;
// seen holds only counters authenticated by
// open, so an object whose put failed never fences the committed one, and an older object from any
// writer is refused (order-records.md §2).
export async function orderSealer({ key, account, deviceId, floors, now = Date.now, fence = generation(account), mark }) {
  mark ??= await marked(floors);
  const recordKey = await deriveRecordKey(key.epochKey, { account, generation: P1.generation, epoch: key.epoch, ...RECORD });
  const context = { account, ...RECORD };
  const writer = unhex(deviceId);
  const epochId = unhex(key.epoch);
  let lastSealed = null;
  const state = async () => {
    const s = await floors.get();
    const stop = s?.stop ?? 0, hold = s?.hold, last = s?.last;
    return s?.epoch === key.epoch ? { epoch: key.epoch, next: s.next, seen: { ...s.seen }, stop, hold, last } : { epoch: key.epoch, next: s?.next ?? '1', seen: {}, stop, hold, last };
  };
  const live = (s) => { if (generation(account) !== fence || s.stop !== mark) { refuseStopped(); } };
  const counters = (s) => new Map(Object.entries(s.seen).map(([w, c]) => [w, BigInt(c)]));
  // Floors only rise, whatever another writer of the store put in between.
  const raise = async (s) => {
    const now = await state();
    const seen = { ...now.seen };
    for (const [w, c] of Object.entries(s.seen)) { seen[w] = highest(seen[w], c); }
    await floors.put({ epoch: key.epoch, next: highest(now.next, s.next), seen, ...(now.stop ? { stop: now.stop } : {}), ...(now.hold ? { hold: now.hold } : {}), ...(now.last ? { last: now.last } : {}) });
  };
  return Object.freeze({
    async seal(text) {
      const fields = await exclusive(floors, account, async () => {
        const s = await state();
        live(s);
        // The clock keeps a device whose floors were cleared ahead of its own earlier objects.
        let counter = BigInt(s.next);
        for (const floor of [BigInt(s.seen[deviceId] ?? '0') + 1n, BigInt(Math.floor(now()))]) { if (floor > counter) { counter = floor; } }
        const f = await chainFields({ writer, counter }, { counters: counters(s), lastSealed });
        // The counter is spent before the object exists, so no two objects share one.
        await raise({ next: String(counter + 1n), seen: {} });
        return f;
      });
      // Its put may never commit, so only a read sets the next predecessor (order-records.md §2).
      const body = await seal(recordKey, { ...context, epochId, ...fields }, new TextEncoder().encode(text));
      // A stop while it encrypted wins: nothing sealed before it is published after it.
      const m = await marked(floors);
      if (generation(account) !== fence || m !== mark) { refuseStopped(); }
      return body;
    },
    async open(body) {
      const r = await exclusive(floors, account, async () => {
        const s = await state();
        live(s);
        const o = await open(recordKey, context, body, { counters: counters(s) });
        if (hex(o.epochId) !== key.epoch) { throw new Error('epoch'); }
        const w = hex(o.writer);
        // A stop while it decrypted wins; floor writes stay ordered with the stop's under this lock.
        if (generation(account) !== fence) { refuseStopped(); }
        if (BigInt(s.seen[w] ?? '0') < o.counter) { await raise({ seen: { [w]: String(o.counter) } }); }
        return o;
      });
      if (generation(account) !== fence) { refuseStopped(); }
      lastSealed = body;
      return new TextDecoder('utf-8', { fatal: true }).decode(r.plaintextBytes);
    },
  });
}

// One person's roaming order: { state, reason, sync }. state is 'ready' with sync the
// order-sync.js engine, 'waiting' for a device no holder has wrapped to yet, or 'unavailable'.
export async function startOrderRoam({ records, identity, account, kept, floors, order, clock }) {
  // A start called while a stop is still forgetting the key waits for it, so the stop never
  // deletes, or the start keep, what the other one meant.
  // A stop called while it waits is a later off than this on, so it wins (#9559 review).
  const called = generation(account);
  for (let p; (p = stopping.get(account));) { await p; }
  // A stop that overtook this start wins: its relay and kept-key steps are refused from then on,
  // so it neither comes up nor keeps anything, and it never deletes what a later start kept.
  // A first create's manifest write may commit once sent, so that create keeps its key and writes its
  // own wrap whatever a stop does, and the stop waits for it before forgetting the key.
  const began = generation(account), token = crypto.randomUUID();
  if (began !== called) { return { state: 'unavailable', reason: 'stopped', sync: null }; }
  let mark, bootstrap = null, booted = () => {}, committed = false, uncertain = false, lost = false;
  const overtaken = async () => generation(account) !== began || await marked(floors) !== mark;
  // A create whose manifest write lost stays open until the keyring's reread settles its unused
  // candidate, so a stop drains that too; only its kept-key steps and reads stay unfenced (#8193 review).
  const open = () => bootstrap !== null;
  // Of its writes only its own wrap, which lets it recover the key, is let through a stop; a wrap to a pending
  // device or a manifest update a reread would make keeps both stop fences (#9560 review).
  const ownWrap = (kind, id) => open() && !lost && kind === 'keywrap' && id === identity.deviceId;
  const fencedRecords = { ...fenced(records, ['get'], account, began, false, open), ...fenced(records, ['put'], account, began, false, ownWrap) };
  const raw = {
    get: fencedRecords.get,
    put: (kind, id, version, body) => {
      if (kind !== 'manifest' || version !== 0 || bootstrap) { return fencedRecords.put(kind, id, version, body); }
      if (generation(account) !== began) { refuseStopped(); }
      bootstrap = new Promise((resolve) => { booted = resolve; });
      tracked(account, bootstrap);
      // The hold is stored before the manifest is sent, so a stop in any window keeps the staged key
      // even if this context never learns whether it committed (#8193 review).
      let sent = false;
      const op = exclusive(floors, account, async () => {
        const s = (await floors.get()) ?? {};
        if ((s.stop ?? 0) !== mark) { refuseStopped(); }
        await floors.put({ ...s, hold: token });
      }).then(() => { sent = true; return records.put(kind, id, version, body); });
      // Another device's manifest won: nothing of this create's committed, so nothing is owed.
      // Any other failure may have committed with its reply lost, so it is reconciled before the stop goes on.
      return Promise.resolve(op).then((r) => {
        if (r?.error === 'conflict') { lost = true; } else if (r && !r.error) { committed = true; } else { uncertain = true; }
        return r;
      }, (e) => { if (sent) { uncertain = true; } else { booted(); bootstrap = null; } throw e; });
    },
  };
  // The keyring's other relay writes (wraps to pending devices, manifest updates) run under the floor lock
  // while the stored stop mark is this start's, so another window's stop refuses them; a first create's own wrap does not.
  const relay = {
    get: raw.get,
    put: (kind, id, version, body) => ((kind === 'manifest' && version === 0 && !bootstrap) || ownWrap(kind, id) ? raw.put(kind, id, version, body)
      : exclusive(floors, account, async () => { if (await marked(floors) !== mark) { refuseStopped(); } return raw.put(kind, id, version, body); })),
  };
  // A stop in another window shares only the stores: each kept-key write runs under the floor lock, which
  // that stop forgets the key and marks the store under, and only while the stored stop mark is this start's.
  // A first create's writes once its manifest is sent are the exception: that key may be the account's.
  const write = (name) => (...args) => exclusive(floors, account, async () => { if (!open() && await marked(floors) !== mark) { refuseStopped(); } return kept[name](...args); });
  const store = fenced({ get: (...args) => kept.get(...args), put: write('put'), delete: write('delete') }, ['get', 'put', 'delete'], account, began, true, open);
  const stopped = { state: 'unavailable', reason: 'stopped', sync: null };
  const keyring = () => new Keyring({ records: relay, identity, account, store });
  // A stop forgets the key only once nothing is staged here or this device's wrap holds it. A first create
  // whose outcome is unknown, or whose key that wrap does not hold yet, pulls again, which keeps a committed
  // key and wraps it to this device. The wrap counts only once it opens to the current manifest's key, as
  // the keyring's own unwrap checks it, not by its length (#8193 review).
  const recovers = async () => {
    try {
      const me = identity.deviceId, got = await records.get('manifest', P1.id);
      const m = got?.error ? null : await readManifest(got.body, account);
      if (!m || (!m.holders.includes(me) && !m.pending.some((p) => p.id === me))) { return false; }
      const wrap = await records.get('keywrap', me);
      if (wrap?.error || !(wrap?.body instanceof Uint8Array)) { return false; }
      const c = { account, generation: P1.generation, epoch: m.epoch, recipient: me, add: await addHash(identity.key.public), manifestHash: await manifestHash(m) };
      await unwrapEpochKey(identity.key.privateKey, c, wrap.body, tryBase64Url(m.commitment));
      return true;
    } catch { return false; }
  };
  const safe = async () => !await kept.get() || recovers();
  const reconcile = async () => {
    const again = uncertain || !await safe() ? await keyring().pull().catch(() => null) : null;
    if (again?.state === 'ready') { committed = true; }
    return { got: again, safe: await safe() };
  };
  let got, failed = false;
  try {
    // A start takes over any stored hold, so an older start that a stop overtook no longer forgets the key.
    // The stop mark is read before this start joins the floor queue and checked under the lock, so a stop
    // in another window that takes the lock while an earlier floor op here delays this start wins, and this
    // start neither takes over its hold nor recovers the key (#9559 review). That first read asks for the
    // shared lock now, ahead of this handle's queue, so a stop in another window cannot land while the read
    // waits to take its snapshot and be adopted by both reads (#9559 review).
    const baseline = await (globalThis.navigator?.locks
      ? navigator.locks.request(`order-roam-floors/${account}`, () => marked(floors)) : marked(floors));
    mark = await own(floors, account, token, true, baseline);
    if (mark !== baseline) { return stopped; }
    got = await keyring().pull();
  } catch { failed = true; }
  try {
    if (bootstrap || holds.has(account) || await held(floors).catch(() => false)) {
      const r = await reconcile().catch(() => ({ got: null, safe: false }));
      if (r.got) { got = r.got; failed = false; }
      // A committed create that another window's stop overtook keeps its hold for the cleanup below.
      const over = committed && generation(account) === began && await marked(floors).catch(() => mark) !== mark;
      if (r.safe) { holds.delete(account); if (!over) { await release(floors, account, token, committed ? mark : undefined).catch(() => {}); } }
      else { holds.set(account, token); await own(floors, account, token, false).catch(() => {}); }
    }
  } finally { booted(); bootstrap = null; }
  if (failed) { return await overtaken().catch(() => true) ? stopped : { state: 'unavailable', reason: 'keyring', sync: null }; }
  // A floor read that fails here settles the start like one that fails during the pull (#10316).
  if (await overtaken().catch(() => true)) {
    // Another window's stop overtook a create whose manifest committed. Its key is forgotten here
    // only once this device's own wrap holds it, so a later start recovers it rather than waiting, and
    // only while it still owns the hold: a later start in any window has taken over the key (#8193 review).
    if (committed && generation(account) === began) {
      await exclusive(floors, account, async () => {
        const { hold: was, ...s } = (await floors.get()) ?? {};
        if (was !== token) { return; }
        if (await recovers()) { await kept.delete(); await floors.put(s); if (holds.get(account) === token) { holds.delete(account); } }
      }).catch(() => {});
    }
    return stopped;
  }
  if (got.state !== 'ready') { return { state: got.state, reason: got.reason ?? null, sync: null }; }
  const sealer = await orderSealer({ key: got.key, account, deviceId: identity.deviceId, floors, fence: began, mark });
  // The record is published under the floor lock after one more look at the stored stop mark, so
  // a stop in any window either lands first and refuses it or waits until the put has finished.
  const publish = {
    get: raw.get,
    put: (...args) => exclusive(floors, account, async () => { if (await overtaken()) { refuseStopped(); } return raw.put(...args); }),
  };
  // The last stop-mark look and the handoff run under the floor lock, so a stop in any window either lands
  // first and refuses it or forgets the key only after it, fencing the engine (#9559 review). The generation
  // is read again once the mark read returns: a stop in this window may have finished during it.
  const sync = await exclusive(floors, account, async () => (await overtaken() || generation(account) !== began ? null
    : createOrderSync({ transport: orderTransport(publish), sealer, order, clock }))).catch(() => null);
  // serve(): another keyring pass, which wraps the key to devices that asked since.
  return sync ? { state: 'ready', reason: null, sync, serve: () => keyring().pull() } : stopped;
}

// Turning roaming off forgets this device's key and floors but its counter reservation, so off and
// on never reuses a counter; the record stays for other devices. It also bumps the stored stop mark,
// which fences sealers other windows started.
// It fences any start, engine or sealer of the account begun before it, through any handle. The
// key goes after the kept-key writes those began, and floors clear under the floor-update lock.
export function stopOrderRoam({ account, kept, floors }) {
  stops.set(account, generation(account) + 1);
  // Stops run in turn, so a start that waits for the latest waits for every earlier one.
  const prior = stopping.get(account);
  const run = (async () => {
    await prior;
    await Promise.all(inFlight.get(account) ?? []);
    // A first create that may have committed with no wrap to show for it keeps its key, whichever context
    // stops; the stop still marks the store, so every window's work is fenced, and reports that it kept the key.
    // This context's own hold counts while no later start has taken over the stored one: that start, in any
    // tab, recovered the key or holds it now (#9560 review).
    const local = holds.get(account);
    let keep = false;
    await exclusive(floors, account, async () => {
      const s = await floors.get();
      const mine = local !== undefined && (s?.last ?? local) === local;
      if (local !== undefined && !mine && holds.get(account) === local) { holds.delete(account); }
      keep = !!s?.hold || mine;
      if (!keep) { await kept.delete(); }
      // The stop keeps last, so an older start still never reclaims a hold a later one released (#9560 review).
      await floors.put({ ...(s?.next ? { next: s.next } : {}), ...(keep ? { hold: s?.hold || local } : {}), ...(s?.last ? { last: s.last } : {}), stop: (s?.stop ?? 0) + 1 });
    }, { lockless: true });
    if (keep) { throw Object.assign(new Error('kept'), { code: 'kept' }); }
  })();
  const settled = run.catch(() => {});
  stopping.set(account, settled);
  settled.then(() => { if (stopping.get(account) === settled) { stopping.delete(account); } });
  return run;
}
