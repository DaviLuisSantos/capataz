# Plano: Interface Prumo (parte 2 de 2): painel, documentos e uso
Execução: carregue a skill plano-paralelo e siga as Fases 2 e 3.
Slug: interface-prumo-2 | Criado: 2026-12-16 | Limite de turnos: 35
Verificação final: `W && S` (comandos abaixo)
Sujos antes: PLAN.md, docs/interface-prumo-parte-2.md, .claude/plans/2026-12-16-icones-de-uso.md

Motivos e contrato do que não pode sumir: `docs/interface-prumo-implementation-plan.md`.
Pesquisa na internet (etapa 8) fica fora: é decisão de segurança à parte.

## Preparação (quem conduz, antes da Onda 0)
1. `npm --prefix src/Capataz.Web install` e `git switch -c feat/interface-prumo-2` a partir da `main`.
2. Um commit por onda verificada, sem linha `Co-Authored-By`. Sem push e sem merge.

Comandos:
- `W`: `npm --prefix src/Capataz.Web run typecheck && npm --prefix src/Capataz.Web test && npm --prefix src/Capataz.Web run build`
- `R` (rápido, ondas do meio): `dotnet test tests/Capataz.Tests --filter "FullyQualifiedName~Quota|FullyQualifiedName~Usage|FullyQualifiedName~Workspace|FullyQualifiedName~SessionFolder|FullyQualifiedName~ChatTests"`
- `S` (completo, uns 15 min, só na última onda; rodar em segundo plano): `dotnet test Capataz.sln --blame-hang-timeout 90s --blame-hang-dump-type none`

## Contratos

Caminhos: `W/` = `src/Capataz.Web/src/`, `C/` = `src/Capataz.Core/`, `V/` = `src/Capataz.Server/`, `T/` = `tests/Capataz.Tests/`.

### Regras para todo executor
- Não rodar `npm run build` nem editar `src/Capataz.Server/wwwroot`: só a verificação da onda faz isso.
- Outros executores editam a mesma árvore. No web, rodar só o próprio teste (`npx vitest run <arquivo>`) e corrigir só erros dos próprios arquivos. `dotnet` só nas tarefas de C#.
- Não criar commit, não trocar de branch, não instalar pacote.
- Textos da tela em português do Brasil; comentários em inglês. Testes web são de lógica pura.
- Nenhuma função atual some. Âmbar e fita só quando a decisão é do usuário. Cor sempre com ícone ou texto.
- Markdown só por `markdownHtml()`. Nada de HTML vindo de resposta ou arquivo sem passar por ele.
- Referência visual: `docs/ui/prumo/<Tela>.png` e `docs/ui/prumo/estilo-do-mockup.css`.

### `W/panel.ts` e `W/SidePanel.tsx` (T1)
```ts
export type PanelTab = 'diff' | 'activity' | 'decisions' | 'context' | 'team' | 'doc';
export interface PanelState { tab: PanelTab; jobId?: string; file?: string }
export const panels: Signal<Record<string, PanelState | undefined>>; // por painel (chave k)
export function openPanel(k: string, s: PanelState): void;
export function closePanel(k: string): void;
export function movePanel(from: string, to: string): void;          // rascunho vira sessão
export function panelTabs(i: { hasDiff: boolean; hasJob: boolean; hasWorkspace: boolean; subtasks: number; hasDoc: boolean }): PanelTab[];
export function SidePanel(p: { k: string; thread: Thread | null; workspaceId: string | null }): JSX.Element | null;
// W/panel/*.tsx recebem todos: { k: string; thread: Thread | null; workspaceId: string | null; state: PanelState }
```
Arquivos: `panel/DiffTab.tsx`, `ActivityTab.tsx`, `DecisionsTab.tsx`, `ContextTab.tsx`, `TeamTab.tsx`, `DocTab.tsx`. T1 cria todos: `DecisionsTab` e `ContextTab` já com o conteúdo das gavetas atuais, os outros com o mínimo. Largura: `inspectorWidth`.

