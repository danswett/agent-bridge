// Role continuity in the sessions list (#4977 R9, role-ids.md): a successor holding its
// predecessor's role takes its place, pin and group.
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { SessionOrder, orderKey } from '../../js/session-order.js';
import { holdersFrom, roleKey } from '../../js/role-seats.js';

class MemoryStorage {
  map = new Map();
  getItem(k) { return this.map.has(k) ? this.map.get(k) : null; }
  setItem(k, v) { this.map.set(k, String(v)); }
}

const ROLE = '0f1e2d3c-4b5a-4978-8a1b-2c3d4e5f6071';
const PRED = '11111111-1111-4111-8111-111111111111';
const SUCC = '22222222-2222-4222-8222-222222222222';
const at = (n) => `2026-12-16T12:00:${String(n).padStart(2, '0')}.000Z`;
const entry = (id, n, hostId = 'h1') => ({ hostId, session: { id, title: id, updatedAt: at(n) } });
const ids = (r) => ({ pinned: r.pinned.map((e) => e.session.id), sessions: r.sessions.map((e) => e.session.id) });
const seat = (holder, roleId = ROLE) => ({ roleId, roleClass: 'builder', state: 'open', holderEpoch: 1, binding: { state: 'active', holderSessionId: holder, activationId: 'x', expiresAt: at(59) } });

test('holdersFrom keeps only active, well-formed seats, and none for a session said to hold two roles', () => {
  const other = '33333333-3333-4333-8333-333333333333';
  const held = holdersFrom([
    seat(PRED.toUpperCase()),
    { roleId: other, binding: { state: 'noHolder' } },
    { roleId: 'not-a-uuid', binding: { state: 'active', holderSessionId: SUCC } },
    seat(SUCC, '44444444-4444-4444-8444-444444444444'),
    seat(SUCC, '55555555-5555-4555-8555-555555555555'),
    null,
  ]);
  assert.deepEqual([...held], [[PRED, ROLE]]);
  assert.deepEqual([...holdersFrom(undefined)], []);
});

test('a successor holding the same role takes its predecessor\'s place, pin and group', () => {
  const o = new SessionOrder({ storage: new MemoryStorage() });
  const a = entry('a', 3);
  const b = entry('b', 2);
  o.arrange([a, entry(PRED, 1), b]);
  assert.deepEqual(ids(o.arrange([a, entry(PRED, 1), b])).sessions, ['a', 'b', PRED]);
  o.place(orderKey('h1', PRED), orderKey('h1', 'b'));
  const g = o.createGroup('Builders');
  o.setGroup(orderKey('h1', PRED), g);
  o.setPinned(orderKey('h1', PRED), true);
  o.setHolders(holdersFrom([seat(PRED)]));
  const pins = [];
  o.onPinsChange((k) => pins.push(k));
  assert.deepEqual(ids(o.arrange([a, entry(PRED, 1), b])).pinned, [PRED]);

  // The predecessor ends; its successor, on another machine, holds the role now.
  o.observe({ type: 'remove', hostId: 'h1', session: { id: PRED } });
  o.setHolders(holdersFrom([seat(SUCC)]));
  const r = o.arrange([a, entry(SUCC, 9, 'h2'), b]);
  assert.deepEqual(ids(r).pinned, [SUCC]);
  assert.equal(o.isPinned(orderKey('h2', SUCC)), true);
  assert.equal(o.groupFor(orderKey('h2', SUCC)), g);
  assert.deepEqual(o.pinnedKeys, [orderKey('h2', SUCC)]);
  assert.deepEqual(pins.at(-1), [orderKey('h2', SUCC)]);
});

test('the place a role keeps is the one moved to while it was held', () => {
  const o = new SessionOrder({ storage: new MemoryStorage() });
  o.setHolders(holdersFrom([seat(PRED)]));
  const list = [entry('a', 3), entry(PRED, 2), entry('b', 1)];
  o.arrange(list);
  o.move(orderKey('h1', PRED), 1);
  assert.deepEqual(ids(o.arrange(list)).sessions, ['a', 'b', PRED]);
  o.setHolders(holdersFrom([seat(SUCC)]));
  assert.deepEqual(ids(o.arrange([entry('a', 3), entry('b', 1), entry(SUCC, 9)])).sessions, ['a', 'b', SUCC]);
});

test('a role that already has a row keeps it; the holder\'s own row and group go', () => {
  const storage = new MemoryStorage();
  const o = new SessionOrder({ storage });
  o.setHolders(holdersFrom([seat(PRED)]));
  o.arrange([entry('a', 3), entry(PRED, 1)]);
  o.setHolders(new Map());
  const list = [entry('a', 3), entry(SUCC, 9)];
  assert.deepEqual(ids(o.arrange(list)).sessions, [SUCC, 'a']);
  const g = o.createGroup('Elsewhere');
  o.setGroup(orderKey('h1', SUCC), g);
  o.setHolders(holdersFrom([seat(SUCC)]));
  assert.deepEqual(ids(o.arrange(list)).sessions, ['a', SUCC]);
  assert.equal(o.groupFor(orderKey('h1', SUCC)), null);
  const kept = JSON.parse(storage.getItem('agent-bridge.app.order'));
  assert.deepEqual(kept.order, ['a', roleKey(ROLE)].map((k) => (k.includes('\n') ? k : orderKey('h1', k))));
});

test('a group a role\'s row joins by Alt+Down or a drag is the role\'s, so its successor keeps it', () => {
  for (const how of ['alt', 'drag']) {
    const o = new SessionOrder({ storage: new MemoryStorage() });
    const g = o.createGroup('Builders');
    o.setHolders(holdersFrom([seat(PRED)]));
    const list = [entry('a', 3), entry(PRED, 2), entry('b', 1)];
    o.arrange(list);
    o.setGroup(orderKey('h1', 'a'), g);
    o.arrange(list);
    if (how === 'alt') {
      assert.equal(o.moveAcrossGroups(orderKey('h1', PRED), -1), true);
    } else {
      assert.equal(o.place(orderKey('h1', PRED), orderKey('h1', 'a'), true), true);
    }
    assert.equal(o.groupFor(orderKey('h1', PRED)), g, how);
    o.setHolders(holdersFrom([seat(SUCC)]));
    o.arrange([entry('a', 3), entry('b', 1), entry(SUCC, 9, 'h2')]);
    assert.equal(o.groupFor(orderKey('h2', SUCC)), g, how);
  }
});

test('a role\'s pin is told to no machine while nobody holding it is shown', () => {
  const o = new SessionOrder({ storage: new MemoryStorage() });
  o.setHolders(holdersFrom([seat(PRED)]));
  o.arrange([entry(PRED, 1)]);
  o.setPinned(orderKey('h1', PRED), true);
  assert.deepEqual(o.pinnedKeys, [orderKey('h1', PRED)]);
  o.arrange([]);
  assert.deepEqual(o.pinnedKeys, []);
});
