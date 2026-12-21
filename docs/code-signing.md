# Code signing policy

Free code signing provided by [SignPath.io](https://signpath.io), certificate by [SignPath Foundation](https://signpath.org).

## Roles

- Author: [DaviLuisSantos](https://github.com/DaviLuisSantos)
- Reviewer: [DaviLuisSantos](https://github.com/DaviLuisSantos)
- Approver: [DaviLuisSantos](https://github.com/DaviLuisSantos)

## Privacy

See the [privacy policy](privacy.md).

## What is signed

Only binaries built from this repository by the release workflow (`.github/workflows/release.yml`) on GitHub-hosted runners:

- `capataz.exe` (server and CLI)
- `capataz-desktop.exe` (desktop app)
- `capataz-<version>-win-x64-setup.exe` (installer)

Third-party binaries are not re-signed. The signature shows "SignPath Foundation" as the publisher; the product is Capataz and the author is Davi Luis. Every signing request is approved manually by the approver above. The `.signpath/` folder holds the artifact configurations used.

## How to verify

```powershell
Get-AuthenticodeSignature .\capataz.exe | Format-List Status, SignerCertificate
```

`Status` must be `Valid`. Compare the file hash with `SHA256SUMS` from the same GitHub release.

## For the maintainer

1. Apply at [signpath.org](https://signpath.org) with MFA enabled on GitHub and on SignPath. Approval is not guaranteed.
2. After approval, create the project and two artifact configurations (`executables` from `.signpath/executables.xml`, `setup` from `.signpath/setup.xml`) and a `release-signing` policy that requires approval.
3. In the GitHub repository set the variables `SIGNPATH_ORGANIZATION_ID`, `SIGNPATH_PROJECT_SLUG`, `SIGNPATH_POLICY_SLUG` and the secret `SIGNPATH_API_TOKEN`. Without `SIGNPATH_ORGANIZATION_ID` the release is published unsigned.
4. Each release needs two approvals in SignPath: first the executables, then the installer. The workflow waits up to two hours for each one.
