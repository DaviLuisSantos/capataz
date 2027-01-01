# Vídeo com Remotion e three.js, feito pelo Capataz com modelos gratuitos

Objetivo: um único prompt gera um vídeo de apresentação do Capataz, com edição avançada, 2D e 3D. O mesmo prompt roda primeiro no
Claude (referência) e depois no Capataz, só com modelos gratuitos, até o resultado ser no mínimo tão bom.

## Estado atual

Atualize esta seção ao terminar cada passo.

- [x] Onda 0: levantamento
- [x] Onda 1: prompt, régua e vídeo de referência (`D:/Projetos/_capataz-video/claude/out/video.mp4`, 44,8 s, pronto às 18:13, cerca de 2 h de sessão).
  Notas: Edição 5; 3D 4,5; Motion 2D 4,5; Composição 4,5; Mensagem 4,5; Unidade 5; Som 4 (medido, não ouvido). Média 4,6: satisfatório.
- [ ] Onda 2: A, B e o crítico gratuito de C prontos, com testes; D (`capataz new motion --three`) pronta, com teste; os quadros dos cortes (C) já entram na folha quando sobra espaço
- [ ] Onda 3: configuração só gratuita em `D:/Projetos/_capataz-video/servidor/dados/config.json`; servidor na porta 5399
  - Rodada 1 (28/12, 17:25): recusada em 1 s, sem chamar modelo: falta `ffprobe` na máquina. O ffmpeg que vem com o Remotion não serve, porque
    não tem `blackdetect`, `freezedetect`, `drawtext` nem `tile`.
  - Cota gratuita do OpenCode esgotada às 17:19, para todos os modelos de uma vez ("Free usage limit reached"). Às 17:28 continuava fechada; às 17:30 voltou a responder.
  - Rodadas 2 e 3 (17:29 e 17:31): canceladas por mim. O job ia inteiro para um worker, sem plano, porque o catálogo dava o `opencode` como
    desligado sem `OPENROUTER_API_KEY`. Corrigido em `WorkerCatalog`: a chave só é exigida quando todos os modelos são do OpenRouter.
  - Rodada 4 (17:38): cancelada por mim. Ainda sem plano: quando o roteador falha, a regra de reserva mandava direto para um worker barato.
    Corrigido em `ClaudeRouter.Rules`, que agora garante o plano como no caminho normal.
  - Rodada 5 (17:47): cancelada por mim. O lead ficou 7 min sem chamar o modelo. Causa não encontrada e não se repetiu; `espia.mjs` registra a conversa.
  - Rodada 6 (17:55): sem plano. O deepseek gastou os 32 mil tokens de saída só pensando, nas duas tentativas. Corrigido em `AcpWorker`: um turno
    que acaba só em pensamento continua na mesma sessão. O lead passou a ser `muse-ember-1.1-free` (270 mil de saída).
  - Rodada 7 (18:06): cancelada por mim para aumentar o limite de silêncio do worker (180 s matariam quem escreve uma cena longa).
  - Rodada 8 (18:07): o `muse-ember` fez o plano em 45 s, recusado porque a montagem repetia um arquivo do contrato; a segunda tentativa travou como na
    rodada 5. Corrigido: o arquivo repetido sai da subtarefa seguinte (`PlanValidator`) e um agente ACP calado é encerrado e tentado de novo
    (`AcpWorkers:<nome>:SilenceTimeoutSeconds`).
  - Rodada 9 (18:15): plano aceito em 55 s, com 10 subtarefas (contrato, kit, trilha, seis cenas em paralelo, montagem).
    As duas cenas 3D (2 e 4) falharam: o OpenCode corta toda resposta em 32 mil tokens, mesmo quando o modelo aceita 270 mil, e o pensamento gastou
    tudo. Corrigido em `OpenCodeWorker`: teto de 128 mil nos modelos gratuitos dele e continuação na mesma sessão. Era também a causa da rodada 6.
    Às 18:41 o mesmo job foi retomado com a correção, mantendo contrato, kit, trilha e as cenas 1 e 3.
    Todas as cenas e a montagem saíram e `types` passou. `geometry` reprovou com defeitos reais (frase final em preto sobre grafite, título sobre as
    janelas) e o reparo acertou as causas, mas a conferência dele rodava sem o script e sem os quadros da medição e reprovava qualquer correção: o job
    terminou às 19:02 sem render. Corrigido em `CheckPipeline.Prepare` e `RepairEngine`. Visto nos quadros: um só fundo grafite no filme todo, painéis
    com pouco contraste, assunto pequeno. Correções gerais: `remotion-geometry.mjs` só conta o achado que persiste por meio segundo, as regras de
    campo, escala e contraste valem também para quem escreve o contrato, e cada worker olha a própria cena (`remotion-look.mjs`) antes de entregar.
  - Rodada 10 (19:05): plano em 37 s, com três fundos, tamanhos em px e áreas separadas; contrato, kit e trilha prontos. Às 19:15 a cota gratuita do
    OpenCode acabou de novo. O Capataz passou as cenas para o `zen-lead`, que usa a mesma cota e fica calado; cancelada por mim às 19:22.
    A cota não é do dia em UTC: às 17:30 ela voltou 11 min depois de acabar. A hora de volta que o serviço informa não serve (muda a cada consulta,
    sempre pouco mais de uma hora à frente). Corrigido: nova tentativa a cada 15 min
    (`FreeAllowanceRetry`) e `QuotaSource: opencode` nos agentes ACP da mesma conta, na configuração da rodada e em `docs/config.md`.
    Os workers passaram a usar só o `muse-ember`: a cota é uma só para todos, e o `deepseek` gastava 32 mil tokens pensando sem responder.
    Retomada às 19:35 e às 20:08, o job espera a cota sozinho. A segunda parada corrigiu mais um defeito visto na espera: a tentativa das 20:03 foi
    para o `zen-lead`, da mesma conta; agora a subtarefa volta no worker dela (`JobScheduler.OutOfQuotaAsync`).
    A cota reabriu às 22:10 (ficou fechada quase 3 h). As seis cenas saíram na primeira tentativa, e cada worker olhou a própria cena com o
    `look.mjs` e a corrigiu antes de entregar. O reparo da geometria, os quadros e o crítico gratuito rodaram pela primeira vez num job inteiro.
    O que essa passada mostrou, corrigido às 23:15:
    - A medição acusava como defeito uma frase que entra palavra por palavra: todas dividem o mesmo seletor. O texto agora faz parte da
      identidade do achado (`remotion-geometry.mjs`).
    - O crítico ficou 25 min mudo. O Capataz só lia o agente ACP quando esperava resposta; com a imagem no pedido, os dois lados ficavam presos
      escrevendo. A leitura agora é contínua (`AcpConnection`). E o limite geral do agente substituía o do crítico: vale o menor (`AcpCompletion`).
    - Um reparo que melhorou cinco cenas foi desfeito porque a segunda crítica escreveu mais frases sobre as mesmas cenas. A comparação agora é
      por cena (`ReviewStep`).
    - O crítico reprovava texto "pequeno" (vê miniaturas) e mensagem que aparece antes ou depois do quadro. O pedido agora explica os dois, e a
      folha inclui o último quadro do filme (`VisualCritic`, `FramePlan`).
    Retomada às 23:16 com as dez subtarefas mantidas. A crítica nova apontou só as duas cenas fracas de verdade (conferência e entrega).
    Às 23:21 a cota acabou no meio do reparo e o job falhou: só as subtarefas sabiam esperar. Agora o reparo também espera
    (`RepairEngine.RepairAsync`). Retomada às 23:26; tenta de novo a cada 15 min.
    Prévia renderizada por fora às 23:28, só para avaliar: 40,2 s, nenhum trecho parado nem preto, -19,4 LUFS. Os cortes casam e a mensagem
    é clara.
    A noite inteira sem cota: das 23:21 às 10:02 de 29/12, só recusas. **O erro era a configuração da rodada, não o Capataz**: a conclusão de
    que "a cota é uma só para todos" estava errada. Testados um a um às 9:58, `iceman-free` e `flint-v1.1-free` respondiam, com o
    `muse-ember` e mais cinco fechados. O Capataz já troca de modelo quando um esgota; bastou devolver os dois à lista (e o `iceman` como
    segundo lead e segundo crítico de código). Retomada às 10:07: o reparo de tipos saiu em 83 s. Nenhum dos dois lê imagem: o crítico
    visual ainda depende do `muse-ember`.
    **Terminou às 10:37: primeiro vídeo inteiro do Capataz** (40,17 s, 1.205 quadros, -19,4 LUFS). Medição, quadros, render (86 s) e
    inspeção passaram; o crítico visual ficou sem verificar (cota). O crítico de código foi até o fim pela primeira vez: achou um defeito
    real que ninguém tinha visto (o fio de prumo 16 px fora do lugar) e dois falsos ("o `tsc` quebra", com o `tsc` já aprovado no mesmo
    commit). Corrigido: o crítico recebe a lista do que passou, e com `AutoRepairBlocking` o reparo dele repassa as checagens do tipo.
    A imagem é a da prévia, que perde da referência em três pontos: painéis quase da cor do fundo (1,1:1) e pequenos, título no mesmo canto em quatro das seis
    cenas, som baixo. As três regras foram para o contrato (`MotionDirection`), onde a decisão é tomada; valem a partir da rodada 11.
  - Rodada 11 (29/12, 10:48): modelos `muse-ember`, `iceman` e `flint`, com o Haiku 5.5 no esforço mínimo só de reserva, a pedido do usuário
    ("mais fraco ou igual aos free"): fora do pedido, sem terminal, e o ambiente do servidor transforma qualquer chamada ao Claude nele.
    Duas tentativas: na primeira (10:43) o lead `iceman` deu ao Haiku quatro das seis partes e juntou três cenas em cada parte; cancelada no
    plano. Corrigido: o Haiku saiu dos workers permitidos, e o `PlanValidator` devolve ao lead um plano com cenas agrupadas. Na segunda, sete
    cenas, uma por parte, todas no `opencode`. O `flint` parou no meio de duas ("virada" e "confere"), que passaram para o Haiku.
    Visto nas cenas, antes da montagem: (1) o kit tem um erro de tipo que impede o desenho de todas. **A checagem de cada parte nunca rodou
    em rodada nenhuma**: as regras do vídeo eram procuradas no commit inicial, que não tem o `timeline.json`. Corrigido em
    `QueuedSubtaskRunner` (procura nos ramos que a parte recebe). (2) O plano mandou imitar o ícone com caixas e cilindros. Corrigido em
    `MotionDirection`: marca dada pelo pedido sai do arquivo, e o `DESIGN.md` decide quando discorda da parte. As duas valem na rodada 12.
    Quem fez as cenas: gratuitos em problema, pedido, equipe e entrega; Haiku em virada, confere e fechamento (o `flint` estourou o tempo nas
    três e sai da lista na rodada 12). A montagem e o reparo dos tipos (154 s) foram dos gratuitos.
    A medição parou porque a cena "equipe" quebra nos 10 quadros da transição de saída (a câmera lê um ponto depois do último). O achado só
    dizia `Cannot read properties of undefined (reading 'f')`: o `iceman` gastou 25 min e 5,8 milhões de tokens sem achar a causa, e às 12:56
    a cota diária acabou em todos os gratuitos. O reparo passou para o Haiku. Corrigido: o achado agora diz a função, a cena e o quadro
    (`remotion-geometry.mjs`), e a regra das cenas avisa que a transição as mantém montadas depois do fim.
    O Haiku consertou em 32 s, mas o Capataz jogou o conserto fora e encerrou o trabalho: com a cena desenhando, a medição achou três defeitos
    reais, e três achados contra um parecia piora. Corrigido em `CheckScore`: não conseguir medir é o pior resultado. Retomada às 13:03, a
    cena "equipe" foi refeita à toa, porque o estado guardava o commit de antes do reparo dela. Corrigido em `JobState`.
    Mais dois alarmes falsos corrigidos: `overlap` media a caixa do texto com a folga da entrelinha (agora mede as letras), e o crítico
    visual reprovava o texto coberto pelo próprio corte (os quadros de saída agora vêm marcados `leaving`, em `MediaModels` e `VisualCritic`).
    O job parou de novo às 13:39 porque o login do Claude venceu; o usuário entrou de novo e ele foi retomado às 13:42.
    Vídeo parcial (commit d384b33, 13:17, sem retoque; `avaliacao/rodada11-parcial`): 42 s, -15,9 LUFS, pico -2,7 dB. Melhor que a rodada 10
    em cor, som e variedade de cortes. Fracos: o comando do terminal sai cortado embaixo (10 s), a imagem para por 1 s (10,2 s), o ícone de
    "A virada" não é o da marca que fecha o filme, o 3D é de caixas lisas e sobra vazio em volta dos cartões. Abaixo da referência.
    Regras novas para a rodada 12: 3D com cantos arredondados, `RoomEnvironment`, sombra, `NeutralToneMapping` (o âmbar saía amarelo pálido) e
    objetos de quatro ou mais partes; o painel nasce do tamanho do texto completo; a medição olha também entre os quadros
    (`FramePlan.Denser`). Segunda retomada: o crítico visual achou dois defeitos reais (cartões tapando nomes, bloco final cru), consertados
    pelo Haiku, e um falso (frase entrando palavra por palavra), também acertado em `VisualCritic`.
    **Rodada 11 completa** às 14:26 (commit 734e3ae, `avaliacao/rodada11`): 42 s, 1.260 quadros, -15,9 LUFS, pico -2,7 dB; tipos, medição,
    quadros, crítico visual (primeira aprovação de todas as rodadas) e render (102 s) passaram. A crítica do código não aconteceu: o
    principal falhou por cota e o reserva não foi chamado. Corrigido em `DiffCritic`.
    Notas (minha estimativa): Edição 4,2; 3D 3,7; Motion 2D 3,7; Composição 3,5; Mensagem 4,3; Unidade 4,6; Som 4; média 4,0. Bom: logo de
    verdade em relevo, fio de prumo no filme todo, campos de cor alternados, cortes variados. Fraco: o comando do terminal sai cortado aos
    10 s (defeito visível), os cubos da equipe são lisos e estourados, cartões pequenos com muito vazio. Não vale como satisfatório: tem o
    defeito do terminal, fica abaixo da referência (4,6) e quase todo reparo e quatro das sete cenas têm a mão do Haiku.
    Ressalva: desde a função "sessões do mesmo projeto se enxergam", o lead recebe os pedidos, arquivos e branches dos jobs anteriores do
    repositório, e a memória do repositório lembra a rodada anterior. Conferido nos eventos: as rodadas 9, 10 e 11 receberam os dois avisos
    e por isso não partiram do mesmo ponto que a referência.
  - Rodada 12, primeira tentativa (29/12, 22:10): começou sozinha quando a cota voltou. Cancelada por mim às 22:25, por causa da ressalva
    acima. O primeiro plano foi recusado porque o modelo escreveu o mesmo JSON duas vezes seguidas; corrigido em `JsonText`. A rodada
    recomeçou às 22:35 numa cópia nova do projeto inicial (`_capataz-video/capataz-r12`), sem branches nem avisos anteriores.
    **Rodada 12 completa** às 00:05 de 30/12, em 1h30 (job 7195b0b0, commit ad03733, `avaliacao/rodada12`): plano aceito de primeira, dez
    partes na primeira tentativa e cinco reparos, **tudo em modelos gratuitos** (muse-ember e iceman), conferido nos eventos: nenhuma chamada
    ao Claude. 43 s, 1.290 quadros, nenhum trecho parado ou preto, -21,5 LUFS (baixo), pico -4 dB. O crítico visual e o do código não
    aprovaram a versão final; o segundo conserto visual piorou o filme e foi desfeito.
    Notas (minha estimativa): Edição 4,3; 3D 4; Motion 2D 4; Composição 3,6; Mensagem 4,5; Unidade 4,2; Som 3,5; média 4,0. Bom: três
    estações 3D detalhadas com luz e câmera, logo de verdade em relevo, cortes variados (chicote, giro, íris, mergulho na tela), falha e
    reparo claros. Fraco: "ao mesmo tempo" ilegível sobre a mesa âmbar (defeito que bloqueia), "branch pronta" encolhe até sumir, dois fios
    de prumo na última cena e um deles cruza o rosto, som baixo. Por isso ainda não é satisfatório.
    Corrigido depois dela, de forma geral: a medição de contraste enxerga o que está atrás do texto em cena 3D, imagem ou vídeo
    (`remotion-geometry.mjs`; na rodada 12 acusa só o defeito real); um conserto desfeito dá direito a mais uma tentativa (`ReviewStep`);
    som fora do alvo é nivelado depois do render, sem tocar na imagem (`FinalRender`, `MediaProbe`); regras de texto sobre 3D, saída de texto
    e motivo desenhado uma vez só (`MotionDirection`).
  - Rodada 13 (30/12, 00:18, job 6d4eb153): mesma cópia limpa do projeto inicial (`capataz-r13`), com essas correções. **Não terminou.** A
    cota diária acabou à 1h21 (a rodada 12 tinha gasto parte dela). O Haiku de reserva fez a cena da entrega, a montagem e seis consertos,
    até o limite de chamadas. O crítico visual aprovou o commit b8df50b às 2h14; o conserto pedido pelo crítico de código quebrou os tipos,
    e o reparo ficou esperando a cota das 2h33 às 10h15, quando foi cancelada por mim.
    Vídeo parcial desse commit, sem retoque (`avaliacao/rodada13-parcial`): 45 s, 1.350 quadros, dois trechos parados (1,5 s aos 30 s e
    1,9 s aos 34 s), -12,2 LUFS, pico 0 dB (alto; não passou pelo nivelamento). Notas (minha estimativa): Edição 3,3; 3D 3; Motion 2D 3,2;
    Composição 3; Mensagem 4,2; Unidade 4; Som 3,5; média 3,5. Pior que a rodada 12: planos de até 4,5 s, painéis quase vazios, objetos
    escuros sobre fundo escuro e quatro das seis cenas no mesmo campo. O crítico visual viu os painéis vazios e os objetos simples, mas só
    como aviso.
    Corrigido, de forma geral: um commit já aceito espera a cota por no máximo 30 minutos e é entregue como não aprovado pela revisão
    (`RepairRequest.HoldsAccepted`, `RepairEngine`, `CheckStep`); a espera aparece na CLI e na web (`repair.waiting`); o contrato pede ritmo
    (nenhum plano acima de 3,5 s, menos o final), painel com dois terços ocupados, 3D escuro sobre campo claro ou âmbar e 1 s no máximo sem
    movimento (`MotionDirection`); o que o crítico chama de inacabado, vazio ou simples passa a reprovar (`VisualCritic`).
  - Rodada 14: cópia limpa `capataz-r14`, começou sozinha às 22:06 de 30/12, quando a cota voltou.
    Parou às 22:24 com contrato e kit aceitos: o disco D: encheu (cada worktree copia 760 MB de `node_modules`, e o servidor
    guardava cópias das rodadas antigas). Apaguei essas cópias (6,4 GB) e retomei o mesmo job às 22:29; o vigia agora avisa de disco cheio.
    Parou de novo às 22:58, na montagem: sem disco, a checagem de tipos do kit não rodou e ele foi aceito com erro; cinco cenas
    consertaram o mesmo `Stage3D.tsx`, cada uma de um jeito, e a junção deu conflito. Correções gerais no Capataz: conflito em arquivo que só um
    lado declarou fica com esse lado, e no que nenhum declarou fica o que já estava junto (`WorktreeManager.MergeAsync`); checagem que não roda por
    disco cheio falha com a causa em vez de aceitar (`WorktreeSetup.IsDiskFull`, `Verifier`). Retomada às 23:05, e a junção passou.
    Falhou às 0:17 nas fotos dos quadros: o plano escreveu a `timeline.json` em quadros (225, 1.350) e o Capataz a leu em segundos, pediu o
    quadro 3.375, e três consertos esticaram a composição até 36 milhões de quadros. Correções: tempos que só podem ser quadros são lidos como
    quadros (`TimelineFile`), o plano recebe a unidade por escrito (`MotionDirection`) e a junção final não refaz conflitos que a montagem já
    resolveu (`WorktreeManager.OutermostAsync`): 4 s em vez de cinco consertos em 14 min. Retomada às 0:24 a partir da montagem limpa.
    **Terminou à 1:45, com vídeo, e não passa** (`avaliacao/rodada14`): 45 s, 1.350 quadros, nenhum trecho parado ou preto, -17,3 LUFS,
    pico -0,4 dB. Notas (minha estimativa): Edição 2; 3D 3,8; Motion 2D 3,5; Composição 2,8; Mensagem 4,2; Unidade 4,5; Som 4; média 3,5.
    Defeitos bloqueantes: em todo corte a cena volta ao primeiro quadro durante a transição, e o título da abertura fica em cima da borda de
    uma janela branca. Também: um cartão tampa a mensagem de falha e o endereço encosta na borda do painel final.
    Quem trabalhou: gratuitos em tudo, menos um conserto de geometria de 3,6 min feito pelo Haiku à 0:48, depois de dois do gratuito.
    Causas: a montagem veio só com cortes secos; o conserto pedido pelo crítico de código criou as transições montando cada cena em até três
    `<Sequence>`; o mesmo conserto levou o título para cima da janela por causa de um "risco de corte" que a geometria já tinha descartado; e
    ninguém olhou o resultado: o modelo que enxerga estava sem cota e o Gemini tinha 90 s para começar a responder.
    Correções gerais: `geometry` reprova cena montada de novo (`restarted`), texto meio tampado ou em cima da borda de um painel (`covered`) e
    texto encostado em um lado do painel (`at_edge`), provadas nos vídeos das rodadas 12 e 14 e na referência; o crítico de código não opina sobre o que
    a geometria mediu (`DiffCritic`); o que ele manda consertar passa de novo pelo crítico visual (`JobFinisher`); a regra da montagem diz como
    fazer a transição (`MotionDirection`). No servidor de teste, o Gemini passou a ter 300 s para começar: em uma prova com a folha de quadros
    da rodada 14, o `gemini-4-hydrogen` respondeu em 206 s e apontou o cartão que tampa o texto.
  - Rodada 15 (31/12, 22:04 a 23:51, cópia limpa `capataz-r15`): vídeo de 42 s em 1 h 47 min, só com modelos gratuitos (nenhuma chamada do
    Haiku nem resposta do Gemini). Não passou. Notas: Edição 4; 3D 4; Motion 2D 3,5; Composição 3; Mensagem 4; Unidade 4,5; Som 4; média 3,9.
    Cada cena foi montada uma vez e as transições levam um objeto de uma cena à outra. O que barra: uma placa preta vazia tampa o ícone dos
    11,5 aos 13 s; "ao mesmo tempo" fica sob uma etiqueta e sobre uma tela escura aos 22,5 s. Também: "CAPATAZ" é montado duas vezes, o ícone
    afunda no chão e o painel do reparo não diz nada.
    Causas: a geometria via um quadro a cada 1,7 s, e cada defeito durou cerca de 1 s; o crítico visual via só o meio de cada cena, e os três
    vereditos dele melhoraram (seis, cinco e três cenas) até o limite de dois consertos; o último olhar não aconteceu (sem cota).
    Corrigido: a geometria olha o filme a cada meio segundo, dois quadros por vez (130 s, antes 83), e aceita defeito de meio segundo; regra
    nova `empty_panel`; cada defeito vira um achado só, com o tempo que dura; quadro que falha é desenhado de novo; o crítico recebe duas
    folhas, com mais dois momentos de cada cena longa; terceiro conserto quando o segundo melhorou; regras de direção sobre placa vazia, nome
    que entra duas vezes e objeto que afunda. Provado nos vídeos: acusa os defeitos da 15 e os da 14, e nenhum painel vazio na 12 nem no do Claude.
  - 1/1, 0h: outra sessão trouxe o `main` do GitHub para este checkout e reaplicou estas mudanças por cima; conferido, nada se perdeu. Suíte
    completa: 4.847 aprovados, 0 falhas, 12 ignorados; web, 723 aprovados.
  - Rodada 16: cópia limpa `capataz-r16`, pronta; começa sozinha quando o `muse-ember-1.1-free` voltar a responder (perto das 22h). O
    `iceman-free` tem respondido com o `muse-ember` sem cota: a espera testa só o `muse-ember`, que escreve as cenas e vê imagem.
  - Gemini gratuito (30/12, 11h, chave criada pelo usuário, só no servidor de teste): a chave vale e o `gemini-3.6-flash` lê imagem, mas em
    duas provas pequenas pelo Capataz (um arquivo de uma função) cada resposta levou de 2 a 3 minutos, e a primeira estourou 300 s sem
    escrever nada. Os outros modelos responderam 503 ou passaram de 75 s. Por isso fica só como reserva dos críticos, com `FreeTierOnly`.
  - Suíte completa às 23:39, com tudo acima: 4.658 aprovados, 0 falhas, 12 ignorados.
  - O servidor da rodada sai de um clone (`D:/Projetos/_capataz-video/codigo`), só com os arquivos desta tarefa: outra sessão edita este checkout.
