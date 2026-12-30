import { h } from './dom.js';
import { HistoryView, shownParts } from './history-view.js';
import { awayFrom } from './jump-latest.js';

export const BOTTOM_TOLERANCE_PX = 4;
const replied = (t) => shownParts(t).some((p) => p.kind === 'response' && p.text);
const JUMP_LIMIT_MS = 1500;
const streamedTurns = new WeakMap();

// A history page may lag the live words of the current deferred turn.
export function streamedTurn(turn) {
  const cached = streamedTurns.get(turn);
  if (cached) { return cached; }
  const text = turn.live?.response;
  const at = turn.parts.findLastIndex((p) => p.kind === 'response' && p.text);
  const last = turn.parts[at];
  const continuation = last && !turn.parts.slice(at + 1).some((p) => p.kind === 'question');
  if (!text || text === last?.text || (continuation && last.text.startsWith(text))) { return turn; }
  const parts = [...turn.parts];
  const response = { kind: 'response', text, truncated: turn.live.responseTruncated === true };
  if (continuation && text.startsWith(last.text)) {
    parts[at] = { ...last, ...response };
  } else {
    parts.push(response);
  }
  const drawn = { ...turn, parts };
  streamedTurns.set(turn, drawn);
  return drawn;
}

// Content changes and our own scrolls cannot change the person's follow state.
export class ScrollFollow {
  following = true;
  #top = 0;
  #max = 0;
  #client = 0;
  #told = { away: false, count: 0 };
  #app = null;
  #jump = null;
  #listeners = new AbortController();
  #observer;
  #observed = new Set();
  #sizes = new WeakMap();
  shown = null;
  #latest = null;
  #pending = new Set();
  #tail = null;
  #rendered = null;
  #unreadButton = null;
  #unreadAnchor = null;
  #unreadMarker = null;
  #unreadTurns = [];
  #knownTurns = new Set();
  #repliedTurns = new Set();
  #lateReplies = new Set();
  #unreadAnnounce = null;
  #announcedTurns = new Set();
  #announceTimer = null;
  #announceReady = false;

