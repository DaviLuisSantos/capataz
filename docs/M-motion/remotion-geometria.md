# Checagem de geometria no Remotion

O estágio `geometry` do `RemotionEngine` executa uma inspeção determinística do DOM nos frames planejados **antes** do estágio `stills`, produzindo achados em JSON compatíveis com `CheckFindings`.

## Fluxo de execução

1. **`RemotionEngine.Stages`** (`src/Capataz.Core/Kinds/Engines/RemotionEngine.cs`) emite os estágios de integração na ordem `types` -> `geometry` -> `stills`.
   - O estágio `geometry` tem `When = "integration"`, `Parse = "findings-json"` (`ReportsJson = true`), `Frames = StageFrames` e comando:
     ```sh
     node .capataz/remotion-geometry.mjs <composition> .capataz/frames.json
     ```
2. **Materialização pelo `CheckPipeline`** (`src/Capataz.Core/Jobs/CheckPipeline.cs`):
   - Quando o comando de um estágio referencia `.capataz/remotion-geometry.mjs`, o `CheckPipeline` lê o recurso embutido `Capataz.Core.Kinds.Engines.remotion-geometry.mjs` de `Capataz.Core` e serializa `StageFrames` em JSON.
   - Antes de executar o comando do estágio na worktree, o pipeline materializa `.capataz/remotion-geometry.mjs` e `.capataz/frames.json` (sem commitar no repositório) e limpa o diretório temporário de staging ao término.
   - O evento `check.started` continua registrando o comando original do estágio.
