# UI e UX de logs no chat: pesquisa própria e plano revisado

Data: 15/12/2026
Base: [UI e UX de logs no chat (Alethe, DeepSeek Harness e Claude Code)](<UI e UX de logs no chat (Alethe, DeepSeek Harness e Claude Code).md>), chamado aqui de "relatório original".
Código analisado: `origin/main` em `5d98605`. O `main` local está em `722ac04` e divergiu (363 commits à frente, 431 atrás), então os links podem abrir uma versão mais antiga dos arquivos.

## Conclusão

O relatório original acerta o rumo: trocar o console por uma linha do tempo de ações, com o bruto à parte. Quatro pontos mudam o plano:

1. **Não esconder os arquivos atrás de uma contagem.** "Explorou 8 arquivos" é o formato que gerou a maior reclamação de UX do Claude Code, e o Cline desktop o removeu. O Capataz deve mostrar os nomes.
2. **O problema atual é pior do que o descrito para os workers principais.** Nas amostras de Claude, Codex e Antigravity dos testes, 100% das linhas chegam ao log como JSON cru. O card da subtarefa mostra só `Read`, `Bash` ou `command_execution`, sem dizer em quê.
3. **O resultado dos testes já sobrevive ao reload.** O relatório original diz que ele se perde, mas o fim da saída está no evento durável `verify.finished`. O card de testes pode ser feito só no frontend.
4. **A persistência das ações deve vir antes do acabamento visual.** Sem ela, a linha do tempo fica vazia ao recarregar e também ao abrir um pedido que já está rodando.

## 1. O que conferi no Capataz

### 1.1 JSON cru no log

O `origin/main` já tem um tradutor, `formatWorkerOutput` em [store.ts](../src/Capataz.Web/src/store.ts), que o relatório original não menciona. Ele só cobre DSH e OpenCode. Extraí a função e a rodei sobre as amostras de `tests/Capataz.Tests/Fixtures`:

| Amostra | Linhas | Exibidas como JSON cru |
|---|---:|---:|
| `claude-stream.ndjson` | 18 | 18 (14 passam de 400 caracteres e são cortadas) |
| `claude-plan-stream.jsonl` | 89 | 89 |
| `codex-appserver.jsonl` | 70 | 70 (23 cortadas) |
| `codex-exec.jsonl` | 7 | 7 |
| `agy-gemini-edit.ndjson` | 29 | 29 |
| `agy-sonnet-edit.ndjson` | 14 | 14 |
| `dsh-sample.jsonl` | 12 | 3 |

As amostras medem a função, não uma sessão real. No planejamento com Claude, por exemplo, o servidor pode filtrar os `stream_event` antes do envio.

### 1.2 Atividade sem alvo

`activityText` em [fmt.ts](../src/Capataz.Web/src/fmt.ts) compara nomes exatos em minúsculas (`read`, `grep`, `bash`). Resultado da execução:

| Worker | Ferramenta recebida | Texto no card |
|---|---|---|
| DSH, OpenCode | `read` em `src/A.cs` | `lendo src/A.cs` |
| Claude | `Read` em `src/A.cs` | `Read` |
| Claude | `Bash` com `dotnet test` | `Bash` |
| Codex | `command_execution` com `dotnet test` | `command_execution` |
| Codex | `file_change` em `src/A.cs` | `file_change` |
| Todos | `edit` em `src/A.cs` | `edit` |

O alvo chega ao navegador e é descartado. É a correção mais barata da lista.

### 1.3 O que sobrevive ao reload

| Dado | Durável? | Observação |
|---|---|---|
| Resultado dos testes | Sim | `verify.finished` traz `passed`, `exitCode`, `durationMs` e `outputTail`; `job.verify.finished` traz o mesmo, sem duração |
| Instalação de dependências | Sim | `dependencies.synced`, com `durationMs` e `outputTail` |
| Resumo do worker | Sim | `worker.finished` traz duração, tokens e a trajetória (chamadas, mudanças, erros) |
| Cada ação do worker | Não | `worker.activity` é transitório |
| Saída bruta do worker | Só em disco | `logs/<task>.jsonl`, sem endpoint e **sem horário por linha** |
| Saída bruta do lead | Não encontrei gravação | `LeadLineSink` só publica no stream |

