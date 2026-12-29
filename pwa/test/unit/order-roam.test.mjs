// Your order roams (#759 S6a): moves and pins are row registers, and a synced record draws only
// on releaseBatch.
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { arrangeRows, keyBetween, spread } from '../../js/order-rows.js';
import { SessionOrder, orderKey } from '../../js/session-order.js';
import { holdersFrom } from '../../js/role-seats.js';
import { createOrderSync } from '../../js/order-sync.js';
import { LIMITS, parseOrder } from '../../js/order-record.js';

class MemoryStorage {
  map = new Map();
  getItem(k) { return this.map.has(k) ? this.map.get(k) : null; }
  setItem(k, v) { this.map.set(k, String(v)); }
}
const entry = (id, n) => ({ hostId: 'h1', session: { id, title: id, updatedAt: `2026-11-01T12:00:${String(n).padStart(2, '0')}.000Z` } });
const key = (id) => orderKey('h1', id);
const ids = (list) => list.map((e) => e.session.id);
const sealer = {
  async seal(text) {
    const bytes = new TextEncoder().encode(text);
    const body = new Uint8Array(LIMITS.overhead + bytes.length);
    body.set(bytes, LIMITS.overhead);
    return body;
  },
  async open(body) { return new TextDecoder().decode(body.subarray(LIMITS.overhead)); },
};
function relay() {
  return {
    version: 0, body: null,
    async get() { return { status: 'ok', version: this.version, body: this.body?.slice() ?? null }; },
    async put({ version, body }) {
      if (version !== this.version) { return { status: 'conflict' }; }
      this.body = body.slice(); this.version += 1;
      return { status: 'ok', version: this.version };
    },
  };
}
const list = [entry('a', 3), entry('b', 2), entry('c', 1)];
function device(server, storage = new MemoryStorage()) {
  const order = new SessionOrder({ storage, now: () => Date.UTC(2026, 11, 16) });
  order.arrange(list);
  const sync = createOrderSync({ transport: server, sealer, order: order.syncStore(), clock: { now: () => 0 } });
  const view = () => { const r = order.arrange(list); return { pinned: ids(r.pinned), sessions: ids(r.sessions) }; };
  return { order, sync, view, storage };
}

test('keyBetween is strictly between its bounds, at most 32 digits, or null', () => {
  const cases = [['', null], ['', 'a'], ['a', 'b'], ['a', 'a1'], ['az', 'b'], ['zz', null], ['a0', 'a01'], ['', '001'], ['a', 'a00'], ['', '00']];
  for (const [lo, hi] of cases) {
    const k = keyBetween(lo, hi);
    assert.ok(k > lo && (hi === null || k < hi) && /^[0-9a-z]{1,32}$/.test(k), `${lo}..${hi} gave ${k}`);
  }
  assert.equal(keyBetween('a', 'a'), null);
  assert.equal(keyBetween('b', 'a'), null);
  assert.equal(keyBetween('a', 'a0'), null, 'nothing sorts between a key and itself plus 0');
  const a31 = 'a'.repeat(31);
  assert.equal(keyBetween(a31, `${a31}1`), `${a31}0`, 'the 32nd digit can still split them');
  assert.equal(keyBetween('z'.repeat(32), null), null);
  let lo = '';
  for (let i = 0; i < 40; i += 1) { const k = keyBetween(lo, 'b'); if (k === null) { break; } assert.ok(k > lo); lo = k; }
  const s = spread(500);
  assert.ok(s.every((k, i) => i === 0 || k > s[i - 1]) && s.every((k) => k.length === 3));
});

