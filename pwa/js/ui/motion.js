// Motion (docs/design/ui.md §5.3): every animation the PWA draws itself, timed by the
// generated tokens in design/tokens.css (--ab-motion-<entry>-duration, -ease, -distance,
// -exit-duration, -exit-ease) and never by a number of this file's own. Reduced motion is in
// those tokens already: under prefers-reduced-motion every distance is 0 and every duration
// 0 or the cross-fade, so nothing here asks the media query.
//
// Every motion only shows a change that has already happened: the DOM is in its new state
// before anything moves, nothing is made inert or untappable while it moves, and a second
// change interrupts the first rather than waiting behind it.

import { isPageHidden, watchPageVisibility } from './ticker.js';

const MS = /^(-?[\d.]+)(ms|s)$/;

function length(value) {
  const m = MS.exec(String(value).trim());
  if (!m) { return parseFloat(value) || 0; }
  return Number(m[1]) * (m[2] === 's' ? 1000 : 1);
}

const kebab = (s) => s.replace(/([a-z])([A-Z])/g, '$1-$2').toLowerCase();

// A catalogue entry's timing, read from the tokens now (so a change of the reduced-motion
// setting applies to the next motion): { duration, easing, distance }, or the leaving half's.
// Kept per document until the tokens could have changed (#7703 P12): reading them is a style
// recalculation, and a redraw times many motions. They change with the reduced-motion setting,
// or with <html>'s own style, class or platform.
const tokenCache = new WeakMap();
function tokens(doc) {
  let c = tokenCache.get(doc);
  if (!c) {
    const win = doc.defaultView;
    c = { values: new Map(), observer: win?.MutationObserver ? new win.MutationObserver(() => c.values.clear()) : null };
    c.observer?.observe(doc.documentElement, { attributes: true, attributeFilter: ['style', 'class', 'data-platform'] });
    win?.matchMedia?.('(prefers-reduced-motion: reduce)').addEventListener?.('change', () => c.values.clear());
    tokenCache.set(doc, c);
  }
  if (c.observer?.takeRecords().length) { c.values.clear(); }
  return c.values;
}

export function timing(entry, { exit = false, doc = globalThis.document } = {}) {
  const cache = doc?.documentElement ? tokens(doc) : null;
  const id = `${entry}${exit ? ':exit' : ''}`;
  const hit = cache?.get(id);
  if (hit) { return { ...hit }; }
  const css = doc?.documentElement ? getComputedStyle(doc.documentElement) : null;
  const read = (name) => css?.getPropertyValue(name).trim() ?? '';
  const p = `--ab-motion-${kebab(entry)}`;
  const half = exit && read(`${p}-exit-duration`) ? `${p}-exit` : p;
  const t = {
    duration: Math.max(0, length(read(`${half}-duration`))),
    easing: read(`${half}-ease`) || 'linear',
    distance: length(read(`${p}-distance`)),
  };
  // Before the tokens' sheet applies there is nothing to keep.
  if (cache && read('--ab-motion-standard')) { cache.set(id, t); }
  return { ...t };
}

// The smooth scroll the catalogue's Scroll to a question asks for, or a jump under reduced motion.
export function scrollBehavior(doc = globalThis.document) {
  return timing('scroll', { doc }).duration > 0 ? 'smooth' : 'auto';
}

