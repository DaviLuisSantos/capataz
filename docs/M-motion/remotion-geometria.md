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
   - Localiza o ponto de entrada do projeto (`remotion.config.*` com `setEntryPoint`, `src/index.ts`, `src/index.tsx`, `src/index.js`, `src/index.jsx`, `src/remotion/index.ts`, `src/remotion/index.tsx` ou `main` em `package.json`).
   - Faz o bundle do projeto com `bundle` (de `@remotion/renderer` ou `@remotion/bundler`), consulta metadados com `selectComposition`, serve o bundle localmente via HTTP efêmero (`127.0.0.1:0`) quando `serveUrl` é um diretório em disco, abre o Chromium via `openBrowser('chrome')`, ajusta o viewport para `width x height` e percorre cada frame listado.
   - Redireciona `console.log` para `stderr` durante bundle/navegação para manter `stdout` estritamente como `{ "findings": [...] }`.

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
| `contrast` | `blocking` | Contraste WCAG 2.1 AA entre a cor efetiva do texto e o fundo sólido composto pelos ancestrais abaixo de `4.5:1` (texto normal) ou `3.0:1` (texto grande: `>= 24px` ou `>= 18.67px` com `font-weight >= 700`). |

Em caso de erro de configuração/execução (argumentos ausentes, entry point não encontrado, `@remotion/renderer` ou bundler indisponível, falha ao abrir o navegador), o script emite um achado `blocking` com `rule: "setup"` e sai com código `1`.

## Limitações conhecidas

- **Dependências do projeto:** exige `@remotion/renderer` (e `@remotion/bundler`, quando `bundle` não é reexportado pelo renderer) e o binário de Chromium acessível ao Remotion no projeto.
- **Contraste em fundos não sólidos:** a checagem de `contrast` compõe apenas `background-color` CSS dos ancestrais. Quando o texto está sobre `background-image` (gradientes ou imagens), `<canvas>`, `<video>` ou `<svg>` sem uma camada sólida opaca intermediária, o fundo real não é amostrado por pixel e a regra de contraste é omitida para evitar falsos positivos (esses casos ficam cobertos pelo crítico visual).
- **Texto fora do DOM HTML:** texto desenhado em `<canvas>`, rasterizado em `<img>`/`<video>` ou convertido em curvas `<path>` de SVG não possui nó de texto HTML e não é medido.
- **Troca de frame no bundle:** o script usa `window.remotion_setFrame` (com fallback para `window.setFrame`, `window.remotion_renderInternals.setFrame` ou recarga por query `?composition=...&frame=...`). Animações que dependam de temporizadores de relógio real em vez de `useCurrentFrame()` podem não acompanhar o frame solicitado.
- **Sobreposição de caixas:** a detecção de `overlap` usa `getBoundingClientRect()` (retângulo envolvente alinhado aos eixos); elementos rotacionados podem produzir interseções de caixa maiores do que os glifos visuais.