test('arrangeRows reorders registered rows in their slots and leaves the others put', () => {
  const reg = (k, counter = 1) => ({ value: { key: k, pinned: false }, counter, deviceTag: 'a'.repeat(32) });
  const merge = { rows: { c: reg('1'), a: reg('2'), n: reg('3') }, membership: {}, groups: {} };
  assert.deepEqual(arrangeRows(merge, { pinned: [], order: ['a', 'x', 'c', 'y'] }),
    { pinned: [], order: ['c', 'x', 'a', 'y', 'n'] });
  merge.rows.x = { value: { key: '5', pinned: true }, counter: 2, deviceTag: 'b'.repeat(32) };
  assert.deepEqual(arrangeRows(merge, { pinned: ['p'], order: ['a', 'x', 'c', 'y'] }),
    { pinned: ['p', 'x'], order: ['c', 'a', 'y', 'n'] });
});

test('a move and a pin on one device draw on another only at releaseBatch', async () => {
  const server = relay();
  const one = device(server), two = device(server);
  one.order.place(key('c'), key('a'));
  one.order.setPinned(key('b'), true);
  assert.equal((await one.sync.push()).state, 'synced');
  assert.equal((await two.sync.pull()).state, 'synced');
  assert.deepEqual(two.view(), { pinned: [], sessions: ['a', 'b', 'c'] }, 'nothing moves before the batch');
  assert.equal(two.sync.releaseBatch(), true);
  assert.deepEqual(two.view(), { pinned: ['b'], sessions: ['c', 'a'] });
  assert.deepEqual(two.view(), one.view());
  assert.deepEqual(two.order.pinnedKeys, [key('b')]);
});

test('groups roam with the order, and a move made while a record is staged survives the batch', async () => {
  const server = relay();
  const one = device(server), two = device(server);
  const id = one.order.createGroup('Builds');
  one.order.setGroup(key('c'), id);
  await one.sync.push();
  await two.sync.pull();
  two.order.place(key('b'), key('a'));
  assert.equal(two.order.groups.length, 0, 'the staged group is not drawn yet');
  two.sync.releaseBatch();
  assert.deepEqual(two.order.groups, [{ id, name: 'Builds' }]);
  assert.equal(two.order.groupFor(key('c')), id);
  assert.deepEqual(two.view().sessions, ['b', 'a', 'c'], 'the move made against the drawn list wins its list');
  await two.sync.push();
  await one.sync.pull();
  one.sync.releaseBatch();
  assert.deepEqual(one.view(), two.view());
});

test('the stored record survives a reload, staged part included', async () => {
  const storage = new MemoryStorage();
  const server = relay();
  const one = device(server);
  one.order.place(key('c'), key('a'));
  await one.sync.push();
  const order = new SessionOrder({ storage, now: () => Date.UTC(2026, 11, 16) });
  order.arrange(list);
  const sync = createOrderSync({ transport: server, sealer, order: order.syncStore(), clock: { now: () => 0 } });
  await sync.pull();
  const again = new SessionOrder({ storage, now: () => Date.UTC(2026, 11, 16) });
  assert.equal(parseOrder(again.syncStore().read()).v, 1);
  assert.equal(again.syncStore().read(), order.syncStore().read());
  again.syncStore().applyBatch(again.syncStore().read());
  assert.deepEqual(ids(again.arrange(list).sessions), ['c', 'a', 'b']);
});

test('a record staged before a reload is drawn after it', async () => {
  const storage = new MemoryStorage();
  const server = relay();
  const one = device(server);
  one.order.place(key('c'), key('a'));
  await one.sync.push();
  const order = new SessionOrder({ storage, now: () => Date.UTC(2026, 11, 16) });
  order.arrange(list);
  await createOrderSync({ transport: server, sealer, order: order.syncStore(), clock: { now: () => 0 } }).pull();
  assert.deepEqual(ids(order.arrange(list).sessions), ['a', 'b', 'c'], 'staged, not drawn');
  const again = new SessionOrder({ storage, now: () => Date.UTC(2026, 11, 16) });
  const sync = createOrderSync({ transport: server, sealer, order: again.syncStore(), clock: { now: () => 0 } });
  assert.equal((await sync.pull()).state, 'synced');
  assert.deepEqual(ids(again.arrange(list).sessions), ['a', 'b', 'c'], 'still staged until the list is quiet');
  assert.equal(sync.releaseBatch(), true);
  assert.deepEqual(ids(again.arrange(list).sessions), ['c', 'a', 'b']);
});

