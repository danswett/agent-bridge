import { test } from 'node:test';
import assert from 'node:assert/strict';
import { P256KeyPair } from '../../js/noise-p256.js';
import { deviceIdOf } from '../../js/identity.js';
import { fromBase64url, toBase64url } from '../../js/blobs.js';
import { fromUtf8, utf8 } from '../../js/bytes.js';
import { TRANSFER, channelSource, collectRemote, collectingRemote, commandKey, macOf, signBypass, signTransfer, signTrust, transferSourcesOf } from '../../js/transfer.js';
import { ALLOW_ALL, BYPASS, asksBypass, checkLaunch, readLaunchOptions, readLaunchResult } from '../../js/launch.js';
import { shownDigest } from '../../js/escaped.js';
import { HostClient } from '../../js/host-client.js';
import { LaunchService } from '../../js/launch-service.js';

const fromHex = (s) => Uint8Array.from(s.match(/../g).map((b) => parseInt(b, 16)));
// The keys and body tests/AgentBridge.Host.Tests/SignedCommandTests.cs uses: the same MAC on
// both sides is what lets a command from this app be carried out by a host.
const phone = () => P256KeyPair.fromParameters(
  fromHex('905900d4260fa339e62fdd5e34ca9db632ff099271432b0b957d44c389d4576e'),
  fromHex('accab67f642cf9f9c35c24175fb780e76d00f0a2782a5af26dba7ac634647b7f'),
  fromHex('73d0820dc17ec237ae270a993b2b7400d662284d1b921c83c1b839136163138f'));
const source = () => P256KeyPair.fromParameters(
  fromHex('5f659de036a5d83c281f6c80a44633fc4cae31a37a140c73c21bff1d917b3597'),
  fromHex('5d7f19384abde7014a17903abac0264f1add24f8639ab69fb9da7bbfaf24f910'),
  fromHex('48ceda706c4697a48859a8fd3cc690992b208a4dcdd4ae0b2c32f3c65cfcde4a'));

test('a command is signed exactly as the host checks it', async () => {
  const [me, machine] = await Promise.all([phone(), source()]);
  const deviceId = await deviceIdOf(me.public);
  const signed = await signTransfer({
    key: me, deviceId, machinePublic: machine.public,
    session: '0f3c4d5e-6a7b-4c8d-9e0f-a1b2c3d4e5f6', to: '00112233445566778899aabbccddeeff',
    now: 1793300000 * 1000, request: '7d0f3a2e-1c4b-4d5e-8f60-112233445566',
  });
  assert.equal(signed.mac, '_PJ9LEydaL4_cLc4dUQ-wkKfhFj1DfQi-9K7Bl_0fxs');
  assert.equal(signed.by, toBase64url(me.public));
  const body = JSON.parse(fromUtf8.decode(fromBase64url(signed.body)));
  assert.deepEqual(body, {
    v: 1, action: 'session.transfer', request: '7d0f3a2e-1c4b-4d5e-8f60-112233445566',
    principal: { kind: 'user', device: deviceId },
    target: { machine: await deviceIdOf(machine.public), session: '0f3c4d5e-6a7b-4c8d-9e0f-a1b2c3d4e5f6' },
    to: '00112233445566778899aabbccddeeff', issuedAt: 1793300000, expiresAt: 1793300300,
  });
});

