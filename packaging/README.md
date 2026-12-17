# Packaging

This folder holds the Windows installer (`DexTor.Installer`, an MSI), the setup bootstrapper
(`DexTor.Setup`, a WiX Burn bundle) with its theme and translations, and the manifest and
tiles of the Microsoft Store package (`DexTor.Store`, built by
`scripts\build-store-package.ps1`).

## Portable build

From the repository root:

```bat
build-portable.bat 0.1.0
```

The script builds a portable edition in the spirit of balenaEtcher Portable: **one**
self-contained file, `out\DexTorOS-Portable-<version>-win-x64.exe`. The version is the first
argument; the wizard shows it as a hint when the pointer rests on the DexTor OS logo, and it
is on the first line of the USB creation log.

Nothing is installed and .NET is not required; to remove the program, delete the file. The
image cache, the QEMU runtime and the USB creation log live only in the user's local
application data folder, `%LOCALAPPDATA%\DexTor`.

The file runs as it is: .NET loads its assemblies from the file into memory and unpacks nothing
into `%TEMP%`. Do not add `IncludeAllContentForSelfExtract` or
`IncludeNativeLibrariesForSelfExtract` to the build - with them the program's code, including
the copy that runs as administrator, would be loaded from a folder any program of the user can
write to; the test suite fails if either appears, and the build stops if a library is left
outside the file. The QEMU manifest the file carries is written to
`%LOCALAPPDATA%\DexTor\Runtime\qemu-manifest.json`.

- Downloads resume: after a cancel, a dropped connection or closing the launcher, the part
  already downloaded is kept and the next download continues from there.
- Every start cleans up what interrupted runs left behind: abandoned extractions, old QEMU
  versions and stale USB write requests. Once the release index has been read, images of
  previous versions are removed too. The verified current image and runtime stay, so they are
  not downloaded again.
- The QEMU runtime is taken from Stefan Weil's QEMU for Windows installer, downloaded from
  DexTor's unmodified mirror (https://github.com/dextoros/qemu-runtime) or, if that cannot be
  reached, from qemu.weilnetz.de, and accepted only with the SHA-512 pinned in
  `runtime/qemu-manifest.json`. The installer is run without administrator rights
  (`RunAsInvoker`) only to unpack it into `%LOCALAPPDATA%\DexTor\Runtime`.
  The shortcuts and registry entries that installer adds for that folder are removed right
  away and again on every start.
- Of what the installer unpacks, only the files pinned in `runtime/qemu-runtime-pins.json` are
  kept - the SHA-256 and size of each, compiled into the launcher. The same list is checked
  before every start, and a file in the runtime folder that it does not name is deleted (in a
  downloaded runtime) or refused (in a runtime that came with an installed or Store launcher).
  The portable file never uses a `runtime\qemu` folder lying beside it.

The USB provisioner is built into the same file: to write a drive, the launcher restarts itself
with administrator rights in `--provision` mode. No second `.exe` is unpacked next to it. The
elevated copy checks the request file against the SHA-256 on its command line, and the image
against its release statement signed by the DexTor OS release key (DXSIG1: Ed25519 and
ML-DSA-65, both required; size, SHA-256 and SHA-512 computed by the elevated copy itself) before
it touches the disk, and reports through a named pipe; it writes no file into the user's folders.

The administrator prompt (UAC) appears when writing to the drive begins, and when the user
chooses to enable the Windows Hypervisor Platform. It cannot be avoided: writing to a physical
disk and turning on a Windows feature both require administrator rights. The prompt names an
"unknown publisher" until the file is signed with a code-signing certificate. The script signs
the result itself when a certificate is configured:

```bat
set DEXTOR_SIGN_THUMBPRINT=<certificate thumbprint in the store>
rem or
set DEXTOR_SIGN_PFX=C:\path\to\certificate.pfx
set DEXTOR_SIGN_PASSWORD=<password>
build-portable.bat
```

`signtool.exe` comes from the Windows SDK; without the SDK it is downloaded from Microsoft's
official NuGet package (`scripts\get-signtool.ps1`, into `out\tools`, nothing installed).
Without a certificate, signing is skipped. The `.pfx` password never appears on a command
line: `scripts\import-signing-pfx.ps1` reads it from the environment, imports the certificate
into the current user's store for the duration of signing, and `signtool` is given the
thumbprint.

### Test signing

Until a certificate from a trusted authority is in place, test builds are signed with a
self-signed "DexTor OS (test)" certificate:

