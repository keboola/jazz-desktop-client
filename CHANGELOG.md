# Changelog

## v0.28.1 — Recordings carry the Entra ID account (2026-12-16)

- **Recordings from an Entra-enrolled Windows device carry the Entra ID account name (#160).** The client sends the UPN of the signed-in Entra ID account as `enduser.id` and `service.instance.id` instead of the Windows login name, so the "My data" page of the Jazz server finds the recordings of the person. A device without Entra ID enrollment still sends the Windows login name. The first capture before the first Entra ID sign-in keeps the Windows login name; the next capture uses the account name.
- **Preparation for an anonymous recording mode (#160).** When the device policy sends `"recordingIdentity": {"mode": "anonymous"}`, the client labels recordings with a random ID per Windows profile, sends no `device.id` and hides the profile folder in application paths. No Jazz server sends this setting yet; until it does, the client works in the default mode.

## v0.28.0 — Czech and Slovak UI (2026-12-16)

- **The Windows client shows its UI in Czech, Slovak or English (#157).** The client selects the language from the policy value `Language` (`cs`, `sk`, `en`), then the user choice in Settings, then the Windows display language. A change applies after a restart. The client sends the selected language in the header `X-Jazz-Language`, so a server that supports it sends the consent texts in that language. The ADMX template has the new policy "Client language".
- **The Windows release MSI is signed (#158).** CI on `main` signs `JazzCapture.exe`, the Jazz libraries and the MSI with Keboola's Authenticode certificate. The release file is now `JazzCapture-<version>-win-x64.msi`; an `-unsigned` file is a development build. Promotion and release qualification accept only a valid signature. Clients up to 0.27.1 look only for the old file name and do not update to this release by themselves: install it again (see `docs/INTUNE_DEPLOYMENT.md`, section 15).
- **macOS gets the Windows fleet features (#152).** A configuration profile for `dev.jazz.capture` sets
  `EnrollmentServerUrl`, `EntraClientId` and `EntraApiId`; the Mac then gets its device bundle
  through Entra ID (MSAL with the Microsoft Enterprise SSO plug-in), asks for consent with the text
  from `GET /device/policy`, takes the recording mode, capture options, enforced exclusions and
  `update.auto` from that policy, masks secrets with `contract/secret-rules.json`, and delivers live
  like the Windows client. `build-pkg.sh` builds an Intune package; see
  `docs/INTUNE_DEPLOYMENT_MACOS.md`.

## v0.27.1 — Enrolled devices know their Area (2026-12-10)

v0.27.0 was tagged but not published. Its release qualification failed on the settings check of the upgrade test, so v0.27.1 is the first published release with the changes below.

- **The release upgrade test accepts the settings migration of the client (Windows, #154).** The client rewrites `settings.json` at start on purpose: it clears a persisted pause and keeps screenshots on. The test now compares the settings by content, and a managed policy value keeps the test host from recording on the CI machine.
- **Windows masks secrets in typed text, window titles and URLs (#148).** Before, only password fields, labels, e-mail addresses and digit runs were masked, so an API key or token typed into a normal field went out unchanged. The client now checks typed text, titles and URLs against the shared rules in `contract/secret-rules.json` and replaces a match with `[SECRET]`. Typed text is checked before digit runs are masked, so a token with a long number in it is still found.
- **A label can carry its finished state (#151).** When a label ends, the client asks what the finished state looks like. The text goes into the optional `labelEndState` field of the `label_end` event (at most 1000 characters) and into `endState` of the archive label.
- **The recording mode comes from the client policy (Windows, #128).** `client-policy.json` sets `continuous` (always on) or `session` (manual start and stop).
- **The Jazz server sends the operational settings in the device policy (Windows, #149).** Intune keeps only the install values (`EnrollmentServerUrl`, `EntraClientId`, `EntraApiId` or `EnrollmentCode`, and the offline fallbacks `RecordingMode` and `CaptureAtLaunch`). The device policy turns recording on or off, turns automatic updates on or off, adds excluded applications that the user cannot remove, enforces secret masking and sets the pause reminder. A missing field keeps the earlier behaviour, so older servers still work. The command center channel (`client-policy.json`, `JAZZ_COMMAND_CENTER_URL`, #129) is removed. The ADMX and ADML templates are in `windows/policies/`.
- **The device policy also sets capture options and offline retention (Windows, #150).** `capture.screenshots`, `capture.narration` and `capture.clipboard` turn these parts of capture off, and the Settings window shows them as locked. `offline.retentionHours` (1 to 168, default 48) replaces the 48-hour age limit of the event spool. The update check reads releases from this repository. A device with Entra ID enrollment no longer shows "The device credential expires soon" all the time.
- **Less disk and CPU load during recording (Windows).** Pointer gestures in the same window get at most one screenshot every 800 ms (#142). Finished journal files are merged during a recording (#143), and the journal is written at most once per second (#146), so a crash can lose at most the last second of events. The tray icon shows before crash recovery runs (#142).
- **An unreadable window AUMID no longer counts as "not excluded" (Windows, #145).** When the AUMID cannot be read and the denylist is not empty, the event gets no owner instead of a possibly excluded one.
- **The release MSI safety check refuses device bundles and secret files (#141).**

- **Windows records only when the company policy and the person allow it (#133).** The client reads
  the capture mode, the consent policy and the consent texts from `GET /device/policy` and builds none
  of them in. With no valid policy and none cached it records nothing and says "Not set up", or
  "Setup not finished" before the admin finishes the first run. An older client than
  `minClientVersion` records nothing and says "Update required". Under `per_person` the client shows
  the served text after checking its SHA-256, and records only after the person clicks "I agree". A
  new text version asks only people who agreed. Under `company_wide` it records without a prompt and
  shows the served notice once. A decline or withdrawal always stops recording. The icon menu has
  "Withdraw consent" and, after a decline or withdrawal, "Give consent again". A capture mode change
  never asks again; the served mode notice is shown once per notice version and mode. The person is
  the Entra tenant and object ID, or the qualified Windows user name plus the SID. The answer is
  kept per person and text version. A device without Entra ID uses the signed route: it enrolls once
  through `POST /device/enroll` with the per-tenant `EnrollmentCode` and its own P-256 request key
  (TPM through CNG when available, else a DPAPI-protected software key), then signs the policy
  fetch, the consent posts and the token renew. It needs `EnrollmentServerUrl` and `EnrollmentCode`
  in the managed policy or the installer preference until it is enrolled.
- **Windows gets its device bundle from Entra ID, and the MSI no longer carries one.** When
  `EnrollmentServerUrl`, `EntraClientId` and `EntraApiId` are set (managed policy, HKCU, or built into the
  executable from `Jazz.Version.props`), the client gets an
  access token for the signed-in user from the Windows account broker without a prompt, asks the
  Jazz server for a bundle bound to this user and machine, verifies it like a file bundle, and asks
  again 15 minutes before the credential ends. `build-msi.ps1` no longer embeds
  `windows/provisioning/device-bundle.json`, so no installer holds a Storage token or a stream URL.
- **A slow page no longer costs a browser its URLs for the rest of the day (Windows, #111).** One
  slow or failed page-URL or selection read used to stop that read for the whole browser process
  until the client restarted, which left about half of browser clicks without `document.url`. A
  failure now pauses only the affected top-level window (the selection read: the process) for 30
  seconds, doubling to at most 5 minutes while it keeps failing; after the pause one probe runs, and
  a read that completes in time clears the history. Other windows of the same browser keep their
  URLs. A read whose click already gave up is dropped before it reaches UI Automation, failed
  provider calls are told apart from "no page", and the backoff, the 256-key cap and the 30-minute
  idle retention live in the host settings. The per-click time budget is unchanged.
- **An application excluded in Settings is no longer recorded through its other identity
  (Windows).** A Windows application has two identities, a window's AUMID and its process's
  executable path, and different gestures were attributed through different ones. An app excluded
  by AUMID (what the picker stores for packaged and Chromium apps) still had its clicks, typing and
  clipboard recorded under its executable path; an app excluded by path still had its shortcuts and
  application switches recorded under its AUMID. Every gesture is now checked against both
  identities of the same owner and becomes an "application denylist" gap when either is excluded,
  with no screenshot taken. A click on a control another process hosts inside an excluded app's
  window is excluded too. Events of apps nobody excluded are attributed exactly as before.
- **Browser clicks get screenshots again (Windows).** A click is attributed to the executable of
  the process under the pointer, but the pre-capture owner check resolved the window by its AUMID
  first. Edge and Chrome publish an AUMID on their main windows, so the two never matched and
  almost every browser click was refused as an owner mismatch; only their AUMID-less file dialogs
  passed. The check now accepts a window when either its AUMID identity or its process identity
  equals the event owner (namespace and value), and still refuses another application's window.
  A window whose AUMID or executable path is on the application denylist is refused either way.
- **A token renewal can no longer undo a reconnect or a disconnect (macOS).** The renewed device
  token is written only if the Keychain still holds the credential the renewal started from and the
  renewer was not stopped meanwhile. A renewal that was in flight while a new enrollment was
  imported, or while the Mac was disconnected, is dropped instead of restoring the older enrollment
  or the removed credential (formal/token-renewal D1, D2).
- **An enrolled Mac asks the Data App for its process picker.** At capture start the Mac now calls
  `GET /api/device/recording-plan` on the Jazz origin it was enrolled against (derived from the
  enrollment's archive-ingest route, authenticated with the device token and `X-Jazz-Device-Id`,
  exactly like archive intents), and the ⌥⌘L label panel offers the enrolled Area's declared
  processes. The response (`device-recording-plan-v1`) is decoded tolerantly and bound to this
  device and company; a plan for anyone else is discarded. The Storage Files registry lookup
  (`jazz-area-registry` + `area:<id>`) stays as the fallback for pasted-token installs, for a Data
  App that does not serve the route yet (404), and whenever the route is unreachable. Every failure
  still ends in Explore mode, and the fetch never blocks capture.
- **Windows recordings land in their enrolled Area.** The tray host stamps the provisioned bundle's
  `areaId` as `area.id` on every record, narration included, instead of an empty string, so the
  processor files a Windows recording under its enrolled Area rather than General. The bundle
  carries no Area name, so `area.name` stays empty on Windows; the Windows process picker is later
  work.
- **Recordings now say which company and device they came from.** Every OTLP event record carries
  `company.id` and `device.id` from the signed enrollment scope (`""` when the Mac has no
  enrollment routing), and the capture span carries them when set. The session spool persists both,
  so a crash-recovered session still sends them. The processor uses `company.id` to file the
  resulting L4 under the right company instead of the default one, and `device.id` to find the
  person the device was enrolled for, instead of trusting the email typed into Settings. The
  conformance goldens, the macOS mapper and the Windows mapper change together. On Windows the tray
  host snapshots the provisioned bundle's company and device at capture start, and a staged
  narration clip keeps them in its sidecar, so a clip uploaded after a relaunch still carries them.
- **One manifest for the identifiers both repositories share.** `contract/identifiers.json` lists
  the Storage-File tags, OTLP service and scope, session attribute keys, schema-id base, web bridge
  names, `X-Jazz-*` headers and the recording-plan route, with the legacy `jasnost*` spellings
  readers still accept. The macOS constants move into `JazzCaptureCore` and parity tests on macOS
  and Windows pin them to the manifest; nothing on the wire changes.

### Upgrading from v0.25.0 or earlier

**macOS asks for its permissions and its enrollment again.** v0.26.0 moved the bundle identifier to
`dev.jazz.capture` and renamed the Keychain service, and nothing migrates the old ones. macOS keys
Accessibility and Screen Recording grants to the app's identity, so both must be granted again (the
app appears as a new entry in System Settings), and the token and enrollment stored under the old
Keychain service are not read, so the Mac must be enrolled (or its token pasted) again. Recordings
and spools under the old `~/.jasnost` directory are not migrated either — finalize or export
anything you still need before upgrading.

## v0.26.26 — Browser screenshots and document URL (2026-10-16)

- **Browser clicks get screenshots again.** Chrome/Edge window owner matching no longer refuses
  almost every browser click (`#99`).
- **documentURL keeps screen query keys** on every http(s) host; tokens, ids and GUIDs stay dropped.

## v0.26.6 — Windows live delivery, managed deployment and device provisioning (2026-09-14)

> v0.26.5 shipped on 2026-09-13 from an earlier state of this same section — it carried the tray-
> only launch, capture-at-launch without the tray UI, screenshot delivery and the durable event
> spool. Everything added since is in the entries below: the managed capture-at-launch policy and
> the MSI property that deploys it, narration audio delivery to Keboola Files, and the status
> window's delivery disclosure. The section was never split at release time, so this heading now
> covers both; the four merged pull requests are #85, #87, #89 and #90.

- Launch goes straight to the notification area with no window shown. The status window opens on
  demand from the tray's "Status and onboarding..." item, and its text now states whether this
  client is configured to start capturing at launch, rather than asserting it never does, and what
  is delivered once a device bundle is provisioned.
- **The status window now says what leaves this machine.** It states that a provisioned device
  bundle is the only condition for delivery to Keboola — there is no archive to confirm, and no
  other step — that what travels is the event record plus whichever of screenshots and narration
  audio are turned on, that sending continues in the background after a capture has ended, and that
  with no bundle nothing recorded is sent while local journals and archives are still written.
  Exclusions, dropped credential fields and masking are named as applying before anything is
  written down. The copy renders no endpoint, token or bundle identifier, and names no
  notification-area menu line, so it cannot rot the next time a delivery path is added.
- Capture-at-launch can now be turned on without opening the tray UI at all: a `--capture-at-launch`
  launch switch (process-scoped, never persisted) or a preset `settings.json` written before first
  launch, both resolving through the same startup decision as the tray checkbox, with an explicit
  user pause still suppressing either. See `windows/README.md` for the exact switch, the preset
  document, and the precedence between them.
- **Managed capture-at-launch policy.** The client reads a managed policy
  (`HKLM\Software\Policies\Keboola\Jazz\CaptureAtLaunch`) and an installer preference
  (`HKCU\Software\Keboola\Jazz\Policy\CaptureAtLaunch`), both ranked above the launch switch and the
  user's own tray setting. `1` enforces capture on; `0` or an absent value is "no opinion" and falls
  through to the next layer, so neither rank can enforce "off" — only a value that fails to parse
  does, and it renders as a plain-language misconfiguration notice rather than an organisational
  decision. An explicit user pause still beats a managed policy. See `windows/README.md`'s
  "Managed capture-at-launch policy" section for the full precedence table and both keys.
- **The per-user MSI now writes the installer preference (#60 slice 2).** A public property,
  `JAZZ_CAPTURE_AT_LAUNCH`, is remembered across repair and upgrade using the standard Windows
  Installer "remember a property" pattern — no custom actions, and the authoring writes the value
  as `REG_SZ`; an existing deployed value already stored as `REG_DWORD` (from Intune/ADMX) is
  remembered and written back as `REG_DWORD`, unchanged, and a value beginning with `#` is a
  confirmed edge case Windows Installer itself resolves to `REG_DWORD` (see
  `docs/INTUNE_DEPLOYMENT.md`). A plain install writes the `0` no-opinion default, identical to
  today's behaviour; `msiexec … JAZZ_CAPTURE_AT_LAUNCH=1` on a clean profile enforces capture on
  with no tray interaction. The property is a first-install deployment input, not a way to change
  an already-deployed value — see `docs/INTUNE_DEPLOYMENT.md` for the full Intune packaging and
  deployment reference, including that knowingly accepted limitation and the fact that the
  installer does not validate the property's value.

### Unsigned MVP device provisioning (Windows)

- **A device bundle can be provisioned without an enrollment service.** A narrow development path
  accepts the `enrollmentProfile: "mvp"` document emitted by
  `windows/Tools/make-device-bundle.py --profile mvp`, either as an ACL-restricted
  `%LOCALAPPDATA%\Jazz\provisioning\device-bundle.json` or pasted through the tray's "Provision
  device bundle..." command. This is not an Intune workflow and it does not enable signed
  enrollment or archive delivery.
- **The bundle is consumed, not kept.** Intake is bounded in size, refuses anything that is not a
  regular ACL-protected file, neutralizes the source once its credentials reach the protected
  store, and recovers a pending credential across a crash or a failed promotion rather than
  leaving a half-provisioned profile behind.
- **Provisioning never enables capture, and a bad bundle never stops it.** A missing or wrong MVP
  marker, a master token, a token-id or expiry mismatch, and an expired credential are all refused
  without stopping local capture.

### Prepare-early screenshot delivery to Keboola Files (Windows)

- **Prepare runs on the capture path; the upload runs later, in the background.** Every screenshot
  artifact now calls `POST /v2/storage/files/prepare` under a bounded budget before its event is
  emitted. A successful prepare stamps the returned Files id onto the event's `screenshot_id` and
  stages the exact bytes, plus the short-lived GCS federation parameters, for a background
  uploader. A failed or budget-exhausted prepare emits the event with no `screenshot_id` and stages
  nothing — the capture path never retries a prepare.
- **Delivery is eventual, not guaranteed.** The background uploader makes a bounded, jittered-backoff
  attempt at the GCS PUT. If every attempt is exhausted, the staged blob is dropped and the Files id
  from prepare is left permanently dangling — the remote record is never deleted and the event is
  never re-sent. This is an accepted outcome: the Jazz processor already tolerates a dangling
  `screenshot_id` by dropping a failed screenshot download and continuing, so a failed upload leaves
  a reference the processor treats as a missing screenshot rather than an error.
- **Staged bytes are deliberately not durable, across three accepted crash windows.** The staging
  area is wiped at every process launch, unlike the narration spool. A screenshot's bytes land here
  before its Files id is stamped onto the outgoing event and that event is emitted, and the
  background uploader is woken the moment staging succeeds — so a crash can land before staging
  completes (an unused Files allocation nothing will ever reference), after staging succeeds but
  before the event is emitted (the same unused allocation, or, if the upload already won the race,
  an orphan object in Keboola Files that no event references), or after the event is emitted (the
  familiar dangling `screenshot_id`, the only one of the three that leaves a trace an already-shipped
  event still names). All three are accepted, not bugs: a screenshot is cheap to lose, and none is
  fixed by a durable spool, a delivery-intent journal, startup reconciliation, or Files cleanup. The
  area is also bounded by both total size and age so an offline stretch cannot fill the disk, and the
  short-lived GCS federation credential is kept in memory only and never written to disk.
- **The archive still never carries a Files id.** Correlation from an archive back to a Files object
  runs entirely through the Files object's own tags, not through any field written into the archive.
- **The tray reports screenshot delivery on its own line, separate from streaming.** It shows staged,
  retrying, or uploading counts, and keeps reporting an "N undelivered" count after the queue drains
  whenever an upload was terminally abandoned, so the tray never claims a clean queue while a
  `screenshot_id` is dangling.
- **Live qualification passed.** A real screenshot reached Keboola Files and its event row carried
  the matching `screenshot_id`, confirmed by the maintainer with sanitized evidence held against
  issue #73. That proves the round trip; the retry, eviction and abandonment paths above are covered
  by tests rather than by that run.

### Durable event spool and OTLP delivery (Windows)

- **Provisioned events stream to the Data Stream OTLP endpoint.** Canonical OTLP-mapped events are
  posted to the configured capability URL plus `/v1/logs` once a device credential exists, against a
  verified and cached delivery target, with masking applied before anything reaches the spool.
- **Streaming is not capture truth.** An unreachable endpoint is a safe state: local-first
  journaling and archive writing continue untouched, and the tray reports the streaming state
  separately. This is the accepted Windows divergence recorded in ADR 0003 — there is no
  `liveCompatibility` switch, and confirmed whole-archive delivery remains declined.
- **Events are made durable before they are sent.** Every captured event's exact `/v1/logs` request
  body is written to a bounded, on-disk spool synchronously on the capture path, before the send is
  even attempted — replacing the non-durable `MvpStreamDispatcher`, whose own summary called it
  "bounded, ordered, non-durable" and which dropped events outright under backpressure and at
  process exit. A crash, a relaunch, a slow endpoint, or a missing/expired credential now delays
  delivery instead of destroying it. The spool is adopted, not wiped, at every launch — an OTLP body
  needs no credential to be re-sent, since the capability is the stream URL itself.
- **At-least-once, per-session FIFO, one POST per observation.** A *delivered* entry is deleted only
  after a 2xx (a terminal 400/422 also removes one, but that is a rejection: it is counted as
  undelivered, never retried and never replayed);
  a crash between the 2xx and the delete can replay one event as a byte-identical duplicate
  row, since the Jazz processor does not de-duplicate on `eventId` — accepted, and strictly better
  than the silent loss it replaces. The drain worker never delivers a later event of a session ahead
  of an earlier one of that same session still being retried.
- **No attempt budget for a retryable send failure.** Unlike a screenshot, an event is not a
  decoration on the record; a retryable failure retries indefinitely rather than being dropped after
  a fixed number of attempts. The entry leaves the spool only by succeeding, by a terminal 400/422
  classification, by failing its length/digest verification on read-back, or by the byte ceiling
  (32 MiB) or age bound (48 hours) below — and every one of those undelivered exits is counted.
- **Both bounds are deliberately small, and every eviction or refusal is counted.** A machine that
  records while unprovisioned — the ordinary case for a device bundle that has not arrived yet —
  will start discarding its oldest spooled activity once either bound is exceeded, well before a
  week has passed. That is the accepted trade for a small, bounded on-disk footprint on every
  deployed machine, not an oversight, and it is why every eviction *and* every admission refusal —
  unlike a screenshot refusal, which is not counted — is folded into the tray's sticky `N
  undelivered` tally.
- **The tray's `Streaming:` line replaces `"backpressure; events dropped"`** with six states that
  never carry the tray's `!` error prefix: `not provisioned`, `up to date`, `sending N`, `retrying
  N`, `N undelivered` (sticky), and `spool unavailable; events not delivered` — the last is
  deliberately distinguishable from a missing credential, unlike the identical screenshot staging
  failure mode, because a null event spool means events are silently discarded.
- **Shutdown no longer drains anything for events.** Every spooled event's bytes are already durable
  by the time the capture path's write returned, so there is nothing left to flush at exit.

### Narration audio delivery to Keboola Files (Windows)

- **Narration clips now reach Keboola Files, and `audio_file_id` is finally a Files id.** Previously
  `CaptureEngine` gated artifact delivery on `Kind == "screenshot"`, so narration audio never reached
  the Files API at all, and every narration row this client ever emitted carried the archive's
  journal artifact id in `audio_file_id` — a column a reader takes for a Files id. This is a
  wrong-value fix, not a mapping change: `OtlpMapper`/`Otlp` are untouched.
- **Upload-then-emit, the deliberate inverse of screenshot delivery's prepare-early ordering.** A
  narration event carries no `eventId`/`sequence` on the wire, so it cannot mean anything before its
  own upload resolves. The host now takes durable custody of a sealed clip and its projected event
  at capture time and withholds the event from delivery until an upload to Keboola Files returns a
  Files id or terminally fails — never blocking or delaying capture itself, which journals the clip
  exactly as before. The engine never drops an event nobody took: a declined or failed custody
  attempt still emits the event immediately, with `AudioFileId` null.
- **A durable blob-plus-sidecar pair per clip**, adopted (not wiped) at every launch, modelled on the
  event spool: the blob is written first, the sidecar second and atomically as the commit marker,
  carrying everything needed to rebuild the event later (including the session's `traceId`/`spanId`,
  minted fresh in memory and persisted nowhere else). Bounded at 64 MiB per clip (admitting a real
  maximal 30-minute, 16 kHz mono recording) and 512 MiB / 48 hours for the whole spool — the same
  48-hour window as the event spool, so a narration row is never emitted long after the labelled
  activity around it has already aged out.
- **A durable `filesId` stamp is the upload's actual commit point**, rewriting only the sidecar,
  never the blob, so a crash before the event is finally spooled re-enters directly at that step —
  at most one duplicate row, never a second upload or a second Files id.
- **Unlike screenshot delivery, a dangling Files allocation is deleted, not left dangling** — because
  the event has not gone out yet when an upload fails, so the allocation references nothing.
- **Terminal upload failure still emits the row, with an empty `audio_file_id`.** A 400 from prepare
  or the PUT, or bytes that no longer match the sidecar, remove the pair, but the row is spooled
  first, before removal, with `AudioFileId` null (projected as `""`). On the wire the column now has
  exactly two meanings: a valid Files id means the audio is in Files; an empty value means the audio
  was recorded and could not be delivered. It is never a wrong id pointing at something that does not
  exist in Files. The audio itself is never lost: it remains in the local archive and the journal.
- **A fourth, independently visible tray line, `Narration:`**, hiding itself when narration is off
  and nothing is staged or abandoned, so a profile that never records audio sees no new noise:
  `not provisioned`, `up to date`, `uploading N`, `retrying N`, `N undelivered` (sticky), and `spool
  unavailable; narration not delivered`. None of these carries the tray's `!` error prefix.
- **No drain at shutdown**, for the same reason the event spool has none: every staged pair, and
  every stamped Files id, is already durable by the time it was written.

### Recovery and orderly shutdown (Windows)

- **An interrupted journal is recovered before the host starts.** A capture cut short by a crash,
  a sign-out, or an installer-driven restart is reconciled at launch rather than abandoned, and an
  unreadable journal root is isolated instead of failing the whole startup.
- **Quitting from the tray completes the capture exactly once.** Maintenance shutdown stops
  producers, drains admitted work and commits the journal through one idempotent controller. It
  never implicitly confirms, finalizes, exports or enqueues, and a timeout or failed drain
  preserves the journal and fails closed.

## v0.26.4 — Windows first-run discovery (2026-09-10)

- First launch presents status/onboarding but never starts capture.
- A SID-scoped singleton and activation-only pipe route a second launch to the existing UI.
- MSI, executable and archive producer share one version source; candidates include a checksum and manifest.
- Update discovery is bounded, throttled, informational-only, and limited to newer public GitHub releases.

## v0.26.3 — Rollback-safe Windows upgrades (2026-09-09)

- **Major upgrades are transactional.** Both MSI authorings place removal of the previous product
  after `InstallInitialize`; generated-table verifiers enforce the rollback boundary and reject
  every release package containing a test-only failure hook.
- **Installer maintenance commits locally without fabricating consent.** Restart Manager shutdown
  stops admission, performs a bounded drain, and commits a recording journal without confirmation,
  finalization, export, delivery enqueue, or review UI. A failed drain refuses replacement.
- **Rollback is exercised, not inferred.** A separate test product family builds N, changed
  same-version, N+1, and deliberately failing N+1 packages. Clean CI proves exact repair, newer
  upgrade, downgrade rejection, restoration after failure, recovery upgrade, data preservation,
  and scoped cleanup with privacy-safe evidence.
- **Changed same-version bytes remain unsupported.** CI records Windows Installer's observed result
  but release policy requires a version bump and immutable assets. Draft and published release
  qualification upgrades the exact v0.26.2 bytes to the exact v0.26.3 candidate bytes.

## v0.26.2 — Windows installer qualification (2026-09-09)

- **The MSI is installed before CI is allowed to publish it.** A clean Windows runner now installs
  the exact built package, verifies its registration, payload, Run entry and Start Menu shortcut,
  launches the installed executable, repairs from the same bytes, and uninstalls it. Settings,
  capture and queue sentinels must remain byte-identical throughout.
- **Qualification refuses a profile that already belongs to a person.** The lifecycle runner has an
  explicit mutation switch, but it cannot override detection of an existing Jazz product, process,
  install directory, startup entry, shortcut or data root. Cleanup is limited to the candidate
  ProductCode, the exact PID the runner launched, and byte-identical harness sentinels.
- **Evidence is designed to be publishable.** JSON, Markdown and sanitized MSI logs identify the
  commit and exact unsigned package without retaining usernames, machine names, SIDs, profile
  paths, capture contents or secrets. CI process survival is explicitly not tray/UI evidence.
- **Draft and published assets can be qualified without rebuilding.** A manually dispatched clean
  Windows workflow downloads one immutable release asset, checks its release target and SHA-256,
  and runs the same lifecycle. The draft and public runs must use byte-identical MSI content.
- **Interactive limits stay visible.** Tray behavior, real capture/review, microphone policy,
  multiple profiles, scaling, displays, elevated targets, secure desktop and unsigned SmartScreen
  behavior remain explicit manual rows. Upgrade/rollback belongs to #40; first-run and
  single-instance UX belongs to #42. ARM64 remains unqualified.

## v0.26.1 — Windows capture reliability (2026-09-09)

### Installing the Windows client

- **A per-user MSI, no administrator required.** The Windows client installs under
  `%LOCALAPPDATA%\Jazz` and registers itself to start at login. A capture client that demands
  administrator rights to install is a capture client nobody installs.
- **Uninstalling removes the program and nothing else.** Recordings, queued archives and settings
  are the user's evidence, so they live beside the installed payload rather than under it, and the
  uninstaller is authored to remove only what it put there. CI asserts that on every build against
  the finished package, not against the intent.
- **The installer is unsigned.** There is no code-signing certificate yet, so Windows SmartScreen
  will warn on first run and the warning has to be dismissed by hand. The build command is
  documented in [README.md](README.md).

### Screenshots on Windows

- **A picture of every completed click, drag and right-click.** The Windows client now captures the
  focused window of the application the action was attributed to, as JPEG, with the cursor left out.
  Nothing else takes a picture: a keystroke, an application switch or a session boundary has no
  visual evidence worth the privacy cost. A drag is photographed where it ended, because that is
  where the user put the thing they were dragging, even though the accessibility evidence still
  describes where it started.
- **The frame is dated as an interval, not an instant.** A screenshot finishes some measurable time
  after it was asked for, so every one of them records when it was requested, when it completed, and
  how long that took on a monotonic clock — and is marked partial with that duration as its timing
  error. A wall-clock step during acquisition cannot make a frame appear to arrive before it was
  requested.
- **Pixels that cannot be accounted for are never kept.** If the window belongs to a different
  application than the event does, or no window of that application contains the target, no image is
  produced at all. Unlike macOS, the Windows client has no whole-screen fallback: Windows offers no
  way to keep a denylisted application out of a full-screen grab, so falling back would mean
  photographing the password manager the capture policy promised never to record.
- **A failed screenshot never costs the event.** The click still reaches the archive, marked as
  having no picture, and the screen capture capability is recorded as unavailable until a later
  frame succeeds — so a reader can tell an action nobody photographed from an action that never
  happened.
- **Screenshots are on by default and can be turned off from the tray.** The change applies to the
  next recording, because the capture policy an archive declares is frozen before the first event.
- **The screenshot choice survives a restart.** Turning screenshots off or back on writes the same
  atomic settings document as the other capture preferences. Existing settings files remain valid
  and acquire the documented default only for the key they predate.

### Think-aloud narration on Windows

- **The microphone records inside a label and nowhere else.** Declaring what you are working on
  starts a clip; ending the label seals it. There is no session-long recording and no way to ask for
  one, so a recording always belongs to a task you named — which is what makes it reviewable — and
  someone who never declares a label never has their microphone opened at all.
- **Narration is off until you turn it on, from the tray or from Settings, and then it stays on.**
  It defaults off where the macOS client defaults on, because macOS puts up its own microphone
  consent dialog on the first recording and Windows does not: microphone access to desktop apps is
  granted once, globally, in the privacy pane, so on Windows the client itself has to be the place
  the question gets asked. Once you have answered, the answer is remembered. Like screenshots, a
  change applies to the next recording rather than the one in progress.
- **While a clip is running the tray says so.** The open-label line reads `MIC - Label: ...` for
  exactly as long as the microphone is live, and it reports what the recorder actually achieved
  rather than what the setting asked for — so a refused microphone never leaves an indicator lit.
- **A refused microphone and a broken one are different facts.** If Windows privacy settings deny
  access, the archive records a denial; if the device fails, it records a failure; either way the
  label brackets an explicit gap saying the audio is missing and why, instead of silence a reader
  would have to guess about.
- **Clips are 16 kHz mono WAV, and pauses take up their real time.** Silence inside a clip is
  recorded as silence rather than skipped, so the audio stays aligned with the events around it. A
  clip is capped at half an hour of audio, so a label left open over lunch stops the recorder rather
  than the disk.

### Review decisions on Windows

- **A Windows archive now says whether it was reviewed, and by whom.** Confirming a capture writes
  the decision into the archive itself, as the same append-only assertion the macOS client and the
  contract validator already understand, sealed under the archive's inventory and content digest.
  Until now the decision went into a private file beside the archive that nothing else could read,
  so a confirmed capture and one nobody had looked at were indistinguishable to every reader
  downstream. That file is gone.
- **Rejecting still queues nothing, and now leaves a record.** A refused capture is never finalized,
  so its decision — with the reason you gave, or "Rejected during local review" when you gave none —
  is kept beside the evidence in the same format an accepted archive carries. The recording itself is
  retained: rejection is a decision about delivery, not an erasure.
- **You can file a correction without accepting or refusing.** A correction is an overlay claiming a
  different reading; the observation it disagrees with comes out of the archive exactly as it was
  captured. Confirming afterwards supersedes the correction, and the archive carries the whole chain
  so a reader can see what was decided in what order.
- **Correcting an already-exported archive is refused rather than faked.** On macOS that operation
  forks a new immutable revision with its own identity; the Windows client cannot do that yet, so it
  says so instead of recording a correction nothing downstream could act on. Record a corrected
  capture instead.

## v0.26.0 — A Windows client, and the product is called Jazz everywhere (2026-08-11)

Two changes: Windows work can now be recorded with the same evidence guarantees as macOS work, and
the last traces of the pre-rename name are gone from the code.

### Capture on Windows

- **A native .NET 8 tray client.** Clicks, drags, right-clicks, scrolls, typed text and clipboard
  actions are recorded with the semantic target of each action — which control, in which window, in
  which application — resolved through UI Automation. Sessions start and stop from the tray icon,
  and the review window confirms or rejects the result.
- **Indistinguishable at the contract boundary.** The Windows engine reproduces every OTLP
  conformance golden byte for byte and finalizes a `.jazz-archive` that passes the same validator as
  a macOS recording. Two runs of the same capture differ only in the identities they mint.
- **The same local-first promise.** Observations reach a crash-safe journal before any asynchronous
  work begins, a producer that never finishes becomes an explicit gap rather than a silent hole, and
  killing the client mid-recording loses nothing that was already admitted. Nothing leaves the
  machine: this client has no network code at all.
- **Absent modalities are recorded, not hidden.** Screenshots and narration are not captured in this
  release. Rather than omitting them quietly, each is written into the archive as an explicit
  capability observation, so a reader can tell the difference between "nothing happened" and "this
  client could not see it".

### The name

- **Jasnost is gone from the code.** Swift and .NET module names, the macOS bundle identifier and
  Keychain service, local spool paths, the schema `$id` URIs, and the OTLP service and scope names
  all carry the product name now. The `keboola/jasnost` server repository keeps its own name and is
  still referenced by it.

### Under the hood

- Every archive, live and container fixture was regenerated so the committed digests match the
  renamed payload schema URIs. The canonical container golden shrinks from 25072 to 25045 bytes.
- CI gains a Windows job: the portable engine is tested and the tray host is compiled on
  `windows-latest`, alongside the existing contract and macOS gates.

### Upgrading from v0.25.0

**The macOS bundle identifier moved to `dev.jazz.capture`.** macOS keys Accessibility and Screen
Recording grants to the app's identity, so both must be granted again after upgrading; the app
appears as a new entry in System Settings. Recordings and spools under the old `~/.jasnost`
directory are not migrated — finalize or export anything you still need before upgrading.

**The contract identifiers changed, so the processor must be updated in lockstep.** Archives from
this release declare `https://jazz.dev/schema/…` payload schemas and project OTLP under the
`jazz-capture` service name. A processor pinned to the v0.25.0 contract will reject them.

**The Windows client is a preview.** There is no installer, no code signing, no upload delivery and
no enrollment yet: it records, reviews and exports a `.jazz-archive` locally. Those remain tracked
by [issue #18](https://github.com/keboola/jazz-desktop-client/issues/18).

## v0.25.0 — Local-first Jazz Archive and Capture Coach (2026-07-29)

This release changes the desktop client from a network-oriented event sender into an offline-first
process evidence recorder. Nothing leaves your Mac until you have looked at it and said yes.

### The shift: record, review, then send

- **Your recording is yours until you confirm it.** Clicks, labels, narration, screenshots,
  capability changes, provenance and explicit gaps are committed to a durable local journal first.
  You review the result, and only then is one deterministic `.jazz-archive` finalized and queued for
  upload. Rejecting a recording never creates a server upload.
- **One file, verifiable anywhere.** A confirmed capture becomes a single package whose content
  digest, byte length and exact bytes survive retries, restarts and transfer between machines.
  UUIDv7-based identities for archives, captures, streams, observations, artifacts, labels and
  upload operations make a package safe to share without collisions.
- **Confirmed upload is the default.** The previous live streaming mode remains available as an
  explicit `liveCompatibility` setting; it projects the same canonical identities, artifacts and
  commit while the archive stays the source of truth.

### New in v0.25.0

- **Capture Coach.** While you record, Jazz can prompt for the things a reader will need later —
  the purpose of a step, the decision rule, the expected result, what happens on an exception.
  Prompts and answers are journaled as auditable evidence. Coach can never block capture, stop or
  confirmation, and its live channel is opt-in and off by default.
- **Richer interaction evidence.** Text selection, clipboard payloads, double-click versus two
  single clicks, drag ranges, and the real page URL when an application exposes it. Browser
  accessibility enrichment now accepts a richer focused target only when it actually covers the
  physical click, so a click on a list row is no longer attributed to whatever field has focus.
- **Signed, device-bound enrollment.** Enrollment bundles are verified as flattened Ed25519 JWS
  against a code-signed issuer, and redeemed with a Secure Enclave key so the credential is sealed
  to this Mac. Rollback, reused bundle ids and authority substitution fail closed before any
  token-bearing network call.
- **Evidence playback and guided replay.** Replay a recording to understand it, or hand a reviewed
  process to another enrolled Mac. Guided replay assists a human with evidence and semantic
  locators; it never treats raw screen coordinates as cross-machine authority.
- **Interruptions stay visible.** Reopening a process label creates a separate evidence interval
  linked by validated lineage rather than silently resuming, and capability observations now
  distinguish a denied permission from temporary OS suppression and from source failure.
- **Fail closed instead of quietly incomplete.** Capture refuses to start a screenshot-enabled
  session until Screen Recording is active, and review diagnostics name the missing permission
  rather than producing a promised-but-empty visual modality. A journal write failure stops capture
  immediately and leaves the durable prefix for relaunch recovery, instead of letting the menu bar
  keep counting interactions that are no longer being recorded.

### Under the hood

- The capture journal is now a write-ahead log with checkpoints. Per-observation cost is constant
  regardless of how long you record; a 30-minute session no longer pays quadratic re-hashing.
- The upload queue lists without re-hashing every queued package, retries with bounded jittered
  backoff, and one damaged package no longer hides unrelated deliveries.
- New `JazzCaptureTests` target covering the executable layer, alongside the existing core and
  enrollment suites.

### Upgrading from v0.24.0

Delivery now defaults to **confirmed archive**: recordings wait for your review instead of
streaming as they happen. If you depend on the previous behaviour, switch Delivery to
`liveCompatibility` in Settings. Existing spools are left untouched and are not re-sent.

Screen Recording is now required to start a session with screenshots enabled. Grant it in
Settings → Permissions and use **Quit & Reopen** — macOS applies the grant only to a fresh launch.

## v0.24.0 — Jazz Desktop Client gets its own home (2026-07-22)

This is the first release from the standalone
[`keboola/jazz-desktop-client`](https://github.com/keboola/jazz-desktop-client) repository. It
continues the Jazz version line after `v0.23.0`, previously released from the
[`keboola/jasnost`](https://github.com/keboola/jasnost) monorepo.

### What the desktop client can do today

- **Capture real desktop work on macOS.** The native menu-bar app records clicks, right-clicks,
  scrolling, app and window changes, clipboard actions, and redacted typing. Accessibility
  metadata adds the semantic target of an action: the app, window, control role, label, value,
  and on-screen position.
- **Add visual and spoken context.** Jazz can capture focused-window screenshots and narration.
  Process-mapping sessions use bracketed activity labels, while BDM workshops combine a floating
  interview panel, dense screenshots, narration, and adaptive follow-up questions from the Jazz
  review app with a built-in scripted fallback.
- **Connect recordings to the business context.** Sessions distinguish process mapping from BDM
  workshops. Area registries can turn free-form labels into guided process selection and stamp
  stable process identifiers onto captured events and narration.
- **Keep data durable and send it directly to Keboola.** Events are written to an on-disk spool
  before delivery as OTLP/JSON; narration has its own durable spool. Network failures and restarts
  retain pending data. Events go directly to the configured Keboola Data Stream and screenshots
  and audio go directly to Keboola Files—there is no local bridge or helper service.
- **Protect credentials and sensitive data.** Capture starts only with explicit user consent,
  excluded apps are never recorded, secure fields are always masked, and typed text is redacted
  before upload. Device tokens and stream endpoints live in the macOS Keychain and never in Git,
  command-line arguments, or UserDefaults.
- **Review and reuse sessions.** The app has a local session browser with upload status and labels,
  embeds the hosted Jazz review app, supports visible and interruptible replay, and checks GitHub
  Releases daily for newer versions.

### New in v0.24.0

- Added one-time, per-device enrollment bundles issued by the Jazz Data App.
- Verify each bundle against its exact canonical Keboola stack, including dedicated
  `.keboola.cloud` stacks, and remember that stack for reconnects.
- Reject master tokens in both enrollment bundles and the advanced existing-credentials flow.
- Require an already provisioned, sink-backed OTLP endpoint. Stream source and sink provisioning
  now stays server-side, so the desktop client cannot create a source that silently drops data.
- Moved the native client and its language-neutral schemas, OTLP mappings, and conformance fixtures
  into this dedicated repository. The shared contract is ready for a future Windows client while
  platform APIs remain isolated in the macOS implementation.

### Requirements

- macOS 14 or newer
- Accessibility permission for capture
- Screen Recording permission for screenshots
- Microphone permission only when narration is enabled
- A device enrollment bundle generated by a Jazz administrator
