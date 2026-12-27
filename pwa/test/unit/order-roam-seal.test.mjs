import { test } from 'node:test';
import assert from 'node:assert/strict';
import { orderSealer, orderTransport, startOrderRoam, stopOrderRoam } from '../../js/order-roam.js';
import { canonical, fromMergeForm } from '../../js/order-record.js';
import { base64Url, hex } from '../../js/roster/codec.js';
import { encodeManifest, readManifest } from '../../js/account-keyring.js';

// Node 22 (CI) has no Web Locks, and the sealer refuses to write floors without one. This queues each
// name's tasks in turn, as a browser's exclusive lock does.
if (!globalThis.navigator?.locks) {
  const tails = new Map();
  const request = (name, fn) => { const run = (tails.get(name) ?? Promise.resolve()).then(() => fn()); tails.set(name, run.catch(() => {})); return run; };
  Object.defineProperty(globalThis.navigator, 'locks', { value: { request }, configurable: true });
}

const ACCOUNT = '12345';
const GROUP = '0f8fad5b-d9cb-469f-a165-70867728950e';

function relayRecords() {
  const rows = new Map();
  const at = (kind, id) => `${kind}/${id}`;
  return {
    rows,
    async get(kind, id) {
      const r = rows.get(at(kind, id));
      return r ? { error: null, version: r.version, body: r.body.slice() } : { error: 'not-found', version: 0, body: null };
    },
    async put(kind, id, expected, body) {
      const version = rows.get(at(kind, id))?.version ?? 0;
      if (version !== expected) { return { error: 'conflict', version, body: null }; }
      rows.set(at(kind, id), { version: version + 1, body: body.slice() });
      return { error: null, version: version + 1, body: null };
    },
  };
}
const memory = () => { let v = null; return { get: async () => v, put: async (x) => { v = x; }, delete: async () => { v = null; } }; };
const record = (groups = {}) => canonical(fromMergeForm({ rows: {}, membership: {}, groups }, { nowDay: 0 }));
function textStore(text = record()) {
  const s = { text, drawn: text, read: () => s.text, write: (t) => { s.text = t; }, applyBatch: (t) => { s.drawn = t; } };
  return s;
}

async function device(records, order = textStore()) {
  const kp = await crypto.subtle.generateKey({ name: 'ECDH', namedCurve: 'P-256' }, false, ['deriveBits']);
  const pub = new Uint8Array(await crypto.subtle.exportKey('raw', kp.publicKey));
  const deviceId = hex(new Uint8Array(await crypto.subtle.digest('SHA-256', pub)).subarray(0, 16));
  const d = { account: ACCOUNT, deviceId, kept: memory(), floors: memory(), order, identity: { deviceId, key: { privateKey: kp.privateKey, public: pub } } };
  d.start = () => startOrderRoam({ records, account: ACCOUNT, identity: { deviceId, key: { privateKey: kp.privateKey, public: pub } },
    kept: d.kept, floors: d.floors, order, clock: { now: () => 0 } });
  return d;
}

test('two devices of one person roam one sealed order record', async () => {
  const records = relayRecords();
  const named = record({ [GROUP]: { value: 'Builds', counter: 1, deviceTag: 'a'.repeat(32) } });
  const a = await device(records, textStore(named)), b = await device(records);
  const first = await a.start();
  assert.equal(first.state, 'ready');
  assert.equal((await first.sync.push()).state, 'synced');
  const sealed = records.rows.get('order/p1').body;
  assert.ok(!new TextDecoder().decode(sealed).includes('Builds'), 'the relay holds only sealed bytes');

  assert.equal((await b.start()).state, 'waiting', 'no holder has wrapped to it yet');
  assert.equal((await a.start()).state, 'ready');
  const second = await b.start();
  assert.equal(second.state, 'ready');
  assert.equal((await second.sync.pull()).state, 'synced');
  assert.equal(b.order.text, named);
  assert.notEqual(b.order.drawn, named, 'a pulled record is drawn only at releaseBatch');
  assert.equal(second.sync.releaseBatch(), true);
  assert.equal(b.order.drawn, named);

  await stopOrderRoam(b);
  assert.equal(await b.kept.get(), null);
  assert.deepEqual(Object.keys(await b.floors.get()).filter((k) => k !== 'stop' && k !== 'last'), ['next'], 'only the counter reservation and ownership fence stay');
});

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

test('a stop during start leaves nothing kept and no ready engine (#9057)', async () => {
  const records = relayRecords();
  const a = await device(records, textStore(record()));
  let reached, gate;
  const put = a.kept.put, held = new Promise((r) => { gate = r; }), arrived = new Promise((r) => { reached = r; });
  a.kept.put = async (x) => { reached(); await held; return put(x); };
  const starting = a.start();
  await arrived;
  const stopping = stopOrderRoam(a);
  gate();
  const [started] = await Promise.all([starting, stopping]);
  assert.notEqual(started.state, 'ready', 'a start that a stop overtook does not come up');
  assert.equal(await a.kept.get(), null);
  const { last, ...left } = await a.floors.get();
  assert.deepEqual(left, { stop: 1 }, 'only the stop mark and ownership fence stay');
});

