// The server writes some reasons and messages in English (job failures, merges) and others in Portuguese
// (configuration checks): show them in the language of the interface, with what to do next.
import { t, type Key } from './i18n';
import type { UsageAmount, UsageEntry } from './types';

export interface ServerText { text: string; next?: string }

const known = (key: Key, next?: Key): ServerText => (next ? { text: t(key), next: t(next) } : { text: t(key) });

const voiceless = (missing: string) => `narration cannot be made: this machine is missing ${missing}. `
  + 'Run: pip install kokoro-onnx soundfile (or point HYPERFRAMES_PYTHON at a venv python that has them)';

const FIXED = new Map<string, ServerText>([
  ['needs_human', known('common.serverText.needsHuman', 'common.serverText.needsHumanNext')],
  ['job failed', known('common.serverText.jobFailed')],
  // JobRunner.BaseInstallFailed: the base is broken, not the diff.
  ['the base commit already fails the dependency install',
    known('common.serverText.baseInstallFailed', 'common.serverText.baseInstallFailedNext')],
  // JobRunner.BaseTestsFail: the tests were broken before the job touched anything.
  ['the same tests already fail at the base commit',
    known('common.serverText.baseTestsFail', 'common.serverText.baseTestsFailNext')],
  // WorkerFailures.ClaudeLoginExpired: only the user can sign in again.
  ['The Claude login expired. Run /login in the Claude CLI to sign in again, then retry.',
    known('common.serverText.claudeLogin', 'common.serverText.claudeLoginNext')],
  // NarrationVoice.Message: only the user can install the voice.
  [voiceless('the Python packages kokoro-onnx and soundfile'), known('common.serverText.voicePackages', 'common.serverText.voiceNext')],
  [voiceless('Python 3 with the packages kokoro-onnx and soundfile'), known('common.serverText.voicePython', 'common.serverText.voiceNext')],
  ['unknown error', known('common.serverText.unknownError')],
  // The detail of a job that stopped for the user (JobFailed.Detail).
  ['integration tests failed and could not be repaired',
    known('job.failure.testsFailed')],
  ['checks failed and could not be repaired',
    known('job.failure.checksFailed')],
  ['the final render failed and could not be repaired',
    known('job.failure.renderFailed')],
  ['review findings could not be repaired',
    known('job.failure.review')],
  ['text review findings could not be repaired',
    known('job.failure.textReview')],
  ['visual review findings could not be repaired',
    known('job.failure.visualReview')],
  ['a branch falha nos próprios testes (os testes restaurados pela proteção passaram)',
    known('job.failure.ownTests')],
  // Why the automatic merge held back (JobAutoMerger): these come without the final period.
  ['nothing was tested', known('common.serverText.merge.nothingTested')],
  ['the text was not verified', known('common.serverText.merge.textUnverified')],
  ['the GitHub loop started this job', known('common.serverText.merge.githubLoop')],
  ['the delivery is partial', known('common.serverText.merge.partialDelivery')],
  ['a worker hit the step limit', known('common.serverText.merge.stepLimit')],
  // Configuration checks (ConfigSchema).
  ['Caminho vazio.', known('common.serverText.config.emptyPath')],
  ['Campo desconhecido.', known('common.serverText.config.unknownField')],
  ['Esperado verdadeiro ou falso.', known('common.serverText.config.expectedBool')],
  ['Esperado número inteiro.', known('common.serverText.config.expectedInteger')],
  ['Esperado número.', known('common.serverText.config.expectedNumber')],
  ['Esperado texto.', known('common.serverText.config.expectedText')],
  ['Esperado objeto.', known('common.serverText.config.expectedObject')],
  ['Esperado lista.', known('common.serverText.config.expectedList')],
  ['A lista não aceita itens vazios.', known('common.serverText.config.emptyItem')],
  // Usage windows, balances and notes (UsageCatalog, CodexUsage).
  ['5 horas', known('common.serverText.usage.hours5')],
  ['Semana', known('common.serverText.usage.week')],
  ['Hoje', known('common.serverText.usage.today')],
  ['Limite da chave', known('common.serverText.usage.keyLimit')],
  ['Orçamento do mês', known('common.serverText.usage.monthBudget')],
  ['Gasto no mês', known('common.serverText.usage.monthSpend')],
  ['Principal', known('common.serverText.usage.primary')],
  ['Secundária', known('common.serverText.usage.secondary')],
  ['Total API (pago por uso)', known('common.serverText.usage.totalApi')],
  ['Não foi possível ler o orçamento.', known('common.serverText.usage.budgetError')],
  ['Não foi possível ler o limite da chave do OpenRouter.', known('common.serverText.usage.keyError')],
  ['Não foi possível ler o saldo do DeepSeek.', known('common.serverText.usage.balanceError')],
  ['1 dia', known('common.serverText.usage.day')],
  ['1 hora', known('common.serverText.usage.hour')],
]);

