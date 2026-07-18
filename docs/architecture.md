# Architecture

FastX Image Bridge separates Windows clipboard integration, SSH transport, and remote X11 interaction so each trust boundary remains small and testable.

## Windows event flow

1. `ClipboardMonitorWindow` registers `AddClipboardFormatListener` and receives `WM_CLIPBOARDUPDATE` on the STA user-interface thread.
2. `ClipboardDebouncer` waits for a 100 ms quiet period, coalescing rapid clipboard notifications.
3. `ClipboardService` reads an image, validates dimensions, creates a canonical pixel fingerprint, and encodes PNG into a 50 MiB bounded stream.
4. `EchoSuppressor` drops the one clipboard observation caused by the most recent remote write and suppresses unchanged observations.
5. `LatestImageQueue` retains the newest outgoing image while the writer is busy.
6. `BridgeController` frames the PNG and writes it to the active transport stream.

Incoming frames follow the reverse path: frame validation, PNG validation and decode, a bounded-retry clipboard write on the STA thread, and a one-shot suppression token armed immediately before the write.

## Persistent transport

`PlinkSession` starts one hidden `plink.exe` process for an active connection. Plink runs in batch mode, disables terminal allocation, pins the configured host key, and starts the remote Python helper with `--stdio`. The process standard input and output carry the duplex image protocol. Standard error is drained separately for bounded readiness and failure classification.

The connection becomes ready only after the helper emits a controlled `bridge_ready` JSON event on standard error. Clipboard transfers reuse the same authenticated process; they do not start Plink per image.

## Reconnection and lifecycle

`BridgeController` owns the desired connection state. Transient startup or transport failures move the tray to `Reconnecting` and use delays of 1, 2, 5, 10, 20, and 30 seconds with ±10 percent jitter. The 30-second delay is the cap. A connection that remains stable for 30 seconds resets the attempt sequence.

Authentication and host-key failures are fatal for the current request and move the bridge to `Error` until the user reconnects after correcting the environment. `Disconnect` stops reconnection without exiting. `Exit` cancels active work, closes standard input, allows a short graceful remote shutdown, and then tears down Windows resources on their owning thread.

## Tray states

| State | Color | Meaning |
| --- | --- | --- |
| `Disconnected` | Red | No connection is requested. |
| `Connecting` | Gold | The initial Plink process is starting. |
| `Connected` | Green | The helper is ready and both transfer loops are active. |
| `Reconnecting` | Gold | A transient failure is waiting or retrying. |
| `Error` | Red | Authentication or host-key validation needs intervention. |
| `Stopping` | Gray | The application is releasing resources. |

A separate health indicator changes the tooltip and status text when the Windows log cannot be written.

## Remote X11 flow

The Python helper is an explicitly started stdio endpoint, not a FastX plugin or autostart process. It:

1. Resolves an explicit display, a usable inherited display, or a bounded FastX authority candidate.
2. Validates the selection with a four-second `xdpyinfo` probe.
3. Reads framed PNG data from standard input and writes it to the X11 clipboard with `xclip`.
4. Checks the X11 clipboard at a default 500 ms interval for `image/png` and writes new framed images to standard output.
5. Applies the same encoded-size, dimension, pixel, digest, and one-shot suppression limits.
6. Emits structured payload-free diagnostics to standard error and a rotating local file.

## Responsibility boundaries

| Component | Owns | Does not own |
| --- | --- | --- |
| Windows Forms layer | STA clipboard access, debounce, tray UI, user actions | SSH authentication or X11 discovery |
| `BridgeController` | Connection state, reconnection, framing loops, queueing | Process argument construction or clipboard APIs |
| `PlinkSession` | One Plink child, readiness, stream lifetime, fatal classification | Private keys, passwords, payload interpretation |
| Protocol layer | Frame encoding, byte order, digest and PNG envelope validation | Image rendering or transport retries |
| Remote helper | X11 selection, `xclip` calls, remote bounds and logs | Windows UI or SSH connection policy |
| Pageant and Plink | Key use, SSH authentication, encrypted transport, host-key comparison | Clipboard policy or image validation |
