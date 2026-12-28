# Plano de Execução via Capataz — Fechamento das Lacunas dos Planos Arquivados

Data: 2026-12-28

## Escopo

- **Incluído:** Todas as lacunas de código confirmadas na auditoria (Paridade `dsh-agent-teams`, Agente Generalista/Motion, Interface Prumo Etapa 8 + ajustes da Parte 1, Projetos CLI/testes, Velocidade v3 teste faltante, Visualizador de Agentes com `tooMany` e remoção de `FlowGraph`/`Orbit` órfãos, e higiene dos documentos de planos).
- **Fora de escopo:** RAG Fase 4 (embeddings/reranker/PT→EN), medições/benchmarks empíricos (B5 6.3, `#89`–`#92`, B3/B4/Motion T0+T25), experimentos rejeitados por medição (T14c `RuleAdvisor < 600` e T15 `TaskWorktreePool`), e persistência de `TaskQueue` em SQLite.

## Ondas e Jobs

| Onda | Job | Escopo | Status | Job ID | Merge |
|---|---|---|---|---|---|
| 1 | W1-A | Paridade `dsh-agent-teams` (`MemberPool.Woken`, `MemberMaxDepth`, `JobMcp`, `source` em `PATCH /jobs/{id}/plan`) | Pendente | - | - |
| 1 | W1-B | Generalista & Motion (T11 `remotion-geometry.mjs`, `JobVerifier` coleta, `WorktreeAssets.SyncAdopted`, revisão pós-`FinalRender`) | Pendente | - | - |
| 1 | W1-C | `ClaudeWorker` allowlist `CommandPolicy` (T20) + Prumo Etapa 8 backend (`WebSearch`) | Pendente | - | - |
| 1 | W1-D | Projetos CLI (`--workspace` por nome + aliases `show`/`refresh`), `NewProject --install-skills`, `WorkspaceJobFlowTests` e `WebResearcherTests` | Pendente | - | - |
| 2 | W2-A | MCP: `source: "mcp"` em `capataz_amend_task` e `repoPath` opcional com `continuesFrom` | Pendente | - | - |
| 2 | W2-B | Web: `PreviewTab` (T14 comparar/lightbox), Visualizador (`tooMany` + remover `FlowGraph`/`Orbit`) e limpeza de `Pipeline` | Pendente | - | - |
| 2 | W2-C | Web: metadados `Team.*`/`AllowWebSearch`, `ProviderMark` em `SessionRow`, e botão `WebSearch` no `Composer` | Pendente | - | - |
| 3 | W3-A | Higiene documental dos planos arquivados e `docs/PLANO.md` | Pendente | - | - |
| Final | Local | `npm test && npm run build` (`wwwroot`), `dotnet build`, `dotnet test` | Pendente | - | - |
