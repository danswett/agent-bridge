#!/bin/bash
# Check the unsigned Mac and Simulator products after building both targets.
set -euo pipefail
root=$(cd "$(dirname "$0")/../.." && pwd)
name=$(plutil -extract brand.shortName raw -o - "$root/design/tokens.json")
grep -Fq "static let shortName = \"$name\"" "$root/design/apple/Brand.swift"
grep -Fq "static let displayName = \"$name\"" "$root/apple/State/BridgeNotificationPlanner.swift"

check_value() {
    local actual
    actual=$(plutil -extract "$2" raw -o - "$1")
    if [[ "$actual" != "$3" ]]; then
        echo "$1 has unexpected $2 ($actual), expected $3" >&2
        exit 1
    fi
}

mac="$1/Contents"
mobile="$2"
check_value "$mac/Info.plist" CFBundleDisplayName "$name"
check_value "$mobile/Info.plist" CFBundleDisplayName "$name"
check_value "$mac/Info.plist" CFBundleIdentifier dev.agentbridge.mac
check_value "$mobile/Info.plist" CFBundleIdentifier dev.agentbridge.mobile
check_value "$mobile/Info.plist" CFBundleIcons.CFBundlePrimaryIcon.CFBundleIconName AppIcon
test -s "$mac/Resources/AppIcon.icns"
test -s "$mobile/Assets.car"
xcrun assetutil --info "$mac/Resources/Assets.car" | grep -F 'MenuBarIcon' >/dev/null
check_value "$root/design/apple/Assets.xcassets/MenuBarIcon.imageset/Contents.json" properties.template-rendering-intent template
echo "Verified $name app names, identifiers and icons"
