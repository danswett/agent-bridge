import { RosterVerifier } from './roster/verifier.js';
import { parseStrict } from './roster/strict-json.js';
import { RosterFormatError } from './roster/refusal.js';
import { fromBase64Url } from './roster/codec.js';
import { frame, utf8 } from './roster/framing.js';
import { checkRosterSignature, verify } from './roster/p256.js';
import { isUtc } from './roster/entry.js';
import { instant, instantOfMs, compareInstants } from './roster/commands.js';
import { sessionMembers, sessionStates } from './roster/field-catalog.js';

const recordFields = ['v', 'machine', 'epoch', 'seq', 'at', 'truncated', 'total', 'sessions', 'launch', 'health', 'page', 'pages', 'sig'];
// Every member the relay admits (generated from RosterFieldCatalog, R-F09 #6407); the relay has checked their values and the
// host signature covers them. The members below that this reader interprets keep their own checks.
const sessionFields = sessionMembers;
const optionId = (v) => typeof v === 'string' && /^[A-Za-z0-9][A-Za-z0-9._:[\]-]{0,63}$/.test(v);
const unavailable = (v) => ['path-unavailable', 'not-a-file', 'not-found', 'access-denied', 'io-error', 'invalid-path'].includes(v);
const laneError = (v) => members(v, ['kind', 'code', 'reason']) && Object.keys(v).length === 3
  && v.kind === 'not-responding' && v.code === 'lane-parked' && ['composer-unverified', 'foreign-draft'].includes(v.reason);
// The wait axis (Decision 4): a waiting row's closed wait, a form or (roster cut 14, #5728) a tool-permission approval, nothing else.
const wait = (s) => s.state === 'waiting' && members(s.wait, ['kind', 'since']) && Object.keys(s.wait).length === 2
  && ['form', 'approval'].includes(s.wait.kind) && typeof s.wait.since === 'string' && s.wait.since.length <= 40 && !Number.isNaN(Date.parse(s.wait.since));
const hex16 = (v) => typeof v === 'string' && /^[0-9a-f]{16}$/.test(v);
const members = (v, allowed) => v && typeof v === 'object' && !Array.isArray(v) && Object.keys(v).every((k) => allowed.includes(k));
const contextUse = (v) => members(v, ['windowTokens', 'usedTokens', 'percent', 'coverage']) && Object.keys(v).length === 4
  && Number.isInteger(v.windowTokens) && v.windowTokens >= 0 && Number.isInteger(v.usedTokens) && v.usedTokens >= 0
  && Number.isFinite(v.percent) && v.percent >= 0 && v.percent <= 100 && ['complete', 'partial', 'unknown'].includes(v.coverage);
const canonical = (n, root = false, path = []) => {
  if (n.t === 'object') return `{${n.members.filter(([k]) => !root || k !== 'sig').sort(([a], [b]) => a < b ? -1 : a > b ? 1 : 0)
    .map(([k, v]) => `${JSON.stringify(k)}:${canonical(v, false, [...path, k])}`).join(',')}}`;
  if (n.t === 'array') return `[${n.items.map((v) => canonical(v, false, [...path, null])).join(',')}]`;
  if (n.t === 'number') {
    if (/^-?(0|[1-9]\d*)$/.test(n.raw) && BigInt(n.raw) >= -(1n << 63n) && BigInt(n.raw) < 1n << 63n) return BigInt(n.raw).toString();
    if (path.length === 4 && path[0] === 'sessions' && path[1] === null && path[2] === 'contextUse' && path[3] === 'percent'
      && Number.isFinite(Number(n.raw)) && Number(n.raw) >= 0 && Number(n.raw) <= 100) return n.raw;
    throw new RangeError('registry integer');
  }
  return n.t === 'string' ? JSON.stringify(n.v) : n.t;
};
export const registrySignedBytes = (record) => frame(utf8('agent-bridge fleet registry v1'), utf8(canonical(record, true)));

