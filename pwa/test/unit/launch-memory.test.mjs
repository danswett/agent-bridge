// What Launch remembers on each machine (launch-memory.js, ui.md §6.15 rule 4).
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { MEMORY_KEY, recall, remember } from '../../js/launch-memory.js';

const store = (init = {}) => {
  const m = new Map(Object.entries(init));
  return { getItem: (k) => m.get(k) ?? null, setItem: (k, v) => m.set(k, String(v)) };
};

test('choices are kept by machine, tuning by machine and agent, and never shared between machines', () => {
  const s = store();
  remember(s, 'h1', 'agent', 'claude', { label: 'Claude' });
  remember(s, 'h1', 'permissions', 'ask');
  remember(s, 'h1', 'model', 'sonnet', { agentId: 'claude' });
  remember(s, 'h1', 'model', 'gpt', { agentId: 'copilot' });
  remember(s, 'h2', 'workspace', 'docs');
  assert.deepEqual(recall(s, 'h1'), {
    workspace: undefined, agent: 'claude', agentLabel: 'Claude', permissions: 'ask',
    agents: { claude: { profile: undefined, model: 'sonnet', effort: undefined, context: undefined }, copilot: { profile: undefined, model: 'gpt', effort: undefined, context: undefined } },
  });
  assert.equal(recall(s, 'h2').agent, undefined);
  assert.equal(recall(s, 'h2').workspace, 'docs');
});

test('anything but the remembered controls is not kept, and tuning needs its agent', () => {
  const s = store();
  remember(s, 'h1', 'prompt', 'secret plan');
  remember(s, 'h1', 'fleetName', 'Q');
  remember(s, 'h1', 'effort', 'high');
  assert.equal(s.getItem(MEMORY_KEY), null);
});

test('stored data that is not what was written reads as nothing remembered', () => {
  for (const raw of ['not json', '[]', '{"h1":"x"}', '{"h1":{"agent":3,"agents":{"a":{"model":7}}}}']) {
    const r = recall(store({ [MEMORY_KEY]: raw }), 'h1');
    assert.equal(r.agent, undefined);
    assert.equal(r.agents.a?.model, undefined);
  }
});

test('the profile picked is kept by machine and agent, as the offered id only (#7711 L7e)', () => {
  const s = store();
  remember(s, 'h1', 'profile', 'work', { agentId: 'copilot', label: 'work' });
  remember(s, 'h1', 'profile', 'home', { agentId: 'claude' });
  remember(s, 'h2', 'profile', 'home');
  assert.equal(recall(s, 'h1').agents.copilot.profile, 'work');
  assert.equal(recall(s, 'h1').agents.claude.profile, 'home');
  assert.deepEqual(recall(s, 'h2').agents, {});
  assert.deepEqual(JSON.parse(s.getItem(MEMORY_KEY)).h1.agents.copilot, { profile: 'work' });
  assert.doesNotMatch(s.getItem(MEMORY_KEY), /credit|token/i);
  assert.equal(recall(store({ [MEMORY_KEY]: '{"h1":{"agents":{"a":{"profile":{"token":"x"}}}}}' }), 'h1').agents.a.profile, undefined);
});