  constructor(element, { input = element, content = () => element.children, scroll = (fn) => fn(), visible = () => element.getClientRects().length > 0, canFollow = () => true, canDefer = () => true, onFollow = () => {}, onPosition = () => {}, onUnread = () => {}, openTools = null } = {}) {
    Object.assign(this, { element, input, content, scroll, visible, canFollow, canDefer, onFollow, onPosition, onUnread, openTools });
    const { signal } = this.#listeners;
    element.addEventListener('scroll', () => this.read(), { signal, passive: true });
    for (const type of ['wheel', 'touchstart', 'touchmove', 'pointerdown', 'keydown']) {
      input.addEventListener(type, () => { if (this.#app) { this.#app.active = false; } }, { signal, passive: true, capture: true });
    }
    element.addEventListener('scrollend', () => { if (this.#app) { this.#app.active = false; } this.remember(); }, { signal });
    const win = element.ownerDocument.defaultView;
    if (typeof win.ResizeObserver === 'function') {
      this.#observer = new win.ResizeObserver((entries) => this.changed(entries));
      this.#observer.observe(element);
      this.#observe();
    }
    this.remember();
  }

  remember() {
    const client = this.element.clientHeight;
    this.#top = this.element.scrollTop;
    this.#max = this.element.scrollHeight - client;
    this.#client = client;
    this.#tell();
  }

  get away() { return !this.following && awayFrom({ top: this.#top, max: this.#max, client: this.#client }); }
  get newCount() { return this.#pending.size; }

  #tell() {
    if (!this.#client) { return; }
    const state = { away: this.away, count: this.#pending.size };
    if (state.away === this.#told.away && state.count === this.#told.count) { return; }
    this.#told = state;
    this.onPosition(state);
  }

  get reading() { return this.following && this.#max - this.#top <= BOTTOM_TOLERANCE_PX; }
  get canPin() { return this.following && !this.#app?.active && this.canFollow(this.#app !== null); }

  #observe() {
    if (!this.#observer) { return; }
    const next = new Set(this.content());
    const removed = [...this.#observed].filter((el) => !next.has(el));
    let replaced = removed.reduce((sum, el) => sum + (this.#sizes.get(el) ?? 0), 0);
    for (const el of removed) { this.#observer.unobserve(el); }
    const visible = this.visible();
    for (const el of next) {
      // Initial layout is not growth; replacements retain the removed content's measurement.
      if (visible && !this.#sizes.has(el)) {
        const height = el.getBoundingClientRect().height;
        this.#sizes.set(el, removed.length ? Math.min(height, replaced) : height);
        replaced = Math.max(0, replaced - height);
      }
      if (!this.#observed.has(el)) { this.#observer.observe(el, { box: 'border-box' }); }
    }
    this.#observed = next;
  }

  read() {
    const el = this.element;
    // Hidden, the position is the one last remembered: asking the element would lay it out.
    if (!this.visible()) { return this.#top; }
    const max = el.scrollHeight - el.clientHeight;
    // A changed extent is layout, not input. App writes have already recorded their position.
    const wasFollowing = this.following;
    if (!this.#app?.active && el.scrollTop !== this.#top && max === this.#max) {
      this.following = max - el.scrollTop <= BOTTOM_TOLERANCE_PX;
      this.#app = null;
    }
    this.remember();
    if (!wasFollowing && this.following && this.#latest) {
      this.#rejoin();
    }
    return el.scrollTop;
  }

  jump(behavior = 'auto', onMove = () => {}) {
    if (this.#listeners.signal.aborted) { return; }
    const el = this.element;
    this.following = true;
    this.resume();
    const ended = new AbortController();
    let release = () => {};
    const done = () => { ended.abort(); release(); if (this.#jump === done) { this.#jump = null; } };
    this.#listeners.signal.addEventListener('abort', done, { signal: ended.signal, once: true });
    onMove();
    this.scroll(() => {
      release = this.appScroll(() => {
        if (this.#pending.size || this.#lateReplies.size) { this.#rejoin(); }
        el.scrollTo({ top: Math.max(0, el.scrollHeight - el.clientHeight), behavior });
      }, false);
    });
    this.#jump = done;
    const finish = () => {
      if (ended.signal.aborted || this.#jump !== done) { return; }
      this.following = true;
      if (this.#pending.size || this.#lateReplies.size) { this.#rejoin(); }
      if (ended.signal.aborted) { return; }
      done();
      this.scroll(() => { el.scrollTop = Math.max(0, el.scrollHeight - el.clientHeight); });
      this.after(false);
      onMove();
    };
    const atEnd = () => el.scrollHeight - el.clientHeight - el.scrollTop <= BOTTOM_TOLERANCE_PX;
    if (atEnd()) { finish(); return; }
    const { signal } = ended;
    el.addEventListener('scroll', () => { onMove(); if (atEnd()) { finish(); } }, { signal });
    el.addEventListener('scrollend', finish, { signal });
    const limit = setTimeout(finish, JUMP_LIMIT_MS);
    signal.addEventListener('abort', () => clearTimeout(limit));
    for (const type of ['wheel', 'touchstart', 'touchmove', 'pointerdown', 'keydown']) {
      (this.input ?? el).addEventListener(type, () => { done(); this.following = atEnd(); this.remember(); }, { signal, capture: true, passive: true });
    }
  }

  // Choosing a cached session starts at its latest, not at the previous reading position.
  open() {
    this.following = true;
    this.resume();
    if (this.#pending.size || this.#lateReplies.size) { this.#rejoin(); } else { this.after(); }
  }

  #rejoin() {
    this.#pending.clear();
    this.#clearUnread();
    this.#tell();
    this.shown = this.#latest;
    // A row opened in the tail is opened in the main view too (shared openTools); its focus moves there.
    const focused = this.#tail?.root.ownerDocument.activeElement;
    const toolKey = this.#tail?.root.contains(focused) && focused.classList.contains('history-tool-toggle') ? focused.dataset.toolKey : undefined;
    this.onFollow();
    if (this.#tail) {
      this.#observer?.unobserve(this.#tail.root);
      this.#tail.view.dispose();
      this.#tail.root.remove();
    }
    this.#tail = null;
    if (toolKey !== undefined) {
      // The latest turn may be drawn live, not as history: with no row to take it, focus stays in the conversation.
      const next = [...this.element.querySelectorAll('.history-tool-toggle')].find((b) => b.dataset.toolKey === toolKey);
      if (!next) { this.element.tabIndex = -1; }
      (next ?? this.element).focus({ preventScroll: true });
    }
    this.after();
  }

  display(session) {
    this.#latest = session;
    if (this.following || !this.shown?.activity.turn || !session.activity.turn || (!this.#pending.size && !this.canDefer())) {
      this.shown = session;
    } else if (session.activity.turn !== this.shown.activity.turn) {
      this.#pending.add(session.activity.turn);
      this.#tell();
    } else {
      this.shown = session;
    }
    return this.shown;
  }

  // Keep the already visible exchange in its live DOM; append subsequent turns below it.
  snapshot(snapshot, inline) {
    const id = this.shown?.activity.turn;
    const held = snapshot.turns.findIndex((t) => t.id === id);
    if (!this.following && held >= 0 && this.#knownTurns.size) {
      // Carried notices have their own id without advancing activity.turn.
      for (const t of snapshot.turns.slice(held + 1)) {
        if (!this.#knownTurns.has(t.id)) { this.#pending.add(t.id); }
        // Drawn before the scroll back with no reply yet: its first reply is unread where it is.
        else if (!this.#pending.has(t.id) && !this.#repliedTurns.has(t.id) && replied(t)) { this.#lateReplies.add(t.id); }
      }
    }
    this.#knownTurns = new Set(snapshot.turns.map((t) => t.id));
    this.#repliedTurns = new Set(snapshot.turns.filter(replied).map((t) => t.id));
    // The held turn is kept as drawn only once activity has moved past it; until then it is still the live turn.
    if (!this.#pending.size || this.#rendered?.id !== id || this.#latest?.activity.turn === id) {
      this.#rendered = { id, turn: snapshot.turns.find((t) => t.id === id) };
    }
    const head = !this.#pending.size ? snapshot.turns : snapshot.turns.flatMap((t) => t.id === id ? (this.#rendered.turn ? [this.#rendered.turn] : []) : [t]);
    const late = snapshot.turns.filter((t) => this.#lateReplies.has(t.id));
    if (!this.#pending.size) {
      if (this.#lateReplies.size) { this.#unreadTurns = late; this.#drawUnread(); }
      return { ...snapshot, turns: head };
    }
    if (!this.#tail) {
      const view = new HistoryView({ openTools: this.openTools ?? undefined });
      this.#tail = { view, root: h('div', { class: 'stream' }, view.element) };
      this.#tail.root.style.marginBlockStart = 'var(--ab-space-6)';
      this.element.append(this.#tail.root);
    }
    const turns = snapshot.turns.filter((t) => this.#pending.has(t.id)).map(streamedTurn);
    this.#tail.view.render({ ...snapshot, turns }, null, inline);
    // Late replies were known before any turn the tail holds, so they come first in transcript order.
    this.#unreadTurns = [...late, ...turns.filter(replied)];
    this.#tail.view.onSettled = () => this.#drawUnread();
    this.#drawUnread();
    return { ...snapshot, turns: head.filter((t) => !this.#pending.has(t.id)) };
  }

  #drawUnread() {
    this.#unreadMarker?.removeAttribute('data-first-unread');
    this.#unreadMarker = null;
    if (!this.#unreadTurns.length) { this.#clearUnread(); return; }
    const id = this.#unreadTurns[0].id;
    this.#unreadMarker = [...this.element.querySelectorAll('.history-turn')].find((el) => el.dataset.turn === id) ?? null;
    this.#unreadMarker?.setAttribute('data-first-unread', '');
    if (!this.#unreadButton) {
      this.#unreadButton = h('button', { type: 'button', class: 'history-load conversation-unread', onclick: () => {
        const target = this.#unreadMarker;
        if (!target) { return; }
        // Keep the held live exchange: rejoining here would jump past the first unread answer.
        // #9101 review: a prompt taller than the scroller would leave the answer below it, so the reply is what is shown.
        const reply = target.querySelector('.history-reply') ?? target;
        this.appScroll(() => this.scroll(() => reply.scrollIntoView({ block: 'start', behavior: 'instant' })))();
      } });
      // Right under the scroller: from 760 the reply area is in flow below it, and the button stays over the transcript.
      this.#unreadAnnounce = h('span', { class: 'sr-only conversation-unread-announce', role: 'status', 'aria-live': 'polite', 'aria-atomic': 'true' });
      this.#announceReady = false;
      this.#unreadAnchor = h('div', { class: 'conversation-unread-anchor' }, this.#unreadAnnounce, this.#unreadButton);
      this.element.after(this.#unreadAnchor);
    }
    this.#unreadButton.textContent = `${this.#unreadTurns.length} new \u00b7 Jump to first unread`;
    this.#unreadButton.disabled = !this.#unreadMarker;
    const fresh = this.#unreadTurns.filter((t) => !this.#announcedTurns.has(t.id));
    if (fresh.length) {
      for (const t of fresh) { this.#announcedTurns.add(t.id); }
      this.#say(fresh);
    }
    this.onUnread(this.#unreadButton);
  }

  // Any owner reply in the batch is the one worth naming.
  #announcement(turns) {
    const automatic = turns.every((t) => ['scheduled', 'notification'].includes(t.kind) || ['schedule', 'notification'].includes(t.prompt?.from));
    const count = this.#unreadTurns.length;
    return `${automatic ? 'Scheduled run replied' : 'New reply'}. ${count} new ${count === 1 ? 'reply' : 'replies'}.`;
  }

  // A live region filled as it is inserted can be taken for its first content and not said (receipt.js): a new one
  // takes its words a moment after it is in, built then from every reply unread so a later snapshot can't drop an owner's.
  #say(fresh) {
    const line = this.#unreadAnnounce;
    if (this.#announceReady) { line.textContent = this.#announcement(fresh); return; }
    clearTimeout(this.#announceTimer);
    this.#announceTimer = setTimeout(() => {
      this.#announceTimer = null;
      this.#announceReady = true;
      line.textContent = this.#announcement(this.#unreadTurns);
    }, 100);
  }

  #clearUnread() {
    clearTimeout(this.#announceTimer);
    this.#announceTimer = null;
    this.#unreadMarker?.removeAttribute('data-first-unread');
    this.#unreadMarker = null;
    const shown = !!this.#unreadAnchor;
    this.#unreadAnchor?.remove();
    this.#unreadAnchor = null;
    this.#unreadButton = null;
    this.#unreadAnnounce = null;
    this.#unreadTurns = [];
    this.#lateReplies.clear();
    this.#announcedTurns.clear();
    if (shown) { this.onUnread(null); }
  }

  get questionHost() { return this.#pending.size ? this.#tail?.root : null; }
  get hosted() { return this.#pending.size > 0 && this.#tail?.view.hosted; }
  get deferred() { return this.#pending.size > 0; }

  place(slot, host) {
    if (slot.parentNode === host) { return; }
    const focused = slot.ownerDocument.activeElement;
    const held = slot.contains(focused) ? focused : null;
    const caret = held && typeof held.selectionStart === 'number' ? [held.selectionStart, held.selectionEnd, held.selectionDirection ?? 'none'] : null;
    host.append(slot);
    if (held?.isConnected && held.getClientRects().length) {
      held.focus({ preventScroll: true });
      if (caret) { held.setSelectionRange(...caret); }
    }
  }

  after(arrived = true) {
    if (!this.visible()) { return; }
    this.#observe();
    if (this.#app?.active) { return; }
    if (arrived && this.canPin) {
      const to = this.element.scrollHeight;
      if (this.element.scrollTop !== Math.max(0, to - this.element.clientHeight)) {
        this.scroll(() => { this.element.scrollTop = to; });
      }
    }
    this.remember();
  }

  changed(entries) {
    if (!this.visible()) { return; }
    let grew = false;
    for (const { target, contentRect, borderBoxSize } of entries) {
      if (!this.#observed.has(target)) { continue; }
      const height = borderBoxSize?.[0]?.blockSize ?? contentRect.height;
      grew ||= height > (this.#sizes.get(target) ?? 0);
      this.#sizes.set(target, height);
    }
    this.read();
    if (this.following && grew) { this.after(); }
  }

  // A deliberate reveal (for example a question) is not the person's scroll input.
  appScroll(change, protect = true) {
    this.#jump?.();
    const hold = this.#app = { active: true };
    change();
    this.remember();
    return () => {
      if (this.#app !== hold) { return; }
      hold.active = false;
      if (!protect) { this.#app = null; }
      this.remember();
    };
  }

  resume() { this.#app = null; this.remember(); }

  dispose() {
    this.#clearUnread();
    this.#listeners.abort();
    this.#observer?.disconnect();
    this.#tail?.view.dispose();
  }
}
