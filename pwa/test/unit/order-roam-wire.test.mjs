// Your order roams, wired (#759 S6p): off until switched on, pull on connect and while visible,
// a debounced push of this device's own edits, and a roamed record drawn only when the list is quiet.
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { SessionOrder, orderKey } from '../../js/session-order.js';
import { createOrderSync } from '../../js/order-sync.js';
import { LIMITS } from '../../js/order-record.js';
import { OrderRoaming, roamStores } from '../../js/order-roam-wire.js';

class MemoryStorage {
  map = new Map();
  getItem(k) { return this.map.has(k) ? this.map.get(k) : null; }
  setItem(k, v) { this.map.set(k, String(v)); }
  removeItem(k) { this.map.delete(k); }
}
const entry = (id, n) => ({ hostId: 'h1', session: { id, title: id, updatedAt: `2026-11-01T12:00:${String(n).padStart(2, '0')}.000Z` } });
const key = (id) => orderKey('h1', id);
const list = [entry('a', 3), entry('b', 2), entry('c', 1)];
const sealer = {
  async seal(text) { const b = new TextEncoder().encode(text); const body = new Uint8Array(LIMITS.overhead + b.length); body.set(b, LIMITS.overhead); return body; },
  async open(body) { return new TextDecoder().decode(body.subarray(LIMITS.overhead)); },
};
function server() {
  return {
    version: 0, body: null, gets: 0,
    async get() { this.gets += 1; return { status: 'ok', version: this.version, body: this.body?.slice() ?? null }; },
    async put({ version, body }) {
      if (version !== this.version) { return { status: 'conflict' }; }
      this.body = body.slice(); this.version += 1;
      return { status: 'ok', version: this.version };
    },
  };
}
function timers() {
  const t = { queue: new Map(), next: 1 };
  t.setTimeout = (fn) => { const id = t.next++; t.queue.set(id, fn); return id; };
  t.clearTimeout = (id) => { t.queue.delete(id); };
  t.flush = () => { const fns = [...t.queue.values()]; t.queue.clear(); for (const fn of fns) { fn(); } };
  return t;
}
const settle = () => new Promise((r) => { setTimeout(r, 0); });
// Roaming fails closed without Web Locks, which Node 22 (CI) lacks: every test here gets one realm's.
if (!globalThis.navigator?.locks) {
  const tails = new Map();
  const request = (name, fn) => { const run = (tails.get(name) ?? Promise.resolve()).then(() => fn()); tails.set(name, run.catch(() => {})); return run; };
  Object.defineProperty(globalThis.navigator, 'locks', { value: { request }, configurable: true });
}
const where = { records: {}, identity: { deviceId: 'd' }, account: '12345' };

function device(relay, { on = true, ready = () => 'ready', storage = new MemoryStorage(), account = 'alice', owner } = {}) {
  if (on) { storage.setItem(`agent-bridge.order-roam:${JSON.stringify(account)}`, 'on'); }
  const order = new SessionOrder({ storage, account, now: () => Date.UTC(2026, 11, 16) });
  order.arrange(list);
  const d = { order, quiet: true, draws: 0, lines: [], starts: 0, stops: [], timers: timers(), events: new EventTarget(), enabled: [] };
  d.view = () => order.arrange(list).sessions.map((e) => e.session.id);
  d.roaming = new OrderRoaming({
    order, account: owner, kv: {}, storage, timers: d.timers, clock: { now: () => 0 }, events: d.events, onEnabled: (on) => d.enabled.push(on),
    quiet: () => d.quiet, redraw: () => { d.draws += 1; }, onStatus: (line) => d.lines.push(line),
    start: async ({ order: store, clock, account }) => {
      d.starts += 1;
      assert.equal(account, '12345');
      const state = ready();
      return state === 'ready' ? { state, sync: createOrderSync({ transport: relay, sealer, order: store, clock }), serve: async () => { d.serves = (d.serves ?? 0) + 1; } } : { state, sync: null };
    },
    stop: async (stores) => { d.stops.push(stores); },
  });
  return d;
}

