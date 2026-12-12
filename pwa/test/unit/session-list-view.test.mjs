import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import vm from 'node:vm';
import { SessionOrder, orderKey } from '../../js/session-order.js';
import { RecentOrder } from '../../js/recent-order.js';
import { ReadDwell, DWELL_MS } from '../../js/read-dwell.js';
import { SessionsStore } from '../../js/sessions-store.js';
import { matchesSessionId } from '../../js/session-id-search.js';
import { displayName } from '../../js/protocol.js';
import { ago } from '../../js/ui/time.js';
import { loadBars } from '../../js/load-bars.js';

const document = { activeElement: null, addEventListener() {} };

class Element {
  children = [];
  dataset = {};
  get ownerDocument() { return document; }
  get firstChild() { return this.children[0] ?? null; }
  get nextSibling() { return this.parent?.children[this.parent.children.indexOf(this) + 1] ?? null; }
  append(child) { this.insertBefore(child, null); }
  insertBefore(child, next) {
    child.remove();
    this.children.splice(next ? this.children.indexOf(next) : this.children.length, 0, child);
    child.parent = this;
  }
  remove() {
    if (this.parent) { this.parent.children.splice(this.parent.children.indexOf(this), 1); this.parent = null; }
  }
  contains() { return false; }
  closest() { return null; }
  querySelectorAll() { return this.children; }
  getClientRects() { return []; }
  after() {}
  addEventListener() {}
  setAttribute() {}
}

class Card {
  element = new Element();
  view = new Element();
  els = { open: new Element() };
  constructor(session) { this.session = session; }
  update(session) { this.session = session; }
  setSelected(value) { this.selected = value; }
  setUnread(value) { this.unread = value; }
  setPinned() {}
  setStale() {}
}

// Execute the real view with inert rendering dependencies, without a browser or a copied draw loop.
const source = readFileSync(new URL('../../js/ui/views.js', import.meta.url), 'utf8')
  .replace(/^import .*;\r?$/gm, '').replace(/^export /gm, '');
const SessionListView = vm.runInNewContext(`${source}\nSessionListView`, {
  h: () => new Element(), SessionCard: Card, RowMenu: class {}, SessionOrder, RecentOrder, ReadDwell, matchesSessionId, displayName,
  whileVisible() {}, document, queueMicrotask, AbortController,
  flip: (_container, mutate) => mutate(),
  setTimeout: (...args) => globalThis.setTimeout(...args),
  clearTimeout: (handle) => globalThis.clearTimeout(handle),
}, { filename: 'views.js' });

const tile = vm.runInNewContext(`${source}\nmachineTile`, {
  h: (tag, props, ...children) => ({ tag, props, children: children.flat(Infinity).filter((c) => c != null), style: {} }),
  icon: () => null,
  displayName,
}, { filename: 'views.js' });
const elements = (node, tag) => typeof node !== 'object' || node === null ? []
  : [...(node.tag === tag ? [node] : []), ...(node.children ?? []).flatMap((child) => elements(child, tag))];
const runningTile = (sessions) => tile({ name: 'Test machine', raw: { sessions: '3 sessions' }, sessions, more: [], expanded: true });

test('the Fleet Running disclosure lists the existing session titles without interpreting them', () => {
  const titles = ['Build service', '<ready> & tests', ''];
  const rows = elements(runningTile(titles.map((title, i) => ({ id: `running-${i}`, title, displayTitle: i === 0 ? 'Shared build' : null }))), 'li');
  assert.deepEqual(rows.map((row) => row.children.join('')), ['Shared build', '<ready> & tests', 'Untitled session']);
});

for (const [name, sessions] of [['missing', undefined], ['empty', []]]) {
  test(`the Fleet Running disclosure invents no list or rows when session data is ${name}`, () => {
    const drawn = runningTile(sessions);
    assert.equal(elements(drawn, 'ul').length, 0);
    assert.equal(elements(drawn, 'li').length, 0);
  });
}

test('Fleet keeps reported names during reconnect grace, then clears stale or unheld lists', () => {
  const pageSource = readFileSync(new URL('../../js/ui/sessions-page.js', import.meta.url), 'utf8')
    .replace(/^import .*;\r?$/gm, '').replace(/^export /gm, '');
  let shown, stale = null, linked = true;
  const sessions = [{ id: 'existing', title: 'Existing session' }];
  const draw = vm.runInNewContext(`${pageSource}\nSessionsPage.prototype.drawMachines`, {
    renderMachines: (_list, options) => { shown = options.sessions('held-host'); return 1; },
    renderMachineTabs() {},
  }, { filename: 'sessions-page.js' });
  const page = {
    hosts: { staleOf: () => stale, link: () => linked ? { store: { list: () => sessions } } : null, away: () => [] },
    connection: { presence: [] }, $: () => ({}),
  };
  draw.call(page);
  assert.deepEqual(shown, sessions);
  for (const drawn of [false, true]) {
    stale = { reason: 'confirming', grace: true, drawn };
    draw.call(page);
    assert.deepEqual(shown, sessions, 'the last reported names stay throughout reconnect grace');
  }
  stale = { reason: 'confirming' };
  draw.call(page);
  assert.equal(shown.length, 0);
  stale = null;
  linked = false;
  draw.call(page);
  assert.equal(shown.length, 0, 'unheld machines do not invent session names');
});