test('a folder-trust answer is signed for one choice on one question, for the machine asking it', async () => {
  const [me, machine] = await Promise.all([phone(), source()]);
  const [deviceId, machineId] = await Promise.all([deviceIdOf(me.public), deviceIdOf(machine.public)]);
  const signed = await signTrust({
    key: me, deviceId, machinePublic: machine.public,
    question: '5d0c9f3e-2b1a-4c8d-9e7f-6a5b4c3d2e1f', choice: 'trust',
    now: 1793300000 * 1000, request: '7d0f3a2e-1c4b-4d5e-8f60-112233445566',
  });
  const bytes = fromBase64url(signed.body);
  assert.deepEqual(JSON.parse(fromUtf8.decode(bytes)), {
    v: 1, action: 'launch.trust:trust', request: '7d0f3a2e-1c4b-4d5e-8f60-112233445566',
    principal: { kind: 'user', device: deviceId },
    target: { machine: machineId, session: '5d0c9f3e-2b1a-4c8d-9e7f-6a5b4c3d2e1f' },
    to: machineId, issuedAt: 1793300000, expiresAt: 1793300300,
  });
  // The machine makes the same MAC from its side (tests/AgentBridge.Host.Tests/SignedCommandTests.cs
  // verifies this very command).
  assert.equal(signed.mac, toBase64url(await macOf(await commandKey(machine, me.public, deviceId, machineId), bytes)));
  assert.equal(signed.mac, 'OO_ZAWL1C15dpDTn1IcnT-RZXcsEtdN-9poKPLlx5bA');
});

// #1008: the yes is for one launch, as its request and target.session, and for Claude's own words, as the host's TrustProtocol.BypassShown.
test("a Bypass Permissions yes is signed for one launch and for the warning's own words", async () => {
  const [me, machine] = await Promise.all([phone(), source()]);
  const [deviceId, machineId] = await Promise.all([deviceIdOf(me.public), deviceIdOf(machine.public)]);
  assert.equal(await shownDigest(BYPASS.warning), BYPASS.shown);
  const request = '7d0f3a2e-1c4b-4d5e-8f60-112233445566';
  const signed = await signBypass({ key: me, deviceId, machinePublic: machine.public, request, now: 1793300000 * 1000 });
  assert.deepEqual(JSON.parse(fromUtf8.decode(fromBase64url(signed.body))), {
    v: 1, action: 'launch.bypass:accept', request,
    principal: { kind: 'user', device: deviceId },
    target: { machine: machineId, session: request, shown: BYPASS.shown },
    to: machineId, issuedAt: 1793300000, expiresAt: 1793300300,
  });
  assert.equal(readLaunchOptions({ bypass: true }).bypass, true);
  assert.equal(readLaunchOptions({ bypass: 'yes' }).bypass, false);
});

// #9519 review: only a new local Claude launch asks; a resumed or transferred one keeps the machine's own warning.
test('the Bypass Permissions yes is asked for a new Claude launch only', () => {
  const fresh = { agent: 'claude', permissions: ALLOW_ALL, workspace: 'w' };
  assert.equal(asksBypass({ bypass: true }, fresh), true);
  assert.equal(asksBypass({ bypass: true }, { ...fresh, resume: 's1' }), false);
  assert.equal(asksBypass({ bypass: true }, { ...fresh, resume: 's1', transfer: { from: 'm', session: 's1' } }), false);
  assert.equal(asksBypass({ bypass: true }, { ...fresh, headless: true }), false);
  assert.equal(asksBypass({ bypass: false }, fresh), false);
});

test('only the machine a command is for can make its key, from its side of the exchange', async () => {
  const [me, machine, other] = await Promise.all([phone(), source(), P256KeyPair.generate()]);
  const [meId, machineId] = await Promise.all([deviceIdOf(me.public), deviceIdOf(machine.public)]);
  const body = utf8.encode('{"v":1}');
  const mine = await macOf(await commandKey(me, machine.public, meId, machineId), body);
  const theirs = await macOf(await commandKey(machine, me.public, meId, machineId), body);
  const stranger = await macOf(await commandKey(other, me.public, meId, machineId), body);
  assert.deepEqual(mine, theirs);
  assert.notDeepEqual(mine, stranger);
});

test('a transfer must open in a workspace here, and is not also a resume', () => {
  const transfer = { from: 'a'.repeat(32), session: '0f3c4d5e-6a7b-4c8d-9e0f-a1b2c3d4e5f6', command: { body: 'b', by: 'k', mac: 'm' } };
  assert.match(checkLaunch({ agent: 'copilot', transfer }), /name the workspace it opens in/);
  assert.match(checkLaunch({ agent: 'copilot', transfer, resume: 'x' }), /not both/);
  assert.equal(checkLaunch({ agent: 'copilot', transfer, workspace: 'Bridge' }), null);
});

