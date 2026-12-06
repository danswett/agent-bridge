// A session's inbox (#5891): the mailbox of #5863 as #5868's person commands read and act on it
// (MailboxPersonCommands.cs). Sent only to a machine whose hello offers `inbox.person`; show lists
// metadata, never a body, and spill and purge act on the machine, each after a confirmation here.
export const INBOX = Object.freeze({ op: 'inbox.person', capability: 'inbox.person' });

const LINE = /^m(\d+) class=(\S+) sender=(\S*) pri=(\S+) state=(\S+) size=(\d+) at=(\S+)$/;
const decode = (s) => { try { return decodeURIComponent(s); } catch { return s; } };

// show's text: a row per message, its sender (escaped by the machine) decoded to show as text,
// whether the machine cut the list at its reply cap, and whether the text was a listing at all.
export function parseInbox(text) {
  const messages = [];
  let truncated = false;
  for (const line of String(text ?? '').split('\n')) {
    const m = LINE.exec(line);
    if (m) {
      messages.push({ seq: Number(m[1]), cls: m[2], sender: decode(m[3]), pri: m[4], state: m[5], size: Number(m[6]), at: m[7] });
    } else if (line.startsWith('[truncated')) { truncated = true; }
  }
  return { messages, truncated, known: messages.length > 0 || truncated || String(text ?? '').trim() === 'no messages' };
}

const REFUSED = {
  lowDisk: 'the machine is low on disk',
  'spill-quota': 'the machine already keeps 10 spill files; each goes after 7 days',
  'body-unavailable': 'no message body could be read',
  'session-id': 'the machine did not take this session id',
};
const plural = (n, word) => `${n} ${word}${n === 1 ? '' : 's'}`;

// What a reply to spill or purge says, and its tone. Text it does not recognise is never "done".
export function describeInbox(verb, reply, machineName = 'the machine') {
  if (reply?.refused) { return { text: `Not done: ${REFUSED[reply.refused] ?? reply.refused}.`, tone: 'bad' }; }
  const [first = '', ...rest] = String(reply?.text ?? '').trim().split('\n');
  const purged = verb === 'purge' && /^purged=(\d+) skipped=(\d+)/.exec(first);
  if (purged) {
    const [n, skipped] = [Number(purged[1]), Number(purged[2])];
    return n || skipped ? { text: `Purged ${plural(n, 'message')}; ${skipped} skipped.`, tone: 'ok' } : { text: 'Nothing to purge.', tone: 'ok' };
  }
  if (verb === 'spill' && first === 'no messages') { return { text: 'Nothing to spill: no unread or expired messages.', tone: 'ok' }; }
  if (verb === 'spill' && /^(?:[A-Za-z]:\\|\\\\|\/)[^=]+$/.test(first)) {
    const gone = Number(/^unavailable=(\d+)/.exec(rest.join('\n'))?.[1] ?? 0);
    return gone ? { text: `Spilled to ${first} on ${machineName}; ${gone} ${gone === 1 ? 'body was' : 'bodies were'} gone.`, tone: 'warn' }
      : { text: `Spilled to ${first} on ${machineName}.`, tone: 'ok' };
  }
  return { text: 'Not done: the machine gave no recognised answer.', tone: 'bad' };
}
