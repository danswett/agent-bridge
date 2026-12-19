// Why mail to a session rings no doorbell (#8544, #8608), as the Windows app's Fleet row says it (FleetViewModel.Doorbell): a
// Codex session has none at all; any other carries doorbellOff:neverReadInbox until it proves it reads its inbox. Read from the
// roster registry's session rows (roster.md `doorbell`, `agentKind`), only from a live record and a row not stale; any other
// value is not a code.
const NEVER_READ_INBOX = 'doorbellOff:neverReadInbox';

function words(row) {
  if (row.agentKind === 'codex') { return 'doorbell: none (Codex)'; }
  return row.doorbell === NEVER_READ_INBOX ? 'doorbell off: never read inbox' : null;
}

// A session's roster node: agent_bridge_ and the first 16 hex digits of its id.
const nodeOf = (sessionId) => `agent_bridge_${String(sessionId).replace(/-/g, '').slice(0, 16).toLowerCase()}`;

// snapshot: FleetRegistryView.snapshot(). Returns (machine, sessionId) => the words, or null.
export function doorbells(snapshot) {
  const said = new Map();
  for (const m of snapshot ?? []) {
    if (m?.live !== true || !Array.isArray(m.record?.sessions)) { continue; }
    for (const row of m.record.sessions) {
      const w = row && typeof row.node === 'string' && row.stale !== true ? words(row) : null;
      if (w) { said.set(`${m.id}\n${row.node}`, w); }
    }
  }
  return (machine, sessionId) => said.get(`${machine}\n${nodeOf(sessionId)}`) ?? null;
}