test('what a transfer started as is read from the outcome', () => {
  const r = readLaunchResult({ outcome: 'started', session: 'n', launched: { agent: 'copilot', resume: 'n', transfer: { from: 'f', session: 's', bytes: 1234 } } });
  assert.deepEqual(r.launched.transfer, { from: 'f', session: 's', bytes: 1234 });
  assert.equal(readLaunchResult({ outcome: 'started', launched: { agent: 'copilot' } }).launched.transfer, null);
});

// #7708: each other machine is read from what the page keeps for its own link, never over a channel opened to look.
const remoteSource = (hostId, machineName, read) => ({ hostId, machineName, key: new Uint8Array(65).fill(4), read });

test("the other machines' sessions come from each link's kept answer, newest first, and a failed read is named", async () => {
  const s = (id, updatedAt) => ({ id, agent: 'copilot', launcher: 'copilot', title: id, updatedAt });
  const out = await collectRemote({ sources: [
    remoteSource('studio', 'Studio PC', async () => ({ resumable: [s('old', '2026-12-01T00:00:00Z'), s('new', '2026-12-02T00:00:00Z')] })),
    remoteSource('empty', 'Empty', async () => ({ resumable: [] })),
    remoteSource('laptop', 'Laptop', async () => { throw new Error('not connected'); }),
  ] });
  assert.deepEqual(out.map((m) => [m.hostId, m.machineName, m.failed === true, (m.resumable ?? []).map((r) => r.id)]),
    [['studio', 'Studio PC', false, ['new', 'old']], ['laptop', 'Laptop', true, []]]);
  assert.deepEqual(out[0].key, new Uint8Array(65).fill(4));
});

test('a machine that does not answer by the deadline is named as failed, on the clock given', async (t) => {
  t.mock.timers.enable({ apis: ['setTimeout'] });
  const asking = collectRemote({ sources: [remoteSource('slow', 'Slow', () => new Promise(() => {}))], deadlineMs: 15000 });
  assert.equal(collectingRemote(), true, 'while it is asked');
  t.mock.timers.tick(14999);
  await Promise.resolve();
  assert.equal(collectingRemote(), true, 'not before the deadline');
  t.mock.timers.tick(1);
  assert.deepEqual((await asking).map((m) => [m.hostId, m.failed]), [['slow', true]]);
  assert.equal(collectingRemote(), false);
});

// Review [36]: a kept answer is published at once, not held behind a silent machine's deadline; the silent one is named when it expires.
test("a cached machine's sessions show before a silent machine's deadline, and the silent one is named when it passes", async (t) => {
  t.mock.timers.enable({ apis: ['setTimeout'] });
  const s = { id: 'r', agent: 'copilot', launcher: 'copilot', title: 'r', updatedAt: '2026-12-01T00:00:00Z' };
  const updates = [];
  const asking = collectRemote({ sources: [remoteSource('silent', 'Silent', () => new Promise(() => {})), remoteSource('studio', 'Studio PC', async () => ({ resumable: [s] }))],
    deadlineMs: 15000, onUpdate: (list, pending) => updates.push([list.map((m) => [m.hostId, m.failed === true]), pending]) });
  await new Promise((r) => { setImmediate(r); });
  assert.deepEqual(updates, [[[['studio', false]], ['silent']]], 'the kept answer, with the silent machine still waiting');
  t.mock.timers.tick(15000);
  assert.deepEqual((await asking).map((m) => [m.hostId, m.failed === true]), [['silent', true], ['studio', false]]);
  assert.deepEqual(updates.at(-1), [[['silent', true], ['studio', false]], []]);
});

