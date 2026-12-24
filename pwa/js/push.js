// Notifications (Web Push): turning them on and off, and registering this device with each
// machine it opens. Protocol: docs/protocol/v1-sessions.md, Notifications.
//
//   tap "Turn on" -> Notification.requestPermission()   (only from a tap: Safari's rule)
//                 -> pushManager.subscribe(relay's VAPID key, GET /v1/push/key)
//   each channel to a machine with "push" -> push.subscribe { endpoint, keys, app, device }
//   machine -> relay -> Apple/Google -> sw.js shows it; a tap opens ?host=&session=&question=
//
// The machine encrypts every notice to this browser's key, so the relay and the push
// service never read it. Turning off unsubscribes the browser, so any machine still holding
// the subscription is told it is gone (410) by the push service on its next push.
import { Capabilities, Ops } from './protocol.js';
import { NOTIFICATIONS_BLOCKED } from './brand.js';
import { FILTER_DEFAULTS, readFilters } from './push-filters.js';

const SETTING = 'agent-bridge.app.notify';
const FILTERS = 'agent-bridge.app.notify-filters';

export function isIos(nav = globalThis.navigator) {
  const ua = nav?.userAgent ?? '';
  // iPadOS asks for desktop sites and says it is a Mac; only the touch points give it away.
  return /iPhone|iPad|iPod/.test(ua) || (/Macintosh/.test(ua) && (nav?.maxTouchPoints ?? 0) > 1);
}

export function isStandalone(win = globalThis) {
  return win.matchMedia?.('(display-mode: standalone)')?.matches === true || win.navigator?.standalone === true;
}

// What this device allows now: 'ok', 'install' (iPhone or iPad, not opened from the Home
// Screen, where iOS offers no push at all), 'unsupported' or 'denied'.
export function pushSupport(win = globalThis) {
  if (isIos(win.navigator) && !isStandalone(win)) { return 'install'; }
  if (!win.navigator?.serviceWorker || !('PushManager' in win) || !('Notification' in win)) { return 'unsupported'; }
  if (win.Notification.permission === 'denied') { return 'denied'; }
  return 'ok';
}

export function base64UrlToBytes(s) {
  const b64 = s.replace(/-/g, '+').replace(/_/g, '/') + '='.repeat((4 - (s.length % 4)) % 4);
  return Uint8Array.from(atob(b64), (c) => c.charCodeAt(0));
}

function sameBytes(a, b) {
  if (!a || !b) { return false; }
  const x = new Uint8Array(a instanceof ArrayBuffer ? a : a.buffer ?? a);
  const y = new Uint8Array(b instanceof ArrayBuffer ? b : b.buffer ?? b);
  return x.length === y.length && x.every((v, i) => v === y[i]);
}

// The relay's VAPID public key: what a subscription is bound to.
export async function fetchVapidKey(base, fetchFn = globalThis.fetch) {
  const r = await fetchFn(`${base}/v1/push/key`, { cache: 'no-store' });
  if (r.status === 404) { throw new Error('This relay does not send notifications.'); }
  if (!r.ok) { throw new Error(`The relay answered ${r.status}.`); }
  const { key } = await r.json();
  if (typeof key !== 'string') { throw new Error('The relay sent no notification key.'); }
  return base64UrlToBytes(key);
}

// One per notification about a session: what sw.js shows it under, and what the app closes.
export const noticeTag = (hostId, sessionId) => `${hostId}:${sessionId}`;

export class PushRegistrar {
  #listeners = new Set();
  #key = null;
  #chain = Promise.resolve();
  #hosts = new WeakMap();
  // Goes up when signing out; every operation still in flight checks it before going on.
  #generation = 0;
  // 'on' or 'off' while turning notifications on or off, '' otherwise; error is the last
  // failure's message, '' after a success.
  busy = '';
  error = '';

  #filters;

  // pins(client): the session ids this device has pinned on that machine, sent with its registration.
  constructor({ win = globalThis, storage = globalThis.localStorage, registration, fetchKey, appUrl, device, pins = () => [] }) {
    Object.assign(this, { win, storage, registration, fetchKey, appUrl, device, pins });
    this.#filters = readFilters(this.#read(FILTERS));
  }

