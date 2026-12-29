// Bridge Protocol v1, sessions slice: docs/protocol/v1-sessions.md. Mirrors
// src/AgentBridge.Protocol/Sessions.cs, including its tolerant reading of enums.
//
// Everything a host sends is read through here before anything shows it, so the views
// can rely on types: a newer host may add fields and enum values, and a broken or hostile
// one may send a number where a string belongs. Unknown fields are dropped; unknown enum
// values read as the C# reader's [UnknownAs] value.

import { readAttention, readMachineSignIn } from './auth-state.js';
import { marksExact } from './escaped.js';
import { fieldAnswerReason, resultAnswerReason, INVISIBLE } from './answers.js';

export const PROTOCOL_VERSION = 1;

export const Ops = Object.freeze({
  hello: 'hello',
  sessionsList: 'sessions.list',
  sessionGet: 'session.get',
  sessionsSubscribe: 'sessions.subscribe',
  sessionsFocus: 'sessions.focus',
  sessionAnswer: 'session.answer',
  sessionReply: 'session.reply',
  sessionStop: 'session.stop',
  sessionTitle: 'session.title',
  sessionHistory: 'session.history',
  pushSubscribe: 'push.subscribe',
  pushUnsubscribe: 'push.unsubscribe',
  pushList: 'push.list',
  attachmentStart: 'attachment.start',
  attachmentChunk: 'attachment.chunk',
  attachmentDiscard: 'attachment.discard',
});

export const Events = Object.freeze({
  sessionUpsert: 'session.upsert',
  sessionPatch: 'session.patch',
  sessionRemove: 'session.remove',
  sessionsSynced: 'sessions.synced',
  discoveryChanged: 'discovery.changed',
  helloChanged: 'hello.changed',
});

export const Capabilities = Object.freeze({ helloChanged: 'hello.changed', sessionsRead: 'sessions.read', sessionsPatch: 'sessions.patch', sessionsHandles: 'sessions.handles', sessionsAnswer: 'sessions.answer', sessionsReply: 'sessions.reply', sessionsAttach: 'sessions.attach', sessionsAttachBlob: 'sessions.attach.blob', sessionsStop: 'sessions.stop', sessionsApprove: 'sessions.approve', sessionsProgress: 'sessions.progress', sessionsFocus: 'sessions.focus', sessionsHistory: 'sessions.history', sessionsHistoryReplies: 'sessions.history.replies', push: 'push' });

export const Outcomes = Object.freeze(['delivered', 'unconfirmed', 'stale', 'busy', 'refused']);

const tolerant = (known, fallback) => (v) => (known.includes(v) ? v : fallback);
export const readAgent = tolerant(['copilot', 'claude', 'codex'], 'unknown');
// ending: the host is ending the session (session.stop).
export const readStatus = tolerant(['working', 'waiting', 'idle', 'ending', 'errored'], 'idle');
export const readToolStatus = tolerant(['running', 'done', 'failed'], 'done');
export const readQuestionKind = tolerant(['form', 'approval'], 'form');
export const readFieldType = tolerant(['choice', 'multi', 'boolean', 'text', 'number'], 'text');
// Who drives the session's turn. Absent, and anything unknown, is the person: a wrong purple
// edge is worse than none.
export const readDriver = tolerant(['person', 'agent'], 'person');
// Who sent activity.userMessage (#489). Preserve absence for the unverified legacy hint;
// the views otherwise default it to person. Unknown text is still a sender the host says isn't the
// person, so it is never drawn as theirs. A value that isn't text at all is refused with the whole
// activity (readActivity): strict under v1-sessions.md, as the host's reader has it.
export const readUserMessageFrom = (v) => (v === undefined || v === null ? null : tolerant(['person', 'schedule', 'agent', 'other', 'notification'], 'other')(v));
export const readTurnKind = tolerant(['user', 'notification', 'scheduled', 'unknown'], 'unknown');
// An outcome from a newer host is unconfirmed: never delivered, and never a reason to
// answer again.
export const readOutcome = tolerant(Outcomes, 'unconfirmed');
// A sub-agent (Subagent in the spec): its kind, status and how its latest run went.
export const readSubagentKind = tolerant(['background', 'task'], 'task');
export const readSubagentStatus = tolerant(['working', 'idle', 'waiting', 'ended'], 'idle');
export const readSubagentOutcome = tolerant(['done', 'failed'], 'done');

