# Plano: Ícones de uso configuráveis
Execução: carregue a skill plano-paralelo e siga as Fases 2 e 3.
Slug: icones-de-uso | Criado: 2026-12-16 | Limite de turnos: 35
Verificação final: `npm --prefix src/Capataz.Web run typecheck && npm --prefix src/Capataz.Web test && npm --prefix src/Capataz.Web run build && dotnet test Capataz.sln`
Sujos antes: PLAN.md, docs/superpowers/specs/2026-12-16-icones-de-uso-design.md

Desenho: `docs/superpowers/specs/2026-12-16-icones-de-uso-design.md`.

Depois da verificação final, quem conduz recompila o sistema instalado: conferir que não há job rodando e rodar `.\scripts\Update-Capataz.ps1` no terminal do usuário (`run_in_terminal`), nunca no shell do app, que enxerga uma cópia privada do AppData. Havendo job rodando, não usar `-Force`: relatar.

## Contratos

Bases: `C` = `src/Capataz.Core`, `V` = `src/Capataz.Server`, `W` = `src/Capataz.Web/src`, `T` = `tests/Capataz.Tests`.

### Regras para todo executor
- Interface e mensagens em português do Brasil; comentários e XML docs em inglês. Nenhuma dependência nova.
- Testes web só de lógica pura (`*.test.ts`, ambiente node): nenhum importa `.tsx` nem `.css`.
- Chave de API nunca aparece em resposta, log ou erro. Erros também não levam a URL nem o corpo da resposta.
- `GET /usage` nunca espera por leitura de rede ou processo.
- Não alterar `IUsageSource`, `ClaudeUsageWindow`, `RouteSignalsProvider` nem `BudgetGuard`: o roteamento não muda.

### `C/Budget/UsageEntries.cs` (T1)
```csharp
namespace Capataz.Core.Budget;

/// Label already in pt-BR ("5 horas", "Semana", "Hoje"). Ring: may be drawn as an arc. Detail: text such as "12 de 50 pedidos".
public sealed record UsageWindow(string Label, double UsedPercent, DateTimeOffset? ResetsAt = null, string? Detail = null, bool Ring = true);
/// Currency: ISO code ("USD", "CNY") or "" for a plain number.
public sealed record UsageAmount(string Label, decimal Amount, string Currency, int? Calls = null);
/// Kind: "subscription" | "free" | "api" | "money" | "custom".
/// Mark: "claude" | "codex" | "gemini" | "thirdparty" | "openrouter" | "deepseek" | "money" | "letter".
/// Color: "#rrggbb", only for custom meters. Checking: no reading yet. Workers: names whose pause belongs to this entry.
/// StatsOnly: listed in the statistics screen, never as an icon.
public sealed record UsageEntry(
    string Id, string Name, string Short, string Mark, string? Color, string Kind,
    bool Active, bool Checking, bool Blocked,
    IReadOnlyList<UsageWindow> Windows, UsageAmount? Balance, IReadOnlyList<UsageAmount> Breakdown,
    IReadOnlyList<string> Workers, DateTimeOffset? FetchedAt, string? Error, string? Note, bool StatsOnly = false);

/// One read at a time, cached for cacheFor. Peek returns the last value at once (null before the first) and refreshes
/// an expired one in the background; an exception in read keeps the last value and is never unobserved.
public sealed class LazyReading<T>(TimeProvider time, TimeSpan cacheFor, Func<CancellationToken, Task<T>> read) where T : class
{
    public T? Peek();
    public Task<T?> GetAsync(CancellationToken ct);
}
```
Ids (só `[a-z0-9-]`): `claude`, `codex`, `agy-<slug do escopo>` (`agy` sem janelas e com erro), `gemini`, `openrouter`, `deepseek`, `meter-<nome>`, `money`, `money-<provedor>` (`StatsOnly`). A lista sai nessa ordem. `Windows` sai com a janela mais longa primeiro: as duas primeiras com `Ring` viram o arco externo e o interno.

