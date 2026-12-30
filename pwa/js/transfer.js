// Bringing a session that ended on one machine to another: docs/protocol/v1-transfer.md.
// This device signs a command for the machine the session is on, naming it, the session and the
// machine that receives it, and sends session.launch with it to that machine, which carries it.
// Mirrors src/AgentBridge.Host/SignedCommands.cs: the device key is an ECDH key WebCrypto will not
// let sign, so the signature is a MAC under a key from ECDH between this device and the machine
// it is for, which only those two can make.
//
//   key = HKDF-SHA256(ikm: ECDH(this device, machine), salt: "agent-bridge command v1",
//                     info: "<this device id>|<machine device id>", 32 bytes)
//   mac = HMAC-SHA256(key, the body's exact UTF-8 bytes)
import { utf8 } from './bytes.js';
import { toBase64url } from './blobs.js';
import { deviceIdOf } from './identity.js';
import { BYPASS, trustAction } from './launch.js';
import { nowArgs } from './update.js';

export const TRANSFER = Object.freeze({
  capability: 'sessions.transfer',
  serve: 'sessions.transfer.serve',
  action: 'session.transfer',
});

// How long a command may be carried out for: the host takes at most ten minutes.
export const COMMAND_LIFETIME_S = 5 * 60;
// A press that manages a machine lives at most two minutes from signing (ManageProtocol.MaxLifetime),
// Update now's included (#1159): one older is refused expired.
export const PRESS_LIFETIME_S = 2 * 60;

const subtle = () => globalThis.crypto.subtle;

// The MAC key shared by this device (key, a P256KeyPair) and a machine (its public key).
export async function commandKey(key, machinePublic, signerId, machineId) {
  const z = await key.dh(machinePublic);
  const ikm = await subtle().importKey('raw', z, 'HKDF', false, ['deriveBits']);
  const bits = await subtle().deriveBits({ name: 'HKDF', hash: 'SHA-256', salt: utf8.encode('agent-bridge command v1'), info: utf8.encode(`${signerId}|${machineId}`) }, ikm, 256);
  return new Uint8Array(bits);
}

export async function macOf(keyBytes, bodyBytes) {
  const k = await subtle().importKey('raw', keyBytes, { name: 'HMAC', hash: 'SHA-256' }, false, ['sign']);
  return new Uint8Array(await subtle().sign('HMAC', k, bodyBytes));
}

// A signed command for the machine with machinePublic: { body, by, mac }, each base64url. to is
// the machine that acts on it; omitted, the machine it is signed for. question and shown: an
// escaped approval's confirmation names the question and what was read (#803), in the order the
// host's CommandTarget writes them, and nothing else does. args: a management command's arguments
// (#801), signed after expiresAt as the host's CommandBody writes them; absent for everything else.
// lifetimeS: how long it may be carried out for, from now.
export async function signCommand({ key, deviceId, machinePublic, action, session, to, question, shown, args, now = Date.now(), request = globalThis.crypto.randomUUID(), lifetimeS = COMMAND_LIFETIME_S }) {
  const machine = await deviceIdOf(machinePublic);
  const issuedAt = Math.floor(now / 1000);
  const target = { machine, session };
  if (question !== undefined) { target.question = question; }
  if (shown !== undefined) { target.shown = shown; }
  const fields = {
    v: 1,
    action,
    request,
    principal: { kind: 'user', device: deviceId },
    target,
    to: to ?? machine,
    issuedAt,
    expiresAt: issuedAt + lifetimeS,
  };
  if (args !== undefined) { fields.args = args; }
  const body = utf8.encode(JSON.stringify(fields));
  const mac = await macOf(await commandKey(key, machinePublic, deviceId, machine), body);
  return { body: toBase64url(body), by: toBase64url(key.public), mac: toBase64url(mac) };
}

// A signed session.transfer command.
export function signTransfer({ session, to, ...rest }) {
  return signCommand({ ...rest, action: TRANSFER.action, session, to });
}

// A signed launch.trust.answer command, for one choice on one question, for the machine asking
// it (docs/protocol/v1-launch.md, "Folder trust").
export function signTrust({ question, choice, ...rest }) {
  return signCommand({ ...rest, action: trustAction(choice), session: question });
}

// #1008: the person's yes to Claude's Bypass Permissions warning, for one launch: its request is the launch's own, and so is
// target.session, with target.shown the digest of the words shown (BYPASS.shown).
export function signBypass({ request, ...rest }) {
  return signCommand({ ...rest, action: BYPASS.action, session: request, shown: BYPASS.shown, request });
}

// The confirmation of an approval with escaped characters (#803, docs/protocol/v1-sessions.md,
// "Escaped approvals"): signed when its button is pressed, for this session, this question and the
// digest of the message as this device has it, with the answer's own request.
export const ESCAPED_ACTION = 'session.approve:escaped';
export function signEscapedApproval({ session, question, shown, request, ...rest }) {
  return signCommand({ ...rest, action: ESCAPED_ACTION, session, question, shown, request });
}

// An Update now press (#1159, docs/protocol/v1-update.md "The press"): for this machine alone, no
// session, its request only inside, and args binding now, the release shown and what the
// confirmation showed (accept, absent for one press on a quiet machine). Lives PRESS_LIFETIME_S.
export const UPDATE_NOW_ACTION = 'update.install.now';
export function signUpdateNow({ release, accept = null, unchecked = false, request, ...rest }) {
  return signCommand({ ...rest, action: UPDATE_NOW_ACTION, request, args: nowArgs({ release, accept, unchecked }), lifetimeS: PRESS_LIFETIME_S });
}

