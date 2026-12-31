[CmdletBinding()]
param([switch] $CheckOnly)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
$root = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path
$engine = Join-Path $root 'RobustToolbox'
$patch = Join-Path $PSScriptRoot 'engine-round-snapshot.patch'
if (!(Test-Path -LiteralPath (Join-Path $engine '.git'))) {
    throw 'Initialize RobustToolbox using git submodule update --init --recursive before enabling round snapshots.'
}

# Only these two engine files are affected by this specific patch.
# Reverse-check first: an already patched engine is a successful no-op.
& git -C $engine apply --check --reverse $patch 2>$null
if ($LASTEXITCODE -eq 0) {
    Write-Host 'Round snapshot engine support is already enabled.'
    exit 0
}
& git -C $engine apply --check $patch
if ($LASTEXITCODE -ne 0) {
    throw 'The engine patch does not match this checkout. No changes made; update the patch manually or leave round snapshots disabled.'
}
if ($CheckOnly) {
    Write-Host 'Round snapshot engine patch is applicable but not enabled.'
    exit 0
}
& git -C $engine apply $patch
if ($LASTEXITCODE -ne 0) { throw 'Engine patch failed.' }
& git -C $engine apply --check --reverse $patch
if ($LASTEXITCODE -ne 0) { throw 'Engine patch verification failed.' }
Write-Host 'Round snapshot engine support is enabled. Rebuild the server with this engine.'
