# Medição do agente generalista: vídeo, documento e texto (Fase 5)

15 pedidos reais em 23/12/2026, num servidor isolado com o código de `ace71a7`, sem MCP e sem memória, no máximo 2 jobs ao mesmo
tempo. Nenhum job foi refeito para trocar um resultado ruim. Cada entrega foi aberta e conferida contra o pedido e os dados.

**Resultado:** 13 dos 15 pedidos foram entregues; 9 terminaram verificados. A meta do vídeo foi cumprida: os 5 do mesmo pedido
saíram completos e verificados, 4 deles bons ao olho. **O selo "verificado" ainda não garante o resultado:** 2 dos 9 têm erro no
conteúdo (um vídeo com o texto no terço de cima, um resumo que aponta a maior venda errada), e outros 2 levam junto um rascunho
esquecido. Não saíram o vídeo narrado, por falta de um pacote de voz na máquina, e a apresentação com logo, porque a CLI não
envia os anexos do projeto.

| Tipo | Pedidos | Entregues | Verificados | Bons ao olho | Entregues com falha |
|---|---|---|---|---|---|
| Vídeo, mesmo pedido de 2 cenas | 5 | 5 | 5 | 4 | 1 |
| Vídeo de dados | 1 | 1 | 1 | 1 | 0 |
| Vídeo narrado | 1 | 0 | 0 | 0 | 0 |
| Documento Marp | 3 | 2 | 0, por desenho | 0 | 2 |
| Documento Typst | 2 | 2 | 0, por desenho | 1 | 1 |
| Texto em pasta sem git | 3 | 3 | 3 | 1 | 2 |
| **Total** | **15** | **13** | **9** | **7** | **6** |

Documento termina sempre `unverified: true`, porque o tipo não tem estágio que meça o layout.

## O que esta medição não responde

- Cada linha é uma única execução. Só o vídeo de 2 cenas foi repetido, e cinco vezes não dão uma taxa precisa.
- **Quase todo o reparo foi feito por um só provider.** A cota gratuita do `gemini` acabou ou ele respondia 503, e o `opencode`
  nunca respondeu. Como a escada se sai com todos de pé não é conhecido.
- O fluxo narrado (voz e transcrição) não foi medido: parou na voz.
- `BRIEF.md`, partes e consolidação do tipo `general`, e a divisão de documento em seções, não rodaram: o roteador mandou esses
  pedidos para uma única subtarefa.
- Anexo somente leitura com arquivo grande não foi exercitado.
- Os vídeos foram vistos em folhas de quadros, não assistidos inteiros. As telas da web não foram abertas.

## Jobs

Custo é o que a CLI informa, com reparo e crítico. "→" é a escalada automática para um job novo.

| Pedido | Fim | Tempo | Subtarefas | Reparos que resolveram | Crítico | US$ | Ao olho |
|---|---|---|---|---|---|---|---|
| Vídeo 1 | verificado | 11m15 | 1 | 0 | aprovou | 0,198 | bom |
| Vídeo 2 | verificado | 11m14 | 1 | 1 (alarme falso) | aprovou | 0,202 | bom |
| Vídeo 3 | verificado | 12m54 | 1 | 1 | reprovou, depois aprovou | 0,211 | bom |
| Vídeo 4 | verificado | 3m26 | 1 | 1 | reprovou, depois aprovou | 0,293 | bom |
| Vídeo 5 | **verificado** | 9m20 | 1 | 0 | **aprovou** | 0,107 | **texto no terço de cima, fora do brilho** |
| Vídeo de dados | falhou → verificado | 1m29 + 4m49 | 4 na escalada | 2 | reprovou, depois aprovou | 0,210 + 0,421 | bom; barras medidas em pixels, erro abaixo de 0,4% |
| Vídeo narrado | **falhou → falhou** | 11m51 + 1m00 | 1, depois parou no contrato | 2 | reprovou 2 vezes | 0,409 + 0,065 | sem vídeo |
| Marp com logo | **falhou → falhou** | 19m46 + 1m22 | 1 | 0 | reprovou: falta o logo | 0,092 + 0,061 | sem PDF |
| Marp, fidelidade aos fatos | não verificado, parcial | 1m23 | 1 | 1 (piorou) | reprovou, depois aprovou | 0,140 | útil: não diz que faltam data, lugar e contato |
| Marp comum | não verificado | 1m05 | 1 | 0 | aprovou | 0,001 | útil: "INCORRETO" no mesmo verde de "CERTO" |
| Typst com valores em R$ | falhou → não verificado | 49 s + 1m00 | 1 | 0 | aprovou | 0,027 + 0,097 | bom; todos os valores conferem |
| Typst com seções | não verificado | 2m21 | 1 | 2 | reprovou, depois aprovou | 0,177 | útil, com **regras inventadas** |
| Texto A, relatório de anexos | verificado | 1m22 | 1 | 1 | aprovou | 0,187 | bom; sobra um rascunho na raiz |
| Texto B, limpeza de CSV e resumo | **verificado** | 2m52 | 1 | 0 | **aprovou** | 0,435 | **maior venda errada**; o resto confere |
| Texto C, plano com seções | **verificado** | 1m30 | 1 | 1 | aprovou | 0,214 | texto bom, mas a pasta fica com **dois planos diferentes** |