test('a sealer from before a stop writes no floors after it (#9057)', async () => {
  const key = { epochKey: crypto.getRandomValues(new Uint8Array(32)), epoch: 'ab'.repeat(16) };
  const kept = memory(), floors = memory();
  const sealer = await orderSealer({ key, account: ACCOUNT, deviceId: 'cd'.repeat(16), floors, now: () => 5 });
  const body = await sealer.seal(record());
  await stopOrderRoam({ account: ACCOUNT, kept, floors });
  await assert.rejects(sealer.seal(record()), { code: 'stopped' });
  await assert.rejects(sealer.open(body), { code: 'stopped' });
  assert.deepEqual(await floors.get(), { next: '6', stop: 1 });
});

test('a stop in one window fences a sealer another window started (#8193 review)', async () => {
  const other = await import('../../js/order-roam.js?ctx2');
  const key = { epochKey: crypto.getRandomValues(new Uint8Array(32)), epoch: 'ab'.repeat(16) };
  const shared = memory();
  const sealer = await other.orderSealer({ key, account: ACCOUNT, deviceId: 'cd'.repeat(16), floors: shared, now: () => 5 });
  const body = await sealer.seal(record());
  await stopOrderRoam({ account: ACCOUNT, kept: memory(), floors: { ...shared } });
  await assert.rejects(sealer.seal(record()), { code: 'stopped' });
  await assert.rejects(sealer.open(body), { code: 'stopped' });
  assert.deepEqual(Object.keys(await shared.get()).sort(), ['next', 'stop'], 'the other window wrote no floors after the stop');
});

test('a stop while a first create publishes its manifest leaves the key wrapped to this device (#8193 review)', async () => {
  const records = relayRecords(), a = await device(records), published = gate(), put = records.put;
  records.put = async (...args) => { if (args[0] === 'manifest') { published.reached(); await published.held; } return put(...args); };
  const starting = a.start();
  await published.arrived;
  const stopping = stopOrderRoam(a);
  published.open();
  await Promise.all([starting, stopping]);
  assert.equal(await a.kept.get(), null, 'the stop still forgets the key');
  records.put = put;
  assert.equal((await a.start()).state, 'ready', 'the next start reads the key through its own wrap');
});

test('a seal after no read names no predecessor, even after an uncommitted seal (#8193 review)', async () => {
  const key = { epochKey: crypto.getRandomValues(new Uint8Array(32)), epoch: 'ab'.repeat(16) };
  const sealer = await orderSealer({ key, account: ACCOUNT, deviceId: 'cd'.repeat(16), floors: memory(), now: () => 100 });
  await sealer.seal(record()); // its put fails before committing: the record is still absent
  const retry = await sealer.seal(record());
  assert.deepEqual(retry.slice(46, 78), new Uint8Array(32), 'the predecessor is the last object read, and none was');
});

test('turning roaming off and on never counts below the device\'s earlier objects (#8193 review)', async () => {
  const key = { epochKey: crypto.getRandomValues(new Uint8Array(32)), epoch: 'ab'.repeat(16) };
  const deviceId = 'cd'.repeat(16), kept = memory(), floors = memory();
  const old = await (await orderSealer({ key, account: ACCOUNT, deviceId, floors, now: () => 1000 })).seal(record());
  await stopOrderRoam({ account: ACCOUNT, kept, floors });
  // The clock went back and another writer owns the latest record, so no read restores the counter.
  const after = await (await orderSealer({ key, account: ACCOUNT, deviceId, floors, now: () => 5 })).seal(record());
  const peer = await orderSealer({ key, account: ACCOUNT, deviceId: 'ef'.repeat(16), floors: memory() });
  await peer.open(old);
  await assert.doesNotReject(peer.open(after), 'a peer that kept the old floor accepts the new object');
});

const gate = () => { let open, reached; const held = new Promise((r) => { open = r; }), arrived = new Promise((r) => { reached = r; }); return { held, arrived, open, reached }; };

test('another window\'s stop during a first create leaves no key kept here (#8193 review)', async () => {
  const other = await import('../../js/order-roam.js?ctx2');
  const records = relayRecords(), a = await device(records), published = gate(), put = records.put;
  records.put = async (...args) => { if (args[0] === 'manifest') { published.reached(); await published.held; } return put(...args); };
  const starting = a.start();
  await published.arrived;
  const stopped = await other.stopOrderRoam({ account: ACCOUNT, kept: a.kept, floors: a.floors }).then(() => 'forgot', (e) => e.code);
  published.open();
  await starting;
  assert.equal(stopped, 'kept', 'the stop keeps the staged key while its manifest may commit');
  assert.equal(await a.kept.get(), null, 'once its own wrap holds the committed key, the create forgets it here');
  records.put = put;
  assert.equal((await a.start()).state, 'ready', 'the committed key is recovered through this device\'s own wrap');
});

// #8193 review (order-roam.js:170): the hold is shared before the manifest is sent, so another window's
// stop keeps a key whose create may commit with its reply lost.
test('another window\'s stop while a first create\'s manifest is pending keeps a key its reply may never confirm (#8193 review)', async () => {
  const other = await import('../../js/order-roam.js?ctx-pending');
  const records = relayRecords(), a = await device(records), published = gate(), put = records.put, get = records.get;
  let down = false;
  records.put = async (...args) => {
    if (args[0] !== 'manifest') { return down ? { error: 'transport' } : put(...args); }
    published.reached(); await published.held;
    await put(...args);
    down = true;
    throw new Error('reply lost');
  };
  records.get = async (...args) => (down ? { error: 'transport', version: 0, body: null } : get(...args));
  const starting = a.start();
  await published.arrived;
  const stopped = await other.stopOrderRoam({ account: ACCOUNT, kept: a.kept, floors: a.floors }).then(() => 'forgot', (e) => e.code);
  published.open();
  await starting;
  assert.equal(stopped, 'kept', 'the other window keeps the staged key');
  assert.notEqual(await a.kept.get(), null, 'the only copy of a possibly committed key stays');
  records.put = put; records.get = get;
  assert.equal((await a.start()).state, 'ready', 'the committed key is recovered, not left waiting');
});

