<p align="center">
  <img src="docs/brand/capataz-icone.svg" width="128" alt="Ícone do Capataz: um capataz de chapéu de aba larga, com um olho no serviço">
</p>

<h1 align="center">Capataz</h1>

<p align="center"><b>O capataz dos seus agentes de código.</b><br>
Você diz o que quer pronto. Ele distribui o serviço, fica de olho na equipe e confere o que volta.</p>

<p align="center"><a href="https://capataz.daviluis.dev/?lang=pt"><b>Ver em ação</b></a> | <a href="README.md">English</a></p>

O nome diz a função: o Capataz roda na sua máquina, entre você e os agentes que você já usa, e devolve uma alteração em uma
branch própria, pronta para revisar e fazer merge.

1. **Você pede** em linguagem comum. Um roteador decide se o pedido só lê o repositório ou se o altera, qual executor o roda
   e se precisa de plano.
2. **A equipe trabalha separada.** Cada executor edita em uma worktree git isolada; a sua cópia de trabalho não é tocada.
3. **O capataz confere.** Os executores só editam. Quem roda os testes é o Capataz, em uma **worktree limpa separada** e com
   tempo limite, e o que falha volta para reparo. Sem comando de teste, o job avisa que não foi verificado.
4. **Você decide.** Volta uma resposta, ou uma branch de integração com o diff, na interface web, na CLI, no app desktop para
   Windows ou na API HTTP.

Enquanto o job roda, o controle continua com você:

- **Worker mudo.** Depois de 90 segundos sem saída a tela avisa; no limite (10 minutos por padrão) o trabalho parcial é
  guardado e outro worker segue.
- **Pergunta do worker.** O worker pode perguntar algo, em qualquer tela: cartão na interface web, `capataz reply <jobId>
  "<resposta>"` ou `/reply` no chat.
- **Refazer com outro.** `capataz retry <jobId> <subtaskId> [--worker] [--model] [--effort] [--from-scratch]`, `/retry` no
  chat, ou "Refazer com…" no mapa de agentes (`POST /jobs/{id}/subtasks/{subtaskId}/retry`).
- **Achado sem correção.** Se a entrega termina com achado bloqueante da revisão que ninguém corrigiu, o cartão final avisa
  e oferece "Corrigir" antes do merge.

![Um pedido entregue na interface web: plano, subtarefas, junção das branches, testes e a branch pronta para merge](docs/ui/sessao-pt.png)

