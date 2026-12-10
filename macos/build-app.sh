#!/usr/bin/env bash
#
# Build "Jazz Capture.app" — a release binary wrapped in a proper .app bundle with the
# Info.plist (LSUIElement + usage descriptions) and an ad-hoc code signature, so macOS TCC
# can attribute and remember the Accessibility / Screen Recording / Microphone grants.
set -euo pipefail
cd "$(dirname "$0")"

APP="Jazz Capture.app"

# SwiftPM's .build/build.db is SQLite; on some paths (cloud-synced volumes, or filesystems whose
# locking SQLite can't use) `swift build` dies with `accessing build database ... disk I/O error`
# even though compilation would have succeeded. So always build into a LOCAL-disk scratch dir.
# Override with JAZZ_BUILD_DIR if you want it elsewhere (must NOT be on a synced volume).
SCRATCH="${JAZZ_BUILD_DIR:-$HOME/Library/Caches/jazz-macos-agent}"
mkdir -p "$SCRATCH"
BIN="$SCRATCH/release/JazzCapture"

echo "[build] swift build -c release --scratch-path $SCRATCH"
swift build -c release --scratch-path "$SCRATCH"

rm -rf "$APP"
mkdir -p "$APP/Contents/MacOS" "$APP/Contents/Resources" "$APP/Contents/Frameworks"
cp "$BIN" "$APP/Contents/MacOS/JazzCapture"
# MSAL (Entra ID sign-in) is a dynamic framework from a SwiftPM binary target. SwiftPM leaves it
# next to the binary; the app loads it from Contents/Frameworks.
if [ ! -d "$SCRATCH/release/MSAL.framework" ]; then
    echo "error: $SCRATCH/release/MSAL.framework is missing after the build" >&2
    exit 1
fi
ditto "$SCRATCH/release/MSAL.framework" "$APP/Contents/Frameworks/MSAL.framework"
if ! otool -l "$APP/Contents/MacOS/JazzCapture" | grep -q "@executable_path/../Frameworks"; then
    install_name_tool -add_rpath "@executable_path/../Frameworks" "$APP/Contents/MacOS/JazzCapture"
fi

# Git-stamped version so every build is identifiable in Settings (no more "am I on the old app?").
# Short = product version; build = <commit-count>.<short-hash>[+] (+ marks an uncommitted tree).
# build-release.sh overrides both via JAZZ_VERSION / JAZZ_BUILD_VERSION to stamp a release tag.
SHORT_VERSION="${JAZZ_VERSION:-0.23.0}"
COMMITS="$(git rev-list --count HEAD 2>/dev/null || echo 0)"
HASH="$(git rev-parse --short HEAD 2>/dev/null || echo nogit)"
git diff --quiet 2>/dev/null || HASH="${HASH}+"
BUILD_VERSION="${JAZZ_BUILD_VERSION:-${COMMITS}.${HASH}}"