### `C/CapatazOptions.cs` (T1)
`public UsageOptions Usage { get; set; } = new();`
```csharp
public sealed class UsageOptions
{
    public Dictionary<string, UsageMeterOptions> Meters { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}
public sealed class UsageMeterOptions
{
    public bool Enabled { get; set; } = true;
    public string? Name { get; set; }            // null = the key
    public string? Short { get; set; }           // null = first 8 chars of the name
    public string? Color { get; set; }           // "#rrggbb"; anything else = "#8a8f98"
    public string Source { get; set; } = "http"; // "http" | "command"
    public string? Url { get; set; }
    public string? ApiKeyVariable { get; set; }
    public string KeyHeader { get; set; } = "Authorization";
    public string KeyPrefix { get; set; } = "Bearer ";
    public string? UsedPercentPath { get; set; } // 0 to 100
    public string? UsedPath { get; set; }
    public string? LimitPath { get; set; }
    public decimal? Limit { get; set; }          // used when LimitPath gives nothing
    public string? RemainingPath { get; set; }
    public string? ResetsAtPath { get; set; }    // ISO 8601, or Unix seconds/milliseconds
    public string? WindowLabel { get; set; }     // null = "Uso"
    public string Currency { get; set; } = "";
    public string? Executable { get; set; }
    public List<string> Arguments { get; set; } = [];
    public int RefreshSeconds { get; set; } = 300; // below 60 counts as 60
    public int TimeoutSeconds { get; set; } = 30;  // clamped to 1..120
}
```

### `C/Budget/UsageMeters.cs` (T2)
```csharp
public sealed class UsageMeters(
    UsageOptions options, string workingDirectory, TimeProvider time,
    HttpMessageHandler? handler = null, Func<string, string?>? environment = null)
{
    public IReadOnlyList<UsageEntry> Peek();   // enabled meters only; never waits
    public Task<UsageEntry> ReadAsync(string name, UsageMeterOptions meter, CancellationToken ct); // reads now, no cache
    public static (IReadOnlyList<UsageWindow> Windows, UsageAmount? Balance, string? Error) ParseHttp(string body, UsageMeterOptions meter);
    public static (IReadOnlyList<UsageWindow> Windows, UsageAmount? Balance, string? Error) ParseCommand(string output);
}
```
Saída do comando, um objeto JSON: `{"windows":[{"label":"Semana","usedPercent":42,"resetsAt":"2026-12-20T00:00:00Z"}],"balance":{"amount":3.5,"currency":"USD"},"error":null}`. Tudo é opcional; sem `windows`, `balance` nem `error`, é erro.

### `C/Budget/DeepSeekBalance.cs` (T3)
Novo: `public Task<IReadOnlyList<UsageAmount>?> AmountsAsync(CancellationToken ct)` (nulo quando não há leitura) e `public static IReadOnlyList<UsageAmount> ParseAmounts(string body)`.

### `C/Budget/UsageCatalog.cs` e rotas (T6)
`public Task<IReadOnlyList<UsageEntry>> UsageCatalog.GetAsync(CancellationToken ct)`.
- `GET /usage` → `UsageEntry[]`.
- `POST /usage/meters/test`, corpo `{ "name": string, "meter": UsageMeterOptions }` → `200 UsageEntry` (falha de leitura vem em `error`); `400` sem corpo ou sem `meter`; `403` fora de loopback ou vindo de outro site.

### `W/types.ts` (T1)
`UsageWindow`, `UsageAmount`, `UsageEntry` espelham os records em camelCase; todo campo anulável é opcional e aceita `null`. `kind` e `mark` são uniões literais.

