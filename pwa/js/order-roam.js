// Your order roams (#759 S6s): the sealed account-record transport and sealer that order-sync.js
// takes, keyed by the Phase 1 keyring (account-key.md §6). Trust is the relay's same-account
// person admission; Phase 2 adds roster admission in the keyring, not here. Nothing here talks to
// a socket or storage directly: records and the floor store are passed in.
import { Keyring, P1 } from './account-keyring.js';
import { deriveRecordKey } from './account-key.js';
import { chainFields, open, seal } from './record-seal.js';
import { createOrderSync } from './order-sync.js';
import { hex } from './roster/codec.js';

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
const stops = new Map();
const generation = (account) => stops.get(account) ?? 0;
const refuseStopped = () => { throw Object.assign(new Error('stopped'), { code: 'stopped' }); };
const inFlight = new Map();
function fenced(target, names, account, began, track = false) {
  return Object.fromEntries(names.map((name) => [name, (...args) => {
    if (generation(account) !== began) { refuseStopped(); }
    const op = target[name](...args);
    if (track) {
      const all = inFlight.get(account) ?? new Set();
      const settled = Promise.resolve(op).catch(() => {});
      inFlight.set(account, all.add(settled));
      settled.then(() => all.delete(settled));
    }
    return op;
  }]));
}

const highest = (a, b) => (b !== undefined && BigInt(b) > BigInt(a ?? '0') ? b : a);

// floors: { get(), put(value) } keeping { next, seen } per account and epoch. next is this device's
// spent counter reservation, kept across epochs and stops; seen holds only counters authenticated by
// open, so an object whose put failed never fences the committed one, and an older object from any
// writer is refused (order-records.md §2).
export async function orderSealer({ key, account, deviceId, floors, now = Date.now, fence = generation(account) }) {
  const recordKey = await deriveRecordKey(key.epochKey, { account, generation: P1.generation, epoch: key.epoch, ...RECORD });
  const context = { account, ...RECORD };
  const writer = unhex(deviceId);
  const epochId = unhex(key.epoch);
  let lastSealed = null;
  const state = async () => {
    const s = await floors.get();
    return s?.epoch === key.epoch ? { epoch: key.epoch, next: s.next, seen: { ...s.seen } } : { epoch: key.epoch, next: s?.next ?? '1', seen: {} };
  };
  const counters = (s) => new Map(Object.entries(s.seen).map(([w, c]) => [w, BigInt(c)]));
  // Floors only rise, whatever another writer of the store put in between.
  const raise = async (s) => {
    const now = await state();
    const seen = { ...now.seen };
    for (const [w, c] of Object.entries(s.seen)) { seen[w] = highest(seen[w], c); }
    await floors.put({ epoch: key.epoch, next: highest(now.next, s.next), seen });
  };
  return Object.freeze({
    async seal(text) {
      const fields = await exclusive(floors, account, async () => {
        if (generation(account) !== fence) { refuseStopped(); }
        const s = await state();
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
      if (generation(account) !== fence) { refuseStopped(); }
      return body;
    },
    async open(body) {
      const r = await exclusive(floors, account, async () => {
        if (generation(account) !== fence) { refuseStopped(); }
        const s = await state();
        const o = await open(recordKey, context, body, { counters: counters(s) });
        if (hex(o.epochId) !== key.epoch) { throw new Error('epoch'); }
        const w = hex(o.writer);
        if (BigInt(s.seen[w] ?? '0') < o.counter) { await raise({ seen: { [w]: String(o.counter) } }); }
        return o;
      });
      lastSealed = body;
      return new TextDecoder('utf-8', { fatal: true }).decode(r.plaintextBytes);
    },
  });
}

// One person's roaming order: { state, reason, sync }. state is 'ready' with sync the
// order-sync.js engine, 'waiting' for a device no holder has wrapped to yet, or 'unavailable'.
export async function startOrderRoam({ records, identity, account, kept, floors, order, clock }) {
  // A stop that overtook this start wins: its relay and kept-key steps are refused from then on,
  // so it neither comes up nor keeps anything, and it never deletes what a later start kept.
  const began = generation(account), overtaken = () => generation(account) !== began;
  const relay = fenced(records, ['get', 'put'], account, began);
  const store = fenced(kept, ['get', 'put', 'delete'], account, began, true);
  const stopped = { state: 'unavailable', reason: 'stopped', sync: null };
  const keyring = new Keyring({ records: relay, identity, account, store });
  let got;
  try {
    got = await keyring.pull();
  } catch { return overtaken() ? stopped : { state: 'unavailable', reason: 'keyring', sync: null }; }
  if (overtaken()) { return stopped; }
  if (got.state !== 'ready') { return { state: got.state, reason: got.reason ?? null, sync: null }; }
  const sealer = await orderSealer({ key: got.key, account, deviceId: identity.deviceId, floors, fence: began });
  if (overtaken()) { return stopped; }
  // serve(): another keyring pass, which wraps the key to devices that asked since.
  return { state: 'ready', reason: null, sync: createOrderSync({ transport: orderTransport(relay), sealer, order, clock }), serve: () => keyring.pull() };
}

// Turning roaming off forgets this device's key and floors but its counter reservation, so off and
// on never reuses a counter; the record stays for other devices.
// It fences any start, engine or sealer of the account begun before it, through any handle. The
// key goes after the kept-key writes those began, and floors clear under the floor-update lock.
export async function stopOrderRoam({ account, kept, floors }) {
  stops.set(account, generation(account) + 1);
  await Promise.all(inFlight.get(account) ?? []);
  await kept.delete();
  await exclusive(floors, account, async () => {
    const s = await floors.get();
    await (s?.next ? floors.put({ next: s.next }) : floors.delete());
  }, { lockless: true });
}
