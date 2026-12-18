# Plano de Implementação: Verificação Rápida Focada no Diff (`Fast-End` + TDD Enxuto)

## Visão Geral da Arquitetura

```mermaid
flowchart LR
    A["Lead Plan (TDD enxuto por risco)"] --> B["Subtasks em paralelo (sem verify individual)"]
    B --> C["Integração: Merge + TestGuard"]
    C --> D["JobVerifier: FocusedIntegration (TestImpact.Narrow sobre Base..HEAD)"]
    D -->|Passou| E["Fim / Critic / Merge"]
    D -->|Falhou| F["RepairEngine: Fail-Fast (só testes falhos)"]
    F -->|Passou fail-fast| D
    F -->|Falhou| F
```

### Ganho esperado
- **Jobs com 1 subtask:** elimina o build duplicado (`dotnet build` na subtask + `dotnet test` na integração) e roda só os testes impactados pelo diff.
- **Jobs com N subtasks / múltiplas waves:** reduz de *N builds + W wave builds + 1 suíte completa* para **1 única verificação focada no fim**.
- **Repair:** valida primeiro **apenas os testes que falharam** (segundos) antes de re-executar a suíte focada.
- **Worker (LLM):** reduz turns gastos escrevendo mocks pesados e testes para mudanças triviais (UI/CSS/config/wiring), mantendo TDD curto e objetivo para lógica e bug fixes.

---

## Fase 1 — Opções de configuração e metadados da UI

### 1.1 [CapatazOptions.cs](src/Capataz.Core/CapatazOptions.cs)
Adicionar 4 opções (todas ativadas por padrão para velocidade e reversíveis via config):

- Em `CapatazOptions`:
  - `public bool VerifyOnlyAtEnd { get; set; } = true;`
    Pula o build/verify individual de cada subtask e os checks intermediários de wave (`VerifyEachWave`), verificando uma única vez na integração final.
  - `public bool FocusedIntegration { get; set; } = true;`
    Aplica `TestImpact.Narrow` na integração final ([JobVerifier.cs](src/Capataz.Core/Jobs/JobVerifier.cs)) sobre o diff `BaseCommit..commit` em vez de rodar a suíte completa.
  - `public bool FocusedIntegrationFallbackToFull { get; set; } = false;`
    Quando `FocusedIntegration = true` e o filtro não casa com nenhum teste (`!testsRan`):
    - `false` (padrão — máxima velocidade): como `dotnet test --filter` já compilou o projeto inteiro antes de descobrir 0 testes, aceita a compilação limpa sem disparar a suíte inteira.
    - `true`: faz fallback para a suíte completa.
- Em `RepairOptions`:
  - `public bool FailFastRepair { get; set; } = true;`
    Em repairs de falha de teste na integração, executa **primeiro apenas os testes falhos** extraídos da saída anterior; só executa o comando mais amplo quando eles passam.

### 1.2 Metadados de Settings em `Capataz.Web`
O teste [coverage.test.ts](src/Capataz.Web/src/settings/meta/coverage.test.ts) exige que todo campo novo em `CapatazOptions` tenha curadoria em português:
- Atualizar [config-fields.json](src/Capataz.Web/src/test/config-fields.json) com os 4 novos caminhos.
- Adicionar `label` e `description` em português em:
  - [execucao.ts](src/Capataz.Web/src/settings/meta/execucao.ts) (`VerifyOnlyAtEnd`, `FocusedIntegration`, `FocusedIntegrationFallbackToFull`)
  - [reparo.ts](src/Capataz.Web/src/settings/meta/reparo.ts) (`Repair.FailFastRepair`)

---

## Fase 2 — Melhorar [TestImpact.cs](src/Capataz.Core/Verification/TestImpact.cs)