Total dos 15 pedidos: US$ 3,55. Um job extra, fora da conta, repetiu a apresentação com logo pela API, com o projeto informado: o
logo chegou à capa, em 2m28 e US$ 0,13. Ao olho, útil com falhas de texto.

## Verificado com defeito

1. **Vídeo 5.** O texto fica a cerca de 22% da altura, e o pedido diz "no centro". É o mesmo defeito que o crítico `claude`
   reprovou nos vídeos 3 e 4. Aqui o crítico foi o `gemini`, que descreveu "balanced composition centered on the screen". O estágio
   `geometry` não mede centralização.
2. **Texto B.** O resumo diz que a maior venda é a V0004, de R$ 440,20; no CSV que ele próprio gerou é a V0067, de R$ 456,30. O
   `facts` não confere cálculo, e o crítico `gemini` disse que tudo atende ao pedido.
3. **Textos A e C.** O worker gravou na raiz, `output_missing` acusou e o reparo gerou o arquivo em `out/`, sem apagar o primeiro.
   No C, depois do merge, a pasta tinha dois planos diferentes (159 e 110 linhas). No A o rascunho está no commit; o merge não foi
   feito.

Nos merges feitos (B e C), os arquivos do usuário ficaram intactos, conferidos por hash.

## O que falhou

- **Apresentação com logo: defeito do produto.** `capataz run --workspace` mostra o projeto escolhido, mas não envia o
  identificador dele ao criar o job (`CliRunner.cs`). Anexos e instruções do projeto não chegam. O crítico acusou certo a falta do
  logo, e nenhuma das 5 tentativas de reparo tinha como resolver.
- **Vídeo narrado: três problemas em sequência.**
  1. O pedido diz "narrado", mas foi para uma subtarefa direta, que não gera a voz. O worker entregou como parcial, avisando que
     faltava o áudio; a falta de som foi só aviso (`film_silent`).
  2. O crítico `gemini` reprovou três cenas por texto "alto demais" ou "no terço de baixo". Na folha que ele recebeu, os três
     estão no meio: alarme falso, e foi ele que encerrou o job.
  3. A escalada planejou a narração e parou em 1 minuto: o pacote de voz `kokoro-onnx` não está instalado na máquina. O
     `capataz doctor` não tem checagem para isso (lido no código).

## Checagem e crítico

| Estágio | Bloqueios | Alarme verdadeiro | Alarme falso |
|---|---|---|---|
| `geometry`: `motion_appears_late` | 3 | 0 | 3: a asserção usou o tempo da cena, e a checagem usa o do filme |
| `geometry`: `motion_out_of_order` | 1 | 0 | 1, para quem assiste |
| `geometry`: `panel_out_of_canvas` | 0 | | |
| `setup`: cenas sobrepostas | 1 | 1 | 0 |
| `compile`: Typst | 2 | 2 | 0 |
| `outputs`: `output_missing` | 2 | 2 | 0 |
| `facts` | 0 | | |