// The Needs you lane (#165): an entry that arrives once the app is running has its mark fade in,
// and Approve once's or Deny's outcome rises in under the buttons. The entry, and the command an
// approval shows, appear at once and never fade, slide or pass under anything.
//
// Watched from outside (needs-you-view.js stays as it is) and drawn with the Web Animations API,
// not CSS: a CSS animation can't tell an entry drawn at start from one arriving, and replays
// whenever a hidden lane shows again (Back on a phone), which an animation made here never does.
// fresh(entry): whether an entry that has just appeared is news rather than the app starting.
export function watchLane(list, { fresh = () => true } = {}) {
  const Observer = list?.ownerDocument?.defaultView?.MutationObserver;
  if (!Observer) { return () => {}; }
  // Every entry ever in the list: an entry reordered, or redrawn in place, is not arriving.
  const seen = new WeakSet([...list.children]);
  const observer = new Observer((records) => {
    const added = new Set();
    const statuses = new Set();
    for (const r of records) {
      if (r.type === 'childList') {
        for (const n of r.addedNodes) {
          if (n.nodeType !== 1 || n.parentNode !== list || seen.has(n)) { continue; }
          seen.add(n);
          added.add(n);
          if (fresh(n)) { enter(n.querySelector(':scope > .needs-mark'), 'listItem'); }
        }
      } else if (r.target.matches?.('.needs-status') && !r.target.hidden && r.oldValue !== r.target.getAttribute(r.attributeName)) {
        statuses.add(r.target);
      }
    }
    // An outcome shown or changed on an entry already there; one an entry arrives with is part of it.
    for (const status of statuses) {
      if (!added.has(status.closest('.needs-entry'))) { enter(status, 'acknowledge', { dy: 1 }); }
    }
  });
  observer.observe(list, { childList: true, subtree: true, attributes: true, attributeFilter: ['hidden', 'class'], attributeOldValue: true });
  return () => observer.disconnect();
}

// A question attached inside content that is still sliding in on a push (ui.md §5.3: an
// approval's command never slides): the push stops travelling and only finishes fading.
export function stopTravel(el) {
  const doc = el?.ownerDocument;
  if (!doc?.getAnimations) { return; }
  for (const a of doc.getAnimations()) {
    const target = a.effect?.target;
    if (a.id !== 'ab-motion-push' || !target?.contains?.(el)) { continue; }
    try {
      // Every keyframe keeps its place and an opacity (1 where it had none), so what is left is a
      // valid fade that carries on from where it is.
      a.effect.setKeyframes(a.effect.getKeyframes().map(({ computedOffset, opacity }) => ({ offset: computedOffset, opacity: opacity ?? 1 })));
    } catch {
      a.finish();
    }
  }
}

// What the motions drew, by entry, as Animation.id: the tests read them back.
function run(el, keyframes, entry, t, options = {}) {
  if (!el?.isConnected || isPageHidden(el.ownerDocument) || typeof el.animate !== 'function' || !(t.duration > 0)) { return null; }
  try {
    const a = el.animate(keyframes, { duration: t.duration, easing: t.easing, fill: 'backwards', ...options });
    a.id = `ab-motion-${entry}`;
    return a;
  } catch {
    // An engine without this (a pseudo-element it can't animate, say) shows the change at once.
    return null;
  }
}

// What a banner has none of at its smallest, so that its height closes to nothing (#1064).
const COLLAPSED = { height: '0px', opacity: 0, paddingTop: '0px', paddingBottom: '0px', marginTop: '0px', marginBottom: '0px', borderTopWidth: '0px', borderBottomWidth: '0px' };

// A banner's height, from nothing to what it is (or back) over the Toast and banner's time, with
// its content fading as it goes (ui.md §7: banners push what is below them, so they open and close
// rather than jump). Under reduced motion (no distance) there is no animation: it is instant.
function openClose(el, entry, opening) {
  el.getAnimations?.().filter((a) => a.id === `ab-motion-${entry}`).forEach((a) => a.cancel());
  const t = timing(entry, { exit: !opening, doc: el.ownerDocument });
  if (!(t.distance > 0)) { return null; }
  const full = { height: `${el.getBoundingClientRect().height}px`, opacity: 1 };
  const box = { boxSizing: 'border-box', overflow: 'hidden' };
  const frames = opening ? [{ ...COLLAPSED, ...box }, { ...box, ...full }] : [{ ...box, ...full }, { ...COLLAPSED, ...box }];
  return run(el, frames, entry, t, opening ? {} : { fill: 'forwards' });
}

