# Changelog

All notable changes to Capataz will be documented in this file.

## [0.1.0-beta.1] - Public Beta

Initial public beta release of Capataz, a local orchestrator for coding agents.

### Added

- **Orchestration & Routing**:
  - Autonomous request router deciding between direct answers, single-worker execution (`--skip-plan`), or lead-planned subtask graphs.
  - Lead planning support (Claude CLI, DeepSeek via `dsh`, and configurable providers).
  - Isolated git worktree and branch per subtask (`capataz/job-{id}/{subtask}`), merged into an integration branch (`capataz/job-{id}/integration`).
  - Optional multi-worker race mode (`--race 2|3`), context-window routing (`Capataz:ContextRouting`), bug reproduction verification (`--repro`), and optional diff reviewer.
- **Workers & Providers**:
  - Support for DeepSeek (`dsh`), Codex CLI, Claude CLI, Gemini, OpenRouter / OpenCode, Antigravity, and `AcpWorker`, with automatic provider detection and worker failover.
- **Verification & Repair**:
  - Backend-managed build and test verification in a separate clean worktree with timeouts (workers only edit).
  - Two-tier automatic repair (cheaper worker first, then Claude escalation) with `needs_human` fallback preserving branches on exhaustion.
- **Interfaces & Platform**:
  - HTTP API, SSE event stream, and append-only SQLite event log with job resume support (`POST /jobs/{id}/resume`).
  - CLI (`capataz`), Web UI (session grid, inbox, statistics), and Windows desktop app (`capataz-desktop.exe`).
  - Budget tracking and monthly/call limits, telemetry/statistics (`capataz stats`), MCP server, webhooks, per-project auto-merge, and self-updater (`capataz update`).
  - Pre-built self-contained x64 packages for Windows (`win-x64.zip`) and Linux (`linux-x64.tar.gz`).