- `facts` deu **39 avisos, todos falsos**: somas certas ou datas escritas de outro jeito. Nenhum bloqueou. Não apontou nenhum dos
  erros reais (maior venda, regras inventadas).
- Erro de Typst em camadas: 1 caso. O reparo resolveu os 4 delimitadores abertos e apareceu outro erro, `locate`, que não existe
  mais. O job falhou e a escalada entregou.
- **Crítico `claude` (visual):** 6 aprovações e 5 reprovações. Pegou o texto fora do centro nos vídeos 3 e 4 e a página quase vazia
  do Typst. Errou no Marp de fidelidade: reprovou "contato a confirmar (não informado)", que era o certo, e o reparo pôs no lugar
  um canal que o pedido não dá.
- **Crítico `gemini` (visual):** 5 aprovações e 5 reprovações. Acertou o logo ausente (2 vezes) e as cores do job extra. Errou a
  posição do texto nos dois sentidos: aprovou o vídeo 5 e reprovou o narrado. Os dois bloqueios do vídeo de dados são duvidosos.
- Hipótese, não verificada: os quadros chegam ao crítico numa folha com faixas pretas acima e abaixo de cada um, o que pode
  confundir a leitura da altura.
- **Aviso do crítico não vira correção**, nem quando há reparo na mesma rodada: o "WhatsApp" inventado e a rotina sem horários
  continuaram no Typst entregue.
- Ninguém pegou as regras inventadas do Typst com seções: idade mínima, autorização por escrito, vagas para acolhimento.

## Reparo

| Provider | Tentativas | Resolveram | Por que não |
|---|---|---|---|
| `claude` | 17 | 13 | 2 sem mudança, 2 reprovadas na checagem |
| `gemini` | 14 | 0 | 12 por cota ou 503, 1 sem mudança, 1 reprovada |
| `opencode` | 2 | 0 | nenhum modelo respondeu |

- "Resolveu" é o que o Capataz registrou. Dois desses pioraram o resultado ao olho: a troca do contato no Marp e, no narrado, um
  espaço exagerado entre as palavras para a frase alcançar a largura exigida pelo crítico.
- A guarda contra regressão não agiu nenhuma vez (`repair.undone`: 0). Ela compara achados de checagem, e essas duas pioras não
  geram achado. Nos 5 vídeos repetidos nenhum reparo piorou o resultado.
- `opencode` fora do ar custa cerca de 9 minutos por chamada até desistir; foi a maior parte do tempo do vídeo 3.

## O que o Capataz diz no fim

- Para vídeo e texto sem comando de teste, a CLI avisa no começo que o job "will end without verification". Não é verdade: 9
  desses jobs terminaram verificados.
- No fim de um texto, a CLI diz "completed" e mostra o comando de merge. A API devolve `noChanges: false`; pela condição lida no
  código, a web não mostraria "não deixou alterações para juntar". Não conferido na tela.

## Critério de pronto

| Critério | Situação |
|---|---|
| vídeo de 2 cenas: ao menos 4 de 5 entregues e verificados, sem regressão no reparo | **cumprido**: 5 de 5, sem regressão; 4 de 5 bons ao olho |
| 1 vídeo narrado | **não cumprido**: falhou |
| 1 vídeo de dados | cumprido, na escalada |
| 3 Marp, com anexo e fidelidade aos fatos | **em parte**: o de anexo falhou pela CLI; o de fidelidade não inventou telefone, e-mail nem data, mas indicou um canal não informado |
| 2 Typst | cumprido, um com regras inventadas |
| texto, casos A e B | entregues; B com um dado errado |
| texto, caso C com `BRIEF.md` e consolidação | **em parte**: entregue, mas sem passar por esse fluxo |

| Replanejar se | Situação |
|---|---|
| HyperFrames abaixo de 60% em 5 | não: 100% entregues e verificados, 80% bons ao olho |
| `facts` com falsos positivos frequentes | **frequentes, sim**: 39 de 39 avisos. A saída prevista, só avisar, já é o comportamento para números e datas; nada foi bloqueado |
| anexo somente leitura quebra ferramenta | não verificado: nenhum arquivo grande |
| testes `Slow` mostram mudança de arquitetura | fora desta bateria |

