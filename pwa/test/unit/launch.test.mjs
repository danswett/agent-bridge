import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import vm from 'node:vm';
import * as launch from '../../js/launch.js';
import * as follow from '../../js/launch-follow.js';
import * as memory from '../../js/launch-memory.js';
import { ago } from '../../js/ui/time.js';
import { LINGER_READ_MS } from '../../js/ui/receipt.js';
import { LaunchService } from '../../js/launch-service.js';
import { HostClient, HostError } from '../../js/host-client.js';
import { approveRoute, checkLaunch, classifyRefusal, flattenPrompt, readLaunchOptions, readLaunchResult, readTrustResult, suggestFleetName, FLEET_NAME, MAX_PROMPT } from '../../js/launch.js';
import { describeLaunch, describeTrust, launchPending, RESUMABLE_INCOMPLETE_NOTE, resumableIncompleteNote } from '../../js/ui/launch-view.js';

const flush = () => new Promise((r) => setImmediate(r));
const REQUEST = '2b6e1f0a-7c3d-4e5f-8a9b-0c1d2e3f4a5b';

// A HostClient stand-in: each launch() call waits for the test to settle it.
function fakeClient() {
  const c = {
    closed: false,
    calls: [],
    launch(data) { return new Promise((resolve, reject) => { c.calls.push({ data, resolve, reject }); }); },
    last() { return c.calls[c.calls.length - 1]; },
  };
  return c;
}

function setup() {
  let n = 0;
  const conn = { client: fakeClient(), hostId: 'h1' };
  const service = new LaunchService({ current: () => conn.client && { client: conn.client, hostId: conn.hostId }, uuid: () => `r${++n}`, retryMs: 5 });
  const press = (launch = { agent: 'copilot', workspace: 'Bridge', prompt: 'hi' }) => service.submit({ hostId: 'h1', launch });
  return { conn, service, press };
}

test('a launch is sent once with its request, and a second press while it is on its way sends nothing', async () => {
  const { conn, service, press } = setup();
  press();
  press({ agent: 'codex', workspace: 'Other' });
  assert.deepEqual(conn.client.calls.map((c) => c.data), [{ agent: 'copilot', workspace: 'Bridge', prompt: 'hi', request: 'r1' }]);
  conn.client.last().resolve(readLaunchResult({ outcome: 'started', session: 's9', launched: { agent: 'copilot', workspace: 'Bridge', cwd: 'C:\\b', worktree: true } }));
  await flush();
  const e = service.get('h1');
  assert.equal(e.outcome, 'started');
  assert.equal(e.detail.session, 's9');
  assert.equal(e.detail.launched.worktree, true);
});

test('a launch whose response is lost is resent with the same request, so the machine starts it at most once', async () => {
  const { conn, service, press } = setup();
  press();
  conn.client.last().reject(new HostError('session.launch', 'timed out'));
  await new Promise((r) => setTimeout(r, 20));
  assert.deepEqual(conn.client.calls.map((c) => c.data.request), ['r1', 'r1']);
  conn.client.last().resolve(readLaunchResult({ outcome: 'started', session: 's9' }));
  await flush();
  assert.equal(service.get('h1').outcome, 'started');
});

test('busy on a resend is the launch\'s own outcome, shown rather than resent, since a host returns the first copy\'s outcome to a repeat', async () => {
  const { conn, service, press } = setup();
  press();
  conn.client.last().reject(new HostError('session.launch', 'timed out'));
  await new Promise((r) => setTimeout(r, 20));
  conn.client.last().resolve(readLaunchResult({ outcome: 'busy', reason: 'a session is waiting at its trust prompt' }));
  await new Promise((r) => setTimeout(r, 20));
  assert.equal(conn.client.calls.length, 2);
  assert.equal(service.get('h1').outcome, 'busy');
});

test('a press after any outcome is a new launch with a new request', async () => {
  const { conn, service, press } = setup();
  press();
  conn.client.last().resolve(readLaunchResult({ outcome: 'started', session: 's9' }));
  await flush();
  press();
  assert.equal(conn.client.last().data.request, 'r2');
  assert.equal(service.get('h1').state, 'sending');
});

test('the host client asks for launch.options and sends session.launch, reading what comes back', async () => {
  const sent = [];
  const t = { send(m) { sent.push(m); return Promise.resolve(); }, close() {}, onmessage: null, onclose: null };
  const client = new HostClient(t, { timeoutMs: 1000 });
  const o = client.launchOptions();
  await flush();
  assert.equal(sent[0].op, 'launch.options');
  t.onmessage({ re: sent[0].id, ok: true, result: { agents: [{ id: 'copilot', label: 'Copilot', kind: 'copilot', models: ['m1'] }], workspaces: [{ label: 'B', path: 'C:\\b' }], defaults: { agent: 'copilot', workspace: 'B' } } });
  assert.equal((await o).agents[0].models[0], 'm1');
  const p = client.launch({ request: REQUEST, agent: 'copilot' });
  await flush();
  assert.equal(sent[1].op, 'session.launch');
  t.onmessage({ re: sent[1].id, ok: true, result: { outcome: 'started', session: 's1' } });
  assert.equal((await p).session, 's1');
});

test('an outcome from a newer host reads as unconfirmed, never as refused, since something may have started', () => {
  assert.equal(readLaunchResult({ outcome: 'queued' }).outcome, 'unconfirmed');
  assert.equal(readLaunchResult(null).outcome, 'unconfirmed');
  assert.equal(readLaunchResult({ outcome: 'refused', reason: 'no' }).outcome, 'refused');
});