export const StopOutcomes = Object.freeze(['ended', 'confirm', 'stale', 'busy', 'refused', 'failed']);
// A stop outcome from a newer host is failed: never ended, and never confirm, which would
// invite a press that confirms nothing.
export const readStopOutcome = tolerant(StopOutcomes, 'failed');

// Absent and null mean the same thing, so anything of the wrong type is treated as absent.
const str = (v) => (typeof v === 'string' ? v : null);
const optionId = (v) => (typeof v === 'string' && v.length > 0 && v.length <= 64 ? v : null);
const displayTitle = (v) => (typeof v === 'string' && v.length > 0 && v.length <= 120
  && [...v].some((c) => !INVISIBLE.test(c)) && [...v].every((c) => c === ' ' || !INVISIBLE.test(c)) ? v : null);
const num = (v) => (typeof v === 'number' && Number.isFinite(v) ? v : null);
const obj = (v) => (v !== null && typeof v === 'object' && !Array.isArray(v) ? v : null);

export const NO_TIME = '0001-01-01T00:00:00.000Z';

export function displayName(s) { return s.displayTitle || s.title || 'Untitled session'; }

export function readTitleResult(raw) {
  const r = obj(raw);
  if (!r || !str(r.id) || (r.displayTitle !== null && !displayTitle(r.displayTitle))) { return null; }
  return { id: r.id, displayTitle: r.displayTitle };
}

// What a conversation shows of a prompt (owner P1, Dec 12): its words, without the delivery headers the host types before each
// message, as DeliveryEnvelope.ForDisplay does on Windows, case for case. Only a header the host could have written, its time
// included, is dropped, and a header carried defused inside the words ("(ab:from=") too; one later in the text starts a new
// paragraph, as a batch's messages are. Display only: nothing here attributes or verifies.
// .NET's whitespace (char.IsWhiteSpace), not JavaScript's \s: U+0085 is one, U+FEFF is not, as ForDisplay reads them.
const NET_SPACE = '\t\n\v\f\r \u0085\u00a0\u1680\u2000-\u200a\u2028\u2029\u202f\u205f\u3000';
const NET_TRIM = new RegExp(`^[${NET_SPACE}]+|[${NET_SPACE}]+$`, 'g');
const DELIVERY_HEADER = new RegExp(String.raw`[${NET_SPACE}]*[[(]ab:from=(?:system|(?:owner|agent):[A-Za-z0-9%._~-]+(?: \([A-Za-z0-9 ._-]{1,48}\))?)\|id=[A-Za-z0-9_.-]+\|seq=[uq][1-9][0-9]*\|at=[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2}[+-][0-9]{2}:[0-9]{2}\|pri=(?:urgent|normal|fyi)\|n=[0-9]+\] ?`, 'g');
export function forDisplay(text) {
  if (typeof text !== 'string' || !text.includes('ab:from=')) { return text; }
  let shown = '';
  let position = 0;
  for (const m of text.matchAll(DELIVERY_HEADER)) {
    shown += text.slice(position, m.index);
    if (shown.length > 0 && !shown.endsWith('\n\n')) { shown += '\n\n'; }
    position = m.index + m[0].length;
  }
  return position === 0 ? text : (shown + text.slice(position)).replace(NET_TRIM, '');
}

export function readPrompt(raw) {
  const p = obj(raw);
  if (!p || (p.from !== undefined && p.from !== null && typeof p.from !== 'string')) { return null; }
  return { text: forDisplay(str(p.text) ?? ''), truncated: p.truncated === true, from: readUserMessageFrom(p.from), label: str(p.label) };
}

