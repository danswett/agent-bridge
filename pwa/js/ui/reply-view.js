// A session's reply box: a prompt for the session, typed into its input on the machine as
// agent-ha-bridge's reply box does (session.reply). Shown when the machine says it takes
// replies (`sessions.reply`); ../reply-service.js sends it and resends it, with the same
// request, until there is an outcome.
//
// The words stay in the box until the session has them: a reply that was refused, went
// nowhere or can't be confirmed keeps them, and a delivered one takes out only what was
// sent, so anything typed meanwhile stays. While the session is asking a question the box
// is disabled and says to answer first: the words would answer it.
//
// Where the machine takes files too (`sessions.attach`), images and files can be pasted into
// the box, dropped on it or picked with Attach, and go with the reply: shown as chips, with a
// thumbnail for an image, until it is delivered. ../attachments.js prepares them and sends them
// ahead of the reply: up to 256 KiB in the channel, and larger ones, where the machine and the
// relay take them (`sessions.attach.blob`), through the relay's blob store, with progress and a
// Cancel until the reply itself goes. Without that, an image over the limit is made smaller.
import { h, icon } from './dom.js';
import { designIcon } from './glyph.js';
import { utf8Bytes } from '../answers.js';
import { LongReply, ReplyLimits, checkReply, draftBytes, longReply, replyRequest, sentMark, typedForm, urgentNote } from '../replies.js';
import { AttachmentLimits, describeSize, prepareAttachment } from '../attachments.js';
import { CANCELLED } from '../reply-service.js';
import { replyReturnSends, replyReturnHint } from './reply-return.js';
import { ReceiptClock, describeInFlight, drawReceipt, drawn, dropCheck, holdCheck, receiptLive } from './receipt.js';
import { PHONE } from './collapse-header.js';
import { UPDATING, holdOf } from './hold.js';
import { installedPhone } from '../phone-viewport.js';

let seq = 0;
const kib = (n) => `${(n / 1024).toFixed(1)} KiB`;
const capitalise = (s) => (s ? s[0].toUpperCase() + s.slice(1) : s);
// Images a browser can show as a thumbnail. HEIC only Safari can, and it says so by loading.
const SHOWN = /^image\/(png|jpeg|gif|webp|heic|heif)$/;
// Above this a thumbnail is not worth a second copy of the photo in memory.
const THUMBNAIL_MAX = 16 * 1024 * 1024;
// A phone's box is three lines at rest and grows a line at a time to six (24 each, and 10 above and
// below), then scrolls inside (ui.md §6.5, #935; three lines: the owner, Nov 23 about 23:30 PT). The
// stylesheet holds the three lines from the first paint, so no frame is shorter and no height changes
// after layout to move the conversation; only a phone with less room than that lowers it.
const REST = 92;
const GROW_MAX = 164;
// The conversation kept above the box on a short screen: the jump pill with its gap, so the pill
// never covers the session's top.
const PILL_ROOM = 60;
// A screen this short (a phone held sideways) rests at one line, as app.css does, so the pane keeps
// room above the box for the jump pill and the conversation.
const SHORT = '(max-height: 500px)';

// After busy, Send comes back after this long, as for an answer.
export const REPLY_BUSY_PAUSE_MS = 2000;

// Whether a box last measured holding `before` can keep its height for `after` without measuring
// again: only words added at its end, which can make it taller but never shorter (#2736).
export function fitStands(before, after) {
  return before !== null && after.startsWith(before);
}

// The lower of where the session's header is now and where it will rest: it slides by --ty, so a fit
// made while it comes back or slides away still leaves the jump pill clear of it.
function restingBottom(top) {
  if (!top) { return 0; }
  const transform = getComputedStyle(top).transform;
  const now = transform && transform !== 'none' ? new DOMMatrixReadOnly(transform).m42 : 0;
  const ty = parseFloat(top.style.getPropertyValue('--ty') || getComputedStyle(top).getPropertyValue('--ty')) || 0;
  const bottom = top.getBoundingClientRect().bottom;
  return Math.max(bottom, bottom - now + ty);
}

// Urgent is a toggle button beside Attach (#10325): pressed, the reply steers into the running turn;
// off, it waits for it (#6850). aria-pressed is its only state.
export const replyMode = (urgent) => (urgent.getAttribute('aria-pressed') === 'true' ? 'steer' : 'queue');
export const setUrgent = (urgent, on) => urgent.setAttribute('aria-pressed', on ? 'true' : 'false');
export const toggleUrgent = (urgent) => setUrgent(urgent, replyMode(urgent) !== 'steer');

// The outcome lines that outlive their cause end when it does (ui.md §7), by what ends them: the
// pause after busy, the next edit of the box, the next turn of the session. A reply that may have
// gone in (unconfirmed) is only past once the conversation shows whether it did. Failed, with Try
// again, is not here: it stays while it can be tried.
const ENDED_BY = {
  busy: ['pause', 'edit', 'turn'],
  stale: ['edit', 'turn'],
  refused: ['edit', 'turn'],
  cancelled: ['edit', 'turn'],
  unconfirmed: ['turn'],
  queued: ['turn'],
};

// The key a reply's outcome is by in ENDED_BY, or null while it is on its way or a line that stays.
function endingKey(entry) {
  if (!entry) { return null; }
  if (entry.state === 'failed') { return entry.reason === CANCELLED ? 'cancelled' : null; }
  if (entry.state !== 'done') { return null; }
  return OUTCOME_TEXT[entry.outcome] ? entry.outcome : 'unconfirmed';
}

