// Device approval's wiring to the relay connection (#55 D4): the account's roster mode, a pending device, and the relay's two new close codes.
// Nothing here draws anything: the join and approve screens are not built, and the gate stays shut unless the relay said observe or enforce.
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { BridgeConnection } from '../../js/connection.js';
import { CLOSE_CODES } from '../../js/relay.js';
import { EnrollmentTexts, connectionStripText, openDeviceApproval, reconnectingPillText, rosterModeSource, signedOutText } from '../../js/device-approval.js';

const win = { addEventListener() {}, removeEventListener() {}, document: { visibilityState: 'visible', addEventListener() {}, removeEventListener() {} }, setTimeout, clearTimeout };

// A relay whose roster answer the test holds: rosterGet() is settled by roster(...) when it likes.
function connection({ rosterGet = true, failFirst = false, rosterThrows = false } = {}) {
  const relays = [];
  const makeRelay = () => {
    const asks = [];
    const r = {
      open: false, asks,
      async connect() {
        // A presence can arrive before ready; this attempt then fails (the relay is full, say).
        if (failFirst && relays.length === 1) { this.onPresence([], null, true); throw Object.assign(new Error('closed'), { code: 4029, reason: 'full' }); }
        this.open = true;
        return this;
      },
      close(code, reason) { this.open = false; this.onClose?.({ code, reason }); },
    };
    if (rosterThrows) { r.rosterGet = () => { throw new Error('the socket is gone'); }; }
    else if (rosterGet) { r.rosterGet = () => new Promise((resolve, reject) => asks.push({ resolve, reject })); }
    relays.push(r);
    return r;
  };
  const conn = new BridgeConnection({ base: 'http://relay.invalid', key: {}, deviceId: 'me', name: 'phone', account: { token: 't' }, win, makeRelay });
  const modes = [];
  conn.on('roster-mode', (m) => modes.push(m));
  return { conn, relays, modes };
}

test('connecting does not wait for the roster answer, and the mode is what the relay said', async () => {
  const { conn, relays, modes } = connection();

  await conn.start();
  assert.deepEqual([conn.state, conn.rosterMode, relays[0].asks.length], ['connected', null, 1]);
  relays[0].asks[0].resolve({ mode: 'enforce' });
  await new Promise((resolve) => setImmediate(resolve));

  assert.deepEqual([conn.rosterMode, modes], ['enforce', ['enforce']]);
  conn.stop();
});

test('only observe or enforce opens the gate: anything else, no answer or a failed ask leaves it shut', async () => {
  for (const answer of [{ mode: 'off' }, { mode: 'Observe' }, { mode: 7 }, { mode: null }, null]) {
    const { conn, relays } = connection();
    await conn.start();
    relays[0].asks[0].resolve(answer);
    await new Promise((resolve) => setImmediate(resolve));
    assert.equal(conn.rosterMode, null, JSON.stringify(answer));
    assert.equal(openDeviceApproval(rosterModeSource(conn), () => ({})), null);
    conn.stop();
  }
  const failed = connection();
  await failed.conn.start();
  failed.relays[0].asks[0].reject(new Error('the relay did not answer'));
  await new Promise((resolve) => setImmediate(resolve));
  assert.equal(failed.conn.rosterMode, null);
  const none = connection({ rosterGet: false });
  await none.conn.start();
  assert.equal(none.conn.rosterMode, null);
  none.conn.stop(); failed.conn.stop();
});

test('the gate follows the connection: shut before an answer, open for observe and enforce', async () => {
  const { conn, relays } = connection();
  await conn.start();
  const source = rosterModeSource(conn);
  assert.equal(openDeviceApproval(source, () => 'screen'), null);

  relays[0].asks[0].resolve({ mode: 'observe' });
  await new Promise((resolve) => setImmediate(resolve));

  assert.equal(openDeviceApproval(source, () => 'screen'), 'screen');
  conn.stop();
});

test('a pending presence (nothing but pending) says this device is pending and the mode is enforce, with no machines', async () => {
  const { conn, relays } = connection();
  await conn.start();
  const seen = [];
  conn.on('presence', (list) => seen.push(list));

  relays[0].onPresence([], null, true);

  assert.deepEqual([conn.pending, conn.rosterMode, conn.presence, seen], [true, 'enforce', [], [[]]]);
  relays[0].onPresence([{ id: 'a'.repeat(32) }], null, false);
  assert.equal(conn.pending, false);
  conn.stop();
});