O servidor só reenvia eventos duráveis. Por isso a perda também acontece em uma reconexão ou ao abrir um pedido em andamento.

A falta de horário enfraquece a Fase 3 original: reler o arquivo de log devolve a ordem das ações, mas não a hora nem a duração. O arquivo também é aberto em modo de acréscimo, então novas execuções da mesma tarefa ficam no mesmo arquivo.

### 1.4 Parte da Fase 2 já existe

`TrajectoryTracker.ToolError` em [TrajectoryTracker.cs](../src/Capataz.Core/Workers/TrajectoryTracker.cs) já reconhece falha de ferramenta em DSH, OpenCode, Codex, Antigravity e Claude. Falta ligar cada resultado à sua chamada (`callId`, `tool_use_id`, `item.id`) e publicar.

### 1.5 Outros problemas

- **Limite único de 400 linhas.** Uma suíte de testes verbosa expulsa do log os marcos do pedido.
- **Custo por linha.** Cada linha copia o array e atualiza o estado do pedido. Com vários workers, convém agrupar as atualizações por quadro de tela.
- **Acessibilidade.** A caixa tem `aria-label`, mas nenhum `role`.

## 2. O que conferi nas referências

### 2.1 Claude Code: a lição é o que deu errado

A versão 2.1.20 passou a resumir leituras como "Read 3 files". A [issue 21151](https://github.com/anthropics/claude-code/issues/21151), que pede o nome do arquivo, continua aberta com 186 votos e 135 comentários. O caso foi noticiado pelo [The Register](https://www.theregister.com/2026/02/16/anthropic_claude_ai_edits/).

Boris Cherny, da equipe, [defendeu a divulgação progressiva](https://news.ycombinator.com/item?id=46981968), mas admitiu que erraram para parte dos usuários. O [changelog](https://github.com/anthropics/claude-code/blob/main/CHANGELOG.md) mostra as correções seguintes:

| Versão | Correção | Regra para o Capataz |
|---|---|---|
| 2.1.45 | Mostra o arquivo ou padrão atual sob o resumo | O grupo ativo sempre diz o alvo |
| 2.1.210 | Contador de tempo na linha resumida | Ação longa precisa parecer viva |
| 2.1.269 | Deixa de reprocessar toda a conversa para montar resumos | Agrupar de forma incremental |
| 2.1.326 | Falhas pareciam sucesso; agora mostra "· 1 failed" | Nunca esconder falha em um grupo |
| 2.1.326 | Comandos que apagam arquivos apareciam como leitura | Na dúvida, não classificar shell como leitura |

### 2.2 Cline: voltou atrás no agrupamento

A versão [desktop-v0.0.12](https://github.com/cline/cline/releases/tag/desktop-v0.0.12), de 13/08/2026, removeu o resumo "Read 3 files · Ran 2 commands". Cada chamada ganhou linha, ícone, estado e detalhe próprios. O relatório original cita o Cline entre os que agrupam; para o app desktop, isso não vale mais.

### 2.3 DeepSeek Harness: a referência mais completa

A descrição original dos cards e do slot `tool.call.toolview` confere com o [README de ui-tool](https://github.com/deepseek-ai/deepseek-harness/blob/master/packages/client/ui-tool/README.md). Faltou o mais útil, que está nas [regras da conversa](https://github.com/deepseek-ai/deepseek-harness/blob/master/packages/client/ui-chat/src/client/conversation-nodes/README.md):

- **Quatro níveis de detalhe:** Compact, Standard, Detailed e Verbose. O padrão é Standard no desktop e Detailed na web.
- **Durante e depois são diferentes.** Em Detailed, as ações ficam visíveis enquanto o turno roda e viram grupos quando ele termina.
- **Turno que falhou ou foi parado não recolhe.**
- **A hora de recolher é configurável:** ao concluir ou só na próxima mensagem.

Uma diferença em relação ao "erro sempre aberto" do relatório original: no DSH, a linha de comando que falha mostra o código de saída em uma etiqueta discreta, e o corpo continua de abertura manual.

### 2.4 Alethe

As [notas de versão](https://github.com/Kc1t/alethe-agents/releases) confirmam os pontos principais: "Switch to chat", passos compactos, edições como diff e rolagem que para quando o usuário sobe. Duas ressalvas:

- "Switch to chat" **encerra o terminal** e abre um chat com a mesma conversa. Não são duas visões simultâneas, como o relatório original sugere.
- O mais próximo do Capataz é outro recurso: um card vivo da delegação, com estado, ação atual e resultado de cada worker.

### 2.5 Integração contínua e acessibilidade

O [GitHub Actions](https://docs.github.com/en/enterprise-server@3.17/actions/how-tos/monitor-workflows/use-workflow-run-logs) abre sozinho as etapas que falham, e a [Vercel](https://vercel.com/changelog/deployment-logs-filtering-now-available) filtra os erros quando o build falha. Isso apoia abrir o card de testes que falhou.

O papel [`log` do ARIA](https://developer.mozilla.org/en-US/docs/Web/Accessibility/ARIA/Reference/Roles/log_role) anuncia cada item novo. Em um stream de ferramentas, isso interrompe o leitor de tela o tempo todo. A [MUI](https://mui.com/x/react-chat/accessibility/) anuncia as transições em uma região `status` separada, e é o que recomendo.

### 2.6 O que não confirmei

- **`agenttail`:** o [projeto existe](https://github.com/ionut27001/agenttail) e se descreve como painel local ao vivo para DSH, Claude Code e Antigravity. Não verifiquei os detalhes de interface citados.
- **"Spine" vertical do Cline e do OpenCode:** não verifiquei.
- **Componentes internos do Claude Code** (`ToolGroup` e outros): não verifiquei em fonte oficial.

## 3. Desenho recomendado

### 3.1 Princípio

A conversa responde, nesta ordem: **está andando? em quê? deu certo? o que mudou?** O Capataz coordena vários workers, então a unidade principal é a subtarefa, não a chamada de ferramenta.

### 3.2 Enquanto roda

```text
● T1  Validar slug                     Codex · gpt-5      1min12
    Leu Slug.cs, SlugTests.cs, Program.cs e mais 2
    Editou src/Slugs/Slug.cs
  ● Executando dotnet test --filter Slug                    14s

● T2  Atualizar a API                  Claude · sonnet       48s
  ● Buscando "MapGet" em src/Capataz.Server                  2s

✓ Plano: 2 subtarefas                                      14:02
```

### 3.3 Quando termina

```text
✓ T1  Validar slug      Codex · 14 ações · 3 arquivos      1min31
✗ T2  Atualizar a API   Claude · 9 ações · 1 falha          2min04
    ✗ dotnet test                              saída 1 · 22s
      Expected 200, got 404
      [Ver saída] [Copiar] [Ver no Console]
```

### 3.4 Regras

1. **Leituras e buscas seguidas viram uma linha com nomes:** até três, depois "e mais N". Clicar mostra todas.
2. **Edições e comandos têm linha própria** e nunca entram no grupo de leitura.
3. **Um comando só é leitura se o parser tiver certeza.** Caso contrário, aparece como "Executou".
4. **Falha aparece em todos os níveis,** inclusive no resumo recolhido.
5. **Abrir sozinho só a falha que decidiu o resultado:** teste, integração ou subtarefa que falhou. Um `grep` com erro que o worker contornou fica marcado em vermelho, mas fechado.
6. **Nada recolhe sob o usuário.** O que ele abriu continua aberto, e a rolagem não salta.
7. **Verbo em português conforme o estado:** "Lendo" e "Leu", "Executando" e "Executou".
8. **Dois controles:** `Atividade | Console`, e o detalhe `Resumido | Detalhado`, salvo no navegador. Quatro níveis, como no DSH, são demais para começar. Padrão: Detalhado durante a execução e Resumido depois.
9. **Filtro por subtarefa** passa a levar ao grupo correspondente e vale também no Console.
10. **Movimento e leitor de tela:** respeitar `prefers-reduced-motion` e anunciar só início, falha e fim.

Os grupos usam `<button aria-expanded>`, como o `LiveLog` já faz.

## 4. Plano revisado

### Etapa 1: parar de mostrar ruído (só frontend)

- Corrigir `activityText` com uma tabela única de ferramentas (`Read`, `read`, `view_file` e equivalentes levam à mesma categoria).
- Tirar `worker.output` do log principal e levá-lo ao Console.
- Guardar marcos, ações e Console em listas separadas, cada uma com seu limite.

**Pronto quando:** nenhuma amostra de worker exibir JSON em Atividade, e todo worker mostrar o alvo quando ele existir.

### Etapa 2: card de testes (só frontend)

- Juntar `verify.started`, as linhas ao vivo e `verify.finished` em um card por execução.
- Após o reload, usar o `outputTail` do evento durável.
- Fazer o mesmo com `job.verify.*` e `dependencies.synced`.

**Pronto quando:** um teste que falhou mostrar comando, código de saída e fim da saída depois de F5.

### Etapa 3: ações com resultado e histórico (backend)

- Publicar início e fim de cada ação, com `callId`, estado, código de saída e erro curto, reaproveitando a lógica de `ToolError`.
- Gravar essas ações já normalizadas, com horário, em um arquivo por tarefa, incluindo as do lead. O código registra a regra "saída bruta vai para arquivo, nunca para o banco", e isto a respeita.
- Expor `GET /jobs/{id}/activity`. O navegador busca o histórico e segue pelo stream, descartando repetidos por um número de sequência.

**Pronto quando:** abrir um pedido no meio da execução mostrar as mesmas ações que uma aba aberta desde o início.

### Etapa 4: linha do tempo por subtarefa (frontend)

- Substituir o `LiveLog` pelos grupos da seção 3.
- Agrupar de forma incremental e atualizar a tela no máximo uma vez por quadro.
- Ligar a edição ao diff. Hoje `openDiff` recebe só o pedido; falta aceitar o arquivo.

**Pronto quando:** três workers simultâneos e 2.000 ações não travarem a rolagem.

### Depois

- `+N −M` por edição. O total por subtarefa pode vir do Git; por chamada, depende do que cada worker informa.
- Raciocínio do modelo, só se houver demanda.

### Diferença para o plano original

| Ponto | Original | Revisado |
|---|---|---|
| Leituras agrupadas | "Explorou 8 arquivos" | Nomes visíveis e "e mais N" |
| Saída de testes após reload | Tratada como perdida | Já disponível no evento durável |
| Detecção de falha por ferramenta | A construir | Reaproveitar `ToolError` |
| Histórico das ações | Última fase, com opção de reler o log bruto | Antes da linha do tempo, em arquivo próprio com horário |
| Erros | Sempre abertos | Abertos só quando decidem o resultado |
| Níveis de detalhe | Um modo e o Console | Resumido, Detalhado e Console |

## 5. Riscos

- **Testes de interface:** o `package.json` da web não tem executor de testes. A tabela de ferramentas e o agrupamento devem ser funções puras, testadas com as amostras existentes. Isso exige escolher um executor, como o Vitest.
- **Formato dos workers muda sem aviso.** Ferramenta desconhecida precisa de uma linha genérica com nome e alvo, nunca JSON.
- **Dados sensíveis:** comandos e saídas podem conter segredos. Não encontrei limpeza de segredos nos logs atuais. O novo arquivo de ações deve guardar só resumos curtos, e vale decidir por quanto tempo ele fica em disco.
- **Conflito com trabalho em andamento:** a interface mudou muito em `origin/main`. A implementação deve partir de lá.

A revisão geral de layout, sidebar e composer está em `reports/Análise de UI e UX da interface do Capataz.md`, no `origin/main`. Vários itens dela já foram entregues, como a sidebar redimensionável e o `MenuPill`. Este documento trata só da execução dentro do chat.

## Limites desta pesquisa

Li documentação, changelogs, issues e código. Não usei os aplicativos de referência nem abri o Capataz em execução. A máquina não tinha logs de pedidos reais, então as medições vêm das amostras de teste. Os números de votos e comentários são de 15/12/2026.
