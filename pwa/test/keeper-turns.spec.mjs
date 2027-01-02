// #10386: a headless session's history is read from its keeper's transcript, whose turn ids are not
// activity.turn's. The host gives the newest page's last turn, when it is activity's, activity's id
// as liveId: the latest turn is drawn once, as the live exchange, and still once when it is not the
// latest, on a page that names it as its keeper does.
import { test, expect } from '@playwright/test';
import { open, view } from './nav.mjs';

const ID = 'signin-1';
const AT = new Date(Date.now() - 120000).toISOString();

// The host names a keeper turn's replies as activity does when that turn is activity's (Q35, #10719): `replyIds` mirrors that.
const kept = (n, prompt, reply, liveId, replyIds = []) => ({ id: `kept-${n}`, at: AT, kind: 'user', prompt: { text: prompt, from: 'agent' },
  parts: [reply].flat().map((text, i) => ({ id: replyIds[i] ?? `kept-${n}.r${i || ''}`, kind: 'response', at: AT, text })), partsMore: 0,
  truncated: false, unreadable: false, ...(liveId ? { liveId } : {}) });

const serve = (page, turns) => page.evaluate(({ ID, turns }) => { window.agentBridgeDemo.host.historyTurns.set(ID, turns); }, { ID, turns });

const say = (page, activity) => page.evaluate(({ ID, activity }) => {
  const { host } = window.agentBridgeDemo;
  const s = host.sessions.get(ID);
  host.upsert({ ...s, status: 'idle', activity: { ...s.activity, own: undefined, source: undefined, kind: 'user', userMessageFrom: 'agent', ...activity } });
}, { ID, activity });

const inOrder = async (page, ...texts) => {
  const body = await view(page, ID).locator('.stream-scroll').innerText();
  const at = texts.map((t) => body.indexOf(t));
  expect(at, body).not.toContain(-1);
  expect(at, body).toEqual([...at].sort((a, b) => a - b));
  for (const t of texts) { expect(body.split(t).length - 1, `${t} drawn once`).toBe(1); }
};

async function start(page, turns, activity) {
  await page.goto('?demo=1&static=1&signin=1&name=Desktop#/sessions');
  await page.waitForSelector('html[data-demo-ready]');
  await serve(page, turns);
  await say(page, activity);
  await open(page, ID);
}

test('the latest turn its keeper names is drawn once, after its prompt', async ({ page }) => {
  await start(page, [kept(1, 'Prompt A', 'Reply A'), kept(2, 'Prompt B', 'Reply B', 'live-2')],
    { turnCount: 2, turn: 'live-2', responseTurn: 'live-2', userMessage: 'Prompt B', response: 'Reply B' });
  await expect(view(page, ID)).toContainText('Reply B');
  await inOrder(page, 'Prompt A', 'Reply A', 'Prompt B', 'Reply B');
});

const refresh = async (page) => {
  await page.evaluate(async (ID) => { const d = window.agentBridgeDemo; await d.view.history.open(d.host.machine.id, ID); }, ID);
  // Replies are drawn paced: let the last draw land before counting.
  await page.waitForTimeout(1000);
};

test('a reply the host names as activity does is the keeper reply, drawn once', async ({ page }) => {
  const live = { turnCount: 2, turn: 'live-2', responseTurn: 'live-2', responseId: 'ev-2', userMessage: 'Prompt B', response: 'Reply B' };
  await start(page, [kept(1, 'Prompt A', 'Reply A'), kept(2, 'Prompt B', 'Reply B', 'live-2', ['ev-2'])], live);
  await expect(view(page, ID)).toContainText('Reply B');
  await refresh(page);
  await inOrder(page, 'Prompt A', 'Reply A', 'Prompt B', 'Reply B');
  await say(page, { ...live, status: 'idle' });
  await refresh(page);
  await inOrder(page, 'Prompt A', 'Reply A', 'Prompt B', 'Reply B');
});

