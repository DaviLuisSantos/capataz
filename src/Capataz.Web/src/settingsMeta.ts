import type { ConfigField } from './types';

export type SettingsCategoryId =
  | 'geral'
  | 'provedores'
  | 'orquestracao'
  | 'roteamento'
  | 'orcamento'
  | 'reparo'
  | 'memoria'
  | 'integracoes'
  | 'sistema';

export type SettingTier = 'essential' | 'advanced' | 'expert';

export type ControlKind =
  | 'switch'
  | 'segmented'
  | 'select'
  | 'percent'
  | 'ratio'
  | 'duration'
  | 'currency'
  | 'bytes'
  | 'megabytes'
  | 'ordered-list'
  | 'secret-kv'
  | 'env-var'
  | 'url'
  | 'text'
  | 'number'
  | 'json';

export type StructuredEditorId =
  | 'router-order'
  | 'lead-complexity'
  | 'antigravity-profiles'
  | 'workers-catalog'
  | 'mcp-servers'
  | 'acp-workers'
  | 'dependency-sync-rules'
  | 'notifiers'
  | 'providers-list';

export interface SettingsCategory {
  id: SettingsCategoryId;
  title: string;
  subtitle: string;
}

export interface SettingMeta {
  category: SettingsCategoryId;
  group: string;
  label: string;
  description?: string;
  tier: SettingTier;
  legacy?: boolean;
  control: ControlKind;
  unit?: string;
  durationUnit?: 's' | 'm' | 'h' | 'd';
  min?: number;
  max?: number;
  step?: number;
  placeholder?: string;
  choiceLabels?: Record<string, string>;
  structuredEditor?: StructuredEditorId;
}

export const SETTINGS_CATEGORIES: SettingsCategory[] = [
  { id: 'geral', title: 'Geral & Execução', subtitle: 'Perfil, paralelismo, verificação e proteção de arquivos' },
  { id: 'provedores', title: 'Provedores & Modelos', subtitle: 'Gemini, OpenRouter, Ollama, OpenCode, Claude, Codex, Dsh e Antigravity' },
  { id: 'orquestracao', title: 'Orquestração & Lead', subtitle: 'Planejamento, crítico revisando diffs, scout, repro e corrida' },
  { id: 'roteamento', title: 'Roteamento & Workers', subtitle: 'Ordem de preferência, advisor, overrides e workers ACP' },
  { id: 'orcamento', title: 'Orçamento & Cotas', subtitle: 'Tetos de gasto, limites do Claude, ritmo de cota e fila diferida' },
  { id: 'reparo', title: 'Reparo & Estabilidade', subtitle: 'Tentativas de reparo, sync de dependências, loop e circuit breaker' },
  { id: 'memoria', title: 'Memória & Projetos', subtitle: 'Lições por repositório, instruções vivas e uploads de projeto' },
  { id: 'integracoes', title: 'Integrações & Rede', subtitle: 'Servidores MCP, webhooks, acesso remoto e telemetria OpenTelemetry' },
  { id: 'sistema', title: 'Sistema & Diagnóstico', subtitle: 'Capacidades desta máquina, caminhos de arquivo, atualização e debug' },
];

type PartialMeta = Partial<SettingMeta> & { category?: SettingsCategoryId; group?: string };