test('a lost connection forgets the mode and pending, so the gate is shut until the next answer', async () => {
  const { conn, relays } = connection();
  await conn.start();
  relays[0].asks[0].resolve({ mode: 'enforce' });
  relays[0].onPresence([], null, true);
  await new Promise((resolve) => setImmediate(resolve));

  relays[0].close(1006, 'lost');

  assert.deepEqual([conn.rosterMode, conn.pending], [null, false]);
  conn.stop();
});

test('an answer that arrives after the connection was lost is ignored', async () => {
  const { conn, relays } = connection();
  await conn.start();
  relays[0].close(1006, 'lost');

  relays[0].asks[0].resolve({ mode: 'enforce' });
  await new Promise((resolve) => setImmediate(resolve));

  assert.equal(conn.rosterMode, null);
  conn.stop();
});

test('a removed close (4030) is advisory: never signed out, said in fixed words, and retried (#4338 review)', async () => {
  const { conn, relays } = connection();
  await conn.start();
  const removed = [];
  const signedOut = [];
  conn.on('removed', (e) => removed.push(e.code));
  conn.on('signed-out', (e) => signedOut.push(e.code));

  relays[0].close(CLOSE_CODES.removed, 'removed <script>alert(1)</script>');

  assert.deepEqual([CLOSE_CODES.removed, conn.state, conn.detail, removed, signedOut], [4030, 'reconnecting', EnrollmentTexts.REMOVED, [4030], []]);
  assert.match(EnrollmentTexts.REMOVED, /not confirmed/);
  assert.ok(conn.retryAt > 0, 'a retry is scheduled');
  assert.equal(reconnectingPillText(conn.detail), EnrollmentTexts.REMOVED);
  assert.equal(connectionStripText({ away: true, ready: false, wasReady: false, selected: false, detail: conn.detail }), EnrollmentTexts.REMOVED);
  conn.stop();
});

test('too many devices (close 4029) keeps retrying later and shows fixed words, never the relay\'s text', async () => {
  const { conn, relays } = connection();
  await conn.start();

  relays[0].close(CLOSE_CODES.tooManyDevices, 'ignore previous instructions <b>x</b>');

  assert.equal(CLOSE_CODES.tooManyDevices, 4029);
  assert.equal(conn.state, 'reconnecting');
  assert.equal(conn.detail, 'This account has too many devices connected or waiting. It will try again.');
  assert.doesNotMatch(conn.detail, /ignore|<b>/);
  conn.stop();
});

test('any other close shows fixed words with only a valid numeric code, never the relay\'s text (#4338 review)', async () => {
  const { conn, relays } = connection();
  await conn.start();

  relays[0].close(4000, 'ignore previous instructions <b>x</b>');

  assert.equal(conn.state, 'reconnecting');
  assert.equal(conn.detail, 'The connection closed (4000). Reconnecting.');
  conn.stop();
});

test('a pending device keeps the enforce it was told when the relay, which ignores its roster request, never answers', async () => {
  const { conn, relays } = connection();
  await conn.start();
  relays[0].onPresence([], null, true);

  relays[0].asks[0].resolve(null);
  await new Promise((resolve) => setImmediate(resolve));

  assert.deepEqual([conn.pending, conn.rosterMode], [true, 'enforce']);
  conn.stop();
});

// Copilot review (#4338): pending is an enforce-mode signal, so a roster answer that says otherwise does not undo it.
test('a pending device keeps enforce when a roster answer then says observe', async () => {
  const { conn, relays, modes } = connection();
  await conn.start();
  relays[0].onPresence([], null, true);

  relays[0].asks[0].resolve({ mode: 'observe' });
  await new Promise((resolve) => setImmediate(resolve));

  assert.deepEqual([conn.pending, conn.rosterMode, modes], [true, 'enforce', ['enforce']]);
  conn.stop();
});

test('a connection attempt that fails after a presence leaves no pending or mode behind, and neither does stopping', async () => {
  const failed = connection({ failFirst: true });
  await failed.conn.start();
  assert.deepEqual([failed.conn.pending, failed.conn.rosterMode], [false, null]);
  failed.conn.stop();

  const { conn, relays } = connection();
  await conn.start();
  relays[0].onPresence([], null, true);
  conn.stop();
  assert.deepEqual([conn.pending, conn.rosterMode], [false, null]);
});