test('deleting a group moves its rows on every device', async () => {
  const server = relay();
  const one = device(server), two = device(server);
  const id = one.order.createGroup('Builds');
  one.order.setGroup(key('c'), id);
  one.order.place(key('c'), key('b'), true, { join: false });
  await one.sync.push();
  await two.sync.pull();
  two.sync.releaseBatch();
  one.order.deleteGroup(id);
  assert.deepEqual(one.view().sessions, ['c', 'a', 'b']);
  await one.sync.push();
  await two.sync.pull();
  two.sync.releaseBatch();
  assert.deepEqual(two.view(), one.view());
});

test('a list with no room left between two keys is re-keyed in its drawn order', () => {
  const order = new SessionOrder({ storage: new MemoryStorage(), now: () => Date.UTC(2026, 11, 16) });
  order.arrange(list);
  for (let i = 0; i < 70; i += 1) { order.place(key(i % 2 ? 'b' : 'c'), key('a'), true); }
  const rec = parseOrder(order.syncStore().read());
  assert.ok(Object.values(rec.r).every((r) => r[2].length <= 32));
  const copy = new SessionOrder({ storage: new MemoryStorage() });
  copy.arrange(list);
  copy.syncStore().applyBatch(order.syncStore().read());
  assert.deepEqual(ids(copy.arrange(list).sessions), ids(order.arrange(list).sessions));
});

// #8194 review: an empty or omitted host still makes an order key, and its moves roam.
test('a move of a session with an empty or omitted host roams', () => {
  const bare = [
    { hostId: '', session: { id: 'a', title: 'a', updatedAt: '2026-11-01T12:00:03.000Z' } },
    { hostId: null, session: { id: 'b', title: 'b', updatedAt: '2026-11-01T12:00:02.000Z' } },
    entry('c', 1),
  ];
  const order = new SessionOrder({ storage: new MemoryStorage(), now: () => Date.UTC(2026, 11, 16) });
  order.arrange(bare);
  order.place(orderKey('', 'a'), key('c'), true);
  const rec = parseOrder(order.syncStore().read());
  assert.equal(Object.keys(rec.r).length, 3, 'every row has a register, the host-less ones too');
  const copy = new SessionOrder({ storage: new MemoryStorage() });
  copy.arrange(bare);
  copy.syncStore().applyBatch(order.syncStore().read());
  assert.deepEqual(ids(copy.arrange(bare).sessions), ['b', 'c', 'a']);
});

// #8194 review: a store that could not keep a pin publishes nothing it may not have kept.
test('read refuses once the store could not save', () => {
  const storage = new MemoryStorage();
  const order = new SessionOrder({ storage, now: () => Date.UTC(2026, 11, 16) });
  order.arrange(list);
  storage.setItem = () => { throw new Error('quota'); };
  order.setPinned(key('b'), true);
  assert.throws(() => order.syncStore().read(), { code: 'unavailable' });
});

// #8194 review: a record that leaves out registered rows past the limit is not a complete one, so the sync is not synced.
test('a device with more registered rows than a record holds is not reported synced', async () => {
  const many = Array.from({ length: LIMITS.rows + 1 }, (_, i) => entry(`s${i}`, i % 60));
  const order = new SessionOrder({ storage: new MemoryStorage(), now: () => Date.UTC(2026, 11, 16) });
  order.arrange(many);
  order.place(key('s1'), key('s0'));
  const sync = createOrderSync({ transport: relay(), sealer, order: order.syncStore(), clock: { now: () => 0 } });
  assert.notEqual((await sync.push()).state, 'synced');
});

