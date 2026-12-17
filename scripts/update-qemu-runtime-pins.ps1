<#
.SYNOPSIS
    Writes runtime\qemu-runtime-pins.json from a prepared QEMU payload, or checks it (-Check, -CheckManifestOnly).

.DESCRIPTION
    The pins are the SHA-256 and size of every file of the QEMU runtime, compiled into the
    launcher; a runtime whose folder holds anything else is not started. They are regenerated
    only when runtime\qemu-manifest.json moves to another QEMU installer. The payload must come
    from the pinned installer (prepare-qemu-payload.ps1 checks its SHA-512): whatever is in the
    folder given here becomes what every launcher built afterwards trusts.
#>
[CmdletBinding()]
param(
    # A payload prepared by scripts\prepare-qemu-payload.ps1. Default:
    # out\qemu-runtime\qemu-<version from runtime\qemu-manifest.json>.
    [string]$PayloadPath,

    # Only compare the payload with the committed pins; write nothing.
    [switch]$Check,

    # Only check that the committed pins describe the QEMU in runtime\qemu-manifest.json
    # (version and installer); needs no payload. Runs under Windows PowerShell too.
    [switch]$CheckManifestOnly
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

. (Join-Path $PSScriptRoot 'lib\QemuRuntimePins.ps1')

$repoRoot = [System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$manifestPath = Join-Path $repoRoot 'runtime\qemu-manifest.json'
$pinsPath = Join-Path $repoRoot 'runtime\qemu-runtime-pins.json'
if ($CheckManifestOnly) {
    try {
        Assert-QemuPinsMatchManifest -PinsPath $pinsPath -ManifestPath $manifestPath
    } catch {
        Write-Host $_.Exception.Message
        exit 1
    }
    exit 0
}

$runtime = (Get-Content -LiteralPath $manifestPath -Raw | ConvertFrom-Json).runtime
$version = [string]$runtime.version

if ([string]::IsNullOrWhiteSpace($PayloadPath)) {
    $PayloadPath = Join-Path $repoRoot "out\qemu-runtime\qemu-$version"
}
$PayloadPath = [System.IO.Path]::GetFullPath($PayloadPath).TrimEnd([System.IO.Path]::DirectorySeparatorChar)
$payloadManifestPath = Join-Path $PayloadPath 'qemu-runtime-files.json'
if (-not (Test-Path -LiteralPath $payloadManifestPath -PathType Leaf)) {
    throw "Not a prepared QEMU payload (no qemu-runtime-files.json): $PayloadPath. Prepare it with scripts\prepare-qemu-payload.ps1."
}

$payloadManifest = Get-Content -LiteralPath $payloadManifestPath -Raw | ConvertFrom-Json
if ([string]$payloadManifest.version -ne $version) {
    throw "The payload is QEMU $($payloadManifest.version); runtime\qemu-manifest.json names $version."
}
if (([string]$payloadManifest.binaryInstallerSha512).ToLowerInvariant() -ne ([string]$runtime.installerSha512).ToLowerInvariant()) {
    throw 'The payload was not unpacked from the installer runtime\qemu-manifest.json pins.'
}

if ($Check) {
    Assert-QemuPinsMatchManifest -PinsPath $pinsPath -ManifestPath $manifestPath
    Assert-QemuPayloadMatchesPins -PayloadPath $PayloadPath -PinsPath $pinsPath
    Write-Host "The payload matches runtime\qemu-runtime-pins.json."
    return
}

# Hashes are computed here from the files themselves, not copied from the payload's own list.
$files = @(Get-ChildItem -LiteralPath $PayloadPath -Recurse -File -Force |
    Where-Object { $_.FullName -ne $payloadManifestPath } |
    ForEach-Object {
        [pscustomobject]@{
            Path = [System.IO.Path]::GetRelativePath($PayloadPath, $_.FullName).Replace('\', '/')
            Size = $_.Length
            Sha256 = (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
        }
    } | Sort-Object { $_.Path.ToLowerInvariant() })
if (-not ($files | Where-Object Path -eq 'qemu-system-x86_64.exe')) {
    throw "The payload has no qemu-system-x86_64.exe: $PayloadPath"
}

$lines = [System.Collections.Generic.List[string]]::new()
$lines.Add('{')
$lines.Add('  "schemaVersion": 1,')
$lines.Add("  `"version`": $($version | ConvertTo-Json),")
$lines.Add("  `"installerSha512`": $(([string]$runtime.installerSha512).ToLowerInvariant() | ConvertTo-Json),")
$lines.Add('  "files": [')
for ($index = 0; $index -lt $files.Count; $index++) {
    $file = $files[$index]
    $comma = if ($index -lt $files.Count - 1) { ',' } else { '' }
    $lines.Add("    { `"path`": $($file.Path | ConvertTo-Json), `"size`": $($file.Size), `"sha256`": `"$($file.Sha256)`" }$comma")
}
$lines.Add('  ]')
$lines.Add('}')
[System.IO.File]::WriteAllLines($pinsPath, $lines, [System.Text.UTF8Encoding]::new($false))

Assert-QemuPayloadMatchesPins -PayloadPath $PayloadPath -PinsPath $pinsPath
Write-Host "Wrote $($files.Count) pins for QEMU $version to $pinsPath"
Write-Host 'Review the diff, run scripts\check.ps1 and commit the file.'
