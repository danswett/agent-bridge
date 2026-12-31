// The conversation before the latest exchange (ui.md §6.4), drawn read-only from the history
// store's turns. The latest turn is the card's own live exchange, so it is left out here.
import { h } from './dom.js';
import { designIcon, drivenBadge, glyph } from './glyph.js';
import { setFacts } from './meta.js';
import { disclosureName, envelopeMachineName, historyPromptOrigin } from '../prompt-origin.js';
import { renderMarkdown } from '../markdown.js';
import { setTime, timeButton, timeRow, timeTicker } from './message-time-view.js';
import { sentMessage } from './sent-message.js';
import { renderResolved } from './question-view.js';
import { closedQuestionIds } from '../history.js';
import { liveVoice } from '../attribution.js';
import { messageInstant } from './message-time.js';
import { Coalesced } from './draw-pace.js';

export const WORDS = {
  loading: 'Loading conversation\u2026',
  empty: 'No messages yet',
  unavailable: 'Earlier messages aren\u2019t available from this machine',
  unreadable: 'A turn here couldn\u2019t be read',
  cut: 'Cut short \u00b7 see the machine',
  loadEarlier: 'Load earlier messages',
  loadingEarlier: 'Loading earlier messages\u2026',
  earlierFailed: 'Couldn\u2019t load earlier messages',
  retry: 'Try again',
  start: 'Start of session',
  limited: 'Start of available history',
};

let promptIds = 0;

// The origin a drawn prompt reads as: a reused prompt takes a new one when its sender's machine
// name becomes known (or changes), keeping its disclosure open or shut.
const shownOrigins = new WeakMap();

// A prompt the person didn't type, collapsed as the live card draws it (#1611): its title in agent
// colour, who sent it, one line of it, and Show prompt for the rest. Open or shut is kept by the
// node, which a render reuses while the turn is the same.
function originView(origin, at = null) {
  const full = h('div', { class: 'prompt-full', id: `history-prompt-${++promptIds}`, hidden: true }, h('p', { class: 'plain' }, origin.text));
  const words = h('span', null, 'Show prompt');
  const toggle = h('button', { type: 'button', class: 'prompt-toggle', 'aria-expanded': 'false', 'aria-controls': full.id, 'aria-label': disclosureName(origin, false) },
    designIcon('chevron', { size: 16, cls: 'prompt-chevron' }), words);
  const facts = h('span', { class: 'prompt-facts', title: origin.from === 'unverified' ? origin.spoken : '' });
  setFacts(facts, origin.facts);
  const root = h('div', { class: 'prompt-origin', dataset: { from: origin.from } },
    h('p', { class: 'prompt-label' }, origin.icon ? h('span', { class: 'prompt-icon' }, origin.icon === 'clock' ? designIcon('clock', { size: 16 }) : drivenBadge()) : null, facts, origin.by ? h('span', { class: 'prompt-by' }, origin.by) : null, timeButton(at)),
    h('p', { class: 'prompt-preview' }, origin.preview), toggle, full);
  shownOrigins.set(root, origin);
  toggle.addEventListener('click', () => {
    const open = toggle.getAttribute('aria-expanded') !== 'true';
    full.hidden = !open;
    root.toggleAttribute('data-open', open);
    toggle.setAttribute('aria-expanded', String(open));
    toggle.setAttribute('aria-label', disclosureName(shownOrigins.get(root), open));
    words.textContent = open ? 'Hide prompt' : 'Show prompt';
  });
  return root;
}

const TOOL_GLYPH = { running: 'working', done: 'done', failed: 'failed' };

// A view keeps the tool rows a person opened in its own set, keyed by turn and part (a call id can repeat
// across sessions), so a turn drawn again as new messages arrive keeps each row's choice (#10499). Only
// the newest are kept: a long session's rows never pile up.
const OPEN_TOOLS_KEPT = 200;
let toolIds = 0;

