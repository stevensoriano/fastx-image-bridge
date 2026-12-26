# Security Model

## Trust boundary

FastX Image Bridge joins two security domains: the interactive Windows user session and one remote FastX X11 session. The SSH server, selected host key, user account, Pageant key, remote helper file, Xauthority file, and local executable must already be trusted. The bridge does not make an untrusted remote desktop safe.

Only PNG clipboard images cross the bridge. Text, files, HTML, and arbitrary clipboard formats are outside scope.

## Authentication and host identity

Plink performs SSH authentication with keys already loaded in PuTTY Pageant. FastX Image Bridge does not read, copy, persist, or prompt for a private key or password.

`HostKeyFingerprint` is mandatory and passed to Plink with `-hostkey` in `-batch` mode. This prevents interactive trust-on-first-use and rejects an unexpected server key. Obtain the fingerprint through an independent trusted channel. A host-key mismatch is a fatal state, not a reconnect loop.

## Process and argument safety

Configuration is allowlisted before process creation:

- Windows executable paths, SSH host and user, fingerprints, remote absolute paths, and display values must match narrow formats.
- `ProcessStartInfo.ArgumentList` passes each Plink argument separately.
- `UseShellExecute` is disabled, so no local command shell is invoked for Plink.
- The SSH exec request transmits a remote command built from fixed tokens plus narrowly validated, metacharacter-free values.

The SSH server may run that remote command through the account shell. The remote account and server shell therefore remain in the trust boundary.

The settings file stores connection metadata only. It must never contain a password, private key, Pageant secret, Xauthority cookie, or access token.

## Remote helper and X11 authority

Install `cluster/x11-image-bridge` in a user-controlled location with mode `0700` and review changes before replacing it. Use a Python 3.10+ interpreter from a trusted installation. Limit write access to the SSH account.

Automatic FastX discovery stays below the current user's `.fastx_server` directory. It inspects at most 32 authority paths, newest first within that set, at most 1 MiB per file, and at most 256 records. Candidate display numbers must have a matching X11 socket and pass a bounded `xdpyinfo` probe. Cookie bytes are never logged.

Explicit `RemoteDisplay` and `RemoteXauthority` values fail rather than falling back to another session. Use explicit selection when several sessions are active or site layout differs from generic discovery.

## Bounded untrusted inputs

Before decode or clipboard use, both endpoints require:

- A 44-byte versioned header and valid SHA-256 digest.
- No more than 50 MiB of encoded PNG data.
- Valid PNG signature and first `IHDR`.
- Dimensions no larger than 16,384 by 16,384.
- No more than 100,000,000 pixels.
- Bounded subprocess timeouts and clipboard retries.

Large or malformed images are skipped and reported without continuing to allocate unbounded memory.

## Log hygiene

Windows logs controlled event names, numeric values, delays, and SHA-256 digests. It does not log Plink standard error verbatim. Remote logs are structured JSON lines containing controlled metadata, sizes, and shortened digests. Neither side logs PNG bytes, base64 payloads, Xauthority cookies, settings contents, or authentication material.

Windows logs rotate at 5 MiB with five backups. Remote logs use the same default rotation. Sanitize even payload-free logs before sharing because timing, paths, host context, and numeric diagnostics may still be sensitive.

## Unsigned release verification

GitHub Release executables are not Authenticode-signed. Download only from the repository's Releases page, verify the archive against `SHA256SUMS.txt` from the same release, and inspect the tag and workflow result. If organizational policy requires signed software, build from a reviewed tag in the approved environment rather than bypassing policy.