const EXACT: Record<string, PartialMeta> = {
  // ---- Geral & Execução ----
  'Profile': {
    category: 'geral', group: 'Perfil & Concorrência', tier: 'essential', control: 'segmented',
    label: 'Perfil de execução',
    description: 'Define se o sistema usa vários provedores ou foca em um único provedor (auto detecta quantos workers estão ativos).',
    choiceLabels: { auto: 'Automático', multi: 'Multi-provedor', 'claude-only': 'Somente Claude' },
  },
  'Port': {
    category: 'geral', group: 'Perfil & Concorrência', tier: 'essential', control: 'number',
    label: 'Porta local do servidor',
    description: 'Porta loopback onde a interface web e a API escutam.',
    min: 1024, max: 65535, step: 1, unit: 'TCP',
  },
  'MaxConcurrency': {
    category: 'geral', group: 'Perfil & Concorrência', tier: 'essential', control: 'number',
    label: 'Workers simultâneos (teto)',
    description: 'Máximo de subtasks e workers executando ao mesmo tempo.',
    min: 1, max: 64, step: 1, unit: 'workers',
  },
  'AutoConcurrency': {
    category: 'geral', group: 'Perfil & Concorrência', tier: 'essential', control: 'switch',
    label: 'Ajustar concorrência pela RAM livre',
    description: 'Limita automaticamente o paralelismo conforme a memória disponível na máquina.',
  },
  'MaxConcurrentVerifications': {
    category: 'geral', group: 'Perfil & Concorrência', tier: 'advanced', control: 'number',
    label: 'Verificações simultâneas',
    description: 'Builds/testes rodando ao mesmo tempo (0 = sem limite).',
    min: 0, max: 32, step: 1, unit: 'builds',
  },
  'ConcurrencyRecheckSeconds': {
    category: 'geral', group: 'Perfil & Concorrência', tier: 'advanced', control: 'duration', durationUnit: 's',
    label: 'Intervalo de recálculo da RAM',
    description: 'De quanto em quanto tempo recalcular o limite de concorrência (0 = só na inicialização).',
    min: 0, step: 5,
  },
  'ConcurrencyReserveMb': {
    category: 'geral', group: 'Perfil & Concorrência', tier: 'advanced', control: 'megabytes',
    label: 'RAM reservada ao sistema',
    description: 'Memória livre mantida para o sistema operacional ao calcular a concorrência.',
    min: 256, step: 256,
  },
  'ConcurrencyPerWorkerMb': {
    category: 'geral', group: 'Perfil & Concorrência', tier: 'advanced', control: 'megabytes',
    label: 'RAM estimada por worker',
    description: 'Memória assumida para cada worker paralelo ao calcular o teto automático.',
    min: 256, step: 256,
  },
  'DirectAnswer': {
    category: 'geral', group: 'Fluxo de Trabalho & Git', tier: 'essential', control: 'switch',
    label: 'Permitir resposta direta',
    description: 'Permite responder perguntas simples diretamente sem abrir pipeline completo.',
  },
  'GitSync': {
    category: 'geral', group: 'Fluxo de Trabalho & Git', tier: 'essential', control: 'switch',
    label: 'Executar pull/push simples no servidor',
    description: 'Pedidos que só pedem git pull ou push são executados diretamente na branch atual.',
  },
  'AutoResumeInterrupted': {
    category: 'geral', group: 'Fluxo de Trabalho & Git', tier: 'essential', control: 'switch',
    label: 'Retomar jobs interrompidos ao reiniciar',
    description: 'Retoma automaticamente jobs que estavam em andamento quando o servidor foi fechado.',
  },
  'ReuseQuestionWorktree': {
    category: 'geral', group: 'Fluxo de Trabalho & Git', tier: 'advanced', control: 'switch',
    label: 'Reusar worktree para perguntas',
    description: 'Mantém uma worktree dedicada por repositório para perguntas de leitura.',
  },
  'SubtaskTimeoutSeconds': {
    category: 'geral', group: 'Fluxo de Trabalho & Git', tier: 'advanced', control: 'duration', durationUnit: 's',
    label: 'Timeout padrão de subtask',
    description: 'Tempo limite rígido para uma execução de worker.',
    min: 30, step: 30,
  },
  'InterruptGraceSeconds': {
    category: 'geral', group: 'Fluxo de Trabalho & Git', tier: 'advanced', control: 'duration', durationUnit: 's',
    label: 'Tolerância ao interromper processo',
    description: 'Segundos aguardando um worker encerrar após interrupção antes de forçar kill (0 = imediato).',
    min: 0, max: 60, step: 1,
  },
  'ContextMaxChars': {
    category: 'geral', group: 'Fluxo de Trabalho & Git', tier: 'advanced', control: 'number',
    label: 'Limite de histórico em continuações',
    description: 'Tamanho máximo em caracteres da conversa anterior enviada aos workers.',
    min: 2000, step: 2000, unit: 'chars',
  },
  'Mergiraf': {
    category: 'geral', group: 'Fluxo de Trabalho & Git', tier: 'advanced', control: 'text',
    label: 'Driver de merge (Mergiraf)',
    description: '"auto" procura mergiraf no PATH, caminho explícito usa o executável, vazio desliga.',
    placeholder: 'auto',
  },
  'TestGuard': {
    category: 'geral', group: 'Verificação & Segurança de Código', tier: 'essential', control: 'switch',
    label: 'Proteção de testes (TestGuard)',
    description: 'Restaura testes existentes adulterados por workers e sinaliza asserções puladas ou removidas.',
  },
  'VerifyEachWave': {
    category: 'geral', group: 'Verificação & Segurança de Código', tier: 'essential', control: 'switch',
    label: 'Verificar build a cada onda do plano',
    description: 'Faz merge e compila ao fim de cada onda antes de iniciar a próxima.',
  },
  'FastGate': {
    category: 'geral', group: 'Verificação & Segurança de Código', tier: 'essential', control: 'switch',
    label: 'Executar gate rápido antes da suíte completa',
    description: 'Roda compilação/verificação rápida antes de rodar todos os testes.',
  },
  'ValidateCommands': {
    category: 'geral', group: 'Verificação & Segurança de Código', tier: 'advanced', control: 'switch',
    label: 'Validar comandos de build/teste antes do plano',
    description: 'Verifica se o executável de teste/build existe antes de gastar tokens no planejamento.',
  },
  'WarmPool': {
    category: 'geral', group: 'Verificação & Segurança de Código', tier: 'advanced', control: 'switch',
    label: 'Pool aquecido de worktrees de verificação',
    description: 'Mantém worktrees prontas para reutilização entre verificações.',
  },
  'PrewarmOnPlan': {
    category: 'geral', group: 'Verificação & Segurança de Código', tier: 'advanced', control: 'switch',
    label: 'Pré-aquecer verificação durante planejamento',
    description: 'Prepara a worktree de verificação em paralelo enquanto o Lead ainda planeja.',
  },
  'DotnetSharedRestore': {
    category: 'geral', group: 'Verificação & Segurança de Código', tier: 'advanced', control: 'switch',
    label: '.NET: compartilhar restore entre verificações',
    description: 'Executa dotnet restore uma vez e passa --no-restore nas verificações seguintes.',
  },
  'DotnetSlotArtifacts': {
    category: 'geral', group: 'Verificação & Segurança de Código', tier: 'advanced', control: 'switch',
    label: '.NET: ArtifactsPath isolado por slot',
    description: 'Separa saídas de build do MSBuild por slot do WarmPool.',
  },
  'ProtectedFiles.Ci': {
    category: 'geral', group: 'Verificação & Segurança de Código', tier: 'essential', control: 'switch',
    label: 'Proteger arquivos de CI/CD',
    description: 'Bloqueia alterações em workflows (.github/workflows, .gitlab-ci, etc.) salvo se o pedido citar CI.',
  },
  'ProtectedFiles.Lockfiles': {
    category: 'geral', group: 'Verificação & Segurança de Código', tier: 'essential', control: 'switch',
    label: 'Proteger lockfiles sem alteração de manifesto',
    description: 'Sinaliza alterações em package-lock.json, pnpm-lock.yaml, Cargo.lock etc. sem mudança de manifesto.',
  },

  // ---- Provedores & Modelos ----
  'Gemini.Enabled': { category: 'provedores', group: 'Google Gemini (REST API)', tier: 'essential', control: 'switch', label: 'Ativar Google Gemini' },
  'Gemini.FreeTierOnly': { category: 'provedores', group: 'Google Gemini (REST API)', tier: 'essential', control: 'switch', label: 'Somente modelos gratuitos (Free Tier)', description: 'Trava de segurança que impede envio de modelos pagos para a API do AI Studio.' },
  'Gemini.Model': { category: 'provedores', group: 'Google Gemini (REST API)', tier: 'essential', control: 'text', label: 'Modelo principal' },
  'Gemini.RouterModel': { category: 'provedores', group: 'Google Gemini (REST API)', tier: 'essential', control: 'text', label: 'Modelo do roteador' },
  'Gemini.CriticModel': { category: 'provedores', group: 'Google Gemini (REST API)', tier: 'advanced', control: 'text', label: 'Modelo do crítico' },
  'Gemini.ResearchModel': { category: 'provedores', group: 'Google Gemini (REST API)', tier: 'advanced', control: 'text', label: 'Modelo de pesquisa web' },
  'Gemini.RouterEffort': { category: 'provedores', group: 'Google Gemini (REST API)', tier: 'advanced', control: 'segmented', label: 'Esforço de raciocínio (Roteador)' },
  'Gemini.CriticEffort': { category: 'provedores', group: 'Google Gemini (REST API)', tier: 'advanced', control: 'segmented', label: 'Esforço de raciocínio (Crítico)' },
  'Gemini.ApiKeyVariable': { category: 'provedores', group: 'Google Gemini (REST API)', tier: 'essential', control: 'env-var', label: 'Variável de ambiente da chave' },
  'Gemini.FreeModels': { category: 'provedores', group: 'Google Gemini (REST API)', tier: 'advanced', control: 'ordered-list', label: 'Modelos permitidos no modo gratuito' },

  'OpenRouter.Enabled': { category: 'provedores', group: 'OpenRouter (Modelos Gratuitos)', tier: 'essential', control: 'switch', label: 'Ativar OpenRouter' },
  'OpenRouter.Models': { category: 'provedores', group: 'OpenRouter (Modelos Gratuitos)', tier: 'essential', control: 'ordered-list', label: 'Fila de modelos (fallback em ordem)' },
  'OpenRouter.ApiKeyVariable': { category: 'provedores', group: 'OpenRouter (Modelos Gratuitos)', tier: 'essential', control: 'env-var', label: 'Variável de ambiente da chave' },
  'OpenRouter.DailyFreeLimit': { category: 'provedores', group: 'OpenRouter (Modelos Gratuitos)', tier: 'advanced', control: 'number', label: 'Limite diário gratuito (RPD)', min: 1, unit: 'req/dia' },
  'OpenRouter.MaxRequestsPerMinute': { category: 'provedores', group: 'OpenRouter (Modelos Gratuitos)', tier: 'advanced', control: 'number', label: 'Limite por minuto (RPM)', min: 1, unit: 'req/min' },
  'OpenRouter.SyncKeyEndpoint': { category: 'provedores', group: 'OpenRouter (Modelos Gratuitos)', tier: 'advanced', control: 'switch', label: 'Sincronizar cota via endpoint /key' },

  'Ollama.Enabled': { category: 'provedores', group: 'Ollama (Local)', tier: 'essential', control: 'switch', label: 'Ativar Ollama local' },
  'Ollama.BaseUrl': { category: 'provedores', group: 'Ollama (Local)', tier: 'essential', control: 'url', label: 'URL do servidor Ollama' },
  'Ollama.Model': { category: 'provedores', group: 'Ollama (Local)', tier: 'essential', control: 'text', label: 'Modelo padrão' },
  'Ollama.KeepAlive': { category: 'provedores', group: 'Ollama (Local)', tier: 'advanced', control: 'text', label: 'Tempo em memória (KeepAlive)', placeholder: '5m' },
  'Ollama.NumCtx': { category: 'provedores', group: 'Ollama (Local)', tier: 'advanced', control: 'number', label: 'Janela de contexto (num_ctx)', min: 1024, step: 1024, unit: 'tokens' },
  'Ollama.Think': { category: 'provedores', group: 'Ollama (Local)', tier: 'advanced', control: 'switch', label: 'Ativar modo Think' },

  'OpenCode.Enabled': { category: 'provedores', group: 'OpenCode CLI', tier: 'essential', control: 'switch', label: 'Ativar OpenCode CLI' },
  'OpenCode.Models': { category: 'provedores', group: 'OpenCode CLI', tier: 'essential', control: 'ordered-list', label: 'Modelos do OpenCode (ordem de tentativa)' },
  'OpenCode.Executable': { category: 'provedores', group: 'OpenCode CLI', tier: 'advanced', control: 'text', label: 'Executável' },

  'ClaudeWorker.Model': { category: 'provedores', group: 'Claude Code CLI', tier: 'essential', control: 'text', label: 'Modelo padrão do worker' },
  'ClaudeWorker.FallbackModel': { category: 'provedores', group: 'Claude Code CLI', tier: 'advanced', control: 'text', label: 'Modelo de fallback' },
  'ClaudeWorker.MaxBudgetUsd': { category: 'provedores', group: 'Claude Code CLI', tier: 'essential', control: 'currency', label: 'Teto por execução (--max-budget-usd)', min: 0, step: 0.25 },
  'ClaudeWorker.MaxTurns': { category: 'provedores', group: 'Claude Code CLI', tier: 'advanced', control: 'number', label: 'Máximo de turnos por execução', min: 1, step: 1, unit: 'turnos' },
  'ClaudeWorker.Lean': { category: 'provedores', group: 'Claude Code CLI', tier: 'advanced', control: 'switch', label: 'Modo Lean (prompt enxuto)' },
  'ClaudeWorker.StablePrefix': { category: 'provedores', group: 'Claude Code CLI', tier: 'advanced', control: 'switch', label: 'Prefixo estável (cache de prompt)' },

  'CodexExecutable': { category: 'provedores', group: 'OpenAI Codex CLI', tier: 'advanced', control: 'text', label: 'Executável do Codex' },
  'CodexUseAppServer': { category: 'provedores', group: 'OpenAI Codex CLI', tier: 'essential', control: 'switch', label: 'Usar processo persistente (codex app-server)', description: 'Mantém um processo aquecido para workers e leitura de cota.' },
  'CodexAppServerReuseThreads': { category: 'provedores', group: 'OpenAI Codex CLI', tier: 'advanced', control: 'switch', label: 'Reusar threads do app-server no mesmo job' },
  'CodexAppServerIdleSeconds': { category: 'provedores', group: 'OpenAI Codex CLI', tier: 'advanced', control: 'duration', durationUnit: 's', label: 'Tempo ocioso do app-server', min: 30, step: 30 },

  'Dsh.Executable': { category: 'provedores', group: 'DeepSeek (dsh)', tier: 'advanced', control: 'text', label: 'Executável do dsh' },
  'Dsh.Model': { category: 'provedores', group: 'DeepSeek (dsh)', tier: 'essential', control: 'text', label: 'Modelo padrão do dsh' },
  'Dsh.MaxSteps': { category: 'provedores', group: 'DeepSeek (dsh)', tier: 'advanced', control: 'number', label: 'Máximo de passos', min: 1, step: 5, unit: 'passos' },
  'Dsh.CheckBalance': { category: 'provedores', group: 'DeepSeek (dsh)', tier: 'essential', control: 'switch', label: 'Checar saldo DeepSeek antes de rodar' },
  'Dsh.ApiKeyVariable': { category: 'provedores', group: 'DeepSeek (dsh)', tier: 'essential', control: 'env-var', label: 'Variável de ambiente da chave' },
  'Dsh.MinBalance': { category: 'provedores', group: 'DeepSeek (dsh)', tier: 'advanced', control: 'currency', label: 'Saldo mínimo para considerar disponível', min: 0, step: 0.5 },

  'Copilot.Enabled': { category: 'provedores', group: 'GitHub Copilot CLI', tier: 'essential', control: 'switch', label: 'Ativar GitHub Copilot CLI' },
  'Copilot.Model': { category: 'provedores', group: 'GitHub Copilot CLI', tier: 'essential', control: 'text', label: 'Modelo (--model)', placeholder: 'auto' },
  'Copilot.MaxAiCredits': { category: 'provedores', group: 'GitHub Copilot CLI', tier: 'advanced', control: 'number', label: 'Limite de AI credits por execução', min: 30, step: 10, unit: 'créditos' },

  'Antigravity.Executable': { category: 'provedores', group: 'Antigravity (agy acp)', tier: 'advanced', control: 'text', label: 'Executável (agy)' },
  'Antigravity.Pooled': { category: 'provedores', group: 'Antigravity (agy acp)', tier: 'essential', control: 'switch', label: 'Manter processos aquecidos (pool)' },
  'Antigravity.IdleSeconds': { category: 'provedores', group: 'Antigravity (agy acp)', tier: 'advanced', control: 'duration', durationUnit: 's', label: 'Tempo ocioso do pool', min: 30, step: 30 },
  'Antigravity.TimeoutSeconds': { category: 'provedores', group: 'Antigravity (agy acp)', tier: 'advanced', control: 'duration', durationUnit: 's', label: 'Timeout das execuções', min: 30, step: 30 },

  // ---- Orquestração & Lead ----
  'Lead.Provider': { category: 'orquestracao', group: 'Lead (Planejamento)', tier: 'essential', control: 'segmented', label: 'Provedor principal do Lead' },
  'Lead.Fallback': { category: 'orquestracao', group: 'Lead (Planejamento)', tier: 'essential', control: 'select', label: 'Fallback quando bloqueado por orçamento' },
  'Lead.EscalationProvider': { category: 'orquestracao', group: 'Lead (Planejamento)', tier: 'essential', control: 'select', label: 'Provedor de escalonamento (2ª tentativa)' },
  'Lead.Model': { category: 'orquestracao', group: 'Lead (Planejamento)', tier: 'essential', control: 'text', label: 'Modelo padrão do Lead' },
  'Lead.Effort': { category: 'orquestracao', group: 'Lead (Planejamento)', tier: 'essential', control: 'select', label: 'Esforço padrão do Lead' },
  'Lead.EscalationModel': { category: 'orquestracao', group: 'Lead (Planejamento)', tier: 'advanced', control: 'text', label: 'Modelo de escalonamento' },
  'Lead.Explorer': { category: 'orquestracao', group: 'Exploração & Pesquisa', tier: 'essential', control: 'select', label: 'Worker explorador antes do Lead', description: 'Mapeia arquivos e riscos em modo leitura antes do Lead planejar.' },
  'Lead.ExplorerTrialRate': { category: 'orquestracao', group: 'Exploração & Pesquisa', tier: 'advanced', control: 'ratio', label: 'Taxa de uso do Explorador (trial)', min: 0, max: 1, step: 0.05 },
  'Lead.WebResearch': { category: 'orquestracao', group: 'Exploração & Pesquisa', tier: 'essential', control: 'switch', label: 'Pré-pesquisa web via Gemini Search', description: 'Busca docs/versões externas quando o prompt cita APIs ou SDKs.' },
  'Lead.Primer': { category: 'orquestracao', group: 'Cache & Reuso de Planos', tier: 'essential', control: 'switch', label: 'Usar sessão primer com cache (Claude)' },
  'Lead.ReusePlans': { category: 'orquestracao', group: 'Cache & Reuso de Planos', tier: 'essential', control: 'switch', label: 'Reusar planos de jobs idênticos' },
  'Lead.AutoSkipPlan': { category: 'orquestracao', group: 'Cache & Reuso de Planos', tier: 'essential', control: 'switch', label: 'Pular plano em mudanças triviais' },
  'Lead.PlanSkipSignals': { category: 'orquestracao', group: 'Cache & Reuso de Planos', tier: 'advanced', control: 'switch', label: 'Usar sinais extras para pular plano' },
  'Lead.MaxBudgetUsd': { category: 'orquestracao', group: 'Lead (Planejamento)', tier: 'advanced', control: 'currency', label: 'Teto de custo por planejamento', min: 0, step: 0.25 },
  'Lead.MaxTurns': { category: 'orquestracao', group: 'Lead (Planejamento)', tier: 'advanced', control: 'number', label: 'Máximo de turnos do Lead', min: 0, step: 1, unit: 'turnos' },
  'Lead.StreamPlan': { category: 'orquestracao', group: 'Cache & Reuso de Planos', tier: 'expert', control: 'switch', label: 'Execução antecipada durante streaming do plano' },

  'Critic.Enabled': { category: 'orquestracao', group: 'Crítico (Revisão de Diff)', tier: 'essential', control: 'switch', label: 'Ativar revisão pelo Crítico' },
  'Critic.Provider': { category: 'orquestracao', group: 'Crítico (Revisão de Diff)', tier: 'essential', control: 'select', label: 'Provedor do Crítico' },
  'Critic.FallbackProvider': { category: 'orquestracao', group: 'Crítico (Revisão de Diff)', tier: 'essential', control: 'select', label: 'Fallback do Crítico' },
  'Critic.AutoRepairBlocking': { category: 'orquestracao', group: 'Crítico (Revisão de Diff)', tier: 'essential', control: 'switch', label: 'Reparar automaticamente achados bloqueantes' },
  'Critic.Model': { category: 'orquestracao', group: 'Crítico (Revisão de Diff)', tier: 'advanced', control: 'text', label: 'Modelo do Crítico' },
  'Critic.TimeoutSeconds': { category: 'orquestracao', group: 'Crítico (Revisão de Diff)', tier: 'advanced', control: 'duration', durationUnit: 's', label: 'Timeout do Crítico', min: 15, step: 15 },
  'Critic.MaxDiffChars': { category: 'orquestracao', group: 'Crítico (Revisão de Diff)', tier: 'advanced', control: 'number', label: 'Tamanho máximo do diff enviado', min: 2000, step: 2000, unit: 'chars' },

  'Advisor.Enabled': { category: 'orquestracao', group: 'Advisor, Scout, Repro & Race', tier: 'essential', control: 'switch', label: 'Ativar capataz_ask_advisor (Opus sob demanda)' },
  'Advisor.Model': { category: 'orquestracao', group: 'Advisor, Scout, Repro & Race', tier: 'advanced', control: 'text', label: 'Modelo do Advisor' },
  'Advisor.MaxBudgetUsd': { category: 'orquestracao', group: 'Advisor, Scout, Repro & Race', tier: 'advanced', control: 'currency', label: 'Teto por consulta ao Advisor', min: 0, step: 0.1 },

  'Scout.Enabled': { category: 'orquestracao', group: 'Advisor, Scout, Repro & Race', tier: 'advanced', control: 'switch', label: 'Ativar Scout (exploração antes de tarefas diretas)' },
  'Scout.Worker': { category: 'orquestracao', group: 'Advisor, Scout, Repro & Race', tier: 'advanced', control: 'select', label: 'Worker do Scout' },

  'Repro.Mode': {
    category: 'orquestracao', group: 'Advisor, Scout, Repro & Race', tier: 'essential', control: 'segmented',
    label: 'Teste de reprodução prévio (Repro)',
    choiceLabels: { auto: 'Automático', off: 'Desligado' },
  },
  'Repro.HoldOnCompileError': { category: 'orquestracao', group: 'Advisor, Scout, Repro & Race', tier: 'advanced', control: 'switch', label: 'Parar se o teste de repro falhar na compilação' },
  'WaveReview.Enabled': { category: 'orquestracao', group: 'Advisor, Scout, Repro & Race', tier: 'advanced', control: 'switch', label: 'Revisão intermediária por onda' },
  'Race.MaxContestants': { category: 'orquestracao', group: 'Advisor, Scout, Repro & Race', tier: 'advanced', control: 'number', label: 'Máximo de competidores em corridas (Race)', min: 2, max: 6, step: 1, unit: 'workers' },
  'Race.UseCritic': { category: 'orquestracao', group: 'Advisor, Scout, Repro & Race', tier: 'advanced', control: 'switch', label: 'Usar Crítico como árbitro da corrida' },

  // ---- Roteamento & Workers ----
  'Router.Enabled': { category: 'roteamento', group: 'Roteador Inteligente', tier: 'essential', control: 'switch', label: 'Ativar roteador automático' },
  'Router.Providers': { category: 'roteamento', group: 'Roteador Inteligente', tier: 'essential', control: 'ordered-list', label: 'Provedores do roteador (em ordem de tentativa)' },
  'Router.Advisor': {
    category: 'roteamento', group: 'Roteador Inteligente', tier: 'essential', control: 'select',
    label: 'Modo do Advisor de roteamento',
    choiceLabels: { off: 'Desligado', shadow: 'Shadow (só registra)', hybrid: 'Híbrido (regras + modelo)', on: 'Ativo (regras)', bandit: 'Bandit (aprendizado)' },
  },
  'Router.WorkerByRules': { category: 'roteamento', group: 'Roteador Inteligente', tier: 'essential', control: 'switch', label: 'Escolher worker por regras (cota, custo e histórico)' },
  'Router.PlanForCheapWorkers': { category: 'roteamento', group: 'Roteador Inteligente', tier: 'essential', control: 'switch', label: 'Forçar planejamento para workers econômicos' },
  'Router.PlanForWorkers': { category: 'roteamento', group: 'Roteador Inteligente', tier: 'essential', control: 'ordered-list', label: 'Workers econômicos que sempre recebem plano' },
  'Router.PlanTrialRate': { category: 'roteamento', group: 'Roteador Inteligente', tier: 'advanced', control: 'ratio', label: 'Taxa de teste direto (sem plano)', min: 0, max: 1, step: 0.05 },
  'Router.Provider': { category: 'roteamento', group: 'Roteador Inteligente', tier: 'expert', legacy: true, control: 'select', label: 'Provedor legado (use Providers)' },
  'Router.Fallback': { category: 'roteamento', group: 'Roteador Inteligente', tier: 'expert', legacy: true, control: 'select', label: 'Fallback legado (use Providers)' },
  'Router.Multidimensional.Mode': {
    category: 'roteamento', group: 'Roteamento Multidimensional & Bandit', tier: 'essential', control: 'segmented',
    label: 'Modo do seletor multidimensional',
    choiceLabels: { legacy: 'Legado', shadow: 'Shadow', active: 'Ativo' },
  },
  'Router.Multidimensional.ActiveActions': { category: 'roteamento', group: 'Roteamento Multidimensional & Bandit', tier: 'advanced', control: 'ordered-list', label: 'Ações ativas no seletor multidimensional' },
  'ContextRouting.Enabled': { category: 'roteamento', group: 'Roteamento por Contexto', tier: 'advanced', control: 'switch', label: 'Filtrar workers por tamanho de contexto' },
  'Duel.Enabled': { category: 'roteamento', group: 'Duelos (A/B)', tier: 'expert', control: 'switch', label: 'Ativar modo Duelo com cota ociosa' },

  // ---- Orçamento & Cotas ----
  'Budget.MonthlyMoneyUsd': { category: 'orcamento', group: 'Limites Financeiros & Claude', tier: 'essential', control: 'currency', label: 'Teto mensal pago (US$)', description: 'Limite mensal para workers pagos por uso. Limpe para sem limite.', min: 0, step: 5 },
  'Budget.ClaudeCallsPerDay': { category: 'orcamento', group: 'Limites Financeiros & Claude', tier: 'essential', control: 'number', label: 'Chamadas Claude por dia', min: 1, step: 5, unit: 'chamadas' },
  'Budget.ClaudeCallsPerWeek': { category: 'orcamento', group: 'Limites Financeiros & Claude', tier: 'essential', control: 'number', label: 'Chamadas Claude por semana', min: 1, step: 10, unit: 'chamadas' },
  'Budget.WarnFraction': { category: 'orcamento', group: 'Limites Financeiros & Claude', tier: 'essential', control: 'ratio', label: 'Alerta de orçamento em', min: 0.1, max: 1, step: 0.05 },
  'Budget.SubscriptionWindowThreshold': { category: 'orcamento', group: 'Limites Financeiros & Claude', tier: 'advanced', control: 'ratio', label: 'Limiar de exaustão de janela de assinatura', min: 0.5, max: 1, step: 0.01 },
  'Budget.MoneyWorkers': { category: 'orcamento', group: 'Classificação & Pesos', tier: 'advanced', control: 'ordered-list', label: 'Workers cobrados por uso (dinheiro)' },
  'Budget.SubscriptionWorkers': { category: 'orcamento', group: 'Classificação & Pesos', tier: 'advanced', control: 'ordered-list', label: 'Workers por assinatura' },
  'Budget.QuotaWeights': {
    category: 'orcamento', group: 'Classificação & Pesos', tier: 'expert', control: 'segmented',
    label: 'Reserva preditiva de tokens (QuotaWeights)',
    choiceLabels: { off: 'Desligado', fitted: 'Ajustado (NNLS)' },
  },
  'Router.WarnAtPercent': { category: 'orcamento', group: 'Ritmo de Cotas (Pacing)', tier: 'essential', control: 'percent', label: 'Desencorajar worker após', min: 0, max: 100, step: 1 },
  'Router.AvoidAtPercent': { category: 'orcamento', group: 'Ritmo de Cotas (Pacing)', tier: 'essential', control: 'percent', label: 'Bloquear candidato após', min: 0, max: 100, step: 1 },
  'Router.QuotaPacing': { category: 'orcamento', group: 'Ritmo de Cotas (Pacing)', tier: 'essential', control: 'switch', label: 'Ajustar limites pelo ritmo da janela (QuotaPacing)' },
  'Router.PaceCeilingPercent': { category: 'orcamento', group: 'Ritmo de Cotas (Pacing)', tier: 'advanced', control: 'percent', label: 'Teto próximo ao reset da janela', min: 50, max: 100, step: 1 },
  'Router.MinRemainingPercent': { category: 'orcamento', group: 'Ritmo de Cotas (Pacing)', tier: 'advanced', control: 'percent', label: 'Margem mínima real restante', min: 0, max: 50, step: 1 },
  'Router.PreferIdleSubscription': { category: 'orcamento', group: 'Ritmo de Cotas (Pacing)', tier: 'essential', control: 'switch', label: 'Priorizar assinaturas ociosas antes de APIs pagas' },
  'Admission.PollSeconds': { category: 'orcamento', group: 'Jobs Diferidos (Admission)', tier: 'advanced', control: 'duration', durationUnit: 's', label: 'Intervalo de verificação da fila diferida', min: 10, step: 10 },
  'Admission.MaxWaitHours': { category: 'orcamento', group: 'Jobs Diferidos (Admission)', tier: 'advanced', control: 'duration', durationUnit: 'h', label: 'Espera máxima de job diferido (0 = infinito)', min: 0, step: 1 },

  // ---- Reparo & Estabilidade ----
  'Repair.Rung1Attempts': { category: 'reparo', group: 'Estratégia de Reparo', tier: 'essential', control: 'number', label: 'Tentativas no degrau 1 (barato)', min: 0, max: 5, step: 1, unit: 'tentativas' },
  'Repair.Rung2Attempts': { category: 'reparo', group: 'Estratégia de Reparo', tier: 'essential', control: 'number', label: 'Tentativas no degrau 2 (escalado)', min: 0, max: 5, step: 1, unit: 'tentativas' },
  'Repair.MaxClaudeCalls': { category: 'reparo', group: 'Estratégia de Reparo', tier: 'essential', control: 'number', label: 'Máximo de chamadas ao Claude no reparo', min: 0, max: 10, step: 1, unit: 'chamadas' },
  'Repair.Rung1Worker': { category: 'reparo', group: 'Estratégia de Reparo', tier: 'advanced', control: 'select', label: 'Worker fixo para degrau 1' },
  'Repair.CrossModelRung1': { category: 'reparo', group: 'Estratégia de Reparo', tier: 'essential', control: 'switch', label: 'Trocar para outra família de modelo no degrau 1' },
  'Repair.RaceAfterRung2': { category: 'reparo', group: 'Estratégia de Reparo', tier: 'essential', control: 'switch', label: 'Disputar corrida (Race) se o degrau 2 falhar' },
  'Repair.DeterministicFix': { category: 'reparo', group: 'Correção Determinística & Sync', tier: 'essential', control: 'switch', label: 'Rodar fixCommand/formatter antes de chamar modelo' },
  'Repair.AutoDetectFix': { category: 'reparo', group: 'Correção Determinística & Sync', tier: 'essential', control: 'switch', label: 'Detectar dotnet format automaticamente em repos .NET' },
  'DependencySync.Enabled': { category: 'reparo', group: 'Correção Determinística & Sync', tier: 'essential', control: 'switch', label: 'Sincronizar lockfiles após mudanças em manifestos' },
  'DependencySync.TimeoutSeconds': { category: 'reparo', group: 'Correção Determinística & Sync', tier: 'advanced', control: 'duration', durationUnit: 's', label: 'Timeout do sync de dependências', min: 15, step: 15 },
  'DependencySync.Rules': { category: 'reparo', group: 'Correção Determinística & Sync', tier: 'essential', control: 'json', label: 'Regras de sincronização de lockfiles', structuredEditor: 'dependency-sync-rules' },

  'StuckDetection.Enabled': { category: 'reparo', group: 'Detecção de Loop & Trajetória', tier: 'essential', control: 'switch', label: 'Detectar workers travados em loop' },
  'StuckDetection.RepeatToolThreshold': { category: 'reparo', group: 'Detecção de Loop & Trajetória', tier: 'advanced', control: 'number', label: 'Repetições seguidas da mesma ferramenta', min: 2, step: 1, unit: 'vezes' },
  'StuckDetection.RepeatOutputThreshold': { category: 'reparo', group: 'Detecção de Loop & Trajetória', tier: 'advanced', control: 'number', label: 'Saídas repetidas seguidas', min: 2, step: 1, unit: 'vezes' },
  'StuckDetection.MaxIdleSeconds': { category: 'reparo', group: 'Detecção de Loop & Trajetória', tier: 'advanced', control: 'duration', durationUnit: 's', label: 'Tempo máximo sem saída (0 = desligado)', min: 0, step: 15 },
  'Trajectory.EarlyEscalate': { category: 'reparo', group: 'Detecção de Loop & Trajetória', tier: 'expert', control: 'switch', label: 'Escalonar antecipadamente por trajetória' },

  'CircuitBreaker.Enabled': { category: 'reparo', group: 'Circuit Breaker (Resiliência)', tier: 'essential', control: 'switch', label: 'Ativar Circuit Breaker de provedores' },
  'CircuitBreaker.FailureThreshold': { category: 'reparo', group: 'Circuit Breaker (Resiliência)', tier: 'advanced', control: 'number', label: 'Falhas seguidas para abrir circuito', min: 1, step: 1, unit: 'falhas' },
  'CircuitBreaker.CooldownSeconds': { category: 'reparo', group: 'Circuit Breaker (Resiliência)', tier: 'advanced', control: 'duration', durationUnit: 's', label: 'Cooldown base de abertura', min: 10, step: 30 },

  // ---- Memória & Projetos ----
  'Memory.Enabled': { category: 'memoria', group: 'Memória do Repositório', tier: 'essential', control: 'switch', label: 'Ativar memória de lições por repositório' },
  'Memory.Providers': { category: 'memoria', group: 'Memória do Repositório', tier: 'essential', control: 'ordered-list', label: 'Provedores que sintetizam lições' },
  'Memory.MaxItems': { category: 'memoria', group: 'Memória do Repositório', tier: 'essential', control: 'number', label: 'Máximo de lições injetadas no prompt', min: 1, max: 30, step: 1, unit: 'itens' },
  'Memory.TtlDays': { category: 'memoria', group: 'Memória do Repositório', tier: 'advanced', control: 'duration', durationUnit: 'd', label: 'Validade das lições', min: 1, step: 5 },
  'Memory.UseOllama': { category: 'memoria', group: 'Memória do Repositório', tier: 'expert', legacy: true, control: 'switch', label: 'Legado: usar Ollama (prefira Providers)' },
  'Memory.UseOpenRouter': { category: 'memoria', group: 'Memória do Repositório', tier: 'expert', legacy: true, control: 'switch', label: 'Legado: usar OpenRouter (prefira Providers)' },

  'Workspaces.AutoTitleEnabled': { category: 'memoria', group: 'Projetos (Workspaces)', tier: 'essential', control: 'switch', label: 'Gerar títulos automáticos para sessões' },
  'Workspaces.InstructionsRefreshEveryJobs': { category: 'memoria', group: 'Projetos (Workspaces)', tier: 'essential', control: 'number', label: 'Atualizar instruções vivas a cada', min: 1, step: 1, unit: 'jobs' },
  'Workspaces.InstructionsRefreshMinHours': { category: 'memoria', group: 'Projetos (Workspaces)', tier: 'advanced', control: 'duration', durationUnit: 'h', label: 'Intervalo mínimo entre atualizações', min: 1, step: 1 },
  'Workspaces.MaxInstructionsChars': { category: 'memoria', group: 'Projetos (Workspaces)', tier: 'advanced', control: 'number', label: 'Limite de caracteres das instruções', min: 500, step: 500, unit: 'chars' },
  'Workspaces.MaxUploadedFileBytes': { category: 'memoria', group: 'Projetos (Workspaces)', tier: 'essential', control: 'bytes', label: 'Tamanho máximo por arquivo enviado', min: 1024, step: 65536 },
  'Workspaces.MaxWorkspaceFilesBytes': { category: 'memoria', group: 'Projetos (Workspaces)', tier: 'advanced', control: 'bytes', label: 'Cota total de arquivos por projeto', min: 65536, step: 524288 },

  // ---- Integrações & Rede ----
  'Remote.Listen': { category: 'integracoes', group: 'Acesso Remoto', tier: 'essential', control: 'text', label: 'Endereço de escuta remota', description: 'Ex.: 0.0.0.0:5317 ou IP do Tailscale. Vazio desliga acesso remoto (exige token).', placeholder: '0.0.0.0:5317' },
  'Notifiers': { category: 'integracoes', group: 'Notificações (Webhooks)', tier: 'essential', control: 'json', label: 'Webhooks de notificação', structuredEditor: 'notifiers' },
  'Telemetry.Otlp.Endpoint': { category: 'integracoes', group: 'Telemetria (OpenTelemetry)', tier: 'essential', control: 'url', label: 'Endpoint OTLP', placeholder: 'http://localhost:4317' },
  'Telemetry.Otlp.Protocol': {
    category: 'integracoes', group: 'Telemetria (OpenTelemetry)', tier: 'advanced', control: 'segmented',
    label: 'Protocolo OTLP', choiceLabels: { grpc: 'gRPC', http: 'HTTP/Protobuf' },
  },
  'Telemetry.Otlp.Headers': { category: 'integracoes', group: 'Telemetria (OpenTelemetry)', tier: 'advanced', control: 'text', label: 'Headers OTLP (oculto)' },
  'Telemetry.Otlp.ServiceName': { category: 'integracoes', group: 'Telemetria (OpenTelemetry)', tier: 'advanced', control: 'text', label: 'Nome do serviço (service.name)' },

  // ---- Sistema & Diagnóstico ----
  'Update.Repository': { category: 'sistema', group: 'Auto-atualização', tier: 'advanced', control: 'text', label: 'Repositório de origem (capataz update)' },
  'Update.InstallDirectory': { category: 'sistema', group: 'Auto-atualização', tier: 'advanced', control: 'text', label: 'Pasta de instalação' },
  'Golden.AlertDropPoints': { category: 'sistema', group: 'Regressão & Debug', tier: 'expert', control: 'percent', label: 'Alerta de queda no Golden Set (p.p.)', min: 1, max: 100, step: 1 },
  'EnableFakeWorker': { category: 'sistema', group: 'Regressão & Debug', tier: 'expert', control: 'switch', label: 'Registrar worker "fake" em memória (testes)' },
};

