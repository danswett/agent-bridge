import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { fileURLToPath } from 'node:url';
import { readSession, readHello, readBackground, readQuestion, readAnswerResult } from '../../js/protocol.js';
import * as protocol from '../../js/protocol.js';
import { HostClient } from '../../js/host-client.js';
import { DemoHost } from '../../js/demo.js';
import { needsYou } from '../../js/needs-you.js';
import { sessionName } from '../../js/update.js';
import { signInBanners } from '../../js/ui/sign-in-view.js';

const here = (p) => fileURLToPath(new URL(p, import.meta.url));

test('readTitleResult accepts a string or null displayTitle and rejects a missing id', () => {
  for (const displayTitle of ['Phone plan', null]) {
    assert.deepEqual(protocol.readTitleResult({ id: 's', displayTitle }), { id: 's', displayTitle });
  }
  for (const raw of [null, [], {}, { displayTitle: 'Name' }, { id: '' }, { id: 's' }, { id: 's', displayTitle: 7 }, { id: 's', displayTitle: 'bad\nname' }]) {
    assert.equal(protocol.readTitleResult(raw), null);
  }
});

test('displayName prefers displayTitle then title then Untitled session', () => {
  assert.equal(protocol.displayName({ displayTitle: 'Phone plan', title: 'Agent title' }), 'Phone plan');
  assert.equal(protocol.displayName({ displayTitle: null, title: 'Agent title' }), 'Agent title');
  assert.equal(protocol.displayName({ displayTitle: '', title: '' }), 'Untitled session');
});

test('host display titles reach question entries, sign-in banners and update confirmations', () => {
  const session = readSession({ id: 's', title: 'Agent title', displayTitle: 'Phone plan', agent: 'copilot',
    question: { id: 'q', message: 'Choose' }, attention: { kind: 'signInNeeded', agent: 'copilot', signIn: 'phone' } });
  assert.equal(needsYou([{ hostId: 'm', session }])[0].title, 'Phone plan');
  assert.equal(signInBanners([{ hostId: 'm', sessions: [session] }])[0].sessions[0].title, 'Phone plan');
  assert.equal(sessionName(session), 'Phone plan');
});

test('setTitle sends session.title with the id and text and rejects a reply for another id', async () => {
  const sent = [], replies = [{ id: 's', displayTitle: 'Phone plan' }, { id: 's', displayTitle: null }, { id: 'other', displayTitle: 'Wrong' }, { id: 's' }];
  const transport = { send(m) { sent.push(m); queueMicrotask(() => this.onmessage({ re: m.id, ok: true, result: replies.shift() })); } };
  const client = new HostClient(transport);
  try {
    assert.deepEqual(await client.setTitle('s', 'Phone plan'), { id: 's', displayTitle: 'Phone plan' });
    assert.deepEqual(await client.setTitle('s', ''), { id: 's', displayTitle: null });
    await assert.rejects(client.setTitle('s', 'Wrong'), /result this app cannot read/);
    await assert.rejects(client.setTitle('s', 'Missing title'), /result this app cannot read/);
    assert.deepEqual(sent.map(({ op, data }) => ({ op, data })), [
      { op: 'session.title', data: { id: 's', title: 'Phone plan' } },
      { op: 'session.title', data: { id: 's', title: '' } },
      { op: 'session.title', data: { id: 's', title: 'Wrong' } },
      { op: 'session.title', data: { id: 's', title: 'Missing title' } },
    ]);
  } finally { client.close(); }
});

for (const title of ['\nName', 'Name\t', ` ${'x'.repeat(120)} `]) {
  test(`the demo refuses a raw session title invalid before trimming: ${JSON.stringify(title)}`, () => {
    const session = { id: 's', title: 'Agent title', displayTitle: 'Kept name', updatedAt: '2026-01-01T00:00:00Z' };
    const host = new DemoHost({ sessions: [session] }), frames = [];
    host.receive({ deliver: (frame) => frames.push(frame) }, { id: 'rename', op: 'session.title', data: { id: 's', title } });
    assert.equal(frames[0].ok, false);
    assert.match(frames[0].error, /1 to 120 plain-text characters/);
    assert.equal(host.sessions.get('s'), session);
    assert.equal(host.revision, 1);
  });
}