// #8194 review: a pin this device saw end stays out of its lists when an unrelated batch draws, register kept.
test('an ended pinned row is not drawn back by a later batch', async () => {
  const server = relay();
  const one = device(server), two = device(server);
  one.order.setPinned(key('b'), true);
  await one.sync.push();
  const told = [];
  one.order.onPinsChange((keys) => told.push(keys));
  one.order.observe({ type: 'remove', hostId: 'h1', session: list[1].session });
  assert.deepEqual(one.order.pinnedKeys, []);
  await two.sync.pull(); two.sync.releaseBatch();
  two.order.place(key('c'), key('a'));
  await two.sync.push();
  await one.sync.pull(); one.sync.releaseBatch();
  assert.deepEqual(one.order.pinnedKeys, []);
  assert.deepEqual(told, [[]]);
  await one.sync.push(); await two.sync.pull(); two.sync.releaseBatch();
  assert.deepEqual(two.order.pinnedKeys, [key('b')], 'the shared register is kept');
});

// #8194 review: a session that comes back and is pinned again is the person's pin, not an ended row.
test('a row pinned again after it ended and came back survives a batch', () => {
  const { order } = device(relay());
  order.setPinned(key('b'), true);
  order.observe({ type: 'remove', hostId: 'h1', session: list[1].session });
  order.arrange(list);
  order.setPinned(key('b'), true);
  const store = order.syncStore();
  store.applyBatch(store.read());
  assert.deepEqual(order.pinnedKeys, [key('b')]);
});

// #8194 review: a batch that could not be kept is not drawn, so the list never shows what a reload would lose.
test('a batch whose save fails is refused and leaves the drawn order as it was', async () => {
  const server = relay();
  const one = device(server), two = device(server);
  one.order.setPinned(key('b'), true);
  one.order.place(key('c'), key('a'));
  await one.sync.push();
  await two.sync.pull();
  const told = [];
  two.order.onPinsChange((keys) => told.push(keys));
  two.storage.setItem = () => { throw new Error('quota'); };
  assert.throws(() => two.sync.releaseBatch(), { code: 'unavailable' });
  assert.deepEqual(two.order.pinnedKeys, []);
  assert.deepEqual(told, [], 'no pin was announced for a batch that was not kept');
  assert.deepEqual(ids(two.order.arrange(list).sessions), ['a', 'b', 'c']);
});

// #8194 review: a shared register outlives any count of later endings, so its suppression does too, across a reload.
test('an ended pinned row stays out after many more rows end and the page reloads', async () => {
  const server = relay();
  const one = device(server), two = device(server);
  one.order.setPinned(key('b'), true);
  await one.sync.push();
  one.order.observe({ type: 'remove', hostId: 'h1', session: list[1].session });
  for (let i = 0; i < 300; i += 1) { one.order.observe({ type: 'remove', hostId: 'h1', session: { id: `gone${i}`, title: 'x' } }); }
  await two.sync.pull(); two.sync.releaseBatch();
  two.order.place(key('c'), key('a'));
  await two.sync.push();
  await one.sync.pull(); one.sync.releaseBatch();
  assert.deepEqual(one.order.pinnedKeys, []);
  const again = new SessionOrder({ storage: one.storage, now: () => Date.UTC(2026, 11, 16) });
  const store = again.syncStore();
  store.applyBatch(store.read());
  assert.deepEqual(again.pinnedKeys, []);
});

// #8194 review: a drag beside an ungrouped row leaves a group that is only staged, as well as one drawn.
test('a row dragged beside an ungrouped one while its group move is staged stays ungrouped after the batch', async () => {
  const server = relay();
  const one = device(server), two = device(server);
  const id = one.order.createGroup('Builds');
  one.order.setGroup(key('c'), id);
  await one.sync.push();
  await two.sync.pull();
  two.order.place(key('c'), key('a'));
  two.sync.releaseBatch();
  assert.equal(two.order.groupFor(key('c')), null);
  await two.sync.push(); await one.sync.pull(); one.sync.releaseBatch();
  assert.equal(one.order.groupFor(key('c')), null, 'the leave roams too');
});