// Shared by history pages and activity.notice without a protocol/history module cycle.
export function readTurnHeader(raw) {
  const t = obj(raw);
  if (!t || !str(t.id)) { return null; }
  const prompt = t.prompt === undefined || t.prompt === null ? null : readPrompt(t.prompt);
  if (t.prompt !== undefined && t.prompt !== null && !prompt) { return null; }
  return { id: t.id, at: str(t.at) ?? NO_TIME, prompt,
    ...(t.kind === undefined || t.kind === null ? {} : { kind: readTurnKind(t.kind) }),
    partsMore: Number.isSafeInteger(t.partsMore) && t.partsMore > 0 ? t.partsMore : 0,
    truncated: t.truncated === true, unreadable: t.unreadable === true };
}

function readNotice(raw) {
  const t = readTurnHeader(raw);
  if (!t) { return null; }
  const kind = t.kind ?? 'unknown';
  const from = kind === 'notification' ? 'notification' : kind === 'scheduled' ? 'schedule' : 'other';
  const prompt = t.prompt && (t.prompt.from == null || t.prompt.from === 'person') ? { ...t.prompt, from } : t.prompt;
  // The live contract carries only response parts; it cannot introduce tools or approvals.
  const parts = (Array.isArray(raw.parts) ? raw.parts : []).filter((p) => obj(p) && str(p.id)
    && p.kind === 'response' && (p.outcome === undefined || p.outcome === null || typeof p.outcome === 'string'))
    .map((p) => ({ id: p.id, kind: 'response', at: str(p.at) ?? NO_TIME, text: str(p.text), truncated: p.truncated === true }));
  return { ...t, kind, prompt, parts };
}

export function readTool(raw) {
  const t = obj(raw);
  if (!t) { return null; }
  return {
    id: str(t.id) ?? '',
    name: str(t.name) ?? 'tool',
    summary: str(t.summary),
    status: readToolStatus(t.status),
    startedAt: str(t.startedAt),
    endedAt: str(t.endedAt),
  };
}

function readOption(raw) {
  const o = obj(raw);
  if (!o) { return null; }
  // Values are strings in every agent seen so far; a number is shown as written.
  const value = typeof o.value === 'number' ? String(o.value) : str(o.value);
  if (value === null) { return null; }
  return { value, label: str(o.label) ?? value };
}

function readField(raw) {
  const f = obj(raw);
  if (!f || str(f.name) === null) { return null; }
  return {
    name: f.name,
    title: str(f.title),
    description: str(f.description),
    type: readFieldType(f.type),
    options: Array.isArray(f.options) ? f.options.map(readOption).filter(Boolean) : [],
    allowOther: f.allowOther === true,
    // Other the agent offers and the machine cannot send yet, by a reason this app knows: shown
    // disabled, with why (#908). An unknown reason, or one beside allowOther, reads as none.
    otherUnavailable: f.allowOther === true ? null : fieldAnswerReason(f.otherUnavailable),
    // Any JSON value. Views format it as text and never interpret it as markup.
    default: f.default === undefined ? null : f.default,
    required: f.required === true,
    // The schema's constraints (#766), as sent: checked by the host, not yet by this app.
    constraints: obj(f.constraints),
  };
}

// Question.input's limit (Limits.QuestionInput): UTF-8 bytes. One over it is read as truncated.
export const INPUT_LIMIT = 8 * 1024;

export function readQuestion(raw) {
  const q = obj(raw);
  if (!q) { return null; }
  // A non-string Input drops the question (v1-sessions Question.input, strict); one over the limit is
  // dropped and the question read as truncated, which offers no Approve.
  if (q.input !== undefined && q.input !== null && typeof q.input !== 'string') { return null; }
  const over = typeof q.input === 'string' && new TextEncoder().encode(q.input).length > INPUT_LIMIT;
  return {
    id: str(q.id) ?? '',
    kind: readQuestionKind(q.kind),
    message: str(q.message) ?? '',
    fields: Array.isArray(q.fields) ? q.fields.map(readField).filter(Boolean) : [],
    askedAt: str(q.askedAt),
    truncated: q.truncated === true || over,
    answerAtMachine: q.answerAtMachine === true,
    answerAtMachineReason: str(q.answerAtMachineReason),
    // The sub-agent that asked, when it is not the session's own question.
    agent: str(q.agent),
    // What the host escaped in an approval (#803): null when it escaped nothing. Marks that do not
    // each cover exactly one escape in this message are not read as the host's (marksExact).
    escaped: exactMarks(readEscaped(q.escaped), str(q.message) ?? ''),
    // An approval's Input (P6a): what Approve lets run, exactly as sent; null when the host sent none.
    input: over ? null : str(q.input),
    // How many permission prompts wait, this one first, when more than one does (#690).
    waiting: Number.isInteger(q.waiting) && q.waiting > 1 ? q.waiting : null,
  };
}

