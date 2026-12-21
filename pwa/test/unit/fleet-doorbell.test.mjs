import { test } from 'node:test';
import assert from 'node:assert/strict';
import { doorbells } from '../../js/fleet-doorbell.js';

const SESSION = '0123abcd-4567-89ef-0123-456789abcdef';
const NODE = 'agent_bridge_0123abcd456789ef';
const machine = (sessions, more = {}) => ({ id: 'm1', live: true, record: { sessions }, ...more });

test('a Fleet row says why its mail rings no doorbell by the same rule as the Windows app (#8608)', () => {
  const said = (row, more) => doorbells([machine([{ node: NODE, ...row }], more)])('m1', SESSION);
  assert.equal(said({ doorbell: 'doorbellOff:neverReadInbox' }), 'doorbell off: never read inbox');
  assert.equal(said({ agentKind: 'codex' }), 'doorbell: none (Codex)');
  assert.equal(said({ agentKind: 'codex', doorbell: 'doorbellOff:neverReadInbox' }), 'doorbell: none (Codex)');
  assert.equal(said({ agentKind: 'copilot' }), null);
  assert.equal(said({ doorbell: 'doorbellOff:somethingElse' }), null);
  assert.equal(said({ doorbell: true }), null);
  // Never from a stale copy, nor a stale row.
  assert.equal(said({ doorbell: 'doorbellOff:neverReadInbox' }, { live: false }), null);
  assert.equal(said({ doorbell: 'doorbellOff:neverReadInbox', stale: true }), null);
});

test('a doorbell belongs to its own machine and session only', () => {
  const bell = doorbells([machine([{ node: NODE, doorbell: 'doorbellOff:neverReadInbox' }])]);
  assert.equal(bell('m2', SESSION), null);
  assert.equal(bell('m1', 'ffff0000-4567-89ef-0123-456789abcdef'), null);
  assert.equal(bell('m1', SESSION.toUpperCase()), 'doorbell off: never read inbox');
  assert.equal(doorbells(undefined)('m1', SESSION), null);
  assert.equal(doorbells([{ id: 'm1', live: true, record: null }])('m1', SESSION), null);
});
