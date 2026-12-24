// A session's Details rows, checked against the table both clients share (docs/design/session-details.json,
// ui.md §6.2, #1087): the same rows, in the same order, in the same words. The Windows app's
// tests/AgentBridge.App.Tests/DetailsTableTests.cs reads the same file.
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { readSession } from '../../js/protocol.js';
import { awayWords, detailRows, startedText } from '../../js/details-rows.js';

const here = (p) => path.join(path.dirname(fileURLToPath(import.meta.url)), p);
const table = JSON.parse(readFileSync(here('../../../docs/design/session-details.json'), 'utf8'));
const now = Date.parse(table.now);
const order = table.rows.map((r) => r.row);

test('Recovery removes error details, and unknown types and malformed activity times are safe', () => {
  const base = { id: 'error', agent: 'copilot', status: 'idle', activity: {} };
  for (const extra of [{}, { attention: null }, { attention: { kind: 'signInNeeded', errorType: 'authorization', lastEventAt: table.now } }]) {
    assert.ok(!detailRows(readSession({ ...base, ...extra }), { now }).some((r) => ['Error type', 'Message', 'Last activity'].includes(r.term)));
  }
  const unknown = readSession({ ...base, attention: { kind: 'error', errorType: 'unknown-private-value', lastEventAt: 'invalid' } });
  assert.equal(unknown.attention.errorType, 'other');
  assert.equal(detailRows(unknown, { now }).find((r) => r.term === 'Error type')?.text, 'Other');
  assert.ok(!detailRows(unknown, { now }).some((r) => r.term === 'Last activity'));
  const error = readSession(table.scenarios.find((s) => s.session.attention?.kind === 'error').session);
  assert.ok(!detailRows(error, { now, away: true }).some((r) => r.term === 'Last activity'));
});

test('A stuck mailbox row says each reason, and a hold it cannot count or date shows no row', () => {
  const stuck = (mailboxStuck) => detailRows(readSession({ id: 'held', agent: 'copilot', status: 'idle', activity: {}, mailboxStuck }), { now })
    .find((r) => r.term === 'Mail stuck')?.text;
  for (const [reason, words] of [['reader-unproven', ' (inbox not read)'], ['probe-unfit', ' (inbox prompt doesn\'t fit)'], ['mailbox-unfiled', ' (mail could not be filed)'], ['future-reason', '']]) {
    const text = stuck({ reason, held: 2, since: table.now });
    assert.ok(text?.startsWith('2 held since ') && text.endsWith(words), `${reason}: ${text}`);
    if (!words) { assert.ok(!text.includes('('), text); }
  }
  for (const bad of [{ held: 1, since: 'not-a-time' }, { held: 1.5, since: table.now }, { held: 0, since: table.now }, { held: '2', since: table.now }, { held: 1 }, { since: table.now }]) {
    assert.equal(stuck({ reason: 'reader-unproven', ...bad }), undefined, JSON.stringify(bad));
  }
});

for (const scenario of table.scenarios) {
  test(`Details shows the table's rows for a session with ${scenario.name}, in its order and words`, () => {
    const s = readSession(scenario.session);
    // The words the card gives a machine that is away, as the card makes them.
    const away = scenario.away ? { status: awayWords({ reason: 'offline', since: scenario.away.since }, now).join(' \u00b7 '), away: true } : {};
    const rows = detailRows(s, { machine: scenario.machine, now, ...away });
    assert.deepEqual(rows.map((r) => r.term), scenario.rows.map((r) => r.row));
    scenario.rows.forEach((want, i) => {
      const got = rows[i];
      if (want.value !== undefined) { assert.equal(got.text, want.value, want.row); } else { assert.match(got.text, new RegExp(want.match, 'u'), `${want.row}: ${got.text}`); }
      assert.equal(got.mono, table.rows.find((r) => r.row === want.row).mono === true, `${want.row} in the mono face`);
    });
  });

  test(`The table's own rows for ${scenario.name} keep the table's order`, () => {
    const at = scenario.rows.map((r) => order.indexOf(r.row));
    assert.ok(at.every((n, i) => n >= 0 && (i === 0 || n > at[i - 1])), at.join(','));
  });
}

test('Started gains its date once local midnight has passed, with no new start', () => {
  const started = new Date(2026, 10, 6, 23, 30).toISOString();
  const before = startedText(started, new Date(2026, 10, 6, 23, 50).getTime());
  const after = startedText(started, new Date(2026, 10, 7, 0, 10).getTime());
  assert.notEqual(after, before);
  assert.ok(after.includes(before), `${after} holds ${before}`);
});

test('Effort and Context read from the snapshot, a size gains "tokens", and a bare number or an oversized id is left out', () => {
  const base = { id: 's1', agent: 'claude', status: 'idle', updatedAt: '2026-11-06T12:00:00Z' };
  const rows = (extra) => detailRows(readSession({ ...base, ...extra }), { now }).map((r) => [r.term, r.text]);
  assert.deepEqual(rows({ effort: 'high', context: '1M' }).slice(2, 4), [['Effort', 'high'], ['Context', '1M tokens']]);
  assert.deepEqual(rows({ context: 'long_context' }).filter(([t]) => t === 'Context'), [['Context', 'long_context']]);
  assert.deepEqual(rows({ context: '1000000', effort: 'x'.repeat(65) }).filter(([t]) => t === 'Context' || t === 'Effort'), []);
  assert.deepEqual(rows({ effort: '', context: 5 }).filter(([t]) => t === 'Context' || t === 'Effort'), []);
});
