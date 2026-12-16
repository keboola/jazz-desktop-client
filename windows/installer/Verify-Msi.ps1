<#
.SYNOPSIS
    Dumps and asserts the contents of the built Jazz Capture MSI.

.DESCRIPTION
    An MSI that builds is not an MSI that installs correctly. WiX will happily compile authoring
    that installs per-machine, that puts the payload somewhere nobody expected, or that lists the
    user's capture directory for deletion on uninstall. None of that shows up as a build error, and
    none of it can be caught by a job that only compiles the app.

    So this script opens the finished database with the Windows Installer API, prints the Property,
    Directory, Registry, Component, File, RemoveFile, Upgrade, AppSearch, RegLocator and
    LaunchCondition tables into the log as the record of what was actually produced, and then
    asserts the six claims the installer makes:

        per-user        no elevation is required and nothing is written under HKLM
        install path    the payload lands in %LOCALAPPDATA%\Jazz\App and nowhere else
        start at login  one HKCU Run value points at the installed executable
        data safety     uninstall removes the App directory and never %LOCALAPPDATA%\Jazz
        capture policy  one HKCU installer preference is remembered, defaults to "0", and is written
                        as REG_SZ. That write is not a custom action (#60 slice 2)
        after install   the only custom action is LaunchJazzCapture, after InstallFinalize, and
                        only when the product is not being removed

    verify-msi.sh checks the same structural claims against the wixl package. That authoring has
    no LaunchJazzCapture, so its verifier still requires an empty CustomAction table.

    Run it after build-msi.ps1:

        pwsh windows/installer/Verify-Msi.ps1

.PARAMETER MsiPath
    The package to inspect. Defaults to the artifact produced by build-msi.ps1.
#>
[CmdletBinding()]
param(
    [string] $MsiPath = (Join-Path $PSScriptRoot 'artifacts\Jazz.msi')
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

if (-not (Test-Path $MsiPath)) { throw "No package to verify at $MsiPath. Run build-msi.ps1 first." }
$MsiPath = (Resolve-Path $MsiPath).Path

# The identity to check against comes from the same file the build read, so this script cannot
# drift into asserting a version the installer stopped producing.
$versionProps = & dotnet msbuild (Join-Path $PSScriptRoot 'Jazz.Version.props') `
    -getProperty:JazzProductName `
    -getProperty:JazzProductVersion `
    -getProperty:JazzProductCode `
    -getProperty:JazzUpgradeCode `
    -getProperty:JazzManufacturer `
    -getProperty:JazzDataFolderName `
    -getProperty:JazzInstallFolderName `
    -getProperty:JazzRunKey `
    -getProperty:JazzRunValueName `
    -getProperty:JazzExecutableName `
    -getProperty:JazzStartMenuFolderName `
    -getProperty:JazzShortcutName `
    -getProperty:JazzPolicyValueName `
    -getProperty:JazzPolicyPropertyName `
    -getProperty:JazzCommandCenterUrlValueName `
    -getProperty:JazzCommandCenterUrlPropertyName `
    -nologo | ConvertFrom-Json
if ($LASTEXITCODE -ne 0) { throw "Could not read Jazz.Version.props" }
$expected = $versionProps.Properties

$installer = New-Object -ComObject WindowsInstaller.Installer
$database = $installer.GetType().InvokeMember('OpenDatabase', 'InvokeMethod', $null, $installer, @($MsiPath, 0))

function Invoke-MsiQuery {
    <#
        Emits one object per row, with the given names attached to the selected columns.

        Named objects rather than arrays of strings on purpose: PowerShell unrolls arrays written
        to the output stream, so a function returning rows-as-arrays has to fight the language to
        stop a single-row table collapsing into its columns. One object per row is the shape the
        pipeline is built for, and `$row.Directory` reads better than `$row[2]` besides.
    #>
    param([string] $Sql, [string[]] $Columns)

    try {
        $view = $database.GetType().InvokeMember('OpenView', 'InvokeMethod', $null, $database, @($Sql))
    } catch {
        # A table the authoring never populated does not exist in the database at all, which for
        # every query below means "no rows" rather than an error.
        return
    }

    $view.GetType().InvokeMember('Execute', 'InvokeMethod', $null, $view, $null) | Out-Null
    while ($true) {
        $record = $view.GetType().InvokeMember('Fetch', 'InvokeMethod', $null, $view, $null)
        if ($null -eq $record) { break }

        $row = [ordered] @{}
        for ($i = 0; $i -lt $Columns.Count; $i++) {
            $row[$Columns[$i]] = [string] $record.GetType().InvokeMember(
                'StringData', 'GetProperty', $null, $record, @($i + 1))
        }
        [pscustomobject] $row
    }
    $view.GetType().InvokeMember('Close', 'InvokeMethod', $null, $view, $null) | Out-Null
}

$failures = New-Object System.Collections.ArrayList
function Assert-That {
    param([string] $Claim, [bool] $Condition, [string] $Detail = '')

    if ($Condition) {
        Write-Host "  PASS  $Claim"
    } else {
        Write-Host "  FAIL  $Claim$(if ($Detail) { " -- $Detail" })"
        [void] $failures.Add($Claim)
    }
}

# ---------------------------------------------------------------- the tables, for the record ----

$propertyRows = @(Invoke-MsiQuery 'SELECT `Property`, `Value` FROM `Property`' @('Name', 'Value'))
$properties = @{}
Write-Host "`n=== Property ==="
foreach ($row in $propertyRows) {
    $properties[$row.Name] = $row.Value
    Write-Host ("  {0,-28} {1}" -f $row.Name, $row.Value)
}

$directoryRows = @(Invoke-MsiQuery `
    'SELECT `Directory`, `Directory_Parent`, `DefaultDir` FROM `Directory`' `
    @('Id', 'Parent', 'DefaultDir'))
$directories = @{}
foreach ($row in $directoryRows) { $directories[$row.Id] = $row }

$authoredDirectoryIds = @(
    'TARGETDIR', 'LocalAppDataFolder', 'JazzDataFolder', 'INSTALLFOLDER',
    'ProgramMenuFolder', 'ShortcutFolder')
Write-Host "`n=== Directory (the authored ones; the rest are counted) ==="
foreach ($row in @($directoryRows | Where-Object { $_.Id -in $authoredDirectoryIds })) {
    Write-Host ("  {0,-24} parent={1,-24} name={2}" -f $row.Id, $row.Parent, $row.DefaultDir)
}
Write-Host ("  ... and {0} other directory rows" -f
    @($directoryRows | Where-Object { $_.Id -notin $authoredDirectoryIds }).Count)

$registryRows = @(Invoke-MsiQuery `
    'SELECT `Registry`, `Root`, `Key`, `Name`, `Value`, `Component_` FROM `Registry`' `
    @('Id', 'Root', 'Key', 'Name', 'Value', 'Component'))
Write-Host "`n=== Registry ==="
foreach ($row in $registryRows) {
    Write-Host ("  root={0} key={1} name={2} value={3} component={4}" -f
        $row.Root, $row.Key, $row.Name, $row.Value, $row.Component)
}
if ($registryRows.Count -eq 0) { Write-Host "  (empty)" }

$componentRows = @(Invoke-MsiQuery `
    'SELECT `Component`, `ComponentId`, `Directory_`, `Attributes`, `KeyPath` FROM `Component`' `
    @('Id', 'Guid', 'Directory', 'Attributes', 'KeyPath'))
$authoredComponentIds = @('AutoStart', 'StartMenuShortcut', 'CaptureAtLaunchPolicy')
Write-Host "`n=== Component (authored ones; harvested payload components are counted) ==="
foreach ($row in @($componentRows | Where-Object { $_.Id -in $authoredComponentIds })) {
    Write-Host ("  {0,-20} dir={1,-16} attributes={2} keypath={3}" -f
        $row.Id, $row.Directory, $row.Attributes, $row.KeyPath)
}
Write-Host ("  ... and {0} harvested payload components" -f
    @($componentRows | Where-Object { $_.Id -notin $authoredComponentIds }).Count)

$fileRows = @(Invoke-MsiQuery `
    'SELECT `File`, `Component_`, `FileName`, `FileSize` FROM `File`' `
    @('Id', 'Component', 'FileName', 'FileSize'))
$payloadBytes = ($fileRows |
    ForEach-Object { if ($_.FileSize) { [int64] $_.FileSize } else { [int64] 0 } } |
    Measure-Object -Sum).Sum
Write-Host "`n=== File ==="
Write-Host ("  {0} files, {1:N1} MB uncompressed" -f $fileRows.Count, ($payloadBytes / 1MB))

$removeFileRows = @(Invoke-MsiQuery `
    'SELECT `FileKey`, `Component_`, `FileName`, `DirProperty`, `InstallMode` FROM `RemoveFile`' `
    @('Id', 'Component', 'FileName', 'Directory', 'InstallMode'))
Write-Host "`n=== RemoveFile (what uninstall deletes beyond the installed files) ==="
foreach ($row in $removeFileRows) {
    Write-Host ("  {0,-24} dir={1,-20} filename={2,-12} mode={3}" -f
        $row.Id, $row.Directory, $row.FileName, $row.InstallMode)
}
if ($removeFileRows.Count -eq 0) { Write-Host "  (empty)" }

$upgradeRows = @(Invoke-MsiQuery `
    'SELECT `UpgradeCode`, `VersionMin`, `VersionMax`, `Attributes`, `ActionProperty` FROM `Upgrade`' `
    @('UpgradeCode', 'VersionMin', 'VersionMax', 'Attributes', 'ActionProperty'))
Write-Host "`n=== Upgrade ==="
foreach ($row in $upgradeRows) {
    Write-Host ("  {0} min={1} max={2} attributes={3} property={4}" -f
        $row.UpgradeCode, $row.VersionMin, $row.VersionMax, $row.Attributes, $row.ActionProperty)
}
if ($upgradeRows.Count -eq 0) { Write-Host "  (empty)" }

$sequenceRows = @(Invoke-MsiQuery `
    'SELECT `Action`, `Condition`, `Sequence` FROM `InstallExecuteSequence`' `
    @('Action', 'Condition', 'Sequence'))
Write-Host "`n=== InstallExecuteSequence (upgrade transaction boundary) ==="
foreach ($action in @('InstallInitialize', 'RemoveExistingProducts', 'InstallFinalize')) {
    foreach ($row in @($sequenceRows | Where-Object { $_.Action -eq $action })) {
        Write-Host ("  {0,-26} sequence={1} condition={2}" -f $row.Action, $row.Sequence, $row.Condition)
    }
}

$customActionRows = @(Invoke-MsiQuery 'SELECT `Action`, `Type`, `Source`, `Target` FROM `CustomAction`' `
    @('Action', 'Type', 'Source', 'Target'))
Write-Host "`n=== CustomAction ==="
foreach ($row in $customActionRows) {
    Write-Host ("  {0,-32} type={1} source={2} target={3}" -f $row.Action, $row.Type, $row.Source, $row.Target)
}
if ($customActionRows.Count -eq 0) { Write-Host "  (empty)" }

$appSearchRows = @(Invoke-MsiQuery 'SELECT `Property`, `Signature_` FROM `AppSearch`' `
    @('Property', 'Signature'))
$regLocatorRows = @(Invoke-MsiQuery `
    'SELECT `Signature_`, `Root`, `Key`, `Name`, `Type` FROM `RegLocator`' `
    @('Signature', 'Root', 'Key', 'Name', 'Type'))
$launchConditionRows = @(Invoke-MsiQuery 'SELECT `Condition`, `Description` FROM `LaunchCondition`' `
    @('Condition', 'Description'))
Write-Host "`n=== AppSearch / RegLocator (the remembered installer preference) ==="
foreach ($row in $appSearchRows) { Write-Host ("  appsearch property={0} signature={1}" -f $row.Property, $row.Signature) }
foreach ($row in $regLocatorRows) {
    Write-Host ("  reglocator signature={0} root={1} key={2} name={3} type={4}" -f
        $row.Signature, $row.Root, $row.Key, $row.Name, $row.Type)
}
if ($appSearchRows.Count -eq 0 -and $regLocatorRows.Count -eq 0) { Write-Host "  (empty)" }
Write-Host "`n=== LaunchCondition ==="
foreach ($row in $launchConditionRows) { Write-Host ("  {0}" -f $row.Condition) }
if ($launchConditionRows.Count -eq 0) { Write-Host "  (empty)" }

$featureComponentRows = @(Invoke-MsiQuery 'SELECT `Feature_`, `Component_` FROM `FeatureComponents`' `
    @('Feature', 'Component'))

$shortcutRows = @(Invoke-MsiQuery `
    'SELECT `Shortcut`, `Directory_`, `Name`, `Component_`, `Target`, `WkDir` FROM `Shortcut`' `
    @('Id', 'Directory', 'Name', 'Component', 'Target', 'WorkingDirectory'))
Write-Host "`n=== Shortcut ==="
foreach ($row in $shortcutRows) {
    Write-Host ("  {0} dir={1} name={2} target={3} workdir={4}" -f
        $row.Id, $row.Directory, $row.Name, $row.Target, $row.WorkingDirectory)
}
if ($shortcutRows.Count -eq 0) { Write-Host "  (empty)" }

# ------------------------------------------------------------------------------ the assertions ----

function Get-Property {
    param([string] $Name)
    if ($properties.ContainsKey($Name)) { return $properties[$Name] }
    return ''
}

function Get-LongName {
    param([string] $DefaultDir)
    # DefaultDir is "target:source" and each half may be "shortname|longname".
    $target = ($DefaultDir -split ':')[0]
    return ($target -split '\|')[-1]
}

Write-Host "`n=== Assertions ==="

# --- identity and the upgrade rule -------------------------------------------------------------
Assert-That "ProductName is $($expected.JazzProductName)" `
    ((Get-Property 'ProductName') -eq $expected.JazzProductName) `
    "found '$(Get-Property 'ProductName')'"

Assert-That "ProductVersion is $($expected.JazzProductVersion)" `
    ((Get-Property 'ProductVersion') -eq $expected.JazzProductVersion) `
    "found '$(Get-Property 'ProductVersion')'"

Assert-That "ProductCode is derived from the version" `
    ((Get-Property 'ProductCode') -eq "{$($expected.JazzProductCode)}") `
    "found '$(Get-Property 'ProductCode')', expected '{$($expected.JazzProductCode)}'"

Assert-That "UpgradeCode is the stable product identity" `
    ((Get-Property 'UpgradeCode') -eq "{$($expected.JazzUpgradeCode)}") `
    "found '$(Get-Property 'UpgradeCode')'"

$installInitialize = @($sequenceRows | Where-Object Action -eq 'InstallInitialize')
$removeExisting = @($sequenceRows | Where-Object Action -eq 'RemoveExistingProducts')
$installFinalize = @($sequenceRows | Where-Object Action -eq 'InstallFinalize')
Assert-That "RemoveExistingProducts is inside the rollback transaction" `
    ($installInitialize.Count -eq 1 -and $removeExisting.Count -eq 1 -and $installFinalize.Count -eq 1 -and
     [int]$installInitialize[0].Sequence -lt [int]$removeExisting[0].Sequence -and
     [int]$removeExisting[0].Sequence -lt [int]$installFinalize[0].Sequence) `
    "expected InstallInitialize < RemoveExistingProducts < InstallFinalize"

$forbiddenTestContent = @($propertyRows + $customActionRows + $sequenceRows | Where-Object {
    (($_ | ConvertTo-Json -Compress) -match '(?i)JAZZ_TEST_ONLY|JazzTestOnly|FailAfterRemoveExisting')
})
Assert-That "release package contains no test-only rollback hook" ($forbiddenTestContent.Count -eq 0) `
    "forbidden rows: $($forbiddenTestContent.Count)"

Assert-That "a major-upgrade rule replaces older builds" `
    (@($upgradeRows | Where-Object { $_.UpgradeCode -eq "{$($expected.JazzUpgradeCode)}" }).Count -ge 1) `
    "the Upgrade table has no row for the UpgradeCode, so a newer build would install beside the old one"

# --- per-user, no elevation --------------------------------------------------------------------
# PID_WORDCOUNT bit 3 (value 8) on an MSI means "elevated privileges are not required to install".
$summary = $installer.GetType().InvokeMember('SummaryInformation', 'GetProperty', $null, $installer, @($MsiPath, 0))
$wordCount = [int] $summary.GetType().InvokeMember('Property', 'GetProperty', $null, $summary, @(15))
Write-Host "  (summary word count = $wordCount)"
Assert-That "the package declares that it needs no elevation" `
    (($wordCount -band 8) -eq 8) `
    "word count $wordCount does not have the 'no elevation required' bit set"

Assert-That "ALLUSERS is not set to a per-machine install" `
    ((Get-Property 'ALLUSERS') -ne '1') `
    "ALLUSERS='$(Get-Property 'ALLUSERS')'"

$hklmRows = @($registryRows | Where-Object { $_.Root -eq '2' })
Assert-That "nothing is written under HKLM" `
    ($hklmRows.Count -eq 0) `
    "$($hklmRows.Count) HKLM registry rows"

# Component attribute bit 256 is msidbComponentAttributes64bit. The payload is win-x64, so a
# component without it would be subject to the WOW64 file and registry redirections.
$not64Bit = @($componentRows | Where-Object { (([int] $_.Attributes) % 512) -lt 256 })
Assert-That "every component is marked 64-bit" `
    ($not64Bit.Count -eq 0) `
    "$($not64Bit.Count) components are not"

# Every directory must hang off TARGETDIR through either the user's local app data or the user's
# start menu. Anything rooted elsewhere is a per-machine write hiding in a per-user package.
function Get-DirectoryRoot {
    param([string] $Id)

    $current = $Id
    for ($hop = 0; $hop -lt 64; $hop++) {
        if (-not $directories.ContainsKey($current)) { return $current }
        $parent = $directories[$current].Parent
        if (-not $parent -or $parent -eq $current -or $parent -eq 'TARGETDIR') { return $current }
        $current = $parent
    }
    return $current
}

$roots = @($directoryRows | ForEach-Object { Get-DirectoryRoot $_.Id } | Sort-Object -Unique)
$strayRoots = @($roots | Where-Object { $_ -notin @('TARGETDIR', 'LocalAppDataFolder', 'ProgramMenuFolder') })
Assert-That "every directory is rooted in the user's profile" `
    ($strayRoots.Count -eq 0) `
    "stray roots: $($strayRoots -join ', ')"

# --- the install path --------------------------------------------------------------------------
Assert-That "the payload directory is a child of the data root" `
    ($directories.ContainsKey('INSTALLFOLDER') -and $directories['INSTALLFOLDER'].Parent -eq 'JazzDataFolder') `
    "INSTALLFOLDER parent is '$(if ($directories.ContainsKey('INSTALLFOLDER')) { $directories['INSTALLFOLDER'].Parent })'"

Assert-That "the payload directory is named $($expected.JazzInstallFolderName)" `
    ($directories.ContainsKey('INSTALLFOLDER') -and
     (Get-LongName $directories['INSTALLFOLDER'].DefaultDir) -eq $expected.JazzInstallFolderName) `
    "named '$(if ($directories.ContainsKey('INSTALLFOLDER')) { Get-LongName $directories['INSTALLFOLDER'].DefaultDir })'"

Assert-That "the data root is %LOCALAPPDATA%\$($expected.JazzDataFolderName)" `
    ($directories.ContainsKey('JazzDataFolder') -and
     $directories['JazzDataFolder'].Parent -eq 'LocalAppDataFolder' -and
     (Get-LongName $directories['JazzDataFolder'].DefaultDir) -eq $expected.JazzDataFolderName) `
    "JazzDataFolder parent='$(if ($directories.ContainsKey('JazzDataFolder')) { $directories['JazzDataFolder'].Parent })'"

Assert-That "the Start Menu folder is $($expected.JazzStartMenuFolderName)" `
    ($directories.ContainsKey('ShortcutFolder') -and
     $directories['ShortcutFolder'].Parent -eq 'ProgramMenuFolder' -and
     (Get-LongName $directories['ShortcutFolder'].DefaultDir) -eq $expected.JazzStartMenuFolderName) `
    "ShortcutFolder parent='$(if ($directories.ContainsKey('ShortcutFolder')) { $directories['ShortcutFolder'].Parent })'"

$exeRows = @($fileRows | Where-Object { (Get-LongName $_.FileName) -eq $expected.JazzExecutableName })
Assert-That "the tray host executable is in the payload" `
    ($exeRows.Count -eq 1) `
    "$($exeRows.Count) files named $($expected.JazzExecutableName)"

if ($exeRows.Count -eq 1) {
    $exeComponentRows = @($componentRows | Where-Object { $_.Id -eq $exeRows[0].Component })
    $exeDirectory = if ($exeComponentRows.Count -eq 1) { $exeComponentRows[0].Directory } else { '' }

    # Walked rather than compared: a harvester is free to hang the payload off a generated
    # directory under INSTALLFOLDER, and that is still the payload directory.
    $under = $false
    $current = $exeDirectory
    for ($hop = 0; $hop -lt 16 -and $current; $hop++) {
        if ($current -eq 'INSTALLFOLDER') { $under = $true; break }
        $current = if ($directories.ContainsKey($current)) { $directories[$current].Parent } else { '' }
    }
    Assert-That "the tray host installs into the payload directory" `
        $under `
        "its component installs into '$exeDirectory'"
}

# The Czech and Slovak UI texts live in satellite assemblies under cs\ and sk\ beside the
# executable. A publish that drops them still runs, in English only, so only this check notices.
foreach ($culture in @('cs', 'sk')) {
    $satelliteRows = @($fileRows | Where-Object {
        if ((Get-LongName $_.FileName) -ne 'JazzCaptureCore.resources.dll') { return $false }
        $componentId = $_.Component
        $component = @($componentRows | Where-Object { $_.Id -eq $componentId })
        if ($component.Count -ne 1 -or -not $directories.ContainsKey($component[0].Directory)) { return $false }
        $directory = $directories[$component[0].Directory]
        (Get-LongName $directory.DefaultDir) -eq $culture -and $directory.Parent -eq 'INSTALLFOLDER'
    })
    Assert-That "the $culture UI texts are in the payload ($culture\JazzCaptureCore.resources.dll)" `
        ($satelliteRows.Count -eq 1) `
        "$($satelliteRows.Count) files named JazzCaptureCore.resources.dll in $culture under the payload directory"
}

# Nothing may be installed straight into the data root: that directory belongs to the user's
# recordings, and a file the installer owns there would be a file uninstall deletes there.
$componentsInDataRoot = @($componentRows | Where-Object { $_.Directory -in @('JazzDataFolder', 'LocalAppDataFolder') })
Assert-That "no component installs into the data root itself" `
    ($componentsInDataRoot.Count -eq 0) `
    "components: $(($componentsInDataRoot | ForEach-Object { $_.Id }) -join ', ')"

# --- start at login ------------------------------------------------------------------------------
$runRows = @($registryRows | Where-Object { $_.Key -eq $expected.JazzRunKey })
Assert-That "exactly one Run value is registered" `
    ($runRows.Count -eq 1) `
    "$($runRows.Count) rows under $($expected.JazzRunKey)"

if ($runRows.Count -eq 1) {
    $run = $runRows[0]
    Assert-That "the Run value is under HKCU" ($run.Root -eq '1') "Root=$($run.Root)"
    Assert-That "the Run value is named $($expected.JazzRunValueName)" `
        ($run.Name -eq $expected.JazzRunValueName) "named '$($run.Name)'"
    Assert-That "the Run value launches the installed executable at logon with capture-at-launch" `
        ($run.Value -eq "`"[INSTALLFOLDER]$($expected.JazzExecutableName)`" --capture-at-launch") `
        "value '$($run.Value)'"
}

# --- the deployable installer preference (#60 slice 2) -------------------------------------------
$policyKey = "Software\$($expected.JazzManufacturer)\$($expected.JazzDataFolderName)\Policy"

Assert-That "$($expected.JazzPolicyPropertyName) carries the no-opinion default" `
    ((Get-Property $expected.JazzPolicyPropertyName) -eq '0') `
    "found '$(Get-Property $expected.JazzPolicyPropertyName)'"

# Asserted absent, not present. wixl does not implement Property/@Secure, so authoring it produced
# two packages whose SecureCustomProperties disagreed -- exactly the drift the dual authoring exists
# to catch, and it did. The attribute buys nothing for a per-user unelevated install (it governs the
# handoff to the server-side sequence in a *managed* install, which the ALLUSERS, HKLM and profile
# tripwires above already forbid), so both authorings omit it. Asserting the absence in both
# verifiers is what stops either file quietly reacquiring it and reopening the divergence.
Assert-That "$($expected.JazzPolicyPropertyName) is not a secure custom property" `
    (";$(Get-Property 'SecureCustomProperties');" -notlike "*;$($expected.JazzPolicyPropertyName);*") `
    "SecureCustomProperties='$(Get-Property 'SecureCustomProperties')'"

$policyAppSearchRows = @($appSearchRows | Where-Object { $_.Property -eq $expected.JazzPolicyPropertyName })
Assert-That "exactly one AppSearch row remembers the installer preference" `
    ($policyAppSearchRows.Count -eq 1) `
    "$($policyAppSearchRows.Count) rows"

$policyRegLocatorRows = if ($policyAppSearchRows.Count -eq 1) {
    @($regLocatorRows | Where-Object { $_.Signature -eq $policyAppSearchRows[0].Signature })
} else { @() }
Assert-That "the search reads the HKCU policy value in the 64-bit view" `
    ($policyRegLocatorRows.Count -eq 1 -and $policyRegLocatorRows[0].Root -eq '1' -and
     $policyRegLocatorRows[0].Key -eq $policyKey -and
     $policyRegLocatorRows[0].Name -eq $expected.JazzPolicyValueName -and
     [int]$policyRegLocatorRows[0].Type -eq 18) `
    "count=$($policyRegLocatorRows.Count) $(if ($policyRegLocatorRows.Count -eq 1) { "root=$($policyRegLocatorRows[0].Root) key='$($policyRegLocatorRows[0].Key)' name='$($policyRegLocatorRows[0].Name)' type=$($policyRegLocatorRows[0].Type)" })"

$policyHklmSearches = @($regLocatorRows | Where-Object Root -eq '2')
Assert-That "nothing is read from HKLM either" `
    ($policyHklmSearches.Count -eq 0) `
    "$($policyHklmSearches.Count) rows"

$policyRegistryRows = @($registryRows | Where-Object { $_.Key -eq $policyKey -and $_.Name -eq $expected.JazzPolicyValueName })
Assert-That "exactly one REG_SZ row writes the installer preference" `
    ($policyRegistryRows.Count -eq 1 -and $policyRegistryRows[0].Root -eq '1' -and
     $policyRegistryRows[0].Name -eq $expected.JazzPolicyValueName -and
     $policyRegistryRows[0].Value -eq "[$($expected.JazzPolicyPropertyName)]") `
    "count=$($policyRegistryRows.Count) $(if ($policyRegistryRows.Count -eq 1) { "root=$($policyRegistryRows[0].Root) name='$($policyRegistryRows[0].Name)' value='$($policyRegistryRows[0].Value)'" })"

if ($policyRegistryRows.Count -eq 1) {
    $policyComponentRows = @($componentRows | Where-Object { $_.Id -eq $policyRegistryRows[0].Component })
    Assert-That "the policy component installs into the payload directory and is its key path" `
        ($policyComponentRows.Count -eq 1 -and $policyComponentRows[0].Directory -eq 'INSTALLFOLDER' -and
         $policyComponentRows[0].KeyPath -eq $policyRegistryRows[0].Id) `
        "directory '$(if ($policyComponentRows.Count -eq 1) { $policyComponentRows[0].Directory })'"
}

$launchRows = @($customActionRows | Where-Object { $_.Action -eq 'LaunchJazzCapture' })
Assert-That "the only custom action launches the installed executable after setup" `
    ($customActionRows.Count -eq 1 -and $launchRows.Count -eq 1 -and
     $launchRows[0].Source -eq 'INSTALLFOLDER' -and
     $launchRows[0].Target -eq "$($expected.JazzExecutableName) --capture-at-launch --resume-after-update") `
    "$($customActionRows.Count) rows, target '$(if ($launchRows.Count -eq 1) { $launchRows[0].Target })'"

$launchSequence = @($sequenceRows | Where-Object { $_.Action -eq 'LaunchJazzCapture' })
Assert-That "Jazz launches once install has finished, and not when the product is removed" `
    ($launchSequence.Count -eq 1 -and $launchSequence[0].Condition -eq 'NOT REMOVE' -and
     [int]$launchSequence[0].Sequence -gt [int]$installFinalize[0].Sequence) `
    "count=$($launchSequence.Count) condition='$(if ($launchSequence.Count -eq 1) { $launchSequence[0].Condition })'"

Assert-That "the only launch condition is the downgrade rule" `
    ($launchConditionRows.Count -eq 1 -and $launchConditionRows[0].Condition -eq 'NOT WIX_DOWNGRADE_DETECTED') `
    "$($launchConditionRows.Count) rows, first '$(if ($launchConditionRows.Count -ge 1) { $launchConditionRows[0].Condition })'"

if ($policyRegistryRows.Count -eq 1) {
    $policyFeatureRows = @($featureComponentRows | Where-Object { $_.Component -eq $policyRegistryRows[0].Component })
    Assert-That "the policy component belongs to an installed feature" `
        ($policyFeatureRows.Count -ge 1) `
        "no FeatureComponents row, so the value would never be written"
}

# --- command center URL (#129) -------------------------------------------------------------------
$commandCenterAppSearchRows = @($appSearchRows | Where-Object { $_.Property -eq $expected.JazzCommandCenterUrlPropertyName })
Assert-That "exactly one AppSearch row remembers the command center URL preference" `
    ($commandCenterAppSearchRows.Count -eq 1) `
    "$($commandCenterAppSearchRows.Count) rows"

$commandCenterRegLocatorRows = if ($commandCenterAppSearchRows.Count -eq 1) {
    @($regLocatorRows | Where-Object { $_.Signature -eq $commandCenterAppSearchRows[0].Signature })
} else { @() }
Assert-That "the command center search reads the HKCU policy value in the 64-bit view" `
    ($commandCenterRegLocatorRows.Count -eq 1 -and $commandCenterRegLocatorRows[0].Root -eq '1' -and
     $commandCenterRegLocatorRows[0].Key -eq $policyKey -and
     $commandCenterRegLocatorRows[0].Name -eq $expected.JazzCommandCenterUrlValueName -and
     [int]$commandCenterRegLocatorRows[0].Type -eq 18) `
    "count=$($commandCenterRegLocatorRows.Count)"

Assert-That "$($expected.JazzCommandCenterUrlPropertyName) is not a secure custom property" `
    (";$(Get-Property 'SecureCustomProperties');" -notlike "*;$($expected.JazzCommandCenterUrlPropertyName);*") `
    "SecureCustomProperties='$(Get-Property 'SecureCustomProperties')'"

$commandCenterRegistryRows = @($registryRows | Where-Object {
    $_.Key -eq $policyKey -and $_.Name -eq $expected.JazzCommandCenterUrlValueName })
Assert-That "exactly one REG_SZ row writes the command center URL preference" `
    ($commandCenterRegistryRows.Count -eq 1 -and $commandCenterRegistryRows[0].Root -eq '1' -and
     $commandCenterRegistryRows[0].Value -eq "[$($expected.JazzCommandCenterUrlPropertyName)]") `
    "count=$($commandCenterRegistryRows.Count)"

if ($commandCenterRegistryRows.Count -eq 1) {
    $commandCenterComponentRows = @($componentRows | Where-Object { $_.Id -eq $commandCenterRegistryRows[0].Component })
    Assert-That "the command center component installs into the payload directory and is its key path" `
        ($commandCenterComponentRows.Count -eq 1 -and $commandCenterComponentRows[0].Directory -eq 'INSTALLFOLDER' -and
         $commandCenterComponentRows[0].KeyPath -eq $commandCenterRegistryRows[0].Id) `
        "directory '$(if ($commandCenterComponentRows.Count -eq 1) { $commandCenterComponentRows[0].Directory })'"
    $commandCenterFeatureRows = @($featureComponentRows | Where-Object { $_.Component -eq $commandCenterRegistryRows[0].Component })
    Assert-That "the command center component belongs to an installed feature" `
        ($commandCenterFeatureRows.Count -ge 1) `
        "no FeatureComponents row"
}

# --- Start Menu discoverability -----------------------------------------------------------------
$candidateShortcuts = @($shortcutRows | Where-Object { $_.Directory -eq 'ShortcutFolder' })
Assert-That "exactly one Start Menu shortcut is installed" `
    ($candidateShortcuts.Count -eq 1) `
    "$($candidateShortcuts.Count) shortcuts under ShortcutFolder"
if ($candidateShortcuts.Count -eq 1) {
    $shortcut = $candidateShortcuts[0]
    Assert-That "the shortcut is named $($expected.JazzShortcutName)" `
        ((Get-LongName $shortcut.Name) -eq $expected.JazzShortcutName) `
        "named '$($shortcut.Name)'"
    Assert-That "the shortcut launches the configured executable" `
        ($shortcut.Target -eq "[INSTALLFOLDER]$($expected.JazzExecutableName)" -and
         $shortcut.WorkingDirectory -eq 'INSTALLFOLDER') `
        "target='$($shortcut.Target)', workdir='$($shortcut.WorkingDirectory)'"
}

# --- uninstall leaves captured data alone --------------------------------------------------------
$removesInstallFolder = @($removeFileRows | Where-Object { $_.Directory -eq 'INSTALLFOLDER' })
Assert-That "uninstall removes the payload directory" `
    ($removesInstallFolder.Count -ge 1) `
    "no RemoveFile row targets INSTALLFOLDER, so an empty %LOCALAPPDATA%\$($expected.JazzDataFolderName)\$($expected.JazzInstallFolderName) would be left behind"

# The claim this repository cannot afford to get wrong. Recordings, queued archives and the
# settings document live directly in %LOCALAPPDATA%\Jazz; if uninstall ever lists that directory,
# it deletes evidence the user has not exported yet.
$removesDataRoot = @($removeFileRows | Where-Object { $_.Directory -in @('JazzDataFolder', 'LocalAppDataFolder') })
Assert-That "uninstall never touches the capture data root" `
    ($removesDataRoot.Count -eq 0) `
    "RemoveFile rows targeting the data root: $(($removesDataRoot | ForEach-Object { $_.Id }) -join ', ')"

$removesStartMenuRoot = @($removeFileRows | Where-Object { $_.Directory -eq 'ProgramMenuFolder' })
Assert-That "uninstall never removes the shared Start Menu folder" `
    ($removesStartMenuRoot.Count -eq 0) `
    "RemoveFile rows targeting ProgramMenuFolder: $(($removesStartMenuRoot | ForEach-Object { $_.Id }) -join ', ')"

# --------------------------------------------------------------------------------------------------

Write-Host ""
if ($failures.Count -gt 0) {
    Write-Host "$($failures.Count) assertion(s) failed:"
    foreach ($failure in $failures) { Write-Host "  - $failure" }
    exit 1
}

Write-Host "The package is per-user, installs into %LOCALAPPDATA%\$($expected.JazzDataFolderName)\$($expected.JazzInstallFolderName), starts at login through HKCU, remembers the installer preference as REG_SZ, launches Jazz once after install, and leaves captured data alone on uninstall."
Write-Host "Authenticode status: $((Get-AuthenticodeSignature -LiteralPath $MsiPath).Status). An unsigned package makes SmartScreen warn on first run."
