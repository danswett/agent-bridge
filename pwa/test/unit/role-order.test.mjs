// Role continuity in the sessions list (#4977 R9, role-ids.md): a successor holding its
// predecessor's role takes its place, pin and group.
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { SessionOrder, orderKey } from '../../js/session-order.js';
import { holdersFrom, roleKey, SeatReader } from '../../js/role-seats.js';

class MemoryStorage {
  map = new Map();
  getItem(k) { return this.map.has(k) ? this.map.get(k) : null; }
  setItem(k, v) { this.map.set(k, String(v)); }
}

const ACCT = '1234567';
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
  ], ACCT);
  assert.deepEqual([...held], [[PRED, `${ACCT}/${ROLE}`]]);
  assert.deepEqual([...holdersFrom(undefined, ACCT)], []);
  // Two sessions said to hold one role: neither is its holder, or both rows would be one row.
  assert.deepEqual([...holdersFrom([seat(PRED), seat(SUCC), seat(other, other)], ACCT)], [[other, `${ACCT}/${other}`]]);
  // A role id is the same in every account (RoleSeatId.For), so with no account there are no roles.
  for (const account of [undefined, '', 'a/b', 'a\nb', 'x'.repeat(65)]) { assert.deepEqual([...holdersFrom([seat(PRED)], account)], [], String(account)); }
});

test('a role\'s place, pin and group are its account\'s: another account signing in here inherits none of them', () => {
  const storage = new MemoryStorage();
  const first = new SessionOrder({ storage });
  first.setHolders(holdersFrom([seat(PRED)], 'alice'));
  first.arrange([entry('a', 3), entry(PRED, 1)]);
  first.setPinned(orderKey('h1', PRED), true);
  first.setGroup(orderKey('h1', PRED), first.createGroup('Builders'));

  // bob's session holds a role with the same id in his own account.
  const other = new SessionOrder({ storage });
  other.setHolders(holdersFrom([seat(SUCC)], 'bob'));
  assert.deepEqual(ids(other.arrange([entry('a', 3), entry(SUCC, 9)])).pinned, []);
  assert.equal(other.isPinned(orderKey('h1', SUCC)), false);
  assert.equal(other.groupFor(orderKey('h1', SUCC)), null);

  // alice's successor still takes the role's place.
  const again = new SessionOrder({ storage });
  again.setHolders(holdersFrom([seat(SUCC)], 'alice'));
  assert.deepEqual(ids(again.arrange([entry('a', 3), entry(SUCC, 9)])).pinned, [SUCC]);
});