**Windows:** baixe e rode o `setup.exe` da [página de releases](https://github.com/DaviLuisSantos/capataz/releases) (Linux: ver Instalação). Depois:

```powershell
capataz doctor                                                                                # confere provedores e git
capataz run "add a --version flag"                                                            # roda o primeiro pedido
```

## Por que o Capataz

Os agentes escrevem o código. Escolher quem faz, ver quem ainda tem cota, dividir o trabalho, separar as cópias, juntar as
branches, rodar os testes e mandar consertar o que falhou sobrou para você. **Você virou o capataz dos seus agentes**, e cada
agente novo é mais um para cuidar. O Capataz assume esse serviço: você diz o que quer e decide se entra.

**Por que mais de um modelo?** São três motivos, e os três apareceram usando:

- **Pensar é caro, digitar é barato.** Planejar exige um modelo forte; escrever o que já está bem planejado, não. Em uma
  tarefa grande, o Claude planejou (US$ 1,13) e o DeepSeek escreveu as 16 partes (US$ 0,14): US$ 1,27, contra US$ 3,53 do
  Claude Code sozinho. Foi uma execução de cada lado, e o Capataz levou 14 minutos contra 10
  ([relatório](docs/M5-dsh/relatorio.md)).
- **Quem escreveu não é bom juiz.** De 15 entregas que passaram nos testes, a revisão à mão achou 10 certas, 4 incompletas e
  1 errada ([amostra](https://github.com/DaviLuisSantos/capataz/issues/21)). Por isso um segundo modelo compara a alteração
  com o pedido, e isso já vem ligado. [Pesquisadores mediram o mesmo viés](https://arxiv.org/abs/2603.04582) em modelos que
  avaliam o próprio trabalho.
- **Uma cota acaba, o serviço não.** Assinatura perto do limite sai da escolha até renovar, e o serviço vai para um executor
  que ainda tem cota.

**Onde ele se encaixa.** "Orquestrar" quer dizer uma coisa em cada ferramenta. São camadas, e você pode usar mais de uma:

| Camada | O que faz | Você diz |
|---|---|---|
| **Capataz** | Recebe o pedido, escolhe quem faz, confere e entrega | o que quer pronto |
| Painel (Orca, Alethe) | Abre vários agentes lado a lado e organiza as sessões | quem abre e o que cada um faz |
| Agente, ou harness (Claude Code, Codex, DeepSeek Harness) | Dá mãos ao modelo: lê arquivos, edita, roda comandos | a tarefa, e acompanha |
| Modelo (Claude, GPT, Gemini, DeepSeek) | Lê e escreve texto | uma pergunta por vez |

Orca e Alethe também orquestram, com um agente liderando os outros. No Capataz isso não é um modo para ligar: todo pedido
passa por ele, e quem roda os testes é o programa, não um agente.

**Quando não vale a pena.** Para uma mudança de poucas linhas, peça direto ao seu agente. Se está com pressa, saiba que nas
quatro tarefas que medimos ele custou metade e levou o dobro do tempo. E sem testes ele entrega, mas a conferência volta a
ser sua.

## Alternativas

Outros projetos com proposta parecida, como as próprias páginas os descrevem (dezembro de 2026). Escolha pelo que você quer
entregar:

| Projeto | O que faz | Onde difere do Capataz |
|---|---|---|
| [orch](https://github.com/Howard2000/multi-agent-orchestrator) | Claude planeja, Codex escreve numa worktree própria; o orch roda build e testes e devolve os erros; um humano faz o merge | O mais próximo. Um par fixo (Claude e Codex), sem escolha do worker por custo ou cota |
| [AIWorks](https://github.com/netbka/aiworks) | Supervisor para Windows: Claude Code, Codex e Cursor seguem um plano aprovado em worktrees, uma sessão separada confere cada passo, entrega pull requests | Quem confere é um agente, não um teste rodado pelo programa. Ainda em prévia |
| [ccswarm](https://github.com/nwiizo/ccswarm) | Plano, revisão por quórum de agentes, implementação, revisão, correção | Aposta na revisão por vários agentes; roda sobre o Herdr |
| [Agent Orchestrator](https://github.com/ComposioHQ/agent-orchestrator) | Planeja e supervisiona frotas de agentes da tarefa ao pull request mergeado; desktop, celular e workers na nuvem | Gira em torno do pull request e do CI, não de uma conferência local |
| [Regente](https://regente.dev) | Entra nos agentes que você já abriu e impede dois deles de editar o mesmo arquivo antes do merge | Não abre, não planeja, não testa: coordena. Todos dividem um checkout em vez de worktrees |
| Claude Agent Teams | Um Claude líder com Claudes de equipe | Só Claude |

Painéis como [Orca](https://github.com/stablyai/orca), Conductor e T3 Code abrem agentes lado a lado em worktrees; a conferência fica com você. Lista mais longa:
[awesome-multi-agent-orchestrators](https://github.com/Agent-Analytics/awesome-multi-agent-orchestrators).

O que o Capataz faz e esses em geral não: quem roda seus testes, numa worktree limpa, é o programa, não um agente; o worker é
escolhido por custo e cota restante entre muitos providers; um segundo modelo revisa por padrão; e roda no Windows como
instalador, serviço e app desktop.

## A equipe

Use os agentes que você já tem, sozinhos ou juntos:

| Executor | Roda por |
|---|---|
| Claude | Claude Code CLI (`claude`) |
| Codex | Codex CLI (`codex`) |
| DeepSeek | CLI `dsh` |
| Claude, pago por uso | API da Anthropic, com chave e limite de gasto próprios |
| Gemini | API do Gemini |
| GitHub Copilot | Copilot CLI (`copilot`) |
| OpenCode | CLI `opencode`, com modelos do OpenRouter |
| Antigravity | CLI `agy`, um executor por perfil configurado |
| O seu | Qualquer agente que fale o Agent Client Protocol (ACP), ou qualquer comando, adicionado nas configurações |

Alguns executores ficam desligados até você ativá-los ([docs/config.md](docs/config.md)). O OpenRouter também pode planejar
os jobs, e o Ollama pode cuidar de pequenas etapas de apoio, como o roteamento. Outros clientes de IA podem conduzir o
Capataz pelo servidor MCP dele (`capataz mcp`). No Claude Code, o plugin configura esse servidor e traz uma skill de
delegação ([`plugins/capataz`](plugins/capataz/README.md)): `/plugin marketplace add DaviLuisSantos/capataz`, depois
`/plugin install capataz@capataz`. No Codex: `codex plugin marketplace add DaviLuisSantos/capataz`, depois
`codex plugin add capataz@capataz`. No Gemini CLI: `gemini extensions install https://github.com/DaviLuisSantos/capataz`
(o Gemini desliga os servidores MCP em pasta que você não marcou como confiável).
No Antigravity: `agy plugin install https://github.com/DaviLuisSantos/capataz/tree/main/plugins/capataz-antigravity`.

Plano, situação e backlog: [`docs/PLANO.md`](docs/PLANO.md).

## Instalação (0.1.0-beta.4)

Os pacotes da versão beta **0.1.0-beta.4** estão na [página de releases](https://github.com/DaviLuisSantos/capataz/releases),
só para x64. Eles não precisam do .NET instalado, apenas do git e de um provedor (abaixo).

| Plataforma | Pacote | O que traz |
|---|---|---|
| Windows | `capataz-<version>-win-x64-setup.exe` | Instalador com os mesmos arquivos do zip, mais `PATH`, atalho no menu Iniciar e entrada em "Aplicativos instalados" |
| Windows | `capataz-<version>-win-x64.zip` | CLI, servidor e interface web (`capataz.exe`), app desktop (`capataz-desktop.exe`), atualizador |
| Linux | `capataz-<version>-linux-x64.tar.gz` | CLI, servidor e interface web (`capataz`), `install.sh`. Sem app desktop |
| Claude Desktop | `capataz-<version>.mcpb` | Extensão que liga o Claude Desktop ao Capataz instalado: abra o arquivo para instalar ([`plugins/mcpb`](plugins/mcpb)) |

**Windows.** Rode o `setup.exe`: ele instala em `%LOCALAPPDATA%\Programs\Capataz` (sem precisar de administrador) e
configura o `PATH`, o atalho e a entrada em "Aplicativos instalados", como a instalação em uma linha. `capataz update` e
`capataz uninstall` funcionam normalmente nele. Para instalar em silêncio:
`capataz-<version>-win-x64-setup.exe /VERYSILENT /DIR=<pasta>`.

**winget.** A partir da primeira versão final (não beta), o setup.exe também estará disponível pelo winget (ainda não
publicado):

```powershell
winget install DaviLuisSantos.Capataz
```

Ele instala do mesmo jeito que o `setup.exe` (mesma chave de registro, mesma pasta), então você pode atualizar com
`winget upgrade` ou com `capataz update`, como preferir. Remover com `winget uninstall` mantém os seus dados (jobs,
configurações, logs).

**Zip.** Sem o instalador, extraia o zip em `%LOCALAPPDATA%\Programs\Capataz` e, nessa pasta:

```powershell
.\capataz.exe doctor
.\capataz.exe serve
```

**Linux.** Extraia o pacote em uma pasta só dele e rode o instalador ali. Ele copia os arquivos para
`~/.local/opt/capataz` e cria o link `~/.local/bin/capataz` (`sh install.sh --help` lista as opções):

```sh
mkdir capataz-pkg && tar -xzf capataz-*-linux-x64.tar.gz -C capataz-pkg
sh capataz-pkg/install.sh
capataz doctor
capataz serve
```

Depois abra `http://127.0.0.1:5317`.

**É preciso um provedor** para planejar e alterar código: a CLI `claude` ou `codex` no `PATH` e com login feito, ou uma
chave de API em `GEMINI_API_KEY` ou `OPENROUTER_API_KEY`. Só o Ollama não basta, porque ele não pode planejar os jobs. O
Capataz escolhe o que esta máquina tem (veja [docs/config.md](docs/config.md)); sem nenhum, o servidor sobe mesmo assim, e
o `capataz doctor` e o log de inicialização dizem o que instalar.

### Instalação em uma linha (alternativa)

O `setup.exe` acima é o caminho principal no Windows. Este script faz o mesmo pelo PowerShell:

```powershell
# Windows (PowerShell)
irm https://raw.githubusercontent.com/DaviLuisSantos/capataz/main/scripts/install.ps1 | iex
```

```sh
# Linux
curl -fsSL https://raw.githubusercontent.com/DaviLuisSantos/capataz/main/scripts/install.sh | sh
```

O instalador pega a release mais nova do canal `beta` (defina `CAPATAZ_CHANNEL=stable` para só versões finais), confere o
SHA-256 do pacote e o instala. No Windows ele também adiciona a pasta ao `PATH` do usuário, um atalho no menu Iniciar e uma
entrada em "Aplicativos instalados". Precisa de uma release a partir da 0.1.0-beta.2, a primeira publicada com
`release.json`.

**Atualização.** `capataz update` baixa a release mais nova do seu canal, confere o SHA-256, troca os arquivos e reinicia o
servidor. A versão anterior fica em `previous\` e o banco de dados é copiado antes de qualquer migração.

```sh
capataz update --check            # só diz se há versão mais nova
capataz update                    # atualiza (espera os jobs em execução, a não ser com --force)
capataz update --channel stable   # canal desta execução: stable (versões finais) ou beta (todas, o padrão)
capataz update --version 0.1.0-beta.3   # fixa uma versão
capataz update --status           # andamento de uma atualização em segundo plano
```

Outras flags: `--now` (não espera o servidor ficar ocioso: os jobs em execução são interrompidos e podem ser retomados),
`--wait` (fica até terminar), `--force`. O canal também é a configuração `Update:Channel`, e o servidor procura versão nova
a cada 12 h, a menos que `Update:Check` seja `false` ([docs/config.md](docs/config.md)); ele só avisa (no `capataz status`
e na interface web), nunca aplica sozinho. Em um checkout do código no Windows, `scripts/Update-Capataz.ps1 -FromRelease`
apenas chama `capataz update --wait`.

**Voltar de versão.** `capataz update --rollback` recoloca a versão de `previous\` e restaura a cópia do banco feita antes
da atualização.

**Desinstalação.** `capataz uninstall` remove os arquivos, a entrada no `PATH`, o atalho, a entrada de inicialização
automática e a entrada em "Aplicativos instalados". Os seus dados (jobs, configurações, logs) são mantidos com
`--keep-data`; acrescente `--yes` para pular a pergunta. Sem `--keep-data`, o diretório de dados também é apagado.

## Rodar a partir do código

Requisitos: SDK do .NET 10, git e, no `PATH`, as CLIs que você usa: `dsh` (com a chave de API dela), `codex` e `claude`
(com login feito).

```powershell
dotnet test
dotnet run --project src/Capataz.Server -c Release -- serve
```

`dotnet test` roda os testes rápidos (cerca de um minuto). As variações de ponta a ponta são marcadas com
`[Trait("Category", "Slow")]` e ficam de fora; a release roda tudo com
`dotnet test tests/Capataz.Tests -p:AllTests=true`. Um `--filter` explícito inclui os lentos que casarem com ele.

O projeto do servidor é o mesmo binário da CLI, então rodá-lo a partir do código exige o argumento `serve`: sem argumentos,
em um terminal, ele abre a sessão interativa da CLI (veja "Conversation UI" em [docs/cli-ui-budget.md](docs/cli-ui-budget.md)).

As configurações, a organização do diretório de dados e o restante da referência estão em [docs/settings.md](docs/settings.md).

## Documentação

O restante deste documento foi para `docs/`, por assunto (em sua maior parte em inglês):

- [Camadas de configuração e detecção de provedores](docs/config.md)
- [Tabela de configurações e diretório de dados](docs/settings.md)
- [Acesso remoto, API HTTP, SSE e modelo de eventos](docs/api.md)
- [Jobs: planejamento, subtarefas, integração, verificação e reparo (M2a, M2b)](docs/jobs.md)
- [CLI, interface web, orçamento, workspaces, roteador e modo pergunta (M3)](docs/cli-ui-budget.md)
- [Catálogo de executores, rotas, consultor e resposta direta (M6)](docs/workers-routes-advisor.md)
- [Telemetria](docs/telemetry.md)
- [Detalhes da orquestração: issues citadas, guarda, app desktop, layout, corrida, isolamento, duelo](docs/orchestration.md)
- [Antigravity, pools, ordem de provedores e OpenRouter / OpenCode](docs/orchestration-additions.md)
- [Arquitetura](docs/architecture.md)
- [Glossário](docs/glossario.md) ([in English](docs/glossary.md))
- [Idiomas da interface](docs/i18n.md)
- [Marca: ícone e cores](docs/brand/README.md). No app, o ícone segue o tema ou fica nas cores da marca, como você preferir


## Linux

Conferido em 10/12/2026 no Ubuntu 26.04 (WSL2), SDK do .NET 10.0.405, Node.js 26.15.0: `dotnet test tests/Capataz.Tests`
passa (2200 passaram, 9 pulados, 0 falharam), e um job real (`capataz run ... --change --skip-plan --workers codex --test
"python3 test_calc.py"`, CLI do codex para Linux) terminou aprovado com a integração verificada (US$ 0.05, 14 s).

- Build: `dotnet publish src/Capataz.Server -c Release -r linux-x64` gera um único binário `capataz` (~106 MiB).
- O binário `capataz` não precisa da biblioteca ICU. O SDK do .NET precisa, para compilar do código: sem ela (imagens
  mínimas, Ubuntu do WSL sem `libicu`), instale `libicu` ou defina `DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=1`. Um console
  sem locale UTF-8 também quebra a CLI `dotnet`: defina `LANG=C.UTF-8`.
- A porta vem de `Capataz:Port` (`Capataz__Port=5318`); `serve --urls` é ignorado. A CLI acha o servidor por `CAPATAZ_URL`.
- A suíte de testes precisa do `node` no `PATH`: os agentes ACP falsos, o Copilot, o app-server do Codex e os testes de
  interrupção são scripts Node. As CLIs falsas são scripts `sh`, tornados executáveis pelos testes.
- Os executores são os builds Linux das CLIs deles (`npm i -g @openai/codex` etc.), cada um com o próprio login. No WSL, um
  login do Windows pode ser reaproveitado sem cópia, com um link: `ln -s /mnt/c/Users/<you>/.codex/auth.json
  ~/.codex/auth.json`.
- No WSL, rode o Capataz e os repositórios no sistema de arquivos do Linux (`~`), não em `/mnt/c`: worktrees e builds ali
  são muito mais lentos, e o git do Windows e o do Linux dividiriam o mesmo índice.
- O app desktop é só para Windows; todo o resto (CLI, servidor, interface web) é igual.
- Caminhos de repositório são comparados sem diferenciar maiúsculas em todos os sistemas (`ArmStatistics.RepoKey`), então
  no Linux dois repositórios cujos caminhos só diferem nisso compartilham as estatísticas de histórico.

## Política de assinatura de código

Assinatura de código gratuita fornecida pela [SignPath.io](https://signpath.io), certificado da
[SignPath Foundation](https://signpath.org). Os executáveis e o instalador do Windows devem ser assinados dessa forma quando
a SignPath Foundation aprovar o projeto; até lá, as releases não são assinadas e o SmartScreen do Windows pode avisar sobre
um editor desconhecido. Veja a [política de assinatura de código](docs/code-signing.md) e a
[política de privacidade](docs/privacy.md).

## Contribuição e segurança

- [Guia de contribuição](CONTRIBUTING.md)
- [Política de segurança](SECURITY.md)
- [Código de conduta](CODE_OF_CONDUCT.md)
- [Histórico de mudanças](CHANGELOG.md)
- [Issues no GitHub](https://github.com/DaviLuisSantos/capataz/issues)

## Licença

[MIT](LICENSE).

## Limitações conhecidas

- Os caminhos entregues aos executores são resolvidos para o local real (`RealPath`, por `GetFinalPathNameByHandle` no
  Windows). Isso importa quando o servidor roda dentro de um app empacotado como MSIX (por exemplo, aberto pelo app desktop
  do Claude): o Windows redireciona `%LOCALAPPDATA%` em silêncio para o `LocalCache` do pacote, e o sandbox do Codex recusa
  o caminho redirecionado (`CreateProcessWithLogonW failed: 267`). Junctions e links simbólicos são resolvidos do mesmo
  jeito. No Linux os caminhos apenas viram absolutos.
- A fila fica em memória. Tarefas `queued` criadas por `/tasks` sobrevivem a um reinício (são enfileiradas de novo a partir
  do log de eventos), mas uma tarefa que estava rodando ainda vira `task.failed` (`interrupted`). Um job interrompido,
  incluindo as subtarefas na fila, não reinicia sozinho: retome com `POST /jobs/{id}/resume`. A exceção é o job que
  esperava a cota voltar: ele é retomado quando o servidor sobe.
- "O executor só edita" é garantido pelo prompt e pelo fato de o Capataz rodar os testes ele mesmo; o sandbox
  `workspace-write` do Codex (usado em alterações) ainda pode executar comandos.
