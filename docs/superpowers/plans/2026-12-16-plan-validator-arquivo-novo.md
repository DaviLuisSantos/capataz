# PlanValidator: criar arquivo .txt/.md Implementation Plan

## Situação em 28/12/2026

- Feito: `PlanValidator.Validate(..., fileExists)`, `ReferencedFilesReader.Exists` e o teste `Only_existing_files_count_as_referenced_docs`.
- Falta: nada de código. O caso real do Step 5 (servidor isolado e `ola.txt`) e a execução dos Steps 2 e 4: não confirmado.

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Um pedido que manda criar um `.txt` ou `.md` passa pela validação do plano e chega ao executor.

**Architecture:** `ReferencedDocOnlyPlanError` existe pra barrar o plano que só mexe no documento que deveria implementar ("Implemente a Fase 2 do plano em docs/plan.md"). Hoje ele considera referência todo `.md`/`.txt` citado no pedido, inclusive o que ainda não existe. A correção: só conta como referência o arquivo que existe no checkout do lead. O validador continua puro e recebe essa resposta por um predicado.

**Tech Stack:** C# / .NET 10, xUnit.

**Spec:** não há; caso real originado da terceira passada da interface Prumo 2.

## Causa

Com `Crie o arquivo ola.txt na raiz...`:

1. `ReferencedFilesReader.ExtractPaths` devolve `ola.txt`, que entra em `referencedDocs` (`PlanValidator.cs:167`).
2. `PromptAsksForImplementation` dá `true`: "Crie" casa com `ImplementationPromptVerb` e não com `DocEditVerb`.
3. O plano correto tem `files: ["ola.txt"]`, todos dentro de `referencedDocs`, então é recusado (`PlanValidator.cs:190`).

Descartado: pôr "crie" no `DocEditVerb`. Liberaria "Crie o endpoint descrito em docs/plan.md" com um plano que só edita o doc, que é o que a regra existe pra barrar.

## Global Constraints

- Sem dependência nova. Comentários e XML docs em inglês.
- Os testes atuais de `PlanValidatorTests` passam sem alteração; `fileExists: null` mantém o comportamento de hoje.
- Commits sem atribuição a IA.

## Review Focus

- Pedido cita um doc que existe e manda criar um `.txt` novo: o plano do `.txt` passa (teste na Task 1).
- Doc citado existe e o plano só o edita: continua recusado (teste na Task 1).
- Caminho com maiúsculas (`docs/Plan.md`): o predicado recebe o caminho antes do `NormalizePath`, que passa tudo pra minúsculas (teste na Task 1).
- Caminho que sai do repositório: `Exists` devolve `false` (teste na Task 1).
- Plano reaproveitado do cache (`JobRunner.cs:623`): não há checkout ali, fica com `null`. No pior caso o cache é recusado e o job planeja de novo; não mudar.

---

### Task 1: Só tratar como referência o arquivo que existe

**Files:**
- Modify: `src/Capataz.Core/Jobs/PlanValidator.cs:38,66,165-169`
- Modify: `src/Capataz.Core/Jobs/ReferencedFilesReader.cs` (junto de `TryResolveInsideRepo`, linha 174)
- Modify: `src/Capataz.Core/Jobs/JobRunner.cs:488`
- Test: `tests/Capataz.Tests/PlanValidatorTests.cs`

**Interfaces:**
- Produces: `PlanValidator.Validate(Plan? plan, IReadOnlyCollection<string> allowedWorkers, string? jobPrompt = null, Func<string, bool>? fileExists = null)`
- Produces: `public static bool ReferencedFilesReader.Exists(string repoRoot, string relativePath)`

- [x] **Step 1: Escrever os testes**, depois de `Doc_update_prompt_and_read_plus_implement_subtask_are_allowed`