const OUTCOME_TEXT = {
  delivered: () => 'Delivered',
  queued: () => 'queued, will type when the session is ready',
  unconfirmed: () => 'Sent, but not confirmed. Check the conversation before sending it again.',
  stale: () => 'Not sent: the session has ended.',
  busy: () => 'Not sent: an answer or another reply to this session is being delivered. Try again in a moment.',
  refused: () => 'The machine refused this reply.',
};

// What a reply's progress or outcome says: the receipt under the box (receipt.js; ui.md §6.5,
// decided on #617). Its files' upload is a line; Sending…, Sent, Passed to the agent or Up next
// and Delivered are only heard (Send's ring and check show them); a stall, a wait and any other
// outcome are a line, in today's words. stalled: whether the state it is in has stalled
// (ReceiptClock). Returns { key, text, more, tone, line, speech }; tone: progress | warn | bad,
// or room for nothing to show.
export function describeReply(entry, { machineName, stalled = false } = {}) {
  const said = (key, text, tone) => ({ key, text, more: null, tone, line: true, speech: `Reply: ${text}` });
  switch (entry.state) {
    case 'sending': {
      const p = entry.progress;
      if (p && p.total > 0 && p.sent < p.total) {
        const files = entry.answer?.attachments?.length ?? 0;
        const what = files === 1 ? 'the attachment' : `${files} attachments`;
        const percent = Math.floor((100 * p.sent) / p.total);
        const doing = p.phase === 'upload' ? `Uploading ${what}…` : p.phase === 'fetch' ? `The machine is receiving ${what}…` : `Sending ${what}…`;
        // Said once a phase, not at every percent.
        return { key: 'upload', text: `${doing} ${percent}%`, more: null, tone: 'progress', line: true, speech: `Reply: ${doing}` };
      }
      return describeInFlight('reply', entry, { machineName, stalled });
    }
    case 'waiting':
      return describeInFlight('reply', entry, { machineName, stalled });
    case 'failed':
      if (entry.reason === CANCELLED) { return said('cancelled', 'Cancelled. Nothing was sent to the session.', 'warn'); }
      return said('failed', `Couldn't send it: ${entry.reason ?? 'the machine said no'}.`, 'bad');
    default: {
      const outcome = OUTCOME_TEXT[entry.outcome] ? entry.outcome : 'unconfirmed';
      // Send's check says it (holdCheck), and the line keeps its room, empty.
      if (outcome === 'delivered') { return { key: 'delivered', text: '', more: null, tone: 'room', line: false, speech: 'Reply delivered' }; }
      let text = OUTCOME_TEXT[outcome]();
      if (outcome === 'refused' && entry.reason) { text = `The machine refused this reply: ${entry.reason}.`; }
      if (outcome === 'unconfirmed' && entry.reason) { text += ` (${entry.reason})`; }
      // A headless session's reply is never typed: it waits in its inbox (reason "inbox:…", ReplyResult.InboxQueued).
      if (outcome === 'queued' && entry.reason?.startsWith('inbox:')) { text = 'queued, delivered to its inbox'; }
      return said(outcome, text, outcome === 'queued' ? 'progress' : outcome === 'refused' ? 'bad' : 'warn');
    }
  }
}

