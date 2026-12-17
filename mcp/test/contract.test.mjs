// Runs mcp/test/contract/cases.json against an MCP server process over stdio, with a fake host on the local pipe.
// The server command is SLIPGATES_MCP_COMMAND (a JSON array, e.g. ["agent-bridge-host","mcp"]); the default is the Node server.
// Nothing here imports the server: the same cases are the contract for the .NET port (beta-messaging.md sec 5).
import test from 'node:test';
import assert from 'node:assert/strict';
import net from 'node:net';
import os from 'node:os';
import path from 'node:path';
import { Readable } from 'node:stream';
import { once } from 'node:events';
import { chmodSync, existsSync, mkdtempSync, readFileSync, realpathSync, rmdirSync, statSync, unlinkSync } from 'node:fs';
import { fileURLToPath } from 'node:url';
import { Client } from '@modelcontextprotocol/sdk/client/index.js';
import { StdioClientTransport } from '@modelcontextprotocol/sdk/client/stdio.js';
import { ErrorCode, McpError } from '@modelcontextprotocol/sdk/types.js';

const here = path.dirname(fileURLToPath(import.meta.url));
const contract = JSON.parse(readFileSync(path.join(here, 'contract', 'cases.json'), 'utf8'));
const command = process.env.SLIPGATES_MCP_COMMAND ? JSON.parse(process.env.SLIPGATES_MCP_COMMAND) : [process.execPath, realpathSync.native(path.join(here, '..', 'src', 'server.mjs'))]  // real-cased path: the server starts only when import.meta.url equals argv[1];
const UUID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;
const TOKEN = 'abat1_contract';

function matchesTools(actual, spec, shared = Boolean(process.env.SLIPGATES_MCP_COMMAND)) {
  const expected = [...(!shared && spec.nodeTools ? spec.nodeTools : spec.tools)];
  const authenticated = !spec.hostless && spec.host && spec.host.token !== false && !spec.host.helloError && Boolean(spec.host.principal ?? 'agent:test/1');
  if (shared && authenticated && actual.includes('send_to_agent_session')) expected.push('send_to_agent_session');
  if (shared && authenticated && spec.host.caps?.includes('sessions.launch'))
    expected.push(...['resume_agent_session', 'wait_for_launch'].filter((name) => actual.includes(name)));
  assert.deepEqual([...actual].sort(), expected.sort());
}

test('shared tool listings accept only the authenticated send extension', () => {
  const spec = { host: { caps: ['sessions.read'] }, tools: ['list_agent_sessions', 'read_agent_session'] };
  matchesTools([...spec.tools, 'send_to_agent_session'], spec, true);
  assert.throws(() => matchesTools(['list_agent_sessions', 'send_to_agent_session'], spec, true));
  assert.throws(() => matchesTools([...spec.tools, 'reply_to_agent_session'], spec, true));
  assert.throws(() => matchesTools([...spec.tools, 'session_stop'], spec, true));
  assert.throws(() => matchesTools([...spec.tools, 'send_to_agent_session', 'send_to_agent_session'], spec, true));
  for (const host of [{ token: false }, { helloError: true }, { principal: '' }]) {
    assert.throws(() => matchesTools([...spec.tools, 'send_to_agent_session'], { ...spec, host }, true));
  }
  assert.throws(() => matchesTools(['send_to_agent_session'], { hostless: true, tools: [] }, true));
});

test('the default Node listing still requires exactly the eight contract tools', () => {
  const spec = contract.cases.find((c) => c.nodeTools?.length === 8);
  matchesTools(spec.nodeTools, spec, false);
  assert.throws(() => matchesTools([...spec.nodeTools, 'send_to_agent_session'], spec, false));
  assert.throws(() => matchesTools(spec.nodeTools.slice(1), spec, false));
});

test('shared listings exclude the retired reply tool even with sessions.reply', () => {
  const spec = contract.cases.find((c) => c.nodeTools?.includes('reply_to_agent_session'));
  const tools = ['list_agent_sessions', 'read_agent_session', 'send_to_agent_session'];
  matchesTools(tools, spec, true);
  assert.throws(() => matchesTools([...tools, 'reply_to_agent_session'], spec, true));
  assert.throws(() => matchesTools(tools.filter((name) => name !== 'read_agent_session'), spec, true));
});

