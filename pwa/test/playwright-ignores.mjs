// What a Playwright run leaves out, by environment (playwright.config.mjs). CI runs test/e2e in a
// job of its own, the one that builds the dev stack those specs need (ci.yml pwa-e2e); its other
// Playwright jobs set PWA_SKIP_E2E to leave them out, rather than have them skip themselves there.
// The typing-latency runs under load (typing-perf.spec.mjs, #2736) cost runner time, so they run
// only when asked for with PWA_TYPING_PERF=1: never in default PR CI.
export function playwrightIgnores(env) {
  return [
    ...(env.PWA_SKIP_E2E ? ['**/e2e/**'] : []),
    ...(env.PWA_TYPING_PERF === '1' ? [] : ['**/typing-perf.spec.mjs']),
  ];
}