### `W/usageIcons.ts` (T4, puro, sem importar `store.ts`)
```ts
export type IconMode = 'auto' | 'always' | 'never';
export interface IconPrefs { order: string[]; modes: Record<string, IconMode> }
export const iconPrefs: Signal<IconPrefs>;                       // localStorage 'capataz.usageIcons'
export function parseIconPrefs(raw: string | null): IconPrefs;   // entrada inválida = { order: [], modes: {} }
export function setIconMode(id: string, mode: IconMode): void;   // 'auto' remove a chave
export function moveIcon(id: string, delta: -1 | 1, ids: string[]): void; // ids = ordem em tela; grava a ordem inteira
export function resetIcons(): void;
export function orderEntries(entries: UsageEntry[], prefs: IconPrefs): UsageEntry[];
export function hasReading(e: UsageEntry): boolean;              // janela ou saldo
export function isSpent(e: UsageEntry): boolean;                 // blocked, ou janela com ring em 100%
export function pausedWorkers(workers: WorkerInfo[], now: number): WorkerInfo[];
export interface IconState { entry: UsageEntry; mode: IconMode; pausedWorkers: WorkerInfo[]; stopped: boolean; visible: boolean; forced: boolean }
export function iconStates(entries: UsageEntry[], prefs: IconPrefs, workers: WorkerInfo[], now: number): IconState[];
export function looseWorkers(entries: UsageEntry[], workers: WorkerInfo[], now: number): WorkerInfo[]; // pausados sem entrada
```
Regras de `iconStates`: sem `statsOnly`; já ordenado. `stopped` = `isSpent` ou todos os `entry.workers` pausados (lista vazia não conta). `always` → visível; `never` → oculto; `auto` → `active && hasReading`. Entrada oculta, `active` e `stopped` fica visível com `forced: true`.

### `W/store.ts` (T7)
`export const usage: Signal<UsageEntry[] | null>` substitui `claudeUsage`, `codexUsage` e `antigravityUsage`.

### `W/settings/` (T5, T8)
- `StructuredEditorId` ganha `'usage-meters'`; padrão `/^Usage\./i` → categoria `orcamento`, grupo `Medidores próprios`.
- `UsageMetersEditor.tsx`: `export function UsageMetersEditor({ ctx }: { ctx: EditorContext }): JSX.Element`.
- `UsageIconsCard.tsx`: `export function UsageIconsCard(): JSX.Element`.

## Ondas
- [x] Onda 0: T1 ✓ | verificação: `dotnet build Capataz.sln && npm --prefix src/Capataz.Web run typecheck` | correções: 0
- [x] Onda 1: T2 ✓, T3 ✓, T4 ✓, T5 ✓ | verificação: `dotnet test tests/Capataz.Tests --filter "FullyQualifiedName~UsageMeter|FullyQualifiedName~WorkerBalance|FullyQualifiedName~Config" && npm --prefix src/Capataz.Web run typecheck && npm --prefix src/Capataz.Web test` | correções: 1
- [x] Onda 2: T6 ✓, T7 ✓ | verificação: `dotnet test Capataz.sln && npm --prefix src/Capataz.Web run typecheck && npm --prefix src/Capataz.Web test` | correções: 0
- [x] Onda 3: T8 ✓, T9 ✓ | verificação: `npm --prefix src/Capataz.Web run typecheck && npm --prefix src/Capataz.Web test && npm --prefix src/Capataz.Web run build` | correções: 0
- [x] Onda 4: T10 ✓ | verificação: conferência no app (parte 2 do Prumo) e navegação por teclado em 2026-12-16 | correções: 0

## T1
- O que: criar os contratos em código: records e `LazyReading<T>` (implementado), `UsageOptions`/`UsageMeterOptions` com XML doc, tipos TS. Testes de `LazyReading`: primeira chamada de `Peek` devolve nulo e inicia uma só leitura; valor expirado é devolvido e renovado em segundo plano; exceção mantém o último valor; `GetAsync` simultâneos fazem uma leitura.
- Arquivos: `src/Capataz.Core/Budget/UsageEntries.cs`, `src/Capataz.Core/CapatazOptions.cs`, `src/Capataz.Web/src/types.ts`, `tests/Capataz.Tests/LazyReadingTests.cs`
- Depende de: nada
- Pronto quando: solução e web compilam; nada existente foi alterado em `types.ts` além da adição.
- modelo: sonnet | esforço: medium

