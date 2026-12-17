// Which live session holds which role, from the relay's seat-read (role-ids.md, #4977 R9). A
// successor that takes a role's seat takes its predecessor's place in the list: its row key is the
// role's, not the session's (session-order.js). Phase 1 trusts the relay's seat store, where only
// the machine hosting a session can claim a seat for it, and a claim is fenced by epoch; Phase 2
// adds the person's signed succession. Pure: a reply in, a map out.
const UUID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/;

// The row key of a role: a reserved host, a line feed and the role id. The order record's row key
// is a host and a session (order-records.md §3), so a role's row roams with no change to it.
export const ROLE_HOST = 'role';
export const roleKey = (roleId) => `${ROLE_HOST}\n${roleId}`;

// seats: the seat-result's seats. Returns Map(sessionId -> roleId) of the seats held now. A seat
// that is malformed, or a session said to hold two roles, counts for nothing: it keeps its own row.
export function holdersFrom(seats) {
  const held = new Map();
  const twice = new Set();
  for (const s of Array.isArray(seats) ? seats : []) {
    const b = s?.binding;
    if (typeof s?.roleId !== 'string' || !UUID.test(s.roleId) || b?.state !== 'active') { continue; }
    if (typeof b.holderSessionId !== 'string' || !UUID.test(b.holderSessionId.toLowerCase())) { continue; }
    const id = b.holderSessionId.toLowerCase();
    if (held.has(id) && held.get(id) !== s.roleId) { twice.add(id); }
    held.set(id, s.roleId);
  }
  for (const id of twice) { held.delete(id); }
  return held;
}
