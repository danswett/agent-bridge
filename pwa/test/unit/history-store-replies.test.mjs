// #1628: every turn the person starts stays its own entry, in order, whether activity said it first,
// it arrived in a page, or the view was scrolled back when it began.
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { DemoHost } from '../../js/demo.js';
import { HostClient } from '../../js/host-client.js';
import { HistoryStore } from '../../js/history-store.js';
import { readSession } from '../../js/protocol.js';
import { currentReply, shownParts } from '../../js/ui/history-view.js';
import { HISTORY, readHistoryResult } from '../../js/history.js';

const ID = 's1';
const turn = (n) => `${ID}-turn-${n}`;
const nums = (snapshot) => snapshot.turns.map((t) => Number(t.id.split('-').at(-1)));
const prompts = (snapshot) => snapshot.turns.map((t) => t.prompt?.text);

test('successive assistant messages keep both replies in order and a third appends without duplicating updates', async (t) => {
  const { store } = await setup(t);
  await store.open('h', ID);
  const say = (responseId, response) => store.live('h', readSession({
    id: ID, agent: 'copilot', activity: { turn: turn(6), responseTurn: turn(6), responseId, response, userMessage: 'Question' },
  }));
  const replies = () => shownParts(store.get('h', ID).turns.at(-1)).filter((p) => p.kind === 'response').map((p) => p.text);
  say('answer', 'Original answer.');
  say('pulse', 'Scheduled pulse.');
  assert.deepEqual(replies(), ['Original answer.', 'Scheduled pulse.']);
  say('pulse', 'Scheduled pulse, complete.');
  say('completion', 'Background task completed.');
  say('completion', 'Background task completed.');
  assert.deepEqual(replies(), ['Original answer.', 'Scheduled pulse, complete.', 'Background task completed.']);
  const current = readSession({ id: ID, activity: { turn: turn(6), responseTurn: turn(6), responseId: 'completion', response: 'Background task completed.' } });
  assert.equal(currentReply(store.get('h', ID), current), 'Original answer.\n\nScheduled pulse, complete.\n\nBackground task completed.');
});

// #3649: a reply with no id may update only an id-less last part; if the last reply part has an id, it starts a new part. The live card
// (currentReply) and the history parts must agree.
const saySession = (responseId, response) => readSession({
  id: ID, agent: 'claude', activity: { turn: turn(6), responseTurn: turn(6), ...(responseId ? { responseId } : {}), response, userMessage: 'Question' },
});
const replyTexts = (store) => shownParts(store.get('h', ID).turns.at(-1)).filter((p) => p.kind === 'response').map((p) => p.text);

test('an id-less reply after an identified one is a new part, never a rewrite of it, and the live card agrees', async (t) => {
  const { store } = await setup(t);
  await store.open('h', ID);
  store.live('h', saySession('answer', 'First reply.'));
  const second = saySession(null, 'Second reply.');
  store.live('h', second);
  assert.deepEqual(replyTexts(store), ['First reply.', 'Second reply.']);
  assert.equal(currentReply(store.get('h', ID), second), 'First reply.\n\nSecond reply.');
});

test('id-less streaming updates stay in one part', async (t) => {
  const { store } = await setup(t);
  await store.open('h', ID);
  store.live('h', saySession(null, 'Par'));
  const last = saySession(null, 'Partial answer');
  store.live('h', last);
  assert.deepEqual(replyTexts(store), ['Partial answer']);
  assert.equal(currentReply(store.get('h', ID), last), 'Partial answer');
});

// #4245 (#2667, #3649): the host sends no id for a reply it cannot identify, so two such replies in a row were one live slot and the second rewrote the
// first. responseRef is the host saying, not the text, whether a reply is a new one; used only when present, so an older host behaves as before.
const sayRef = (responseId, response, responseRef) => readSession({
  id: ID, agent: 'claude', activity: { turn: turn(6), responseTurn: turn(6), ...(responseId ? { responseId } : {}), ...(responseRef ? { responseRef } : {}), response, userMessage: 'Question' },
});