## T2
- O que: medidores próprios.
  - Caminho de campo: segmentos por ponto, número = índice de lista (`balance_infos.0.total_balance`). Valor aceito: número ou texto numérico invariante.
  - Ordem de cálculo em `ParseHttp`: `UsedPercentPath`; senão usado e limite; senão restante e limite; senão usado e restante (limite = soma): uma janela limitada a 0..100. Sem limite válido (ausente ou ≤ 0): restante vira `Balance` "Saldo"; senão usado vira `Balance` "Gasto". Nenhum campo lido: erro "Nenhum dos campos configurados foi encontrado na resposta.".
  - HTTP: GET, sem seguir redirecionamento, corpo de no máximo 1 MB, `TimeoutSeconds`. Só `https`, ou `http` em loopback. `ApiKeyVariable` preenchida e variável ausente: erro com o nome da variável, sem fazer a chamada. Status diferente de 2xx: "O servidor respondeu HTTP <n>.".
  - Comando: `ExecutableResolver.Resolve` + `ProcessRunner.RunAsync`, como em `AntigravityUsage.cs`; limitar stdout a 1 MB. Código de saída diferente de zero ou tempo esgotado é erro, sem repetir o stderr.
  - `Peek`: um `LazyReading` por medidor; antes da primeira leitura, `Checking: true`. Falha mantém as janelas e o saldo anteriores, com `Error` e o `FetchedAt` antigo. Entrada: `Kind: "custom"`, `Mark: "letter"`, `Active: true`, `Workers: []`, `Id: "meter-" + slug`.
  - Testes: cada ordem de cálculo; limite zero; índice de lista; texto numérico; data ISO, segundos e milissegundos; JSON inválido; campo ausente; `http` externo recusado; redirecionamento não seguido; chave enviada com cabeçalho e prefixo configurados e ausente de todo erro; variável ausente não chama o handler; falha após sucesso; comando com saída válida, inválida e com código diferente de zero.
- Arquivos: `src/Capataz.Core/Budget/UsageMeters.cs`, `tests/Capataz.Tests/UsageMeterTests.cs`
- Depende de: T1
- Pronto quando: os testes existem e nenhum deles usa rede externa.
- modelo: sonnet | esforço: high

## T3
- O que: `AmountsAsync` e `ParseAmounts` em `DeepSeekBalance`, partilhando a leitura e o cache de `CheckAsync` (uma chamada HTTP serve às duas). Um `UsageAmount("Saldo", total, currency)` por moeda. Nulo com `CheckBalance` desligado, sem chave ou em falha. `CheckAsync` e `Parse` não mudam de comportamento. Testes: duas moedas; corpo inválido; `CheckAsync` seguido de `AmountsAsync` faz uma chamada; sem chave.
- Arquivos: `src/Capataz.Core/Budget/DeepSeekBalance.cs`, `tests/Capataz.Tests/WorkerBalanceTests.cs`
- Depende de: T1
- Pronto quando: os testes atuais do arquivo seguem sem alteração e os novos existem.
- modelo: sonnet | esforço: medium

## T4
- O que: `usageIcons.ts` conforme o contrato; `localStorage` com try/catch, como em `shell.ts`. Testes: preferência inválida ou com modo desconhecido; entrada nova vai para o fim, na ordem do servidor; id que não existe mais é ignorado; cada modo com e sem leitura; provedor desligado em 100% não reaparece; oculto e parado reaparece com `forced`; um de dois executores pausados não é `stopped`; `statsOnly` fora; mover no começo e no fim não muda nada; executor pausado sem entrada cai em `looseWorkers`.
- Arquivos: `src/Capataz.Web/src/usageIcons.ts`, `src/Capataz.Web/src/usageIcons.test.ts`
- Depende de: T1
- Pronto quando: todas as regras do contrato têm teste.
- modelo: sonnet | esforço: medium

## T5
- O que: editor dos medidores.
  - Cartão `usage-meters` em `STRUCTURED_CARDS` (categoria `orcamento`, título "Medidores próprios", frase "Mostram o uso de outros provedores. Não executam tarefas nem mudam a escolha de modelos.") e o caso em `renderEditor`.
  - `UsageMetersEditor` segue o padrão de `McpServersEditor` (rascunho inteiro em `Usage.Meters.<nome>`, remoção com as mesmas três saídas). Exportar `readEffective` e `collectGroupKeys` de `SettingsControls.tsx` para reutilizar.
  - Campos: ligado, nome, sigla (até 8), cor (`input type="color"`), origem "API" ou "Comando". API: endereço, variável da chave (só o nome, com o texto "A chave fica na variável de ambiente"), campos da resposta com exemplo (`data.usage`), limite fixo, moeda. Cabeçalho, prefixo, intervalo e tempo limite em "Mais opções". Comando: executável, argumentos e o formato JSON esperado com exemplo.
  - Botão "Testar": `POST /usage/meters/test` com os valores em tela, salvos ou não; mostra janelas, saldo ou erro em `role="status"`; desabilitado enquanto lê; resposta de um teste antigo não substitui a do mais novo. `403`: "O teste só funciona nesta máquina.".
  - `newUsageMeter()` em `newEntries.ts`, com teste. Nome novo: `[a-z0-9-]`, sem repetir e nunca vazio após a limpeza.