const HELD = Object.freeze({ shown: null, marks: [], approve: 'machine' });
const exactMarks = (e, message) => (e && e.shown && !marksExact(message, e.marks) ? { ...HELD, marks: [] } : e);

// An approval's escaped text: { shown, marks: [[start, length], ...], approve: 'confirm' | 'machine' | 'tooMany' }.
// One that cannot be read is held at the machine for Approve, never read as nothing escaped, which
// would offer the one-tap Approve it replaces; Deny goes as for any approval.
export function readEscaped(raw) {
  if (raw === undefined || raw === null) { return null; }
  const e = obj(raw);
  const marks = Array.isArray(e?.marks) ? e.marks : null;
  const whole = (n) => Number.isInteger(n) && n >= 0;
  const readable = e && typeof e.shown === 'string' && /^[0-9a-f]{64}$/.test(e.shown) && marks
    && marks.every((m) => Array.isArray(m) && m.length === 2 && whole(m[0]) && whole(m[1]) && m[1] > 0)
    && (e.approve === 'confirm' || e.approve === 'machine' || e.approve === 'tooMany');
  if (!readable) { return { shown: null, marks: [], approve: 'machine' }; }
  return { shown: e.shown, marks: marks.map(([start, length]) => [start, length]), approve: e.approve };
}

// One sub-agent the session started: who it is, where it sits, whether it runs, and its latest
// line. response, reasoning and history come only from session.get { id, agent }; a list's
// entry reads them as absent.
export function readSubagent(raw) {
  const a = obj(raw);
  if (!a || !str(a.id)) { return null; }
  const status = readSubagentStatus(a.status);
  return {
    id: a.id,
    parent: str(a.parent),
    kind: readSubagentKind(a.kind),
    name: str(a.name),
    task: str(a.task),
    model: str(a.model),
    status,
    outcome: status === 'idle' || status === 'ended' ? (a.outcome === undefined || a.outcome === null ? null : readSubagentOutcome(a.outcome)) : null,
    startedAt: str(a.startedAt),
    endedAt: status === 'idle' || status === 'ended' ? str(a.endedAt) : null,
    line: str(a.line),
    currentTool: status === 'working' || status === 'waiting' ? readTool(a.currentTool) : null,
    shells: Number.isSafeInteger(a.shells) && a.shells > 0 ? a.shells : 0,
    response: str(a.response),
    responseTruncated: a.responseTruncated === true,
    reasoning: str(a.reasoning),
    history: Array.isArray(a.history) ? a.history.map(readTool).filter(Boolean) : null,
  };
}

// activity.source: which sub-agent wrote the top-level response and reasoning, each on its
// own, by id. A field left out is the main agent's; null when both are.
export function readSource(raw) {
  const s = obj(raw);
  if (!s) { return null; }
  const response = str(s.response) || null;
  const reasoning = str(s.reasoning) || null;
  return response || reasoning ? { response, reasoning } : null;
}

// activity.own: the main agent's own text for a field whose top-level text is not it. null
// when it says nothing.
export function readOwn(raw) {
  const o = obj(raw);
  if (!o) { return null; }
  const own = { response: str(o.response), responseTruncated: o.responseTruncated === true, reasoning: str(o.reasoning), at: str(o.at) };
  return own.response !== null || own.responseTruncated || own.reasoning !== null ? own : null;
}