// Ids named in the file ("$s", "$r") are replaced before use, in arguments and expectations alike.
const ids = (v) => (v === '$long' ? 'x'.repeat(17000) : typeof v === 'string' ? (contract.ids[v.slice(1)] && v.startsWith('$') && v.length === 2 ? contract.ids[v.slice(1)] : v)
  : Array.isArray(v) ? v.map(ids) : v && typeof v === 'object' ? Object.fromEntries(Object.entries(v).map(([k, x]) => [k, ids(x)])) : v);

/** Subset match: objects by the expected keys, arrays by length then element, strings exactly unless a placeholder. */
export function matches(actual, want, where = 'value', bindings = new Map()) {
  if (want === '$any') return assert.notEqual(actual, undefined, `${where} must be present`);
  if (want === '$absent') return assert.equal(actual, undefined, `${where} must be absent`);
  const binding = typeof want === 'string' && want.startsWith('$uuid:') ? want.slice(6) : null;
  if (want === '$uuid' || binding) {
    assert.match(actual, UUID, `${where} must be a UUID`);
    if (binding) {
      if (bindings.has(binding)) assert.equal(actual, bindings.get(binding), `${where} must equal $uuid:${binding}`);
      else bindings.set(binding, actual);
    }
    return;
  }
  if (typeof want === 'string' && want.startsWith('re:')) return assert.match(String(actual), new RegExp(want.slice(3), 'i'), where);
  if (Array.isArray(want)) {
    assert.ok(Array.isArray(actual) && actual.length === want.length, `${where}: expected ${want.length} items, got ${JSON.stringify(actual)}`);
    return want.forEach((w, i) => matches(actual[i], w, `${where}[${i}]`, bindings));
  }
  if (want && typeof want === 'object') {
    assert.ok(actual && typeof actual === 'object', `${where}: expected an object, got ${JSON.stringify(actual)}`);
    return Object.entries(want).forEach(([k, w]) => matches(actual[k], w, `${where}.${k}`, bindings));
  }
  assert.deepEqual(actual, want, where);
}

test('the any-value wildcard rejects missing fields but accepts present values', () => {
  assert.throws(() => matches({}, { request: '$any' }), /request must be present/);
  for (const value of [null, false, 0, '']) matches({ request: value }, { request: '$any' });
});

test('the UUID wildcard accepts strings but rejects other JSON types', () => {
  matches(contract.ids.s, '$uuid');
  for (const value of [[contract.ids.s], null, 123, {}]) {
    assert.throws(() => matches(value, '$uuid'));
  }
});

async function callTool(client, params) {
  try {
    return await client.callTool(params);
  } catch (error) {
    if (!(error instanceof McpError) || ![ErrorCode.MethodNotFound, ErrorCode.InvalidParams, ErrorCode.InternalError].includes(error.code)) throw error;
    return { isError: true, content: [{ text: error.message }] };
  }
}

test('contract calls accept server-side MCP refusals without masking transport failures', async () => {
  const reject = (error) => ({ callTool: async () => { throw error; } });
  for (const code of [ErrorCode.MethodNotFound, ErrorCode.InvalidParams, ErrorCode.InternalError]) {
    assert.equal((await callTool(reject(new McpError(code, 'refused')), {})).isError, true);
  }
  for (const error of [new Error('server crashed'), new McpError(ErrorCode.ConnectionClosed, 'closed'), new McpError(ErrorCode.RequestTimeout, 'timed out')]) {
    await assert.rejects(callTool(reject(error), {}), (actual) => actual === error);
  }
});

const frame = (value) => { const body = Buffer.from(JSON.stringify(value)); const head = Buffer.alloc(4); head.writeUInt32LE(body.length); return Buffer.concat([head, body]); };

async function readFrame(socket) {
  let bytes = Buffer.alloc(0);
  for await (const chunk of socket.iterator({ destroyOnReturn: false })) {
    bytes = Buffer.concat([bytes, chunk]);
    if (bytes.length >= 4 && bytes.length >= 4 + bytes.readUInt32LE(0)) {
      return JSON.parse(bytes.subarray(4, 4 + bytes.readUInt32LE(0)).toString('utf8'));
    }
  }
  throw new Error('incomplete pipe response frame');
}

test('pipe reply assertions wait for a complete header and body', async () => {
  const reply = { re: 'toString', ok: false, error: 'unknown op' };
  const bytes = frame(reply);
  for (const split of [2, 9]) {
    const stream = Readable.from([bytes.subarray(0, split), bytes.subarray(split)]);
    assert.deepEqual(await readFrame(stream), reply);
  }
});