export class ReplyBox {
  #lifecycle = new AbortController();
  #unwatch = null;
  #receipt = null;
  // Whether the line says files are being read, which the receipt doesn't know of.
  #reading = false;
  #busyTimer = null;
  // The request whose line has ended (ENDED_BY): it is not drawn again, and its room stays.
  #ended = null;
  // When the session's turn that was running at the last update began, to see the next one start.
  #turn;
  #statusSeen = null;
  #sent = null;
  // The request of the reply shown queued: the host may still say it could not type it (#7843 G20).
  #queued = null;
  // The hidden reply.md of the last long reply not yet accepted: a later send lets it go.
  #longFile = null;
  #composing = false;
  #claiming = false;
  // The words the box last had its height measured for, or null (#2736).
  #fitted = null;
  #session = null;
  // The busy outcome whose pause has been started, so a re-render does not start another.
  #busyFor = null;
  // Prepared files waiting to go, in order, and how many are still being read.
  #files = [];
  #preparing = 0;
  #attach = false;
  // The largest file the machine takes through the blob store now; 0 for none.
  #largeMax = 0;
  // A failed reply whose files have changed since: Try again would send the old set, so it
  // goes, and Send sends what the box shows.
  #edited = null;
  // Why nothing can be sent now (its machine offline, #269), or null.
  #offline = null;
  // The hold it was last given (hold.js): a quiet one while the app catches up after a return.
  #hold = holdOf(null);
  // Below 760 (a phone): the box is three lines at rest and grows with its words.
  #phone = null;
  #resize = null;
  #width = 0;
  #fitFrame = 0;
  // Refits when the jump pill, the question notice or the session's top change after the box was fitted.
  #floatWatch = null;
  #slideWatch = null;
  #floatView = null;
  // Takes the person to the question the reply waits on, and focuses its first choice.
  #onGoToQuestion = null;
  // Told whenever the box's words or state are drawn again (a phone's compact copy of them).
  #onChange = null;
  #onSend = null;
  #onMode = null;
  #onReturn = () => {
    this.els.send.title = replyReturnHint();
    this.els.send.setAttribute('aria-description', replyReturnHint());
  };

  // replying: { service, hostId, sessionId }. attach: whether the machine takes files.
  // largeMax: the largest it takes through the blob store, 0 for none. onGoToQuestion: the
  // phone notice's link, to the question the reply waits on. onChange: told when the words change.
  // onMode: told { text, mark } when the host accepts a reply, for the sent row's mark (#6850).
  constructor({ machineName, replying, attach = false, largeMax = 0, onGoToQuestion = null, onChange = null, onSend = null, onMode = null, uuid = () => globalThis.crypto.randomUUID() }) {
    this.machineName = machineName;
    this.#onMode = onMode;
    this.#onGoToQuestion = onGoToQuestion;
    this.#onChange = onChange;
    this.#onSend = onSend;
    this.replying = replying;
    this.uuid = uuid;
    this.idBase = `r${++seq}`;
    this.#attach = attach;
    this.#largeMax = largeMax;
    this.#phone = globalThis.matchMedia?.(PHONE) ?? null;
    this.#build();
    const doc = this.els.input.ownerDocument;
    const signal = this.#lifecycle.signal;
    doc.addEventListener('visibilitychange', () => {
      if (doc.visibilityState === 'hidden') { this.els.input.blur(); }
    }, { signal });
    doc.defaultView.addEventListener('pagehide', () => this.els.input.blur(), { signal });
    if (installedPhone(doc.documentElement)) {
      doc.defaultView.addEventListener('phone-viewport-change', () => this.fit(), { signal });
    }
    this.#onReturn();
    doc.defaultView.addEventListener('reply-return-change', this.#onReturn, { signal });
    this.#phone?.addEventListener('change', this.#onPhone);
    // Turning a phone changes only its height, which the width watch below does not see.
    globalThis.matchMedia?.(SHORT)?.addEventListener?.('change', () => this.fit(), { signal });
    // The box's width decides where its words wrap, and it has none until it is drawn.
    if (typeof globalThis.ResizeObserver === 'function') {
      this.#resize = new ResizeObserver(() => {
        const w = this.els.form.offsetWidth;
        if (w === this.#width) { return; }
        this.#width = w;
        cancelAnimationFrame(this.#fitFrame);
        this.#fitFrame = requestAnimationFrame(() => this.fit());
      });
      this.#resize.observe(this.els.form);
    }
    this.#receipt = new ReceiptClock({
      describe: (entry, { stalled }) => describeReply(entry, { machineName: this.machineName, stalled }),
      draw: (d) => drawReceipt(this.els.status, 'answer-status reply-status', d),
      say: (text) => { this.els.live.textContent = text; },
      heard: () => drawn(this.els.live),
      delivered: () => holdCheck(this.els.send),
      follow: (fn) => replying.service.watch(replying.hostId, replying.sessionId, fn),
    });
    const { service, hostId, sessionId } = replying;
    this.#unwatch = service.watch(hostId, sessionId, (e) => this.#show(e));
    const saved = this.entry;
    if (saved && !['delivered', 'queued'].includes(saved.outcome)) {
      this.els.input.value = saved.answer.text;
      this.#sent = { request: saved.request, text: saved.answer.text, files: [] };
      this.#show(saved);
    }
    this.#note(saved);
  }

  destroy() {
    this.#lifecycle.abort();
    this.#unwatch?.();
    this.#receipt.destroy();
    clearTimeout(this.#busyTimer);
    this.#phone?.removeEventListener('change', this.#onPhone);
    this.#resize?.disconnect();
    this.#watchFloating(null);
    if (this.#fitFrame) { cancelAnimationFrame(this.#fitFrame); }
    for (const f of this.#files) { if (f.url) { URL.revokeObjectURL(f.url); } }
  }

  #onPhone = () => { this.#sync(); };

  // A phone's box as tall as its words, from one line to six, then it scrolls inside. From 760 the
  // box is as the stylesheet draws it.
  fit() {
    const t = this.els.input;
    const iphone = installedPhone(t.ownerDocument.documentElement);
    this.#fitted = null;
    if (!this.#phone?.matches && !iphone) {
      this.#watchFloating(null);
      t.style.removeProperty('height');
      t.style.removeProperty('min-height');
      t.style.removeProperty('overflow-y');
      this.#fitted = t.value;
      return;
    }
    if (!t.getClientRects().length) { return; }
    this.#fitted = t.value;
    const top = t.scrollTop;
    // No least height at all while measuring, so the words alone decide (not the stylesheet's three lines).
    t.style.minHeight = '0px';
    t.style.height = '0px';
    const full = t.scrollHeight;
    const slot = t.closest('.reply-slot'), conversation = t.closest('.conversation');
    // An installed phone held sideways is short: the box stops where the jump pill above it would meet the session's top.
    const view = t.closest('.session-view');
    this.#watchFloating(iphone ? view : null);
    const floating = [...(view?.querySelectorAll('.jump-latest, .question-waiting') ?? [])].some((el) => !el.hidden && el.getClientRects().length);
    const cover = restingBottom(view?.querySelector('.session-top'));
    const pad = slot ? slot.offsetHeight - t.offsetHeight : 0;
    const room = iphone && slot && conversation
      ? Math.max(44, Math.min(GROW_MAX, conversation.clientHeight - pad))
      : GROW_MAX;
    const rest = globalThis.matchMedia?.(SHORT).matches ? 44 : REST;
    // The short-screen stop only limits growth: the box never goes below its rest for it.
    // The conversation's bottom, not the slot's: the compact footer moves the slot by --fy.
    const max = iphone && slot && conversation && floating
      ? Math.max(Math.min(rest, room), Math.min(room, conversation.getBoundingClientRect().bottom - Math.max(0, cover) - PILL_ROOM - pad))
      : room;
    // Less room than three lines (an installed phone with its keyboard up on a short screen) lowers the least height to it.
    const floor = Math.min(rest, max);
    if (floor < rest) { t.style.minHeight = `${floor}px`; } else { t.style.removeProperty('min-height'); }
    t.style.height = `${Math.max(floor, Math.min(full, max))}px`;
    t.style.overflowY = full > max ? 'auto' : 'hidden';
    t.scrollTop = top;
  }

  // A draft fitted before the jump pill or the question notice appeared is fitted again when they do.
  // Only an installed iPhone limits the box by them, so nothing else watches. The header is watched
  // too: its position (--ty) is written as it hides and comes back.
  #watchFloating(view) {
    if ((view ?? null) === this.#floatView) { return; }
    this.#floatWatch?.disconnect();
    this.#floatWatch = null;
    this.#slideWatch?.abort();
    this.#slideWatch = null;
    this.#floatView = view ?? null;
    if (!view) { return; }
    if (typeof globalThis.MutationObserver !== 'function') { return; }
    this.#floatWatch = new MutationObserver((changes) => {
      if (changes.some((c) => c.target.matches?.('.jump-latest, .question-waiting, .session-top'))) { this.#refit(); }
    });
    this.#floatWatch.observe(view, { attributes: true, attributeFilter: ['hidden', 'class', 'style'], subtree: true });
    // Once the header has slid away, the room it leaves is given back to the draft.
    this.#slideWatch = new AbortController();
    view.addEventListener('transitionend', (e) => { if (e.target.matches?.('.session-top')) { this.#refit(); } }, { signal: this.#slideWatch.signal });
  }

  #refit() {
    cancelAnimationFrame(this.#fitFrame);
    this.#fitFrame = requestAnimationFrame(() => this.fit());
  }

  get text() { return this.els.input.value; }

  #watchComposition(input) {
    input.addEventListener('compositionstart', () => { this.#composing = true; });
    input.addEventListener('compositionend', () => { this.#composing = false; this.#show(this.entry); });
  }

  // An empty value assignment leaves native undo intact in WebKit; a fresh editor does not.
  #clearUndo(keepFocus = true) {
    const old = this.els.input;
    const input = old.cloneNode(true);
    input.value = '';
    for (const event of ['oninput', 'onkeydown', 'onpaste']) { input[event] = old[event]; }
    this.#watchComposition(input);
    this.els.input = input;
    const focused = keepFocus && old === old.ownerDocument.activeElement;
    if (!keepFocus) { old.blur(); }
    old.replaceWith(input);
    if (focused) { input.focus({ preventScroll: true }); }
  }

  // Words put in for the person to read and send, after anything already typed ("Ask main agent
  // to stop it", ui.md §6.3): nothing is sent until Send. What is there is kept as it is, its
  // trailing space or line break too: a reply on its way comes out of the box only while the box
  // still begins with it, so trimmed, a delivered reply would stay to be sent again.
  prefill(text) {
    const input = this.els.input;
    const v = input.value;
    input.value = !v.trim() ? text : /\s$/.test(v) ? `${v}${text}` : `${v} ${text}`;
    this.#clearError();
    this.#sync();
    input.focus();
    input.setSelectionRange(input.value.length, input.value.length);
  }

  // The files waiting to go: { id, name, size, type, resized, large }.
  get files() { return this.#files.map(({ id, name, size, type, resized, large }) => ({ id, name, size, type, resized, large: !!large })); }

  get entry() { const { service, hostId, sessionId } = this.replying; return service.get(hostId, sessionId); }

  #build() {
    const id = this.idBase;
    const e = this.els = {};
    e.input = h('textarea', { id: `${id}-text`, rows: 2, class: 'text-input reply-input', placeholder: 'Message the main agent', 'aria-describedby': `${id}-hint ${id}-bytes ${id}-held` });
    this.#watchComposition(e.input);
    e.input.oninput = (ev) => {
      if (!ev.isComposing && e.input.value === '') { this.#clearUndo(); }
      const slot = () => `${e.status.hidden}|${e.status.className}|${e.status.textContent}`;
      const was = slot();
      const cleared = this.#clearError();
      // The receipt's room is kept from Send until the box is typed in again (ui.md §6.5).
      this.#end('edit');
      if (!e.status.textContent) { e.status.classList.remove('room'); }
      // An error or receipt gone gives its room back to the box, so the box is measured again.
      this.#sync(true, cleared || slot() !== was);
    };
    e.input.onkeydown = (ev) => {
      if (this.#composing || ev.isComposing || ev.keyCode === 229) { return; }
      if (replyReturnSends(ev)) { ev.preventDefault(); this.#send(); }
    };
    // A pasted screenshot or copied file is attached; pasted text is left to the box.
    e.input.onpaste = (ev) => {
      const files = [...(ev.clipboardData?.items ?? [])].filter((i) => i.kind === 'file').map((i) => i.getAsFile()).filter(Boolean);
      if (!files.length || !this.#attach) { return; }
      ev.preventDefault();
      this.#add(files);
    };
    e.bytes = h('span', { class: 'bytes', id: `${id}-bytes`, 'aria-live': 'polite' });
    e.hint = h('p', { class: 'note reply-hint', id: `${id}-hint`, hidden: true }, 'Line breaks are sent as spaces: the session gets your reply as one line.');
    e.held = h('p', { class: 'note warn reply-held', id: `${id}-held`, hidden: true }, 'The session is waiting for an answer to its question. Answer that first, then reply.');
    e.toQuestion = h('button', { type: 'button', class: 'reply-question-link', onclick: () => this.#onGoToQuestion?.() }, 'Go to the question');
    e.error = h('p', { class: 'answer-error reply-error', role: 'alert', hidden: true });
    e.files = h('ul', { class: 'attachments', 'aria-label': 'Attachments', hidden: true });
    e.picker = h('input', { type: 'file', multiple: true, class: 'file-picker', hidden: true, tabindex: '-1', 'aria-hidden': 'true' });
    e.picker.addEventListener('change', () => {
      const files = [...(e.picker.files ?? [])];
      e.picker.value = '';
      this.#add(files);
    });
    // Attach, Urgent, then Send (ui.md §6.5, #10325), with the active shortcut separate from Send's name.
    e.attach = h('button', { type: 'button', class: 'icon-button attach', 'aria-label': 'Attach a file or image', title: 'Attach a file or image', hidden: !this.#attach, onclick: () => e.picker.click() }, icon('paperclip'), h('span', { class: 'attach-label' }, 'Attach'));
    e.send = h('button', { type: 'submit', class: 'button send', 'aria-label': 'Send', title: replyReturnHint() }, designIcon('send', { cls: 'ab-icon-20' }));
    e.resend = h('button', { type: 'button', class: 'button secondary resend', hidden: true, onclick: () => this.#resend() }, 'Try again');
    e.cancel = h('button', { type: 'button', class: 'button secondary cancel', hidden: true, onclick: () => this.#cancel() }, 'Cancel');
    // The receipt's words, and apart from them the line a screen reader hears it on (receipt.js).
    // Normal waits for the running turn; Urgent steers into it. Off again after each send (#6850).
    e.urgent = h('button', { type: 'button', class: 'chip reply-urgent', 'aria-pressed': 'false', onclick: () => toggleUrgent(e.urgent) }, icon('urgent'), h('span', {}, 'Urgent'));
    e.urgentNote = h('p', { class: 'note reply-urgent-note', role: 'status', hidden: true });
    e.status = h('p', { class: 'answer-status reply-status' });
    e.live = receiptLive();
    e.form = h('form', { class: 'reply', novalidate: true, 'aria-labelledby': `${id}-label` },
      h('label', { for: `${id}-text`, class: 'text-label sr-only', id: `${id}-label` }, 'Reply'),
      e.held,
      e.box = h('div', { class: 'reply-box' },
        h('div', { class: 'text-wrap' }, e.input, e.bytes),
        e.files,
        // Under the text on every width, so it has the box's full width: Attach, Urgent, then Send (#10325).
        e.tools = h('div', { class: 'reply-tools' }, e.attach, e.urgent, e.send)),
      e.hint, e.updating = h('p', { class: 'note reply-updating', hidden: true }), e.error,
      h('div', { class: 'answer-actions' }, e.resend, e.cancel),
      e.picker,
      e.urgentNote, e.status, e.live);
    if (installedPhone(e.form.ownerDocument.documentElement)) {
      // Move existing nodes before connection, never while a live region is announcing.
      const notices = e.form.ownerDocument.createDocumentFragment();
      for (const node of [e.hint, e.updating, e.error, e.form.querySelector('.answer-actions'), e.urgentNote, e.status, e.live]) { notices.append(node); }
      e.form.insertBefore(notices, e.box);
    }
    e.form.addEventListener('submit', (ev) => { ev.preventDefault(); this.#send(); });
    // Files dropped on the box, from a desktop.
    e.form.addEventListener('dragover', (ev) => { if (this.#attach && ev.dataTransfer?.types?.includes('Files')) { ev.preventDefault(); } });
    e.form.addEventListener('drop', (ev) => {
      const files = [...(ev.dataTransfer?.files ?? [])];
      if (!files.length || !this.#attach) { return; }
      ev.preventDefault();
      this.#add(files);
    });
    this.element = e.form;
  }

  // The session as it is now: whether it is asking anything, and whether it is working; and
  // whether the machine takes files, and how large through the blob store. offline: why nothing
  // can be sent now (its machine offline, #269), or null; what is in the box stays.
  update(session, { attach = this.#attach, largeMax = this.#largeMax, offline = null } = {}) {
    this.#session = session;
    this.#attach = attach;
    this.#largeMax = largeMax;
    const hold = holdOf(offline);
    this.#offline = hold.text;
    this.#hold = hold;
    // A turn that began since the last update ends the lines that wait for one.
    const turn = session.status === 'working' ? session.statusSince ?? null : null;
    if (turn && this.#turn !== undefined && turn !== this.#turn) { this.#end('turn'); }
    this.#turn = turn;
    // The host sends no word when a queued reply types: each change of status asks it again.
    const status = `${session.status}|${session.statusSince ?? ''}`;
    if (status !== this.#statusSeen) {
      this.#statusSeen = status;
      const { service, hostId, sessionId } = this.replying;
      void service.recheck?.(hostId, sessionId);
    }
    this.#show(this.entry);
  }

  // The line for the reply as it stands ends if `by` is what ends it (ENDED_BY): its words go and
  // its room stays, and the same request is not drawn again.
  #end(by) {
    const entry = this.entry;
    if (!ENDED_BY[endingKey(entry)]?.includes(by) || this.#ended === entry.request) { return; }
    this.#ended = entry.request;
    drawReceipt(this.els.status, 'answer-status reply-status', { key: 'room', text: '', more: null, tone: 'room', line: false });
    this.#onChange?.();
  }

  #held() { return !!this.#session?.question || !!this.#offline; }

  #pending(entry = this.entry) { return this.#claiming || (!!entry && (entry.state === 'sending' || entry.state === 'waiting')); }

  // `typed`: from a keystroke, which alone may leave the box unmeasured (#2736).
  // `freed`: that keystroke also cleared an error or receipt, so the box's room changed.
  #sync(typed = false, freed = false) {
    const e = this.els;
    const text = e.input.value;
    // Bytes counted only once the draft could be near the notice: a keystroke in a short draft encodes nothing.
    const n = draftBytes(text, ReplyLimits.text * 0.75);
    const over = n !== null && n > ReplyLimits.text;
    const words = over && this.#attach ? `${kib(n)}: goes whole as an attached ${LongReply.name}` : n !== null && n > ReplyLimits.text * 0.75 ? `${over ? 'Too long: ' : ''}${kib(n)} of ${ReplyLimits.text / 1024} KiB` : '';
    const hintHidden = !/[\r\n\u2028\u2029]/.test(text);
    // The notice and hint share the slot with the box: either changing changes the room it has.
    const roomStands = e.bytes.textContent === words && e.hint.hidden === hintHidden;
    // Each written only when it changes, so a keystroke in an over-long draft writes none of them.
    if (e.bytes.textContent !== words) { e.bytes.textContent = words; }
    const invalid = over && !this.#attach;
    if (e.bytes.classList.contains('over') !== invalid) { e.bytes.classList.toggle('over', invalid); }
    if (e.input.hasAttribute('aria-invalid') !== invalid) {
      if (invalid) { e.input.setAttribute('aria-invalid', 'true'); } else { e.input.removeAttribute('aria-invalid'); }
    }
    if (e.hint.hidden !== hintHidden) { e.hint.hidden = hintHidden; }
    const held = this.#held();
    const pending = this.#pending();
    const linked = e.toQuestion === e.toQuestion.ownerDocument.activeElement;
    e.held.hidden = !held;
    // Each written only when it changes: rewriting the notice on every update would take a focused
    // "Go to the question" out of the page, and focus with it.
    const say = (words) => { if (e.held.contains(e.toQuestion) || e.held.textContent !== words) { e.held.textContent = words; } };
    if (this.#offline) {
      say(this.#offline);
    } else if (held && this.#session.question.answerAtMachine) {
      say('The session is waiting at the machine for a prompt only it can answer. Answer it there first, then reply.');
    } else if (held && this.#phone?.matches && this.#onGoToQuestion) {
      // A phone's notice is one line, and its link takes the person to the question (ui.md §6.5).
      if (!e.held.contains(e.toQuestion)) {
        e.held.replaceChildren(h('span', { class: 'reply-notice-text' }, 'Answer its question first.'), ' ', e.toQuestion);
      }
    } else if (held) {
      say('The session is waiting for an answer to its question. Answer that first, then reply.');
    }
    e.held.classList.toggle('reply-notice', e.held.contains(e.toQuestion));
    // The offline line takes the place of Attach and Send; focus on one goes to the line (rule 8).
    const offlineLine = this.#hold.offline && !!this.#offline;
    const doc = e.send.ownerDocument;
    const onTools = e.tools.contains(doc.activeElement);
    e.tools.hidden = offlineLine;
    if (offlineLine) { e.held.tabIndex = -1; } else { e.held.removeAttribute('tabindex'); }
    if (offlineLine && onTools) { e.held.focus(); }
    e.form.dataset.hold = this.#hold.updating ? (this.#hold.drawn ? 'drawn' : 'quiet') : 'none';
    // Offline, the words can still be written, to go once it is back; a question would take them.
    e.input.disabled = !!this.#session?.question;
    // Urgent goes with the words: held back by a question, it is no Tab stop (#6850).
    e.urgent.disabled = e.input.disabled;
    // The link gone with the question it led to: focus goes to the words, not the top of the page.
    if (linked && (e.held.hidden || !e.held.contains(e.toQuestion)) && !e.input.disabled) { e.input.focus(); }
    e.attach.hidden = !this.#attach;
    e.attach.disabled = held || pending || this.#files.length + this.#preparing >= AttachmentLimits.perReply;
    for (const b of e.files.querySelectorAll('button.remove')) { b.disabled = pending; }
    // Nothing to send, or held: disable Send and return its focus to the words; #show then
    // blurs an editor emptied by delivery (#1840). On its way, or back after busy: not disabled, which
    // would drop focus to the top of the page (#369); #send does nothing meanwhile, and the
    // service sends one request per reply whatever is pressed.
    const off = held || this.#preparing > 0 || (text.trim() === '' && this.#files.length === 0);
    if (off && e.send === e.send.ownerDocument.activeElement && !e.input.disabled) { e.input.focus(); }
    e.send.disabled = off;
    if (!off && (pending || this.#busyTimer || this.#hold.updating)) { e.send.setAttribute('aria-disabled', 'true'); } else { e.send.removeAttribute('aria-disabled'); }
    if (!this.#hold.updating) { e.updating.hidden = true; e.updating.textContent = ''; }
    e.resend.disabled = !!this.#offline;
    // A keystroke that only added words to a phone's measured box, with the box still holding them
    // (or already scrolling at its tallest), leaves its height as it is: no zero-height measure and
    // no restyle, though reading its scroll and client heights may still lay the box out. Off a
    // phone fit() only clears styles, which costs nothing.
    const t = e.input;
    const holds = typed && !freed && roomStands && t.style.height !== '' && fitStands(this.#fitted, text)
      && (t.style.overflowY === 'auto' || t.scrollHeight <= t.clientHeight);
    if (!holds) { this.fit(); } else { this.#fitted = text; }
    this.#onChange?.();
  }

  #clearError() {
    if (this.els.error.hidden) { return false; }
    this.els.error.hidden = true;
    this.els.error.textContent = '';
    return true;
  }

  #error(text) {
    this.els.error.textContent = text;
    this.els.error.hidden = false;
  }

  // Reads picked, pasted or dropped files, and shows each as a chip once it is ready. None while
  // its machine is offline: nothing is attached to a session that may have gone.
  async #add(files) {
    if (this.#offline) { return; }
    this.#clearError();
    const room = AttachmentLimits.perReply - this.#files.length - this.#preparing;
    if (files.length > room) {
      this.#error(`A reply carries at most ${AttachmentLimits.perReply} attachments.`);
      files = files.slice(0, Math.max(0, room));
    }
    const problems = [];
    this.#preparing += files.length;
    this.#sync();
    this.#show(this.entry);
    for (const file of files) {
      try {
        const prepared = await prepareAttachment(file, { uuid: this.uuid, largeMax: this.#largeMax });
        if (prepared.image && SHOWN.test(prepared.type) && prepared.size <= THUMBNAIL_MAX) { prepared.url = URL.createObjectURL(new Blob([prepared.bytes], { type: prepared.type })); }
        this.#files.push(prepared);
        this.#filesChanged();
      } catch (err) {
        problems.push(`Couldn't attach ${file.name || 'that'}: ${err?.message ?? err}.`);
      } finally {
        this.#preparing--;
      }
    }
    if (problems.length) { this.#error(problems.join(' ')); }
    this.#renderFiles();
    this.#show(this.entry);
  }

  #remove(file) {
    const i = this.#files.indexOf(file);
    if (i < 0 || this.#pending()) { return; }
    this.#files.splice(i, 1);
    this.#filesChanged();
    if (file.url) { URL.revokeObjectURL(file.url); }
    // Sent to the machine before (with a reply that was refused, say): it can let it go now,
    // and a blob uploaded for it can go from the store.
    if (file.offered || file.blob) { this.replying.service.discard?.(this.replying.hostId, file.id, file.blob?.id ?? null); }
    this.#renderFiles();
    this.#show(this.entry);
    this.els.input.focus();
  }

  #filesChanged() {
    const entry = this.entry;
    if (entry?.state === 'failed') { this.#edited = entry.request; }
  }

  #renderFiles() {
    const e = this.els;
    e.files.replaceChildren(...this.#files.map((f) => {
      const preview = f.url
        ? h('img', { class: 'attachment-thumb', src: f.url, alt: '' })
        : h('span', { class: 'attachment-thumb file' }, icon('file'));
      // A thumbnail this browser can't draw (HEIC outside Safari) shows as a file instead.
      if (f.url) { preview.addEventListener('error', () => preview.replaceWith(h('span', { class: 'attachment-thumb file' }, icon('file'))), { once: true }); }
      return h('li', { class: 'attachment', dataset: { id: f.id }, title: f.name },
        preview,
        h('span', { class: 'attachment-name' }, f.name),
        h('span', { class: 'attachment-size' }, `${describeSize(f.size)}${f.resized ? ' · made smaller' : ''}`),
        h('button', { type: 'button', class: 'remove', 'aria-label': `Remove ${f.name}`, onclick: () => this.#remove(f) }, '×'));
    }));
    e.files.hidden = this.#files.length === 0;
  }

  async #send() {
    if (this.#composing) { return; }
    if (this.#hold.updating && !this.#held() && !this.#pending() && !this.#busyTimer && this.#preparing === 0 && (this.els.input.value.trim() !== '' || this.#files.length > 0)) {
      this.els.updating.textContent = UPDATING;
      this.els.updating.hidden = false;
      return;
    }
    if (this.#held() || this.#pending() || this.#busyTimer || this.#preparing > 0) { return; }
    const text = this.els.input.value;
    const files = [...this.#files];
    const { service, hostId, sessionId } = this.replying;
    // Owner u69: text over the limit, to a session that takes files, goes whole as reply.md.
    let body = text;
    let hidden = null;
    if (this.#attach && utf8Bytes(text) > ReplyLimits.text) {
      let long;
      try { long = await longReply(text, { files: files.length, uuid: this.uuid, largeMax: this.#largeMax }); }
      catch (error) { this.#error(error.message); this.els.input.focus(); return; }
      // The box or its files changed while it was read: send what it holds now, next press.
      if (this.els.input.value !== text || this.#files.length !== files.length || this.#files.some((f, i) => f !== files[i]) || this.#held() || this.#pending() || this.#busyTimer || this.#preparing > 0) { return; }
      body = long.text;
      hidden = long.file;
      if (hidden) { files.push(hidden); }
    }
    // Checked as it will be sent, mode and all, with a stand-in request the length of a real one.
    const mode = replyMode(this.els.urgent);
    const problem = checkReply(replyRequest({ sessionId, request: '00000000-0000-4000-8000-000000000000', text: body, attachments: files, mode }));
    if (problem) {
      this.#error(`${capitalise(problem)}.`);
      this.els.input.focus();
      return;
    }
    this.#clearError();
    const old = this.#longFile;
    if (old && (old.offered || old.blob)) { service.discard?.(hostId, old.id, old.blob?.id ?? null); }
    this.#longFile = hidden;
    for (const f of files) { f.offered = true; }
    let entry;
    const sentText = replyRequest({ sessionId, request: '', text: body }).text;
    this.#claiming = true;
    this.#sync();
    try { entry = await service.submit({ hostId, sessionId, text: sentText, attachments: files, mode }); }
    catch (error) { this.#error(error.message); return; }
    finally { this.#claiming = false; this.#sync(); }
    // Refused unsent: its machine takes nothing now.
    if (!entry) { for (const f of files) { f.offered = false; } return; }
    setUrgent(this.els.urgent, false);
    this.els.urgentNote.hidden = true;
    this.#sent = { request: entry.request, text: entry.answer.text === sentText ? text : entry.answer.text, files: entry.answer.attachments };
    this.#show(this.entry);
    if (!this.#lifecycle.signal.aborted) { this.#onSend?.(); }
  }

  #cancel() {
    const { service, hostId, sessionId } = this.replying;
    service.cancel?.(hostId, sessionId);
  }

  async #resend() {
    if (this.entry?.request === this.#edited || this.#offline) { return; }
    const previous = this.entry;
    const { service, hostId, sessionId } = this.replying;
    try {
      const entry = await service.resend(hostId, sessionId);
      if (entry && this.#sent) { this.#sent = { request: entry.request, text: entry.answer.text === previous.answer.text ? this.#sent.text : entry.answer.text, files: entry.answer.attachments }; }
      this.#show(this.entry);
    } catch (error) { this.#error(error.message); }
  }

  // The note under an accepted reply comes from the entry, the mode it went with, so a rebuilt box
  // shows it too (Q12 on #9990). It is a live region, so only changed words are written.
  #note(entry) {
    if (entry?.state !== 'done' || !['delivered', 'queued'].includes(entry.outcome)) { return; }
    const text = urgentNote(entry.detail, entry.answer?.mode === 'steer');
    if (this.els.urgentNote.textContent !== text) { this.els.urgentNote.textContent = text; }
    this.els.urgentNote.hidden = !text;
  }

  #show(entry) {
    const e = this.els;
    let cleared = false;
    this.#note(entry);
    if (entry?.state === 'done' && this.#sent?.request === entry.request) {
      const accepted = ['delivered', 'queued'].includes(entry.outcome);
      if (accepted) {
        this.#onMode?.({ text: typedForm(entry.answer.text), mark: sentMark(entry.detail) });
        // Accepted: what went comes out of the box, and only that. Anything typed while it was
        // on its way stays; a box no longer beginning with it has been rewritten, and is kept.
        const value = e.input.value;
        if (!this.#composing && value.startsWith(this.#sent.text)) {
          e.input.value = value.slice(this.#sent.text.length).replace(/^\s+/, '');
          cleared = value !== e.input.value && e.input.value === '';
        }
        for (const f of this.#sent.files) { if (f.url) { URL.revokeObjectURL(f.url); } }
        this.#files = this.#files.filter((f) => !this.#sent.files.includes(f));
        if (this.#sent.files.includes(this.#longFile)) { this.#longFile = null; }
        this.#renderFiles();
      } else if (entry.outcome === 'unconfirmed') {
        // The files went with it, and the machine has let them go (and deleted any blob): sent
        // again, they are new.
        for (const f of this.#sent.files) { f.id = this.uuid(); f.offered = false; f.blob = null; }
        this.#renderFiles();
      }
      // compositionend finishes accepted text cleanup without interrupting the live editor.
      if (!accepted || !this.#composing) { this.#sent = null; }
    }
    // A queued reply the host then says it did not type: its words come back into an empty box. Unconfirmed may yet be typed, so not that.
    if (entry?.state === 'done' && entry.request === this.#queued && ['refused', 'stale'].includes(entry.outcome) && !e.input.value) {
      e.input.value = entry.answer.text;
    }
    this.#queued = entry?.state === 'done' && entry.outcome === 'queued' ? entry.request : null;
    e.form.dataset.reply = entry ? (entry.state === 'done' ? (OUTCOME_TEXT[entry.outcome] ? entry.outcome : 'unconfirmed') : entry.state) : 'none';
    // Send acknowledged (ui.md §5.3): each new state of the reply rises into place (receipt.js).
    // Files still being read, with nothing on its way, say so instead.
    const reading = this.#preparing > 0 && !this.#pending(entry);
    // A line that has ended (#end) is not drawn again.
    if (reading || entry?.request !== this.#ended) { this.#receipt.show(reading ? null : entry); }
    if (reading) {
      drawReceipt(e.status, 'answer-status reply-status', { key: 'reading', text: 'Reading the attachment…', more: null, tone: 'progress', line: true });
      // Its words are drawn, not said (the line isn't live): the live line says it once, as it starts.
      if (!this.#reading) { e.live.textContent = 'Reading the attachment'; }
    } else if (this.#reading && (!entry || entry.request === this.#ended)) {
      // Reading is over: its line goes, and an outcome line that had ended stays ended (its room stays).
      drawReceipt(e.status, 'answer-status reply-status', entry ? { key: 'room', text: '', more: null, tone: 'room', line: false } : null);
    }
    this.#reading = reading;
    // Send is busy (ui.md §9), not the form: the receipt's live region is in it, and a reader may
    // hold back what a busy region says until it is done.
    e.send.setAttribute('aria-busy', reading || this.#pending(entry) ? 'true' : 'false');
    // A reply sent during the last one's check: the check goes at once, so the new one never looks delivered.
    if (reading || this.#pending(entry)) { dropCheck(e.send); }
    // Held on this device for a machine that isn't connected: Send's ring stands still.
    e.send.classList.toggle('still', entry?.state === 'waiting' && entry.reason === 'not connected');
    e.resend.hidden = entry?.state !== 'failed' || entry.request === this.#edited || entry.reason === CANCELLED;
    const { service, hostId, sessionId } = this.replying;
    e.cancel.hidden = !(entry?.state === 'sending' && service.cancellable?.(hostId, sessionId));
    if (entry?.state === 'done' && entry.outcome === 'busy' && !this.#busyTimer && this.#busyFor !== entry.request) {
      this.#busyFor = entry.request;
      this.#busyTimer = setTimeout(() => { this.#busyTimer = null; this.#end('pause'); this.#sync(); }, REPLY_BUSY_PAUSE_MS);
    }
    this.#sync();
    if (cleared) { this.#clearUndo(false); }
  }
}
