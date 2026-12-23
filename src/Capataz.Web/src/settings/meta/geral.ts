import type { PartialMeta } from '../types';

export const META: Record<string, PartialMeta> = {
  'Profile': {
    group: 'Perfil & Concorrência', tier: 'essential', control: 'segmented',
    label: 'Perfil de execução',
    description: 'Define se o sistema usa vários provedores ou foca em um único provedor (auto detecta quantos workers estão ativos).',
    choiceLabels: { auto: 'Automático', multi: 'Multi-provedor', 'claude-only': 'Somente Claude' },
  },
  'Port': {
    group: 'Perfil & Concorrência', tier: 'essential', control: 'number',
    label: 'Porta local do servidor',
    description: 'Porta loopback onde a interface web e a API escutam.',
    min: 1024, max: 65535, step: 1, unit: 'TCP',
  },
  'DirectAnswer': {
    group: 'Fluxo de Trabalho & Git', tier: 'essential', control: 'switch',
    label: 'Permitir resposta direta',
    description: 'Permite responder perguntas simples diretamente sem abrir pipeline completo.',
  },
  'GitSync': {
    group: 'Fluxo de Trabalho & Git', tier: 'essential', control: 'switch',
    label: 'Executar pull/push simples no servidor',
    description: 'Pedidos que só pedem git pull ou push são executados diretamente na branch atual.',
  },
  'AutoResumeInterrupted': {
    group: 'Fluxo de Trabalho & Git', tier: 'essential', control: 'switch',
    label: 'Retomar jobs interrompidos ao reiniciar',
    description: 'Retoma automaticamente jobs que estavam em andamento quando o servidor foi fechado.',
  },
  'PlainFolders.Enabled': {
    group: 'Pastas sem git', tier: 'advanced', control: 'switch',
    label: 'Aceitar pastas sem git',
    description: 'Permite jobs em uma pasta que não é um repositório git; o histórico dela fica no diretório de dados.',
  },
  'PlainFolders.MaxFiles': {
    group: 'Pastas sem git', tier: 'advanced', control: 'number',
    label: 'Máximo de arquivos da pasta',
    description: 'Uma pasta com mais arquivos que isso não é adotada.',
    min: 1, step: 1000,
  },
  'PlainFolders.MaxTrackedFileMb': {
    group: 'Pastas sem git', tier: 'advanced', control: 'number',
    label: 'Maior arquivo no histórico',
    description: 'Arquivos acima deste tamanho ficam fora do histórico da pasta.',
    min: 1, step: 1, unit: 'MB',
  },
  'PlainFolders.MaxCopiedFileMb': {
    group: 'Pastas sem git', tier: 'advanced', control: 'number',
    label: 'Maior arquivo copiado para o worker',
    description: 'Dos arquivos fora do histórico, o worker recebe uma cópia até este tamanho. Acima dele, recebe um link para o arquivo original.',
    min: 0, step: 50, unit: 'MB',
  },
};
