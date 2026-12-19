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

test('a Fleet card puts each roster state in its Running count, only a wait as needs you, an error on its own and any other state not confirmed', () => {
  const states = ['working', 'idle', 'waiting', 'awaitingAnswer', 'errored', 'ending', 'unknown', 'starting', undefined];
  const card = rosterCard(entry({ sessions: states.map((state, i) => ({ id: i, name: `s${i}`, state })) }));
  assert.deepEqual(card.sessions.map((s) => s.running), ['working', 'idle', 'needs', 'needs', 'errored', 'ending', 'unknown', 'unknown', 'unknown']);
  assert.deepEqual(card.sessions[0], { id: '0', title: 's0', running: 'working', model: null, effort: null, context: null });
});

test('a Fleet card is complete only when its record is not truncated', () => {
  assert.equal(rosterCard(entry({ sessions: [], truncated: false })).complete, true);
  assert.equal(rosterCard(entry({ sessions: [] })).complete, true);
  assert.equal(rosterCard(entry({ sessions: [], truncated: true, total: 90 })).complete, false);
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
  assert.equal(band({ value: '87%', state: 'fresh' }).word, 'not-measured');
});
