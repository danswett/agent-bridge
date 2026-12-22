// The relay's admission as the PWA does it (#603): it asks for the challenge with the socket's
// opening, so its hello and proof go together and ready is one round trip away; a relay from
// before that sends the challenge after the hello, and the PWA proves it as it always did.
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { Relay } from '../../js/relay.js';
import { P256KeyPair, hex, unhex } from '../../js/noise-p256.js';
import { concat, utf8 } from '../../js/bytes.js';
import { deviceIdOf } from '../../js/identity.js';

const mac = async (secret, ...parts) => {
  const k = await crypto.subtle.importKey('raw', secret, { name: 'HMAC', hash: 'SHA-256' }, false, ['sign']);
  return hex(new Uint8Array(await crypto.subtle.sign('HMAC', k, concat(...parts))));
};

// A relay's end of the socket: early, it sends the challenge as the socket opens when asked to.
// Every message either way is noted, in order, to count round trips after the opening.
function fakeRelay({ early, feedback = 0, roster = null, presence = null, capabilities } = {}) {
  const flights = [];
  const relay = { flights, url: null, proofOk: null, feedbackRequest: null, socket: null, frames: [], registryGets: [] };
  class FakeSocket {
    readyState = 0;
    constructor(url) {
      relay.url = url;
      relay.socket = this;
      this.eph = null;
      this.nonce = crypto.getRandomValues(new Uint8Array(32));
      setTimeout(async () => {
        this.eph = await P256KeyPair.generate();
        this.readyState = 1;
        // Sent as the socket is accepted, before anything from the device; delivered after the
        // open event, as a browser orders them.
        if (early && url.endsWith('?admit=1')) { this.#reply({ t: 'challenge', eph: hex(this.eph.public), nonce: hex(this.nonce), early: true }); }
        this.onopen?.();
      });
    }

    #reply(m) {
      flights.push('relay');
      setTimeout(() => this.onmessage?.({ data: JSON.stringify(m) }));
    }

    async send(data) {
      if (typeof data !== 'string') { relay.frames.push(data); return; }
      flights.push('device');
      const m = JSON.parse(data);
      (relay.sent ??= []).push(m.t);
      if (m.t === 'hello') {
        relay.hello = m;
        this.pub = unhex(m.pub);
        if (!(early && relay.url.endsWith('?admit=1'))) { this.#reply({ t: 'challenge', eph: hex(this.eph.public), nonce: hex(this.nonce), account: '1' }); }
      } else if (m.t === 'proof') {
        const device = await deviceIdOf(this.pub);
        const secret = await this.eph.dh(this.pub);
        const expected = early
          ? await mac(secret, utf8.encode('agent-bridge-relay-early-proof'), this.nonce)
          : await mac(secret, utf8.encode('agent-bridge-s4-relay-proof'), this.nonce, utf8.encode('1'));
        relay.proofOk = m.mac === expected;
        this.#reply(relay.proofOk
          ? { t: 'ready', device, account: '1', login: 'octo', capabilities, ...(feedback ? { feedback: { max: feedback } } : {}) }
          : { t: 'refused' });
        if (relay.proofOk && presence) { this.#reply({ t: 'presence', ...presence }); }
      } else if (m.t === 'roster-get') {
        relay.rosterAsked = (relay.rosterAsked ?? 0) + 1;
        // A pending device's roster-get gets no answer at all (the relay ignores it).
        if (roster) { this.#reply({ t: 'roster', id: m.id, mode: roster, generation: null, entries: [] }); }
      } else if (m.t === 'feedback-put') {
        relay.feedbackRequest = m;
        this.#reply({ t: 'feedback-result', id: m.id, url: 'https://blob.example/once', expires: '2026-11-07T01:00:00Z' });
      } else if (m.t === 'registry-get') {
        relay.registryGets.push(m.id);
      }
    }

    close() {}
  }
  return { relay, FakeSocket };
}

const roundTrips = (flights) => Math.ceil(flights.filter((f, i) => f !== flights[i - 1]).length / 2);

for (const early of [true, false]) {
  test(`admission to a relay that ${early ? 'sends the challenge as the socket opens' : 'predates that'} takes ${early ? 'one round trip' : 'two round trips'} after the opening`, { timeout: 10000 }, async (t) => {
    const { relay, FakeSocket } = fakeRelay({ early });
    const real = globalThis.WebSocket;
    globalThis.WebSocket = FakeSocket;
    t.after(() => { globalThis.WebSocket = real; });
    const key = await P256KeyPair.generate();

    const r = await new Relay({ base: 'https://relay.example', key, deviceId: await deviceIdOf(key.public), name: 'Phone' }).connect('token');

    assert.equal(relay.url, 'wss://relay.example/v1/ws?admit=1');
    assert.equal(relay.proofOk, true);
    assert.equal(r.login, 'octo');
    // From the device's first message on: the early challenge came with the opening.
    const after = relay.flights.slice(relay.flights.indexOf('device'));
    assert.equal(roundTrips(after), early ? 1 : 2);
  });
}

test('feedback upload asks for a stored-size URL through the matching relay result', async (t) => {
  const { relay, FakeSocket } = fakeRelay({ early: true, feedback: 8192 });
  const real = globalThis.WebSocket;
  globalThis.WebSocket = FakeSocket;
  t.after(() => { globalThis.WebSocket = real; });
  const key = await P256KeyPair.generate();
  const r = await new Relay({ base: 'https://relay.example', key, deviceId: await deviceIdOf(key.public), name: 'Phone' }).connect('token');

  const slot = await r.feedbackPut(4096);

  assert.deepEqual(relay.feedbackRequest, { t: 'feedback-put', size: 4096, id: 1 });
  assert.equal(slot.url, 'https://blob.example/once');
  assert.equal(r.feedbackMaxBytes, 8192);
  assert.equal(r.busy, false);
});

test('a probe goes to this device itself, which the relay routes back, and its echo reaches no channel', { timeout: 10000 }, async (t) => {
  const { relay, FakeSocket } = fakeRelay({ early: true });
  const real = globalThis.WebSocket;
  globalThis.WebSocket = FakeSocket;
  t.after(() => { globalThis.WebSocket = real; });
  const key = await P256KeyPair.generate();
  const deviceId = await deviceIdOf(key.public);
  const r = await new Relay({ base: 'https://relay.example', key, deviceId, name: 'Phone' }).connect('token');
  const data = [];
  r.onData = (from, payload) => { data.push(payload); };

  const alive = r.probe(3000);
  assert.equal(relay.frames.length, 1);
  const frame = relay.frames[0];
  assert.deepEqual([...frame], [1, ...unhex(deviceId), 0]);
  relay.socket.onmessage({ data: frame.buffer.slice(frame.byteOffset, frame.byteOffset + frame.byteLength) });
  assert.equal(await alive, true);
  assert.ok(r.lastReceivedAt > 0);

  assert.equal(await r.probe(10), false, 'nothing back within the deadline');
  await new Promise((resolve) => { setTimeout(resolve, 10); });
  assert.deepEqual(data, [], 'the echo is not handed on');
});

async function connectTo(t, options) {
  const { relay, FakeSocket } = fakeRelay({ early: true, ...options });
  const real = globalThis.WebSocket;
  globalThis.WebSocket = FakeSocket;
  t.after(() => { globalThis.WebSocket = real; });
  const key = await P256KeyPair.generate();
  const r = new Relay({ base: 'https://relay.example', key, deviceId: await deviceIdOf(key.public), name: 'Phone' });
  const seen = [];
  r.onPresence = (devices, known, pending) => seen.push({ devices, known, pending });
  await r.connect('token');
  return { r, relay, seen };
}

test('the relay roster reply gives the account mode, matched to its request', async (t) => {
  const { r, relay } = await connectTo(t, { roster: 'enforce' });

  const answer = await r.rosterGet();

  assert.deepEqual(answer, { mode: 'enforce' });
  assert.equal(relay.rosterAsked, 1);
});

test('a roster request the relay never answers (a pending device) ends as no answer, not as an error or a hang', async (t) => {
  const { r } = await connectTo(t, {});

  assert.equal(await r.rosterGet(50), null);
  assert.equal(r.busy, false);
});

test('a presence with nothing but pending is passed on as pending, and an ordinary one is not', async (t) => {
  const pending = await connectTo(t, { presence: { devices: [], pending: true } });
  await new Promise((resolve) => setTimeout(resolve, 20));
  assert.deepEqual(pending.seen, [{ devices: [], known: null, pending: true }]);

  const ordinary = await connectTo(t, { presence: { devices: [{ id: 'a'.repeat(32), name: 'Laptop', kind: 'host' }] } });
  await new Promise((resolve) => setTimeout(resolve, 20));
  assert.equal(ordinary.seen[0].pending, false);
});

test('a roster request still waiting when the socket closes ends at once as no answer and leaves no timer running', async (t) => {
  const { r, relay } = await connectTo(t, {});

  const waiting = r.rosterGet(600000);
  relay.socket.onclose({ code: 1006, reason: 'lost' });

  assert.equal(await waiting, null);
});

test('a roster request whose send throws (the socket closed after the open check) ends at once as no answer', async (t) => {
  const { r, relay } = await connectTo(t, {});
  relay.socket.send = () => { throw new Error('the socket is closed'); };

  const late = new Promise((resolve) => { const timer = setTimeout(() => resolve('still waiting'), 200); t.after(() => clearTimeout(timer)); });

  assert.equal(await Promise.race([r.rosterGet(600000), late]), null);
});

test('watching the registry subscribes first, then gets, and hands registry frames on in order', async (t) => {
  const { relay, FakeSocket } = fakeRelay({ early: true, capabilities: ['registryStreamV1'] });
  const real = globalThis.WebSocket;
  globalThis.WebSocket = FakeSocket;
  t.after(() => { globalThis.WebSocket = real; });
  const key = await P256KeyPair.generate();
  const r = await new Relay({ base: 'https://relay.example', key, deviceId: await deviceIdOf(key.public), name: 'Phone' }).connect('token');
  const got = [];
  r.onRegistry = (m, bytes) => got.push([m.t, bytes]);

  r.watchRegistry();
  assert.deepEqual(relay.sent.slice(-2), ['registry-subscribe', 'registry-get']);
  r.watchRegistry(false);
  assert.deepEqual(relay.sent.slice(-2), ['registry-get', 'registry-get'], 'asking again does not subscribe twice');
  assert.deepEqual(relay.registryGets, [1, 2]);
  assert.deepEqual(r.capabilities, ['registryStreamV1']);
  assert.equal(relay.hello.registry.maxFrameBytes, 131072);
  const frames = [{ t: 'registry', known: [] }, { t: 'registry-changed', machine: 'a', name: '\u00e9', removed: true }].map((m) => ` ${JSON.stringify(m)} `);
  for (const data of frames) { relay.socket.onmessage({ data }); }
  await new Promise((resolve) => { setTimeout(resolve, 10); });
  assert.deepEqual(got, frames.map((data) => [JSON.parse(data).t, utf8.encode(data).byteLength]));
});
