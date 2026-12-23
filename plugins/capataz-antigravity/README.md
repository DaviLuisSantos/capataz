# Capataz plugin for Antigravity

The MCP server `capataz` (`capataz mcp`) and the skill `delegate-to-capataz`, the same as in the
[Claude Code and Codex plugins](../capataz/README.md). The `capataz` command must be on the `PATH`
([install](https://github.com/DaviLuisSantos/capataz#install)). From a clone of the repository:

```
agy plugin validate --strict ./plugins/capataz-antigravity
agy plugin install ./plugins/capataz-antigravity
```

For a server on another machine, set `CAPATAZ_URL` and `CAPATAZ_TOKEN` in the environment.
