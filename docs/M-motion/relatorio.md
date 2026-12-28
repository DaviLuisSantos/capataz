# Medição final do motion e dos documentos (T25)

Jobs reais em 22/12/2026, num servidor isolado, com projetos criados por `capataz new`. O pedido dos vídeos foi sempre o mesmo:
8 s, duas cenas, "Capataz" e depois "Um lead planeja, os workers executam" palavra por palavra.

**Resultado:** documento (Marp), Remotion e HyperFrames entregam. Na última rodada (17, código de `dc29465`), os 4 vídeos, 2 de cada
motor, saíram completos e bons ao olho; os 2 de HyperFrames, verificados de ponta a ponta. São poucos jobs e um só pedido: a taxa
de acerto em outros vídeos não é conhecida.

## O que esta medição não responde

- A linha de base da T0 nunca foi feita. "Defeitos caem à metade" e "tempo até 2×" não podem ser avaliados.
- Rodou só um dos três casos de vídeo; o narrado e o de dados não rodaram.
- As rodadas não se comparam entre si: o código mudou de uma para outra, e a partir da 3 os workers foram só `opencode`.
- Cada linha é uma única execução. Os defeitos visíveis foram vistos numa folha de quadros a 2 por segundo, não no vídeo inteiro.
- Tokens das subtarefas não foram registrados; os da tabela são só dos reparos (a maior parte vinda de cache).

## Jobs

| Rodada | Entrega | Fim | Tempo | Subtarefas | Reparos | Tokens de reparo | Crítico | Defeito visível no resultado |
|---|---|---|---|---|---|---|---|---|
| 1 | Marp, 4 slides | completou | 60 s | 1 | 0 | 0 | aprovou | nenhum |
| 1 | HyperFrames | cancelado por mim | 473 s | 1 | 1 | 17 mil | não chegou | sem vídeo; revelou que o relatório era lido errado |
| 2 | HyperFrames | completou | 628 s | 1 | 2 tentativas | 544 mil | aprovou | parado por 3,3 s (aviso) |
| 2 | Remotion | completou | 415 s | 1 | 2 tentativas | 78 mil | pulado (cota do Gemini) | palavras coladas |
| 2 | Marp com anexo | completou | 407 s | 1 | 2 tentativas | 72 mil | achou o logo ausente | nenhum depois do reparo |
| 3 | HyperFrames | **falhou** | 360 s | 4 | 2 tentativas | 2,58 milhões | não chegou | sem vídeo |
| 3 | Remotion | completou | 231 s | 4 | 1 | 125 mil | aprovou | nenhum |
| 3 | Marp com anexo | completou | 42 s | 1 | 0 | 0 | aprovou | e-mail, site e horário inventados |
| 4 | HyperFrames | **falhou** | 344 s | 4 | 2 tentativas | 386 mil | não chegou | sem vídeo |
| 4 | Remotion | completou | 282 s | 4 | 0 | 0 | **aprovou** | palavras coladas |
| 5 | HyperFrames | **falhou** | 1318 s | 4 | 2 tentativas | 889 mil | não chegou | sem vídeo |
| 5 | Remotion | completou | 163 s | 4 | 0 | 0 | aprovou | espaço some entre "workers" e "executam" no fim |
| 6 | HyperFrames | **falhou** | 2585 s | 4 | 2 tentativas | 849 mil | não chegou | sem vídeo |
| 7 | HyperFrames, sem `--strict` | completou | 1209 s | 4 | 3 tentativas | 454 mil | reprovou por palavras coladas | palavras separadas, mas com espaço estreito demais |
| 8 | HyperFrames, crítico olha de novo | **falhou** | 469 s | 4 | 2 tentativas | 336 mil | não chegou | sem vídeo |
| 9 | HyperFrames, reparo com as regras | completou, verificado | 301 s | 4 | 1 | 118 mil | reprovou, depois aprovou | espaço entre palavras ainda estreito; parado nos 4 s finais (aviso) |

