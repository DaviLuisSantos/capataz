---
description: Turn Capataz passive mode on or off, or show it. When on, a long or expensive session gets a suggestion to delegate to a Capataz worker.
argument-hint: "[on|off|status] [--everywhere]"
allowed-tools: Bash(node:*)
disable-model-invocation: true
---

!`node "${CLAUDE_PLUGIN_ROOT}/hooks/passive.js" --mode $ARGUMENTS`

Show the output above to the user as it is. `on` and `off` apply to this project; with `--everywhere`, to every project. Do not edit the settings file yourself.
