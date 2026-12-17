# Shared by the build scripts: the QEMU files a build ships must be exactly the files the
# launcher has pinned (runtime\qemu-runtime-pins.json, compiled into DexTor.Contracts).
# A launcher built with pins that disagree with its own payload refuses to start DexTor OS
# on every computer, so the build stops instead.

Set-StrictMode -Version Latest

$script:QemuPinsRegenerateHint = @'
To regenerate the pins from a payload you have checked:
  pwsh scripts\prepare-qemu-payload.ps1
  pwsh scripts\update-qemu-runtime-pins.ps1 -PayloadPath out\qemu-runtime\qemu-<version>
then rebuild and run scripts\check.ps1, and commit runtime\qemu-runtime-pins.json together
with the runtime\qemu-manifest.json change that made it necessary.
'@

function Get-QemuRuntimePins {
    param([Parameter(Mandatory)][string]$PinsPath)

    if (-not (Test-Path -LiteralPath $PinsPath -PathType Leaf)) {
        throw "The QEMU runtime pins are missing: $PinsPath`n$script:QemuPinsRegenerateHint"
    }
    Get-Content -LiteralPath $PinsPath -Raw | ConvertFrom-Json
}

# The pins must describe the QEMU that runtime\qemu-manifest.json names: same version, same
# installer. Needs no payload, so every build can run it.
function Assert-QemuPinsMatchManifest {
    param(
        [Parameter(Mandatory)][string]$PinsPath,
        [Parameter(Mandatory)][string]$ManifestPath
    )

    $pins = Get-QemuRuntimePins -PinsPath $PinsPath
    $runtime = (Get-Content -LiteralPath $ManifestPath -Raw | ConvertFrom-Json).runtime
    $problems = @()
    if ([string]$pins.version -ne [string]$runtime.version) {
        $problems += "version: pins $($pins.version), manifest $($runtime.version)"
    }
    if (([string]$pins.installerSha512).ToLowerInvariant() -ne ([string]$runtime.installerSha512).ToLowerInvariant()) {
        $problems += 'installerSha512 differs'
    }
    if ($problems.Count) {
        throw "runtime\qemu-runtime-pins.json does not describe the QEMU in runtime\qemu-manifest.json ($($problems -join '; ')).`n$script:QemuPinsRegenerateHint"
    }
}

# The payload folder must hold every pinned file with its pinned size and SHA-256, and no
# other file except the three the launcher writes itself. This is the check the launcher
# makes before every start (QemuRuntimePins.Verify), made at build time.
function Assert-QemuPayloadMatchesPins {
    param(
        [Parameter(Mandatory)][string]$PayloadPath,
        [Parameter(Mandatory)][string]$PinsPath
    )

    $pins = Get-QemuRuntimePins -PinsPath $PinsPath
    $root = [System.IO.Path]::GetFullPath($PayloadPath).TrimEnd([System.IO.Path]::DirectorySeparatorChar)
    if (-not (Test-Path -LiteralPath $root -PathType Container)) {
        throw "The QEMU payload folder was not found: $root"
    }

    $bookkeeping = @('.dextor-runtime.sha512', '.dextor-runtime-files.json', 'qemu-runtime-files.json')
    $pinned = @{}
    foreach ($file in $pins.files) { $pinned[([string]$file.path).ToLowerInvariant()] = $file }

    $problems = [System.Collections.Generic.List[string]]::new()
    $present = @{}
    foreach ($item in Get-ChildItem -LiteralPath $root -Recurse -Force) {
        $relative = [System.IO.Path]::GetRelativePath($root, $item.FullName).Replace('\', '/')
        if ($item.Attributes -band [System.IO.FileAttributes]::ReparsePoint) {
            $problems.Add("link in the payload: $relative")
            continue
        }
        if ($item.PSIsContainer) { continue }
        $key = $relative.ToLowerInvariant()
        if ($pinned.ContainsKey($key)) {
            $present[$key] = $true
            $pin = $pinned[$key]
            if ($item.Length -ne [long]$pin.size) {
                $problems.Add("size differs: $relative (payload $($item.Length), pinned $($pin.size))")
            } elseif ((Get-FileHash -LiteralPath $item.FullName -Algorithm SHA256).Hash.ToLowerInvariant() -ne ([string]$pin.sha256).ToLowerInvariant()) {
                $problems.Add("SHA-256 differs: $relative")
            }
        } elseif ($bookkeeping -notcontains $relative) {
            $problems.Add("not pinned: $relative")
        }
    }
    foreach ($key in $pinned.Keys) {
        if (-not $present.ContainsKey($key)) { $problems.Add("pinned but missing: $($pinned[$key].path)") }
    }

    if ($problems.Count) {
        $shown = @($problems | Sort-Object | Select-Object -First 20)
        $more = if ($problems.Count -gt $shown.Count) { "`n  ... and $($problems.Count - $shown.Count) more" } else { '' }
        throw ("The QEMU payload in $root disagrees with runtime\qemu-runtime-pins.json " +
            "($($problems.Count) difference(s)); the launcher would refuse to start it:`n  " +
            ($shown -join "`n  ") + $more + "`n$script:QemuPinsRegenerateHint")
    }
}