// Shows a hidden element (a banner) as the catalogue's Toast and banner does: it opens to its
// height. Never from an edge as a toast does: a banner takes room, and what is below it moves.
export function reveal(el, { entry = 'toast' } = {}) {
  if (!el || !el.hidden) { return; }
  el.hidden = false;
  openClose(el, entry, true);
}

// Hides a shown banner the way it came, quicker: its height closes over the exit time and it goes
// then. Under reduced motion it goes at once.
export function conceal(el, { entry = 'toast' } = {}) {
  if (!el || el.hidden) { return; }
  const a = openClose(el, entry, false);
  if (!a) { el.hidden = true; return; }
  const done = () => { if (a.playState === 'finished') { el.hidden = true; } a.cancel(); };
  a.finished.then(done, () => {});
}

// Disclosures (Reasoning, Tool history, a delegate's details, Ended): when the person opens
// one, what it reveals settles in, a nudge down, as its space opens at once; closing is at
// once. Only an open the person asked for: a <details> a page opens for them (a question
// unfolding its card) appears as it is. Installed once, for every <details> on the page.
export function watchDisclosures(doc = globalThis.document) {
  const asked = new WeakSet();
  doc.addEventListener('click', (e) => {
    const summary = e.target.closest?.('summary');
    const details = summary?.parentElement;
    if (details?.localName === 'details' && details.querySelector(':scope > summary') === summary) { asked.add(details); }
  }, true);
  // toggle doesn't bubble: heard on the way down.
  doc.addEventListener('toggle', (e) => {
    const details = e.target;
    if (details?.localName !== 'details' || !asked.has(details)) { return; }
    asked.delete(details);
    if (!details.open) { return; }
    for (const child of details.children) {
      if (child.localName !== 'summary') { enter(child, 'disclosure', { dy: -1 }); }
    }
  }, true);
}

// Press (ui.md §5.3): the pressed fill shows at once, and eases back on release. Only on
// release: app.css eases a control's fill only while it carries data-press="released", so a
// row selected, a tab chosen or a theme changed takes its new fill at once. Not an answer's
// choices or a toggle: their release changes what is selected, which shows at once.
export const PRESSABLE = '.button, .icon-button, .row-main, .nav-item, .view-tab, .machine-tab, .row-menu-item';

const pausedMotion = new WeakMap();
function watchVisibility(doc) {
  const paused = pausedMotion.get(doc) ?? new Set();
  pausedMotion.set(doc, paused);
  const changed = () => {
    const hidden = isPageHidden(doc);
    // CSS also covers animations created while hidden, including pseudo-elements.
    doc.documentElement.toggleAttribute('data-motion-hidden', hidden);
    if (hidden) {
      for (const a of doc.getAnimations()) {
        if (a.playState === 'running') { a.pause(); paused.add(a); }
      }
    } else {
      for (const a of paused) {
        if (a.playState === 'paused') {
          // Keep detached motion paused and tracked until a connected visible return.
          if (!a.effect?.target?.isConnected) { continue; }
          a.play();
        }
        paused.delete(a);
      }
    }
  };
  watchPageVisibility(changed, doc);
  changed();
}

export function watchPresses(doc = globalThis.document) {
  watchVisibility(doc);
  const timers = new WeakMap();
  let pressed = null;
  doc.addEventListener('pointerdown', (e) => {
    pressed = e.target.closest?.(PRESSABLE) ?? null;
    // A second press inside the last one's release: its fill shows at once, not eased in.
    if (pressed?.dataset.press) { clearTimeout(timers.get(pressed)); delete pressed.dataset.press; }
  }, true);
  const release = () => {
    const el = pressed;
    pressed = null;
    if (!el) { return; }
    const t = timing('press', { doc });
    clearTimeout(timers.get(el));
    if (!(t.duration > 0)) { delete el.dataset.press; return; }
    el.dataset.press = 'released';
    timers.set(el, setTimeout(() => { delete el.dataset.press; }, t.duration + 50));
  };
  doc.addEventListener('pointerup', release, true);
  // A press the browser takes over (a touch turned into a scroll) wasn't let go: its fill goes at once.
  doc.addEventListener('pointercancel', () => {
    if (pressed) { clearTimeout(timers.get(pressed)); delete pressed.dataset.press; }
    pressed = null;
  }, true);
}