test('a relay of another account, or an order of another, is refused before anything roams (#8195 review)', async () => {
  for (const [orderAccount, relayAccount] of [['202', '101'], ['202', '202'], ['101', '202']]) {
    const relay = server();
    const storage = new MemoryStorage();
    // The connection was made for account 101: only its order and switch, on its relay, roam.
    const d = device(relay, { storage, account: orderAccount, owner: '101' });
    await d.roaming.connected({ ...where, account: relayAccount });
    d.order.place(key('c'), key('a'));
    d.timers.flush();
    await d.roaming.tick();
    await settle();
    assert.equal(d.starts, 0, `no start for order ${orderAccount} on relay ${relayAccount}`);
    assert.equal(relay.gets, 0);
    assert.equal(relay.version, 0, 'nothing uploaded');
    assert.equal(storage.getItem(`agent-bridge.order-roam-relay:${JSON.stringify(orderAccount)}`), null, 'no relay binding kept');
    assert.equal(d.roaming.line, 'Not fully synced');
  }
  const same = device(server(), { account: '12345', owner: '12345' });
  await same.roaming.connected(where);
  assert.equal(same.starts, 1, 'its own order on its own relay still roams');
});

test('roaming is off until switched on: connecting reads and writes nothing', async () => {
  const relay = server();
  const d = device(relay, { on: false });
  assert.equal(d.roaming.enabled, false);
  await d.roaming.connected(where);
  d.order.place(key('c'), key('a'));
  d.timers.flush();
  await d.roaming.tick();
  assert.equal(d.starts, 0);
  assert.equal(relay.gets, 0);
  assert.equal(d.roaming.line, '');
});

test('an edit is pushed once after a pause; a roamed one draws only when the list is quiet', async () => {
  const relay = server();
  const one = device(relay), two = device(relay);
  await one.roaming.connected(where);
  await two.roaming.connected(where);
  const id = one.order.createGroup('Builds');
  one.order.setGroup(key('c'), id);
  one.order.place(key('c'), key('a'), false, { join: false });
  assert.equal(one.timers.queue.size, 1, 'three edits, one push waiting');
  const before = relay.version;
  one.timers.flush();
  await settle();
  assert.equal(relay.version, before + 1);

  two.quiet = false;
  await two.roaming.tick();
  assert.deepEqual(two.view(), ['a', 'b', 'c'], 'nothing moves under the pointer');
  assert.equal(two.draws, 0);
  assert.equal(two.timers.queue.size, 0, 'a roamed record is not pushed back as an edit');
  two.quiet = true;
  assert.equal(two.roaming.release(), true);
  assert.equal(two.draws, 1);
  assert.deepEqual(two.order.groups, [{ id, name: 'Builds' }]);
  assert.equal(two.order.groupFor(key('c')), id);
  assert.deepEqual(two.view(), one.view());
  assert.equal(two.roaming.release(), false, 'nothing staged, nothing drawn');
});

test('no other device holding the key yet: the quiet second line waits, and a later pull starts', async () => {
  const relay = server();
  let state = 'waiting';
  const d = device(relay, { ready: () => state });
  await d.roaming.connected(where);
  assert.equal(d.roaming.line, 'Waiting for another of your devices');
  state = 'ready';
  await d.roaming.tick();
  assert.equal(d.starts, 2);
  assert.equal(d.roaming.line, '');
  assert.deepEqual(d.lines, ['Waiting for another of your devices', '']);
});

test('a relay that names no account is Not fully synced, never a guess', async () => {
  const d = device(server());
  await d.roaming.connected({ ...where, account: null });
  assert.equal(d.starts, 0);
  assert.equal(d.roaming.line, 'Not fully synced');
});

test('switching it on where the relay names no account says Not fully synced (#8195 review)', async () => {
  const d = device(server(), { on: false });
  await d.roaming.connected({ ...where, account: null });
  assert.equal(d.roaming.line, '');
  await d.roaming.setEnabled(true);
  assert.equal(d.starts, 0);
  assert.equal(d.roaming.line, 'Not fully synced');
});

