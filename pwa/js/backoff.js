// How long the relay connection waits before it tries again (#578), as the host and the Windows
// app do (ReconnectBackoff.cs). Full jitter: a uniform wait between 0 and min(30 s, 1 s * 2^n).
// Without it every device retried at the same 1, 2, 4... s marks after a deploy closed them all
// at once: a reconnect storm the relay brought on itself, which also tripped its per-IP connect
// limit for devices behind one NAT. A relay restarting (1012) gets the same schedule, so its first
// retry comes at once, within a second.

export const BASE_MS = 1000;
export const CAP_MS = 30000;

// min(cap, base * 2^attempt).
export function ceilingMs(attempt) {
  return attempt >= 32 ? CAP_MS : Math.min(CAP_MS, BASE_MS * 2 ** Math.max(0, attempt));
}

export class ReconnectBackoff {
  #random;
  attempt = 0;

  // random: uniform in [0, 1); injectable so a test can pin the schedule.
  constructor(random = Math.random) { this.#random = random; }

  // Only after a successful connection, never after a failed try.
  reset() { this.attempt = 0; }

  // The wait in ms before the next try, whatever closed the last connection.
  next() {
    const ceiling = ceilingMs(this.attempt);
    this.attempt += 1;
    let r = this.#random();
    // A source outside [0, 1) must not stretch the wait past its ceiling or make it negative.
    if (!(r >= 0) || r >= 1) { r = 0; }
    return Math.floor(ceiling * r);
  }
}