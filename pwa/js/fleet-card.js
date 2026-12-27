// A Fleet card's Running rows and Health, from its roster record only (#7658, owner Dec 15): no
// session snapshot or load.subscribe. A machine with no live record reads "not reported".

// The Running counts' states (ui.md §6.6.1 rule 5): only a wait on a person needs you, as in the
// list's Needs you; an error counts on its own.
function running(state) {
  if (['waiting', 'awaitingAnswer'].includes(state)) { return 'needs'; }
  return ['working', 'ending', 'errored'].includes(state) ? state : 'idle';
}

const text = (v) => (typeof v === 'string' && v ? v : null);
// The record is the relay's, unsigned: a row without a usable id is dropped, not the whole card.
const rowId = (s) => (typeof s?.id === 'string' && s.id ? s.id : Number.isInteger(s?.id) ? String(s.id) : null);

// entry: a FleetRegistryView snapshot entry, or undefined. null unless the relay holds a live record.
export function rosterCard(entry) {
  const record = entry?.live ? entry.record : null;
  if (!record) { return null; }
  const sessions = (Array.isArray(record.sessions) ? record.sessions : []).filter((s) => s && typeof s === 'object' && rowId(s)).map((s) => ({
    id: rowId(s), title: text(s.name), running: running(s.state),
    model: text(s.model), effort: text(s.effort), context: text(s.contextTier),
  }));
  // A legacy companion or a discovery hold is partial (roster.md, Dual view): its rows are not all.
  const complete = record.truncated !== true;
  // A total under the retained rows ("64 of 10") is malformed: the partial total is unknown.
  const total = !complete && Number.isInteger(record.total) && record.total >= sessions.length ? record.total : null;
  // Unsigned until hostSign (#1776): the card labels the record unverified (fleet-session-registry.md).
  return { sessions, health: loadBand(record.health?.load), complete, total, verified: entry.verified === true };
}

// The host's health band and when it was measured; never a figure (roster.md, `health.load`).
// A stale reading is the valid not-measured band and keeps when it was last measured; an unsupported band is
// wholly unmeasured: no state or time, never "not measured, updated N s ago".
function loadBand(load) {
  if (!['healthy', 'tight', 'full', 'not-measured'].includes(load?.value)) { return { word: 'not-measured', state: null, measuredAt: null }; }
  const at = Date.parse(load.measuredAt ?? '');
  return { word: load.value, state: text(load.state), measuredAt: Number.isFinite(at) ? at : null };
}
