// This device's identity: a P-256 key generated non-extractable and kept in IndexedDB, so
// script can use it for ECDH but never read its private bytes back out. Its device id is
// the first 16 bytes of SHA-256 of the public key, which makes ids self-certifying.
import { P256KeyPair, hex } from './noise-p256.js';
import { BRAND } from './brand.js';

// Its own database: the spike PWA at /s4/ shares this origin (danswett.github.io) and keeps
// its key in 'agent-bridge-s4'. The two are different devices to the relay.
const DB = 'agent-bridge-app';
const STORE = 'kv';

function open() {
  return new Promise((resolve, reject) => {
    const r = indexedDB.open(DB, 1);
    r.onupgradeneeded = () => r.result.createObjectStore(STORE);
    r.onsuccess = () => resolve(r.result);
    r.onerror = () => reject(r.error);
  });
}

async function kv(mode, key, value) {
  const db = await open();
  try {
    return await new Promise((resolve, reject) => {
      const t = db.transaction(STORE, mode === 'delete' ? 'readwrite' : mode);
      const store = t.objectStore(STORE);
      const r = mode === 'readonly' ? store.get(key) : mode === 'delete' ? store.delete(key) : store.put(value, key);
      r.onerror = () => reject(r.error);
      // A write is done once its transaction commits, not when its request succeeds: signing out
      // awaits the kept usage's deletion before the page goes (#172), and an abort after the
      // request would otherwise go unreported.
      if (mode === 'readonly') { r.onsuccess = () => resolve(r.result); return; }
      t.oncomplete = () => resolve(r.result);
      t.onabort = () => reject(t.error ?? new Error('IndexedDB transaction aborted'));
      t.onerror = () => reject(t.error ?? r.error);
    });
  } finally { db.close(); }
}

// Other things this device keeps beside its key, in the same store: the account's usage readings
// (#172), which outlive the machines that read them.
export const kvGet = (key) => kv('readonly', key);
export const kvPut = (key, value) => kv('readwrite', key, value);
export const kvDelete = (key) => kv('delete', key);

// The device id this browser last had, beside the key: where the key goes and this stays (or an account stays signed in), a
// new key is said to be one, not made silently (#7843 G20).
export const DEVICE_ID = 'agent-bridge.app.device-id';

// replaced: a new key was made where this browser had been used before (it had a device id, or a saved account), so its
// machines see a new device.
export async function loadIdentity({ store = kv, storage = globalThis.localStorage, signedIn = false } = {}) {
  let rec = await store('readonly', 'device');
  let made = false;
  if (!rec) {
    const kp = await P256KeyPair.generate();
    rec = { privateKey: kp.privateKey, public: kp.public };
    await store('readwrite', 'device', rec);
    made = true;
  }
  const key = new P256KeyPair(rec.privateKey, new Uint8Array(rec.public));
  const deviceId = await deviceIdOf(key.public);
  let before = null;
  try { before = storage?.getItem(DEVICE_ID) ?? null; storage?.setItem(DEVICE_ID, deviceId); } catch { /* only the notice is lost */ }
  return { key, deviceId, replaced: made && (signedIn || (before !== null && before !== deviceId)) };
}

// Asks the browser to keep this device's key and what it holds through storage pressure, once signed in. Best effort.
export function keepStorage(storage = globalThis.navigator?.storage) {
  return Promise.resolve(storage?.persisted?.()).then((kept) => kept || storage?.persist?.()).catch(() => false);
}

export const deviceIdOf = async (pub) =>
  hex(new Uint8Array(await crypto.subtle.digest('SHA-256', pub)).slice(0, 16));

// What other devices see this one as, in presence and in a channel's introduction.
export function deviceName(ua = globalThis.navigator?.userAgent ?? '') {
  const platform = /iPhone/.test(ua) ? 'iPhone' : /iPad/.test(ua) ? 'iPad' : /Android/.test(ua) ? 'Android'
    : /Mac/.test(ua) ? 'Mac' : /Windows/.test(ua) ? 'Windows' : /Linux/.test(ua) ? 'Linux' : 'Browser';
  return `${platform} · ${BRAND.name}`;
}