test('with a response ref two id-less replies are two parts, and the second still grows in place', async (t) => {
  const { store } = await setup(t);
  await store.open('h', ID);
  store.live('h', sayRef(null, 'First reply.', 'r1'));
  store.live('h', sayRef(null, 'Second reply, after the tools.', 'r2'));
  assert.deepEqual(replyTexts(store), ['First reply.', 'Second reply, after the tools.']);
  store.live('h', sayRef(null, 'Second reply, after the tools. And a little more.', 'r2'));
  assert.deepEqual(replyTexts(store), ['First reply.', 'Second reply, after the tools. And a little more.']);
  assert.equal(new Set(shownParts(store.get('h', ID).turns.at(-1)).filter((p) => p.kind === 'response').map((p) => p.id)).size, 2);
});

// #4333 review P1: the same words with a different ref are two replies on both clients (the Windows client used to restate a live part by its words).
test('two id-less replies with the same words and different refs are two parts, and the same ref is one', async (t) => {
  const { store } = await setup(t);
  await store.open('h', ID);
  store.live('h', sayRef(null, 'Done.', 'r1'));
  store.live('h', sayRef(null, 'Done.', 'r2'));
  assert.deepEqual(replyTexts(store), ['Done.', 'Done.']);
  store.live('h', sayRef(null, 'Done.', 'r2'));
  assert.deepEqual(replyTexts(store), ['Done.', 'Done.']);
});
test('without a response ref an id-less reply is the legacy single slot, as before', async (t) => {
  const { store } = await setup(t);
  await store.open('h', ID);
  store.live('h', sayRef(null, 'Partial'));
  store.live('h', sayRef(null, 'Complete answer'));
  assert.deepEqual(replyTexts(store), ['Complete answer']);
});

test('a response ref changes nothing for a reply that has an id', async (t) => {
  const { store } = await setup(t);
  await store.open('h', ID);
  store.live('h', sayRef('a', 'one', 'r1'));
  store.live('h', sayRef('a', 'one two', 'r2'));
  assert.deepEqual(replyTexts(store), ['one two']);
  store.live('h', sayRef('b', 'Another', 'r2'));
  assert.deepEqual(replyTexts(store), ['one two', 'Another']);
});

test('a live part seen without a ref is updated by the first reply that has one, and then a new ref is a new part', async (t) => {
  const { store } = await setup(t);
  await store.open('h', ID);
  store.live('h', sayRef(null, 'First reply, as an older host said it.'));
  store.live('h', sayRef(null, 'First reply, as an older host said it. More.', 'r1'));
  assert.deepEqual(replyTexts(store), ['First reply, as an older host said it. More.']);
  store.live('h', sayRef(null, 'A different reply.', 'r2'));
  assert.deepEqual(replyTexts(store), ['First reply, as an older host said it. More.', 'A different reply.']);
});
test('the same id updates one part', async (t) => {
  const { store } = await setup(t);
  await store.open('h', ID);
  store.live('h', saySession('a', 'one'));
  store.live('h', saySession('a', 'one two'));
  assert.deepEqual(replyTexts(store), ['one two']);
});

test('an id-less reply then an identified one keeps both, and a later id-less reply is a third part', async (t) => {
  const { store } = await setup(t);
  await store.open('h', ID);
  store.live('h', saySession(null, 'First reply.'));
  store.live('h', saySession('b', 'Second reply.'));
  assert.deepEqual(replyTexts(store), ['First reply.', 'Second reply.']);
  store.live('h', saySession(null, 'Third reply.'));
  assert.deepEqual(replyTexts(store), ['First reply.', 'Second reply.', 'Third reply.']);
});

