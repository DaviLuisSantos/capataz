# M-desktop — Aceitação da UI/UX do aplicativo desktop

Data: 2026-12-10.

## O que mudou
- **Primeira impressão e robustez (`Capataz.Desktop`):** splash integrado ao tema (sem flash branco), botões de ação em erros de inicialização (tentar agora, abrir `server.log`, escolher `capataz.exe…`, abrir no navegador), banner nativo no topo quando o servidor cai após o carregamento da UI (com botão para reiniciar o servidor) e recuperação de `ProcessFailed` do WebView2.
- **Janela nativa (`Capataz.Desktop`, `Capataz.Client`, `Capataz.Web`):** persistência de posição, tamanho, estado maximizado e zoom em `%LOCALAPPDATA%\Capataz\desktop\window.json` com validação contra os monitores conectados; barra de título e fundo seguindo o tema da Web UI (`dracula`, `slate`, `light`); atalhos nativos (`Ctrl+0`/`Ctrl++`/`Ctrl+-`, `F5`, `Esc`/`Ctrl+W`, `F12` via `--devtools` ou `CAPATAZ_DESKTOP_DEVTOOLS=1`).
- **Bandeja e notificações (`Capataz.Desktop`, `Capataz.Client`):** ícone DPI-aware com badge de contagem (`1`–`9`, `9+`); menu dinâmico com itens que precisam de você, contagem rodando, "Nova tarefa…" (`--new-task`), "Pausar notificações" (1 h / até amanhã, mantendo notificações `NeedsYou`) e "Iniciar com o Windows" (`HKCU\...\Run` com `--tray`); balões agrupados quando há múltiplas notificações.
- **Fluxo e integração com o Windows (`Capataz.Desktop`, `Capataz.Web`):** navegação interna ao abrir um job (sem `location.reload()`, preservando rascunho do Composer, scroll e painéis), progresso na barra de tarefas (`ITaskbarList3`), jump list (`--new-task`, `--focus-needs`, `--quit`) e abrir pasta de projeto ao arrastar e soltar na janela.

### Não implementado nesta entrega
- Notificações toast nativas do Windows com botões de ação (mantido o balão agrupado do `NotifyIcon`).
- Barra de título customizada sem moldura (mantida a moldura nativa com tema escuro via DWM).
- Ícone `.ico` multi-tamanho embutido no arquivo `.exe`.
- Arrastar e soltar arquivos para anexar diretamente no Composer (somente pastas para abrir projeto).

## Build
Alterações na Web UI (`src/Capataz.Web`) exigem rodar `npm run build` antes de compilar ou publicar o servidor e o aplicativo desktop:

```powershell
npm --prefix src/Capataz.Web run build
dotnet build Capataz.sln
```

## Verificação automática
Testes unitários de lógica pura (estado da bandeja, regras de pausa, agrupamento de notificações, geometria de janela e opções de linha de comando) ficam em `DesktopClientTests` (`tests/Capataz.Tests`), executados via `dotnet test Capataz.sln`. A interface WinForms e a integração com o WebView2 exigem conferência manual no Windows.

## Checklist de aceitação manual

- [ ] **Sem servidor e sem `capataz.exe`:** iniciar `capataz-desktop.exe` sem servidor ativo e sem `capataz.exe` ao lado; confirmar o splash no tema (sem flash branco) e a exibição dos botões de erro (**Tentar agora**, **Abrir server.log**, **Escolher capataz.exe…**, **Abrir no navegador**).
- [ ] **Servidor cai com a UI aberta:** derrubar o processo do servidor com a janela já carregada; confirmar o banner nativo no topo com o botão **Reiniciar servidor**, clicar para reiniciar e confirmar que o banner some sozinho quando o servidor volta.
- [ ] **Tema e barra de título:** alternar entre os temas (`dracula`, `slate`, `light`) na Web UI e confirmar que a barra de título nativa (DWM dark mode) e o fundo da janela acompanham a escolha.
- [ ] **Memória de janela e múltiplos monitores:** mover a janela para outro monitor, redimensionar/maximizar e ajustar o zoom; fechar e reabrir o aplicativo e confirmar a restauração via `%LOCALAPPDATA%\Capataz\desktop\window.json` (e o retorno seguro para a tela principal se o outro monitor for desconectado).
- [ ] **DPI e bandeja clara/escura:** testar em DPI 100% e 200% e alternar a barra de tarefas do Windows entre modo claro e escuro; confirmar legibilidade do ícone da bandeja e do badge numérico quando houver jobs em `NeedsYou`.
- [ ] **Clique em notificação preserva rascunho:** escrever um rascunho no Composer, deixar a janela em segundo plano, clicar em uma notificação (ou item da bandeja) para abrir outro job e confirmar que o rascunho do Composer, o scroll e os painéis permanecem intactos (sem reload completo).
- [ ] **Menu dinâmico da bandeja:** com jobs rodando e jobs precisando de atenção, abrir o menu da bandeja e confirmar os itens com ação direta para o job, a contagem de jobs rodando, "Paleta de comandos" e "Nova tarefa…".
- [ ] **Pausar notificações:** ativar a pausa (1 h ou até amanhã) pelo menu da bandeja; confirmar que notificações de conclusão comuns são silenciadas, enquanto notificações `NeedsYou` (precisa de você) continuam sendo exibidas.
- [ ] **Iniciar com o Windows:** ativar e desativar "Iniciar com o Windows" no menu da bandeja e conferir a criação/remoção da entrada em `HKCU\Software\Microsoft\Windows\CurrentVersion\Run` apontando para `capataz-desktop.exe --tray`.
- [ ] **Atalhos nativos e flags:** testar `Ctrl+0`, `Ctrl++`, `Ctrl+-` (zoom), `F5` (recarregar), `Esc` e `Ctrl+W` (esconder na bandeja), `F12` (DevTools habilitado apenas com `--devtools` ou `CAPATAZ_DESKTOP_DEVTOOLS=1`), além de `--new-task` e `--focus-needs`.
- [ ] **Progresso na barra de tarefas:** iniciar um job e confirmar o indicador de progresso indeterminado na barra de tarefas; quando um job entrar em `NeedsYou`, confirmar o estado de atenção/pausa na barra de tarefas.
- [ ] **Jump list da barra de tarefas:** clicar com o botão direito no ícone da barra de tarefas do Windows e testar os atalhos de Nova tarefa (`--new-task`), foco em pendências (`--focus-needs`) e Sair (`--quit`).
- [ ] **Arrastar e soltar pasta:** arrastar uma pasta do Explorador de Arquivos para dentro da janela e confirmar que o projeto correspondente é aberto/selecionado na Web UI.