const STRUCTURED_PATTERNS: Array<{ match: (path: string) => boolean; category: SettingsCategoryId; editor: StructuredEditorId; group: string }> = [
  { match: (p) => /^Router\.Order(\.|$)/i.test(p), category: 'roteamento', editor: 'router-order', group: 'Ordem de Preferência dos Workers' },
  { match: (p) => /^Lead\.ByComplexity\./i.test(p), category: 'orquestracao', editor: 'lead-complexity', group: 'Lead por Complexidade' },
  { match: (p) => /^Antigravity\.Profiles\./i.test(p), category: 'provedores', editor: 'antigravity-profiles', group: 'Antigravity (agy acp)' },
  { match: (p) => /^Providers\./i.test(p), category: 'provedores', editor: 'providers-list', group: 'Provedores de Modelos' },
  { match: (p) => /^Workers\./i.test(p), category: 'roteamento', editor: 'workers-catalog', group: 'Overrides por Worker' },
  { match: (p) => /^McpServers\./i.test(p), category: 'integracoes', editor: 'mcp-servers', group: 'Servidores MCP' },
  { match: (p) => /^AcpWorkers\./i.test(p), category: 'roteamento', editor: 'acp-workers', group: 'Workers ACP Customizados' },
  { match: (p) => /^DependencySync\.Rules$/i.test(p), category: 'reparo', editor: 'dependency-sync-rules', group: 'Correção Determinística & Sync' },
  { match: (p) => /^Notifiers$/i.test(p), category: 'integracoes', editor: 'notifiers', group: 'Notificações (Webhooks)' },
];

