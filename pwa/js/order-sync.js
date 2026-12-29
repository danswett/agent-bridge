import { mergeOrder } from './order-merge.js';
import { canonical, fromMergeForm, LIMITS, parseOrder, toMergeForm } from './order-record.js';

// Unwired C1 boundary (session-order-roaming.md §§4-7). All dependencies are explicit:
// order.read()/write(text) persist canonical S2 plaintext synchronously/atomically; applyBatch(text)
// alone changes the drawn list; optional order.staged() says a written record is still undrawn, so a
// new engine releases it too. sealer.seal(text)/open(Uint8Array) are asynchronous.
// transport.get() returns {status:'ok',version,body}; absent is version 0/body null.
// put({version,body}) returns {status:'ok',version} or {status:'conflict'}.
// clock.now() is monotonic milliseconds. No timers: pull() retries queued work on reconnect
// or after the budget window. States describe this record only, never trust or live-set coverage.
function mergeText(local, remote) {
  const a = toMergeForm(parseOrder(local)), b = toMergeForm(parseOrder(remote));
  const merged = mergeOrder(a, b);
  const text = canonical(fromMergeForm(merged, { nowDay: 0 }));
  parseOrder(text);
  return text;
}

export function createOrderSync({ transport, sealer, order, clock }) {
  for (const [dependency, methods] of [[transport, ['get', 'put']], [sealer, ['seal', 'open']],
    [order, ['read', 'write', 'applyBatch']], [clock, ['now']]]) {
    if (methods.some((name) => typeof dependency?.[name] !== 'function')) {
      throw new TypeError('Explicit order-sync dependencies are required.');
    }
  }
  let version = 0, remoteText = null, staged = order.staged?.() === true, flight = null, again = false;
  let result = Object.freeze({ state: 'waiting', reason: null }), writes = [], lastTime = -Infinity;
  // A record staged before a reload is still owed its batch.
  try { staged = typeof order.pending === 'function' && order.pending() === true; } catch { staged = false; }
  const report = (state, reason = null) => { result = Object.freeze({ state, reason }); return result; };
  const fail = (reason) => report('not-fully-synced', reason);
  const validVersion = (n) => Number.isSafeInteger(n) && n >= 0;
  const validBody = (body) => body instanceof Uint8Array
    && body.byteLength >= LIMITS.overhead && body.byteLength <= LIMITS.bytes;
  async function cycle() {
    let phase = 'transport-get';
    try {
      // Always re-read, including after an uncertain put. Never replay an unacknowledged effect.
      for (let attempt = 0; attempt < 3; attempt += 1) {
        phase = 'transport-get';
        const got = await transport.get();
        if (got?.status === 'waiting') { return report('waiting', 'transport-waiting'); }
        if (got?.status !== 'ok' || !validVersion(got.version) || got.version < version) { return fail(phase); }
        let opened = null;
        if (got.body !== null) {
          if (!validBody(got.body) || got.version === 0) { return fail('remote-body'); }
          phase = 'sealer-open';
          opened = await sealer.open(got.body.slice());
          phase = 'remote-record';
          parseOrder(opened);
        } else if (got.version !== 0) { return fail('remote-body'); }
        phase = 'local-record';
        const local = order.read();
        parseOrder(local);
        phase = 'merge-record';
        const merged = opened === null ? local : mergeText(local, opened);
        if (merged !== local) {
          phase = 'order-write';
          order.write(merged);
          staged = true;
        }
        version = got.version; remoteText = opened;
        if (merged === remoteText) { return report('synced'); }
        phase = 'clock';
        let now = clock.now();
        if (!Number.isFinite(now) || now < lastTime) { return fail(phase); }
        lastTime = now;
        writes = writes.filter((time) => now - time < 60000);
        if (writes.length >= 30) { return fail('write-budget'); }
        phase = 'sealer-seal';
        const body = await sealer.seal(merged);
        if (!validBody(body)) { return fail('sealed-body'); }
        phase = 'clock';
        now = clock.now();
        if (!Number.isFinite(now) || now < lastTime) { return fail(phase); }
        lastTime = now;
        writes = writes.filter((time) => now - time < 60000);
        if (writes.length >= 30) { return fail('write-budget'); }
        // Reserve before awaiting put, so conflicts, failures and lost replies all count.
        writes.push(now);
        phase = 'transport-put';
        const put = await transport.put({ version, body: body.slice() });
        if (put?.status === 'conflict') { continue; }
        if (put?.status !== 'ok' || put.version !== version + 1 || !validVersion(put.version)) { return fail(phase); }
        version = put.version; remoteText = merged;
        phase = 'local-record';
        if (order.read() === merged) { return report('synced'); }
      }
      return fail('retry-limit');
    } catch { return fail(phase); }
  }
  function schedule() {
    again = true;
    if (!flight) {
      flight = Promise.resolve().then(async () => {
        try {
          do { again = false; await cycle(); } while (again);
          return result;
        } finally { flight = null; }
      });
    }
    return flight;
  }
  return Object.freeze({
    push: schedule,
    pull: schedule,
    onChanged(next) {
      if (!validVersion(next)) { return Promise.resolve(fail('changed-version')); }
      return next > version || result.state !== 'synced' ? schedule() : Promise.resolve(result);
    },
    releaseBatch() {
      if (!staged) { return false; }
      const text = order.read();
      parseOrder(text);
      order.applyBatch(text);
      staged = false;
      return true;
    },
    get result() { return result; },
  });
}