// #8193 review (order-roam.js:226): an overtaken create forgets its key only while no later start has claimed it.
test('an overtaken first create does not forget a key a later start in another window kept (#8193 review)', async () => {
  const other = await import('../../js/order-roam.js?ctx-later');
  const records = relayRecords(), a = await device(records), checking = gate(), get = records.get;
  let paused = false;
  records.get = async (...args) => {
    if (!paused && args[0] === 'keywrap' && records.rows.has('manifest/p1') && records.rows.has(`keywrap/${a.deviceId}`)) { paused = true; checking.reached(); await checking.held; }
    return get(...args);
  };
  const starting = a.start();
  await checking.arrived;
  await other.stopOrderRoam({ account: ACCOUNT, kept: a.kept, floors: a.floors }).catch(() => {});
  const later = await other.startOrderRoam({ records, account: ACCOUNT, identity: a.identity, kept: a.kept, floors: a.floors, order: textStore(), clock: { now: () => 0 } });
  checking.open();
  await starting;
  assert.equal(later.state, 'ready');
  assert.notEqual(await a.kept.get(), null, 'the later start\'s key stays kept');
});

// #8193 review (order-roam.js:214, :247): a wrap of the right length that does not recover the key is no wrap.
test('a stop keeps the key when this device\'s existing wrap cannot recover it and its replacement fails (#8193 review)', async () => {
  const records = relayRecords(), a = await device(records), put = records.put;
  records.rows.set(`keywrap/${a.deviceId}`, { version: 1, body: crypto.getRandomValues(new Uint8Array(163)) });
  records.put = async (...args) => (args[0] === 'keywrap' ? { error: 'transport', version: 0, body: null } : put(...args));
  assert.equal((await a.start()).state, 'ready');
  await assert.rejects(stopOrderRoam(a), { code: 'kept' }, 'the stop keeps the only usable key');
  records.put = put;
  assert.equal((await a.start()).state, 'ready', 'the key is recovered, not left waiting');
});

test('an overtaken first create keeps its key when its existing wrap cannot recover it (#8193 review)', async () => {
  const other = await import('../../js/order-roam.js?ctx-stale-wrap');
  const records = relayRecords(), a = await device(records), published = gate(), put = records.put;
  records.rows.set(`keywrap/${a.deviceId}`, { version: 1, body: crypto.getRandomValues(new Uint8Array(163)) });
  records.put = async (...args) => {
    if (args[0] === 'keywrap') { return { error: 'transport', version: 0, body: null }; }
    if (args[0] === 'manifest') { published.reached(); await published.held; }
    return put(...args);
  };
  const starting = a.start();
  await published.arrived;
  await other.stopOrderRoam({ account: ACCOUNT, kept: a.kept, floors: a.floors }).catch(() => {});
  published.open();
  await starting;
  assert.notEqual(await a.kept.get(), null, 'the only usable copy of the committed key stays');
  records.put = put;
  assert.equal((await a.start()).state, 'ready');
});

// #8193 review (order-roam.js:189): a create whose manifest write loses to another device's owes nothing.
test('a stop during a first create that loses its manifest write keeps nothing (#8193 review)', async () => {
  const records = relayRecords(), a = await device(records), b = await device(records), published = gate(), put = records.put, get = records.get;
  assert.equal((await b.start()).state, 'ready', 'another device creates the account key first');
  let unseen = true;
  records.get = async (...args) => {
    if (args[0] === 'manifest' && unseen) { unseen = false; return { error: 'not-found', version: 0, body: null }; }
    return get(...args);
  };
  records.put = async (...args) => { if (args[0] === 'manifest') { published.reached(); await published.held; } return put(...args); };
  const starting = a.start();
  await published.arrived;
  const stopping = stopOrderRoam(a);
  published.open();
  const [, stopped] = await Promise.allSettled([starting, stopping]);
  assert.equal(stopped.status, 'fulfilled', 'the stop forgets a candidate that never committed');
  assert.equal(await a.kept.get(), null);
  assert.equal((await a.floors.get())?.hold, undefined, 'no hold is left behind');
});

test('a holder start serving a pending device publishes nothing after another window\'s stop (#8193 review)', async () => {
  const other = await import('../../js/order-roam.js?ctx2');
  const records = relayRecords(), a = await device(records), c = await device(records);
  assert.equal((await a.start()).state, 'ready');
  assert.equal((await c.start()).state, 'waiting');
  const manifest = records.rows.get('manifest/p1').body.slice(), served = gate(), get = records.get;
  records.get = async (...args) => { if (args[0] === 'keywrap' && args[1] === c.deviceId) { served.reached(); await served.held; } return get(...args); };
  const starting = a.start();
  await served.arrived;
  await other.stopOrderRoam({ account: ACCOUNT, kept: a.kept, floors: a.floors });
  served.open();
  assert.notEqual((await starting).state, 'ready');
  assert.equal(records.rows.has(`keywrap/${c.deviceId}`), false, 'no wrap to the pending device after the stop');
  assert.deepEqual(records.rows.get('manifest/p1').body, manifest, 'the manifest is not moved on after the stop');
});

