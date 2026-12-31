// The two lists on screen: online machines, and the sessions of the machines shown.
import { h, icon } from './dom.js';
import { matchesSessionId } from '../session-id-search.js';
import { ALL } from '../host-session.js';
import { SessionCard } from './session-card.js';
import { RowMenu } from './row-menu.js';
import { splitTabs } from './machine-tab-fit.js';
import { SessionOrder } from '../session-order.js';
import { RecentOrder } from '../recent-order.js';
import { ReadDwell } from '../read-dwell.js';
import { ago } from './time.js';
import { isPageHidden, whileVisible } from './ticker.js';
import { ease, enter, flip, leave, seen, select as showSelection, slide } from './motion.js';
import { updateLine, updateDetails, lastLine, checkHeld, canCheck, canInstall, canUpdateNow, updateNowReason, RESTARTING } from '../update.js';
import { openUpdateNowSheet } from './update-now-sheet.js';
import { signInDevicesLines } from '../signin-devices.js';
import { BRAND } from '../brand.js';
import { sessionStatus } from '../status.js';
import { glyph } from './glyph.js';
import { loadBars } from '../load-bars.js';
import { displayName } from '../protocol.js';

const LONG_PRESS_MS = 500;
// A finger that moves further than this is scrolling, not pressing.
const LONG_PRESS_SLOP = 10;
const titleOf = (card) => displayName(card.session);
// What the list draws besides rows, by names no session's key (machine, newline, id) can be.
const HEAD = { pinned: '\0pinned', sessions: '\0sessions', editor: '\0editor', ended: '\0ended', group: '\0group\n' };

// Keeps one row per session, from every machine shown, in the person's order (session-order.js):
// Pinned, then the rest, then an Ended group (ui.md §6.1); and each session's view in the session
// pane, the selected one shown (./session-card.js). Both are updated in place so an open
// disclosure, scroll position or focus survives an upsert. Most recent batches activity moves; a
// session is its machine's: two machines may each have a session of the same id, and each acts
// only on its own machine.
//
// In Your order, rows move only when the person moves them: Alt+Up/Down, a drag by the handle that
// shows on hover, or the row menu (a long press on a phone, a right-click, Shift+F10). Up and
// Down alone go from row to row.
export class SessionListView {
  #cards = new Map();
  #scheduled = false;
  #menu = new RowMenu();
  #heads = {};
  #groups = new Map();
  #groupEditor = null;
  #groupMenu = null;
  #groupLeaving = null;
  #ended = null;
  #press = null;
  #swallowClick = false;
  #selected = null;
  #grab = null;
  #held = false;
  // The row a mouse or pen is dragging: a redraw waits for the drop, as for a grab (#9544 review).
  #dragging = null;
  // Drawn once: what comes after is news, and may move.
  #drawn = false;
  #motionRow = null;
  #recent = new RecentOrder();
  #recentTimer = null;
  #scrollTimer = null;
  #recentHolds = new Set();
  // Called when the list goes quiet again; roamed order waits for that (session-order-roaming.md §6).
  onQuiet = null;
  #recentFocus = null;
  #recentListeners = new AbortController();
  #needsSeen = new Set();
  // What the list showed, in order, when last drawn: a redraw that shows the same (most of them,
  // as a session streams) measures nothing (#7703 P12). A row that changed height in it is seen
  // after layout, where nothing is laid out again to learn so: what is below it eases aside then.
  #keys = null;
  #heights = new WeakMap();
  #rows = typeof ResizeObserver === 'function' ? new ResizeObserver((entries) => this.#resized(entries)) : null;
  // A redraw that measured nothing waits for its frame; one that flipped owns its frame.
  #quiet = false;
  #owned = false;

