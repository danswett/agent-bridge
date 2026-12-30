// Launch's Machine picker (ui.md §6.15 rule 2, #7710): every machine of the account, named, each
// unavailable one disabled with the reason this client already holds. A reason is never invented.
import { awayWords } from './details-rows.js';

export const VIEW_ONLY = 'View only';
export const CANT_LAUNCH = "Can't take launches";
export const CONNECTING = 'Connecting';

// What keeps a machine from taking a launch now, in words, or null when nothing does.
// away: awayWords for it (null while it is open); launches: it offers launch; viewOnly: it is
// shown read-only, so a folder-trust question waiting there still shows.
export function launchWhy({ away = null, launches, viewOnly }) {
  if (away) { return away.join(' · '); }
  if (viewOnly) { return VIEW_ONLY; }
  return launches ? null : CANT_LAUNCH;
}

// The same for one machine shown, from its link: phase, and stale (staleOf, null while open). Off
// presence it is offline, with its age, start-up grace or not; any other gap is "Connecting", as
// the app says, never a reason its hello has not given yet (#7710).
export function linkWhy({ phase, stale = null, launches, viewOnly }, now = Date.now()) {
  if (phase === 'open') { return launchWhy({ launches, viewOnly }); }
  if (stale?.reason === 'offline') { return launchWhy({ away: awayWords({ ...stale, grace: false }, now) }); }
  return phase === 'unsupported' ? launchWhy({ launches: false }) : CONNECTING;
}

// A machine the relay's roster keeps as offline, with no link on this device: listed, never picked.
export function rosterChoice(k, now = Date.now()) {
  return { hostId: k.id, name: k.name || k.id.slice(0, 8), why: launchWhy({ away: awayWords({ reason: 'offline', since: k.lastSeen ?? null }, now) }) };
}

const key = (s) => s.toLowerCase();
const byName = (a, b) => (key(a.name) < key(b.name) ? -1 : key(a.name) > key(b.name) ? 1 : a.hostId < b.hostId ? -1 : a.hostId > b.hostId ? 1 : 0);

// [{ hostId, name, why }] → the picker's entries in order: those that can launch, then the rest,
// each by name (case-insensitive, then id). The browser is never a machine, so none comes first.
// disabled: it cannot be picked; View only can, for its questions.
export function machineChoices(list) {
  const entries = list.map((m) => ({ ...m, why: m.why ?? null, disabled: m.why != null && m.why !== VIEW_ONLY }));
  return [...entries.filter((m) => m.why === null).sort(byName), ...entries.filter((m) => m.why !== null).sort(byName)];
}

export const choiceLabel = (m) => (m.why ? `${m.name} — ${m.why}` : m.name);