// An element arriving where it now is: it fades in, travelling the entry's distance from
// (dx, dy), each -1, 0 or 1. With no distance (reduced motion, or an entry that never travels)
// it only fades.
export function enter(el, entry, { dx = 0, dy = 0 } = {}) {
  const t = timing(entry, { doc: el?.ownerDocument });
  const x = dx * t.distance;
  const y = dy * t.distance;
  const from = x || y ? { opacity: 0, transform: `translate(${x}px, ${y}px)` } : { opacity: 0 };
  return run(el, [from, x || y ? { opacity: 1, transform: 'none' } : { opacity: 1 }], entry, t);
}

// An element that moved from (fromX, fromY), in px, to where it is now: it slides the rest of
// the way. pseudo: '::before' or '::after', for a pill drawn as one. scaleX: its width before,
// over its width now, for an indicator that changes width as it moves.
export function slide(el, entry, fromX, fromY, { pseudo = null, scaleX = 1 } = {}) {
  if (!fromX && !fromY && scaleX === 1) { return null; }
  const t = timing(entry, { doc: el?.ownerDocument });
  const scale = scaleX !== 1 ? ` scaleX(${scaleX})` : '';
  const origin = scaleX !== 1 ? { transformOrigin: 'left center' } : {};
  return run(el, [{ transform: `translate(${fromX}px, ${fromY}px)${scale}`, ...origin }, { transform: 'none', ...origin }], entry, t, pseudo ? { pseudoElement: pseudo } : {});
}

const flips = new WeakMap();

// Mutations act now; one frame measures the final layout for the whole burst. Capture the
// drawn positions before cancelling a running shift, so another change never jumps back.
// Keep it running through mutate(): a leaving item's copy must see that same drawn position.
// drawn(el, rect): where an element was drawn, when that is not where it is laid out now.
export function flip(container, mutate, { entry = 'shift', viewport = false, drawn = null } = {}) {
  const doc = container.ownerDocument;
  if (isPageHidden(doc)) {
    const pending = flips.get(container);
    if (pending) { pending.hidden = true; }
    return mutate();
  }
  let state = flips.get(container);
  if (!state) {
    state = { origin: container.getBoundingClientRect(), viewport: false, before: new Map(), interrupted: new Set(), animations: [], entries: new Map() };
    for (const el of container.children) {
      if (!el.getClientRects().length) { continue; }
      state.before.set(el, drawn ? drawn(el, el.getBoundingClientRect()) : el.getBoundingClientRect());
    }
    for (const el of state.before.keys()) {
      for (const a of el.getAnimations?.() ?? []) {
        if (!/^ab-motion-(shift|reorder)$/.test(a.id)) { continue; }
        state.interrupted.add(el);
        state.animations.push(a);
      }
    }
    flips.set(container, state);
    const visibility = () => { state.hidden ||= isPageHidden(doc); };
    const unwatch = watchPageVisibility(visibility, doc);
    doc.defaultView.requestAnimationFrame(() => {
      unwatch();
      flips.delete(container);
      for (const a of state.animations) { a.cancel(); }
      if (!container.isConnected || state.hidden || isPageHidden(doc)) { return; }
      const origin = state.viewport ? state.origin : container.getBoundingClientRect();
      const after = new Map([...container.children].filter((el) => el.getClientRects().length).map((el) => [el, el.getBoundingClientRect()]));
      const slotsChanged = state.before.size !== after.size || [...after.keys()].some((el) => !state.before.has(el));
      const positions = [...state.before].filter(([el]) => after.has(el)).map(([el, was]) => [el, was, after.get(el)]);
      for (const [el, was, at] of positions) {
        const name = state.entries.get(el);
        // Internal placement cannot cross adjacent controls; anchored layouts keep viewport positions.
        const x = was.left - state.origin.left - (at.left - origin.left);
        const y = was.top - state.origin.top - (at.top - origin.top);
        if (!name || (!x && !y)) { continue; }
        const t = timing(name, { doc: el.ownerDocument });
        if (!t.duration) { if (name === 'shift' && slotsChanged) { enter(el, 'value'); } continue; }
        if (state.interrupted.has(el)) { t.easing = timing('listItem', { doc: el.ownerDocument }).easing; }
        run(el, [{ transform: `translate(${x}px, ${y}px)` }, { transform: 'none' }], name, t);
      }
    });
  }
  const result = mutate();
  state.viewport ||= typeof viewport === 'function' ? viewport() : viewport;
  for (const el of container.children) {
    // Exclusions always win; a redraw must not downgrade an explicit reorder to a shift.
    const name = typeof entry === 'function' ? entry(el) : entry;
    if (name === null || (state.entries.get(el) !== null && state.entries.get(el) !== 'reorder')) {
      state.entries.set(el, name);
    }
  }
  return result;
}

