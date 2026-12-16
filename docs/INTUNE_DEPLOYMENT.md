# Intune deployment (Windows)

This is the deployment reference for the per-user Jazz Capture MSI, packaged as an Intune Win32
app. It complements [`windows/README.md`](../windows/README.md), which documents every way to
configure capture-at-launch and the full precedence between them; this document is about
*deploying the MSI itself* and the public property it consumes (#60 slice 2).

## 1. What this deploys

The per-user Jazz Capture MSI, plus, optionally, these public properties:

- `JAZZ_CAPTURE_AT_LAUNCH` — capture-at-launch installer preference (#60 slice 2).

Setting `JAZZ_CAPTURE_AT_LAUNCH` to `1` enforces capture-at-launch **on a clean profile with no
existing deployed value** (the common Intune first-install case); omitting it leaves the client's
own precedence ladder to decide. On a profile that already has a value — from an earlier install of
this same package — the property is not a way to change it; see section 11 below. See
[Managed capture-at-launch policy](../windows/README.md#managed-capture-at-launch-policy) in
`windows/README.md` for the full precedence table (`managed policy > installer preference >
launch switch > user setting`) — it is not repeated here.

## 2. Packaging

Build the `.intunewin` wrapper with Microsoft's `IntuneWinAppUtil.exe`:

```text
IntuneWinAppUtil.exe -c <folder containing the MSI> -s JazzCapture-<version>-win-x64.msi -o <output folder>
```

**This repository does not build the `.intunewin` file.** `IntuneWinAppUtil.exe` is closed-source
and is not obtainable on a GitHub-hosted runner, and this repository's own rule — stated at
`.github/workflows/ci.yml`'s promotion job — is that an unverified build script is worse than none.
Run the packaging tool yourself, against the exact signed/verified MSI triplet a release produces
(`JazzCapture-<version>-win-x64.msi`, `.sha256`, `.manifest.json`); never rebuild the MSI
to "match" a packaging step.

### Verify the MSI before you package it

Each release publishes a `.sha256` file next to the MSI. Compare the hash of your download with it:

```powershell
(Get-FileHash -Algorithm SHA256 .\JazzCapture-<version>-win-x64.msi).Hash
Get-Content .\JazzCapture-<version>-win-x64.msi.sha256
```

The two hash values must be equal (ignore upper and lower case). If they differ, do not deploy the MSI.

## 3. Install behavior: User

The package is per-user (`Package.wxs`'s `Scope="perUser"`, asserted by `Verify-Msi.ps1`). In
Intune, **both** of the following must be set - they are independent settings, and getting either
one wrong silently installs the package into the wrong account's profile:

- **Assignment:** target the app at a **user** (or user group), never a **device**.
- **Install behavior** (the Win32 app's own Program setting, separate from assignment targeting):
  set it to **User**, never **System**. A user-targeted assignment does **not** imply
  `Install behavior: User` - Intune lets the two disagree, and `Install behavior: System` runs the
  installer as SYSTEM regardless of who the app is assigned to.

**Getting either one wrong is the single most likely deployment mistake.** Windows Installer runs a
per-user package in the context of whichever account actually processes the assignment; a
device-targeted assignment, or a user-targeted one left at `Install behavior: System`, is processed
by the SYSTEM account, so the package installs into SYSTEM's own profile and writes the installer
preference under SYSTEM's own
HKCU — not the signed-in user's — which is never what anyone deploying this package wants. Assign
this app to **users** (or user groups), not to devices, or the install will not behave as
documented here.

## 4. Install command

```text
msiexec.exe /i "JazzCapture-<version>-win-x64.msi" /qn /norestart JAZZ_CAPTURE_AT_LAUNCH=1
```

Omit `JAZZ_CAPTURE_AT_LAUNCH` entirely for the default, no-opinion install — the user's own
Settings checkbox (or a preset `settings.json`, or the `--capture-at-launch` launch switch) then
decides, exactly as it does today.

### What Intune holds, and what the Jazz server holds

Intune holds only the values that install and enrolment need:

- `EnrollmentServerUrl`, `EntraClientId` and `EntraApiId` for machines joined to Entra ID, or `EnrollmentCode` for PCs without Entra ID.
- The offline fallbacks `RecordingMode` and `CaptureAtLaunch`. They apply only until the client has received a device policy from the Jazz server.
- The client UI language `Language` (`cs`, `sk` or `en`). See "Client language (`Language`)" below.

Everything else comes from the Jazz server in the device policy. The project person changes it in the Jazz web app, and customer IT does not need to do anything. The device policy sets:

- recording mode (continuous or session) and capture on or off, per company, department or person
- automatic client updates on or off (company level)
- the excluded apps the user cannot remove, and forced secret masking
- the pause reminder
- screenshots, voice narration and clipboard text on or off (company level)
- how long undelivered events stay on the machine (company level)
- the address of the Jazz web app (company level)

The device policy wins over the registry for every one of these values.

### Retired: command center URL (`JAZZ_COMMAND_CENTER_URL`)

The `CommandCenterUrl` value, the `JAZZ_COMMAND_CENTER_URL` MSI property and the `client-policy.json` feed are retired. The client does not read them and does not fetch `client-policy.json`. If the registry still holds a `CommandCenterUrl` value, the client ignores it and writes one line to its trace output. The address of the Jazz web app now comes from the device policy (`commandCenterUrl`). Do not set the property in new deployments. Existing values are harmless and can stay until the next clean-up.

### Device bundle from Entra ID (`EnrollmentServerUrl`, `EntraClientId`, `EntraApiId`)

On a machine that is joined (or hybrid joined) to Microsoft Entra ID, the client gets its device
bundle from the Jazz server without a file or a person. Windows issues an access token for the
signed-in user through the account broker (WAM), the server checks the token's tenant, and it
returns a bundle for this user and this machine. The client verifies the bundle the same way as a
file bundle before it stores it, and it asks for a new bundle 15 minutes before the credential
ends. Because of this renewal, the tray says "The device credential expires soon." only when less
than 15 minutes remain, which means the renewal is late. Without Entra ID enrollment settings
nothing renews the credential, and the tray says it 7 days before the credential ends.

The client reads the three values as one set, from the first location that has them:

1. `HKLM\Software\Policies\Keboola\Jazz\EnrollmentServerUrl`, `...\EntraClientId` and `...\EntraApiId` (managed config)
2. `HKCU\Software\Keboola\Jazz\Policy\EnrollmentServerUrl`, `...\EntraClientId` and `...\EntraApiId`
3. The set built into the executable (`JazzDefaultEnrollmentServerUrl`, `JazzDefaultEntraClientId` and `JazzDefaultEntraApiId` in `windows/installer/Jazz.Version.props`). A build without them has no built-in set.

Set a registry set only to point machines at a different Jazz server or app registrations, for example a staging server.

`EnrollmentServerUrl` is the `https://` base URL of the Jazz server, without a path to an endpoint.
`EntraClientId` is the application (client) ID of the Jazz desktop app registration. `EntraApiId` is the application ID of the Jazz API registration whose `Jazz.Device.Enroll` scope the client asks for. The two must be separate registrations: WAM does not accept a tenant-wide admin consent when an app asks for a token for itself. Neither value is a
secret. The organization's administrator must grant admin consent to the Jazz app once. If Windows
cannot issue a token silently (the machine is not joined, or consent is missing), the client shows
the reason in **Status and onboarding** and tries again every 15 minutes.

### Client language (`Language`)

The Windows client UI is in Czech, Slovak or English. Without a policy value, the client uses the user's choice in Jazz Settings, or else the Windows display language (Czech gives Czech, Slovak gives Slovak, anything else gives English).

To set the language centrally, deploy the string value `Language` with `cs`, `sk` or `en`:

1. `HKLM\Software\Policies\Keboola\Jazz\Language` (managed config, ADMX "Client language")
2. `HKCU\Software\Keboola\Jazz\Policy\Language` (per-user script)

The first location with a valid value wins. Any other value is ignored. When a value applies, the user cannot change the language in Jazz Settings. The client reads the value at start, so a change takes effect at the next start or login. The client sends the language to the Jazz server, which then serves the consent and notice texts in that language.

### ADMX and ADML templates

`windows/policies/Jazz.admx` and `windows/policies/en-US/Jazz.adml` define the Intune values for `HKLM\Software\Policies\Keboola\Jazz` under the category "Keboola Jazz": `EnrollmentServerUrl`, `EntraClientId`, `EntraApiId`, `EnrollmentCode`, `RecordingMode`, `CaptureAtLaunch` and `Language`.

- Intune: go to Devices > Configuration > Import ADMX, then import both files. Create a configuration profile from the imported "Keboola Jazz" settings.
- A single PC: copy `Jazz.admx` to `C:\Windows\PolicyDefinitions` and `Jazz.adml` to `C:\Windows\PolicyDefinitions\en-US`. Open `gpedit.msc` and find "Keboola Jazz" under Computer Configuration > Administrative Templates.

## 5. Uninstall command

```text
msiexec.exe /x {ProductCode} /qn /norestart
```

The `ProductCode` is **version-derived** (`Jazz.Version.props`'s `JazzProductCode`), so this string
changes every release. Derive it from the same source the build reads, rather than hard-coding it
in the Intune app definition:

```powershell
dotnet msbuild windows/installer/Jazz.Version.props -getProperty:JazzProductCode -nologo
```

wrapped in braces: `{<that value>}`.

## 6. Detection rule

Use **file detection**, not the MSI product code. The product code changes every release (see
above) and a product-code detection rule would stop detecting the app the moment a newer version
replaced it.

- **Path:** `%LOCALAPPDATA%\Jazz\App`
- **File:** `JazzCapture.exe`
- **Detection method:** File version, "greater than or equal to" the shipped version's
  `ProductVersion` (for example `0.26.5`).

The version stamp on the installed executable is asserted by
`windows/installer/tests/Invoke-MsiLifecycleQualification.ps1`'s `installed-version` check, so a
mismatch between what Intune detects and what the package actually installed is a build/qualify-
time failure, not a silent gap in this document.

## 7. Requirements

- Windows 10 or 11, x64. (ARM64 is not packaged or qualified.)
- No elevation. The install runs entirely in user context.
- No framework prerequisite: the payload is a self-contained `win-x64` publish
  (`windows/installer/build-msi.sh`'s `dotnet publish --self-contained true`), so there is no .NET
  runtime dependency to declare as a requirement rule.

## 8. Exit codes

- `0` — success.
- `1603` — a newer version of Jazz Capture is already installed, or another fatal installer
  failure. The downgrade rule (`Package.wxs`'s `MajorUpgrade`, whose `LaunchCondition` row is
  `NOT WIX_DOWNGRADE_DETECTED`) fails as a generic fatal installer error, not a distinct code —
  recorded CI qualification evidence confirms `1603` for a rejected downgrade
  (`windows/installer/tests/Invoke-UpgradeTestMatrixQualification.ps1`'s `downgrade-rejected`
  check). Consult the MSI log to tell the two apart.
- `1638` — reinstalling different bytes under the same ProductCode and version (the
  "changed-same-version" case CI observes but does not require a specific result for); not a
  downgrade.

**There is no exit code for a bad property value.** See section 10 below — a malformed
`JAZZ_CAPTURE_AT_LAUNCH` does not fail the install.

## 9. Reboot behavior

None required. Map Intune's reboot setting to "No specific action" — the package requests no
restart and none of its resources need one.

## 10. The knowingly accepted gap: install-time property validation

> On a clean profile with no existing deployed value, `msiexec … JAZZ_CAPTURE_AT_LAUNCH=maybe`
> **succeeds**. The installer does not validate the value; it writes whatever you passed. Intune
> will report the app as installed. (If a value is already deployed, section 11 applies instead:
> `AppSearch` restores that value over `maybe`, so the typo has no effect at all — for better or
> worse, depending on which of the two you would have preferred.)
>
> The client then reads `maybe`, cannot recognise it, and refuses to start capture automatically —
> it never falls through to whatever the user's own setting says, which is what #60 scope 1
> requires. Settings shows the checkbox disabled and Status shows *"A setting deployed to this
> machine could not be read…"*.
>
> So a typo produces a **successful Intune deployment of a machine that is sitting enforced-off
> and saying so on screen**, and nothing tells the administrator until someone looks. #60
> acceptance box 3's *"fails visibly"* is satisfied in the client, **not at install time**.

The only reason install-time validation is absent is that the WiX `<Condition>` element that would
provide it aborts the cross-platform `wixl` build this project also relies on (see the comments in
`windows/installer/Package.wxs` and `windows/installer/wixl/product.wxs`), and this project will
not let the two authorings diverge over one validation check. **Check the deployed value after any
change**; do not assume a green Intune install status means the property parsed.

**A narrower, confirmed edge case: never deploy a value that starts with `#`.** Windows Installer
decides the registry type for the value the package writes from the *formatted* text of that
value — after `[JAZZ_CAPTURE_AT_LAUNCH]` has been substituted with whatever was deployed — not
from the package's own `Type="string"` authoring, which only governs what WiX itself would write
for a literal value. This is by design, not a bug, for the ordinary "remember a property" case:
it is exactly how the package correctly preserves an *existing* `REG_DWORD` value (say, one
Intune's settings catalog wrote directly) unchanged across a repair or upgrade — confirmed against
a throwaway probe package, seeding `REG_DWORD 1` before install and finding it still `REG_DWORD 1`
afterward. The same mechanism, though, cannot tell that reconstruction apart from a `#`-prefixed
string handed to it directly on the command line: `msiexec … JAZZ_CAPTURE_AT_LAUNCH=#1` also writes
`REG_DWORD 1`, not `REG_SZ "#1"` — confirmed the same way. For most malformed
values this makes no difference — a value like `#5` or `#maybe` still ends up unparseable and
still reads as `Malformed`, exactly as any other bad string would. It matters only for the two
specific strings `#0` and `#1`: instead of the `Malformed` result a literal `"#0"`/`"#1"` would
otherwise get, the client reads the resulting `REG_DWORD` as plain `0`/`1` — silently `Disabled`
(no opinion) or `Enabled`, rather than a visible misconfiguration. This crosses no privilege
boundary the package does not already have (`HKCU` is writable by the same user with or without
this MSI), and there is no fix available within the same "zero custom actions, no `<Condition>`
element, `wixl` parity" constraints that already rule out full install-time validation above. Do
not deploy a `#`-prefixed value; there is never a legitimate reason to.

## 11. The MSI property is a first-install deployment input, not a way to change a deployed value

Windows Installer's `AppSearch` mechanism, which is what lets this property "remember" whatever is
already deployed across a repair or an upgrade, reads the registry **and overwrites the property
with what it finds — including a value supplied on the `msiexec` command line — whenever the
search succeeds.** Because a plain install always writes a value (the "0" default), the search
succeeds on every operation after the first install on a given profile. The consequence:

- **First install, `JAZZ_CAPTURE_AT_LAUNCH=1`, on a profile with no prior value:** writes `1`.
  This is the common Intune path, and it works exactly as expected.
- **A later `msiexec … JAZZ_CAPTURE_AT_LAUNCH=0` (or any other value) against a profile that
  already has a deployed value:** `AppSearch` restores the already-deployed value over whatever was
  passed on the command line. The installer preference does not change.

**To change a deployed preference, do not re-run the installer with a different property.**
Instead, either:

- deploy the registry value directly — Intune's settings catalog, an ADMX ingestion, GPO, or a
  user-context script writing `HKCU\Software\Keboola\Jazz\Policy\CaptureAtLaunch` (or the HKLM
  managed rank, `HKLM\Software\Policies\Keboola\Jazz\CaptureAtLaunch`, for a genuinely enforced
  value) — both already supported by the client today (`windows/README.md`'s
  "Managed capture-at-launch policy" section); or
- uninstall and reinstall with the new property value, on a profile with no existing value.

For **recording mode** (`continuous` vs `session`), deploy
`HKLM\Software\Policies\Keboola\Jazz\RecordingMode` as a string (`continuous` or `session`) or as a
DWORD (`0` = session, `1` = continuous). This value is only the offline fallback. The Jazz server
sets the recording mode in the device policy, and that value wins as soon as the client has
received it. A missing or unreadable value defaults to `session`.

This is the documented behaviour of Windows Installer's `AppSearch`/`RegLocator` mechanism itself
(the standard "remember a property" pattern this package's authoring uses — see the comments in
`windows/installer/Package.wxs`), not an inference specific to this client. It is also recorded,
run over run, rather than merely asserted here:
`windows/installer/tests/Invoke-UpgradeTestMatrixQualification.ps1`'s `upgrade-policy-update-observed`
check reinstalls a package that already has the property deployed, with a different value on the
command line, against the isolated fixture family (never production, so no development or CI
machine is put at risk running it), and **records** — deliberately as an `observed` check, not a
required one — what Windows Installer actually does. Treat the paragraph above as the analysis;
that check's evidence, from an actual CI run, is the confirmation.

## 12. One configuration where the property is silently ignored: `AlwaysInstallElevated`

`JAZZ_CAPTURE_AT_LAUNCH` is deliberately **not** marked `Secure` in the MSI, so it is absent from
`SecureCustomProperties`. That attribute only matters for a **managed (elevated)** install, where
public properties not on that list are dropped on the handoff to the server-side execute sequence.
This package is per-user and unelevated by construction — CI enforces it three ways (`ALLUSERS='1'`,
any HKLM row, any directory outside the user profile all fail the build) — and `wixl` does not
implement the attribute at all, so authoring it produced two packages that disagreed with each
other. Both authorings omit it and both verifiers assert it stays omitted.

The one place this is visible: a machine with the **`AlwaysInstallElevated`** policy set (both the
HKLM and HKCU halves) turns even a per-user install into a managed one. On such a machine,
`msiexec /i … JAZZ_CAPTURE_AT_LAUNCH=1` is dropped and the property's default `0` is written
instead.

**The failure mode is a deployment that does nothing, not one that misconfigures.** The machine ends
up with "no opinion" — the user's own setting decides — rather than enforced-on or enforced-off. It
will not be reported as an error: Intune sees a successful install.

`AlwaysInstallElevated` is a long-standing local-privilege-escalation vector that Microsoft
discourages, and it is not a supported configuration for this client. If you deploy into a fleet
where it is set, configure capture-at-launch through the registry policy value directly (§11) rather
than through the MSI property.

## 13. Name history

`JAZZ_CAPTURE_AT_LAUNCH` was previously proposed as `JAZZ_CONTINUOUS_CAPTURE` in an earlier
deployment brief for issue #60. That name is not used anywhere in this repository; only
`JAZZ_CAPTURE_AT_LAUNCH` is real.

## 14. Secrets

The device bundle that authorizes delivery comes from the Jazz server after an Entra ID sign-in
(see section 4), or is provisioned separately (an ACL-restricted file or a tray command — see the
root `README.md`'s device-provisioning section). It is never part of the MSI, an MSI property, a
command-line argument, an MSI transform, or a log entry. Nothing in this document
introduces a new path for a secret to travel through the installer (#62 constraint 2,
`AGENTS.md`).

## 15. Signing

The release MSI `JazzCapture-<version>-win-x64.msi` and the Jazz executable and libraries in it are
Authenticode-signed with Keboola's code-signing certificate. Check the signature before you package
it:

```powershell
Get-AuthenticodeSignature .\JazzCapture-<version>-win-x64.msi
```

The status must be `Valid`. A file named `...-win-x64-unsigned.msi` is a development build and is
not for deployment.

PCs with Jazz 0.27.1 or older do not update to a signed release by themselves: these clients look
only for the old `-unsigned` file name. Deploy the first signed release to them again. The file
detection rule finds the older `JazzCapture.exe` and Intune then skips the install. So for this one
deployment, either use a detection rule on the file version of `JazzCapture.exe` (greater than or
equal to the new version), or uninstall the old version first. The uninstall command that works for
every version uses the UpgradeCode, which does not change between versions:

```powershell
$i = New-Object -ComObject WindowsInstaller.Installer
foreach ($c in @($i.RelatedProducts('{D025527A-BD90-4533-A1F4-C93766952F91}'))) { Start-Process msiexec.exe "/x $c /qn /norestart" -Wait }
```

Run it in the user context: the install is per user. After the first signed release, the client
updates itself again.