// Work still running after the session's own turn: { agents, shells }, or null when there
// is none. A count that is not a whole number above zero reads as none, and both at none
// is the same as the field being absent, so a client never shows "waiting for 0".
export function readBackground(raw) {
  const b = obj(raw);
  if (!b) { return null; }
  const count = (v) => (Number.isSafeInteger(v) && v > 0 ? v : 0);
  const agents = count(b.agents);
  const shells = count(b.shells);
  return agents || shells ? { agents, shells } : null;
}

// A Session's activity as the views use it, or null when the host's reader would refuse it: a
// userMessageFrom that isn't text (v1-sessions.md, strict fields). Read as absent, a prompt a
// schedule or an agent sent would be drawn as the person's own words; the session keeps an empty
// activity instead (rule 4), so no prompt is shown at all.
export function readActivity(raw) {
  const a = obj(raw) ?? {};
  if (a.userMessageFrom !== undefined && a.userMessageFrom !== null && typeof a.userMessageFrom !== 'string') { return null; }
  return {
    response: str(a.response),
    responseTruncated: a.responseTruncated === true,
    reasoning: str(a.reasoning),
    currentTool: readTool(a.currentTool),
    history: Array.isArray(a.history) ? a.history.map(readTool).filter(Boolean) : null,
    userMessage: forDisplay(str(a.userMessage)),
    // Who sent it (person, schedule, agent or other), and a short label of the host's, such as
    // a schedule's number: an agent's text, shown only through prompt-origin.js (#489).
    userMessageFrom: readUserMessageFrom(a.userMessageFrom),
    userMessageLabel: str(a.userMessageLabel),
    // The latest turn's id, the one session.history gives it (#292, v1-history.md): the key a
    // conversation merging live activity with history pages draws it once by.
    turn: str(a.turn),
    // The turn the main agent's latest reply is of: the latest turn's own only when it equals turn.
    responseTurn: str(a.responseTurn),
    responseId: str(a.responseId),
    ...(a.kind === undefined || a.kind === null ? {} : { kind: readTurnKind(a.kind) }),
    notice: readNotice(a.notice),
    turnCount: num(a.turnCount),
    compactions: num(a.compactions),
    background: readBackground(a.background),
    // Whose the top-level response and reasoning are, and the main agent's own beside them
    // (attribution.js says which to show). A host before sub-agents sends neither.
    source: readSource(a.source),
    own: readOwn(a.own),
  };
}

function readSessionEvidence(raw, field, read) {
  const e = obj(raw);
  if (!e) { return null; }
  const state = e.state === 'known' || e.state === 'none' ? e.state : 'unknown';
  const value = read(e[field]);
  return { state, ...(value === null ? {} : { [field]: value }) };
}