// Elements a change above them put down by dy px since they were drawn, seen once laid out
// (a row that changed height): each eases from where it was drawn, as flip's do. One still
// moving goes on from where it is seen, on listItem's easing.
export function ease(moves) {
  const drawn = moves.filter(([el]) => el.isConnected && el.getClientRects().length).map(([el, dy]) => [el, el.getBoundingClientRect().top - dy, (el.getAnimations?.() ?? []).filter((a) => /^ab-motion-(shift|reorder)$/.test(a.id))]);
  for (const [, , running] of drawn) { for (const a of running) { a.cancel(); } }
  for (const [el, was, running] of drawn) {
    const y = was - el.getBoundingClientRect().top;
    if (!y) { continue; }
    const name = running.some((a) => a.id === 'ab-motion-reorder') ? 'reorder' : 'shift';
    const t = timing(name, { doc: el.ownerDocument });
    if (running.length) { t.easing = timing('listItem', { doc: el.ownerDocument }).easing; }
    run(el, [{ transform: `translate(0px, ${y}px)` }, { transform: 'none' }], name, t);
  }
}

// Where an element is on screen (its box), or null when none of it shows: off the viewport, or
// scrolled out of a list that clips it. What an indicator may slide from (ui.md §5.3, Selection).
export function seen(el) {
  if (!el?.isConnected || !el.getClientRects().length) { return null; }
  const r = el.getBoundingClientRect();
  return r.width && r.height && shown(el, r) ? r : null;
}

// A selection indicator moving from the box `from` (seen() before the change, or null when the
// old one was out of sight) to `to`: it slides when both are on screen, and fades in on `to` when
// the old one wasn't. Nothing when `to` isn't on screen either.
export function select(to, entry, from, { pseudo = null, axis = 'xy', scaleX = false } = {}) {
  const r = seen(to);
  if (!r) { return null; }
  if (!from) {
    return run(to, [{ opacity: 0 }, { opacity: 1 }], entry, timing(entry, { doc: to.ownerDocument }), pseudo ? { pseudoElement: pseudo } : {});
  }
  return slide(to, entry, axis.includes('x') ? from.left - r.left : 0, axis.includes('y') ? from.top - r.top : 0, { pseudo, scaleX: scaleX ? from.width / r.width : 1 });
}