// One collapsed line per call (#10499): its status and description, else its name, never its
// command; a tap shows its name and whole description, and another hides them.
// key: the row's stable identity, or null; openTools: the view's set of opened rows, or null.
function toolView(tool, at, key, openTools) {
  if (!openTools) { key = null; }
  const open = key !== null && openTools.has(key);
  const full = h('div', { class: 'history-tool-full', id: `history-tool-${++toolIds}`, hidden: !open },
    h('p', { class: 'history-tool-name' }, tool.name), h('p', { class: 'history-tool-detail' }, tool.summary ?? ''));
  const label = tool.summary ?? tool.name;
  const toggle = h('button', { type: 'button', class: 'history-tool-toggle', dataset: key === null ? undefined : { toolKey: key }, 'aria-expanded': String(open), 'aria-controls': full.id, 'aria-label': `${label}, ${tool.status}` },
    glyph(TOOL_GLYPH[tool.status] ?? 'done', { size: 12, label: tool.status }), h('span', { class: 'history-tool-label' }, label));
  const root = h('div', { class: 'history-tool', dataset: { status: tool.status } }, toggle, timeButton(at), full);
  root.toggleAttribute('data-open', open);
  toggle.addEventListener('click', () => {
    const now = toggle.getAttribute('aria-expanded') !== 'true';
    full.hidden = !now;
    root.toggleAttribute('data-open', now);
    toggle.setAttribute('aria-expanded', String(now));
    if (key === null) { return; }
    openTools.delete(key);
    if (now) {
      openTools.add(key);
      if (openTools.size > OPEN_TOOLS_KEPT) { openTools.delete(openTools.values().next().value); }
    }
  });
  return root;
}

// The line above the oldest turn (ui.md §6.4): a way to load earlier turns, or what stands there
// instead. Null when the machine holds nothing yet.
export function topPlan(snapshot) {
  if (snapshot.phase !== 'ready' || !snapshot.turns.length) { return null; }
  if (snapshot.loading === 'earlier') { return { kind: 'loading', text: WORDS.loadingEarlier }; }
  if (snapshot.error?.on === 'earlier') { return { kind: 'error', text: WORDS.earlierFailed }; }
  if (snapshot.more) { return { kind: 'load', text: WORDS.loadEarlier }; }
  const s = snapshot.start;
  if (!s) { return null; }
  if (s.limited) { return { kind: 'start', text: WORDS.limited }; }
  const day = s.at ? new Date(s.at) : null;
  return { kind: 'start', text: day && !Number.isNaN(day.getTime()) ? `${WORDS.start} \u00b7 ${day.toLocaleDateString(undefined, { dateStyle: 'medium' })}` : WORDS.start };
}

// What to draw for a snapshot: a meta line saying why there is nothing (or null), and the turns
// before the latest one.
export function historyPlan(snapshot, latestId = null) {
  const turns = snapshot.turns.filter((t) => t.id !== latestId || t.parts.some((p) => p.kind === 'question'));
  let note = null;
  if (snapshot.phase === 'loading' && !snapshot.turns.length) { note = WORDS.loading; }
  else if (snapshot.phase === 'unavailable') { note = WORDS.unavailable; }
  else if (snapshot.phase === 'ready' && !snapshot.turns.length && !latestId) { note = WORDS.empty; }
  return { note, turns };
}

// Turn identity is required before comparing words: repeated text in another turn is not evidence.
export function liveMessageTimes(snapshot, session) {
  const a = session.activity;
  const t = a.turn ? snapshot?.turns.find((t) => t.id === a.turn) : null;
  const none = { prompt: null, response: null };
  if (!t || t.provisional || t.unreadable) { return none; }
  const dated = (at) => messageInstant(at) === null ? null : at;
  const prompt = t.prompt && t.prompt.text === a.userMessage
    && (t.prompt.from ?? 'person') === (a.userMessageFrom ?? 'person') ? dated(t.at) : null;
  const reply = t.parts.findLast((p) => p.kind === 'response' && p.text);
  const response = a.responseTurn === a.turn && reply && reply.text === liveVoice(session).response ? dated(reply.at) : null;
  return { prompt, response };
}

