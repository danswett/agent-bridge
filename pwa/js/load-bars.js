// Presentation only: MachineLoad in, bars out. Freshness uses the record's age and limit,
// never a client timer; a future load subscription can supply the same input.
const STATES = {
  fresh: ['Fresh', '\u25cf'], partial: ['Partial', '\u25d0'], stale: ['Stale', '\u25cc'],
  unavailable: ['Unavailable', '\u25cb'], offline: ['Offline', '\u2298'],
};
const nonnegative = (n) => Number.isFinite(n) && n >= 0;
const percent = (n) => nonnegative(n) && n <= 100 ? n : null;
// A whole second, minute or hour, as Fleet's Health line says it.
const ago = (ms) => { const s = Math.max(0, Math.floor(ms / 1000)); return s < 60 ? `${s} s` : s < 3600 ? `${Math.floor(s / 60)} min` : `${Math.floor(s / 3600)} h`; };
const bar = (label, value, text = value) => ({ label, percent: value, text: value === null ? 'no figure' : `${text}%` });

// A record with readAt was read once by Fleet's look at a machine not shown (#8940): its figures
// are kept, but said by their age, "Last measured 4 min ago", never Fresh. now: the clock readAt is on.
export function loadBars(load, { online = true, now = Date.now() } = {}) {
  let state = !online ? 'offline' : load && Object.hasOwn(STATES, load.state) && load.state !== 'offline' ? load.state : 'unavailable';
  const ageMs = nonnegative(load?.ageMs) ? load.ageMs : null;
  if (state === 'fresh' || state === 'partial') {
    if (ageMs !== null && nonnegative(load.staleAfterMs) && ageMs > load.staleAfterMs) { state = 'stale'; }
  }
  const live = state === 'fresh' || state === 'partial';
  const cpu = live ? percent(load?.cpu?.percent) : null;
  const m = load?.memory;
  const memory = live && nonnegative(m?.totalBytes) && m.totalBytes > 0
    && nonnegative(m.availableBytes) && m.availableBytes <= m.totalBytes
    ? (m.totalBytes - m.availableBytes) / m.totalBytes * 100 : null;
  if (state === 'fresh' && (cpu === null || memory === null)) { state = 'partial'; }
  const [word, icon] = STATES[state];
  if (live && Number.isFinite(load?.readAt)) {
    const measured = `Last measured ${ago(now - load.readAt + (ageMs ?? 0))} ago`;
    return { state: 'measured', word: measured, icon: STATES.stale[1], ageMs, cpu: bar('CPU (whole machine)', cpu), memory: bar('Memory used', memory, Math.round(memory * 10) / 10) };
  }
  return { state, word, icon, ageMs, cpu: bar('CPU (whole machine)', cpu), memory: bar('Memory used', memory, Math.round(memory * 10) / 10) };
}
