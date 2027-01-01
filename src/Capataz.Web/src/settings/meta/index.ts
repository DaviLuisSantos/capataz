// Display metadata of every setting: category, group, label and control. Curated entries live in one file per category.
import { lang, t } from '../../i18n';
import type { ConfigField } from '../../types';
import type {
  PartialMeta, ProviderId, SettingMeta, SettingTier, SettingsCategory, SettingsCategoryId, StructuredEditorId,
} from '../types';
import { EN as enExecucao } from './en/execucao';
import { EN as enGeral } from './en/geral';
import { EN as enIntegracoes } from './en/integracoes';
import { EN as enMemoria } from './en/memoria';
import { EN as enOrcamento } from './en/orcamento';
import { EN as enOrquestracao } from './en/orquestracao';
import { EN as enProvedores } from './en/provedores';
import { EN as enReparo } from './en/reparo';
import { EN as enRoteamento, EN_KEEP_VARIABLES } from './en/roteamento';
import { EN as enSistema } from './en/sistema';
import { META as execucao } from './execucao';
import { META as geral } from './geral';
import { META as integracoes } from './integracoes';
import { META as memoria } from './memoria';
import { META as orcamento } from './orcamento';
import { META as orquestracao } from './orquestracao';
import { META as provedores } from './provedores';
import { META as reparo } from './reparo';
import { KEEP_VARIABLES, META as roteamento } from './roteamento';
import { META as sistema } from './sistema';

export const SETTINGS_CATEGORIES: SettingsCategory[] = [
  { id: 'orquestracao', title: t('common.meta.category.team'), subtitle: t('common.meta.category.teamSubtitle'), icon: 'board' },
  { id: 'provedores', title: t('common.meta.category.providers'), subtitle: t('common.meta.category.providersSubtitle'), icon: 'box' },
  { id: 'roteamento', title: t('common.meta.category.routing'), subtitle: t('common.meta.category.routingSubtitle'), icon: 'gitMerge' },
  { id: 'orcamento', title: t('common.meta.category.budget'), subtitle: t('common.meta.category.budgetSubtitle'), icon: 'chart' },
  { id: 'reparo', title: t('common.meta.category.repair'), subtitle: t('common.meta.category.repairSubtitle'), icon: 'wrench' },
  { id: 'execucao', title: t('common.meta.category.execution'), subtitle: t('common.meta.category.executionSubtitle'), icon: 'terminal' },
  { id: 'memoria', title: t('common.meta.category.memory'), subtitle: t('common.meta.category.memorySubtitle'), icon: 'messageSquare' },
  { id: 'integracoes', title: t('common.meta.category.integrations'), subtitle: t('common.meta.category.integrationsSubtitle'), icon: 'globe' },
  { id: 'geral', title: t('common.meta.category.general'), subtitle: t('common.meta.category.generalSubtitle'), icon: 'sun' },
  { id: 'sistema', title: t('common.meta.category.system'), subtitle: t('common.meta.category.systemSubtitle'), icon: 'flask' },
];

const BY_CATEGORY: Record<SettingsCategoryId, Record<string, PartialMeta>> = {
  geral, execucao, provedores, orquestracao, roteamento, orcamento, reparo, memoria, integracoes, sistema,
};

const EXACT = new Map<string, { category: SettingsCategoryId; entry: PartialMeta }>();
for (const [category, entries] of Object.entries(BY_CATEGORY) as Array<[SettingsCategoryId, Record<string, PartialMeta>]>) {
  for (const [path, entry] of Object.entries(entries)) EXACT.set(path, { category, entry });
}

/** The English texts laid over the curated entries, by the same path. */
const ENGLISH = new Map(Object.entries({
  ...enGeral, ...enExecucao, ...enProvedores, ...enOrquestracao, ...enRoteamento,
  ...enOrcamento, ...enReparo, ...enMemoria, ...enIntegracoes, ...enSistema,
}));

