<#
.SYNOPSIS
    Authenticode-signs files with Keboola's code-signing certificate in Azure Key Vault.

.DESCRIPTION
    Signs with jsign against the Key Vault `kbc-cli-code-signing`, certificate alias `codesigning`.
    No certificate or private key leaves Key Vault and none is stored in GitHub. A service principal
    gets a Key Vault access token through the client-credentials flow; it reads these variables:

        WINDOWS_SIGNING_TENANT_ID, WINDOWS_SIGNING_CLIENT_ID, WINDOWS_SIGNING_CLIENT_SECRET

    The token goes to jsign through an environment variable, never as a command-line argument.
    After signing, every file must report the Authenticode status `Valid`, or the script fails.
    Java must be on PATH (it is preinstalled on GitHub-hosted Windows runners).

.PARAMETER Path
    The files to sign. They are signed in place.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string[]] $Path
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$keyVault = 'kbc-cli-code-signing'
$certificateAlias = 'codesigning'
$jsignUrl = 'https://github.com/ebourg/jsign/releases/download/6.0/jsign-6.0.jar'
$jsignSha256 = '05ca18d4ab7b8c2183289b5378d32860f0ea0f3bdab1f1b8cae5894fb225fa8a'
# jsign tries the next TSA when one times out, and retries each one.
$timestampUrls = 'https://timestamp.digicert.com,http://timestamp.sectigo.com,http://ts.ssl.com'

foreach ($name in @('WINDOWS_SIGNING_TENANT_ID', 'WINDOWS_SIGNING_CLIENT_ID', 'WINDOWS_SIGNING_CLIENT_SECRET')) {
    if ([string]::IsNullOrWhiteSpace([Environment]::GetEnvironmentVariable($name))) { throw "$name is not set." }
}
$files = @(foreach ($item in $Path) { (Resolve-Path -LiteralPath $item).Path })

$tokenResponse = Invoke-RestMethod -Method Post `
    -Uri "https://login.microsoftonline.com/$($env:WINDOWS_SIGNING_TENANT_ID)/oauth2/v2.0/token" `
    -ContentType 'application/x-www-form-urlencoded' `
    -Body @{
        grant_type = 'client_credentials'
        client_id = $env:WINDOWS_SIGNING_CLIENT_ID
        client_secret = $env:WINDOWS_SIGNING_CLIENT_SECRET
        scope = 'https://vault.azure.net/.default'
    }
$token = [string]$tokenResponse.access_token
if ([string]::IsNullOrWhiteSpace($token)) { throw 'Could not get an Azure Key Vault access token.' }
if ($env:GITHUB_ACTIONS -eq 'true') { Write-Host "::add-mask::$token" }

$jsign = Join-Path ([IO.Path]::GetTempPath()) 'jsign-6.0.jar'
Invoke-WebRequest -Uri $jsignUrl -OutFile $jsign
$actualSha256 = (Get-FileHash -LiteralPath $jsign -Algorithm SHA256).Hash.ToLowerInvariant()
if ($actualSha256 -ne $jsignSha256) { throw "jsign-6.0.jar has SHA-256 $actualSha256, expected $jsignSha256." }

Write-Host "==> Signing $($files.Count) file(s)"
$env:JAZZ_SIGNING_TOKEN = $token
try {
    java -jar $jsign `
        --storetype AZUREKEYVAULT `
        --keystore $keyVault `
        --alias $certificateAlias `
        --storepass env:JAZZ_SIGNING_TOKEN `
        --tsaurl $timestampUrls `
        --tsretries 5 `
        --tsretrywait 15 `
        --replace `
        @files
    if ($LASTEXITCODE -ne 0) { throw "jsign failed with exit code $LASTEXITCODE." }
} finally {
    Remove-Item Env:JAZZ_SIGNING_TOKEN -ErrorAction SilentlyContinue
}

foreach ($file in $files) {
    $status = [string](Get-AuthenticodeSignature -LiteralPath $file).Status
    if ($status -ne 'Valid') { throw "Authenticode status of $file is $status after signing, expected Valid." }
    Write-Host "    signed: $file"
}
