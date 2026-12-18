import { test } from 'node:test';
import assert from 'node:assert/strict';
import { FleetRegistryView } from '../../js/fleet-registry-view.js';

// Slice 6 (docs/design/fleet-session-registry.md): the PWA as a registry reader, the JS port of the host's
// FleetRegistryReader (FleetRegistryReaderTests.cs); the same cases, the same answers.
const Epoch = '0123456789abcdef';
const Other = 'fedcba9876543210';
const M = 'aaaaaaaaaaaaaaaa';
const T0 = Date.parse('2026-11-22T12:00:00Z');

function setup(options = {}) {
  const clock = { wall: T0, mono: 0 };
  const view = new FleetRegistryView({ now: () => clock.wall, mono: () => clock.mono, ...options });
  const advance = (ms) => { clock.wall += ms; clock.mono += ms; };
  const record = ({ seq = 1, epoch = Epoch, age = 0, machine = M } = {}) =>
    ({ v: 1, machine, epoch, seq, at: new Date(clock.wall - age * 1000).toISOString(), truncated: false, sessions: [] });
  const part = (rec, { online = true, machine = M } = {}) =>
    ({ t: 'registry', machine, name: 'box', online, lastSeen: new Date(clock.wall).toISOString(), record: rec });
  const changed = (rec, machine = M) => ({ t: 'registry-changed', machine, online: true, record: rec });
  const known = (...ids) => ({ t: 'registry', known: ids.map((machine) => ({ machine, name: 'k', online: false })) });
  const only = () => { const s = view.snapshot(); assert.equal(s.length, 1); return s[0]; };
  return { view, clock, advance, record, part, changed, known, only };
}

test('within an epoch a lower seq is refused and an equal one accepted; a new epoch needs a later at', () => {
  const { view, advance, record, part, changed, known, only } = setup();
  view.applyGet([part(record({ seq: 5 })), known()]);
  view.applyChanged(changed(record({ seq: 4 })));
  assert.equal(only().record.seq, 5);
  view.applyChanged(changed({ ...record({ seq: 5 }), truncated: true }));
  assert.equal(only().record.truncated, true);
  view.applyChanged(changed(record({ seq: 6 })));
  assert.equal(only().record.seq, 6);

  advance(10_000);
  view.applyChanged(changed(record({ seq: 1, epoch: Other, age: 20 })));
  assert.equal(only().record.seq, 6);
  view.applyChanged(changed(record({ seq: 1, epoch: Other })));
  assert.equal(only().record.epoch, Other);
  view.applyChanged(changed(record({ seq: 9 })));
  assert.equal(only().record.epoch, Other);
});

test('a record more than sixty seconds from the clock is refused and a held one goes stale', () => {
  const { view, advance, record, part, changed, known, only } = setup();
  view.applyGet([part(record({ age: 61 })), known()]);
  assert.equal(only().record, null);
  view.applyChanged(changed(record({ seq: 1, age: -61 })));
  assert.equal(only().record, null);
  view.applyChanged(changed(record({ seq: 2 })));
  assert.equal(only().live, true);
  advance(61_000);
  const stale = only();
  assert.equal(stale.live, false);
  assert.notEqual(stale.record, null);
});

test('an offline change keeps the last copy stale; known-only presence cannot revive it but a record can', () => {
  const { view, record, part, changed, known, only } = setup();
  view.applyChanged(changed(record()));
  view.applyChanged({ t: 'registry-changed', machine: M, online: false, record: null });
  const gone = only();
  assert.equal(gone.live, false);
  assert.equal(gone.online, false);
  assert.notEqual(gone.record, null);
  const replies = [[2, false, false], [null, true, false], [2, true, true], [2, false, false], [1, true, false], [2, true, true]];
  for (const [seq, online, live] of replies) { view.applyGet([seq === null ? { known: [{ machine: M, online }] } : part(record({ seq }), { online }), known()]); assert.equal(only().live, live); }
});

test('removed purges the machine and its history so a reconnecting machine is accepted at any epoch', () => {
  const { view, record, changed, only } = setup();
  view.applyChanged(changed(record({ seq: 50, epoch: Other })));
  view.applyChanged({ t: 'registry-changed', machine: M, removed: true });
  assert.deepEqual(view.snapshot(), []);
  view.applyChanged(changed(record({ seq: 1, epoch: Epoch, age: 5 })));
  const back = only();
  assert.equal(back.record.epoch, Epoch);
  assert.equal(back.live, true);
});

test('a get drops machines it no longer lists and keeps a listed but silent machine offline without a record', () => {
  const { view, record, part, changed, known } = setup();
  const gone = 'bbbbbbbbbbbbbbbb';
  const quiet = 'cccccccccccccccc';
  view.applyChanged(changed(record({ machine: gone }), gone));
  view.applyChanged(changed(record()));
  view.applyGet([part(record({ seq: 2 })), known(M)]);
  assert.deepEqual(view.snapshot().map((m) => m.id), [M]);
  view.applyGet([known(M, quiet)]);
  const q = view.snapshot().find((m) => m.id === quiet);
  assert.equal(q.online, false);
  assert.equal(q.record, null);
  assert.notEqual(view.snapshot().find((m) => m.id === M).record, null);
});