test('an id-less restatement of the last stored reply is that reply, not a new part', async (t) => {
  const { store } = await setup(t);
  await store.open('h', ID);
  store.live('h', saySession('a', 'Same words.'));
  store.live('h', saySession(null, 'Same words.'));
  assert.deepEqual(replyTexts(store), ['Same words.']);
});
test('a stored part that follows an id-less live reply stays deferred in the live card', async () => {
  let page = [];
  const store = new HistoryStore({ current: () => ({ client: {
    capabilities: [HISTORY.capability],
    history: async () => readHistoryResult({ turns: page }),
  } }) });
  await store.open('h', ID);
  const live = saySession(null, 'Live words.');
  store.live('h', live);
  page = [{ id: turn(6), at: '2026-11-21T22:00:00Z', parts: [{ id: 'replacement', kind: 'response', text: 'Stored replacement must remain deferred' }] }];
  await store.open('h', ID);
  assert.equal(currentReply(store.get('h', ID), live), 'Live words.');
});
test('a stored page adopts ref-only replies without losing the live cutoff or duplicating replayed updates', async () => {
  let page = [];
  const store = new HistoryStore({ current: () => ({ client: {
    capabilities: [HISTORY.capability],
    history: async () => readHistoryResult({ turns: page }),
  } }) });
  await store.open('h', ID);
  store.live('h', sayRef(null, 'Same reply.', 'r1'));
  const live = sayRef(null, 'Same reply.', 'r2');
  store.live('h', live);
  page = [{ id: turn(6), at: '2026-11-21T22:00:00Z', parts: [['a', 'Same reply.'], ['b', 'Same reply.'], ['c', 'Deferred reply.']].map(([id, text]) => ({
    id, kind: 'response', text, at: '2026-11-21T22:00:01Z',
  })) }];
  await store.open('h', ID);
  assert.deepEqual(replyTexts(store), ['Same reply.', 'Same reply.', 'Deferred reply.']);
  assert.equal(currentReply(store.get('h', ID), live), 'Same reply.\n\nSame reply.');
  await store.open('h', ID);
  store.live('h', live);
  const grown = sayRef(null, 'Same reply. More.', 'r2');
  store.live('h', grown);
  assert.equal(currentReply(store.get('h', ID), grown), 'Same reply.\n\nSame reply. More.');
  for (const ref of ['r3', 'r4']) { store.live('h', sayRef(null, 'Deferred reply.', ref)); }
  assert.deepEqual(replyTexts(store), ['Same reply.', 'Same reply. More.', 'Deferred reply.', 'Deferred reply.']);
});
test('an old hosts missing reply identity keeps the legacy single streaming slot', async (t) => {
  const { store } = await setup(t);
  await store.open('h', ID);
  let session;
  for (const response of ['Partial', 'Complete answer']) {
    session = readSession({ id: ID, activity: { turn: turn(6), responseTurn: turn(6), response } });
    store.live('h', session);
  }
  const snapshot = store.get('h', ID);
  assert.equal(currentReply(snapshot, session), 'Complete answer');
  assert.deepEqual(shownParts(snapshot.turns.at(-1)).map((p) => p.text), ['Complete answer']);
});

async function refPages() {
  let page = [];
  let pending = null;
  const store = new HistoryStore({ current: () => ({ client: {
    capabilities: [HISTORY.capability],
    history: async () => { await pending; return readHistoryResult({ turns: page }); },
  } }) });
  await store.open('h', ID);
  return { store, page: (replies) => {
    page = [{ id: turn(6), at: '2026-11-21T22:00:00Z', parts: replies.map(([id, text]) => ({
      id, kind: 'response', text, at: '2026-11-21T22:00:01Z',
    })) }];
  }, delay: () => {
    let release;
    pending = new Promise((resolve) => { release = resolve; });
    return release;
  } };
}

for (const known of [false, true]) {
test(`page adoption aligns repeated text with retained replies: predecessor known ${known}`, async () => {
  const { store, page } = await refPages();
  if (known) { page([['a', 'Done.']]); await store.open('h', ID); }
  store.live('h', sayRef(null, 'First', 'r1'));
  const live = sayRef(null, 'Done.', 'r2');
  store.live('h', live);
  page([['a', 'Done.'], ['b', 'First'], ['c', 'Done.'], ['d', 'Deferred']]);
  await store.open('h', ID);
  assert.equal(currentReply(store.get('h', ID), live), 'Done.\n\nFirst\n\nDone.');
  assert.deepEqual(store.get('h', ID).turns.at(-1).parts.map((p) => p.ref), [undefined, 'r1', 'r2', undefined]);
});
}

test('a distinct equal-text reply received during a page request survives adoption', async () => {
  const { store, page, delay } = await refPages();
  store.live('h', sayRef(null, 'First', 'r1'));
  store.live('h', sayRef(null, 'Second', 'r2'));
  page([['a', 'First'], ['b', 'Second']]);
  const release = delay();
  const loading = store.open('h', ID);
  await new Promise(setImmediate);
  const live = sayRef(null, 'Second', 'r3');
  store.live('h', live);
  release();
  await loading;
  assert.deepEqual(replyTexts(store), ['First', 'Second', 'Second']);
  assert.equal(currentReply(store.get('h', ID), live), 'First\n\nSecond\n\nSecond');
});