test('a stop while a first create\'s committed manifest reply is lost still leaves the key recoverable (#8193 review)', async () => {
  const records = relayRecords(), a = await device(records), published = gate(), put = records.put;
  records.put = async (...args) => {
    if (args[0] !== 'manifest') { return put(...args); }
    records.put = put;
    published.reached(); await published.held;
    await put(...args);
    throw new Error('reply lost');
  };
  const starting = a.start();
  await published.arrived;
  const stopping = stopOrderRoam(a);
  published.open();
  await Promise.allSettled([starting, stopping]);
  assert.equal((await a.start()).state, 'ready', 'the committed key is recovered, not left waiting');
});

test('a stop keeps the key when a lost first-create reply cannot be reconciled (#8193 review)', async () => {
  const records = relayRecords(), a = await device(records), published = gate(), put = records.put, get = records.get;
  let down = false;
  records.put = async (...args) => {
    if (args[0] !== 'manifest') { return down ? { error: 'transport' } : put(...args); }
    published.reached(); await published.held;
    await put(...args);
    down = true;
    throw new Error('reply lost');
  };
  records.get = async (...args) => (down ? { error: 'transport', version: 0, body: null } : get(...args));
  const starting = a.start();
  await published.arrived;
  const stopping = stopOrderRoam(a);
  published.open();
  const [, stopped] = await Promise.allSettled([starting, stopping]);
  assert.equal(stopped.status, 'rejected', 'the stop reports that it kept the key');
  assert.notEqual(await a.kept.get(), null, 'the only copy of a possibly committed key stays');
  records.put = put; records.get = get;
  assert.equal((await a.start()).state, 'ready');
});

test('a stop keeps the key when a first create\'s manifest commits but its own wrap does not (#8193 review)', async () => {
  const records = relayRecords(), a = await device(records), published = gate(), put = records.put;
  let down = false;
  records.put = async (...args) => {
    if (args[0] !== 'manifest') { return down ? { error: 'transport' } : put(...args); }
    published.reached(); await published.held;
    down = true;
    return put(...args);
  };
  const starting = a.start();
  await published.arrived;
  const stopping = stopOrderRoam(a);
  published.open();
  const [, stopped] = await Promise.allSettled([starting, stopping]);
  assert.equal(stopped.status, 'rejected', 'the stop reports that it kept the key');
  assert.notEqual(await a.kept.get(), null, 'the only copy of the committed key stays');
  records.put = put;
  assert.equal((await a.start()).state, 'ready', 'the committed key is recovered, not left waiting');
});

test('a later stop also keeps a key whose first create could not be reconciled (#8193 review)', async () => {
  const records = relayRecords(), a = await device(records), published = gate(), put = records.put, get = records.get;
  let down = false;
  records.put = async (...args) => {
    if (args[0] !== 'manifest') { return down ? { error: 'transport' } : put(...args); }
    published.reached(); await published.held;
    await put(...args);
    down = true;
    throw new Error('reply lost');
  };
  records.get = async (...args) => (down ? { error: 'transport', version: 0, body: null } : get(...args));
  const starting = a.start();
  await published.arrived;
  const first = stopOrderRoam(a);
  published.open();
  await Promise.allSettled([starting, first]);
  await assert.rejects(stopOrderRoam(a), { code: 'kept' }, 'a retried stop still keeps the key');
  assert.notEqual(await a.kept.get(), null, 'the only copy of a possibly committed key stays');
  records.put = put; records.get = get;
  assert.equal((await a.start()).state, 'ready');
  await stopOrderRoam(a);
  assert.equal(await a.kept.get(), null, 'once a start recovers it, a stop forgets the key again');
});

// #8193 review (r5021617696): another tab or a reload shares only the stores, not this module's memory.
test('a stop from a fresh context also keeps a key whose first create could not be reconciled (#8193 review)', async () => {
  const fresh = await import('../../js/order-roam.js?fresh-context');
  const records = relayRecords(), a = await device(records), published = gate(), put = records.put, get = records.get;
  let down = false;
  records.put = async (...args) => {
    if (args[0] !== 'manifest') { return down ? { error: 'transport' } : put(...args); }
    published.reached(); await published.held;
    await put(...args);
    down = true;
    throw new Error('reply lost');
  };
  records.get = async (...args) => (down ? { error: 'transport', version: 0, body: null } : get(...args));
  const starting = a.start();
  await published.arrived;
  const first = stopOrderRoam(a);
  published.open();
  await Promise.allSettled([starting, first]);
  await assert.rejects(fresh.stopOrderRoam(a), { code: 'kept' }, 'a stop elsewhere still keeps the key');
  assert.notEqual(await a.kept.get(), null, 'the only copy of a possibly committed key stays');
  records.put = put; records.get = get;
  assert.equal((await a.start()).state, 'ready');
  await fresh.stopOrderRoam(a);
  assert.equal(await a.kept.get(), null, 'once a start recovers it, a stop elsewhere forgets the key again');
});

