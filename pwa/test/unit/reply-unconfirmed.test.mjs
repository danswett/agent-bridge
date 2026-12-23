// #5796: a reply the host reported unconfirmed, with no stage, is terminal: one Unconfirmed state, nothing resends it, and a reload
// brings it back as it was rather than sending it again (docs/design/reply-deduplication.md, "Preserve delivery outcomes").
import { beforeEach, test } from 'node:test';
import assert from 'node:assert/strict';
import { ReplyService } from '../../js/reply-service.js';
import { accountStore } from '../../js/signin.js';

const slot = { hostId: 'h1', sessionId: 's1' };
const key = 'agent-bridge.app.replies:"a":["h1","s1",""]';
const REASON = 'the session did not record the reply within 60 seconds';
const flush = () => new Promise((resolve) => setImmediate(resolve));
beforeEach((t) => t.mock.timers.enable({ apis: ['setTimeout'] }));
function fixture() {
  const values = new Map(), calls = [], script = [];
  const storage = {
    get length() { return values.size; },
    key: (i) => [...values.keys()][i],
    getItem: (k) => values.get(k) ?? null,
    setItem: (k, v) => values.set(k, v),
    removeItem: (k) => values.delete(k),
  };
  let tail = Promise.resolve(), serial = 0;
  const locks = { request: (_key, fn) => { const result = tail.then(fn); tail = result.catch(() => {}); return result; } };
  accountStore.save({ accountId: 'a', token: 'fixture-only' }, storage);
  // A host that has forgotten the request (restarted): asked again, it would type it again, and says delivered.
  const client = { closed: false, async reply(data) { calls.push(data); return script.shift() ?? { outcome: 'delivered' }; } };
  const make = () => new ReplyService({ current: () => ({ hostId: 'h1', client }), uuid: () => `request-${++serial}`, now: () => 1000, persistence: { storage, account: 'a', locks } });
  return { calls, script, make, storage, saved: () => JSON.parse(storage.getItem(key)) };
}
const seen = (e) => [e.state, e.outcome, e.reason, e.answer.text];

test('an unconfirmed reply survives a reload as one terminal Unconfirmed state, and nothing sends it again', async () => {
  const f = fixture(), first = f.make();
  f.script.push({ outcome: 'unconfirmed', reason: REASON });
  await first.submit({ ...slot, text: 'did it land?' });
  await flush();
  assert.deepEqual(seen(first.get('h1', 's1')), ['done', 'unconfirmed', REASON, 'did it land?']);
  assert.equal(await first.resend('h1', 's1'), null);
  first.ready();
  await flush();
  assert.equal(f.calls.length, 1);
  assert.equal(f.saved().request, 'request-1'); // its identity is still held
  first.clear();
  const reloaded = f.make();
  assert.deepEqual(seen(reloaded.get('h1', 's1')), ['done', 'unconfirmed', REASON, 'did it land?']);
  await reloaded.ready();
  await flush();
  assert.equal(await reloaded.resend('h1', 's1'), null);
  assert.equal(f.calls.length, 1);
  assert.deepEqual(seen(reloaded.get('h1', 's1')), ['done', 'unconfirmed', REASON, 'did it land?']);
  reloaded.clear();
});

// One the host typed but could not confirm (a stage) is still asked about again with the same request (#467), after a reload too.
test('an unconfirmed reply with a stage is still asked about again after a reload', async () => {
  const f = fixture(), first = f.make();
  f.script.push({ outcome: 'unconfirmed', reason: REASON, stage: 'typed' });
  await first.submit({ ...slot, text: 'typed?' });
  await flush();
  first.clear();
  assert.equal(f.saved().unconfirmed, undefined);
  const reloaded = f.make();
  await reloaded.ready();
  await flush();
  assert.equal(f.calls.length, 2);
  assert.equal(f.calls[1].request, 'request-1');
  assert.equal(reloaded.get('h1', 's1').outcome, 'delivered');
  reloaded.clear();
});

// #8908: a Send after an unconfirmed reply is a new reply: its own words, as a new request, sent once. The unconfirmed one is never
// sent again with its own request, and a Send while a reply is still on its way still sends nothing more.
const newSend = async (f, service) => {
  const entry = await service.submit({ ...slot, text: 'the new words' });
  await flush();
  assert.equal(f.calls.length, 2);
  assert.deepEqual([f.calls[1].request, f.calls[1].text], ['request-2', 'the new words']);
  assert.deepEqual([entry.request, entry.answer.text], ['request-2', 'the new words']);
  assert.deepEqual(seen(service.get('h1', 's1')), ['done', 'delivered', undefined, 'the new words']);
};

test('a Send after an unconfirmed reply sends the new words once, as a new request', async () => {
  const f = fixture(), service = f.make();
  f.script.push({ outcome: 'unconfirmed', reason: REASON });
  await service.submit({ ...slot, text: 'did it land?' });
  await flush();
  await newSend(f, service);
  service.clear();
});

test('a Send after an unconfirmed reply with a stage sends the new words once, as a new request', async () => {
  const f = fixture(), service = f.make();
  f.script.push({ outcome: 'unconfirmed', reason: REASON, stage: 'typed' });
  await service.submit({ ...slot, text: 'typed?' });
  await flush();
  await newSend(f, service);
  service.clear();
});

// Another tab, open before the reply went, knows it only from what was saved.
test('a Send from another tab after an unconfirmed reply sends the new words once, as a new request', async () => {
  const f = fixture(), other = f.make(), service = f.make();
  f.script.push({ outcome: 'unconfirmed', reason: REASON });
  await service.submit({ ...slot, text: 'did it land?' });
  await flush();
  await newSend(f, other);
  service.clear();
  other.clear();
});

// One with a file keeps its outcome too: a missing attachment matters only to a reply that could still be sent.
test('an unconfirmed reply with an attachment survives reload after reload as it was, with its identity held', async () => {
  const f = fixture();
  const record = { ...slot, questionId: '', request: 'request-1', text: 'see file', attachments: ['file-1'], firstSentAt: 1000, unconfirmed: REASON };
  f.storage.setItem(key, JSON.stringify(record));
  for (let i = 0; i < 2; i++) {
    const reloaded = f.make();
    assert.deepEqual(seen(reloaded.get('h1', 's1')), ['done', 'unconfirmed', REASON, 'see file']);
    await reloaded.ready();
    await flush();
    assert.deepEqual(f.saved(), record);
    reloaded.clear();
  }
  assert.equal(f.calls.length, 0);
});