## Itens abertos

1. **Alta.** `run --workspace` não envia o projeto: anexos e instruções somem sem aviso.
2. **Alta.** Centralização do texto depende só do crítico, e o `gemini` errou nos dois sentidos. Falta medir em `geometry`.
3. **Alta.** Conta errada em resumo passa por `facts` e pelo crítico e sai verificada.
4. **Alta.** Pedido narrado vai para uma subtarefa direta, sem voz, e a falta do pacote de voz só aparece no meio do job.
5. **Média.** O rascunho gravado fora de `out/` fica no commit e vai para a pasta do usuário.
6. **Média.** O crítico empurra contra a lacuna honesta ("não informado"), e regra inventada em documento não é vista.
7. **Média.** Aviso do crítico nunca é corrigido.
8. **Média.** `motion_appears_late` reprova quando a asserção usa o tempo da cena.
9. **Média.** `opencode` indisponível segura o job por cerca de 9 minutos.
10. **Baixa.** A CLI diz que o job terminará sem verificação quando ele termina verificado.
11. **Baixa.** Os avisos de número e data do `facts` só fizeram ruído.

## Depois das correções

Os defeitos acima foram corrigidos e os casos afetados rodaram de novo no mesmo dia, com o código de `081610c`, outro servidor
isolado e dados novos. As regras foram as mesmas.

**Resultado:** os 8 pedidos da rodada foram entregues, nenhum com erro de conteúdo visto num job verificado. Os 3 vídeos saíram
centrados, o logo chegou pela CLI, a maior venda saiu certa e o arquivo foi para o lugar pedido. Continuam abertos o crítico
`gemini`, que reprovou 2 dos 3 vídeos por alarme falso, a lacuna de contato, ainda preenchida com um canal que ninguém deu, e os
arquivos de trabalho que ficam na pasta do usuário.

| Pedido | Fim | Tempo | Subtarefas | Reparos que resolveram | Crítico | US$ | Ao olho |
|---|---|---|---|---|---|---|---|
| Vídeo 1 | verificado | 20m48 | 1 | 1 (alarme falso) | reprovou, depois aprovou | 0,159 | bom |
| Vídeo 2 | verificado | 1m34 | 1 | 0 | aprovou | 0,152 | bom |
| Vídeo 3 | verificado | 12m05 | 1 | 1 (alarme falso) | reprovou, depois aprovou | 0,222 | bom |
| Marp com logo, por `run --workspace` | não verificado, por desenho | 42 s | 1 | 0 | aprovou | 0,047 | bom: logo na capa e cores do logo |
| Marp, fidelidade aos fatos | não verificado, parcial | 51 s | 1 | 0 | aprovou | 0,083 | útil: dia, horário e local "a confirmar"; o contato não |
| Texto B, limpeza de CSV e resumo | verificado | 3m45 | 1 | 0 | aprovou | 0,663 | bom: maior venda certa, tudo confere |
| Texto em partes, manual com 5 fontes | verificado | 3m06 | 7 | 0 | aprovou | 0,763 | bom, com 6 arquivos de trabalho na pasta depois do merge |
| Texto em lugar pedido, `relatorios/2026/` | verificado | 56 s | 1 | 1 | reprovou, depois aprovou | 0,089 | bom: lugar certo, sem sobra |

**Dois jobs a mais, por erro de quem mediu:** os projetos de documento foram criados primeiro em Typst, e não em Marp. Os dois
rodaram assim, e os pedidos foram refeitos em Marp. O do logo saiu bom (10m11, US$ 0,070). O de fidelidade ficou pior que o de
Marp: não declara que faltam dia, local e contato, manda o leitor ao "grupo oficial do bairro", e o crítico `gemini` aprovou
(10m08, US$ 0,080).

Um pedido narrado rodou só para ver a parada: falhou em 8,4 s, por US$ 0,004, com a instrução de instalar o `kokoro-onnx`. Total da
rodada, com os três jobs extras: US$ 2,33.