// Copilot review (#8868): a machine that now hands nothing on is told at once, so its old sessions go then, not at a silent one's deadline.
test("a machine with nothing to hand on is told at once, empty, and left out of the end", async (t) => {
  t.mock.timers.enable({ apis: ['setTimeout'] });
  const updates = [];
  const asking = collectRemote({ sources: [remoteSource('silent', 'Silent', () => new Promise(() => {})), remoteSource('empty', 'Empty', async () => ({ resumable: [] }))],
    deadlineMs: 15000, onUpdate: (list, pending) => updates.push([list.map((m) => [m.hostId, m.failed === true, m.resumable?.length ?? null]), pending]) });
  await new Promise((r) => { setImmediate(r); });
  assert.deepEqual(updates, [[[['empty', false, 0]], ['silent']]]);
  t.mock.timers.tick(15000);
  assert.deepEqual((await asking).map((m) => [m.hostId, m.failed === true]), [['silent', true]]);
});

// Copilot review (#8868): a shown machine a restart took out of presence still has its link kept: it is a source, named when it cannot answer.
test('a shown link out of presence for now is still a source, and named when it cannot answer', async () => {
  const sources = transferSourcesOf({
    presence: [{ kind: 'host', id: 'den', name: 'den name' }], shown: ['den', 'laptop', 'me'], skip: ['me', 'target'],
    linkOf: (id) => (id === 'laptop' ? { phase: 'connecting', channel: null, capabilities: [] } : { phase: 'open', channel: { hs: { remoteStatic: new Uint8Array(65) } }, capabilities: [TRANSFER.serve] }),
    nameOf: (id) => (id === 'laptop' ? 'Laptop' : null), read: async () => ({ resumable: [] }), unlinked: () => null,
  });
  assert.deepEqual(sources.map((s) => [s.hostId, s.machineName]), [['den', 'den name'], ['laptop', 'Laptop']]);
  const out = await collectRemote({ sources });
  assert.deepEqual(out.map((m) => [m.hostId, m.failed === true]), [['laptop', true]]);
});

test('a machine this page has no link to is asked over a short channel, its key and name from that channel', async () => {
  const closed = [];
  const connection = { openChannel: async (id) => ({ id, hs: { remoteStatic: new Uint8Array(65).fill(7) }, close: () => closed.push(id) }) };
  const makeClient = (ch) => ({
    hello: async () => ({ capabilities: ch.id === 'den' ? [TRANSFER.serve] : [], machine: { name: ch.id === 'den' ? 'Den PC' : '' } }),
    launchOptions: async () => ({ resumable: [{ id: 'r', agent: 'copilot', launcher: 'copilot', title: 'r', updatedAt: '2026-12-01T00:00:00Z' }] }),
    close: () => closed.push(ch.id),
  });
  const out = await collectRemote({ sources: ['den', 'older'].map((hostId) => channelSource({ connection, hostId, machineName: 'presence name', makeClient })) });
  assert.deepEqual(out.map((m) => [m.hostId, m.machineName, m.resumable.map((r) => r.id)]), [['den', 'Den PC', ['r']]]);
  assert.deepEqual(out[0].key, new Uint8Array(65).fill(7));
  assert.deepEqual(closed.sort(), ['den', 'older']);
});

test('a shown machine whose link is not open yet is named as not answering; one with no key or no serve is asked over a short channel', async () => {
  const key = new Uint8Array(65).fill(5);
  const links = {
    den: { phase: 'open', channel: { hs: { remoteStatic: key } }, capabilities: [TRANSFER.serve] },
    laptop: { phase: 'connecting', channel: null, capabilities: [] },
    plain: { phase: 'open', channel: { hs: { remoteStatic: key } }, capabilities: [] },
    keyless: { phase: 'open', channel: { hs: {} }, capabilities: [TRANSFER.serve] },
  };
  const presence = ['me', 'target', 'den', 'laptop', 'plain', 'keyless', 'hidden'].map((id) => ({ kind: 'host', id, name: `${id} name` }));
  const sources = transferSourcesOf({
    presence, skip: ['me', 'target'], linkOf: (id) => links[id], nameOf: (id) => (id === 'laptop' ? 'Laptop' : null),
    read: async () => ({ resumable: [{ id: 'r', updatedAt: '2026-12-01T00:00:00Z' }] }), unlinked: (hostId, machineName) => ({ hostId, machineName, short: true, read: async () => ({ resumable: [] }) }),
  });
  assert.deepEqual(sources.map((s) => [s.hostId, s.short === true]), [['den', false], ['laptop', false], ['plain', true], ['keyless', true], ['hidden', true]]);
  const out = await collectRemote({ sources });
  assert.deepEqual(out.map((m) => [m.hostId, m.machineName, m.failed === true]), [['den', 'den name', false], ['laptop', 'Laptop', true]]);
});

