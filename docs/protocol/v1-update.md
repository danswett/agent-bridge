# Protocol v1: updates (`update.*`)

**#6482 narrows the usage-check waits below:** app and host-owned installers skip live
allowance-probe holds only with verified installation ownership. No owner, missing/stale
records or mixed verified/unverified hosts still require a live hold; an unreadable hold refuses
apply and Stop. Those owners retain the 11-minute signed Update now hold and `usage-check`.
See [the current install boundary](../design/updates-fast-fleet-update.md#1-where-things-stand).

Another of the person's devices sees a machine's updates and asks for one: the PWA and the
Windows app list, under each machine that offers them, the release it runs, a newer one once a
check has found it, what its app is doing about it, and how the last update ended, with
**Check**, **Install** and **Check all** (#51).

The Windows app on that machine does the work, as it does its own background updates
([app-windows.md](../app-windows.md#updates-velopack-one-version-for-app-and-host)): it finds the release on the machine's own
update feed (never agent-ha-bridge's, design G2) and downloads it. A person's Install goes at
once, over running turns and waiting questions; unasked "Install between turns" keeps its
gap and question rules below. The app stops the host and restarts both on
the new release. Older apps may still wait for idle, with the pre-#516 exception below. The host only carries what its app
reports to the devices, and their presses to its app. It decides who may press. Test vectors for
the records are in [`vectors/update.json`](vectors/README.md); [v1-sessions.md](v1-sessions.md#test-vectors)
says how to regenerate them.

## Who may ask

| Rule | Why |
|---|---|
| Through the relay only (a Noise channel); never on the machine's own pipe | The pipe is where agents, the MCP server and the Home Assistant connector are. The app beside the host updates its machine from Settings |
| Only a device the relay lists as `pwa` or `app` (a person's phone, browser or Windows app) | Another machine's host is where agents act. As for folder-trust answers, the kind is what a device says it is: something holding the account's token could claim `pwa`, and all it could then do is install the machine's own release, at once, and only one newer than the one installed (owner, Dec 9, #6362: updates never wait for sessions or questions, which are re-attached after). Update now (#1159, design below) adds a signed press and #801's restart cap, as it was built when Install still waited |
| Nothing on a read-only machine (`delivery.readOnly`, or agent-ha-bridge running for this user, G5) | hello offers no `update`, and every `update.*` is refused, reads included, as #112 withdrew Home Assistant's Install there. A machine that becomes read-only after a press was accepted lets go of presses still waiting, and its app, which reads the host's `readOnly` again just before stopping it, refuses an install it took before |
| Not while another profile's app or host runs from the same installation, unless that profile's host is proved over its own pipe to be signed in to the same account | Velopack stops every process in the package, busy or not, and restarts only the profile that installed. The app refuses at once, before anything is downloaded, and again just before it stops the host. A proved same-account profile's host (and launcher) joins the one update instead: held like this profile's, stopped through its own delivery-fenced planned stop before the hand-over, and started again by the next start (#6497). Its app is asked to quit first and started again after; one that would cut something typed keeps the update back (#7004) |
| Not when the app is not running, or cannot update (a build folder rather than an installed copy) | Nothing would carry it out |

Set to "Restart to update" (the default), the app never installs a release by itself (#516): it
downloads it in the background ("Download updates automatically") and waits for a person, Restart
to update at the machine or Install here. Set to "Install between turns" (#689, a machine agents
use), running turns and pending questions never hold automatic installation (#6500, #6530).
A complete readable snapshot admits it promptly; idle snapshots settle for five seconds.
The host restarts without ending the agents or answering their questions. Transcript-backed
questions retain their full session/question identities and previous answerability on reconnect.
Existing hook-only answer-at-machine restrictions (the #954 caveat below) are unchanged.
Unread snapshots still hold initial admission. Its state says so (`automatic` true, phase
`waiting`); after six hours, a held update's reminder reads "Needs you: …".
Automatic installs go at any time by default (#4468; owner, Dec 13 10:27 PT). Where a person chose the update
window (02:00-05:00 Pacific Time as offered), outside it `waiting` reads "it waits for the update window
02:00-05:00 Pacific Time". A press (Restart to update, Install, Update now) is never held by the window.
Being asked stands in for that switch, for that release: an asked install goes ahead with the
switch off. It goes at once, over turns running and questions waiting, which are re-attached after
the update (owner, Dec 9, #6362; #6504, #6496); only a snapshot of its sessions still being read holds it.
Once a plain Install or automatic install is selected,
turns or questions arriving during status/probe vetting, file checks or just before stopping
the host do not send it back to a quiet-time wait (#6485), including an install selected over a running turn.
The original request stays in the app's kept intent and is recorded for handoff.
A replacement session snapshot must still be read in full. Current owner policy,
read-only/other-profile refusals, probe holds and package integrity/source checks remain gates.
This does not change signed Update now's host departure checks or startup replay.

Supporting hosts transfer their hook-intake cursor on the app's planned replacement stop.
The replacement claims it once, before renewing the unchanged heartbeat, within its existing
60-second lifetime. Session/question identities and answer attempts stay unchanged; queued
terminal events still retire approvals. Expired, unplanned or unverified gaps remain
fail-closed: their Codex approvals must be answered at the machine.

An app from before #516 still installs by itself, and goes ahead six hours after it found the
release whatever the sessions are doing. Its update state can't be told from a newer app's (it
sends `automatic` too, and nothing in the state carries the app's behaviour), so a device's Install
confirmation keeps that caveat rather than promising every machine waits as long as it takes.
Such an app usually installs a newer release by itself within about six hours of finding it, but
not if its "Install updates automatically" is off or it isn't running, so a mixed fleet can last
longer, and the caveat stays until no such app is left.

## Accepted-install recovery

An accepted install is saved with its de-duplication before ownership is acknowledged; a refused write is
not acknowledged, and is retried. That one saved record (request, time pressed, signed Update now terms, the device,
and the original account, relay, profile folder and machine) is the press: it is cleared when the press ends.
A record missing any of that (or an Update now's release, life or device) is not replayed; it ends as Restarted.
Transient host/status loss retries while the app runs, revalidating identity and read-only without a second press or starting an absent host.
An accepted press does not lapse; an Update now past its 15 minutes waits for quiet as on main (#6507).
A TPM deferral waits as on main (#6586); an unrelated link failure after one, a host refusing the link,
ends the press as any other. An accepted press survives an app restart (owner ruling D2): the next start carries it
out from its record through the same checks, skipping only "already taken"; an Update now still passes every departure
check. A lost departure answer ends the press while the app runs; an app that stopped before its answer asks again
for the same request, and the host that committed it answers `committed` again without departing twice, only
while that host's departure is still in progress; a host restarted since answers `changed`, and a new press is needed.
Work cancelled from within the app (a check, download or install before hand-over; not an HTTP timeout) is retried,
neither a failure nor the owner's cancellation (code `interrupted`); a departed Update now so interrupted is retried
by the running app asking the host to depart again for the same request, which only the same live host answers
`committed`. Only the owner's decline at Restart to update is reported `cancelled`.
A connection that failed or timed out while an accepted Install or Update now checks or downloads (#6525) is still
logged as a failure, not `interrupted`, but keeps the press and its release, without another press: they are tried
again after two minutes, doubling to thirty, plus up to a quarter more at random, a wait saved with the press so an
app restart keeps it. A refusal (4xx), TLS, a checksum mismatch or a halt still ends the press `failed`.
Consent and quiet rules are unchanged. Failed apply or quit restores only a host/launcher observed during stop; pending recovery survives retry/Quit.

## How often

| Limit | |
|---|---|
| Presses per device | Each device may have 3 presses of each kind taken in 10 minutes. A Check past the guard returns the app's last reported state without queuing a check or extending the guard, even when 8 presses wait. An Install past the guard is refused with `code: rate-limited` and `retryAt`: exactly when the oldest counted press ages out. The host logs a refusal from a device at most once a minute |
| Presses waiting | At most 8 wait for the machine's app at once; a new one is then refused (`"this machine has too many presses waiting for its app already; try again in a few minutes"`), never one already accepted dropped |
| The same press | A request sent again is the same press, before and for ten minutes after the app took it, and the app remembers the last 32 it took across restarts: none is carried out twice |
| The feed | A press within a minute of the app's last check is answered from that check (its release, or its failure) without asking the feed again |
| Between checks (#6366) | After a successful check of the release list, the app asks the relay with `If-None-Match` at most every 50 seconds (`PollEvery`), never GitHub, including during rate-limit holds. A changed list (the releases' tags, ids, prerelease/draft flags and asset names/ids/URLs; download counts ignored) requests one full validated check; failed-check retries stay pending across unchanged or failed probes. A channel-feed rate limit consumes that pending retry; unchanged-list recovery waits for the hold to end, while a later different list can still request a validated check. A failed scheduled check is retried too, even if discovery already adopted its list; a source change clears the old source's pending work. Once a new list reaches the relay, an eligible running app normally sees it within about one to two minutes when the channel feed is not limiting requests. Publish-to-seen latency also includes relay freshness (60 seconds with its GitHub token, 300 without); the 30-minute check stays the backstop. Relay validation/grace and GitHub's shared freshness/backoff still apply, including to matching-list confirmations. A valid matching list moves the card's `checkedAt` to the relay copy's time, including body-read age; only a successful check of a copy newer than the refusal ends a hold, never probe-only display freshness |
| Downloads | After a failed download, Checks, Settings and background downloads wait ten minutes, doubling after each further failure in a row up to four hours. An explicit Install (Try again now, including Update now) retries the known download once without asking the feed again or clearing the background hold or its failure count. That retry is bound to the release selected: if it changes before downloading, the press fails without downloading another release. A successful download ends the hold; another failure extends it as usual. Replaying a taken request starts nothing. The app retries in the background when the hold ends, without asking the feed again |

## Capability

hello's `capabilities` include `update` on a channel through the relay to a machine that is not
read-only. The pipe never offers it.

### Release hint contract (#2240)

The relay hello may optionally carry `releaseHint: true`; absent, false, a duplicate or any
non-boolean value does not opt in. This is a relay-hello field, not a Noise hello capability.
Advertising it and sending hints belong to later slices; this slice only defines parsing.

| Relay control frame field | Required validation |
|---|---|
| `t` | Exactly `release.hint` |
| `tag` | `^v0\.1\.[0-9]{1,19}$`, also the existing release eligibility rule: canonical decimal run, no leading zeros except zero itself, at most Int64.MaxValue |
| `channel` | Exactly `win` or `win-arm64` |
| `seenAt` | UTC ISO timestamp ending `Z`, under 40 characters, at most five minutes ahead of now |

The **whole UTF-8 frame is under 256 bytes**. Missing, duplicate, extra, malformed or invalid
fields drop the frame and increment `ReleaseHints.Dropped`. Its diagnostic callback receives
only `t`, `tag`, `channel`, `seenAt` or `frame`, never an input value or an unrecognised field name.
The bounded reader returns untrusted control JSON, not release authority. No hint is trusted,
shown, used to install or followed as a URL; it carries no URL. Detection and host/app use are
later slices. Shared examples are `vectors/update.json`'s `release-hints` context.

## Ops

| Op | Data | Result |
|---|---|---|
| `update.get` | none | `UpdateState` |
| `update.subscribe` | none | `UpdateState`, then an `update.state` event (data: `UpdateState`) whenever it changes. Nothing is sent ahead of the response |
| `update.check` | `{ "request": "<uuid>" }` | `UpdateCommandResult` |
| `update.install` | `{ "request": "<uuid>" }`, or for Update now `{ "now": SignedCommand }` | `UpdateCommandResult` |

`request` is the device's UUID for one press; the same press sent again is the same ask.
`update.check` and `update.install` without one fail with an error. `now` is **Update now**
([below](#update-now-1159)): the host's (slice 1), the app's (slice 2) and the PWA's (slice 3)
halves are built; the Windows app's (slice 4) is not yet. Its press carries the
request **only inside the signed command**, never beside it, so a host that doesn't know `now`
finds no `request` and refuses the press with that error: it can never fall back to a plain
Install (Connection, settled decision 6). A client never sends both: a host that knows `now`
refuses a press carrying `request` beside `now` as `bad-args`, so a client that did would be
caught against a new host rather than turned into a plain Install by an old one (security
review, Low). A client sends it only to a machine whose state says `canUpdateNow`.

### `UpdateState`

| Field | Type | |
|---|---|---|
| `current` | string? | The release installed. With no app reporting, the host's own version |
| `installer` | bool | Whether an updater is there to act: the Windows app, running and installed |
| `unavailable` | string? | Why nothing can be asked now (`"the Slipgates app is not running on this machine, and it is what installs updates"`, `"this copy of the app was not installed by its updater, so it cannot update"`) |
| `available` | string? | The newer release the last check found, from a device's press, the app's own schedule or its Settings; still there if its download failed, gone once a check finds nothing newer or the app's Include pre-releases changes. Before any check, or while the feed refuses, a release an earlier run of the app downloaded |
| `notes` | string? | Its release notes |
| `skipped` | string? | With `available` null and the app's Include pre-releases off: a newer pre-release on the list for this machine's channel that the last check passed over, so devices say so rather than "Up to date" (#8409). At most 64 characters |
| `checkedAt` | time? | As of when the last successful check's list was fetched; a relay list includes its cache age. Age is `max(0, now - checkedAt)`, not time since this machine read the list |
| `checkSource` | string? | `cdn` or `github` for that successful check, including a shared cached list; unknown/older hosts omit it. A failed check does not replace it |
| `gitHubRemaining` | int? | Last directly observed GitHub API remaining quota, including 0 on a refusal; absent when unknown, never inferred from a relay |
| `gitHubQuotaAt` | time? | When that quota header was observed directly. Relay/shared-cache reads and replies without a usable quota header never renew it. Quota is historical, not a promise of current network allowance; old readers ignore these optional fields |
| `phase` | `idle` `checking` `downloading` `waiting` `installing` | `waiting`: a release is downloaded and will install, because a device asked, at once (#6496); an accepted Update now (`requestNow`) does not wait for session activity within its consent window (#6513), though older hosts can return that hold. Any usage-check hold (`waitingCode` `usage-check`) ends `refused` with code `usage-check` after 11 minutes; past its 15 minutes the press is kept but no longer covers what was confirmed (#6507, [The confirmation](#the-confirmation)). One downloaded and waiting for the person at the machine is `idle`, with `available` set |
| `progress` | int? | 0–100 while downloading |
| `waiting` | string? | While waiting: for what (a session busy, another profile running). Also, in any phase, once a release has waited more than six hours (held by the machine, or downloaded and not restarted into): "Needs you: the update to X has waited since T because Y" (#800, a reminder; nothing installs because of it) |
| `request` | string? | The press being carried out now, if one is; a Restart to update has its own until its result, never in `last` |
| `automatic` | bool | Whether the app installs updates without being asked. From #516 on, `true` only on a machine set to "Install between turns" (#689), whose phase is then `waiting` while a release waits for idle-snapshot settling, a readable snapshot or the update window (#4468). Running turns and pending questions never hold it (#6500, #6530) |
| `last` | `UpdateResult`? | How the last update asked for, or installed by itself, ended |
| `canUpdateNow` | bool | **#1159, the host's.** Whether Update now can be pressed here: the app running, installed and new enough to carry it out (it says so in `host.update.report`'s `carriesUpdateNow`), `permissions.remoteManage` on, the machine not read-only, no agent sign-in under way, no other Update now downloading or leaving (no restart slot is needed since Dec 14: updates are taken as often as they are offered). Absent reads as false. Whatever the app puts here is dropped |
| `updateNowWhy` | string? | **#1159, the host's.** With `available` set and `canUpdateNow` false: why, as a code (`disabled`, `read-only`, `old-app`, `unavailable`, `sign-in`, `busy`; `restart-cap` from older hosts only), which a client words itself ([What the person sees](#what-the-person-sees)). A read-only machine serves no `update.*` at all; `read-only` is for a state a client already holds when the machine turns read-only, or one served in the moment before it notices |
| `updateNowAt` | time? | **#1159, the host's.** With `updateNowWhy` `restart-cap` (older hosts only: Update now spends no restart slot since Dec 14): when the first slot frees |
| `busy` | `UpdateBusy`? | **#1159, the host's.** Only with `canUpdateNow`: what Update now would go over, from the host's own session snapshot ([What the phone sees](#what-the-phone-sees-before-the-press)); sent again when a session changes, at most every 2 s |
| `requestNow` | bool | **#1159, the app's.** The press in `request` is an Update now |
| `waitingCode` | string? | **#1159, the app's.** With phase `waiting`: why, as a code a client words itself (`turn-running`, `question-waiting`, `unknown`, `usage-check`), never showing `waiting`'s text ([The confirmation](#the-confirmation)) |
| `bytes`, `total` | long? | Optional real download byte counts, each non-negative; absent means unknown. Never infer bytes from elapsed time |
| `downloaded` | bool? | `true` only after the package checksum passed; absence is unknown, not false |
| `installing` | time? | When installation started, reported by the updater |
| `leaving` | `UpdateLeaving`? | `{to, at, backBy}`: target release, departure instant, expected return (3 minutes after `at`). Channel closure after this fact permits a client's restarting inference; it is not itself proof of return |
| `back` | `UpdateBack`? | `{from, to, request?, at}`: observed return on `to`, correlated to the press when one exists. A client confirms only when `current` equals `to` and the request matches |
| `mode` | `restartToUpdate` `installBetweenTurns` `asSoonAsReady`? | Read-only configured mode; unknown values read as `restartToUpdate`. Defining a value does not enable its installation behavior |
| `checksHeldUntil` | time? | End of the updater's background-check hold, a UTC instant, never a local time-of-day string |
| `policy` | `UpdatePolicy`? | `{state: ok \| stale \| unreadable, at?}`: availability of authoritative bad-release protection. `at` is the last authoritative check, not a relay hint. Unknown state reads as `unreadable`; absence never means `ok` |
| `status` | `UpdateStatusLine`? | The host's: the one line every device shows for this state ([below](#updatestatusline-8408)). Absent from older hosts |

An unknown `phase` reads as `idle`. Text fields are cut to 64 bytes (versions), 512 (reasons)
and 4 KiB (notes).

These #2229 fields define the wire only; reporters and enforcement ship separately under
[#2225](../design/updates-fast-fleet-update.md). All are optional and omitted when unknown.
The Windows app reports `bytes`, `total`, `downloaded`, the install-start instant `installing`,
the observed matching-target return `back`, and failure `last.step` (`downloading`, `installing`,
`restarting` or `host-start`). Return uses the per-profile attempt preferences, survives restart,
and is forwarded only when the app and host both run its target. Unreadable preferences mean no
return fact. `leaving` is not reported yet; a report reply is not proof of a subscriber send.
Old updaters leave these facts absent.
Hello's `machine.role` is optional: absent means an old host or unknown role; an empty string
means explicitly no role. Once role reporting ships, every new host sends it, even when empty.
The label is display/availability metadata, never an authorization grant.
Old readers ignore them; new readers facing an old host retain `phase` and the existing 90-second
restart inference. Every time, including nested times, serializes as UTC with milliseconds and `Z`.
`UpdateLeaving` and `UpdateBack` versions obey the existing 64-byte limit; `back.request` obeys
the UUID rule. Adding these facts grants no authority and changes no signature or install check.

### `UpdateResult`

| Field | Type | |
|---|---|---|
| `outcome` | `updated` `current` `refused` `failed` | `updated`: running the new release now. `current`: there was nothing newer. `refused`: not attempted, and `reason` says why. `failed`: an attempt did not finish, or app and host versions have not converged. An unknown outcome reads as `failed`, never as `updated` |
| `from`, `to` | string? | The releases |
| `reason` | string? | |
| `request` | string? | The press it answers; absent for one the person started at the machine (Restart to update), or an automatic one before #516 |
| `code` | string? | For an Update now, as in `UpdateCommandResult`; also the host's `version-skew` when app and host versions differ |
| `at` | time | |
| `step` | string? | Optional last step reached (`downloading`, `installing`, `restarting`, `host-start`, `host-version`), using the existing short-code syntax. Clients word known steps themselves; an unknown step must not imply success |

An install restarts the app and host, so its outcome is reported by the new version: the app
keeps the press it is carrying out in its preferences when it hands over to the updater, and its
first start on the new release reports `updated` (or `failed`, "the update did not take") with
that `request`. A device following the machine sees its channel close as the host stops, and
the outcome when it reconnects. Restart to update at the machine (its banner or Settings) answers
an Install a device pressed and the app had not yet carried out, and one that fails there is
reported `failed` too, its download failing included. An Install or Update now the app accepted and had not
finished when it stopped for anything else (quit, sign-out, the machine restarting) is carried out by its next
start (D2), however old (an Update now past its 15 minutes leaves only a quiet machine, #6507), unless its
update was handed over or applied. A Check, or an install press an older app saved by its request alone, still
ends `refused`, "the app on this machine restarted before carrying it out; press it again".

When an installed app reports `updated` or `current` but its reported `current` differs
from the host's own known version, the host forwards `last` as `failed`, with
`code: version-skew`, `step: host-version` and both versions in `reason`. The original
request, releases and outcome time stay correlated; the installed/downloaded release
facts remain available for recovery. Existing failures and refusals are not replaced.
A later matching-version report is forwarded normally. An unknown app/host version,
including the unavailable-version sentinel `0.0.0`, or an app that is not installed,
does not establish skew. Release identity ignores surrounding whitespace, an optional
`v` prefix and build metadata; identities are compared case-insensitively.
This detects false success; it does not itself restart either process, apply a package
or prove self-repair.

### `UpdateStatusLine` (#8408)

One sentence for an `UpdateState`, the same in the app, on the phone, in the fleet list and in the log:
`{ "kind": "current" | "downloading" | "preparing" | "ready" | "updated" | "couldNotSwitch", "text": "…" }`.
`UpdateStatus.From(state, now, zone)` in AgentBridge.Protocol is the only place it is worded. It is null for a
copy no updater can update, and otherwise always names the release running:

- `Up to date (0.1.5).` · `Running 0.1.5; 0.1.6 is available.`
- `Downloading 0.1.6 (40%). Still on 0.1.5.` · `Preparing 0.1.6. Still on 0.1.5.`
- `Ready: switching to 0.1.6 now. Still on 0.1.5.` (leaving, until its `backBy` passes or a later `last` answers it) ·
  `… at 18:30.` (`updateNowAt`) · `… once <waiting>.`
- `Updated to 0.1.6, host was away 2.1 s.` (`back.at − leaving.at`, when both are known)
- `Could not switch to 0.1.6: <reason>. Still on 0.1.5, which works. <next>`. Next is "Try again after HH:MM"
  (`updateNowAt`), "It tries again at the next update check" (automatic), or "Update again to retry". A newer release found since does not hide it,
  and neither does a downloading, installing or waiting `phase`. Only a later press hides it: a `request` other than the
  failed `last.request` (a Restart to update at the machine shows its own until it ends).
- `The update could not switch: <reason>. Still on 0.1.5, which works. <next>` when a failed `last` names no
  target or names the release still running (an install that did not take); it is never "Up to date".
- `The update has not finished: the app is on 0.1.6 but the host is on 0.1.5. <next>` for `code: version-skew`.

The reason names the thing that stopped the switch: the process holding a file, the bridge profile and pid, the
installer's error, the host that didn't answer. A reason no rule knows is quoted as "the updater said: <its first
line>". "Unexpected error" is never a reason. An unknown `kind` reads as `current`, and its text is shown as is.
The host words it in `UpdateState.status` on every `update.get`, `update.subscribe` and `update.state`, in its
own time zone, and logs `[update-status] <text>` once each time the text changes. An app's report never sets it.
The Windows app's bar quotes an unknown reason the same way. The PWA, the fleet list and Home Assistant show it in
slice 3 of #8408; a client facing an older host, which sends no `status`, keeps its own words.

### `UpdateCommandResult`

| Field | Type | |
|---|---|---|
| `outcome` | `accepted` `refused` `confirm` | `confirm` (#1159): an Update now that would go over more than the person accepted; nothing was asked, and `state.busy` says what is busy now. An unknown outcome reads as `refused`. `accepted`: the machine's app has been asked, and how it goes is in the state (`request`, then `last` with this request), or a Check past its guard was answered from the app's last reported state without asking it again. A Check that finds a newer release ends instead with `request` gone and `available` and `checkedAt` set (`last` stays how the last update, or a check finding nothing, ended). `refused`: nothing was asked |
| `reason` | string? | Why it was refused |
| `state` | `UpdateState`? | The state as the press found it |
| `code` | string? | Why a press was refused or needs confirming: `rate-limited` also accompanies an ordinary Install past its guard; other codes are for a press with `now`: `manage.*`'s reason codes (`ManageReason`) and Update now's own (`release-changed`, `other-profile`, `old-app`, `restart-cap`, `sign-in`, `usage-check`, `policy-unreadable`). `policy-unreadable` refuses stale or unreadable halt protection for a batch, or a single press without `unchecked`; the PWA and the Windows app then bring the confirmation back once with "Bad-release protection could not be checked on this machine." and sign `unchecked` only on Update now there (#3307). `halted` refuses a known-halted release, `unchecked` or not. Clients word it themselves ([What the person sees](#what-the-person-sees)); `reason` stays for the log and older clients. An unknown code reads as a refusal |
| `retryAt` | time? | Optional UTC retry instant with `code: rate-limited`; render in the viewer's time. Older hosts omit it, so clients retain their generic retry wording. It grants no retry or cap exemption |

The host refuses a device that is not connected to the relay now, one that is not a person's,
and a press with no app to carry it out. The app's refusals (another profile running, the host
gone, a build folder) come back as `last` with `outcome: "refused"`, since the host has already
answered `accepted` by then. An ordinary Check or Install the app has not taken within ten minutes lapses at the
host, and an app that comes to it later (from a status it was slow to read) refuses it, with
`last` saying so, rather than carrying it out late. A signed Update now accepted by the host
does not lapse in this dispatch path (#6507); its durable identity is retried without a new press.

An accepted Install stays pending through `TPM not ready (0x80090030)`, optionally followed by
the startup `; PATH ` diagnostic, and its trusted retry only.
Deferral is request-scoped; recovery or any other refusal ends it. All normal checks still gate
installation, with rechecks while sessions are busy. Update now keeps its host departure checks; after an app
restart, the accepted press is carried out again from its record (D2), departing at most once.

## Update now (#1159)

**Where it stands.** Slice 1, the host and the protocol, is built: the press, its signed-command
gate (shared with `manage.*`), the durable record of presses (`update-now.json`), `busy`,
`canUpdateNow` and `updateNowWhy`, the confirm outcome, the restart allowance, the `Update`
purpose's conditions and the host's half of the departure (`UpdateService.DepartAsync`). Slice 2,
the app's half, is built: `AutoUpdater` takes a `now` ask, says it carries one
(`carriesUpdateNow`), reports `requestNow`, `waitingCode` and `last.code`, and leaves through
`host.update.depart`, the app-only pipe op that calls the departure. That op is the step #870's
lane owns: until #870 lands it, it is wired minimally here (`HostControl`, `UpdateService.DepartForAppAsync`)
to the contract below (step 3), for SRE to review with #870 (settled decision 1). Slice 3, the PWA's
client, is built: Update now beside Install or the reason in its place, the confirmation, the signed
press with `accept`, the confirm outcome, "Restarting to update…" for 90 s on the Machines page, and
results worded from `code` (`pwa/js/update.js`, `pwa/js/ui/update-now-sheet.js`). Not yet: the Windows
app's client (slice 4). Everything below is the design all slices follow.

**The bound on the press's size.** A signed command's `body` is at most 2048 base64url
characters for every action ([v1-transfer.md](v1-transfer.md#the-signed-command)) but
`update.install.now`, whose bound is **4096**, checked before the MAC as every bound is. This is
deliberate and per action: the press's signed `accept` lists up to 32 busy sessions by id and
state, and 32 UUIDs with the envelope and every count at its largest come to 3,459 characters
(`signed-command.json`'s `an-update-now-at-its-longest`), where 2048 holds only 17. No other
action reads a body past 2048, so the same body signed for another action is refused malformed.

**Why.** The owner, 2026-11-07 10:33 PT: *"I need a way to force updates to happen from my
phone. When machines are really active they can't find a gap in turns to update, and I want to
be able to accept the temporary downtime of an update."* An Install from a device then waited until no
session had been busy for two minutes; on a machine agents keep busy (the coordinator VMs) that
never comes, and the machine stays behind (#819). The owner's decisions on #1159: ask for
confirmation **only** when a session there is mid-turn or has a question waiting (a quiet
machine updates on one press, as Install does today); it is next in priority; and it stays one
update path with #819 (fleet convergence) and #801 (remote host management).

**What it is.** Install, without the app's wait for a quiet machine. It skips:

* the two-minute idle wait a device's Install then waited for, however long (removed Dec 9, #6496);
* the "Restart to update now?" dialog at the machine: nobody is there, and the phone's
  confirmation stands in for it.

**Owner correction, 2026-11-30:** "update anyway should always push it through".
Show what will be interrupted before the press; once confirmed, turns, questions, approvals
and unknown discovery never hold the update, even if the snapshot changes. The owner's rationale:
"questions and approvals rehydrate when the app comes back, and updates are fairly fast
(although they should be faster)". This supersedes settled decision 3's busy-state holds for
confirmed presses. A quiet machine still needs no confirmation.

It skips nothing else. In particular it never skips **#805's quiet lease**
([host-lifecycle.md](../host-lifecycle.md)): the host still leaves only through
`TryAcquireQuiet`, `AnnouncePlanned` and `CommitDeparture`, so it never stops while an answer,
a reply or a stop is being typed or delivered, and no answer is ever typed twice. That lease
looks at deliveries and typing only; it never looks at running turns or waiting questions, and
neither Update now nor #819 adds an idle test or a second fence to it. Running turns and
waiting questions are what the person is **told** before confirming; the confirmation covers
all later session churn ([Going](#going-the-lease-and-the-departure)). They are
never a lease condition. There is no force flag. `ForcedRecovery` and `WatchdogRecovery` are #805's slice 2 (a
durable input journal and a recovered queue), are refused `JournalUncertain` today, and are
never a person's skip; the `departure-stuck` watchdog restarts a host only after a graceful
commit, which needed no accepted work in flight. Update now takes the lease as
`SelfInitiatedGraceful`, purpose `Update`. **No update takes the lease today:** the app's
Install, Restart to update and Install between turns stop the host over the pipe
(`host.stop`), and nothing uses `DeparturePurpose.Update` yet; Update now is its first consumer
([settled decision 1](#settled-decisions)).

**Supersedes Q-O7 for updates only.** #801's restart rule is that a restart "is refused at once
when the lease cannot be had, never forced, never carried out later" (owner, Q-O7; ManageService,
[v1-sessions.md](v1-sessions.md#managing-a-machine)). The owner's 2026-11-07 decision above
supersedes the "never carried out later" part for an update a person asks to go **now**: the
download comes first and may take minutes, the lease is tried for a bounded minute
([Going](#going-the-lease-and-the-departure)), but only within the press's life of **15
minutes from `issuedAt`**, after which the press is dropped (security review). A confirmed
press never waits for a quiet session snapshot. "Never forced"
still holds: no lease, no departure. `manage.restart` keeps Q-O7 exactly.

### The press

`update.install` with `now`: a [signed command](v1-transfer.md) the pressing device made for this
machine, as `manage.*` takes ([v1-sessions.md](v1-sessions.md#managing-a-machine)), and nothing
else, not even `request`:

```json
{ "now": { "body": "<base64url>", "by": "<base64url>", "mac": "<base64url>" } }
```

**What the signature binds** (Connection, settled decision 6): its body's `action` is
`update.install.now` and its `args` carry `"now": true`, both required; its `request` is the
press's UUID (the one the host dedupes on, and `last` answers with); its `args.release` is the
target version; its `target.machine` is this machine. So a plain Install, which is unsigned,
can't be replayed as a forced one, nor an Update now for one release or machine as another. The
command lives at most **2 minutes** from `issuedAt`, as a manage command does; what the person
confirmed covers the machine for **15 minutes** from that `issuedAt`, and the accepted press
waits on after that for a quiet machine (#6507, [After the press](#the-confirmation)).

Optional booleans in those signed `args` carry the halt-policy decision the host enforces (#2234):
a stale or unreadable policy refuses `batch`, and a single press without `unchecked`.

Absent flags are omitted, so old bodies and signatures remain unchanged. Present values must
be booleans, not null, strings or numbers; duplicate flags are refused. Both flags are inside
the exact signed body bytes, so adding, removing or changing either invalidates its MAC.
Older hosts may refuse these new args; parsing support is not evidence that policy enforcement
exists. So the PWA and the Windows app send `unchecked` only after that machine has refused the same press
`policy-unreadable`, which only an enforcing host answers, and send no `batch` yet (#3307).
Only a verified person's press can carry `unchecked` (the signed-command gate), so no other
caller gets Update now past a stale or unreadable policy. One that goes ahead on it is audited in
`host.log` twice: when accepted ("Bad-release protection could not be checked on this machine
(*stale* or *unreadable*); *device* pressed Update now through the warning"), and on the restart
line below, which ends ", bad-release protection *stale* or *unreadable*: the person pressed
through the warning".

**Replay, durably** (security review, Medium 3). The host records each `request` it verifies in
its profile folder (`update-now.json`, as `manage.json` keeps `manage.*`'s), written
through **before** the ask is handed to the app, and keeps it 15 minutes from `issuedAt` plus
`Skew`, and an accepted press until it departs or a newer accepted press replaces it (#6507);
the record survives the host's own restart. A command whose
`request` is recorded is the same press: it gets that press's answer and is never acted on
again, whether the first was handed to the app, was still being verified (refused `busy`, or
`changed` once the host that was verifying it has restarted), or was taken by a host
that has restarted since. Acceptance, including the signed command, must be flushed before
returning `accepted` or handing the ask to the app; a failed write refuses `unavailable` and
hands nothing over. An accepted signed press also keeps whether its app acknowledged
taking the dispatch. Until then, host restart restores the same request, re-verifying the signed
command and arguments before handing it to a capable app. A disconnected or older app hides the
dispatch without deleting it; a capable app reporting again wakes dispatch. Neither the ten-minute
transport bound nor the fifteen-minute confirmation bound deletes accepted intent. Once the app
acknowledges it, that acknowledgment is written through before the host removes the dispatch.
A failed acknowledgment write leaves it queued and returns an explicit error. Becoming read-only
cancels a pending dispatch durably. (Superseded Dec 14: there is no restart-cap fallback, as no
update spends a restart slot.) An accepted press keeps its signed command there, so its departure
(step 3 of [Going](#going-the-lease-and-the-departure)) verifies the signature again, on this host
or one that restarted meanwhile, and leaves only once. Each attempt to depart spends the press in
the record first, written through and flushed before the lease is asked for; only a press sent
back to `waiting` is given back. So neither a write that fails after the departure nor a host
that stops between spending it and committing (the update is then offered again, for a new press)
lets the same press depart twice; a press whose spending can't be written departs with nothing,
refused `unavailable`, and one whose giving back can't be written stays spent and ends `refused`.
No restart slot is spent (superseded Dec 14: updates are taken as often as they are offered). A record that can't be read fails closed: presses signed before it was
found unreadable are refused `changed`; one that can't be written, or that already holds 256
presses inside their life, refuses the press. The app's own record of the last 32 presses stays as a second line,
not the authority. Its `args`, signed with the rest:

| Arg | | |
|---|---|---|
| `now` | `true` | Required. Anything else is refused `bad-args` |
| `release` | string | The release the person was shown (`available`). Anything else at the press, or at the departure, is refused `release-changed` |
| `accept` | `UpdateBusy`? | What the person confirmed it may go over: the counts, `unknown` if it was shown, `sessions`, the ids and states the confirmation listed, and past 32 `moreApprovals` and `moreOther`, how many approvals and other busy sessions it left out. Each count is at most 1,000,000 (`UpdateProtocol.BusyMost`, far past any machine's sessions, so no sum of them overflows); more is `bad-args`. Absent: the one-press case, valid only while the machine is quiet |
| `batch` | bool? | Optional. This press belongs to Update all; unreadable/stale policy refuses it |
| `unchecked` | bool? | Optional. The person confirmed the single-machine warning about unreadable protection; never overrides `batch` or a known halt |

Anything else in `args`, or a `contentSha256`, is refused `bad-args`.

The result is `UpdateCommandResult`, with one more outcome, `confirm`, and, for a press with
`now`, a `code` beside `reason`, so a client words the outcome itself from a fixed list
([What the person sees](#what-the-person-sees)) and never shows the host's text (#826). The
host's `reason` is plain English, never an exception's text, for the log and older clients. How
it ends is in `last`, as for Install, with the same `code`.

### What still refuses, and why

Every rule Install has today stays, and the signed-command rules of `manage.*` are added, since
Update now interrupts what Install would wait for.

| Refused | `code` | Why it stays |
|---|---|---|
| A read-only machine (`delivery.readOnly`, or agent-ha-bridge running, G5) | `read-only` | It serves no `update.*` at all, and the `Update` purpose's eligibility is read again just before the commit, so a machine that turns read-only after the press never leaves for it |
| `permissions.remoteManage` off ([host-config.md](../host-config.md)) | `disabled` | The one switch that takes remote management back. `canUpdateNow` is false and Install still works |
| Not through the relay, not a person's device (`pwa` or `app` in presence until #55), not connected now, or this machine's own app | `not-person`, `not-peer`, `not-connected`, `local-device` | As `update.*` and `manage.*`: the pipe is where agents, the MCP server and the Home Assistant connector are, and an agent here could use the app's key as the same user |
| A signature that doesn't verify, is older than 2 minutes or from the future, or names another machine or action | `bad-signature`, `expired`, `future` | #801's bound on a disruptive press: whoever pressed did so in the last two minutes, on that device |
| Another profile's app or host running from the same installation, other than a same-account profile's host proved over its pipe (or that profile's app, once it agrees to quit, #7004) | `other-profile` (the app's, in `last`) | Velopack stops every process in the package, busy or not, and restarts only the profile that installed. The app refuses at once, before anything is downloaded, and again just before the host stops |
| The app not running, a build folder rather than an installed copy, or an app too old for Update now | `unavailable`, `old-app` | Nothing would carry it out. An old app is told apart, since Install still works there |
| An unverified installation owner's Codex usage check still running after 11 minutes (#238) | `usage-check` (the app's `last`) | #6482 skips this hold only for verified installation ownership. Unverified owners still require the live hold, including for manual Restart to update; older hosts' shutdown-drain limitation is documented in [app-windows.md](../app-windows.md) |
| An agent sign-in (#800) running now, not merely the entrypoint switched on (#1454) | `sign-in` | A restart cancels a running sign-in, as for `manage.restart` (Connection, Q-C8) |
| More than 3 presses of Update now from one device in 10 minutes; 8 presses waiting already; another Update now downloading or leaving on the machine | `rate-limited`, `busy` | As today. Update now is its own kind for the per-device limit, so Install stays usable. An Update now **waiting for a quiet moment**, or in its usage-check hold, is not "under way": a new press replaces it, keeping its download (decision 3) |
| (Removed, owner, Dec 14 15:09: updates are taken as often as they are offered.) Update now no longer has an allowance of its own (formerly 1 in 6 hours) and spends no slot of the shared `manage.restart` cap | `restart-cap` is no longer sent by this host | Older hosts may still send `restart-cap` and `updateNowAt`; clients keep their words for it |
| The same press sent again | (none) | The same-press rule: one request is one press. The host's durable record of verified `request`s, kept 15 minutes from `issuedAt` plus `Skew` (an accepted press until it departs or is replaced) across its own restart ([The press](#the-press)), decides it; the app's record of its last 32 is a second line |
| The release offered is no longer `args.release` | `release-changed` | The person confirmed one version |
| Busy without a person's confirmation (`accept` absent) | (outcome `confirm`) | [The confirmation](#the-confirmation) |

### What the phone sees before the press

The host adds `busy` to the `UpdateState` it serves, from **its own session snapshot**, never
from the app's report:

`UpdateBusy`: `{ "working": int, "waiting": int, "unknown"?: true, "sessions"?: [{ "id", "state": "working" | "question" | "approval" }], "moreApprovals"?: int, "moreOther"?: int }`

* `working`: sessions whose `status` is `working`, or `idle` with `activity.background`
  (delegating): a turn or work in flight, as `session.stop` counts it.
* `waiting`: sessions with a `question`, or whose `status` is `waiting`. A session that is both
  counts as `waiting`. In `sessions` its state is `approval` when its question's `kind` is
  `approval`, else `question`, so a waiting approval is named as one (Product, below).
* `unknown`: the snapshot isn't whole yet, or the host is unsure of a session, so it can't be
  told whether one is busy (`AutoUpdater`'s `Sessions.Complete` and `Unsure`).
* `sessions`: the busy sessions themselves, at most 32, by id and state only, so a client can
  list each by the name it already shows for it (Creative's rule, below). **Approvals are always
  listed first**, then questions, then turns. With more than 32 busy, two numbers say what it
  left out, kept apart so an approval is never counted as anything else: **`moreApprovals`**,
  left-out sessions with an approval waiting, and **`moreOther`**, the other left-out busy
  sessions (questions and turns). In `accept`, a client sends back the counts, `unknown` if it
  was shown, the `sessions` it listed, `moreApprovals` and `moreOther`, so the
  person sees what will be interrupted. The snapshot describes the warning, not limits on
  what Update anyway may go over.

**Covered by the confirmation**, checked at the press before durable acceptance:
a person's **Update anyway** (`accept` present) covers every running turn, waiting question,
approval and unknown snapshot, including new sessions, changed states and increased counts.
None of these holds a confirmed update. Restarting the bridge does not end the agents, and
questions and approvals rehydrate when the app returns (owner, 2026-11-30). An
`accept` whose numbers don't match its list is refused `bad-args`: either left-out number above
0 with fewer than 32 `sessions`; `moreApprovals` above 0 unless all 32 listed are approvals
(approvals come first); or the listed sessions plus `moreApprovals` plus `moreOther` not equal
to `working` plus `waiting`. So a client can't skip the list on a machine with 32 or fewer
busy, where both are absent and every busy session must be listed in the warning.
These are payload-shape checks, not a comparison with later busyness. A press with no
`accept` is covered only while the machine is quiet and its sessions are known at admission;
otherwise it gets `confirm`. Within its consent window, new activity does not revoke acceptance (#6513).

Ids and states only: never a session's title, prompt text, question text or answer. The devices
that may read `update.*` already see those sessions, with their names, through `sessions.*`, so
this discloses nothing new; it is there so every client lists the same sessions, and so the
press can carry what was shown. The host recomputes it when a session changes and sends
`update.state` at most once every 2 s for it.

**Does the host know a turn is running?** Yes, as far as its snapshot does: each session's
`status`, `question` and `activity.background` come from the agents' hooks and transcripts, and
are what the app's own wait reads today (`AutoUpdater.Busy`: a question, or `working` or
`waiting`) and what `session.stop`'s two-press rule reads. It is the bridge's view, not the
agent's: a session the host doesn't see (started where its hooks aren't set up, or another
user's) isn't counted, and a status can lag a turn by a moment. That is why the host still
enforces the confirmation itself, and why nothing but the confirmation depends on it.

### The confirmation

The owner's rule: a confirmation only when a session there is mid-turn or has a question
waiting. A quiet machine updates on one press.

* **The client asks.** It reads `busy` from the state it already follows. With `working` and
  `waiting` both 0 and not `unknown`, the press goes at once, with no `accept`. Otherwise,
  `unknown` included (Product: "if it cannot tell, treat the machine as busy"), it shows the
  confirmation (below), and the press carries `accept`: what the person saw.
* **The host enforces consent.** At the press, from its snapshot then, as an early answer: the
  press is taken only if what is busy is [covered by the confirmation](#what-the-phone-sees-before-the-press).
  Otherwise the outcome is `confirm`, nothing is asked of the app, and `state.busy` says what is busy now;
  the client shows the confirmation again with the sessions busy now. This check is made
  before durable acceptance; departure checks for quiet only past the consent window. It is the host's, as
  `session.stop`'s is, so an old or careless client can't skip the person; it is a seatbelt,
  not the security boundary, which is the signature and the caps.
* **After durable acceptance, session state does not hold the update within its 15-minute consent window** (#6513). This
  includes a quiet-machine press accepted without `accept`: a new turn after acceptance,
  or while departure conditions are read within that window, must not send it back to waiting for quiet.
  Sessions remain running through the existing host handover; neither their identity nor
  their current state is changed by departure. Signature, release, policy, lifetime,
  delivery/typing and eligibility checks still apply (no restart cap since Dec 14). Older hosts may still
  return the session-activity `waiting` outcome within that window; the app retains its compatibility handling.
* **What the person confirmed covers the machine for 15 minutes from `issuedAt`** (security
  review, Medium 1). An accepted press is not dropped then (#6507: four presses had ended
  `expired` while they waited): from then on it goes over nothing busy, as a press made with
  nothing to confirm, so it leaves only at a quiet moment (no turn running, no question waiting,
  sessions known), never over work it was not shown. It is carried by the host's record across
  the host's restart and still ends on `permissions.remoteManage` off, read-only, the sign-in
  entrypoint, a halted or unreadable release policy, a release change, a newer press replacing it; an app restart carries it on (D2); nobody has to press again.

`UpdateState` gains, for this, **`waitingCode`** (#1159, built in slice 2): with phase `waiting`, why,
as a code a client words itself: `turn-running`, `question-waiting`, `unknown` or `usage-check`. The host's
`waiting` text stays for the log and older clients, and is never shown by a client that knows
the code.

### What the person sees

Creative's rules (#1159, comment 6711605555); the words are the clients', from codes, never the
host's own text (#826). "Bridge", never "host".

* **The button.** **Update now**, beside Install, the same small secondary button, only when an
  update is ready (`available`) and this device can carry it out: a person's device, on a
  machine that isn't read-only, with `canUpdateNow`. When an update is ready but `canUpdateNow`
  is false, the row says why in secondary text instead of the button, as #1142's rows do, from
  `updateNowWhy`: `disabled` "Update now is off on this machine"; `read-only` "View only" (the
  row's own word); `old-app` "Update now needs a newer app there. Install still works.";
  `unavailable` "The app there can't install updates now"; `sign-in` "An agent sign-in is under
  way there"; `busy` "Another update or restart is under way there". At `restart-cap` (older hosts only, since Dec 14) the
  button stays (owner, Dec 11: the cap is never a hidden button): the machine takes the press as
  an ordinary Install, at once and without a busy confirmation, and counts toward Update all
  machines. A read-only machine already says "View only", and offers neither. Install keeps
  its words and its wait.
* **Update all machines** (#6365). Where two or more listed machines could take Update now, the
  machine list has one primary **Update all machines** instead of each row's Update now: it
  presses Update now on each of them in turn, as the person's own press (so past the update
  window), with a busy machine's confirmation in its turn; Cancel there skips that machine.
  Checks cannot interrupt the selected machines' turns: Check all is unavailable during the
  run, and an earlier check finishes before its machine's turn, which waits 30 seconds at most and
  then goes (a machine still checking cannot take it: not sent); a changed release is refused.
  A lost acknowledgement stays "no answer", its row's note too, until a terminal result names
  that press's request; one replaced by a newer Update now, once seen, is not updated. Each row
  keeps how its update there ended, past a later check's result; a machine waiting for its turn
  says "Waiting its turn in Update all machines"; and one politely announced line under the
  button counts: "Update all machines: *N* updated, *N* under way, *N* not updated, *N* not
  sent, *N* no answer, *N* waiting to go" (counts of 0 left out). A row whose update waits reads
  "Update ready · *release* · *why*", the why being `waiting` as a sentence.
* **One press on a quiet machine** (owner): nothing working, no question or approval waiting,
  and its sessions known. No dialog.
* **Otherwise one confirmation**, the same dialog as the confirm before a more expensive model
  (#1142), and also whenever the bridge can't tell (Product: err toward warning). Title
  "Update *machine* now?" Body: each busy session from `busy.sessions`, by the name the client
  shows for it, with its state in words, "Mid-turn", "Question waiting" or "Approval waiting"; a
  session the client has no name for yet reads "A session"; with sessions left out, one line
  after the list: "and *N* more" (`moreApprovals` plus `moreOther`), or "and *N* more, *M* of
  them with an approval waiting" when `moreApprovals` is above 0. If `unknown`: "Some sessions there
  haven't reported yet." (Creative.) Then one line: "They pause while the bridge restarts,
  usually under a minute." (The time is one the bridge backs up: planned update restarts came
  back in 20 to 25 s in #498's logs, and #815 announces 90 s as the most it expects.) Until #954
  lands, and only when a question or approval is waiting or the bridge can't tell, one more
  line: "A question or approval waiting may have to be answered at the machine afterwards."
  Buttons **Update now** and **Cancel**, focus on Cancel. If the machine answers `confirm`, the
  dialog comes back with the sessions it names now.
* **Bad-release protection stale or unreadable** (#3307). A single press refused
  `policy-unreadable` brings the confirmation back once, quiet machine or not, with one more
  line: "Bad-release protection could not be checked on this machine." Cancel sends nothing and
  leaves no note; Update now there sends the press again signed `unchecked`. A second
  `policy-unreadable`, or `halted`, is not asked again: it reads "Not updated: *reason*" (below).
  The app's own updater renews the same machine copy at each check, through the same reader and
  hourly budget. While that protection is unknown, unreadable or stale, an install nobody asked
  for holds with the bad-release-protection waiting line. Restart to update, a device-asked
  Install and Update now still install.
* **Forgetting the machine, or clearing the account, withdraws a press** (#3324): an open
  confirmation closes as Cancel, a press still waiting for its channel is never signed, and a
  late answer changes nothing: no confirmation, note, state or further press.
* **Waiting for a quiet moment** (decision 3), on the update line, from `waitingCode`:
  `turn-running` "Update ready · waiting for the current turn to finish"; `question-waiting`
  "Update ready · waiting for a question to be answered" (the line #719 already uses);
  `unknown` "Update ready · waiting until the bridge can tell the sessions are quiet";
  `usage-check` "Update ready · waiting for a Codex usage check to finish". **Update
  now** stays offered beside it, and brings up the confirmation.
* **While it goes:** "Downloading *v* · 40%", then **"Restarting to update…"**, the Windows app's
  words for its own restart ([app-windows.md](../app-windows.md#updates-velopack-one-version-for-app-and-host)),
  kept through the restart ([Announced as planned](#announced-as-planned-498)). Never
  "Updating…", which means the screen refreshing after a machine comes back (#950).
  **Screen readers** (Creative): the download line is a polite live region, announced when the
  download starts and when it finishes, never at each percent; "Restarting to update…" is
  announced once.
* **Afterwards, on the machine row, in words:** "Updated to *v*", or "Not updated: *reason*",
  the reason fixed by its `code` (in the press's result, or in `last`):

  | `code` | Reason |
  |---|---|
  | `not-quiet` | a message was being delivered there the whole time |
  | `changed` | something changed on the machine; try again |
  | `release-changed` | a newer update arrived; try again |
  | `rate-limited` | too many presses just now; try again in a few minutes |
  | `restart-cap` | (older hosts only) Update now has used its restarts for the last 6 hours; try after *time* |
  | `busy` | another update or restart is under way there |
  | `sign-in` | an agent sign-in is under way there |
  | `announce-failed` | the bridge couldn't tell your devices it was restarting |
  | `other-profile` | another bridge profile is running there |
  | `usage-check` | a Codex usage check was running there; try again in a few minutes |
  | `disabled`, `read-only` | Update now is off on this machine |
  | `expired` | the request expired before it could go; press Update now again |
  | `future`, `bad-signature` | the request didn't verify; try again |
  | `bad-args` | the request wasn't one this machine understands; try again |
  | `not-person`, `not-peer`, `not-connected`, `local-device` | this device can't update that machine |
  | `needs-roster` | this needs your approved devices first |
  | `policy-unreadable` | bad-release protection couldn't be checked there (after the warning) |
  | `halted` | this release has been halted |
  | `unavailable`, `old-app` | the app there can't install it now |
  | `failed` (outcome) | the update didn't take |
  | anything else | the machine refused it |

* **A question or approval waiting during the restart** stays on its card, still answerable once
  the bridge is back (#954): the restart doesn't take the card away. Until #954 lands the host
  can't promise that for an approval it carried through the agent's hook, so the confirmation
  names every waiting question and approval and warns (settled decision 8).

### Going: the lease and the departure

One update path. Update now adds the press, its authorization, the confirmation and skipping the
app's wait; it adds no lease, fence, idle test, downloader or installer of its own.

1. The host verifies the press (above) and hands it to the app as an ask, as Install's
   (`HostStatus.UpdateAsks`), marked `now` with its `release` and `accept`.
2. The app takes it, refuses at once what it refuses today (another profile, a build folder),
   then downloads and checks the package **outside the lease** (`DownloadMark`, and #984's
   per-profile copy). Once the download is checked this signed path holds the usage probes
   (#238) unless installation ownership is verified (#6482), as for local Restart to update.
   An unverified-owner press is in phase `waiting` with `waitingCode` `usage-check`, a hold of
   its own before any quiet check, not "the next quiet moment". It waits up to 11 minutes for a
   Codex usage check to end (settled Q5); waiting touches no lease (and no update spends a restart
   slot, since Dec 14). When the check ends, departure continues without
   rechecking session activity within the consent window. If the 11 minutes run out
   first, the press ends `refused` with code `usage-check`. A new
   press during the hold replaces this one like one waiting for a quiet moment (it keeps the
   download and the hold, whose 11 minutes don't start again). It does not wait
   for a quiet machine within the consent window after durable acceptance ([After the press](#the-confirmation)). The app never drops
   a press for its age; the host reads its 15 minutes (step 3, #6507).
3. The app asks the host to leave: one app-only pipe op (`host.update.depart`,
   `{ "request" }`), the step #870 owns, which #819's installs move to later ([settled decision 1](#settled-decisions)). The
   host takes #805's lease, purpose `Update`, waiting up to 10 s. If an answer, a reply or a stop
   is being typed or delivered, it doesn't get it; it tries again, up to 6 times (about a
   minute), then refuses `not-quiet`, having interrupted nothing. **With the lease held, it
   does not revoke acceptance for later session activity within the consent window.** Before
   announcing and again just before committing, once 15 minutes from `issuedAt` have passed,
   it requires a quiet machine as a press with nothing confirmed; a failure aborts the lease (cancelling any
   announcement) and sends the press back to `waiting` with its download. This is the update consumer's own
   check, outside the lease's conditions: the lease still adds no idle test. It then announces the
   planned departure (`reason: update`, expected back in 90 s), reads the `Update` purpose's
   eligibility again (read-only, `permissions.remoteManage`, the sign-in entrypoint, another
   profile's host), and commits, under the same lock `ManageService` keeps its committed restarts
   in, spending none of them (superseded Dec 14: no update is capped). Any step failing ends it
   there, with `announce-failed`, `changed` (a lease that ran out) or the eligibility's reason, and
   the host serves on.

   **Bad-release protection at departure (#6516).** The host reads the halt policy again before
   the lease and before the commit; a known halt refuses `halted` at once, and nothing departs
   on stale or unreadable protection without `unchecked` (never for a batch). When the first read finds
   a renewal that failed for now (a timeout, say) with its retry due within 2 minutes, inside the
   app's 3 minutes for `host.update.depart`, the departure waits for the retry, up to three times,
   and goes on once the policy is fresh, so the accepted press needs no second one; past that it
   refuses `policy-unreadable` as before. The renewal is the host's, under its own lifetime: a
   caller that stops waiting (a request or window gone) neither cancels it nor spends the
   accepted press, and a renewal cut off by its caller keeps the last good policy with a bounded
   retry rather than the hourly reservation. Everything before the commit (policy wait, renewal,
   lease, announcement) is bounded at 150 s, inside the app's 3 minutes: past it the host never
   commits but answers `waiting` (`unknown`), the press kept, and the app goes again at the next
   quiet moment. Any cancellation before the commit, thrown or answered by the lease, keeps the
   press. No code or field is added.

   **Built (slice 1):** the host's half is `UpdateService.DepartAsync(request)`, answering
   committed, waiting past the consent window, or refused (with the code); older hosts may also wait within the window.
   It acts only on a press this host, or one before it, recorded
   as accepted and not yet gone ([Replay, durably](#the-press)), its signature verified again,
   else refuses `changed`; and on a release still offered, else `release-changed`. The `Update`
   purpose's conditions are registered once, where the host composes remote management
   (`ManageComposition`): the remote restart's eligibility (not read-only, `permissions.remoteManage`
   on, no sign-in entrypoint on) and no other profile's host running from the installation
   (`other-profile`). A purpose is registered only once, so #819's and #870's `Update`
   conditions join this registration rather than register beside it; the conditions of a purpose
   apply to every departure of it, so one an Update now must not meet (#819's "app running", say,
   where the app is what leaves) needs that lane's decision ([host-lifecycle.md](../host-lifecycle.md)).

   **Built (slice 2):** `host.update.depart` is wired minimally to `DepartAsync` until #870 lands
   the step (`HostControl`, `UpdateService.DepartForAppAsync`): `{ "request" }` in, `{ "outcome":
   committed | waiting | refused, "code"?, "transition"? }` out (an unknown outcome reads as
   refused), the app alone (`LocalApi`), a request that isn't a UUID an error. The app
   (`AutoUpdater`) asks it once its download is checked and the probe hold is over, and only after
   checking that the release ready is still `args.release` (else `release-changed`) and that
   nothing holds the installation's files (#1092's preflight, else `unavailable`), so a departure
   is never spent on an update that can't finish. Committed, it logs the line naming the device
   and the counts, stops the host (`host.stop`) and installs, as every install does. Waiting, it
   keeps the download and goes again at the next quiet moment. Refused, it ends `refused` with
   the host's code (`expired` only from an older host), the release
   still offered. A host that can't be asked, or doesn't answer within 3 minutes, ends it
   `refused` `unavailable` with nothing installed; one that committed unseen meanwhile is
   restarted by `departure-stuck`. An app restarted before that answer asks again for the same
   request, and the host answers `committed` again, never departing twice, only while that host's
   departure is still in progress (the same process, its fence held); a restarted host answers
   `changed`, as does any other request. The host answers `committed` at once,
   rather than waiting `LeaveAnyway` itself: the app's `host.stop` that follows lets admitted
   typing finish (up to 15 s) before it exits.
4. Committed, the host refuses new deliveries until it exits (`DepartureGuard`), answers the app
   `committed`, and waits up to 3 s (`ManageService.LeaveAnyway`) for its replies to be sent.
   The app stops the host and hands the checked copy to `Update.exe`, as today. If the host has
   not exited 2 minutes after committing, #805's watchdog restarts it (`departure-stuck`), and
   the app reports `failed`, "the update did not take".
5. The new release's first start reports `updated` or `failed` in `last`, with the press's
   `request`, as an Install's.

The owner's other devices get the quiet notice `manage.restart` sends (Q-O3): a `finished` push
of class `done`, silent, kept in the tray, naming the machine, "updated now to *v*" and which
device pressed. The app logs one line naming the device and the counts it went over.

### Announced as planned (#498)

The departure's announcement is #815's `host-planned-state` (`reason: update`, return 90 s),
which [host-gone.md](host-gone.md) row 2 already treats as deliberate: every client shows
"Restarting to update…" (ui.md's machine-away treatment, neutral; never "Updating…", #950),
never "offline" or "host gone", and turns it to Offline only if the bridge isn't back in time,
so an update that hangs is never hidden. A reconnect clears it.

That transport isn't built yet (`UnnegotiatedPlannedStateTransport`), and #805 lets only a
person's `RemoteRestart` and `RemoteStop` leave on a `Legacy` receipt without it; an automatic
update never may. **Until it lands, a signed Update now leaves on a `Legacy` receipt too, as a
remote restart does** (SRE, settled decision 2), and no automatic update ever does. That
replaces only the announcement, never the delivery/typing lease: consent is checked before
durable acceptance and quiet is required past its consent window; departure counts against no restart
cap (superseded Dec 14: settled Q7's caps are gone for updates). The old way carries no reason a
restart could be traced to an update by (`Legacy` sends no planned state), so the host writes
one fixed line to its own log, "restart for update: *from* to *to*, asked from *device*", and the owner's other devices get the quiet notice above; relay and fleet monitoring
already expect a drop from a remote restart, so no false offline alert. **Switch-over:** once
#815's planned announcement is negotiated, Update now announces through it (`reason: update`)
and the `Legacy` path for Update now is deleted in that same PR. Meanwhile the clients bridge
the gap themselves: a machine whose last `update.state` was `installing` with `requestNow` is
shown "Restarting to update…" for 90 s after its channel closes, then Offline as usual.
The Windows Machines row also uses these words while that Installing state is connected,
then returns to Offline or Connecting after the 90 s grace. A reconnect clears it; forgetting
the machine or signing out drops its tracker. Plain Install does not start this grace.
The Windows client keeps the last 32 Update now requests it signed per machine before
sending, not only after an accepted reply, so a lost reply and a recreated update row still
leave the later `last.request` outcome worded from its code, never the machine's reason text.
These records last only while that account's machine is retained, not across the client's
own restart. The Windows button, dialog and send loop remain a separate slice.

### Questions and answers across the restart

* **An answer, reply or stop mid-delivery.** The lease isn't granted while one is being typed or
  delivered, and once committed nothing new is admitted, so the host never stops in the middle of
  one. The attempt ledger (`answer-attempts.json`, written before any key) holds across the
  restart, so a prompt typed into before it is never typed into after it: no answer is typed
  twice (#1100). Since #1108 the ledger also keeps each request UUID's outcome for 15 minutes
  across the restart, so a phone resending the same request gets its outcome (by UUID alone
  today; slice 0 binds it to its sender), and one whose
  prompt was claimed with no outcome recorded is told `unconfirmed`, never typed again; the
  host's own stop is fenced too (new deliveries refused, up to 15 s for admitted typing and
  its confirmation, 90 s when the stop is an update's, the host staying up on a timeout). What still crosses the restart less well
  is the rest of the **outcome**: the record that gives the same answer under a new request
  from the same sender its first outcome (#1093, #1100), with its owner (sender, session,
  question), and the re-read of an `unconfirmed` answer, are the host's memory only (#1108
  leaves reconciling them open). A phone that was reloaded and retries after the restart is
  told the prompt was already answered (the ledger's refusal), not "delivered". **Settled Q4** (Product): the result is saved with
  the durable record of typed answers, so an identical retry after the restart gets the first
  outcome, as before it; the 3 s wait at the departure is not lengthened. Update now can't ship
  until that record carries the result ([build plan](#build-plan), slice 0).
* **A question or approval waiting.** The agents keep running, and a question still pending when
  the new host starts is notified again ([v1-sessions.md](v1-sessions.md#when-a-host-notifies)).
  An approval the host carries through the agent's hook may not survive (#954). So, until #954
  lands, the confirmation names every question and approval the bridge knows is waiting, warns
  that it may have to be answered at the machine afterwards, and treats a machine it can't read
  as busy (settled decision 8). Update now doesn't wait for #954: the owner accepted the
  downtime, and the person decides with the warning in front of them.
* **The agent's hook never approves anything, with the bridge up, gone or back** (security
  review, Medium 2). Its replies are fixed and the same whether the host is up or not
  ([host-hooks.md](../host-hooks.md#the-hook-agent-bridge-host-hook), invariant 14): `{}` or
  nothing for a permission or approval, which leaves the agent's own prompt waiting at the
  terminal, and Copilot's `ask_user` "allow", which only lets the question be drawn there
  (invariant 3), never a tool call. An approval is only ever given by an answer typed into that
  prompt, through the attempt ledger. So it fails closed: a restart, a host that is gone, or one
  back without the approval leaves the prompt waiting, answerable at the machine and, once the
  host reads it again, remotely; Update now can never approve a pending tool call by itself. The
  build keeps a test that says so for every hook with no heartbeat.

### Security

**Who may send it:** a person's device through the relay, signed by that device within 2
minutes, connected now, not this machine's own app, on a machine that isn't read-only and has
`permissions.remoteManage` on. Never an agent, the MCP server, the Home Assistant connector or
another machine's host, and never on the pipe.

**What a stolen `pwa`-kind token could do.** Until #55's roster, anything holding the account's
sign-in can connect a key calling itself `pwa` and sign with it, so the signature binds a press
to the device that sent it, not to an approved person (as for `manage.*`).

| | Install today | Update now |
|---|---|---|
| Needs | The account's token, claiming `pwa` | The same, plus signing each press with a key it connected (it can make one); `permissions.remoteManage` on |
| What it can make happen | The machine installs the newest release from **its own feed**, at once, over running turns and waiting questions (#6504): what the app offers anyway | The same release, **now**: the bridge restarts over running turns and waiting questions, for about a minute |
| What it can't | Pick the release or the feed, downgrade, type anything, read anything new | The same; and it can't skip the lease, so it can't cut a delivery or have an answer typed twice; it can't approve a tool call (the hook never does); it can't replay a press, even across the host's restart (the host's durable record); and a press more than 15 minutes after it was signed goes over nothing busy |
| How often | 3 presses a device in 10 minutes; no restart cap (it restarts only into a newer release) | 3 a device in 10 minutes; no restart cap since Dec 14 (owner: machines take updates as often as they are offered), and only into a newer release |
| Who sees it | `last` on every device | `last`, the owner's other devices' quiet notice naming the device, and the app's log |

So the new exposure is availability: a bridge restart for each newer release a person presses
Update now for (owner, Dec 14: no cap), each bounded by the press rate and the release cadence;
`manage.restart` keeps its own cap. Each is about a minute, during which replies and questions wait, and an approval the host carried
may have to be answered at the machine (until #954). The agents' own work keeps running. The
remedy is the one #801 has: `permissions.remoteManage` off, and #55's roster.

### Build plan

Each slice is its own PR. Slices 0, 1 and 2 are sensitive (answer delivery, protocol, updater and install path) and
need an independent review and a second model family; 3 and 4 touch how a confirmation renders,
so they need one too. **Trust reviews slice 0** as well: answers can contain secrets, and Trust
owns what the host keeps on disk; slice 0 lands only with all of Trust's conditions met
(below).

0. **Answer results across the restart** (settled Q4; must land before Update now ships). The
   durable record of typed answers, `AttemptLedger` (`answer-attempts.json`, written through
   before any key), keeps which prompts were claimed and, since #1108, each request UUID's
   outcome for 15 minutes, by UUID only, with no sender, session or question; the record that
   answers the same answer under a new request with the first outcome, and checks its owner, is
   `AnswerService`'s, kept in the host's memory while the prompt's claim is (#1093, #1100).
   Slice 0 adds what #1108 left in memory, closing the reconciliation it left open. **Today the
   lookup after a restart is by UUID only:** `AttemptLedger.Outcome` checks no sender, so within
   the 15 minutes anyone replaying a known UUID is given its outcome (an outcome, a stage and a
   reason that can name a question's label or fields, never answer text), including the
   `unconfirmed` reply for a prompt claimed with no outcome recorded. In memory, before a
   restart, a known UUID from another sender is already treated as a request of its own. #1108
   merged with this written down as open ([host-answers.md](../host-answers.md)); this design
   doesn't take it as accepted, and Update now, which adds restarts, can't ship before slice 0
   closes it. Each ledger entry, claim and receipt alike, gains that answer's first result: its
   outcome and stage, and the sender, session and question it was admitted for. **The UUID
   lookup then checks the stored sender, session and question**, for a receipt and for a claim
   with no outcome yet alike. A replay of a known UUID by anyone else gets exactly what an
   unknown UUID with the same answer would: it is a request of its own, which types nothing into
   a claimed prompt and gets the plain refusal (the prompt was already answered once), or
   `stale` if the question is gone. So a UUID can't be probed. Each entry also keeps a hash of the
   answer, which tells an identical retry from a different answer; and, while the
   result is `unconfirmed`, what `AnswerService`'s re-read needs to read the session again (its
   context today, `FirstAnswer.Read`): the agent, the transcript path, the call or tool-use id,
   the read offset; and the answer's words, from which the re-read rebuilds the plan it compares,
   kept apart from the ledger (below). **This departs from #1100's hash-only plan on purpose:** the re-read compares the
   words the session recorded with the words typed, which a hash can't do once the host that
   typed them is gone. The agent's own transcript already holds the same words on the same disk,
   so the only new copy is the host's. **Trust** accepted it on conditions (#1161, comment
   6712503332): "Acceptable, with conditions; none of it may go ahead without all of them." The
   rules for that copy, which `AnswerService`'s memory follows too, so a retry is told the same
   before a restart as after it:
   * **Where it lives: not in the ledger** (Trust condition 1). `answer-attempts.json` (#1108)
     is today readable by the `CodexSandboxUsers` group through its folder's ACL, so the words
     never go into it, and its ACL is left as it is. They go in a separate file,
     `answer-words.json`, in a new subfolder `private\` of the host's profile folder whose ACL is
     protected (nothing inherited) and grants this Windows user and SYSTEM alone, set when the
     folder is created. Before writing any words the host checks that ACL; if anything else can
     read the folder or the file, it keeps no words and refuses the answer as below, before any
     key. The ledger entry keeps only a key to its words.
   * **Text only** (condition 6). The file holds the answer's text as sent (each field's, for a
     form) under that key, and nothing else: not the question, its options, the keys typed or
     the transcript. The re-read context (agent, transcript path, call or tool-use id, read
     offset) stays in the ledger entry, and the plan the re-read compares with is rebuilt from
     the text. It is written atomically to a temporary file in `private\` (so it carries the
     folder's ACL) and renamed over the old one with no backup file; it is never memory-mapped,
     a failed write deletes its temporary file, and no other copy is kept.
   * **Held only while unconfirmed** (condition 3). The words are deleted at the first of: the
     result turning anything but `unconfirmed` (`delivered` included); the claim expiring or
     being cancelled (the session or its question gone, the claim released, or the ledger's own
     `Keep`); and, for an `unconfirmed` entry nobody retries, the end of the claim's life, and
     never later than 24 hours after they were typed (a delete that fails is retried and counted
     as under Startup sweep until it succeeds). Without the words, the entry keeps its
     outcome, stage and hash, so an identical retry is still told nothing was typed again
     (#1100's reply), never typed again.
   * **Startup sweep** (condition 4). A host that starts deletes, before serving, every leftover
     temporary file in `private\`, the words of every entry past an exit above (expired or
     cancelled claims included), and words with no ledger entry. **A failed delete fails
     closed:** that entry is treated as having no words, so a retry gets #1100's reply
     (`unconfirmed`, nothing typed again) and is never re-read from stale words; that is how
     Trust's "refused, not retried" is met, since nothing is typed or read from them.      Trust
          confirmed that reading (#1161, comment 6712803540).      The delete is tried again at every write, at every start, and before
          every cap check (so an answer that finds the cap full first retries the pending deletes,
          then checks again, with no restart needed), and until it succeeds the words stay in `answer-words.json` and **still count against
          the caps below**.
   * **Bounds** (condition 5). At most 32 entries hold words, at most 16 KiB of words each and
     256 KiB in all, counting words whose delete failed. The protocol's own request limit (`Limits.AnswerRequest`, 16 KiB) already
     refuses a longer answer with its own reason; an answer that would pass the entry or total
     cap is refused before any key, as a `refused` answer whose reason says to answer at the
     machine (the words added to v1-sessions.md's answer reasons in this slice). Nothing is
     evicted to make room and no words are truncated. So a delete that keeps failing fills the
     caps and the host stops accepting new answers from other devices (each refused, saying to
     answer at the machine) until a delete succeeds and frees the space; it never evicts
     silently.
   * **Never anywhere else** (condition 2). The words never go into a log, diagnostics, a
     support bundle, `host-state`, a local-API response, a trace, an error message, or anything
     sent to the relay or a device; only their outcome does, as today. Trust: "Compliance review
     is not needed if condition 2 is tested; if any path can reach a bundle or diagnostics, bring
     Compliance in." So slice 0 needs no Compliance review while its canary test passes, and gets
     one if any path is found to reach a support bundle or diagnostics.

   The ledger is updated when
   the outcome settles and when an `unconfirmed` one is read again as `delivered`. A host that
   starts reads it back, so an identical retry from the
   same sender after a restart gets the first outcome, and a different answer or sender still
   gets the plain refusal, as before the restart. The 3 s `LeaveAnyway` wait is unchanged.
   *As built:* words are kept only where a re-read exists (Copilot forms and Claude); Copilot
   permission prompts and Codex approvals keep the result, owner and hash but no words. A
   question gone has its record read one last time before its words go, so an answer recorded at
   the machine still settles `delivered`; a session counts as gone only when the source removes
   it, or lists it asking another question while discovery is not held for its agent, never for
   being absent (not yet listed after a restart, or while held). "A hash of the answer" is
   HMAC-SHA-256 under a per-install key kept in `private\` (#1184 review: a plain hash of a short
   answer in a file the Codex sandbox group reads is a guess away from the answer); with no key,
   answers are refused before any key, and a hash under a lost key, or a plain one, never matches.
   The refusal over a bound has no
   answer-reason `code` (a new code would need every client and the protocol vectors); its
   sentence is in v1-sessions.md as a plain `reason`.
   Tests, one for every exit (Trust condition 7): "an answer delivered before a restart is told
   delivered when the same sender sends it again under a new request after it";    "a known UUID replayed after a restart by another sender, for a receipt or for a claim with no
      outcome yet, gets the plain refusal or `stale`, exactly as an unknown UUID with the same
      answer does, never the outcome or `unconfirmed`"; "an unconfirmed answer retried after a restart is read
   again and never typed again"; "a different answer after a restart is still refused";
   "delivered: the words are deleted"; "a refused or stale answer's words are deleted";
   "expired: the words go when the claim expires"; "cancelled: the words go when the claim is
   released or the session or question goes"; "an unconfirmed answer nobody retries loses its
   words when its claim's life ends, and by 24 hours at most, and a later retry types nothing,
   before a restart and after it alike"; "crash sweep: a host starting after a crash deletes
   leftover temporary files, expired or cancelled claims' words and words with no entry"; "a
   failed delete gets #1100's reply on retry, never a re-read from the words"; "cap reached: the
   33rd entry or the 256 KiB total is refused before any key, saying to answer at the machine,
   and nothing held is evicted or cut"; "cap after a failed delete: words whose delete failed
   still count, so a full cap refuses the next answer, and once the delete can succeed the next
   answer's cap check retries it and is admitted, with no restart (and at start too)"; "ACL: `private\` and `answer-words.json` grant this user and SYSTEM
   alone, after every rewrite too, and a wider ACL keeps no words"; "`answer-attempts.json`
   never holds an answer's words"; "canary: an answer carrying a known canary string, driven
   through delivered, unconfirmed, refused, a failed delete and a restart, never appears in the
   logs, diagnostics, a support bundle, host-state, local-API responses, traces, error messages
   or relay and device messages".

1. **Host and protocol.** `Update.cs`: `now` on the command, `canUpdateNow`, `busy`,
   `requestNow`, `waitingCode`, outcome `confirm`, `code`. `UpdateService` verifies `now` through the same
   signed-command check as `ManageService` (one shared gate, not a copy), computes `busy`, and passes `now` asks to the app. The app-only departure op takes
   the lease, announces and commits; the `Update` purpose's conditions are registered at
   composition (read-only and `remoteManage`, the sign-in entrypoint, another profile's host).
   The #870 lane owns the departure step's contract and Daily owns the Update now caller; a
   change to the step is reviewed in both PRs together (SRE, decision 1). `LifecycleCoordinator`
   grants `Legacy` to a person-signed `Update` departure as it does to `RemoteRestart`, never to
   an automatic one, and host-lifecycle.md says so (decision 2). `ManageService`'s header comment changes from "never
   forced, never carried out later (owner, Q-O7)" to "never forced; a restart is never carried
   out later (owner, Q-O7); an update a person asks for now (#1159, owner 2026-11-07) waits for
   its download, up to 11 minutes for a Codex usage check and up to a minute for the lease,
   and checks consent before durable acceptance; later session activity does not defer
   an accepted update within its consent window (#6513), but past its 15 minutes the press leaves only a quiet
   machine (#6507)". Vectors in `update.json`
   and `signed-command.json`. Tests, among others: "Update now on a quiet machine is accepted on
   one press"; "Update now with a turn running and no accept is answered confirm and asks the
   app nothing"; "Update anyway covers new turns, questions, approvals and unknown discovery
   at admission and throughout departure"; "with 40 busy sessions, confirmation still covers
   more turns and a listed session's new question"; "with more than 32 busy, an unlisted turn
   gaining an approval is covered"; "with 32 listed approvals and 1 left-out question, that
   question becoming an approval is covered"; "an accept with left-out numbers and a short list, or
   `moreApprovals` beside a listed question or turn, is refused bad-args"; "Update
   now is refused on a read-only machine, reads included"; "Update now is refused with remote
   management off"; "Update now from this machine's own app is refused"; "an Update now signed
   more than two minutes ago is refused"; "Update now spends no restart slot"; "past the old restart caps Update now is still offered";
   "a remote restart taking the last shared slot never refuses an Update now"; "busy names a waiting approval as an approval and never carries any text"; "the departure is refused
   while an answer is being typed, and nothing is typed twice"; "an Update now press with no
   signed request is refused, never taken as an Install"; "a plain Install can't be replayed as an
   Update now"; "a turn started after durable acceptance without accept does not defer departure within the consent window";
   "a failed acceptance write asks nothing of the app"; "a request the host verified is refused as the same press
   after the host restarts"; "a press carrying request beside now is refused bad-args"; "an
   accepted Update now outlives its 15 minutes and a host restart, departing once without a new
   press"; "an accepted Update now past its 15 minutes still ends on the owner's kill switch"; "a
   newer accepted press replaces the one waiting so only one departs"; "a committed update departure
   refuses new deliveries until the host exits".
2. **App.** `AutoUpdater` takes a `now` ask: refuses another profile or a build folder at once,
   downloads and checks, holds the probes unless installation ownership is verified (#6482),
   skips the idle wait (using the settled
   gap only for a quiet-moment hold past the consent window or from an older host), leaves through the departure op, and reports
   `last` with its code, and `waitingCode` while it waits, through `host.update.report`. It reports that it
   can carry Update now. Tests: "an Update now ask installs without waiting for the machine to be
   idle"; "an Update now ask with another profile running is refused before anything is
   downloaded"; "a refused departure starts nothing and keeps the release offered"; "a quiet
   press accepted before a new turn still departs within the consent window after download"; "an older host's waiting
   Update now installs at the next quiet moment"; "an
   Update now pressed again while one waits replaces it without downloading again"; "a waiting
   Update now 15 minutes past its signature still installs at the next quiet moment without a
   new press";
   "an Update now waits in usage-check while a Codex usage check runs, spending no restart slot";
   "when the usage check ends, an accepted press proceeds without another session-activity check within the consent window";
   "an Update now still held by a usage check after 11 minutes ends refused usage-check"; "an
   Update now whose 15 minutes run out during the usage-check wait ends usage-check at the
   hold's end"; "a new press during the usage-check hold replaces the first without restarting
   the 11 minutes". **Built**, with `host.update.depart` wired minimally until #870 lands it
   ([Going](#going-the-lease-and-the-departure), step 3).
3. **PWA.** Update now beside Install, or the row's reason when it can't be pressed, the
   confirmation, signing the press with `accept`, the `confirm` outcome shown as the
   confirmation again, the lines while it goes, the 90 s "Restarting to update…" across the
   channel's close, and the result in words from `code`. Unit tests for the lists and words
   from `busy` and `code`, and Playwright: "a quiet machine updates on one press", "a busy
   machine lists each busy session by name and state, and sends what was shown", "past 32 busy
   sessions the confirmation lists 32, approvals first, says how many more and how many of
   those have an approval waiting, and sends both numbers", "the
   confirmation's focus starts on Cancel", "Cancel sends nothing", "a confirm outcome shows the
   sessions busy now", "a machine that can't update now says why instead of the button", "a
   refusal shows its fixed reason, never the machine's text", "a waiting approval is named and
   warned of", "a machine the bridge can't read asks first", "an update waiting for a turn says
   so from its code, never the machine's text", plus the demo's states for the
   visual check.
4. **Windows app, for another machine.** The Machines row's Update now (or its reason) and a
   `ContentDialog` with the same list, words and buttons, focus on Cancel, as #1142's model
   confirmation, through `App.Core` view-model tests mirroring the PWA's.

Order: 0 (Update now ships only once it has landed), 1, then 2, then 3 and 4 together.

### Settled decisions

- **Q1. One departure step with #819** (SRE, 2026-11-07, on #1161): "agree with your proposal. Only
   Update now uses the shared departure step until the announcement exists, and automatic
   updates keep their current path. Ownership: the #870 lane owns the step's contract. Daily owns
   the Update now caller. If the step changes, both PRs get reviewed together." Automatic
   installs (Restart to update, Install, Install between turns) move to the step only once
   #815's planned announcement exists, since they may never take `Legacy`.
- **Q2. Announcing the old way until the planned announcement exists** (SRE, 2026-11-07, on #1161,
   comment 6711994130): "Update now may announce the old way (as a remote restart does) until
   the planned-update announcement exists." Its conditions (the cap superseded Dec 14: no update
   counts against a restart cap); "It still waits for the #805 quiet lease or
   the person's confirmation. The old announcement replaces only the announcement, never the
   quiet check"; "Mark the announcement so it can be traced to an update, if the old way allows a
   reason. If it cannot, record a 'restart for update' line in the host's own log" (it cannot:
   `Legacy` sends nothing, so the host logs the line); and "When the planned announcement lands,
   switch over and delete the old path in the same PR."
   Specified in [Announced as planned](#announced-as-planned-498).
- **Q3. A machine that turns busy during the download** (historical Product ruling,
   2026-11-07, on #1161; superseded for confirmed presses by the owner's 2026-11-30
   correction above, and within all accepted presses' consent windows by #6513): "finish the
   download but do NOT install. The phone shows 'Update ready - waiting for the current turn to
   finish'. It installs at the next quiet moment, or the person presses Update now again and sees
   the confirmation again. Never interrupt a running turn without a fresh confirmation, and never
   discard the download." Specified in [The confirmation](#the-confirmation) (After the press)
   and [What the person sees](#what-the-person-sees); the line is written with the middle dot
   of the existing "Update ready · waiting for a question to be answered". The security review
   (#1161, Medium 1) bounds the confirmation: it covers the machine for 15 minutes from the
   signature; after that the press goes over nothing busy, so "the next quiet moment" is a
   truly quiet one (#6507).
- **Q6. The op's shape** (Connection, 2026-11-07, on #1161): use `now` on `update.install` as
   drafted, not a new signed op. Connection's conditions: "the SignedCommand must bind the
   request uuid, the target version and the `now` flag, so a plain Install cannot be replayed
   as a forced one; the host re-checks busy/question state at the moment it acts (not at press
   time); a relay or older host that does not know `now` must refuse, never fall back to a plain
   Install." No new relay work: the relay carries the Noise channel's bytes and reads no
   `update.*`. Specified in [Ops](#ops) (the request only inside the signature, so an older
   host refuses), [The press](#the-press) (what the signature binds) and
   [Going](#going-the-lease-and-the-departure) step 3. The departure-time busyness condition
   is superseded within the consent window by #6513: consent is checked before durable acceptance.
- **Q8. A question or approval waiting before #954 lands** (Product, 2026-11-07, on #1161): "Warn
   about a waiting approval or question even before #954 lands: if the bridge knows of one, the
   confirmation names it; if it cannot tell, treat the machine as busy and show the
   confirmation. Err toward warning." Specified in [What the person sees](#what-the-person-sees)
   and [Questions and answers across the restart](#questions-and-answers-across-the-restart).
- **Q7. The cap** (SUPERSEDED, owner, Dec 14 15:09: "machines should take updates as often as they
   are offered"; Update now has no allowance and spends no slot; `manage.restart` keeps its cap. Kept
   for the record.) (owner, 2026-11-07, on #1161): "Update now gets its OWN extra allowance of 1
   restart per 6 hours, on top of the shared cap of 2 per 6 hours (manage.restart and automatic
   restarts keep the shared 2)." Confirmed by the owner on #689 (comment 6712104700). The extra
   allowance is Update now's alone: `manage.restart` never spends it, and an automatic install,
   which waits for quiet and counts against no cap today, gains none. An Update now spends its own slot first, then a shared one;
   with both used it is refused `restart-cap`, worded "Not updated: Update now has used its
   restarts for the last 6 hours; try after *time*". #55's roster changes the shared cap only.
   This refines SRE's Q2 condition that an Update now counts against the shared cap: it does,
   once its own slot is used, and both are checked when the update commits.
   Specified in [What still refuses](#what-still-refuses-and-why) and
   [Going](#going-the-lease-and-the-departure) step 3.
- **Q4. An answer's outcome across the restart** (Product, 2026-11-07 12:00 PT, on #1161): "(a):
   save the answer result with the durable record of typed answers, so a person never loses or
   retypes an answer across the restart; do NOT lengthen the 3 s wait." Specified in
   [Questions and answers across the restart](#questions-and-answers-across-the-restart) and
   [build plan](#build-plan) slice 0, which extends `AttemptLedger` with `AnswerService`'s
   first-outcome record and must land before Update now ships.
- **Q5. Usage probes** (Product, 2026-11-07 12:00 PT, on #1161): "keep the 11-minute wait for a
   Codex usage check (#238) for now; if Update now is refused for that reason, the phone shows
   why in plain words." #6482 retains this wait for unverified installation owners; verified
   owners skip it. Specified in [Going](#going-the-lease-and-the-departure) step 2
   (`waitingCode` and code `usage-check`) and the reasons table in
   [What the person sees](#what-the-person-sees).

### Open questions

None open: Q1 to Q8 are settled above.

## Between the host and its app

The pipe carries this ([local-pipe.md](local-pipe.md)): the app sends `host.update.report` with
its `UpdateState` and the requests it has taken, on connecting and on every change, and follows
the host's status (`host.subscribe`), whose `updateAsks` lists the presses waiting for it. Only
the app may send the report. A report from an older app, or none, leaves the devices told the
app is not running. For an Update now the app also sends `host.update.depart` with the press's
`request` once it is ready to go ([Going](#going-the-lease-and-the-departure), step 3); only the
app may send that either.

For reporting alone, the host identifies the canonical out-of-process app beside it
by the local peer's own executable, after the existing same-account/elevation checks.
Incidental agent ancestors or unreadable parents do not hide its progress. This
does not classify the reporter as the person: departure, Install authorization,
owner kill switches and signature/integrity/input/privacy checks are unchanged.
Reports reuse the existing status and update streams; there is no new credential
or person-press path.

An unacknowledged progress report lost to a transport error is retried after five seconds,
using the updater's latest phase and its already-persisted outcome, even without another
state change. Reconnection still sends the current state at once. A host refusal is not a
transport failure and does not start this retry timer. Reporting never starts an install or
turns a failed send into an installed/healthy outcome. This does not yet add a durable
phase journal across app-process loss.

Before native handoff, a lost status response is reconciled on a fresh, same-profile local
pipe. Fresh-pipe handshake/status queries have at most three attempts within one probe-call
deadline; explicit host or peer-policy refusals are not retried. The accepted press and its
original expiry stay unchanged, and fresh read-only and process/start-time checks still gate
the update. A status reply already received when its request finishes does not override the
shared read deadline or caller cancellation: both are checked before accepting that status.
Probe holds, departure, Stop and apply are never replayed by this status retry.
An exhausted read refuses the update through the existing rollback path, not a guessed stop.
A recovered press waits for its main link to reconnect and be vetted again; an exited host
still follows the existing no-host/process-fence path rather than looking like a busy host.

## Clients

The PWA follows `update.subscribe` on each machine shown and reads `update.get` with its
once-a-minute look at the others, every ten seconds instead while an update there is under way.
The Windows app follows it on each other machine's connection, and lists them on the Sessions
page; its own machine's updates are in Settings, and its Check all checks this machine too.
Neither offers Install on a machine that is read-only, whose app is not running, or that has
nothing newer. Update now (#1159; the host serves it, no client offers it yet) is offered beside Install only where `canUpdateNow`
is true.
