#!/usr/bin/env node
// Slipgates MCP server: agent-ha-bridge's tools over the host's local pipe, on this machine.
import { Server } from '@modelcontextprotocol/sdk/server/index.js';
import { StdioServerTransport } from '@modelcontextprotocol/sdk/server/stdio.js';
import { CallToolRequestSchema, ListToolsRequestSchema } from '@modelcontextprotocol/sdk/types.js';
import { pathToFileURL } from 'node:url';
import { openHost, resolveEndpoint, PipeError } from './pipe.mjs';
import { LaunchLedger, endSession, getLaunchOptions, launchSession, listSessions, readSession, readUsage, replyToSession } from './tools.mjs';

export const INSTRUCTIONS =
  'Slipgates messaging is connected on this machine. When you need to message, read or start another ' +
  'agent session, use these tools instead of any other messaging route; they carry your identity and ' +
  'the permissions the owner gave you. If a tool answers "refused", you may not do that here: say so ' +
  'rather than working around it.';

const str = (description) => ({ type: 'string', description });
const SCHEMAS = {
  list_agent_sessions: { type: 'object', properties: { include: { type: 'string', enum: ['content'], description: 'Add each session\'s latest response and question. Default: status only.' } } },
  read_agent_session: {
    type: 'object',
    required: ['session_id'],
    properties: {
      session_id: str('Session id from list_agent_sessions.'),
      since: str('The "since" reply_to_agent_session returned; the answer then waits for a newer turn.'),
      wait_seconds: { type: 'number', description: 'Wait up to this long (max 600) for the turn to finish.' },
    },
  },
  reply_to_agent_session: {
    type: 'object',
    required: ['session_id', 'text'],
    properties: { session_id: str('Session id.'), text: str('The whole message, up to 16 KiB. It arrives as one line.') },
  },
  end_agent_session: {
    type: 'object',
    required: ['session_id'],
    properties: {
      session_id: str('Full session id (a UUID) from list_agent_sessions, never a shortened or guessed one.'),
      request: str('A UUID. Pass the same one again only to learn what an "unknown" or "unconfirmed" end came to.'),
    },
  },
  launch_agent_session: {
    type: 'object',
    properties: {
      machine: str('Ignored: this server reaches this machine only.'),
      prompt: str('The opening prompt, whole, up to 16 KiB.'),
      agent: str('Launcher id from get_launch_options.'),
      workspace: str('Workspace label.'),
      profile: str('Agency profile.'),
      resume: str('Id of a resumable session.'),
      model: str('Model.'),
      effort: str('Effort.'),
      context: str('Context.'),
      permissions: { type: 'string', enum: ['Ask permission', 'Allow all'] },
      role: str('Worker role (letters, digits, hyphens). Omitted: default, which keeps no MCP servers unless launch.workerMcp.default lists them. For more, pass an explicit listed role. Cost/context control, not a security boundary: the host narrows direct copilot only; Claude and Codex are not narrowed, Agency uses its profile. Null or blank roles are rejected.'),
    },
  },
  read_launch_result: { type: 'object', required: ['request'], properties: { machine: str('Ignored.'), request: str('The "request" launch_agent_session returned.') } },
  get_launch_options: { type: 'object', properties: { machine: str('Ignored.') } },
  read_agent_usage: { type: 'object', properties: {}, additionalProperties: false },
};

const NEEDS = {
  list_agent_sessions: 'sessions.read',
  read_agent_session: 'sessions.read',
  reply_to_agent_session: 'sessions.reply',
  end_agent_session: 'sessions.launch', // no capability of its own: the host decides by its launch record
  launch_agent_session: 'sessions.launch',
  read_launch_result: 'sessions.launch',
  get_launch_options: 'sessions.launch',
  read_agent_usage: 'usage',
};

