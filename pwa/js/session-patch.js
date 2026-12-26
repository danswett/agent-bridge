// session.patch (docs/protocol/v1-sessions.md, Patches): a live change as only what changed, for a
// client that asked for it on sessions.subscribe. Mirrors SessionPatches.Apply in
// src/AgentBridge.Protocol/SessionPatches.cs, reasons word for word.
//
// A patch is applied to the session as last received (the JSON), and the result is read as an
// upsert is, so it gives exactly the session an upsert of that moment would. Nothing of a patch
// that cannot be applied is applied: the client drops it and subscribes again.

export const PatchReasons = Object.freeze({
  notOnHeld: 'the patch is not on the session as held',
  notAMerge: 'the patch is not a merge of the session',
  notByIds: "the patch's delegates are not entries by id",
});

export class PatchError extends Error {}

const isObject = (v) => v !== null && typeof v === 'object' && !Array.isArray(v);
const has = (o, k) => Object.hasOwn(o, k);
// Defined, never assigned: a key "__proto__" from the wire is then a field like any other, and
// never the object's prototype.
const put = (o, k, v) => Object.defineProperty(o, k, { value: v, writable: true, enumerable: true, configurable: true });
const strings = (v) => Array.isArray(v) && v.every((s) => typeof s === 'string');
// A lone surrogate, which the C# reader can't decode (Received refuses the whole patch for one):
// applied here, the PWA would show a session the Windows app never had. And nesting no session has,
// deeper than the C# reader reads a whole message (System.Text.Json's 64 levels): walked without
// recursion, so a deep patch is refused rather than overflowing the stack and closing the channel.
const LONE_SURROGATE = /[\uD800-\uDBFF](?![\uDC00-\uDFFF])|(?<![\uD800-\uDBFF])[\uDC00-\uDFFF]/;
const MAX_DEPTH = 64;
const decodable = (root) => {
  const stack = [[root, 0]];
  while (stack.length > 0) {
    const [v, depth] = stack.pop();
    if (typeof v === 'string') {
      if (LONE_SURROGATE.test(v)) { return false; }
    } else if (v !== null && typeof v === 'object') {
      if (depth >= MAX_DEPTH) { return false; }
      for (const [k, x] of Object.entries(v)) {
        if (!Array.isArray(v) && LONE_SURROGATE.test(k)) { return false; }
        stack.push([x, depth + 1]);
      }
    }
  }
  return true;
};

// The patch as the PWA reads it, or null when it cannot be read at all: every part is strict
// (Malformed records), since a patch read past a part would leave the session unlike the host's.
// set and append are taken as they are; what they hold is applyPatch's to judge.
export function readPatch(raw) {
  if (!isObject(raw) || (raw.id != null && typeof raw.id !== 'string')) { return null; }
  if (raw.handle != null && (!Number.isInteger(raw.handle) || raw.handle <= 0 || raw.handle > 2147483647)) { return null; }
  if (![raw.id, raw.set, raw.append, raw.subagents?.set, raw.subagents?.remove, raw.subagents?.order].every(decodable)) { return null; }
  const base = raw.base ?? null;
  if (base !== null && !Number.isSafeInteger(base)) { return null; }
  const subagents = raw.subagents ?? null;
  if (subagents !== null) {
    if (!isObject(subagents)) { return null; }
    const set = subagents.set ?? null;
    if (set !== null && !Array.isArray(set)) { return null; }
    for (const k of ['remove', 'order']) {
      if ((subagents[k] ?? null) !== null && !strings(subagents[k])) { return null; }
    }
  }
  const patch = { ...(raw.id == null ? {} : { id: raw.id }), ...(raw.handle == null ? {} : { handle: raw.handle }) };
  if (base !== null) { patch.base = base; }
  if (typeof raw.revision === 'number' && Number.isSafeInteger(raw.revision)) { patch.revision = raw.revision; }
  if ((raw.set ?? null) !== null) { patch.set = raw.set; }
  if (subagents !== null) {
    patch.subagents = {};
    for (const k of ['set', 'remove', 'order']) { if ((subagents[k] ?? null) !== null) { patch.subagents[k] = subagents[k]; } }
  }
  if ((raw.append ?? null) !== null) { patch.append = raw.append; }
  return patch;
}

export function resolveId(patch, handles = new Map()) {
  if (patch.handle === undefined && typeof patch.id === 'string') { return patch.id; }
  if (patch.handle === undefined) { throw new PatchError(PatchReasons.notOnHeld); }
  const id = handles.get(patch.handle);
  if (id !== undefined && (patch.id === undefined || patch.id === id)) { return id; }
  if (id === undefined && patch.base === undefined && typeof patch.id === 'string') { return patch.id; }
  throw new PatchError(PatchReasons.notOnHeld);
}

