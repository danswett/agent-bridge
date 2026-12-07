// Runs mcp/test/contract/cases.json against an MCP server process over stdio, with a fake host on the local pipe.
// The server command is SLIPGATES_MCP_COMMAND (a JSON array, e.g. ["agent-bridge-host","mcp"]); the default is the Node server.
// Nothing here imports the server: the same cases are the contract for the .NET port (beta-messaging.md sec 5).
import test from 'node:test';
import assert from 'node:assert/strict';
import net from 'node:net';
import os from 'node:os';
import path from 'node:path';
import { chmodSync, mkdtempSync, readFileSync, readdirSync, realpathSync, rmSync, statSync } from 'node:fs';
import { fileURLToPath } from 'node:url';
import { Client } from '@modelcontextprotocol/sdk/client/index.js';
import { StdioClientTransport } from '@modelcontextprotocol/sdk/client/stdio.js';
import { ErrorCode, McpError } from '@modelcontextprotocol/sdk/types.js';
import { openHost, PipeClient } from '../src/pipe.mjs';

const here = path.dirname(fileURLToPath(import.meta.url));
const contract = JSON.parse(readFileSync(path.join(here, 'contract', 'cases.json'), 'utf8'));
const command = process.env.SLIPGATES_MCP_COMMAND ? JSON.parse(process.env.SLIPGATES_MCP_COMMAND) : [process.execPath, realpathSync.native(path.join(here, '..', 'src', 'server.mjs'))]  // real-cased path: the server starts only when import.meta.url equals argv[1];
const UUID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;

// Ids named in the file ("$s", "$r") are replaced before use, in arguments and expectations alike.
const ids = (v) => (v === '$long' ? 'x'.repeat(17000) : typeof v === 'string' ? (contract.ids[v.slice(1)] && v.startsWith('$') && v.length === 2 ? contract.ids[v.slice(1)] : v)
  : Array.isArray(v) ? v.map(ids) : v && typeof v === 'object' ? Object.fromEntries(Object.entries(v).map(([k, x]) => [k, ids(x)])) : v);

/** Subset match: objects by the expected keys, arrays by length then element, strings exactly unless a placeholder. */
export function matches(actual, want, where = 'value', captures = new Map()) {
  if (want === '$any') return assert.notEqual(actual, undefined, `${where} must be present`);
  if (want === '$absent') return assert.equal(actual, undefined, `${where} must be absent`);
  if (want === '$uuid') return assert.match(String(actual), UUID, `${where} must be a UUID`);
  if (typeof want === 'string' && want.startsWith('re:')) return assert.match(String(actual), new RegExp(want.slice(3), 'i'), where);
  if (Array.isArray(want)) {
    assert.ok(Array.isArray(actual) && actual.length === want.length, `${where}: expected ${want.length} items, got ${JSON.stringify(actual)}`);
    return want.forEach((w, i) => matches(actual[i], w, `${where}[${i}]`, captures));
  }
  if (want && typeof want === 'object') {
    if (Object.hasOwn(want, '$capture')) {
      matches(actual, want.$match ?? '$any', where, captures);
      assert.equal(captures.has(want.$capture), false, `${where}: duplicate capture ${want.$capture}`);
      captures.set(want.$capture, actual);
      return;
    }
    if (Object.hasOwn(want, '$ref')) {
      assert.ok(captures.has(want.$ref), `${where}: missing capture ${want.$ref}`);
      return assert.deepEqual(actual, captures.get(want.$ref), where);
    }
    assert.ok(actual && typeof actual === 'object', `${where}: expected an object, got ${JSON.stringify(actual)}`);
    return Object.entries(want).forEach(([k, w]) => matches(actual[k], w, `${where}.${k}`, captures));
  }
  assert.deepEqual(actual, want, where);
}

const frame = (value) => { const body = Buffer.from(JSON.stringify(value)); const head = Buffer.alloc(4); head.writeUInt32LE(body.length); return Buffer.concat([head, body]); };

