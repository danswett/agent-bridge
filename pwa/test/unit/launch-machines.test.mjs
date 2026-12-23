// Launch's Machine picker (launch-machines.js, ui.md §6.15 rule 2): the order, and each reason.
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { CANT_LAUNCH, CONNECTING, VIEW_ONLY, choiceLabel, launchWhy, linkWhy, machineChoices, rosterChoice } from '../../js/launch-machines.js';

test('those that can launch come first, then the rest, each by name case-insensitively, then id', () => {
  const list = machineChoices([
    { hostId: 'z', name: 'zeta', why: 'Offline' },
    { hostId: 'b2', name: 'Build', why: null },
    { hostId: 'v', name: 'Viewer', why: VIEW_ONLY },
    { hostId: 'b1', name: 'build' },
    { hostId: 'a', name: 'alpha', why: CANT_LAUNCH },
  ]);
  assert.deepEqual(list.map((m) => m.hostId), ['b1', 'b2', 'a', 'v', 'z']);
  // View only can still be picked, for a folder-trust question waiting there; the others cannot.
  assert.deepEqual(list.map((m) => m.disabled), [false, false, true, false, true]);
});

test('a reason is only what this device holds: away first, then View only, then no launch', () => {
  assert.equal(launchWhy({ away: ['Offline', 'last seen 3h ago'], launches: true, viewOnly: true }), 'Offline · last seen 3h ago');
  assert.equal(launchWhy({ away: ['Reconnecting…'], launches: true }), 'Reconnecting…');
  assert.equal(launchWhy({ launches: true, viewOnly: true }), VIEW_ONLY);
  assert.equal(launchWhy({ launches: false, viewOnly: false }), CANT_LAUNCH);
  assert.equal(launchWhy({ launches: true, viewOnly: false }), null);
});

test('a machine shown is said from its link: connecting until its hello, as the app says, offline even in start-up grace (#7710)', () => {
  const now = Date.parse('2026-12-15T12:00:00Z');
  // Not answered yet, start-up grace on: no capabilities, which is not "can't take launches".
  assert.equal(linkWhy({ phase: 'opening', stale: { reason: 'reconnecting', since: null, grace: true }, launches: false, viewOnly: false }, now), CONNECTING);
  // A gap with its launch kept from the last hello: still not pickable, and in the app's word.
  assert.equal(linkWhy({ phase: 'waiting', stale: { reason: 'reconnecting', since: null }, launches: true, viewOnly: false }, now), CONNECTING);
  assert.equal(linkWhy({ phase: 'failed', stale: { reason: 'reconnecting', since: null }, launches: true, viewOnly: true }, now), CONNECTING);
  // Off presence: offline with its age, grace or not; never pickable for capabilities kept.
  assert.equal(linkWhy({ phase: 'waiting', stale: { reason: 'offline', since: '2026-12-12T12:00:00Z', grace: true }, launches: true, viewOnly: false }, now), 'Offline · last seen 3d ago');
  assert.equal(linkWhy({ phase: 'unsupported', stale: { reason: 'unsupported', since: null }, launches: false, viewOnly: false }, now), CANT_LAUNCH);
  assert.equal(linkWhy({ phase: 'open', launches: true, viewOnly: false }, now), null);
  assert.equal(linkWhy({ phase: 'open', launches: false, viewOnly: true }, now), VIEW_ONLY);
  assert.equal(linkWhy({ phase: 'open', launches: false, viewOnly: false }, now), CANT_LAUNCH);
});

test('a machine only the roster keeps is offline, with its age when the roster has one', () => {
  const now = Date.parse('2026-12-15T12:00:00Z');
  const seen = rosterChoice({ id: '0123456789abcdef', name: 'Travel laptop', lastSeen: '2026-12-12T12:00:00Z' }, now);
  assert.equal(choiceLabel(seen), 'Travel laptop — Offline · last seen 3d ago');
  assert.equal(rosterChoice({ id: '0123456789abcdef' }, now).why, 'Offline');
  assert.equal(rosterChoice({ id: '0123456789abcdef' }, now).name, '01234567');
});
