# Perfil "só Claude" otimizado

## Contexto
Hoje o Capataz trata o Claude como worker caro, usado em último caso. Ele tem `Direct: true`, então nunca recebe plano nem subtarefas, e fica fora do rung 1 de reparo. O catálogo dele só tem `sonnet`/`opus` com esforços `low..high`. O lead roda sempre em sonnet com esforço `low`, e o seletor multidimensional está em shadow.

O objetivo é permitir o uso só com Claude, escolhendo o modelo e o esforço pela tarefa. Decisões do usuário:
- O perfil é ligado por `Capataz:Profile="claude-only"`, ou automaticamente quando o Claude é o único worker habilitado.
- O lead por complexidade e o catálogo novo (haiku, xhigh, max) valem **também** no modo multi-provider. O resto vale só no perfil.

## Contratos (T1)
- `src/Capataz.Core/Profiles.cs` (novo):
  ```csharp
  public static class Profiles {
      public const string Auto = "auto", Multi = "multi", ClaudeOnly = "claude-only";
      public static bool IsClaudeOnly(CapatazOptions o); // Profile==claude-only, ou Auto e todo worker não-claude desabilitado (built-ins de WorkerDefaults + ACP/Antigravity configurados)
      public static void Apply(CapatazOptions o);        // aplica os overrides do perfil; não faz nada se !IsClaudeOnly
  }
  public static class Complexities { public const string Trivial="trivial", Simple="simple", Moderate="moderate", Complex="complex"; public static readonly string[] All; }
  ```
- `CapatazOptions`:
  - `string Profile = "auto"`;
  - `LeadOptions.ByComplexity: Dictionary<string, LeadTier>`, com `LeadTier { string? Model; string? Effort; }`. Defaults: trivial→sonnet/low, simple→sonnet/low, moderate→sonnet/medium, complex→opus/high;
  - `RepairOptions.ClaudeRung1Model = "sonnet"`, `ClaudeRung1Effort = "low"`, `ClaudeRung2Model = "opus"`, `ClaudeRung2Effort = "high"`;
  - `ActionPolicyOptions.WeighAllEfforts: bool?` e `WeighAllModels: bool?`, refletidos em `ActionRoutingPolicy`.
- `RouteDecision` (`Jobs/Routing.cs`): novo parâmetro opcional `string? Complexity = null`, no fim do record.
- `LeadRequest` (`Jobs/ILead.cs`): novo parâmetro opcional `string? Effort = null`, no fim do record.

## T1 — Contratos
- Arquivos: `src/Capataz.Core/Profiles.cs` (novo; `Apply`/`IsClaudeOnly` só como stub que devolve false ou não faz nada), `src/Capataz.Core/CapatazOptions.cs`, `src/Capataz.Core/Jobs/Routing.cs`, `src/Capataz.Core/Jobs/ILead.cs`, `src/Capataz.Core/Routing/ActionRoutingPolicy.cs`.
- Depende de: nada.
- Pronto quando: `dotnet build Capataz.sln` passa e nenhum comportamento muda.
- modelo: sonnet · esforço: low

## T2 — Catálogo do Claude
- Arquivos: `src/Capataz.Core/Workers/WorkerCatalog.cs`, `src/Capataz.Server/appsettings.json`, `tests/Capataz.Tests/ClaudeCatalogTests.cs` (novo).
- Mudanças:
  - Modelos do Claude: `["haiku","sonnet","opus"]`.
  - Esforços do Claude em array próprio: `["low","medium","high","xhigh","max"]`. Não mexer no `Efforts` compartilhado com o codex.
  - Em `appsettings.json`, `QualityPriors:claude:haiku = 0.70`.
- Pronto quando: os testes novos validam os modelos e esforços do Claude, o codex continua com `low..high`, e os testes existentes de `WorkerCatalogTests` passam. Se algum teste afirmar a lista antiga, atualize-o.
- modelo: sonnet · esforço: low

## T3 — Roteador estima complexidade
- Arquivos: `src/Capataz.Core/Jobs/ClaudeRouter.cs`, `tests/Capataz.Tests/RouterComplexityTests.cs` (novo).
- Mudanças:
  - `Schema()` ganha `complexity` (enum `Complexities.All`), não obrigatório.
  - `BuildPrompt` ganha uma linha que explica cada nível.
  - O parse preenche `RouteDecision.Complexity`; um valor inválido vira null.
  - A regra "direct worker nunca recebe plano" (~l.507) continua lendo `worker.Direct`. No perfil, o `Direct` já chega false via T7, então não há condição nova aqui.
- Pronto quando: os testes cobrem o schema com `complexity`, o parse válido e inválido, e o prompt menciona os níveis.
- modelo: sonnet · esforço: medium

## T4 — Lead por complexidade (vale em ambos os modos)
- Arquivos: `src/Capataz.Core/Jobs/JobRunner.cs`, `src/Capataz.Core/Jobs/ClaudeLead.cs`, `tests/Capataz.Tests/LeadComplexityTests.cs` (novo).
- Mudanças:
  - `JobRunner` (~l.350-414) lê `Decision.Complexity` do `JobCreated`. Para lead Claude, busca o tier em `LeadOptions.ByComplexity` e passa `PlannedModel`/`PlannedEffort` no `PolicyRequest` do Lead (hoje null). Sem complexidade, mantém null (comportamento atual).
  - Passa `choice.Route.Effort` em `LeadRequest.Effort`.
  - `ClaudeLead` usa `request.Effort ?? options.Effort` em `--effort` (~l.118).
  - A escalada para `EscalationModel` na 2ª tentativa (ModelPolicy) continua igual, sem editar ModelPolicy.