/** A fake host on the local pipe; `seen` holds every op after the hello pair. */
async function fakeHost(spec, token = 'abat1_contract', { tempRoot = os.tmpdir(), createServer = net.createServer } = {}) {
  const id = `slipgates-contract-${process.pid}-${Math.random().toString(36).slice(2)}`;
  const seen = [];
  const sockets = new Set();
  const answers = new Map(Object.entries(spec.replies ?? {}));
  const server = createServer((socket) => {
    sockets.add(socket);
    socket.once('close', () => sockets.delete(socket));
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
        const reply = request.op === 'agent.hello'
          ? (spec.helloError || !token || request.data?.token !== token ? { $error: 'refused' } : { principal: spec.principal ?? 'agent:test/1' })
          : answers.has(request.op) ? answers.get(request.op)
            : request.op === 'hello' ? { protocol: 1, machine: { id: '00000000000000000000000000000001', name: 'contract', os: 'test', hostVersion: '0' }, capabilities: spec.caps ?? [] }
              : undefined;
        if (reply === undefined) socket.write(frame({ re: request.id, ok: false, error: 'unknown op' }));
        else if (reply?.$error) socket.write(frame({ re: request.id, ok: false, error: reply.$error }));
        else socket.write(frame({ re: request.id, ok: true, result: reply }));
      }
    });
  });
  const directory = mkdtempSync(path.join(tempRoot, 'sg-contract-'));
  const listen = process.platform === 'win32' ? `\\\\.\\pipe\\${id}` : path.join(directory, 'host.sock');
  const close = async () => {
    try {
      for (const socket of sockets) socket.destroy();
      await new Promise((resolve, reject) => {
        server.close((error) => error && error.code !== 'ERR_SERVER_NOT_RUNNING' ? reject(error) : resolve());
      });
    } finally {
      rmSync(directory, { recursive: true, force: true });
    }
  };
  try {
    if (process.platform !== 'win32') chmodSync(directory, 0o700);
    await new Promise((resolve, reject) => {
      server.once('error', reject);
      server.listen(listen, () => { server.off('error', reject); resolve(); });
    });
    if (process.platform !== 'win32') chmodSync(listen, 0o600);
    return { env: listen, directory, seen, close };
  } catch (error) {
    await close();
    throw error;
  }
}

async function connect(spec, serverCommand = command, makeHost = fakeHost) {
  const token = spec.host?.token === false || spec.hostless ? '' : 'abat1_contract';
  const host = spec.hostless ? null : await makeHost(spec.host, token);
  const env = { AGENT_BRIDGE_PIPE: host?.env ?? `slipgates-contract-absent-${process.pid}`, AGENT_BRIDGE_TOKEN: token };
  const client = new Client({ name: 'contract', version: '0' });
  const close = async () => { try { await client.close(); } finally { await host?.close(); } };
  try {
    await client.connect(new StdioClientTransport({ command: serverCommand[0], args: serverCommand.slice(1), env, stderr: process.env.CONTRACT_STDERR ? 'inherit' : 'ignore' }));
    return { host, client, close };
  } catch (error) {
    await close();
    throw error;
  }
}

async function runSteps(run, spec) {
  const captures = new Map();
  if (spec.tools) assert.deepEqual((await run.client.listTools()).tools.map((t) => t.name).sort(), spec.tools);
  for (const [i, step] of (spec.steps ?? []).entries()) {
    const where = `step ${i + 1} (${step.tool})`;
    const before = run.host?.seen.length ?? 0;
    const result = await run.client.callTool({ name: step.tool, arguments: ids(step.args) }).catch((error) => {
      if (!(error instanceof McpError) || ![ErrorCode.MethodNotFound, ErrorCode.InvalidParams].includes(error.code)) throw error;
      return { isError: true, content: [{ text: error.message }] };
    });
    const want = ids(step.expect);
    const ops = run.host?.seen.slice(before) ?? [];
    assert.equal(Boolean(result.isError), Boolean(want.error), `${where}: isError, got ${JSON.stringify(result.content)}`);
    if (want.text) matches(result.content?.[0]?.text, want.text, `${where} text`, captures);
    if (want.ops) matches(ops, want.ops, `${where} ops`, captures);
    if (want.out) matches(result.structuredContent, want.out, `${where} output`, captures);
    for (const prefix of want.noOps ?? []) assert.equal(ops.some((o) => o.op.startsWith(prefix)), false, `${where}: sent ${prefix}*`);
  }
  if (spec.onlyOps) {
    const allowed = Array.isArray(spec.onlyOps) ? spec.onlyOps : contract[spec.onlyOps];
    for (const o of run.host.seen) assert.ok(allowed.includes(o.op), `unexpected pipe op ${o.op}`);
  }
}