// The sessions the account's other machines offer for a transfer, each with its machine's static
// key, which the command is signed for (#7708, docs/protocol/v1-transfer.md). sources are those
// machines whose link is up and hands sessions on, as the page keeps them: [{ hostId, machineName,
// key, read }], where read() is that link's kept launch.options (asked again on that link only
// when it may be out of date), never a channel opened to look. Out: [{ hostId, machineName, key,
// resumable }] newest first, and [{ hostId, machineName, failed: true }] for one whose read failed
// or did not answer within deadlineMs; one with nothing to hand on is left out (onUpdate is told it, empty).
// Lookups under way: the connection doesn't rest under one (main.js busy), or Launch would show a
// list cut short that nothing asks again for.
export const SOURCES_DEADLINE_MS = 15000;
let collecting = 0;
export const collectingRemote = () => collecting > 0;

export async function collectRemote(args) {
  collecting += 1;
  try { return await collectEach(args); } finally { collecting -= 1; }
}

// onUpdate(list, pending), as each source settles: the list so far in the same shape, and the hostIds still waiting, so an answer
// already kept shows at once rather than behind the slowest machine's deadline.
async function collectEach({ sources, deadlineMs = SOURCES_DEADLINE_MS, onUpdate }) {
  const newest = (a, b) => (Date.parse(b.updatedAt) || 0) - (Date.parse(a.updatedAt) || 0);
  const settled = new Array(sources.length);
  const done = new Set();
  const publish = () => onUpdate?.(settled.filter(Boolean), sources.filter((_, i) => !done.has(i)).map((s) => s.hostId));
  const out = await Promise.all(sources.map(async (source) => {
    const { hostId, read } = source;
    let timer;
    const late = new Promise((_, reject) => { timer = setTimeout(() => { source.abort?.(); reject(new Error('it did not answer')); }, deadlineMs); });
    try {
      const options = await Promise.race([Promise.resolve().then(read), late]);
      // One with nothing to hand on is told at once (empty), so its old sessions go then, but left out of the end (Copilot review, #8868).
      return { hostId, machineName: source.machineName, key: source.key, resumable: [...options.resumable].sort(newest) };
    } catch {
      return { hostId, machineName: source.machineName, failed: true };
    } finally { clearTimeout(timer); }
  }).map((p, i) => p.then((entry) => { settled[i] = entry; done.add(i); publish(); return entry; })));
  return out.filter((m) => m.failed || m.resumable.length > 0);
}

// Which source each of the account's other machines is read through (presence entries, skip: this device and the target): a link
// that is open and hands sessions on, through read(hostId), its kept answer; one with no link (host-session.js links only those shown)
// through unlinked(hostId, name), a short channel. One whose link is not open yet is named as not answering (it may hold sessions), never
// left out unsaid; an open link with no key or no TRANSFER.serve is asked over a short channel too, under the same deadline (Eng R7b).
// shown: the ids of the links this page still keeps for machines it shows, which a restart may have taken out of presence for now: each
// is a source too, so one that cannot answer is named and keeps a session picked on it (Copilot review, #8868).
export function transferSourcesOf({ presence, shown = [], skip, linkOf, nameOf, read, unlinked }) {
  const absent = shown.filter((id) => !presence.some((d) => d.id === id)).map((id) => ({ kind: 'host', id, name: null }));
  return [...presence, ...absent].flatMap((d) => {
    if (d.kind !== 'host' || skip.includes(d.id)) { return []; }
    const link = linkOf(d.id);
    if (!link) { return [unlinked(d.id, d.name || 'another machine')]; }
    const machineName = nameOf(d.id) ?? d.name ?? 'another machine';
    if (link.phase !== 'open') { return [{ hostId: d.id, machineName, key: null, read: () => Promise.reject(new Error('not connected')) }]; }
    const key = link.channel?.hs?.remoteStatic;
    if (!key || !link.capabilities.includes(TRANSFER.serve)) { return [unlinked(d.id, machineName)]; }
    return [{ hostId: d.id, machineName, key: new Uint8Array(key), read: () => read(d.id) }];
  });
}

// A machine this page has no link to (host-session.js connects only to those shown) is asked as before #7708, over a short channel of
// its own: its key and name are the channel's, set on the source as read() learns them. One that does not hand sessions on offers none.
// The channel is closed at collectRemote's deadline (abort), or at once if it opens after it.
export function channelSource({ connection, hostId, machineName, makeClient, timeoutMs = 10000 }) {
  let held = null;
  let aborted = false;
  const source = { hostId, machineName, key: null, abort: () => { aborted = true; held?.close(); held = null; }, read: async () => {
    const channel = await connection.openChannel(hostId, { timeoutMs });
    if (aborted) { channel.close(); throw new Error('it did not answer'); }
    held = channel;
    let client = null;
    try {
      client = makeClient(channel);
      held = client;
      const hello = await client.hello();
      const key = channel.hs?.remoteStatic;
      if (!hello.capabilities.includes(TRANSFER.serve) || !key) { return { resumable: [] }; }
      source.key = new Uint8Array(key);
      source.machineName = hello.machine?.name || machineName;
      return await client.launchOptions();
    } finally {
      if (!aborted) { held = null; if (client) { client.close(); } else { channel.close(); } }
    }
  } };
  return source;
}