test('launch options leave out launchers this app does not know and anything unreadable, and fall back to what is offered', () => {
  const o = readLaunchOptions({
    agents: [
      { id: 'gemini', label: 'Gemini', kind: 'gemini' },
      { id: 'codex', label: 'Codex', kind: 'codex', models: ['a', 'a', 7, ''], needsPrompt: true },
      { id: 'agency', label: 'Agency', kind: 'copilot', profiles: ['home'], defaults: { profile: 'home', model: 3 } },
    ],
    workspaces: [{ label: 'B', path: 'C:\\b', isolate: true }, { path: 'no label' }],
    resumable: [{ id: 'x', agent: 'copilot', launcher: 'agency', title: 'T' }, { id: 'y', launcher: 'gemini' }],
    defaults: { agent: 'gemini', workspace: 'gone', permissions: 'yolo' },
  });
  assert.deepEqual(o.agents.map((a) => a.id), ['codex', 'agency']);
  assert.deepEqual(o.agents[0].models, ['a']);
  assert.equal(o.agents[0].needsPrompt, true);
  assert.equal(o.agents[0].profiles, null);
  assert.deepEqual(o.agents[1].profiles, ['home']);
  assert.equal(o.agents[1].defaults.model, null);
  assert.deepEqual(o.workspaces, [{ label: 'B', path: 'C:\\b', isolate: true }]);
  assert.deepEqual(o.resumable.map((r) => r.id), ['x']);
  assert.deepEqual(o.defaults, { agent: 'codex', workspace: 'B', permissions: 'ask' });
  assert.equal(readLaunchOptions(undefined).defaults.agent, null);
  assert.equal(o.headless, null);
  assert.equal(readLaunchOptions({ headless: true }).headless, true);
  assert.equal(o.version, undefined);
  assert.equal(readLaunchOptions({ version: 4 }).version, 4);
  assert.equal(readLaunchOptions({ version: '4' }).version, undefined);
  assert.equal(readLaunchOptions({ headless: false }).headless, false);
  assert.equal(readLaunchOptions({ headless: 'true' }).headless, null);
  assert.equal(o.headlessForms, null);
  assert.equal(readLaunchOptions({ headless: true, headlessForms: false }).headlessForms, false);
  for (const raw of [true, 'false', 0]) { assert.equal(readLaunchOptions({ headless: true, headlessForms: raw }).headlessForms, null); }
  // #8558: the permissions a headless launch needs, as the machine says them.
  assert.equal(o.headlessPermissions, null);
  assert.equal(readLaunchOptions({ headless: true, headlessPermissions: 'allowAll' }).headlessPermissions, 'allowAll');
  assert.deepEqual([o.agents[0].headless, o.agents[0].plan], [false, false]);
  const codex = readLaunchOptions({ agents: [{ id: 'codex', label: 'Codex', kind: 'codex', headless: true, plan: true }, { id: 'copilot', label: 'Copilot', kind: 'copilot', headless: 'yes', plan: 1 }] }).agents;
  assert.deepEqual(codex.map((a) => [a.headless, a.plan]), [[true, true], [false, false]]);
});

test('launch options keep well-formed resumable omissions without requiring a known reason', () => {
  for (const reason of ['deadline', 'a future reason', undefined]) {
    const raw = { omitted: 2, reason, title: 'private title', path: 'private path' };
    assert.deepEqual(readLaunchOptions({ resumableIncomplete: raw }).resumableIncomplete,
      { omitted: 2, reason: reason ?? null });
  }
});

test('the incomplete resumable notice matches the shared client wording', () => {
  assert.equal(RESUMABLE_INCOMPLETE_NOTE, "Some sessions weren't checked in time. Reload choices to try again.");
});

test('an unreadable ownership store says running sessions could not be checked', () => {
  assert.equal(resumableIncompleteNote('unreadable: IOException'), "Can't check running sessions: IOException. Reload choices to try again.");
  // #8484 review: a bare type name of any length is shown, as the host sends it uncut.
  const long = `${'Long'.repeat(30)}Exception`;
  assert.equal(resumableIncompleteNote(`unreadable: ${long}`), `Can't check running sessions: ${long}. Reload choices to try again.`);
  // #8484 review: a cause that is not a bare type name may carry a path or message, so it is never shown.
  for (const other of ['deadline', 'unreadable: ', null, undefined, 'x unreadable: y', 'unreadable: C:\\Users\\me\\inbox.db is locked', 'unreadable: IO Exception']) {
    assert.equal(resumableIncompleteNote(other), RESUMABLE_INCOMPLETE_NOTE);
  }
});

test('launch options drop absent or malformed resumable omissions', () => {
  const olderHost = readLaunchOptions({});
  assert.equal(Object.hasOwn(olderHost, 'resumableIncomplete'), false);
  for (const raw of [
    undefined, null, false, 1, 'deadline', [], {}, { reason: 'deadline' },
    { omitted: 0 }, { omitted: -1 }, { omitted: 1.5 }, { omitted: '2' },
    { omitted: true }, { omitted: NaN }, { omitted: Infinity },
    { omitted: Number.MAX_SAFE_INTEGER + 1 },
  ]) {
    assert.deepEqual(readLaunchOptions({ resumableIncomplete: raw }), olderHost);
  }
});

// #9660 review: the host reads assignment numbers as Int32, so a larger one is refused here, not approved and then refused there.
test('an assignment number past Int32 is refused before it is sent', () => {
  const claimed = (prs) => checkLaunch({ agent: 'copilot', workspace: 'B', claim: '#9062', displayRole: 'builder',
    assignment: { project: 'slipgates', repository: 'danswett/agent-bridge', workItems: [9062], prs } });
  assert.equal(claimed([2147483647]), null);
  assert.match(claimed([2147483648]), /assignment holds ids only/);
});

