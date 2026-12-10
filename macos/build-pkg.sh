#!/usr/bin/env bash
#
# Build "Jazz Capture.pkg" for Intune for macOS (or any MDM): the app in /Applications and a
# LaunchAgent that starts Jazz when a person logs in (the Windows MSI writes an HKCU Run value for
# the same reason). The postinstall script starts Jazz for the person logged in at install time.
#
# Usage:
#   ./build-pkg.sh [--version X.Y.Z]
#   JAZZ_INSTALLER_IDENTITY="Developer ID Installer: ..." ./build-pkg.sh --version 0.28.0
#
# Without JAZZ_INSTALLER_IDENTITY the package is unsigned. Gatekeeper then refuses to open it from
# Finder until it is allowed in System Settings > Privacy & Security, and an MDM may refuse it.
# The app inside keeps the signature build-app.sh gives it (ad-hoc unless an identity is set).
set -euo pipefail
cd "$(dirname "$0")"

VERSION="${JAZZ_VERSION:-}"
while [ $# -gt 0 ]; do
    case "$1" in
        --version)
            [ $# -ge 2 ] || { echo "error: --version needs a value" >&2; exit 2; }
            VERSION="${2#v}"
            shift 2
            ;;
        *)
            echo "error: unknown argument: $1" >&2
            exit 2
            ;;
    esac
done
VERSION="${VERSION:-0.0.0}"
if ! echo "$VERSION" | grep -Eq '^[0-9]+\.[0-9]+\.[0-9]+$'; then
    echo "error: '$VERSION' is not X.Y.Z" >&2
    exit 2
fi

APP="Jazz Capture.app"
OUT="${JAZZ_PKG_OUTPUT_DIR:-build}"
WORK="$(mktemp -d)"
trap 'rm -rf "$WORK"' EXIT

JAZZ_VERSION="$VERSION" ./build-app.sh

mkdir -p "$WORK/root/Applications" "$WORK/root/Library/LaunchAgents" "$OUT"
ditto "$APP" "$WORK/root/Applications/$APP"
cp packaging/dev.jazz.capture.launchagent.plist "$WORK/root/Library/LaunchAgents/dev.jazz.capture.plist"
plutil -lint "$WORK/root/Library/LaunchAgents/dev.jazz.capture.plist" >/dev/null

# Install exactly into /Applications: a relocatable bundle would follow any other copy with the same
# bundle id (for example a build in a developer's folder) and update that one instead.
pkgbuild --analyze --root "$WORK/root" "$WORK/components.plist" >/dev/null
plutil -replace 0.BundleIsRelocatable -bool NO "$WORK/components.plist"

PKG="$OUT/JazzCapture-$VERSION-macos-unsigned.pkg"
SIGN_ARGS=()
if [ -n "${JAZZ_INSTALLER_IDENTITY:-}" ]; then
    PKG="$OUT/JazzCapture-$VERSION-macos.pkg"
    SIGN_ARGS=(--sign "$JAZZ_INSTALLER_IDENTITY" --timestamp)
fi

pkgbuild \
    --root "$WORK/root" \
    --component-plist "$WORK/components.plist" \
    --scripts packaging/scripts \
    --identifier dev.jazz.capture.pkg \
    --version "$VERSION" \
    --install-location / \
    ${SIGN_ARGS[@]+"${SIGN_ARGS[@]}"} \
    "$PKG"

shasum -a 256 "$PKG" | awk '{print $1}' > "$PKG.sha256"

# The package must contain the app and the LaunchAgent and nothing that holds a credential.
CONTENTS="$(pkgutil --payload-files "$PKG")"
for expected in "./Applications/$APP/Contents/MacOS/JazzCapture" \
    "./Applications/$APP/Contents/Frameworks/MSAL.framework" \
    "./Library/LaunchAgents/dev.jazz.capture.plist"; do
    if ! grep -qxF "$expected" <<<"$CONTENTS"; then
        echo "error: the package does not contain $expected" >&2
        exit 1
    fi
done
if grep -Eiq 'device-bundle|\.jazz-archive|credentials?[^/]*\.(json|bin)$' <<<"$CONTENTS"; then
    echo "error: the package contains a file whose name suggests a credential" >&2
    exit 1
fi

echo "[pkg] Wrote $PKG"