test('pipe reply assertions reject a truncated frame', async () => {
  const bytes = frame({ re: 'toString', ok: false, error: 'unknown op' });
  await assert.rejects(readFrame(Readable.from([bytes.subarray(0, -1)])), /incomplete pipe response frame/);
});

/** A fake host on the local pipe; `seen` holds every op after the hello pair. */
async function fakeHost(spec) {
  const id = `slipgates-contract-${process.pid}-${Math.random().toString(36).slice(2)}`;
  const folder = process.platform === 'win32' ? null : mkdtempSync(path.join(os.tmpdir(), 'mcp-'));
  const listen = folder ? path.join(folder, 'host.sock') : `\\\\.\\pipe\\${id}`;
  const seen = [];
  const sockets = new Set();
  const answer = new Map([
    ['hello', {
      protocol: 1,
      machine: { id: '00000000000000000000000000000001', name: 'test', os: process.platform, hostVersion: '0.0.0' },
      capabilities: spec.caps ?? [],
    }],
    ['agent.hello', { principal: spec.principal ?? 'agent:test/1' }],
    ...Object.entries({ ...spec.replies, ...(process.env.SLIPGATES_MCP_COMMAND ? spec.nativeReplies : {}) }),
  ]);
  const server = net.createServer((socket) => {
    sockets.add(socket);
    socket.on('close', () => sockets.delete(socket));
    socket.on('error', () => {});
    let buf = Buffer.alloc(0);
    socket.on('data', (chunk) => {
      buf = Buffer.concat([buf, chunk]);
      while (buf.length >= 4 && buf.length >= 4 + buf.readUInt32LE(0)) {
        const length = buf.readUInt32LE(0);
        const request = JSON.parse(buf.subarray(4, 4 + length).toString('utf8'));
        buf = buf.subarray(4 + length);
        if (request.op !== 'hello' && request.op !== 'agent.hello') seen.push({ op: request.op, data: request.data });
        if (spec.hang?.includes(request.op)) continue;
        if (spec.close?.includes(request.op)) { socket.destroy(); return; }
        const reply = request.op === 'agent.hello' && (spec.helloError || request.data?.token !== TOKEN)
          ? { $error: 'refused' } : answer.get(request.op);
        if (reply === undefined) socket.write(frame({ re: request.id, ok: false, error: 'unknown op' }));
        else if (reply?.$error) socket.write(frame({ re: request.id, ok: false, error: reply.$error }));
        else socket.write(frame({ re: request.id, ok: true, result: request.op === 'session.launch' && reply?.result
          ? { ...reply, request: request.data.request } : reply }));
      }
    });
  });
  const close = async () => {
    for (const socket of sockets) socket.destroy();
    if (server.listening) await new Promise((resolve, reject) => server.close((error) => error ? reject(error) : resolve()));
    if (folder) {
      if (existsSync(listen)) unlinkSync(listen);
      rmdirSync(folder);
    }
  };
  try {
    if (folder) chmodSync(folder, 0o700);
    server.listen(listen);
    await once(server, 'listening');
    if (folder) chmodSync(listen, 0o600);
    return { env: listen, seen, close };
  } catch (error) {
    await close();
    throw error;
  }
}

test('the fake host sends a complete protocol-v1 hello and preserves capabilities', async () => {
  const host = await fakeHost({ caps: ['sessions.read'] });
  const socket = net.connect(host.env);
  try {
    await once(socket, 'connect');
    socket.write(frame({ id: 'hello', op: 'hello', data: { protocol: 1 } }));
    assert.deepEqual(await readFrame(socket), {
      re: 'hello', ok: true, result: {
        protocol: 1,
        machine: { id: '00000000000000000000000000000001', name: 'test', os: process.platform, hostVersion: '0.0.0' },
        capabilities: ['sessions.read'],
      },
    });
  } finally {
    socket.destroy();
    await host.close();
  }
});