Custo cobrado nos reparos com `claude`: US$ 0,08, 0,09, 0,06, 0,10, 0,07 e 0,07 (rodadas 3 a 8). Remotion e Marp terminam sempre
`unverified: true`, porque não têm estágio que meça o layout.

### Rodadas 10 a 17: os dois motores até o vídeo ficar bom

O mesmo pedido, até 4 jobs ao mesmo tempo. "Bom" é o vídeo visto por mim na folha de quadros: texto grande, centrado, em duas
linhas, sem palavras coladas nem trecho vazio, e fundo contínuo. O código mudou entre as rodadas.

| Rodada | HyperFrames | Remotion | Causa do que saiu ruim | O que foi feito |
|---|---|---|---|---|
| 10 | 1 completo, texto pequeno e parado | 1 interrompido por mim | plano antigo reaproveitado do cache, feito com regras velhas | as regras do tipo entram na chave do cache |
| 11 | 1 falhou | 1 completo, linha atravessando as letras | contrato com `type` no lugar de `kind`; cenas sem `data-composition-id`; motivo com borda | formato exato e exemplo nas regras; motivo virou um brilho |
| 12 | 1 completo, 1 falhou | 2 completos | banco do `opencode` travado; brilho pulava entre cenas | tenta de novo; o brilho é desenhado uma vez só, pela raiz |
| 13 | 1 bom, 1 falhou | 1 bom, 1 com 2,5 s vazios | conflito de merge em `.hyperframes/` | a pasta fica fora dos commits |
| 14 | 2 bons | 1 bom, 1 **sem texto** | código que o Remotion ignora sem erro; o `tsc` acusava, mas nada olhava de novo | estágio `types` na integração |
| 15 | 1 bom | 2 bons, 1 com a frase no terço de cima | cena sem centralização vertical, e o crítico aprovou | regra e rubrica pedem o bloco no meio |
| 16 | 1 bom, 1 com a borda do brilho visível | 2 bons | brilho com borda; quadros do HyperFrames chegavam ao crítico sem cena nem tempo | brilho some sem borda; quadro ligado pelo tempo no nome |
| 17 | 2 bons, verificados | 2 bons | | |

Na rodada 17 os jobs levaram de 287 a 491 s. Num deles o crítico, já com cena e tempo, reprovou duas vezes (cena vazia no
começo, título fora do centro), e os reparos deixaram o vídeo bom.

## Por que o HyperFrames falhou, rodadas 3 a 8

| Rodada | Causa | O que foi feito |
|---|---|---|
| 3 | as asserções apontavam para a raiz da cena, que perde o id ao ser montada | regra do contrato |
| 4 | `keepsMoving` com seletor conta o filme todo, então a cena que começa depois sempre reprova; raiz estilizada por classe | modelo e regras |
| 5 | o texto animado era ele próprio o `clip`, do tamanho da tela, e saía do quadro ao se mover; a segunda tentativa de reparo recebia o fim do JSON em vez dos achados | regra, e correção no `RepairEngine` com teste |
| 6 | **nenhum achado bloqueante**: só avisos, que o `--strict` do estágio `geometry` transformava em falha | `--strict` retirado (`77b6b81`) |
| 8 | o `AGENTS.md` do HyperFrames pede `class="clip"` em todo elemento com tempo, contra a regra do Capataz; e o reparo não recebia as regras | a regra diz que prevalece e traz exemplo; o reparo recebe as regras (`c446f1f`) |

As causas das rodadas 3 a 5 não reapareceram na rodada 6. Nela, o mesmo commit de antes do reparo passa em
`hyperframes check` sem `--strict` (saída 0). Os avisos são quase todos de edição no Studio (id ausente, falta de
`class="clip"`, trilha densa); dois são de leitura (última palavra pouco tempo na tela). Tentando resolvê-los, o reparo criou um
erro de verdade (`motion_frozen`), e a ponta da branch reprova com e sem `--strict`.

A regra nova sobre `clip` pode ter contribuído para os avisos `timed_element_missing_clip_class`: não foi conferido.