cat > "$APP/Contents/Info.plist" <<PLIST
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
  <key>CFBundleExecutable</key><string>JazzCapture</string>
  <key>CFBundleIdentifier</key><string>dev.jazz.capture</string>
  <key>CFBundleName</key><string>Jazz Capture</string>
  <key>CFBundleDisplayName</key><string>Jazz Capture</string>
  <key>CFBundlePackageType</key><string>APPL</string>
  <key>CFBundleShortVersionString</key><string>$SHORT_VERSION</string>
  <key>CFBundleVersion</key><string>$BUILD_VERSION</string>
  <key>LSMinimumSystemVersion</key><string>14.0</string>
  <key>LSUIElement</key><true/>
  <!-- Allow the embedded WKWebView (#3) to load the local processor over http://127.0.0.1. -->
  <key>NSAppTransportSecurity</key>
  <dict><key>NSAllowsLocalNetworking</key><true/></dict>
  <key>NSMicrophoneUsageDescription</key>
  <string>Jazz records your spoken narration to align it with the actions you take.</string>
  <key>NSSpeechRecognitionUsageDescription</key>
  <string>Jazz transcribes your spoken answers during a BDM workshop so the consultant can ask the next question.</string>
</dict>
</plist>
PLIST

# Built-in Entra ID enrollment target (not secrets; the same for every customer). Empty means none:
# the client then uses Entra ID enrollment only when a configuration profile or a user preference
# sets EnrollmentServerUrl, EntraClientId and EntraApiId (see packaging/jazz-capture.mobileconfig).
for pair in "JazzDefaultEnrollmentServerUrl:${JAZZ_DEFAULT_ENROLLMENT_SERVER_URL:-}" \
    "JazzDefaultEntraClientId:${JAZZ_DEFAULT_ENTRA_CLIENT_ID:-}" \
    "JazzDefaultEntraApiId:${JAZZ_DEFAULT_ENTRA_API_ID:-}"; do
    key="${pair%%:*}"
    value="${pair#*:}"
    if [ -n "$value" ]; then
        plutil -insert "$key" -string "$value" "$APP/Contents/Info.plist"
    fi
done

# Enrollment trust is public key material, but it must arrive out of band from the copied bundle
# and be covered by the app's code signature. The deployment-owned plist has exactly these fields:
# JazzEnrollmentIssuer (string), JazzEnrollmentAudience (string),
# JazzEnrollmentEd25519PublicKeys (kid -> unpadded base64url 32-byte Ed25519 public key), and
# JazzEnrollmentRedemptionOrigins (array of canonical HTTPS native-gateway origins).
# Development builds may omit it and then signed enrollment deliberately fails closed.
TRUST_PLIST="${JAZZ_ENROLLMENT_TRUST_PLIST:-}"
if [ -n "$TRUST_PLIST" ]; then
    if [ ! -f "$TRUST_PLIST" ]; then
        echo "error: JAZZ_ENROLLMENT_TRUST_PLIST is not a readable file" >&2
        exit 2
    fi
    plutil -lint "$TRUST_PLIST" >/dev/null
    TRUST_ISSUER="$(plutil -extract JazzEnrollmentIssuer raw -expect string -o - "$TRUST_PLIST")"
    TRUST_AUDIENCE="$(plutil -extract JazzEnrollmentAudience raw -expect string -o - "$TRUST_PLIST")"
    TRUST_KEY_IDS="$(
        plutil -extract JazzEnrollmentEd25519PublicKeys raw \
            -expect dictionary -o - "$TRUST_PLIST"
    )"
    TRUST_KEYS_JSON="$(
        plutil -extract JazzEnrollmentEd25519PublicKeys json \
            -expect dictionary -o - "$TRUST_PLIST"
    )"
    TRUST_REDEMPTION_ORIGINS="$(
        plutil -extract JazzEnrollmentRedemptionOrigins raw \
            -expect array -o - "$TRUST_PLIST"
    )"
    TRUST_REDEMPTION_ORIGINS_JSON="$(
        plutil -extract JazzEnrollmentRedemptionOrigins json \
            -expect array -o - "$TRUST_PLIST"
    )"
    if [ -z "$TRUST_ISSUER" ] || [ -z "$TRUST_AUDIENCE" ] \
        || [ -z "$TRUST_KEY_IDS" ] || [ -z "$TRUST_REDEMPTION_ORIGINS" ]; then
        echo "error: enrollment issuer, audience, public keys, and redemption origins must be non-empty" >&2
        exit 2
    fi
    plutil -insert JazzEnrollmentIssuer -string "$TRUST_ISSUER" \
        "$APP/Contents/Info.plist"
    plutil -insert JazzEnrollmentAudience -string "$TRUST_AUDIENCE" \
        "$APP/Contents/Info.plist"
    plutil -insert JazzEnrollmentEd25519PublicKeys -json "$TRUST_KEYS_JSON" \
        "$APP/Contents/Info.plist"
    plutil -insert JazzEnrollmentRedemptionOrigins -json "$TRUST_REDEMPTION_ORIGINS_JSON" \
        "$APP/Contents/Info.plist"
    echo "[build] Stamped code-signed enrollment issuer, keys, and native origins."
else
    echo "[build] No enrollment trust plist; signed bundle import will fail closed."
fi

# Pick a signing identity. A STABLE identity keeps TCC grants (Accessibility / Screen Recording)
# across rebuilds; ad-hoc ("-") changes the cdhash every build, so macOS forgets those grants and
# you must re-grant each time. Priority: $JAZZ_SIGN_IDENTITY → "Jazz Dev Code Signing"
# (created by ./dev-codesign-setup.sh) → ad-hoc fallback.
IDENTITY="${JAZZ_SIGN_IDENTITY:-}"
if [ -z "$IDENTITY" ] && security find-identity -v -p codesigning 2>/dev/null \
    | grep -q "Jazz Dev Code Signing"; then
    IDENTITY="Jazz Dev Code Signing"
fi

if [ -n "$IDENTITY" ]; then
    echo "[build] Signing with stable identity: $IDENTITY"
    codesign --force --deep --sign "$IDENTITY" "$APP"
else
    echo "[build] Signing ad-hoc (TCC grants will NOT survive rebuilds — run"
    echo "        ./dev-codesign-setup.sh once for a stable identity)."
    codesign --force --deep --sign - "$APP" >/dev/null 2>&1 || true
fi

echo "[build] Built ./$APP  (version $SHORT_VERSION, build $BUILD_VERSION)"
echo "        Run it, then grant Accessibility + Screen Recording + Microphone in Settings → Permissions."
