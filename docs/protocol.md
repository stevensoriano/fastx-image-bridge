# Framed PNG Protocol

The transport is a symmetric byte stream over the standard input and output of one remote helper process. Version 1 has one message kind: a PNG image frame. Control state is represented by stream lifetime, not control frames.

## Frame layout

Every frame contains a fixed 44-byte header followed immediately by the PNG payload.

| Offset | Size | Field | Encoding |
| ---: | ---: | --- | --- |
| 0 | 8 | Magic/version | ASCII `FXIMG001` |
| 8 | 4 | Payload length | Unsigned 32-bit integer, network byte order |
| 12 | 32 | Payload digest | Raw SHA-256 bytes |
| 44 | Length | PNG payload | Exact encoded PNG bytes |

All multi-byte integers use big-endian network byte order. Frames have no padding or delimiter.

## Message kinds and direction

The single PNG frame is valid in both directions:

- Windows to remote: a Windows clipboard image is encoded and sent to the helper.
- Remote to Windows: an X11 `image/png` selection is returned to the tray application.

The helper's `bridge_ready` event and diagnostic events are JSON lines on standard error. They are not protocol messages and never share the framed standard-output stream.

## SHA-256 identity

The sender hashes the exact encoded PNG bytes and places the 32-byte digest in the header. The receiver computes SHA-256 before accepting the frame and compares the result with the header digest. A digest mismatch rejects the frame.

The digest is integrity and event identity within the already authenticated SSH channel; it is not a signature. Loop prevention uses a one-shot identity for the image just written from the peer. Windows additionally fingerprints decoded pixels so equivalent clipboard renderings can be recognized without retaining image content.

## PNG bounds

Both endpoints enforce the smaller of the configured limit and these protocol limits:

- Encoded payload: 50 MiB.
- Width: 1 through 16,384 pixels.
- Height: 1 through 16,384 pixels.
- Total pixels: at most 100,000,000.
- First PNG chunk: a complete 13-byte `IHDR` after the standard PNG signature.

The length is checked before allocating or reading the payload. Clipboard and `xclip` reads are bounded so data beyond the limit is stopped rather than buffered indefinitely.

## Errors and stream closure

A receiver rejects invalid magic, zero or excessive length, truncation, an invalid PNG signature or `IHDR`, excessive dimensions, and a SHA-256 mismatch. Version 1 defines no error-response frame. A fatal protocol or I/O error ends the affected helper loop and therefore the SSH process; the Windows controller records controlled metadata and applies its reconnection policy.

Clean end-of-file means the peer closed the stream. Shutdown closes Windows-to-remote standard input, waits briefly for the helper, and then terminates the owned process if necessary.

## Version compatibility

`FXIMG001` identifies version 1. There is no capability negotiation. Both endpoints must implement the same magic, header, and limits. An implementation receiving another magic fails closed instead of guessing. A future incompatible protocol must use a different magic and update both endpoints together.