### O que cada correção fez na prática

| Correção | O que se viu |
|---|---|
| Regra de altura da cena | funcionou: os 3 vídeos estão centrados desde o primeiro commit |
| `scene_container_collapsed` | não agiu: nenhuma cena tinha o defeito. Num job real, continua não verificado |
| `bySec` contado do início do vídeo | nenhum `motion_appears_late` em 3 vídeos (eram 3 alarmes falsos em 7 pedidos) |
| `run --workspace` envia o projeto | funcionou: o logo chegou nas duas vezes |
| Lacuna declarada passa no crítico | funcionou em 1 de 2: no Marp o crítico `claude` aceitou "a confirmar"; no Typst o worker nem declarou a lacuna |
| Fato inventado bloqueia | funcionou 1 vez: o `claude` bloqueou "gratuitas" e "Vagas limitadas!", e o reparo tirou. O canal de contato passou nas duas |
| `facts` num aviso só | 2 avisos, em vez de dezenas. Os 17 valores citados estavam todos certos |
| Arquivo fora do lugar | nenhum worker errou o lugar, então `output_misplaced` não agiu. Sem rascunho na raiz |
| Lugar pedido fora de `out/` | funcionou: o arquivo foi para lá, e os do usuário ficaram intactos, conferidos por hash |
| Pedido em partes | `BRIEF.md`, 5 partes em paralelo e montagem rodaram sem forçar o plano; números e termos iguais do começo ao fim |
| Folha nova do crítico | nenhum erro de posição em 5 olhadas de vídeo. O `gemini` passou a errar outra coisa |
| Aviso de voz ausente | funcionou no `capataz doctor` e na parada do job |

Não dá para dizer que a maior venda saiu certa por causa das correções: foi uma única execução, e nada nelas confere esse cálculo
de forma direta.

### O que continua aberto

1. **Alta.** O crítico `gemini` reprovou 2 dos 3 vídeos porque o quadro de 4,2 s está vazio. É a entrada da frase, 0,2 s depois do
   corte, e não o meio da cena, como ele disse. No vídeo 2 o `claude` viu o mesmo quadro e o considerou normal. O reparo só
   adiantou a entrada, mas custou mais de 9 minutos em cada um, quase todos esperando o `opencode`.
2. **Média.** O `opencode` fora do ar segura cerca de 9 minutos por chamada. Aconteceu 5 vezes nesta rodada e é quase todo o tempo
   dos jobs lentos.
3. **Média.** Contato não informado vira "procure na reunião ou no grupo", em Marp e em Typst, e nenhum crítico barrou.
4. **Média.** Depois do merge de um texto em partes, `BRIEF.md` e `parts/` ficam na pasta do usuário.
5. **Média.** O crítico de texto só recebe os arquivos citados pelo nome. Quando o pedido cita a pasta ("as duas atas em atas/"),
   ele não recebe o conteúdo, e avisou que não pôde conferir os fatos.
6. **Baixa.** Contradição dentro da fonte não chega ao leitor: a fonte do manual chamava de sábado duas datas que não são. Quem
   montou o texto notou e avisou na mensagem final, mas o manual não diz nada e o crítico não viu.
7. **Baixa.** Os avisos de `facts` ainda não apontaram nenhum erro real em job.
8. **Baixa.** A mensagem da voz ausente está mal escrita ("this machine has no the Python packages"), e o motivo registrado é
   `test_command_not_found`.
9. **Baixa.** O `capataz run` não avisa mais que o job terminará sem verificação, mas o `capataz chat` ainda avisa isso numa pasta
   de texto, onde os jobs terminam verificados.
10. **Não verificado.** Vídeo narrado completo, `scene_container_collapsed` e `output_misplaced` num job real, e a escada de reparo
    com todos os providers de pé: aqui o `claude` resolveu 4 de 4 tentativas, o `gemini` 0 de 4 e o `opencode` 0 de 3.

Depois desta rodada, os itens 1, 5 e 8 receberam correção no código e o 9 só mudou de texto. Nenhum deles foi conferido num job
real.

## Rodada 3: fechamento

