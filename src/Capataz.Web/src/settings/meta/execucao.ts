import type { PartialMeta } from '../types';

export const META: Record<string, PartialMeta> = {
  'MaxConcurrency': {
    group: 'Perfil & Concorrência', tier: 'essential', control: 'number',
    label: 'Workers simultâneos (teto)',
    description: 'Máximo de subtasks e workers executando ao mesmo tempo.',
    min: 1, max: 64, step: 1, unit: 'workers',
  },
  'AutoConcurrency': {
    group: 'Perfil & Concorrência', tier: 'essential', control: 'switch',
    label: 'Ajustar concorrência pela RAM livre',
    description: 'Limita automaticamente o paralelismo conforme a memória disponível na máquina.',
  },
  'MaxConcurrentVerifications': {
    group: 'Perfil & Concorrência', tier: 'advanced', control: 'number',
    label: 'Verificações simultâneas',
    description: 'Builds/testes rodando ao mesmo tempo (0 = sem limite).',
    min: 0, max: 32, step: 1, unit: 'builds',
  },
  'ConcurrencyRecheckSeconds': {
    group: 'Perfil & Concorrência', tier: 'advanced', control: 'duration', durationUnit: 's',
    dependsOn: { path: 'AutoConcurrency' },
    label: 'Intervalo de recálculo da RAM',
    description: 'De quanto em quanto tempo recalcular o limite de concorrência (0 = só na inicialização).',
    min: 0, step: 5,
  },
  'ConcurrencyReserveMb': {
    group: 'Perfil & Concorrência', tier: 'advanced', control: 'megabytes',
    dependsOn: { path: 'AutoConcurrency' },
    label: 'RAM reservada ao sistema',
    description: 'Memória livre mantida para o sistema operacional ao calcular a concorrência.',
    min: 256, step: 256,
  },
  'ConcurrencyPerWorkerMb': {
    group: 'Perfil & Concorrência', tier: 'advanced', control: 'megabytes',
    dependsOn: { path: 'AutoConcurrency' },
    label: 'RAM estimada por worker',
    description: 'Memória assumida para cada worker paralelo ao calcular o teto automático.',
    min: 256, step: 256,
  },
  'ReuseQuestionWorktree': {
    group: 'Fluxo de Trabalho & Git', tier: 'advanced', control: 'switch',
    label: 'Reusar worktree para perguntas',
    description: 'Mantém uma worktree dedicada por repositório para perguntas de leitura.',
  },
  'SubtaskTimeoutSeconds': {
    group: 'Fluxo de Trabalho & Git', tier: 'advanced', control: 'duration', durationUnit: 's',
    label: 'Timeout padrão de subtask',
    description: 'Tempo limite rígido para uma execução de worker.',
    min: 30, step: 30,
  },
  'InterruptGraceSeconds': {
    group: 'Fluxo de Trabalho & Git', tier: 'advanced', control: 'duration', durationUnit: 's',
    label: 'Tolerância ao interromper processo',
    description: 'Segundos aguardando um worker encerrar após interrupção antes de forçar kill (0 = imediato).',
    min: 0, max: 60, step: 1,
  },
  'ContextMaxChars': {
    group: 'Fluxo de Trabalho & Git', tier: 'advanced', control: 'number',
    label: 'Limite de histórico em continuações',
    description: 'Tamanho máximo em caracteres da conversa anterior enviada aos workers.',
    min: 2000, step: 2000, unit: 'chars',
  },
  'Mergiraf': {
    group: 'Fluxo de Trabalho & Git', tier: 'advanced', control: 'text',
    label: 'Resolução de conflitos de merge',
    description: 'Programa que resolve conflitos de merge: "auto" procura o mergiraf no PATH, um caminho usa esse executável, vazio desliga.',
    placeholder: 'auto',
  },
  'TestGuard': {
    group: 'Verificação & Segurança de Código', tier: 'essential', control: 'switch',
    label: 'Proteger testes existentes',
    description: 'Restaura testes existentes adulterados por workers e sinaliza asserções puladas ou removidas.',
  },
  'VerifyEachWave': {
    group: 'Verificação & Segurança de Código', tier: 'essential', control: 'switch',
    label: 'Verificar build a cada onda do plano',
    description: 'Faz merge e compila ao fim de cada onda antes de iniciar a próxima.',
  },
  'FastGate': {
    group: 'Verificação & Segurança de Código', tier: 'essential', control: 'switch',
    label: 'Executar gate rápido antes da suíte completa',
    description: 'Roda compilação/verificação rápida antes de rodar todos os testes.',
  },
  'ValidateCommands': {
    group: 'Verificação & Segurança de Código', tier: 'advanced', control: 'switch',
    label: 'Validar build e teste antes do plano',
    description: 'Verifica se o executável de teste/build existe antes de gastar tokens no planejamento.',
  },
  'WarmPool': {
    group: 'Verificação & Segurança de Código', tier: 'advanced', control: 'switch',
    label: 'Pool aquecido de worktrees de verificação',
    description: 'Mantém worktrees prontas para reutilização entre verificações.',
  },
  'PrewarmOnPlan': {
    group: 'Verificação & Segurança de Código', tier: 'advanced', control: 'switch',
    label: 'Pré-aquecer verificação durante planejamento',
    description: 'Prepara a worktree de verificação em paralelo enquanto o Lead ainda planeja.',
  },
  'DotnetSharedRestore': {
    group: 'Verificação & Segurança de Código', tier: 'advanced', control: 'switch',
    label: '.NET: compartilhar restore entre verificações',
    description: 'Executa dotnet restore uma vez e passa --no-restore nas verificações seguintes.',
  },
  'DotnetSlotArtifacts': {
    group: 'Verificação & Segurança de Código', tier: 'advanced', control: 'switch',
    dependsOn: { path: 'WarmPool' },
    label: '.NET: isolar saídas de build por worktree',
    description: 'Cada worktree do pool aquecido compila numa pasta de saída própria.',
  },
  'ProtectedFiles.Ci': {
    group: 'Verificação & Segurança de Código', tier: 'essential', control: 'switch',
    label: 'Proteger arquivos de CI/CD',
    description: 'Bloqueia alterações em workflows (.github/workflows, .gitlab-ci, etc.) salvo se o pedido citar CI.',
  },
  'ProtectedFiles.Lockfiles': {
    group: 'Verificação & Segurança de Código', tier: 'essential', control: 'switch',
    label: 'Proteger lockfiles sem alteração de manifesto',
    description: 'Sinaliza alterações em package-lock.json, pnpm-lock.yaml, Cargo.lock etc. sem mudança de manifesto.',
  },
  'VerifyOnlyAtEnd': {
    group: 'Verificação & Segurança de Código', tier: 'essential', control: 'switch',
    label: 'Verificar apenas na integração final',
    description: 'Pula build/verify de cada subtask e onda; roda uma única verificação na integração final.',
  },
  'FocusedIntegration': {
    group: 'Verificação & Segurança de Código', tier: 'essential', control: 'switch',
    label: 'Integração focada no diff',
    description: 'Na integração final, roda apenas os testes impactados pelas alterações (BaseCommit..commit).',
  },
  'FocusedIntegrationFallbackToFull': {
    group: 'Verificação & Segurança de Código', tier: 'advanced', control: 'switch',
    label: 'Fallback para suíte completa se nenhum teste bater',
    description: 'Se a integração focada não encontrar testes para o diff: false = aceita compilação limpa; true = roda todos os testes.',
  },
};