### `W/messageDocs.ts` (T3, puro)
```ts
export interface Attachment { name: string; text: string }
export const ATTACH_EXT: readonly string[];   // .md .txt .json .yaml .yml .csv .xml .sql .cs .ts .tsx .js .py .css .html
export const ATTACH_LIMIT = 40_000;           // soma, em caracteres
export function canAttach(name: string, text: string): string | null;           // motivo da recusa
export function withAttachments(prompt: string, list: Attachment[]): string;    // cerca de código maior que qualquer cerca do conteúdo
export function exportThread(t: { title: string; project?: string; turns: { prompt: string; answer: string; at: string }[] }): string;
export function suggestTitle(answer: string): string;
export function isDocument(answer: string): boolean;                            // 2+ títulos e 1.200+ caracteres
```

### Histórico de cota (T2)
Sem endpoint novo: `UsageWindow` ganha no fim `double? NormalPercent = null` (na web, `normalPercent?: number | null`), preenchido por `UsageCatalog` em `GET /usage`.
```csharp
public sealed class QuotaHistory(IEventStore store, TimeProvider time)
{
    // Null sem histórico suficiente. Nunca dispara leitura de cota.
    public Task<double?> NormalAsync(string source, string kind, string? scope, DateTimeOffset? resetsAt, CancellationToken ct);
}
```
Fonte: eventos `quota.read` gravados por `QuotaLog` (`Source`, `Kind`, `Scope`, `ResetsAt`). `NormalPercent`: média do uso no mesmo ponto da janela, nas últimas 4 janelas completas, usando a leitura mais próxima até 12 h de distância (janela de 5 h: até 45 min). O ponto vem de `ResetsAt`. Nulo com menos de 2 janelas comparáveis. Medidores próprios, dinheiro e cotas grátis ficam sempre nulos. `GET /usage` continua respondendo na hora: o cálculo fica em cache e, antes do primeiro, o campo vem nulo.

### Arquivo de projeto editável (T10)
`PUT /workspaces/{id}/files/{itemId}` com `{ "content": "...", "expectedHash": "..." }`. `GET` do mesmo endereço passa a devolver também `hash` (SHA-256 do texto). Hash diferente: 409 e nada é gravado. Mesma proteção de caminho e mesmo limite de tamanho do envio atual.

### Frases prontas (T15)
`WorkspaceStarterPrompt(string Title, string Prompt)` e `IReadOnlyList<WorkspaceStarterPrompt>? StarterPrompts = null` em `Workspace` e `WorkspaceUpsert`; coluna `StarterPromptsJson`. Ausente no `PUT` mantém; lista vazia limpa. Até 12 frases, título até 60 e texto até 4.000 caracteres.

## Ondas
- [x] Onda 0: T1, T2, T3, T4 | verificação: `W && R` | correções: 0
- [x] Onda 1: T5, T6, T7, T8, T9 | verificação: `W` | correções: 0
- [x] Onda 2: T10, T11, T12, T13 | verificação: `W && R` | correções: 0
- [x] Onda 3: T14, T15 | verificação: `W && R` | correções: 0
- [x] Onda 4: T16, T17 | verificação: `W && S` e a conferência no app | correções: 0

Conferência no app, por quem conduz: igual à parte 1 (`dev.html`; servidor com pasta de dados temporária e outra porta, sem pedidos que gastem cota), com as linhas do Anexo A de etapa 5 a 7. Nessa conferência, fechar também a pendência do plano de ícones de uso: roteiro da T10 em `.claude/plans/2026-12-16-icones-de-uso.md`. Conferir a migração da T15 em uma cópia de banco, nunca no original.

## T1
- O que: painel da direita conforme o contrato, dentro de `Pane`, no lugar das gavetas de decisões e contexto. Abas só quando há conteúdo. `Esc` fecha. Funciona com seis painéis abertos; painel estreito abre por cima da conversa. `openDiff` continua abrindo a tela cheia até a T5. Referências: `Contexto.png`, `Corrida.png`.
- Arquivos: `W/panel.ts`, `W/panel.test.ts`, `W/SidePanel.tsx`, `W/panel/*.tsx`, `W/Pane.tsx`, `W/css/panel.css`
- Depende de: nada
- Pronto quando: decisões e contexto mostram tudo o que as gavetas mostravam.
- modelo: sonnet | esforço: high