- Arquivos: `src/Capataz.Web/src/settings/UsageMetersEditor.tsx`, `src/Capataz.Web/src/settings/UsageMetersEditor.css`, `src/Capataz.Web/src/settings/SettingsScreen.tsx`, `src/Capataz.Web/src/settings/types.ts`, `src/Capataz.Web/src/settings/meta/index.ts`, `src/Capataz.Web/src/settings/newEntries.ts`, `src/Capataz.Web/src/settings/newEntries.test.ts`, `src/Capataz.Web/src/SettingsControls.tsx`
- Depende de: T1
- Pronto quando: dá para criar, editar e remover um medidor só com teclado, `coverage.test.ts` segue válido sem alteração e nenhum campo pede a chave.
- modelo: sonnet | esforço: high | skills: frontend-design:frontend-design

## T6
- O que: `UsageCatalog`, rotas e registro.
  - Assinaturas: `Peek()` dos três leitores. Claude: "5 horas" e "Semana"; janela com escopo vira "Semana (<escopo>)" com `Ring: false`. Codex: `ResetsText` é o rótulo (senão "Principal"/"Secundária"), secundária primeiro. Antigravity: uma entrada por escopo; nomes, siglas e marcas como hoje em `W/Quotas.tsx` (`Antigravity · <escopo>`, `agy Gem`/`agy 3P`). Sem `ResetsAt`, o texto de renovação de Claude vai em `Detail`.
  - `gemini` e `openrouter`: `GetAllSnapshots()`; janela "Hoje" do provedor quando há limite diário, senão uma por modelo com limite, "Hoje (<modelo>)", mais usada primeiro; `DailyExhausted` = 100%; `Detail` "<x> de <y> pedidos". OpenRouter soma a janela "Limite da chave" quando `GetKeyUsageAsync` traz limite (`LazyReading` de 5 min).
  - `deepseek`: `AmountsAsync` por `LazyReading` de 2 min; `Balance` = maior valor, os demais em `Breakdown`.
  - `money`: de `IBudgetGuard.GetStatusAsync(null, ct)`; com limite, janela "Orçamento do mês" e `Detail` "US$ x de US$ y"; sem limite, `Balance` "Gasto no mês"; `Blocked` = `MoneyBlocked`; `Breakdown` por provedor. `money-<provedor>` com `StatsOnly`, mesmas regras, unindo `dsh` a `deepseek` e `google` a `gemini`. Sem executor pago nem gasto, não existe. Mostrar textos iguais aos de `moneyQuotas()` em `W/Quotas.tsx`. Formatar números em pt-BR sem depender da cultura: o servidor usa globalização invariante.
  - `Active`: assinatura = algum executor ligado com aquele `QuotaSource` (e escopo, no Antigravity, pela mesma comparação de `RouteSignalsProvider`), ou provedor citado em `Lead.Provider`, `Lead.Fallback`, `Lead.EscalationProvider` ou `Critic.Provider`; `gemini` = `Enabled`, `FreeTierOnly` e chave; `openrouter` = `Enabled` e chave; `deepseek` = executor `dsh` ligado e chave; `money` = sempre que existir.
  - `Workers`: ligados, por `QuotaSource`/escopo; cobrança `Money` em `money` e em `money-<provedor>`; `dsh` também em `deepseek`.
  - Fonte que falha não derruba a lista: a entrada sai com `Error`.
  - DI: um `DeepSeekBalance` registrado pelo tipo concreto e reutilizado em `IWorkerBalance`; `UsageMeters` com a pasta de dados. `IsLocal` e `IsCrossSite` de `ConfigEndpoints` viram `internal`.
  - Testes: ordem e ids; Codex desligado é inativo; `Lead.Provider = codex` o torna ativo; janelas de Claude e Antigravity; Gemini com e sem limite; saldo; dinheiro com e sem limite e bloqueado; fonte que lança exceção; `GET /usage` responde com leitor travado; teste de medidor em loopback, fora dele, de outro site e sem corpo; a resposta nunca contém a chave.