test('the demo trims valid session names, accepts the limit and clears blank input', () => {
  const host = new DemoHost({ sessions: [{ id: 's', title: 'Agent title', updatedAt: '2026-01-01T00:00:00Z' }] });
  for (const [title, displayTitle] of [[' Name ', 'Name'], ['x'.repeat(120), 'x'.repeat(120)], ['', null], [' \n\t '.repeat(40), null]]) {
    const previous = host.sessions.get('s'), frames = [];
    const transport = { subscribed: true, deliver: (frame) => frames.push(frame) };
    host.transports.add(transport);
    host.receive(transport, { id: 'rename', op: 'session.title', data: { id: 's', title } });
    host.transports.delete(transport);
    assert.deepEqual(frames.find((frame) => frame.re === 'rename'), { re: 'rename', ok: true, result: { id: 's', displayTitle } });
    const updated = host.sessions.get('s');
    assert.equal(updated.displayTitle, displayTitle);
    assert.equal(updated.title, 'Agent title');
    assert.ok(Date.parse(updated.updatedAt) > Date.parse(previous.updatedAt));
    assert.equal(frames.find((frame) => frame.ev === 'session.upsert').data.displayTitle, displayTitle);
  }
});

test('session display titles keep plain multilingual text and discard cleared or invalid overrides', () => {
  for (const displayTitle of ['A shared title', '\u00e9\u4e2d', 'x'.repeat(120)]) {
    assert.equal(readSession({ id: 's', displayTitle }).displayTitle, displayTitle);
  }
  for (const displayTitle of [null, 7, '', ' ', 'x'.repeat(121), 'bad\nname', 'bad\u200bname']) {
    const session = readSession({ id: 's', title: 'Agent title', displayTitle });
    assert.equal(session.displayTitle ?? session.title, 'Agent title');
  }
});

test('the demo fixture is the protocol\'s worked example, unchanged', () => {
  const fixture = readFileSync(here('../../fixtures/sessions-list.json'), 'utf8').replace(/\r\n/g, '\n');
  const example = readFileSync(here('../../../docs/protocol/examples/sessions-list.json'), 'utf8').replace(/\r\n/g, '\n');
  assert.equal(fixture, example);
});

test('every session in the worked example reads with its fields intact', () => {
  const { sessions } = JSON.parse(readFileSync(here('../../fixtures/sessions-list.json'), 'utf8'));
  const [copilot, claude, codex, delegating] = sessions.map(readSession);
  assert.equal(copilot.agent, 'copilot');
  assert.equal(copilot.status, 'waiting');
  assert.equal(copilot.question.fields.length, 5);
  assert.deepEqual(copilot.question.fields.map((f) => f.type), ['choice', 'multi', 'boolean', 'text', 'number']);
  assert.equal(copilot.question.fields[1].options[0].label, 'host', 'an option without a label shows its value');
  assert.equal(claude.activity.currentTool.name, 'Bash');
  assert.equal(codex.status, 'idle');
  assert.equal(codex.activity.background, null);
  assert.equal(delegating.status, 'idle');
  assert.deepEqual(delegating.activity.background, { agents: 2, shells: 1 });
});

test('background is read tolerantly: anything but whole counts above zero is none, and none at all is absent', () => {
  assert.deepEqual(readBackground({ agents: 1, shells: 0 }), { agents: 1, shells: 0 });
  assert.deepEqual(readBackground({ shells: 3, extra: true }), { agents: 0, shells: 3 });
  assert.deepEqual(readBackground({ agents: -2, shells: 1.5 }), null);
  assert.deepEqual(readBackground({ agents: '2', shells: Infinity }), null);
  assert.equal(readBackground({ agents: 0, shells: 0 }), null);
  assert.equal(readBackground([1, 2]), null);
  assert.equal(readBackground(undefined), null);
  assert.equal(readSession({ id: 'x', activity: { background: 'lots' } }).activity.background, null);
});

test('sub-agents are read tolerantly: unknown kinds are tasks, unknown statuses idle, and an outcome only on a finished one', () => {
  const s = readSession({
    id: 'x',
    subagents: [
      { id: 'a', kind: 'background', name: 'Run the suite', status: 'working', outcome: 'failed' },
      { id: 'b', parent: 'a', kind: 'swarm', status: 'sleeping' },
      { id: 'c', kind: 'task', status: 'ended', outcome: 'exploded' },
      { name: 'no id' }, 'junk',
    ],
    subagentsMore: 3,
    waitingOn: 'a',
    question: { id: 'q', agent: 'a' },
  });
  const pick = ({ id, parent, kind, name, status, outcome }) => ({ id, parent, kind, name, status, outcome });
  assert.deepEqual(s.subagents.map(pick), [
    { id: 'a', parent: null, kind: 'background', name: 'Run the suite', status: 'working', outcome: null },
    { id: 'b', parent: 'a', kind: 'task', name: null, status: 'idle', outcome: null },
    { id: 'c', parent: null, kind: 'task', name: null, status: 'ended', outcome: 'done' },
  ]);
  assert.deepEqual([s.subagentsMore, s.waitingOn, s.question.agent], [3, 'a', 'a']);
  // A host that lists none sends none: absent, not an empty list.
  const none = readSession({ id: 'y', subagentsMore: -1, waitingOn: 4, question: { id: 'q', agent: {} } });
  assert.deepEqual([none.subagents, none.subagentsMore, none.waitingOn, none.question.agent], [null, 0, null, null]);
});