for (const spec of contract.cases) {
  test(spec.name, { timeout: spec.slow ? 60000 : 20000 }, async () => {
    const run = await connect(spec);
    try {
      await runSteps(run, spec);
    } finally {
      await run.close();
    }
  });
}

test('contract matcher requires wildcard values and correlates captured request ids', () => {
  assert.throws(() => matches({}, { request: '$any' }));
  matches({ request: null }, { request: '$any' });
  const captures = new Map();
  matches({ request: contract.ids.r }, { request: { $capture: 'request', $match: '$uuid' } }, 'pipe', captures);
  matches({ request: contract.ids.r }, { request: { $ref: 'request' } }, 'output', captures);
  assert.throws(() => matches({ request: contract.ids.s }, { request: { $ref: 'request' } }, 'output', captures));
  assert.throws(() => matches({}, { request: { $capture: 'missing' } }, 'pipe', captures));
});

test('contract fake host refuses inherited method names', async () => {
  const host = await fakeHost({ caps: [] });
  const { client } = await openHost({ endpoint: host.env });
  try {
    for (const op of ['toString', 'constructor', '__proto__']) await assert.rejects(client.request(op), /unknown op/);
  } finally {
    client.close();
    await host.close();
  }
});

test('contract fake host closes even with an active pipe connection', async () => {
  const host = await fakeHost({ caps: [] });
  const { client } = await openHost({ endpoint: host.env });
  const closing = host.close();
  let timer;
  try {
    await Promise.race([closing, new Promise((_, reject) => { timer = setTimeout(() => reject(new Error('host stayed open')), 1000); })]);
  } finally {
    clearTimeout(timer);
    client.close();
    await closing;
  }
});

test('contract connection failure closes the fake host on spawn and initialization errors', async () => {
  const rejectInitialize = `process.stdin.once('data', data => {
    const request = JSON.parse(data.toString().trim());
    process.stdout.write(JSON.stringify({jsonrpc:'2.0', id:request.id, error:{code:-32602, message:'initialize refused'}})+'\\n');
  });`;
  for (const serverCommand of [[`slipgates-missing-${process.pid}`], [process.execPath, '-e', rejectInitialize]]) {
    let host, closed = false;
    try {
      await assert.rejects(connect({ host: { caps: [] } }, serverCommand, async (spec) => {
        host = await fakeHost(spec);
        return { ...host, close: async () => { closed = true; await host.close(); } };
      }));
      assert.equal(closed, true, 'failed initialization must close the host');
    } finally {
      if (!closed) await host?.close();
    }
  }
});

test('contract runner accepts deliberate MCP refusals but fails on crashes and timeouts', async () => {
  const spec = { steps: [{ tool: 'unknown', args: {}, expect: { error: true } }] };
  for (const code of [ErrorCode.MethodNotFound, ErrorCode.InvalidParams]) {
    await runSteps({ client: { callTool: async () => { throw new McpError(code, 'refused'); } } }, spec);
  }
  for (const error of [new Error('crashed'), ...[ErrorCode.ConnectionClosed, ErrorCode.RequestTimeout, ErrorCode.InternalError].map((code) => new McpError(code, 'failed'))]) {
    await assert.rejects(runSteps({ client: { callTool: async () => { throw error; } } }, spec), (actual) => actual === error);
  }
});

