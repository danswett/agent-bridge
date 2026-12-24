// Role continuity in the sessions list (#4977 R9, role-ids.md): a successor holding its
// predecessor's role takes its place, pin and group.
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { holdersFrom, SeatReader } from '../../js/role-seats.js';

const ACCT = '1234567';
const ROLE = '0f1e2d3c-4b5a-4978-8a1b-2c3d4e5f6071';
const PRED = '11111111-1111-4111-8111-111111111111';
const SUCC = '22222222-2222-4222-8222-222222222222';
const at = (n) => `2026-12-16T12:00:${String(n).padStart(2, '0')}.000Z`;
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
