# Estado do plano "agente generalista e motion" (22/12/2026)

Plano completo: `2026-12-22-agente-generalista-motion.md` (26 tarefas, 8 fases). Tudo abaixo está na `main` e enviado.
Os planos de execução de cada fase ficam em `.claude/plans/`, que o git ignora: eles não viajam entre os PCs. Esta nota é o
que viaja.

## Feito

| Fase | Assunto | Commits |
|---|---|---|
| 0–1 | tipo de entrega (`kind`) e artefatos | (anteriores a `78cdd7f`) |
| 2 | checagens (`CheckPipeline`, `MediaProbe`, render final) | (anteriores a `78cdd7f`) |
| 3 | crítico visual | `78cdd7f`, `d90eb34`, `c16ba9b`, `055a2da` |
| — | auto-merge segurado quando o visual não foi verificado | `689194a` |
| 4 | planejamento por tipo (regras nos prompts, contrato primeiro, guarda do contrato, narração) | `b25b130`, `7005fd4`, `82343bc`, `9843e03`, `6b7cad6` |
| 5 | pasta sem git (adoção, arquivos grandes, entrega dos finais) | `b03e018`, `a7a2638`, `96a6861`, `fa0e868` |

Última verificação (fim da Fase 5): build, `dotnet test tests/Capataz.Tests` 3372 passaram / 12 pulados, 26 testes lentos
da fase por filtro, `npm test` 614.

## Próximo passo: levar os arquivos grandes às outras worktrees

Hoje só a worktree da subtarefa recebe os arquivos grandes de uma pasta adotada
(`Orchestration/TaskOrchestrator.cs:193-194`):

```csharp
if (FolderAdoption.IsAdopted(state.RepoPath))
    WorktreeAssets.Sync(state.RepoPath, worktreePath, FolderAdoption.LargeFiles(state.RepoPath));
```

As outras worktrees não recebem, e um vídeo que usa um arquivo de entrada acima de `PlainFolders:MaxTrackedFileMb` (50 MB)
provavelmente falha nelas. Onde elas são criadas:

- verificação: `Verification/Verifier.cs:354` (ao lado do `WorktreeSetup.RunAsync`);
- reparo: `Jobs/RepairEngine.cs:356` e `:504`;
- integração: `Jobs/JobRunner/IntegrationMerger.cs:72`;
- checagens, crítico visual e render final: a worktree de um commit em `Jobs/VerifierStageRunner.cs` (usada por
  `CheckPipeline`, `VisualStep` e `FinalRender`);
- narração: `Jobs/ContractPreparer.cs:75`;
- sync da base: `Jobs/JobBaseSyncer.cs:161` (provavelmente não precisa: não roda o projeto).

Sugestão: um método só, `WorktreeAssets.SyncAdopted(repo, worktree)`, que faz as duas linhas acima, chamado em cada ponto
logo depois de a worktree existir. Um teste por caminho novo é demais; um para a verificação e um para o render final bastam.
É pequeno o bastante para fazer direto, sem ondas.

## Pendências conhecidas

Fase 5:
- link físico: um worker que edita um arquivo grande altera o original da pasta;
- web: a ação "usar esta pasta mesmo assim" não aparece na navegação de pastas do seletor, e o aceite vale só até recarregar
  a página; a interface não foi aberta para conferir;
- nada rodou com uma pasta real nem com um job de ponta a ponta;
- fora do escopo: pasta em rede ou do OneDrive com outro dono (`safe.directory`); mover uma pasta adotada para outro PC
  (o `.git` da pasta aponta para o diretório de dados da máquina que adotou);
- `JobAcceptTests.Accept_returns_before_the_slow_preparation_and_the_job_runs_after_it` (lento, fora da suíte padrão) já
  falhava antes da fase: o último evento é `memory.consolidated`, não `job.completed`. Não investigado.

Fase 4:
- guarda do contrato não cobre o commit parcial de worker que estoura o tempo nem o reparo de integração; a remoção de um
  arquivo de contrato fica no commit da branch que falhou;
- `hyperframes tts` e `transcribe` conferidos só no fonte, nunca executados; vozes padrão (`pf_dora`, `af_heart`) não
  conferidas;
- `narration/voice.wav` vai para o git e fica fora do commit se o repositório ignorar `*.wav`;
- com `skipPlan`, a narração é amarrada depois de as cenas estarem escritas;
- `SqliteMemorySearch.Fold` e `DocumentSections.Fold` removem acentos por `Normalize(FormD)`, que não decompõe com
  `InvariantGlobalization`: provavelmente "olá" não casa com "ola" no servidor. Não conferido.

Fases anteriores:
- crítico visual sem guarda de orçamento; casamento still→frame e escala das caixas a confirmar com motor real; nenhuma
  chamada real a modelo com visão;
- commit reparado por achado não roda de novo o `testCommand`;
- nada rodado com um projeto HyperFrames ou Remotion real, nem com um lead real.

Os testes marcados `[Trait("Category", "Slow")]` (os que usam git real) só rodam com filtro explícito ou `-p:AllTests=true`;
a suíte padrão os deixa de fora.

## Depois

Fases do plano completo que faltam: 6 (ferramentas e anexos), 7 (documentos e acabamento).
