// What Launch remembers on each machine, as the person picks (ui.md 6.15 rule 4, #7711): Workspace, Agent and Permissions for the
// machine; Profile, Model, Effort and Context for the machine and that agent (Profile as the offered id only, #7711 L7e). Kept in this browser's storage by host id, ids and names only:
// never a credential, a credit figure or a prompt. One machine's choices are never used for another.
export const MEMORY_KEY = 'agent-bridge.app.launchChoices';
const MACHINE = ['workspace', 'agent', 'permissions'];
export const TUNING = ['profile', 'model', 'effort', 'context'];

function readAll(storage) {
  try {
    const all = JSON.parse(storage?.getItem(MEMORY_KEY) ?? '{}');
    return all && typeof all === 'object' && !Array.isArray(all) ? all : {};
  } catch { return {}; }
}

const text = (v) => typeof v === 'string' ? v : undefined;

// The machine's memory: { workspace, agent, agentLabel, permissions, agents: { [agentId]: { profile, model, effort, context } } }, each
// field a string or absent.
export function recall(storage, hostId) {
  const m = readAll(storage)[hostId];
  if (!m || typeof m !== 'object') { return { agents: {} }; }
  const agents = {};
  for (const [id, t] of Object.entries(m.agents && typeof m.agents === 'object' ? m.agents : {})) {
    if (t && typeof t === 'object') { agents[id] = Object.fromEntries(TUNING.map((k) => [k, text(t[k])])); }
  }
  return { workspace: text(m.workspace), agent: text(m.agent), agentLabel: text(m.agentLabel), permissions: text(m.permissions), agents };
}

// The person picked control (one of MACHINE or TUNING) on this machine; tuning is for agentId. label: what the option said.
export function remember(storage, hostId, control, value, { agentId = '', label = '' } = {}) {
  if (!storage || !hostId) { return; }
  const all = readAll(storage);
  const m = all[hostId] && typeof all[hostId] === 'object' ? { ...all[hostId] } : {};
  if (MACHINE.includes(control)) {
    m[control] = value;
    if (control === 'agent') { m.agentLabel = label || value; }
  } else if (TUNING.includes(control) && agentId) {
    const agents = m.agents && typeof m.agents === 'object' ? { ...m.agents } : {};
    agents[agentId] = { ...(agents[agentId] ?? {}), [control]: value };
    m.agents = agents;
  } else { return; }
  all[hostId] = m;
  try { storage.setItem(MEMORY_KEY, JSON.stringify(all)); } catch { /* storage blocked or full */ }
}

export const goneNote = (label, machine) => `${label} is no longer offered on ${machine}. Using the default.`;
