# Recommended Repository Settings

Apply these settings after publishing `stevensoriano/fastx-image-bridge`.

## General

- **Description:** Event-driven bidirectional PNG clipboard synchronization for FastX sessions over a persistent PuTTY/Plink SSH connection.
- **Website:** Leave unset unless project documentation is deployed.
- **Topics:** `clipboard`, `dotnet`, `fastx`, `plink`, `png`, `putty`, `python`, `ssh`, `windows`, `x11`.
- **Default branch:** `main`.
- Enable Issues. Enable Discussions only if the maintainer intends to provide community support.
- Disable unused Wiki and Projects features to keep the support surface clear.

## Security and analysis

In **Settings > Code security and analysis**:

- Enable the dependency graph.
- Enable Dependabot alerts and security updates.
- Enable secret scanning and push protection when available.
- Enable private vulnerability reporting.
- Keep GitHub Actions restricted to workflows in this repository and actions explicitly referenced by those workflows.

Review CodeQL alerts before each release. Security reports must use the private advisory flow described in [SECURITY.md](../SECURITY.md).

## Branch protection

Create a ruleset for `main` that:

- Requires a pull request before merge.
- Requires at least one approving review.
- Dismisses stale approvals when new commits are pushed.
- Requires conversation resolution.
- Requires the CI and CodeQL status checks after those workflows have run at least once.
- Requires branches to be up to date before merge.
- Blocks force pushes and branch deletion.
- Applies to administrators unless an audited emergency procedure says otherwise.

Allow tag creation for maintainers and protect release tags matching `v*` from update or deletion.

## Releases

Use semantic version tags in the form `vMAJOR.MINOR.PATCH`. The release workflow should be the only routine source of binary archives and checksums. Release executables are unsigned, so release notes must retain the checksum and unsigned-binary notice.