// A copy of el, drawn where it is, that fades out over the entry's leaving time, while the
// element itself goes at once: the change takes effect at once (a row's space closes, a menu's
// choice acts), and the copy only shows where it went. Call it before el leaves the page.
//
// The copy is none of the page's: it sits in a closed shadow root of an inert, aria-hidden host
// that takes no pointer, so no selector, screen reader or tap finds it. A row holds an agent's
// words, so the copy is built node by node, never from markup: text stays text, every HTML element
// becomes a plain div or span (no link, button, field, script or frame), and no id, class, name or
// data attribute is kept; only the glyphs' SVG shapes and their sprite references are.
// dy (-1, 0 or 1): the edge it travels the entry's distance toward as it fades, for what came in
// from one (a banner); 0, as a row leaves, fades where it was.
export function leave(el, entry, { dy = 0 } = {}) {
  const doc = el?.ownerDocument;
  const t = timing(entry, { exit: true, doc });
  if (!el?.isConnected || !(t.duration > 0) || !doc?.body?.attachShadow || isPageHidden(doc)) { return null; }
  const r = el.getBoundingClientRect();
  if (!r.width || !r.height) { return null; }
  // Only what showed of it: a row half scrolled out of its list, or a glyph under the end of a
  // conversation, must not be drawn whole over what clipped it.
  const v = shown(el, r);
  if (!v) { return null; }
  const host = doc.createElement('div');
  host.setAttribute('aria-hidden', 'true');
  host.inert = true;
  const cut = [v.top - r.top, r.right - v.right, r.bottom - v.bottom, v.left - r.left];
  Object.assign(host.style, {
    position: 'fixed', left: `${r.left}px`, top: `${r.top}px`, width: `${r.width}px`, height: `${r.height}px`,
    margin: '0', padding: '0', pointerEvents: 'none', contain: 'layout paint',
    // Under the app bar and the phone's bottom bar (20): a copy never covers them.
    zIndex: '19',
    clipPath: cut.some((n) => n > 0.5) ? `inset(${cut.map((n) => `${Math.max(0, n)}px`).join(' ')})` : '',
  });
  host.attachShadow({ mode: 'closed' }).append(inlineCopy(el));
  doc.body.append(host);
  sweepOn(doc);
  const y = dy * t.distance;
  const frames = y ? [{ opacity: 1, transform: 'none' }, { opacity: 0, transform: `translate(0px, ${y}px)` }] : [{ opacity: 1 }, { opacity: 0 }];
  const a = run(host, frames, entry, t, { fill: 'forwards' });
  if (!a) { host.remove(); return null; }
  copies.set(host, a);
  const done = () => { host.remove(); copies.delete(host); };
  a.finished.then(done, done);
  return a;
}

// Every copy still on the page. A browser may hold or drop an exit fade while the app is
// backgrounded or navigated (WebKit on a phone), so `finished` never settles and the copy would
// stay over the row it was drawn for (#1641). A copy is a still picture of what has already
// changed, so it goes whenever the app is hidden or navigated.
const copies = new Map();
const swept = new WeakSet();
function sweepOn(doc) {
  const win = doc.defaultView;
  if (swept.has(doc) || !win) { return; }
  swept.add(doc);
  const sweep = () => {
    for (const [c, a] of copies) {
      a.cancel();
      // Swept copies are disposed, unlike temporarily detached live motion.
      pausedMotion.get(c.ownerDocument)?.delete(a);
      c.remove();
    }
    copies.clear();
  };
  doc.addEventListener('visibilitychange', () => { if (doc.visibilityState === 'hidden') { sweep(); } });
  win.addEventListener('pagehide', sweep);
  win.addEventListener('popstate', sweep);
}