// A time on its own line under what it dates, only when there is one to show.
function when(iso) {
  const b = timeButton(iso);
  return b ? h('div', { class: 'msg-time-row' }, b) : null;
}

function resolvedView(question) {
  const record = renderResolved(question, { asker: question.kind === 'approval' ? 'Permission request' : 'Main agent asks' });
  record.summary.prepend(h('p', { class: 'answer-receipt' }, 'Question closed'));
  return record;
}

// reply(text): the element a paced reply is drawn in (PacedReplies), or null to draw it here.
// tools: { key, open } — the row's stable identity and the view's set of opened tool rows (toolView).
function part(p, inline = null, reply = null, tools = null) {
  if (p.kind === 'question' && inline?.kept && p.question?.id !== inline.activeId && !inline.kept.has(p.question?.id)) { return null; }
  if (p.kind === 'question' && inline?.records?.has(p.question?.id)) { return inline.records.get(p.question.id); }
  if (inline && p.kind === 'question' && p.question?.id === inline.questionId) { return inline.slot; }
  if (p.kind === 'response' && p.text) {
    return h('div', { class: 'history-block' }, reply?.(p.text) ?? h('div', { class: 'md history-reply' }, renderMarkdown(p.text)), when(p.at), p.truncated ? h('p', { class: 'history-meta history-cut' }, WORDS.cut) : null);
  }
  if (p.kind === 'reasoning' && p.text) {
    return h('div', null, h('details', { class: 'history-reasoning' }, h('summary', null, 'Show reasoning'), h('p', { class: 'plain' }, p.text)), when(p.at));
  }
  if (p.kind === 'tool' && p.tool) {
    return toolView(p.tool, p.at, tools?.key ?? null, tools?.open ?? null);
  }
  if (p.kind === 'delegate' && p.delegate) {
    const d = p.delegate;
    return h('p', { class: 'history-meta' }, `Delegate ${d.name ?? ''} ${d.event === 'started' ? 'started' : 'reported'}`.replace('  ', ' '), timeButton(p.at));
  }
  if (p.kind === 'question' && p.question) {
    return resolvedView(p.question);
  }
  return null;
}

// A turn only activity has told has no stored parts yet: its reply, the words activity gave it while it
// was the live turn, stays drawn under it until a page brings the stored ones.
export function shownParts(t) {
  if (t.live?.responseId && t.live.response && !t.parts.some((p) => p.id === t.live.responseId)) {
    return [...t.parts, { id: t.live.responseId, kind: 'response', text: t.live.response, truncated: t.live.responseTruncated === true }];
  }
  if (t.parts.some((p) => p.kind === 'response' && p.text) || !t.live?.response) { return t.parts; }
  return [...t.parts, { kind: 'response', text: t.live.response, truncated: t.live.responseTruncated === true }];
}

// The live turn's replies, each { id, text, at } (id and at null when not known).
export function currentReplies(snapshot, session) {
  const voice = liveVoice(session);
  if (!voice.response) { return []; }
  const turn = snapshot?.turns.find((t) => t.id === session.activity.responseTurn);
  const only = [{ id: null, text: voice.response, at: null }];
  if (!turn) { return only; }
  const replies = (parts) => parts.filter((p) => p.kind === 'response' && p.text).map((p) => ({ id: p.id ?? null, text: p.text, at: p.at ?? null }));
  // Replies kept as parts by id read together. With no id (#3649) they read together only up to the last id-less live part the store held: a stored
  // part after it is deferred, and a lone id-less reply is just the live words.
  if (session.activity.responseId) { return replies(shownParts(turn)); }
  const live = turn.parts.findLastIndex((p) => p.live);
  return live < 0 ? only : replies(turn.parts.slice(0, live + 1));
}

