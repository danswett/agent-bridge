// #10499 (owner, phone): a tool call in the conversation is one collapsed line, its description (else
// its name, never its command) and status; a tap shows the whole call and another hides it, and a
// row's choice survives the turn being drawn again as new messages arrive.
import { test, expect } from '@playwright/test';

const COMMAND = 'gh api graphql -f query=\'query { repository(owner:"o", name:"r") { pullRequests(first: 50) { nodes { number title body author { login } } } } }\'';

async function draw(page, tools) {
  await page.setViewportSize({ width: 390, height: 844 });
  await page.goto('/?demo=1&static=1');
  await page.waitForSelector('html[data-demo-ready]');
  await page.evaluate(async (tools) => {
    const { turnView } = await import('/js/ui/history-view.js');
    const at = '2026-12-28T22:00:00Z';
    const turn = { id: 'tool-turn', at, prompt: null, parts: tools.map((tool, i) => ({ id: `p${i}`, kind: 'tool', at, tool: { startedAt: at, ...tool } })) };
    const host = document.createElement('div');
    host.id = 'tool-host';
    host.style.width = '360px';
    document.body.replaceChildren(host);
    host.append(turnView(turn));
    window.redraw = () => host.replaceChildren(turnView(turn));
  }, tools);
  return page.locator('#tool-host .history-tool');
}

test('a tool call is one line with its description and status, its whole command hidden until tapped', async ({ page }) => {
  const row = (await draw(page, [{ id: 't1', name: 'execute', summary: 'List the open pull requests and their authors for the weekly report', detail: COMMAND, status: 'done' }])).first();
  const toggle = row.getByRole('button', { expanded: false });
  await expect(toggle).toContainText('List the open pull requests');
  await expect(toggle).not.toContainText('gh api');
  await expect(row.locator('.glyph')).toHaveCount(1);
  await expect(row.locator('.history-tool-full')).toBeHidden();
  const label = row.locator('.history-tool-label');
  const { height, line } = await label.evaluate((el) => ({ height: el.getBoundingClientRect().height, line: parseFloat(getComputedStyle(el).lineHeight) }));
  expect(height).toBeLessThanOrEqual(line + 1);
  expect(await label.evaluate((el) => el.scrollWidth > el.clientWidth)).toBe(true);
});

test('tapping a tool call shows its whole command, and tapping again hides it', async ({ page }) => {
  const row = (await draw(page, [{ id: 't1', name: 'execute', summary: 'List open PRs', detail: COMMAND, status: 'done' }])).first();
  const toggle = row.locator('.history-tool-toggle');
  await toggle.click();
  await expect(toggle).toHaveAttribute('aria-expanded', 'true');
  await expect(row.locator('.history-tool-full')).toBeVisible();
  await expect(row.locator('.history-tool-detail')).toHaveText(COMMAND);
  await toggle.click();
  await expect(toggle).toHaveAttribute('aria-expanded', 'false');
  await expect(row.locator('.history-tool-full')).toBeHidden();
});

test('a tool call with no description reads as its tool name, never its command', async ({ page }) => {
  const row = (await draw(page, [{ id: 't1', name: 'execute', detail: COMMAND, status: 'running' }])).first();
  await expect(row.locator('.history-tool-label')).toHaveText('execute');
  await expect(row.locator('.history-tool-toggle')).not.toContainText('gh api');
});

test('an expanded row stays open, and the others shut, when the turn is drawn again', async ({ page }) => {
  const rows = await draw(page, [
    { id: 'keep-open', name: 'execute', summary: 'First', detail: COMMAND, status: 'done' },
    { id: 'keep-shut', name: 'view', summary: 'Second', detail: 'src/a.cs', status: 'failed' },
  ]);
  await rows.nth(0).locator('.history-tool-toggle').click();
  await page.evaluate(() => window.redraw());
  await expect(rows.nth(0).locator('.history-tool-toggle')).toHaveAttribute('aria-expanded', 'true');
  await expect(rows.nth(0).locator('.history-tool-full')).toBeVisible();
  await expect(rows.nth(1).locator('.history-tool-toggle')).toHaveAttribute('aria-expanded', 'false');
  await expect(rows.nth(1).locator('.history-tool-full')).toBeHidden();
});