/** Messages with variable parts: the named groups fill the text. The first that matches wins. */
const PATTERNS: Array<[RegExp, Key, Key?]> = [
  // PrivacyRules. What comes before says which step was refused.
  [/privacy: '(?<name>[^']+)' may not receive this repository \(level (?<level>[\w-]+)\)/, 'common.serverText.privacy.level',
    'common.serverText.privacy.next'],
  [/privacy: '(?<name>[^']+)' is not in the provider list of this repository/, 'common.serverText.privacy.list', 'common.serverText.privacy.next'],
  // BranchMerger. The final period is optional: "Not merged: ..." is split off with it.
  [/^The repository is on a detached HEAD; check out a branch first\.?$/, 'common.serverText.merge.detached'],
  [/^(?<branch>\S+) was already merged into (?<current>\S+) \((?<commit>\w+)\); nothing was changed\.?$/,
    'common.serverText.merge.alreadyMerged'],
  [/^The working tree of '(?<current>.*)' has uncommitted changes; commit or stash them first\.?$/,
    'common.serverText.merge.dirty', 'common.serverText.merge.dirtyNext'],
  [/^'(?<current>.*)' is not where this job started: it has new commits, or earlier work of the thread is not merged\.?$/,
    'common.serverText.merge.moved'],
  [/^Merged (?<branch>\S+) into (?<current>\S+)\. Your uncommitted changes were left uncommitted\.?$/,
    'common.serverText.merge.mergedKeepingChanges'],
  [/^Merged (?<branch>\S+) into (?<current>\S+?)\.?$/, 'common.serverText.merge.merged'],
  // "Nothing was changed." is left out when a file of the user kept another name.
  [/^Merging (?<branch>\S+) into (?<current>\S+) conflicts in: (?<files>.*?)\. The job changed the same lines as your uncommitted changes: commit them and merge again\.?(?<unchanged> Nothing was changed\.?)?$/s,
    'common.serverText.merge.conflictUncommitted'],
  [/^Merging (?<branch>\S+) into (?<current>\S+) conflicts in: (?<files>.*?)\.?(?<unchanged> Nothing was changed\.?)?$/s,
    'common.serverText.merge.conflict'],
  [/^Merging (?<branch>\S+) cannot replace: (?<files>.*?)\. Another program has it open: close it and merge again\.?(?<unchanged> Nothing was changed\.?)?$/s,
    'common.serverText.merge.locked'],
  [/^This job started from uncommitted changes, so it was tested together with them; merge it yourself\.?$/,
    'common.serverText.merge.startedUncommitted'],
  [/^'(?<current>.*)' has unresolved conflicts; finish or abort that merge first\.?$/, 'common.serverText.merge.unresolved'],
  [/^(?<current>\S+) already has the work of (?<branch>\S+?)\.?$/, 'common.serverText.merge.alreadyHasWork'],
  // FolderAdoption.Refusal: a folder without git that cannot be used.
  [/^'(?<folder>.*)' is the root of a drive\.$/, 'common.serverText.folder.driveRoot'],
  [/^'(?<folder>.*)' is the user's profile folder\.$/, 'common.serverText.folder.profile'],
  [/^'(?<folder>.*)' is a standard folder of the user's profile\.$/, 'common.serverText.folder.standard'],
  [/^'(?<folder>.*)' has more than (?<max>\d+) files \(PlainFolders:MaxFiles\)\.$/, 'common.serverText.folder.tooManyFiles'],
  [/^'(?<folder>.*)' does not exist\.$/, 'common.serverText.folder.missing'],
  [/^'(?<folder>.*)' is not a git repository and PlainFolders:Enabled is off\.$/, 'common.serverText.folder.disabled'],
  // JobRequestValidator: a request on a folder without git that did not accept it, or with the setting off.
  [/^'(?<folder>.*)' is not a git repository\. To work on a folder without git, send adoptFolder: true with PlainFolders:Enabled on\.$/,
    'common.serverText.folder.notRepo'],
  // Details of a job that stopped for the user (IntegrationMerger, IntegrationVerifier, lead selection).
  [/^merge of (?<branch>\S+) conflicted and could not be repaired$/, 'job.failure.mergeConflict'],
  [/^o reparo desfez a mudança do worker em (?<files>.*)$/s, 'job.failure.undone'],
  [/^no lead with quota left: (?<error>.*)$/s, 'job.failure.noQuota'],
  // JobChain: a job that did not start because of the one it waited for.
  [/^not started: job (?<id>\S+) was cancelled$/, 'job.failure.waitCancelled'],
  [/^not started: job (?<id>\S+) was discarded$/, 'job.failure.waitDiscarded'],
  [/^not started: job (?<id>\S+) completed without verification$/, 'job.failure.waitUnverified'],
  [/^not started: job (?<id>\S+) delivered only part of its plan$/, 'job.failure.waitPartial'],
  // ConfigSchema.
  [/^Valor inválido; opções: (?<options>.*)\.$/s, 'common.serverText.config.invalidChoice'],
];

/** Parts of `GET /usage` with variable text. Order matters: the most specific first. */
const USAGE: Array<[RegExp, Key]> = [
  [/^(?<n>\d+) dias$/, 'common.serverText.usage.days'],
  [/^(?<n>\d+) horas$/, 'common.serverText.usage.hours'],
  [/^(?<name>.+) \(pago por uso\)$/, 'common.serverText.usage.payPerUse'],
  [/^Não foi possível ler o uso de (?<name>.+)\.$/, 'common.serverText.usage.readError'],
  [/^(?<detail>.+) · bloqueado$/, 'common.serverText.usage.blocked'],
  [/^(?<detail>.+) · 1 chamada$/, 'common.serverText.usage.withCall'],
  [/^(?<detail>.+) · (?<n>[\d.]+) chamadas$/, 'common.serverText.usage.withCalls'],
  [/^(?<used>.+) de (?<limit>.+) pedidos$/, 'common.serverText.usage.requests'],
  [/^(?<available>[\d.]+) de 1 modelo livre$/, 'common.serverText.usage.freeModel'],
  [/^(?<available>[\d.]+) de (?<total>[\d.]+) modelos livres$/, 'common.serverText.usage.freeModels'],
  [/^Esgotados hoje: (?<models>.+)$/, 'common.serverText.usage.exhaustedToday'],
  [/^(?<used>US\$ [\d.,]+) de (?<limit>US\$ [\d.,]+)$/, 'common.serverText.usage.of'],
  [/^(?<amount>US\$ [\d.,]+) gastos no mês \(1 chamada\), sem limite definido\.$/, 'common.serverText.usage.spentNoLimitCall'],
  [/^(?<amount>US\$ [\d.,]+) gastos no mês \((?<calls>[\d.]+) chamadas\), sem limite definido\.$/, 'common.serverText.usage.spentNoLimitCalls'],
  [/^(?<amount>US\$ [\d.,]+) gastos no mês, sem limite definido\.$/, 'common.serverText.usage.spentNoLimit'],
];

function usageText(s: string): string {
  const fixed = FIXED.get(s);
  if (fixed) return fixed.text;
  for (const [pattern, key] of USAGE) {
    const found = pattern.exec(s)?.groups;
    if (!found) continue;
    const vars = { ...found };
    if (vars.detail) vars.detail = usageText(vars.detail);
    return t(key, vars);
  }
  // "Semana (Fable)", "Hoje (model)": only the window name is the server's.
  const scoped = /^(Semana|Hoje|5 horas) \((.*)\)$/.exec(s);
  return scoped ? t('common.serverText.usage.scoped', { window: usageText(scoped[1]), scope: scoped[2] }) : s;
}

/** An entry of `GET /usage` with the texts the server wrote in the language of the interface. */
export function usageEntry(e: UsageEntry): UsageEntry {
  const maybe = (s: string | null | undefined) => (s ? usageText(s) : s);
  const amount = (a: UsageAmount) => ({ ...a, label: usageText(a.label) });
  return {
    ...e,
    name: usageText(e.name),
    error: maybe(e.error),
    note: maybe(e.note),
    windows: (e.windows ?? []).map((w) => ({ ...w, label: usageText(w.label), detail: maybe(w.detail) })),
    balance: e.balance && amount(e.balance),
    breakdown: (e.breakdown ?? []).map(amount),
  };
}

const stopped = (s: string) => (/[.!?…]$/.test(s) ? s : s + '.');

/** A server reason on one line, with what to do next. */
export function serverLine(raw: string | null | undefined): string {
  const { text, next } = serverText(raw);
  return next ? `${stopped(text)} ${next}` : text;
}

// How BranchMerger ends the answer of a merge that renamed files or folders of the user.
const RENAMED = /^(?<said>.*?)(?: What was there was kept as (?<kept>.*?)\.?)?(?: These could not get their name back: (?<failed>.*?)\.?)?$/s;

/** What a merge says of the files of the user it renamed; empty when it renamed none. */
export function renamedNotice(raw: string | null | undefined): string {
  const { kept, failed } = RENAMED.exec(raw || '')?.groups ?? {};
  return [
    kept && t('common.serverText.merge.kept', { files: kept }),
    failed && t('common.serverText.merge.nameNotBack', { files: failed }),
  ].filter(Boolean).join(' ');
}

/** Known server texts translated; anything else comes back as it was, without `next`. */
export function serverText(raw: string | null | undefined): ServerText {
  const s = raw || '';

  // JobChain: what follows is the reason of the other job, which may be any of the ones below.
  const waited = /^not started: job (\S+) failed(?:: (.*))?$/s.exec(s);
  if (waited) {
    const reason = waited[2] ? stopped(serverText(waited[2]).text) : '';
    return { text: t('job.failure.waitFailed', { id: waited[1], reason }).trim() };
  }

  const notice = renamedNotice(s);
  if (notice) {
    const inner = serverText(RENAMED.exec(s)?.groups?.said);
    return { ...inner, text: inner.text ? `${stopped(inner.text)} ${notice}` : notice };
  }

  const done = /^(.*); completed: \[([^\]]*)\]$/s.exec(s);
  if (done) {
    const inner = serverText(done[1]);
    return done[2]
      ? { ...inner, text: t('common.serverText.completed', { reason: stopped(inner.text), list: done[2] }) }
      : inner;
  }

  const fixed = FIXED.get(s);
  if (fixed) return { ...fixed };

  for (const [pattern, key, next] of PATTERNS) {
    const found = pattern.exec(s);
    if (!found) continue;
    const text = t(key, found.groups) + (found.groups?.unchanged ? ` ${t('common.serverText.merge.unchanged')}` : '');
    return next ? { text, next: t(next) } : { text };
  }

  const held = /^Not merged: (.*?)\.?$/s.exec(s);
  if (held) {
    const inner = serverText(held[1]);
    return { ...inner, text: t('common.serverText.notMerged', { reason: stopped(inner.text) }) };
  }

  const sub = /^subtask (\S+) failed: (.*)$/s.exec(s);
  if (sub) {
    const inner = serverText(sub[2]);
    return { ...inner, text: t('common.serverText.subtaskFailed', { id: sub[1], reason: inner.text }) };
  }

  // A list item the configuration refused: "Item <value>: <problem>".
  const item = /^Item (.*?): ((?:Esperado|Valor inválido|A lista|Item ).*)$/s.exec(s);
  if (item) return { text: t('common.serverText.config.item', { item: item[1], problem: serverText(item[2]).text }) };

  return { text: s };
}