export function readHandles(raw) {
  const handles = new Map();
  if (raw == null) { return handles; }
  if (!isObject(raw) || !decodable(raw)) { throw new PatchError(PatchReasons.notOnHeld); }
  for (const [id, handle] of Object.entries(raw)) {
    if (!Number.isInteger(handle) || handle <= 0 || handle > 2147483647 || handles.has(handle)) { throw new PatchError(PatchReasons.notOnHeld); }
    handles.set(handle, id);
  }
  return handles;
}

// The session a client holds once it has applied the patch to `held`, the JSON it last received
// of it, from the event numbered heldSeq (held null: it holds none). Held is not changed. Throws
// PatchError, with the reason, for a patch that cannot be applied.
// Copied on write (#7846): only the objects on the paths the patch changes are new; every other part
// is held's own, shared, so a one-token append copies a few small objects, not the whole session.
// Neither held nor what it returns is ever changed in place after (host-client.js keeps one, then
// the other, and readSession builds the shown session afresh).
export function applyPatch(held, heldSeq, patch, handles) {
  const id = resolveId(patch, handles);
  let target;
  if (patch.base !== undefined) {
    if (!isObject(held) || heldSeq !== patch.base || held.id !== id) { throw new PatchError(PatchReasons.notOnHeld); }
    target = { ...held };
  } else {
    target = {};
  }
  if (patch.set !== undefined) { merge(target, mergeOf(patch.set)); }
  if (patch.subagents !== undefined) { applySubagents(target, patch.subagents); }
  if (patch.append !== undefined) { append(target, mergeOf(patch.append)); }
  // A whole session names itself; one that names another, or none, is not this patch's.
  if (target.id !== id) { throw new PatchError(PatchReasons.notOnHeld); }
  return target;
}

function mergeOf(v) {
  if (!isObject(v)) { throw new PatchError(PatchReasons.notAMerge); }
  return v;
}

// RFC 7396.
function merge(target, patch) {
  for (const [key, value] of Object.entries(patch)) {
    if (value === null) { delete target[key]; continue; }
    if (isObject(value)) {
      const child = has(target, key) && isObject(target[key]) ? { ...target[key] } : {};
      put(target, key, child);
      merge(child, value);
      continue;
    }
    put(target, key, structuredClone(value));
  }
}

function append(target, more) {
  for (const [key, value] of Object.entries(more)) {
    const was = has(target, key) ? target[key] : undefined;
    if (isObject(value) && isObject(was)) { const child = { ...was }; put(target, key, child); append(child, value); continue; }
    if (typeof value === 'string' && typeof was === 'string') { put(target, key, was + value); continue; }
    throw new PatchError(PatchReasons.notAMerge);
  }
}

// The entries' ids in order, when every entry is an object with a text id of its own; else null.
function ids(list) {
  if (!Array.isArray(list)) { return null; }
  const seen = new Set();
  for (const e of list) {
    if (!isObject(e) || typeof e.id !== 'string' || seen.has(e.id)) { return null; }
    seen.add(e.id);
  }
  return [...seen];
}

function applySubagents(target, patch) {
  const current = has(target, 'subagents') ? target.subagents : null;
  if (current !== null && ids(current) === null) { throw new PatchError(PatchReasons.notByIds); }
  // Each entry copied only as a set changes it.
  let entries = [...(current ?? [])];
  if (patch.remove) {
    const gone = new Set(patch.remove);
    entries = entries.filter((e) => !gone.has(e.id));
  }
  for (const e of patch.set ?? []) {
    if (!isObject(e) || typeof e.id !== 'string') { throw new PatchError(PatchReasons.notByIds); }
    const at = entries.findIndex((x) => x.id === e.id);
    const entry = at < 0 ? {} : { ...entries[at] };
    if (at < 0) { entries.push(entry); } else { entries[at] = entry; }
    merge(entry, e);
    if (entry.id !== e.id) { throw new PatchError(PatchReasons.notByIds); }
  }
  if (patch.order) {
    const byId = new Map(entries.map((e) => [e.id, e]));
    if (patch.order.length !== byId.size || new Set(patch.order).size !== patch.order.length || !patch.order.every((id) => byId.has(id))) {
      throw new PatchError(PatchReasons.notByIds);
    }
    entries = patch.order.map((id) => byId.get(id));
  }
  if (entries.length === 0) { delete target.subagents; } else { put(target, 'subagents', entries); }
}