- Arquivos: `src/Capataz.Core/Budget/UsageCatalog.cs`, `src/Capataz.Server/UsageEndpoints.cs`, `src/Capataz.Server/Program.cs`, `src/Capataz.Server/ServiceCollectionExtensions.cs`, `src/Capataz.Server/ConfigEndpoints.cs`, `tests/Capataz.Tests/UsageCatalogTests.cs`, `tests/Capataz.Tests/UsageEndpointsTests.cs`
- Depende de: T2, T3
- Pronto quando: as rotas antigas de uso respondem como antes e todos os casos acima têm teste.
- modelo: sonnet | esforço: high

## T7
- O que: a interface desenha a lista do servidor.
  - `store.ts`: signal `usage`, `GET /usage` em `refreshHeader`, sem esperar; falha mantém o último valor. Enquanto alguma entrada ativa estiver `checking`, repetir após 3 s, no máximo 5 vezes e uma só repetição por vez. Remover os três signals antigos.
  - `Quotas.tsx`: apagar a montagem por provedor (`quota`, `moneyQuota`, `moneyQuotas`, `cardOf`, `quotas`) e usar `iconStates`/`looseWorkers`. Anéis = visíveis; Estatísticas = todas as entradas, inclusive `statsOnly`, exceto inativas sem leitura. Manter posição do balão, teclado, foco, modo compacto, resumo para leitor de tela e o cartão "Executores pausados". Sem janela e com saldo: o valor no lugar da porcentagem, curto no anel e completo no balão, e anel só com a trilha. `forced`: o balão diz "Oculto nas configurações; aparece porque está parado.". Nenhum ícone visível: não renderizar o grupo.
  - Marcas novas em `MarkIcon`: `openrouter`, `deepseek` e `letter` (primeira letra da sigla, na cor da entrada). Cor de entrada própria por `style`, nunca por HTML. A barra não pode transbordar com 8 ou mais ícones: quebrar linha, sem rolagem horizontal.
  - `providers.ts`: `quotaSource` passa a `usageId: string | null` (`antigravity` casa com `agy` e `agy-*`; `gemini`, `openrouter` e `dsh` ganham leitura) e `quotaUsed(entries: UsageEntry[]): number | null` continua sendo a maior porcentagem. `ProvidersPage.tsx` e `SystemPage.tsx` leem `usage`; a seção "Cota dos agentes" lista todas as entradas sem `statsOnly`.
  - `vite.config.ts`: `/usage` no proxy.
- Arquivos: `src/Capataz.Web/src/Quotas.tsx`, `src/Capataz.Web/src/css/quotas.css`, `src/Capataz.Web/src/store.ts`, `src/Capataz.Web/src/settings/ProvidersPage.tsx`, `src/Capataz.Web/src/settings/SystemPage.tsx`, `src/Capataz.Web/src/settings/providers.ts`, `src/Capataz.Web/src/settings/providers.test.ts`, `src/Capataz.Web/vite.config.ts`
- Depende de: T1, T4
- Pronto quando: nenhum nome de provedor decide o que aparece em `Quotas.tsx`, e `claudeUsage`, `codexUsage` e `antigravityUsage` não existem mais no código web.
- modelo: sonnet | esforço: high | skills: frontend-design:frontend-design

## T8
- O que: cartão "Ícones de uso" no topo de "Limites e cotas", com a frase "Vale na hora, só neste navegador. Estatísticas continua mostrando tudo.". Uma linha por entrada sem `statsOnly`, na ordem em uso: nome, situação ("Visível", "Oculto", "Oculto: provedor desligado", "Oculto: sem leitura", "Visível porque está parado"), escolha Automático/Sempre/Nunca e botões de subir e descer com rótulo acessível; o foco acompanha a linha movida. "Restaurar padrão" só quando houver escolha salva. Sem resposta do servidor: "Carregando…". A busca das Configurações encontra o cartão por "ícones", "uso", "cota" e "barra lateral". Sem alteração na barra de salvar.
- Arquivos: `src/Capataz.Web/src/settings/UsageIconsCard.tsx`, `src/Capataz.Web/src/settings/UsageIconsCard.css`, `src/Capataz.Web/src/settings/SettingsScreen.tsx`
- Depende de: T5, T7
- Pronto quando: mudar modo ou ordem altera a barra lateral sem recarregar e sem pendência de salvar.
- modelo: sonnet | esforço: medium | skills: frontend-design:frontend-design