test('turning it off in one window turns it off in another, which stops and forgets too (#8195 review)', async () => {
  const relay = server(), storage = new MemoryStorage();
  const one = device(relay, { storage }), two = device(relay, { storage });
  await one.roaming.connected(where);
  await two.roaming.connected(where);
  await one.roaming.setEnabled(false);
  // A browser tells only the other windows that a shared setting changed.
  const changed = (value) => Object.assign(new Event('storage'), { key: `agent-bridge.order-roam:${JSON.stringify('alice')}`, newValue: value });
  two.events.dispatchEvent(changed('off'));
  await settle();
  assert.equal(two.roaming.enabled, false);
  assert.deepEqual(two.enabled, [false], 'its Settings switch follows');
  assert.equal(two.stops.length, 1, 'it fences its own work and forgets the key as well');
  const version = relay.version;
  two.order.place(key('c'), key('a'));
  two.timers.flush();
  await settle();
  assert.equal(relay.version, version, 'it pushes nothing more');
  two.events.dispatchEvent(changed('on'));
  await settle();
  assert.equal(two.roaming.enabled, true);
  assert.deepEqual(two.enabled, [false, true]);
  assert.equal(two.starts, 2, 'switched back on elsewhere, it starts again');
});

test('turning it off or signing out forgets this account\'s key and floors, and stops pushing', async () => {
  const relay = server();
  const d = device(relay);
  await d.roaming.connected(where);
  await d.roaming.setEnabled(false);
  assert.equal(d.stops.length, 1);
  d.order.place(key('c'), key('a'));
  assert.equal(d.timers.queue.size, 0);
  await d.roaming.setEnabled(true);
  assert.equal(d.starts, 2, 'switched back on while connected, it starts again');
  await d.roaming.signedOut();
  assert.equal(d.stops.length, 2);
  const kv = new Map();
  const stores = roamStores({ get: (k) => kv.get(k), put: (k, v) => kv.set(k, v), delete: (k) => kv.delete(k) }, '12345');
  stores.kept.put(1);
  assert.deepEqual([...kv.keys()], ['order-roam.keyring.12345']);
});

test('each account has its own order and switch: another signing in here uploads none of the first', async () => {
  const relay = server();
  const storage = new MemoryStorage();
  new SessionOrder({ storage }).createGroup('Legacy');
  const a = device(server(), { storage, account: 'alice' });
  assert.deepEqual(a.order.groups.map((g) => g.name), ['Legacy'], 'the first account adopts the order kept before accounts');
  assert.equal(storage.getItem('agent-bridge.app.order'), null, 'once: no other account can adopt it');
  await a.roaming.connected(where);
  const secret = a.order.createGroup('Private');
  a.order.setGroup(key('b'), secret);
  await a.roaming.signedOut();
  a.timers.flush();
  await settle();
  const uploaded = relay.version;

  const b = device(relay, { storage, account: 'bob', on: false });
  assert.deepEqual(b.order.groups, [], 'neither the first account\'s groups nor the order kept before accounts');
  assert.equal(b.order.groupFor(key('b')), null);
  assert.equal(b.roaming.enabled, false, 'the first account\'s switch is its own');
  await b.roaming.connected(where);
  assert.equal(b.starts, 0);
  await b.roaming.setEnabled(true);
  b.order.createGroup('Mine');
  b.timers.flush();
  await settle();
  assert.ok(relay.version > uploaded);
  const text = new TextDecoder().decode(relay.body);
  assert.match(text, /Mine/);
  assert.doesNotMatch(text, /Private|Legacy/);

  const again = device(server(), { storage, account: 'alice', on: false });
  assert.equal(again.roaming.enabled, true, 'its own switch, still on');
  assert.deepEqual(again.order.groups.map((g) => g.name).sort(), ['Legacy', 'Private']);
  assert.equal(again.order.groupFor(key('b')), secret);
});

