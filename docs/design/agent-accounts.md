# Agent accounts: stored login or named tokens, per agent (proposal)

Status: **PROPOSED**, docs only, for Engineering's ruling. Owner ask (Dec 13 2026, 12:52 PT, via Chief S53):
"a durable design that allows flexibility between /login and using N tokens, configurable in settings as part of
each agent block (copilot, claude, etc)." Phase 1: no grants, permissions or policy gates (#6381). Slice 1, the
owner's P0 preflight fix, is PR #7179.

## Today

- **Copilot (direct):** every launch reads the single user-level `COPILOT_GITHUB_TOKEN`, checks it against GitHub
  (`/user`, then `/copilot_internal/user`) and hands it to the child (`CopilotLaunchAccount`, #1518).
  `launch.copilotAccount` optionally pins the login. A stored `/login` is never used for a launch.
- **Agency (main today):** Copilot-kind, so it is checked against and handed the user-level Copilot token like a
  direct launch, which refused a launch on another account's quota (the P0). **With #7179 (open):** not checked, and
  its `COPILOT_GITHUB_TOKEN` is cleared so the selected profile's sign-in is meant to apply.
- **Claude, Codex:** each resolves its own credentials under its home (`CLAUDE_CONFIG_DIR`, `CODEX_HOME`), which
  is not necessarily the stored login: inherited authentication variables are still passed through. The host checks
  nothing and injects nothing.
- One token per machine and user; changing account means editing a user environment variable.

## Model

**Account source, per agent block.** `launch.agents.<id>.account` picks where the session's account comes from:

| Value | Meaning |
|---|---|
| `{ "source": "login" }` | The agent's own stored login (`/login`, Agency's profile sign-in, Claude's or Codex's account file). The host clears **every** variable that agent's credential resolution reads before its stored login (Copilot: `COPILOT_GITHUB_TOKEN`, `GH_TOKEN`, `GITHUB_TOKEN`), so nothing inherited overrides it. Session tooling that needs a GitHub token (`gh`) gets it through its own login, not through these variables, under this source. |
| `{ "source": "token", "name": "<name>" }` | One named token from the machine's token list (below), injected as that agent's variable. |

Defaults keep today's behaviour: `copilot` uses `token` with the migrated name (below); `agency`, `claude` and
`codex` use `login`.

**Named tokens.** `accounts.tokens` lists the machine's tokens by **name only**: `name` (1-64 of
`A-Za-z0-9 ._-`), `agent` (which agent it is for), optional `expectedLogin`, and an optional note. The **value**
lives only in the OS credential store: on Windows a generic credential `AgentBridge/agent-token/<name>` for the
current user. Phase 1 is Windows only; elsewhere a `token` source refuses with a plain reason. Settings never hold
a value. A value is never logged, put in an argument or reason, shown in the UI, sent to the relay or a phone, or
written to a file the host owns.

**Per-launch override.** A launch may name `account` (a token name, or `login`) for its agent. Only a name listed
for that agent is accepted; an unknown one refuses before any worktree or process. The launch form offers the
agent's choices (names and logins, never values). An Agency profile may carry its own default. The launch result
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
2. **Token list and credential store:** config schema (`accounts.tokens`, `launch.agents.<id>.account`), the
   Windows credential-store reader and writer, and a host CLI to set or remove a token; Copilot reads its named
   token through it. Migration of the user-level token.
3. **Per-launch `account`:** protocol field, launch options listing names per agent, validation and refusal codes,
   and the result and status naming the source.
4. **App Settings:** the agent block's source picker and token management (name, agent, expected login; value
   entered once, never shown again).
5. **Claude and Codex token sources:** their variables, identity checks where offered, docs.
6. **Retire `launch.copilotAccount`** after the migration window.

## Open questions for Engineering

1. Credential target naming and scope (`AgentBridge/agent-token/<name>`, current user): agree?
2. Should the launch form be allowed to pick any listed token for any launch, or only the agent block's default
   plus `login`? Phase 1 says no gates; confirm.
3. Claude and Codex: inject API keys (billing differs from a stored subscription login), or leave them
   `login`-only in Phase 1?
4. Non-Windows hosts: refuse `token` sources until a keychain or libsecret slice, as proposed?
