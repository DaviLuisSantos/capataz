## Summary

Describe what this pull request changes and why.

## Related issue

Closes #

## Checklist

- [ ] Built with `dotnet build Capataz.sln`
- [ ] Tested with `dotnet test tests/Capataz.Tests` (and `npm test` in `src/Capataz.Web` if Web UI changed)
- [ ] Preserved `LF` line endings in `src/Capataz.Server/wwwroot/*.{html,js,css}` and `src/Capataz.Web/index.html`
- [ ] Used fixed UTC (e.g. `UsageEnv.Utc(...)`) in any date/time tests
- [ ] Respected `Capataz.Core` folder dependency rules (`Contracts`, `Events`, `Workers`, `Completions` do not depend on `Jobs`; `Contracts` and `Completions` do not depend on `Events` or `Budget`)
- [ ] Did not rename existing configuration keys, event names, or persisted log types