test('adopting a prefix page keeps the first reply before a later live reply', async () => {
  const { store, page, delay } = await refPages();
  store.live('h', sayRef(null, 'First', 'r1'));
  page([['a', 'First']]);
  const release = delay();
  const loading = store.open('h', ID);
  await new Promise(setImmediate);
  const live = sayRef(null, 'Second', 'r2');
  store.live('h', live);
  release();
  await loading;
  assert.deepEqual(replyTexts(store), ['First', 'Second']);
  assert.equal(currentReply(store.get('h', ID), live), 'First\n\nSecond');
});

for (const adopted of [false, true]) {
  test(`a delayed page preserves a same-ref streaming update: already adopted ${adopted}`, async () => {
    const { store, page, delay } = await refPages();
    store.live('h', sayRef(null, 'First', 'r1'));
    store.live('h', sayRef(null, 'Second', 'r2'));
    page([['a', 'First'], ['b', 'Second']]);
    if (adopted) { await store.open('h', ID); }
    const release = delay();
    const loading = store.open('h', ID);
    await new Promise(setImmediate);
    const live = sayRef(null, 'Second grows', 'r2');
    store.live('h', live);
    release();
    await loading;
    assert.deepEqual(replyTexts(store), ['First', 'Second grows']);
    assert.equal(currentReply(store.get('h', ID), live), 'First\n\nSecond grows');
  });
}

test('a truncated same-ref snapshot cannot replace a complete adopted reply', async () => {
  const { store, page } = await refPages();
  const live = sayRef(null, 'Complete', 'r1');
  store.live('h', live);
  page([['a', 'Complete']]);
  await store.open('h', ID);
  store.live('h', { ...live, activity: { ...live.activity, response: 'Cut', responseTruncated: true } });
  assert.deepEqual(replyTexts(store), ['Complete']);
  assert.equal(currentReply(store.get('h', ID), live), 'Complete');
});

test('a textless page part cannot adopt a reply first observed during the request', async () => {
  const { store, page, delay } = await refPages();
  page([['empty', null]]);
  const release = delay();
  const loading = store.open('h', ID);
  await new Promise(setImmediate);
  store.live('h', sayRef(null, 'First', 'r1'));
  release();
  await loading;
  page([['a', 'First']]);
  await store.open('h', ID);
  assert.deepEqual(replyTexts(store), ['First']);
  assert.equal(store.get('h', ID).turns.at(-1).parts.find((p) => p.id === 'empty')?.ref, undefined);
});

test('finished history parts replace live slots by identity without duplicating equal replies', async () => {
  let page = [];
  const store = new HistoryStore({ current: () => ({ client: {
    capabilities: [HISTORY.capability],
    history: async () => readHistoryResult({ turns: page }),
  } }) });
  await store.open('h', ID);
  const session = (responseId) => readSession({ id: ID, activity: { turn: 'owner', responseTurn: 'owner', responseId, response: 'Same answer' } });
  store.live('h', session('first'));
  store.live('h', session('second'));
  page = [{ id: 'owner', at: '2026-11-21T22:00:00Z', parts: ['first', 'second'].map((id) => ({
    id, kind: 'response', text: 'Same answer', at: '2026-11-21T22:00:01Z',
  })) }];
  await store.open('h', ID);
  store.live('h', session('second'));
  const snapshot = store.get('h', ID);
  assert.deepEqual(snapshot.turns[0].parts.map((p) => p.id), ['first', 'second']);
  assert.equal(currentReply(snapshot, session('second')), 'Same answer\n\nSame answer');
  assert.ok(snapshot.turns[0].parts.every((p) => p.at === '2026-11-21T22:00:01Z'));
  const stale = session('second');
  store.live('h', { ...stale, activity: { ...stale.activity, response: 'Stale partial', responseTruncated: true } });
  assert.equal(currentReply(store.get('h', ID), stale), 'Same answer\n\nSame answer');
  page = [{ ...page[0], parts: [page[0].parts[0]] }];
  await store.open('h', ID);
  assert.equal(currentReply(store.get('h', ID), session('second')), 'Same answer\n\nSame answer');
});