## T2
- O que: histórico de cota conforme o contrato. Testes: sem eventos, uma janela, quatro janelas, buracos maiores que a tolerância, fuso e troca de horário, duas fontes, `scope`, falha do banco (campo nulo, lista intacta).
- Arquivos: `C/Budget/QuotaHistory.cs`, `C/Budget/UsageEntries.cs`, `C/Budget/UsageCatalog.cs`, `V/ServiceCollectionExtensions.cs`, `T/QuotaHistoryTests.cs`, `T/UsageCatalogTests.cs`
- Depende de: nada
- Pronto quando: os testes passam, nenhuma leitura nova de cota é disparada e `GET /usage` não espera o cálculo.
- modelo: sonnet | esforço: high

## T3
- O que: `messageDocs.ts` conforme o contrato, com testes: cerca dentro do anexo, limite, extensão recusada, arquivo vazio, binário, exportação com Markdown no meio.
- Arquivos: `W/messageDocs.ts`, `W/messageDocs.test.ts`
- Depende de: nada
- Pronto quando: os testes passam.
- modelo: sonnet | esforço: medium

## T4
- O que: página de todos os projetos (`#/projetos`): nome, pasta, sessões por estado com `groupSessions`, novo projeto, arquivados. Entrada no rodapé da lista, na faixa e na paleta. Referência: `Projetos.png`.
- Arquivos: `W/ProjectsPage.tsx`, `W/App.tsx`, `W/store.ts`, `W/sidebar/SidebarFooter.tsx`, `W/Rail.tsx`, `W/CommandPalette.tsx`, `W/css/screens.css`
- Depende de: nada
- Pronto quando: abre por link direto e volta para a sessão sem perder abas.
- modelo: sonnet | esforço: medium

## T5
- O que: diff na aba, com "Tela cheia" abrindo o modo de hoje. Manter unificado, lado a lado, filtro, arquivos, copiar, pedir ajuste, merge. Comentar uma linha: `diffNotes.ts` guarda `{ file, line, text }` por pedido e monta um pedido de ajuste que vai para a caixa de texto, sem enviar. Referência: `Diff.png`.
- Arquivos: `W/DiffView.tsx`, `W/panel/DiffTab.tsx`, `W/diffNotes.ts`, `W/diffNotes.test.ts`, `W/css/diff.css`
- Depende de: T1
- Pronto quando: aba e tela cheia usam os mesmos componentes.
- modelo: sonnet | esforço: high

## T6
- O que: abas Atividade (a `Timeline` atual com Console, detalhe, filtros, copiar e ao vivo) e Equipe (subtarefas lado a lado: agente, estado, última ação, tempo, custo; clique filtra a atividade). Não mostrar subagentes internos: não há dado. Referências: `Atividade.png`, `Equipe.png`.
- Arquivos: `W/Timeline.tsx`, `W/panel/ActivityTab.tsx`, `W/panel/TeamTab.tsx`, `W/css/timeline.css`
- Depende de: T1
- Pronto quando: todos os controles atuais da atividade existem na aba.
- modelo: sonnet | esforço: medium

## T7
- O que: aba Contexto em sessão com projeto: instruções com proposta pendente, conhecimento, capacidade, MCPs da sessão com liga e desliga. Sem projeto, mostra pasta, base e comandos. Referência: `Contexto.png`.
- Arquivos: `W/ProjectContextDrawer.tsx`, `W/panel/ContextTab.tsx`
- Depende de: T1
- Pronto quando: o conteúdo da gaveta atual está completo na aba.
- modelo: sonnet | esforço: medium

