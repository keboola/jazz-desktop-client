# AGENTS.md

## Scope

This repository owns native desktop capture clients and their cross-platform capture contract.
`macos/` is Swift 6 and `windows/` is a .NET 8 tray application. Keep platform UI and OS APIs out
of portable contract material.

Before changing `windows/`, read and follow the **Windows implementation guardrails** in
[`windows/README.md`](windows/README.md). They are a required pre-review checklist for agents and
contributors, especially for installer, lifecycle-test, evidence, workflow, and release changes.

## Non-negotiable rules

- contract/ is shared by every capture agent and the Jazz processor. A change to an emitted
  event or its OTLP mapping must update the schema, golden fixtures, Swift runner, and processor
  mirror in the same coordinated change.
- Keep JazzCaptureCore pure Foundation and fully unit-testable. TCC APIs belong only in the
  executable target.
- The default capture path is local-first: canonical observations and artifacts are committed to a
  Jazz Archive without network dependency. Only explicit archive-level confirmation may finalize
  and enqueue one immutable `.jazz-archive`; rejection never queues delivery.
- `liveCompatibility` is an explicit migration policy. When enabled, OTLP and Keboola Files are
  projections of the same canonical IDs and CaptureCommit, never independent capture truth.
- On macOS, Entra ID enrollment selects `liveCompatibility`, and a configuration profile may set
  `DeliveryPolicy` to `live` or `archive`. A Mac without either keeps `confirmedArchive`. See
  [ADR 0003 § macOS with Entra ID enrollment](docs/adr/0003-confirmed-archive-delivery.md#macos-with-entra-id-enrollment).
- **Windows exception (accepted, not a defect):** `windows/` diverges from both rules above. There
  is no `liveCompatibility` switch there; Data Stream OTLP and Keboola Files run live, independent
  of archive confirmation, whenever a device credential is provisioned, and confirmed whole-archive
  delivery is declined. Local-first journaling and archive writing are unaffected. See [ADR 0003 §
  Windows](docs/adr/0003-confirmed-archive-delivery.md#windows).
- Whole-archive delivery has its own durable queue and preserves archive ID, content digest, exact
  ZIP SHA-256, length, and bytes across retries/relaunches. Do not introduce a local bridge or
  local service.
- Secrets never enter Git or command-line arguments. Tokens and stream endpoints live in the
  Keychain on macOS and in a current-user DPAPI store on Windows; events are masked before being
  queued or uploaded.
- Archive journals and all delivery spools are durability mechanisms. A network failure, expired
  credential, cancellation, rejection, or quarantine must retain canonical local data.
- A user- or fleet-visible change lands on both clients or is recorded in
  `contract/features/features.json` in the same pull request (`planned` with its gap on the other
  client, or `accepted-divergence` with an ADR). See
  [ADR 0005](docs/adr/0005-platform-parity.md).

## Pull requests

- Devin Review runs on every pull request; wait for it to finish before merging. Resolve each
  actionable finding or explain in the pull request why no change is needed. After changes that
  materially affect what it reviewed, wait for a fresh Devin review of the new head. (GitHub
  Copilot code review is not available on this repository.)

## Verification

Run every contract validator, then from macos/ run `swift build && swift test`:

```bash
uv run --script contract/validate_schemas.py
uv run --script contract/archive/validate_archives.py
uv run --script contract/live/validate_live_transport.py
uv run --script contract/live/validate_capture_coach_live.py
uv run --script contract/live/generate_capture_coach_fixtures.py --check
uv run --script contract/archive/container/generate_fixtures.py --check
uv run --script contract/windows-client-policy/validate_client_policy.py
uv run --script contract/features/validate_features.py
cd macos && swift build && swift test
```

This list must stay identical to the `contract` job in `.github/workflows/ci.yml` and to the
Validation section of `contract/README.md`.

Each contract validator declares its own dependencies in a PEP 723 header and is pinned by the
`.py.lock` file beside it. Change a dependency by editing the header and re-running
`uv lock --script <path>`; never hand-edit a lock.
