import { test } from 'node:test';
import assert from 'node:assert/strict';
import { orderSealer, orderTransport } from '../../js/order-roam.js';
import { canonical, fromMergeForm } from '../../js/order-record.js';

// Node 22 (CI) has no Web Locks, and the sealer refuses to write floors without one. This queues each
// name's tasks in turn, as a browser's exclusive lock does.
if (!globalThis.navigator?.locks) {
  const tails = new Map();
  const request = (name, fn) => { const run = (tails.get(name) ?? Promise.resolve()).then(() => fn()); tails.set(name, run.catch(() => {})); return run; };
  Object.defineProperty(globalThis.navigator, 'locks', { value: { request }, configurable: true });
}

const ACCOUNT = '12345';

const memory = () => { let v = null; return { get: async () => v, put: async (x) => { v = x; }, delete: async () => { v = null; } }; };
const record = (groups = {}) => canonical(fromMergeForm({ rows: {}, membership: {}, groups }, { nowDay: 0 }));

test('the sealer spends a counter per object and refuses an older object from a writer', async () => {
  const key = { epochKey: crypto.getRandomValues(new Uint8Array(32)), epoch: 'ab'.repeat(16) };
  const deviceId = 'cd'.repeat(16);
  const floors = memory();
  const one = await orderSealer({ key, account: ACCOUNT, deviceId, floors, now: () => 5 });
  const old = await one.seal(record());
  const newer = await one.seal(record());
  assert.deepEqual((await floors.get()).next, '7');
  const reader = await orderSealer({ key, account: ACCOUNT, deviceId: 'ef'.repeat(16), floors: memory() });
  assert.equal(await reader.open(newer), record());
  await assert.rejects(reader.open(old), { code: 'backward-counter' });

  const cleared = await orderSealer({ key, account: ACCOUNT, deviceId, floors: memory(), now: () => 5 });
  await assert.doesNotReject(cleared.open(newer));
  const after = await cleared.seal(record());
  await assert.doesNotReject(reader.open(after), 'a device whose floors were cleared keeps counting up');

  const other = await orderSealer({ key: { ...key, epochKey: crypto.getRandomValues(new Uint8Array(32)) }, account: ACCOUNT, deviceId, floors: memory() });
  await assert.rejects(other.open(newer), { code: 'bad-tag' });
});

test('the transport maps relay outcomes to order-sync states', async () => {
  const t = (r) => orderTransport({ get: async () => r, put: async () => r });
  assert.deepEqual(await t({ error: 'not-found' }).get(), { status: 'ok', version: 0, body: null });
  assert.deepEqual(await t({ error: 'needs-device-approval' }).get(), { status: 'waiting' });
  assert.deepEqual(await t({ error: 'conflict', version: 3 }).put({ version: 1, body: new Uint8Array(1) }), { status: 'conflict' });
  assert.deepEqual(await t({ error: 'unavailable' }).put({ version: 1, body: new Uint8Array(1) }), { status: 'error', reason: 'unavailable' });
  const down = orderTransport({ get: () => Promise.reject(new Error('closed')), put: () => Promise.reject(new Error('closed')) });
  assert.equal((await down.get()).status, 'error');
  assert.equal((await down.put({ version: 0, body: new Uint8Array(1) })).status, 'error');
});

test('a seal whose put never committed leaves the committed object readable (#8193 review)', async () => {
  const key = { epochKey: crypto.getRandomValues(new Uint8Array(32)), epoch: 'ab'.repeat(16) };
  const deviceId = 'cd'.repeat(16);
  const sealer = await orderSealer({ key, account: ACCOUNT, deviceId, floors: memory(), now: () => 100 });
  const committed = await sealer.seal(record());
  assert.equal(await sealer.open(committed), record());
  await sealer.seal(record()); // its put fails: the relay still holds the committed object
  assert.equal(await sealer.open(committed), record(), 'the reserved counter is not a floor for what is read back');
  const retry = await sealer.seal(record());
  assert.equal(await sealer.open(retry), record());
  await assert.rejects(sealer.open(committed), { code: 'backward-counter' }, 'a read raises the floor');
});