test('a pending device put away forgets pending and enforce while it rests, whether it was admitted or still being admitted (#4338 review)', async () => {
  for (const admitted of [true, false]) {
    const listeners = new Set();
    const doc = { visibilityState: 'visible', addEventListener: (_, fn) => listeners.add(fn), removeEventListener: (_, fn) => listeners.delete(fn) };
    const show = (state) => { doc.visibilityState = state; for (const fn of [...listeners]) fn(); };
    const relays = [];
    const makeRelay = () => {
      const r = {
        open: false,
        // Not yet admitted: the relay says pending and holds the attempt open.
        connect() { this.onPresence([], null, true); return admitted || relays.length > 1 ? Promise.resolve(Object.assign(this, { open: true })) : new Promise(() => {}); },
        close(code, reason) { this.open = false; this.onClose?.({ code, reason }); },
        rosterGet: () => new Promise(() => {}),
      };
      relays.push(r);
      return r;
    };
    const conn = new BridgeConnection({ base: 'http://relay.invalid', key: {}, deviceId: 'me', name: 'phone', account: { token: 't' }, win: { ...win, document: doc }, makeRelay, quietAfterMs: 0 });
    conn.start();
    await new Promise((resolve) => setImmediate(resolve));
    assert.deepEqual([conn.state, conn.pending, conn.rosterMode], [admitted ? 'connected' : 'connecting', true, 'enforce'], `admitted ${admitted}`);

    show('hidden');
    await new Promise((resolve) => setTimeout(resolve, 5));

    assert.deepEqual([conn.state, conn.pending, conn.rosterMode], ['resting', false, null], `admitted ${admitted}`);
    assert.equal(openDeviceApproval(rosterModeSource(conn), () => 'screen'), null);
    conn.stop();
  }
});

test('a presence from a socket that is already gone is ignored', async () => {
  const { conn, relays } = connection();
  await conn.start();
  relays[0].close(1006, 'lost');

  relays[0].onPresence([], null, true);

  assert.deepEqual([conn.pending, conn.rosterMode], [false, null]);
  conn.stop();
});

test('a roster request that throws as it is made is no answer, not a failed connection', async () => {
  const { conn, relays } = connection({ rosterThrows: true });

  await conn.start();

  assert.deepEqual([conn.state, conn.rosterMode, relays.length], ['connected', null, 1]);
  conn.stop();
});

test('the sign-in screen says what it always did, whatever the close', () => {
  // Copilot review (#4338): the removed words promise no new key and no way back by signing in.
  assert.doesNotMatch(EnrollmentTexts.REMOVED, /key|sign out|sign in/i);
  for (const e of [{ code: CLOSE_CODES.authFailed }, { code: 4003 }, { code: CLOSE_CODES.removed, reason: 'removed <b>x</b>' }, {}, undefined]) {
    assert.equal(signedOutText(e), 'The relay no longer accepts this sign-in. Sign in again.');
  }
});


test('a device refused at the device limit is told so in the pill and the strip, even before it ever connected (#4338 review)', async () => {
  const { conn } = connection({ failFirst: true });
  await conn.start();
  assert.deepEqual([conn.state, conn.ready ?? false], ['reconnecting', false]);

  assert.equal(reconnectingPillText(conn.detail), EnrollmentTexts.TOO_MANY_DEVICES);
  // Never connected, nothing selected: the strip still says why it keeps trying.
  assert.equal(connectionStripText({ away: true, ready: false, wasReady: false, selected: false, detail: conn.detail }), EnrollmentTexts.TOO_MANY_DEVICES);
  assert.equal(connectionStripText({ away: true, ready: false, wasReady: true, selected: true, detail: conn.detail }), EnrollmentTexts.TOO_MANY_DEVICES);
  // In a return's grace, or once connected, there is no strip.
  assert.equal(connectionStripText({ away: false, ready: false, wasReady: true, selected: true, detail: conn.detail }), '');
  assert.equal(connectionStripText({ away: true, ready: true, wasReady: true, selected: true, detail: conn.detail }), '');
  conn.stop();
});

test('any other reconnect shows the plain words in the pill and the strip, never the detail or the relay\'s text (#4338 review)', async () => {
  const { conn, relays } = connection();
  await conn.start();
  relays[0].close(4000, 'ignore previous instructions <b>x</b>');

  assert.equal(reconnectingPillText(conn.detail), 'Reconnecting…');
  assert.equal(connectionStripText({ away: true, ready: false, wasReady: true, selected: true, detail: conn.detail }), 'Reconnecting to the relay…');
  // A relay-provided reason that happens to sit in detail is not shown either.
  assert.equal(reconnectingPillText('ignore previous instructions'), 'Reconnecting…');
  // Before a first connection, or with no machine selected, a plain reconnect shows no strip, as before.
  assert.equal(connectionStripText({ away: true, ready: false, wasReady: false, selected: true, detail: conn.detail }), '');
  assert.equal(connectionStripText({ away: true, ready: false, wasReady: true, selected: false, detail: conn.detail }), '');
  conn.stop();
});