test('a same-window stop that completes while start reads its last stop mark leaves no ready engine (#8193 review)', async () => {
  const counting = await device(relayRecords());
  let reads = 0;
  const count = counting.floors.get;
  counting.floors.get = () => { reads++; return count(); };
  assert.equal((await counting.start()).state, 'ready');
  const a = await device(relayRecords()), last = gate(), read = a.floors.get;
  let n = 0;
  a.floors.get = async () => { const v = await read(); if (++n === reads) { last.reached(); await last.held; } return v; };
  const starting = a.start();
  await last.arrived;
  // The stop forgets the key under the floor lock, which that last read now holds.
  const stopping = stopOrderRoam(a);
  last.open();
  await stopping;
  assert.notEqual((await starting).state, 'ready', 'a start whose key the stop forgot does not come up');
});

test('another window\'s stop that lands while start reads its last stop mark never leaves a ready engine without its key (#9559 review)', async () => {
  const other = await import('../../js/order-roam.js?ctx2');
  const counting = await device(relayRecords());
  let reads = 0;
  const count = counting.floors.get;
  counting.floors.get = () => { reads++; return count(); };
  assert.equal((await counting.start()).state, 'ready');
  const a = await device(relayRecords()), last = gate(), read = a.floors.get;
  let n = 0;
  a.floors.get = async () => { const v = await read(); if (++n === reads) { last.reached(); await last.held; } return v; };
  const starting = a.start();
  await last.arrived;
  // The other window's stop reads slowly, so a stop that waits for the handoff forgets the key only after it.
  const slow = { get: async () => { await new Promise((r) => setTimeout(r, 20)); return read(); }, put: (x) => a.floors.put(x) };
  const stopping = other.stopOrderRoam({ account: ACCOUNT, kept: a.kept, floors: slow }).catch(() => {});
  await Promise.race([stopping, new Promise((r) => setTimeout(r, 100))]);
  last.open();
  const started = await starting;
  const key = await a.kept.get();
  await stopping;
  assert.ok(started.state !== 'ready' || key !== null, 'a ready start still held its key when it came up');
});

test('a start queued behind an earlier floor op does not adopt a later stop\'s mark from another window (#9559 review)', async () => {
  const other = await import('../../js/order-roam.js?ctx2');
  const records = relayRecords(), a = await device(records), busy = gate(), read = a.floors.get;
  assert.equal((await a.start()).state, 'ready', 'a holds the account key and its relay wrap');
  let hold = true;
  a.floors.get = async () => { const v = await read(); if (hold) { hold = false; busy.reached(); await busy.held; } return v; };
  const key = { epochKey: crypto.getRandomValues(new Uint8Array(32)), epoch: 'ab'.repeat(16) };
  const sealer = await orderSealer({ key, account: ACCOUNT, deviceId: a.deviceId, floors: a.floors, mark: 0 });
  // An earlier floor op in this window holds the floor lock.
  const earlier = sealer.seal(record()).catch(() => {});
  await busy.arrived;
  const starting = a.start();
  // Another window's stop asks for the floor lock while this start still waits its turn on the handle.
  const stopping = other.stopOrderRoam({ account: ACCOUNT, kept: a.kept, floors: { get: read, put: (x) => a.floors.put(x) } });
  await new Promise((r) => setTimeout(r, 20));
  busy.open();
  await earlier; await stopping;
  assert.notEqual((await starting).state, 'ready', 'the later stop wins');
});

test('another window\'s stop that lands while start\'s first stop-mark read waits to snapshot wins (#9559 review)', async () => {
  const other = await import('../../js/order-roam.js?ctx2');
  const records = relayRecords(), a = await device(records), opening = gate(), read = a.floors.get;
  assert.equal((await a.start()).state, 'ready', 'a holds the account key and its relay wrap');
  // The first read waits (as while IndexedDB opens) before it takes its snapshot.
  let hold = true;
  a.floors.get = async () => { if (hold) { hold = false; opening.reached(); await opening.held; } return read(); };
  const starting = a.start();
  await opening.arrived;
  const stopping = other.stopOrderRoam({ account: ACCOUNT, kept: a.kept, floors: { get: read, put: (x) => a.floors.put(x) } });
  await Promise.race([stopping, new Promise((r) => setTimeout(r, 20))]);
  opening.open();
  await stopping;
  assert.notEqual((await starting).state, 'ready', 'the later stop wins');
  assert.equal(await a.kept.get(), null, 'the stop\'s forgotten key is not kept again');
});

test('an off, on, off in quick turn leaves roaming off (#9559 review)', async () => {
  const records = relayRecords(), a = await device(records), deleted = gate();
  assert.equal((await a.start()).state, 'ready');
  const forget = a.kept.delete;
  let first = true;
  a.kept.delete = async () => { if (first) { first = false; deleted.reached(); await deleted.held; } return forget(); };
  const off = stopOrderRoam(a);
  await deleted.arrived;
  const on = a.start();
  const offAgain = stopOrderRoam(a);
  deleted.open();
  await off; await offAgain;
  assert.notEqual((await on).state, 'ready', 'the last off wins');
  assert.equal(await a.kept.get(), null);
});

test('a seal that a stop overtakes while it encrypts returns nothing (#8193 review)', async () => {
  const key = { epochKey: crypto.getRandomValues(new Uint8Array(32)), epoch: 'ab'.repeat(16) };
  const kept = memory(), floors = memory(), put = floors.put;
  let stopping;
  floors.put = async (x) => { await put(x); stopping ??= stopOrderRoam({ account: ACCOUNT, kept, floors }); };
  const sealer = await orderSealer({ key, account: ACCOUNT, deviceId: 'cd'.repeat(16), floors, now: () => 5 });
  await assert.rejects(sealer.seal(record()), { code: 'stopped' });
  await stopping;
});

