import { test } from 'node:test';
import assert from 'node:assert/strict';
import { describeInbox, parseInbox } from '../../js/inbox.js';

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
});
