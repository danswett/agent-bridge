// The wait before the relay connection tries again (backoff.js, #578): full jitter up to
// min(30 s, 1 s * 2^n), a relay restarting (1012) included, so its first retry comes within a second.
// The host and the Windows app keep the same schedule (ReconnectBackoffTests.cs).
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { CAP_MS, ReconnectBackoff } from '../../js/backoff.js';

const pinned = (r) => new ReconnectBackoff(() => r);
const schedule = (b, n) => Array.from({ length: n }, () => b.next());

test('the longest waits double from one second and stop at thirty', () => {
  const waits = schedule(pinned(0.999_999_999), 8);
  assert.deepEqual(waits.map((w) => Math.round(w / 1000)), [1, 2, 4, 8, 16, 30, 30, 30]);
  assert.ok(waits.every((w) => w <= CAP_MS));
});

test('a wait is drawn from zero up to its ceiling, not fixed at it', () => {
  assert.deepEqual(schedule(pinned(0), 8), [0, 0, 0, 0, 0, 0, 0, 0]);
  assert.deepEqual(schedule(pinned(0.5), 6), [500, 1000, 2000, 4000, 8000, 15000]);
});

test('a random source outside zero to one never stretches or reverses a wait', () => {
  for (const r of [1, 1.5, -1, NaN]) { assert.equal(pinned(r).next(), 0); }
});

test('only a successful connection starts the schedule again', () => {
  const b = pinned(0.5);
  schedule(b, 4);
  assert.equal(b.attempt, 4);
  b.reset();
  assert.equal(b.attempt, 0);
  assert.equal(b.next(), 500);
});

test('many attempts stay at the cap', () => {
  const b = pinned(0.999_999_999);
  schedule(b, 200);
  const w = b.next();
  assert.ok(w > 29000 && w <= CAP_MS, `${w}`);
});