test('a launch the machine would refuse is caught before it is sent, in the machine\'s words', () => {
  assert.equal(checkLaunch({ agent: 'copilot', workspace: 'B', prompt: 'hello' }), null);
  assert.equal(checkLaunch({ agent: 'copilot', resume: 'x', prompt: '' }), null);
  assert.match(checkLaunch({ agent: 'gemini' }), /unknown agent 'gemini'/);
  assert.equal(checkLaunch({ agent: 'copilot', workspace: 'B', headless: true }), null);
  for (const l of [{ agent: 'claude' }, { resume: 'x' }, { transfer: {} }, { oneShot: true }]) {
    assert.match(checkLaunch({ agent: 'copilot', workspace: 'B', headless: true, ...l }), /headless is only for an explicit new copilot or codex session/);
  }
  // #8288 row 11: attachments go with a headless launch's first prompt only for a kind whose keeper sends them; any other is refused by name.
  assert.equal(checkLaunch({ agent: 'copilot', workspace: 'B', headless: true, attachments: [{ id: REQUEST }] }), null);
  assert.equal(checkLaunch({ agent: 'codex', workspace: 'B', headless: true, attachments: [{ id: REQUEST }] }), "headless codex can't take attachments yet");
  assert.equal(checkLaunch({ agent: 'codex', workspace: 'B', headless: true, plan: true }), null);
  for (const l of [{ agent: 'codex' }, { agent: 'copilot', headless: true }, { agent: 'codex', headless: false }]) {
    assert.equal(checkLaunch({ workspace: 'B', plan: true, ...l }), 'plan is only for a headless codex session');
  }
  assert.match(checkLaunch({ workspace: 'B', resume: 'x' }), /not both/);
  assert.match(checkLaunch({ workspace: 'B', permissions: 'yolo' }), /unknown permissions/);
  assert.match(checkLaunch({ workspace: 'B', model: '--yolo' }), /not a model/);
  assert.equal(checkLaunch({ workspace: 'B', model: '', effort: 'high', context: 'claude-opus-4.6[1m]' }), null);
  assert.match(checkLaunch({ workspace: 'B', prompt: '  /clear' }), /cannot start with \//);
  assert.match(checkLaunch({ workspace: 'B', prompt: '\n!rm -rf' }), /cannot start with !/);
  assert.match(checkLaunch({ workspace: 'B', prompt: 'x'.repeat(MAX_PROMPT + 1) }), /longer than 16 KiB/);
  assert.equal(checkLaunch({ workspace: 'B', prompt: 'x'.repeat(MAX_PROMPT) }), null);
  assert.match(checkLaunch({ workspace: 'B\u0007' }), /control characters/);
  assert.match(checkLaunch({ workspace: 'B', attachments: [{ id: 'nope' }] }), /UUID/);
  assert.match(checkLaunch({ workspace: 'B', attachments: [{ id: REQUEST }, { id: REQUEST.toUpperCase() }] }), /twice/);
  assert.equal(checkLaunch({ workspace: 'B', fleetName: 'SG Headless 1' }), null);
  assert.equal(checkLaunch({ resume: 'x', fleetName: 'SG Headless 1' }), 'fleetName is only for a new session');
});

test('a transfer is refused in the host\'s words for its source, session or missing command', () => {
  const transfer = { from: '3f9a2c71b0de4a5f8c6d7e8f9a0b1c2d', session: REQUEST, command: { body: 'a', by: 'b', mac: 'c' } };
  const check = (changes) => checkLaunch({ workspace: 'B', transfer: { ...transfer, ...changes } });
  assert.equal(check({}), null);
  assert.equal(check({ session: REQUEST.toUpperCase() }), null);
  for (const from of [undefined, null, '', 'not-a-device', transfer.from.toUpperCase(), `${transfer.from}\n`, 1]) {
    assert.equal(check({ from }), 'transfer.from must be the device id of the machine the session is on');
  }
  for (const session of [undefined, null, '', 'not-a-uuid', REQUEST.replaceAll('-', ''), 1]) {
    assert.equal(check({ session }), 'transfer.session must be the UUID of a session on that machine');
  }
  for (const command of [undefined, null]) {
    assert.equal(check({ command }), 'transfer.command is missing: a transfer needs a command signed by the device asking for it');
  }
});

test('a transfer command takes only nonempty base64url parts within the host\'s limits', () => {
  const command = { body: 'a-_0'.repeat(512), by: 'B'.repeat(96), mac: 'c'.repeat(64) };
  const check = (command) => checkLaunch({ workspace: 'B', transfer: { from: '3f9a2c71b0de4a5f8c6d7e8f9a0b1c2d', session: REQUEST, command } });
  assert.equal(check(command), null);
  for (const name of ['body', 'by', 'mac']) {
    for (const value of [undefined, null, '', 1, 'a=', 'a+', 'a/', 'a\n', 'a b', 'é', `${command[name]}a`]) {
      assert.equal(check({ ...command, [name]: value }), 'the signed command is malformed', `${name}: ${JSON.stringify(value)}`);
    }
  }
  assert.equal(check({}), 'the signed command is malformed');
});

test('a transfer keeps the host\'s refusal order for workspace and resume', () => {
  assert.equal(checkLaunch({ transfer: {} }), 'a session from another machine has no folder here; name the workspace it opens in');
  assert.equal(checkLaunch({ resume: REQUEST, transfer: {} }), 'a transferred session is brought from another machine; name a session to resume or one to transfer, not both');
  assert.equal(checkLaunch({ workspace: '', transfer: {} }), 'transfer.from must be the device id of the machine the session is on');
});

test('a prompt reaches the agent on one line, as the machine flattens it', () => {
  assert.equal(flattenPrompt('  first\nsecond\u2028third\t '), 'first second third');
  assert.equal(flattenPrompt(undefined), '');
});

test('what a launch says matches its outcome, and a started session says where it went', () => {
  const done = (outcome, extra = {}) => ({ state: 'done', outcome, ...extra });
  assert.deepEqual(describeLaunch(done('started', { detail: { session: 's1', launched: { worktree: true } } })), { text: 'Session started in a new worktree.', tone: 'ok' });
  // A start whose session is not known has no card to open: it says where to find it (#973).
  assert.equal(describeLaunch(done('started', { detail: { launched: { worktree: true } } })).text, 'Session started in a new worktree. Open it from the list.');
  assert.equal(describeLaunch(done('started'), { session: null }).text, 'Session started. Open it from the list.');
  assert.equal(describeLaunch(done('started'), { session: 's1' }).text, 'Session started.');
  assert.equal(describeLaunch(done('unconfirmed', { reason: 'it is asking whether to trust its folder; answer that at the machine' })).tone, 'warn');
  assert.match(describeLaunch(done('busy', { reason: 'a session is waiting at its trust prompt' })).text, /^Not launched: a session is waiting at its trust prompt\. Try again/);
  // Chief S54 (Dec 18): a session still running headless, in plain words; a host from before sends the code alone, without the session.
  // #8484 review: through the decoder, as the wire reply reaches the view, so the code survives it.
  const headless = { outcome: 'refused', reason: 'This session is still running headless. Open it instead.', code: 'unsupported:console-retired', session: 's1' };
  assert.equal(readLaunchResult(headless).code, 'unsupported:console-retired');
  assert.deepEqual(describeLaunch(done('refused', { reason: headless.reason, detail: readLaunchResult(headless) })),
    { text: 'This session is still running headless. Open it instead.', tone: 'warn' });
  // #8484 review: an older host sent the code alone for a stale row or an unreadable store too, so it does not say the session runs.
  assert.deepEqual(describeLaunch(done('refused', { reason: 'unsupported:console-retired' })),
    { text: "Couldn't resume this session. If it's still in the session list, open it from there.", tone: 'warn' });
  // #8484 review: only the reply's own session says it runs, never one the caller knows from elsewhere.
  assert.deepEqual(describeLaunch(done('refused', { reason: 'unsupported:console-retired' }), { session: 's1' }),
    { text: "Couldn't resume this session. If it's still in the session list, open it from there.", tone: 'warn' });
  assert.equal(describeLaunch(done('failed', { reason: 'it exited' })).tone, 'bad');
});

// #7712: a refusal in the person's words, read from the host's code or its fixed phrasing.
test('a refusal or failure says what it was and what to do next', () => {
  const done = (outcome, reason, code) => ({ state: 'done', outcome, reason, detail: code ? { code } : {}, answer: { agent: 'copilot' } });
  const on = { machineName: 'Desk' };
  for (const [reason, code, text] of [
    ["model not offered by Desk: 'gpt-x' for Copilot; it offers a, b", null, "Not launched: Desk doesn't offer gpt-x."],
    ['workspace not offered by Desk; it offers a', null, "Not launched: Desk doesn't offer that workspace."],
    ["Unknown effort 'max' for Copilot; it offers low", null, "Not launched: Desk doesn't offer max."],
    ['launching is turned off on this machine', 'kill-switch', "Desk isn't taking launches: launching is turned off on this machine."],
    ['the prompt names a file', 'bad-argument', 'Not launched: the prompt names a file.'],
    [null, null, 'Not launched: Desk gave no reason. Nothing was started.'],
  ]) { assert.deepEqual(describeLaunch(done('refused', reason, code), on), { text, tone: 'bad' }); }
  // The next step goes with it, as the form says it: a refresh that fails after it leaves nothing else to say so.
  const noFolder = done('refused', 'no workspace is approved on this machine yet; approve one at the machine');
  assert.equal(describeLaunch(noFolder, on).text, 'Not launched: no approved folder on Desk. At Desk, run: agent-bridge-host workspace add <folder>.');
  assert.equal(describeLaunch(noFolder, { ...on, os: 'windows' }).text, `Not launched: no approved folder on Desk. ${approveRoute('Desk', 'windows').replace(/^./, (c) => c.toUpperCase())}.`);
  assert.deepEqual(classifyRefusal("profile not offered by Desk: 'p' for Copilot; it offers q"), { kind: 'notOffered', control: 'profile', value: 'p' });
  // A machine name with " for " in it cannot swallow the value; a workspace refusal names none.
  assert.deepEqual(classifyRefusal("model not offered by Desk for development: 'gpt-x' for Copilot; it offers a"), { kind: 'notOffered', control: 'model', value: 'gpt-x' });
  assert.deepEqual(classifyRefusal("model not offered by Desk for development: 'gpt-x'; it offers a"), { kind: 'notOffered', control: 'model', value: 'gpt-x' });
  assert.deepEqual(classifyRefusal('workspace not offered by Desk for development for Copilot; it offers a'), { kind: 'notOffered', control: 'workspace', value: null });
  assert.deepEqual(classifyRefusal("Unknown workspace 'foo'"), { kind: 'notOffered', control: 'workspace', value: null });
  assert.equal(describeLaunch(done('failed', 'not found', 'executableNotFound'), { ...on, agentLabel: 'Copilot' }).text, "Couldn't start Copilot: it isn't installed where Desk looks.");
  assert.equal(describeLaunch(done('failed', 'it exited'), on).text, "Couldn't start copilot: it exited.");
  assert.equal(describeLaunch(done('unconfirmed', null), on).text, 'Not confirmed whether the session started. Check Desk before launching again.');
  assert.equal(describeLaunch({ state: 'waiting' }, { machineName: 'Desk' }).tone, 'progress');
  assert.match(describeLaunch({ state: 'sending' }, { machineName: 'Desk' }).text, /on Desk/);
});

test('a busy reason keeps host advice once and adds advice only when absent', () => {
  for (const [reason, text] of [
    ['Busy: Codex in X is waiting for a person to answer whether to trust that folder, so nothing was launched. Try again in a couple of minutes.', 'Busy: Codex in X is waiting for a person to answer whether to trust that folder, so nothing was launched. Try again in a couple of minutes.'],
    ['Held: discovery is waiting. Try again in a minute or two.', 'Held: discovery is waiting. Try again in a minute or two.'],
    ['the host is preparing a departure', 'Not launched: the host is preparing a departure. Try again in a moment.'],
    ['Busy: another launch is running', 'Busy: another launch is running. Try again in a moment.'],
    ['the host is busy. TRY AGAIN later!', 'Not launched: the host is busy. TRY AGAIN later!'],
    [null, 'Not launched: the machine is busy with another launch. Try again in a moment.'],
    ['', 'Not launched: the machine is busy with another launch. Try again in a moment.'],
  ]) {
    assert.deepEqual(describeLaunch({ state: 'done', outcome: 'busy', reason }), { text, tone: 'warn' });
  }
});

test('a resume the machine holds back while its discovery is held shows the waiting form, and another busy launch does not', () => {
  const held = 'Held: session discovery is waiting on an unrecognised copilot process (pid 4120), so whether that session is still running cannot be told yet. Try again in a minute or two.';
  const done = (answer, reason) => ({ state: 'done', outcome: 'busy', answer, reason });
  assert.deepEqual(describeLaunch(done({ resume: 's1' }, held), { machineName: 'Desk' }), { text: 'Desk is still finding its sessions. Try Launch again in a moment.', tone: 'progress' });
  assert.deepEqual(describeLaunch(done({ workspace: 'B' }, held), { machineName: 'Desk' }), { text: held, tone: 'warn' });
  assert.match(describeLaunch(done({ resume: 's1' }, 'another launch is running'), { machineName: 'Desk' }).text, /^Not launched: another launch/);
});

test('a resume refused as held is drawn as waiting but the launch region is not busy, as it is done and nothing retries it', () => {
  const held = { state: 'done', outcome: 'busy', answer: { resume: 's1' }, reason: 'Held: discovery is held' };
  assert.equal(describeLaunch(held, { machineName: 'Desk' }).tone, 'progress');
  assert.equal(launchPending(held), false);
  assert.equal(launchPending({ state: 'sending' }), true);
  assert.equal(launchPending({ state: 'waiting' }), true);
  assert.equal(launchPending(null), false);
});

test('a folder-trust question is read whole from options and from a launch it met, and nothing unreadable is shown', () => {
  const q = { id: 'q1', agent: 'codex', kind: 'codex', label: 'Codex', workspace: 'Bridge', folder: 'C:\\Users\\me\\repos\\bridge\\web', root: 'c:\\users\\me\\repos\\bridge', rootNote: 'Note: …root:', warning: 'Trust this folder? …', askedAt: '2026-10-31T16:31:30Z', answerable: true };
  const o = readLaunchOptions({ agents: [], workspaces: [], resumable: [], defaults: {}, trust: [q, { id: 'no folder' }, 'junk'] });
  assert.deepEqual(o.trust, [{ ...q, atMachine: null }]);
  assert.deepEqual(readLaunchOptions({}).trust, []);
  const r = readLaunchResult({ outcome: 'busy', reason: 'Busy: …', trust: { ...q, answerable: 'yes' } });
  assert.equal(r.trust.answerable, false);
  assert.equal(readLaunchResult({ outcome: 'started' }).trust, null);
});

test('a folder-trust answer from a newer host is read as unconfirmed, never as refused', () => {
  assert.deepEqual(readTrustResult({ outcome: 'started', session: 's' }), { outcome: 'started', reason: null, session: 's' });
  assert.equal(readTrustResult({ outcome: 'retyped' }).outcome, 'unconfirmed');
  const q = { label: 'Codex' };
  assert.deepEqual(describeTrust({ state: 'done', choice: 'trust', result: { outcome: 'started' } }, q), { text: 'Trusted. Codex started.', tone: 'ok' });
  assert.deepEqual(describeTrust({ state: 'done', choice: 'trust', result: { outcome: 'unconfirmed', reason: 'Not confirmed: answer at the machine. The question is still in Codex\'s window.' } }, q),
    { text: 'Not confirmed: answer at the machine. The question is still in Codex\'s window.', tone: 'warn' });
  assert.equal(describeTrust({ state: 'done', choice: 'quit', result: { outcome: 'refused', reason: 'Answer at the machine' } }, q).tone, 'bad');
});

const panelSource = readFileSync(new URL('../../js/ui/launch-view.js', import.meta.url), 'utf8')
  .replace(/^import .*;\r?$/gm, '').replace(/^export /gm, '');

function timerPanel(t, hidden = false) {
  let now = 100000;
  let next = 0;
  let intervalTicks = 0;
  let timeoutTicks = 0;
  let jumps = 0;
  let ready = false;
  let entry = null;
  const pending = new Map();
  const listeners = new Set();
  const doc = {
    hidden,
    get visibilityState() { return this.hidden ? 'hidden' : 'visible'; },
    addEventListener(type, fn) { assert.equal(type, 'visibilitychange'); listeners.add(fn); },
    removeEventListener(type, fn) { listeners.delete(fn); },
  };
  const h = (tag, props, ...children) => ({
    ...props, children, dataset: {}, value: props?.value ?? '', textContent: '',
    classList: { add() {}, toggle() {} },
    setAttribute() {}, removeAttribute() {}, replaceChildren() {},
    addEventListener() {}, querySelectorAll() { return []; }, contains() { return false; },
  });
  const schedule = (fn, ms, repeat) => {
    const id = ++next;
    pending.set(id, { fn, ms, repeat, due: now + ms });
    return id;
  };
  const Panel = vm.runInNewContext(`${panelSource}\nLaunchPanel`, {
    ...launch, ...follow, ...memory, ago, LINGER_READ_MS, sayAlert: () => {}, h, document: doc, AbortController, TextEncoder,
    Date: class extends Date { static now() { return now; } },
    setInterval: (fn, ms) => schedule(fn, ms, true),
    setTimeout: (fn, ms) => schedule(fn, ms, false),
    clearInterval: (id) => pending.delete(id), clearTimeout: (id) => pending.delete(id),
  });
  const root = { ...h('section'), querySelector: () => h('div') };
  const view = new Panel(root, {
    service: { get: () => entry, watch: () => () => {} },
    jump: () => { jumps++; return ready; },
  });
  view.setTarget({ hostId: 'h1', load: () => new Promise(() => {}) });
  view.setOpen(true);
  t.after(() => view.clear());
  const tick = (ms) => {
    const until = now + ms;
    for (;;) {
      const due = [...pending].filter(([, timer]) => timer.due <= until).sort((a, b) => a[1].due - b[1].due)[0];
      if (!due) { break; }
      const [id, timer] = due;
      now = timer.due;
      if (timer.repeat) { timer.due += timer.ms; intervalTicks++; } else { pending.delete(id); timeoutTicks++; }
      timer.fn();
    }
    now = until;
  };
  const start = () => {
    entry = { hostId: 'h1', request: 'r1', state: 'done', outcome: 'started', detail: { session: 's1' } };
    view.els.open.onclick();
  };
  const show = (visible) => { doc.hidden = !visible; for (const fn of [...listeners]) { fn(); } };
  return {
    view, pending, listeners, start, tick, show, cadence: Panel.recheckMs,
    get intervalTicks() { return intervalTicks; }, get timeoutTicks() { return timeoutTicks; },
    get jumps() { return jumps; }, set ready(value) { ready = value; },
    supersede() { entry.request = 'r2'; },
  };
}

test('jump interval is not scheduled while hidden', (t) => {
  const s = timerPanel(t, true);
  s.start();
  s.tick(5000);
  assert.equal(s.intervalTicks, 0);
  assert.equal(s.jumps, 0);
  assert.equal(s.pending.size, 0);
});

test('jump resumes once on return and ends at the original 15 s deadline', (t) => {
  const s = timerPanel(t, true);
  s.start();
  s.tick(8000);
  s.show(true);
  s.show(true);
  assert.equal(s.pending.size, 1);
  s.tick(250);
  assert.equal(s.jumps, 1);
  s.show(false);
  assert.equal(s.pending.size, 0);
  s.tick(1000);
  assert.equal(s.jumps, 1);
  s.ready = true;
  s.show(true);
  s.tick(250);
  assert.equal(s.jumps, 2);
  assert.equal(s.pending.size, 0);
  assert.equal(s.listeners.size, 0);
  for (const superseded of [false, true]) {
    const late = timerPanel(t, true);
    late.start();
    late.tick(superseded ? 8000 : 15001);
    if (superseded) { late.supersede(); }
    late.ready = true;
    late.show(true);
    late.tick(1000);
    assert.equal(late.jumps, 0);
    assert.equal(late.pending.size, 0);
    assert.equal(late.listeners.size, 0);
  }
});

test('probe timer is not armed while hidden, one round on return', (t) => {
  const s = timerPanel(t, true);
  const calls = [];
  s.view.probeOthers(['h2', 'h3'].map((hostId) => ({
    hostId, load: async () => { calls.push(hostId); return { trust: [] }; },
  })));
  s.tick(60000);
  assert.equal(s.timeoutTicks, 0);
  assert.deepEqual(calls, []);
  assert.equal(s.pending.size, 0);
  s.show(true);
  assert.deepEqual(calls, ['h2', 'h3']);
  s.show(true);
  assert.deepEqual(calls, ['h2', 'h3']);
  assert.equal(s.pending.size, 1);
  s.tick(s.cadence - 1);
  assert.equal(calls.length, 2);
  s.tick(1);
  assert.deepEqual(calls, ['h2', 'h3', 'h2', 'h3']);
  s.show(false);
  assert.equal(s.pending.size, 0);
  const fired = s.timeoutTicks;
  s.tick(60000);
  assert.equal(s.timeoutTicks, fired);
});

test('visibility listener is removed on cancel and on close', (t) => {
  const s = timerPanel(t, true);
  s.start();
  assert.equal(s.listeners.size, 1);
  s.view.setOpen(false);
  assert.equal(s.listeners.size, 0);
  s.show(true);
  s.tick(16000);
  assert.equal(s.jumps, 0);
  let probes = 0;
  const others = [{ hostId: 'h2', load: async () => { probes++; return { trust: [] }; } }];
  s.show(false);
  s.view.probeOthers(others);
  assert.equal(s.listeners.size, 1);
  s.view.probeOthers([]);
  assert.equal(s.listeners.size, 0);
  s.view.setOpen(true);
  s.start();
  s.view.probeOthers(others);
  s.view.clear();
  assert.equal(s.listeners.size, 0);
  s.show(true);
  s.tick(60000);
  assert.equal(s.jumps, 0);
  assert.equal(probes, 0);
  assert.equal(s.pending.size, 0);
});

test('a visible jump succeeds on first try with no timer', (t) => {
  const s = timerPanel(t);
  s.ready = true;
  s.start();
  assert.equal(s.jumps, 1);
  assert.equal(s.pending.size, 0);
  assert.equal(s.listeners.size, 0);
});

test("a folder is approved at its machine: in the app's Settings on Windows, else at its terminal", () => {
  assert.equal(approveRoute('Desk', 'windows'), "approve a folder at Desk, in the Slipgates app's Settings");
  assert.equal(approveRoute('Desk', 'linux'), 'at Desk, run: agent-bridge-host workspace add <folder>');
  assert.equal(approveRoute('Desk', null), 'at Desk, run: agent-bridge-host workspace add <folder>');
});

test('a suggested fleet name keeps only the host\'s characters, leaves room for a number, and is empty with no agent', () => {
  assert.equal(suggestFleetName('Copilot', 'my/app & co', () => false), 'Copilot my app co');
  const long = suggestFleetName('Copilot', 'w'.repeat(80), (n) => !n.endsWith(' 2'));
  assert.match(long, / 2$/);
  assert.ok(FLEET_NAME.test(long));
  assert.equal(suggestFleetName(undefined, 'app', () => false), '');
  assert.equal(suggestFleetName('Copilot', 'app', () => true), '');
});

// Every control the form builds is placed in it: a field left out of More options (Plan mode, #8145) never renders, whatever the host offers.
test('every launch field is in the form, Plan mode in More options', (t) => {
  const { view } = timerPanel(t);
  const placed = new Set();
  const walk = (node) => {
    if (Array.isArray(node)) { node.forEach(walk); return; }
    if (!node || typeof node !== 'object' || placed.has(node)) { return; }
    placed.add(node);
    walk(node.children);
  };
  walk(view.els.form);
  for (const [name, f] of Object.entries(view.els.fields)) { assert.ok(placed.has(f), `${name} is not in the form`); }
  const more = view.els.more.children.find((c) => c?.class === 'launch-more-body');
  assert.ok(more.children.flat().includes(view.els.fields.plan));
});

// A refusal's picker takes focus only once the refresh drawing the choices is the last one, and not after the person put it right (#7968).
test("a refused value's picker waits for a newer refresh and is not focused once the refusal is put away", async (t) => {
  const loads = [];
  const focused = [];
  const listeners = new Map();
  const h = (tag, props, ...children) => {
    const el = {
      ...props, children, dataset: {}, value: props?.value ?? '', textContent: '',
      classList: { add() {}, toggle() {} },
      setAttribute() {}, removeAttribute() {}, replaceChildren() {},
      addEventListener(type, fn) { listeners.set(el, [...(listeners.get(el) ?? []), [type, fn]]); },
      querySelectorAll() { return []; }, contains() { return false; },
      focus() { focused.push(el); }, scrollIntoView() {},
    };
    return el;
  };
  const doc = { hidden: false, visibilityState: 'visible', addEventListener() {}, removeEventListener() {} };
  const Panel = vm.runInNewContext(`${panelSource}\nLaunchPanel`, {
    ...launch, ...follow, ...memory, ago, LINGER_READ_MS, sayAlert: () => {}, h, document: doc, AbortController, TextEncoder, Date, setInterval, setTimeout, clearInterval, clearTimeout,
  });
  let entry = null;
  let settled = null;
  const view = new Panel({ ...h('section'), querySelector: () => h('div') }, {
    service: { get: () => entry, watch: (_, fn) => { settled = fn; return () => {}; } },
  });
  const load = () => new Promise((resolve, reject) => loads.push({ resolve, reject }));
  const options = readLaunchOptions({ agents: [{ id: 'copilot', label: 'Copilot', kind: 'copilot', models: ['a', 'b'] }], workspaces: [{ label: 'B', path: 'C:\\b' }] });
  view.setTarget({ hostId: 'h1', load });
  view.setOpen(true);
  t.after(() => view.clear());
  loads.forEach((l) => l.resolve(options));
  await flush();
  const refuse = (request) => {
    entry = { hostId: 'h1', request, state: 'done', outcome: 'refused', reason: "model not offered by Desk: 'gpt-x' for Copilot; it offers a, b" };
    settled(entry);
  };

  refuse('r1');
  const before = loads.length;
  view.noticed('h1');
  assert.equal(loads.length, before + 1, 'noticed() asked again');
  loads[before - 1].resolve(options);
  await flush(); await flush();
  assert.deepEqual(focused, [], 'not focused before the newer refresh is drawn');
  loads[before].resolve(options);
  await flush(); await flush();
  assert.equal(focused.length, 1, 'focused once the last refresh is drawn');

  focused.length = 0;
  refuse('r2');
  const pending = loads.length - 1;
  const change = listeners.get(view.els.form).find(([type]) => type === 'change')[1];
  change({ target: view.els.model });
  loads[pending].resolve(options);
  await flush(); await flush();
  assert.deepEqual(focused, [], 'not focused after the person changed the refused setting');

  // The newer refresh answers first: focused then, not once the superseded one is done with.
  refuse('r3');
  const old = loads.length - 1;
  view.noticed('h1');
  assert.equal(loads.length, old + 2, 'noticed() asked again');
  loads[old + 1].resolve(options);
  await flush(); await flush();
  assert.equal(focused.length, 1, 'focused once the newest refresh is drawn, the superseded one still out');
  loads[old].resolve(options);
  await flush(); await flush();
  assert.equal(focused.length, 1, 'the superseded refresh focuses nothing more');
});

// #10340 review: every refusal is said assertively (ui.md 6.15 rule 9), the console-retired one drawn as a warning too.
test('a refusal drawn as a warning is said assertively once, and the status line does not say it again', () => {
  const said = [];
  const h = (tag, props, ...children) => {
    const el = {
      ...props, children, dataset: {}, value: props?.value ?? '', textContent: '', attrs: {},
      classList: { add() {}, toggle() {} },
      setAttribute(k, v) { el.attrs[k] = v; }, removeAttribute(k) { delete el.attrs[k]; }, replaceChildren() {},
      addEventListener() {}, querySelectorAll() { return []; }, contains() { return false; }, focus() {}, scrollIntoView() {},
    };
    return el;
  };
  const doc = { hidden: false, visibilityState: 'visible', addEventListener() {}, removeEventListener() {} };
  const Panel = vm.runInNewContext(`${panelSource}\nLaunchPanel`, {
    ...launch, ...follow, ...memory, ago, LINGER_READ_MS, sayAlert: (text) => said.push(text), h, document: doc, AbortController, TextEncoder, Date, setInterval, setTimeout, clearInterval, clearTimeout,
  });
  let entry = null;
  let settled = null;
  const view = new Panel({ ...h('section'), querySelector: () => h('div') }, {
    service: { get: () => entry, watch: (_, fn) => { settled = fn; return () => {}; } },
  });
  view.setTarget({ hostId: 'h1', load: () => new Promise(() => {}) });
  view.setOpen(true);
  entry = { hostId: 'h1', request: 'r1', attempts: 1, state: 'done', outcome: 'refused', reason: 'unsupported:console-retired' };
  settled(entry);
  settled(entry);
  assert.deepEqual(said, ["Couldn't resume this session. If it's still in the session list, open it from there."]);
  assert.equal(view.els.status.attrs['aria-live'], 'off');
  view.clear();
});

// ---- A launch on its way across a reload (#7843 G20b) ----

function kept() {
  const values = new Map();
  const storage = {
    get length() { return values.size; },
    key: (i) => [...values.keys()][i],
    getItem: (k) => values.get(k) ?? null,
    setItem: (k, v) => values.set(k, v),
    removeItem: (k) => values.delete(k),
  };
  let n = 0, time = 1000;
  const conn = { client: Object.assign(fakeClient(), { instance: 'run-1' }), hostId: 'h1' };
  const make = () => new LaunchService({ current: () => conn.client && { client: conn.client, hostId: conn.hostId }, uuid: () => `r${++n}`, retryMs: 5,
    now: () => time, persistence: { storage, account: 'a' } });
  return { conn, make, values, elapse: (ms) => { time += ms; } };
}
const LAUNCH_SETTINGS = { agent: 'copilot', workspace: 'Bridge', prompt: 'hi' };

test('a launch on its way when the page closed is asked again with the same request of the same run of the host, and then forgotten', async () => {
  const k = kept();
  k.make().submit({ hostId: 'h1', launch: LAUNCH_SETTINGS });
  assert.equal(k.values.size, 1);
  const reloaded = k.make();
  assert.equal(reloaded.get('h1').state, 'waiting');
  k.conn.client = Object.assign(fakeClient(), { instance: 'run-1' });
  reloaded.ready('h1');
  assert.deepEqual(k.conn.client.calls.map((c) => c.data), [{ ...LAUNCH_SETTINGS, request: 'r1' }]);
  k.conn.client.last().resolve(readLaunchResult({ outcome: 'started', session: 's9' }));
  await flush();
  assert.equal(reloaded.get('h1').outcome, 'started');
  assert.equal(k.values.size, 0);
});

test('a kept launch is never sent to another run of the host, or to one that does not say which it is: it reads unconfirmed', async () => {
  for (const instance of ['run-2', null]) {
    const k = kept();
    k.make().submit({ hostId: 'h1', launch: LAUNCH_SETTINGS });
    const reloaded = k.make();
    k.conn.client = Object.assign(fakeClient(), { instance });
    reloaded.ready('h1');
    await flush();
    assert.equal(k.conn.client.calls.length, 0);
    assert.equal(reloaded.get('h1').outcome, 'unconfirmed');
    assert.match(describeLaunch(reloaded.get('h1')).text, /restarted before its outcome came back/);
    assert.equal(k.values.size, 0);
  }
});

test('a kept launch past its resend time reads unconfirmed at once and sends nothing', async () => {
  const k = kept();
  k.make().submit({ hostId: 'h1', launch: LAUNCH_SETTINGS });
  k.elapse(9 * 60000 + 1);
  const reloaded = k.make();
  assert.equal(reloaded.get('h1').outcome, 'unconfirmed');
  assert.match(reloaded.get('h1').reason, /page closed/);
  assert.equal(k.values.size, 0);
});

test('a lost response is not resent to a host that restarted meanwhile', async () => {
  const k = kept(), service = k.make();
  service.submit({ hostId: 'h1', launch: LAUNCH_SETTINGS });
  const first = k.conn.client;
  k.conn.client = Object.assign(fakeClient(), { instance: 'run-2' });
  first.last().reject(new HostError('session.launch', 'timed out'));
  await new Promise((r) => setTimeout(r, 20));
  assert.equal(k.conn.client.calls.length, 0);
  assert.equal(service.get('h1').outcome, 'unconfirmed');
});