// #8195 review: a sign-in to another account without a reload has its own switch, and the old roaming must not drive it.
test('a window signed out of one account ignores that account\'s switch changing elsewhere (#8195 review)', async () => {
  const d = device(server());
  await d.roaming.connected(where);
  await d.roaming.signedOut();
  d.events.dispatchEvent(Object.assign(new Event('storage'), { key: `agent-bridge.order-roam:${JSON.stringify('alice')}`, newValue: 'off' }));
  await settle();
  assert.deepEqual(d.enabled, [], 'the Settings switch, now another account\'s, is left as it is');
  assert.equal(d.stops.length, 1, 'only the sign-out forgot anything');
});

// #8195 review: main.js awaits signedOut() before it stops the connection, so a reconnect can land meanwhile.
test('a connection that comes back after sign-out neither remembers the account nor roams again (#8195 review)', async () => {
  const storage = new MemoryStorage();
  const d = device(server(), { storage });
  await d.roaming.connected(where);
  await d.roaming.signedOut();
  const seen = [...storage.map.keys()].filter((k) => k.includes('order-roam-relay'));
  await d.roaming.connected(where);
  await d.roaming.tick();
  assert.equal(d.starts, 1, 'only the start before sign-out');
  assert.deepEqual([...storage.map.keys()].filter((k) => k.includes('order-roam-relay')), seen, 'the relay association stays deleted');
});

// #8195 review: an order kept before roaming is only in the pinned and order lists, with no row
// registers. main stores it with group registers already, so their presence says nothing.
test('pins and an order kept from before roaming are sent, and lose to any edit another device made (#8195 review)', async () => {
  const relay = server();
  const first = device(relay, { storage: new MemoryStorage() });
  first.order.setPinned(key('a'), true);
  await first.roaming.connected(where);
  const storage = new MemoryStorage();
  const kept = { pinned: [key('c')], order: [key('b'), key('a')], groupRecords: { rows: {}, membership: {}, groups: {} } };
  storage.setItem('account:"alice":agent-bridge.app.order', JSON.stringify(kept));
  const d = device(relay, { storage });
  await d.roaming.connected(where);
  const text = new TextDecoder().decode(relay.body);
  for (const id of ['a', 'b', 'c']) { assert.match(text, new RegExp(`\\\\n${id}"`), `row ${id} roams`); }
  assert.deepEqual([...d.order.pinnedKeys].sort(), [key('a'), key('c')], 'the other device\'s pin of a beats the kept order');
  const other = device(relay, { storage: new MemoryStorage() });
  await other.roaming.connected(where);
  assert.deepEqual([...other.order.pinnedKeys].sort(), [key('a'), key('c')], 'another device draws the kept pin too');
});

// #8195 review: two windows signing in to two accounts can both read the order kept before accounts.
test('two windows adopting the order kept before accounts at once: only the first to claim it keeps or roams it (#8195 review)', async () => {
  const storage = new MemoryStorage();
  new SessionOrder({ storage }).createGroup('Legacy');
  const bare = storage.getItem('agent-bridge.app.order');
  // Bob's window read it before Alice's removed it.
  const late = Object.assign(Object.create(storage), { getItem: (k) => (k === 'agent-bridge.app.order' ? bare : storage.getItem(k)) });
  const a = device(server(), { storage, account: 'alice' });
  const relay = server();
  const b = device(relay, { storage: late, account: 'bob' });
  await b.roaming.connected(where);
  assert.deepEqual([await a.order.adoption, await b.order.adoption], [true, false]);
  assert.deepEqual(a.order.groups.map((g) => g.name), ['Legacy']);
  assert.deepEqual(b.order.groups, [], 'the second window gives it up');
  b.order.createGroup('Mine');
  b.timers.flush();
  await settle();
  assert.doesNotMatch(new TextDecoder().decode(relay.body), /Legacy/);
  assert.deepEqual(new SessionOrder({ storage, account: 'alice' }).groups.map((g) => g.name), ['Legacy'], 'the winner keeps it after a reload');
});