- Pronto quando: os testes mostram que complex vira opus/high, simple vira sonnet/low, que sem complexidade o comportamento é o atual, e que os args do ClaudeLead têm o `--effort` do request.
- modelo: sonnet · esforço: medium

## T5 — Seletor pesa todos os modelos e esforços
- Arquivos: `src/Capataz.Core/Routing/UnifiedRouteSelector.cs`, `tests/Capataz.Tests/SelectorAllEffortsTests.cs` (novo).
- Mudanças:
  - `Models()` (~l.311) usa todos os modelos quando `policy.WeighAllModels`. Hoje ele faz `Take(2)`, o que cortaria o opus com o haiku no topo.
  - `Efforts()` (~l.321) usa toda a lista `allowed` para Direct/Subtask/Answer quando `policy.WeighAllEfforts`.
  - O tier de custo e qualidade (`modelIndex`, `EffortMultiplier`) continua como está.
- Pronto quando: com as flags ligadas, os candidatos incluem `claude/opus/high` e `claude/haiku/low`; com as flags desligadas, a saída é idêntica à atual.
- modelo: sonnet · esforço: medium

## T6 — Reparo com Claude no rung 1 (só no perfil)
- Arquivos: `src/Capataz.Core/Jobs/ModelPolicy.cs`, `tests/Capataz.Tests/ClaudeOnlyRepairTests.cs` (novo).
- Mudanças (todas condicionadas a `Profiles.IsClaudeOnly(Current)`):
  - `CheckAndGoAsync` (~l.520) deixa o Claude seguir com `Repair.ClaudeRung1Model`/`ClaudeRung1Effort` em vez de dar `Stop`.
  - `CheapRepairAsync` (~l.438) libera o guard `!Is(worker, ClaudeName)`.
  - `PickCrossModelAsync` (~l.550) aceita o Claude.
  - `EscalationAsync` (~l.587) roda com `ClaudeRung2Model`/`ClaudeRung2Effort`.
  - Fora do perfil, nada muda.
- Pronto quando: no perfil, o rung 1 escolhe claude/sonnet/low e o rung 2 claude/opus/high; os testes existentes de `ModelPolicyTests` e `RoutingModelPolicyTests` passam.
- modelo: sonnet · esforço: high

## T7 — Perfil: detecção e aplicação
- Depende de: T1–T6.
- Arquivos: `src/Capataz.Core/Profiles.cs`, `src/Capataz.Server/ServiceCollectionExtensions.cs`, `src/Capataz.Core/Jobs/JobService.cs`, `tests/Capataz.Tests/ClaudeOnlyProfileTests.cs` (novo).
- Mudanças:
  - Implementar `IsClaudeOnly` e `Apply`. `Apply` define:
    - `Workers["claude"]`: `Direct=false`, `CheapRepair=true` e descrição neutra ("Claude Code. Choose model and effort by difficulty: haiku for trivial edits, sonnet for normal work, opus for hard or risky work. No shell, no network.");
    - `Router.Multidimensional.Mode="active"`, se for legacy ou shadow;
    - `Actions[Direct|Subtask|Answer|Plan].WeighAllEfforts=true` e `WeighAllModels=true`.
  - Não sobrescrever valor que o usuário configurou explicitamente.
  - Registrar `services.PostConfigure<CapatazOptions>(Profiles.Apply)` depois de `ConfiguredLists.Apply`.
  - `JobService.DefaultAllowedWorkers`: no perfil, usar `["claude"]`. `DefaultWorkers` já pega o Claude porque ele deixa de ser direct.
- Pronto quando: com `Profile=claude-only`, e também com Auto e todos os outros desabilitados, o catálogo mostra o Claude `Direct=false`, o modo fica active e os jobs padrão usam `["claude"]`. Com Profile=multi, ou com outro worker habilitado, nada muda.
- Risco: `BaseConfigTests.cs:269` afirma `Workers["claude"].Direct` false. Conferir que continua passando.
- modelo: sonnet · esforço: high

## Ondas
- **Onda 1:** ✅ implementada - T1
- **Onda 2:** ✅ implementada - T2, T3, T4, T5, T6 (arquivos disjuntos)
- **Onda 3:** ✅ implementada - T7

## Verificação (ao fim de cada onda)
```
dotnet build Capataz.sln
dotnet test Capataz.sln --no-build
```
Na onda 2, rodar também `--filter "FullyQualifiedName~ModelPolicy|FullyQualifiedName~WorkerCatalog|FullyQualifiedName~Router|FullyQualifiedName~Selector|FullyQualifiedName~Lead"`. Testes reais só rodam com `CAPATAZ_REAL=1`; ficam fora.

Observação: o working tree já tem mudanças não commitadas em `TaskOrchestrator.cs`, `AcpWorker.cs`, `GeminiWorker.cs`, `WorkerStatus.cs` e `NoChangesTests.cs`. Nenhuma tarefa toca esses arquivos.

## Pendencias (2026-12-12)
- Suíte completa não terminou antes do commit; só o conjunto filtrado foi conferido
  (434 ok, 2 falhas corrigidas depois, ainda sem nova rodada confirmada).
- git do PATH (2.17.1) não aceita "git init -b": testes com repositório falham com ele.
- Testes reais (CAPATAZ_REAL=1) não rodados; perfil não exercitado com job de verdade.
- Sem WeighAllModels o seletor ignora o haiku, para não tirar o opus dos candidatos.
