import { test } from 'node:test';
import assert from 'node:assert/strict';
import { ScrollFollow } from '../../js/ui/scroll-follow.js';
import { awayFrom, jumpText } from '../../js/ui/jump-latest.js';

class Pane extends EventTarget {
  #top = 900;
  scrollHeight = 1000;
  clientHeight = 100;
  style = {};
  children = [];
  ownerDocument = { defaultView: {} };
  get scrollTop() { return this.#top; }
  set scrollTop(value) { this.#top = Math.max(0, Math.min(value, this.scrollHeight - this.clientHeight)); }
  getClientRects() { return [{}]; }
}

test('a reveal completion without scrollend releases only its own hold', (t) => {
  const pane = new Pane();
  const follow = new ScrollFollow(pane);
  t.after(() => follow.dispose());
  const first = follow.appScroll(() => { pane.scrollTop = 500; });
  const second = follow.appScroll(() => { pane.scrollTop = 600; });
  first();
  pane.scrollTop = 560;
  pane.dispatchEvent(new Event('scroll'));
  assert.equal(follow.following, true, 'an old completion must not release the newer reveal');
  second();
  pane.scrollTop = 520;
  pane.dispatchEvent(new Event('scroll'));
  assert.equal(follow.following, false);
});

for (const type of ['wheel', 'touchmove']) {
  test(`header ${type} takes over a smooth reveal without scrollend and question closure keeps the reader`, (t) => {
    const pane = new Pane();
    const input = new EventTarget();
    let question = true;
    const follow = new ScrollFollow(pane, { input, canFollow: () => !question });
    t.after(() => follow.dispose());
    follow.appScroll(() => { pane.scrollTop = 500; });
    input.dispatchEvent(new Event(type));
    pane.scrollTop = 460;
    pane.dispatchEvent(new Event('scroll'));
    question = false;
    follow.resume();
    follow.after();
    assert.equal(pane.scrollTop, 460, 'closing the question must not jump to the bottom');
    assert.equal(follow.following, false);

    question = true;
    follow.appScroll(() => { pane.scrollTop = 500; });
    input.dispatchEvent(new Event(type));
    pane.scrollTop = 900;
    pane.dispatchEvent(new Event('scroll'));
    assert.equal(follow.following, true, 'header input back to the bottom must re-engage');
  });
}

test('initial question positioning is allowed but a completed deliberate reveal stays protected', (t) => {
  const pane = new Pane();
  const follow = new ScrollFollow(pane, { canFollow: (revealed) => !revealed });
  t.after(() => follow.dispose());
  pane.scrollTop = 100;
  follow.remember();
  follow.appScroll(() => {}, false)();
  follow.after();
  assert.equal(pane.scrollTop, 900);
  const done = follow.appScroll(() => { pane.scrollTop = 500; });
  done();
  follow.after();
  assert.equal(pane.scrollTop, 500);
});

test('redisplay does not mistake hidden response measurements for arriving content', (t) => {
  const pane = new Pane();
  const response = { getBoundingClientRect: () => ({ height: 20 }) };
  pane.children = [response];
  pane.ownerDocument.defaultView.ResizeObserver = class { observe() {} unobserve() {} disconnect() {} };
  let visible = true;
  const follow = new ScrollFollow(pane, { visible: () => visible });
  t.after(() => follow.dispose());
  const resize = (height) => follow.changed([{ target: response, contentRect: { height } }]);
  resize(20);
  pane.scrollHeight = 1400;
  follow.after(false);
  visible = false;
  resize(0);
  visible = true;
  resize(20);
  assert.equal(pane.scrollTop, 900);
});

test('opening resets a cached reader hold but a later scroll up holds new content again', (t) => {
  const pane = new Pane();
  const follow = new ScrollFollow(pane);
  t.after(() => follow.dispose());
  pane.scrollTop = 500;
  pane.dispatchEvent(new Event('scroll'));
  follow.appScroll(() => {})();
  follow.open();
  assert.equal(pane.scrollTop, 900);
  pane.scrollTop = 820;
  pane.dispatchEvent(new Event('scroll'));
  pane.scrollHeight += 300;
  follow.after();
  assert.equal(pane.scrollTop, 820);
});

test('opening applies deferred turns received while the cached session was not following', (t) => {
  const pane = new Pane();
  let shown;
  const follow = new ScrollFollow(pane, { onFollow: () => { shown = follow.shown.activity.turn; } });
  t.after(() => follow.dispose());
  follow.display({ activity: { turn: 'first' } });
  pane.scrollTop = 500;
  pane.dispatchEvent(new Event('scroll'));
  follow.display({ activity: { turn: 'second' } });
  follow.open();
  assert.equal(shown, 'second');
  assert.equal(follow.deferred, false);
  assert.equal(pane.scrollTop, 900);
});

for (const growth of ['later response', 'same-frame response', 'padding', 'newly drawn history', 'initially hidden content', 'replacement reply']) {
  test(`a disclosure holds its initial measurement, but ${growth} growth is followed`, (t) => {
    const pane = new Pane();
    let height = 30;
    let padding = 10;
    let visible = growth !== 'initially hidden content';
    let response = { getBoundingClientRect: () => ({ height: visible ? height : 0 }) };
    pane.children = growth === 'newly drawn history' ? [] : [response];
    pane.ownerDocument.defaultView.ResizeObserver = class { observe(el, { box } = {}) { el.observedBox = box; } unobserve() {} disconnect() {} };
    const follow = new ScrollFollow(pane, { visible: () => visible });
    t.after(() => follow.dispose());
    pane.scrollHeight += 300;
    visible = true;
    pane.children = [response];
    follow.after(false);
    const grow = () => {
      height += 40;
      pane.scrollHeight += 40;
      if (growth === 'padding') { padding += 40; }
      if (growth === 'replacement reply') { response = { getBoundingClientRect: () => ({ height }) }; pane.children = [response]; }
      follow.after(false);
    };
    const resize = () => { if (growth !== 'padding' || response.observedBox === 'border-box') { follow.changed([{ target: response, contentRect: { height: height - padding }, borderBoxSize: [{ blockSize: height }] }]); } };
    if (growth === 'same-frame response') { grow(); }
    resize();
    assert.equal(pane.scrollTop, growth === 'same-frame response' ? 1240 : 900);
    assert.equal(follow.following, true);
    if (growth !== 'same-frame response') { grow(); resize(); }
    assert.equal(pane.scrollTop, 1240);
  });
}

class JumpPane extends Pane {
  scrolled = [];
  scrollTo({ top, behavior }) {
    this.scrolled.push({ top, behavior });
    if (behavior !== 'smooth') { this.scrollTop = top; }
  }
}
const turn = (id) => ({ activity: { turn: id } });
const at = (pane, top) => { pane.scrollTop = top; pane.dispatchEvent(new Event('scroll')); };
const jumping = (t, options = {}) => {
  const pane = new JumpPane();
  const follow = new ScrollFollow(pane, options);
  t.after(() => follow.dispose());
  return { pane, follow };
};

test('away is more than a screen above the end, said once for each change, from what it already remembers', (t) => {
  const seen = [];
  const { pane, follow } = jumping(t, { onPosition: (state) => seen.push(state) });
  const awayAt = (top, max = 1000) => awayFrom({ top, max, client: 400 });
  assert.deepEqual([1000, 700, 600, 599, 0].map((top) => awayAt(top)), [false, false, false, true, true]);
  assert.equal(awayAt(0, 300), false, 'less than a screen of scroll never shows the pill');
  assert.equal(follow.away, false, 'it opens at the end');
  pane.scrollTop = 0;
  follow.remember();
  assert.equal(follow.away, false, 'a layout that has not reached the end yet is not the reader going back');
  pane.scrollTop = 900;
  follow.remember();
  for (const [top, away] of [[850, false], [800, false], [799, true], [300, true], [100, true], [900, false]]) {
    at(pane, top);
    assert.equal(follow.away, away, `at ${top}`);
  }
  assert.deepEqual(seen, [{ away: true, count: 0 }, { away: false, count: 0 }], 'one report for each change, not each scroll');
  at(pane, 300);
  Object.assign(pane, { scrollHeight: 0, clientHeight: 0 });
  follow.remember();
  assert.equal(seen.length, 3, 'a view with no height (hidden) says nothing: it cannot hide the pill of a reader still back');
});
test('turns arriving while away are counted; the live turn, and turns at the end, are not; reading to the end clears it', (t) => {
  const seen = [];
  const { pane, follow } = jumping(t, { onPosition: (state) => seen.push(state) });
  assert.deepEqual([{}, { count: 0 }, { count: 1 }, { count: 9 }, { count: 10 }, { count: 12 }, { question: true }, { count: 12, question: true }].map(jumpText),
    ['Jump to latest', 'Jump to latest', '1 new · Jump to latest', '9 new · Jump to latest', '9+ new · Jump to latest', '9+ new · Jump to latest', 'Question · Jump to latest', 'Question · Jump to latest']);
  follow.display(turn('t1'));
  at(pane, 300);
  for (const id of ['t2', 't3', 't3']) { follow.display(turn(id)); }
  assert.equal(follow.newCount, 2, 'the same turn twice is one');
  follow.display({ activity: { turn: 't1' }, extra: 'the live words of the turn on screen' });
  assert.equal(follow.newCount, 2, 'the turn on screen growing is not new');
  at(pane, 900);
  assert.equal(follow.newCount, 0);
  assert.deepEqual(seen.at(-1), { away: false, count: 0 });
});
test('resizing only the pane refreshes the screen-height threshold', (t) => {
  const pane = new JumpPane(), observed = new Set(), seen = [];
  let resize;
  pane.ownerDocument.defaultView.ResizeObserver = class {
    constructor(callback) { resize = callback; }
    observe(el) { observed.add(el); } unobserve(el) { observed.delete(el); } disconnect() {}
  };
  const follow = new ScrollFollow(pane, { onPosition: (state) => seen.push(state.away) });
  t.after(() => follow.dispose());
  at(pane, 300);
  pane.clientHeight = 400;
  if (observed.has(pane)) { resize([{ target: pane, contentRect: { height: 400 } }]); }
  assert.deepEqual(seen, [true, false]);
});
test('a newer question reveal cancels a smooth jump before its scrollend or timeout', (t) => {
  t.mock.timers.enable({ apis: ['setTimeout'] });
  const { pane, follow } = jumping(t, { canFollow: (revealed) => !revealed });
  at(pane, 300);
  follow.jump('smooth');
  follow.appScroll(() => { pane.scrollTop = 500; })();
  pane.dispatchEvent(new Event('scrollend'));
  t.mock.timers.tick(1500);
  assert.equal(pane.scrollTop, 500);
  assert.equal(follow.canPin, false, 'the newer reveal retains its protection');
});
test('jump goes to the end and draws what waits there; a smooth one scrolls once, and a wheel takes it over', (t) => {
  t.mock.timers.enable({ apis: ['setTimeout'] });
  const input = new EventTarget();
  let drawn = 0;
  const { pane, follow } = jumping(t, { input, onFollow: () => { drawn += 1; pane.scrollHeight += 200; } });
  follow.display(turn('t1'));
  at(pane, 300);
  follow.display(turn('t2'));
  follow.jump('auto');
  assert.equal(drawn, 1, 'the waiting turn is drawn');
  assert.equal(pane.scrollTop, pane.scrollHeight - pane.clientHeight, 'at the end, past the turn it drew');
  assert.deepEqual([follow.following, follow.away, follow.newCount], [true, false, 0]);
  at(pane, 300);
  follow.jump('smooth');
  assert.deepEqual([pane.scrolled.at(-1), pane.scrollTop], [{ top: 1100, behavior: 'smooth' }, 300], 'the browser animates it; nothing is set at once');
  input.dispatchEvent(new Event('wheel'));
  assert.equal(follow.following, false, 'a touch that stops it, with no scroll after it, is the person reading');
  at(pane, 500);
  assert.deepEqual([follow.following, follow.away], [false, true], 'the person is reading again');
  let moves = 0;
  follow.jump('smooth', () => { moves++; });
  follow.dispose();
  at(pane, 600);
  pane.dispatchEvent(new Event('scrollend'));
  t.mock.timers.tick(1500);
  input.dispatchEvent(new Event('wheel'));
  assert.deepEqual([pane.scrollTop, moves, follow.following], [600, 1, true], 'dispose removes the jump listeners and timeout');
});
test('a smooth jump rejoins a growing end, even with a question hold, unless interrupted', (t) => {
  t.mock.timers.enable({ apis: ['setTimeout'] });
  for (const [completion, grew, held] of [['landing', false, false], ['scrollend', false, false], ['scrollend', true, false], ['timeout', true, false], ['scrollend', true, true], ['timeout', true, true], ['resume', true, false], ['wheel', true, true]]) {
    const { pane, follow } = jumping(t, { canFollow: () => !held });
    follow.display(turn('first'));
    at(pane, 300);
    const moved = [];
    follow.jump('smooth', () => moved.push(pane.scrollTop));
    at(pane, 600);
    assert.deepEqual(moved, [300, 600], `${completion}: guard starts before moving and follows each step`);
    if (completion === 'resume') { follow.resume(); at(pane, 650); follow.display(turn('late')); }
    if (grew) { pane.scrollHeight += 300; }
    at(pane, 900);
    if (['wheel', 'scrollend'].includes(completion)) { pane.dispatchEvent(new Event(completion)); }
    t.mock.timers.tick(1500);
    assert.equal(pane.scrollTop, completion === 'wheel' ? 900 : pane.scrollHeight - pane.clientHeight, completion);
    assert.deepEqual([follow.following, follow.away], [completion !== 'wheel', completion === 'wheel'], completion);
    if (completion === 'resume') { assert.deepEqual([follow.shown.activity.turn, follow.newCount], ['late', 0]); }
    if (completion === 'wheel') { continue; }
    assert.equal(moved.at(-1), pane.scrollTop, `${completion}: guard restarts at the actual landing`);
    if (!held) {
      pane.scrollHeight += 120;
      follow.after();
      assert.deepEqual([follow.away, pane.scrollTop], [false, pane.scrollHeight - pane.clientHeight], `${completion}: and following it`);
    }
  }
});