Na rodada 7 a checagem reprovou só pelo erro real (título fora do quadro). A primeira tentativa de reparo falhou e a segunda
resolveu. O crítico reprovou as palavras coladas, um reparo abriu um espaço pequeno, e o job terminou `unverified: true`, porque
o crítico não olhava de novo. Desde `405ec4d` ele olha, com no máximo dois reparos.

Na rodada 9 a geometria passou sem reparo. O crítico reprovou as palavras coladas, um reparo as separou, e ele aprovou na segunda
olhada.

## Checagem e crítico

- Só a checagem pegou: cena parada, texto fora do quadro, seletor sem elemento, id de composição errado no Remotion.
- Só o crítico pegou: o logo que faltava na capa e as palavras coladas das rodadas 7 e 9.
- Nenhum dos dois pegou: palavras coladas na rodada 4 (a rubrica passou a pedir isso depois), o espaço que some na rodada 5, os
  dados de contato inventados, a frase fora do centro na rodada 15 e a borda do brilho na 16.
- Alarme falso: fundo escuro contado como vídeo preto na rodada 3. Limiares corrigidos e conferidos no mesmo vídeo.

## Critério de pronto

| Critério | Situação |
|---|---|
| defeitos caem à metade | não avaliável, sem linha de base |
| nenhum job aprovado com estouro ou sobreposição visível | nenhum caso visto; houve aprovação com palavras coladas |
| tempo até 2× a linha de base | não avaliável, sem linha de base |

## Itens abertos

1. Remotion termina sempre `unverified: true`: o `types` pega erro de código, mas nenhum estágio mede o layout.
2. Só um pedido de vídeo foi testado, curto e só com texto. Sem o `--strict`, estouro que o HyperFrames classifica como aviso não
   reprova mais.
3. Reparo pode piorar o projeto: nada compara os achados de antes e depois.
4. Documento: nada impede o worker de inventar dados que o pedido não traz.
5. Casos narrado e de dados, e a linha de base, não rodaram.

## Prova da geometria do Remotion em projeto real (28/12/2026)

**Resultado: não funciona.** `remotion-geometry.mjs` falha nas duas cenas antes de medir qualquer quadro. O código não foi alterado.

Ambiente: Windows 10, Node v24.15.0, npm 11.12.1; `remotion`, `@remotion/renderer`, `@remotion/bundler` e `@remotion/cli` 4.0.552,
React 19.3.1. Projeto criado numa pasta temporária:

```
npx --yes create-video@latest --yes --blank prova
npm install
# script copiado para prova/.capataz/; frames.json = {"width":1280,"height":720,"samples":[0,30,59]}
node .capataz/remotion-geometry.mjs MyComp .capataz/frames.json
```

Cena `MyComp`, 1280x720, um `h1` branco de 64 px sobre fundo escuro, `top: 300`: `left: 200` na correta e `left: 1100` na que estoura.

| Cena | Esperado | Código de saída | Saída |
|---|---|---|---|
| correta | nenhum achado bloqueante | 1 | achado `setup` abaixo |
| texto fora do quadro | `overflow` ou `clipped` | 1 | o mesmo achado |

```
{"findings":[{"severity":"blocking","rule":"setup","message":"Remotion geometry check failed: Cannot destructure property 'context' of 'undefined' as it is undefined."}]}
```

- Causa: `puppeteerBrowser.newPage()` é chamado sem argumento; o `HeadlessBrowser.newPage` do Remotion exige um objeto
  (`context`, `logLevel`, `indent`, `pageIndex`, `onBrowserLog`, `onLog`). O navegador do Remotion não é o do Puppeteer.
- Passar esses argumentos não basta. Numa cópia do script alterada só na pasta temporária, as duas cenas saíram com código 1 em
  `Protocol error (Page.navigate): Invalid parameters Failed to deserialize params.url`: o `page.goto` do Remotion também tem
  outra assinatura. O resto do script (medição no DOM, troca de quadro) continua sem prova.
- Efeito: num projeto Remotion, o estágio devolveria um achado bloqueante `setup` mesmo com a cena correta.