function inferCategoryAndGroup(path: string): { category: SettingsCategoryId; group: string; defaultTier: SettingTier } {
  const root = path.split('.')[0];
  switch (root) {
    case 'Profile':
    case 'Port':
    case 'MaxConcurrency':
    case 'MaxConcurrentVerifications':
    case 'WarmPool':
    case 'DotnetSharedRestore':
    case 'DotnetSlotArtifacts':
    case 'FastGate':
    case 'PrewarmOnPlan':
    case 'Mergiraf':
    case 'AutoConcurrency':
    case 'ConcurrencyRecheckSeconds':
    case 'ConcurrencyReserveMb':
    case 'ConcurrencyPerWorkerMb':
    case 'SubtaskTimeoutSeconds':
    case 'ReuseQuestionWorktree':
    case 'ContextMaxChars':
    case 'DirectAnswer':
    case 'GitSync':
    case 'AutoResumeInterrupted':
    case 'InterruptGraceSeconds':
    case 'TestGuard':
    case 'ProtectedFiles':
    case 'ValidateCommands':
    case 'VerifyEachWave':
      return { category: 'geral', group: root === 'ProtectedFiles' ? 'Verificação & Segurança de Código' : 'Execução & Verificação', defaultTier: 'advanced' };
    case 'Gemini':
    case 'OpenRouter':
    case 'Ollama':
    case 'OpenCode':
    case 'ClaudeWorker':
    case 'CodexExecutable':
    case 'CodexUseAppServer':
    case 'CodexAppServerIdleSeconds':
    case 'CodexAppServerReuseThreads':
    case 'CodexPrice':
    case 'Dsh':
    case 'Copilot':
    case 'Antigravity':
      return { category: 'provedores', group: root.startsWith('Codex') ? 'OpenAI Codex CLI' : root, defaultTier: 'advanced' };
    case 'Lead':
    case 'Critic':
    case 'Advisor':
    case 'Scout':
    case 'Repro':
    case 'WaveReview':
    case 'Race':
      return { category: 'orquestracao', group: root, defaultTier: 'advanced' };
    case 'Router':
      if (/^Router\.(WarnAtPercent|AvoidAtPercent|QuotaPacing|PaceCeilingPercent|MinRemainingPercent|PreferIdleSubscription)$/i.test(path)) {
        return { category: 'orcamento', group: 'Ritmo de Cotas (Pacing)', defaultTier: 'advanced' };
      }
      if (/^Router\.(Bandit|Multidimensional)\./i.test(path)) {
        return { category: 'roteamento', group: 'Roteamento Multidimensional & Bandit', defaultTier: 'expert' };
      }
      return { category: 'roteamento', group: 'Roteador Inteligente', defaultTier: 'advanced' };
    case 'Workers':
    case 'AcpWorkers':
    case 'ContextRouting':
    case 'Duel':
      return { category: 'roteamento', group: root, defaultTier: root === 'Duel' ? 'expert' : 'advanced' };
    case 'Budget':
    case 'Admission':
      return { category: 'orcamento', group: root, defaultTier: 'advanced' };
    case 'Repair':
    case 'DependencySync':
    case 'StuckDetection':
    case 'CircuitBreaker':
    case 'Trajectory':
      return { category: 'reparo', group: root, defaultTier: root === 'Trajectory' ? 'expert' : 'advanced' };
    case 'Memory':
    case 'Workspaces':
      return { category: 'memoria', group: root === 'Memory' ? 'Memória do Repositório' : 'Projetos (Workspaces)', defaultTier: 'advanced' };
    case 'McpServers':
    case 'Notifiers':
    case 'Remote':
    case 'Telemetry':
      return { category: 'integracoes', group: root, defaultTier: 'advanced' };
    case 'Update':
    case 'Golden':
    case 'EnableFakeWorker':
    default:
      return { category: 'sistema', group: root, defaultTier: root === 'Update' ? 'advanced' : 'expert' };
  }
}