test('the fake host accepts only the contract token for agent.hello', async () => {
  const host = await fakeHost({ principal: 'accepted-principal' });
  const socket = net.connect(host.env);
  try {
    await once(socket, 'connect');
    for (const data of [undefined, {}, { token: null }, { token: 'wrong' }, { token: [TOKEN] }]) {
      socket.write(frame({ id: 'auth', op: 'agent.hello', data }));
      assert.deepEqual(await readFrame(socket), { re: 'auth', ok: false, error: 'refused' });
    }
    socket.write(frame({ id: 'auth', op: 'agent.hello', data: { token: TOKEN } }));
    assert.deepEqual(await readFrame(socket), { re: 'auth', ok: true, result: { principal: 'accepted-principal' } });
  } finally {
    socket.destroy();
    await host.close();
  }
});

test('the fake Unix socket and its parent stay private and are removed on close', { skip: process.platform === 'win32' }, async () => {
  const host = await fakeHost({});
  const folder = path.dirname(host.env);
  try {
    assert.notEqual(folder, os.tmpdir());
    assert.equal(statSync(folder).mode & 0o777, 0o700);
    assert.equal(statSync(host.env).mode & 0o777, 0o600);
  } finally {
    await host.close();
  }
  assert.equal(existsSync(host.env), false);
  assert.equal(existsSync(folder), false);
});

test('the fake host exposes the complete endpoint that the server listens on', async () => {
  const host = await fakeHost({});
  const socket = net.connect(host.env);
  try {
    await new Promise((resolve, reject) => {
      socket.once('connect', resolve);
      socket.once('error', reject);
    });
  } finally {
    socket.destroy();
    await host.close();
  }
});

test('the fake host refuses inherited operation names without invoking them', async () => {
  const host = await fakeHost({});
  const socket = net.connect(host.env);
  try {
    await once(socket, 'connect');
    for (const op of ['toString', 'constructor', '__proto__']) {
      const response = readFrame(socket);
      socket.write(frame({ id: op, op, data: {} }));
      assert.deepEqual(await response, { re: op, ok: false, error: 'unknown op' });
    }
  } finally {
    socket.destroy();
    await host.close();
  }
});

async function connect(spec, { client = new Client({ name: 'contract', version: '0' }), openHost = fakeHost } = {}) {
  const host = spec.hostless ? null : await openHost(spec.host);
  const env = { AGENT_BRIDGE_PIPE: host?.env ?? `slipgates-contract-absent-${process.pid}`, AGENT_BRIDGE_TOKEN: spec.host?.token === false || spec.hostless ? '' : TOKEN };
  const close = async () => {
    try { await client.close(); } finally { await host?.close(); }
  };
  try {
    await client.connect(new StdioClientTransport({ command: command[0], args: command.slice(1), env, stderr: process.env.CONTRACT_STDERR ? 'inherit' : 'ignore' }));
    return { host, client, close };
  } catch (error) {
    try { await close(); } catch (cleanupError) {
      throw new AggregateError([error, cleanupError], 'MCP connection and cleanup failed');
    }
    throw error;
  }
}

test('a failed stdio handshake closes the client and fake host', async (t) => {
  const failure = new Error('handshake failed');
  let host, clientClosed = false, hostClosed = false;
  t.after(() => hostClosed ? undefined : host?.close());
  const client = { connect: async () => { throw failure; }, close: async () => { clientClosed = true; } };
  await assert.rejects(connect({ host: {} }, {
    client,
    openHost: async (spec) => {
      host = await fakeHost(spec);
      return { ...host, close: async () => { await host.close(); hostClosed = true; } };
    },
  }), (error) => error === failure);
  assert.equal(clientClosed, true);
  assert.equal(hostClosed, true);
});

test('closing a client still closes the host and reports a client cleanup failure', async () => {
  const failure = new Error('client close failed');
  let hostClosed = false;
  const client = { connect: async () => {}, close: async () => { throw failure; } };
  const run = await connect({ host: {} }, {
    client,
    openHost: async () => ({ close: async () => { hostClosed = true; } }),
  });
  await assert.rejects(run.close(), (error) => error === failure);
  assert.equal(hostClosed, true);
});

function matchesStep(result, want, ops, where) {
  const bindings = new Map();
  assert.equal(Boolean(result.isError), Boolean(want.error), `${where}: isError, got ${JSON.stringify(result.content)}`);
  if (want.text) matches(result.content?.[0]?.text, want.text, `${where} text`, bindings);
  if (want.out) matches(result.structuredContent, want.out, `${where} output`, bindings);
  if (want.ops) matches(ops, want.ops, `${where} ops`, bindings);
  for (const prefix of want.noOps ?? []) assert.equal(ops.some((o) => o.op.startsWith(prefix)), false, `${where}: sent ${prefix}*`);
}