const DESCRIPTIONS = {
  list_agent_sessions: 'List the agent sessions on this machine: status, title, repository and branch (no working folder). include "content" adds the working folder (cwd), latest response and question of each session.',
  read_agent_session: 'Read a session\'s latest answer. Pass the since from reply_to_agent_session to never get a stale answer.',
  reply_to_agent_session: 'Send a message to another agent session on this machine.',
  end_agent_session: 'End a session on this machine that an agent started through the fleet launch route. The host refuses a person-started session, your own, an unknown or shortened id, one with uncommitted or unpushed work, or one it has no launch record for; outcome "refused" with a reason means do not try another way.',
  launch_agent_session: 'Start (or resume) an agent session on this machine.',
  read_launch_result: 'What a launch made through this server came to.',
  get_launch_options: 'What launch_agent_session can name on this machine.',
  read_agent_usage: 'Read this host\'s last usage report, including allowance windows, sources, reading times and errors. Requires an accepted agent principal and the usage capability; no shared or remote reads.',
};

const MAX_TEXT = 16 * 1024;
const UUID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;
const REQUEST_KEY = /^[A-Za-z0-9._:-]{1,128}$/;
// Without an accepted agent principal the connection is unattributed: only reads are offered.
const UNATTRIBUTED_OK = new Set(['list_agent_sessions', 'read_agent_session']);

// #8966: the exit code each tool's CLI verb gives for the same failure, as the native server's DoorOutcomes. Additive: a failure of a
// tool with a row carries structuredContent.exit_code; reply and the launch tools have no row yet.
const SESSION_CODES = { arguments: 2, refusedBeforeSend: 1, refused: 1, hostError: 1, hostErrorBeforeSend: 1, unavailable: 1, failed: 1 };
const FLEET_CODES = { arguments: 2, refusedBeforeSend: 5, refused: 5, hostError: 6, hostErrorBeforeSend: 6, unavailable: 6, failed: 6 };
const EXIT_CODES = { list_agent_sessions: SESSION_CODES, read_agent_session: SESSION_CODES, read_agent_usage: SESSION_CODES, get_launch_options: FLEET_CODES };
const outcome = (error, stage) => stage === 'validating' ? 'arguments'
  // #9114: operational is checked first: a host error before sending (agent.hello failed) is not a refusal.
  : error?.kind === 'refused' ? (error.operational ? (stage !== 'sent' ? 'hostErrorBeforeSend' : 'hostError') : stage !== 'sent' ? 'refusedBeforeSend' : 'refused')
  : error?.kind === 'unavailable' ? 'unavailable' : 'failed';

const allowed = (conn, name) => new Set(conn.hello?.capabilities ?? []).has(NEEDS[name]) && (Boolean(conn.principal) || UNATTRIBUTED_OK.has(name));

function validate(name, args) {
  if (args === null || typeof args !== 'object' || Array.isArray(args)) throw new PipeError('Arguments must be an object.');
  const requireString = (key, { max = 512, optional = false } = {}) => {
    const value = args[key];
    if (value === undefined && optional) return;
    if (typeof value !== 'string' || (!optional && value.length === 0)) throw new PipeError(`${key} must be a${optional ? '' : ' non-empty'} string.`);
    if (Buffer.byteLength(value, 'utf8') > max) throw new PipeError(`${key} is too large (max ${max} bytes).`);
  };
  const requireRequestKey = ({ optional = false } = {}) => {
    const value = args.request;
    if (value === undefined && optional) return;
    if (typeof value !== 'string' || !REQUEST_KEY.test(value)) throw new PipeError('request must be 1 to 128 characters: letters, digits, "-", "_", "." or ":".');
  };
  switch (name) {
    case 'list_agent_sessions':
      if (args.include !== undefined && args.include !== 'content') throw new PipeError('include must be "content".');
      break;
    case 'read_agent_session':
      requireString('session_id');
      requireString('since', { optional: true });
      if (args.wait_seconds !== undefined && !Number.isFinite(args.wait_seconds)) throw new PipeError('wait_seconds must be a number.');
      break;
    case 'reply_to_agent_session':
      requireString('session_id');
      requireString('text', { max: MAX_TEXT });
      break;
    case 'end_agent_session':
      requireString('session_id');
      if (!UUID.test(args.session_id)) throw new PipeError('session_id must be the full session id (a UUID).');
      requireString('request', { optional: true });
      if (args.request !== undefined && !UUID.test(args.request)) throw new PipeError('request must be a UUID.');
      break;
    case 'launch_agent_session':
      requireString('prompt', { max: MAX_TEXT, optional: true });
      requireRequestKey({ optional: true });
      for (const key of ['agent', 'workspace', 'profile', 'resume', 'model', 'effort', 'context', 'permissions', 'role']) requireString(key, { optional: true });
      if (args.role !== undefined && !args.role.trim()) throw new PipeError('role must not be blank; omit it to use the default worker role.');
      break;
    case 'read_launch_result':
      requireRequestKey();
      break;
    case 'read_agent_usage':
      if (Object.keys(args).length) throw new PipeError('read_agent_usage takes no arguments.');
      break;
    default:
  }
}

