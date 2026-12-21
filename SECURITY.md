# Security Policy

## Supported Versions

During the public beta, security fixes are provided **only for the latest beta release** (`0.1.0-beta.1` / latest `0.1.0-beta.*`).

| Version | Supported |
|---|---|
| Latest beta on the [releases page](https://github.com/DaviLuisSantos/capataz/releases) | Yes |
| Older builds / commits | No |

Release binaries for Windows follow the [code signing policy](docs/code-signing.md); see also the [privacy policy](docs/privacy.md).

## Reporting a Vulnerability

**Please do not report security vulnerabilities through public GitHub issues.**

Report vulnerabilities privately using **GitHub Private Vulnerability Reporting** on this repository:

- Open the repository's **Security** tab -> **Advisories** -> **Report a vulnerability** (or visit [github.com/DaviLuisSantos/capataz/security/advisories/new](https://github.com/DaviLuisSantos/capataz/security/advisories/new)).

Include as much detail as possible to reproduce the issue (affected version, platform, configuration, and steps to reproduce).

## Execution Model & Local Worktree Note

Capataz orchestrates external coding-agent CLIs and runs verification commands locally:

- **Workers execute commands in local git worktrees.** Even when a worker is instructed only to edit files, agent sandboxes (such as Codex's `workspace-write` sandbox) can still run commands in the worktree, and the backend executes configured build/test commands locally in a clean worktree.
- Workers inherit the local environment and configured provider credentials/CLIs available on the machine.
- Only run Capataz against repositories and prompts you trust.