3. **Execução do script** (`src/Capataz.Core/Kinds/Engines/remotion-geometry.mjs`):
   - Aceita `<composition> <frames-json-path>`.
   - Faz o bundle com a configuração do projeto, a mesma do estágio `stills` (ver [Configuração do projeto](#configuração-do-projeto)).
   - Abre o Chromium via `openBrowser('chrome')`, consulta metadados com `selectComposition` e chama `renderStill` para cada frame listado, nesse mesmo navegador. O DOM é medido logo antes de o `renderStill` fechar a página que abriu; um frame cuja página não pôde ser medida vira achado `setup`, nunca um frame sem achados.
   - A página nunca é dirigida pelo script: modo de composição, troca de frame, `delayRender` e fontes usam um protocolo interno do Remotion que muda entre versões, e quem o fala é o `renderStill`.
   - Um quadro com achados é medido de novo meio segundo depois e, se preciso, antes. O que só aparece durante uma entrada ou saída (um selo crescendo, linhas deslizando) é animação e sai da lista. O achado diz o texto do elemento, e só conta como o mesmo se o texto for igual: numa frase que entra palavra por palavra, cada palavra é uma.
   - Testado com Remotion 4.0.0, 4.0.50, 4.0.88, 4.0.89, 4.0.200, 4.0.400 e 4.0.552.
   - Redireciona `console.log` para `stderr` durante bundle/navegação para manter `stdout` estritamente como `{ "findings": [...] }`.

## Configuração do projeto

`bundle()` da API Node não lê `remotion.config.*`; só a CLI lê. Por isso o bundle medido é feito por ela, e `overrideWebpackConfig` (Tailwind, por exemplo), `publicDir` e o ponto de entrada valem na medição como valem no `stills`.

| `@remotion/cli` do projeto | Como o bundle é feito | Ponto de entrada |
| :--- | :--- | :--- |
| 4.0.89 ou mais novo | `remotion bundle --out-dir=<temporário>`, que aplica a configuração inteira | o que a CLI resolver |
| anterior (sem o comando `bundle`) | o carregador de configuração da CLI, depois `bundle()` com `webpackOverride` e `publicDir` | `setEntryPoint`, `src/index.{ts,tsx,js,jsx}`, `src/remotion/index.{ts,tsx}` ou `main` em `package.json` |

A escolha é pela presença do comando na CLI instalada, não pelo número da versão. A pasta temporária é apagada no fim.

## Formato de entrada e saída

### Entrada (`.capataz/frames.json`)

```json
{
  "width": 1920,
  "height": 1080,
  "samples": [
    { "frame": 0, "seconds": 0, "sceneId": "intro", "reason": "first", "fromCut": null }
  ]
}
```

O script também aceita `{ "frames": [...] }` ou uma lista de números/objetos na raiz.

### Saída (`stdout`)

```json
{
  "findings": [
    {
      "severity": "blocking",
      "rule": "overflow",
      "message": "#intro-title overflows the 1920x1080 frame on the right edge.",
      "selector": "#intro-title",
      "timeSeconds": 1.5,
      "x": 1400,
      "y": 420,
      "width": 620,
      "height": 96
    }
  ]
}
```

## Regras verificadas

Todas as regras inspecionam elementos visíveis (excluindo `display: none`, `visibility: hidden/collapse` e opacidade efetiva acumulada `<= 0.05`) que possuem nós de texto diretos não vazios:

| Regra | Severidade | Critério |
| :--- | :--- | :--- |
| `overflow` | `blocking` | A caixa (`getBoundingClientRect`) ultrapassa `[0, width] x [0, height]` além de `1px` de tolerância. Respeita o opt-out `data-layout-allow-overflow` no elemento ou ancestral. |
| `clipped` | `blocking` | Texto cortado por `overflow: hidden` ou `overflow: clip` no próprio elemento (`scrollWidth > clientWidth + 2` ou `scrollHeight > clientHeight + 2`) ou em algum ancestral (tolerância de `1px`). Também respeita `data-layout-allow-overflow`. |
| `overlap` | `blocking` | Dois elementos de texto visíveis (sem relação ancestral/descendente) com interseção maior que `2px` em largura e altura e área de interseção `>= 4%` da menor caixa. |
| `text_below_floor` | `blocking` | Tamanho efetivo de fonte (`fontSize` multiplicado pela menor escala CSS acumulada via `transform`) abaixo de `28 * (height / 1080)` px (tolerância de `0.5px`). |
| `contrast` | `blocking` | Contraste WCAG 2.1 AA entre a cor efetiva do texto e o fundo sólido composto pelos ancestrais abaixo de `4.5:1` (texto normal) ou `3.0:1` (texto grande: `>= 24px` ou `>= 18.67px` com `font-weight >= 700`). Sobre `<canvas>`, imagem, vídeo ou gradiente, a cor do fundo vem de uma foto do quadro sem as letras, e o achado aparece quando 20% ou mais do texto fica abaixo do limite. |

Em caso de erro de configuração/execução (argumentos ausentes, entry point não encontrado, `@remotion/renderer` ou `@remotion/cli` indisponível, configuração do projeto que falha, erro no bundle, falha ao abrir o navegador), o script emite um achado `blocking` com `rule: "setup"` e sai com código `1`.

## Limitações conhecidas

- **Dependências do projeto:** exige `@remotion/renderer` e `@remotion/cli` (que o estágio `stills` já usa) e o binário de Chromium acessível ao Remotion no projeto.
- **Contraste em fundos não sólidos:** a foto do quadro só é tirada quando a página tem `<canvas>`, `<img>` ou `<video>`. Sem nenhum deles, um texto sobre gradiente ou `<svg>` não é medido e fica para o crítico visual. A foto usa uma parte interna do navegador do Remotion; se ela mudar numa versão nova, vale só o que o DOM diz.
- **Texto fora do DOM HTML:** texto desenhado em `<canvas>`, rasterizado em `<img>`/`<video>` ou convertido em curvas `<path>` de SVG não possui nó de texto HTML e não é medido.
- **Animações de relógio real:** animações que dependam de temporizadores em vez de `useCurrentFrame()` podem não acompanhar o frame solicitado.
- **Opções de renderização:** são aplicadas a configuração do bundle e o OpenGL: o de `setChromiumOpenGlRenderer` ou, num projeto com `three` que não escolhe, `angle` (`swangle` no Linux). O resto que o `remotion.config.*` define para o navegador (o limite do `delayRender`, `setBrowserExecutable`) e as variáveis do `.env` não chegam ao `renderStill` da medição. Uma cena que dependa disso para renderizar vira achado `setup`; uma que só mude de texto com o `.env` é medida sem ele.
- **Tempo:** cada frame abre uma página (cerca de 0,7 s por frame numa cena simples em 1280x720).
- **Sobreposição de caixas:** a detecção de `overlap` usa, por linha, a altura que as letras do texto ocupam (sem a folga da entrelinha), num retângulo alinhado aos eixos; elementos rotacionados ainda podem produzir interseções maiores do que os glifos visuais.

Quando uma cena quebra ao ser desenhada, o achado `setup` diz em que funções e em que quadro do filme (`in cameraAt < EquipeScene, drawing frame 643 of the film`).