// A Session as the views use it, or null if it has no id to file it under.
export function readSession(raw) {
  const s = obj(raw);
  if (!s || !str(s.id) || (s.machine != null && typeof s.machine !== 'string')) { return null; }
  return {
    id: s.id,
    ...(s.machine == null ? {} : { machine: s.machine }),
    ...(s.owner == null ? {} : { owner: readSessionEvidence(s.owner, 'principal', str) }),
    ...(s.pr == null ? {} : { pr: readSessionEvidence(s.pr, 'number', num) }),
    ...(s.finished == null ? {} : { finished: readSessionEvidence(s.finished, 'value', (v) => typeof v === 'boolean' ? v : null) }),
    agent: readAgent(s.agent),
    title: str(s.title),
    displayTitle: displayTitle(s.displayTitle),
    cwd: str(s.cwd),
    repository: str(s.repository),
    branch: str(s.branch),
    model: str(s.model),
    // The agent's own option ids (v1-launch.md), when the host sends them; one over 64 characters is left out.
    effort: optionId(s.effort),
    context: optionId(s.context),
    status: readStatus(s.status),
    statusSince: str(s.statusSince),
    startedAt: str(s.startedAt),
    updatedAt: str(s.updatedAt) ?? '',
    processId: num(s.processId),
    driver: readDriver(s.driver),
    // Which agent, when the host knows; only ever with an agent driving.
    driverPrincipal: readDriver(s.driver) === 'agent' ? str(s.driverPrincipal) : null,
    activity: readActivity(s.activity) ?? readActivity({}),
    question: readQuestion(s.question),
    // Absent (null) from a host that lists none, or can't: Claude and Codex so far.
    subagents: Array.isArray(s.subagents) ? s.subagents.map(readSubagent).filter(Boolean) : null,
    subagentsMore: Number.isSafeInteger(s.subagentsMore) && s.subagentsMore > 0 ? s.subagentsMore : 0,
    waitingOn: str(s.waitingOn),
    // What is wrong with it (#800): it needs sign-in, its turn ended on an error, or it stopped
    // answering. Shown over status (status.js); read where every name for it is kept.
    attention: readAttention(s.attention),
    queueDeferral: obj(s.queueDeferral) ? {
      reason: str(s.queueDeferral.reason),
      draftBlocked: s.queueDeferral.draftBlocked === true,
      laneError: ['composer-unverified', 'foreign-draft'].includes(s.queueDeferral.laneError) ? s.queueDeferral.laneError : null,
      pendingCount: num(s.queueDeferral.pendingCount),
      since: str(s.queueDeferral.since),
      oldestPendingAt: str(s.queueDeferral.oldestPendingAt),
      oldestAgeSeconds: num(s.queueDeferral.oldestAgeSeconds),
    } : null,
    // A whole held count and a readable time, else none: the row (details-rows.js) shows nothing it can't say.
    mailboxStuck: obj(s.mailboxStuck) && Number.isSafeInteger(s.mailboxStuck.held) && s.mailboxStuck.held > 0 &&
      str(s.mailboxStuck.since) && !Number.isNaN(Date.parse(s.mailboxStuck.since)) ? {
      reason: str(s.mailboxStuck.reason) ?? '',
      held: s.mailboxStuck.held,
      since: s.mailboxStuck.since,
    } : null,
  };
}

// What holds the host's discovery ({ reason, agents }), from sessions.synced or
// discovery.changed; null when nothing does, or when what came is unreadable.
export function readDiscoveryHeld(raw) {
  const h = obj(raw);
  const reason = str(h?.reason);
  if (!reason) { return null; }
  return { reason, agents: Array.isArray(h.agents) ? h.agents.filter((a) => typeof a === 'string').map(readAgent) : [] };
}

export function readHello(raw) {
  const h = obj(raw) ?? {};
  const m = obj(h.machine) ?? {};
  return {
    protocol: num(h.protocol),
    // readOnly: why the machine takes nothing from the phone now (agent-ha-bridge runs there).
    // instance: this run of the host, which a reconnect resumes the list of (sessions.subscribe's since).
    machine: { id: str(m.id), name: str(m.name), os: str(m.os), hostVersion: str(m.hostVersion), dev: m.dev === true, sessions: Number.isSafeInteger(m.sessions) && m.sessions >= 0 ? m.sessions : null, readOnly: str(m.readOnly) || null, diagnosticsReason: str(m.diagnosticsReason) || null, instance: str(m.instance), signIn: readMachineSignIn(m.signIn) },
    capabilities: Array.isArray(h.capabilities) ? h.capabilities.filter((c) => typeof c === 'string') : [],
  };
}

