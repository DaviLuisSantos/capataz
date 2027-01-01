# Dependências entre os namespaces do Core

O Core é um projeto só. As pastas funcionam como camadas, e `ArchitectureTests` falha quando uma destas regras é quebrada.

| Namespace | Não pode depender de | O que é |
|---|---|---|
| `Contracts` | `Jobs`, `Events`, `Workers`, `Budget` | tipos usados por mais de uma camada |
| `Events` | `Jobs` | o formato do log |
| `Workers` | `Jobs`, `Budget` | quem executa um prompt |
| `Completions` | `Jobs`, `Events`, `Budget` | chamada de texto por provider (`ITextCompletion`) |
| `Privacy` | `Jobs`, `Events`, `Workers`, `Budget`, `Completions` | para quais providers o conteúdo de um repositório pode ir |
| `Kinds` | `Jobs`, `Workers`, `Budget` | o que cada tipo de entrega pede (`IKindRegistry`) |
| `Artifacts` | `Jobs`, `Workers` | arquivos que os jobs entregam: guarda, coleta e retenção |
| `Fleet` | `Jobs`, `Workers`, `Budget` | dados de uso de várias instalações em uma central: identidade, redução do evento, envio e `fleet.db` |
| `Media` | `Jobs`, `Workers`, `Kinds` | linha do tempo, plano de frames e inspeção de vídeo |

`Jobs` orquestra e pode usar todos. `Budget` pode usar `Workers`.

Um tipo que duas camadas precisam, contra a direção acima, vai para `Contracts`. Os nomes dos tipos e os nomes das
propriedades fazem parte do formato dos eventos gravados: mover de namespace é seguro, renomear não.

# Privacidade do repositório nas chamadas

`DataScope` guarda as regras do repositório e acompanha as chamadas assíncronas. Quem começa um trabalho de um repositório fora
de um job em execução abre o escopo com `DataScope.Enter`; quem escolhe um provider pergunta a `DataScope.Refusal`; quem está prestes a
chamar um passa por `DataScope.PassAsync`, que também registra o envio (`data.sent`). As chamadas de texto já passam por ele no
`TextCompletionRegistry`. Um cliente que troca de modelo sozinho filtra a lista com `DataScope.ModelFilter`. Uma chamada sem
escopo é recusada quando a configuração limita algum repositório.

# Imagens nas chamadas de texto

`TextCompletionRequest.Images` leva arquivos (`CompletionImage`: caminho e MIME) junto do prompt, e só vale para o
provider com `ITextCompletion.AcceptsImages` (o padrão é `false`). Sem imagens, o pedido é o mesmo de uma chamada de texto.

- `claude`: a CLI recebe os caminhos no prompt e a ferramenta `Read` para abri-los.
- `codex`: `-i` em `codex exec`; um pedido com imagens não usa o app-server.
- `gemini`: os arquivos seguem no corpo do pedido.
- `openrouter` e compatíveis com OpenAI: só quando o modelo está em `VisionModels`.
- `ollama`: não aceita; a chamada volta como não executada.

Quem usa é o crítico visual (`IVisualCritic`, em `Jobs`; ver `docs/jobs.md`).

# Costuras da verificação em estágios

`Kinds` diz quais estágios um job tem (`IStageSource`) e `CheckPipeline`, em `Jobs`, os roda. Processo externo só passa por
duas interfaces, trocadas por falsos nos testes:

- `IStageRunner`: roda um estágio numa worktree limpa do commit e lê arquivos dele (`VerifierStageRunner`).
- `ICommandRunner`: chama um programa com argumentos, sem shell; é por ela que `Media` usa `ffprobe` e `ffmpeg` e que
  `ContractPreparer`, em `Jobs`, chama a narração (`ProcessCommandRunner`).

# Onde as regras do tipo viajam

`Kinds` declara (`KindDefinition`) e `Jobs` leva; `Contracts` e `Events` recebem só tipos primitivos.

- `ContractFiles` valem conforme `KindDefinition.ContractOf(n)`: sempre em `motion`, só com mais de uma subtarefa em `document` e `general`.
- `LeadRules`: `LeadCaller` põe em `LeadRequest.KindRules`; `LeadPrompt` escreve depois do pedido. O prefixo estável do
  prompt não muda com o tipo.
- `WorkerRules`, `ContractFiles` e `ContractOwner`: `JobScheduler` põe em `SubtaskRunRequest`; `SubtaskPrompt` escreve as
  regras, e `QueuedSubtaskRunner` copia os arquivos do contrato e o dono para `task.created`, de onde o
  `TaskOrchestrator` os lê para a guarda do contrato (`ContractGuard`). No reparo da integração quem guarda é o
  `RepairEngine`, com os globs do tipo do job.
- `RequiresContract`: `PlanValidator` exige a subtarefa de contrato, e o `JobScheduler` roda o `ContractPreparer` na
  branch dela antes de dar o sucesso, para as dependentes começarem do commit preparado.

# Pasta sem git e entrega dos arquivos finais

- Adoção: `FolderAdoption`, em `Git`. `JobService` a chama antes de preparar o job; ela não conhece `Jobs` nem `Kinds`
  (os globs de saída chegam como lista de textos).
- Arquivos grandes: `WorktreeAssets`, em `Git`, os leva para as worktrees. Onde alguém escreve (`TaskOrchestrator`,
  `RepairEngine`, `ContractPreparer`) é `SyncAdoptedForWriting`: cópia até o limite, link acima dele, e `LinkedOriginals`
  confere os originais depois da execução. Nas worktrees de verificação é `SyncAdopted`, só com links.
- Entrega: `ArtifactExporter`, em `Artifacts`, chamada depois de um merge feito, por `JobMerger` (que antes commita o
  estado da pasta adotada) e por `JobAutoMerger` (que não commita).

# Dependências nos construtores

O que o container sempre registra é parâmetro obrigatório: um registro esquecido vira erro, não um comportamento
diferente. `ConstructorDependencyTests` falha se um serviço registrado aparecer como parâmetro com valor padrão.

Continuam opcionais (`= null`) só os parâmetros que o container não fornece:

- `CodexAppServerClient`: nulo quando `CodexUseAppServer` está desligado.
- Pontos de troca para teste (funções, `HttpClient`, caminhos, limites), com o padrão de produção dentro da classe.

Os testes criam essas classes por `tests/Capataz.Tests/Support/Build.cs`, que mantém os padrões antigos.

# Subida do servidor

Os serviços registrados com `AddHostedService` sobem antes de a porta abrir. Por isso:

- O que demora com o tamanho dos dados não vai em `StartAsync`: `JobRunnerHostedService` recoloca os jobs da execução anterior
  em `StartedAsync`, em segundo plano, com o servidor já respondendo. Quem mexe nesse caminho conta com cancelamentos no meio.
- `PortGuard` só vê um servidor que já abriu a porta. O que ainda está subindo é visto por `DataDirectoryLock` (`server.lock` na
  pasta de dados): o segundo servidor sai antes de abrir o banco.
