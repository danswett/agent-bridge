// A keystroke in the reply box does no work that grows with the draft unless it must (#2736):
// the byte count is bounded by length far under the limit, a long draft is encoded once, and
// the phone's box is measured again only when its words could change its height.
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { ReplyLimits, draftBytes } from '../../js/replies.js';
import { fitStands } from '../../js/ui/reply-view.js';

function counting(run) {
  const encode = TextEncoder.prototype.encode;
  let calls = 0;
  TextEncoder.prototype.encode = function (s) { calls++; return encode.call(this, s); };
  try { return [run(), calls]; } finally { TextEncoder.prototype.encode = encode; }
}

const notice = ReplyLimits.text * 0.75;

test('a draft too short to reach the size notice is not encoded', () => {
  const text = 'é'.repeat(Math.floor(notice / 3) - 1);
  const [n, calls] = counting(() => draftBytes(text, notice));
  assert.equal(n, null);
  assert.equal(calls, 0);
});

test('a 60 KiB draft is encoded once and counted as the host counts it', () => {
  const text = 'a'.repeat(60 * 1024 - 4) + '🚀';
  const [n, calls] = counting(() => draftBytes(text, notice));
  assert.equal(n, 60 * 1024);
  assert.equal(calls, 1);
});

test('the length bound never hides a draft that reaches the notice', () => {
  // Three bytes per UTF-16 unit is the most: BMP characters past U+07FF, and a lone surrogate (U+FFFD).
  for (const unit of ['界', '\uD800', '🚀', 'a']) {
    for (const count of [Math.floor(notice / 3) - 1, Math.ceil(notice / 3), notice]) {
      const text = unit.repeat(count);
      const bytes = new TextEncoder().encode(text).length;
      const n = draftBytes(text, notice);
      if (bytes >= notice) { assert.equal(n, bytes, `${unit} x${count}`); }
      assert.ok(n === null || n === bytes, `${unit} x${count}`);
    }
  }
  assert.equal(draftBytes('界'.repeat(5462), notice), 16386);
});

test('words added at the end leave the box as tall as it is while they still fit', () => {
  assert.equal(fitStands('hello', 'hello!'), true);
  assert.equal(fitStands('hello', 'hello'), true);
  // Taken away, changed or put in the middle, they could make it shorter.
  assert.equal(fitStands('hello!', 'hello'), false);
  assert.equal(fitStands('hello', 'jello!'), false);
  assert.equal(fitStands('a\n\n\nb', 'a b and more'), false);
  // Never measured: measure.
  assert.equal(fitStands(null, 'hello'), false);
});