export const currentReply = (snapshot, session) => currentReplies(snapshot, session).map((r) => r.text).join('\n\n');

// The live replies, each earlier one ended by its time and a rule (#4581): a turn the agent went on
// with after a notice, which is no prompt, would otherwise read as one reply. Drawn into parent in
// place: a reply whose words are unchanged keeps its nodes, and a rule keeps its time button, so a
// time the person focused while a later reply streams stays focused with its popover open. Both
// follow a reply by its id, not its place: the oldest kept reply can drop (#8836 review).
const drawnReplies = new WeakMap();
const replyId = (r, i) => (r.id == null ? `#${i}` : `id:${r.id}`);
export function drawReplies(parent, replies) {
  const was = drawnReplies.get(parent) ?? [];
  const texts = new Map(was.map((w) => [w.key, w]));
  const rules = new Map(was.filter((w) => w.rule).map((w) => [w.after, w.rule]));
  const now = replies.map((r, i) => {
    const key = replyId(r, i);
    const held = texts.get(key);
    const nodes = held?.text === r.text ? held.nodes : [...renderMarkdown(r.text).childNodes];
    let rule = null;
    let after = null;
    if (i) {
      after = replyId(replies[i - 1], i - 1);
      rule = rules.get(after) ?? h('div', { class: 'reply-break msg-time-row' });
      setTime(rule, replies[i - 1].at);
    }
    return { key, text: r.text, nodes, rule, after };
  });
  drawnReplies.set(parent, now);
  const nodes = now.flatMap((r) => (r.rule ? [r.rule, ...r.nodes] : r.nodes));
  const wanted = new Set(nodes);
  for (const n of [...parent.childNodes]) { if (!wanted.has(n)) { n.remove(); } }
  let at = parent.firstChild;
  for (const n of nodes) {
    if (n === at) { at = at.nextSibling; } else { parent.insertBefore(n, at); }
  }
}

// The key PacedReplies holds a reply under: its turn and its part's id, or its place when it has none. Encoded
// whole, so an id holding ':' or a string id '0' never meets another pair's key (#8901 review).
export function replyKey(turnId, partId, index) {
  return JSON.stringify([turnId, partId ?? index]);
}

// machineName(id) -> a known machine's name, or null: an agent's prompt names the machine it came from.
// reply(key, text): see part(); key names the reply within the turn.
// openTools: the drawing view's set of opened tool rows, or null to draw every row shut (toolView).
export function turnView(t, inline = null, machineName = null, reply = null, openTools = null) {
  if (t.unreadable) { return h('section', { class: 'history-turn', dataset: { turn: t.id } }, h('p', { class: 'history-meta' }, WORDS.unreadable)); }
  const from = t.kind === 'notification' ? 'notification' : t.kind === 'scheduled' ? 'schedule' : t.prompt?.from ?? 'person';
  // A relay message is stored as the person's, so the origin is read before the layout is chosen.
  const origin = t.prompt ? historyPromptOrigin(t.prompt, t.kind, machineName) : null;
  const prompt = !t.prompt ? null
    : origin ? originView(origin, t.at)
      : from === 'person'
        ? h('div', { class: 'history-prompt' }, sentMessage(t.prompt.text ?? '', 'history-bubble'), timeRow(t.at, 'msg-time-owner'))
        : null;
  return h('section', { class: 'history-turn', dataset: { turn: t.id } }, prompt, shownParts(t).map((p, i) => part(p, inline, reply && ((text) => reply(replyKey(t.id, p.id, i), text)), { key: replyKey(t.id, p.id, i), open: openTools })), t.truncated ? h('p', { class: 'history-meta history-cut' }, WORDS.cut) : null);
}

// The replies of the latest turn, which the history draws when it holds a question (#8869). That
// turn is rebuilt on every streaming update; each reply keeps its element, and its markdown is
// parsed and drawn through the card's pacing (#2736) rather than on every update.
// make() -> an empty element; fill(element, text) draws text in it; pace: Coalesced's clock options.
export class PacedReplies {
  #held = new Map();
  #make; #fill; #pace;
  #cancelled = false;