## T8
- O que: ações por mensagem, em qualquer sessão: copiar, refazer, refazer com outro executor, comparar lado a lado, guardar no projeto (nota ou `.md`), editar a pergunta em ramificação. Continuam do turno anterior; a original nunca é apagada. Refazer pedido que altera arquivos pede confirmação, porque cria outra entrega. Referência: `Mesma.png`.
- Arquivos: `W/Job.tsx`, `W/job/Answer.tsx`, `W/job/MessageActions.tsx`, `W/css/thread.css`
- Depende de: T3
- Pronto quando: cada ação funciona no primeiro turno e no meio da sessão.
- modelo: sonnet | esforço: high

## T9
- O que: comparação com o normal, sobre os ícones configuráveis atuais (`usageIcons.ts`: ordem, modos, medidores próprios continuam iguais). Anéis e cartões mostram a marca e "12 pontos acima do normal" só com `normalPercent`; sem ele, "ainda sem histórico suficiente" em Estatísticas (só assinaturas) e nada nos anéis. Estatísticas em duas abas: "Cotas agora" e o mês, com o conteúdo de hoje. Referências: `Uso.png`, `Mes.png`.
- Arquivos: `W/Quotas.tsx`, `W/Stats.tsx`, `W/types.ts`, `W/quotaHistory.ts`, `W/quotaHistory.test.ts`, `W/css/quotas.css`
- Depende de: T2
- Pronto quando: servidor sem o campo mostra os anéis como hoje.
- modelo: sonnet | esforço: medium

## T10
- O que: editar arquivo do projeto conforme o contrato. Testes: edição, 409, caminho fora da pasta, limite, item que não é arquivo, gravação interrompida não deixa arquivo pela metade.
- Arquivos: `C/Workspaces/WorkspaceFileStore.cs`, `V/WorkspaceEndpoints.cs`, `T/WorkspaceFileEditTests.cs`
- Depende de: nada
- Pronto quando: os testes novos e os de workspace passam.
- modelo: sonnet | esforço: high

## T11
- O que: anexos na caixa de texto. Botão +, colar e arrastar; etiquetas com nome e tamanho; remover; "guardar no projeto". `withAttachments` no envio, inclusive na fila. No Desktop, arquivo solto sobre a caixa vira anexo; pasta solta em qualquer lugar continua abrindo projeto. Referência: `ChatDoc.png`.
- Arquivos: `W/Composer.tsx`, `W/Pane.tsx`, `W/store.ts`, `W/store.send.test.ts`, `W/desktop.ts`, `W/css/composer.css`
- Depende de: T1, T3
- Pronto quando: passar do limite avisa antes de enviar e o texto não se perde.
- modelo: sonnet | esforço: high

## T12
- O que: código dentro da conversa. Com `zen`, a entrega mostra arquivos e trechos mudados no fio, dobráveis, carregados ao abrir. Em respostas, `arquivo:linha` abre o diff ou copia o caminho. Referência: `SoCodigo.png`.
- Arquivos: `W/Job.tsx`, `W/job/InlineDiff.tsx`, `W/job/Answer.tsx`, `W/css/thread.css`
- Depende de: T5, T8
- Pronto quando: diff grande não trava a rolagem.
- modelo: sonnet | esforço: medium

## T13
- O que: sessões dentro do projeto agrupadas por `groupSessions`, com renomear, fixar, arquivar, mover e separar de hoje. Referência: `ChatProjeto.png`.
- Arquivos: `W/WorkspaceHub.tsx`, `W/css/hub.css`
- Depende de: nada
- Pronto quando: as quatro abas continuam completas.
- modelo: sonnet | esforço: low

## T14
- O que: documento ao lado da conversa. Resposta com `isDocument` oferece "Abrir documento". Ler e editar Markdown; salvar no projeto com `expectedHash`; 409 oferece recarregar ou salvar como novo; sem projeto, baixar ou escolher projeto. Sair com edição não salva pergunta antes. "Implementar aqui" preenche a mesma sessão; "Em nova sessão" leva só o documento, na mesma pasta, em Só planejar. Nenhum dos dois envia sozinho. Referência: `ChatDoc.png`.
- Arquivos: `W/panel/DocTab.tsx`, `W/SidePanel.tsx`, `W/panel.ts`, `W/docState.ts`, `W/docState.test.ts`, `W/job/Answer.tsx`, `W/workspaces.ts`, `W/css/panel.css`
- Depende de: T1, T8, T10, T12
- Pronto quando: há testes de salvar, conflito e edição não salva.
- modelo: opus | esforço: high

