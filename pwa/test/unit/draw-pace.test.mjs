// A streaming reply drawn while someone types (#2736): redraws are paced and layout waits for idle.
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { Coalesced, idleFill } from '../../js/ui/draw-pace.js';

function clock() {
  const c = { now: 0, timers: [], frames: [], ids: 0 };
  c.later = (fn, ms) => { const id = ++c.ids; c.timers.push({ fn, at: c.now + ms, id }); return id; };
  c.clearLater = (id) => { c.timers = c.timers.filter((t) => t.id !== id); };
  c.frame = (fn) => { const id = ++c.ids; c.frames.push({ fn, id }); return id; };
  c.clearFrame = (id) => { c.frames = c.frames.filter((f) => f.id !== id); };
  c.advance = (ms) => {
    c.now += ms;
    for (const t of c.timers.filter((x) => x.at <= c.now)) { c.timers.splice(c.timers.indexOf(t), 1); t.fn(); }
  };
  c.paint = () => { for (const f of c.frames.splice(0)) { f.fn(); } };
  return c;
}

function paced(c, gap = 150) {
  const drawn = [];
  const pace = new Coalesced((v) => drawn.push([c.now, v]), { gap, now: () => c.now, later: c.later, frame: c.frame, clearLater: c.clearLater, clearFrame: c.clearFrame });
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

test('a value from another turn is drawn at once, and the earlier turn\'s waiting draw is dropped', () => {
  for (const at of ['timer', 'frame']) {
    const c = clock();
    const { pace, drawn } = paced(c);
    pace.set('A1', 'turn-a');
    c.advance(10);
    pace.set('A2', 'turn-a');
    if (at === 'frame') { c.advance(140); }
    pace.set('B1', 'turn-b');
    assert.deepEqual(drawn, [[0, 'A1'], [at === 'frame' ? 150 : 10, 'B1']], `B is drawn at once while A's ${at} waits`);
    assert.deepEqual([c.timers.length, c.frames.length], [0, 0], `A's ${at} is cleared`);
    c.advance(10);
    pace.set('B2', 'turn-b');
    c.advance(150);
    c.paint();
    assert.deepEqual(drawn.slice(2), [[at === 'frame' ? 310 : 170, 'B2']], 'the same turn is paced again');
  }
});

test('a value from the same turn, or with no turn named, is still paced', () => {
  const c = clock();
  const { pace, drawn } = paced(c);
  pace.set('a', 't');
  c.advance(10);
  pace.set('b', 't');
  pace.set('c');
  assert.deepEqual(drawn, [[0, 'a']]);
});

test('a session card paces its reply by the turn it shows', async () => {
  const { readFileSync } = await import('node:fs');
  const source = readFileSync(new URL('../../js/ui/session-card.js', import.meta.url), 'utf8');
  const draw = source.match(/\n {2}#drawResponse\([\s\S]*?\r?\n {2}\}\r?\n/)?.[0] ?? '';
  assert.match(draw, /this\.#response\.set\(response, turn\)/);
  assert.match(source, /#drawResponse\(response, (?:false|true), responseTurn\(/);
});

test('cancel clears a waiting timer or frame, so a removed card is not drawn again', () => {
  for (const at of ['timer', 'frame']) {
    const c = clock();
    const { pace, drawn } = paced(c);
    pace.set('a');
    c.advance(10);
    pace.set('b');
    if (at === 'frame') { c.advance(140); }
    pace.cancel();
    assert.deepEqual([c.timers.length, c.frames.length], [0, 0], `the ${at} is cleared`);
    c.advance(500);
    c.paint();
    assert.deepEqual(drawn, [[0, 'a']], `nothing drawn after a cancel while the ${at} waits`);
    pace.set('c');
    assert.deepEqual(drawn, [[0, 'a']], 'a cancelled pace draws nothing more');
  }
});

test('a gap that is not a finite, non-negative number is refused, never scheduled', () => {
  for (const gap of [NaN, -1, Infinity, '150', null]) {
    const c = clock();
    assert.throws(() => paced(c, gap), RangeError, String(gap));
  }
});

test('a session card cancels its paced reply when it is disposed', async () => {
  const { readFileSync } = await import('node:fs');
  const source = readFileSync(new URL('../../js/ui/session-card.js', import.meta.url), 'utf8');
  const dispose = source.match(/\n {2}dispose\(\) \{[\s\S]*?\r?\n {2}\}\r?\n/)?.[0] ?? '';
  assert.match(dispose, /this\.#response\.cancel\(\)/);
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

test('a reply that goes back to the one drawn before its paced draw runs is not drawn, and does not hold back the next change', () => {
  const c = clock();
  const { pace, drawn } = paced(c);
  pace.set('a');
  c.advance(10);
  pace.set('b');
  pace.set('a');
  assert.deepEqual([c.timers.length, c.frames.length], [0, 0], 'the waiting draw is dropped');
  c.advance(140);
  c.paint();
  pace.set('c');
  assert.deepEqual(drawn, [[0, 'a'], [150, 'c']]);
});

test('with no turn named, a new prompt keys a new reply turn, so the last prompt\'s reply is not left under it', async () => {
  const { replyTurn } = await import('../../js/ui/draw-pace.js');
  const s = (activity) => ({ id: 's1', activity });
  assert.notEqual(replyTurn(s({ userMessage: 'one' })), replyTurn(s({ userMessage: 'two' })));
  assert.notEqual(replyTurn(s({ userMessage: 'one', responseTurn: 'r' })), replyTurn(s({ userMessage: 'two', responseTurn: 'r' })));
  assert.equal(replyTurn(s({ turn: 't', userMessage: 'one' })), replyTurn(s({ turn: 't', userMessage: 'one, edited' })), 'a named turn alone decides');
  assert.notEqual(replyTurn(s({ turn: 't', responseTurn: 'r' })), replyTurn(s({ turn: 'u', responseTurn: 'r' })));
});

test('a session card brings a revealed question back into sight after a paced reply draw', async () => {
  const { readFileSync } = await import('node:fs');
  const source = readFileSync(new URL('../../js/ui/session-card.js', import.meta.url), 'utf8');
  const draw = source.match(/\n {2}#response = new Coalesced\([\s\S]*?\r?\n {2}\}\);\r?\n/)?.[0] ?? '';
  assert.match(draw, /this\.#keepRevealed\(\)/);
  assert.match(source, /#drawResponse\(response, (?:false|true), replyTurn\(/);
});
