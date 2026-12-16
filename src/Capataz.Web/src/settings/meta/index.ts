// Display metadata of every setting: category, group, label and control. Curated entries live in one file per category.
import type { ConfigField } from '../../types';
import type {
  PartialMeta, ProviderId, SettingMeta, SettingTier, SettingsCategory, SettingsCategoryId, StructuredEditorId,
} from '../types';
import { META as execucao } from './execucao';
import { META as geral } from './geral';
import { META as integracoes } from './integracoes';
import { META as memoria } from './memoria';
import { META as orcamento } from './orcamento';
import { META as orquestracao } from './orquestracao';
import { META as provedores } from './provedores';
import { META as reparo } from './reparo';
import { META as roteamento } from './roteamento';
import { META as sistema } from './sistema';

export const SETTINGS_CATEGORIES: SettingsCategory[] = [
  { id: 'geral', title: 'Geral', subtitle: 'Perfil, porta, resposta direta, git e retomada de jobs', icon: 'sun' },
  { id: 'execucao', title: 'Execução', subtitle: 'Paralelismo, verificação e proteção de arquivos', icon: 'terminal' },
  { id: 'provedores', title: 'Provedores', subtitle: 'Gemini, OpenRouter, Ollama, OpenCode, Claude, Codex, Dsh, Copilot e Antigravity', icon: 'box' },
  { id: 'orquestracao', title: 'Agentes', subtitle: 'Planejamento, crítico revisando diffs, scout, repro e corrida', icon: 'spark' },
  { id: 'roteamento', title: 'Roteamento', subtitle: 'Ordem de preferência, advisor, overrides e workers ACP', icon: 'gitMerge' },
  { id: 'orcamento', title: 'Limites e cotas', subtitle: 'Tetos de gasto, limites do Claude, ritmo de cota e fila diferida', icon: 'chart' },
  { id: 'reparo', title: 'Reparo', subtitle: 'Tentativas de reparo, sync de dependências, loop e circuit breaker', icon: 'wrench' },
  { id: 'memoria', title: 'Memória e projetos', subtitle: 'Lições por repositório, instruções vivas e uploads de projeto', icon: 'messageSquare' },
  { id: 'integracoes', title: 'Integrações', subtitle: 'Servidores MCP, webhooks, acesso remoto e telemetria OpenTelemetry', icon: 'globe' },
  { id: 'sistema', title: 'Sistema', subtitle: 'Capacidades desta máquina, caminhos de arquivo, atualização e debug', icon: 'flask' },
];

const BY_CATEGORY: Record<SettingsCategoryId, Record<string, PartialMeta>> = {
  geral, execucao, provedores, orquestracao, roteamento, orcamento, reparo, memoria, integracoes, sistema,
};

const EXACT = new Map<string, { category: SettingsCategoryId; entry: PartialMeta }>();
for (const [category, entries] of Object.entries(BY_CATEGORY) as Array<[SettingsCategoryId, Record<string, PartialMeta>]>) {
  for (const [path, entry] of Object.entries(entries)) EXACT.set(path, { category, entry });
}

export function isCurated(path: string): boolean {
  return EXACT.has(path);
}

const STRUCTURED_PATTERNS: Array<{ match: (path: string) => boolean; category: SettingsCategoryId; editor: StructuredEditorId; group: string }> = [
  { match: (p) => /^Router\.Order(\.|$)/i.test(p), category: 'roteamento', editor: 'router-order', group: 'Ordem de Preferência dos Workers' },
  { match: (p) => /^Lead\.ByComplexity\./i.test(p), category: 'orquestracao', editor: 'lead-complexity', group: 'Lead por Complexidade' },
  { match: (p) => /^Antigravity\.Profiles\./i.test(p), category: 'provedores', editor: 'antigravity-profiles', group: 'Antigravity (agy acp)' },
  { match: (p) => /^Workers\./i.test(p), category: 'roteamento', editor: 'workers-catalog', group: 'Overrides por Worker' },
  { match: (p) => /^McpServers\./i.test(p), category: 'integracoes', editor: 'mcp-servers', group: 'Servidores MCP' },
  { match: (p) => /^AcpWorkers\./i.test(p), category: 'roteamento', editor: 'acp-workers', group: 'Workers ACP Customizados' },
  { match: (p) => /^DependencySync\.Rules$/i.test(p), category: 'reparo', editor: 'dependency-sync-rules', group: 'Correção Determinística & Sync' },
  { match: (p) => /^Notifiers$/i.test(p), category: 'integracoes', editor: 'notifiers', group: 'Notificações (Webhooks)' },
  { match: (p) => /^Usage\./i.test(p), category: 'orcamento', editor: 'usage-meters', group: 'Medidores próprios' },
];

const PROVIDER_PREFIXES: Array<[RegExp, ProviderId]> = [
  [/^ClaudeWorker\./i, 'claude'],
  [/^Codex/i, 'codex'],
  [/^Gemini\./i, 'gemini'],
  [/^Antigravity\./i, 'antigravity'],
  [/^OpenRouter\./i, 'openrouter'],
  [/^Ollama\./i, 'ollama'],
  [/^OpenCode\./i, 'opencode'],
  [/^Copilot\./i, 'copilot'],
  [/^Dsh\./i, 'dsh'],
];

const isProvidersCatalog = (path: string) => /^Providers(\.|$)/i.test(path);

function inferCategoryAndGroup(path: string): { category: SettingsCategoryId; group: string; defaultTier: SettingTier } {
  const root = path.split('.')[0];
  switch (root) {
    case 'Profile':
    case 'Port':
    case 'DirectAnswer':
    case 'GitSync':
    case 'AutoResumeInterrupted':
      return { category: 'geral', group: 'Geral', defaultTier: 'advanced' };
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
    case 'InterruptGraceSeconds':
    case 'TestGuard':
    case 'ProtectedFiles':
    case 'ValidateCommands':
    case 'VerifyEachWave':
      return { category: 'execucao', group: root === 'ProtectedFiles' ? 'Verificação & Segurança de Código' : 'Execução & Verificação', defaultTier: 'advanced' };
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
    case 'Providers':
      return { category: 'sistema', group: 'Catálogo de provedores', defaultTier: 'expert' };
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
  const curated = EXACT.get(f.path);
  const exact = curated?.entry;
  const structured = STRUCTURED_PATTERNS.find((s) => s.match(f.path));
  const catalog = isProvidersCatalog(f.path);
  const category = curated?.category ?? structured?.category ?? inferred.category;

  return {
    category,
    group: exact?.group ?? structured?.group ?? inferred.group,
    label: exact?.label ?? (catalog ? 'Catálogo de provedores (sem efeito)' : humanizePath(f.path)),
    description: exact?.description ?? f.description ?? undefined,
    tier: exact?.tier ?? inferred.defaultTier,
    legacy: exact?.legacy ?? (catalog || undefined),
    control: exact?.control ?? autoControl.control,
    unit: exact?.unit ?? autoControl.unit,
    durationUnit: exact?.durationUnit ?? autoControl.durationUnit,
    min: exact?.min ?? autoControl.min,
    max: exact?.max ?? autoControl.max,
    step: exact?.step ?? autoControl.step,
    placeholder: exact?.placeholder,
    choiceLabels: exact?.choiceLabels,
    structuredEditor: exact?.structuredEditor ?? structured?.editor,
    dependsOn: exact?.dependsOn,
    provider: exact?.provider ?? (category === 'provedores'
      ? PROVIDER_PREFIXES.find(([re]) => re.test(f.path))?.[1]
      : undefined),
  };
}
