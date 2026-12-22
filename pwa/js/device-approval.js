// Device approval, the PWA's side (#55, docs/design/device-approval.md section 4; D4, mirroring the Windows app's D3a view models).
// View models only: the exchange, its codes and its lockouts belong to the roster library and arrive as an object with its methods, so
// nothing here has crypto of its own, reaches a relay, or signs.
import { enrollmentRefusalMessage } from './roster/enrollment-refusal.js';

// The account's roster mode as the relay's roster snapshot says it. Anything else, including no answer, is off: no join or approve entry
// exists and nothing behind it is built.
export const rosterModeVisible = (mode) => mode === 'observe' || mode === 'enforce';

// The mode source over a connection (connection.js): its roster mode, which is null until the relay has said one, so the gate is shut.
export const rosterModeSource = (connection) => ({ get mode() { return connection.rosterMode; } });

// What the sign-in screen says after the connection signed out (a close code from the relay): why, in fixed words, for a removed device, and
// what it always said for the rest. Nothing the relay sent is shown.
export const signedOutText = (closed) => (closed?.code === 4030 ? EnrollmentTexts.REMOVED : 'The relay no longer accepts this sign-in. Sign in again.');

// The connection pill while it reconnects: the device-limit refusal (close 4029) in its fixed words, so a refused device is not left
// reading a bare reconnect; anything else, including any other detail, is the plain word. Only the exact fixed text is matched, so nothing
// the relay sent can reach the pill.
export const reconnectingPillText = (detail) => (detail === EnrollmentTexts.TOO_MANY_DEVICES ? EnrollmentTexts.TOO_MANY_DEVICES : 'Reconnecting…');

// The sessions page's connection strip, or '' for none. Away from a return's grace and not connected: a device-limit refusal shows always,
// even before the first connection or with no machine chosen, since it is why nothing ever loads; a plain reconnect shows only once this
// page has been connected and a machine is chosen, as before.
export const connectionStripText = ({ away, ready, wasReady, selected, detail }) => {
  if (!away || ready) { return ''; }
  if (detail === EnrollmentTexts.TOO_MANY_DEVICES) { return EnrollmentTexts.TOO_MANY_DEVICES; }
  return wasReady && selected ? 'Reconnecting to the relay…' : '';
};

export const openDeviceApproval = (source, make) => (rosterModeVisible(source?.mode) ? make() : null);

// What proves a person is present at this device (section 4.6): kind is 'key', 'webauthn' or 'none'. The PWA has none yet (the passkey
// proof is a later, owner-approved slice), so approving from it is not possible until then.
export class NoPresence {
  kind = 'none';
  trySign() { return null; }
}

// The fixed words the screens use. No text from a peer, the relay or an exception is ever shown.
export const EnrollmentTexts = {
  WRONG: 'That code is not right. Try again.',
  ENDED: 'This attempt has ended. Start again.',
  LOCKED: 'Joining is locked for 15 minutes.',
  GENERIC: 'This device could not be added.',
  TOO_MANY_DEVICES: 'This account has too many devices connected or waiting. It will try again.',
  // A removed device (close 4030). Signing in again keeps this device's key, which stays removed, so these words promise no way back.
  REMOVED: 'This device was removed from this account, so the relay no longer accepts it.',

  // A closed code to its words, from the one module that lists them (roster/enrollment-refusal.js, the library's codes and words); anything
  // else, or nothing, is the generic line, so a code this build does not have degrades safely. Only a string is looked up: Object.hasOwn
  // would coerce an array or an object to a key (or throw on one that cannot be).
  forRefusal: (code) => (typeof code === 'string' && enrollmentRefusalMessage(code)) || EnrollmentTexts.GENERIC,

  // A code result of the exchange ('match', 'wrong', 'locked', 'ended') to words.
  forResult: (result) => (result === 'wrong' ? EnrollmentTexts.WRONG : result === 'locked' ? EnrollmentTexts.LOCKED : result === 'ended' ? EnrollmentTexts.ENDED : ''),

  // Hex in groups of four: the first 64 bits of a hash, or an id's first sixteen characters.
  groups: (hex) => hex.match(/.{4}/g)?.join(' ') ?? '',
  fingerprint: (genesisHash) => EnrollmentTexts.groups([...genesisHash.subarray(0, 8)].map((b) => b.toString(16).padStart(2, '0')).join('')),
};