test('Codex live revisions after history replace the same part without accepting stale snapshots', async () => {
  let page = [];
  let pending = null;
  const store = new HistoryStore({ current: () => ({ client: { capabilities: [HISTORY.capability],
    history: async () => { await pending; return readHistoryResult({ turns: page }); },
  } }) });
  await store.open('h', ID);
  const session = (response, seconds, responseTruncated = false) => readSession({ id: ID, agent: 'codex',
    updatedAt: `2026-11-22T11:00:0${seconds}Z`, activity: { turn: 'owner', responseTurn: 'owner',
      responseId: 'answer', response, responseTruncated } });
  store.live('h', session('Partial answer', 0));
  page = [{ id: 'owner', at: '2026-11-22T11:00:00Z',
    parts: [{ id: 'answer', kind: 'response', text: 'Partial answer', at: '2026-11-22T11:00:00Z' }] }];
  await store.open('h', ID);
  store.live('h', session('Complete answer', 2));
  assert.equal(currentReply(store.get('h', ID), session('Complete answer', 2)), 'Complete answer');
  store.live('h', session('Partial answer', 1));
  assert.equal(currentReply(store.get('h', ID), session('Partial answer', 1)), 'Complete answer');
  store.live('h', session('Cut', 3, true));
  assert.equal(currentReply(store.get('h', ID), session('Cut', 3, true)), 'Complete answer');
  assert.deepEqual(store.get('h', ID).turns[0].parts.map((p) => p.id), ['answer']);
  let release;
  pending = new Promise((resolve) => { release = resolve; });
  const loading = store.open('h', ID);
  await new Promise(setImmediate);
  store.live('h', session('Complete revised answer', 4));
  release();
  await loading;
  assert.equal(currentReply(store.get('h', ID), session('Complete revised answer', 4)), 'Complete revised answer');
});

for (const [reviseSecond, budget] of [[false, false], [true, false], [false, true], [true, true]]) {
  test(`Codex delayed pages preserve each revised item: second revised ${reviseSecond}, budget ${budget}`, async () => {
    let pending = null;
    const page = { id: 'owner', at: '2026-11-22T11:00:00Z', parts: ['first', 'second'].map((id) => ({
      id, kind: 'response', at: '2026-11-22T11:00:00Z', text: id === 'first' ? 'First old' : 'Second old',
    })) };
    const store = new HistoryStore({ current: () => ({ client: { capabilities: [HISTORY.capability],
      history: async () => { await pending; return readHistoryResult({ turns: [
        budget && pending ? { ...page, parts: [page.parts[1]], truncated: true, partsMore: 1 } : page,
      ] }); },
    } }) });
    await store.open('h', ID);
    const say = (responseId, response, seconds) => store.live('h', readSession({ id: ID, agent: 'codex',
      updatedAt: `2026-11-22T11:00:0${seconds}Z`, activity: { turn: 'owner', responseTurn: 'owner', responseId, response } }));
    say('first', 'First old', 0);
    say('second', 'Second old', 1);
    let release;
    pending = new Promise((resolve) => { release = resolve; });
    const loading = store.open('h', ID);
    await new Promise(setImmediate);
    say('first', 'First new', 2);
    say('second', reviseSecond ? 'Second new' : 'Second old', 3);
    release();
    await loading;
    assert.deepEqual(store.get('h', ID).turns[0].parts.map((p) => p.text), ['First new', reviseSecond ? 'Second new' : 'Second old']);
    assert.deepEqual(store.get('h', ID).turns[0].parts.map((p) => p.id), ['first', 'second']);
  });
}

