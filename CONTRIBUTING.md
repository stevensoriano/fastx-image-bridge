# Contributing to FastX Image Bridge

Thank you for improving FastX Image Bridge. Participation is governed by the [Code of Conduct](CODE_OF_CONDUCT.md).

## Development setup

Install:

- Windows 10 or Windows 11.
- The .NET 10 SDK.
- Python 3.10 or newer.
- PowerShell 7 for repository verification scripts.

Clone the repository and restore the solution:

```powershell
git clone https://github.com/stevensoriano/fastx-image-bridge.git
Set-Location fastx-image-bridge
dotnet restore FastXImageBridge.sln
```

Live SSH, Pageant, FastX, and X11 access are not required for the automated test suites.

## Make a focused change

- Keep changes narrowly scoped and preserve the existing trust boundaries.
- Add or update tests before changing behavior.
- Do not commit settings, logs, credentials, Xauthority data, private paths, internal hostnames, or build outputs.
- Update user-facing documentation when configuration, behavior, or release steps change.
- Add an entry under `Unreleased` in [CHANGELOG.md](CHANGELOG.md) for a notable user-facing change.
- Use clear, focused commit messages.

## Build, test, and format

Run the complete local verification set:

```powershell
dotnet restore FastXImageBridge.sln
dotnet build FastXImageBridge.sln -c Release --no-restore
dotnet run --project tests/FastXImageBridge.SelfTests -c Release
python cluster/test_x11_image_bridge.py
pwsh -NoProfile -File scripts/test-verify-public-source.ps1
pwsh -NoProfile -File scripts/verify-public-source.ps1
dotnet format FastXImageBridge.sln --verify-no-changes --no-restore
git diff --check
```

If a platform-specific test cannot run, explain the limitation and provide the remaining results in the pull request.

## Pull requests

A pull request should:

- Explain the problem and the chosen approach.
- Include tests for behavior changes.
- Include documentation and changelog updates when appropriate.
- Confirm that logs and examples are sanitized.
- Keep unrelated formatting or refactoring out of the diff.
- Pass CI and CodeQL checks.

Maintainers may ask for a smaller change or additional security tests when a contribution crosses the SSH, process, clipboard, image-decoding, or filesystem boundaries.

## Security reports

Do not disclose vulnerabilities in public issues or pull requests. Follow [SECURITY.md](SECURITY.md) and use the repository's private security-advisory form.