test('a turn held by its keeper id before activity named it is drawn once when a page says it is activity', async ({ page }) => {
  await start(page, [kept(1, 'Prompt A', 'Reply A'), kept(2, 'Prompt B', 'Reply B')], { turnCount: 1, turn: null, responseTurn: null, userMessage: null, response: null });
  await expect(view(page, ID)).toContainText('Reply B');
  await say(page, { turnCount: 2, turn: 'live-2', responseTurn: 'live-2', responseId: 'ev-2', userMessage: 'Prompt B', response: 'Reply B' });
  await serve(page, [kept(1, 'Prompt A', 'Reply A'), kept(2, 'Prompt B', 'Reply B', 'live-2', ['ev-2'])]);
  await refresh(page);
  await inOrder(page, 'Prompt A', 'Reply A', 'Prompt B', 'Reply B');
});

const drawn = async (page, text) => (await view(page, ID).locator('.stream-scroll').innerText()).split(text).length - 1;

// #10386 (reopened): an inbox delivery the runtime takes as a steer while the turn runs starts activity's next turn. The host's page then
// holds what was said after it in the keeper's steer turn, named as activity's: the reply is drawn once, under the delivery, while the turn
// runs and once it ends.
test('a reply to a steer taken mid-turn is drawn once, under it, while it runs and after', async ({ page }) => {
  const steer = { ...kept(3, 'S59 -> QL: CHIEF CALL', 'Inputs match', 'live-3', ['ev-3']), kind: 'notification' };
  await start(page, [kept(1, 'Prompt A', 'Reply A'), kept(2, 'Prompt B', 'Reply B', 'live-2', ['ev-2'])],
    { status: 'running', turnCount: 2, turn: 'live-2', responseTurn: 'live-2', responseId: 'ev-2', userMessage: 'Prompt B', response: 'Reply B' });
  await expect(view(page, ID)).toContainText('Reply B');
  await refresh(page);
  const live = { status: 'running', turnCount: 3, turn: 'live-3', responseTurn: 'live-3', responseId: 'ev-3', userMessage: 'S59 -> QL: CHIEF CALL', response: 'Inputs match' };
  await serve(page, [kept(1, 'Prompt A', 'Reply A'), kept(2, 'Prompt B', 'Reply B'), { ...steer, running: true }]);
  await say(page, live);
  await expect(view(page, ID)).toContainText('Inputs match');
  await refresh(page);
  await inOrder(page, 'Prompt A', 'Reply A', 'Prompt B', 'Reply B', 'CHIEF CALL', 'Inputs match');
  await serve(page, [kept(1, 'Prompt A', 'Reply A'), kept(2, 'Prompt B', 'Reply B'), steer]);
  await say(page, { ...live, status: 'idle' });
  await refresh(page);
  await inOrder(page, 'Prompt A', 'Reply A', 'Prompt B', 'Reply B', 'CHIEF CALL', 'Inputs match');
  await serve(page, [kept(2, 'Prompt B', 'Reply B'), { ...kept(3, 'S59 -> QL: CHIEF CALL', 'Inputs match'), kind: 'notification' }, kept(4, 'Prompt D', [], 'live-4')]);
  await say(page, { ...live, turnCount: 4, turn: 'live-4', userMessage: 'Prompt D' });
  await expect(view(page, ID)).toContainText('Prompt D');
  await refresh(page);
  await inOrder(page, 'Prompt B', 'Reply B', 'CHIEF CALL', 'Inputs match', 'Prompt D');
});

// Q35 (#10719): replies are told apart by id, not words.
test('a reply of the same words as the one the keeper has is a second reply', async ({ page }) => {
  const live = { turnCount: 2, turn: 'live-2', responseTurn: 'live-2', responseId: 'ev-2', userMessage: 'Prompt B', response: 'Done' };
  await start(page, [kept(1, 'Prompt A', 'Reply A'), kept(2, 'Prompt B', 'Done', 'live-2', ['ev-1'])], live);
  await refresh(page);
  await expect.poll(() => drawn(page, 'Done')).toBe(2);
});