for (const stale of [false, true]) {
  test(`a rejected Codex reply still updates reasoning and tools: stale ${stale}`, async (t) => {
    const { store } = await setup(t);
    await store.open('h', ID);
    const session = readSession({ id: ID, agent: 'codex', updatedAt: '2026-11-22T11:00:02Z',
      activity: { turn: turn(6), responseTurn: turn(6), responseId: 'answer', response: 'Full answer', reasoning: 'Before' } });
    store.live('h', session);
    store.live('h', { ...session, updatedAt: stale ? '2026-11-22T11:00:01Z' : '2026-11-22T11:00:03Z',
      activity: { ...session.activity, response: 'Cut', responseTruncated: !stale,
        reasoning: 'After', currentTool: { id: 'tool', name: 'shell', status: 'running' } } });
    const held = store.get('h', ID).turns.at(-1);
    assert.equal(held.parts[0].text, 'Full answer');
    assert.equal(held.live.reasoning, 'After');
    assert.equal(held.live.currentTool.name, 'shell');
  });
}

test('an accepted truncated Codex revision survives an older full page', async () => {
  let release;
  let pending = null;
  let page = [];
  const store = new HistoryStore({ current: () => ({ client: { capabilities: [HISTORY.capability],
    history: async () => { await pending; return readHistoryResult({ turns: page }); },
  } }) });
  await store.open('h', ID);
  const say = (response, seconds) => store.live('h', readSession({ id: ID, agent: 'codex',
    updatedAt: `2026-11-22T11:00:0${seconds}Z`, activity: { turn: 'owner', responseTurn: 'owner',
      responseId: 'answer', response, responseTruncated: true } }));
  say('Partial old', 1);
  page = [{ id: 'owner', at: '2026-11-22T11:00:00Z',
    parts: [{ id: 'answer', kind: 'response', text: 'Older full answer', at: '2026-11-22T11:00:00Z' }] }];
  pending = new Promise((resolve) => { release = resolve; });
  const loading = store.open('h', ID);
  await new Promise(setImmediate);
  say('Partial new', 2);
  release();
  await loading;
  assert.equal(store.get('h', ID).turns[0].parts[0].text, 'Partial new');
  assert.equal(store.get('h', ID).turns[0].parts[0].truncated, true);
});

for (const cut of [{ truncated: true }, { partsMore: 1 }]) {
  test(`a late budgeted page cannot hide the current identified streaming reply: ${JSON.stringify(cut)}`, async () => {
    const page = { id: 'owner', at: '2026-11-21T22:00:00Z', ...cut,
      parts: [{ id: 'answer', kind: 'response', text: 'Original answer', at: '2026-11-21T22:00:01Z' }] };
    let release;
    let pending = null;
    const store = new HistoryStore({ current: () => ({ client: { capabilities: [HISTORY.capability],
      history: async () => { await pending; return readHistoryResult({ turns: [page] }); },
    } }) });
    await store.open('h', ID);
    pending = new Promise((resolve) => { release = resolve; });
    const fetch = store.open('h', ID);
    await new Promise(setImmediate);
    const session = readSession({ id: ID, activity: { turn: 'owner', responseTurn: 'owner', responseId: 'pulse', response: 'Scheduled pulse' } });
    store.live('h', session);
    release();
    await fetch;
    assert.equal(currentReply(store.get('h', ID), session), 'Original answer\n\nScheduled pulse');
    store.live('h', readSession({ id: ID, activity: { turn: 'next', userMessage: 'Next question' } }));
    assert.deepEqual(shownParts(store.get('h', ID).turns[0]).filter((p) => p.kind === 'response').map((p) => p.text),
      ['Original answer', 'Scheduled pulse']);
  });
}

async function setup(t, { count = 5, ...options } = {}) {
  const host = new DemoHost({ sessions: [{ id: ID, agent: 'copilot', status: 'idle', updatedAt: new Date().toISOString(), activity: { turnCount: count } }] }, { answerDelayMs: 0, history: true });
  const client = new HostClient(host.connect(), { timeoutMs: 2000 });
  t.after(() => client.close());
  await client.hello();
  const store = new HistoryStore({ current: () => ({ client }), ...options });
  return { host, store };
}

const said = (n, text, responseTurn = n - 1) => readSession({
  id: ID, agent: 'copilot', status: 'working', updatedAt: new Date().toISOString(),
  activity: { turn: turn(n), responseTurn: turn(responseTurn), userMessage: text },
});

// What the host serves once it has read the turns, each with the words activity said.
const served = (host, base, upTo, words) => {
  host.historyTurns.set(ID, [...base, ...Object.entries(words).map(([n, text]) => ({ id: turn(n), at: new Date().toISOString(), prompt: { text, truncated: false, from: 'person' }, parts: [], partsMore: 0, truncated: false, unreadable: false }))]);
  host.sessions.get(ID).activity.turnCount = upTo;
};