- [ ] Onda 4: ajuste até empatar ou passar

## O que o levantamento mostrou (28/12/2026)

| Achado | Efeito |
|---|---|
| `MotionKind` só admite `cut` e `crossfade`, texto no centro, um brilho de fundo e cenas sem fundo | proíbe corte dinâmico, 3D e composição variada |
| A rubrica do crítico reprova bloco de texto fora do meio | um vídeo bom seria mandado para reparo |
| Nenhuma regra fala de three.js: contexto WebGL, `ThreeCanvas`, animação por frame | worker gratuito erra calado: quadro preto ou 3D parado |
| `remotion-geometry.mjs` abre o navegador sem opção de OpenGL | cena 3D pode falhar só na medição |
| `opencode` instalado sem o passo final, e trava com a configuração pessoal | rodar o binário direto, com `XDG_*` isolados |
| O worker `opencode` exigia `OPENROUTER_API_KEY` até para os modelos do próprio OpenCode | corrigido: sem a chave, só os modelos do OpenRouter ficam de fora |
| Sem chave do Gemini e do OpenRouter, sem `agy`, Ollama desligado | os gratuitos disponíveis são os do `opencode` |
| `big-pickle`, `deepseek-v4.1-flash-free` e `mimo-v2.6-flash-free` responderam sem chave | os dois últimos aceitam imagem |

