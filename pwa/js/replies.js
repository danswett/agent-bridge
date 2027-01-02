// Replying to a session (session.reply): what the phone may send, checked before it goes.
// docs/protocol/v1-sessions.md, "session.reply".
//
// checkReply mirrors src/AgentBridge.Protocol/Replies.cs (Replies.Check), case for case and
// with the same wording, so the app never sends a reply the host would refuse for its shape.
// Its last check is the app's own: a request over the message limit would never arrive.
import { INVISIBLE, utf8Bytes, wellFormed } from './answers.js';
import { AttachmentLimits, describeSize, prepareAttachment } from './attachments.js';

const UUID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;

export const ReplyLimits = Object.freeze({
  // The reply's text, in UTF-8 bytes.
  text: 16 * 1024,
  // The whole request as sent must fit one protocol message (48 KiB), which only text full
  // of control characters (6 bytes of JSON each) could fail to.
  message: 48 * 1024,
});

// A draft's UTF-8 bytes, or null when its length alone shows it under `from` bytes: no UTF-16
// unit takes more than three (a lone surrogate goes as U+FFFD). So a keystroke encodes the
// whole draft only once it could be near the limit (#2736).
export function draftBytes(text, from) {
  return text.length * 3 < from ? null : utf8Bytes(text);
}

// Null when the reply can be sent; otherwise why not, worded as the host words it. `data`
// is the session.reply request data ({ id, request, text, attachments? }).
export function checkReply(data) {
  if (data.mode != null && data.mode !== 'queue' && data.mode !== 'steer') { return 'mode must be queue or steer'; }
  const attachments = Array.isArray(data.attachments) ? data.attachments : [];
  if (attachments.length > AttachmentLimits.perReply) { return `a reply carries at most ${AttachmentLimits.perReply} attachments`; }
  if (attachments.some((a) => !UUID.test(a?.id ?? ''))) { return 'each attachment must be the UUID of one sent with attachment.start'; }
  if (new Set(attachments.map((a) => a.id.toLowerCase())).size !== attachments.length) { return 'the same attachment is in the reply twice'; }
  const text = typeof data.text === 'string' ? data.text : '';
  // Control characters are typed as spaces and the rest of INVISIBLE (answers.js) shows as
  // nothing, so text of nothing else is empty too. With attachments the words are optional.
  if ([...text].every((c) => INVISIBLE.test(c)) && attachments.length === 0) { return 'the reply is empty'; }
  if (utf8Bytes(text) > ReplyLimits.text) { return `the reply is longer than ${ReplyLimits.text / 1024} KiB`; }
  // A leading / or ! would run on the machine as a command, not reach the agent, however much
  // that shows as nothing comes first (#448).
  const first = [...text].find((c) => !INVISIBLE.test(c));
  if (first === '/') { return 'a reply cannot start with /, which the agent would run as a command; type commands at the machine'; }
  if (first === '!') { return 'a reply cannot start with !, which the agent would run as a shell command; type commands at the machine'; }
  if (utf8Bytes(JSON.stringify({ id: 1, op: 'session.reply', data })) > ReplyLimits.message) { return 'the reply is too large to send'; }
  return null;
}

// Owner u69: no reply is too long. Text over ReplyLimits.text, to a session that takes files, goes
// whole as reply.md with a short note naming it as the reply's text; the session reads it as any
// attachment. The C# LongReply (ReplyViewModel.cs), word for word.
export const LongReply = Object.freeze({ name: 'reply.md', type: 'text/markdown' });
export const longReplyNote = (bytes) => `My reply is ${describeSize(bytes)}, too long to send as text, so it is attached whole as ${LongReply.name}. Read it in full.`;

// What goes for the box's text: { text, file: null } within the limit, else the note and the
// text as a prepared reply.md (prepareAttachment). Throws why it cannot go: `files` already
// attached, largeMax as for prepareAttachment.
export async function longReply(text, { files = 0, uuid, largeMax = 0 } = {}) {
  const bytes = new TextEncoder().encode(text);
  if (bytes.length <= ReplyLimits.text) { return { text, file: null }; }
  if (files >= AttachmentLimits.perReply) { throw new Error(`This reply is over ${ReplyLimits.text / 1024} KiB, so it goes as a file, and a reply carries at most ${AttachmentLimits.perReply} attachments. Remove one first.`); }
  const limit = Math.max(Math.min(largeMax, AttachmentLimits.blobBytes), AttachmentLimits.bytes);
  if (bytes.length > limit) { throw new Error(`This reply is ${describeSize(bytes.length)}, over the ${describeSize(limit)} limit for an attachment.`); }
  const file = await prepareAttachment({ name: LongReply.name, type: LongReply.type, size: bytes.length, arrayBuffer: async () => bytes.buffer }, { ...(uuid ? { uuid } : {}), largeMax });
  return { text: longReplyNote(bytes.length), file };
}

// The session.reply request data. Text is sent well-formed: a lone surrogate, which the C#
// host cannot read, becomes U+FFFD. Attachments are named by id only; their bytes went first.
export const replyRequest = ({ sessionId, request, text, attachments = [], mode }) => ({
  id: sessionId, request, text: wellFormed(text),
  ...(attachments.length ? { attachments: attachments.map((a) => ({ id: a.id })) } : {}),
  ...(mode ? { mode } : {}),
});

// What the host will type: every control character and line or paragraph separator is a
// space, so a reply always arrives as one line (InjectableText.Collapse in C#).
export const typedForm = (text) => text.replace(/[\p{Cc}\u2028\u2029]/gu, ' ');

// The note under the box once a reply is accepted (#6850), or '' for none. A steer mode wins; a
// result stage "queued" without one is the agent's own queue; a host with no mode can't queue, so
// it steers, never silently. A reply left in the inbox gets none: its status says where it went.
export const urgentNote = (result, urgent) => {
  if (result?.outcome !== 'delivered') { return ''; }
  const steered = (result?.mode ?? (result?.stage === 'queued' ? 'queue' : 'steer')) === 'steer';
  const agentQueued = !steered && result?.stage === 'queued';
  return agentQueued ? 'Queued for after the current turn' : !steered ? '' : urgent ? 'Sent as urgent' : "Sent as urgent: this machine can't queue it";
};

// The mark on the sent message's own row (#6850): how the host took it, by the same rule.
export const sentMark = (result) => (result?.mode ?? (result?.stage === 'queued' ? 'queue' : 'steer')) === 'steer' ? 'Urgent' : 'Normal';