test('five turns said by activity in ten seconds are five entries in order, and the page that follows keeps them', async (t) => {
  const { host, store } = await setup(t, { count: 5 });
  const base = (await store.open('h', ID)).turns;
  const words = {};
  for (let n = 6; n <= 10; n++) {
    words[n] = `ok ${n}`;
    store.live('h', said(n, `ok ${n}`));
  }
  assert.deepEqual(nums(store.get('h', ID)), [1, 2, 3, 4, 5, 6, 7, 8, 9, 10]);
  assert.deepEqual(prompts(store.get('h', ID)).slice(5), ['ok 6', 'ok 7', 'ok 8', 'ok 9', 'ok 10']);
  const all = (await store.open('h', ID)).turns;
  assert.equal(new Set(all.map((x) => x.id)).size, all.length);
  served(host, base, 10, words);
  const after = await store.open('h', ID);
  assert.deepEqual(nums(after), [1, 2, 3, 4, 5, 6, 7, 8, 9, 10]);
  assert.deepEqual(prompts(after).slice(5), ['ok 6', 'ok 7', 'ok 8', 'ok 9', 'ok 10']);
});

test('turns activity said while a page was behind stay, in order, when the page arrives without them', async (t) => {
  const { store } = await setup(t, { count: 5 });
  await store.open('h', ID);
  for (let n = 6; n <= 8; n++) { store.live('h', said(n, `ok ${n}`)); }
  // The host still serves only the five it had read when it answered.
  const after = await store.open('h', ID);
  assert.deepEqual(nums(after), [1, 2, 3, 4, 5, 6, 7, 8]);
});

test('a reply that arrives while the view is scrolled back is there when the view returns to the latest', async (t) => {
  const { host, store } = await setup(t, { count: 60, keep: 20 });
  await store.open('h', ID);
  await store.loadEarlier('h', ID);
  await store.loadEarlier('h', ID);
  assert.equal(store.get('h', ID).turns.some((x) => x.id === turn(60)), false);
  store.live('h', said(61, 'while scrolled back'));
  served(host, [], 61, { 61: 'while scrolled back' });
  const back = await store.open('h', ID);
  assert.equal(back.turns.at(-1).id, turn(61));
  assert.equal(back.turns.at(-1).prompt.text, 'while scrolled back');
});

test('a turn activity skipped over is filled in by the next page, in its place', async (t) => {
  const { host, store } = await setup(t, { count: 5 });
  const base = (await store.open('h', ID)).turns;
  store.live('h', said(8, 'ok 8'));
  served(host, base, 8, { 6: 'ok 6', 7: 'ok 7', 8: 'ok 8' });
  const after = await store.open('h', ID);
  assert.deepEqual(nums(after), [1, 2, 3, 4, 5, 6, 7, 8]);
  assert.deepEqual(prompts(after).slice(5), ['ok 6', 'ok 7', 'ok 8']);
});

// The owner's PWA, 21:16 PT 9 Nov: A is streaming, B and C arrive within a second, then A's final text.
test('late text of turn A stays under A, in order, while B and C arrive; B and C hold none of it', async (t) => {
  const { store } = await setup(t, { count: 5 });
  await store.open('h', ID);
  const say = (n, replyTo, response, userMessage) => readSession({
    id: ID, agent: 'copilot', status: 'working', updatedAt: new Date().toISOString(),
    activity: { turn: turn(n), responseTurn: turn(replyTo), userMessage, response },
  });
  store.live('h', say(6, 6, 'Messages are conf', 'did my message arrive?'));
  store.live('h', say(7, 6, 'Messages are confirmed once', 'and this one'));
  store.live('h', say(8, 6, 'Messages are confirmed once the host reads them.', 'and this'));
  const held = store.get('h', ID).turns.slice(-3);
  assert.deepEqual(held.map((x) => x.id), [turn(6), turn(7), turn(8)]);
  assert.equal(held[0].live.response, 'Messages are confirmed once the host reads them.');
  assert.equal(held[1].live.response ?? null, null);
  assert.equal(held[2].live.response ?? null, null);
});