  constructor({ make, fill, pace = {} }) {
    this.#make = make;
    this.#fill = fill;
    this.#pace = pace;
  }

  // The element for reply `key`, its words drawn at once if it is new and paced after that; null
  // once cancelled.
  reply(key, text) {
    if (this.#cancelled) { return null; }
    let held = this.#held.get(key);
    if (!held) {
      const element = this.#make();
      held = { element, text, drawn: undefined };
      held.pace = new Coalesced((words) => { held.drawn = words; this.#fill(element, words); }, this.#pace);
      this.#held.set(key, held);
    }
    held.text = text;
    held.pace.set(text);
    return held.element;
  }

  // Replies not in `keys` are no longer paced. One may stay drawn, as a turn that is no longer the
  // latest, so a draw still waiting is made now.
  keep(keys) {
    for (const [key, held] of this.#held) {
      if (keys.has(key)) { continue; }
      if (held.text !== held.drawn) { held.pace.flush(held.text); }
      held.pace.cancel();
      this.#held.delete(key);
    }
  }

  // The view is gone: draws still waiting are dropped, and nothing is drawn again.
  cancel() {
    this.#cancelled = true;
    for (const held of this.#held.values()) { held.pace.cancel(); }
    this.#held.clear();
  }
}

// Turns drawn in one go when nothing is drawn yet (the newest, so the pane scrolls at once), and
// older turns drawn per frame after that (#1622). Building a turn (markdown, tool rows) is what
// costs; 500 of them in one task was the hang.
export const FIRST_DRAW = 5;
export const SLICE = 2;
// A frame's share for drawing older turns, past the first SLICE: the load ends sooner, and no
// frame is held up for long.
const SLICE_MS = 6;

const nextFrame = (fn) => (globalThis.requestAnimationFrame ? globalThis.requestAnimationFrame(fn) : setTimeout(fn, 16));

// The name drawn for a turn's sender machine: a drawn turn is redrawn when this changes, as when
// that name becomes known after it was drawn. Only the prompt's header is read, every render.
const senderOf = (t, machineName) => (t.prompt && !t.unreadable ? envelopeMachineName(t.prompt.text, machineName) : '');

function syncChildren(parent, nodes) {
  const wanted = new Set(nodes);
  for (const n of [...parent.children]) { if (!wanted.has(n)) { n.remove(); } }
  let at = parent.firstElementChild;
  for (const n of nodes) {
    if (n === at) { at = at.nextElementSibling; } else { parent.insertBefore(n, at); }
  }
}

function questionPlaces(t, inline) {
  const questions = t.parts.filter((p) => p.kind === 'question' && p.question);
  return {
    placements: questions.filter((p) => p.question.id === inline.activeId || inline.kept.has(p.question.id)).map((p) => inline.records.get(p.question.id) ?? (p.question.id === inline.questionId ? inline.slot : null)).filter(Boolean),
    keptQuestions: questions.filter((p) => inline.kept.has(p.question.id)).map((p) => p.question.id).join('\n'),
  };
}

export class HistoryView {
  element = h('div', { class: 'history', 'aria-label': 'Earlier conversation', hidden: true });
  #drawn = new Map();
  // Whether the question's slot was drawn inside a turn, where the agent asked it (#1657).
  hosted = false;
  latest = null;
  #backlog = [];
  #framing = false;
  #noteNode = null;
  #label = h('span', { class: 'history-meta history-state', tabindex: '-1', role: 'status', hidden: true });
  #button = h('button', { type: 'button', class: 'history-load', hidden: true, onclick: () => { if (this.#button.getAttribute('aria-disabled') !== 'true') { this.onLoadEarlier?.(); } } });
  #top = h('div', { class: 'history-top', hidden: true }, this.#label, this.#button);
  #topKind = null;
  #topText = null;
  #ticker;
  #replies;
  #inline = null;
  #records = new Map();
  // The tool rows a person opened in this view (toolView).
  #openTools = new Set();
  // The opened rows, shared with another view of the same session (a tail drawn below the reader).
  get openTools() { return this.#openTools; }

  // machineName(id) -> a known machine's name, or null (turnView).
  machineName = null;

  // onLoadEarlier(): the person asked for the page before the oldest turn (the button, or Try again).
  onLoadEarlier = null;

  // gapNode(turnId) -> what the card draws after that turn, or null; leadNode() -> what it draws
  // above the oldest turn, or null (its delegate lines, ui.md §6.4 D1/D4). arrange() puts them
  // where they now go.
  gapNode = () => null;
  leadNode = () => null;
  #noteShown = false;

  arrange() {
    const turns = [...this.element.children].filter((n) => n.classList.contains('history-turn'));
    const lead = this.leadNode();
    const nodes = [this.#top, this.#noteShown ? this.#noteNode : null, lead, ...turns.flatMap((n) => [n, this.gapNode(n.dataset.turn)])].filter(Boolean);
    this.anchor(() => {
      syncChildren(this.element, nodes);
      this.element.hidden = !turns.length && !this.#noteShown && !lead && this.#top.hidden;
    });
  }

  // Draws the line above the oldest turn; the turns below stay where they are on screen.
  #drawTop(plan) {
    if ((plan?.kind ?? null) === this.#topKind && (plan?.text ?? null) === this.#topText) { return; }
    this.#topKind = plan?.kind ?? null;
    this.#topText = plan?.text ?? null;
    this.anchor(() => {
      this.#top.hidden = !plan;
      this.#top.dataset.state = plan?.kind ?? '';
      if (!plan) { return; }
      // One button and one status line live across the states, so keyboard focus stays on the
      // button while it loads, fails and retries.
      const hadFocus = this.#button.ownerDocument.activeElement === this.#button;
      const asks = plan.kind === 'load' || plan.kind === 'error';
      this.#label.textContent = plan.kind === 'error' || plan.kind === 'start' ? plan.text : '';
      this.#label.hidden = !this.#label.textContent;
      this.#button.hidden = !(asks || plan.kind === 'loading');
      this.#button.textContent = plan.kind === 'error' ? WORDS.retry : plan.text;
      if (plan.kind === 'loading') { this.#button.setAttribute('aria-disabled', 'true'); } else { this.#button.removeAttribute('aria-disabled'); }
      if (hadFocus && this.#button.hidden) { this.#label.focus(); }    });
  }

  // opts: now, setTimer, clearTimer, doc (message-time-view's timeTicker), and pace (Coalesced's
  // clock options, for the latest turn's replies), for a test's clock; openTools, a set of opened rows to share.
  constructor(opts = {}) {
    if (opts.openTools) { this.#openTools = opts.openTools; }
    this.#ticker = timeTicker(this.element, opts);
    this.#replies = new PacedReplies({
      make: () => h('div', { class: 'md history-reply' }),
      fill: (element, text) => element.replaceChildren(renderMarkdown(text)),
      pace: opts.pace,
    });
  }

  dispose() {
    this.#ticker.stop();
    this.#replies.cancel();
  }

  // anchor(change): runs change() so that what the person is looking at stays where it is while
  // turns are put in above it. onSettled(): the older turns held are all drawn.
  anchor = (change) => change();
  onSettled = () => {};
  // onSliced(): a slice of older turns, and their gaps, was just put in place.
  onSliced = () => {};

  // True while older turns held are waiting to be drawn.
  get pending() { return this.#backlog.length > 0; }

  // snapshot: the store's. latestId: the turn the card draws live, left out. inline: the question
  // slot and the id of the question in it, drawn at that question's place in its turn.
  render(snapshot, latestId = null, inline = null) {
    return this.#withFocus(inline, () => this.#render(snapshot, latestId, inline));
  }

  // First placement can move a focused form through a detached turn before attaching it.
  #withFocus(inline, change) {
    const doc = this.element.ownerDocument;
    const focused = doc.activeElement;
    const root = [inline?.slot, ...(inline?.records?.values() ?? []), ...(this.#inline?.records?.values() ?? [])].find((p) => p?.contains(focused));
    const parent = root?.parentNode;
    const caret = root && typeof focused.selectionStart === 'number' ? [focused.selectionStart, focused.selectionEnd, focused.selectionDirection ?? 'none'] : null;
    // A rebuilt turn replaces its tool rows; a focused one hands focus to its replacement (#10499).
    const toolKey = this.element.contains(focused) && focused.classList?.contains('history-tool-toggle') ? focused.dataset.toolKey ?? null : null;
    const result = change();
    if (toolKey !== null && !focused.isConnected) {
      const next = [...this.element.querySelectorAll('.history-tool-toggle')].find((b) => b.dataset.toolKey === toolKey);
      next?.focus({ preventScroll: true });
      return result;
    }
    const displaced = !doc.activeElement || doc.activeElement === doc.body || (doc.activeElement === focused && root?.parentNode !== parent);
    if (root && focused.isConnected && displaced && focused.getClientRects().length) {
      focused.focus({ preventScroll: true });
      if (caret) { focused.setSelectionRange(...caret); }
    }
    return result;
  }

  #render(snapshot, latestId, inline) {
    const { note, turns } = historyPlan(snapshot, latestId);
    this.latest = turns.find((t) => t.id === latestId) ?? null;
    const questions = turns.flatMap((t) => t.parts.filter((p) => p.kind === 'question' && p.question));
    const kept = inline?.kept ?? closedQuestionIds(turns, [], inline?.activeId);
    const records = new Map(inline?.records);
    const reconstructed = new Map();
    for (const { question } of questions) {
      if (!kept.has(question.id) || records.has(question.id) || question.id === inline?.questionId) { continue; }
      const key = JSON.stringify(question);
      const old = this.#records.get(question.id);
      const record = old?.key === key ? old.record : resolvedView(question);
      reconstructed.set(question.id, { key, record });
      records.set(question.id, record);
    }
    this.#records = reconstructed;
    inline = { ...inline, kept, records };
    this.#inline = inline;
    // The turns drawn already stay; the newest few are drawn if none is; those older than the
    // oldest drawn wait for their slices.
    const oldest = turns.findIndex((t) => this.#drawn.has(t.id));
    const from = oldest < 0 ? Math.max(0, turns.length - FIRST_DRAW) : oldest;
    this.#backlog = turns.slice(0, from);
    const keep = new Map();
    const nodes = [this.#top];
    this.hosted = false;
    this.#noteShown = !!note;
    const replies = new Set();
    const reply = (key, text) => { replies.add(key); return this.#replies.reply(key, text); };
    let rebuiltLatest = false;
    if (note) {
      if (this.#noteNode?.textContent !== note) { this.#noteNode = h('p', { class: 'history-meta history-state' }, note); }
      nodes.push(this.#noteNode);
    }
    const lead = this.leadNode();
    if (lead) { nodes.push(lead); }
    let count = 0;
    for (const t of turns.slice(from)) {
      // Turns are replaced when they change, so the same object is the same drawing.
      const { placements, keptQuestions } = questionPlaces(t, inline);
      this.hosted ||= placements.includes(inline.slot);
      const old = this.#drawn.get(t.id);
      const sender = senderOf(t, this.machineName);
      let node = old?.node;
      if (old?.turn !== t || old.sender !== sender || old.keptQuestions !== keptQuestions || old.placements?.length !== placements.length || placements.some((p, i) => old.placements[i] !== p || !old.node.contains(p))) {
        // Build around placeholders so a live question is never detached while its turn updates.
        rebuiltLatest ||= t === this.latest;
        const holders = new Map(placements.map((p) => [p, h('span')]));
        const fresh = turnView(t, { ...inline, slot: holders.get(inline.slot) ?? inline.slot, records: new Map([...inline.records ?? []].map(([id, p]) => [id, holders.get(p) ?? p])) }, this.machineName, t === this.latest ? reply : null, this.#openTools);
        const originals = new Map([...holders].map(([p, placeholder]) => [placeholder, p]));
        const previousPrompt = node?.querySelector(':scope > .prompt-origin');
        const nextPrompt = fresh.querySelector(':scope > .prompt-origin');
        if (previousPrompt && nextPrompt && old.turn.kind === t.kind && JSON.stringify(old.turn.prompt) === JSON.stringify(t.prompt)) {
          // Reply updates keep the person's disclosure choice and focused toggle; a new date still draws.
          if (old.turn.at !== t.at || old.sender !== sender) {
            previousPrompt.querySelector('.prompt-label').replaceWith(nextPrompt.querySelector('.prompt-label'));
          }
          if (old.sender !== sender) {
            const origin = shownOrigins.get(nextPrompt);
            shownOrigins.set(previousPrompt, origin);
            const toggle = previousPrompt.querySelector('.prompt-toggle');
            toggle.setAttribute('aria-label', disclosureName(origin, toggle.getAttribute('aria-expanded') === 'true'));
          }
          originals.set(nextPrompt, previousPrompt);
        }
        node ??= fresh;
        syncChildren(node, [...fresh.children].map((p) => originals.get(p) ?? p));
      }
      keep.set(t.id, { turn: t, sender, node, placements, keptQuestions });
      nodes.push(node);
      count += 1;
      const gap = this.gapNode(t.id);
      if (gap) { nodes.push(gap); }
    }
    this.#drawn = keep;
    // A latest turn not rebuilt keeps the replies it has.
    if (rebuiltLatest || !this.latest) { this.#replies.keep(replies); }
    // A live exchange re-renders this on every update with the same drawn turns, and a new message
    // adds one at the end. Re-inserting them all dirtied the layout of every turn, so the next scroll
    // read (scrollTop) cost ~100 ms on 100 turns, per update: the stalls in #1684. Turns already
    // drawn stay where they are; only turns that are gone (or rebuilt) are taken out, and the new
    // ones put in their place.
    syncChildren(this.element, nodes);
    const shown = count > 0 || !!note;
    this.#drawTop(this.onLoadEarlier ? topPlan(snapshot) : null);
    this.element.hidden = !shown && !lead && this.#top.hidden;
    this.#ticker.refresh();
    if (this.#backlog.length) { this.#schedule(); }
    return shown;
  }

  #schedule() {
    if (this.#framing) { return; }
    this.#framing = true;
    nextFrame(() => { this.#framing = false; this.#slice(); });
  }

  // The newest of the waiting turns, a few at a time, above what is drawn.
  #slice() {
    this.#withFocus(this.#inline, () => this.#drawSlice());
  }

  #drawSlice() {
    const started = performance.now();
    const batch = [];
    while (this.#backlog.length && (batch.length < SLICE || performance.now() - started < SLICE_MS)) {
      const t = this.#backlog.pop();
      batch.unshift(t);
      const places = questionPlaces(t, this.#inline);
      this.hosted ||= places.placements.includes(this.#inline.slot);
      this.#drawn.set(t.id, { turn: t, sender: senderOf(t, this.machineName), node: turnView(t, this.#inline, this.machineName, null, this.#openTools), ...places });
    }
    if (batch.length) {
      const nodes = batch.flatMap((t) => [this.#drawn.get(t.id).node, this.gapNode(t.id)]).filter(Boolean);
      const top = this.element.querySelector(':scope > .history-turn');
      this.anchor(() => { if (top) { top.before(...nodes); } else { this.element.append(...nodes); } this.element.hidden = false; });
            this.#ticker.refresh();
      this.onSliced();
    }
    if (this.#backlog.length) { this.#schedule(); } else { this.onSettled(); }
  }
}
