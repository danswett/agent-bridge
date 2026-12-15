import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { createHash, createPrivateKey, generateKeyPairSync, sign } from 'node:crypto';
import { FleetRegistryReader, registrySignedBytes } from '../../js/fleet-registry-reader.js';
import { RosterVerifier } from '../../js/roster/verifier.js';
import { parseEntry } from '../../js/roster/entry.js';
import { base64Url } from '../../js/roster/codec.js';
import { frame, utf8 } from '../../js/roster/framing.js';
import { fromRaw } from '../../js/roster/p256.js';
import { parseStrict } from '../../js/roster/strict-json.js';

const vectors = JSON.parse(readFileSync(new URL('../../../docs/protocol/vectors/roster-state.json', import.meta.url)));
const scenario = vectors.scenarios.find((s) => s.name === 'host-sign');
const oracle = JSON.parse(readFileSync(new URL('../../../docs/protocol/vectors/fleet-registry-signing.json', import.meta.url)));
const fields = JSON.parse(readFileSync(new URL('../../../docs/protocol/vectors/registry-fields.json', import.meta.url)));
const canonical = (v) => JSON.stringify(v, (_, x) => x && !Array.isArray(x) && typeof x === 'object'
  ? Object.fromEntries(Object.keys(x).filter((k) => k !== 'sig').sort().map((k) => [k, x[k]])) : x);

async function setup() {
  const roster = new RosterVerifier(vectors.account, vectors.generation, () => 0, { acceptHostSign: true });
  for (const e of scenario.entries) assert.equal((await roster.offer([await parseEntry(utf8(e.wrapper))]))[0].verdict, 'accepted');
  const point = roster.graph.at(roster.state.activeAdd(scenario.devices.H)).body.device.hostSign;
  const key = createPrivateKey({ format: 'jwk', key: { kty: 'EC', crv: 'P-256',
    x: base64Url(point.slice(1, 33)), y: base64Url(point.slice(33)),
    d: createHash('sha256').update('agent-bridge roster test key H sign').digest('base64url') } });
  let now = Date.parse('2026-11-12T18:00:00Z');
  const options = { account: vectors.account, generation: vectors.generation, roster: () => roster, now: () => now };
  const reader = new FleetRegistryReader(options);
  const make = (changes = {}, signer = key, base = oracle.record) => {
    const record = { ...structuredClone(base), machine: scenario.devices.H, ...changes };
    delete record.sig;
    record.sig = base64Url(fromRaw(sign('sha256', frame(utf8(oracle.context), utf8(canonical(record))), { key: signer, dsaEncoding: 'ieee-p1363' })));
    return { machine: record.machine, online: true, record };
  };
  const read = (f, r = reader) => r.read([utf8(JSON.stringify(f))]);
  return { roster, reader, options, make, read, key, advance: (ms) => { now += ms; } };
}

test('only an active host add in the pinned account and generation verifies a record', async () => {
  const s = await setup();
  assert.equal((await s.read(s.make()))[0].verified, true);
  for (const changes of [{ account: 'other' }, { generation: 'other' }, { roster: () => null }]) {
    assert.deepEqual(await s.read(s.make(), new FleetRegistryReader({ ...s.options, ...changes })), []);
  }
  assert.deepEqual(await s.read({ ...s.make(), machine: scenario.devices.G }), []);
  s.roster.acceptHostSign = false;
  assert.deepEqual(await s.read(s.make(), new FleetRegistryReader(s.options)), []);
});

test('a signed byte-bounded record preserves more than sixty-four session rows', async () => {
  const s = await setup();
  const sessions = Array.from({ length: 65 }, (_, i) => ({ id: i.toString(16).padStart(16, '0'),
    node: `agent_bridge_${i.toString(16).padStart(16, '0')}`, state: 'idle', since: oracle.record.at }));
  const offered = s.make({ sessions, truncated: false, total: undefined });
  assert.ok(utf8(JSON.stringify(offered.record)).length < 16384);
  const accepted = await s.read(offered);
  assert.equal(accepted.length, 1);
  assert.deepEqual(accepted[0].sessions, sessions);
  const oversized = s.make({ sessions: [...sessions, ...sessions, ...sessions], truncated: false, total: undefined, seq: 3 });
  assert.ok(utf8(JSON.stringify(oversized.record)).length > 16384);
  assert.ok(utf8(JSON.stringify(oversized)).length <= 24576);
  assert.deepEqual(await s.read(oversized), []);
});