function stepExpectation(step, shared = Boolean(process.env.SLIPGATES_MCP_COMMAND)) {
  return shared && step.nativeExpect ? step.nativeExpect : !shared && step.nodeExpect ? step.nodeExpect : step.expect;
}

test('shared reply calls require an unknown-tool error and no host operations', () => {
  const steps = contract.cases.flatMap((c) => c.steps ?? []).filter((step) => step.tool === 'reply_to_agent_session');
  assert.ok(steps.length > 0);
  const result = { isError: true, content: [{ text: 'Unknown tool reply_to_agent_session.' }] };
  for (const step of steps) {
    const want = step.expect;
    matchesStep(result, want, [], step.tool);
    assert.throws(() => matchesStep({ ...result, isError: false }, want, [], step.tool));
    assert.throws(() => matchesStep({ ...result, content: [{ text: 'not available' }] }, want, [], step.tool));
    assert.throws(() => matchesStep({ ...result, structuredContent: { outcome: 'delivered' } }, want, [], step.tool));
    for (const op of ['session.get', 'session.reply', 'agent.send']) {
      assert.throws(() => matchesStep(result, want, [{ op }], step.tool));
    }
    assert.equal(stepExpectation(step, true), step.expect);
    assert.equal(stepExpectation(step, false), step.nodeExpect);
  }
  const read = { tool: 'read_agent_session', expect: { error: true } };
  assert.equal(stepExpectation(read, true), read.expect);
});

for (const tool of ['launch_agent_session', 'end_agent_session']) {
  test(`${tool} contract rejects different returned and sent request ids`, () => {
    const step = contract.cases.flatMap((c) => c.steps ?? []).find((s) => s.tool === tool && s.expect.out?.request?.startsWith('$'));
    const want = ids(step.expect);
    const request = contract.ids.s;
    const result = { structuredContent: tool === 'launch_agent_session'
      ? { request } : { id: contract.ids.s, request, outcome: 'ended' } };
    const ops = [{ op: tool === 'launch_agent_session' ? 'session.launch' : 'fleet.end',
      data: tool === 'launch_agent_session' ? { role: 'reviewer', request }
        : { version: 1, request, grant: '00000000-0000-0000-0000-000000000000', session: contract.ids.s } }];
    matchesStep(result, want, ops, tool);
    assert.throws(() => matchesStep({ structuredContent: { ...result.structuredContent, request: contract.ids.r } }, want, ops, tool), /request/);
    assert.throws(() => matchesStep(result, want, [{ ...ops[0], data: { ...ops[0].data, request: contract.ids.r } }], tool), /request/);
    matchesStep({ structuredContent: { ...result.structuredContent, request: contract.ids.r } }, want,
      [{ ...ops[0], data: { ...ops[0].data, request: contract.ids.r } }], tool);
    for (const invalid of [undefined, null, [request], 'not-a-uuid']) {
      assert.throws(() => matchesStep({ structuredContent: { ...result.structuredContent, request: invalid } }, want,
        [{ ...ops[0], data: { ...ops[0].data, request: invalid } }], tool), /request/);
    }
  });
}

for (const spec of contract.cases) {
  test(spec.name, { timeout: spec.slow ? 60000 : 20000 }, async () => {
    const run = await connect(spec);
    try {
      if (spec.tools) matchesTools((await run.client.listTools()).tools.map((t) => t.name), spec);
      for (const [i, step] of (spec.steps ?? []).entries()) {
        const where = `step ${i + 1} (${step.tool})`;
        const before = run.host?.seen.length ?? 0;
        const result = await callTool(run.client, { name: step.tool,
          arguments: ids(process.env.SLIPGATES_MCP_COMMAND && step.nativeArgs ? step.nativeArgs : step.args) });
        const want = ids(stepExpectation(step));
        const ops = run.host?.seen.slice(before) ?? [];
        matchesStep(result, want, ops, where);
      }
      if (spec.onlyOps) {
        const allowed = Array.isArray(spec.onlyOps) ? spec.onlyOps : contract[spec.onlyOps];
        for (const o of run.host.seen) assert.ok(allowed.includes(o.op), `unexpected pipe op ${o.op}`);
      }
    } finally {
      await run.close();
    }
  });
}