test('a held keeper turn keeps the replies activity gave its turn before a page named it', async ({ page }) => {
  await start(page, [kept(1, 'Prompt A', 'Reply A'), kept(2, 'Prompt B', [])], { turnCount: 1, turn: null, responseTurn: null, userMessage: null, response: null });
  await expect(view(page, ID)).toContainText('Prompt B');
  const live = { status: 'running', turnCount: 1, turn: 'live-2', responseTurn: 'live-2', userMessage: 'Prompt B' };
  await say(page, { ...live, responseId: 'ev-2', response: 'Reply B1' });
  await expect(view(page, ID)).toContainText('Reply B1');
  await say(page, { ...live, responseId: 'ev-3', response: 'Reply B2' });
  await expect(view(page, ID)).toContainText('Reply B2');
  await serve(page, [kept(1, 'Prompt A', 'Reply A'), kept(2, 'Prompt B', [], 'live-2')]);
  await refresh(page);
  await inOrder(page, 'Prompt A', 'Reply A', 'Prompt B', 'Reply B1', 'Reply B2');
});

// The reply a page named as activity does keeps that name on a later page that names it as its keeper does (#10719 review).
test('once the next turn starts, a page naming it as its keeper does still draws it once', async ({ page }) => {
  await start(page, [kept(1, 'Prompt A', 'Reply A'), kept(2, 'Prompt B', 'Reply B', 'live-2', ['ev-2'])],
    { turnCount: 2, turn: 'live-2', responseTurn: 'live-2', responseId: 'ev-2', userMessage: 'Prompt B', response: 'Reply B' });
  await expect(view(page, ID)).toContainText('Reply B');
  await refresh(page);
  await serve(page, [kept(1, 'Prompt A', 'Reply A'), kept(2, 'Prompt B', 'Reply B'), kept(3, 'Prompt C', [], 'live-3')]);
  await say(page, { turnCount: 2, turn: 'live-3', responseTurn: 'live-2', responseId: 'ev-2', userMessage: 'Prompt C', response: 'Reply B' });
  await expect(view(page, ID)).toContainText('Prompt C');
  await refresh(page);
  await inOrder(page, 'Prompt A', 'Reply A', 'Prompt B', 'Reply B', 'Prompt C');
  await serve(page, [kept(1, 'Prompt A', 'Reply A'), kept(2, 'Prompt B', 'Reply B'), kept(3, 'Prompt C', 'Reply C', 'live-3', ['ev-3'])]);
  await say(page, { turnCount: 3, turn: 'live-3', responseTurn: 'live-3', responseId: 'ev-3', userMessage: 'Prompt C', response: 'Reply C' });
  await expect(view(page, ID)).toContainText('Reply C');
  await refresh(page);
  await inOrder(page, 'Prompt A', 'Reply A', 'Prompt B', 'Reply B', 'Prompt C', 'Reply C');
});

// Q35 R2 (#10719): a page cut short keeps the live replies it does not hold yet.
test('a held keeper turn keeps its live replies when a page of it is cut short', async ({ page }) => {
  await start(page, [kept(1, 'Prompt A', 'Reply A'), kept(2, 'Prompt B', [])], { turnCount: 1, turn: null, responseTurn: null, userMessage: null, response: null });
  await expect(view(page, ID)).toContainText('Prompt B');
  const live = { status: 'running', turnCount: 1, turn: 'live-2', responseTurn: 'live-2', userMessage: 'Prompt B' };
  await say(page, { ...live, responseId: 'ev-2', response: 'Reply B1' });
  await say(page, { ...live, responseId: 'ev-3', response: 'Reply B2' });
  await expect(view(page, ID)).toContainText('Reply B2');
  await serve(page, [kept(1, 'Prompt A', 'Reply A'), { ...kept(2, 'Prompt B', [], 'live-2'), truncated: true }]);
  await refresh(page);
  await inOrder(page, 'Prompt A', 'Reply A', 'Prompt B', 'Reply B1', 'Reply B2');
});

