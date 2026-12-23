# Capataz plugin for Claude Code and Codex

Connects Claude Code to [Capataz](https://github.com/DaviLuisSantos/capataz): Claude hands coding jobs to workers that edit
in isolated git worktrees; each result is tested and comes back as a branch to review and merge.

## What it adds

- **MCP server `capataz`** (`capataz mcp`): tools to create (also with your own plan), wait for, follow, correct,
  review, merge and discard jobs, answer a worker's question and fetch delivered files, plus workspaces, workers and
  memory recall.
- **Skill `delegate-to-capataz`**: when to delegate and how to write a job request that a worker can do without this
  conversation.

## Requirements

- Capataz installed ([install](https://github.com/DaviLuisSantos/capataz#install)): the plugin's `server/index.js` finds
  the `capataz` command in the install folder or on the `PATH` (or at `CAPATAZ_EXE`) and runs `capataz mcp`.
- Node.js 18 or later, to run that launcher.
- git, and at least one worker provider configured in Capataz.
- Remote server (optional): set `CAPATAZ_URL` and `CAPATAZ_TOKEN` before starting Claude Code.

## Install

Claude Code:

```
/plugin marketplace add DaviLuisSantos/capataz
/plugin install capataz@capataz
```

Codex (its plugin is [`plugins/capataz-codex`](../capataz-codex), with the same skill and a one-hour tool timeout
for `capataz_wait_job`):

```
codex plugin marketplace add DaviLuisSantos/capataz
codex plugin add capataz@capataz
```

Antigravity (its plugin is [`plugins/capataz-antigravity`](../capataz-antigravity)):

```
agy plugin install https://github.com/DaviLuisSantos/capataz/tree/main/plugins/capataz-antigravity
```

Gemini CLI uses `gemini-extension.json` at the root of the repository:
`gemini extensions install https://github.com/DaviLuisSantos/capataz`.

## Data

The plugin itself sends nothing anywhere. The MCP server talks only to the Capataz server you run (local by default);
which model providers see your code depends on the workers you configure in Capataz.

## License

MIT
