# Dependências entre os namespaces do Core

O Core é um projeto só. As pastas funcionam como camadas, e `ArchitectureTests` falha quando uma destas regras é quebrada.

| Namespace | Não pode depender de | O que é |
|---|---|---|
| `Contracts` | `Jobs`, `Events`, `Workers`, `Budget` | tipos usados por mais de uma camada |
| `Events` | `Jobs` | o formato do log |
| `Workers` | `Jobs`, `Budget` | quem executa um prompt |
| `Completions` | `Jobs`, `Events`, `Budget` | chamada de texto por provider (`ITextCompletion`) |
| `Kinds` | `Jobs`, `Workers`, `Budget` | o que cada tipo de entrega pede (`IKindRegistry`) |
| `Artifacts` | `Jobs`, `Workers` | arquivos que os jobs entregam: guarda, coleta e retenção |
| `Media` | `Jobs`, `Workers`, `Kinds` | linha do tempo, plano de frames e inspeção de vídeo |

`Jobs` orquestra e pode usar todos. `Budget` pode usar `Workers`.

Um tipo que duas camadas precisam, contra a direção acima, vai para `Contracts`. Os nomes dos tipos e os nomes das
propriedades fazem parte do formato dos eventos gravados: mover de namespace é seguro, renomear não.

# Costuras da verificação em estágios

`Kinds` diz quais estágios um job tem (`IStageSource`) e `CheckPipeline`, em `Jobs`, os roda. Processo externo só passa por
duas interfaces, trocadas por falsos nos testes:

- `IStageRunner`: roda um estágio numa worktree limpa do commit e lê arquivos dele (`VerifierStageRunner`).
- `ICommandRunner`: chama um programa com argumentos, sem shell; é por ela que `Media` usa `ffprobe` e `ffmpeg`
  (`ProcessCommandRunner`).

# Dependências nos construtores

O que o container sempre registra é parâmetro obrigatório: um registro esquecido vira erro, não um comportamento
diferente. `ConstructorDependencyTests` falha se um serviço registrado aparecer como parâmetro com valor padrão.

Continuam opcionais (`= null`) só os parâmetros que o container não fornece:

- `CodexAppServerClient`: nulo quando `CodexUseAppServer` está desligado.
- Pontos de troca para teste (funções, `HttpClient`, caminhos, limites), com o padrão de produção dentro da classe.

Os testes criam essas classes por `tests/Capataz.Tests/Support/Build.cs`, que mantém os padrões antigos.
