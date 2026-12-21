// An approval's Input (P9a, ui.md §6.4 "An approval's Input"), in demo mode: drawn under the message,
// named with inputShown on Approve to a host that asks for it (the protocol's vector), drawn again and
// named afresh when it changes, never named on Deny or to an older host, and a refusal shown on the row.
import { test, expect } from '@playwright/test';
import { open, view } from './nav.mjs';

const COPILOT = '02d9e5d5-6b35-49bd-b083-39572fbff648';
const PUSH = 'git push --force origin main';
const PUSH_SHOWN = 'd20c97f7d0825f2f93cb4052cd7e62799a2f731d5cecc35b5e6e21910362d940';
const CAFE_SHOWN = 'd965088457130f3543b16c2c4b5558399499ba6a1577ae4ca5d30afd0919d567';

const approval = (input, id = 'qi1') => ({
  id, kind: 'approval', message: 'Allow **shell**?',
  fields: [{ name: 'decision', type: 'choice', required: true, options: [{ value: 'approve', label: 'Approve once' }, { value: 'deny', label: 'Deny' }] }],
  input,
});
const log = (page) => page.evaluate(() => window.agentBridgeDemo.host.answerLog);
const later = () => new Date(Date.now() + 1000).toISOString();

async function openDemo(page, query = '') {
  await page.goto(`?demo=1&static=1&answerDelay=300${query}`);
  await page.waitForSelector('html[data-demo-ready]');
}

async function ask(page, question) {
  await page.evaluate(({ id, question, t }) => {
    const d = window.agentBridgeDemo;
    d.upsert({ ...d.host.get(id), status: 'waiting', statusSince: t, updatedAt: t, question: { ...question, askedAt: t } });
  }, { id: COPILOT, question, t: later() });
  const q = view(page, COPILOT).locator('.question:not(.resolved)');
  await expect(q).toHaveAttribute('data-question', question.id);
  return q;
}

test.use({ viewport: { width: 390, height: 664 }, hasTouch: true });

test('an approval\'s Input is drawn under its message, and Approve names it with the protocol\'s digest', async ({ page }) => {
  await openDemo(page);
  const q = await ask(page, approval(PUSH));
  await open(page, COPILOT);
  await expect(q.locator('.question-input-label')).toHaveText('It runs:');
  await expect(q.locator('.question-input')).toContainText(PUSH);
  await q.getByRole('button', { name: 'Approve once' }).tap();
  await expect.poll(async () => (await log(page)).length).toBe(1);
  const [sent] = await log(page);
  expect(sent.fields.decision).toBe('approve');
  expect(sent.inputShown).toBe(PUSH_SHOWN);
  await expect(view(page, COPILOT).locator('.question:not(.resolved)')).toHaveCount(0);
});

test('an Input that changes under the same question is drawn again, and Approve names what is drawn now', async ({ page }) => {
  await openDemo(page);
  let q = await ask(page, approval('rm -rf ./cafe'));
  await open(page, COPILOT);
  await expect(q.locator('.question-input')).toContainText('rm -rf ./cafe');
  q = await ask(page, approval('rm -rf ./caf\u00e9'));
  await expect(q.locator('.question-input')).toContainText('rm -rf ./caf\u00e9');
  await q.getByRole('button', { name: 'Approve once' }).tap();
  await expect.poll(async () => (await log(page)).length).toBe(1);
  expect((await log(page))[0].inputShown).toBe(CAFE_SHOWN);
});

test('Deny names no Input, and goes', async ({ page }) => {
  await openDemo(page);
  const q = await ask(page, approval(PUSH));
  await open(page, COPILOT);
  await q.getByRole('button', { name: 'Deny' }).tap();
  await expect.poll(async () => (await log(page)).length).toBe(1);
  const [sent] = await log(page);
  expect(sent.fields.decision).toBe('deny');
  expect('inputShown' in sent).toBe(false);
  await expect(view(page, COPILOT).locator('.question:not(.resolved)')).toHaveCount(0);
});

test('to a host from before sessions.approveInput, Approve goes as before, with no inputShown', async ({ page }) => {
  await openDemo(page, '&input=0');
  const q = await ask(page, approval(PUSH));
  await open(page, COPILOT);
  await expect(q.locator('.question-input')).toContainText(PUSH);
  await q.getByRole('button', { name: 'Approve once' }).tap();
  await expect.poll(async () => (await log(page)).length).toBe(1);
  expect('inputShown' in (await log(page))[0]).toBe(false);
  await expect(view(page, COPILOT).locator('.question:not(.resolved)')).toHaveCount(0);
});

test('an Input changed at the machine after Approve went is refused, and the row says so', async ({ page }) => {
  await openDemo(page);
  const q = await ask(page, approval(PUSH));
  await open(page, COPILOT);
  await page.evaluate(() => window.agentBridgeDemo.host.holdBefore('typing'));
  await q.getByRole('button', { name: 'Approve once' }).tap();
  await expect.poll(async () => (await log(page)).length).toBe(1);
  // The host's copy changes without a list update, as it would between the panel's draw and the answer's check.
  await page.evaluate((id) => { const s = window.agentBridgeDemo.host.sessions.get(id); s.question = { ...s.question, input: 'git push --force origin release' }; }, COPILOT);
  await page.evaluate(() => window.agentBridgeDemo.host.releaseBefore('typing'));
  await expect(q.locator('.answer-status')).toContainText('reads differently now from what was shown');
});

test('an Input changed at the machine while the host hashed what Approve named is refused, and nothing is typed', async ({ page }) => {
  await openDemo(page);
  const q = await ask(page, approval(PUSH));
  await open(page, COPILOT);
  await expect(q.locator('.question-input')).toContainText(PUSH);
  // The next digest (the host's, of the Input it holds) waits until released.
  await page.evaluate(() => {
    const real = crypto.subtle.digest.bind(crypto.subtle);
    crypto.subtle.digest = (...a) => { crypto.subtle.digest = real; return new Promise((r) => { window.__releaseDigest = () => r(real(...a)); }); };
  });
  await q.getByRole('button', { name: 'Approve once' }).tap();
  await expect.poll(() => page.evaluate(() => typeof window.__releaseDigest)).toBe('function');
  await page.evaluate((id) => { const s = window.agentBridgeDemo.host.sessions.get(id); s.question = { ...s.question, input: 'git push --force origin release' }; }, COPILOT);
  await page.evaluate(() => window.__releaseDigest());
  await expect(q.locator('.answer-status')).toContainText('reads differently now from what was shown');
  expect(await page.evaluate(() => window.agentBridgeDemo.host.typed)).toEqual([]);
});

test('an Input this device cannot digest is said on Approve, and nothing goes', async ({ page }) => {
  await openDemo(page);
  await page.evaluate(() => { crypto.subtle.digest = () => Promise.reject(new Error('no digest')); });
  const q = await ask(page, approval(PUSH));
  await open(page, COPILOT);
  await q.getByRole('button', { name: 'Approve once' }).tap();
  await expect(q.locator('.answer-error')).toContainText("can't check what Approve lets run");
  expect(await log(page)).toHaveLength(0);
});