1. **Melhorar `NarrowDotnet`:**
   - Garantir que tanto arquivos de produção alterados (`JobVerifier.cs`) quanto arquivos de teste criados/alterados no diff (`JobVerifierTests.cs`) entrem no filtro `FullyQualifiedName~...`.
   - Incluir explicitamente arquivos restaurados pelo `TestGuard` (`overlay.RestorePaths`), garantindo que nenhum teste existente tocado pelo worker deixe de rodar.
   - Colocar teto de termos no filtro (ex.: 25 nomes únicos; acima disso retorna `null` para evitar estourar limite de linha de comando no Windows).
2. **Adicionar overload `ShowsTestsRan(IReadOnlyList<string> lines)`** para facilitar a checagem no `JobVerifier`.
3. **Adicionar `NarrowToFailedTests(string command, IReadOnlyList<string> failureOutput)`:**
   - **VSTest / `dotnet test`:** extrai nomes em linhas `Failed <FullyQualifiedName>` (limpando códigos ANSI e argumentos de `[Theory]` entre parênteses `(...)` para filtrar por `FullyQualifiedName~<Namespace.Class.Method>`).
   - **Vitest:** extrai arquivos em linhas `FAIL <path>` → `vitest run <files>`.
   - **Pytest:** extrai nodeids em linhas `FAILED <path::test>` → `pytest <nodeids>`.
   - Retorna `null` se não houver teste falho identificável (ex.: erro de compilação).

---

## Fase 3 — Pular Verificação por Subtask e Wave ([JobScheduler.cs](src/Capataz.Core/Jobs/JobScheduler.cs))