test('a stop through one floor handle fences and waits for a write through another (#8193 review)', async () => {
  const key = { epochKey: crypto.getRandomValues(new Uint8Array(32)), epoch: 'ab'.repeat(16) };
  const shared = memory(), g = gate();
  let gated = false;
  const one = { get: () => shared.get(), put: (x) => shared.put(x), delete: () => shared.delete() };
  const two = { get: async () => { if (gated) { g.reached(); await g.held; } return shared.get(); }, put: (x) => shared.put(x), delete: () => shared.delete() };
  const sealer = await orderSealer({ key, account: ACCOUNT, deviceId: 'cd'.repeat(16), floors: two, now: () => 5 });
  gated = true;
  const sealing = sealer.seal(record());
  await g.arrived;
  const stopping = stopOrderRoam({ account: ACCOUNT, kept: memory(), floors: one });
  g.open();
  await assert.rejects(sealing, { code: 'stopped' });
  await stopping;
  assert.deepEqual(Object.keys(await shared.get() ?? {}).filter((k) => k !== 'next' && k !== 'stop'), [], 'no floors outlive the stop');
  await assert.rejects(sealer.seal(record()), { code: 'stopped' });
});

test('a keyring pull that a stop overtook keeps no key once the stop resolves (#8193 review)', async () => {
  const records = relayRecords(), a = await device(records), staged = gate(), published = gate();
  const keep = a.kept.put, put = records.put;
  a.kept.put = async (x) => { if (x.staged) { staged.reached(); await staged.held; } return keep(x); };
  records.put = async (...args) => { if (args[0] === 'manifest') { published.reached(); await published.held; } return put(...args); };
  const starting = a.start();
  await staged.arrived;
  const stopping = stopOrderRoam(a);
  staged.open();
  // The old start is still blocked: publishing its manifest, or refused before it.
  await Promise.race([published.arrived, starting]);
  await stopping;
  assert.equal(await a.kept.get(), null, 'nothing kept once the stop resolves');
  published.open();
  assert.notEqual((await starting).state, 'ready');
  assert.equal(await a.kept.get(), null);
});

test('a body sealed before another window\'s stop is not published after it (#8193 review)', async () => {
  const other = await import('../../js/order-roam.js?ctx2');
  const records = relayRecords(), a = await device(records), shared = a.floors;
  let sealing = false;
  a.floors = { get: async () => {
    const v = await shared.get();
    // The seal's last stop check has read the old mark; the other window's stop commits now.
    if (sealing && v?.next) { sealing = false; await other.stopOrderRoam({ account: ACCOUNT, kept: memory(), floors: shared }); }
    return v;
  }, put: (x) => shared.put(x), delete: () => shared.delete() };
  const started = await a.start();
  assert.equal(started.state, 'ready');
  sealing = true;
  assert.notEqual((await started.sync.push()).state, 'synced');
  assert.equal(records.rows.has('order/p1'), false, 'nothing reached the relay after the stop');
});

test('a start begun while a stop drains either keeps its key and comes up, or keeps nothing (#8193 review)', async () => {
  const records = relayRecords(), a = await device(records), wrote = gate(), deleted = gate();
  const keep = a.kept.put, forget = a.kept.delete;
  a.kept.put = async (x) => { wrote.reached(); await wrote.held; return keep(x); };
  a.kept.delete = async () => { deleted.reached(); await deleted.held; return forget(); };
  const stopping = stopOrderRoam(a);
  const starting = a.start();
  await deleted.arrived;
  await Promise.race([wrote.arrived, new Promise((r) => setTimeout(r, 300))]);
  deleted.open();
  await stopping;
  wrote.open();
  const started = await starting;
  assert.equal(await a.kept.get() !== null, started.state === 'ready', `state ${started.state} with a key ${await a.kept.get() ? '' : 'not '}kept`);
});
test('a stop that lands while a seal reads its last stop mark refuses the body (#8193 review)', async () => {
  const key = { epochKey: crypto.getRandomValues(new Uint8Array(32)), epoch: 'ab'.repeat(16) };
  const shared = memory(), g = gate();
  let gets = 0;
  // The third read is the seal's last mark check: it reads the pre-stop value, then a stop starts.
  const floors = { get: async () => { const v = await shared.get(); if (++gets === 3) { g.reached(); await g.held; } return v; }, put: (x) => shared.put(x) };
  const sealer = await orderSealer({ key, account: ACCOUNT, deviceId: 'cd'.repeat(16), floors, now: () => 5 });
  gets = 0;
  const sealing = sealer.seal(record());
  await g.arrived;
  const stopping = stopOrderRoam({ account: ACCOUNT, kept: memory(), floors: memory() });
  g.open();
  await assert.rejects(sealing, { code: 'stopped' });
  await stopping;
});

test('an open that a stop overtakes returns no plaintext (#8193 review)', async () => {
  const key = { epochKey: crypto.getRandomValues(new Uint8Array(32)), epoch: 'ab'.repeat(16) };
  const body = await (await orderSealer({ key, account: ACCOUNT, deviceId: 'cd'.repeat(16), floors: memory(), now: () => 5 })).seal(record());
  const shared = memory();
  let gets = 0, stopping;
  // The second read comes after the open authenticated the body; a stop lands then.
  const floors = { get: async () => { if (++gets === 2) { stopping = stopOrderRoam({ account: ACCOUNT, kept: memory(), floors: memory() }); } return shared.get(); }, put: (x) => shared.put(x) };
  const sealer = await orderSealer({ key, account: ACCOUNT, deviceId: 'ef'.repeat(16), floors });
  gets = 0;
  await assert.rejects(sealer.open(body), { code: 'stopped' });
  await stopping;
});

