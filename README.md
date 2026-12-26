# FastX Image Bridge

[![CI](https://github.com/stevensoriano/fastx-image-bridge/actions/workflows/ci.yml/badge.svg)](https://github.com/stevensoriano/fastx-image-bridge/actions/workflows/ci.yml)
[![CodeQL](https://github.com/stevensoriano/fastx-image-bridge/actions/workflows/codeql.yml/badge.svg)](https://github.com/stevensoriano/fastx-image-bridge/actions/workflows/codeql.yml)
[![License](https://img.shields.io/github/license/stevensoriano/fastx-image-bridge)](LICENSE)

Event-driven bidirectional PNG clipboard synchronization between a Windows workstation and one FastX X11 session over one persistent PuTTY/Plink SSH connection.

## Features

- Uses `AddClipboardFormatListener` and `WM_CLIPBOARDUPDATE` with a 100 ms debounce instead of polling the Windows clipboard.
- Keeps one authenticated Plink process alive for both transfer directions until disconnect or failure.
- Reconnects transient failures with bounded exponential backoff and jitter.
- Shows connected, reconnecting, disconnected, error, and shutdown state in a tray icon.
- Prevents clipboard bounce with SHA-256-based one-shot echo suppression.
- Rejects oversized or malformed PNG data before decoding or clipboard writes.
- Rotates payload-free diagnostics on Windows and the remote host.
- Discovers a usable FastX authority generically, with an explicit display option when required.

## Architecture

The Windows tray application owns clipboard events, validation, connection state, and the persistent Plink child process. Plink starts the Python helper over SSH and uses its standard input and output as a duplex framed stream. The helper validates frames, writes remote PNG data through `xclip`, and observes the X11 clipboard for images returning to Windows.

See [Architecture](docs/architecture.md) for component and lifecycle details and [Protocol](docs/protocol.md) for the wire format.

## Security model

Authentication is delegated to PuTTY Pageant; the application does not store a private key or password. Every connection runs Plink in batch mode with a configured host-key fingerprint. Plink is launched without a local command shell: configuration values are narrowly validated and passed through separate `ProcessStartInfo.ArgumentList` entries.

The bridge is intentionally narrow: PNG only, bounded frame and image dimensions, no clipboard payloads in logs, and no automatic trust-on-first-use. The SSH exec request transmits a remote command built from fixed tokens plus narrowly validated, metacharacter-free values; the remote account and server shell remain part of the trust boundary. Review [Security](docs/security.md) before enabling a connection.

## Prerequisites

### Windows

- Windows 10 or Windows 11 on x64.
- A FastX SSH account and a running X11 session.
- PuTTY, Plink, and Pageant from a trusted distribution.
- An SSH key loaded in Pageant.
- The .NET 10 Desktop Runtime for a framework-dependent build. Self-contained release builds include the runtime.

### Remote host

- Python 3.10 or newer.
- `xclip` available at `$HOME/.local/bin/xclip` or on `PATH`, and `xdpyinfo` available on `PATH`.
- Read access to the selected Xauthority file and the corresponding X11 socket.
- Permission to install one executable script in a user-controlled directory.

## Quick start

### Windows

1. Download a release archive from the [Releases page](https://github.com/stevensoriano/fastx-image-bridge/releases) if one is available, or [build the application locally](#build-and-test).
2. Install PuTTY and load the SSH private key into Pageant.
3. Start `FastXImageBridge.exe` once. The application creates a safe, unconfigured `settings.json` in `%LOCALAPPDATA%\FastXImageBridge`, offers to open that folder, and exits without starting Plink.
4. Copy [`settings.example.json`](settings.example.json) into that per-user directory as `settings.json`, replacing the generated file.
5. Edit every environment-specific value. Verify the server host-key fingerprint through an independent trusted channel.
6. Set `Configured` to `true` only after the settings are complete, then start the application again.

The application is deliberately inert while `Configured` is `false`.

### Remote helper

Transfer `cluster/x11-image-bridge` to the remote account, then install it with owner-only permissions. One possible user-level installation is:

```sh
python3 --version
command -v python3
command -v xclip
install -d -m 700 "$HOME/.local/bin"
install -m 700 x11-image-bridge "$HOME/.local/bin/x11-image-bridge"
"$HOME/.local/bin/x11-image-bridge" --help
```

Use `command -v python3` and `readlink -f "$HOME/.local/bin/x11-image-bridge"` to obtain the absolute values for `RemotePython` and `RemoteHelper`. The helper refuses to run without `--stdio`; the Windows application supplies that flag.

When `--xclip` is omitted, the helper prefers an executable `$HOME/.local/bin/xclip` and then resolves `xclip` from `PATH`.

### Configuration

| Setting | Purpose |
| --- | --- |
| `Configured` | Safety gate. Must be `true` before any connection starts. |
| `PlinkPath` | Absolute Windows path to `plink.exe`. |
| `Host` and `User` | SSH destination used by Plink. |
| `HostKeyFingerprint` | Exact modern PuTTY SHA-256 host-key fingerprint for strict pinning, including the algorithm, bit count, and `SHA256:` prefix. RSA, ECDSA, and Ed25519 forms are supported. |
| `RemotePython` | Absolute path to Python 3.10 or newer on the remote host. |
| `RemoteHelper` | Absolute path to the installed helper. |
| `AutoDiscoverDisplay` | When `true`, use a valid inherited display or scan bounded FastX authority candidates. |
| `RemoteDisplay` and `RemoteXauthority` | Explicit X11 selection. Provide both when auto-discovery is disabled. |

Automatic selection first accepts a usable inherited `DISPLAY`/`XAUTHORITY` pair. It then examines and stats at most 32 authority-file candidates yielded below `$HOME/.fastx_server`, orders that bounded set by modification time, matches numeric displays to live X11 sockets, and validates candidates with `xdpyinfo`. Explicit display and authority values never fall back to another session if validation fails.

## Usage and tray states

After configuration, launch the application normally. It starts in the notification area and connects immediately.

| Color | State | Meaning |
| --- | --- | --- |
| Green | Connected | The persistent bridge session is ready. |
| Gold | Connecting or Reconnecting | A connection attempt or backoff cycle is active. |
| Red | Disconnected or Error | Sync is stopped, or authentication/host-key validation requires attention. |
| Gray | Stopping | Resources are being shut down. |

The tray menu shows the current state and provides `Reconnect`, `Disconnect`, `Open log folder`, and `Exit` actions. A notification appears each time the bridge connects or reconnects. If local logging becomes unavailable, the tooltip and menu report that condition while synchronization continues.

Windows diagnostics are stored at `%LOCALAPPDATA%\FastXImageBridge\bridge.log` with five rotating backups. Remote diagnostics default to `$HOME/.local/state/x11-image-bridge/bridge.log` with five rotating backups.

## Size limits and loop prevention

Each PNG payload is limited to 50 MiB, each dimension to 16,384 pixels, and the total image to 100,000,000 pixels. Images outside these limits are skipped instead of blocking the bridge. A skipped Windows image raises a rate-limited tray notification; a skipped X11 image is recorded in the remote log.

Frames carry a SHA-256 digest. Both endpoints maintain a one-shot suppression token for the image just written from the connection, so that clipboard update is not sent back. The token is consumed by the next distinct clipboard observation; legitimate A-B-A copying remains possible.

## Limitations

- Only images are synchronized. Text, files, and other clipboard formats are ignored.
- X11 images must be offered as `image/png`.
- Transparency is not preserved on the Windows clipboard. Transparent areas are placed on a light gray background.
- One bridge connects one Windows user session to one X11 session.

## Troubleshooting

- **Configuration dialog appears:** confirm the file is named `settings.json` in `%LOCALAPPDATA%\FastXImageBridge` and that `Configured` is `true`.
- **Startup error names a setting:** correct that value in `settings.json`. Values may not contain spaces or shell metacharacters beyond those shown in the example.
- **Authentication error:** load the correct key in Pageant and verify that the SSH account accepts it. Plink runs non-interactively.
- **Host-key error:** compare `HostKeyFingerprint` with a value obtained through a trusted channel. Do not weaken or remove pinning.
- **No usable X11 session:** confirm a FastX session is running and that `xdpyinfo` works for it, or configure `RemoteDisplay` and `RemoteXauthority` explicitly.
- **Remote helper does not start:** confirm Python 3.10+, `xclip`, executable permissions, and the absolute helper path.
- **Image skipped:** inspect the tray notification and payload-free logs for a size, format, resource, or busy-clipboard event.
- **Repeated reconnecting:** inspect both logs, then test the same host, user, key, and host-key fingerprint with Plink in batch mode.

Do not paste unsanitized settings, Xauthority contents, authentication output, or clipboard data into an issue.

## Build and test

Install the .NET 10 SDK and Python 3.10 or newer, then run:

```powershell
dotnet restore FastXImageBridge.sln
dotnet build FastXImageBridge.sln -c Release --no-restore
dotnet run --project tests/FastXImageBridge.SelfTests -c Release
python cluster/test_x11_image_bridge.py
pwsh -NoProfile -File scripts/test-verify-public-source.ps1
pwsh -NoProfile -File scripts/verify-public-source.ps1
dotnet format FastXImageBridge.sln --verify-no-changes --no-restore
```

Tests do not require access to a live FastX environment.

To produce a single-file executable that needs the .NET 10 Desktop Runtime:

```powershell
dotnet publish src/FastXImageBridge/FastXImageBridge.csproj -c Release -r win-x64 --self-contained false -o publish
```

Use `--self-contained true` to include the runtime.

## Releases and code signing

Version tags matching `vMAJOR.MINOR.PATCH` produce two Windows x64 archives and `SHA256SUMS.txt`. For the `v1.0.0` release, the files are:

- `fastx-image-bridge-1.0.0-win-x64-framework-dependent.zip` — smaller; requires the .NET 10 Desktop Runtime.
- `fastx-image-bridge-1.0.0-win-x64-self-contained.zip` — larger; includes the .NET runtime.
- `SHA256SUMS.txt` — uppercase SHA-256 values for both archives.

Download all three files, then compare the freshly computed hashes with the two entries in `SHA256SUMS.txt`:

```powershell
Get-FileHash .\fastx-image-bridge-1.0.0-win-x64-*.zip -Algorithm SHA256
Get-Content .\SHA256SUMS.txt
```

**Release executables are unsigned.** Because they are not Authenticode-signed, Windows may show a reputation warning. Build from a reviewed tag if local policy does not permit unsigned executables.

## Contributing

Read [CONTRIBUTING.md](CONTRIBUTING.md) and the [Code of Conduct](CODE_OF_CONDUCT.md) before opening a pull request. Security vulnerabilities belong in a [private security advisory](https://github.com/stevensoriano/fastx-image-bridge/security/advisories/new), not a public issue.

## License

Licensed under the [Apache License 2.0](LICENSE).