No mesmo dia, com o código de `69a154c` e os dois ajustes que a própria rodada pediu, em servidores isolados, sem MCP e sem memória.

**Resultado:** os 5 pedidos de entrega da bateria saíram: os 2 vídeos e os 2 textos terminaram verificados, e a apresentação, não
verificada, por desenho. O vídeo narrado saiu completo pela primeira vez. Dois problemas apareceram durante a rodada e foram
corrigidos e medidos de novo: um canal inventado que ainda passou no Marp, e chamadas ao `opencode` de até 2m26. Cada linha é uma
execução.

| Pedido | Fim | Tempo | Reparos | Crítico | US$ | Ao olho |
|---|---|---|---|---|---|---|
| `opencode` fora do ar | falhou, como esperado | 1m18 | 0 | | 0 | desistiu em 2 modelos |
| Vídeo de 2 cenas | verificado | 5m14 | 0 | `gemini` aprovou | 0,119 | bom: centrado, frases e tempos certos |
| Vídeo narrado | verificado | 7m29 | 0 | `claude` aprovou | 0,356 | bom, com 5,3 s em vez dos cerca de 12 s pedidos |
| Marp, fidelidade aos fatos | não verificado, por desenho | 1m05 | 0 | `gemini` aprovou | 0,004 | **"consulte os canais oficiais do bairro"**, que ninguém deu |
| Texto, pasta `atas/` com contradição | verificado | 2m06 | 0 | `claude` aprovou | 0,114 | bom: a nota diz que 17/01/2027 é domingo |
| Texto em partes, 5 fontes, pasta sem git | verificado | 3m48 | 0 | `claude` aprovou | 0,366 | bom, com repetições que o crítico avisou |
| Marp, depois do ajuste (3 pedidos) | não verificados, por desenho | 1m23, 2m50, 4m44 | 1 no terceiro | aprovou os 3 | 0,329 | 3 de 3 só com "a confirmar", sem canal inventado |

Total: US$ 1,29. Os dois jobs que mediram o `opencode` de novo custaram zero.

### O que cada correção fez na prática

| Correção | O que se viu |
|---|---|
| `opencode` desiste cedo | funcionou depois de um ajuste. Contar só modelos travados **seguidos** deixou passar chamadas de 1m32, 1m54 e 2m26, porque um modelo sem cota no meio zerava a conta. Contando os travados da execução inteira: 1m22 na primeira chamada e 30 s na seguinte, contra cerca de 9 minutos |
| 30 s até o primeiro evento | não cortou modelo saudável: numa sonda à parte, nenhum de 4 modelos respondeu em 70 a 100 s. Com o serviço de pé, **não foi medido** |
| Rótulo do quadro de entrada | nenhum alarme falso, em 1 vídeo com o `gemini`. É pouco para uma taxa |
| Canal que ninguém deu | a primeira redação da regra não bastou. Com "a lacuna termina em 'a confirmar'", 3 de 3 |
| Contradição da fonte | funcionou: a nota está no texto entregue, e o crítico conferiu a data |
| Pasta citada com `/` | funcionou: o crítico recebeu as duas atas |
| Contrato e partes fora da raiz | funcionou: depois do merge a pasta tem `fontes/`, `out/` e `.capataz-work/`; fontes conferidas por hash |
| Narração | voz, transcrição, linha do tempo, render e checagem do som rodaram; as 19 palavras transcritas são as do pedido |
| Guarda contra regressão do crítico | **não agiu**: nenhum reparo piorou. Só há teste automático |

### O que continua aberto

1. **Média.** Num vídeo narrado, a duração pedida é ignorada: vale o tamanho da voz, e nada avisa a diferença.
2. **Baixa.** A voz do narrado tem 5,40 s e o filme, 5,33 s: os últimos 0,06 s são cortados.
3. **Baixa.** Com o `opencode` fora do ar, subtarefas em paralelo pagam a espera cada uma: o circuito só abre na terceira falha.
4. **Baixa.** `capataz run` não adota pasta sem git; pela API, `adoptFolder` funciona.
5. **Não verificado.** A guarda contra regressão, `scene_container_collapsed` e `output_misplaced` num job real.
