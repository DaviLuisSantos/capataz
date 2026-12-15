# Análise de UI e UX da interface do Capataz

Data: 11/12/2026.

> Auditoria visual (com base no estado atual da janela desktop/WebView2) e estrutural do código-fonte de `src/Capataz.Web` e `src/Capataz.Desktop`, com diagnóstico de quebras de layout, proposta de arquitetura de redimensionamento, reorganização de UX por zona e evolução do Design System.

---

## Resumo Executivo

A interface atual do Capataz já reúne os blocos funcionais certos (projetos agrupáveis, inbox de atenção, múltiplos painéis com `split`/`spotlight`/`grid`, paleta de comandos `Ctrl+K`, *composer* com overrides por turno, *diff* lado a lado e telemetria de cotas/orçamento). Contudo, a soma de **três problemas estruturais** transmite aparência amadora e prejudica o uso diário:

1. **Quebras concretas de layout e overflow:** o botão de envio do *composer* cai para uma segunda linha desalinhada à esquerda; botões invisíveis (`opacity: 0`) na sidebar ocupam ~72px fixos em cada linha de projeto e truncam os nomes; e o 5º anel de cota (`$`) é cortado na borda direita do rodapé lateral.
2. **Ausência de redimensionamento nas áreas de trabalho:** apenas a divisão horizontal simples de `split`/`spotlight` possui divisor arrastável. Sidebar (`276px`), árvore de arquivos do `DiffView` (`268px`), painéis secundários do `spotlight`, células de `grid`, área de texto do *composer*, painel de decisões e caixa de logs têm dimensões rígidas ou tetos fixos.
3. **Falta de hierarquia visual e excesso de controles simultâneos:** dois campos de busca empilhados na sidebar, `<select>` nativos do sistema operacional dentro do *composer*, mistura de configurações persistentes do projeto (`merge: manual`) com opções efêmeras do turno, header duplicado em modo de painel único e paleta Dracula saturada com reutilização de cor de borda (`--line`) como fundo de componentes.

O plano de correção proposto se organiza em **3 ondas**:
- **Onda 1 (Quick Wins):** corrigir as quebras visuais imediatas (composer, hover da sidebar, `QuotaRings`), adicionar redimensionamento da sidebar e do `DiffView` e recolher projetos sem sessões por padrão.
- **Onda 2 (Redesign de UI/UX e Design System):** substituir `<select>` nativos por popovers customizados, unificar busca e cabeçalho, redesenhar o *empty state*, adotar um tema *Slate* refinado como padrão, empacotar fontes (`Inter` + `JetBrains Mono`) e padronizar raios e ícones.
- **Onda 3 (Workspace Avançado e Integração Desktop):** splitters 2D em `spotlight`/`grid`, *Inspector* lateral direito redimensionável para `SessionDecisions` e integração cromática da barra de título no Windows 11 (`DWMWA_CAPTION_COLOR`).

---

## Parte 1 — Auditoria Cirúrgica (Screenshot + Código-Fonte)