test('signed singleton page metadata preserves rows and cannot be stripped', async () => {
  const s = await setup();
  const offered = s.make({ page: 0, pages: 1 });
  const stripped = { ...offered, record: { ...offered.record, page: undefined, pages: undefined } };
  assert.deepEqual(await s.read(stripped), []);
  assert.deepEqual((await s.read(offered))[0]?.sessions, offered.record.sessions);
});

test('signed native launch metadata preserves session rows without granting or exposing launch choices', async () => {
  const s = await setup();
  const offered = s.make({ launch: { v: 1, launchRequest: true,
    agents: [{ id: 'copilot', models: ['gpt-6.1-sol'], efforts: [], contexts: [] }],
    workspaces: [{ label: 'repo', isolate: true }] } });
  const tampered = structuredClone(offered);
  tampered.record.launch.workspaces[0].label = 'other';
  assert.deepEqual(await s.read(tampered), []);
  assert.deepEqual(await s.read(offered), [{ machine: offered.machine, online: true,
    sessions: offered.record.sessions, truncated: offered.record.truncated, verified: true }]);
  assert.deepEqual(await s.read(offered), []);
});

test('lane parking errors are signed closed metadata, never prompt text or idle', async () => {
  const s = await setup();
  const error = { kind: 'not-responding', code: 'lane-parked', reason: 'foreign-draft' };
  const parked = { ...oracle.record.sessions[0], state: 'errored', error, startedAt: '2026-11-17T18:00:00Z' };
  assert.deepEqual(await s.read(s.make({ sessions: [{ ...parked, error: { ...error, text: 'draft' } }] })), []);
  assert.deepEqual(await s.read(s.make({ sessions: [{ ...parked, error: { ...error, reason: 'draft' } }] })), []);
  assert.equal((await s.read(s.make({ sessions: [parked] })))[0].sessions[0].state, 'errored');
});

test('signed session health preserves known zero and positive counters and rejects invalid metadata', async () => {
  const s = await setup();
  const base = oracle.record.sessions[0];
  for (const health of [{ compactions: -1 }, { compactions: 2147483648 }, { transcriptBytes: -1 },
    { transcriptBytes: '1' }, { transcriptBytesUnavailable: 'private path' }, { effort: 'private text' },
    { contextTier: 'x'.repeat(65) }, { transcriptBytes: 0, transcriptBytesUnavailable: 'not-found' }]) {
    assert.deepEqual(await s.read(s.make({ sessions: [{ ...base, ...health }] })), []);
  }
  for (const [seq, health] of [[2, { compactions: 0, transcriptBytes: 0, effort: 'medium', contextTier: 'long' }],
    [3, { compactions: 2147483647, transcriptBytes: 123456789 }],
    [4, { transcriptBytesUnavailable: 'access-denied' }], [5, {}]]) {
    const row = { ...base, ...health };
    assert.deepEqual((await s.read(s.make({ seq, sessions: [row] })))[0]?.sessions, [row]);
  }
});

test('tampering, missing signatures, wrong keys and malformed signed schemas are dropped', async () => {
  const s = await setup();
  const bad = s.make(); bad.record.sessions[0].node = 'agent_bridge_0000000000000002';
  const unsigned = s.make(); delete unsigned.record.sig;
  const wrongKey = generateKeyPairSync('ec', { namedCurve: 'prime256v1' }).privateKey;
  for (const f of [bad, unsigned, { machine: 'host-test', online: true, record: oracle.record },
    s.make({}, wrongKey),
    ...oracle.refusedSignatures.map((sig) => ({ ...s.make(), record: { ...s.make().record, sig } })),
    s.make({ extra: 'not allowed' }), s.make({ at: [oracle.record.at] }),
    ...[{ page: 0 }, { pages: 1 }, { page: null, pages: 1 }, { page: '0', pages: 1 },
      { page: 0, pages: '1' }, { page: 0, pages: 0 }, { page: -1, pages: 1 },
      { page: 1, pages: 1 }, { page: 0, pages: 2 }].map((metadata) => s.make(metadata)),
    s.make({ sessions: [{ ...oracle.record.sessions[0], state: 'unknown' }] })]) {
    assert.deepEqual(await s.read(f), []);
  }
  const duplicate = JSON.stringify(s.make()).replace('"seq":2', '"seq":2,"seq":2');
  assert.deepEqual(await s.reader.read([utf8(duplicate)]), []);
  assert.equal((await s.read(s.make())).length, 1);
});