function inferControl(f: ConfigField): Pick<SettingMeta, 'control' | 'unit' | 'durationUnit' | 'min' | 'max' | 'step'> {
  const leaf = f.path.split('.').pop() ?? f.path;
  if (f.secret && f.type === 'map') return { control: 'secret-kv' };
  if (f.type === 'bool') return { control: 'switch' };
  if (f.type === 'list') return { control: 'ordered-list' };
  if (f.type === 'map' || f.type === 'object') return { control: 'json' };
  if (f.choices && f.choices.length > 0) {
    return { control: f.choices.length <= 4 ? 'segmented' : 'select' };
  }
  if (/ApiKeyVariable$/i.test(leaf)) return { control: 'env-var' };
  if (/(Url|Endpoint)$/i.test(leaf)) return { control: 'url' };
  if (f.type === 'int' || f.type === 'number') {
    if (/Percent$/i.test(leaf)) return { control: 'percent', min: 0, max: 100, step: 1, unit: '%' };
    if (/(Fraction|Rate)$/i.test(leaf) && !/FailureRate/i.test(leaf)) return { control: 'ratio', min: 0, max: 1, step: 0.05 };
    if (/Seconds$/i.test(leaf)) return { control: 'duration', durationUnit: 's', min: 0, step: 1 };
    if (/Minutes$/i.test(leaf)) return { control: 'duration', durationUnit: 'm', min: 0, step: 1 };
    if (/Hours$/i.test(leaf)) return { control: 'duration', durationUnit: 'h', min: 0, step: 1 };
    if (/Days$/i.test(leaf)) return { control: 'duration', durationUnit: 'd', min: 0, step: 1 };
    if (/Usd$|PerMillion$|Balance$/i.test(leaf)) return { control: 'currency', min: 0, step: 0.01, unit: 'US$' };
    if (/Bytes$/i.test(leaf)) return { control: 'bytes', min: 0, step: 1024 };
    if (/Mb$/i.test(leaf)) return { control: 'megabytes', min: 0, step: 64, unit: 'MB' };
    return { control: 'number', step: f.type === 'int' ? 1 : 'any' as unknown as number };
  }
  return { control: 'text' };
}

