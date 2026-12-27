# Agent accounts: stored login or named tokens, per agent (proposal)

Status: **ACCEPTED** by Engineering (Dec 13 2026; ruling below). Owner ask (Dec 13 2026, 12:52 PT, via Chief S53):
"a durable design that allows flexibility between /login and using N tokens, configurable in settings as part of
each agent block (copilot, claude, etc)." Phase 1: no grants, permissions or policy gates (#6381). Slice 1, the
owner's P0 preflight fix, is PR #7179.

## Today

- **Copilot (direct):** every launch reads the single user-level `COPILOT_GITHUB_TOKEN`, checks it against GitHub
  (`/user`, then `/copilot_internal/user`) and hands it to the child (`CopilotLaunchAccount`, #1518).
  `launch.copilotAccount` optionally pins the login. `launch.copilotAuth` (#6893) picks the credential: `auto` (the token
  when set, else the Copilot CLI's own `/login`), `pat` or `cli`. On the sign-in the host reads the token that `/login`
  stored for config.json's `lastLoggedInUser` on github.com, checks it the same way and hands it over the same way.
- **Agency (main today):** Copilot-kind, so it is checked against and handed the user-level Copilot token like a
  direct launch, which refused a launch on another account's quota (the P0). #7179 briefly left it unchecked under
  the profile's sign-in; the owner ruled (Dec 13 19:33) that a profile is not an account, so it is checked and handed
  the configured Copilot account again (#7239). The profile never picks or implies the account.
- **Claude, Codex:** each resolves its own credentials under its home (`CLAUDE_CONFIG_DIR`, `CODEX_HOME`), which
  is not necessarily the stored login: inherited authentication variables are still passed through. The host checks
  nothing and injects nothing.
- One token per machine and user; changing account means editing a user environment variable.

## Model

**Account source, per agent block.** `launch.agents.<id>.account` picks where the session's account comes from:

| Value | Meaning |
|---|---|
| `{ "source": "login" }` | The agent's own stored login (`/login` for Copilot and Agency, Claude's or Codex's account file). The host clears **every** variable that agent's credential resolution reads before its stored login (Copilot: `COPILOT_GITHUB_TOKEN`, `GH_TOKEN`, `GITHUB_TOKEN`; Claude: `ANTHROPIC_API_KEY`, `ANTHROPIC_AUTH_TOKEN`, `CLAUDE_CODE_OAUTH_TOKEN` and the `CLAUDE_CODE_USE_*` provider switches; Codex: `OPENAI_API_KEY`, `CODEX_API_KEY`, `CODEX_ACCESS_TOKEN`), so nothing inherited overrides it. These are cleared in the child only; `gh` in that session then uses its own stored login. |
| `{ "source": "token", "name": "<name>" }` | One named token from the machine's token list (below), injected as that agent's variable. `copilot` and `agency` (Agency wraps the Copilot CLI) take this in Phase 1; `claude` and `codex` are login-only (Q3). |

Defaults keep today's behaviour: `copilot` and `agency` use the configured Copilot account (the user-level token,
then `token` with the migrated name, below); `claude` and `codex` use `login`.

**Agency is the same as Copilot** (owner, Dec 13 13:42 PT): Agency runs the Copilot CLI, so its block offers the same
choices as `copilot`, `login` or any named token listed for `copilot` or `agency`, with the same identity check, and
quota never refuses. Its token's identity check uses the token's own `expectedLogin`, else `launch.copilotAccount`,
as for `copilot`. **A profile is not an account** (owner, Dec 13 19:33): the Agency profile never picks or implies it.

**Named tokens.** `launch.tokens` lists the machine's tokens by **name only**: `name` (1-64 of
`A-Za-z0-9 ._-`), `agent` (which agent it is for), optional `expectedLogin`, and an optional note. The **value**
lives only in the OS credential store: on Windows a generic credential `AgentBridge/agent-token/<name>` for the
current user. Phase 1 is Windows only; elsewhere a `token` source refuses with a plain reason. Settings never hold
a value. A value is never logged, put in an argument or reason, shown in the UI, sent to the relay or a phone, or
written to a file the host owns.
A token-shaped name (a known token prefix such as `ghp_`, `github_pat_` or `sk-`, or a run of 32+ mixed letters and
digits) is refused as a name and never repeated; a name reaches a log only through `AgentToken.LogName` (Q35 P1).

**A launch section that cannot be read** (launching is off) has lost its account choice, so a session resumed after an
update or a keeper refresh, or converted to headless, refuses with a plain reason rather than use the user-level token.

**Per-launch override.** A launch may name `account` (a token name, or `login`) for its agent. Only a name listed
for that agent is accepted; an unknown one refuses before any worktree or process. The launch form offers the
agent's choices (names and logins, never values) in an Account dropdown separate from Profile, defaulting to the
agent block's setting (owner, Dec 13 19:49). The launch result
and status show which source and name were used, never the value.

**Injection.** Each agent has a fixed variable for its token: `copilot` uses `COPILOT_GITHUB_TOKEN`; `claude` and
`codex` use their documented API-key variables, confirmed per agent in the slice that adds them. A `login` source
sets those variables, and every other override the agent's resolution honours, to nothing in the child. Under a
`token` source, `GH_TOKEN` and `GITHUB_TOKEN` stay untouched, as today.

## Preflight: the account the launch actually uses

- `token` source: an identity check where the agent offers one (Copilot: `/user`, matched against
  `expectedLogin`, then `launch.copilotAccount` while it exists). A missing, malformed, rejected or wrong-login
  token refuses, as today.
- `login` source: no host-side token check. The agent's own sign-in answers at start, and the host may log the
  stored login it can read (Copilot's credential ladder) for the record only.
- **Quota never refuses** (#7179): zero, unreadable or not reported is logged, and shown as a warning where the
  launch form can show one. The agent answers a request its account cannot make.

## Who may change it

Adding, replacing or removing a token, and choosing an agent's default source, is a person action at the machine:
the app's Settings (agent block), or `agent-bridge-host accounts set <name>` reading the value from a hidden prompt
or stdin, never argv. Agent sessions cannot change accounts through the host (no host operation lists values or edits tokens for them).
**Trust boundary, stated plainly:** sessions run as the same Windows user as the host, so a shell-capable session can
read its own injected token from its environment and, with effort, other same-user credentials directly. Phase 1 does
not defend against the user's own sessions; isolating them (a separate OS identity or a credential broker that never
exposes values) is a later phase. A fleet launch may name an
account only from the offered names (Phase 1: no grant). Removing a token used as a default reverts that agent to
`login` and says so.

## Migration from today

- On first run, a user-level `COPILOT_GITHUB_TOKEN` is offered as the `copilot` token named `copilot-default`, read
  from the environment as today, so nothing breaks.
- Saving it in Settings moves the value into the credential store (a person's action); the environment variable is
  then no longer read.
- `launch.copilotAccount` becomes that token's `expectedLogin`. The key stays accepted, with a deprecation note,
  until a later slice removes it.

## Slices (each under the 460-line sensitive cap)

1. **Preflight on the account used** (owner P0, #7179): Agency not checked and its token cleared; quota never refuses.
2. **Token list and credential store:** config schema (`launch.tokens`, `launch.agents.<id>.account`), the
   Windows credential-store reader and writer, and a host CLI to set or remove a token; Copilot reads its named
   token through it. Migration of the user-level token.
   Landing in parts: #10114 (schema and per-launch validation), #10115 (launch reads the named token from the
   store, checks its login and injects it); the CLI and migration follow.
3. **Per-launch `account`:** protocol field, launch options listing names per agent, validation and refusal codes,
   and the result and status naming the source.
4. **App Settings:** the agent block's source picker and token management (name, agent, expected login; value
   entered once, never shown again).
5. **Claude and Codex token sources:** parked (Q3: login-only in Phase 1; needs an owner call).
6. **Retire `launch.copilotAccount`** after the migration window.

## Engineering ruling (Dec 13 2026, ACCEPTED)

- **Q1 credential target:** `AgentBridge/agent-token/<name>`, current user, a Windows generic credential with
  local-machine persistence (never roaming). The name's charset is validated before it forms a target, and the target
  is an opaque key, never parsed.
- **Q2 per-launch choice:** the launch form may pick any token listed **for that agent** (for `copilot` and `agency`, A name listed for
  another agent, or not listed, refuses before any worktree or process. No other gate in Phase 1.
- **Q3 Claude and Codex:** `login` only in Phase 1. API-key billing differs from a subscription login, so token sources
  there need an owner call; slice 5 is parked until then.
- **Q4 off Windows:** a `token` source refuses with a plain reason.

Conditions:

- (a) Values never reach argv, logs, reasons, audit rows, status or the relay; records carry the name only.
- (b) The host reads a value only at launch, into the child environment, and never keeps it. Migration only **offers**
  the user-level `COPILOT_GITHUB_TOKEN`: the environment variable keeps being read until a person saves it in
  Settings.
- (c) Under `login` for Copilot, `GH_TOKEN` and `GITHUB_TOKEN` are cleared **in the child only**; `gh` in that session
  then uses its own stored login.
- (d) Tests: a wrong-login token refuses; an unknown or other-agent name refuses before any worktree.
- (e) Slice 2 is sensitive: two-family reads.

Order: #7179, then slices 2, 3 and 4.