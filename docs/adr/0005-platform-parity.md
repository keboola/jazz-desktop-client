# ADR 0005 — Feature parity between the desktop clients is enforced by the repository

- **Status:** Accepted
- **Date:** 2026-12-31
- **Relates to:** [ADR 0003](0003-confirmed-archive-delivery.md)

## Context

The macOS (Swift) and Windows (.NET) clients are built from one repository, and CI builds both on
every push. Parity has still drifted, in both directions:

- After the macOS parity pass (#152), Windows shipped UI localization (#157) and recording identity
  (#160) with no macOS counterpart.
- macOS parses `pauseReminderMinutes`, `voiceConsentEpoch`, `offline.retentionHours` and
  `commandCenterUrl` from the device policy, but the app never acts on them. The code looks done;
  the feature is not.
- Only the Windows MSI is signed, promoted and released. The macOS `.pkg` exists only as an
  unsigned CI artifact, so `UpdateChecker` on macOS points at releases that contain nothing for it.
- Guided execution, the capture coach and the BDM workshop exist only on macOS.

Nothing in the repository records which capabilities a client is expected to have, so none of
this fails a check. Drift is found by users.

A shared cross-platform core was considered and rejected: the clients are deliberately native, and
the shared contract already works where it is used (`contract/secret-rules.json`, the OTLP
conformance goldens, `identifiers.json`).

## Decision

Parity is a contract artifact, checked like every other one.

1. **Feature ledger.** `contract/features/features.json` lists every user- or fleet-visible
   capability and its status per client: `shipped`, `partial`, `planned`, `not-applicable`, or
   `accepted-divergence`.
   - `shipped` and `partial` name evidence paths, which must exist.
   - `partial` and `planned` state the gap.
   - `accepted-divergence` links an ADR (for example the Windows delivery exception in ADR 0003).
   - `not-applicable` states why the capability cannot exist on that OS.

   `contract/features/validate_features.py` validates it in the `contract` CI job and prints the
   parity debt.
2. **Pull request gate.** A change that adds or alters a user-visible capability on one client
   updates the ledger in the same pull request: either both clients ship it, or the other client
   gets a `planned` entry with its gap. A `feat` pull request that leaves the ledger untouched fails.
3. **Shared behavior vectors.** Pure decisions — effective recording mode, consent evaluation,
   device-policy operations, the application denylist, recording identity, command center URL —
   move to input/expected-output vectors under `contract/behavior/`. Both cores run every vector
   file; an area with no runner on one client fails validation. A rule changed on one side then
   fails the other side's tests.
4. **Generated shared surfaces.** UI strings (`contract/l10n/`) and managed-setting keys (one
   schema generating the ADMX/ADML, the `.mobileconfig` example and both clients' key constants)
   are generated, with `--check` modes in CI.
5. **One release, both clients.** A release promotes the signed MSI and a signed, notarized
   macOS `.pkg` from the same CI run, or nothing. Each client's updater selects only its own asset.
6. **Release gate on debt.** A release tag is refused while the ledger has parity debt older than
   an agreed age, unless an ADR accepts the divergence.

Steps land in that order; each is one pull request with a check that can fail.

## Consequences

- Drift becomes visible as a line in CI output and a diff in review, not a user report.
- A one-platform feature is still allowed, but it is recorded with its gap and has to be paid
  down or explicitly accepted.
- Step 5 needs an Apple Developer ID Installer certificate and notarization credentials in the
  `release` environment.
- Behavior vectors cover only pure core logic. UI and OS integration still rely on the real-machine
  qualification in `docs/REAL_MAC_QUALIFICATION.md` and `docs/REAL_WINDOWS_QUALIFICATION.md`.