/** A lazily (re)connected host. Returns null from `ensure` when there is none; throws a host's refusal (a rejected token). */
export function createConnection({ env = process.env, open = openHost, endpoint = () => resolveEndpoint(env) } = {}) {
  let current = null;
  const ensure = async () => {
    if (current && !current.client.closed) return current;
    const where = endpoint();
    if (!where) return (current = null);
    try {
      current = await open({ endpoint: where, token: env.AGENT_BRIDGE_TOKEN?.trim() || undefined });
    } catch (error) {
      current = null;
      if (error?.kind === 'refused') throw error; // as the CLI: a rejected token is a refusal, not an absent host
    }
    return current;
  };
  return { ensure, close: () => current?.client.close() };
}

export function createServer(connection) {
  const ledger = new LaunchLedger();
  const server = new Server({ name: 'slipgates', version: '0.1.0' }, { capabilities: { tools: {} }, instructions: INSTRUCTIONS });

  server.setRequestHandler(ListToolsRequestSchema, async () => {
    const conn = await connection.ensure().catch((error) => { if (error?.kind === 'refused') return null; throw error; });
    if (!conn) return { tools: [] }; // no host, or one that refused this process: stay quiet so the agent falls back
    const tools = Object.keys(SCHEMAS)
      .filter((name) => allowed(conn, name))
      .map((name) => ({ name, description: DESCRIPTIONS[name], inputSchema: SCHEMAS[name],
        ...(name === 'read_agent_usage' ? { annotations: { readOnlyHint: true } } : {}) }));
    return { tools };
  });

  server.setRequestHandler(CallToolRequestSchema, async (request) => {
    const { name, arguments: args = {} } = request.params;
    const json = (value) => ({ content: [{ type: 'text', text: JSON.stringify(value, null, 2) }], structuredContent: value });
    let stage = 'checking';
    try {
      if (!Object.hasOwn(SCHEMAS, name)) throw new PipeError(`Unknown tool ${name}.`);
      stage = 'validating';
      validate(name, args); // before the host, as the native server: bad arguments are exit 2 with or without one
      stage = 'checking';
      const conn = await connection.ensure();
      if (!conn) throw new PipeError('Slipgates is not running on this machine.', 'unavailable');
      if (!allowed(conn, name)) throw new PipeError(`${name} is not available on this connection.`, 'refused');
      stage = 'sent';
      const host = conn.client;
      switch (name) {
        case 'list_agent_sessions': return json(await listSessions(host, args));
        case 'read_agent_session':
          return json(await readSession(host, args.session_id, { since: args.since, waitSeconds: Math.min(600, Number(args.wait_seconds) || 0) }));
        case 'reply_to_agent_session': return json(await replyToSession(host, args.session_id, args.text));
        case 'end_agent_session': return json(await endSession(host, args.session_id, args.request));
        case 'launch_agent_session': return json(await launchSession(host, ledger, args));
        case 'read_launch_result': return json(ledger.read(args.request));
        case 'read_agent_usage': return json(await readUsage(host));
        default: return json(await getLaunchOptions(host));
      }
    } catch (error) {
      const code = EXIT_CODES[name]?.[outcome(error, stage)];
      return { isError: true, content: [{ type: 'text', text: error instanceof Error ? error.message : String(error) }],
        ...(code === undefined ? {} : { structuredContent: { exit_code: code } }) };
    }
  });
  return server;
}

async function main() {
  const connection = createConnection();
  const server = createServer(connection);
  await server.connect(new StdioServerTransport());
}

if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) {
  main().catch((error) => {
    process.stderr.write(`[slipgates-mcp] ${error?.message ?? error}\n`);
    process.exit(1);
  });
}
