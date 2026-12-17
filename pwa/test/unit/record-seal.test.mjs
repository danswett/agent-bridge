import { test } from 'node:test';
import assert from 'node:assert/strict';
import { createCipheriv, createHash } from 'node:crypto';
import { mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { pathToFileURL } from 'node:url';
import { seal, open, chainFields, RecordSealError } from '../../js/record-seal.js';
import { parseOrder } from '../../js/order-record.js';
import { generateMarkerVectors, generateWriterVectors, writeOrderRecordVectors } from './order-record-vector-helpers.mjs';

const path = new URL('../../../docs/protocol/vectors/order-records.json', import.meta.url);
const source = readFileSync(path, 'utf8').replace(/\r\n/g, '\n');
const vectors = JSON.parse(source);
const bytes = (hex) => new Uint8Array(Buffer.from(hex, 'hex'));
const hex = (b) => Buffer.from(b).toString('hex');
const sha = (b) => createHash('sha256').update(b).digest('hex');
const refuses = (code) => (e) => e instanceof RecordSealError && e.code === code;

// Independent Node/OpenSSL oracle; the production module uses only WebCrypto.
function buildVectors() {
  const keyHex = '000102030405060708090a0b0c0d0e0f101112131415161718191a1b1c1d1e1f';
  const context = { account: '12345', kind: 'order', id: 'yours' };
  const fields = { epochId: '00112233445566778899aabbccddeeff', writer: '0123456789abcdef0123456789abcdef',
    counter: '9007199254740993', predecessor: '00'.repeat(32) };
  const nonceHex = '000102030405060708090a0b';
  const header = Buffer.concat([Buffer.from('414253520100', 'hex'), bytes(fields.epochId), bytes(fields.writer),
    Buffer.alloc(8), bytes(fields.predecessor)]);
  header.writeBigUInt64BE(BigInt(fields.counter), 38);
  const aad = Buffer.concat([Buffer.from('abr1\0' + context.account + '\0order\0yours\0'), header]);
  const plaintext = Buffer.from(vectors.order.valid[1].text, 'utf8');
  const cipher = createCipheriv('aes-256-gcm', bytes(keyHex), bytes(nonceHex));
  cipher.setAAD(aad);
  const sealed = Buffer.concat([header, bytes(nonceHex), cipher.update(plaintext), cipher.final(), cipher.getAuthTag()]);
  return {
    about: 'K2 section 2. Hex encodes bytes; counters are decimal uint64 strings. Refusals copy sealedHex, resize (zero-pad), then XOR byte with 1 or replace context/key as specified. Test keys/nonces only. chainFields uses the authenticated per-record writer floors.',
    keyHex, context, fields, nonceHex, plaintextHex: hex(plaintext), headerHex: hex(header),
    aadHex: hex(aad), sealedHex: hex(sealed), sha256Hex: sha(sealed),
    refused: [
      { name: 'another account', context: { account: '12346' }, code: 'bad-tag' },
      { name: 'another record', context: { id: 'o-0123456789abcdef' }, code: 'bad-tag' },
      { name: 'another kind', context: { kind: 'marker' }, code: 'bad-tag' },
      ...[['epoch', 6], ['writer', 22], ['counter', 38], ['predecessor', 46], ['nonce', 78],
        ['ciphertext', 90], ['tag', sealed.length - 1]].map(([name, xorByte]) => ({ name, xorByte, code: 'bad-tag' })),
      { name: 'another key', xorKeyByte: 0, code: 'bad-tag' },
      { name: 'over 65536', length: 65537, code: 'too-large' },
      { name: 'under 106', length: 105, code: 'too-short' },
      { name: 'wrong magic', xorByte: 0, code: 'bad-format' },
      { name: 'another format', xorByte: 4, code: 'bad-format' },
      { name: 'nonzero reserved byte', xorByte: 5, code: 'bad-format' },
    ],
    counters: [
      { name: 'backward for this writer', seen: fields.counter, counter: '9007199254740992', code: 'backward-counter' },
      { name: 'same counter on reread', seen: fields.counter, counter: fields.counter },
      { name: 'forward', seen: fields.counter, counter: '9007199254740994' },
      { name: 'another writer has its own floor', seenWriter: 'ff'.repeat(16), seen: fields.counter, counter: '0' },
    ],
  };
}

test('the committed sealed vectors match an independent oracle; rewriting is opt-in', () => {
  const generated = buildVectors();
  if (process.env.UPDATE_PROTOCOL_VECTORS === '1') {
    writeOrderRecordVectors(path, generated);
    vectors.sealed = generated;
  }
  assert.deepEqual(vectors.sealed, generated);
});

test('one regeneration replaces stale sections and preserves the order fixture bytes', () => {
  const generated = buildVectors();
  const orderPrefix = (text) => text.slice(0, text.search(/\r?\n "(?:sealed|marker|writer)": /));
  const folder = mkdtempSync(join(tmpdir(), 'order-record-vectors-'));
  const file = pathToFileURL(join(folder, 'order-records.json'));
  try {
    for (const newline of ['\n', '\r\n']) {
      const original = source.replace(/\n/g, newline);
      writeFileSync(file, original.replace('"sealed": {', '"sealed": {"stale":true,').replace('"marker": {', '"marker": {"stale":true,'));
      writeOrderRecordVectors(file, generated);
      const updated = readFileSync(file, 'utf8');
      assert.equal(orderPrefix(updated), orderPrefix(original));
      const sections = JSON.parse(updated);
      assert.deepEqual(sections.sealed, generated);
      assert.deepEqual(sections.marker, generateMarkerVectors());
      assert.deepEqual(sections.writer, generateWriterVectors());
    }
  } finally {
    rmSync(folder, { recursive: true, force: true });
  }
});

const fieldsOf = (v) => ({ ...v.context, epochId: bytes(v.fields.epochId), writer: bytes(v.fields.writer),
  counter: BigInt(v.fields.counter), predecessor: bytes(v.fields.predecessor) });

test('a fixed nonce seals the order exactly and open exposes only authenticated fields', async (t) => {
  const v = vectors.sealed;
  const random = t.mock.method(crypto, 'getRandomValues', (target) => { target.set(bytes(v.nonceHex)); return target; });
  const sealed = await seal(bytes(v.keyHex), fieldsOf(v), bytes(v.plaintextHex));
  random.mock.restore();
  assert.equal(hex(sealed), v.sealedHex);
  const opened = await open(bytes(v.keyHex), v.context, sealed);
  for (const field of ['epochId', 'writer', 'predecessor']) { assert.equal(hex(opened[field]), v.fields[field]); }
  assert.equal(opened.counter, BigInt(v.fields.counter));
  assert.equal(hex(opened.nonce), v.nonceHex);
  assert.equal(hex(opened.plaintextBytes), v.plaintextHex);
  assert.deepEqual(parseOrder(new TextDecoder().decode(opened.plaintextBytes)), parseOrder(vectors.order.valid[1].text));
});

test('every moved, corrupted or malformed sealed vector is refused whole', async () => {
  const v = vectors.sealed;
  for (const c of v.refused) {
    const sealed = new Uint8Array(c.length ?? bytes(v.sealedHex).length);
    sealed.set(bytes(v.sealedHex).subarray(0, sealed.length));
    if (c.xorByte !== undefined) { sealed[c.xorByte] ^= 1; }
    const key = bytes(v.keyHex);
    if (c.xorKeyByte !== undefined) { key[c.xorKeyByte] ^= 1; }
    await assert.rejects(open(key, { ...v.context, ...c.context }, sealed), refuses(c.code), c.name);
  }
});

test('writer floors and predecessor are pure inputs, with tag verification before counter checks', async () => {
  const v = vectors.sealed, writer = bytes(v.fields.writer), lastSealed = bytes(v.sealedHex);
  assert.equal(hex((await chainFields({ writer, counter: 0n })).predecessor), '00'.repeat(32));
  for (const c of v.counters) {
    const counters = new Map([[c.seenWriter ?? v.fields.writer, BigInt(c.seen)]]);
    const promise = chainFields({ writer, counter: BigInt(c.counter) }, { counters, lastSealed });
    if (c.code) { await assert.rejects(promise, refuses(c.code), c.name); }
    else { assert.equal(hex((await promise).predecessor), v.sha256Hex, c.name); }
    assert.equal(counters.size, 1);
    assert.equal(counters.get(c.seenWriter ?? v.fields.writer), BigInt(c.seen));
  }
  const counters = new Map([[v.fields.writer, BigInt(v.fields.counter) + 1n]]);
  await assert.rejects(open(bytes(v.keyHex), v.context, lastSealed, { counters }), refuses('backward-counter'));
  lastSealed[90] ^= 1;
  await assert.rejects(open(bytes(v.keyHex), v.context, lastSealed, { counters }), refuses('bad-tag'));
});

test('production nonces are freshly sampled and the exact size bounds round trip', async () => {
  const v = vectors.sealed, key = bytes(v.keyHex), fields = fieldsOf(v);
  const first = await seal(key, fields, new Uint8Array());
  const second = await seal(key, fields, new Uint8Array(65430));
  assert.equal(first.length, 106);
  assert.equal(second.length, 65536);
  assert.notDeepEqual(first.subarray(78, 90), second.subarray(78, 90));
  assert.equal((await open(key, v.context, first)).plaintextBytes.length, 0);
  assert.equal((await open(key, v.context, second)).plaintextBytes.length, 65430);
  await assert.rejects(seal(key, fields, new Uint8Array(65431)), refuses('too-large'));
});

test('invalid inputs cannot truncate counters, weaken keys or collide across AAD separators', async () => {
  const v = vectors.sealed, key = bytes(v.keyHex), fields = fieldsOf(v), plain = bytes(v.plaintextHex);
  for (const counter of [-1n, 1n << 64n, Number.MAX_SAFE_INTEGER + 1, 0.5, '1']) {
    await assert.rejects(seal(key, { ...fields, counter }, plain), refuses('bad-counter'));
  }
  for (const change of [{ account: '12\0order' }, { account: 'caf\u00e9' }, { kind: 'order\0' }, { id: '../yours' }]) {
    await assert.rejects(seal(key, { ...fields, ...change }, plain), refuses('bad-context'));
  }
  for (const size of [16, 24, 31, 33]) { await assert.rejects(seal(new Uint8Array(size), fields, plain), refuses('bad-key')); }
  for (const [field, size] of [['epochId', 15], ['writer', 17], ['predecessor', 31]]) {
    await assert.rejects(seal(key, { ...fields, [field]: new Uint8Array(size) }, plain), refuses('bad-header'));
  }
  const max = await seal(key, { ...fields, counter: (1n << 64n) - 1n }, plain);
  assert.equal((await open(key, v.context, max)).counter, (1n << 64n) - 1n);
});