function humanizePath(path: string): string {
  const leaf = path.split('.').pop() ?? path;
  return leaf.replace(/([a-z0-9])([A-Z])/g, '$1 $2');
}

export function metaFor(f: ConfigField): SettingMeta {
  const inferred = inferCategoryAndGroup(f.path);
  const autoControl = inferControl(f);
  const exact = EXACT[f.path];
  const structured = STRUCTURED_PATTERNS.find((s) => s.match(f.path));

  return {
    category: exact?.category ?? structured?.category ?? inferred.category,
    group: exact?.group ?? structured?.group ?? inferred.group,
    label: exact?.label ?? humanizePath(f.path),
    description: exact?.description ?? f.description ?? undefined,
    tier: exact?.tier ?? inferred.defaultTier,
    legacy: exact?.legacy,
    control: exact?.control ?? autoControl.control,
    unit: exact?.unit ?? autoControl.unit,
    durationUnit: exact?.durationUnit ?? autoControl.durationUnit,
    min: exact?.min ?? autoControl.min,
    max: exact?.max ?? autoControl.max,
    step: exact?.step ?? autoControl.step,
    placeholder: exact?.placeholder,
    choiceLabels: exact?.choiceLabels,
    structuredEditor: exact?.structuredEditor ?? structured?.editor,
  };
}
