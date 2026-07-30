# Changelog

All notable changes to this project will be documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/),
and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [Unreleased]

### Added

- Connection notifications when the Windows tray bridge starts or reconnects successfully.

## [1.0.0] - 2026-07-17

### Added

- Event-driven Windows clipboard monitoring with bounded debounce.
- Bidirectional PNG synchronization over one persistent Plink SSH process.
- Pageant authentication and strict PuTTY host-key pinning.
- Automatic bounded FastX Xauthority discovery with explicit display override.
- SHA-256 frame validation and one-shot clipboard echo suppression.
- Bounded PNG size, dimension, and pixel validation with visible skip notices.
- Reconnection with jittered backoff and visible tray state.
- Rotating payload-free logs on Windows and the remote host.
- Safe unconfigured first run, public configuration example, tests, and release automation.
- Tag releases publish `fastx-image-bridge-1.0.0-win-x64-framework-dependent.zip` for .NET 8 Desktop Runtime users and `fastx-image-bridge-1.0.0-win-x64-self-contained.zip` with the runtime included.
- Release archives include `SHA256SUMS.txt` verification data and are explicitly disclosed as unsigned.

[Unreleased]: https://github.com/stevensoriano/fastx-image-bridge/compare/v1.0.0...HEAD
[1.0.0]: https://github.com/stevensoriano/fastx-image-bridge/releases/tag/v1.0.0
