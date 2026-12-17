# Security policy

The launcher writes raw disks with administrator rights and provides guest-managed private
storage, so we take security reports seriously.

## Reporting a vulnerability

Please report it **privately** through GitHub:
[Report a vulnerability](https://github.com/dextoros/dextor-launcher/security/advisories/new).
Do not open a public issue.

Include, if you can:

- the launcher version (rest the pointer on the DexTor OS logo in the wizard window to see it)
  and your Windows version;
- what an attacker can do, and the steps to reproduce it;
- a proof of concept, logs or a diagnostic report, with personal data removed.

We aim to acknowledge the report within 3 working days, keep you informed while we work on a fix,
and credit you in the release notes unless you prefer otherwise.

## Supported versions

Only the latest release receives security fixes.

## Scope

In scope: the launcher, the elevated USB provisioner, the session host, the installer, the
Microsoft Store package and the update flow in this repository. QEMU and the DexTor OS guest are
separate projects; report issues in them to their maintainers, or to us if you are unsure where they belong.

## What the launcher does and does not protect

The README states what the launcher checks and what it leaves unchecked:
[what is verified, and what is not](README.md#what-is-verified-and-what-is-not) and
[what the VM can reach on your computer](README.md#what-the-vm-can-reach-on-your-computer).
In short:

- A DexTor OS image is downloaded, written to a drive and started inside Windows only with a
  release statement signed by the DexTor OS release key that states the image's size, SHA-256
  and SHA-512. The signature is DXSIG1: Ed25519 and ML-DSA-65, both required (see below). An
  older signed image is still a signed image: protection against being given an old release is
  partial.
- The elevated process that writes the drive trusts its command line, the signed release
  statement and nothing else it is handed from the user's folders.
- The launcher's checks do not apply when a PC is booted from the stick directly.
- The VM is not isolated from the Windows host's network services: QEMU user-mode networking
  lets the guest reach services listening on the host and on the local network. The VM has no
  shared folders, forwarded ports, host USB devices or microphone.
- A program already running under the same Windows account, or as administrator, is outside
  what the launcher can defend against.

A report that shows any of the checks above can be bypassed is in scope. The limits listed
above are known; reports that improve on them are welcome.

## Post-quantum image signatures

The release statement of a DexTor OS image is signed with DXSIG1, a hybrid of Ed25519 and
ML-DSA-65 (FIPS 204). Both halves must verify, so a forgery needs a break of both schemes: a
quantum computer able to break Ed25519 is not enough on its own. There is no fallback to the
earlier ECDSA P-256 signature. The public key built into the launcher, id `os-image-2026-12`,
has the SHA-256 fingerprint

```text
2a9141fad749f41ff5430a24192b42352694b598d7f0b30c7463ee319748fe0e
```

The wizard shows its first 20 bytes under *Signing key* in the image step. The README describes
[the format and the checks](README.md#post-quantum-image-signatures), and what is not
post-quantum yet: TLS to dextoros.com, the QEMU runtime's pinned hashes and the launcher's own
files. A way to make the launcher accept an image whose statement verifies under only one of the
two schemes, or under a key other than this one, is in scope.

## Secure Storage

The private storage `data.img` is encrypted with LUKS by DexTor OS inside the VM; the launcher
never asks for, receives or stores the storage password and does not decrypt the storage. During
an OS update it copies the encrypted storage to the computer, checks the copy with SHA-256 before
the stick is erased and the restored storage after it. A way to make the launcher lose, replace
or expose a storage - for example to restore an older copy over a newer one without the user's
confirmation, or to get the password or decrypted data out of the launcher - is in scope.
Weaknesses in the encryption itself belong to DexTor OS. The README's
[cryptography overview](README.md#cryptography-and-post-quantum-protection) lists what is
protected, with which algorithms, and what is not post-quantum.

## Coordinated disclosure

Please allow up to 90 days from your initial report for investigation and a fix, or disclose
after a fix is released if that happens sooner. Any extension should be explicitly agreed
with you; reporting does not require waiting indefinitely for a fix.

Test only on systems and USB drives you own or have permission to test. Avoid disruption,
denial of service, and access to other people's data. If you encounter personal data,
stop testing and report the minimum details needed to explain the issue privately.
Section 3 of the [EULA](EULA.md) allows testing, analysis and reverse engineering of the
official release binaries for this research.

This policy does not grant rights over third-party systems or components. Third-party
licenses remain applicable.
