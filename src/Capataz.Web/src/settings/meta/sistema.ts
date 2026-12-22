import type { PartialMeta } from '../types';

export const META: Record<string, PartialMeta> = {
  'Update.Repository': { group: 'Atualização do Capataz', tier: 'advanced', control: 'text', label: 'Pasta do código-fonte', description: 'Cópia do repositório usada para publicar uma nova versão; vazio usa o último destino ou o repositório de origem.' },
  'Update.InstallDirectory': { group: 'Atualização do Capataz', tier: 'advanced', control: 'text', label: 'Pasta de instalação', description: 'Pasta onde a nova versão é instalada; vazio usa a pasta padrão do usuário.' },
  'Update.Channel': { group: 'Atualização do Capataz', tier: 'essential', control: 'select', label: 'Canal de versões', description: 'stable segue só versões estáveis; beta segue também as pré-lançamentos.' },
  'Update.Check': { group: 'Atualização do Capataz', tier: 'essential', control: 'switch', label: 'Avisar de versão nova', description: 'O servidor procura uma versão mais nova a cada 12 horas e avisa; nunca atualiza sozinho.' },
  'Golden.AlertDropPoints': { group: 'Testes e depuração', tier: 'expert', control: 'percent', label: 'Alerta de queda de qualidade', description: 'Queda na taxa de aprovação das tarefas de referência, em pontos percentuais, a partir da qual o relatório alerta.', min: 1, max: 100, step: 1 },
  'Artifacts.MaxFileMb': { group: 'Artefatos', tier: 'advanced', control: 'megabytes', unit: 'MB', min: 0, step: 64, label: 'Tamanho máximo por arquivo', description: 'Maior arquivo que um job pode guardar como artefato.' },
  'Artifacts.MaxJobMb': { group: 'Artefatos', tier: 'advanced', control: 'megabytes', unit: 'MB', min: 0, step: 64, label: 'Máximo por job', description: 'Total de artefatos que um único job pode guardar.' },
  'Artifacts.MaxTotalGb': { group: 'Artefatos', tier: 'advanced', control: 'number', unit: 'GB', min: 0, step: 1, label: 'Máximo do armazenamento', description: 'Total ocupado por todos os artefatos guardados.' },
  'Artifacts.KeepIntermediateDays': { group: 'Artefatos', tier: 'advanced', control: 'duration', durationUnit: 'd', min: 0, step: 1, label: 'Manter intermediários', description: 'Dias que os arquivos intermediários ficam guardados; 0 = sempre.' },
  'Artifacts.KeepPreviewDays': { group: 'Artefatos', tier: 'advanced', control: 'duration', durationUnit: 'd', min: 0, step: 1, label: 'Manter prévias', description: 'Dias que as prévias ficam guardadas; 0 = sempre.' },
  'Artifacts.KeepFinalDays': { group: 'Artefatos', tier: 'advanced', control: 'duration', durationUnit: 'd', min: 0, step: 1, label: 'Manter entregas finais', description: 'Dias que os arquivos finais ficam guardados; 0 = sempre.' },
  'EnableFakeWorker': { group: 'Testes e depuração', tier: 'expert', control: 'switch', label: 'Ativar worker de mentira', description: 'Registra um worker simulado, dentro do próprio servidor, para experimentos locais.' },
};
