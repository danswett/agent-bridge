# Reviewing the proposed Slipgates clients for Apple 26

**Draft.** [The Apple client epic](https://github.com/danswett/agent-bridge/issues/1882)
is parked. The minimum OS change needs Product review.
[Issue #548](https://github.com/danswett/agent-bridge/issues/548) blocks all
Apple distribution, including internal TestFlight. It requires strict
handling of malformed records and invisible characters, focused tests,
shared test vectors and independent security review.

This guide describes the combined proposals. App controls, connection changes
and widget updates arrive in separate drafts.

## Build and review scope

- The [XcodeGen project](project.yml) and [Swift package](Package.swift)
  target macOS 26, iOS 26 and iPadOS 26 with Xcode 26 and Swift 6.2 or newer.
  Regenerate the project after changes. Generated projects and local signing
  settings stay out of Git.
- The [Apple workflow](../.github/workflows/apple.yml) selects macOS 15.
  Running package tests targeting macOS 26 needs a compatible runner and
  toolchain in a separate CI change.
- Use **Explore Sample Sessions** for an offline walkthrough or
  **AgentBridgeMobileDemo** for simulated actions. Keep local tests focused
  and use disposable fixtures. Full suites belong in CI.

## Conversation checks

| Check | Expected behavior |
| --- | --- |
| Drafts and questions | Switching sessions preserves each draft. Return sends on Mac. Shift-Return adds a line on Mac, as Return does on mobile. Command-Return sends. A pending question has separate review controls. |
| Attachments | Files upload to the selected host before sending. Cancelling releases the composer after cleanup. A replacement connection invalidates staged file IDs. |
| On-device dictation | Test an empty draft immediately after sending and an edited selection. Stop inserts finalized words for review. Cancel, denied microphone access and interrupted input preserve the draft. Audio stays on the device. |
| [Session history](../docs/protocol/v1-history.md) | Supporting hosts supply pages of 20 turns. The open view holds up to 500 turns. Past decisions are read-only. |
| Rename | Check **Rename** and **Reset to Original** on a writable host. Changing the connection invalidates an open rename request. A directly launched Mac chat keeps its title in memory. |

### Reply delivery

A queued receipt confirms acceptance for later delivery. Check that only
the submitted draft prefix clears, later edits survive and sending again
preserves the earlier queue entry. The client keeps up to 100 local copies
per session in memory. Supporting hosts supply up to five pages of previews
and can return a full message by request ID.

**Refresh queue** repeats the read. **Hide copy** affects only the local
display. A message can leave the queue before reaching the agent. Check the
conversation before repeating an unconfirmed reply. The draft remains
available and repeating the same text requires confirmation. Reconnecting
never silently resends it. See [delivery notes](ApplePreview.md) and the
[session protocol](../docs/protocol/v1-sessions.md).

## Connections and credentials

Check GitHub sign-in, relay approval and each host separately. Interrupted
device-code polling keeps the original deadline. Authorization completed in
the background waits for the foreground before saving the account.

The relay origin identifies the saved login. The origin and account together
identify the device key. **Disconnect** keeps the login. **Sign Out** removes
the login and retains that account's device key. Denied Keychain access
requires explicit retry and never switches stores.

- Provisioned Macs, iPhones and iPads use the data protection Keychain.
- The local Mac proposal uses manual Apple Development signing with a
  consistent identity and no provisioning request. Ad hoc builds and
  unprovisioned builds with the local Mac flag use the login Keychain.
  Changing signing identity can prompt separately for the login and key.
- The debug fixture keeps credentials in memory.

### Direct Mac chats

Each chat starts its own Codex or Claude Code process in a selected project.
Codex defaults to read-only and Claude Code to plan mode. Edits require an
explicit choice. Prompts reach the provider through its CLI, account and hooks.
Follow-ups require a confirmed session ID. The app retains chat state in
memory and the CLI may keep history. Stopping the child cannot undo edits.

These chats stay off the relay and mobile devices. They never attach to
existing terminals or change the capabilities of a connected host.

## Widgets and Live Activities

The [widget extension](Widgets/BridgeWidgets.swift) reads a
[shared snapshot](State/BridgeSnapshot.swift) of counts, update time and an
optional demo flag. Session names, prompts and credentials stay private.
Waiting questions take priority over background work when counting sessions.

Check small and medium Home Screen widgets, all three Lock Screen layouts and
Live Activities on supported devices. Taps open all sessions or the waiting
list. The active app updates counts after the expected hosts synchronize.
Background suspension lets counts expire after five minutes. Disconnecting
explicitly, signing out or switching accounts or relays clears the snapshot
and ends the activity. [Background push](../docs/design/ios-push-path.md)
remains separate work.

## Future release review

Signing and distribution remain with the owner. These checks describe a
future private beta after the distribution gate closes.

1. **Archive.** Verify the physical-device Release archive embeds Slipgates
   Sessions inside Slipgates. Check icons, matching versions and build numbers,
   both device families, OS minima, [mobile metadata](Configuration/Mobile.plist),
   microphone and local-network descriptions, Live Activities and the
   [privacy manifest](Configuration/PrivacyInfo.xcprivacy).
2. **Continuity.** Keep the app record, team, bundle identifiers and
   [App Group](Configuration/Mobile.entitlements) stable. Mobile automatic
   signing uses the same team for both targets. Verify both signatures and
   effective entitlements separately. An unsigned build checks layout only.
3. **Private access.** Preserve the selected unused build number. Verify
   processing, validation warnings and export compliance for the actual
   encryption, including Noise XX and encrypted attachments. Keep internal
   build selection manual and public links off. External testing needs
   separate approval, review information and an eligible build.
4. **Device acceptance.** Check login continuity after an upgrade, iPad
   resizing, VoiceOver, microphone access, notifications and minimum-OS
   hardware. Use an approved disposable host for interoperability checks.
   Keep private transcripts and account details out of feedback.

Public App Store release, Mac notarization, auto-updates, signed installers
and host installation remain outside this proposal.
