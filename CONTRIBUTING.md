# Contributing to Capataz

Thank you for your interest in contributing to Capataz! Please review the build instructions, test commands, and repository conventions below before opening a pull request.

## Prerequisites

- [.NET 10 SDK](https://dotnet.microsoft.com/)
- `git`
- `node` on `PATH` (required by Web UI tests and test-suite fake agents/scripts)

## Build and Test

Build the solution:

```sh
dotnet build Capataz.sln
```

Run the .NET test suite (fast tests, ~1 minute):

```sh
dotnet test tests/Capataz.Tests
```

To run a focused subset while iterating:

```sh
dotnet test tests/Capataz.Tests --filter "FullyQualifiedName~ClassName"
```

Run the Web UI tests (from `src/Capataz.Web`):

```sh
cd src/Capataz.Web
npm test
```

## Repository Rules & Conventions

Please follow these rules when making changes:

1. **Keep LF line endings in web assets (`wwwroot` and `src/Capataz.Web/index.html`).**
   `src/Capataz.Server/wwwroot/*.{html,js,css}` and `src/Capataz.Web/index.html` must use `LF` line endings (configured in `.gitattributes` and checked byte-for-byte in CI). Do not convert them to `CRLF`.
2. **Use fixed UTC in date/time tests.**
   Tests involving dates or times must use a fixed UTC clock (e.g., `UsageEnv.Utc(...)`), never the local machine timezone.
3. **Respect `Capataz.Core` folder dependency boundaries.**
   Allowed dependency directions are enforced by `tests/Capataz.Tests/ArchitectureTests.cs` (see [docs/architecture.md](docs/architecture.md)):
   - `Contracts`, `Events`, `Workers`, and `Completions` must **not** depend on `Jobs`.
   - `Contracts` and `Completions` must **not** depend on `Events` or `Budget`.
   - Any type needed by two layers against this direction belongs in `Contracts`.
4. **Do not rename configuration keys, event names, or persisted log types.**
   Configuration keys, event names, and types written to the SQLite event log must remain stable to preserve backwards compatibility.
5. **DI constructor parameters.**
   Services registered in the DI container are required constructor parameters (`ConstructorDependencyTests`); tests wire them through `tests/Capataz.Tests/Support/Build.cs`.

## Pull Requests

- Keep changes focused and well-scoped.
- Add direct unit tests for new behavior (1–3 focused tests; avoid fixed `Sleep`/`Delay` calls and mark tests >1 s with `[Trait("Category", "Slow")]`).
- Report bugs or propose features via [GitHub Issues](https://github.com/DaviLuisSantos/capataz/issues).