// Q35 R2 (#10719): every reply a page named as activity does keeps its name, not only the latest.
test('once the next turn starts, each reply of the last keeps the name activity gave it', async ({ page }) => {
  await start(page, [kept(1, 'Prompt A', 'Reply A'), kept(2, 'Prompt B', ['Reply B1', 'Reply B2'], 'live-2', ['ev-1', 'ev-2'])],
    { turnCount: 2, turn: 'live-2', responseTurn: 'live-2', responseId: 'ev-2', userMessage: 'Prompt B', response: 'Reply B2' });
  await expect(view(page, ID)).toContainText('Reply B2');
  await refresh(page);
  await serve(page, [kept(1, 'Prompt A', 'Reply A'), kept(2, 'Prompt B', ['Reply B1', 'Reply B2']), kept(3, 'Prompt C', [], 'live-3')]);
  await say(page, { turnCount: 2, turn: 'live-3', responseTurn: 'live-2', responseId: 'ev-2', userMessage: 'Prompt C', response: 'Reply B2' });
  await expect(view(page, ID)).toContainText('Prompt C');
  await refresh(page);
  await inOrder(page, 'Prompt A', 'Reply A', 'Prompt B', 'Reply B1', 'Reply B2', 'Prompt C');
  const ids = await page.evaluate((ID) => window.agentBridgeDemo.view.history.get('demo', ID).turns
    .find((t) => t.parts.some((p) => p.text === 'Reply B1')).parts.filter((p) => p.kind === 'response').map((p) => p.id), ID);
  expect(ids).toEqual(['ev-1', 'ev-2']);
});

// A person's message typed while the turn runs is steered in; the runtime's record of it adds a line for the file sent with it. The host
// serves it as the person's prompt, named as activity's turn: it is drawn once, as the person's, never as a notification, and still
// once after the next turn starts.
test("a person's message steered mid-turn is drawn once, as theirs", async ({ page }) => {
  const words = 'What is the state of the update work?';
  const steer = (liveId) => ({ id: 'kept-3', at: AT, kind: 'user', prompt: { text: words }, parts: [], partsMore: 0, truncated: false, unreadable: false, ...(liveId ? { liveId } : {}) });
  await start(page, [kept(1, 'Prompt A', 'Reply A'), kept(2, 'Prompt B', 'Reply B', 'live-2', ['ev-2'])],
    { status: 'running', turnCount: 2, turn: 'live-2', responseTurn: 'live-2', responseId: 'ev-2', userMessage: 'Prompt B', response: 'Reply B' });
  await expect(view(page, ID)).toContainText('Reply B');
  const live = { status: 'running', turnCount: 3, turn: 'live-3', responseTurn: 'live-2', responseId: 'ev-2', userMessageFrom: null,
    userMessage: `${words}\n[Resource link: file:///C:/a/attachments/1-image.png]`, response: 'Reply B' };
  await serve(page, [kept(1, 'Prompt A', 'Reply A'), kept(2, 'Prompt B', 'Reply B'), steer('live-3')]);
  await say(page, live);
  await refresh(page);
  await inOrder(page, 'Prompt B', 'Reply B', words);
  await expect(view(page, ID).locator('.stream-scroll')).not.toContainText('Notification');
  await serve(page, [kept(2, 'Prompt B', 'Reply B'), steer(null), kept(4, 'Prompt D', [], 'live-4')]);
  await say(page, { ...live, turnCount: 4, turn: 'live-4', userMessage: 'Prompt D', userMessageFrom: 'agent' });
  await expect(view(page, ID)).toContainText('Prompt D');
  await refresh(page);
  await inOrder(page, 'Prompt B', 'Reply B', words, 'Prompt D');
  await expect(view(page, ID).locator('.history-bubble', { hasText: words })).toHaveCount(1);
  await expect(view(page, ID).locator('.stream-scroll')).not.toContainText('Notification');
});
