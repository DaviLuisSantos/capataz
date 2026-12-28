import type { ConfigField } from '../types';

export type SettingsCategoryId = 'geral' | 'execucao' | 'provedores' | 'orquestracao' | 'roteamento'
  | 'orcamento' | 'reparo' | 'memoria' | 'integracoes' | 'sistema';

export type SettingsMode = 'basic' | 'advanced';
export type BasicPageId = 'equipe' | 'provedores' | 'geral';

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
  | 'usage-meters';

export interface SettingsCategory { id: SettingsCategoryId; title: string; subtitle: string; icon: string }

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
  /** The setting only matters while `path` holds `equals` (absent = true). */
  dependsOn?: { path: string; equals?: unknown };
  /** The setting is shown in this provider's detail view. */
  provider?: ProviderId;
}

export type PartialMeta = Partial<Omit<SettingMeta, 'category'>>;

export type ProviderId = 'claude' | 'codex' | 'gemini' | 'antigravity' | 'openrouter' | 'ollama' | 'opencode' | 'copilot' | 'dsh'
  | 'groq' | 'cerebras' | 'nvidia' | 'anthropic';

export type PendingChange = { kind: 'set'; value: unknown } | { kind: 'remove' };

export type FilterMode = 'all' | 'modified' | 'pending';

export type ApplyPhase = 'idle' | 'saving' | 'restarting' | 'waiting' | 'failed';

export interface FieldItem { f: ConfigField; meta: SettingMeta }

export interface GroupView { name: string; essential: FieldItem[]; more: FieldItem[] }
