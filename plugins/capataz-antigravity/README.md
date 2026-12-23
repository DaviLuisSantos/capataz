# Capataz plugin for Antigravity

The MCP server `capataz` (`capataz mcp`) and the skill `delegate-to-capataz`, the same as in the
[Claude Code and Codex plugins](../capataz/README.md). The `capataz` command must be on the `PATH`
([install](https://github.com/DaviLuisSantos/capataz#install)). To install the plugin from GitHub:

```
agy plugin install https://github.com/DaviLuisSantos/capataz/tree/main/plugins/capataz-antigravity
```

From a clone of the repository, `agy plugin install ./plugins/capataz-antigravity`; `agy plugin validate --strict` checks a
change to it. The Antigravity CLI installs from a folder, a GitHub link or Google's own Marketplace, not from a
`marketplace.json` of a repository: `.agents/plugins/marketplace.json` is the catalog of Codex, and Antigravity skips its
entries.

For a server on another machine, set `CAPATAZ_URL` and `CAPATAZ_TOKEN` in the environment.