function schema(r, machine) {
  return members(r, recordFields) && r.v === 1 && r.machine === machine && hex16(r.epoch)
    && typeof r.seq === 'number' && r.seq >= 1 && typeof r.at === 'string' && isUtc(r.at) && typeof r.truncated === 'boolean'
    && typeof r.sig === 'string' && r.sig.length <= 256 && Array.isArray(r.sessions)
    && ((!Object.hasOwn(r, 'page') && !Object.hasOwn(r, 'pages')) || (r.page === 0 && r.pages === 1))
    && (r.total === undefined || (r.truncated && Number.isInteger(r.total) && r.total > r.sessions.length && r.total <= 2147483647))
    && r.sessions.every((s) => members(s, sessionFields) && hex16(s.id) && typeof s.node === 'string'
      && s.node.startsWith('agent_bridge_') && hex16(s.node.slice(13)) && sessionStates.includes(s.state)
      // A durable error (errorSupport present, #6398) has its own closed shape, checked by the relay; only the legacy lane error is read here.
      && (s.error === undefined || s.errorSupport !== undefined || laneError(s.error))
      && (s.model === undefined || (typeof s.model === 'string' && /^[A-Za-z0-9][A-Za-z0-9._:[\]-]{0,63}$/.test(s.model)))
      && (s.compactions === undefined || (Number.isInteger(s.compactions) && s.compactions >= 0 && s.compactions <= 2147483647))
      && (s.transcriptBytes === undefined || (Number.isInteger(s.transcriptBytes) && s.transcriptBytes >= 0))
      && (s.transcriptBytesUnavailable === undefined || (s.transcriptBytes === undefined && unavailable(s.transcriptBytesUnavailable)))
      && (s.effort === undefined || optionId(s.effort)) && (s.contextTier === undefined || optionId(s.contextTier))
      && (s.contextUse === undefined || contextUse(s.contextUse))
      && (s.wait === undefined || wait(s))
      && typeof s.since === 'string' && isUtc(s.since)
      && (!Object.hasOwn(s, 'startedAt') || (typeof s.startedAt === 'string' && s.startedAt.length === 20 && isUtc(s.startedAt)))
      && (s.name === undefined || (typeof s.name === 'string' && /^[\x20-\x7e]{1,64}$/.test(s.name))));
}

// C1's reader contract, ported for the PWA. The caller supplies retained, independently pinned
// roster state. No relay frame, setting or reader option switches roster v2 on.
export class FleetRegistryReader {
  #last = new Map();
  #queue = Promise.resolve();
  constructor({ account, generation, roster, now = () => Date.now() }) {
    Object.assign(this, { account, generation, roster, now });
  }

  read(frames) {
    const run = this.#queue.then(() => this.#read(frames));
    this.#queue = run.catch(() => {});
    return run;
  }

  async #read(frames) {
    const accepted = [];
    for (const bytes of frames) {
      try {
        if (bytes.length > 24576) continue;
        const parsed = parseStrict(bytes, 'registry');
        const node = parsed.get?.('record');
        if (!node) continue;
        const text = canonical(node);
        const record = JSON.parse(text);
        const message = JSON.parse(new TextDecoder().decode(bytes));
        if (utf8(text).length > 16384 || !schema(record, message.machine)) continue;
        const roster = this.roster();
        if (!(roster instanceof RosterVerifier) || !roster.acceptHostSign || roster.account !== this.account || roster.generation !== this.generation) continue;
        const add = roster.state.activeAdd(message.machine);
        if (add === null || roster.signerKeyCollides(add)) continue;
        const device = roster.graph.at(add).body.device;
        if (device.kind !== 'host' || !device.hostSign) continue;
        const signature = fromBase64Url(record.sig, 'registry.sig');
        checkRosterSignature(signature, 'registry.sig');
        if (!await verify(device.hostSign, registrySignedBytes(node), signature)) continue;
        // Verification yields to WebCrypto: recheck authority and freshness before committing.
        if (this.roster() !== roster || !roster.acceptHostSign || roster.account !== this.account || roster.generation !== this.generation
          || roster.state.activeAdd(message.machine) !== add || roster.signerKeyCollides(add)) continue;
        const at = instant(record.at);
        const now = instantOfMs(this.now());
        if (compareInstants(at, { ...now, seconds: now.seconds - 60 }) < 0 || compareInstants(at, { ...now, seconds: now.seconds + 60 }) > 0) continue;
        const seq = BigInt(node.get('seq').raw);
        const old = this.#last.get(message.machine);
        if (old && (old.epoch === record.epoch ? seq <= old.seq : compareInstants(at, old.at) <= 0)) continue;
        this.#last.set(message.machine, { epoch: record.epoch, seq, at });
        accepted.push({ machine: message.machine, online: message.online === true, sessions: record.sessions, truncated: record.truncated, verified: true });
      } catch (e) {
        if (!(e instanceof RosterFormatError) && !(e instanceof RangeError)) throw e;
      }
    }
    return accepted;
  }
}