```powershell
.\scripts\new-test-signing-certificate.ps1        # once; prints the thumbprint
set DEXTOR_SIGN_THUMBPRINT=<thumbprint> && build-portable.bat
.\scripts\build-release.ps1 -Version 0.1.0 -Mode TestSigned -CertificateThumbprint <thumbprint>
```

The private key is created non-exportable in the current user's store on the build machine.
Only `out\signing\DexTorOS-Test.cer` leaves it. On a test PC, once, as administrator:

```powershell
powershell -ExecutionPolicy Bypass -File trust-test-certificate.ps1 -Certificate DexTorOS-Test.cer   # -Remove undoes it
```

UAC then shows "Verified publisher: DexTor OS". **Browsers, SmartScreen and other PCs do not
trust the test signature**: for them the file is still unsigned. Public builds need a
certificate from a trusted authority (OV/EV or Azure Trusted Signing) and the `SignedRelease`
mode.

## Windows installer

To check the MSI and the setup locally without a production certificate:

```powershell
.\scripts\build-release.ps1 -Version 0.1.0 -Mode UnsignedTest
```

The result appears in `out\release\0.1.0\packages`. Such a package is for testing only: Windows
warns about an unknown publisher.

If the local or CI account cannot reach Windows Installer for the ICE validation, `UnsignedTest`
alone accepts `-SkipMsiValidation`. In `SignedRelease` the validation cannot be turned off.

`SignedRelease` is the mode for public releases. It requires a production certificate and
signs the launcher's files, the MSI, the inner Burn engine and the final setup. A QEMU payload
is optional (`-QemuRuntimePath`); without it the installed launcher downloads the pinned
runtime itself. Bundled QEMU files are packaged unchanged and are not signed: the launcher
starts them only with their pinned SHA-256, which a signature would change.

To prepare the pinned, minimal QEMU payload from Stefan Weil's Windows installer:

```powershell
.\scripts\prepare-qemu-payload.ps1
```

The script downloads the installer from `sourceUrl` (DexTor's mirror) and then, if needed, from
each of `fallbackSourceUrls` (qemu.weilnetz.de), checks the pinned SHA-512 after every download
and records the URL that produced the verified file as `binarySourceUrl`. It then keeps only
`qemu-system-x86_64.exe`, its runtime dependencies and the x86 firmware and data, then writes a
complete `qemu-runtime-files.json` with SHA-256 and Authenticode status for every file.
Documentation, icons and firmware for other architectures are excluded by the declarative
policy in `runtime/qemu-manifest.json`. The result and the download cache stay under `out` and
are never committed.

The launcher trusts `runtime/qemu-runtime-pins.json`, not the payload's own list. The builds
stop when the two disagree: `build-portable.bat` checks that the pins describe the QEMU named
in `runtime/qemu-manifest.json`; `scripts\build-release.ps1` and
`scripts\build-store-package.ps1` also compare the payload they package with the pins, file by
file. After moving to another QEMU installer, regenerate the pins from a prepared payload and
commit them with the manifest:

```powershell
.\scripts\prepare-qemu-payload.ps1
.\scripts\update-qemu-runtime-pins.ps1          # -Check only compares
```

The Start Menu and Desktop shortcuts are separate components with an HKCU registry key path,
and `Launcher.exe` is a file component of its own; this resolves ICE38, ICE43, ICE57 and the
cross-component reference ICE69. The application is still installed per machine.

## Microsoft Store package

DexTor OS is published in the Microsoft Store: <https://apps.microsoft.com/detail/9N23N99XWH3V>.

`scripts\build-store-package.ps1` packs the same launcher as an MSIX package from
`DexTor.Store`. The package carries the pinned QEMU payload in `runtime\qemu`, so the Store
version never downloads QEMU - its files are checked against the same pins before every start -
and the launcher in it does not update itself: new versions come
through the Store. The script produces an unsigned upload; the Store signs the package it
distributes. With `-TestSigned` it also builds a package signed with the local test
certificate, for testing only.

## Setup appearance

The Burn bootstrapper uses `DexTor.Setup/DexTorTheme.xml`: a dark DexTor background, violet
headings and primary actions, and graphic buttons with hover, pressed and keyboard-focus states.
Its title bar remains Windows-managed. This native WiX theme does not implement the launcher's
glass effect.

Button assets are checked in under `DexTor.Setup/Assets`; regenerate them with
`DexTor.Setup/Generate-ThemeAssets.ps1`. Every asset must also be listed as a bootstrapper
payload in `Bundle.wxs`. Check the actual welcome and help windows after theme edits:
compilation alone does not validate runtime image loading.
