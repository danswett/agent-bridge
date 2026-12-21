import { test } from 'node:test';
import assert from 'node:assert/strict';
import { createHash } from 'node:crypto';
import { remembered } from '../../js/ui/agent-switches-view.js';
import { AGENT_SWITCHES, AgentSwitchesControl, readSwitchResult, rolesBeside, switchArgs, switchLine } from '../../js/agent-switches.js';

const presence = [
  { id: 'me', kind: 'pwa', name: 'Phone' },
  { id: 'a'.repeat(32), kind: 'host', name: 'Desktop' },
  { id: 'b'.repeat(32), kind: 'host', name: 'Laptop' },
  { id: 'c'.repeat(32), kind: 'host', name: 'Build box' },
  { id: 'd'.repeat(32), kind: 'app', name: 'Laptop app' },
];

test('every switch is named in the signed args, and an empty role removes it', () => {
  assert.deepEqual(switchArgs({ enabled: true, launch: true, allowAllLaunch: false, endWhenIdle: true, chiefRole: ' chief ' }),
    { enabled: true, launch: true, allowAllLaunch: false, endWhenIdle: true, chiefRole: 'chief' });
  assert.deepEqual(switchArgs({ chiefRole: '' }), { enabled: false, launch: false, allowAllLaunch: false, endWhenIdle: false, chiefRole: null });
  assert.throws(() => switchArgs({ chiefRole: 'not a role' }));
});

test('a result it cannot read is a failure, never done', () => {
  assert.deepEqual(readSwitchResult({ outcome: 'done', detail: 'agents on' }), { outcome: 'done', reason: null, detail: 'agents on' });
  assert.equal(readSwitchResult({ outcome: 'Done!' }).outcome, 'failed');
  assert.equal(readSwitchResult(null).outcome, 'failed');
  assert.equal(switchLine({ phase: 'answered', result: { outcome: 'refused', detail: 'agents.restrictions is on here' } }), 'Not set: agents.restrictions is on here');
  assert.equal(switchLine({ phase: 'answered', result: readSwitchResult({ outcome: 'refused', reason: 'rate-limited' }) }), 'Not set: rate-limited');
  assert.equal(switchLine({ phase: 'answered', error: 'timed out' }), 'Not set: timed out');
});

test('one tap sends a press signed for each online host, and each host says how it went', async () => {
  const calls = [];
  const fleet = {
    async call(id, op, data) {
      const sent = await data(new Uint8Array([id.charCodeAt(0)]));
      calls.push({ id, op, sent });
      if (id.startsWith('b')) { throw new Error('unknown op'); }
      return { request: 'r', outcome: id.startsWith('a') ? 'done' : 'refused', reason: id.startsWith('a') ? null : 'needs-roster', detail: id.startsWith('a') ? 'agents on' : 'agents.restrictions is on here' };
    },
  };
  const signed = [];
  const control = new AgentSwitchesControl({
    connection: { presence }, fleet, me: 'me',
    sign: async (key, args) => { signed.push({ key: key[0], args }); return { body: `for-${key[0]}` }; },
  });
  let changes = 0;
  control.onChange(() => { changes += 1; });

  const rows = await control.setEverywhere({ enabled: true, launch: true, allowAllLaunch: true, endWhenIdle: false, chiefRole: 'chief' });

  assert.deepEqual(calls.map((c) => [c.id[0], c.op]).sort(), [['a', AGENT_SWITCHES.op], ['b', AGENT_SWITCHES.op], ['c', AGENT_SWITCHES.op]]);
  assert.ok(calls.every((c) => c.sent.command.body === `for-${c.id.charCodeAt(0)}`));
  assert.ok(signed.every((s) => s.args.chiefRole === 'chief' && s.args.endWhenIdle === false));
  const by = Object.fromEntries(rows.map((r) => [r.id[0], switchLine(r)]));
  assert.deepEqual(by, { a: 'Set: agents on', b: 'Not set: unknown op', c: 'Not set: agents.restrictions is on here' });
  assert.equal(control.pressing, false);
  assert.ok(changes >= 4);
});

test('a machine with no proven key is never sent an unsigned press', async () => {
  const control = new AgentSwitchesControl({
    connection: { presence: [presence[1]] }, me: 'me',
    fleet: { call: async (_id, _op, data) => data(null) },
    sign: async () => assert.fail('signed without a key'),
  });
  const [row] = await control.setEverywhere({ enabled: true });
  assert.equal(switchLine(row), 'Not set: not connected to that machine');
});

const CATALOG = '{"chief":{"kind":"lead","agent":"copilot","models":[{"model":"claude-opus-5.5"}]}}';

test('a role catalog goes beside each press as typed, bound by the SHA-256 the press signs', async () => {
  assert.equal(await rolesBeside('  '), null);
  const beside = await rolesBeside(` ${CATALOG} `);
  assert.deepEqual(beside, { roles: CATALOG, sha256: createHash('sha256').update(CATALOG, 'utf8').digest('hex') });
  await assert.rejects(rolesBeside('{not json'), /not valid JSON/);
  await assert.rejects(rolesBeside('[1]'), /object of roles/);

  const sent = [];
  const control = new AgentSwitchesControl({
    connection: { presence: [presence[1]] }, me: 'me',
    fleet: { call: async (_id, _op, data) => { sent.push(await data(new Uint8Array([1]))); return { outcome: 'done' }; } },
    sign: async (_key, args) => ({ args }),
  });
  await control.setEverywhere({ enabled: true, roles: CATALOG });
  assert.equal(sent[0].roles, CATALOG);
  assert.equal(sent[0].command.args.rolesSha256, beside.sha256);

  await assert.rejects(control.setEverywhere({ enabled: true, roles: '{bad' }));
  assert.equal(control.pressing, false);
  assert.equal(sent.length, 1);
});

test('a form saved under the old key keeps every choice but the idle end, which takes its new default', () => {
  const saved = { 'agent-switches': JSON.stringify({ launch: false, allowAllLaunch: false, endWhenIdle: false, chiefRole: 'lead', roles: '[]' }) };
  const storage = { getItem: (k) => saved[k] ?? null };
  assert.deepEqual(remembered(storage), { enabled: true, launch: false, allowAllLaunch: false, endWhenIdle: true, chiefRole: 'lead', roles: '[]' });
  saved['agent-switches-2'] = JSON.stringify({ endWhenIdle: false });
  assert.equal(remembered(storage).endWhenIdle, false);
});