test('absent prompt provenance remains distinct from explicit person, and an unknown sender is still not theirs', () => {
  const from = (v) => readSession({ id: 'x', activity: { userMessage: 'hi', userMessageFrom: v, userMessageLabel: '4' } }).activity.userMessageFrom;
  // An older host sends no userMessageFrom at all (#489).
  assert.equal(readSession({ id: 'x', activity: { userMessage: 'hi' } }).activity.userMessageFrom, null);
  assert.deepEqual([from('person'), from('schedule'), from('agent'), from('other')], ['person', 'schedule', 'agent', 'other']);
  assert.deepEqual([from(undefined), from(null)], [null, null]);
  // Text this client doesn't know, empty text too, is still a sender that isn't the person.
  assert.deepEqual([from(''), from('cron')], ['other', 'other']);
  // A sender that isn't text is refused with the whole activity, as the host's reader does
  // (v1-sessions.md, strict): the session keeps an empty one, so no prompt shows, never as theirs.
  for (const v of [4, true, {}, ['schedule']]) {
    const a = readSession({ id: 'x', activity: { userMessage: 'hi', userMessageFrom: v, response: 'Done.', turnCount: 3 } }).activity;
    assert.deepEqual([a.userMessage, a.response, a.turnCount, a.userMessageFrom], [null, null, null, null], JSON.stringify(v));
  }
  assert.equal(readSession({ id: 'x', activity: { userMessageLabel: 4 } }).activity.userMessageLabel, null);
  assert.equal(readSession({ id: 'x', activity: { userMessageLabel: '4' } }).activity.userMessageLabel, '4');
});

test('a session is the person\'s unless the host says an agent drives it, and only then has a principal', () => {
  // An older host sends no driver at all.
  assert.deepEqual([readSession({ id: 'x' }).driver, readSession({ id: 'x' }).driverPrincipal], ['person', null]);
  assert.equal(readSession({ id: 'x', driver: 'robot' }).driver, 'person');
  assert.equal(readSession({ id: 'x', driver: 3 }).driver, 'person');
  const agent = readSession({ id: 'x', driver: 'agent', driverPrincipal: 'homeassistant:0f1e2d3c' });
  assert.deepEqual([agent.driver, agent.driverPrincipal], ['agent', 'homeassistant:0f1e2d3c']);
  assert.equal(readSession({ id: 'x', driver: 'person', driverPrincipal: 'homeassistant:0f1e2d3c' }).driverPrincipal, null);
  assert.equal(readSession({ id: 'x', driver: 'agent', driverPrincipal: 7 }).driverPrincipal, null);
});

test('unknown enum values read as the C# reader reads them', () => {
  const s = readSession({
    id: 'x', agent: 'gemini', status: 'thinking', updatedAt: '',
    activity: { currentTool: { id: 't', name: 'n', status: 'queued' }, history: [{ id: 'h', name: 'n', status: 'cancelled' }] },
    question: { id: 'q', kind: 'wizard', message: 'm', fields: [{ name: 'f', type: 'date' }] },
  });
  assert.equal(s.agent, 'unknown');
  assert.equal(s.status, 'idle');
  assert.equal(s.activity.currentTool.status, 'done');
  assert.equal(s.activity.history[0].status, 'done');
  assert.equal(s.question.kind, 'form');
  assert.equal(s.question.fields[0].type, 'text');
});

test('fields of the wrong type read as absent, and unknown fields are dropped', () => {
  const s = readSession({ id: 'x', title: { html: '<b>' }, processId: 'NaN', extra: 1, activity: { response: 5, turnCount: '3' }, question: { id: 'q', truncated: 'yes', fields: 'none' } });
  assert.equal(s.title, null);
  assert.equal(s.processId, null);
  assert.equal(s.activity.response, null);
  assert.equal(s.activity.turnCount, null);
  assert.equal(s.question.truncated, false);
  assert.deepEqual(s.question.fields, []);
  assert.equal('extra' in s, false);
});

test('a session without an id cannot be filed and reads as null', () => {
  assert.equal(readSession({ title: 'x' }), null);
  assert.equal(readSession(null), null);
  assert.equal(readSession([]), null);
});

test('host roster facts retain explicit outcomes and a present machine identity must be text', () => {
  assert.equal(readSession({ id: 'x', machine: 4 }), null);
  const facts = {
    machine: 'host-id', owner: { state: 'known', principal: 'fixture-agent' },
    pr: { state: 'known', number: 42 }, finished: { state: 'known', value: false },
  };
  const read = readSession({ id: 'x', ...facts });
  for (const [field, value] of Object.entries(facts)) { assert.deepEqual(read[field], value); }
  const unknown = readSession({ id: 'x', owner: { state: 'future' }, pr: { state: 'none' } });
  assert.deepEqual([unknown.owner, unknown.pr], [{ state: 'unknown' }, { state: 'none' }]);
  assert.equal('machine' in readSession({ id: 'x' }), false);
});

