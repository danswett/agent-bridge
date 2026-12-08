import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { canonical, decodeMarkers, encodeMarkers, fitMarkers, MARKER_LIMIT, mergeMarkerRecords, OrderRecordError, parseMarker } from '../../js/order-record.js';
import { seal } from '../../js/record-seal.js';
import { generateMarkerVectors } from './order-record-vector-helpers.mjs';

const file = new URL('../../../docs/protocol/vectors/order-records.json', import.meta.url);
const vectors = JSON.parse(readFileSync(file, 'utf8'));
const record = (h = ['a'], t = { '0\ns': 1 }) => ({ h, t, v: 1 });
const generated = generateMarkerVectors();
const v = vectors.marker;
const refuses = (code) => (e) => e instanceof OrderRecordError && e.code === code;
test('marker vectors match the shared fixture generator', () => assert.deepEqual(v, generated));
test('marker encode and decode use canonical table indices, including rowless sessions', () => {
  for (const c of v.valid) {
    assert.deepEqual(decodeMarkers(c.text), c.markers, c.name);
    assert.equal(encodeMarkers(c.markers), c.text, c.name);
  }
});
test('every malformed marker is refused whole with its code', () => {
  for (const c of v.refused) { assert.throws(() => parseMarker(c.text), refuses(c.code), c.name); }
  assert.throws(() => parseMarker(null), refuses('bad-json'));
  assert.throws(() => parseMarker('['.repeat(30000) + ']'.repeat(30000)), refuses('not-canonical'));
  assert.throws(() => parseMarker(' '.repeat(65536)), refuses('too-large'));
});
test('merging resolves hosts before max-merge and retains rowless and over-cap local markers', () => {
  for (const c of v.merge) {
    const result = mergeMarkerRecords(encodeMarkers(c.a), encodeMarkers(c.b));
    assert.deepEqual({ ...result }, c.result);
    assert.deepEqual(result, mergeMarkerRecords(encodeMarkers(c.b), encodeMarkers(c.a)));
    assert.deepEqual(result, mergeMarkerRecords(encodeMarkers(result), encodeMarkers(result)));
  }
  const markers = Object.fromEntries(Array.from({ length: MARKER_LIMIT }, (_, i) => [`h\ns${i}`, i]));
  assert.equal(Object.keys(mergeMarkerRecords(encodeMarkers(markers), encodeMarkers({ 'h\nextra': 0 }))).length, MARKER_LIMIT + 1);
});
test('fit leaves ended markers out first without deleting or changing the local copy', () => {
  for (const c of v.fit) {
    const markers = Object.fromEntries(Array.from({ length: c.count }, (_, i) => [`h\ns${i}`, i]));
    const snapshot = structuredClone(markers);
    const result = fitMarkers(markers, { ended: c.ended, rowOrder: Object.keys(markers) });
    assert.deepEqual(result.omitted, c.omitted, c.name);
    assert.equal(result.fullySynced, c.omitted.length === 0);
    assert.equal(Object.keys(decodeMarkers(result.text)).length, 90);
    assert.deepEqual(markers, snapshot);
  }
  const markers = Object.fromEntries(Array.from({ length: 65 }, (_, i) => [`h${i}\ns`, 0]));
  assert.deepEqual(fitMarkers(markers), { text: null, fullySynced: false, omitted: [], reason: 'limit' });
  assert.throws(() => encodeMarkers({ 'h\ns': -1 }), refuses('range'));
  assert.throws(() => fitMarkers({ 'h\ns': 0 }, { ended: { 'h\ns': -1 } }), refuses('range'));
});
test('the largest round marker cap seals within 65536 even at worst-case Unicode widths', async () => {
  const c = v.sizing;
  const h = Array.from({ length: c.hosts }, (_, i) => String.fromCodePoint(0x10000 + i).repeat(c.hostCharacters)).sort();
  const worst = (count) => canonical(record(h, Object.fromEntries(Array.from({ length: count }, (_, i) => [
    `${(i + 10) % 64}\n${String.fromCodePoint(0x10100 + i).repeat(c.sessionCharacters)}`, c.turn,
  ]))));
  const fields = { account: '1', kind: 'marker', id: 'all', epochId: new Uint8Array(16), writer: new Uint8Array(16), counter: 1n, predecessor: new Uint8Array(32) };
  const text = worst(c.entries);
  parseMarker(text);
  assert.equal((await seal(new Uint8Array(32), fields, new TextEncoder().encode(text))).length, c.sealedBytes);
  assert.equal(Buffer.byteLength(worst(c.nextRoundEntries)) + 106, c.nextRoundSealedBytes);
  await assert.rejects(seal(new Uint8Array(32), fields, new TextEncoder().encode(worst(c.nextRoundEntries))), (e) => e.code === 'too-large');
});