  // This device's notification filters (push-filters.js), kept here and sent to every machine.
  get filters() { return { ...this.#filters }; }

  // Changes the filters given (booleans for known names only). The caller registers again with the machines shown.
  setFilters(patch) {
    const next = { ...this.#filters };
    for (const k of Object.keys(FILTER_DEFAULTS)) { if (typeof patch?.[k] === 'boolean') { next[k] = patch[k]; } }
    if (Object.keys(next).every((k) => next[k] === this.#filters[k])) { return; }
    this.#filters = next;
    this.#write(JSON.stringify(next), FILTERS);
    this.#emit();
  }

  onChange(fn) { this.#listeners.add(fn); return () => this.#listeners.delete(fn); }

  #emit() {
    for (const fn of this.#listeners) {
      try { fn(this); } catch (e) { console.error(e); }
    }
  }

  get support() { return pushSupport(this.win); }

  // On, as the person left it, and still allowed by the browser.
  get enabled() { return this.#setting() === 'on' && this.win.Notification?.permission === 'granted'; }

  // Must run in a tap's handler: Safari shows the permission prompt only then, so the
  // prompt is asked for before anything is awaited. Then registers with `client` if given.
  enable(client = null, capabilities = []) {
    let asked;
    try { asked = this.win.Notification.requestPermission(); } catch (e) { asked = Promise.reject(e); }
    // Signing out while the prompt is up must win: nothing is subscribed or switched on after.
    const generation = this.#generation;
    this.busy = 'on';
    this.error = '';
    this.#emit();
    return this.#serial(async () => {
      try {
        const permission = await asked;
        if (permission !== 'granted') {
          throw new Error(permission === 'denied'
            ? `${NOTIFICATIONS_BLOCKED} Allow them in Settings, then try again.`
            : 'Notifications were not allowed.');
        }
        if (generation !== this.#generation || !await this.#subscription(true, generation)) { return; }
        if (generation !== this.#generation) { return; }
        this.#write('on');
        if (client) { await this.#register(client, capabilities); }
      } catch (e) {
        this.error = e.message;
        throw e;
      } finally {
        this.busy = '';
        this.#emit();
      }
    });
  }

  // Turns notifications off for this device: tells the machine connected now, then drops
  // the browser's subscription, which every other machine learns of at its next push.
  disable(client = null) {
    this.#write('off');
    this.busy = 'off';
    this.error = '';
    this.#emit();
    return this.#serial(async () => {
      try {
        const sub = await this.#subscription(false).catch(() => null);
        if (client) {
          // After any registration still on its way to that machine, so it hears off last.
          await this.#hosts.get(client);
          await client.request(Ops.pushUnsubscribe, sub ? { endpoint: sub.endpoint } : {}).catch(() => {});
        }
        await sub?.unsubscribe().catch(() => {});
      } finally {
        this.busy = '';
        this.#emit();
      }
    });
  }

  // Sent on every channel to a machine that offers push while notifications are on: a
  // machine that dropped the subscription, or a browser that renewed it, is caught up.
  // Resolves to whether it registered. Only the browser's subscription is made in turn with
  // turning on and off; the request then waits only for that machine's earlier ones, so a
  // machine slow to answer holds up no other (every machine is shown at once).
  register(client, capabilities) {
    const generation = this.#generation;
    return this.#serial(() => (this.enabled && capabilities.includes(Capabilities.push) ? this.#subscription(true, generation) : null))
      .then((sub) => (!sub || generation !== this.#generation ? false : this.#forHost(client, () => this.#send(client, sub)).then(() => true)));
  }

  // Each machine's requests in the order made, apart from every other machine's.
  #forHost(client, fn) {
    const run = (this.#hosts.get(client) ?? Promise.resolve()).then(fn, fn);
    this.#hosts.set(client, run.catch(() => {}));
    return run;
  }

  // One at a time, in the order asked: a registration still waiting for the relay's key
  // when notifications are turned off must finish before the turning off does, or it would
  // subscribe again afterwards and leave this device notified with the switch showing off.
  #serial(fn) {
    const run = this.#chain.then(fn, fn);
    this.#chain = run.catch(() => {});
    return run;
  }

  async #register(client, capabilities) {
    if (!this.enabled || !capabilities.includes(Capabilities.push)) { return false; }
    const sub = await this.#subscription(true, this.#generation);
    if (!sub) { return false; }
    await this.#forHost(client, () => this.#send(client, sub));
    return true;
  }

  async #send(client, sub) {
    const json = sub.toJSON();
    await client.request(Ops.pushSubscribe, {
      endpoint: json.endpoint,
      keys: { p256dh: json.keys?.p256dh, auth: json.keys?.auth },
      app: this.appUrl,
      device: this.device,
      notify: { ...this.#filters, pinnedSessions: this.#pinsFor(client) },
    });
  }

  // Signing out: this account's machines must not keep notifying this device. Not queued
  // behind a registration, which may wait on the relay for as long as it likes while the
  // page is about to go: it unsubscribes now, and anything still in flight is told to stand
  // down (#generation) and undo what it makes.
  async forget() {
    this.#write(null);
    this.#generation++;
    const sub = await this.#subscription(false).catch(() => null);
    await sub?.unsubscribe().catch(() => {});
    this.#emit();
  }

  // The browser's subscription, made (or remade, if the relay's key has changed since) when
  // `create` is set; null when signing out overtook the making of it.
  async #subscription(create, generation = this.#generation) {
    const reg = await this.registration();
    let sub = await reg.pushManager.getSubscription();
    if (!create) { return sub; }
    this.#key ??= await this.fetchKey();
    if (generation !== this.#generation) { return null; }
    if (sub && !sameBytes(sub.options?.applicationServerKey, this.#key)) {
      await sub.unsubscribe().catch(() => {});
      sub = null;
    }
    sub ??= await reg.pushManager.subscribe({ userVisibleOnly: true, applicationServerKey: this.#key });
    if (generation !== this.#generation) {
      await sub.unsubscribe().catch(() => {});
      return null;
    }
    return sub;
  }

  #pinsFor(client) {
    try {
      const ids = this.pins(client);
      return Array.isArray(ids) ? ids : [];
    } catch { return []; }
  }

  #read(name) { try { return this.storage?.getItem(name) ?? null; } catch { return null; } }

  #setting() { return this.#read(SETTING); }

  #write(v, name = SETTING) {
    try {
      if (v === null) { this.storage?.removeItem(name); } else { this.storage?.setItem(name, v); }
    } catch { /* a nicety */ }
  }
}

// Closes this machine's question notifications that are no longer true: the session has
// gone, or is not asking that question any more. Called with the machine's complete list.
// A question notice with no session is the host's session watch digest: about several sessions
// or none, it is not one session's question the roster can show stale, and the host replaces it.
// current(): whether the store still holds that machine's synced list, asked once the
// notifications are in hand: a machine no longer shown has an empty store meanwhile, which
// says nothing about its questions.
export async function closeStaleNotices(registration, hostId, store, current = () => true) {
  const shown = await registration?.getNotifications?.() ?? [];
  if (!current()) { return; }
  for (const n of shown) {
    const d = n.data ?? {};
    if (d.machine !== hostId || d.kind !== 'question' || !d.session) { continue; }
    const s = store.get(d.session);
    if (!s?.question || s.question.id !== d.question) { n.close(); }
  }
}

// Closes every notification from one machine: forgotten, so nothing it said is to be acted on.
export async function closeMachineNotices(registration, hostId) {
  const shown = await registration?.getNotifications?.() ?? [];
  for (const n of shown) {
    if ((n.data ?? {}).machine === hostId) { n.close(); }
  }
}

// Closes every notification about one session: answered here, so there is nothing to say.
export async function closeNotices(registration, hostId, sessionId) {
  const shown = await registration?.getNotifications?.({ tag: noticeTag(hostId, sessionId) }) ?? [];
  for (const n of shown) { n.close(); }
}

// Closes the notices of a session that is being read (#1190): all of them but a question's that is
// not the question its card shows. A notice of a question not on screen is not read, so it stays
// until that question is answered or goes.
export async function closeReadNotices(registration, hostId, sessionId, openQuestion = null) {
  const shown = await registration?.getNotifications?.({ tag: noticeTag(hostId, sessionId) }) ?? [];
  for (const n of shown) {
    const d = n.data ?? {};
    if (d.kind === 'question' && (!openQuestion || d.question !== openQuestion)) { continue; }
    n.close();
  }
}