test('contract cases reject wider list scope and forwarding of every invalid call', async () => {
  const scope = contract.cases.find((spec) => spec.name.startsWith('same-person scope:'));
  const invalid = contract.cases.find((spec) => spec.name.startsWith('unknown tools,'));
  for (const step of [scope.steps[0], ...invalid.steps]) {
    const run = { host: { seen: [] }, client: { callTool: async () => {
      run.host.seen.push({ op: step.tool === 'list_agent_sessions' ? 'sessions.list' : 'session.get', data: { scope: 'fleet' } });
      return { isError: Boolean(step.expect.error) };
    } } };
    await assert.rejects(runSteps(run, { steps: [step] }), { code: 'ERR_ASSERTION' });
  }
});

test('contract end cases reject mismatched generated and caller-supplied pipe request ids', async () => {
  for (const spec of contract.cases.filter((item) => item.steps?.[0]?.tool === 'end_agent_session' && item.steps[0].expect.out?.request)) {
    const step = spec.steps[0];
    const output = ids(step.expect.out);
    const run = { host: { seen: [] }, client: { callTool: async () => {
      run.host.seen.push({ op: 'fleet.end', data: { version: 1, session: contract.ids.s, grant: '00000000-0000-0000-0000-000000000000', request: contract.ids.s } });
      return { structuredContent: { ...output, request: contract.ids.r } };
    } } };
    await assert.rejects(runSteps(run, spec), { code: 'ERR_ASSERTION' });
  }
});

test('contract fake host provides the protocol and machine identity required by the .NET client', async () => {
  const host = await fakeHost({ caps: ['sessions.read'] });
  let client;
  try {
    const opened = await openHost({ endpoint: host.env });
    client = opened.client;
    assert.equal(opened.hello.protocol, 1);
    assert.equal(typeof opened.hello.machine?.id, 'string');
    assert.ok(opened.hello.machine.id.length > 0);
    assert.deepEqual(opened.hello.capabilities, ['sessions.read']);
  } finally {
    client?.close();
    await host.close();
  }
});

test('contract fake host owns a private socket directory and removes it on close', async () => {
  const host = await fakeHost({ caps: [] });
  try {
    assert.equal(typeof host.directory, 'string');
    assert.ok(statSync(host.directory).isDirectory());
    if (process.platform !== 'win32') {
      assert.equal(path.dirname(host.env), host.directory);
      assert.equal(statSync(host.directory).mode & 0o777, 0o700);
      assert.equal(statSync(host.env).mode & 0o777, 0o600);
    }
  } finally {
    await host.close();
  }
  assert.throws(() => statSync(host.directory), { code: 'ENOENT' });
});

test('contract fake host removes its socket directory when listening fails', async () => {
  const tempRoot = mkdtempSync(path.join(os.tmpdir(), 'sg-contract-test-'));
  let unexpected;
  try {
    await assert.rejects(async () => {
      unexpected = await fakeHost({}, 'abat1_contract', { tempRoot, createServer: (onConnection) => {
        const server = net.createServer(onConnection);
        server.listen = () => { queueMicrotask(() => server.emit('error', new Error('listen refused'))); return server; };
        return server;
      } });
    }, /listen refused/);
    assert.deepEqual(readdirSync(tempRoot), []);
  } finally {
    await unexpected?.close();
    rmSync(tempRoot, { recursive: true, force: true });
  }
});

test('contract fake host refuses missing or incorrect forwarded credentials', async () => {
  const token = 'abat1_fixture';
  const host = await fakeHost({ principal: 'agent:fixture/1' }, token);
  const client = await new PipeClient(host.env).connect();
  try {
    for (const data of [{}, { token: '' }, { token: 'abat1_wrong' }]) {
      await assert.rejects(client.request('agent.hello', data), /refused/);
    }
    assert.deepEqual(await client.request('agent.hello', { token }), { principal: 'agent:fixture/1' });
  } finally {
    client.close();
    await host.close();
  }
});

test('contract all-tools trace rejects a forbidden operation from read_launch_result', async () => {
  const spec = contract.cases.find((item) => item.name.startsWith('using every tool'));
  const run = { host: { seen: [] }, client: { callTool: async ({ name }) => {
    if (name === 'read_launch_result') run.host.seen.push({ op: 'session.stop' });
    return {};
  } } };
  await assert.rejects(runSteps(run, spec), /unexpected pipe op session.stop/);
});