1. Em `RunAsync` ([JobScheduler.cs](src/Capataz.Core/Jobs/JobScheduler.cs#L89)):
   - Desabilitar `checkWaves` quando `_options.VerifyOnlyAtEnd` for `true`.
2. Em `RunAsync` ([JobScheduler.cs](src/Capataz.Core/Jobs/JobScheduler.cs#L166)) e `StartEarly` ([JobScheduler.cs](src/Capataz.Core/Jobs/JobScheduler.cs#L254)):
   - Passar `BuildCommand: (!_options.VerifyOnlyAtEnd && s.VerifyAlone) ? job.BuildCommand : null`.
3. Manter `PrewarmOnPlan` ativo para que o slot do `WarmPool` já esteja restaurado e pronto no momento da integração.

---

## Fase 4 — Integração Focada + Repair Fail-Fast

### 4.1 [JobVerifier.cs](src/Capataz.Core/Jobs/JobVerifier.cs)
Em `VerifyAsync` e `VerifyQuietAsync`:
- Obter `changedFiles` entre `baseCommit` e `commit` (reaproveitando o que já existe para `IsDocsOnlyChange` e `IsWebOnlyChange`, agora também para Vitest/Pytest quando `FocusedIntegration = true`).
- Quando `options.Value.FocusedIntegration` estiver ativo e `changedFiles.Count > 0`:
  - Combinar `impactFiles = changedFiles ∪ (overlay?.RestorePaths ?? [])`.
  - Calcular `narrowed = TestImpact.Narrow(effectiveCommand, impactFiles)`.
  - Executar `narrowed ?? effectiveCommand`, acompanhando `testsRan` via `onOutput` + `TestImpact.ShowsTestsRan`.
  - Se `narrowed is not null && result.Passed && !testsRan`:
    - Se `FocusedIntegrationFallbackToFull = true`: re-executa `effectiveCommand` completo.
    - Se `false` (padrão): retorna sucesso acrescentando `"Focused integration: compiled cleanly (0 matching tests for diff)."` ao tail.
- Retornar/expor o comando efetivo focado para o `JobRunner`.

### 4.2 [JobRunner.cs](src/Capataz.Core/Jobs/JobRunner.cs)
- Na chamada a `repairEngine.RepairAsync(...)` ([JobRunner.cs](src/Capataz.Core/Jobs/JobRunner.cs#L1130-L1133)), passar o comando efetivo focado (quando `FocusedIntegration` estiver ativo) em vez da suíte completa, mantendo `TestGuard` e `OwnTestCommand` intactos.

### 4.3 [RepairEngine.cs](src/Capataz.Core/Jobs/RepairEngine.cs)
- Em `RunAttemptAsync` ([RepairEngine.cs](src/Capataz.Core/Jobs/RepairEngine.cs#L686-L696)):
  - Quando `o.Repair.FailFastRepair` for `true` e `request.Kind == RepairKind.IntegrationTest`:
    1. Chamar `var fastCmd = TestImpact.NarrowToFailedTests(request.VerifyCommand, request.FailureOutput);`.
    2. Se `fastCmd is not null`, rodar `fastCmd` primeiro.
       - Se falhar → retorna falha imediatamente (sem rodar o restante).
       - Se passar → roda `request.VerifyCommand` (a suíte focada do diff) para confirmar ausência de regressão local.
    3. Se `fastCmd is null` (ex.: erro de compilação) → roda `request.VerifyCommand` direto.

---

## Fase 5 — Prompts de TDD Enxuto ([LeadPrompt.cs](src/Capataz.Core/Jobs/LeadPrompt.cs) e [SubtaskPrompt.cs](src/Capataz.Core/Jobs/SubtaskPrompt.cs))

- **[LeadPrompt.cs](src/Capataz.Core/Jobs/LeadPrompt.cs#L43):** substituir a exigência genérica de teste em toda subtask por uma regra por risco:
  - **Bug fixes (`ReproTest`), lógica de domínio, parsers, concorrência, segurança e contratos:** exigir 1–3 testes curtos e diretos cobrindo o comportamento novo/corrigido.
  - **UI/CSS, copy, config, wiring simples e refatorações puras já cobertas:** não exigir novos testes — validar via compilação e testes existentes impactados.
- **[SubtaskPrompt.cs](src/Capataz.Core/Jobs/SubtaskPrompt.cs):** adicionar uma orientação curta para preferir testes diretos (entrada → saída) com o mínimo de mocks/fixtures quando a subtask incluir testes.

---

## Plano de Verificação

1. **Testes unitários novos/atualizados em `tests/Capataz.Tests/`:**
   - [TestImpactTests.cs](tests/Capataz.Tests/TestImpactTests.cs): `NarrowToFailedTests` (VSTest incluindo `[Theory]`, Vitest, Pytest, erro de compilação → `null`) e limite de termos em `NarrowDotnet`.
   - [JobVerifierTests.cs](tests/Capataz.Tests/JobVerifierTests.cs): `FocusedIntegration` (filtro por diff, 0 testes com fallback `false` vs `true`, inclusão de `overlay.RestorePaths`).
   - [JobSchedulerTests.cs](tests/Capataz.Tests/JobSchedulerTests.cs): `VerifyOnlyAtEnd = true` (subtasks sem `BuildCommand`, waves puladas) vs `false` (comportamento legado).
   - [RepairEngineTests.cs](tests/Capataz.Tests/RepairEngineTests.cs): `FailFastRepair = true` (curto-circuito na falha; confirmação na suíte focada quando passa).
2. **Comandos de validação:**
   ```powershell
   dotnet test tests/Capataz.Tests/Capataz.Tests.csproj --filter "FullyQualifiedName~TestImpactTests|FullyQualifiedName~JobVerifierTests|FullyQualifiedName~JobSchedulerTests|FullyQualifiedName~RepairEngineTests"
   dotnet build Capataz.sln
   npm --prefix src/Capataz.Web test -- src/settings/meta/coverage.test.ts
   ```

### Pontos de atenção na execução
- Alguns testes existentes em `JobSchedulerTests` / `JobVerifierTests` podem assumir `VerifyOnlyAtEnd = false` ou `FocusedIntegration = false` com `new CapatazOptions()` padrão; ao ajustar, explicitar os flags nos testes de comportamento legado sem mascarar regressões.
- Confirmar se `DotnetVerify.Rewrite` continua reescrevendo normalmente comandos com `--filter "..."` (já suportado via `ValueOptions` em [DotnetVerify.cs](src/Capataz.Core/Verification/DotnetVerify.cs#L31)).