// Every get waits until a second get arrives (or a short wait passes), so two unserialized
// read-modify-writes both read the same state; puts land in the order given by delay.
function racingStore(delay = () => 0) {
  let v = null, waiting = [];
  return {
    get: () => new Promise((resolve) => {
      const go = () => resolve(v && structuredClone(v));
      waiting.push(go);
      if (waiting.length === 2) { waiting.splice(0).forEach((f) => f()); } else { setTimeout(() => { if (waiting.includes(go)) { waiting.splice(waiting.indexOf(go), 1); go(); } }, 30); }
    }),
    put: async (x) => { await new Promise((r) => setTimeout(r, delay(x))); v = structuredClone(x); },
    delete: async () => { v = null; },
  };
}

test('two sealers sharing one floor store neither reuse a counter nor lower a floor (#8193 review)', async () => {
  const key = { epochKey: crypto.getRandomValues(new Uint8Array(32)), epoch: 'ab'.repeat(16) };
  const deviceId = 'cd'.repeat(16), writer = 'ef'.repeat(16);
  const at = async (n) => (await orderSealer({ key, account: ACCOUNT, deviceId: writer, floors: memory(), now: () => n })).seal(record());
  const [ten, fifteen, twenty] = [await at(10), await at(15), await at(20)];

  const shared = racingStore((x) => (x.seen?.[writer] === '10' ? 20 : 0));
  const [a, b] = [await orderSealer({ key, account: ACCOUNT, deviceId, floors: shared }), await orderSealer({ key, account: ACCOUNT, deviceId, floors: shared })];
  await Promise.all([a.open(ten), b.open(twenty)]);
  assert.equal((await shared.get()).seen[writer], '20', 'the floor only rises');
  await assert.rejects(a.open(fifteen), { code: 'backward-counter' });

  const spent = racingStore();
  const [c, d] = [await orderSealer({ key, account: ACCOUNT, deviceId, floors: spent, now: () => 200 }), await orderSealer({ key, account: ACCOUNT, deviceId, floors: spent, now: () => 200 })];
  await Promise.all([c.seal(record()), d.seal(record())]);
  assert.equal((await spent.get()).next, '202', 'each seal spends its own counter');
});

test('floor updates through distinct handles serialize, or refuse without Web Locks (#8193 review)', async () => {
  const key = { epochKey: crypto.getRandomValues(new Uint8Array(32)), epoch: 'ab'.repeat(16) };
  const deviceId = 'cd'.repeat(16), writer = 'ef'.repeat(16);
  const at = async (n) => (await orderSealer({ key, account: ACCOUNT, deviceId: writer, floors: memory(), now: () => n })).seal(record());
  const [ten, fifteen, twenty] = [await at(10), await at(15), await at(20)];
  const handles = () => {
    const shared = racingStore((x) => (x.seen?.[writer] === '10' ? 20 : 0));
    return [shared, { get: () => shared.get(), put: (x) => shared.put(x), delete: () => shared.delete() }];
  };

  const [one, two] = handles();
  const [a, b] = [await orderSealer({ key, account: ACCOUNT, deviceId, floors: one }), await orderSealer({ key, account: ACCOUNT, deviceId, floors: two })];
  await Promise.all([a.open(ten), b.open(twenty)]);
  assert.equal((await one.get()).seen[writer], '20', 'one Web Lock per account covers every handle');
  await assert.rejects(a.open(fifteen), { code: 'backward-counter' });

  const real = Object.getOwnPropertyDescriptor(globalThis, 'navigator');
  Object.defineProperty(globalThis, 'navigator', { value: {}, configurable: true, writable: true });
  try {
    const [three] = handles();
    const c = await orderSealer({ key, account: ACCOUNT, deviceId, floors: three, now: () => 5 });
    await assert.rejects(c.open(ten), { code: 'no-lock' });
    await assert.rejects(c.seal(record()), { code: 'no-lock' });
    assert.equal(await three.get(), null, 'nothing is written without a lock');
  } finally {
    if (real) { Object.defineProperty(globalThis, 'navigator', real); } else { delete globalThis.navigator; }
  }
});

test('a seal after no read names no predecessor, even after an uncommitted seal (#8193 review)', async () => {
  const key = { epochKey: crypto.getRandomValues(new Uint8Array(32)), epoch: 'ab'.repeat(16) };
  const sealer = await orderSealer({ key, account: ACCOUNT, deviceId: 'cd'.repeat(16), floors: memory(), now: () => 100 });
  await sealer.seal(record()); // its put fails before committing: the record is still absent
  const retry = await sealer.seal(record());
  assert.deepEqual(retry.slice(46, 78), new Uint8Array(32), 'the predecessor is the last object read, and none was');
});
