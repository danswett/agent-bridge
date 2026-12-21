// The latest turn drawn in the history because it holds a question (#8869): its streaming reply is
// parsed and drawn through the same pacing as the card's live reply (#2736), not on every update.
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { PacedReplies, replyKey } from '../../js/ui/history-view.js';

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

function replies(c) {
  const drawn = [];
  let hosts = 0;
  const paced = new PacedReplies({
    make: () => ({ host: ++hosts }),
    fill: (host, text) => drawn.push([c.now, host.host, text]),
    pace: { now: () => c.now, later: c.later, frame: c.frame, clearLater: c.clearLater, clearFrame: c.clearFrame },
  });
  return { paced, drawn };
}

test('a streaming reply keeps its element and is drawn at most once per gap, with the latest words', () => {
  const c = clock();
  const { paced, drawn } = replies(c);
  const first = paced.reply('r1', 'a');
  assert.deepEqual(drawn, [[0, 1, 'a']], 'a new reply is drawn at once');
  c.advance(200);
  paced.reply('r1', 'a b');
  for (const text of ['a b c', 'a b c d']) {
    c.advance(30);
    assert.equal(paced.reply('r1', text), first, 'the same element is kept');
  }
  assert.deepEqual(drawn, [[0, 1, 'a'], [200, 1, 'a b']]);
  c.advance(90);
  c.paint();
  assert.deepEqual(drawn, [[0, 1, 'a'], [200, 1, 'a b'], [350, 1, 'a b c d']]);
});

test('a reply whose words did not change is not parsed again when its turn is rebuilt', () => {
  const c = clock();
  const { paced, drawn } = replies(c);
  const host = paced.reply('r1', 'done');
  c.advance(500);
  assert.equal(paced.reply('r1', 'done'), host);
  assert.deepEqual(drawn, [[0, 1, 'done']]);
});

test('after cancel, a draw still waiting is dropped and nothing is drawn again', () => {
  const c = clock();
  const { paced, drawn } = replies(c);
  paced.reply('r1', 'a');
  c.advance(10);
  paced.reply('r1', 'a b');
  paced.cancel();
  c.advance(500);
  c.paint();
  assert.deepEqual(drawn, [[0, 1, 'a']]);
  assert.equal(c.timers.length + c.frames.length, 0);
});

test('a reply let go draws its waiting words at once, since its turn may stay drawn, and is not paced again', () => {
  const c = clock();
  const { paced, drawn } = replies(c);
  paced.reply('r1', 'a');
  paced.reply('r2', 'x');
  c.advance(10);
  paced.reply('r1', 'a b');
  paced.keep(new Set(['r2']));
  c.advance(500);
  c.paint();
  assert.equal(c.timers.length + c.frames.length, 0);
  assert.deepEqual(drawn, [[0, 1, 'a'], [0, 2, 'x'], [10, 1, 'a b']]);
  paced.reply('r1', 'a b');
  assert.deepEqual(drawn.at(-1), [510, 3, 'a b'], 'shown again, it is drawn afresh');
});

// #8901 review: a turn or part id holding ':' and a part id '0' against an id-less part at 0 must not share a key.
test('replies whose turn and part ids join alike, or an id against a place, keep distinct keys', () => {
  assert.notEqual(replyKey('a:b', 'c', 0), replyKey('a', 'b:c', 0));
  assert.notEqual(replyKey('t', '0', 1), replyKey('t', undefined, 0));
  assert.equal(replyKey('t', 'p', 3), replyKey('t', 'p', 5));
});
