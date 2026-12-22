// A Fleet card's Running rows and Health, from its roster record only (#7658, owner Dec 15): no
// session snapshot or load.subscribe. A machine with no live record reads "not reported".

// The Running counts' states (ui.md §6.6.1 rule 5): a wait on a person, or an error, needs you.
function running(state) {
  if (['waiting', 'awaitingAnswer', 'errored'].includes(state)) { return 'needs'; }
  return state === 'working' || state === 'ending' ? state : 'idle';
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
  const total = !complete && Number.isInteger(record.total) && record.total >= 0 ? record.total : null;
  return { sessions, health: loadBand(record.health?.load), complete, total };
}

// The host's health band and when it was measured; never a figure (roster.md, `health.load`).
function loadBand(load) {
  const word = ['healthy', 'tight', 'full'].includes(load?.value) ? load.value : 'not-measured';
  const at = Date.parse(load?.measuredAt ?? '');
  return { word, state: text(load?.state), measuredAt: Number.isFinite(at) ? at : null };
}