test('a start after overlapping stops waits for every one of them (#8193 review)', async () => {
  const records = relayRecords(), a = await device(records), deleted = gate();
  assert.equal((await a.start()).state, 'ready');
  const forget = a.kept.delete;
  let first = true;
  a.kept.delete = async () => { if (first) { first = false; deleted.reached(); await deleted.held; } return forget(); };
  const older = stopOrderRoam(a);
  await deleted.arrived;
  const newer = stopOrderRoam({ account: ACCOUNT, kept: memory(), floors: memory() });
  const starting = a.start();
  await Promise.race([starting, new Promise((r) => setTimeout(r, 300))]);
  deleted.open();
  await older; await newer;
  const started = await starting;
  assert.equal(await a.kept.get() !== null, started.state === 'ready', `state ${started.state} with a key ${await a.kept.get() ? '' : 'not '}kept`);
});

test('a create reconciling a lost reply wraps to no pending device after another window\'s stop (#9560 review)', async () => {
  const other = await import('../../js/order-roam.js?ctx2');
  const records = relayRecords(), a = await device(records), c = await device(records), put = records.put;
  let first = true;
  records.put = async (...args) => {
    if (!(args[0] === 'manifest' && args[2] === 0 && first)) { return put(...args); }
    first = false;
    await put(...args);
    // The create committed; before its reply comes back, c asks to be wrapped to and another window stops.
    const row = records.rows.get('manifest/p1'), m = await readManifest(row.body, ACCOUNT);
    records.rows.set('manifest/p1', { version: row.version + 1, body: encodeManifest({ ...m, pending: [{ id: c.deviceId, dh: base64Url(c.identity.key.public) }] }) });
    await other.stopOrderRoam({ account: ACCOUNT, kept: a.kept, floors: a.floors }).catch(() => {});
    return { error: 'transport', version: 0, body: null };
  };
  await a.start();
  assert.equal(records.rows.has(`keywrap/${c.deviceId}`), false, 'no wrap to the pending device after the stop');
  assert.ok(records.rows.has(`keywrap/${a.deviceId}`), 'the creator still wraps its own key');
});

test('an older start\'s late failed probe never reclaims a hold a later start took over and released (#9560 review)', async () => {
  const other = await import('../../js/order-roam.js?ctx2');
  const records = relayRecords(), a = await device(records), put = records.put, get = records.get, probe = gate();
  let failing = true, failed = 0, armed = true;
  records.put = async (...args) => {
    if (failing && args[0] === 'keywrap' && args[1] === a.deviceId) { failed++; return { error: 'transport', version: 0, body: null }; }
    return put(...args);
  };
  // The start's last recovery probe, after its second failed self-wrap, reads no wrap and is held there.
  records.get = async (...args) => {
    const v = await get(...args);
    if (armed && failed === 2 && args[0] === 'keywrap' && args[1] === a.deviceId) { armed = false; probe.reached(); await probe.held; }
    return v;
  };
  const starting = a.start();
  await probe.arrived;
  failing = false;
  await other.stopOrderRoam({ account: ACCOUNT, kept: a.kept, floors: a.floors }).catch(() => {});
  const later = await other.startOrderRoam({ records, identity: a.identity, account: ACCOUNT, kept: a.kept, floors: a.floors, order: textStore(), clock: { now: () => 0 } });
  assert.equal(later.state, 'ready');
  assert.equal((await a.floors.get())?.hold, undefined, 'the later start repaired the wrap and released the hold');
  probe.open();
  await starting;
  assert.notEqual(await a.kept.get(), null, 'the later ready start keeps its key');
});

test('a stop after a later start released the hold still fences an older start\'s late failed probe (#9560 review)', async () => {
  const other = await import('../../js/order-roam.js?ctx2');
  const records = relayRecords(), a = await device(records), put = records.put, get = records.get, probe = gate();
  let failing = true, failed = 0, armed = true;
  records.put = async (...args) => {
    if (failing && args[0] === 'keywrap' && args[1] === a.deviceId) { failed++; return { error: 'transport', version: 0, body: null }; }
    return put(...args);
  };
  records.get = async (...args) => {
    const v = await get(...args);
    if (armed && failed === 2 && args[0] === 'keywrap' && args[1] === a.deviceId) { armed = false; probe.reached(); await probe.held; }
    return v;
  };
  const floors = a.floors, puts = [];
  a.floors = { get: floors.get, put: async (x) => { puts.push(x); return floors.put(x); }, delete: floors.delete };
  const starting = startOrderRoam({ records, account: ACCOUNT, identity: a.identity, kept: a.kept, floors: a.floors, order: textStore(), clock: { now: () => 0 } });
  await probe.arrived;
  failing = false;
  await other.stopOrderRoam({ account: ACCOUNT, kept: a.kept, floors: a.floors }).catch(() => {});
  assert.equal((await other.startOrderRoam({ records, identity: a.identity, account: ACCOUNT, kept: a.kept, floors: a.floors, order: textStore(), clock: { now: () => 0 } })).state, 'ready');
  const last = (await a.floors.get())?.last;
  assert.ok(last, 'the later start names itself the last owner');
  await other.stopOrderRoam({ account: ACCOUNT, kept: a.kept, floors: a.floors }).catch(() => {});
  assert.equal((await a.floors.get())?.last, last, 'a stop keeps the last owner');
  const before = puts.length;
  probe.open();
  await starting;
  assert.ok(puts.slice(before).every((x) => !x.hold), 'the older start reclaims no hold');
});