// session.answer's and session.reply's result: { outcome, reason, stage, code }, and timings
// where the host sent them (sessions.progress): each stage it reached, in ms since it received
// the request ({ typed, recorded, confirmed }). Only for this device's own timing marks, so a
// stage that isn't a whole number of ms is left out, as is one the protocol doesn't name: its
// name would be the host's own text in the console line (timing.js). code, on a refusal or a
// stale answer, is a reason this app says in fixed words of its own (answers.js AnswerReasons;
// formReset is kept on a stale result for the card, not yet shown). Anything unreadable
// is unconfirmed, since the host may have typed it. stage, on an unconfirmed answer, is how far
// it is known to have got (#467), named as the progress timings name the stages: 'typed' (every
// key went, nothing recorded) or 'recorded' (the session recorded another answer); one this app
// does not know reads as 'typed'.
export const TimingStages = Object.freeze(['typed', 'recorded', 'confirmed']);
export const AnswerStages = Object.freeze(['typed', 'recorded']);
export function readAnswerResult(raw) {
  const r = obj(raw) ?? {};
  // queued: a headless session's inbox holds it (v1-sessions.md); its session's next step takes it.
  const outcome = r.outcome === 'queued' ? 'queued' : readOutcome(r.outcome);
  const stage = outcome === 'unconfirmed' && r.stage != null ? tolerant(AnswerStages, 'typed')(r.stage) : null;
  const code = resultAnswerReason(outcome, r.code);
  const timings = Object.entries(obj(r.timings) ?? {}).filter(([what, ms]) => TimingStages.includes(what) && Number.isFinite(ms) && ms >= 0);
  return {
    outcome, reason: str(r.reason), stage, ...(code ? { code } : {}),
    ...(timings.length ? { timings: Object.fromEntries(timings) } : {}),
  };
}

export function readReplyAttachmentBinding(raw) {
  const b = obj(raw);
  return b && str(b.id) !== null && str(b.ref) !== null ? { id: b.id, ref: b.ref } : null;
}

export function readReplyResult(raw) {
  const result = readAnswerResult(raw);
  const bindings = Array.isArray(raw?.attachments) ? raw.attachments.map(readReplyAttachmentBinding) : null;
  // The mode it went as (sessions.reply.queue): queue, or steer for any other string, since an unknown
  // mode reads as steer (docs/protocol/v1-sessions.md); absent stays absent, which also reads as steer (#6850).
  const mode = typeof raw?.mode === 'string' ? { mode: raw.mode === 'queue' ? 'queue' : 'steer' } : {};
  // stage "queued" on a delivered reply: the keys went into the CLI's own queue, so it is queued, not urgent (#6850).
  const queued = result.outcome === 'delivered' && raw?.stage === 'queued' ? { stage: 'queued' } : {};
  return { ...result, ...(bindings && bindings.every(Boolean) ? { attachments: bindings } : {}), ...mode, ...queued };
}

// An interim frame's progress for a session.reply or session.answer that asked for it
// (sessions.progress): { stage, working }, stage received (the host has it) or typed (the keys
// have gone; working: the session was working, and takes it at its next step). Read as the C#
// reader reads it, a stage that isn't a string as '': a stage this app doesn't know (from a newer
// host) is the service's to pass over, as it says nothing the person can act on. Null for a frame
// that isn't an object.
export const ProgressStages = Object.freeze(['received', 'typed']);
export function readProgress(raw) {
  const p = obj(raw);
  if (!p) { return null; }
  return { stage: str(p.stage) ?? '', working: p.working === true };
}

// attachment.start's and attachment.chunk's result: { received, complete }. A count that is
// not a whole number reads as nothing received, so a client starts again from the top.
export function readAttachmentState(raw) {
  const r = obj(raw) ?? {};
  return { received: Number.isSafeInteger(r.received) && r.received >= 0 ? r.received : 0, complete: r.complete === true };
}

// session.stop's result: { outcome, reason, confirm, confirmSeconds, forced }. confirm is the
// token a second press sends, and comes only with the confirm outcome; a confirm without a
// usable one reads as failed, since no press could confirm it.
export function readStopResult(raw) {
  const r = obj(raw) ?? {};
  let outcome = readStopOutcome(r.outcome);
  const confirm = outcome === 'confirm' && typeof r.confirm === 'string' && /^[A-Za-z0-9_-]{1,64}$/.test(r.confirm) ? r.confirm : null;
  if (outcome === 'confirm' && !confirm) { outcome = 'failed'; }
  const seconds = num(r.confirmSeconds);
  return {
    outcome,
    reason: str(r.reason),
    confirm,
    confirmSeconds: confirm ? (seconds !== null && seconds > 0 && seconds <= 600 ? seconds : 10) : null,
    forced: r.forced === true,
  };
}
