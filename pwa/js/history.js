// Bridge Protocol v1, session history (#292): docs/protocol/v1-history.md. Mirrors
// src/AgentBridge.Protocol/History.cs, and reads a host's pages as protocol.js reads a session:
// by v1-sessions.md's Malformed records, so a field of the wrong type reads as absent, a record
// the spec calls strict is refused rather than defaulted, and an unknown enum value reads as the
// one the spec says (an unknown outcome is never `approved`, an unknown sender never the person).
//
// What comes out keeps the wire's own names, so the shared vectors (docs/protocol/vectors/history.json)
// hold against it as they are, with the fields a view needs but the wire leaves out filled in
// (false, 0, null) rather than absent.
import { Ops, Capabilities, NO_TIME, readQuestion, readSubagentKind, readSubagentOutcome, readTool, readTurnHeader } from './protocol.js';
export { NO_TIME, readPrompt } from './protocol.js';

export const HISTORY = Object.freeze({
  op: Ops.sessionHistory,
  capability: Capabilities.sessionsHistory,
  // A host that offers this says, asked with the newest page, how many replies it recorded (#9100).
  repliesCapability: Capabilities.sessionsHistoryReplies,
  // Turns a page asks for when the client names no limit, and the most it may (H3).
  defaultTurns: 20,
  maxTurns: 50,
  // What the first page of an open asks for (#1622): few enough to draw in one frame, so the pane
  // scrolls at once. At most one older page fills a view that does not yet scroll.
  firstTurns: 5,
  // The newest turns of a session a host serves, and so about what a client keeps (H3, H6).
  kept: 500,
  maxCursorBytes: 256,
});

// History and a local receipt can name the same question. Deduplicate before limiting,
// using the stored question's time when available; equal times keep their source order.
export function closedQuestionIds(turns, local = [], activeId = null) {
  const questions = turns.flatMap((t) => t.parts.filter((p) => p.kind === 'question' && p.question));
  const times = new Map();
  for (const { question, at } of [...questions, ...local]) {
    if (question.id === activeId || times.has(question.id)) { continue; }
    const asked = Date.parse(question.askedAt);
    const event = Date.parse(at);
    times.set(question.id, Number.isFinite(asked) ? asked : Number.isFinite(event) ? event : Date.parse(NO_TIME));
  }
  return new Set([...times].sort((a, b) => a[1] - b[1]).slice(-20).map(([id]) => id));
}

const str = (v) => (typeof v === 'string' ? v : null);
const obj = (v) => (v !== null && typeof v === 'object' && !Array.isArray(v) ? v : null);
const present = (v) => v !== undefined && v !== null;
const tolerant = (known, fallback) => (v) => (known.includes(v) ? v : fallback);

export const PartKinds = Object.freeze(['response', 'reasoning', 'tool', 'delegate', 'question']);
export const readPartKind = tolerant(PartKinds, 'unknown');
export const readDelegateEventKind = tolerant(['started', 'reported'], 'unknown');
// An outcome this app does not know is `unknown`, never `approved`.
export const readOutcome = tolerant(['answered', 'approved', 'denied', 'cancelled', 'unknown'], 'unknown');

// session.history's request, checked as the host checks it (HistoryProtocol.Check), word for word:
// why the host would refuse it, or null.
export function checkHistoryRequest(data) {
  if (typeof data?.id !== 'string' || data.id.trim() === '') { return 'session.history needs a session id'; }
  if (data.limit !== undefined && data.limit !== null && !(Number.isInteger(data.limit) && data.limit >= 1 && data.limit <= HISTORY.maxTurns)) { return `limit must be 1 to ${HISTORY.maxTurns}`; }
  if (data.before !== undefined && data.before !== null) {
    const bytes = typeof data.before === 'string' ? new TextEncoder().encode(data.before).length : 0;
    if (bytes < 1 || bytes > HISTORY.maxCursorBytes) { return `a cursor is 1 to ${HISTORY.maxCursorBytes} bytes`; }
  }
  return null;
}