## T9
- O que: documentação.
  - `README.md` (em inglês), parágrafo "Subscription usage": `GET /usage`, ícones configuráveis e medidores; corrigir o trecho que diz que o Antigravity não tem leitura.
  - `docs/config.md`: seção "Usage meters" com a tabela de `Usage.Meters`, um exemplo de API, um de comando e a saída JSON esperada.
  - `docs/interface-prumo-parte-2.md`: nota em T2 e T9 de que os anéis agora vêm de `GET /usage` e de `W/usageIcons.ts`, e que `UsageEntry.Id` identifica a fonte na tela.
- Arquivos: `README.md`, `docs/config.md`, `docs/interface-prumo-parte-2.md`
- Depende de: T6
- Pronto quando: um medidor pode ser criado só com o que está em `docs/config.md`.
- modelo: sonnet | esforço: low

## T10
- O que: conferir no navegador contra um servidor isolado e corrigir o que aparecer. Autorizado a rodar os comandos abaixo.
  - **Nunca** usar a porta 5317 nem `%LOCALAPPDATA%\Capataz`, nem "Promover pra base". Subir com `Capataz__DataDirectory=<pasta nova no scratchpad>` e `Capataz__Port=5399`, `dotnet run --project src/Capataz.Server`, em segundo plano; a interface é embutida no executável, então recompilar depois de cada `npm --prefix src/Capataz.Web run build`. Nenhum pedido que gaste cota. Ao final, encerrar só os processos iniciados aqui, inclusive o que nascer do reinício.
  - Servidor JSON de teste local em loopback e um script de comando, ambos no scratchpad.
  - Roteiro: Codex desligado some no automático e volta em "Sempre"; "Nunca"; ordem mantida ao recarregar; medidor de API testado antes de salvar, salvo, aplicado e visível; medidor de comando; erro de endereço, de campo e de variável ausente; saldo sem porcentagem; 10 ícones na barra normal e compacta; três temas; 1440×900 e 375×812; só teclado; Estatísticas, Provedores e Sistema; console sem erros.
  - Terminar com `npm --prefix src/Capataz.Web run build`.
- Arquivos: `src/Capataz.Web/src/Quotas.tsx`, `src/Capataz.Web/src/usageIcons.ts`, `src/Capataz.Web/src/css/quotas.css`, `src/Capataz.Web/src/settings/Usage*.tsx`, `src/Capataz.Web/src/settings/Usage*.css`, `src/Capataz.Web/src/settings/SettingsScreen.tsx`, `src/Capataz.Core/Budget/UsageCatalog.cs`, `src/Capataz.Core/Budget/UsageMeters.cs`, `src/Capataz.Server/wwwroot/**`
- Depende de: T8, T9
- Pronto quando: o relatório diz quais itens do roteiro passaram ou falharam, `config/base.json` não mudou e os processos iniciados foram encerrados.
- modelo: sonnet | esforço: high

## Pendências

- T10 (verificação no navegador): não executada por completo. Falta o roteiro de UI no navegador real (Codex desligado/sempre/nunca, ordem ao recarregar, salvar e aplicar medidor na tela, 10 ícones na barra normal/compacta, três temas, 1440×900 e 375×812, só teclado, Estatísticas/Provedores/Sistema, console sem erros). Parte de servidor já verificada contra porta 5399 com scratchpad (processos encerrados).

## Bloqueios
(vazio)
- Conferido em 2026-12-16 (plano interface-prumo-2): roteiro passou (Sempre/Nunca, ordem, medidores de API e de comando, erros, saldo, 10 ícones normal e compacta, três temas, 1440 e 390, Estatísticas, Provedores, Sistema). Falta só a navegação completa por teclado.