test('Fleet keeps unchanged controls while redrawing changed offline registry counts', () => {
  const render = vm.runInNewContext(`${source}\nrenderMachines`, {
    h: (tag, props, ...children) => ({
      tag, props, children: children.flat(Infinity).filter((c) => c != null), style: {}, querySelectorAll: () => [],
    }),
    icon: () => null, signInDevicesLines: () => null, ALL: 'all', displayName, ago, loadBars,
  }, { filename: 'views.js' });
  const store = new SessionsStore();
  for (const [id, updatedAt] of [['a', '2026-11-12T20:00:00Z'], ['b', '2026-11-12T20:00:01Z']]) {
    store.upsert({ id, title: id, agent: 'copilot', status: 'idle', updatedAt, activity: {} });
  }
  const list = { querySelectorAll: () => [], replaceChildren(...rows) { this.children = rows; } };
  let cached = '2 sessions \u00b7 stale \u00b7 unverified', note = null;
  const draw = () => render(list, {
    presence: [{ id: 'host', name: 'Test machine', kind: 'host' }], current: 'host',
    known: [{ id: 'offline', name: 'Away', kind: 'host', lastSeen: '2026-11-12T20:00:00Z' }],
    facts: (id) => id === 'offline' ? { sessions: cached } : null,
    updates: { state: () => null, stateOf: (id) => ({ note: id === 'offline' ? note : null }) },
    sessions: () => store.list(), onSelect() {},
  });
  draw();
  assert.ok(elements(list.children[1], 'span').some((el) => el.children.includes(cached)));
  const controls = elements(list.children[0], 'button');
  const before = store.list().map((s) => s.id);
  store.upsert({ ...store.get('a'), updatedAt: '2026-11-12T20:00:02Z', activity: { turnCount: 1 } });
  assert.notDeepEqual(store.list().map((s) => s.id), before, 'real activity must reorder the store');
  draw();
  const after = elements(list.children[0], 'button');
  controls.forEach((button, i) => assert.equal(after[i], button, 'activity alone must not replace a control'));
  cached = '1 session \u00b7 stale \u00b7 unverified'; draw();
  assert.ok(elements(list.children[1], 'span').some((el) => el.children.includes(cached)));
  cached = null; draw();
  assert.ok(!elements(list.children[1], 'span').some((el) => el.children.some((text) => typeof text === 'string' && text.includes('unverified'))));
  note = 'Update could not finish'; draw();
  assert.ok(elements(list.children[1], 'p').some((el) => el.children.includes(note)));
  note = null; draw();
  assert.ok(!elements(list.children[1], 'p').some((el) => el.children.includes('Update could not finish')));
});

for (const pinned of [false, true]) {
  test(`same-turn redraws do not restart the selected ${pinned ? 'pinned' : 'unpinned'} row's read dwell`, async (t) => {
    t.mock.timers.enable({ apis: ['setTimeout'] });
    const order = new SessionOrder({ storage: { getItem: () => null, setItem() {} } });
    const key = orderKey('h', 's');
    let session = { id: 's', title: 'Session', updatedAt: '2026-11-10T00:00:00Z', activity: { responseTurn: 'seen' } };
    let changed;
    const sessions = { list: () => [{ hostId: 'h', session }], onChange: (fn) => { changed = fn; } };
    const view = new SessionListView(new Element(), sessions, { order, awake: () => true, timers: globalThis });
    if (pinned) { order.setPinned(key, true); }
    view.render();
    const card = view.select(key);
    await Promise.resolve();
    const upsert = async (change) => {
      session = { ...session, ...change, activity: { ...session.activity, ...change.activity } };
      changed({ type: 'upsert', hostId: 'h', id: 's' });
      await Promise.resolve();
    };
    await upsert({ activity: { responseTurn: 'new-reply' } });
    t.mock.timers.tick(DWELL_MS / 2);
    await upsert({ updatedAt: '2026-11-10T00:00:01Z', status: 'working', activity: { currentTool: { name: 'test' } } });
    t.mock.timers.tick(DWELL_MS / 2 - 1);
    assert.equal(card.unread, true);
    t.mock.timers.tick(1);
    assert.equal(card.unread, false, 'the original one-second dwell must finish despite the same-turn redraw');
    assert.equal(order.unread(key, 'new-reply'), false);

    await upsert({ activity: { responseTurn: 'unseen-reply' } });
    t.mock.timers.tick(DWELL_MS / 2);
    view.select(null);
    await Promise.resolve();
    t.mock.timers.tick(DWELL_MS);
    assert.equal(order.unread(key, 'unseen-reply'), true, 'leaving the selected session still cancels its dwell');
  });
}

test('the sessions search keeps a session whose id the query names even when its name does not match, and the name still matches as before (owner request 09:33 PT Nov 24)', () => {
  const order = new SessionOrder({ storage: { getItem: () => null, setItem() {} } });
  const id = '0287fdf0-1a2b-4c3d-8e9f-0123456789ab';
  const session = { id, title: 'Zebra planning', repository: 'acme/orchard', updatedAt: '2026-11-10T00:00:00Z' };
  const view = new SessionListView(new Element(), { list: () => [{ hostId: 'h', session }], onChange() {} }, { order, awake: () => true, timers: globalThis, machine: () => ({ name: 'Machine One' }) });
  view.render();
  for (const [query, shown] of [['zebra', true], ['0287fdf0', true], ['0287-FdF0', true], [id, true], [id.replaceAll('-', ''), true], ['ORCHARD', true], ['machine one', true], ['giraffe', false], ['028', false], ['0287fdf1', false], ['', true]]) {
    view.setFilter(query);
    assert.equal(view.matches('h', session), shown, query);
  }
});