// Units and choice names are written in Portuguese inside the entries; those not listed read the same in both.
const WORDS = new Map<string, string>([
  ['US$', t('common.meta.unit.usd')],
  ['amostras', t('common.meta.unit.samples')],
  ['caracteres', t('common.meta.unit.characters')],
  ['chamadas', t('common.meta.unit.calls')],
  ['créditos', t('common.meta.unit.credits')],
  ['duelos', t('common.meta.unit.duels')],
  ['execuções', t('common.meta.unit.runs')],
  ['falhas', t('common.meta.unit.failures')],
  ['itens', t('common.meta.unit.items')],
  ['linhas', t('common.meta.unit.lines')],
  ['passos', t('common.meta.unit.steps')],
  ['reparos', t('common.meta.unit.repairs')],
  ['req/dia', t('common.meta.unit.requestsPerDay')],
  ['subtarefas', t('common.meta.unit.subtasks')],
  ['tentativas', t('common.meta.unit.attempts')],
  ['turnos', t('common.meta.unit.turns')],
  ['vezes', t('common.meta.unit.times')],
  ['Triagem', t('common.meta.choice.triage')],
  ['Resposta', t('common.meta.choice.answer')],
  ['Planejamento', t('common.meta.choice.plan')],
  ['Execução direta', t('common.meta.choice.direct')],
  ['Subtarefa', t('common.meta.choice.subtask')],
  ['Revisão', t('common.meta.choice.review')],
  ['Reparo', t('common.meta.choice.repair')],
  ['Automático', t('common.meta.choice.auto')],
  ['Multi-provedor', t('common.meta.choice.multi')],
  ['Somente Claude', t('common.meta.choice.claudeOnly')],
  ['Reprova', t('common.meta.choice.blocks')],
  ['Só avisa', t('common.meta.choice.warns')],
  ['Reordena', t('common.meta.choice.reorders')],
  ['Desligado', t('common.meta.choice.disabledMasculine')],
  ['Ligado', t('common.meta.choice.enabledMasculine')],
  ['Desligada', t('common.meta.choice.disabledFeminine')],
  ['Ajustada', t('common.meta.choice.fitted')],
  ['Personalizado', t('common.meta.choice.custom')],
  ['Legado', t('common.meta.choice.legacy')],
  ['Observação', t('common.meta.choice.observation')],
  ['Observação (só registra)', t('common.meta.choice.observationOnly')],
  ['Ativo', t('common.meta.choice.active')],
  ['Ativo (regras)', t('common.meta.choice.activeRules')],
  ['Híbrido (regras + modelo)', t('common.meta.choice.hybrid')],
  ['Bandit (aprende com o histórico)', t('common.meta.choice.bandit')],
  ['Baixo', t('common.meta.choice.low')],
  ['Médio', t('common.meta.choice.medium')],
  ['Alto', t('common.meta.choice.high')],
  ['Nenhum', t('common.meta.choice.none')],
  ['Mínimo', t('common.meta.choice.minimal')],
  ['Muito alto', t('common.meta.choice.xhigh')],
  ['Máximo', t('common.meta.choice.max')],
  ['Qualquer um', t('common.meta.choice.anyProvider')],
  ['Só quem não treina', t('common.meta.choice.noTraining')],
  ['Só local', t('common.meta.choice.localOnly')],
]);

const word = (s: string | undefined) => (s === undefined ? undefined : WORDS.get(s) ?? s);
const words = (labels: Record<string, string> | undefined) =>
  labels && Object.fromEntries(Object.entries(labels).map(([value, label]) => [value, WORDS.get(label) ?? label]));

export function isCurated(path: string): boolean {
  return EXACT.has(path);
}

const STRUCTURED_PATTERNS: Array<{ match: (path: string) => boolean; category: SettingsCategoryId; editor: StructuredEditorId; group: string }> = [
  { match: (p) => /^Router\.Order(\.|$)/i.test(p), category: 'roteamento', editor: 'router-order', group: t('common.meta.group.routerOrder') },
  { match: (p) => /^Lead\.ByComplexity\./i.test(p), category: 'orquestracao', editor: 'lead-complexity', group: t('common.meta.group.leadComplexity') },
  { match: (p) => /^Antigravity\.Profiles\./i.test(p), category: 'provedores', editor: 'antigravity-profiles', group: 'Antigravity (agy acp)' },
  { match: (p) => /^Workers\./i.test(p), category: 'roteamento', editor: 'workers-catalog', group: t('common.meta.group.workerOverrides') },
  { match: (p) => /^McpServers\./i.test(p), category: 'integracoes', editor: 'mcp-servers', group: t('common.meta.group.mcpServers') },
  { match: (p) => /^AcpWorkers\./i.test(p), category: 'roteamento', editor: 'acp-workers', group: t('common.meta.group.acpWorkers') },
  { match: (p) => /^DependencySync\.Rules$/i.test(p), category: 'reparo', editor: 'dependency-sync-rules', group: t('common.meta.group.dependencySync') },
  { match: (p) => /^Notifiers$/i.test(p), category: 'integracoes', editor: 'notifiers', group: t('common.meta.group.notifiers') },
  { match: (p) => /^Usage\./i.test(p), category: 'orcamento', editor: 'usage-meters', group: t('common.meta.group.usageMeters') },
];

const PROVIDER_PREFIXES: Array<[RegExp, ProviderId]> = [
  [/^ClaudeWorker\./i, 'claude'],
  [/^Codex/i, 'codex'],
  [/^Anthropic\./i, 'anthropic'],
  [/^Gemini\./i, 'gemini'],
  [/^Antigravity\./i, 'antigravity'],
  [/^OpenRouter\./i, 'openrouter'],
  [/^Ollama\./i, 'ollama'],
  [/^OpenCode\./i, 'opencode'],
  [/^FreeHttp\./i, 'openrouter'],
  [/^Copilot\./i, 'copilot'],
  [/^Dsh\./i, 'dsh'],
  [/^OpenAiCompatible\.groq\./i, 'groq'],
  [/^OpenAiCompatible\.cerebras\./i, 'cerebras'],
  [/^OpenAiCompatible\.nvidia\./i, 'nvidia'],
];