// Timers a test moves by hand.
class Clock {
  now = 0;
  #next = 1;
  #due = new Map();
  setTimeout = (fn, ms) => { const id = this.#next++; this.#due.set(id, { at: this.now + ms, fn }); return id; };
  clearTimeout = (id) => { this.#due.delete(id); };
  async advance(ms) {
    const end = this.now + ms;
    for (;;) {
      const [id, t] = [...this.#due].filter(([, d]) => d.at <= end).sort((x, y) => x[1].at - y[1].at)[0] ?? [];
      if (!t) { break; }
      this.#due.delete(id);
      this.now = t.at;
      t.fn();
      await new Promise((r) => setImmediate(r));
    }
    this.now = end;
    await new Promise((r) => setImmediate(r));
  }
}

const deferred = () => { let resolve; const promise = new Promise((r) => { resolve = r; }); return { promise, resolve }; };

test('a seat-read a newer one has overtaken is dropped, so an older answer never replaces a newer one', async () => {
  const clock = new Clock();
  const replies = [];
  const applied = [];
  const reader = new SeatReader({ read: () => { const d = deferred(); replies.push(d); return d.promise; }, apply: (s) => applied.push(s), timers: clock, now: () => clock.now });
  reader.soon();
  await clock.advance(1000);
  reader.soon();
  await clock.advance(1000);
  assert.equal(replies.length, 2);
  replies[1].resolve(['new']);
  await clock.advance(0);
  replies[0].resolve(['old']);
  await clock.advance(0);
  assert.deepEqual(applied, [['new']]);
});

// #8195 review: sign-out keeps the relay up for roaming, so a stopped reader reads and applies nothing.
test('a stopped seat reader asks for no seats again and applies none still on their way', async () => {
  const clock = new Clock();
  const replies = [];
  const applied = [];
  const reader = new SeatReader({ read: () => { const d = deferred(); replies.push(d); return d.promise; }, apply: (s) => applied.push(s), timers: clock, now: () => clock.now });
  reader.soon();
  await clock.advance(1000);
  reader.later();
  reader.stop();
  replies[0].resolve(['mine']);
  reader.soon();
  await clock.advance(60_000);
  assert.equal(replies.length, 1);
  assert.deepEqual(applied, []);
});

test('a seat claimed after the first read is picked up when a session already seen changes, at most once a gap', async () => {
  const clock = new Clock();
  let reads = 0;
  let seats = [];
  const applied = [];
  const reader = new SeatReader({ read: async () => { reads += 1; return seats; }, apply: (s) => applied.push(s), timers: clock, now: () => clock.now, gapMs: 30_000 });
  reader.soon();
  await clock.advance(1000);
  assert.deepEqual(applied, [[]]);

  // The session, already listed, claims its role's seat now: only its own updates follow.
  seats = [seat(PRED)];
  for (let i = 0; i < 30; i += 1) { reader.later(); await clock.advance(1000); }
  assert.equal(reads, 2, 'read again within a gap of the last read');
  await clock.advance(30_000);
  assert.equal(reads, 2, 'nothing changed since, so no read');
  assert.deepEqual(applied.at(-1), [seat(PRED)]);
  for (let i = 0; i < 60; i += 1) { reader.later(); await clock.advance(1000); }
  assert.equal(reads, 4, 'a session changing all the time reads its seats once a gap');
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
  o.setHolders(holdersFrom([seat(PRED)], ACCT));
  const pins = [];
  o.onPinsChange((k) => pins.push(k));
  assert.deepEqual(ids(o.arrange([a, entry(PRED, 1), b])).pinned, [PRED]);

  // The predecessor ends; its successor, on another machine, holds the role now.
  o.observe({ type: 'remove', hostId: 'h1', session: { id: PRED } });
  o.setHolders(holdersFrom([seat(SUCC)], ACCT));
  const r = o.arrange([a, entry(SUCC, 9, 'h2'), b]);
  assert.deepEqual(ids(r).pinned, [SUCC]);
  assert.equal(o.isPinned(orderKey('h2', SUCC)), true);
  assert.equal(o.groupFor(orderKey('h2', SUCC)), g);
  assert.deepEqual(o.pinnedKeys, [orderKey('h2', SUCC)]);
  assert.deepEqual(pins.at(-1), [orderKey('h2', SUCC)]);
});

test('the place a role keeps is the one moved to while it was held', () => {
  const o = new SessionOrder({ storage: new MemoryStorage() });
  o.setHolders(holdersFrom([seat(PRED)], ACCT));
  const list = [entry('a', 3), entry(PRED, 2), entry('b', 1)];
  o.arrange(list);
  o.move(orderKey('h1', PRED), 1);
  assert.deepEqual(ids(o.arrange(list)).sessions, ['a', 'b', PRED]);
  o.setHolders(holdersFrom([seat(SUCC)], ACCT));
  assert.deepEqual(ids(o.arrange([entry('a', 3), entry('b', 1), entry(SUCC, 9)])).sessions, ['a', 'b', SUCC]);
});

test('a role that already has a row keeps it; the holder\'s own row and group go', () => {
  const storage = new MemoryStorage();
  const o = new SessionOrder({ storage });
  o.setHolders(holdersFrom([seat(PRED)], ACCT));
  o.arrange([entry('a', 3), entry(PRED, 1)]);
  o.setHolders(new Map());
  const list = [entry('a', 3), entry(SUCC, 9)];
  assert.deepEqual(ids(o.arrange(list)).sessions, [SUCC, 'a']);
  const g = o.createGroup('Elsewhere');
  o.setGroup(orderKey('h1', SUCC), g);
  o.setHolders(holdersFrom([seat(SUCC)], ACCT));
  assert.deepEqual(ids(o.arrange(list)).sessions, ['a', SUCC]);
  assert.equal(o.groupFor(orderKey('h1', SUCC)), null);
  const kept = JSON.parse(storage.getItem('agent-bridge.app.order'));
  assert.deepEqual(kept.order, ['a', roleKey(`${ACCT}/${ROLE}`)].map((k) => (k.includes('\n') ? k : orderKey('h1', k))));
});

test('a group a role\'s row joins by Alt+Down or a drag is the role\'s, so its successor keeps it', () => {
  for (const how of ['alt', 'drag']) {
    const o = new SessionOrder({ storage: new MemoryStorage() });
    const g = o.createGroup('Builders');
    o.setHolders(holdersFrom([seat(PRED)], ACCT));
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
    o.setHolders(holdersFrom([seat(SUCC)], ACCT));
    o.arrange([entry('a', 3), entry('b', 1), entry(SUCC, 9, 'h2')]);
    assert.equal(o.groupFor(orderKey('h2', SUCC)), g, how);
  }
});

test('a session id shown on two machines is two sessions, so neither adopts the role nor loses its own pin and group', () => {
  const o = new SessionOrder({ storage: new MemoryStorage() });
  const list = [entry(PRED, 2, 'h1'), entry(PRED, 1, 'h2')];
  o.arrange(list);
  const g = o.createGroup('Mine');
  o.setGroup(orderKey('h1', PRED), g);
  o.setPinned(orderKey('h2', PRED), true);
  o.setHolders(holdersFrom([seat(PRED)], ACCT));
  const r = o.arrange(list);
  assert.deepEqual(r.pinned.map((e) => e.hostId), ['h2']);
  assert.equal(o.groupFor(orderKey('h1', PRED)), g);
  assert.equal(o.groupFor(orderKey('h2', PRED)), null);
  assert.equal(o.isPinned(orderKey('h1', PRED)), false);
  assert.deepEqual(o.pinnedKeys, [orderKey('h2', PRED)]);
});

test('a row adopted before another machine lists the same session id gets its own pin, group and place back', () => {
  for (const pinned of [true, false]) {
    const storage = new MemoryStorage();
    let o = new SessionOrder({ storage });
    const a = entry('a', 3);
    const b = entry('b', 1);
    const mine = [a, entry(PRED, 2, 'h1'), b];
    o.arrange(mine);
    const g = o.createGroup('Mine');
    o.setGroup(orderKey('h1', PRED), g);
    if (pinned) { o.setPinned(orderKey('h1', PRED), true); }
    o.setHolders(holdersFrom([seat(PRED)], ACCT));
    o.arrange(mine);
    assert.equal(o.groupFor(orderKey('h1', PRED)), g, 'adopted');

    // Later, h2 lists the same session id: two sessions, so neither row is the role's.
    o = new SessionOrder({ storage });
    o.setHolders(holdersFrom([seat(PRED)], ACCT));
    const r = o.arrange([...mine, entry(PRED, 9, 'h2')]);
    assert.equal(o.isPinned(orderKey('h1', PRED)), pinned, `pin ${pinned}`);
    assert.equal(o.groupFor(orderKey('h1', PRED)), g, `group ${pinned}`);
    assert.equal(o.groupFor(orderKey('h2', PRED)), null);
    assert.equal(o.isPinned(orderKey('h2', PRED)), false);
    const row = (e) => `${e.hostId}:${e.session.id}`;
    if (pinned) {
      assert.deepEqual(r.pinned.map(row), [`h1:${PRED}`]);
      assert.deepEqual(o.pinnedKeys, [orderKey('h1', PRED)]);
    } else {
      // Joining the group moved it to the top: that is the place it had, and gets back.
      assert.deepEqual(r.sessions.map(row), [`h2:${PRED}`, `h1:${PRED}`, 'h1:a', 'h1:b']);
      const kept = JSON.parse(storage.getItem('agent-bridge.app.order')).order;
      assert.equal(kept.indexOf(orderKey('h1', PRED)) + 1, kept.indexOf(roleKey(`${ACCT}/${ROLE}`)));
    }
  }
});

test('past 300 live holders, a reload keeps every live holder\'s backup, so the oldest still gets its own pin back', () => {
  const storage = new MemoryStorage();
  const o = new SessionOrder({ storage });
  const role = (i) => `${ACCT}/00000000-0000-4000-8000-${String(i).padStart(12, '0')}`;
  const live = Array.from({ length: 301 }, (_, i) => entry(`x${i}`, 1));
  o.arrange(live);
  o.setPinned(orderKey('h1', 'x0'), true);
  o.setHolders(new Map(live.map((e, i) => [e.session.id, role(i)])));
  o.arrange(live);

  const reloaded = new SessionOrder({ storage });
  reloaded.setHolders(new Map());
  reloaded.arrange(live);
  assert.equal(reloaded.isPinned(orderKey('h1', 'x0')), true);
});

test('a live holder\'s own pin and group survive another role cycling through 300 successors, and ended ones are forgotten', () => {
  const storage = new MemoryStorage();
  const o = new SessionOrder({ storage });
  const mine = entry(PRED, 2, 'h1');
  o.arrange([mine]);
  const g = o.createGroup('Mine');
  o.setGroup(orderKey('h1', PRED), g);
  o.setPinned(orderKey('h1', PRED), true);
  const other = `${ACCT}/33333333-3333-4333-8333-333333333333`;
  const ended = [];
  for (let i = 0; i < 450; i++) {
    const x = entry(`x${i}`, 1);
    o.setHolders(new Map([[PRED, `${ACCT}/${ROLE}`]]));
    o.arrange([mine, x]);
    o.setHolders(new Map([[PRED, `${ACCT}/${ROLE}`], [`x${i}`, other]]));
    o.arrange([mine, x]);
    if (i % 3 === 0) { o.observe({ type: 'remove', hostId: 'h1', session: { id: `x${i}` } }); ended.push(orderKey('h1', `x${i}`)); }
  }
  const adopted = JSON.parse(storage.getItem('agent-bridge.app.order')).adopted;
  assert.equal(ended.some((k) => k in adopted), false, 'ended sessions keep no backup');
  assert.equal(orderKey('h1', PRED) in adopted, true, 'the live holder keeps its backup');

  // Another machine lists the same session id: the live holder's row is its own again.
  o.arrange([mine, entry(PRED, 9, 'h2')]);
  assert.equal(o.isPinned(orderKey('h1', PRED)), true);
  assert.equal(o.groupFor(orderKey('h1', PRED)), g);
});

test('a role\'s group outlasts a vacancy longer than 30 days, so its successor still joins it', () => {
  let now = Date.UTC(2026, 11, 1);
  const o = new SessionOrder({ storage: new MemoryStorage(), now: () => now });
  const g = o.createGroup('Builders');
  o.setHolders(holdersFrom([seat(PRED)], ACCT));
  o.arrange([entry(PRED, 1)]);
  o.setGroup(orderKey('h1', PRED), g);
  o.setHolders(new Map());
  o.arrange([]);
  now += 31 * 86400000;
  o.arrange([entry('a', 3)]);
  o.setHolders(holdersFrom([seat(SUCC)], ACCT));
  o.arrange([entry('a', 3), entry(SUCC, 9, 'h2')]);
  assert.equal(o.groupFor(orderKey('h2', SUCC)), g);
});

test('a role\'s pin is told to no machine while nobody holding it is shown', () => {
  const o = new SessionOrder({ storage: new MemoryStorage() });
  o.setHolders(holdersFrom([seat(PRED)], ACCT));
  o.arrange([entry(PRED, 1)]);
  o.setPinned(orderKey('h1', PRED), true);
  assert.deepEqual(o.pinnedKeys, [orderKey('h1', PRED)]);
  o.arrange([]);
  assert.deepEqual(o.pinnedKeys, []);
});

test('a vacant role keeps its place through the 300-row trim, for its successor', () => {
  const o = new SessionOrder({ storage: new MemoryStorage() });
  o.setHolders(holdersFrom([seat(PRED)], ACCT));
  o.arrange([entry(PRED, 1)]);
  const others = Array.from({ length: 300 }, (_, i) => entry(`s${i}`, 2));
  o.arrange(others);
  o.setHolders(holdersFrom([seat(SUCC)], ACCT));
  assert.equal(ids(o.arrange([...others, entry(SUCC, 59)])).sessions.at(-1), SUCC);
});

test('vacant roles\' rows are bounded too: the oldest go first, so the record never grows without end', () => {
  const storage = new MemoryStorage();
  const o = new SessionOrder({ storage });
  const role = (i) => `${ACCT}/00000000-0000-4000-8000-${String(i).padStart(12, '0')}`;
  for (let i = 0; i < 450; i++) {
    o.setHolders(new Map([[`x${i}`, role(i)]]));
    o.arrange([entry(`x${i}`, 1)]);
  }
  o.arrange([]);
  const order = JSON.parse(storage.getItem('agent-bridge.app.order')).order;
  const roles = order.filter((k) => k.startsWith('role\n'));
  assert.equal(roles.length, 100);
  assert.equal(roles[0], roleKey(role(449)), 'the newest stays');
  assert.equal(roles.includes(roleKey(role(349))), false, 'the oldest go');
});

test('a grouped vacant role that goes past the bound leaves its group too, so group records stay bounded', () => {
  const storage = new MemoryStorage();
  const o = new SessionOrder({ storage });
  const g = o.createGroup('Builders');
  const role = (i) => `${ACCT}/00000000-0000-4000-8000-${String(i).padStart(12, '0')}`;
  for (let i = 0; i < 150; i++) {
    o.setHolders(new Map([[`x${i}`, role(i)]]));
    o.arrange([entry(`x${i}`, 1)]);
    o.setGroup(orderKey('h1', `x${i}`), g);
  }
  o.arrange([]);
  const saved = JSON.parse(storage.getItem('agent-bridge.app.order'));
  assert.equal(Object.keys(saved.groupListed).filter((k) => k.startsWith('role\n')).length, 100);
  assert.equal(o.groupFor(roleKey(role(0))), null, 'an evicted role leaves its group');
  assert.equal(o.groupFor(roleKey(role(149))), g, 'a kept role stays in it');
});

test('a vacant role that goes past the bound forgets what was seen on its row, so seen turns stay bounded too', () => {
  const storage = new MemoryStorage();
  const o = new SessionOrder({ storage });
  const role = (i) => `${ACCT}/00000000-0000-4000-8000-${String(i).padStart(12, '0')}`;
  for (let i = 0; i < 150; i++) {
    o.setHolders(new Map([[`x${i}`, role(i)]]));
    o.arrange([entry(`x${i}`, 1)]);
    o.markSeen(roleKey(role(i)), `t${i}`);
  }
  o.arrange([]);
  const seen = JSON.parse(storage.getItem('agent-bridge.app.order')).seenTurns;
  assert.equal(seen[roleKey(role(0))], undefined, 'an evicted role\'s seen turn goes');
  assert.equal(seen[roleKey(role(149))], 't149', 'a kept role\'s stays');
});

test('seats read while a grab holds off arranging change nothing until the list is arranged, so a pinned row moved meanwhile keeps its pin', () => {
  const other = '33333333-3333-4333-8333-333333333333';
  const o = new SessionOrder({ storage: new MemoryStorage() });
  o.arrange([entry(PRED, 1), entry(SUCC, 2)]);
  o.setPinned(orderKey('h1', PRED), true);
  o.setPinned(orderKey('h1', SUCC), true);
  o.arrange([entry(PRED, 1), entry(SUCC, 2)]);
  o.setHolders(holdersFrom([seat(PRED), seat(SUCC, other)], ACCT));
  o.move(orderKey('h1', PRED), 1);
  const r = ids(o.arrange([entry(PRED, 1), entry(SUCC, 2)]));
  assert.deepEqual(r.pinned, [SUCC, PRED]);
  assert.equal(o.isPinned(orderKey('h1', PRED)), true);
});
