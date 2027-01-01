# Medição B7: quantas chamadas gratuitas um job precisa

Roteiro da tarefa 2.2 do [plano](../superpowers/plans/2027-01-01-modelos-free-teto-e-rotacao.md). Os resultados vão para [relatorio.md](relatorio.md).

**Pergunta:** com quais valores de `FreeCalls:ReservePercent` e `FreeCalls:UnknownLimit` a maioria dos jobs aprovados cabe no teto?

## Como mede

- **Teto desligado, contagem ligada** (`Enabled: false`, `CollectTelemetry: true`). Com o teto ligado, o job pararia nele e não daria para saber de quanto precisava. Por isso não há pausas por teto nesta medição; `resumo.py` calcula depois quem caberia em cada valor.
- **Servidor à parte:** porta 5327 e dados em `D:/Projetos/_medicao-free/dados`. O Capataz instalado (porta 5317), a configuração e os jobs dele não mudam.
- **Só modelos gratuitos:** lead, crítica e roteador são Gemini, com OpenRouter de reserva. Claude e Codex ficam fora pelo `config.json` desta pasta, que aponta o executável deles para um nome que não existe.
- **Fila:** os jobs rodam um de cada vez. `Admission:MaxWaitHours` é 0,01 porque o `opencode` conta como assinatura e esperaria até 24 horas por cota ociosa.
- **Aceitação:** `verificar.py` roda os testes do commit real que resolveu a tarefa. O worker não os recebe, e cada tarefa usa uma cópia do repositório com a história só até o commit de partida.

## Tarefas

| Id | Tamanho | Repositório | O que pede | Linhas de código na solução real |
|---|---|---|---|---:|
| `p1` | pequena | capataz | ferramentas do Gemini preservam a codificação do arquivo | 29 |
| `p2` | pequena | ControlId.Net | remoção de objetos em lotes de 200 | 26 |
| `m1` | média | capataz | etapa só de leitura sai do plano em vez de rejeitá-lo | 41 |
| `m2` | média | ControlId.Net | certificado do equipamento fixado pelo SHA-256 | 170 |
| `g1` | grande | ControlId.Net | novas tentativas em comandos de leitura (a `a1` da B5) | 204 |

Os dois repositórios são públicos: o plano gratuito do Gemini pode treinar com o que recebe.

## Rodadas

São 12 jobs, um de cada vez. Uma rodada por dia, para todas começarem com a cota cheia.

| Dia | Rodada | Worker | Tarefas |
|---|---|---|---|
| 1 | `gemini-1` | `gemini` | as cinco |
| 2 | `gemini-2` | `gemini` | as cinco |
| 3 | `openrouter-1` | `opencode`, só com modelos do OpenRouter | `p1` |
| 4 | `openrouter-2` | `opencode`, só com modelos do OpenRouter | `p2` |

A cota do Gemini renova à 0h de Los Angeles (5h de Brasília em janeiro) e a do OpenRouter à 0h UTC (21h de Brasília). Comece depois das 5h e, nos dias 3 e 4, termine antes das 21h.

## Antes de começar

1. **Chaves.** Em 01/01/2027 esta máquina não tinha `GEMINI_API_KEY` nem `OPENROUTER_API_KEY`. Salve as duas na tela de configurações do Capataz instalado; o servidor da medição lê as variáveis do usuário ao iniciar.
2. **Espaço em disco.** Uma cópia do capataz compilada com testes ocupa cerca de 0,5 GB, e um job usa mais de uma. Em 01/01 o D: tinha 4,7 GB livres. Libere pelo menos 10 GB, ou defina `MEDICAO_FREE` com uma pasta em outro disco e troque o caminho nos comandos.
3. **Cota só para a medição.** Nos dias de rodada, não use as mesmas chaves em outro lugar, inclusive no servidor de `D:/Projetos/_capataz-video`. O servidor da medição só conta as chamadas dele.

## Preparar (uma vez)

Com o repositório no `main` atualizado:

```powershell
dotnet publish D:/Projetos/capataz/src/Capataz.Server -c Release -o D:/Projetos/_medicao-free/servidor --nologo
```

```powershell
python D:/Projetos/capataz/docs/B7-teto-free/montar.py
```

O segundo deve terminar com `5 tarefas, 12 jobs em 4 rodadas`.

## Rodar

**Terminal 1**, aberto durante toda a rodada:

```powershell
D:/Projetos/_medicao-free/servidor/capataz.exe serve --Capataz:DataDirectory=D:/Projetos/_medicao-free/dados
```

**Terminal 2.** O endereço vale para todos os comandos seguintes dele:

```powershell
$env:CAPATAZ_URL = "http://127.0.0.1:5327"
```

Confira antes de gastar cota. `geminiKey` e `openRouterKey` têm de ser `True`; `claudeFound` e `codexFound`, `False`:

```powershell
Invoke-RestMethod http://127.0.0.1:5327/config/capabilities | Select-Object geminiKey, openRouterKey, claudeFound, codexFound
```

Comece a rodada do dia, trocando o nome do arquivo:

```powershell
D:/Projetos/_medicao-free/servidor/capataz.exe paired run D:/Projetos/_medicao-free/gemini-1.json
```

Acompanhe em <http://127.0.0.1:5327> ou com:

```powershell
D:/Projetos/_medicao-free/servidor/capataz.exe paired report D:/Projetos/_medicao-free/gemini-1.json
```

A rodada acabou quando o relatório mostra 0 execuções sem fim. Se o servidor parar no meio, suba-o de novo e repita `paired run`: ele pula o que já terminou e repete o que foi interrompido ou cancelado. Não use `--again`, que repete tudo.

## Ler

```powershell
python D:/Projetos/capataz/docs/B7-teto-free/resumo.py
```

Saem três tabelas, prontas para colar no relatório: por execução, por papel e provider, e quantas aprovadas caberiam em cada `ReservePercent`.

- No Gemini, o resumo soma os modelos, porque o job troca de um para outro antes de pausar. Um job aprovado que passou da meia-noite de Los Angeles teve duas cotas; a conta é por um dia só.
- No OpenRouter, um job que bateu nas 50 chamadas do dia precisava de **pelo menos** 50. Marque-o assim, mesmo que tenha falhado.
- O conserto que o worker faz antes de entregar conta como `worker`, não como `repair`.

## Critério, fixado antes dos resultados

1. Com menos de 4 execuções aprovadas no Gemini, nada muda: a amostra não serve.
2. `ReservePercent` passa ao maior valor em que cabem pelo menos 3 de cada 4 execuções aprovadas do Gemini. Se 80 já atende, fica 80 e nada é gravado.
3. Se o OpenRouter pedir um valor menor que esse, registrar no relatório e não baixar: a opção é uma só para os dois providers, e duas execuções não bastam para mudar a do Gemini.
4. `UnknownLimit` fica em 3. Ele só vale para provider sem limite diário conhecido, que hoje é o `cerebras` no `free-http`, desligado por padrão. Medir isso depende da tarefa 4.1.

## Limites

- São 12 jobs: servem para escolher um teto, não para comparar workers.
- As tarefas têm pedido detalhado. Um pedido vago pode gastar mais chamadas.
- O repositório capataz é maior que a média, o que pesa na leitura de arquivos em `p1` e `m1`.

## Depois

Feche o terminal 1 com Ctrl+C. A pasta `D:/Projetos/_medicao-free` pode ser apagada quando o relatório estiver pronto e a Onda 3 não precisar mais dos jobs como "antes".