const COMPATIBLE_GROUPS: Record<string, string> = { groq: 'Groq', cerebras: 'Cerebras', nvidia: 'NVIDIA NIM' };

const isProvidersCatalog = (path: string) => /^Providers(\.|$)/i.test(path);

function inferCategoryAndGroup(path: string): { category: SettingsCategoryId; group: string; defaultTier: SettingTier } {
  const root = path.split('.')[0];
  // The presets of OpenAiCompatible are providers of their own; the entries the user adds stay in System.
  const compatible = /^OpenAiCompatible\.(groq|cerebras|nvidia)(\.|$)/i.exec(path);
  if (compatible) {
    return { category: 'provedores', group: COMPATIBLE_GROUPS[compatible[1].toLowerCase()], defaultTier: 'advanced' };
  }
  switch (root) {
    case 'Profile':
    case 'Port':
    case 'DirectAnswer':
    case 'GitSync':
    case 'AutoResumeInterrupted':
      return { category: 'geral', group: t('common.meta.group.general'), defaultTier: 'advanced' };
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
    case 'RepoStandards':
    case 'Hooks':
    case 'BrowserChecks':
    case 'Sandbox':
      return { category: 'execucao', group: root === 'ProtectedFiles' ? t('common.meta.group.codeSafety') : t('common.meta.group.execution'), defaultTier: 'advanced' };
    case 'Anthropic':
    case 'Gemini':
    case 'OpenRouter':
    case 'Ollama':
    case 'OpenCode':
    case 'FreeHttp':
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
    case 'Swarm':
    case 'Race':
      return { category: 'orquestracao', group: root, defaultTier: 'advanced' };
    case 'Router':
      if (/^Router\.(WarnAtPercent|AvoidAtPercent|QuotaPacing|PaceCeilingPercent|MinRemainingPercent|PreferIdleSubscription)$/i.test(path)) {
        return { category: 'orcamento', group: t('common.meta.group.pacing'), defaultTier: 'advanced' };
      }
      if (/^Router\.(Bandit|Multidimensional)\./i.test(path)) {
        return { category: 'roteamento', group: t('common.meta.group.multidimensional'), defaultTier: 'expert' };
      }
      return { category: 'roteamento', group: t('common.meta.group.smartRouter'), defaultTier: 'advanced' };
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
    case 'Privacy':
      return { category: 'memoria', group: root === 'Privacy' ? root : root === 'Memory' ? t('common.meta.group.repoMemory') : t('common.meta.group.workspaces'), defaultTier: 'advanced' };
    case 'McpServers':
    case 'Notifiers':
    case 'Remote':
    case 'Telemetry':
    case 'Backup':
    case 'GitHubLoop':
    case 'A2A':
      return { category: 'integracoes', group: root, defaultTier: 'advanced' };
    case 'Providers':
      return { category: 'sistema', group: t('common.meta.group.providersCatalog'), defaultTier: 'expert' };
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

const KEEP_VARIABLES_PATH = /^(Workers\.[^.]+\.Command|AcpWorkers\.[^.]+)\.KeepVariables$/i;

export function metaFor(f: ConfigField): SettingMeta {
  const inferred = inferCategoryAndGroup(f.path);
  const autoControl = inferControl(f);
  const curated = EXACT.get(f.path);
  const keep = KEEP_VARIABLES_PATH.test(f.path);
  const exact = curated?.entry ?? (keep ? KEEP_VARIABLES : undefined);
  const english: { label?: string; description?: string; group?: string } | undefined =
    lang === 'en' ? ENGLISH.get(f.path) ?? (keep ? EN_KEEP_VARIABLES : undefined) : undefined;
  const structured = STRUCTURED_PATTERNS.find((s) => s.match(f.path));
  const catalog = isProvidersCatalog(f.path);
  const category = curated?.category ?? structured?.category ?? inferred.category;

  return {
    category,
    group: english?.group ?? exact?.group ?? structured?.group ?? inferred.group,
    label: english?.label ?? exact?.label ?? (catalog ? t('common.meta.providersCatalogLabel') : humanizePath(f.path)),
    description: english?.description ?? exact?.description ?? f.description ?? undefined,
    tier: exact?.tier ?? inferred.defaultTier,
    legacy: exact?.legacy ?? (catalog || undefined),
    control: exact?.control ?? autoControl.control,
    unit: word(exact?.unit ?? autoControl.unit),
    durationUnit: exact?.durationUnit ?? autoControl.durationUnit,
    min: exact?.min ?? autoControl.min,
    max: exact?.max ?? autoControl.max,
    step: exact?.step ?? autoControl.step,
    placeholder: exact?.placeholder,
    choiceLabels: words(exact?.choiceLabels),
    structuredEditor: exact?.structuredEditor ?? structured?.editor,
    dependsOn: exact?.dependsOn,
    provider: exact?.provider ?? (category === 'provedores'
      ? PROVIDER_PREFIXES.find(([re]) => re.test(f.path))?.[1]
      : undefined),
  };
}