test('a cached copy is deleted after twenty four hours on the monotonic clock', () => {
  const { view, advance, record, changed } = setup();
  view.applyChanged(changed(record()));
  advance(24 * 3600_000 - 1000);
  assert.equal(view.snapshot().length, 1);
  advance(1000);
  assert.deepEqual(view.snapshot(), []);
});

test('once an order is held a record with a missing or malformed epoch, seq or at is refused', () => {
  const { view, record, changed, only } = setup();
  view.applyChanged(changed(record({ seq: 3 })));
  const at = new Date(T0).toISOString();
  const base = { v: 1, machine: M, epoch: Epoch, seq: 9, at, truncated: false, sessions: [] };
  const { epoch, ...noEpoch } = base;
  for (const bad of [noEpoch, { ...base, seq: 0 }, { ...base, seq: 1.5 }, { ...base, at: 'yesterday' }, { ...base, machine: 'bbbbbbbbbbbbbbbb' }]) {
    view.applyChanged(changed(bad));
  }
  assert.equal(only().record.seq, 3);
});

test('a record is verified only when the verifier says so and one it refuses is not kept', () => {
  const a = setup();
  a.view.applyChanged(a.changed(a.record()));
  assert.equal(a.only().verified, false);
  const yes = setup({ verify: () => true });
  yes.view.applyChanged(yes.changed(yes.record()));
  assert.equal(yes.only().verified, true);
  for (const verify of [() => false, async () => true, () => 1]) {
    const no = setup({ verify });
    no.view.applyChanged(no.changed(no.record()));
    assert.deepEqual(no.view.snapshot(), []);
  }
});

test('a held record is frozen, so a reader of a snapshot cannot change the cached copy', () => {
  const { view, record, changed, only } = setup();
  view.applyChanged(changed({ ...record(), sessions: [{ id: 's1', state: 'idle' }] }));
  const held = only().record;
  assert.throws(() => { held.sessions[0].state = 'working'; }, TypeError);
  assert.throws(() => { held.sessions.push({}); }, TypeError);
  assert.equal(only().record.sessions[0].state, 'idle');
});

test('a time without an offset is UTC as in the C#, extra fraction digits are cut, and other formats are refused', () => {
  const { view, record, changed, only } = setup();
  const iso = new Date(T0).toISOString();
  view.applyChanged(changed({ ...record({ seq: 1 }), at: iso.slice(0, 19) }));
  assert.equal(only().live, true);
  view.applyChanged(changed({ ...record({ seq: 2 }), at: `${iso.slice(0, 19)}.1234567+00:00` }));
  assert.equal(only().record.seq, 2);
  view.applyChanged(changed({ ...record({ seq: 3 }), at: new Date(T0).toUTCString() }));
  assert.equal(only().record.seq, 2);
});

test('a time needs an uppercase T and Z, a real hour and a day that exists in its month', () => {
  const seen = (lastSeen) => {
    const view = new FleetRegistryView({ now: () => T0, mono: () => 0 });
    view.applyGet([{ t: 'registry', known: [{ machine: M, name: 'k', online: false, lastSeen }] }]);
    return view.snapshot()[0].lastSeen;
  };
  assert.equal(seen('2026-11-22T12:00:00Z'), T0);
  assert.equal(seen('2028-02-29T00:00:00Z'), Date.UTC(2028, 1, 29));
  for (const bad of ['2026-11-22T24:00:00Z', '2026-11-22t12:00:00Z', '2026-11-22T12:00:00z',
    '2026-02-30T00:00:00Z', '2026-02-29T00:00:00Z', '2026-13-01T00:00:00Z', '2026-02-30']) {
    assert.equal(seen(bad), null, bad);
  }
});

test('a record whose sessions are missing or not a list is refused, so no row reads a count from it', () => {
  const { view, record, part, known } = setup();
  for (const sessions of [undefined, null, {}]) { view.applyGet([part({ ...record(), sessions }), known()]); assert.equal(view.snapshot()[0].record, null); }
});

test('the next expiry is when a live copy goes stale, then when a cached one is dropped', () => {
  const { view, advance, record, changed } = setup();
  assert.equal(view.nextExpiry(), Infinity);
  view.applyChanged(changed(record({ age: 10 })));
  assert.equal(view.nextExpiry(), 50_001);
  advance(50_001);
  assert.equal(view.snapshot()[0].live, false);
  assert.equal(view.nextExpiry(), 24 * 3600_000 - 50_001);
});

test('a wall clock set back wakes the view when a copy dated ahead of it is back in the window', () => {
  const { view, clock, record, changed, only } = setup();
  view.applyChanged(changed(record()));
  clock.wall -= 90_000;
  assert.equal(only().live, false);
  assert.equal(view.nextExpiry(), 30_000);
  clock.wall += 30_000;
  assert.equal(only().live, true);
});

test('offline keeps every copy but none live, and clear forgets them all', () => {
  const { view, record, part, known, only } = setup();
  view.applyGet([part(record()), known()]);
  view.offline();
  const held = only();
  assert.equal(held.online, false);
  assert.equal(held.live, false);
  assert.notEqual(held.record, null);
  view.clear();
  assert.deepEqual(view.snapshot(), []);
});
