# Copilot executable resolution and initial prompts

On Windows, an implicitly located Copilot now prefers native executables over
batch shims. Resolution is deterministic:

1. Use the first `copilot.exe` in the host's ordered, absolute PATH directories.
2. Otherwise use the existing fixed WinGet `copilot.exe` installation, if present.
3. Otherwise use the first `copilot.cmd` or `copilot.bat` found on PATH.

This is intentionally different from bare `copilot` command lookup: an npm batch
shim earlier on PATH no longer masks a later native executable. The host does not
inspect batch contents or guess npm package layouts. Native PATH candidates keep
their original order. A configured agent path remains authoritative, including a
configured batch shim; a missing configured path never searches elsewhere. Other
agents and non-Windows resolution are unchanged.

Remote initial prompts are already flattened by `LaunchProtocol.Flatten` before
launch arguments are built: controls, including CR/LF/NUL, and Unicode line and
paragraph separators become spaces. A multiline remote prompt therefore does not
reach the batch planner as a multiline argument. Raw controls in other arguments
remain an explicit refusal.

Native launching avoids the batch shell, but still checks Windows' full encoded
command-line limit. Batch launching retains its injection protections, quote and
percent escaping, and 8,191-character full encoded line limit. Percent-heavy text
can exceed that limit even when its unencoded prompt is much shorter. The console
startup planner checks the actual client command before preparing its short
bootstrap command; the bootstrap does not bypass the client limit.

If a `copilot.cmd` or `copilot.bat` initial `-i`/`-p` command cannot be represented,
the refusal includes its resolved extension, prompt character count, and original
planner reason, without prompt contents. It happens before the starter runs.
Representable batch commands are not categorically refused.

This slice does not establish the cause of a pre-registration process exit and
has not been qualified by a live Copilot launch. It does not add prompt-file or
stdin transport: the consulted CLI documentation establishes `-i <prompt>` and
`-p <text>`, not an equivalent interactive prompt-file contract. Pre-registration
stdout/stderr capture remains the separate
[launch-exit diagnostics change](https://github.com/danswett/agent-bridge/pull/5376).