test('a stop after another tab recovered the key drops this tab\'s own stale hold (#9560 review)', async () => {
  const other = await import('../../js/order-roam.js?ctx2');
  const records = relayRecords(), a = await device(records), put = records.put;
  let failing = true;
  records.put = async (...args) => (failing && args[0] === 'keywrap' && args[1] === a.deviceId ? { error: 'transport', version: 0, body: null } : put(...args));
  await a.start();
  assert.ok((await a.floors.get())?.hold, 'a create with no wrap to show for it holds its key');
  failing = false;
  assert.equal((await other.startOrderRoam({ records, identity: a.identity, account: ACCOUNT, kept: a.kept, floors: a.floors, order: textStore(), clock: { now: () => 0 } })).state, 'ready');
  assert.equal((await a.floors.get())?.hold, undefined, 'the other tab repaired the wrap and released the hold');
  await stopOrderRoam(a);
  assert.equal(await a.kept.get(), null, 'a recoverable key goes');
  assert.equal((await a.floors.get())?.hold, undefined);
});
// #9559 review (order-roam.js:178): a floor read that fails only after the pull settles the start as unavailable.
test('a start whose last stop-mark read fails after its pull returns unavailable, not a rejection (#9559 review)', async () => {
  const records = relayRecords(), a = await device(records), get = records.get, floors = a.floors;
  assert.equal((await a.start()).state, 'ready');
  let pulled = false;
  records.get = async (...args) => { if (args[0] === 'keywrap' && args[1] === a.deviceId) { pulled = true; } return get(...args); };
  a.floors = { ...floors, get: async () => { if (pulled) { throw new Error('idb'); } return floors.get(); } };
  const r = await startOrderRoam({ records, account: ACCOUNT, identity: a.identity, kept: a.kept, floors: a.floors, order: textStore(), clock: { now: () => 0 } });
  assert.equal(r.state, 'unavailable');
  assert.equal(r.sync, null);
});

// #9560 review (order-roam.js:262): another tab's stop that lands after the start's last mark check, before it
// releases its hold, still has the overtaken create forget its recoverable key.
test('another tab\'s stop between a committed create\'s mark check and its release still forgets the key (#9560 review)', async () => {
  const other = await import('../../js/order-roam.js?ctx-release');
  const records = relayRecords(), a = await device(records), get = records.get, floors = a.floors, checked = gate();
  let armed = false, paused = false;
  records.get = async (...args) => {
    if (!paused && args[0] === 'keywrap' && args[1] === a.deviceId && records.rows.has(`keywrap/${a.deviceId}`)) { armed = true; }
    return get(...args);
  };
  a.floors = { ...floors, get: async () => { const v = await floors.get(); if (armed && !paused) { paused = true; checked.reached(); await checked.held; } return v; } };
  const starting = startOrderRoam({ records, account: ACCOUNT, identity: a.identity, kept: a.kept, floors: a.floors, order: textStore(), clock: { now: () => 0 } });
  await checked.arrived;
  const stopped = await other.stopOrderRoam({ account: ACCOUNT, kept: a.kept, floors }).then(() => 'forgot', (e) => e.code);
  checked.open();
  assert.notEqual((await starting).state, 'ready');
  assert.equal(stopped, 'kept', 'the stop found the create\'s hold');
  assert.equal(await a.kept.get(), null, 'the overtaken create forgets the key its own wrap recovers');
  assert.equal((await floors.get())?.hold, undefined, 'and leaves no hold');
});

// #9560 review (order-roam.js:275): once an overtaken create forgets its key, this window drops its own hold too.
test('an overtaken create whose cleanup forgot the key leaves no stale hold in this window (#9560 review)', async () => {
  const other = await import('../../js/order-roam.js?ctx-stale-hold');
  const records = relayRecords(), a = await device(records), published = gate(), put = records.put, get = records.get, floors = a.floors;
  let wrapped = false, probing = false;
  records.put = async (...args) => {
    if (args[0] === 'manifest') { published.reached(); await published.held; }
    const r = await put(...args);
    if (args[0] === 'keywrap' && args[1] === a.deviceId) { wrapped = true; }
    return r;
  };
  records.get = async (...args) => {
    if (wrapped && args[0] === 'keywrap' && args[1] === a.deviceId && probing !== null) { probing = true; return { error: 'transport', version: 0, body: null }; }
    return get(...args);
  };
  a.floors = { ...floors, get: async () => { if (probing) { probing = null; } return floors.get(); } };
  const starting = startOrderRoam({ records, account: ACCOUNT, identity: a.identity, kept: a.kept, floors: a.floors, order: textStore(), clock: { now: () => 0 } });
  await published.arrived;
  await other.stopOrderRoam({ account: ACCOUNT, kept: a.kept, floors }).catch(() => {});
  published.open();
  assert.notEqual((await starting).state, 'ready');
  assert.equal(await a.kept.get(), null, 'the cleanup forgot the key this device\'s wrap recovers');
  await stopOrderRoam(a);
  assert.equal((await floors.get())?.hold, undefined, 'a later stop here keeps no hold for a key already gone');
});