// #8194 review: a membership another device just wrote is kept for its own 30 days, not the old one's.
test('a group move received from another device is not dropped for the retention of the membership it replaced', async () => {
  const server = relay();
  let now = Date.UTC(2026, 11, 16);
  const one = device(server);
  const order = new SessionOrder({ storage: new MemoryStorage(), now: () => now });
  order.arrange(list);
  const sync = createOrderSync({ transport: server, sealer, order: order.syncStore(), clock: { now: () => 0 } });
  const builds = one.order.createGroup('Builds'), tests = one.order.createGroup('Tests');
  one.order.setGroup(key('c'), builds);
  await one.sync.push(); await sync.pull(); sync.releaseBatch();
  order.arrange(list);
  assert.equal(order.groupFor(key('c')), builds);
  now += 31 * 86400000;
  one.order.setGroup(key('c'), tests);
  await one.sync.push(); await sync.pull(); sync.releaseBatch();
  order.arrange(list);
  assert.equal(order.groupFor(key('c')), tests);
});
// #9562 review: deleting a group lifts its members, and the lift is a placement a batch keeps.
test('the members a deleted group lifts to the top stay there after a batch', () => {
  const { order, view } = device(relay());
  const id = order.createGroup('Builds');
  order.setGroup(key('c'), id);
  order.place(key('a'), key('c'), false, { join: false });
  order.place(key('b'), key('c'), false, { join: false });
  assert.equal(order.groupFor(key('c')), id);
  order.deleteGroup(id);
  assert.deepEqual(view().sessions, ['c', 'a', 'b']);
  const store = order.syncStore();
  store.applyBatch(store.read());
  assert.deepEqual(view().sessions, ['c', 'a', 'b']);
});

// #9562 review: a row this device never registered still ended here, so another device's pin for it stays out.
test('a row with no register that a machine\'s full list ends is not drawn back pinned by a batch', () => {
  const one = device(relay()), two = device(relay());
  two.order.setPinned(key('b'), true);
  one.order.synced('h1', new Set(['a', 'c']));
  const store = one.order.syncStore();
  store.write(two.order.syncStore().read());
  store.applyBatch(store.read());
  assert.deepEqual(one.order.pinnedKeys, []);
});

// #9562 review: a record staged before a reload is still owed its batch.
test('a batch staged before a reload is released after an unchanged pull', async () => {
  const server = relay();
  const one = device(server);
  one.order.place(key('c'), key('a'));
  await one.sync.push();
  const storage = new MemoryStorage();
  const two = device(server, storage);
  await two.sync.pull();
  const again = new SessionOrder({ storage, now: () => Date.UTC(2026, 11, 16) });
  const sync = createOrderSync({ transport: server, sealer, order: again.syncStore(), clock: { now: () => 0 } });
  assert.equal((await sync.pull()).state, 'synced');
  assert.equal(sync.releaseBatch(), true);
  assert.deepEqual(ids(again.arrange(list).sessions), ['c', 'a', 'b']);
});

// #9562 review: a pin a role adopts is the role's register, so another device shows it on the successor.
test('a pin made before its seat was found roams as the role\'s, not the predecessor\'s', () => {
  const ACCT = '1234567', ROLE = '0f1e2d3c-4b5a-4978-8a1b-2c3d4e5f6071';
  const PRED = '11111111-1111-4111-8111-111111111111', SUCC = '22222222-2222-4222-8222-222222222222';
  const seat = (holder) => ({ roleId: ROLE, roleClass: 'builder', state: 'open', holderEpoch: 1, binding: { state: 'active', holderSessionId: holder, activationId: 'x', expiresAt: '2026-12-16T12:00:59.000Z' } });
  const pred = { hostId: 'h1', session: { id: PRED, title: 'p', updatedAt: '2026-11-01T12:00:04.000Z' } };
  const succ = { hostId: 'h2', session: { id: SUCC, title: 's', updatedAt: '2026-11-01T12:00:05.000Z' } };
  const one = device(relay()), two = device(relay());
  one.order.arrange([...list, pred]);
  one.order.setPinned(orderKey('h1', PRED), true);
  one.order.setHolders(holdersFrom([seat(PRED)], ACCT));
  one.order.arrange([...list, pred]);
  assert.deepEqual(one.order.pinnedKeys, [orderKey('h1', PRED)]);
  two.order.setHolders(holdersFrom([seat(SUCC)], ACCT));
  two.order.arrange([...list, succ]);
  const store = two.order.syncStore();
  store.write(one.order.syncStore().read());
  store.applyBatch(store.read());
  two.order.arrange([...list, succ]);
  assert.deepEqual(two.order.pinnedKeys, [orderKey('h2', SUCC)]);
});

