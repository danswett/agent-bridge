// A streaming reply drawn while someone types (#2736): redraws are paced and layout waits for idle.
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { Coalesced, idleFill } from '../../js/ui/draw-pace.js';

function clock() {
  const c = { now: 0, timers: [], frames: [] };
  c.later = (fn, ms) => { c.timers.push({ fn, at: c.now + ms }); };
  c.frame = (fn) => { c.frames.push(fn); };
  c.advance = (ms) => {
    c.now += ms;
    for (const t of c.timers.filter((x) => x.at <= c.now)) { c.timers.splice(c.timers.indexOf(t), 1); t.fn(); }
  };
  c.paint = () => { for (const fn of c.frames.splice(0)) { fn(); } };
  return c;
}

function paced(c, gap = 150) {
  const drawn = [];
  const pace = new Coalesced((v) => drawn.push([c.now, v]), { gap, now: () => c.now, later: c.later, frame: c.frame });
  return { pace, drawn };
}

test('a change after a quiet spell is drawn at once', () => {
  const c = clock();
  const { pace, drawn } = paced(c);
  pace.set('a');
  assert.deepEqual(drawn, [[0, 'a']]);
  c.advance(200);
  pace.set('b');
  assert.deepEqual(drawn, [[0, 'a'], [200, 'b']]);
});

test('changes within the gap are drawn once, with the latest value, on the frame after the gap', () => {
  const c = clock();
  const { pace, drawn } = paced(c);
  pace.set('a');
  for (const v of ['b', 'c', 'd']) { c.advance(30); pace.set(v); }
  assert.deepEqual(drawn, [[0, 'a']]);
  c.advance(59);
  c.paint();
  assert.deepEqual(drawn, [[0, 'a']], 'nothing before the gap ends');
  c.advance(1);
  assert.deepEqual(drawn, [[0, 'a']], 'the draw waits for a frame');
  c.paint();
  assert.deepEqual(drawn, [[0, 'a'], [150, 'd']]);
});

test('a steady stream is drawn no more often than the gap and always ends on its last value', () => {
  const c = clock();
  const { pace, drawn } = paced(c);
  for (let i = 1; i <= 40; i += 1) { pace.set(i); c.advance(16); c.paint(); }
  c.advance(150);
  c.paint();
  assert.equal(drawn.at(-1)[1], 40);
  for (let i = 1; i < drawn.length; i += 1) { assert.ok(drawn[i][0] - drawn[i - 1][0] >= 150, `draws ${i - 1}..${i} too close`); }
  assert.ok(drawn.length >= 4 && drawn.length <= 6, `${drawn.length} draws`);
});

test('the value already drawn is not drawn again and does not hold back the next change', () => {
  const c = clock();
  const { pace, drawn } = paced(c);
  pace.set('a');
  c.advance(200);
  pace.set('a');
  pace.set('b');
  assert.deepEqual(drawn, [[0, 'a'], [200, 'b']]);
});

test('flush draws now, the waiting draw is dropped, and the next change is not held back by it', () => {
  const c = clock();
  const { pace, drawn } = paced(c);
  pace.flush('a');
  pace.set('b');
  assert.deepEqual(drawn, [[0, 'a'], [0, 'b']]);
  c.advance(10);
  pace.set('c');
  pace.flush('d');
  c.advance(200);
  c.paint();
  assert.deepEqual(drawn, [[0, 'a'], [0, 'b'], [10, 'd']], 'the draw dropped by the flush stays dropped');
});

test('filling earlier reads no layout on the drawing path, only when idle', () => {
  const calls = [];
  let idle = null;
  const wanted = () => { calls.push('wanted'); return true; };
  const fits = () => { calls.push('fits'); return true; };
  assert.equal(idleFill({ wanted, fits, fill: () => calls.push('fill'), idle: (fn) => { idle = fn; } }), true);
  assert.deepEqual(calls, ['wanted']);
  idle();
  assert.deepEqual(calls, ['wanted', 'wanted', 'fits', 'fill']);
});

test('filling earlier is not asked for when the state rules it out, and not done when the view no longer fits', () => {
  let idle = null;
  const filled = [];
  assert.equal(idleFill({ wanted: () => false, fits: () => assert.fail('no layout'), fill: () => filled.push(1), idle: (fn) => { idle = fn; } }), false);
  assert.equal(idle, null);
  idleFill({ wanted: () => true, fits: () => false, fill: () => filled.push(1), idle: (fn) => { idle = fn; } });
  idle();
  assert.deepEqual(filled, []);
});