| # | Problema identificado | Evidência exata no código | Impacto visual e de UX | Correção recomendada |
| :--- | :--- | :--- | :--- | :--- |
| **1** | **Botão Enviar quebrando para a 2ª linha no Composer** | [Composer.tsx](../src/Capataz.Web/src/Composer.tsx#L156-L212)<br>[styles.css](../src/Capataz.Web/src/styles.css#L457-L469) | `.composer-row` reúne 7 controles + `.grow` + `.send` com `flex-wrap: wrap`. Em ~840px úteis (ou painéis menores), `.send` é empurrado para uma nova linha encostada à esquerda, desconectada do campo de texto. Além disso, `.composer` usa `background: var(--line)` (`#44475a`), igual ao preenchimento de `.pill.select`, deixando a barra chapada. | Separar a barra inferior do *composer* em duas zonas fixas (esquerda: chips com scroll/overflow controlado ou menu `Opções`; direita: `.send` travado com `flex-shrink: 0` e alinhado à base) e usar superfície dedicada com borda sutil. |
| **2** | **Botões invisíveis roubando ~72px de cada nome de projeto** | [Sidebar.tsx](../src/Capataz.Web/src/Sidebar.tsx#L185-L192)<br>[styles.css](../src/Capataz.Web/src/styles.css#L163-L164) | `.project-row .icon-btn { opacity: 0; }` apenas esconde visualmente os 3 botões (`Mover`, `Comandos`, `Nova sessão`), mas mantém os 3 elementos no fluxo Flexbox. Resultado: `AlphadigiSer...` e `CID_Standalo...` são truncados prematuramente com um vazio morto à direita. | Remover os ícones do fluxo em repouso (`position: absolute; right: 6px`) e revelá-los apenas em `:hover` / `:focus-within` sobre um gradiente de *fade* (`linear-gradient(to left, var(--bg-sidebar) 65%, transparent)`), devolvendo toda a largura ao nome do projeto. |
| **3** | **Anéis de cota (`QuotaRings`) cortados e popover preso ao `overflow: hidden`** | [Quotas.tsx](../src/Capataz.Web/src/Quotas.tsx#L197-L215)<br>[styles.css](../src/Capataz.Web/src/styles.css#L115)<br>[styles.css](../src/Capataz.Web/src/styles.css#L210-L216) | `.side` tem `276px` totais (`252px` úteis) e `overflow: hidden`. Cinco itens `.quota-btn` (anel SVG de `44px` + padding lateral) somam mais que a largura útil, cortando o 5º anel (`$`) na borda direita e deixando `.quota-pop` vulnerável a recorte lateral. | Reduzir os anéis para `34–36px` ou trocar por layout responsivo em grade/lista compacta com barras finas; mover `.quota-pop` para portal/posicionamento fixo (`position: fixed`) fora do `overflow: hidden` da `.side`. |
| **4** | **Falta generalizada de redimensionamento** | [styles.css](../src/Capataz.Web/src/styles.css#L109)<br>[styles.css](../src/Capataz.Web/src/styles.css#L270-L285)<br>[styles.css](../src/Capataz.Web/src/styles.css#L444)<br>[styles.css](../src/Capataz.Web/src/styles.css#L459)<br>[styles.css](../src/Capataz.Web/src/styles.css#L496)<br>[styles.css](../src/Capataz.Web/src/styles.css#L623) | Apenas `.panes.mode-split` e `.panes.mode-spotlight` têm 1 `.resizer` vertical. Sidebar (`276px`), `.diff-sidebar` (`268px`), painéis secundários do `spotlight`, células do `grid`, `textarea` (`resize: none; max-height: 200px`), `.log` (`max-height: 240px`) e `.decisions-panel` (`max-height: 44vh`) não podem ser ajustados pelo usuário. | Implantar sistema único de splitters com *Pointer Capture* e persistência em `localStorage` (detalhado na Parte 2). |
| **5** | **Duas barras de busca empilhadas na sidebar** | [Sidebar.tsx](../src/Capataz.Web/src/Sidebar.tsx#L343-L353) | `.palette-btn` (`Buscar / comandos… Ctrl+K`) fica imediatamente acima de `.side-filter` (`Filtrar projetos e sessões…`), ambos com ícone de lupa e aparência quase idêntica, gerando dúvida imediata sobre qual usar e consumindo espaço vertical nobre. | Manter uma entrada clara: transformar o topo em um único campo de filtro rápido com atalho explícito `Ctrl+K` para a Paleta de Comandos (ou mover a Paleta para um ícone discreto ao lado de `+ Nova sessão`). |
| **6** | **Projetos sem sessão expandidos por padrão** | [Sidebar.tsx](../src/Capataz.Web/src/Sidebar.tsx#L166)<br>[Sidebar.tsx](../src/Capataz.Web/src/Sidebar.tsx#L197) | `!collapsed.value[p.path]` inicia todo projeto como aberto quando ainda não há chave salva no `localStorage`, exibindo vários `"Sem sessões."` empilhados e alongando a árvore desnecessariamente. | Recolher por padrão projetos com `threads.length === 0` (exceto o `activeProject`), abrindo-os automaticamente quando uma sessão for criada ou quando o usuário clicar neles. |
| **7** | **Topbar poluída, apertada e com informações duplicadas** | [TabBar.tsx](../src/Capataz.Web/src/TabBar.tsx#L84-L117)<br>[styles.css](../src/Capataz.Web/src/styles.css#L233-L257) | Os 4 botões de `.layout-switch` aparecem mesmo quando há apenas 1 painel; `mês US$ 0,00 / 10,00` duplica o 5º anel (`$`) da sidebar dentro de uma barra de apenas `38px` de altura; e no modo `single` o usuário vê **três faixas de cabeçalho** empilhadas (Titlebar do Windows + TabBar `Nova · roles-122347` + `.pane-head` `Nova sessão roles-122347`). | Mostrar `.layout-switch` apenas quando `tabs.value.length > 1` (ou desabilitar/comprimir em `n <= 1`); consolidar `claude hoje`, `cota` e `mês` em um único *badge* compacto clicável; e simplificar/fundir os metadados do `.pane-head` quando há somente 1 painel. |
| **8** | **Controles `<select>` nativos e mistura de escopos no Composer** | [Composer.tsx](../src/Capataz.Web/src/Composer.tsx#L160-L204)<br>[Composer.tsx](../src/Capataz.Web/src/Composer.tsx#L243-L252) | Os `<select>` nativos (`roles-122347`, `modo: auto`, `plano: auto`, `executor: auto`) abrem menus brancos/cinzas padrão do Chromium/Windows que destoam totalmente do tema escuro. Além disso, `merge: manual` (configuração persistente do repositório) e o aviso `sem testes` dividem o mesmo nível de pílulas efêmeras do turno. | Trocar `<select>` nativo por componente `<PopoverSelect>` estilizado com tokens do tema; reduzir a barra visível a `Projeto · Modo · Plano · Executor` + botão `Opções`; mover `merge: auto/manual` para as configurações do projeto (ou menu de contexto/popover do projeto). |
| **9** | **Empty State com aparência de README estático** | [Pane.tsx](../src/Capataz.Web/src/Pane.tsx#L344-L365)<br>[styles.css](../src/Capataz.Web/src/styles.css#L300-L302) | Quatro parágrafos alinhados à esquerda no topo de um canvas gigante, com lista de comandos em texto plano (`/planejar, /executar, ...`) e o *composer* isolado no rodapé, sem qualquer ação direta clicável. | Centralizar verticalmente o bloco de boas-vindas junto ao *composer*, exibir um resumo compacto do projeto (branch/repo/testes com CTA rápido se faltar comando de teste) e chips clicáveis para comandos/ações frequentes. |
| **10** | **Design System fragmentado e integração Desktop parcial** | [styles.css](../src/Capataz.Web/src/styles.css#L1-L28)<br>[store.ts](../src/Capataz.Web/src/store.ts#L44-L47)<br>[index.html](../src/Capataz.Web/index.html)<br>[ui.tsx](../src/Capataz.Web/src/ui.tsx#L12-L53)<br>[DesktopTheme.cs](../src/Capataz.Desktop/DesktopTheme.cs#L11-L40) | O tema padrão `Dracula` tem contrastes excessivos e reaproveita `--line` como fundo de botões e *composer*; há 8 valores distintos de `border-radius` (`3, 4, 5, 6, 8, 10, 12, 18px`); `Inter` e `JetBrains Mono` não são empacotadas no projeto (caindo para `Segoe UI`/`Consolas` no Windows); ícones SVG feitos à mão têm proporções irregulares; e `DesktopTheme.ApplyTitleBar` aplica apenas `DWMWA_USE_IMMERSIVE_DARK_MODE`, deixando uma barra de título preta desconectada da `.tabbar` (`#21222c`). | Promover `Slate` refinado a tema padrão com escala semântica de superfícies; padronizar 3 raios (`6px`, `10px`, `14px`); empacotar `Inter` e `JetBrains Mono` localmente; migrar ícones para conjunto consistente (`lucide-preact` ou SVGs `stroke-width: 1.5`); e aplicar `DWMWA_CAPTION_COLOR` (`35`) no Windows 11. |

---

## Parte 2 — Arquitetura de Redimensionamento (Splitters & Layout Flexível)

O objetivo é tornar todas as divisões de workspace manipuláveis pelo usuário com comportamento previsível de IDE moderna (VS Code / Cursor / Linear), mantendo fluidez a 60fps.

### 2.1 Sidebar Redimensionável
- **Variável CSS:** substituir o valor fixo `276px` em [styles.css](../src/Capataz.Web/src/styles.css#L109) por `grid-template-columns: var(--side-w, 264px) 0 minmax(0, 1fr)` (ou com coluna dedicada de `5px` para o resizer).
- **Limites e *snap-to-collapse*:**
  - Largura útil entre `200px` e `420px`.
  - Se o usuário arrastar abaixo de `130px`, aplicar *snap* para `sidebarCollapsed.value = true` (e vice-versa ao arrastar a partir da borda esquerda quando recolhida).
  - Duplo clique no divisor restaura a largura padrão (`264px`).
- **Performance durante o drag:** aplicar uma classe temporária `.resizing` em `.app` durante `pointerdown` → `pointerup` para desabilitar `transition: grid-template-columns .15s ease` (caso contrário o CSS anima cada pixel do arraste e causa sensação de *lag*) e impedir seleção acidental de texto (`user-select: none`).
- **Persistência:** salvar `capataz.sidebarWidth` no `localStorage`, com validação numérica e fallback seguro para `264`.

### 2.2 Splitters 2D nos Modos Multi-Painel (`split`, `spotlight`, `grid`)
Hoje [App.tsx](../src/Capataz.Web/src/App.tsx#L87-L106) só implementa 1 divisor horizontal (`--split`) para `split` e `spotlight`:
- **Modo `spotlight`:** manter o splitter vertical entre o painel principal e a coluna secundária, e adicionar **divisores horizontais (`row-resize`)** entre os painéis empilhados da coluna direita usando `grid-template-rows` dinâmico (ou array de pesos persistido em `splitRatios`).
- **Modo `grid`:** permitir ajuste de proporção das colunas (`--grid-col-split`) e das linhas (`--grid-row-split`), com duplo clique para equalizar (`50% / 50%`).
- **Modo `single` (ou painel único):** nunca renderizar resizers internos; manter comportamento limpo.

### 2.3 DiffView Redimensionável (`200px` – `480px`)
Em [styles.css](../src/Capataz.Web/src/styles.css#L496), `.diff-sidebar` é travada em `width: 268px`, o que corta caminhos longos de arquivos em projetos C#/.NET (`src/Capataz.Core/Orchestration/...`).
- Inserir um `.resizer` vertical entre `.diff-sidebar` e `.diff-main` dentro de `.diff-body`, com faixa de `200px` a `480px` e persistência em `capataz.diffSidebarWidth`.
- No modal `.modal.diffmodal`, adicionar opção rápida de alternar entre janela (`96vw × 90vh`) e tela cheia (`100vw × 100vh`) para revisões extensas.

### 2.4 Composer, Logs e Inspector de Decisões
- **Composer (`textarea`):** substituir `max-height: 200px` fixo ([styles.css](../src/Capataz.Web/src/styles.css#L459)) por auto-crescimento até `min(38vh, 340px)`, complementado por uma alça discreta de arraste vertical na borda superior do *composer* para quem cola prompts/logs grandes.
- **Caixa de logs (`.log`):** trocar `max-height: 240px` rígido ([styles.css](../src/Capataz.Web/src/styles.css#L444)) por altura ajustável (alça inferior ou toggle `Compacto / Expandido`) para inspeção de stack traces sem rolagem claustrofóbica.
- **`SessionDecisions` como Inspector Drawer lateral direito:** hoje [Pane.tsx](../src/Capataz.Web/src/Pane.tsx#L284) injeta `.decisions-panel` acima do scroll do chat, empurrando toda a conversa para baixo. Transformá-lo em um **painel lateral direito acoplado ao `.pane`** (ou à área principal), com largura redimensionável (`280px` – `520px`), preserva a leitura simultânea da conversa e das rotas/custos por turno.

---

## Parte 3 — Reorganização da Interface e Fluxos de UX

### Visão Comparativa (Atual vs. Proposta)

```text
ATUAL:
┌─────────────────┬──────────────────────────────────────────────────────────────────┐
│ capataz [HARNESS│ [≡] [• Nova - roles-122347 x] [+] | [▢][◫][⊞][▦] | claude.. | mês │
│ [+ Nova sessão] │ ──────────────────────────────────────────────────────────────── │
│ [Q Buscar /..]  │ • Nova sessão roles-122347              (header duplicado!)     │
│ [Q Filtrar...]  │                                                                  │
│                 │   O que você quer que seja feito?                                │
│ Projetos   [+]  │   (4 parágrafos de texto estático tipo README)                   │
│ ▾ AlphadigiSer..│                                                                  │
│   Sem sessões.  │                                                                  │
│ ▾ CID_Standalo..│                                                                  │
│   Sem sessões.  │                                                                  │
│                 │   ┌──────────────────────────────────────────────────────────┐   │
│                 │   │ Diga o que você quer...                                  │   │
│ [Quadro]        │   │ [roles▾][modo▾][plano▾][exec▾][sem testes][merge][opções]│   │
│ [Estatísticas]  │   │ (↑)   <-- botão Enviar caiu para a 2ª linha à esquerda!  │   │
│ (*) (◎) (+) (*) │   └──────────────────────────────────────────────────────────┘   │
│  19% 36% 13% 0% │ (5º anel $ cortado à direita)                                    │
└─────────────────┴──────────────────────────────────────────────────────────────────┘

PROPOSTA:
┌──────────────────┬─────────────────────────────────────────────────────────────────┐
│ capataz          │ [≡] [• Nova · roles-122347 x] [+]        [Cotas/Mês ▾] [Decisões]│
│ [+ Nova] [⌘K]    ├ ─ ─ ─ ─ ─ ─ ─ ─ ─ ─ ─ ─ ─ ─ ─ ─ ─ ─ ─ ─ ─ ─ ─ ─ ─ ─ ─ ─ ─ ─ ─ ─ ┤
│ [Q Filtrar...]   │                                                                 │
│                  │              O que vamos construir em roles-122347?             │
│ Projetos   [📁+] │                                                                 │
│ ▸ AlphadigiServi │         [Configurar testes]  [/planejar]  [/pergunta]           │
│ ▸ CID_Standalone │                                                                 │
│ ▸ ControlId.Net  │   ┌─────────────────────────────────────────────────────────┐   │
│ ▸ pf-motion      │   │ Diga o que você quer que seja feito...                  │   │
│ ▾ roles-122347   │   │                                                         │   │
│   Sem sessões.   │   │ [📁 roles▾] [Auto▾] [Plano▾] [Exec▾] [⚙]          ( ↑ ) │   │
│                  │   └─────────────────────────────────────────────────────────┘   │
│ [Quadro] [Stats] │        Enter envia · / comandos · Ctrl+K paleta · Alt+N nova    │
├──────────────────┤                                                                 │
│ Cotas: 19%·36%.. │                                                                 │
│ ● Online · 124MB │                                                                 │
└──────────────────┴─────────────────────────────────────────────────────────────────┘
         ▲ Splitter redimensionável (200px–420px, duplo clique reseta, <130px recolhe)
```

### 3.1 Sidebar
- **Ações em overlay no hover:** remover os 3 ícones do fluxo fixo de `.project-row`. Exibir apenas a seta, ícone de pasta, nome completo e contador em repouso; no `:hover` ou `:focus-within`, sobrepor uma barra compacta de ações à direita com fundo sólido + gradiente suave à esquerda.
- **Busca unificada:** fundir `.palette-btn` e `.side-filter`. O topo da sidebar fica com uma linha de ação (`+ Nova sessão` ocupando ~75% e botão compacto `Ctrl+K` à direita) seguida de 1 único campo `Filtrar projetos e sessões…`.
- **Estado inicial colapsado para projetos vazios:** projetos sem histórico (`threads.length === 0`) iniciam recolhidos, eliminando a repetição visual de `"Sem sessões."` — exceto o projeto ativo selecionado.
- **Rodapé enxuto:** `Quadro` e `Estatísticas` lado a lado (ou em segmento compacto) para liberar altura à lista de projetos; anéis de cota com tamanho proporcional (`34px`) ou barra condensada que não corta o 5º item, abrindo o popover detalhado fora da área de `overflow: hidden`.

### 3.2 Topbar (`TabBar`) e Cabeçalho do Painel (`Pane`)
- **Fim da redundância no modo painel único:** quando `panes.value.length === 1` e há apenas 1 aba aberta, não repetir `Nova sessão roles-122347` na `.tabbar` e no `.pane-head`. O `.pane-head` pode ser comprimido em uma barra contextual de ações da sessão ativa (`Status`, `Custo`, `Decisões`, `Diff/Merge`) ou omitido enquanto a sessão ainda é um rascunho vazio.
- **Seletor de layout contextual:** ocultar (ou agrupar em um único ícone dropdown) os 4 modos (`Foco`, `Split`, `Spotlight`, `Grid`) quando só existe 1 sessão aberta (`tabs.value.length <= 1`), exibindo-os assim que o usuário abre uma 2ª aba/painel.
- **Indicadores financeiros unificados:** substituir os 3 elementos apertados à direita (`claude hoje · 0 planos`, `US$ 0,00 em cota`, `mês US$ 0,00 / 10,00`) por **um único pill resumo** (ex.: `Cotas · US$ 0,00 / $10`) que abre um popover com o detalhamento completo ao clicar ou passar o mouse.

### 3.3 Composer
- **Garantia de não-quebra do botão Enviar:** estruturar a linha de controles como `display: flex; align-items: center; justify-content: space-between; gap: 8px`, separando um contêiner esquerdo (`flex: 1; min-width: 0; display: flex; flex-wrap: wrap; gap: 6px`) de um contêiner direito travado (`flex: none; display: flex; align-items: center; gap: 6px`) onde vive o botão `.send`. Assim, mesmo em painéis estreitos (`@container pane (max-width: 520px)`), `.send` permanece sempre ancorado no canto inferior direito.
- **Popovers customizados no lugar de `<select>`:** implementar um componente leve `<MenuPill>` em Preact com teclado (`ArrowUp/Down`, `Enter`, `Escape`) e aparência nativa do tema (fundo `--bg-elevated`, sombra suave, checkmark na opção ativa e subtítulo explicativo para opções como `só planejar` vs `sem plano`).
- **Separação de escopo (Turno vs. Projeto):**
  - **Visível por padrão no turno:** `Projeto` (apenas em rascunho), `Modo`, `Plano`, `Executor` e botão `Opções` (com badge numérico se `race`, `reproTest`, `model` ou `effort` estiverem ativos).
  - **Movido para o popover de `Opções` / Config do Projeto:** `merge: auto/manual` (que é uma preferência do repositório, não da mensagem) e o aviso `sem testes` transformado em *hint* discreto clicável apenas quando o usuário seleciona modo de alteração em projeto sem comando configurado.

### 3.4 Empty State Acionável
- Centralizar o bloco `.empty` verticalmente acima do *composer* (com `margin: auto 0`) para eliminar o abismo visual entre o título no topo e a caixa de texto no rodapé.
- Substituir o parágrafo corrido de comandos por **3–4 chips interativos** (ex.: `Planejar tarefa (/planejar)`, `Fazer pergunta (/pergunta)`, `Execução direta (/sem-plano)`) que preenchem ou ativam o modo correspondente com 1 clique.
- Quando `info?.isRepo && !info.testCommand`, oferecer um botão direto `"Configurar comando de teste"` abrindo o editor do projeto sem obrigar o usuário a caçar a engrenagem oculta na sidebar.

---

## Parte 4 — Evolução de UI / Design System (Acabamento Profissional)

### 4.1 Escala Semântica de Superfícies e Tema Padrão
Hoje o tema `Dracula` mistura fundo cinza-azulado (`#282a36`) com `--line` (`#44475a`) usado ao mesmo tempo para bordas, hover e fundo inteiro do `.composer`. Recomenda-se:
1. **Promover `Slate` refinado como tema padrão** (mantendo `Dracula` e `Claro` no seletor), aproximando o Capataz do contraste equilibrado de ferramentas modernas como Linear, Zed e Cursor.
2. **Separar tokens de superfície e borda:**
   - `--bg-canvas`: área principal da conversa (ex.: `#13151a` no Slate).
   - `--bg-sidebar`: barra lateral e chrome (`#0e1014`).
   - `--bg-surface`: cards, composer e abas ativas (`#1a1d24`).
   - `--bg-elevated`: popovers, modais e menus (`#222631`).
   - `--border-subtle`: divisórias estruturais (`rgba(255, 255, 255, 0.07)`).
   - `--border-strong`: foco e estados ativos (`rgba(255, 255, 255, 0.14)`).
   - `--accent`: `#8b7cf6` (violeta menos saturado que `#bd93f9`, reduzindo fadiga visual em badges e bordas).

### 4.2 Tipografia, Raios e Iconografia
- **Fontes locais (`@font-face` / `@fontsource`):** [styles.css](../src/Capataz.Web/src/styles.css#L25-L26) referencia `Inter` e `JetBrains Mono`, mas nenhuma fonte é importada em [index.html](../src/Capataz.Web/index.html) ou no bundle do Vite. Em um sistema Windows padrão sem essas fontes instaladas, o WebView2 cai para `Segoe UI` e `Consolas`. Empacotar os arquivos WOFF2 de `Inter` (pesos 400, 500, 600) e `JetBrains Mono` (400, 500) garante consistência imediata e 100% offline.
- **Escala de `border-radius` enxuta:** consolidar os 8 valores atuais em apenas **3 tokens**:
  - `--radius-sm: 6px` (botões pequenos, chips, badges, inputs internos)
  - `--radius-md: 10px` (cards, popovers, dropdowns, blocos de código)
  - `--radius-lg: 14px` (composer, modais, painéis principais)
- **Iconografia padronizada:** substituir os SVGs desenhados manualmente em [ui.tsx](../src/Capataz.Web/src/ui.tsx#L12-L53) por `lucide-preact` (tree-shaken) ou por um conjunto unificado com `stroke-width="1.6"`, alinhamento óptico consistente e tamanho padrão `15px` na barra/sidebar.

### 4.3 Integração Desktop (WinForms + WebView2)
Em [DesktopTheme.cs](../src/Capataz.Desktop/DesktopTheme.cs#L11-L40), `ApplyTitleBar` define apenas `DWMWA_USE_IMMERSIVE_DARK_MODE` (`20`), fazendo o Windows pintar a barra de título com preto/cinza genérico acima da `.tabbar` (`#21222c`).
- No Windows 11 (build 22000+), chamar também `DwmSetWindowAttribute` com `DWMWA_CAPTION_COLOR = 35` passando o `COLORREF` (`0x00BBGGRR`) correspondente à cor de `--bg-2` / `--bg-sidebar` do tema ativo.
- Isso elimina a quebra visual entre a moldura da janela do Windows e o topo da aplicação WebView2, dando aspecto de aplicativo nativo coeso.

---

## Parte 5 — Roadmap Priorizado e Critérios de Verificação

### Onda 1 — Quick Wins (Correção de Quebras e Resize Essencial)
*Maior ganho percebido com menor risco arquitetural.*
1. Corrigir `.composer-row` separando controles à esquerda do botão `.send` fixo à direita (`flex-shrink: 0`) e ajustar o contraste de fundo do `.composer`.
2. Mudar os botões de ação de `.project-row` para posicionamento overlay no `:hover` / `:focus-within`, liberando ~72px para os nomes dos projetos.
3. Ajustar o tamanho/espaçamento de `QuotaRings` para não cortar o 5º anel (`$`) e corrigir o clipping do `.quota-pop`.
4. Tornar a **Sidebar** redimensionável (`200px–420px`, snap-to-collapse `<130px`, duplo clique reseta, persistência em `localStorage`).
5. Tornar `.diff-sidebar` no `DiffView` redimensionável (`200px–480px`).
6. Iniciar projetos com `threads.length === 0` recolhidos por padrão (exceto o ativo).

### Onda 2 — Redesign de UI/UX e Design System
1. Unificar a busca da sidebar (1 campo de filtro + atalho `Ctrl+K` visível).
2. Substituir os `<select>` nativos do Composer por popovers customizados (`<MenuPill>`) e mover `merge: auto/manual` para fora da barra de turno.
3. Simplificar a `TabBar`: ocultar `.layout-switch` com painel único, consolidar os 3 indicadores financeiros em 1 pill interativo e eliminar a duplicação do título em `.pane-head` no modo `single`.
4. Redesenhar o *Empty State* centralizado acima do composer, com chips clicáveis e CTA direto quando faltar comando de teste.
5. Aplicar a nova escala de tokens (`--bg-canvas`, `--bg-sidebar`, `--bg-surface`, `--bg-elevated`, 3 raios), promover `Slate` a padrão (ou oferecer migração suave) e empacotar `Inter` + `JetBrains Mono`.

### Onda 3 — Workspace Avançado e Integração Desktop
1. Splitters 2D nos modos `spotlight` (altura dos painéis secundários) e `grid` (colunas e linhas ajustáveis).
2. Migrar `SessionDecisions` para um Inspector Drawer lateral direito redimensionável.
3. Permitir arraste manual de altura no *composer* e na caixa de `.log`.
4. Aplicar `DWMWA_CAPTION_COLOR` em [DesktopTheme.cs](../src/Capataz.Desktop/DesktopTheme.cs) para fundir a barra de título do Windows 11 com o fundo da interface.

---

### Checklist de Verificação (pós-implementação)
- [ ] **Viewports:** validar layout sem cortes ou scroll horizontal indesejado em `960×720` (estreito/responsivo), `1280×860` (padrão do [MainForm.cs](../src/Capataz.Desktop/MainForm.cs#L111)), `1440×900` e `2560×1440` (4K/QHD).
- [ ] **Composer:** em um painel de `420px` (modo grid/split) e `900px` (modo single), o botão Enviar permanece na extremidade direita sem quebrar linha isolado.
- [ ] **Sidebar & Cotas:** nomes longos de projeto (`AlphadigiService`, `CID_Standalone`) exibem o máximo possível em repouso; todos os anéis/barras de cota ficam 100% visíveis em `200px` e `264px` e o tooltip/popover nunca é cortado.
- [ ] **Redimensionamento:** arrastar sidebar, splitters e `DiffView` ocorre sem *lag* (sem transição CSS ativa no drag), respeita limites min/max, reseta no duplo clique e persiste após `F5` / reinício do app desktop.
- [ ] **Acessibilidade e Teclado:** navegação por `Tab`, `Ctrl+K`, `Ctrl+B`, `Alt+N`, `Alt+1..6` e `Escape` continua íntegra nos novos popovers e no Inspector lateral.
- [ ] **Build:** `npm run build` (`tsc --noEmit && vite build`) em `src/Capataz.Web` e build/teste do `Capataz.Desktop` passam sem erros.