// #9562 review: a render between pull and batch never expires a membership newer than the one it lists.
test('a group move staged from another device survives a render before its batch', async () => {
  const server = relay();
  let now = Date.UTC(2026, 11, 16);
  const one = device(server);
  const order = new SessionOrder({ storage: new MemoryStorage(), now: () => now });
  order.arrange(list);
  const sync = createOrderSync({ transport: server, sealer, order: order.syncStore(), clock: { now: () => 0 } });
  const builds = one.order.createGroup('Builds'), tests = one.order.createGroup('Tests');
  one.order.setGroup(key('c'), builds);
  await one.sync.push(); await sync.pull(); sync.releaseBatch();
  order.arrange(list);
  now += 31 * 86400000;
  one.order.setGroup(key('c'), tests);
  await one.sync.push(); await sync.pull();
  order.arrange(list);
  sync.releaseBatch();
  assert.equal(order.groupFor(key('c')), tests);
});

// #9562 review: a move keys only its own list, so a staged pin from another device survives it.
test('a move made while another device\'s pin is staged does not unpin that row', () => {
  const one = device(relay()), two = device(relay());
  one.order.setPinned(key('a'), true);
  const store = two.order.syncStore();
  store.write(one.order.syncStore().read());
  two.order.place(key('c'), key('b'));
  store.applyBatch(store.read());
  assert.deepEqual(two.view(), { pinned: ['a'], sessions: ['c', 'b'] });
});

// #9562 review: a record refuses control characters in a group name, so one must never be kept or exported.
test('a group name with a control character is refused, and one already kept does not stop the order roaming', () => {
  const { order, storage } = device(relay());
  assert.throws(() => order.createGroup('Builds\tTests'), { name: 'GroupNameError', code: 'characters' });
  const id = order.createGroup('Builds');
  assert.throws(() => order.renameGroup(id, 'Bu\u0007ilds'), { name: 'GroupNameError', code: 'characters' });
  for (const [k, v] of storage.map) { storage.map.set(k, v.replace('"Builds"', '"Builds\\tTests"')); }
  const again = new SessionOrder({ storage, now: () => Date.UTC(2026, 11, 16) });
  again.arrange(list);
  assert.equal(again.groups[0].name, 'Builds\tTests', 'the old name is still kept here');
  again.setPinned(key('b'), true);
  const text = again.syncStore().read();
  assert.equal(Object.values(parseOrder(text).r).some((r) => r[3] === 1), true, 'the pin still roams');
});

// #9562 review: two copies of one device can write one counter; the merge's winner is new here even so.
test('a membership that wins a same-counter tie is kept and listed from when it was drawn', () => {
  let now = Date.UTC(2026, 11, 16);
  const one = device(relay());
  const [g1, g2] = [one.order.createGroup('Builds'), one.order.createGroup('Tests')].sort();
  const copy = new SessionOrder({ storage: Object.assign(new MemoryStorage(), { map: new Map(one.storage.map) }), now: () => now });
  one.order.setGroup(key('c'), g1);
  copy.setGroup(key('c'), g2);
  const order = new SessionOrder({ storage: new MemoryStorage(), now: () => now });
  order.arrange(list);
  const store = order.syncStore();
  store.write(one.order.syncStore().read()); store.applyBatch(store.read());
  order.arrange(list);
  now += 31 * 86400000;
  store.write(copy.syncStore().read());
  order.arrange(list);
  store.applyBatch(store.read());
  order.arrange(list);
  assert.equal(order.groupFor(key('c')), g2);
});
