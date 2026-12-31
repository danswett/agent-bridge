import { test } from 'node:test';
import assert from 'node:assert/strict';
import { rosterCard } from '../../js/fleet-card.js';

const at = '2026-12-16T12:00:00Z';
const entry = (record, live = true) => ({ id: 'm', name: 'Test machine', online: true, live, record });

test('a Fleet card says nothing for a machine without a live roster record', () => {
  assert.equal(rosterCard(undefined), null);
  assert.equal(rosterCard(entry(null)), null);
  assert.equal(rosterCard(entry({ sessions: [] }, false)), null, 'a stale record is not shown as current');
});

test('a Fleet card keeps whether its record is verified: only a true verified flag counts', () => {
  assert.equal(rosterCard(entry({ sessions: [] })).verified, false, 'an unsigned record stays unverified');
  assert.equal(rosterCard({ ...entry({ sessions: [] }), verified: 'yes' }).verified, false);
  assert.equal(rosterCard({ ...entry({ sessions: [] }), verified: true }).verified, true);
});

test('a Fleet card puts each roster state in its Running count, only a wait as needs you and an error on its own', () => {
  const states = ['working', 'idle', 'waiting', 'awaitingAnswer', 'errored', 'ending', 'starting', undefined];
  const card = rosterCard(entry({ sessions: states.map((state, i) => ({ id: i, name: `s${i}`, state })) }));
  assert.deepEqual(card.sessions.map((s) => s.running), ['working', 'idle', 'needs', 'needs', 'errored', 'ending', 'idle', 'idle']);
  assert.deepEqual(card.sessions[0], { id: '0', title: 's0', running: 'working', model: null, effort: null, context: null });
});

test('a Fleet row carries the record\'s model, effort and context tier, and no invented title', () => {
  const [row] = rosterCard(entry({ sessions: [{ id: 'a', name: '', state: 'idle', model: 'model-a', effort: 'high', contextTier: 'long' }] })).sessions;
  assert.deepEqual(row, { id: 'a', title: null, running: 'idle', model: 'model-a', effort: 'high', context: 'long' });
});

test('a Fleet card\'s health is the roster band and its time, never a figure; anything else is not measured', () => {
  const band = (load) => rosterCard(entry({ sessions: [], health: { load } })).health;
  assert.deepEqual(band({ value: 'tight', state: 'fresh', measuredAt: at, observedAt: at }), { word: 'tight', state: 'fresh', measuredAt: Date.parse(at) });
  assert.deepEqual(band({ value: 'healthy', state: 'stale', observedAt: at }), { word: 'healthy', state: 'stale', measuredAt: null });
  assert.deepEqual(band(undefined), { word: 'not-measured', state: null, measuredAt: null });
  assert.deepEqual(band({ value: 'not-measured', state: 'stale', measuredAt: at }), { word: 'not-measured', state: 'stale', measuredAt: Date.parse(at) },
    'a stale reading is a valid band that keeps when it was last measured');
  assert.deepEqual(band({ value: '87%', state: 'fresh', measuredAt: at }), { word: 'not-measured', state: null, measuredAt: null },
    'an unsupported band is wholly unmeasured, never "not measured" updated N s ago');
});

test('a Fleet card keeps the record\'s completeness: a legacy companion is partial, with its total', () => {
  const rows = Array.from({ length: 64 }, (_, i) => ({ id: `s${i}`, state: 'idle' }));
  const partial = rosterCard(entry({ truncated: true, total: 100, sessions: rows }));
  assert.equal(partial.sessions.length, 64);
  assert.deepEqual([partial.complete, partial.total], [false, 100]);
  const held = rosterCard(entry({ truncated: true, sessions: [] }));
  assert.deepEqual([held.complete, held.total], [false, null], 'a discovery hold has no total and is never absence');
  const whole = rosterCard(entry({ sessions: [] }));
  assert.deepEqual([whole.complete, whole.total], [true, null]);
  assert.equal(rosterCard(entry({ truncated: true, total: -1, sessions: [] })).total, null);
  assert.equal(rosterCard(entry({ truncated: true, total: '9', sessions: [] })).total, null);
  assert.equal(rosterCard(entry({ truncated: true, total: 10, sessions: rows })).total, null, 'never "64 of 10": a total under the rows is unknown');
  assert.equal(rosterCard(entry({ truncated: true, total: 64, sessions: rows })).total, 64);
});

test('a malformed roster row is dropped, never taking the other rows or the card down with it', () => {
  const card = rosterCard(entry({ sessions: [null, 'x', 7, { name: 'no id', state: 'idle' }, { id: '', state: 'idle' }, { id: {}, state: 'idle' }, { id: 'a', name: 'kept', state: 'working' }] }));
  assert.deepEqual(card.sessions.map((s) => [s.id, s.title, s.running]), [['a', 'kept', 'working']]);
});