// One of the main agent's own delegates starting or reporting back, or null when it names no
// delegate as text (strict, identity).
export function readDelegateEvent(raw) {
  const d = obj(raw);
  if (!d || typeof d.agent !== 'string') { return null; }
  return {
    agent: d.agent,
    event: readDelegateEventKind(d.event),
    name: str(d.name),
    kind: present(d.kind) ? readSubagentKind(d.kind) : null,
    outcome: present(d.outcome) ? readSubagentOutcome(d.outcome) : null,
  };
}

// A question as session.question carried it, read-only here. One whose id, kind or message is not
// text is not read at all (Malformed records rule 4: the part is kept, without it).
function readHeldQuestion(raw) {
  const q = obj(raw);
  if (!q || typeof q.id !== 'string' || typeof q.kind !== 'string' || typeof q.message !== 'string') { return null; }
  return readQuestion(q);
}

// One thing in a turn after its prompt, or null when it has no id as text or its outcome is not
// text (strict). A kind this app does not know reads as `unknown`, which a view skips.
export function readPart(raw) {
  const p = obj(raw);
  if (!p || typeof p.id !== 'string' || p.id === '' || (present(p.outcome) && typeof p.outcome !== 'string')) { return null; }
  const kind = readPartKind(p.kind);
  return {
    id: p.id,
    kind,
    at: str(p.at) ?? NO_TIME,
    text: str(p.text),
    truncated: p.truncated === true,
    tool: kind === 'tool' ? readTool(p.tool) : null,
    delegate: kind === 'delegate' ? readDelegateEvent(p.delegate) : null,
    question: kind === 'question' ? readHeldQuestion(p.question) : null,
    outcome: kind === 'question' ? (present(p.outcome) ? readOutcome(p.outcome) : null) : null,
    answer: str(p.answer),
    answeredAt: str(p.answeredAt),
  };
}

// A prompt and everything until the next prompt, or null when it has no id as text or its prompt's
// sender is not text: left out of its page, the turns around it kept (rule 2).
export function readTurn(raw) {
  const t = readTurnHeader(raw);
  if (!t) { return null; }
  const parts = Array.isArray(raw.parts) ? raw.parts.map(readPart).filter(Boolean) : [];
  // A headless session's latest turn, named by its keeper, is held under the id activity names it by (#10386); later
  // pages, which name it as its keeper does, find it by that wire id and time, as a repeated id's turn is found.
  return typeof raw.liveId === 'string' && raw.liveId && raw.liveId !== t.id
    ? { ...t, id: raw.liveId, wireId: t.id, parts } : { ...t, parts };
}

// Whether a turn its keeper names (#10386) has stored the reply activity gives these words under an id of its own: the keeper names the
// reply apart from activity as it does the turn, so the stored reply is that one, not another.
export const keptAs = (turn, text) => !!turn.wireId && turn.parts.some((p) => p.kind === 'response' && p.at && p.text?.trim() === text.trim());

// Where the history a host serves begins: { at } the session's first record, { limited } the host
// serves no more though the session has it. Null when it is not a record.
export function readStart(raw) {
  const s = obj(raw);
  if (!s) { return null; }
  return { at: str(s.at), limited: s.limited === true };
}

function collisionId(turn, used) {
  const base = `${turn.wireId ?? turn.id}~duplicate-${encodeURIComponent(turn.at)}`;
  let id = base;
  for (let n = 1; used.has(id); n++) { id = `${base}~${n}`; }
  used.add(id);
  return id;
}