// The part of r (el's box) that shows: inside the viewport and every ancestor that clips el, or
// null when none of it does. An ancestor clips only what it contains: a positioned descendant
// escapes the static ones between, and a fixed one all of them. So the walk goes by containing
// blocks: `escapes` is how the box walked from is positioned, el's own at first and then each
// containing block's in turn, since that, not el's, decides what the next ancestors clip. A
// fixed one's own overflow still clips, and nothing beyond it does.
function shown(el, r) {
  const doc = el.ownerDocument;
  const win = doc.defaultView;
  let box = { left: Math.max(r.left, 0), top: Math.max(r.top, 0), right: Math.min(r.right, win.innerWidth), bottom: Math.min(r.bottom, win.innerHeight) };
  let escapes = getComputedStyle(el).position;
  for (let a = el.parentElement; a && a !== doc.documentElement && escapes !== 'fixed'; a = a.parentElement) {
    const cs = getComputedStyle(a);
    const contains = cs.position !== 'static' || cs.transform !== 'none';
    if (escapes === 'absolute' && !contains) { continue; }
    escapes = cs.position;
    if (cs.overflowX === 'visible' && cs.overflowY === 'visible' && !/paint|content|strict/.test(cs.contain)) { continue; }
    const b = a.getBoundingClientRect();
    const left = b.left + a.clientLeft;
    const top = b.top + a.clientTop;
    const inner = a.clientWidth || a.clientHeight
      ? { left, top, right: left + a.clientWidth, bottom: top + a.clientHeight }
      : b;
    box = {
      left: Math.max(box.left, inner.left), top: Math.max(box.top, inner.top),
      right: Math.min(box.right, inner.right), bottom: Math.min(box.bottom, inner.bottom),
    };
  }
  return box.right > box.left && box.bottom > box.top ? box : null;
}

const SVG = 'http://www.w3.org/2000/svg';
const HTML = 'http://www.w3.org/1999/xhtml';
// The SVG a glyph or an icon is drawn with, and the attributes that draw it. Anything else in an
// SVG (a link, foreignObject, an image, a script) is left out.
const SHAPES = new Set(['svg', 'g', 'use', 'path', 'circle', 'ellipse', 'rect', 'line', 'polyline', 'polygon']);
const DRAWN = new Set(['viewBox', 'width', 'height', 'd', 'cx', 'cy', 'r', 'rx', 'ry', 'x', 'y', 'x1', 'y1', 'x2', 'y2', 'points', 'transform', 'fill', 'stroke', 'stroke-width', 'preserveAspectRatio']);
// A <use> refers only to the generated sprite (js/ui/glyph.js), never to anything else.
const SPRITE_REF = /^design\/sprite\.svg#[\w-]+$/;
// HTML kept as itself: line breaks, which a span can't stand in for.
const BREAKS = new Set(['br', 'wbr']);
// HTML whose children are a value or code rather than what it shows.
const OPAQUE = new Set(['textarea', 'select', 'script', 'style', 'noscript', 'template', 'iframe', 'object', 'embed', 'video', 'audio', 'canvas']);