```csharp
[Theory]
// The file to create does not exist yet: it is the deliverable, not a reference.
[InlineData("Crie o arquivo ola.txt na raiz contendo exatamente a linha: ola capataz.", "ola.txt", "", true)]
[InlineData("Create CHANGELOG.md with a first entry", "CHANGELOG.md", "", true)]
[InlineData("Crie ola.txt conforme docs/plan.md", "ola.txt", "docs/plan.md", true)]
// The cited document exists and the plan only edits it: still rejected.
[InlineData("Implemente a Fase 2 do plano em docs/plan.md", "docs/plan.md", "docs/plan.md", false)]
[InlineData("Crie o endpoint descrito em docs/Plan.md", "docs/Plan.md", "docs/Plan.md", false)]
public void Only_existing_files_count_as_referenced_docs(string prompt, string target, string existing, bool valid)
{
    var r = PlanValidator.Validate(
        new Plan([new Subtask("step-1", "Apply the request", "Write the file", [target], [], "File present", "dsh")]),
        Workers,
        prompt,
        path => string.Equals(path, existing, StringComparison.Ordinal));

    Assert.Equal(valid, r.IsValid);
}

[Fact]
public void Referenced_file_exists_only_inside_the_repo()
{
    var root = Directory.CreateTempSubdirectory("capataz-ref-");
    try
    {
        var repo = root.CreateSubdirectory("repo").FullName;
        File.WriteAllText(Path.Combine(repo, "in.md"), "x");
        File.WriteAllText(Path.Combine(root.FullName, "out.md"), "x");

        Assert.True(ReferencedFilesReader.Exists(repo, "in.md"));
        Assert.False(ReferencedFilesReader.Exists(repo, "missing.md"));
        Assert.False(ReferencedFilesReader.Exists(repo, "../out.md"));
    }
    finally { root.Delete(recursive: true); }
}
```

- [ ] **Step 2: Rodar e ver falhar**

Run: `dotnet test tests/Capataz.Tests --filter "FullyQualifiedName~PlanValidatorTests"`
Expected: erro de compilação (`Validate` sem o 4º parâmetro, `Exists` não existe).

- [x] **Step 3: Implementar**

- `ReferencedFilesReader.Exists`: resolve `repoRoot` com `Path.GetFullPath` e reutiliza `TryResolveInsideRepo(...) is not null`.
- `Validate`: repassa `fileExists` a `ReferencedDocOnlyPlanError`.
- `ReferencedDocOnlyPlanError`: depois do filtro de extensão e **antes** do `.Select(NormalizePath)`, `.Where(p => fileExists is null || fileExists(p))`.
- `JobRunner.cs:488`: passar `p => ReferencedFilesReader.Exists(checkout.Directory, p)`, o mesmo diretório usado na linha 352.

- [ ] **Step 4: Rodar e ver passar**

Run: `dotnet test tests/Capataz.Tests --filter "FullyQualifiedName~PlanValidatorTests|FullyQualifiedName~ReferencedFiles|FullyQualifiedName~JobRunner"`
Expected: 0 falhas.

- [ ] **Step 5: Conferir o caso real** (o teste unitário não cobre a ligação no `JobRunner`)

Servidor isolado (porta 5399, `Capataz__DataDirectory` no scratchpad, `Capataz__Workers__claude__Enabled=false`), repositório descartável, executor OpenCode. Enviar: `Crie o arquivo ola.txt na raiz contendo exatamente a linha: ola capataz. Nao altere mais nada.`
Expected: o job passa do planejamento e termina `completed`, com `ola.txt` no diff. Encerrar o servidor no fim.

- [ ] **Step 6: Commit**

```bash
git add src/Capataz.Core/Jobs/PlanValidator.cs src/Capataz.Core/Jobs/ReferencedFilesReader.cs src/Capataz.Core/Jobs/JobRunner.cs tests/Capataz.Tests/PlanValidatorTests.cs
git commit -m "fix(plan): accept plans that create a cited .txt or .md file"
```

## Fora do escopo

`Adicione uma linha em notas.txt`, com `notas.txt` já existindo, continua recusado: ali o arquivo existe e é o alvo. Distinguir isso de "implemente o que está em notas.txt" é mexer na heurística de verbos, com risco próprio.
