// #10325: Urgent is a toggle button (aria-pressed) in the composer toolbar, not a checkbox in the text row.
// Pressed it sends 'steer'; off, 'queue'; a send turns it off again (#6850).
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { replyMode, setUrgent, toggleUrgent } from '../../js/ui/reply-view.js';

function button(pressed) {
  const attrs = new Map([['aria-pressed', pressed]]);
  return { getAttribute: (k) => attrs.get(k) ?? null, setAttribute: (k, v) => attrs.set(k, String(v)) };
}

test('Urgent pressed steers and off queues, read from aria-pressed alone', () => {
  assert.equal(replyMode(button('true')), 'steer');
  assert.equal(replyMode(button('false')), 'queue');
  assert.equal(replyMode(button(undefined)), 'queue');
});

test('a press toggles aria-pressed, and the reset after a send turns it off', () => {
  const b = button('false');
  toggleUrgent(b);
  assert.equal(b.getAttribute('aria-pressed'), 'true');
  assert.equal(replyMode(b), 'steer');
  toggleUrgent(b);
  assert.equal(b.getAttribute('aria-pressed'), 'false');
  toggleUrgent(b);
  setUrgent(b, false);
  assert.equal(b.getAttribute('aria-pressed'), 'false');
  assert.equal(replyMode(b), 'queue');
});