import type { PartialMeta } from '../types';

export const META: Record<string, PartialMeta> = {
  'Update.Repository': { group: 'Atualização do Capataz', tier: 'advanced', control: 'text', label: 'Pasta do código-fonte', description: 'Cópia do repositório usada para publicar uma nova versão; vazio usa o último destino ou o repositório de origem.' },
  'Update.InstallDirectory': { group: 'Atualização do Capataz', tier: 'advanced', control: 'text', label: 'Pasta de instalação', description: 'Pasta onde a nova versão é instalada; vazio usa a pasta padrão do usuário.' },
  'Golden.AlertDropPoints': { group: 'Testes e depuração', tier: 'expert', control: 'percent', label: 'Alerta de queda de qualidade', description: 'Queda na taxa de aprovação das tarefas de referência, em pontos percentuais, a partir da qual o relatório alerta.', min: 1, max: 100, step: 1 },
  'EnableFakeWorker': { group: 'Testes e depuração', tier: 'expert', control: 'switch', label: 'Ativar worker de mentira', description: 'Registra um worker simulado, dentro do próprio servidor, para experimentos locais.' },
};