test('signed machine health preserves sessions without exposing health and stays signature bound', async () => {
  const s = await setup();
  const offered = s.make({ health: { hostVersion: { value: '0.1.123', observedAt: oracle.record.at } } });
  const tampered = structuredClone(offered);
  tampered.record.health.hostVersion.value = '9.9.9';
  assert.deepEqual(await s.read(tampered), []);
  const accepted = await s.read(offered);
  assert.deepEqual(accepted[0].sessions, offered.record.sessions);
  assert.equal(accepted[0].verified, true);
  assert.equal(Object.hasOwn(accepted[0], 'health'), false);
});

test('authority changing during WebCrypto verification discards the in-flight record', async () => {
  const s = await setup();
  let calls = 0;
  const reader = new FleetRegistryReader({ ...s.options, roster: () => calls++ === 0 ? s.roster : null });
  assert.deepEqual(await s.read(s.make(), reader), []);
  const offline = { ...s.make(), online: false };
  assert.deepEqual(await s.read(offline), [{ machine: offline.machine, online: false, sessions: offline.record.sessions, truncated: true, verified: true }]);
});

test('canonical signing bytes match the existing C1 shared oracle', () => {
  for (const record of [oracle.record, oracle.equivalent]) {
    assert.equal(Buffer.from(registrySignedBytes(parseStrict(utf8(JSON.stringify(record)), 'record'))).toString('hex'), oracle.signedHex);
  }
});

test('model and context share native signing bytes and retain signed session rows', async (t) => {
  for (const vector of oracle.modelContext) {
    await t.test(vector.json, async () => {
      const node = parseStrict(utf8(vector.json), 'record');
      assert.deepEqual(registrySignedBytes(node), frame(utf8(oracle.context), utf8(vector.canonical)));
      const s = await setup();
      const row = { ...oracle.record.sessions[0], ...JSON.parse(vector.json).sessions[0] };
      let text = canonical(s.make({ sessions: [row] }).record);
      // Retain the oracle's numeric tokens rather than JSON.stringify's rounded values.
      for (const [, name, raw] of vector.canonical.matchAll(/"(percent|windowTokens|usedTokens)":([^,}]+)/g)) {
        text = text.replace(new RegExp(`"${name}":[^,}]+`), `"${name}":${raw}`);
      }
      const sig = base64Url(fromRaw(sign('sha256', frame(utf8(oracle.context), utf8(text)), { key: s.key, dsaEncoding: 'ieee-p1363' })));
      const bytes = utf8(`{"machine":"${scenario.devices.H}","record":${text.slice(0, -1)},"sig":"${sig}"}}`);
      assert.deepEqual(await s.reader.read([utf8(new TextDecoder().decode(bytes).replace('"working"', '"idle"'))]), []);
      assert.deepEqual((await s.reader.read([bytes]))[0]?.sessions, [row]);
    });
  }
});

// R-F09 (#6407): every member the relay admits, and every published state, reaches the reader; anything else still refuses.
test('a production-shaped row with every admitted column group and state verifies', async () => {
  const s = await setup();
  const at = oracle.record.at;
  let seq = 10;
  const row = {
    ...oracle.record.sessions[0], sessionId: '12345678-90ab-cdef-1111-111111111111', sessionRole: 'lead', displayRole: 'builder',
    fieldObservedAt: { state: at }, attention: 'none', openAsks: 0, observedAt: at, startedAt: '2026-11-17T18:00:00Z',
    activationId: 'a'.repeat(32), errorSupport: 'durable-v1', error: null, screenIdle: true, mainInputReady: true, screenObservedAt: at,
  };
  for (const state of ['working', 'waiting', 'idle', 'ending', 'errored', 'awaitingAnswer']) {
    const accepted = await s.read(s.make({ sessions: [{ ...row, state }], seq: seq++ }));
    assert.deepEqual(accepted[0]?.sessions, [{ ...row, state }], state);
  }
  assert.deepEqual(await s.read(s.make({ sessions: [{ ...row, prompt: 'x' }], seq: seq++ })), []);
  assert.deepEqual(await s.read(s.make({ sessions: [{ ...row, state: 'busy' }], seq: seq++ })), []);
});

