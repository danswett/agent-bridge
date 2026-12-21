// #9081: the roamed order record (kind order, id p1) as the PWA seals it. C# RecordSealTests and
// Swift OrderSealerTests open these bytes and re-seal them with the fixed nonce, byte for byte.
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { existsSync, readFileSync, writeFileSync } from 'node:fs';
import { deriveRecordKey } from '../../js/account-key.js';
import { open, seal } from '../../js/record-seal.js';

const dir = new URL('../../../docs/protocol/vectors/', import.meta.url);
const path = new URL('order-p1.json', dir);
const hex = (b) => Buffer.from(b).toString('hex');
const bytes = (h) => Uint8Array.from(Buffer.from(h, 'hex'));

async function buildVector() {
  const account = JSON.parse(readFileSync(new URL('account-key.json', dir), 'utf8')).context;
  const plaintextHex = JSON.parse(readFileSync(new URL('order-records.json', dir), 'utf8')).sealed.plaintextHex;
  const context = { account: account.account, generation: '0'.repeat(32), epoch: account.epoch, kind: 'order', id: 'p1' };
  const fields = { epochId: context.epoch, writer: account.recipient, counter: '1766300000000', predecessor: '00'.repeat(32) };
  const nonceHex = '101112131415161718191a1b';
  const recordKey = await deriveRecordKey(bytes(account.key), context);
  const original = crypto.getRandomValues;
  crypto.getRandomValues = (target) => { target.set(bytes(nonceHex)); return target; };
  let sealed;
  try {
    sealed = await seal(recordKey, { account: context.account, kind: 'order', id: 'p1', epochId: bytes(fields.epochId),
      writer: bytes(fields.writer), counter: BigInt(fields.counter), predecessor: bytes(fields.predecessor) }, bytes(plaintextHex));
  } finally {
    crypto.getRandomValues = original;
  }
  return {
    about: 'P1 roamed order record (account-key.md P1: generation of 32 zeros), sealed by the PWA. Epoch key, account, epoch and writer are account-key.json context (key, account, epoch, recipient); plaintext is order-records.json sealed.plaintextHex. Test keys only. Only UPDATE_PROTOCOL_VECTORS=1 rewrites this file.',
    epochKeyHex: account.key, context, recordKeyHex: hex(recordKey), fields, nonceHex, plaintextHex, sealedHex: hex(sealed),
  };
}

test('the committed P1 order vector is what the PWA seals; rewriting is opt-in', async () => {
  const generated = await buildVector();
  if (process.env.UPDATE_PROTOCOL_VECTORS === '1') {
    writeFileSync(path, `${JSON.stringify(generated, null, 1)}\n`);
  }
  assert.ok(existsSync(path), 'docs/protocol/vectors/order-p1.json is missing');
  assert.deepEqual(JSON.parse(readFileSync(path, 'utf8')), generated);
});

test('the PWA opens the P1 order vector and refuses it under another record id', async () => {
  assert.ok(existsSync(path), 'docs/protocol/vectors/order-p1.json is missing');
  const v = JSON.parse(readFileSync(path, 'utf8'));
  const key = await deriveRecordKey(bytes(v.epochKeyHex), v.context);
  const name = { account: v.context.account, kind: 'order', id: 'p1' };
  const opened = await open(key, name, bytes(v.sealedHex));
  assert.equal(hex(opened.plaintextBytes), v.plaintextHex);
  assert.equal(hex(opened.writer), v.fields.writer);
  assert.equal(opened.counter, BigInt(v.fields.counter));
  await assert.rejects(open(key, { ...name, id: 'yours' }, bytes(v.sealedHex)), { code: 'bad-tag' });
});