## T15
- O que: frases prontas no servidor conforme o contrato, com migração no padrão de `20261214224318_AddWorkspaceMcpFields.cs` (`.Designer.cs` e snapshot).
- Arquivos: `C/Workspaces/WorkspaceModels.cs`, `C/Persistence/EventStore.cs`, `C/Persistence/Migrations/*`, `C/Workspaces/SqliteWorkspaceStore.cs`, `V/WorkspaceEndpoints.cs`, `T/WorkspaceStarterPromptTests.cs`
- Depende de: T10
- Pronto quando: banco antigo abre, e cliente que não manda o campo não apaga as frases.
- modelo: sonnet | esforço: medium

## T16
- O que: frases prontas na tela vazia (preenchem, não enviam) e na aba de configurações do projeto; "Exportar conversa (.md)" no menu da sessão e na paleta.
- Arquivos: `W/WorkspaceHub.tsx`, `W/Pane.tsx`, `W/types.ts`, `W/CommandPalette.tsx`, `W/sidebar/SessionRow.tsx`
- Depende de: T3, T15
- Pronto quando: a exportação tem todos os turnos, mesmo os não carregados na tela.
- modelo: sonnet | esforço: medium

## T17
- O que: acabamento. Trocar os apelidos de cor antigos pelos novos e removê-los de `theme.ts`; apagar CSS sem uso; painel da direita em tela cheia a 390 px; `README.md`; marcar como concluídos ou substituídos `docs/projects-chat-ux-implementation-plan.md` (Fase 4) e `docs/plan-bar-implementation-plan.md`.
- Arquivos: `W/css/*.css`, `W/settings/*.css`, `W/theme.ts`, `W/theme.test.ts`, `README.md`, `docs/projects-chat-ux-implementation-plan.md`, `docs/plan-bar-implementation-plan.md`
- Depende de: T1 a T15
- Pronto quando: nenhum `var(--purple)` e afins sobra em `W/`, incluindo `.tsx` (relatar os que estiverem fora da lista).
- modelo: sonnet | esforço: medium

## Resultado (2026-12-16)
- `W` passou (23 arquivos de teste, build ok). `S`: 3384 aprovados, 0 falhas, 11 ignorados.
- Conferido no app (servidor isolado, sem gastar cota): projetos, hub, frases prontas, aba Contexto, anexos e limite, estatísticas, painel e telas a 390 px, temas Prumo e Cal, medidor de API, migração da T15 em cópia de banco antigo.

## Segunda passada da conferência (pedidos de teste, `/jobs` interceptado no navegador, sem gastar cota)
- Passaram: aba Diff, comentário de linha e Pedir ajuste; Atividade e Equipe com filtro; Refazer (com confirmação), Refazer com, Comparar, Guardar (aviso sem projeto), Editar pergunta; diff na conversa; documento (abrir, editar, salvar no projeto, Implementar aqui); exportar conversa; seis painéis; editar frases prontas pela tela.
- Ícones de uso: medidor de comando, saldo sem porcentagem, 10 ícones na barra normal e compacta, terceiro tema, Provedores e Sistema.

## Terceira passada (2026-12-16, servidor isolado, Claude desligado)
- Teclado: Tab em sessão nova, Projetos, Quadro, Estatísticas e Configurações (Geral) sem controle invisível, sem nome ou clicável fora do alcance; paleta (Ctrl K, Esc devolve o foco), menu de executor, balão de cota, abas de Estatísticas por seta e reordenar ícones com foco acompanhando a linha.
- Pedido real com OpenCode (modelo grátis): criar `ola.py`, revisão, diff e merge na branch de um repositório descartável.
- Achado em aberto: pedir a criação de um `.txt` falha antes do executor, com "plan rejected: The plan only targets referenced plan/documentation files" (`C/Jobs/PlanValidator.cs`).

## Não conferido no app
- Arraste de arquivo e pasta no aplicativo Desktop.
