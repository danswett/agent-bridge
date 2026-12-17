// A Fleet card's Running rows and Health, from its roster record only (#7658, owner Dec 15): no
// session snapshot or load.subscribe. A machine with no live record reads "not reported".

// The Running counts' states (ui.md §6.6.1 rule 5): only a wait on a person needs you, as in the
// list's Needs you; an error counts on its own.
function running(state) {
  if (['waiting', 'awaitingAnswer'].includes(state)) { return 'needs'; }
  return ['working', 'ending', 'errored'].includes(state) ? state : 'idle';
}

const text = (v) => (typeof v === 'string' && v ? v : null);

// entry: a FleetRegistryView snapshot entry, or undefined. null unless the relay holds a live record.
export function rosterCard(entry) {
  const record = entry?.live ? entry.record : null;
  if (!record) { return null; }
  const sessions = (Array.isArray(record.sessions) ? record.sessions : []).map((s) => ({
    id: String(s.id), title: text(s.name), running: running(s.state),
    model: text(s.model), effort: text(s.effort), context: text(s.contextTier),
  }));
  return { sessions, health: loadBand(record.health?.load) };
}

// The host's health band and when it was measured; never a figure (roster.md, `health.load`).
function loadBand(load) {
  const word = ['healthy', 'tight', 'full'].includes(load?.value) ? load.value : 'not-measured';
  const at = Date.parse(load?.measuredAt ?? '');
  return { word, state: text(load?.state), measuredAt: Number.isFinite(at) ? at : null };
}
