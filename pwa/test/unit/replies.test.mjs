import { test } from 'node:test';
import assert from 'node:assert/strict';
import { LongReply, ReplyLimits, checkReply, longReply, longReplyNote, replyRequest, typedForm } from '../../js/replies.js';
import { ReplyService } from '../../js/reply-service.js';
import { HostClient, HostError } from '../../js/host-client.js';
import { describeReply } from '../../js/ui/reply-view.js';

const REQUEST = '6f1c2a9e-4b7d-4f0a-9b8e-2d1c3e4f5a6b';
const reply = (text, extra = {}) => ({ id: 's1', request: REQUEST, text, ...extra });
const flush = () => new Promise((r) => setImmediate(r));

// ---- checkReply: the C# Replies.Check, case for case and word for word ----

test('a reply must say something, and control characters alone say nothing', () => {
  assert.equal(checkReply(reply('please carry on')), null);
  assert.equal(checkReply(reply(undefined)), 'the reply is empty');
  assert.equal(checkReply(reply(' \t\r\n ')), 'the reply is empty');
  assert.equal(checkReply(reply('\u0001\u001b\u2028\u0085')), 'the reply is empty');
});

test('the 16 KiB limit counts UTF-8 bytes, not characters', () => {
  assert.equal(checkReply(reply('x'.repeat(ReplyLimits.text))), null);
  assert.equal(checkReply(reply('x'.repeat(ReplyLimits.text + 1))), 'the reply is longer than 16 KiB');
  const cjk = '界'.repeat(Math.floor(ReplyLimits.text / 3) + 1);
  assert.ok(cjk.length < ReplyLimits.text);
  assert.equal(checkReply(reply(cjk)), 'the reply is longer than 16 KiB');
});