// #8195 review: a claim that could not be written leaves whose order it is unknown, so it never roams.
test('an order adopted from before accounts whose claim could not be kept roams nothing (#8195 review)', async () => {
  const storage = new MemoryStorage();
  new SessionOrder({ storage }).createGroup('Legacy');
  const full = Object.assign(Object.create(storage), { setItem: (k, v) => { if (k.endsWith('.claimed')) { throw new Error('quota'); } storage.setItem(k, v); } });
  const relay = server();
  const d = device(relay, { storage: full, account: 'bob' });
  await d.roaming.connected(where);
  assert.equal(await d.order.adoption, false);
  assert.notEqual(d.roaming.state, 'synced');
  assert.doesNotMatch(new TextDecoder().decode(relay.body ?? new Uint8Array()), /Legacy/);
});

test('two windows of one account adopting the order kept before accounts at once both keep it (#8195 review)', async () => {
  const storage = new MemoryStorage();
  new SessionOrder({ storage }).createGroup('Legacy');
  const bare = storage.getItem('agent-bridge.app.order');
  const own = 'account:"alice":agent-bridge.app.order';
  const late = Object.assign(Object.create(storage), { getItem: (k) => (k === own ? null : k === 'agent-bridge.app.order' ? bare : storage.getItem(k)) });
  const one = new SessionOrder({ storage, account: 'alice' }), two = new SessionOrder({ storage: late, account: 'alice' });
  assert.deepEqual([await one.adoption, await two.adoption], [true, true]);
  assert.deepEqual(two.groups.map((g) => g.name), ['Legacy']);
  assert.deepEqual(new SessionOrder({ storage, account: 'alice' }).groups.map((g) => g.name), ['Legacy'], 'nothing wrote it away');
});

test('an order kept under no account never roams', async () => {
  const d = device(server(), { account: null });
  await d.roaming.setEnabled(true);
  await d.roaming.connected(where);
  assert.equal(d.roaming.enabled, false);
  assert.equal(d.starts, 0);
});

test('a ready device\'s periodic pull also serves keywraps to devices that asked since', async () => {
  const d = device(server());
  await d.roaming.connected(where);
  await d.roaming.tick();
  assert.equal(d.serves, 1);
});