## Regras da comparação

- Mesmo prompt, mesmo projeto inicial (`D:/Projetos/_capataz-video/base`) e mesma duração.
- No Capataz, lead, workers, reparo e críticos são gratuitos. Claude e Codex ficam desligados, e a prova é o registro de cada execução.
- Melhoria no Capataz é geral, para qualquer vídeo. Nada das cenas da referência entra nas regras ou no modelo do projeto.
- Nenhum vídeo é corrigido à mão. O que sair ruim vira mudança no Capataz e uma nova rodada.
- Toda rodada é registrada, inclusive as que falharem.

## Régua (0 a 5 por critério, vista em folha de quadros e em sequências curtas)

| Critério | O que vale 5 |
|---|---|
| Edição | cortes no ritmo, transições variadas e com motivo, nenhum trecho morto |
| 3D | profundidade, luz, material e câmera que se move; faz parte da história |
| Motion 2D | tipografia cinética, curvas com peso, entradas e saídas encadeadas |
| Composição | hierarquia clara, enquadramentos variados, nada sobreposto nem cortado |
| Mensagem | quem não conhece entende o que o Capataz faz; nenhum dado inventado |
| Unidade | cor, tipo e movimento da mesma peça do começo ao fim |
| Som | trilha e efeitos casados com os cortes |