test("a machine asked over a short channel misses the same deadline as a linked one, is named the same way, and its channel is closed then", async (t) => {
  t.mock.timers.enable({ apis: ['setTimeout'] });
  const closed = [];
  let opened;
  const connection = { openChannel: (id) => new Promise((resolve) => { opened = () => resolve({ id, hs: { remoteStatic: new Uint8Array(65) }, close: () => closed.push(id) }); }) };
  const makeClient = (ch) => ({ hello: () => new Promise(() => {}), launchOptions: () => new Promise(() => {}), close: () => closed.push(ch.id) });
  const asking = collectRemote({ sources: [
    channelSource({ connection, hostId: 'den', machineName: 'Den PC', makeClient }),
    channelSource({ connection: { openChannel: async (id) => ({ id, hs: {}, close: () => closed.push(id) }) }, hostId: 'attic', machineName: 'Attic', makeClient }),
  ] });
  await new Promise((r) => setImmediate(r));
  t.mock.timers.tick(14999);
  await Promise.resolve();
  assert.deepEqual(closed, [], 'nothing closed before the deadline');
  t.mock.timers.tick(1);
  assert.deepEqual((await asking).map((m) => [m.hostId, m.machineName, m.failed]), [['den', 'Den PC', true], ['attic', 'Attic', true]]);
  assert.deepEqual(closed, ['attic'], 'an open channel is closed at the deadline');
  opened();
  await new Promise((r) => setImmediate(r));
  assert.deepEqual(closed, ['attic', 'den'], 'one opened after the deadline is closed at once');
});

test('a launch that brings a session over waits for the transfer, not just for a start', async () => {
  const sent = [];
  const t = { send(m) { sent.push(m); return Promise.resolve(); }, close() {}, onmessage: null, onclose: null };
  const client = new HostClient(t, { timeoutMs: 10, answerTimeoutMs: 10, launchTimeoutMs: 20, transferTimeoutMs: 200 });
  const plain = client.launch({ request: 'r1', workspace: 'w' });
  const brought = client.launch({ request: 'r2', workspace: 'w', transfer: { from: 'f', session: 's' } });
  await assert.rejects(plain);
  await new Promise((r) => setTimeout(r, 60));
  t.onmessage({ re: 2, ok: true, result: { outcome: 'started', session: 'n' } });
  assert.equal((await brought).outcome, 'started');
});
test('a transfer launch is resent for longer than a plain one before it is called unconfirmed', async () => {
  const wait = (ms) => new Promise((r) => { setTimeout(r, ms); });
  async function afterTenMinutes(launch) {
    let now = 0;
    const sent = [];
    // Every response lost, as a timeout would leave it.
    const client = { closed: false, launch(data) { sent.push(data); return Promise.reject(new Error('the request timed out')); } };
    const service = new LaunchService({ current: () => ({ client, hostId: 'h' }), uuid: () => 'r1', retryMs: 5, now: () => now });
    service.submit({ hostId: 'h', launch });
    await wait(20);
    now = 10 * 60000;
    await wait(40);
    const result = { entry: service.get('h'), sent: sent.length };
    service.clear();
    return result;
  }
  const plain = await afterTenMinutes({ agent: 'copilot', workspace: 'w' });
  assert.equal(plain.entry.outcome, 'unconfirmed');
  const brought = await afterTenMinutes({ agent: 'copilot', workspace: 'w', transfer: { from: 'f', session: 's' } });
  assert.notEqual(brought.entry.state, 'done');
  assert.ok(brought.sent > plain.sent);
});