test('turned off during its first manifest read, a start publishes nothing and keeps no key', async () => {
  const kv = new Map();
  let answer;
  const puts = [];
  const records = {
    get: (kind) => (kind === 'manifest' ? new Promise((r) => { answer = r; }) : { error: 'not-found' }),
    put: async (...args) => { puts.push(args); return { version: 1 }; },
  };
  const storage = new MemoryStorage();
  storage.setItem('agent-bridge.order-roam:"alice"', 'on');
  const roaming = new OrderRoaming({
    order: new SessionOrder({ storage: new MemoryStorage(), account: 'alice' }), storage, timers: timers(),
    kv: { get: async (k) => kv.get(k), put: async (k, v) => { kv.set(k, v); }, delete: async (k) => { kv.delete(k); } },
  });
  const started = roaming.connected({ records, identity: { deviceId: 'ab'.repeat(16) }, account: '12345' });
  for (let i = 0; !answer; i++) { assert.ok(i < 50, 'the start never reached its manifest read'); await settle(); }
  await roaming.setEnabled(false);
  answer({ error: 'not-found' });
  await started;
  await settle();
  assert.deepEqual(puts, []);
  assert.deepEqual([...kv.keys()], ['order-roam.floors.12345'], 'no key is kept');
  assert.deepEqual(Object.keys(kv.get('order-roam.floors.12345')).filter((k) => k !== 'last'), ['stop'], 'only the stop mark and ownership fence stay');
});
// #8195 review (r5021618507): a first create's manifest may commit once sent, so turning it off
// while that PUT awaits its reply still lets the create keep its key and publish its own wrap
// before the stop forgets the key; switched on again, it reads the key back through that wrap.
test('turned off during its first manifest write, a start still wraps the key to this device', async () => {
  const rows = new Map();
  let reached, open;
  const arrived = new Promise((r) => { reached = r; }), held = new Promise((r) => { open = r; });
  const records = {
    async get(kind, id) {
      const r = rows.get(`${kind}/${id}`);
      return r ? { error: null, version: r.version, body: r.body.slice() } : { error: 'not-found', version: 0, body: null };
    },
    async put(kind, id, expected, body) {
      if (kind === 'manifest' && expected === 0) { reached(); await held; }
      const version = rows.get(`${kind}/${id}`)?.version ?? 0;
      if (version !== expected) { return { error: 'conflict', version, body: null }; }
      rows.set(`${kind}/${id}`, { version: version + 1, body: body.slice() });
      return { error: null, version: version + 1, body: null };
    },
  };
  const kp = await crypto.subtle.generateKey({ name: 'ECDH', namedCurve: 'P-256' }, false, ['deriveBits']);
  const pub = new Uint8Array(await crypto.subtle.exportKey('raw', kp.publicKey));
  const deviceId = [...new Uint8Array(await crypto.subtle.digest('SHA-256', pub)).subarray(0, 16)].map((b) => b.toString(16).padStart(2, '0')).join('');
  const kv = new Map();
  const storage = new MemoryStorage();
  storage.setItem('agent-bridge.order-roam:"alice"', 'on');
  const roaming = new OrderRoaming({
    order: new SessionOrder({ storage: new MemoryStorage(), account: 'alice' }), storage, timers: timers(),
    kv: { get: async (k) => kv.get(k), put: async (k, v) => { kv.set(k, v); }, delete: async (k) => { kv.delete(k); } },
  });
  const started = roaming.connected({ records, identity: { deviceId, key: { privateKey: kp.privateKey, public: pub } }, account: '12345' });
  await arrived;
  const off = roaming.setEnabled(false);
  open();
  await Promise.all([started, off]);
  assert.ok(rows.has(`keywrap/${deviceId}`), 'its own wrap is published');
  assert.equal(kv.get('order-roam.keyring.12345'), undefined, 'the stop still forgets the key');
  await roaming.setEnabled(true);
  assert.equal(roaming.state, 'synced', 'switched on again, it reads the key through its own wrap');
});

// #8195 review: the relay's account for this local one outlives a reload, so offline it is still forgotten.
test('after a reload while disconnected, turning it off or signing out forgets the relay account\'s key and floors', async () => {
  const storage = new MemoryStorage();
  const d = device(server(), { storage });
  await d.roaming.connected(where);
  d.roaming.disconnected();
  const off = device(server(), { storage });
  await off.roaming.setEnabled(false);
  assert.deepEqual(off.stops.map((s) => s.account), ['12345']);
  const out = device(server(), { storage, on: false });
  await out.roaming.signedOut();
  assert.deepEqual(out.stops.map((s) => s.account), ['12345']);
  const after = device(server(), { storage, on: false });
  await after.roaming.signedOut();
  assert.deepEqual(after.stops, [], 'signed out, the association goes too');
});

// #8195 review: a roamed order waiting for a quiet list still draws after a reconnect or a reload.
for (const how of ['reconnect', 'reload']) {
  test(`a staged roamed order is drawn once quiet after a ${how}`, async () => {
    const relay = server(), storage = new MemoryStorage();
    const one = device(relay);
    let two = device(relay, { storage });
    await one.roaming.connected(where);
    await two.roaming.connected(where);
    one.order.place(key('c'), key('a'));
    one.timers.flush();
    await settle();
    two.quiet = false;
    await two.roaming.tick();
    assert.deepEqual(two.view(), ['a', 'b', 'c']);
    two.roaming.disconnected();
    if (how === 'reload') { two = device(relay, { storage }); }
    two.quiet = false;
    await two.roaming.connected(where);
    two.quiet = true;
    assert.equal(two.roaming.release(), true);
    assert.deepEqual(two.view(), ['c', 'a', 'b']);
  });
}
