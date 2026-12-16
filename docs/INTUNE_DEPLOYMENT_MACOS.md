# Intune deployment (macOS)

This page is the macOS counterpart of [INTUNE_DEPLOYMENT.md](INTUNE_DEPLOYMENT.md). It deploys
Jazz Capture to Macs that Intune manages, with the device bundle from Entra ID.

## 1. What this deploys

- `JazzCapture-<version>-macos-unsigned.pkg`: the app in `/Applications/Jazz Capture.app` and the
  LaunchAgent `/Library/LaunchAgents/dev.jazz.capture.plist`, which starts Jazz when a person logs
  in. The installer also starts Jazz for the person who is logged in at install time.
- A configuration profile for the preference domain `dev.jazz.capture`:
  [macos/packaging/jazz-capture.mobileconfig](../macos/packaging/jazz-capture.mobileconfig) or the
  Intune preference file [macos/packaging/dev.jazz.capture.plist](../macos/packaging/dev.jazz.capture.plist).

The package contains no device bundle and no credential. CI builds it in the `macOS client` job and
attaches it as the `jazz-capture-macos-pkg-unsigned` artifact. Locally: `cd macos && ./build-pkg.sh --version X.Y.Z`.

## 2. Configuration profile keys

| Key | Type | Meaning |
|---|---|---|
| `EnrollmentServerUrl` | string | https URL of the Jazz server, no query or fragment |
| `EntraClientId` | string | GUID of the Jazz desktop app registration |
| `EntraApiId` | string | GUID of the Jazz API app registration |
| `RecordingMode` | string | `continuous` or `session`; used while the server policy gives no mode |
| `CaptureAtLaunch` | boolean | `true` starts capture when Jazz starts; `false` has no opinion |
| `DeliveryPolicy` | string | Optional. `live` (Settings shows "Send continuously") or `archive` ("Send after I confirm each recording"). Without it, a Mac enrolled through Entra ID delivers live |

The three Entra values are read as one set. When the profile sets any of them, the profile decides,
and an incomplete set is shown as an error in the Jazz menu. Without a profile, the values of the
user's own preferences (`defaults write dev.jazz.capture …`) apply, then the values built into the
app (none by default). These are the same values as the Windows registry values with the same
names.

## 3. Entra ID

1. In the Jazz desktop app registration, add the platform **iOS / macOS** with the bundle ID
   `dev.jazz.capture`. Entra ID then lists the redirect URI `msauth.dev.jazz.capture://auth`.
2. Deploy Company Portal and the Microsoft Enterprise SSO plug-in (Intune: Device features >
   Single sign-on app extension, type Microsoft Entra ID). With the plug-in, the token for the
   Jazz API comes from the person's macOS work-account sign-in.
3. The client asks for the scope `{EntraApiId}/Jazz.Device.Enroll` and calls
   `POST {EnrollmentServerUrl}/device/entra/bundle/start`, then
   `GET …/device/entra/bundle/status/{jobId}`, with the token in `X-Jazz-Entra-Token`, as the
   Windows client does. It asks for a new bundle 15 minutes before the stored one ends.

When no token is available without interaction, the Jazz menu shows **Sign in with work
account…**. A bundle can still be pasted in Settings as a fallback.

## 4. Install

- Intune: Apps > macOS > **macOS app (PKG)** for an unsigned package ("unmanaged PKG"). The
  line-of-business type requires a package signed with a Developer ID Installer certificate.
- By hand: open the `.pkg`. An unsigned package is blocked by Gatekeeper the first time; allow it in
  System Settings > Privacy & Security > Open Anyway.

After the install the person grants Accessibility, Screen Recording and Microphone to Jazz Capture
in System Settings > Privacy & Security. An MDM can pre-approve Accessibility with a PPPC profile
only for an app with a stable signature; Screen Recording always needs the person's approval.

## 5. Signing

Keboola has no Developer ID certificate at the moment, so CI builds an unsigned package with an
ad-hoc signed app. Consequences:

- macOS ties the Accessibility, Screen Recording and Microphone grants to the code signature. An
  ad-hoc signed app loses them after every update; grant them again.
- MSAL keeps its token cache in the keychain. Without a signing team the app has no keychain access
  group entitlement, so the cache may not persist. Jazz keeps the access token in memory until it
  expires, and the SSO plug-in issues a new one silently when it is installed. Without the plug-in,
  expect **Sign in with work account…** after the token expires.

When the certificates exist, set `JAZZ_SIGNING_IDENTITY` (Developer ID Application) and
`JAZZ_INSTALLER_IDENTITY` (Developer ID Installer) for `build-release.sh` and `build-pkg.sh`.

## 6. Uninstall

```bash
sudo launchctl bootout gui/$(id -u <user>)/dev.jazz.capture
sudo rm -rf "/Applications/Jazz Capture.app" /Library/LaunchAgents/dev.jazz.capture.plist
sudo pkgutil --forget dev.jazz.capture.pkg
```

Recordings in `~/.jazz` stay on the Mac.

## 7. Detection

Intune detects the package by its identifier `dev.jazz.capture.pkg` and version.