Satisfatório: média 4 ou mais, nenhum critério abaixo de 3 e nenhum defeito bloqueante (quadro vazio, texto cortado, 3D ausente,
erro de render). O Capataz passa quando a média dele for igual ou maior que a da referência, com as mesmas condições.

## Onda 1: referência

1. `docs/prompts/video-apresentacao.md`: o prompt, com fatos do README, roteiro livre e critérios de aceite.
2. Projeto inicial com Remotion, three.js, transições, fonte e ícone da marca.
3. Uma sessão do Claude executa o prompt. Avaliar pela régua e ajustar o **prompt** até ficar satisfatório.

## Onda 2: Capataz (tarefas independentes, em paralelo)

| Tarefa | Arquivos | Pronto quando |
|---|---|---|
| A. Regras cinematográficas: transições, 3D e enquadramento livres quando o pedido ou o contrato pedem | `Kinds/MotionKind.cs`, `Kinds/MotionTemplates.cs` | o padrão simples continua igual e o contrato aceita os novos campos |
| B. OpenGL em `geometry`, `stills` e `render` quando o projeto usa three.js | `Kinds/Engines/RemotionEngine.cs`, `remotion-geometry.mjs`, `KindStageSource.cs` | cena 3D sai nos quadros e no vídeo |
| C. Crítico visual gratuito e quadros que mostrem movimento e cortes | `Jobs/VisualCritic.cs`, `Media/FramePlan.cs` | o crítico roda sem Claude e vê os dois lados de cada corte |
| D. `capataz new motion --engine remotion --three` | `Cli/NewProject.cs` | o projeto criado renderiza uma cena 3D |

Cada uma leva de 1 a 3 testes. O que a referência mostrar que não faz falta sai da onda.

## Onda 3: Capataz gratuito

1. Servidor isolado, com porta e dados próprios, sem tocar no que já está rodando.
2. Lead por ACP e workers pelo `opencode`, os dois com modelos gratuitos.
3. Mesmo prompt. Guardar plano, subtarefas, reparos, tempo e vídeo.

## Onda 4: ajuste

Para cada critério abaixo da referência: achar a causa (plano, regra, checagem ou modelo), corrigir no Capataz e rodar de novo.
No fim: `dotnet test`, `docs/kinds.md` e o relatório em `docs/M-motion/apresentacao.md`, com todas as rodadas.

## Limites conhecidos

- Os modelos gratuitos do `opencode` têm limites que o Capataz não conhece e podem sair do ar.
- A nota é dada por mim, com o vídeo em quadros. A palavra final é do dono do projeto.
- Máquina com 4 núcleos e 16 GB: um render por vez.
