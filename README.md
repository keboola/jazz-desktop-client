# Jazz Desktop Client

Native, consent-based desktop capture clients for Jazz. Each client adopts the same capture wire
without sharing platform-specific code.

```
contract/  language-neutral capture contracts and OTLP golden fixtures
macos/     Swift 6 menu-bar client
windows/   .NET 8 tray client
```

The macOS client captures only during an explicitly started session. The Windows client can also
start capture at launch through a user setting, an installer preference, or a managed policy. The
device policy from the Jazz server can also set its recording mode to `continuous` (from release v0.27.1). On Windows, a user Stop pauses every one of those layers until the user
resumes capture. The default path records canonical
observations, screenshots, and narration into a crash-safe local journal and needs no network.
Stopping commits the local capture; only an explicit archive-level confirmation deterministically
finalizes and queues one immutable `.jazz-archive` for delivery. Rejection stays local and creates
no upload intent. An explicit `liveCompatibility` policy retains the older OTLP/Keboola Files
projections during migration, using the same canonical IDs and CaptureCommit. That policy is a
macOS one: the Windows client has no such switch and delivers through the legacy path only, an
accepted exception recorded in
[ADR 0003 § Windows](docs/adr/0003-confirmed-archive-delivery.md#windows). No client runs a local
bridge or stores a master token.

`liveCompatibility` is capture-scoped and frozen when recording starts. It projects the complete
canonical record surface—not only pointer/keyboard activity—including capability transitions and
auditable Capture Coach interactions, artifact metadata, and the final commit. Sending raw
microphone PCM for live Coach analysis is a separate opt-in and is never implied by compatibility
delivery.

## Contract ownership

contract/ is the source of truth for client-facing capture contracts. Every desktop implementation
must reproduce the OTLP goldens in contract/conformance/fixtures. The processor pins this
repository as a Git submodule and reads contract/ from it, so its mirror mapping is checked against
exactly the same fixtures.

The contract currently contains the emitted ActivityEvent schema and the Area registry read by a
client for guided labels. Process, BDM, ontology, and other processor-only schemas remain in
[keboola/jazz](https://github.com/keboola/jazz).

## macOS development

```bash
cd macos
swift build
swift test
./dev-codesign-setup.sh
./build-app.sh
open "Jazz Capture.app"
```

See [macos/README.md](macos/README.md) for permissions, signing, and release instructions.
Automated tests are not the physical release gate; use the
[Real-Mac qualification evidence](docs/REAL_MAC_QUALIFICATION.md) runbook to produce one
deterministic, privacy-safe evidence bundle for the exact candidate desktop/server pair.

## Windows development

```bash
cd windows
dotnet test                                     # portable engine: contract conformance and archive
dotnet build -c Release Sources/JazzCapture   # tray host (net8.0-windows)
```

See [windows/README.md](windows/README.md) for the complete local workflow: prerequisites, focused
tests, smoke tools, contract validation, MSI packaging, installation, upgrade checks, and the WiX
workaround for checkout paths containing non-ASCII characters.

The client splits the same way the macOS one does: `Sources/JazzCaptureCore` is portable and
holds the contract, OTLP projection, capture journal, and archive writer, so it builds and tests on
any platform; `Sources/JazzCapture` is the Windows-only tray host with the input hooks, UI
Automation, and review UI. The core is not literally OS-API-free: the journal's directory metadata
barrier has no BCL equivalent, so `Journal/Durability.cs` calls `FlushFileBuffers` behind an
`OperatingSystem.IsWindows()` guard and degrades to the file-level `fsync` on other platforms. It
stays in the journal deliberately — the journal owns its own crash-safety guarantee, and a barrier
the host injects is a barrier a host can forget to wire. `Tools/JazzCaptureSmoke` drives one synthetic session end to end, and
`Tools/JazzUiaProbe` validates the hand-written UI Automation interop on real hardware.

`Sources/JazzEnrollmentSecurity` mirrors the macOS module of the same name: the flattened Ed25519
JWS verifier for a copied enrollment bundle, its durable replay ledger, and the device-bound claim
and sealed-bundle grammar. It is verified against the shared vectors under `contract/enrollment/`,
so the two clients cannot quietly disagree about which bundle is acceptable. `net8.0` has no Ed25519
in `System.Security.Cryptography`, so signature verification uses Bouncy Castle's managed RFC 8032
implementation; everything else is BCL.

**Device-bound enrollment is not yet trustworthy on Windows.** macOS seals the device identity to
the Secure Enclave. The Windows counterpart is CNG with a TPM-backed key, and it does not exist yet:
what ships is `DevelopmentUnprotectedKeyBackend`, which holds the private scalar in process memory
and persists it in the clear, so the identity is copyable and a stolen bootstrap could be redeemed
from a second machine. A host must implement `IDeviceEnrollmentKeyBackend` against CNG before that
path reaches a user. The vault refuses the development backend unless the caller asks for it by
name, and the backend identifier it writes into the persisted record contains the word `INSECURE`,
so a hardware-backed vault will not load an identity it created. Redemption's HTTPS transport
(`IDeviceRedemptionTransport`) is likewise a seam this module does not fill.

**Confirmed archives are queued durably; nothing sends them yet.** `Sources/JazzCaptureCore/Delivery`
ports the macOS whole-archive delivery model: confirming a reviewed capture exports one immutable
`.jazz-archive` into the queue root and commits one durable record beside it, carrying the archive,
origin and capture identities, the format version and revision, the logical content digest, the raw
ZIP SHA-256 and the byte length. Every attempt re-verifies the package against that record before the
bytes are handed anywhere, so a retry can only ever send what was confirmed. An attempt is committed
before the request that makes it, retryable and permanent failure are distinct outcomes, and the
retry backoff is bounded and jittered from the durable delivery identity, so it survives a relaunch
and different archives do not wake together. The contract-shaped state is written to
`sync/delivery.ndjson` inside the archive directory, which the inventory never hashes and the
container writer never exports. Rejection creates no upload intent of any kind.

The last leg is not planned. `IArchiveDeliveryTransport` is an interface with a fake behind it for
the tests and no HTTP client, and that is a deliberate exception rather than an outstanding gap:
[issue #62](https://github.com/keboola/jazz-desktop-client/issues/62), closed as
[#46](https://github.com/keboola/jazz-desktop-client/issues/46), declines confirmed whole-archive
delivery for Windows because every route it depends on is registered only on an undeployed gateway
in `keboola/jazz`. Windows instead delivers through the legacy path only — Data Stream OTLP for
events and Keboola Files for screenshots and narration audio — an accepted exception to
[ADR 0003](docs/adr/0003-confirmed-archive-delivery.md) recorded in that ADR's Windows section.
Events are made durable in a bounded, on-disk spool before the OTLP POST, adopted (not wiped) at
every relaunch, so a crash, a relaunch, or a missing/expired credential delays delivery rather than
discarding it (issue #48). A narration clip inverts that ordering (issue #84): its event cannot mean
anything before its own upload returns a Files id, so the client holds both the clip and the
projected event durably until the upload resolves, one way or the other, rather than emitting the
event first the way a screenshot's is. #62's revisit condition is explicit: revisit if the native
gateway is deployed. Until then a confirmed archive still exports into the queue and sits there; the
tray reports how many are waiting, but nothing sends them.

The Azure development and clean qualification VMs are defined in the
[Azure Windows test environment runbook](infrastructure/azure/windows-test-environment/README.md).
The runbook covers the private network and identity model, secure deployment, browser-based Bastion
access, the pinned development bootstrap, qualification checks, and cost-safe lifecycle operations.

The MVP captures pointer, keyboard, accessibility context, screenshots, and optional think-aloud
narration. A modality that is disabled by policy or unavailable is recorded as an explicit
capability observation rather than a silent gap. Reproducing the contract goldens remains tracked by
[issue #18](https://github.com/keboola/jazz-desktop-client/issues/18); a `liveCompatibility`
projection and the archive delivery transport are no longer tracked there at all, having been
declined for Windows by the exception above.

### Windows installer

One command, on Windows, with the .NET 8 SDK:

```powershell
pwsh windows/installer/build-msi.ps1     # -> windows/installer/artifacts/Jazz.msi
pwsh windows/installer/Verify-Msi.ps1    # asserts what the package actually does
```

**The MSI is not code signed.** There is no code-signing certificate for this client, so Windows
SmartScreen shows an "unrecognized app" warning and Defender may quarantine the download. That is
expected for every build produced from this repository today, and the only way past it is
*More info* then *Run anyway*. Signing is not a build flag someone forgot; it needs a certificate
this project does not have.

The package is per-user and asks for no administrator prompt. It installs the self-contained tray
host into `%LOCALAPPDATA%\Jazz\App`, adds a Start Menu shortcut, and registers one `HKCU` `Run`
value so the client starts at login the way the macOS client's login item does. Installing a newer
build replaces the older one: the UpgradeCode is fixed and the ProductCode is derived from the
version.

Starting at login is not the same as capturing: on an unmanaged install the client starts idle and
stays idle until capture-at-launch is configured, either through the tray Settings checkbox, a
preset `settings.json`, a `--capture-at-launch` launch switch, a deployable installer preference
(written by the MSI or a user-context script; provenance and precedence over the user's own
setting, not tamper-resistance), or — genuinely enforced, since a standard user cannot write it — a
managed registry policy set by an administrator. See
[Configure capture at launch without the tray UI](windows/README.md#configure-capture-at-launch-without-the-tray-ui)
and [Managed capture-at-launch policy](windows/README.md#managed-capture-at-launch-policy) for all
paths and how they resolve against each other. The MSI itself now consumes one public property,
`JAZZ_CAPTURE_AT_LAUNCH` — `msiexec … JAZZ_CAPTURE_AT_LAUNCH=1` enforces capture on for a clean
install with no tray interaction — documented for Intune deployment in
[`docs/INTUNE_DEPLOYMENT.md`](docs/INTUNE_DEPLOYMENT.md). Deploying the registry value directly
(Intune's settings catalog targeted at the user, or a user-context script — this is `HKCU`, so a
device-context script would write the wrong account's hive) also works today; it and a clean
uninstall/reinstall are the two supported ways to change an already-deployed preference — see that
document for why a
later `msiexec … JAZZ_CAPTURE_AT_LAUNCH=…` against an existing install is not a third one.

Uninstalling removes `%LOCALAPPDATA%\Jazz\App`, the shortcut, the `Run` value, and the installer
preference (`HKCU\Software\Keboola\Jazz\Policy\CaptureAtLaunch`) — and nothing else. Recordings,
queued archives, and settings live one level up in `%LOCALAPPDATA%\Jazz`, which the installer never
writes into and never removes. `Verify-Msi.ps1` asserts that against the built database rather than
trusting the authoring, and CI runs it on every package it builds.

The same package can be built on macOS or Linux without a Windows machine, for developers who work
there. It needs GNU msitools (`brew install msitools`; Debian and Ubuntu ship the package without
`wixl`), and it is a second WiX authoring in a second schema, so treat the Windows build as the one
that ships:

```bash
windows/installer/build-msi.sh      # -> windows/installer/artifacts/Jazz.msi
windows/installer/verify-msi.sh     # the same assertions, via msiinfo
```

Neither path is byte-reproducible: Windows Installer requires a fresh package code in every
package, so two builds of one commit differ in that GUID and in the cabinet's timestamps. Everything
that determines what gets installed comes from `windows/installer/Jazz.Version.props`.

## Releases

The current release notes are in [CHANGELOG.md](CHANGELOG.md). Versions continue the Jazz release
line from the `keboola/jazz` monorepo (formerly `keboola/jasnost`) and are published as `vX.Y.Z`
GitHub tags.

Windows MSIs and the macOS pkg are published as GitHub releases of this repository. This repository
is the feed that installed clients check: a client reads the releases of `keboola/jazz-desktop-client`
and installs a newer package for its own platform automatically, unless the device policy turns
automatic updates off. Drafts and prereleases are skipped. The macOS pkg is unsigned until this
repository has Apple Developer ID and notarization credentials. The promote workflow marks that
asset `UNSIGNED` and still attaches a SHA-256 checksum.

To publish a release:

1. Create the `vX.Y.Z` tag at the reviewed main commit whose CI run built the MSI and the macOS pkg.
2. Run the **Promote immutable Windows and macOS candidates** workflow with that CI run, tag and
   commit. It creates a draft release here with the MSI triplet and the macOS pkg plus its `.sha256`.
3. Qualify the draft bytes with the **Qualify Windows release MSI** and **Qualify macOS release pkg**
   workflows, as [docs/REAL_WINDOWS_QUALIFICATION.md](docs/REAL_WINDOWS_QUALIFICATION.md) describes.
4. Publish the draft by hand. Only a published release reaches the clients.

From 2026-09-14 until this change, the feed was
[keboola/jazz-windows-releases](https://github.com/keboola/jazz-windows-releases/releases), and
clients installed before this change read only that repository. The first release that contains
the new feed is therefore published in both repositories: here as above, and in
`keboola/jazz-windows-releases` by hand with the same MSI bytes and the same tag. After that,
`keboola/jazz-windows-releases` gets a final README note that points here, and it is archived.

## License

This repository, including the shared contract/ material, is licensed under the
[Apache License, Version 2.0](LICENSE). Redistribution must carry the attribution in
[NOTICE](NOTICE).

## Verification

```bash
uv run --script contract/validate_schemas.py
uv run --script contract/archive/validate_archives.py
uv run --script contract/live/validate_live_transport.py
uv run --script contract/live/validate_capture_coach_live.py
uv run --script contract/live/generate_capture_coach_fixtures.py --check
uv run --script contract/archive/container/generate_fixtures.py --check
cd macos && swift build && swift test
```