test('a waiting row keeps its closed form wait and any other wait drops the record', async () => {
  const s = await setup();
  const row = { ...oracle.record.sessions[0], state: 'waiting', wait: { kind: 'form', since: oracle.record.at } };
  assert.deepEqual((await s.read(s.make({ sessions: [row] })))[0].sessions, [row]);
  // Roster cut 14 (#5728): a tool-permission approval is a waiting row's wait too; refused, it dropped the whole machine record.
  const approval = { ...row, wait: { kind: 'approval', since: oracle.record.at } };
  assert.deepEqual((await s.read(s.make({ sessions: [approval] }), new FleetRegistryReader(s.options)))[0]?.sessions, [approval]);
  for (const changes of [{ state: 'idle' }, { wait: null }, { wait: { kind: 'tool', since: oracle.record.at } },
    { wait: { kind: 'form' } }, { wait: { kind: 'form', since: 'soon' } }, { wait: { ...row.wait, extra: 1 } }]) {
    // A fresh reader each, so the schema refuses it, not the replay of a sequence already read.
    assert.deepEqual(await s.read(s.make({ sessions: [{ ...row, ...changes }] }), new FleetRegistryReader(s.options)), [], JSON.stringify(changes));
  }
});

test('model and context fields remain bounded closed metadata', async () => {
  const s = await setup();
  const usage = { windowTokens: 200000, usedTokens: 50000, percent: 25.5, coverage: 'partial' };
  for (const fields of [{ model: '' }, { model: 'x'.repeat(65) }, { model: 'bad model' }, { model: 'x\n' }, { model: 1 },
    { contextUse: null }, { contextUse: { ...usage, extra: 1 } }, { contextUse: { ...usage, coverage: 'future' } },
    ...['windowTokens', 'usedTokens', 'percent'].flatMap((key) => [{ contextUse: { ...usage, [key]: -1 } },
      { contextUse: Object.fromEntries(Object.entries(usage).filter(([k]) => k !== key)) }]),
    { contextUse: { ...usage, windowTokens: 1.5 } }, { contextUse: { ...usage, percent: 100.5 } }]) {
    assert.deepEqual(await s.read(s.make({ sessions: [{ ...oracle.record.sessions[0], ...fields }] })), []);
  }
  for (const json of ['{"seq":25.5}', '{"sessions[].contextUse.percent":25.5}',
    '{"sessions":{"[]":{"contextUse":{"percent":25.5}}}}',
    '{"sessions":[{"contextUse":{"windowTokens":9223372036854775808}}]}',
    ...['-0.5', '100.5', '1e400'].map((percent) => `{"sessions":[{"contextUse":{"percent":${percent}}}]}`)]) {
    assert.throws(() => registrySignedBytes(parseStrict(utf8(json), 'record')), RangeError);
  }
});

test('shared registry fields agree on optional process starts and count-relative totals', async () => {
  for (const vector of fields.validation) {
    const s = await setup();
    const record = structuredClone(fields.record);
    Object.assign(record, vector.record);
    if (vector.session) Object.assign(record.sessions[0], vector.session);
    const result = await s.read(s.make({ at: oracle.record.at }, s.key, record));
    assert.equal(result.length, vector.error ? 0 : 1, vector.name);
    if (!vector.error) assert.deepEqual(result[0].sessions, record.sessions, vector.name);
  }
});

test('freshness uses the fake reader clock in both directions and never trusts relay liveness', async () => {
  const s = await setup();
  s.advance(60000);
  assert.equal((await s.read(s.make()))[0].verified, true);
  s.advance(1);
  assert.deepEqual(await s.read(s.make(), new FleetRegistryReader(s.options)), []);
  s.advance(-120002);
  assert.deepEqual(await s.read(s.make(), new FleetRegistryReader(s.options)), []);
});

test('concurrent reads cannot accept a replay; restart needs a later signed time', async () => {
  const s = await setup();
  const results = await Promise.all([s.read(s.make()), s.read(s.make())]);
  assert.equal(results.flat().length, 1);
  assert.deepEqual(await s.read(s.make({ seq: 1 })), []);
  assert.deepEqual(await s.read(s.make({ epoch: '1111111111111111', seq: 1 })), []);
  assert.equal((await s.read(s.make({ epoch: '1111111111111111', seq: 1, at: '2026-11-12T18:00:01Z' }))).length, 1);
  assert.deepEqual(await s.read(s.make({ seq: 3 })), []);
});

test('sequence ordering retains all signed int64 bits rather than rounded JavaScript numbers', async () => {
  const s = await setup();
  for (const [seq, count] of [['9007199254740992', 1], ['9007199254740993', 1], ['9007199254740992', 0]]) {
    const text = canonical(s.make().record).replace('"seq":2', `"seq":${seq}`);
    const sig = base64Url(fromRaw(sign('sha256', frame(utf8(oracle.context), utf8(text)), { key: s.key, dsaEncoding: 'ieee-p1363' })));
    const bytes = utf8(`{"machine":"${scenario.devices.H}","record":${text.slice(0, -1)},"sig":"${sig}"}}`);
    const result = await s.reader.read([bytes]);
    assert.equal(result.length, count);
  }
});