test('a truncated question is read as truncated', () => {
  assert.equal(readSession({ id: 'x', question: { id: 'q', message: 'm', fields: [], truncated: true } }).question.truncated, true);
});

test('hello keeps only string capabilities', () => {
  const h = readHello({ protocol: 1, machine: { name: 'M' }, capabilities: ['sessions.read', 3, null] });
  assert.deepEqual(h.capabilities, ['sessions.read']);
  assert.equal(h.machine.name, 'M');
  assert.equal(h.machine.readOnly, null);
});

test('hello carries why a machine is read-only, when it says', () => {
  assert.equal(readHello({ protocol: 1, machine: { readOnly: 'agent-ha-bridge is running for this user' }, capabilities: [] }).machine.readOnly, 'agent-ha-bridge is running for this user');
  assert.equal(readHello({ protocol: 1, machine: { readOnly: 7 }, capabilities: [] }).machine.readOnly, null);
});

test('Other the machine cannot send yet is read only by a reason this app knows, and never beside an Other offered', () => {
  const field = (extra) => readQuestion({ id: 'q', kind: 'form', message: 'm', fields: [{ name: 'f', type: 'choice', options: [{ value: 'a' }], ...extra }] }).fields[0];
  assert.equal(field({ otherUnavailable: 'otherNotSendable' }).otherUnavailable, 'otherNotSendable');
  assert.equal(field({ otherUnavailable: 'somethingNewer' }).otherUnavailable, null);
  assert.equal(field({ otherUnavailable: 'otherNotSendable', allowOther: true }).otherUnavailable, null);
  assert.equal(readAnswerResult({ outcome: 'refused', reason: 'r', code: 'otherNotSendable' }).code, 'otherNotSendable');
  assert.equal(readAnswerResult({ outcome: 'refused', reason: 'r', code: 'somethingNewer' }).code, undefined);
  assert.equal(readAnswerResult({ outcome: 'delivered', code: 'otherNotSendable' }).code, undefined);
});

test('A stale answer keeps the form reset code, which is said only on a stale answer and never on a field', () => {
  const field = (extra) => readQuestion({ id: 'q', kind: 'form', message: 'm', fields: [{ name: 'f', type: 'choice', options: [{ value: 'a' }], ...extra }] }).fields[0];
  assert.equal(readAnswerResult({ outcome: 'stale', reason: 'r', code: 'formReset' }).code, 'formReset');
  assert.equal(readAnswerResult({ outcome: 'stale', reason: 'r', code: 'otherNotSendable' }).code, undefined);
  assert.equal(readAnswerResult({ outcome: 'refused', reason: 'r', code: 'formReset' }).code, undefined);
  assert.equal(readAnswerResult({ outcome: 'unconfirmed', reason: 'r', code: 'formReset' }).code, undefined);
  assert.equal(field({ otherUnavailable: 'formReset' }).otherUnavailable, null);
});

// Owner P1 (Dec 12): the phone shows a delivered message's words, not the [ab:from=...] header the host typed before them.
test('a delivered message and prompt read as their words without the delivery header', () => {
  const header = (id, from = 'owner:me') => `[ab:from=${from}|id=${id}|seq=u1|at=2026-12-12T16:55:51-08:00|pri=urgent|n=15] `;
  const one = `${header('r-1')}fix the build`;
  const two = `${header('r-2', 'agent:a-1 (Builder)')}done`;
  assert.equal(protocol.forDisplay(one), 'fix the build');
  assert.equal(protocol.forDisplay(`${one}\n\n${two}`), 'fix the build\n\ndone');
  assert.equal(protocol.forDisplay(`${header('r-1')}(${header('r-0').slice(1)}fix the build`), 'fix the build');
  assert.equal(protocol.forDisplay('see [ab:from=owner:x] in the log'), 'see [ab:from=owner:x] in the log');
  const notOne = '[ab:from=owner:me|id=r-1|seq=u1|at=tomorrow|pri=urgent|n=15] hi';
  assert.equal(protocol.forDisplay(notOne), notOne);
  assert.equal(readSession({ id: 's', activity: { userMessage: one } }).activity.userMessage, 'fix the build');
  assert.equal(protocol.readPrompt({ text: one }).text, 'fix the build');
  // Whitespace as .NET reads it, so the phone and Windows show the same words: U+0085 is space, U+FEFF is not.
  assert.equal(protocol.forDisplay('\u0085' + one), 'fix the build');
  assert.equal(protocol.forDisplay(one + '\uFEFF'), 'fix the build\uFEFF');
});