test('a slash or bang command is refused wherever leading space or control characters hide it', () => {
  assert.match(checkReply(reply('/clear')), /^a reply cannot start with \/, which the agent would run as a command/);
  assert.match(checkReply(reply('  \n\u0001/exit')), /cannot start with \//);
  assert.match(checkReply(reply('\t!rm -rf build')), /^a reply cannot start with !, which the agent would run as a shell command/);
  assert.equal(checkReply(reply('use /tmp and run !build later')), null);
});

const A = '0b7e3c1d-5f2a-4c6e-8d9b-1a2b3c4d5e6f';
const B = '1c8f4d2e-6a3b-4d7f-9eac-2b3c4d5e6f70';

test('with attachments the words are optional, and an empty list or null is none', () => {
  assert.equal(checkReply(reply('see this', { attachments: [{ id: A }] })), null);
  assert.equal(checkReply(reply(undefined, { attachments: [{ id: A }, { id: B }] })), null);
  assert.equal(checkReply(reply(' \n', { attachments: [{ id: A }] })), null);
  assert.equal(checkReply(reply(' ', { attachments: [] })), 'the reply is empty');
  assert.equal(checkReply(reply('see this', { attachments: [] })), null);
  assert.equal(checkReply(reply('see this', { attachments: null })), null);
});

test('an attachment is named by its UUID once, and at most ten go with a reply', () => {
  assert.equal(checkReply(reply('x', { attachments: [{ id: 'shot.png' }] })), 'each attachment must be the UUID of one sent with attachment.start');
  assert.equal(checkReply(reply('x', { attachments: [null] })), 'each attachment must be the UUID of one sent with attachment.start');
  assert.equal(checkReply(reply('x', { attachments: [{ id: A }, { id: A.toUpperCase() }] })), 'the same attachment is in the reply twice');
  const eleven = Array.from({ length: 11 }, (_, i) => ({ id: `${A.slice(0, -2)}${String(i).padStart(2, '0')}` }));
  assert.equal(checkReply(reply('x', { attachments: eleven })), 'a reply carries at most 10 attachments');
  assert.match(checkReply(reply('/clear', { attachments: [{ id: A }] })), /cannot start with \//);
});

test('a reply request names its attachments by id only', () => {
  assert.deepEqual(replyRequest({ sessionId: 's1', request: 'r1', text: 'look', attachments: [{ id: A, name: 'a.png', bytes: new Uint8Array(3) }] }),
    { id: 's1', request: 'r1', text: 'look', attachments: [{ id: A }] });
});
test('text that would make the request larger than a message is refused before it is sent', () => {
  // 16 KiB of control characters is within the text limit but 96 KiB of JSON.
  assert.equal(checkReply(reply(`go${'\u0001'.repeat(ReplyLimits.text - 2)}`)), 'the reply is too large to send');
});

test('the host types every line break and control character as a space, and the text goes well-formed', () => {
  assert.equal(typedForm('first line\r\nsecond\tline\u2028third 🚀'), 'first line  second line third 🚀');
  assert.deepEqual(replyRequest({ sessionId: 's1', request: 'r1', text: 'ok \uD83D then' }), { id: 's1', request: 'r1', text: 'ok \uFFFD then' });
});

// ---- ReplyService ----

function fakeClient() {
  const c = {
    closed: false,
    calls: [],
    reply(data) { return new Promise((resolve, reject) => { c.calls.push({ data, resolve, reject }); }); },
    answer() { throw new Error('a reply never goes as an answer'); },
    last() { return c.calls[c.calls.length - 1]; },
    close() {
      c.closed = true;
      for (const call of c.calls) { call.reject(new HostError('session.reply', 'the channel closed')); }
    },
  };
  return c;
}

function setup() {
  let n = 0;
  const conn = { client: fakeClient(), hostId: 'h1' };
  const service = new ReplyService({ current: () => conn.client && { client: conn.client, hostId: conn.hostId }, uuid: () => `r${++n}`, retryMs: 5 });
  const seen = [];
  service.watch('h1', 's1', (e) => seen.push(`${e.state}${e.outcome ? `:${e.outcome}` : ''}`));
  const submit = (text = 'carry on') => service.submit({ hostId: 'h1', sessionId: 's1', text });
  return { conn, service, seen, submit };
}

test('a reply goes as session.reply with a fresh request, one at a time per session', async () => {
  const { conn, service, seen, submit } = setup();
  submit();
  submit('a second tap while the first is on its way');
  assert.equal(conn.client.calls.length, 1);
  assert.deepEqual(conn.client.last().data, { id: 's1', request: 'r1', text: 'carry on', mode: 'queue' });
  conn.client.last().resolve({ outcome: 'delivered', reason: null });
  await flush();
  assert.deepEqual(seen, ['sending', 'done:delivered']);
  assert.equal(service.get('h1', 's1').outcome, 'delivered');
});

test('unlike an answer, any outcome leaves the session open to the next reply, as a new request', async () => {
  const { conn, service, submit } = setup();
  for (const [k, outcome] of ['delivered', 'queued', 'unconfirmed', 'stale', 'busy', 'refused'].entries()) {
    submit(`reply ${k}`);
    assert.equal(conn.client.calls.length, k + 1);
    assert.deepEqual(conn.client.last().data, { id: 's1', request: `r${k + 1}`, text: `reply ${k}`, mode: 'queue' });
    conn.client.last().resolve({ outcome, reason: outcome === 'delivered' ? null : 'why' });
    await flush();
    assert.equal(service.get('h1', 's1').outcome, outcome);
  }
});

test('a reply whose response was lost is resent with the same request on the next channel', async () => {
  const { conn, service, seen, submit } = setup();
  submit();
  conn.client.close();
  await flush();
  assert.equal(service.get('h1', 's1').state, 'waiting');
  conn.client = fakeClient();
  service.ready();
  await flush();
  assert.equal(conn.client.last().data.request, 'r1');
  conn.client.last().resolve({ outcome: 'delivered' });
  await flush();
  assert.deepEqual(seen.at(-1), 'done:delivered');
});

test('a host that fails the op is reported as failed, and Try again resends the same request', async () => {
  const { conn, service, submit } = setup();
  submit();
  conn.client.last().reject(new HostError('session.reply', 'unknown op session.reply', { fromHost: true }));
  await flush();
  assert.equal(service.get('h1', 's1').state, 'failed');
  service.resend('h1', 's1');
  assert.equal(conn.client.last().data.request, 'r1');
});

test('a reply shows how far the machine has got with it, where the machine says', async () => {
  const { conn, service, submit } = setup();
  conn.client.reply = (data, { onProgress } = {}) => new Promise((resolve, reject) => { conn.client.calls.push({ data, resolve, reject, progress: onProgress }); });
  submit();
  conn.client.last().progress({ stage: 'received', working: false });
  assert.equal(service.get('h1', 's1').stage, 'received');
  conn.client.last().progress({ stage: 'typed', working: true });
  assert.equal(service.get('h1', 's1').stage, 'queued');
});

test('a queued reply is asked about again with the same request and words, one ask at a time, until the host says more', async () => {
  const { conn, service, submit } = setup();
  submit();
  conn.client.last().resolve({ outcome: 'queued', reason: null });
  await flush();
  const asked = service.recheck('h1', 's1');
  service.recheck('h1', 's1');
  assert.equal(conn.client.calls.length, 2);
  assert.deepEqual(conn.client.last().data, { id: 's1', request: 'r1', text: 'carry on', mode: 'queue' });
  conn.client.last().resolve({ outcome: 'queued', reason: null });
  assert.equal(await asked, false);
  for (const settle of [(c) => c.resolve({ outcome: 'busy' }), (c) => c.reject(new HostError('session.reply', 'timed out'))]) {
    const again = service.recheck('h1', 's1');
    settle(conn.client.last());
    assert.equal(await again, false);
    assert.equal(service.get('h1', 's1').outcome, 'queued');
  }
  const last = service.recheck('h1', 's1');
  conn.client.last().resolve({ outcome: 'delivered', reason: null });
  assert.equal(await last, true);
  assert.equal(service.get('h1', 's1').outcome, 'delivered');
  assert.equal(service.get('h1', 's1').request, 'r1');
  const before = conn.client.calls.length;
  await service.recheck('h1', 's1');
  assert.equal(conn.client.calls.length, before, 'delivered is not asked about');
});

test('an inbox queued reply, one queued on a channel since gone, or one past an hour is never asked about again', async () => {
  let now = 1_000;
  const conn = { client: fakeClient(), hostId: 'h1' };
  const service = new ReplyService({ current: () => ({ client: conn.client, hostId: 'h1' }), uuid: () => 'r1', now: () => now });
  service.submit({ hostId: 'h1', sessionId: 's1', text: 'go' });
  conn.client.last().resolve({ outcome: 'queued', reason: 'inbox:queued' });
  await flush();
  // Checked before awaiting: an ask that went out would never be answered here.
  void service.recheck('h1', 's1');
  assert.equal(conn.client.calls.length, 1);
  service.submit({ hostId: 'h1', sessionId: 's2', text: 'go' });
  conn.client.last().resolve({ outcome: 'queued', reason: null });
  await flush();
  const first = conn.client;
  conn.client = fakeClient();
  void service.recheck('h1', 's2');
  assert.equal(conn.client.calls.length, 0);
  conn.client = first;
  now += 60 * 60 * 1000 + 1;
  void service.recheck('h1', 's2');
  assert.equal(first.calls.length, 2);
});
// ---- HostClient ----

test('the client sends session.reply, waits longer for it than for anything else, and reads an unknown outcome as unconfirmed', async () => {
  const sent = [];
  const t = { send(m) { sent.push(m); return Promise.resolve(); }, close() {}, onmessage: null, onclose: null };
  const client = new HostClient(t, { timeoutMs: 10, answerTimeoutMs: 20 });
  const p = client.reply({ id: 's1', request: 'r1', text: 'go' });
  await new Promise((r) => setTimeout(r, 60));
  assert.deepEqual(sent[0], { id: 1, op: 'session.reply', data: { id: 's1', request: 'r1', text: 'go' } });
  t.onmessage({ re: 1, ok: true, result: { outcome: 'future' } });
  assert.deepEqual(await p, { outcome: 'unconfirmed', reason: null, stage: null });
});

test('a queued host reply reaches the service without becoming unconfirmed or a native queue stage', async () => {
  const sent = [];
  const t = { send(m) { sent.push(m); return Promise.resolve(); }, close() {}, onmessage: null, onclose: null };
  const client = new HostClient(t);
  const service = new ReplyService({ current: () => ({ client, hostId: 'h1' }), uuid: () => REQUEST });
  const entry = service.submit({ hostId: 'h1', sessionId: 's1', text: 'carry on' });
  await flush();
  t.onmessage({ re: sent[0].id, ok: true, result: { outcome: 'queued', stage: 'queued' } });
  await flush();
  assert.equal(service.get('h1', 's1').outcome, 'queued');
  assert.equal(service.get('h1', 's1').state, 'done');
  assert.equal(service.get('h1', 's1').stage, null);
  assert.equal(service.get('h1', 's1').request, entry.request);
  // Queued is not final (#7843 G20): a reconnect asks the host again about the same request, never a new one.
  service.ready();
  await flush();
  assert.equal(sent.length, 2);
  assert.equal(sent[1].data.request, entry.request);
});

test('an inbox queued reply is final, so a reconnect does not ask about it again', async () => {
  const sent = [];
  const t = { send(m) { sent.push(m); return Promise.resolve(); }, close() {}, onmessage: null, onclose: null };
  const client = new HostClient(t);
  const service = new ReplyService({ current: () => ({ client, hostId: 'h1' }), uuid: () => REQUEST });
  service.submit({ hostId: 'h1', sessionId: 's1', text: 'carry on' });
  await flush();
  t.onmessage({ re: sent[0].id, ok: true, result: { outcome: 'queued', reason: 'inbox:queued' } });
  await flush();
  assert.equal(service.get('h1', 's1').outcome, 'queued');
  service.ready();
  await flush();
  assert.equal(sent.length, 1);
});

// ---- longReply (owner u69): text over the limit goes whole as reply.md ----

test('text within the limit goes as it is; over it, whole as reply.md with a note', async () => {
  assert.deepEqual(await longReply('x'.repeat(ReplyLimits.text)), { text: 'x'.repeat(ReplyLimits.text), file: null });
  const text = '/start ' + 'é'.repeat(20_000);
  const long = await longReply(text, { uuid: () => REQUEST });
  assert.equal(long.text, longReplyNote(40_007));
  assert.equal(long.text, 'My reply is 39 KiB, too long to send as text, so it is attached whole as reply.md. Read it in full.');
  assert.equal(checkReply(reply(long.text, { attachments: [{ id: long.file.id }] })), null);
  assert.deepEqual([long.file.id, long.file.name, long.file.type, long.file.size, long.file.large], [REQUEST, LongReply.name, 'text/markdown', 40_007, false]);
  assert.equal(new TextDecoder().decode(long.file.bytes), text);
  const big = await longReply('y'.repeat(300_000), { largeMax: 1024 * 1024 });
  assert.equal(big.file.large, true);
});

test('a long reply is refused where it cannot go as a file', async () => {
  const over = 'x'.repeat(ReplyLimits.text + 1);
  await assert.rejects(longReply(over, { files: 10 }), { message: 'This reply is over 16 KiB, so it goes as a file, and a reply carries at most 10 attachments. Remove one first.' });
  await assert.rejects(longReply('x'.repeat(300_000)), { message: 'This reply is 293 KiB, over the 256 KiB limit for an attachment.' });
});

// ---- #6850: normal (queue) by default, urgent (steer) when the owner picks it ----

test('a reply goes normal unless urgent, and a resend or a recheck keeps its mode', async () => {
  const { conn, service, submit } = setup();
  submit();
  assert.equal(conn.client.last().data.mode, 'queue');
  conn.client.last().resolve({ outcome: 'queued', reason: null, mode: 'queue' });
  await flush();
  service.recheck('h1', 's1');
  assert.equal(conn.client.last().data.mode, 'queue');
  conn.client.last().resolve({ outcome: 'delivered', reason: null, mode: 'queue' });
  await flush();
  service.submit({ hostId: 'h1', sessionId: 's1', text: 'now', urgent: true });
  assert.equal(conn.client.last().data.mode, 'steer');
  conn.client.last().reject(new HostError('session.reply', 'the host failed', { fromHost: true }));
  await flush();
  service.resend('h1', 's1');
  assert.equal(conn.client.last().data.mode, 'steer');
});

test('the client keeps the mode the host reports, and none from an older host', async () => {
  const sent = [];
  const t = { send(m) { sent.push(m); return Promise.resolve(); }, close() {}, onmessage: null, onclose: null };
  const client = new HostClient(t);
  const first = client.reply({ id: 's1', request: 'r1', text: 'go', mode: 'queue' });
  await flush();
  assert.equal(sent[0].data.mode, 'queue');
  t.onmessage({ re: sent[0].id, ok: true, result: { outcome: 'delivered', mode: 'steer' } });
  assert.equal((await first).mode, 'steer');
  const second = client.reply({ id: 's1', request: 'r2', text: 'go', mode: 'queue' });
  await flush();
  t.onmessage({ re: sent[1].id, ok: true, result: { outcome: 'delivered' } });
  assert.equal((await second).mode, undefined);
});

test('a normal reply a machine sent as urgent says so; an urgent one, or one it queued, does not', () => {
  const NOT_QUEUED = "Sent as urgent: this machine can't queue a reply.";
  const done = (outcome, urgent, mode, reason = null) => describeReply({ state: 'done', outcome, reason, answer: { text: 'go', attachments: [], urgent }, detail: { outcome, reason, mode } });
  const steered = done('delivered', false, null);
  assert.deepEqual([steered.text, steered.tone, steered.line], [NOT_QUEUED, 'warn', true]);
  assert.equal(done('delivered', false, 'steer').text, NOT_QUEUED);
  for (const [urgent, mode] of [[false, 'queue'], [true, 'steer'], [true, null]]) {
    assert.deepEqual([done('delivered', urgent, mode).text, done('delivered', urgent, mode).line], ['', false], `${urgent} ${mode}`);
  }
  const queued = done('queued', false, null);
  assert.deepEqual([queued.text, queued.more], ['queued, will type when the session is ready', "as urgent: this machine can't queue a reply"]);
  assert.equal(queued.speech, "Reply: queued, will type when the session is ready, as urgent: this machine can't queue a reply");
  assert.equal(done('queued', false, 'queue').speech, 'Reply: queued, will type when the session is ready');
  assert.equal(done('queued', false, 'queue').more, null);
  assert.equal(done('queued', false, null, 'inbox:queued').more, null);
});
