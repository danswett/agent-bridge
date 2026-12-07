import { test } from 'node:test';
import assert from 'node:assert/strict';
import { describeInbox, parseInbox } from '../../js/inbox.js';
import { SessionInbox } from '../../js/ui/inbox-view.js';

// Just enough DOM for the view's h() calls: elements keep their children, text and listeners.
class FakeNode {}
class FakeElement extends FakeNode {
  constructor() { super(); Object.assign(this, { dataset: {}, children: [], on: {}, text: '' }); }
  addEventListener(type, f) { this.on[type] = f; }
  setAttribute() {}
  append(...c) { this.children.push(...c); }
  replaceChildren(...c) { this.children = c; }
  get textContent() { return this.text || this.children.map((c) => c.textContent).join(''); }
  set textContent(v) { this.text = v; this.children = []; }
}
globalThis.Node = FakeNode;
globalThis.document = { createElement: () => new FakeElement(), createTextNode: (s) => Object.assign(new FakeNode(), { textContent: s }) };

const LISTED = 'm7 class=agent sender=a pri=normal state=unread size=1 at=2026-12-06T21:00:00Z\n';
const lost = () => Object.assign(new Error('inbox.person: timed out'), { reason: 'timed out', fromHost: false });
function inbox(replies, confirm = async () => true) {
  const asked = [];
  const view = new SessionInbox({ machineName: 'Test PC', confirm, ask: async (verb) => { asked.push(verb); return replies[verb](view); } });
  view.update({ offered: true });
  return { view, asked, said: () => [view.status.textContent, view.status.dataset.tone] };
}

test('show text gives one row per message with its sender decoded, never a group line or a body', () => {
  const text = 'class=agent sender=SG%20Lead%3Cb%3E unread=1\n'
    + 'm7 class=agent sender=SG%20Lead%3Cb%3E pri=normal state=unread size=42 at=2026-12-06T21:00:00Z\n'
    + 'm8 class=fleet sender=%ZZ pri=urgent state=expired size=9 at=2026-12-06T21:05:00Z\n'
    + '\n[truncated at the pipe cap: narrow with --sender or --through, or use inbox spill]\n';
  const { messages, truncated } = parseInbox(text);
  assert.equal(truncated, true);
  assert.deepEqual(messages.map((m) => [m.seq, m.cls, m.sender, m.state, m.at]), [
    [7, 'agent', 'SG Lead<b>', 'unread', '2026-12-06T21:00:00Z'],
    [8, 'fleet', '%ZZ', 'expired', '2026-12-06T21:05:00Z'],
  ]);
  assert.deepEqual(parseInbox('no messages\n'), { messages: [], truncated: false, known: true });
  assert.equal(parseInbox('something new\n').known, false);
});

test('purge and spill replies say what happened; refusals and unknown text never read as done', () => {
  assert.deepEqual(describeInbox('purge', { text: 'purged=3 skipped=1 seq=m4-m7\n' }), { text: 'Purged 3 messages; 1 skipped.', tone: 'ok' });
  assert.equal(describeInbox('purge', { text: 'purged=0 skipped=0\n' }).text, 'Nothing to purge.');
  assert.deepEqual(describeInbox('spill', { text: 'C:\\spill\\s-1.txt\nunavailable=2 (body gone)\n' }, 'Test PC'),
    { text: 'Spilled to C:\\spill\\s-1.txt on Test PC; 2 bodies were gone.', tone: 'warn' });
  assert.equal(describeInbox('spill', { text: 'no messages\n' }).text, 'Nothing to spill: no unread or expired messages.');
  assert.deepEqual(describeInbox('spill', { refused: 'spill-quota' }),
    { text: 'Not done: the machine already keeps 10 spill files; each goes after 7 days.', tone: 'bad' });
  assert.equal(describeInbox('purge', { refused: 'future-code' }).text, 'Not done: future-code.');
  assert.equal(describeInbox('purge', { text: 'something new' }).tone, 'bad');
  assert.equal(describeInbox('spill', { text: 'something new\n' }).tone, 'bad');
  // A real path may hold '=' (a profile or user folder); it is still a path.
  assert.deepEqual(describeInbox('spill', { text: 'C:\\profiles\\demo=1\\inbox-spill\\s-1.txt\n' }, 'Test PC'),
    { text: 'Spilled to C:\\profiles\\demo=1\\inbox-spill\\s-1.txt on Test PC.', tone: 'ok' });
});

test('a purge with no answer back is not confirmed, never Not done, and the list is read again', async () => {
  const t = inbox({ purge: () => { throw lost(); }, show: () => ({ text: LISTED }) });
  await t.view.act('purge');
  assert.deepEqual(t.asked, ['purge', 'show']);
  assert.deepEqual(t.said(), ['Not confirmed: timed out; messages may have been purged on Test PC. 1 listed on Test PC.', 'warn']);
  const spill = inbox({ spill: () => { throw lost(); } });
  await spill.view.act('spill');
  assert.deepEqual(spill.said(), ['Not confirmed: timed out; a spill file may have been written on Test PC.', 'warn']);
  // The machine's own refusal is a definite Not done, and nothing more is read.
  const refused = inbox({ purge: () => { throw Object.assign(new Error('inbox.person: busy'), { reason: 'busy', fromHost: true }); } });
  await refused.view.act('purge');
  assert.deepEqual([refused.asked, refused.said()], [['purge'], ['Not done: busy.', 'bad']]);
});

test('a purge whose list cannot be read again says so; a cut list names the cap, not a full spill', async () => {
  const t = inbox({ purge: (view) => { view.update({ offered: true, held: { offline: true } }); return { text: 'purged=1 skipped=0\n' }; } });
  await t.view.act('purge');
  assert.deepEqual(t.asked, ['purge']);
  assert.deepEqual(t.said(), ['Purged 1 message; 0 skipped. The list was not read again (Test PC could not be asked now), so it may be out of date.', 'warn']);
  const cut = inbox({ show: () => ({ text: `${LISTED}[truncated at the pipe cap: narrow]\n` }) });
  await cut.view.show();
  assert.deepEqual(cut.said(), ["1 listed on Test PC. The list was cut at the machine's reply cap.", 'ok']);
});

test('one confirmation at a time: the buttons wait while it is open', async () => {
  let answer;
  let asks = 0;
  const t = inbox({ spill: () => ({ text: 'no messages\n' }) }, () => { asks += 1; return new Promise((r) => { answer = r; }); });
  const first = t.view.act('spill');
  assert.equal(t.view.buttons.every((b) => b.disabled), true);
  await t.view.act('purge');
  assert.equal(asks, 1);
  answer(true);
  await first;
  assert.deepEqual([t.asked, t.view.buttons.some((b) => b.disabled)], [['spill'], false]);
});
