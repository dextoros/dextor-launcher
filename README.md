<div align="center">

<img src="docs/logo.svg" alt="DexTor OS" width="120">

# DexTor OS for Windows

**One USB drive. DexTor OS in a window on Windows or booted on a compatible PC.**

[![Build](https://github.com/dextoros/dextor-launcher/actions/workflows/build.yml/badge.svg)](https://github.com/dextoros/dextor-launcher/actions/workflows/build.yml)
[![Platform](https://img.shields.io/badge/platform-Windows%2011%20x64-0f172a?logo=windows11&logoColor=white)](#requirements)
[![.NET](https://img.shields.io/badge/.NET-10-512bd4?logo=dotnet&logoColor=white)](https://dotnet.microsoft.com/)
[![Release](https://img.shields.io/github/v/release/dextoros/dextor-launcher?include_prereleases&color=8b5cf6)](https://github.com/dextoros/dextor-launcher/releases)
[![License](https://img.shields.io/badge/license-source--available-8b5cf6)](LICENSE)

[Website](https://dextoros.com) · [Microsoft Store](https://apps.microsoft.com/detail/9N23N99XWH3V) · [Download](https://github.com/dextoros/dextor-launcher/releases) · [Report a bug](https://github.com/dextoros/dextor-launcher/issues/new?template=bug_report.yml) · [Suggest a feature](https://github.com/dextoros/dextor-launcher/issues/new?template=feature_request.yml)

<img src=".github/assets/screenshots/welcome.png" alt="The DexTor OS setup wizard" width="760">

</div>

---

The DexTor OS launcher is a single Windows program that turns an ordinary USB stick into a
DexTor OS drive, and then starts DexTor OS from it. The same stick works two ways:

- **Inside Windows** - DexTor OS runs in its own window on a pinned QEMU with the
  Windows Hypervisor Platform. QEMU - Stefan Weil's QEMU for Windows build, unmodified - is
  downloaded from DexTor's [mirror](https://github.com/dextoros/qemu-runtime) (qemu.weilnetz.de
  as fallback), checked against a pinned SHA-512 and unpacked into a per-user cache; it is not
  added to the system `PATH`. Before every start each of its files is checked against a SHA-256
  list built into the launcher, and its folder may hold nothing else except the launcher's own
  file lists.
- **Direct boot** - on a compatible PC, restart and pick the stick in the boot menu.

Both modes provide the same `data.img` on the stick to DexTor OS. The guest OS is responsible
for setting up and unlocking its LUKS-encrypted storage; this repository contains the launcher
and documents the guest integration contract.

This repository is the complete source code of the launcher. We publish it so anyone can see
exactly what it does on a computer and to a USB drive - and what it does not.

How the image, the private storage and the downloads are protected, with which algorithms, and
what is not post-quantum yet: [cryptography and post-quantum protection](#cryptography-and-post-quantum-protection).

## Highlights

|  |  |
|---|---|
| 🛡️ **Nothing is erased without asking** | Before any write you see the drive letter, physical disk, model and size, and confirm. System, boot, read-only and non-USB disks are refused outright. |
| ✅ **Verified image and USB writes** | The image is used only when its release statement - name, version, size, SHA-256 and SHA-512 - is signed by the DexTor OS release key built into the launcher, and the downloaded file matches it. The elevated process that writes the drive checks the statement and the image again itself, then verifies the raw USB write and the system-image copy before marking the drive ready. Before every start inside Windows the launcher hashes the system image again and starts it only with that signed statement. See [what is verified, and what is not](#what-is-verified-and-what-is-not). |
| ⚛️ **Post-quantum image signatures** | The release statement is signed with DXSIG1: a classical Ed25519 signature and a post-quantum ML-DSA-65 (FIPS 204) signature over the same bytes, and both must verify. A forger would have to break both schemes; a future quantum computer that breaks Ed25519 is not enough. There is no fallback to the earlier ECDSA signature. See [cryptography and post-quantum protection](#cryptography-and-post-quantum-protection). |
| 🔐 **Private storage** | A dedicated `data.img` is provided to DexTor OS for guest-managed LUKS encryption; the launcher never sees the password. An OS update keeps the storage: it is copied to the computer, verified, and restored byte for byte onto the updated stick. The launcher prevents concurrent DexTor sessions for the same storage; it does not hold an exclusive file handle throughout the session. See [Secure Storage](#secure-storage). |
| 🧳 **Portable, no system-wide installation** | One self-contained `.exe`, no separate .NET installation required. It runs from that one file and does not unpack its code into a temporary folder. Downloads, the QEMU runtime, settings and diagnostic logs are kept in `%LOCALAPPDATA%\DexTor`; QEMU is not added to `PATH`. |
| ⏯️ **Resumable and recoverable** | Downloads continue where they stopped. Creating a drive is a journaled transaction: after a crash or an unplugged stick it can be safely started again. |
| 🔑 **Administrator rights only when needed** | For USB writes, the portable executable starts a separate elevated process in provisioner mode; the wizard normally runs as you. That process accepts only the request the wizard wrote (its SHA-256 is on the command line Windows shows the prompt for) and only an image its signed release statement describes, and it reports through a named pipe instead of writing files into your profile. Enabling Windows Hypervisor Platform also needs administrator approval. |
| 🌍 **16 languages** | English, Russian, Ukrainian, German, Spanish, French, Brazilian Portuguese, Polish, Turkish, Simplified Chinese, Indonesian, Italian, Vietnamese, Hindi, Japanese and Korean - switched live, without a restart. |

## How it works

<table>
<tr>
<td width="50%"><img src=".github/assets/screenshots/this-pc.png" alt="Checking this PC"><br><sub><b>1. Check this PC</b> - Windows, memory, disk space and virtualization. The check changes nothing.</sub></td>
<td width="50%"><img src=".github/assets/screenshots/download.png" alt="Downloading and verifying DexTor OS"><br><sub><b>2. Download</b> - the image is used only after its signed release statement is verified and the file's size, SHA-256 and SHA-512 match it.</sub></td>
</tr>
<tr>
<td width="50%"><img src=".github/assets/screenshots/usb-drive.png" alt="Choosing a USB drive"><br><sub><b>3. Choose a USB drive</b> - nothing is erased until you confirm the exact drive.</sub></td>
<td width="50%"><img src=".github/assets/screenshots/creating.png" alt="Creating the drive"><br><sub><b>4. Create</b> - erase, write, verify, with live progress.</sub></td>
</tr>
<tr>
<td width="50%"><img src=".github/assets/screenshots/ready.png" alt="The drive is ready"><br><sub><b>5. Ready</b> - start DexTor OS in Windows when virtualization is available, or boot from the stick on a compatible PC.</sub></td>
<td width="50%"><b>The finished stick</b><br><sub>A hybrid drive: the verified DexTor OS live image with its own UEFI/GRUB boot paths, plus an extra NTFS partition named <code>DEXTOR</code> holding a second copy of the system image with its signed release statement (<code>system.img.statement.json</code> and <code>.dxsig</code>) and the private <code>data.img</code>.</sub></td>
</tr>
</table>

Screenshots show the English interface. The DexTor OS image version, download sizes, timings
and hardware values in them are examples; direct boot depends on compatible hardware. Guest and
Secure modes are provided by DexTor OS itself, not by the launcher.

## Architecture

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="docs/architecture-dark.svg">
  <img src="docs/architecture-light.svg" alt="Launcher components, elevated USB provisioning, and a QEMU virtual machine on the Windows host using the USB drive." width="100%">
</picture>

This is a logical component diagram, not a security boundary. QEMU and its guest VM run
on the Windows host. Session ownership prevents concurrent DexTor sessions; it is not
an exclusive file lock. Optional Windows Hypervisor Platform preparation also requires
administrator approval.

| Project | Responsibility |
|---|---|
| `DexTor.Domain` | States, events and invariants - no UI, no Win32, no QEMU |
| `DexTor.Contracts` | IPC and message contracts between processes |
| `DexTor.Application` | Use-case orchestration, preflight, localization catalog |
| `DexTor.Platform.Windows` | Win32 and device adapters |
| `DexTor.Release` | Release index, downloads and integrity checks |
| `DexTor.Creator` | Transactional USB creation |
| `DexTor.Provisioner` | The elevated USB-writing implementation |
| `DexTor.Qemu` | QEMU launch plan, QMP client, storage identity |
| `DexTor.SessionHost` | Runs and supervises the VM session, coordinates storage ownership |
| `DexTor.Updater` | Signed update flow; not used by the current builds |
| `DexTor.Support` | Support codes and diagnostic reports |
| `DexTor.Launcher` | The desktop wizard |

`guest/` documents the contract the DexTor OS side follows to find and open the private
storage in both modes.

## Cryptography and post-quantum protection

What the launcher protects with cryptography, how, and whether that holds against a future
quantum computer. Only what this repository does is listed as the launcher's; what DexTor OS
does inside the VM is named as such.

| What | How | Post-quantum |
|---|---|---|
| Origin of the DexTor OS image | A release statement signed with DXSIG1: Ed25519 and ML-DSA-65 (FIPS 204), both required, verified with Bouncy Castle against the key built into the launcher | **Yes** - a forgery needs a break of ML-DSA-65 as well as of Ed25519 |
| Integrity of the image | Size, SHA-256 and SHA-512 stated in the signed statement and computed by the launcher from the image itself | **Yes** - no known quantum attack breaks SHA-2; Grover's algorithm leaves about 128 bits of preimage resistance to SHA-256 and 256 to SHA-512 |
| Where the image is checked | Before and after the download, in the elevated process that writes the USB drive, and before every start inside Windows | - |
| Older images | The highest image version verified on this computer is remembered and an older one is refused | Not cryptographic: which release is offered is not signed, see [what is verified](#what-is-verified-and-what-is-not) |
| Secure Storage (`data.img`) | LUKS encryption, set up, unlocked and managed by DexTor OS inside the VM; the launcher never asks for, sees or stores the password | Decided by DexTor OS, not by the launcher, see [Secure Storage](#secure-storage) |
| Secure Storage during an OS update | Copied as the encrypted bytes on the stick, never decrypted or re-encrypted; the copy and the restored storage are checked with SHA-256 | The encryption is unchanged; SHA-256 checks only that nothing was lost |
| Request to the elevated USB writer | Its SHA-256 is on the command line Windows shows the administrator prompt for | Hash, not a signature |
| Connection to dextoros.com | HTTPS, to `https://dextoros.com` only, no redirects followed; the key exchange is whatever the Windows TLS stack negotiates | **No** - usually classical; the image does not depend on it |
| QEMU runtime | SHA-512 of the installer and SHA-256 of every file, pinned in the launcher | Hashes, not signatures: they do not say who built QEMU |
| The launcher's own files | The portable executable is not code-signed yet; the Store signs its package with a classical signature | **No** |

### Post-quantum image signatures

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="docs/pq-signature-dark.svg">
  <img src="docs/pq-signature-light.svg" alt="dextoros.com publishes the image, its release statement and the statement's DXSIG1 signature. The launcher builds the signed message, checks the Ed25519 half and the ML-DSA-65 half with the release key built into it, and only when both are valid checks the statement and then the image's size, SHA-256 and SHA-512. If anything fails, the image is refused with no fallback. The checks run before and after the download, when the USB drive is written and before every start in Windows." width="100%">
</picture>

**Why.** The DexTor OS image is what you type your storage password into, so the launcher must be
sure it comes from DexTor OS. Signatures such as ECDSA and Ed25519 rest on elliptic-curve
problems that a large enough quantum computer could solve with Shor's algorithm: it could compute
the private key from the public key and sign an image of its choice. No such computer is known to
exist today, but the public key is built into every copy of the launcher, so anyone can keep it
and wait; a key built into software cannot be swapped quickly, and copies already downloaded keep
the key they shipped with. So the image is signed now with a scheme that no known quantum
algorithm breaks.

**What DXSIG1 is.** A hybrid signature: an Ed25519 signature (RFC 8032) and an ML-DSA-65
signature (FIPS 204, the lattice-based NIST standard, security category 3) over the same bytes.
**Both** must verify; the launcher always checks both halves and accepts neither alone. To forge
a signature someone has to break both schemes, so it holds as long as either one does - Ed25519
if a weakness is ever found in the much younger ML-DSA, ML-DSA-65 against a quantum computer.

**What is signed.** Not the image itself, but a short release statement about it: one JSON object
with exactly six keys, sorted, without whitespace, UTF-8, without a trailing newline -

```text
{"format":"dextor-os-image-statement-v1","name":"DextorOS_1_1_62.iso","sha256":"<64 hex digits>","sha512":"<128 hex digits>","size":<bytes>,"version":"1.1.62"}
```

A statement with another key, a missing key, another format or any other spelling of the same
content is refused, so one content has exactly one signed form. Next to each image dextoros.com
publishes:

| File | Contents |
|---|---|
| `<image>.iso.statement.json` | the release statement, at most 1 KB |
| `<image>.iso.statement.json.dxsig` | the signature: standard base64 of 3373 bytes - Ed25519 (64) followed by ML-DSA-65 (3309) - and one line feed, 4501 bytes in all |

The public key, built into the launcher in
[`src/DexTor.Release/ImageSigningKey.cs`](src/DexTor.Release/ImageSigningKey.cs), is 1984 bytes:
the Ed25519 key (32) followed by the ML-DSA-65 key (1952). Its id is `os-image-2026-12`. Both halves
sign the same message M':

```text
M' = "DXSIG1" || 0x00 || SHA-256(public key) || u8(len(domain)) || domain || statement
domain = "dextor/os-image/v1"
```

The SHA-256 of the whole key ties the two halves to one key: the Ed25519 half of one key with the
ML-DSA-65 half of another signs different bytes. The domain makes a signature over an image
statement worthless for anything signed under another domain.

**How it is checked.** In [`src/DexTor.Release/Dxsig1.cs`](src/DexTor.Release/Dxsig1.cs):

1. The key must be 1984 bytes and the signature 3373; the `.dxsig` file must be exactly the
   base64 of the signature and one line feed.
2. An Ed25519 public key or signature point R of small order is refused before any library is
   called; verifiers differ on whether they accept them, and the launcher does not rely on one.
3. Ed25519 and ML-DSA-65 (pure, empty context) are both checked with Bouncy Castle, inside the
   launcher, so the answer does not depend on the Windows version. Both results are computed; the
   signature is valid only if both are.
4. The statement must be the canonical form described above.
5. On download, its `name` and `version` must be the file the server offered and the version in
   that file's name.
6. The size, SHA-256 and SHA-512 the launcher computes from the image itself must all be the
   statement's.

This happens before the image is downloaded (the statement and signature come first; with a bad
pair the image is not fetched), after the download, again in the elevated process that writes the
USB drive, and before every start of DexTor OS inside Windows. A failure at any step refuses the
image. There is no fallback: the earlier ECDSA P-256 `.iso.sig` and the `.sha256` file are not read
in any form, and no other key is accepted.

**Compare the key.** The image step of the wizard shows the key under *Signing key* as
`DexTor OS Release · 2A91 41FA D749 F41F F543 0A24 192B 4235 2694 B598`: the first 20 bytes of the
SHA-256 fingerprint of the 1984-byte public key. The full fingerprint is

```text
2a9141fad749f41ff5430a24192b42352694b598d7f0b30c7463ee319748fe0e
```

You can compute it yourself from the key in the source of this release:

```powershell
$src = Get-Content -Raw .\src\DexTor.Release\ImageSigningKey.cs
$key = [Convert]::FromBase64String([regex]::Match($src, 'FromBase64String\(\s*"([^"]+)"').Groups[1].Value)
$key.Length   # 1984
-join ([Security.Cryptography.SHA256]::Create().ComputeHash($key) | ForEach-Object { $_.ToString('x2') })
```

### Secure Storage

The private storage is the file `DEXTOR\storage\data.img` on the stick. The launcher creates it
as a sparse file that reads as zeros and attaches it to the VM as a raw disk; it never formats it. On first use
DexTor OS sets up LUKS encryption inside it, and opens it after you enter your storage
password - in a window on Windows and when a PC is booted from the stick alike (see
[`guest/welcome/README.md`](guest/welcome/README.md)). The cipher and the key derivation are
chosen by DexTor OS; the launcher does not set them.

The launcher never asks for, receives, stores or passes on the storage password, puts no
credential on QEMU's command line, in its environment or in the VM's firmware tables, and does
not decrypt, format or inspect what is inside `data.img`.

An OS update keeps the storage without opening it. The launcher copies `data.img` to this
computer as DexTor OS wrote it (blocks that are all zeros are not stored), rebuilds the image
from the copy and checks that its SHA-256 equals that of the storage read from the stick - only
then is the stick erased. After the new image is written, the storage is restored byte for byte
and its SHA-256 checked again; only then is the copy deleted. The copy on the computer is the
same encrypted data as on the stick: it is not re-encrypted, and it is no easier and no harder
to read than the stick itself. See [files kept on the Windows host](#files-kept-on-the-windows-host).

### Transport and the QEMU runtime

The index, the release statement, its signature and the image are requested from
`https://dextoros.com` only, without following redirects and within size and time limits. The
QEMU installer comes over HTTPS from DexTor's mirror on GitHub or from qemu.weilnetz.de and is
accepted only with the SHA-512 pinned in the launcher; before every start each QEMU file is
checked against its pinned SHA-256. TLS keeps a download private on the way, but the launcher
does not rely on it for integrity: a file changed on the way fails the signature or the hashes.

### What is not post-quantum yet

The signature covers the DexTor OS image. It does not cover:

- **The connection to dextoros.com.** It is HTTPS with whatever key exchange the Windows TLS stack
  negotiates, which is usually classical; the launcher does not require a post-quantum one. Someone
  who records the traffic today might decrypt it later and learn what was downloaded. The image
  does not depend on TLS: a file changed on the way fails the signature or the hashes.
- **The release index.** Which release dextoros.com offers is not signed at all; see
  [older images](#what-is-verified-and-what-is-not).
- **The QEMU runtime.** It is checked against SHA-512 and SHA-256 values built into the launcher.
  These are hashes, not signatures: they say the files are the ones this launcher was released
  with, not who built them. The best known quantum attack on SHA-2 (Grover's algorithm) still
  leaves about 128 bits of preimage resistance to SHA-256.
- **The launcher itself.** The portable executable is not code-signed yet; the Microsoft Store
  package is signed by the Store with a classical signature. Compare the SHA-256 of a download with
  the release notes, see [verify a download](#verify-a-download).
- **The private storage.** `data.img` is encrypted by DexTor OS with LUKS; the launcher neither
  encrypts it nor chooses the cipher. Shor's algorithm does not apply to symmetric disk
  encryption, but how well a storage holds up depends on the cipher, key size and key derivation
  DexTor OS uses, and on the password.
- **Direct boot.** When a PC boots from the stick, none of the launcher's checks run.

## What is verified, and what is not

- **Download.** The index, the release statement, its signature and the image are requested from
  `https://dextoros.com` only, without following redirects and within size and time limits. The
  statement names the image, its version, size, SHA-256 and SHA-512, and is signed with DXSIG1:
  Ed25519 and ML-DSA-65 (post-quantum), both required, checked with Bouncy Castle. The image is
  downloaded only after the signature holds and the statement names the file and version that
  were offered, and kept only if its size and both digests, computed by the launcher, are the
  statement's.
- **Older images.** The launcher remembers the highest image version it has verified on this
  computer and refuses an older one offered later. The version in the file name must be the one
  in the signed statement, but which release the index offers is not signed: an older signed
  release offered to a computer that has not yet verified a newer one is accepted, and a new
  installation accepts any signed release.
- **Writing the drive.** The elevated process opens the image once, computes its size, SHA-256
  and SHA-512 itself, requires a signed release statement that states them, reads only through
  that open handle, and compares what it wrote with the image.
- **Every start inside Windows.** The launcher computes the size, SHA-256 and SHA-512 of the
  system image and starts it only with a signed release statement that states them. The
  statement and its signature are taken from the stick (`system.img.statement.json` and
  `.dxsig`, written when the drive is created), from the local cache, or - when the stick holds
  the current release - from dextoros.com, and are checked against the built-in key wherever
  they came from. A drive for which none of these has them is not started: drives created
  before the DXSIG1 signature carry only the old `system.img.sig`, which is not read, and must
  be created again unless they hold the current release. The hash recorded
  on the stick only selects which copy is read. Files named by the stick's metadata are opened
  only if they are ordinary files on the stick, not links or junctions. QEMU is started only if
  its folder holds exactly the files pinned in the launcher, each with its pinned SHA-256, and
  the launcher's own file lists.

Not verified:

- that the image on a stick is the newest release - an older signed image with its own signature
  starts;
- the contents of `data.img` - it is the encrypted storage DexTor OS manages itself;
- the stick's boot partitions, and anything at all when a PC is booted from the stick directly:
  the launcher's checks apply only to starts from the launcher;
- who built QEMU - the pinned hashes say the files are the ones this launcher was released with;
  they are not signed by DexTor;
- protection from a program already running under your Windows account or as administrator: it
  can replace the launcher or its cache. The administrator prompt is not a defence against it.

## What the VM can reach on your computer

The VM gets no shared folders, no forwarded host ports, no host USB devices and no microphone,
and its control channel (QMP) is the QEMU process's standard input and output, not a network
socket.

Its network is QEMU's user-mode networking, and that does not separate the VM from the Windows
host: software inside DexTor OS can connect to services listening on the host - including ones
bound to localhost, through the address `10.0.2.2` - and to whatever the host can reach on the
local network. DNS queries are forwarded to the DNS servers Windows uses. The QEMU build the
launcher uses has no option that blocks access to the host while keeping outbound connections.
Restricting it takes a firewall inside DexTor OS; the launcher does not provide one, and whether
an image has one depends on that image.

## Requirements

- Windows 11 x64 (build 22000 or later)
- At least 6 GiB of memory, 8 GiB recommended; the VM receives 3–8 GiB depending on the host
- A USB drive of at least 8 GB, with enough capacity for two copies of the current OS image,
  at least 1 GiB of private storage and layout overhead - everything on it is erased
- Virtualization turned on, to run DexTor OS inside Windows; booting from the stick works without it
- Direct boot requires hardware and firmware supported by the selected DexTor OS image

## Files kept on the Windows host

The launcher keeps these in `%LOCALAPPDATA%\DexTor`:

- `cache\` - the current image, its release statement and the statement's signature
  (`<image>.iso.statement.json`, `.dxsig`). The pair of an earlier image stays after the image
  itself is removed, so a stick that still carries that image can be started;
- `Runtime\qemu-<version>\` - the QEMU runtime, and `Runtime\qemu-manifest.json`, the list of
  what a complete runtime contains, written by the portable executable from its own copy;
- `image-versions.json` - the highest DexTor OS image version verified on this computer and the
  SHA-256 of verified images, used to refuse an older image offered later;
- `storage-backup\` - only during an OS update: a copy of the stick's `data.img` (only the blocks
  that hold data, byte for byte as DexTor OS wrote them; the launcher does not decrypt it) and its
  manifest. It is deleted once the storage restored onto the updated stick is verified, or when
  the stick was never touched; after a failed update it is kept so it can be restored, and the
  wizard can delete it on request;
- settings, USB creation journals (`Provisioning\journal`) and recent VM session logs.

Cleanup removes obsolete downloads and selected temporary files; it does not erase all
application data after a session. The portable executable does not unpack itself: none of its
code is written to `%TEMP%`. While a drive is being written, the elevated process keeps its
diskpart script in a new folder under `%SystemRoot%\Temp` that only administrators and the
system can open, and deletes it afterwards.

To remove the launcher and its local cache, finish USB creation, close DexTor OS and the launcher,
then delete the portable executable and `%LOCALAPPDATA%\DexTor`. The Store version keeps the same
files in its package folder, `%LOCALAPPDATA%\Packages\<package family>\LocalCache\Local\DexTor`;
uninstall it from Windows Settings. This does not erase the USB drive or remove records Windows
itself may retain, such as execution history or security logs.

## Get it

- **Microsoft Store** -
  [DexTor OS in the Microsoft Store](https://apps.microsoft.com/detail/9N23N99XWH3V). The Store
  package carries QEMU inside it, so it never downloads QEMU, and new versions of the launcher
  arrive through the Store. A new version reaches the Store after Microsoft's review, so the
  Store may offer a different version than the latest release here.
- **Portable executable** - one file from
  [GitHub Releases](https://github.com/dextoros/dextor-launcher/releases); nothing is installed.
  It downloads QEMU on first use and does not update itself: get the next release the same way.

## Verify a download

Download the portable executable from [GitHub Releases](https://github.com/dextoros/dextor-launcher/releases)
and compare its SHA-256 with the value in that exact release's notes:

```powershell
Get-FileHash -Algorithm SHA256 -LiteralPath '.\DexTorOS-Portable-VERSION-win-x64.exe'
```

Replace `VERSION` with the downloaded version. A matching hash checks file integrity;
it does not establish a trusted publisher. The portable executable is currently unsigned; the
Store package is signed by the Microsoft Store. If the hash differs, do not run the file;
report the mismatch.

## Building from source

You need the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0).

```powershell
.\scripts\check.ps1          # restore, build, run the full test suite
.\run-launcher.bat           # build and start the launcher
build-portable.bat 0.1.0     # one self-contained out\DexTorOS-Portable-0.1.0-win-x64.exe
```

Signing, the MSI and the bootstrapper are described in [`packaging/README.md`](packaging/README.md).

## Feedback

We welcome bug reports and ideas:

- 🐞 [Report a bug](https://github.com/dextoros/dextor-launcher/issues/new?template=bug_report.yml)
- 💡 [Suggest a feature](https://github.com/dextoros/dextor-launcher/issues/new?template=feature_request.yml)
- 🔒 Security issues - please report them privately, see [SECURITY.md](SECURITY.md)

We do not accept pull requests; see [CONTRIBUTING.md](CONTRIBUTING.md).

## License

- **Source code:** [PolyForm Strict License 1.0.0](LICENSE).
- **Using the official release binaries:** [EULA.md](EULA.md) - personal and commercial use allowed.

DexTor OS for Windows is **source-available**, not open source. Under the PolyForm Strict License
you may read, study and audit the code, but you may not distribute it, change it or build on it.
The EULA covers the release builds that we publish - the portable executable, the installer and
the Microsoft Store package - including use inside companies and other organizations.

Third-party components keep their own licenses - see
[THIRD-PARTY-NOTICES.md](packaging/THIRD-PARTY-NOTICES.md).

<div align="center">
<sub>© 2026 DexTor OS · <a href="https://dextoros.com">dextoros.com</a></sub>
</div>
