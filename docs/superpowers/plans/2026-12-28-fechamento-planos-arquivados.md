# Plano de Execução via Capataz — Fechamento das Lacunas dos Planos Arquivados

Data: 2026-12-28

## Escopo

- **Incluído:** Todas as lacunas de código confirmadas na auditoria (Paridade `dsh-agent-teams`, Agente Generalista/Motion, Interface Prumo Etapa 8 + ajustes da Parte 1, Projetos CLI/testes, Velocidade v3 teste faltante, Visualizador de Agentes com `tooMany` e remoção de `FlowGraph`/`Orbit` órfãos, e higiene dos documentos de planos).
- **Fora de escopo:** RAG Fase 4 (embeddings/reranker/PT→EN), medições/benchmarks empíricos (B5 6.3, `#89`–`#92`, B3/B4/Motion T0+T25), experimentos rejeitados por medição (T14c `RuleAdvisor < 600` e T15 `TaskWorktreePool`), e persistência de `TaskQueue` em SQLite.

## Ondas e Jobs

| Onda | Job | Escopo | Status | Job ID | Merge |
|---|---|---|---|---|---|
| 1 | W1-A | Paridade `dsh-agent-teams` (`MemberPool.Woken`, `MemberMaxDepth`, `JobMcp`, `source` em `PATCH /jobs/{id}/plan`) | Concluído e mergeado | `01a2bd2074947d1293c8de36e4f44660` | `9867de85` |
| 1 | W1-B | Generalista & Motion (T11 `remotion-geometry.mjs`, `JobVerifier` coleta, `WorktreeAssets.SyncAdopted`, revisão pós-`FinalRender`) | Concluído e mergeado (47/47 testes verdes) | `01a2bd20775172d1b17f5d930930b2b5` | `03feb930` |
| 1 | W1-C | `ClaudeWorker` allowlist `CommandPolicy` (T20) + Prumo Etapa 8 backend (`WebSearch`) | Concluído e mergeado (41/41 testes próprios verdes) | `01a2bd2077d67cc2885f772714481680` | `00cfc8d7` |
| 1 | W1-D | Projetos CLI (`--workspace` por nome + aliases `show`/`refresh`), `NewProject --install-skills`, `WorkspaceJobFlowTests` e `WebResearcherTests` | Concluído e mergeado | `01a2bd20785e7890a3e2254b6bbf59ed` | `93c7298c` |
| 2 | W2-A | MCP: `source: "mcp"` em `capataz_amend_task` e `repoPath` opcional com `continuesFrom` | Concluído e mergeado | `01a2bd2dd89778b29168fb1f404d7ecc` | `06335e18` |
| 2 | W2-B | Web: `PreviewTab` (T14 comparar/lightbox), Visualizador (`tooMany` + remover `FlowGraph`/`Orbit`) e limpeza de `Pipeline` | Mergeado — 1 ajuste pendente em `PreviewTab.test.ts` | `01a2bd2dd9677d3c87c6ce0961773542` | `ddc946eb` |
| 2 | W2-C | Web: metadados `Team.*`/`AllowWebSearch`, `ProviderMark` em `SessionRow`, e botão `WebSearch` no `Composer` | Concluído e mergeado | `01a2bd2dda0f7cf898e8e372f3f7ca98` | `17c06c1b` |
| 3 | W3-A | Higiene documental dos planos arquivados e `docs/PLANO.md` | Pendente | - | - |
| Final | Local | `npm test && npm run build` (`wwwroot`), `dotnet build`, `dotnet test` | Pendente | - | - |

## Estado atual e como continuar na outra máquina

### O que já foi entregue e validado
- **Onda 1 (100% mergeada):**
  - `W1-D` (`93c7298c`), `W1-C` (`00cfc8d7`), `W1-A` (`9867de85`) e `W1-B` (`03feb930`) integrados na `main` sem conflitos.
  - `dotnet build Capataz.sln --nologo` passou com 0 erros.
  - Testes específicos do `W1-B` (`MotionEngineTests`, `FinalRenderTests`, `JobVerifierArtifactTests`, `CheckPipelineTests`): **47/47** verdes.
  - Testes próprios do `W1-C` (`ClaudeWorkerPolicyTests`, `ClaudeWorkerTests`, `ConfigSchemaTests`): **41/41** verdes. A única falha reportada na verificação do Capataz foi pré-existente em `ArchitectureTests` (`Workers` referenciando `Capataz.Core.Budget.FreeCallScope` vindo do commit `de8bdb1f`).
- **Onda 2 (100% mergeada):**
  - `W2-A` (`06335e18`), `W2-B` (`ddc946eb`) e `W2-C` (`17c06c1b`) integrados na `main` sem conflitos.
  - `npm --prefix src/Capataz.Web test`: **46/47** suites e **708/708** testes passando. Única falha: erro de coleta em `src/Capataz.Web/src/panel/PreviewTab.test.ts`.

### Próximos passos exatos na outra máquina
1. **Corrigir `src/Capataz.Web/src/panel/PreviewTab.test.ts`:**
   - Erro atual: `TypeError: default.addHook is not a function` em `src/markdown.ts:10` (ao importar `src/panel/TextFile.tsx` em ambiente Node).
   - Solução: adicionar `vi.mock('dompurify', ...)` ou `vi.mock('./TextFile', ...)` no teste e confirmar `npm --prefix src/Capataz.Web test` 100% verde.
2. **Rodar o Job W3-A (higiene documental):**
   - Atualizar status/checklists nos planos arquivados (`docs/PLANO.md`, `.claude/plans/2026-11-26-lacunas-telemetria.md`, `docs/superpowers/plans/2026-12-13-projetos-sessoes.md`, `2026-12-14-projetos-v2.md`, `2026-12-22-agente-generalista-motion.md`, `2026-12-22-velocidade-v3.md`, `2026-12-25-dsh-agent-teams-parity.md`, `docs/interface-prumo-implementation-plan.md`, `docs/superpowers/specs/2026-12-25-visualizador-de-agentes-design.md` e este arquivo).
   - Usar `dotnet test tests/Capataz.Tests --filter "FullyQualifiedName~TextsTests"` como `testCommand` (evitando `ArchitectureTests` enquanto a falha pré-existente de `FreeCallScope` não for tratada).
3. **Rebuild da Web embutida (`wwwroot`):**
   - Rodar `npm --prefix src/Capataz.Web run build`.
   - Conferir finais de linha LF com `git ls-files --eol src/Capataz.Server/wwwroot` (`.html`, `.js`, `.css` devem estar em `w/lf`) e commitar `src/Capataz.Server/wwwroot`.
4. **Verificação final:**
   - `dotnet build Capataz.sln --nologo` (0 erros).
   - `dotnet test tests/Capataz.Tests` (confirmar 0 novas falhas além de `ArchitectureTests` / `FreeCallScope` do commit `de8bdb1f`, se ainda existir).
   - `npm --prefix src/Capataz.Web test` (100% verde).
