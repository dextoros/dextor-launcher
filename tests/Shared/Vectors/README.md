# Test vectors (all keys and seeds are fixed PUBLIC TEST VALUES; hex lower-case, base64 standard with padding)

`dxsig1.json` (`format: dxsig1-kat-v2`; check the marker and refuse any other value: `dxsig1-kat-v1` files use the
old signed bytes and must not be used):
- Signed bytes: M' = "DXSIG1" || 0x00 || SHA-256(PK)(32 bytes) || u8(len(domain)) || domain || msg, where PK is the
  signer's full 1984-byte public key ed25519_pk(32) || mldsa65_pk(1952). `domain` is 1..=64 bytes in 0x21..=0x7e.
- `valid[]`: `secret_key_hex` = ed25519_seed(32) || mldsa65_seed(32). Reproduce `public_key_b64` (1984 bytes) and
  `fingerprint` (SHA-256 of it, hex) from the seeds, and `signed_bytes_hex` = M' from `public_key_b64`, `domain` and
  `msg_hex`. `signature_b64` (3373 bytes) must verify. ML-DSA signing is randomised: compare only the first 64 bytes
  (Ed25519) with your own signature.
- `invalid[]`: verifying `signature_b64` over `msg_hex` under `domain` with `public_key_b64` must fail; `error` is
  the class (`bad-signature`, `invalid-length`, `invalid-key`, `invalid-domain`), `why` explains the case.
  - `mixed-key-mixed-signature`, `mixed-key-pq-half-resigned`: public key = Ed25519 half of key A || ML-DSA half of
    key B. They fail only because M' contains SHA-256 of the whole public key; an implementation that omits the hash
    accepts the first one.
  - Vectors with `"unguarded_ed25519_accepts": true` (`ed25519-small-order-public-key`, `ed25519-small-order-r`)
    have two halves that plain RFC 8032 verifiers (OpenSSL, aws-lc, Python `cryptography` and the like) ACCEPT
    over M'. They are rejected only by the DXSIG1 rule: refuse the 7 small-order encodings (sign bit masked) for the
    public key and for R (the first 32 signature bytes). The R vector has R = identity, S = k * a mod L.