// What draws a row, a glyph, a menu or a dot, and only that: reading every computed property of
// every node took 20-30 ms for one row, more than a frame, as a list updated. What is left out
// (animation, transition, cursor, pointer and selection behaviour, custom properties, masks)
// a still, fading copy doesn't show.
const DRAWS = [
  'display', 'box-sizing', 'position', 'top', 'right', 'bottom', 'left', 'z-index', 'float', 'clear',
  'width', 'height', 'min-width', 'min-height', 'max-width', 'max-height', 'aspect-ratio', 'object-fit',
  'margin-top', 'margin-right', 'margin-bottom', 'margin-left', 'padding-top', 'padding-right', 'padding-bottom', 'padding-left',
  'overflow-x', 'overflow-y', 'vertical-align', 'visibility', 'opacity', 'transform', 'transform-origin', 'translate', 'rotate', 'scale',
  'flex-direction', 'flex-wrap', 'flex-grow', 'flex-shrink', 'flex-basis', 'order',
  'justify-content', 'justify-items', 'justify-self', 'align-content', 'align-items', 'align-self', 'row-gap', 'column-gap',
  'grid-template-columns', 'grid-template-rows', 'grid-template-areas', 'grid-auto-flow', 'grid-auto-columns', 'grid-auto-rows',
  'grid-column-start', 'grid-column-end', 'grid-row-start', 'grid-row-end',
  ...['top', 'right', 'bottom', 'left'].flatMap((s) => [`border-${s}-width`, `border-${s}-style`, `border-${s}-color`]),
  'border-top-left-radius', 'border-top-right-radius', 'border-bottom-right-radius', 'border-bottom-left-radius',
  'outline-width', 'outline-style', 'outline-color', 'outline-offset', 'box-shadow',
  'background-color', 'background-image', 'background-size', 'background-position-x', 'background-position-y', 'background-repeat', 'background-origin', 'background-clip',
  'color', 'font-family', 'font-size', 'font-weight', 'font-style', 'font-stretch', 'font-variant-caps', 'font-variant-numeric',
  'font-feature-settings', 'font-variation-settings', 'line-height', 'letter-spacing', 'word-spacing', 'text-align', 'text-indent', 'text-transform',
  'text-decoration-line', 'text-decoration-style', 'text-decoration-color', 'text-decoration-thickness', 'text-underline-offset',
  'text-overflow', 'text-shadow', 'white-space-collapse', 'text-wrap-mode', 'white-space', 'word-break', 'overflow-wrap', 'hyphens', 'tab-size',
  'direction', 'unicode-bidi', 'writing-mode', '-webkit-line-clamp', '-webkit-box-orient', '-webkit-text-fill-color', 'list-style-type', 'list-style-position',
  'border-collapse', 'border-spacing', 'table-layout',
  'fill', 'fill-opacity', 'fill-rule', 'stroke', 'stroke-width', 'stroke-opacity', 'stroke-linecap', 'stroke-linejoin', 'stroke-dasharray', 'stroke-dashoffset',
  'filter', 'backdrop-filter', 'mix-blend-mode', 'isolation', 'clip-path',
];

function inlineCopy(el) {
  const doc = el.ownerDocument;
  const copy = (node) => {
    if (node.nodeType === 3) { return doc.createTextNode(node.data); }
    if (node.nodeType !== 1) { return null; }
    const cs = getComputedStyle(node);
    if (cs.display === 'none') { return null; }
    let c;
    if (node.namespaceURI === SVG) {
      if (!SHAPES.has(node.localName)) { return null; }
      const ref = node.localName === 'use' ? node.getAttribute('href') : null;
      if (node.localName === 'use' && !SPRITE_REF.test(ref ?? '')) { return null; }
      c = doc.createElementNS(SVG, node.localName);
      for (const a of node.attributes) { if (DRAWN.has(a.name)) { c.setAttribute(a.name, a.value); } }
      if (ref) { c.setAttribute('href', ref); }
    } else if (node.namespaceURI === HTML) {
      c = doc.createElement(BREAKS.has(node.localName) ? node.localName : cs.display.startsWith('inline') ? 'span' : 'div');
    } else {
      return null;
    }
    for (const p of DRAWS) {
      const value = cs.getPropertyValue(p);
      // Nothing that names a resource (a background image, a clip path): a copy fetches nothing,
      // and app.css draws none of what a row shows with one.
      if (value && !value.includes('url(')) { c.style.setProperty(p, value); }
    }
    if (node.namespaceURI === HTML && OPAQUE.has(node.localName)) { return c; }
    for (const child of node.childNodes) { const k = copy(child); if (k) { c.append(k); } }
    return c;
  };
  const top = copy(el) ?? doc.createElement('div');
  // The host is placed where el's box is drawn, which already counts any motion el is in (an
  // entrance, a reorder): the copy keeps none of its own, or it would move twice.
  for (const [p, v] of [['margin', '0'], ['position', 'static'], ['transform', 'none'], ['translate', 'none'], ['rotate', 'none'], ['scale', 'none']]) {
    top.style.setProperty(p, v);
  }
  return top;
}
