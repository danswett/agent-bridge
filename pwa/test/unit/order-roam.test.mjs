// Your order roams (#759 S6a): moves and pins are row registers, and a synced record draws only
// on releaseBatch.
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { arrangeRows, keyBetween, spread } from '../../js/order-rows.js';

test('keyBetween is strictly between its bounds, at most 32 digits, or null', () => {
  const cases = [['', null], ['', 'a'], ['a', 'b'], ['a', 'a1'], ['az', 'b'], ['zz', null], ['a0', 'a01'], ['', '001'], ['a', 'a00'], ['', '00']];
  for (const [lo, hi] of cases) {
    const k = keyBetween(lo, hi);
    assert.ok(k > lo && (hi === null || k < hi) && /^[0-9a-z]{1,32}$/.test(k), `${lo}..${hi} gave ${k}`);
  }
  assert.equal(keyBetween('a', 'a'), null);
  assert.equal(keyBetween('b', 'a'), null);
  assert.equal(keyBetween('a', 'a0'), null, 'nothing sorts between a key and itself plus 0');
  const a31 = 'a'.repeat(31);
  assert.equal(keyBetween(a31, `${a31}1`), `${a31}0`, 'the 32nd digit can still split them');
  assert.equal(keyBetween('z'.repeat(32), null), null);
  let lo = '';
  for (let i = 0; i < 40; i += 1) { const k = keyBetween(lo, 'b'); if (k === null) { break; } assert.ok(k > lo); lo = k; }
  const s = spread(500);
  assert.ok(s.every((k, i) => i === 0 || k > s[i - 1]) && s.every((k) => k.length === 3));
});

test('arrangeRows reorders registered rows in their slots and leaves the others put', () => {
  const reg = (k, counter = 1) => ({ value: { key: k, pinned: false }, counter, deviceTag: 'a'.repeat(32) });
  const merge = { rows: { c: reg('1'), a: reg('2'), n: reg('3') }, membership: {}, groups: {} };
  assert.deepEqual(arrangeRows(merge, { pinned: [], order: ['a', 'x', 'c', 'y'] }),
    { pinned: [], order: ['c', 'x', 'a', 'y', 'n'] });
  merge.rows.x = { value: { key: '5', pinned: true }, counter: 2, deviceTag: 'b'.repeat(32) };
  assert.deepEqual(arrangeRows(merge, { pinned: ['p'], order: ['a', 'x', 'c', 'y'] }),
    { pinned: ['p', 'x'], order: ['c', 'a', 'y', 'n'] });
});
