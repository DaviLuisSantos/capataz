# Capataz

Orquestrador de jobs de código: um lead planeja, workers executam em worktrees isoladas, o resultado é verificado e integrado.
Visão geral e instalação em `README.md`; assuntos em `docs/` (`architecture.md`, `config.md`, `jobs.md`, `api.md`).

## Mapa

- `src/Capataz.Core`: lógica. Pastas por área: `Jobs` (orquestração; `Jobs/JobService/` e `Jobs/JobRunner/` guardam as partes
  dos dois serviços grandes), `Workers`, `Completions` (chamada de texto por provider), `Options` (opções por área, namespace
  `Capataz.Core`), `Config`, `Events`, `Budget`, `Contracts`.
- `src/Capataz.Server`: host e registro no container (`ServiceCollectionExtensions*.cs`, `LeadRegistry.cs`).
- `src/Capataz.Cli`, `src/Capataz.Client`, `src/Capataz.Desktop`: CLI, cliente e app desktop.
- `src/Capataz.Web`: interface web (`npm test`). `tests/Capataz.Tests`: testes .NET.

## Comandos

- Build: `dotnet build Capataz.sln --nologo`.
- Testes: ver a seção abaixo.

## Dependências entre pastas do Core

A direção permitida está em `tests/Capataz.Tests/ArchitectureTests.cs` e `docs/architecture.md`: `Contracts`, `Events`, `Workers`
e `Completions` não dependem de `Jobs`; `Contracts` e `Completions` não dependem de `Events` nem de `Budget`. Tipo que duas
camadas precisam, contra essa direção, vai para `Contracts`.

## Como adicionar um provider

Chamada de texto (título, resumo, crítica, roteador):
1. Implemente `ITextCompletion` em `src/Capataz.Core/Completions/`.
2. Acrescente as opções em `src/Capataz.Core/Options/ProviderOptions.cs`.
3. Registre em `AddCompletions` (`src/Capataz.Server/ServiceCollectionExtensions.Providers.cs`).
4. Cada consumidor tem a lista de providers que aceita: inclua o nome onde ele deva valer (`ClaudeRouter.Supported`,
   `ThreadTitleGenerator.Writers`, `Synthesizers` em `WorkspaceInstructionsSynthesizer` e em `RepoMemoryConsolidator`).
5. Inclua o nome nas listas de escolha de `src/Capataz.Core/Config/ConfigSchema.cs` e `MachineCapabilities.cs`.

Lead (quem planeja o job):
1. Classe `ILead` em `src/Capataz.Core/Jobs/` com `Name` e `PlanAsync`; se precisar, `IsAvailable`, `CanStart` e `ConfiguredModel`.
2. Opções em `src/Capataz.Core/Options/LeadOptions.cs` (ou `ProviderOptions.cs`).
3. Uma linha em `src/Capataz.Server/LeadRegistry.cs`.

Worker (quem executa o prompt na worktree): classe `IWorker` em `src/Capataz.Core/Workers/` e registro
`AddSingleton<IWorker>` em `src/Capataz.Server/ServiceCollectionExtensions.Providers.cs`.

## Armadilhas

- `src/Capataz.Server/wwwroot/*.{html,js,css}` e `src/Capataz.Web/index.html` usam LF (`.gitattributes`): não converta para CRLF.
- Testes com data/hora: use UTC fixo (`UsageEnv.Utc(...)`), nunca o fuso da máquina.
- Serviço registrado no container é parâmetro obrigatório de construtor (`ConstructorDependencyTests`); os testes constroem
  por `tests/Capataz.Tests/Support/Build.cs`. Detalhes em `docs/architecture.md`.
- Chaves de configuração, nomes em eventos e tipos gravados no log não se renomeiam.

# Testes

Teste existe para provar que nada quebrou, rápido.

- Durante a feature, rode só o que ela toca: `dotnet test tests/Capataz.Tests --filter "FullyQualifiedName~NomeDaClasse"`.
- No fim, uma vez: `dotnet test tests/Capataz.Tests` (cerca de 1 min). Não rode `-p:AllTests=true`: é do release.
- Mudou `src/Capataz.Web`: `npm test` nessa pasta (segundos). Só web não precisa de `dotnet test`.
- Feature nova: 1 a 3 testes do comportamento, chamando a classe direto. Nada de subir servidor, git ou processo se dá para
  testar a lógica sem isso.
- Não crie um teste de ponta a ponta por variação, nem matriz de combinações. Um por fluxo novo, no máximo.
- Passou de 1 s: simplifique ou marque `[Trait("Category", "Slow")]`.
- Nada de `Sleep`/`Delay` fixo: espere a condição.