// A repeated page is an update; different dated turns sharing a wire id are not.
export function alignHistoryTurns(held, page, retain = false, latest = null) {
  // A turn held under its keeper's id before activity named it (#10386) is the one a page now says is activity's: the provisional
  // turn activity added for it goes, its live words kept on the held turn, which the page's turn then finds by wire id and time.
  for (const t of page) {
    const kept = t.wireId ? held.findIndex((h) => !h.provisional && h.id === t.wireId && h.at === t.at) : -1;
    const live = kept >= 0 ? held.findIndex((h) => h.provisional && h.id === t.id) : -1;
    if (live >= 0) {
      held = held.map((h, i) => (i === kept && held[live].live ? { ...h, live: held[live].live } : h)).filter((_, i) => i !== live);
    }
  }
  const out = held.slice();
  const used = new Set([...held, ...page].map((t) => t.id));
  let duplicates = 0;
  const turns = page.map((t) => {
    const wire = t.wireId ?? t.id;
    const match = out.find((h) => h.id === t.id && (h.provisional || h.at === t.at
      || h.parts.some((p) => t.parts.some((q) => p.id === q.id))))
      ?? out.find((h) => !h.provisional && (h.wireId ?? h.id) === wire && h.at === t.at);
    if (match) {
      if (t.wireId && match.id === wire) { out[out.indexOf(match)] = { ...match, id: t.id, wireId: wire }; return t; }
      return match.id === t.id ? t : { ...t, id: match.id, wireId: wire };
    }
    const at = out.findIndex((h) => h.id === t.id);
    if (at < 0) { return t; }
    duplicates++;
    if (Date.parse(t.at) < Date.parse(out[at].at)) {
      return { ...t, wireId: wire, id: collisionId(t, used) };
    }
    const h = out[at];
    out[at] = { ...h, wireId: h.wireId ?? h.id, id: collisionId(h, used) };
    return t;
  });
  // Keep the rekeyed collision's neighbours in order when anchoring a newest-page merge.
  if (retain && out.some((t, i) => t.id !== held[i].id)) {
    let previous = -1;
    for (const h of out) {
      const known = turns.findIndex((t) => t.id === h.id);
      if (known >= 0) { previous = known; continue; }
      const at = h.provisional ? (h.id === latest ? turns.length : previous + 1)
        : turns.findIndex((t) => Date.parse(t.at) > Date.parse(h.at));
      previous = at < 0 ? turns.length : at;
      turns.splice(previous, 0, h);
    }
  }
  if (duplicates) { console.warn(`Duplicate history turn ids: ${duplicates}`); }
  return { held: out, turns };
}

// session.history's result, one of:
//   { turns, before, start, partial }  a page, oldest turn first; before is the cursor for the page
//                                      before it (null when nothing older is served, and start says
//                                      where it begins)
//   { missing: true }                  the session is not one the host lists
//   { stale: true }                    the cursor can't be continued from: ask again without it
//   { unavailable: why }               the host has no history for this session
// or null when it is not a result this app can read: a cursor that is not text, or longer than a
// request may carry, or a start that is not a record refuse the page, as the host's reader would
// (strict, identity), and a page with no list of turns, or one of more than a page holds, is not one.
export function readHistoryResult(raw) {
  const r = obj(raw);
  if (!r) { return null; }
  if (r.missing === true) { return { missing: true }; }
  if (r.stale === true) { return { stale: true }; }
  if (typeof r.unavailable === 'string') { return { unavailable: r.unavailable }; }
  if (present(r.before) && typeof r.before !== 'string') { return null; }
  // A cursor longer than a request may carry would be refused on the next request, every time.
  if (typeof r.before === 'string' && new TextEncoder().encode(r.before).length > HISTORY.maxCursorBytes) { return null; }
  const start = present(r.start) ? readStart(r.start) : null;
  if (present(r.start) && start === null) { return null; }
  // A host sends at most the 50 turns a page may ask for: more is not a page of this protocol.
  if (!Array.isArray(r.turns) || r.turns.length > HISTORY.maxTurns) { return null; }
  const turns = r.turns.map(readTurn).filter(Boolean);
  const used = new Set(turns.map((t) => t.id));
  const seen = new Set();
  let duplicates = 0;
  // Keep the newest occurrence's wire id for live attribution; earlier collisions need DOM keys.
  for (let i = turns.length - 1; i >= 0; i--) {
    const t = turns[i];
    if (!seen.has(t.id)) { seen.add(t.id); continue; }
    turns[i] = { ...t, wireId: t.id, id: collisionId(t, used) };
    duplicates++;
  }
  if (duplicates) { console.warn(`Duplicate history turn ids: ${duplicates}`); }
  return {
    turns,
    before: r.before ? r.before : null,
    start,
    partial: r.partial === true,
    // Read as the host reads them: one of the wrong type is absent, and the page is still a page.
    ...(Number.isSafeInteger(r.replyCount) && r.replyCount >= 0 ? { replyCount: r.replyCount } : {}),
    ...(typeof r.lastReply === 'string' ? { lastReply: r.lastReply } : {}),
    ...(typeof r.lastReplyTurn === 'string' ? { lastReplyTurn: r.lastReplyTurn } : {}),
  };
}
