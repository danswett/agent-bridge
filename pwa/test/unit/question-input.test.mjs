// An approval's Input (P6a/P9a, v1-sessions.md "inputShown"): the PWA's one helper hashes it as the host
// does, against the vectors the protocol names; Approve names it only to a host that asks, Deny never.
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { INPUT_CAPABILITY, inputDigest, needsInputShown, withInputShown } from '../../js/question-input.js';
import { readQuestion, readSession } from '../../js/protocol.js';
import { needsYou } from '../../js/needs-you.js';

const decision = [{ name: 'decision', type: 'choice', required: true, options: [{ value: 'approve', label: 'Approve once' }, { value: 'deny', label: 'Deny' }] }];
const approval = (input) => readQuestion({ id: 'q', kind: 'approval', message: 'Allow **shell**?', fields: decision, ...(input === undefined ? {} : { input }) });
const approve = { fields: { decision: 'approve' } };
const deny = { fields: { decision: 'deny' } };
const HOST = ['sessions.read', 'sessions.answer', 'sessions.approve', INPUT_CAPABILITY];
const OLD_HOST = HOST.filter((c) => c !== INPUT_CAPABILITY);

test('the Input digest is the protocol vectors\' SHA-256 of its UTF-8 exactly as sent, never normalised', async () => {
  assert.equal(await inputDigest('git push --force origin main'), 'd20c97f7d0825f2f93cb4052cd7e62799a2f731d5cecc35b5e6e21910362d940');
  assert.equal(await inputDigest('rm -rf ./caf\u00e9'), 'd965088457130f3543b16c2c4b5558399499ba6a1577ae4ca5d30afd0919d567');
  assert.equal(await inputDigest('rm -rf ./cafe\u0301'), 'cb8e8990ed5fd80898c0d79a0cf1c62d132dc1d61e1348cb8141f8711d0cc21d');
});

test('a question\'s Input is read exactly as sent, and is null when the host sent none', () => {
  assert.equal(approval('rm -rf ./cafe\u0301\r\n').input, 'rm -rf ./cafe\u0301\r\n');
  assert.equal(approval(undefined).input, null);
});

test('a non-string Input drops the question, and one over 8 KiB of UTF-8 is read as truncated with no Input', () => {
  assert.equal(approval(42), null);
  assert.equal(approval({ cmd: 'x' }), null);
  assert.equal(approval(null).input, null);
  const at = approval('a'.repeat(8 * 1024));
  assert.equal(at.input, 'a'.repeat(8 * 1024));
  assert.equal(at.truncated, false);
  // 4097 two-byte characters: 8194 bytes, though only 4097 UTF-16 units.
  const over = approval('\u00e9'.repeat(4097));
  assert.equal(over.input, null);
  assert.equal(over.truncated, true);
});

test('Approve of an approval with Input names the Input drawn, to a host that asks for it', async () => {
  const q = approval('git push --force origin main');
  const digest = await inputDigest(q.input);
  assert.deepEqual(withInputShown(q, approve, HOST, digest), { fields: { decision: 'approve' }, inputShown: 'd20c97f7d0825f2f93cb4052cd7e62799a2f731d5cecc35b5e6e21910362d940' });
});

test('a changed Input is drawn again and named afresh, so Approve never names what was shown before', async () => {
  const before = approval('rm -rf ./cafe');
  const after = approval('rm -rf ./caf\u00e9');
  const shown = withInputShown(after, approve, HOST, await inputDigest(after.input));
  assert.equal(shown.inputShown, 'd965088457130f3543b16c2c4b5558399499ba6a1577ae4ca5d30afd0919d567');
  assert.notEqual(shown.inputShown, await inputDigest(before.input));
});

test('Deny, an older host, and an approval without Input send no inputShown', () => {
  const q = approval('git push --force origin main');
  assert.equal(needsInputShown(q, deny, HOST), false);
  assert.deepEqual(withInputShown(q, deny, HOST, 'x'), deny);
  assert.equal(needsInputShown(q, approve, OLD_HOST), false);
  assert.deepEqual(withInputShown(q, approve, OLD_HOST, 'x'), approve);
  assert.equal(needsInputShown(approval(undefined), approve, HOST), false);
  assert.equal(needsInputShown(readQuestion({ id: 'f', kind: 'form', message: 'Pick', fields: decision, input: 'x' }), approve, HOST), false);
});

test('an approval with Input opens its card from the Needs you lane rather than approving there', () => {
  const at = '2026-11-01T12:00:00.000Z';
  const session = (input) => readSession({ id: 's', agent: 'copilot', title: 'S', status: 'waiting', statusSince: at, updatedAt: at, activity: {},
    question: { id: 'q', kind: 'approval', message: 'Allow **shell**?\n\n```\ngit push\n```', askedAt: at, fields: decision, ...(input ? { input } : {}) } });
  const lane = (s) => needsYou([{ hostId: 'h', session: s }], { capabilities: () => HOST, nameOf: () => 'Laptop' });
  assert.equal(lane(session(null))[0].mode, 'approve');
  assert.equal(lane(session('git push --force origin main'))[0].mode, 'open');
});