  get drawn() { return this.#drawn; }

  // sessions: { list() -> [{ hostId, session }], onChange } (HostSession.sessions).
  // fetchDetail(hostId, id) -> Promise<Session|null>; fetchDelegate(hostId, id, agent) ->
  // Promise<Subagent|null>, one delegate's own words; machine(hostId) -> { name, show }: what to
  // call the machine, and whether its rows say so (with every machine shown). machineNameOf(id) ->
  // any known machine's name, or null: an agent's prompt names the machine it came from.
  // answering(hostId) -> { service, replies, stops, hostId, capabilities, readOnly } | null.
  // order: the person's order (SessionOrder). shows(hostId): whether a machine is shown.
  // settled(hostId): whether a machine has sent its whole list yet. views: where the sessions'
  // views go (the session pane). layout() -> { inspector }: whether the inspector is a pane now.
  // viewing() -> whether the selected session's view is on screen (on a phone, only once pushed).
  // stale(hostId) -> why a machine's sessions can't be acted on now ({ reason, since }), or null.
  // heading() -> the list's heading, where focus goes when a session that had it ends with no
  // row left to take it.
  // history: the HistoryStore the cards draw their earlier conversation from, or null.
  constructor(container, sessions, { history = null, fetchDetail, fetchDelegate = null, machine = () => ({ name: '', show: false }), machineNameOf = () => null, answering = () => null, order = new SessionOrder(), shows = () => true, settled = () => true, views = null, layout = () => ({ inspector: false }), viewing = () => true, stale = () => null, heading = () => null, awake = () => globalThis.document?.hasFocus?.() !== false, showEmptyGroups = () => true, timers = null } = {}) {
    Object.assign(this, { container, sessions, history, fetchDetail, fetchDelegate, machine, machineNameOf, answering, order, shows, settled, layout, viewing, stale, heading, awake, showEmptyGroups });
    // A session is read once open, visible and focused for about a second (session-order-roaming.md section 8).
    this.dwell = new ReadDwell({ mark: (key, at) => { this.order.markSeen(key, at); this.render(); }, timers });
    this.#menu.onClose = () => this.#quieted();
    for (const [target, event] of [[globalThis.window, 'focus'], [globalThis.window, 'blur'], [globalThis.document, 'visibilitychange']]) { target?.addEventListener?.(event, () => this.schedule()); }
    this.views = views ?? h('div');
    sessions.onChange((change) => {
      this.order.observe(change);
      if (change?.type === 'synced' && change.hostId) {
        this.order.synced(change.hostId, new Set(sessions.list().filter((e) => e.hostId === change.hostId).map((e) => e.session.id)));
      }
      this.schedule();
    });
    // Relative times move on without any event from the host, while anyone can see them.
    this.ticker = whileVisible(() => { for (const c of this.#cards.values()) { c.refreshTimes(); } }, 15000);
    // What a move did, said to a screen reader.
    this.said = h('p', { class: 'sr-only', role: 'status', 'aria-live': 'polite' });
    container.after(this.said);
    this.#listen();
    this.#listenRecent();
  }

  static key(hostId, id) { return `${hostId}\n${id}`; }

  // Bursts of events (a snapshot is one upsert per session) render once.
  schedule() {
    if (this.#scheduled) { return; }
    this.#scheduled = true;
    queueMicrotask(() => { this.#scheduled = false; this.render(); });
  }

  setSort(sort) {
    this.order.setSort(sort);
    this.render();
  }

  // What search narrows the list to (the app bar's search, ui.md §7): a session whose title,
  // repository, branch, folder, agent or machine has it. While it narrows, rows don't move: a
  // move among the rows shown would also pass rows hidden between them.
  setFilter(query) {
    const q = String(query ?? '').trim().toLowerCase();
    if (q === this.filter) { return; }
    this.filter = q;
    this.render();
  }

  filter = '';
  needsOnly = false;

  setNeedsOnly(on) {
    this.needsOnly = !!on;
    if (!this.needsOnly) { this.#needsSeen.clear(); }
    this.render();
  }

  // A session is in the search when a word it shows holds the query, or the query names its id (session-id-search.js).
  matches(hostId, s) {
    if (!this.filter) { return true; }
    const m = this.machine(hostId);
    return [displayName(s), s.repository, s.branch, s.cwd, s.agent, m.name].some((v) => typeof v === 'string' && v.toLowerCase().includes(this.filter))
      || matchesSessionId(this.filter, s.id);
  }

  get moving() { return !this.filter && !this.needsOnly && this.order.sort === 'yours'; }

  // While a row is grabbed nothing else rearranges: a redraw waits for the drop. The one thing
  // that doesn't wait is the grabbed session ending, or the list no longer being movable.
  render() {
    if (this.#grab) {
      const gone = !this.sessions.list().some((e) => SessionListView.key(e.hostId, e.session.id) === this.#grab.key);
      if (!gone && this.moving) { this.#held = true; return; }
      this.#grab = null;
      this.#say('Move cancelled.');
    }
    const dragged = this.#dragging;
    if (dragged && this.moving && this.sessions.list().some((e) => SessionListView.key(e.hostId, e.session.id) === dragged)) { this.#held = true; return; }
    this.#draw();
  }

  #draw() {
    const plan = this.#plan();
    const still = this.#drawn && !this.#groupLeaving && plan.keys.join('\0') === this.#keys?.join('\0')
      && [...this.#cards.keys()].every((key) => plan.live.has(key));
    if (!this.#drawn || still) {
      if (still) { this.#quiet = true; this.#afterFrame(() => { this.#quiet = false; }); }
      if (isPageHidden(this.container.ownerDocument)) { this.#own(); }
      this.#layout(plan);
      return;
    }
    const settled = !plan.entries.some(({ hostId }) => !this.settled(hostId));
    const ownMove = this.#motionRow;
    let anchored = false;
    // A quiet redraw earlier in this frame changed heights not yet drawn: measured from where they were.
    const unpainted = this.#quiet ? this.#unpainted() : null;
    this.#quiet = false;
    this.#own();
    flip(this.container, () => { anchored = this.#layout(plan, unpainted ?? new Map()); }, {
      entry: (el) => !settled || el === ownMove ? null : this.#recent.moved.has(el.dataset.key) ? 'reorder' : 'shift',
      viewport: () => anchored,
      drawn: unpainted && ((el, r) => ({ left: r.left, top: r.top - (unpainted.get(el) ?? 0) })),
    });
  }

  #own() {
    if (!this.#owned) { this.#owned = this.#afterFrame(() => { this.#owned = false; }); }
  }

  // Once the next frame has drawn, after its ResizeObserver callbacks.
  #afterFrame(fn) {
    const raf = this.container.ownerDocument.defaultView?.requestAnimationFrame;
    if (typeof raf !== 'function') { return false; }
    raf(() => setTimeout(fn));
    return true;
  }

  // How far each item is below rows whose new heights no frame has drawn yet.
  #unpainted() {
    const by = new Map();
    let acc = 0;
    for (const el of this.container.children) {
      if (acc) { by.set(el, acc); }
      const was = this.#heights.get(el);
      if (was !== undefined && el.getClientRects().length) { acc += el.getBoundingClientRect().height - was; }
    }
    return by;
  }

  #scroller() {
    const pane = this.container.closest('#list-pane');
    return pane && /auto|scroll/.test(getComputedStyle(pane).overflowY) ? pane : this.container.ownerDocument.scrollingElement;
  }

  // Rows that changed height in a quiet redraw, laid out now: what is below each eases from
  // where it was drawn (ui.md �5.3, Easing aside), and a list scrolled down stays on its row.
  #resized(entries) {
    const grew = new Map();
    for (const { target, borderBoxSize, contentRect } of entries) {
      const now = borderBoxSize?.[0]?.blockSize ?? contentRect.height;
      const was = this.#heights.get(target);
      this.#heights.set(target, now);
      if (was !== undefined && was !== now && target.parentNode === this.container) { grew.set(target, now - was); }
    }
    const quiet = this.#quiet;
    this.#quiet = false;
    if (!grew.size || !quiet || this.#owned || isPageHidden(this.container.ownerDocument)) { return; }
    const scroller = this.#scroller();
    const top = scroller?.scrollTop > 0 ? (scroller === this.container.ownerDocument.scrollingElement ? 0 : scroller.getBoundingClientRect().top) : null;
    const moved = [];
    let acc = 0;
    let anchored = 0;
    let anchor = top === null;
    for (const el of this.container.children) {
      if (!anchor && el.matches('.session') && el.getBoundingClientRect().bottom - acc > top) { anchor = true; anchored = acc; }
      if (acc) { moved.push([el, acc]); }
      acc += grew.get(el) ?? 0;
    }
    if (anchored) { this.onAnchor?.(); scroller.scrollTop += anchored; }
    ease(moved.map(([el, dy]) => [el, dy - anchored]).filter(([, dy]) => dy));
  }

  // What the list shows, in order, worked out before anything on the page changes.
  #plan() {
    const entries = this.sessions.list();
    const sort = this.order.sort;
    const held = this.needsOnly || this.#recentHolds.size > 0 || !!this.#recentFocus?.isConnected;
    const arranged = this.#recent.arrange(this.order.arrange(entries, { nameOf: (id) => this.machine(id).name, shows: this.shows, settled: this.settled }), { sort, held });
    clearTimeout(this.#recentTimer);
    if (this.#recent.wait !== null) { this.#recentTimer = setTimeout(() => this.schedule(), this.#recent.wait); }
    const matches = (e) => this.matches(e.hostId, e.session);
    const current = (e) => { const stale = this.stale(e.hostId); return !stale || stale.grace === true; };
    const waiting = entries.filter((e) => e.session.question && current(e));
    this.needsCount = waiting.length;
    this.needsShown = waiting.filter(matches).length;
    // Answered rows stay until the filter is released; offline questions never linger.
    if (this.needsOnly) {
      for (const e of waiting) { this.#needsSeen.add(SessionListView.key(e.hostId, e.session.id)); }
    }
    const keep = (e) => matches(e) && (!this.needsOnly || (current(e) && this.#needsSeen.has(SessionListView.key(e.hostId, e.session.id))));
    const grouped = this.order.groupRows(arranged.sessions, {
      matches: keep, filtered: !!this.filter || this.needsOnly, showEmpty: this.showEmptyGroups() && !this.needsOnly,
    });
    const ended = this.needsOnly ? [] : arranged.ended.filter(keep);
    const live = new Set([...arranged.pinned, ...arranged.sessions].map((e) => SessionListView.key(e.hostId, e.session.id)));
    const key = (e) => SessionListView.key(e.hostId, e.session.id);
    const pinnedShown = arranged.pinned.some(keep);
    const sessionsShown = grouped.sessions.some(keep);
    const keys = [
      ...(pinnedShown ? [HEAD.pinned] : []), ...arranged.pinned.filter(keep).map(key),
      ...grouped.groups.flatMap((g) => [HEAD.group + g.id, ...g.visible.map(key)]),
      ...(this.#groupEditor?.form && live.has(this.#groupEditor.key) ? [HEAD.editor] : []),
      ...((pinnedShown || grouped.groups.length) && sessionsShown ? [HEAD.sessions] : []),
      ...grouped.sessions.filter(keep).map(key),
      ...(ended.length ? [HEAD.ended] : []),
    ];
    return { entries, sort, arranged, grouped, ended, keep, live, keys };
  }

  // Draws the plan. measured: for a redraw that may move what is drawn, each item's place before,
  // less how far rows not yet drawn at a new height put it down; absent, nothing is measured.
  #layout({ entries, sort, arranged, grouped, ended, keep, live, keys }, measured = null) {
    const before = new Map();
    if (measured) {
      for (const el of this.container.querySelectorAll('.session')) {
        if (!el.getClientRects().length) { continue; }
        const r = el.getBoundingClientRect();
        before.set(el, { top: r.top - (measured.get(el) ?? 0) });
      }
    }
    if (this.#groupLeaving) { leave(this.#groupLeaving, 'listItem'); this.#groupLeaving = null; }
    const scroller = before.size ? this.#scroller() : null;
    const scrollTop = scroller?.scrollTop;
    const anchor = scroller?.scrollTop > 0 ? [...before.keys()].find((el) => seen(el)) : null;
    this.container.dataset.sort = this.order.sort;
    this.container.dataset.filtered = this.filter || this.needsOnly ? 'true' : 'false';
    this.onSorted?.();
    if (this.#groupEditor && !live.has(this.#groupEditor.key)) { this.#groupEditor.close(); }
    // Moving a card takes focus out of it, and a card being answered moves when its
    // session updates in Most recent: the text box being typed in keeps focus and the caret.
    const focused = this.container.contains(document.activeElement) ? document.activeElement : null;
    const caret = focused && typeof focused.selectionStart === 'number' ? [focused.selectionStart, focused.selectionEnd] : null;
    // The rows as they were, for where focus goes if the session that had it ends (below).
    const active = document.activeElement;
    const rowsWere = [...this.container.querySelectorAll('.session')];
    let goneAt = null;
    const want = [];
    // Search only hides a card: one it leaves out keeps its card, with an unsent reply, files
    // attached or a question half answered, kept current for when search lets it back in.
    let shown = 0;
    // Arriving and leaving (ui.md §5.3): a session that came or went after its machine's list was
    // placed fades, where it is; its neighbours ease aside. A machine's first list,
    // a machine still sending its list, a machine no longer shown, and search (which only hides a
    // card) are none of that.
    const arrived = [];
    for (const [key, card] of this.#cards) {
      if (!live.has(key) && this.#drawn && this.shows(card.hostId) && this.settled(card.hostId)) { leave(card.element, 'listItem'); }
    }
    let reading = false;
    const cards = (list, isPinned) => {
      for (const entry of list) {
        const { hostId, session: s } = entry;
        const key = SessionListView.key(hostId, s.id);
        let card = this.#cards.get(key);
        if (!card) {
          if (this.#drawn && this.settled(hostId)) { arrived.push(key); }
          const m = this.machine(hostId);
          card = new SessionCard(s, {
            hostId, history: this.history, fetchDetail: (id) => this.fetchDetail(hostId, id),
            fetchDelegate: this.fetchDelegate ? (id, agent) => this.fetchDelegate(hostId, id, agent) : null,
            machineName: m.name, machineNameOf: (id) => this.machineNameOf(id), labelled: m.show, answering: () => this.answering(hostId),
            stale: this.stale(hostId),
            onSelect: (c) => this.onSelect?.(c),
            onPin: (c, pinned) => this.#pin(c, pinned, c.els.pin),
            onBack: (c) => this.onBack?.(c),
            layout: this.layout,
            viewing: () => this.viewing(),
          });
          card.onInspector = () => this.onInspector?.();
          card.onDelegate = () => this.onDelegate?.(card);
          card.element.dataset.key = key;
          card.view.dataset.key = key;
          // A real button, right after the row's button in the tab order: Space or Enter grabs the row.
          card.handle = h('button', { type: 'button', class: 'drag-handle', title: 'Drag to move' });
          card.element.append(card.handle);
          this.views.append(card.view);
          this.#rows?.observe(card.element);
          this.#cards.set(key, card);
        } else if (card.session !== s) {
          card.update(s);
        }
        card.setPinned(isPinned);
        card.handle.setAttribute('aria-label', `Move ${titleOf(card)}`);
        card.setStale(this.stale(hostId));
        // On screen, its news is seen as it comes; otherwise its row gets the dot. A session's
        // view stays on screen while search hides its row, so this comes before search's say.
        const responseTurn = s.activity?.responseTurn;
        if (card.selected) { reading = true; this.dwell.watch(key, responseTurn, this.order.unread(key, responseTurn) && this.viewing() && this.awake()); }
        card.setUnread(this.order.unread(key, responseTurn));
      }
    };
    cards(arranged.pinned, true);
    cards(arranged.sessions, false);
    const groups = new Map(grouped.groups.map((g) => [HEAD.group + g.id, g]));
    for (const k of keys) {
      const card = this.#cards.get(k);
      if (card) { shown++; }
      want.push(card ? card.element : k === HEAD.pinned ? this.#head('pinned', 'Pinned') : k === HEAD.sessions ? this.#head('sessions', 'Sessions')
        : k === HEAD.editor ? this.#groupEditor.form : k === HEAD.ended ? this.#endedGroup(ended) : this.#groupHead(groups.get(k)));
    }
    if (!reading) { this.dwell.cancel(); }
    for (const id of this.#groups.keys()) {
      if (!this.order.groups.some((g) => g.id === id)) { this.#groups.delete(id); }
    }
    // Move only what is out of place, so a card being read is not torn out and put back.
    let prev = null;
    for (const el of want) {
      const at = prev ? prev.nextSibling : this.container.firstChild;
      if (at !== el) { this.container.insertBefore(el, at); }
      prev = el;
    }
    while (prev ? prev.nextSibling : this.container.firstChild) { (prev ? prev.nextSibling : this.container.firstChild).remove(); }
    if (this.#menu.open && this.#groupMenu && !this.#groupMenu.element.isConnected) {
      const card = this.#groupMenu;
      this.#menu.close(false);
      this.#refocus(rowsWere, rowsWere.indexOf(card.element), this.#groups.get(this.order.groupFor(this.#keyOf(card))));
    }
    if (!this.#menu.open) { this.#groupMenu = null; }
    for (const [key, card] of this.#cards) {
      if (!live.has(key)) {
        if (active && (card.element.contains(active) || card.view.contains(active))) { goneAt = rowsWere.indexOf(card.element); }
        card.dispose();
        this.#rows?.unobserve(card.element);
        this.history?.forget(card.hostId, card.id);
        card.element.remove();
        card.view.remove();
        this.#cards.delete(key);
        if (this.#selected === key) { this.#selected = null; }
      }
    }
    if (focused && focused.isConnected && document.activeElement !== focused) {
      focused.focus({ preventScroll: true });
      if (caret) { try { focused.setSelectionRange(...caret); } catch { /* not a text control */ } }
    }
    if (goneAt !== null) { this.#refocus(rowsWere, goneAt); }
    if (focused && !focused.isConnected) {
      const row = rowsWere.find((r) => r.contains(focused));
      if (row && live.has(row.dataset.key)) {
        this.#refocus(rowsWere, rowsWere.indexOf(row), this.#groups.get(this.order.groupFor(row.dataset.key)));
      }
    }
    if (anchor?.isConnected) {
      const delta = anchor.getBoundingClientRect().top - before.get(anchor).top;
      if (delta) { this.onAnchor?.(); scroller.scrollTop += delta; }
    }
    for (const key of arrived) {
      const el = this.#cards.get(key)?.element;
      if (el?.isConnected) { enter(el, 'listItem'); }
    }
    this.#drawn = true;
    this.#keys = keys;
    // An ended session that matches is a result too: Ended shows it.
    this.shownCount = shown + ended.length;
    this.onRender?.(entries.length);
    // A save that failed while drawing (storage full) turned the list to Most recent: draw it so.
    if (this.order.sort !== sort) { this.schedule(); }
    return scroller?.scrollTop !== scrollTop;
  }

  // A focused session ended, or its group now hides its row, leaving focus on the page
  // (§9.1 A4, #369). It goes to the retained group header, otherwise to
  // the row that takes its place, or the one before it if it was last, or else the list's
  // heading. Only to one in sight: on a phone the list is under the session's view, and going
  // back to it (sessions-page.js) gives focus back there.
  #refocus(rowsWere, at, preferred = null) {
    const doc = this.container.ownerDocument;
    // Unless focus went somewhere real meanwhile. The list's own ancestors don't count: WebKit
    // can give lost focus to the Sessions section.
    const now = doc.activeElement;
    if (now && now !== doc.body && now.isConnected && !now.contains(this.container)) { return; }
    const shown = (r) => this.container.contains(r) && r.getClientRects().length > 0;
    const next = rowsWere.slice(at + 1).find(shown) ?? rowsWere.slice(0, Math.max(at, 0)).reverse().find(shown);
    let to = preferred && shown(preferred) ? preferred : next?.querySelector('.row-main');
    if (!to) {
      const heading = this.heading();
      if (!heading?.getClientRects().length) { return; }
      if (!heading.hasAttribute('tabindex')) { heading.tabIndex = -1; }
      to = heading;
    }
    to.focus({ preventScroll: true });
    to.scrollIntoView?.({ block: 'nearest' });
  }

  #head(id, text) {
    this.#heads[id] ??= h('h3', { class: 'list-group', dataset: { group: id } }, text);
    return this.#heads[id];
  }

  #groupHead(group) {
    let head = this.#groups.get(group.id);
    if (!head) {
      head = h('button', { type: 'button', class: 'session-group-toggle', dataset: { group: group.id } },
        icon('chevron', 'group-chevron'), h('span', { class: 'group-name' }),
        h('span', { class: 'group-count' }),
        h('span', { class: 'group-needs', hidden: true }, glyph('needs'), h('span')),
        h('span', { class: 'unread-dot', 'aria-hidden': 'true', hidden: true }));
      const toggle = (collapsed) => {
        if (this.filter || this.needsOnly) { return; }
        this.order.setGroupCollapsed(group.id, collapsed);
        this.render();
        head.focus({ preventScroll: true });
      };
      head.addEventListener('click', () => toggle(!this.order.isGroupCollapsed(group.id)));
      this.#groups.set(group.id, head);
    }
    const needs = !group.expanded && group.needs ? `${group.needs} needs you` : '';
    head.setAttribute('aria-expanded', String(group.expanded));
    head.setAttribute('aria-disabled', String(!!(this.filter || this.needsOnly)));
    head.setAttribute('aria-label', `${group.name}, ${group.count} ${group.count === 1 ? 'session' : 'sessions'}${needs ? `, ${needs}` : !group.expanded && group.unread ? ', New activity' : ''}`);
    head.querySelector('.group-name').textContent = group.name;
    head.querySelector('.group-count').textContent = `\u00b7 ${group.count}`;
    head.querySelector('.group-needs').hidden = !needs;
    head.querySelector('.group-needs > span:last-child').textContent = needs;
    head.querySelector('.unread-dot').hidden = group.expanded || !!needs || !group.unread;
    return head;
  }

  // Ended · N, folded unless opened: the sessions the host removed while this page was open.
  #endedGroup(ended) {
    if (!this.#ended) {
      this.#ended = { summary: h('summary'), list: h('ul', { class: 'ended-list' }) };
      this.#ended.el = h('details', { class: 'ended-group' }, this.#ended.summary, this.#ended.list);
    }
    const { el, summary, list } = this.#ended;
    summary.textContent = `Ended \u00b7 ${ended.length}`;
    const now = Date.now();
    list.replaceChildren(...ended.map((e) => {
      const m = this.machine(e.hostId);
      const when = ago(e.endedAt, now);
      return h('li', { class: 'ended', dataset: { id: e.session.id, hostId: e.hostId } },
        h('span', { class: 'ended-title' }, displayName(e.session)),
        h('span', { class: 'ended-meta' }, [m.show ? m.name : null, when ? `ended ${when}` : null].filter(Boolean).join(' \u00b7 ')));
    }));
    return el;
  }

  #cardOf(el) {
    const node = el?.closest?.('.session');
    return node ? this.#cards.get(node.dataset.key) ?? null : null;
  }

  #keyOf(card) { return SessionListView.key(card.hostId, card.id); }

  // Moves a row and keeps the move in view and in focus.
  #move(card, delta) {
    const key = this.#keyOf(card), from = this.order.groupFor(key);
    if (!this.moving || !this.order.moveAcrossGroups(key, delta)) { return false; }
    // Into view before the slide is measured: the slide's first frame puts the row back where it
    // was, and a scroll then would find it already in sight and leave its new place clipped.
    this.#moved(card.element, () => { this.render(); card.element.scrollIntoView({ block: 'nearest' }); });
    card.els.open.focus({ preventScroll: true });
    const to = this.order.groupFor(key);
    this.#say(to === from ? (delta < 0 ? 'Moved up' : 'Moved down') : `Moved to ${this.order.groups.find((g) => g.id === to)?.name ?? 'Sessions'}`);
    return true;
  }

  // The held row keeps its synchronous move and scroll; FLIP draws its neighbours.
  #moved(el, draw) {
    const before = el.isConnected ? el.getBoundingClientRect() : null;
    // A move made while the last one still slides goes on from where the row is seen now: the
    // last slide goes, so the new place is measured without its translation.
    for (const a of el.getAnimations?.() ?? []) { if (/^ab-motion-(reorder|shift)$/.test(a.id)) { a.cancel(); } }
    this.#motionRow = el;
    try { draw(); } finally { this.#motionRow = null; }
    if (!before || !el.isConnected) { return; }
    const after = el.getBoundingClientRect();
    slide(el, 'reorder', before.left - after.left, before.top - after.top);
  }

  // back: what has focus after, the row's own button unless the header's Pin was pressed.
  #pin(card, pinned, back = card.els.open) {
    this.order.setPinned(this.#keyOf(card), pinned);
    this.render();
    back.focus({ preventScroll: true });
    this.#say(pinned ? 'Pinned' : 'Unpinned');
  }

  #say(text) { this.said.textContent = text; }

  #listenRecent() {
    const c = this.container, doc = c.ownerDocument;
    const signal = this.#recentListeners.signal;
    const hold = (key, on) => {
      const was = this.#recentHolds.has(key);
      if (on) { this.#recentHolds.add(key); } else { this.#recentHolds.delete(key); }
      if (was !== on && this.order.sort === 'recent') { this.schedule(); }
      if (was && !on) { this.#quieted(); }
    };
    c.addEventListener('pointerenter', (e) => { if (e.pointerType !== 'touch') { hold('pointer', true); } }, { signal });
    c.addEventListener('pointerleave', (e) => { if (e.pointerType !== 'touch') { hold('pointer', false); } }, { signal });
    // Scrolling cancels a pointer before its finger lifts; touch events keep that hold.
    const touching = new Set(), touchEnds = ['touchend', 'touchcancel'];
    const touchEnd = (e) => {
      if (e.target !== e.currentTarget || e.targetTouches?.length) { return; }
      touching.delete(e.target);
      for (const event of touchEnds) { e.target.removeEventListener(event, touchEnd); }
      hold('touch', touching.size > 0);
    };
    c.addEventListener('touchstart', (e) => {
      touching.add(e.target);
      for (const event of touchEnds) { e.target.addEventListener(event, touchEnd, { passive: true, signal }); }
      hold('touch', true);
    }, { passive: true, signal });
    const focus = (target) => {
      this.#recentFocus = target && (c.contains(target) || target.closest?.('#needs-you, .needs-filter, .reply, .question')) ? target : null;
      if (this.order.sort === 'recent') { this.schedule(); }
    };
    focus(doc.activeElement);
    doc.addEventListener('focusin', (e) => focus(e.target), { signal });
    doc.addEventListener('focusout', (e) => focus(e.relatedTarget), { signal });
    doc.addEventListener('scroll', (e) => {
      if (!e.target.contains?.(c)) { return; }
      hold('scroll', true);
      clearTimeout(this.#scrollTimer);
      this.#scrollTimer = setTimeout(() => hold('scroll', false), 150);
    }, { capture: true, passive: true, signal });
  }

  stopRecent() {
    this.#menu.close(false);
    this.#groupMenu = null;
    this.#groupEditor?.close(false, false);
    this.#recentListeners.abort();
    clearTimeout(this.#recentTimer);
    clearTimeout(this.#scrollTimer);
  }

  openMenu(card) {
    this.#groupMenu = null;
    const key = this.#keyOf(card);
    const pinned = this.order.isPinned(key);
    const moveItem = (delta) => {
      const disabled = !this.moving || !this.order.canMoveAcross(key, delta);
      const neighbour = this.order.neighbours(key)?.[delta < 0 ? 'prev' : 'next'];
      const loading = this.order.isPending(key) || this.order.isPending(neighbour);
      const reason = !disabled ? null : loading ? 'Wait for the session list to finish loading'
        : this.order.sort !== 'yours' ? 'Switch to Your order to move sessions'
        : this.filter || this.needsOnly ? 'Clear the search or machine filter to move sessions'
        : delta < 0 ? 'Already at the top' : 'Already at the bottom';
      return {
        label: delta < 0 ? 'Move up' : 'Move down', shortcut: delta < 0 ? 'Alt+\u2191' : 'Alt+\u2193',
        disabled, reason, run: () => this.#move(card, delta),
      };
    };
    this.#menu.show(card.element, [
      moveItem(-1), moveItem(1),
      { label: pinned ? 'Unpin' : 'Pin', run: () => this.#pin(card, !pinned) },
      { label: 'Rename', run: () => this.#rename(card) },
      { label: 'Move to group', disabled: !!this.#groupReason(card), reason: this.#groupReason(card), run: () => this.#chooseGroup(card) },
      ...(this.order.groupFor(key) === null ? [] : [
        { label: 'Remove from group', disabled: !!this.#groupReason(card), reason: this.#groupReason(card), run: () => this.#setGroup(card, null) },
      ]),
    ], { back: card.els.open, label: `${titleOf(card)}: actions` });
  }

  #rename(card) {
    this.#groupEditor?.close();
    const phone = matchMedia('(max-width: 759px)').matches;
    const id = `session-name-${crypto.randomUUID()}`;
    const input = h('input', { id, class: 'text-input', value: titleOf(card), maxlength: 120, 'aria-describedby': `${id}-error` });
    const error = h('p', { id: `${id}-error`, class: 'answer-error', role: 'alert', hidden: true });
    const save = h('button', { type: 'submit', class: 'button' }, 'Save');
    const reset = card.session.displayTitle ? h('button', { type: 'button', class: 'button secondary', onclick: () => send('') }, 'Reset to original') : null;
    const form = h('form', { class: 'group-editor' },
      h('label', { for: id }, 'Session name'), input, error, save,
      h('button', { type: 'button', class: 'button secondary', onclick: () => close() }, 'Cancel'), reset);
    const dialog = phone ? h('dialog', { class: 'row-menu-sheet', 'aria-label': 'Rename session' }, h('h2', {}, 'Rename session'), form) : null;
    let closed = false, saving = false;
    const close = (refocus = true, redraw = true) => {
      closed = true;
      if (this.#groupEditor === editor) { this.#groupEditor = null; }
      dialog?.close(); dialog?.remove(); form.remove();
      if (redraw) { this.schedule(); }
      if (refocus) { (card.els.open.isConnected ? card.els.open : this.heading())?.focus({ preventScroll: true }); }
    };
    const send = async (title) => {
      if (saving || closed) { return; }
      saving = true;
      for (const control of [input, save, reset].filter(Boolean)) { control.disabled = true; }
      form.setAttribute('aria-busy', 'true');
      try {
        const context = this.answering(card.hostId);
        if (!context?.setTitle) { throw new Error('the machine is not connected or its session list is not current'); }
        await context.setTitle(card.session.id, title);
        if (!closed) { close(); }
      } catch (e) {
        if (!closed) {
          // The host's own words (#6361), not the protocol op HostError puts in front of them.
          error.textContent = e.reason ?? e.message; error.hidden = false;
          input.setAttribute('aria-invalid', 'true');
        }
      } finally {
        saving = false;
        for (const control of [input, save, reset].filter(Boolean)) { control.disabled = false; }
        form.removeAttribute('aria-busy');
        if (!closed) { input.focus(); }
      }
    };
    form.addEventListener('submit', (e) => { e.preventDefault(); void send(input.value); });
    form.addEventListener('keydown', (e) => {
      if (e.key !== 'Escape') { return; }
      // Even a composing Escape can trigger the phone dialog's native cancel.
      e.preventDefault();
      if (e.isComposing || e.keyCode === 229) { return; }
      e.stopPropagation(); close();
    });
    dialog?.addEventListener('cancel', (e) => { e.preventDefault(); close(); });
    const editor = { key: this.#keyOf(card), form: phone ? null : form, close };
    this.#groupEditor = editor;
    if (dialog) { document.body.append(dialog); dialog.showModal(); } else { this.render(); }
    input.focus(); input.select();
  }

  #groupReason(card) {
    const key = this.#keyOf(card);
    return this.#cards.get(key) !== card ? 'The session is no longer in this list.'
      : this.order.isPending(key) ? 'Wait for the session list to finish loading'
      : this.order.sort !== 'yours' ? 'Switch to Your order to move sessions'
      : this.filter || this.needsOnly ? 'Clear the search or machine filter to move sessions' : null;
  }

  #setGroup(card, id) {
    const reason = this.#groupReason(card);
    if (reason) { this.#say(reason); return; }
    const old = this.order.groups.find((g) => g.id === this.order.groupFor(this.#keyOf(card)));
    if (id !== null && this.order.isGroupCollapsed(id) && !this.order.isPinned(this.#keyOf(card)) && sessionStatus(card.session).glyph !== 'needs') {
      this.#groupLeaving = card.element;
    }
    this.order.setGroup(this.#keyOf(card), id);
    this.render();
    if (!this.order.usable) { this.#say('Your order could not be saved on this device.'); return; }
    if (!card.element.isConnected) { this.#groups.get(id)?.focus(); this.#say(''); }
    else {
      card.els.open.focus({ preventScroll: true });
      card.element.scrollIntoView({ block: 'nearest' });
      this.#say(id === null ? `Removed from ${old.name}` : `Moved to ${this.order.groups.find((g) => g.id === id).name}`);
    }
  }

  #chooseGroup(card) {
    this.#groupMenu = card;
    const current = this.order.groupFor(this.#keyOf(card));
    this.#menu.show(card.element, [
      ...this.order.groups.map((g) => ({ label: g.name, checked: g.id === current, run: () => this.#setGroup(card, g.id) })),
      { label: 'New group\u2026', run: () => this.#newGroup(card) },
    ], { back: card.els.open, label: 'Move to group', sheet: matchMedia('(max-width: 759px)').matches });
  }

  #newGroup(card) {
    this.#groupEditor?.close();
    const phone = matchMedia('(max-width: 759px)').matches;
    const id = `group-name-${crypto.randomUUID()}`;
    const input = h('input', { id, class: 'text-input', 'aria-describedby': `${id}-error` });
    const error = h('p', { id: `${id}-error`, class: 'answer-error', role: 'alert', hidden: true });
    const form = h('form', { class: 'group-editor' },
      h('label', { for: id }, 'Group name'), input, error,
      h('button', { type: 'submit', class: 'button' }, 'Create group'),
      h('button', { type: 'button', class: 'button secondary', onclick: () => close() }, 'Cancel'));
    const dialog = phone ? h('dialog', { class: 'row-menu-sheet', 'aria-label': 'New group' }, h('h2', {}, 'New group'), form) : null;
    const close = (refocus = true, redraw = true) => {
      this.#groupEditor = null;
      dialog?.close(); dialog?.remove(); form.remove();
      if (redraw) { this.schedule(); }
      if (refocus) { (card.els.open.isConnected ? card.els.open : this.heading())?.focus({ preventScroll: true }); }
    };
    form.addEventListener('keydown', (e) => { if (e.key === 'Escape') { e.preventDefault(); close(); } });
    dialog?.addEventListener('cancel', (e) => { e.preventDefault(); close(); });
    form.addEventListener('submit', (e) => {
      e.preventDefault();
      try {
        const reason = this.#groupReason(card);
        if (reason) { throw new RangeError(reason); }
        const group = this.order.createGroup(input.value);
        if (!this.order.usable) { throw new RangeError('Your order could not be saved on this device.'); }
        close(false);
        this.#setGroup(card, group);
      } catch (e) {
        if (!(e instanceof RangeError)) { throw e; }
        error.textContent = e.message; error.hidden = false;
        input.setAttribute('aria-invalid', 'true');
        input.focus();
      }
    });
    this.#groupEditor = { key: this.#keyOf(card), form: phone ? null : form, close };
    if (dialog) { document.body.append(dialog); dialog.showModal(); } else { this.render(); }
    input.focus();
  }

  #listen() {
    const c = this.container;
    c.addEventListener('keydown', (e) => {
      const handle = e.target.closest?.('.drag-handle');
      if (handle) {
        const card = this.#cardOf(handle);
        if (!card || !this.#grabbed(card)) { return; }
        if (e.key === 'Escape') { e.preventDefault(); e.stopPropagation(); this.#endGrab(card, false); return; }
        if ((e.key === 'ArrowUp' || e.key === 'ArrowDown') && !e.altKey && !e.ctrlKey && !e.metaKey && !e.shiftKey) {
          e.preventDefault();
          this.#grabStep(card, e.key === 'ArrowUp' ? -1 : 1);
        }
        return;
      }
      const head = e.target.closest?.('.session-group-toggle');
      const card = e.target.closest?.('.row-main') ? this.#cardOf(e.target) : null;
      if (!card && !head) { return; }
      // The context-menu key, or Shift+F10: Safari has neither as a contextmenu event.
      if (card && (e.key === 'ContextMenu' || (e.key === 'F10' && e.shiftKey && !e.altKey && !e.ctrlKey && !e.metaKey))) {
        e.preventDefault();
        this.openMenu(card);
        return;
      }
      if (e.ctrlKey || e.metaKey || e.shiftKey) { return; }
      if (!e.altKey && (e.key === 'ArrowLeft' || e.key === 'ArrowRight')) {
        if (head) {
          e.preventDefault();
          const expanded = head.getAttribute('aria-expanded') === 'true';
          if (e.key === 'ArrowRight' && expanded) {
            const first = head.nextElementSibling;
            if (first?.matches('.session')) { first.querySelector('.row-main')?.focus(); }
          } else if (expanded === (e.key === 'ArrowLeft')) { head.click(); }
        } else if (e.key === 'ArrowLeft' && !this.order.isPinned(this.#keyOf(card))) {
          const group = this.#groups.get(this.order.groupFor(this.#keyOf(card)));
          if (group?.isConnected) { e.preventDefault(); group.focus(); }
        }
        return;
      }
      if (e.key !== 'ArrowUp' && e.key !== 'ArrowDown') { return; }
      if (e.altKey) {
        if (card) { e.preventDefault(); if (!this.#grab) { this.#move(card, e.key === 'ArrowUp' ? -1 : 1); } }
        return;
      }
      e.preventDefault();
      const items = [...this.container.querySelectorAll('.session-group-toggle, .session > .row-main')];
      items[items.indexOf(head ?? card.els.open) + (e.key === 'ArrowUp' ? -1 : 1)]?.focus();
    });
    // Enter, and Space on its key-up, arrive as a click with no pointer (detail 0). A mouse click is
    // not a grab: the handle is also where a drag starts.
    c.addEventListener('click', (e) => {
      const handle = e.target.closest?.('.drag-handle');
      const card = handle ? this.#cardOf(handle) : null;
      if (card && e.detail === 0) { this.#toggleGrab(card); }
    });
    // Focus going elsewhere drops the row where it is, so a grab never holds the list for good.
    c.addEventListener('focusout', (e) => {
      const handle = e.target.closest?.('.drag-handle');
      const card = handle ? this.#cardOf(handle) : null;
      if (!card || !this.#grabbed(card)) { return; }
      setTimeout(() => {
        const now = document.activeElement;
        if (this.#grabbed(card) && now !== handle && now !== document.body) { this.#endGrab(card, true); }
      }, 0);
    });
    c.addEventListener('contextmenu', (e) => {
      const card = e.target.closest?.('.row-main') ? this.#cardOf(e.target) : null;
      if (!card) { return; }
      e.preventDefault();
      this.#cancelPress();
      this.openMenu(card);
    });
    // The tap that ends a long press doesn't open the session.
    c.addEventListener('click', (e) => {
      if (this.#swallowClick && e.target.closest?.('.row-main')) { this.#swallowClick = false; e.preventDefault(); e.stopPropagation(); }
    }, true);
    c.addEventListener('pointerdown', (e) => {
      if (e.target.closest?.('.drag-handle')) { this.#drag(e); return; }
      if (e.pointerType === 'touch' && e.target.closest?.('.row-main')) { this.#longPress(e); }
    });
  }

  // A long press on a row opens its menu; the tap it ends with doesn't open the session.
  #longPress(e) {
    const card = this.#cardOf(e.target);
    if (!card) { return; }
    this.#cancelPress();
    const press = { id: e.pointerId, x: e.clientX, y: e.clientY };
    press.timer = setTimeout(() => {
      // Its listeners go with it: #cancelPress() finds no press once this one has fired.
      press.off();
      this.#press = null;
      this.#swallowClick = true;
      // The tap the finger ends with must not open the session, however long it is held; once it has
      // lifted, a click that never came (the finger slid off) mustn't swallow the next tap.
      const lifted = (ev) => {
        if (ev.pointerId !== press.id) { return; }
        document.removeEventListener('pointerup', lifted, true);
        document.removeEventListener('pointercancel', lifted, true);
        setTimeout(() => { this.#swallowClick = false; }, 400);
      };
      document.addEventListener('pointerup', lifted, true);
      document.addEventListener('pointercancel', lifted, true);
      if (!this.#menu.open) { this.openMenu(card); }
    }, LONG_PRESS_MS);
    const moved = (ev) => {
      if (ev.pointerId === press.id && Math.hypot(ev.clientX - press.x, ev.clientY - press.y) > LONG_PRESS_SLOP) { this.#cancelPress(); }
    };
    const up = (ev) => { if (ev.pointerId === press.id) { this.#cancelPress(); } };
    document.addEventListener('pointermove', moved);
    document.addEventListener('pointerup', up);
    document.addEventListener('pointercancel', up);
    press.off = () => {
      document.removeEventListener('pointermove', moved);
      document.removeEventListener('pointerup', up);
      document.removeEventListener('pointercancel', up);
    };
    this.#press = press;
  }

  #cancelPress() {
    if (!this.#press) { return; }
    clearTimeout(this.#press.timer);
    this.#press.off();
    this.#press = null;
  }

  // A drag by the handle, with a mouse or pen, in Your order: a line shows where the row will
  // go, and Escape puts it back.
  #drag(e) {
    const card = this.#cardOf(e.target);
    if (!card || e.button !== 0 || e.pointerType === 'touch' || !this.moving) { return; }
    e.preventDefault();
    const el = card.element;
    el.classList.add('dragging');
    let drop = null;
    const mark = (next) => {
      if (drop?.el === next?.el && drop?.after === next?.after) { return; }
      drop?.el.classList.remove('drop-before', 'drop-after', 'drop-into');
      drop = next;
      drop?.el.classList.add(drop.into ? 'drop-into' : drop.after ? 'drop-after' : 'drop-before');
    };
    const key = this.#keyOf(card);
    this.#dragging = key;
    const move = (ev) => {
      if (ev.pointerId !== e.pointerId) { return; }
      // Rows are a grid of columns on a wide screen: the row under the pointer, in both directions.
      const over = [...this.container.querySelectorAll(':scope > .session, :scope > .session-group-toggle')].find((s) => {
        const r = s.getBoundingClientRect();
        return ev.clientX >= r.left - 7 && ev.clientX <= r.right + 7 && ev.clientY >= r.top - 7 && ev.clientY <= r.bottom + 7;
      });
      if (!over || over === el) { mark(null); return; }
      // A group's header takes the row into that group (ui.md, Groups); its own group's, nothing.
      if (over.matches('.session-group-toggle')) {
        mark(over.dataset.group === this.order.groupFor(key) ? null : { el: over, into: true });
        return;
      }
      const r = over.getBoundingClientRect();
      mark({ el: over, after: ev.clientY > r.top + r.height / 2 });
    };
    const finish = (commit) => {
      document.removeEventListener('pointermove', move);
      document.removeEventListener('pointerup', up);
      document.removeEventListener('pointercancel', cancel);
      document.removeEventListener('keydown', esc, true);
      win?.removeEventListener('blur', blurred);
      el.classList.remove('dragging');
      const target = drop;
      mark(null);
      this.#dragging = null;
      const held = this.#held;
      this.#held = false;
      if (commit && target?.into) { this.#setGroup(card, target.el.dataset.group); return; }
      if (commit && target && this.order.place(key, target.el.dataset.key, target.after)) {
        this.#moved(el, () => this.render());
        this.#say('Moved');
      } else if (held) { this.render(); }
      this.#quieted();
    };
    const up = (ev) => { if (ev.pointerId === e.pointerId) { finish(true); } };
    const cancel = (ev) => { if (ev.pointerId === e.pointerId) { finish(false); } };
    const esc = (ev) => { if (ev.key === 'Escape') { ev.preventDefault(); finish(false); } };
    // Another window taking focus mid-drag sends no pointerup or pointercancel: the drag is put back (#9545 review).
    const win = this.container.ownerDocument.defaultView;
    const blurred = () => finish(false);
    document.addEventListener('pointermove', move);
    document.addEventListener('pointerup', up);
    document.addEventListener('pointercancel', cancel);
    document.addEventListener('keydown', esc, true);
    win?.addEventListener('blur', blurred);
  }

  // Grab, move, drop (ui.md §6.1): Space or Enter on the Move button grabs its row, Up and Down
  // move it one place in its group, Space or Enter drops it, Escape puts it back. Focus stays
  // on the button, and each step is said once, politely.
  #grabbed(card) { return this.#grab?.key === this.#keyOf(card); }

  #where(card) {
    const p = this.order.position(this.#keyOf(card));
    return p ? { ...p, text: `position ${p.at} of ${p.of}` } : null;
  }

  #toggleGrab(card) {
    if (this.#grabbed(card)) { this.#endGrab(card, true); return; }
    const key = this.#keyOf(card);
    const where = this.#where(card);
    if (this.#grab || !this.moving || !where) { return; }
    this.#grab = { key, from: this.order.neighbours(key), edge: null };
    this.#say(`Grabbed ${titleOf(card)}. Position ${where.at} of ${where.of} in ${where.group}. Use Up and Down to move, Space to drop, Escape to cancel.`);
  }

  #grabStep(card, delta) {
    if (!this.order.move(this.#keyOf(card), delta)) {
      const where = this.#where(card);
      const edge = delta < 0 || where?.of === 1 ? 'First' : 'Last';
      if (this.#grab.edge !== edge) { this.#say(`${edge} in ${where?.group ?? 'Sessions'}.`); }
      this.#grab.edge = edge;
      return;
    }
    this.#grab.edge = null;
    this.#moved(card.element, () => { this.#draw(); card.element.scrollIntoView({ block: 'nearest' }); });
    card.handle.focus({ preventScroll: true });
    const where = this.#where(card);
    this.#say(`Position ${where.at} of ${where.of}.`);
  }

  #endGrab(card, drop) {
    const { key, from } = this.#grab;
    this.#grab = null;
    if (!drop && from) {
      if (from.next) { this.order.place(key, from.next, false, { join: false }); } else if (from.prev) { this.order.place(key, from.prev, true, { join: false }); }
    }
    // The redraw the grab held off and this one are the same.
    this.#held = false;
    this.#moved(card.element, () => this.#draw());
    card.handle.focus({ preventScroll: true });
    const where = this.#where(card);
    if (where) { this.#say(drop ? `Dropped ${titleOf(card)} at ${where.text} in ${where.group}.` : `Move cancelled. ${titleOf(card)} is back at ${where.text}.`); }
    this.#quieted();
  }

  // No pointer or touch on the list, no drag or grab, no row menu open: rows may move.
  get quiet() { return this.#recentHolds.size === 0 && !this.#dragging && !this.#grab && !this.#menu.open; }

  #quieted() { if (this.quiet) { try { this.onQuiet?.(); } catch (e) { console.error(e); } } }

  // Whether a machine takes answers may have changed: every question of its sessions (of every
  // session, without one) is drawn again, keeping what was typed.
  refreshQuestions(hostId = null) {
    for (const c of this.#cards.values()) { if (hostId === null || c.hostId === hostId) { c.refreshQuestion(); } }
  }

  // A machine's name, or whether rows name their machine, may have changed.
  refreshMachines() {
    for (const c of this.#cards.values()) { const m = this.machine(c.hostId); c.setMachine(m.name, m.show); }
    // Search matches machine names too: a renamed machine's sessions come into it or leave it.
    if (this.filter) { this.schedule(); }
  }

  // A machine went offline, came back, or sent a whole new list since (#269): its rows say so.
  refreshStale() {
    for (const c of this.#cards.values()) { c.setStale(this.stale(c.hostId)); }
    this.schedule();
  }

  // Whether search is hiding a session's row: it exists, and is not in the list.
  hidden(card) { return !!card && !card.element.isConnected; }

  // The session selected, by its key, or none: its row marked, its view the one shown.
  select(key) {
    const next = key && this.#cards.has(key) ? key : null;
    if (next !== this.#selected) {
      const old = this.selected?.els.open;
      const from = old?.isConnected ? seen(old) : null;
      this.#selected = next;
      for (const [k, c] of this.#cards) { c.setSelected(k === next); }
      // Selection (ui.md §5.3): the pill slides from the row it left when that row is in sight,
      // and fades in when it was scrolled away or hidden. A first selection has no pill to move.
      const to = next ? this.#cards.get(next).els.open : null;
      if (old?.isConnected && to) { showSelection(to, 'selection', from, { pseudo: '::before' }); }
      // Shown now, its news is seen.
      this.schedule();
    }
    return next ? this.#cards.get(next) : null;
  }

  get selected() { return this.#selected ? this.#cards.get(this.#selected) ?? null : null; }

  // Every session's card, shown or not.
  get cards() { return [...this.#cards.values()]; }

  // The rows shown, in order: what a desktop selects when nothing is chosen yet.
  shownCards() {
    return [...this.container.querySelectorAll(':scope > .session')].map((el) => this.#cards.get(el.dataset.key)).filter(Boolean);
  }

  // The inspector became a pane, or stopped being one.
  layoutChanged() { for (const c of this.#cards.values()) { c.layoutChanged(); } }

  // A machine's session; without a machine, the first for that session id.
  card(hostId, id) {
    if (hostId) { return this.#cards.get(SessionListView.key(hostId, id)) ?? null; }
    for (const c of this.#cards.values()) { if (c.id === id) { return c; } }
    return null;
  }
}

// The machine tabs above the sessions (ui.md §6.1, Windows and the PWA: SelectorBar-style text
// tabs): All, once more than one machine is online or kept on screen, then each online machine,
// then each machine kept on screen since it left (away: with every machine shown, #269), and a
// machine still chosen while it is away. Hidden when there is nothing to choose between. Arrow
// keys, Home and End move between them, choosing as they go, as a SelectorBar does. Below 760 px
// overflow stays under "N more" (#351); wide layouts scroll whole tabs with edge fades (#1894).

export function renderMachineTabs(bar, { presence, me, current, nameOf = () => null, onSelect, controls = null, away = [], quiet = false }) {
  const hosts = presence.filter((d) => d.id !== me && d.kind === 'host');
  const all = current === ALL;
  const awayIds = away.filter((id) => id !== me && !hosts.some((d) => d.id === id));
  const kept = all ? awayIds : [];
  // Quiet (the return grace): an away machine's tab keeps the look it had, not yet marked offline.
  const awayTab = (id) => ({ id, name: nameOf(id) ?? 'This machine', label: nameOf(id) ?? 'This machine', away: !quiet });
  const tabs = [
    // A machine chosen while it is away counts too, so All stays offered to go back to (#269).
    ...(hosts.length + awayIds.length > 1 ? [{ id: ALL, name: 'All', label: 'All machines' }] : []),
    ...hosts.map((d) => ({ id: d.id, name: d.name, label: d.name })),
    ...kept.map(awayTab),
    ...(current && !all && !hosts.some((d) => d.id === current) ? [awayTab(current)] : []),
  ];
  const sole = hosts.length + kept.length === 1 ? hosts[0]?.id ?? kept[0] : null;
  const chosen = (t) => t.id === current || (all && t.id === sole);
  // One machine and it is the one shown: there is nothing to choose.
  const show = tabs.length > 1 || (tabs.length === 1 && !chosen(tabs[0]));
  const key = JSON.stringify([show, current, tabs.map((t) => [t.id, t.name, !!t.away])]);
  const s = machineBar(bar);
  s.onSelect = onSelect;
  if (s.key === key) { return; }
  s.key = key;
  s.menu.close(false);
  // Taken before the bar can hide: a hidden tab loses focus.
  const doc = bar.ownerDocument;
  const had = bar.contains(doc?.activeElement) ? doc.activeElement : null;
  s.had = had?.dataset.deviceId ?? (had === s.more ? MORE : null);
  const was = bar.hidden ? null : bar.querySelector('[aria-selected="true"]');
  const from = seen(was);
  bar.hidden = !show;
  s.tabs = tabs;
  s.chosen = tabs.findIndex(chosen);
  s.els = tabs.map((t) => {
    const on = chosen(t);
    const name = t.away ? `${t.label}, offline` : t.label;
    return h('button', {
      type: 'button', role: 'tab', class: `machine-tab${t.away ? ' away' : ''}`,
      'aria-selected': on ? 'true' : 'false', tabindex: on ? '0' : '-1',
      'aria-controls': controls, 'aria-label': name, title: name,
      dataset: { deviceId: t.id, deviceName: t.label },
      // Picked again, a machine that can't be reached is tried again at once.
      onclick: () => s.onSelect(t.id),
    }, h('span', { class: 'machine-tab-name' }, t.name));
  });
  layoutMachineTabs(bar, s);
  // Selection (ui.md §5.3): the bar under the tab slides from the one chosen before, or fades in
  // when that one was scrolled out of the bar.
  const now = bar.querySelector('[aria-selected="true"]');
  if (was && now && was.dataset.deviceId !== now.dataset.deviceId) {
    showSelection(now, 'selection', from, { pseudo: '::after', axis: 'x', scaleX: true });
  }
  // When the bar itself went, focus goes to what it controlled (the sessions), not to the document.
  if (s.had && !show) { doc.getElementById('sessions')?.focus({ preventScroll: true }); s.had = null; }
}

const MORE = '\0more';
const machineBars = new WeakMap();

// The bar's parts, made once: the tab list (a tablist holds only tabs, so More sits beside it, not
// in it), More, and the menu under it. The bar is drawn again when it is resized.
function machineBar(bar) {
  let s = machineBars.get(bar);
  if (s) { return s; }
  bar.removeAttribute('role');
  bar.removeAttribute('aria-label');
  const list = h('div', { class: 'machine-tablist', role: 'tablist', 'aria-label': 'Machines' });
  s = { key: null, list, more: null, menu: new RowMenu(), tabs: [], els: [], chosen: -1, shown: [], hidden: [], width: -1, had: null, onSelect: () => {} };
  s.more = h('button', {
    type: 'button', class: 'machine-tab machine-more', 'aria-haspopup': 'menu', 'aria-expanded': 'false',
    onclick: () => {
      if (s.menu.open) { s.menu.close(); return; }
      s.menu.show(bar, s.hidden.map((t) => ({
        label: t.away ? `${t.label} · offline` : t.id === ALL ? t.label : `${t.label} · online`,
        run: () => {
          s.onSelect(t.id);
          // Drawn again by now with the machine among the tabs.
          bar.querySelector(`[role="tab"][data-device-id="${CSS.escape(t.id)}"]`)?.focus();
        },
      })), { back: s.more, trigger: s.more, label: 'More machines' });
    },
  });
  bar.replaceChildren(list);
  machineBars.set(bar, s);
  s.wide = matchMedia('(min-width: 760px)');
  s.wide.addEventListener('change', () => { s.menu.close(false); layoutMachineTabs(bar, s); });
  list.addEventListener('scroll', () => machineTabEdges(bar, list));
  bar.addEventListener('keydown', (e) => {
    const tabs = [...list.querySelectorAll('[role="tab"]')];
    const i = tabs.indexOf(e.target);
    if (i < 0) { return; }
    const to = { ArrowRight: i + 1, ArrowLeft: i - 1, Home: 0, End: tabs.length - 1 }[e.key];
    if (to === undefined) { return; }
    e.preventDefault();
    const next = tabs[(to + tabs.length) % tabs.length];
    next.focus();
    next.click();
  });
  if (typeof ResizeObserver === 'function') {
    new ResizeObserver(() => {
      if (!bar.hidden && bar.clientWidth !== s.width && s.els.length) { s.menu.close(false); layoutMachineTabs(bar, s); }
    }).observe(bar);
  }
  return s;
}

// Draws the tabs that fit, in order, and More for the rest (machine-tab-fit.js). Every tab is
// measured at its own width (a name cut at 128 px by CSS), so they go in first and the hidden ones
// come out. A tab with focus keeps it, or More does when its machine went under it.
function layoutMachineTabs(bar, s) {
  const { list, els, more, tabs } = s;
  const doc = bar.ownerDocument;
  const focus = s.had ?? (bar.contains(doc.activeElement) ? doc.activeElement.dataset.deviceId ?? (doc.activeElement === more ? MORE : null) : null);
  els.forEach((el, i) => {
    el.style.maxWidth = '';
    const name = Array.from(tabs[i].name);
    el.firstElementChild.textContent = s.wide.matches && name.length > 16 ? `${name.slice(0, 16).join('')}\u2026` : tabs[i].name;
  });
  list.replaceChildren(...els);
  more.remove();
  const room = bar.clientWidth;
  s.width = room;
  s.shown = tabs; s.hidden = [];
  if (bar.hidden || !room) { return; }
  if (s.wide.matches) {
    if (focus) { (els.find((el) => el.dataset.deviceId === focus) ?? els[s.chosen])?.focus({ preventScroll: true }); }
    const chosen = els[s.chosen];
    if (chosen) {
      const outer = list.getBoundingClientRect(), inner = chosen.getBoundingClientRect();
      const inset = parseFloat(getComputedStyle(list).scrollPaddingLeft);
      // Relative subpixel scrolling can advance to the next snap point after a resize.
      list.scrollTo({ left: list.scrollLeft + inner.left - outer.left - inset, behavior: 'instant' });
    }
    machineTabEdges(bar, list);
    s.had = null;
    return;
  }
  machineTabEdges(bar, list);
  // Measured with the widest count, so a count that grows a digit cannot push it off the bar.
  more.textContent = `${Math.max(1, tabs.length - 1)} more`;
  bar.append(more);
  const gap = parseFloat(getComputedStyle(bar).columnGap) || 0;
  const widths = els.map((el) => Math.ceil(el.getBoundingClientRect().width));
  const split = splitTabs(widths, s.chosen, room, Math.ceil(more.getBoundingClientRect().width), gap);
  s.shown = split.shown.map((i) => tabs[i]);
  s.hidden = split.more.map((i) => tabs[i]);
  list.replaceChildren(...split.shown.map((i) => els[i]));
  if (split.chosenWidth !== null) { els[s.chosen].style.maxWidth = `${split.chosenWidth}px`; }
  if (split.more.length) { more.textContent = `${split.more.length} more`; } else { more.remove(); }
  if (!list.querySelector('[tabindex="0"]')) { list.firstElementChild?.setAttribute('tabindex', '0'); }
  if (focus === MORE) { (split.more.length ? more : list.querySelector('[tabindex="0"]'))?.focus(); }
  else if (focus) { [...list.children].find((b) => b.dataset.deviceId === focus)?.focus(); }
  s.had = null;
}

function machineTabEdges(bar, list) {
  bar.toggleAttribute('data-scroll-start', list.scrollLeft > 1);
  bar.toggleAttribute('data-scroll-end', list.scrollWidth - list.clientWidth - list.scrollLeft > 1);
}

// The machines offline, from the relay's roster (docs/protocol/roster.md): not this device,
// hosts only, and never one that is online.
export function offlineMachines({ presence, known, me }) {
  return (known ?? []).filter((k) => k && typeof k.id === 'string' && k.id !== me && k.kind === 'host' && !presence.some((d) => d.id === k.id));
}

// What an offline machine's row says. The relay passes on how the host said it starts (hello's
// start); a machine that never said is plainly offline.
export function startWords(start) {
  if (start === 'boot') { return 'Signed out: waiting for sign-in'; }
  if (start === 'logon') { return 'Logon only: starts when you sign in'; }
  return 'Offline';
}

// current: the machine chosen, or ALL. With more than one machine online, All machines is listed
// first, as the Windows app's picker lists it; allStatus says what it shows. With one, that one
// is the one viewed when every machine is.
// status(id) -> "3 sessions · 0.1.0 (dev)", or '' while nothing is known (fleet.js).
// known: the account's machines that are offline (connection.known), each listed after the
// online ones with when it was last seen and a two-press Forget (forget.js); null lists none.
// Returns how many are online.
// What each list was last drawn from.
const drawnAs = new WeakMap();

// The update block inside a machine's row, under its two lines (#51, #213): what its app is
// doing, how the last update ended, Check, Install and Update now (or why Update now can't be
// pressed there, #1159), and a refused press's reason. together: Update all machines is offered
// (#6365), so the row has no Update now of its own.
function updateRow(updates, id, name, now, together = false, online = true) {
  const s = online ? updates?.state(id) : null;
  const { busy, asking, note, queued, locked, outcome } = updates?.stateOf(id, s) ?? {};
  const feedback = [
    outcome && outcome !== note ? h('p', { class: 'machine-update-last machine-update-all-outcome' }, `In Update all machines: ${outcome}`) : null,
    note ? h('p', { class: 'machine-error', role: 'alert' }, note) : null,
    queued ? h('p', { class: 'machine-update-turn' }, 'Waiting its turn in Update all machines') : null,
  ];
  if (!s) { return { key: [note, queued, outcome], el: note || queued || outcome ? h('div', { class: 'machine-update' }, feedback) : null }; }
  // Seen leaving for an Update now while online: its row reads so once it has gone (renderMachines).
  updates.restarting?.(id, true);
  const updateNow = updates.isUpdateNow?.(s.last?.request) ?? false;
  const idle = s.installer && s.phase === 'idle' && !s.waiting;
  const checkFailed = idle && !updateNow && checkHeld(s);
  let said = updateLine(s, now);
  if (idle) {
    said = s.available ? `Update available \u00b7 ${s.available} (running ${s.current ?? 'an older release'})`
      : !Number.isFinite(Date.parse(s.checkedAt)) ? 'Not checked yet'
      : s.skipped ? `Pre-release skipped \u00b7 ${s.skipped} (running ${s.current ?? 'unknown'})`
      : `Up to date \u00b7 ${s.current ?? 'unknown'}`;
  }
  const checking = s.phase === 'checking';
  if (checking && !s.waiting) { said = 'Checking\u2026'; }
  const last = checkFailed || (idle && s.last?.outcome === 'current') ? null : lastLine(s, now, { updateNow });
  const check = canCheck(s) && !busy && !asking && !locked;
  const install = canInstall(s) && !busy && !asking && !locked;
  const offerNow = updates.signs === true && canUpdateNow(s);
  const pressNow = offerNow && !busy && !asking && !locked;
  const why = updates.signs === true ? updateNowReason(s) : null;
  const details = updateDetails(s, now);
  const key = [said, last, note, busy, asking, check, install, offerNow, pressNow, why, together, queued, outcome, ...details];
  const checkLabel = checking ? 'Checking\u2026' : busy ? 'Asking\u2026' : 'Check now';
  // Not disabled when it cannot be pressed: a disabled button loses focus, and the next draw
  // could not give it back. A press then does nothing (UpdateControl, and the host's own rules).
  const button = (cls, label, aria, can, onPress) => h('button', {
    type: 'button', class: `button ${cls === 'machine-update-now' ? 'primary' : 'secondary'} small ${cls}`, 'aria-label': aria,
    'aria-disabled': can ? null : 'true',
    'aria-describedby': cls === 'machine-update-check' && checkFailed ? `update-check-${id}` : null,
    onclick: (e) => { if (can) { onPress(e); } },
  }, cls === 'machine-update-check' && checking ? glyph('working') : null, label);
  // Back to Update now once its confirmation closes, or to the row's first action: the row has
  // been drawn again meanwhile.
  const refocus = (doc) => () => {
    const row = [...(doc.getElementById('machine-list')?.children ?? [])].find((li) => li.dataset.deviceId === id);
    (row?.querySelector('.machine-update-now') ?? row?.querySelector('.machine-update-check'))?.focus();
  };
  return {
    key,
    el: h('div', { class: 'machine-update' },
      h('p', { class: 'machine-update-line' },
        glyph(['checking', 'downloading', 'installing', 'waiting'].includes(s.phase) ? 'working'
          : s.available ? 'needs' : idle && s.checkedAt ? 'done' : 'idle'), h('span', null, said)),
      last ? h('p', { class: 'machine-update-last' }, last) : null,
      ...feedback,
      why ? h('p', { class: 'machine-update-why' }, why) : null,
      ...details.map((text) => h('p', { class: 'machine-update-detail', id: checkFailed ? `update-check-${id}` : null }, text)),
      s.installer ? h('div', { class: 'machine-actions machine-update-actions' },
        !offerNow ? button('machine-update-check', checkLabel, `${checkLabel} on ${name}`, check, () => updates.press(id, 'check')) : null,
        s.available && !offerNow ? button('machine-update-install', 'Install', `Install ${s.available} on ${name}`, install, () => updates.press(id, 'install')) : null,
        offerNow && !together ? button('machine-update-now', 'Update now', `Update now: ${s.available} on ${name}, without waiting`, pressNow, (e) => {
          const doc = e.currentTarget.ownerDocument;
          updates.pressNow(id, { machine: name, confirm: (sheet, { signal } = {}) => openUpdateNowSheet(sheet, { doc, returnFocus: refocus(doc), signal }) });
        }) : null) : null),
  };
}

// Who can sign Copilot in there (#972, ui.md §6.6), inside the row like its updates, only where the
// machine has it on: read-only, with no Add, Remove or disabled button.
function signInRow(info) {
  const said = signInDevicesLines(info);
  if (!said) { return { key: null, el: null }; }
  return {
    key: [said.line, said.note, said.all],
    el: h('div', { class: 'machine-signin' },
      h('p', { class: 'machine-signin-line', title: said.all },
        said.line, said.all ? h('span', { class: 'sr-only' }, `: ${said.all}`) : null),
      said.note ? h('p', { class: 'machine-signin-note' }, said.note) : null),
  };
}

// "Diagnose this machine" inside a machine's row (#802, diagnostics.js, ui.md §6.6): the snapshot
// shown as plain text to read, a box to say it was reviewed, and Copy only once it is. Nothing is
// sent anywhere from here; the person pastes it where they choose. A known withholding reason
// is shown only for a machine with an existing problem, never a button that cannot act.
function diagnoseRow(diagnose, id, name) {
  if (!diagnose) { return { key: null, el: null }; }
  const offered = diagnose.offered(id);
  if (offered === false) {
    const why = new Map([
      ['pinning-off', ['Diagnose needs device approval turned on', 'turn it on']],
      ['no-person-lease', ['Diagnose needs this device approved', 'approve it']],
      ['not-offered', ['Diagnose is not offered here', 'check its settings']],
    ]).get(diagnose.reason(id));
    const text = why ? `${why[0]} \u00B7 the owner of ${name} can ${why[1]}` : null;
    return { key: text, el: text ? h('p', { class: 'machine-diagnose-hint' }, text) : null };
  }
  if (offered !== true) { return { key: null, el: null }; }
  const s = diagnose.stateOf(id);
  const key = [s.phase, s.text, s.reviewed, s.copied, s.note];
  const review = s.phase === 'review';
  const box = review ? h('input', {
    type: 'checkbox', class: 'machine-diagnose-review', id: `diagnose-review-${id}`, checked: s.reviewed,
    onchange: (e) => diagnose.review(id, e.target.checked),
  }) : null;
  // Close is the report's default: Escape anywhere in it closes it. Focus moves to Diagnose first,
  // so the redraw gives it back there.
  const close = (e) => {
    e.currentTarget.closest('li')?.querySelector('.machine-diagnose')?.focus();
    diagnose.close(id);
  };
  return {
    key,
    el: h('div', {
      class: 'machine-diagnosis',
      onkeydown: review ? (e) => { if (e.key === 'Escape') { e.preventDefault(); e.stopPropagation(); close(e); } } : null,
    },
      h('div', { class: 'machine-actions' },
        h('button', {
          type: 'button', class: 'button secondary small machine-diagnose', 'aria-label': `Diagnose ${name}`,
          'aria-disabled': s.phase === 'asking' ? 'true' : null,
          onclick: () => diagnose.press(id, name),
        }, s.phase === 'asking' ? 'Diagnosing\u2026' : review ? 'Diagnose again' : 'Diagnose'),
        review ? h('button', { type: 'button', class: 'button secondary small machine-diagnose-close', 'aria-label': `Close ${name}'s diagnostics`, onclick: close }, 'Close') : null),
      review ? h('pre', { class: 'machine-diagnostics plain', tabindex: '0', 'aria-label': `${name}'s diagnostics` }, s.text) : null,
      review ? h('label', { class: 'machine-diagnose-check', for: `diagnose-review-${id}` }, box,
        ' I have read this and it is fine to share') : null,
      review ? h('div', { class: 'machine-actions' }, h('button', {
        type: 'button', class: 'button secondary small machine-diagnose-copy',
        'aria-disabled': s.reviewed ? null : 'true',
        onclick: () => { if (s.reviewed) { diagnose.copyReviewed(id); } },
      }, s.copied ? 'Copied' : 'Copy')) : null,
      s.note ? h('p', { class: 'machine-error', role: 'alert' }, s.note) : null),
  };
}

// A machine's second line (ui.md §6.1, #213): at most two facts, never a sentence or an id. Its
// sessions, then its version, or in its place "View only" or "Discovery held", whose reasons the
// machine gives in full are in the line's tooltip and said to a screen reader.
// facts: { sessions, version, readOnly, held } (usage.js machineFacts), or null.
function factsLine(facts) {
  if (!facts) { return { el: h('span', { class: 'machine-status' }), key: '' }; }
  const flag = facts.held ? ['held', 'Discovery held', `discovery held: ${facts.held}`]
    : facts.readOnly ? ['view-only', 'View only', `view only: ${facts.readOnly}`] : null;
  const shown = [facts.sessions, flag ? null : facts.version].filter(Boolean);
  const detail = [facts.sessions, facts.version, facts.readOnly ? `view only: ${facts.readOnly}` : null, facts.held ? `discovery held: ${facts.held}` : null].filter(Boolean).join(' \u00b7 ');
  const el = h('span', { class: 'machine-status', title: detail || null },
    shown.join(' \u00b7 '),
    flag ? [shown.length ? ' \u00b7 ' : '', h('span', { class: `machine-flag ${flag[0]}` }, flag[1], h('span', { class: 'sr-only' }, `: ${flag[2].replace(/^[^:]+: /, '')}`))] : null);
  return { el, key: detail };
}

// What an Update now is doing, said politely once a step (update.js nowAnnouncement): the row's line
// is redrawn with the list, so it can't be the live region itself. The region sits beside the list.
function announceUpdates(list, updates, hosts) {
  if (!updates?.announce || !list.parentElement) { return; }
  const said = hosts.map((d) => [d.name, updates.announce(d.id)]).filter(([, text]) => text).map(([name, text]) => `${name}: ${text}`);
  if (!said.length) { return; }
  let region = list.parentElement.querySelector(':scope > .machine-update-announce');
  if (!region) {
    region = h('p', { class: 'sr-only machine-update-announce', 'aria-live': 'polite' });
    list.after(region);
  }
  region.textContent = said.join('. ');
}

const drawnMachineHealth = new WeakMap();
const saidMachineHealth = new WeakMap();

// A Health word that changes is said once, politely, with its machine (ui.md a11y); the first draw
// and age refreshes say nothing. Like announceUpdates, the region sits beside the redrawn list.
function announceHealth(list, machines, healths) {
  const words = new Map(machines.map((d) => [d.id, healths.get(d.id)?.word ?? 'not-measured']));
  const before = saidMachineHealth.get(list);
  saidMachineHealth.set(list, words);
  if (!list.parentElement) { return; }
  // Present and empty from the first draw, so a screen reader hears its first words (ui.md A6).
  let region = list.parentElement.querySelector(':scope > .machine-health-announce');
  if (!region) {
    region = h('p', { class: 'sr-only machine-health-announce', 'aria-live': 'polite' });
    list.after(region);
  }
  if (!before) { return; }
  const said = machines.filter((d) => before.has(d.id) && before.get(d.id) !== words.get(d.id))
    .map((d) => `${d.name ?? d.id}: Health ${(HEALTH_WORDS[words.get(d.id)] ?? HEALTH_WORDS['not-measured'])[1]}`);
  if (!said.length) { return; }
  region.textContent = said.join('. ');
}

// The account goes (SessionsPage.clear): its machines' Health words, said and remembered, go with it.
export function forgetMachineHealth(list) {
  if (!list) { return; }
  saidMachineHealth.delete(list);
  drawnMachineHealth.delete(list);
  const region = list.parentElement?.querySelector(':scope > .machine-health-announce');
  if (region) { region.textContent = ''; }
}

// The roster's band (fleet-card.js): its word, each with a shape-distinct icon, and how old it is.
const HEALTH_WORDS = {
  healthy: ['\u25cf', 'Healthy'], tight: ['\u25d0', 'Tight'], full: ['\u25a0', 'Full'],
  'not-measured': ['\u25cb', 'Not measured yet'], offline: ['\u2298', 'Offline'],
};

// "Updated 12 s ago" or "Last measured 4 min ago", from the record's time (ui.md §6.6.1 rule 3).
function measurementAge(health, now) {
  if (health?.measuredAt == null) { return ''; }
  const seconds = Math.max(0, Math.floor((now - health.measuredAt) / 1000));
  const age = seconds < 60 ? `${seconds} s` : seconds < 3600 ? `${Math.floor(seconds / 60)} min` : `${Math.floor(seconds / 3600)} h`;
  return `${['fresh', 'partial'].includes(health.state) ? 'Updated' : 'Last measured'} ${age} ago`;
}

// A CPU or Memory bar from the bridge's own load record (#8903), never the roster or HA.
function machineLoadBar(bar, label, bars) {
  const missing = bar?.percent == null;
  const text = missing ? 'No figure' : `${Math.round(bar.percent)}%`;
  const fill = missing ? null : h('span', { class: 'machine-load-fill' });
  if (fill) { fill.style.width = `${bar.percent}%`; }
  return h('div', { class: `machine-load${missing ? ' missing' : ''}` },
    h('span', { class: 'machine-load-label' }, label),
    h('div', {
      class: 'machine-load-track', role: missing ? null : 'meter', 'aria-hidden': missing ? 'true' : null,
      'aria-label': missing ? null : label, 'aria-valuemin': missing ? null : 0,
      'aria-valuemax': missing ? null : 100, 'aria-valuenow': bar?.percent, 'aria-valuetext': missing ? null : text,
    }, fill),
    h('span', { class: 'machine-load-value' }, text),
    h('span', { class: 'machine-load-note' },
      h('span', { class: 'machine-load-state' }, h('span', { 'aria-hidden': 'true' }, bars?.icon ?? '\u25cb'), ` ${bars?.word ?? 'Unavailable'}`),
      bar?.free ? h('span', null, ` ${bar.free}`) : null));
}

function machineHealth(health) {
  const [mark, word] = HEALTH_WORDS[health?.word] ?? HEALTH_WORDS['not-measured'];
  return h('p', { class: 'tile-health' },
    h('span', { class: 'tile-label' }, 'Health: '),
    h('span', { class: 'tile-health-icon', 'aria-hidden': 'true' }, mark),
    h('span', { class: 'tile-health-word' }, word));
}

// A session's place in the Running counts (ui.md §6.6.1 rule 5), as fleet-card.js read its roster state.
const RUNNING_WORDS = [['working', 'working', 'Working'], ['idle', 'idle', 'Idle'], ['needs', 'needs you', 'Needs you'], ['errored', 'error', 'Error'], ['ending', 'ending', 'Ending']];
function runningState(session) {
  return RUNNING_WORDS.some(([s]) => s === session.running) ? session.running : 'idle';
}

// "3 working · 5 idle · 1 needs you", zero counts left out; null with nothing held.
function runningCounts(sessions) {
  if (!sessions.length) { return null; }
  const states = sessions.map(runningState);
  return RUNNING_WORDS.map(([state, word]) => [states.filter((s) => s === state).length, word])
    .filter(([n]) => n).map(([n, word]) => `${n} ${word}`).join(' \u00b7 ');
}

const RUNNING_SHOWN = 5;

// One running session (the §5.1 row): its title and state, then "model · effort · context" as the
// host sent them, the line left out when it sent none. Rows are text, never tab stops; tabindex -1
// only lets Show all, and a redraw after it, put focus back on a row.
function runningRow(session, hidden) {
  const detail = [session.model, session.effort, session.context].filter(Boolean).join(' \u00b7 ');
  const state = RUNNING_WORDS.find(([s]) => s === runningState(session))[2];
  return h('li', { class: 'tile-running-row', hidden, tabindex: '-1', dataset: { sessionId: String(session.id) } },
    h('span', { class: 'tile-running-head' },
      h('span', { class: 'tile-running-title' }, displayName(session)),
      h('span', { class: `tile-running-state ${runningState(session)}` }, state)),
    detail ? h('span', { class: 'tile-running-detail' }, detail) : null);
}

// The Running line. A live roster is the truth: complete and empty is "No sessions running", and a
// partial one (roster.md, Dual view) says so with its total. Without one, the host's line 2 count.
function runningLine(sessions, raw, roster) {
  const counts = runningCounts(sessions);
  if (roster && !roster.complete) {
    if (counts) { return `${counts} \u00b7 partial${roster.total != null ? `, ${sessions.length} of ${roster.total}` : ''}`; }
    return roster.total != null ? `${roster.total} sessions \u00b7 none listed` : 'Partial \u00b7 none listed';
  }
  if (counts) { return counts; }
  if (roster) { return 'No sessions running'; }
  return !raw?.sessions ? 'Not reported yet' : raw.sessions.startsWith('0 ') ? 'No sessions running' : raw.sessions;
}

// A machine's tile (#1147 S1), its sections in one order: Header, Health, Can run, Running, Actions.
// Only what a host reports is shown; freshness is not a health diagnosis. Can run is not reported to
// this page yet, so it is hidden (rule 4).
function machineTile({ name, header = null, raw, health, now, bars = null, sessions = [], roster = null, onSelect, onLaunch, more, expanded = false, showAll = false }) {
  const why = raw?.held ? `Discovery is held: ${raw.held}` : raw?.readOnly ? `This machine is view only: ${raw.readOnly}` : null;
  const running = runningLine(sessions, raw, roster);
  const folded = showAll ? 0 : Math.max(0, sessions.length - RUNNING_SHOWN);
  const showWord = !roster || roster.complete ? `Show all ${sessions.length}` : roster.total != null ? `Show ${sessions.length} of ${roster.total}` : `Show ${sessions.length} listed`;
  const more5 = folded ? h('button', { type: 'button', class: 'button secondary small tile-running-all', 'aria-label': `${showWord} running sessions on ${name}`, onclick: (e) => {
    const list = e.currentTarget.previousElementSibling;
    list.dataset.all = 'true';
    const rest = [...list.children].filter((li) => li.hidden);
    rest.forEach((li) => { li.hidden = false; });
    e.currentTarget.remove();
    rest[0]?.focus();
  } }, showWord) : null;
  const contents = h('div', { hidden: !expanded },
    sessions.length ? h('ul', { class: 'tile-running-list', role: 'list', 'aria-label': `Running sessions on ${name}`, dataset: showAll ? { all: 'true' } : {} },
      sessions.map((session, i) => runningRow(session, i >= sessions.length - folded))) : null,
    more5,
    h('button', { type: 'button', class: 'button secondary small machine-running-view', 'aria-label': `View sessions on ${name}`, onclick: onSelect }, 'View sessions'));
  const toggle = h('button', { type: 'button', class: 'tile-running-toggle', 'aria-label': `Running, ${running} on ${name}`, 'aria-expanded': String(expanded), onclick: () => {
    contents.hidden = !contents.hidden;
    toggle.setAttribute('aria-expanded', String(!contents.hidden));
  } }, h('span', { class: 'tile-label' }, 'Running, '), h('span', null, running), icon('chevron'));
  return h('section', { class: 'machine-tile', 'aria-label': name }, header, h('div', { class: 'tile-body' },
    machineHealth(health),
    h('p', { class: 'tile-measured' }, measurementAge(health, now)),
    roster && !roster.verified ? h('p', { class: 'tile-unverified', title: 'Sessions and health from an unsigned roster record' }, 'Unverified') : null,
    // The bars' place is kept with or without them: one arriving or going never moves the buttons.
    h('div', { class: 'tile-load' }, bars ? [machineLoadBar(bars.cpu, 'CPU', bars), machineLoadBar(bars.memory, 'Memory', bars)] : null),
    h('div', { class: 'tile-running' }, toggle, contents),
    h('div', { class: 'tile-actions' },
      why ? h('p', { class: 'tile-actions-note' }, why)
        : h('button', { type: 'button', class: 'button secondary small machine-launch', 'aria-label': `Launch here on ${name}`, onclick: onLaunch }, 'Launch here'),
      h('button', { type: 'button', class: 'button secondary small machine-view', 'aria-label': `Show sessions on ${name}`, onclick: onSelect }, 'Show sessions')),
    h('div', { class: 'machine-more' }, more.filter(Boolean))));
}

// One row: the icon and the trailing state on line 1 with the name, the facts on line 2, and
// anything more (updates, Forget, an error) under them in the same text column.
function machineRow({ id, name, select = null, selected = false, facts, state, offline = false, more = [], tile = null }) {
  const parts = [
    icon('machine'),
    h('span', { class: 'machine-name' }, name),
    h('span', { class: 'machine-state' }, ['Online', 'Viewing'].includes(state) ? [h('span', { 'aria-hidden': 'true' }, state === 'Viewing' ? '\u25c9' : '\u25cf'), ' '] : null, state),
    h('span', { class: 'machine-sub' }, facts),
  ];
  const head = select
    ? h('button', { type: 'button', class: `machine-button${selected ? ' selected' : ''}`, 'aria-current': selected ? 'true' : null, onclick: select }, parts)
    : h('div', { class: 'machine-row' }, parts);
  const extra = more.filter(Boolean);
  const block = h('div', { class: 'machine-block' }, head, extra.length ? h('div', { class: 'machine-more' }, extra) : null);
  // A refusal line is drawn under the block, on the row's plain surface and not on a selected row's
  // tint (#858). It stays in the row, and the buttons that can cause it still point at it.
  const drawn = typeof tile === 'function' ? tile(block) : null;
  const within = [drawn ?? block];
  const errors = within.flatMap((el) => [...el.querySelectorAll('.machine-error')]);
  errors.forEach((p, i) => { p.id = `machine-error-${id}-${i}`; });
  if (errors.length) {
    const ids = errors.map((p) => p.id).join(' ');
    for (const b of within.flatMap((el) => [...el.querySelectorAll('.machine-more button')])) {
      b.setAttribute('aria-describedby', [b.getAttribute('aria-describedby'), ids].filter(Boolean).join(' '));
    }
    if (drawn) { block.after(...errors); }
  }
  return h('li', { class: `machine${offline ? ' offline' : ''}${selected ? ' selected' : ''}`, dataset: { deviceId: id, deviceName: name } }, drawn ?? block, drawn ? null : errors);
}

export function renderMachines(list, { presence, me, current, onSelect, onLaunch = () => {}, status = () => '', facts = null, sessions = () => [], health = () => null, roster = () => null, load = () => null, known = null, forget = null, updates = null, signInDevices = null, diagnose = null, now = Date.now() }) {
  const hosts = presence.filter((d) => d.id !== me && d.kind === 'host');
  // Activity reorders the roster's list, but must not replace a tile's controls mid-press.
  const runningSessions = new Map(hosts.map((d) => [
    d.id, [...sessions(d.id)].sort((a, b) => a.id < b.id ? -1 : a.id > b.id ? 1 : 0),
  ]));
  // Whether each list is all of it (fleet-card.js): a known-empty roster is not missing data.
  const rosters = new Map(hosts.map((d) => [d.id, roster(d.id) ?? null]));
  const all = current === ALL;
  const offline = offlineMachines({ presence, known, me });
  // Presence, not the record, is online truth: an offline machine reads Offline whatever it last sent.
  const healths = new Map([...hosts.map((d) => [d.id, health(d.id)]), ...offline.map((k) => [k.id, { word: 'offline' }])]);
  // CPU and Memory come from each online host's own load feed (#8903); a host without one draws no bars.
  const loads = new Map(hosts.map((d) => {
    const record = load(d.id), bars = record == null ? null : loadBars(record, { online: true });
    const free = bars?.memory.percent == null ? null : `${(record.memory.availableBytes / 1e9).toLocaleString(undefined, { maximumFractionDigits: 1 })} GB free`;
    return [d.id, bars ? { ...bars, memory: { ...bars.memory, free } } : null];
  }));
  // Update all machines (#6365): where two or more can take Update now, and while a run goes.
  const together = updates?.signs === true && (updates.updatingAll === true || (updates.canUpdateAll?.(hosts.map((d) => d.id)) ?? false));
  const allSaid = updates?.allSummary?.() ?? null;
  let allRegion = list.parentElement?.querySelector(':scope > .machine-update-all-announce');
  if (!allRegion && updates && list.parentElement) { allRegion = h('p', { class: 'sr-only machine-update-all-announce', 'aria-live': 'polite' }); list.after(allRegion); }
  if (allRegion && allRegion.textContent !== (allSaid ?? '')) { allRegion.textContent = allSaid ?? ''; }
  // A machine that left for an Update now reads "Restarting to update…" for a while (#1159, until
  // #815's planned restart is negotiated), in its offline row, or in a row of its own while the
  // relay doesn't list it yet.
  const restarting = new Set([...offline.map((k) => k.id), ...(updates?.leavingIds?.() ?? [])]
    .filter((id) => id !== me && !presence.some((d) => d.id === id) && updates?.restarting?.(id, false)));
  const leftNow = [...restarting].filter((id) => !offline.some((k) => k.id === id));
  const rows = new Map([...hosts, ...offline, ...leftNow.map((id) => ({ id }))].map((d) => [d.id, updateRow(updates, d.id, d.name, now, together, hosts.some((host) => host.id === d.id))]));
  announceUpdates(list, updates, hosts);
  announceHealth(list, [...hosts, ...offline], healths);
  const signInRows = new Map(hosts.map((d) => [d.id, signInRow(signInDevices?.(d.id))]));
  const diagnoses = new Map(hosts.map((d) => [d.id, diagnoseRow(diagnose, d.id, d.name)]));
  const updating = hosts.filter((d) => rows.get(d.id).el);
  // A machine's facts, from facts(id) where given, else its status line as one fact.
  const lineOf = (id) => {
    if (facts) { return factsLine(facts(id)); }
    const said = status(id);
    return { el: h('span', { class: 'machine-status' }, said), key: said };
  };
  const lines = new Map(hosts.map((d) => [d.id, lineOf(d.id)]));
  const summary = list.parentElement?.querySelector(':scope > .machine-summary');
  if (summary) {
    const total = hosts.length + offline.length;
    summary.textContent = total ? `${total} machine${total === 1 ? '' : 's'} \u00b7 ${hosts.length} online` : '';
    summary.hidden = total === 0;
  }
  // Drawn again only when something in it changes. It is asked to redraw on every session
  // update of every machine shown, and a button replaced between a tap's touch and its release
  // takes no click: a tap at startup, with every machine sending its sessions, was lost.
  const key = JSON.stringify([current, together, allSaid, updates?.updatingAll === true, hosts.map((d) => [d.id, d.name, lines.get(d.id).key, rows.get(d.id).key, signInRows.get(d.id).key, diagnoses.get(d.id).key,
    runningSessions.get(d.id).map((session) => [session.id, displayName(session), runningState(session), session.model, session.effort, session.context]), rosters.get(d.id)]),
    // lastSeen itself, not only how it reads: Forget sends it, to tell a machine that came back.
    offline.map((k) => [k.id, k.name, k.lastSeen, k.start ?? null, ago(k.lastSeen, now), forget?.stateOf(k.id) ?? null, rows.get(k.id).key]), !!forget, [...restarting], leftNow.map((id) => [id, rows.get(id).key])]);
  const ageKey = JSON.stringify(hosts.map((d) => { const b = loads.get(d.id); return [d.id, healths.get(d.id)?.word ?? null, measurementAge(healths.get(d.id), now), b?.state, b?.cpu, b?.memory]; }));
  if (drawnAs.get(list) === key) {
    if (drawnMachineHealth.get(list) !== ageKey) {
      // A band, age or load change must not remove a button between pointer down and release.
      for (const row of list.children) {
        const id = row.dataset.deviceId;
        if (healths.has(id)) { row.querySelector('.tile-health')?.replaceWith(machineHealth(healths.get(id))); }
        const age = row.querySelector('.tile-measured');
        if (age) { age.textContent = measurementAge(healths.get(row.dataset.deviceId), now); }
        // Bars come, change and go here too: a first record or a refused feed keeps the controls.
        const bars = loads.get(row.dataset.deviceId);
        row.querySelector('.tile-load')?.replaceChildren(...(bars ? [machineLoadBar(bars.cpu, 'CPU', bars), machineLoadBar(bars.memory, 'Memory', bars)] : []));
      }
      drawnMachineHealth.set(list, ageKey);
    }
    return hosts.length;
  }
  drawnMachineHealth.set(list, ageKey);
  drawnAs.set(list, key);
  // Every change redraws the list, so the button that had focus is replaced: Forget's first
  // press redraws it armed, and a keyboard's second press must land on the new one.
  const active = list.ownerDocument?.activeElement;
  const had = active && list.contains(active) ? { id: active.closest('[data-device-id]')?.dataset.deviceId, session: active.dataset.sessionId, cls: ['machine-forget', 'machine-button', 'machine-update-check', 'machine-update-install', 'machine-update-now', 'machine-update-all', 'machine-check-all', 'machine-diagnose', 'machine-diagnose-close', 'machine-diagnose-review', 'machine-diagnose-copy', 'machine-diagnostics', 'machine-launch', 'machine-view', 'tile-running-toggle', 'tile-running-all', 'tile-running-row', 'machine-running-view', 'machine'].find((c) => active.classList.contains(c)) } : null;
  const expanded = new Set([...list.querySelectorAll('.tile-running-toggle[aria-expanded="true"]')].map((el) => el.closest('li').dataset.deviceId));
  const showingAll = new Set([...list.querySelectorAll('.tile-running-list[data-all="true"]')].map((el) => el.closest('li.machine')?.dataset.deviceId));
  list.replaceChildren(...hosts.map((d) => {
    const selected = d.id === current || (all && hosts.length === 1);
    return machineRow({
      id: d.id, name: d.name, select: () => onSelect(d.id), selected,
      facts: lines.get(d.id).el, state: selected ? 'Viewing' : 'Online',
      tile: (header) => machineTile({
        name: d.name, header, raw: facts?.(d.id) ?? null, health: healths.get(d.id), now, bars: loads.get(d.id), sessions: runningSessions.get(d.id), roster: rosters.get(d.id), onSelect: () => onSelect(d.id), onLaunch: () => onLaunch(d.id),
        more: [rows.get(d.id).el, signInRows.get(d.id).el, diagnoses.get(d.id).el], expanded: expanded.has(d.id), showAll: showingAll.has(d.id),
      }),
    });
  }), ...leftNow.map((id) => machineRow({
    id, name: updates.nameOf?.(id) ?? 'This machine', offline: true,
    facts: h('span', { class: 'machine-seen' }), state: RESTARTING, more: [rows.get(id).el],
  })), ...offline.map((k) => {
    const name = typeof k.name === 'string' && k.name ? k.name : 'unnamed';
    const seen = ago(k.lastSeen, now);
    const s = forget?.stateOf(k.id) ?? { armed: false, busy: false, error: null };
    return machineRow({
      id: k.id, name, offline: true,
      facts: h('span', { class: 'machine-seen' }, `Last seen ${seen || 'a while ago'}`),
      state: restarting.has(k.id) ? RESTARTING : startWords(k.start),
      more: [
        rows.get(k.id).el,
        machineHealth(healths.get(k.id)),
        forget ? h('div', { class: 'machine-actions' }, h('button', {
          type: 'button', class: `button secondary small machine-forget${s.armed ? ' armed' : ''}`,
          // The name starts with the words shown, so a person who says what they see presses it
          // (WCAG 2.5.3, #356).
          'aria-label': s.armed ? `Press again to forget ${name}` : `Forget ${name}`,
          // Not disabled while it goes: a disabled button loses focus, and the next draw could not
          // give it back. A press meanwhile does nothing (forget.js).
          'aria-disabled': s.busy ? 'true' : null,
          onclick: () => forget.press(k.id, k.lastSeen),
        }, s.busy ? 'Forgetting\u2026' : s.armed ? 'Press again to forget' : 'Forget')) : null,
        s.error ? h('p', { class: 'machine-error', role: 'alert' }, s.error) : null,
      ],
    });
  }), ...(updating.length || allSaid ? [h('li', { class: 'machine-updates', dataset: { deviceId: 'check-all' } },
    together ? h('button', {
      type: 'button', class: 'button primary small machine-update-all',
      'aria-label': updates.updatingAll ? 'Updating all machines' : 'Update all machines now, without waiting for the update window',
      'aria-disabled': updates.updatingAll ? 'true' : null,
      onclick: (e) => {
        if (updates.updatingAll) { return; }
        const doc = e.currentTarget.ownerDocument;
        const names = new Map(hosts.map((d) => [d.id, d.name]));
        updates.updateAll(hosts.map((d) => d.id), {
          nameOf: (id) => names.get(id) ?? null,
          confirm: (sheet, { signal } = {}) => openUpdateNowSheet(sheet, { doc, returnFocus: () => list.querySelector('.machine-update-all')?.focus(), signal }),
        });
      },
    }, updates.updatingAll ? 'Updating all machines\u2026' : 'Update all machines') : null,
    allSaid ? h('p', { class: 'machine-update-all-summary' }, allSaid) : null,
    !updating.length ? null : h('button', {
      type: 'button', class: 'button secondary small machine-check-all',
      'aria-disabled': updates.updatingAll ? 'true' : null,
      onclick: () => { if (!updates.updatingAll) { updates.checkAll(updating.map((d) => d.id)); } },
    }, updating.length > 1 ? 'Check all machines for updates' : 'Check for updates'))] : []));
  if (had?.id && had.cls) {
    const row = [...list.children].find((li) => li.dataset.deviceId === had.id);
    const ran = had.cls === 'tile-running-row' ? [...(row?.querySelectorAll('.tile-running-row') ?? [])].find((li) => li.dataset.sessionId === had.session) : null;
    const again = ran ?? (had.cls === 'machine' || had.cls === 'tile-running-row' ? row : row?.querySelector(`.${had.cls}`)) ?? row?.querySelector('.machine-update-now')
      ?? row?.querySelector('.machine-update-check') ?? row;
    if (again === row && row) { row.tabIndex = -1; }
    again?.focus();
  }
  return hosts.length;
}
