import type { PartialMeta } from '../types';

export const META: Record<string, PartialMeta> = {
  'Remote.Listen': { group: 'Acesso remoto', tier: 'essential', control: 'text', label: 'Endereço para acesso remoto', description: 'Endereço extra em que o servidor escuta, exigindo token de fora desta máquina; vazio desliga o acesso remoto.', placeholder: '0.0.0.0:5317' },
  'Notifiers': { group: 'Notificações', tier: 'essential', control: 'json', label: 'Webhooks de notificação', description: 'Endereços que recebem avisos do Capataz por webhook.', structuredEditor: 'notifiers' },
  'Telemetry.Otlp.Endpoint': { group: 'Telemetria', tier: 'essential', control: 'url', label: 'Endereço de envio da telemetria', description: 'Endereço OpenTelemetry (OTLP) para onde os rastros são enviados; vazio desliga a telemetria.', placeholder: 'http://localhost:4317' },
  'Telemetry.Otlp.Protocol': {
    group: 'Telemetria', tier: 'advanced', control: 'segmented',
    label: 'Protocolo da telemetria', description: 'Protocolo do envio, gRPC ou HTTP; só tem efeito com o endereço de envio preenchido.',
    choiceLabels: { grpc: 'gRPC', http: 'HTTP/Protobuf' },
  },
  'Telemetry.Otlp.Headers': { group: 'Telemetria', tier: 'advanced', control: 'text', label: 'Cabeçalhos da telemetria', description: 'Cabeçalhos nome=valor separados por vírgula, como uma chave de API; só têm efeito com o endereço de envio preenchido.' },
  'Telemetry.Otlp.ServiceName': { group: 'Telemetria', tier: 'advanced', control: 'text', label: 'Nome do serviço na telemetria', description: 'Nome com que o Capataz aparece nos rastros; só tem efeito com o endereço de envio preenchido.' },
  'GitHubLoop.Enabled': {
    group: 'Ciclo do GitHub', tier: 'essential', control: 'switch',
    label: 'Acompanhar PRs e issues do GitHub',
    description: 'Acompanha os pull requests e as issues dos repositórios listados.',
  },
  'GitHubLoop.PollIntervalSeconds': {
    group: 'Ciclo do GitHub', tier: 'advanced', control: 'duration',
    dependsOn: { path: 'GitHubLoop.Enabled' },
    label: 'Intervalo de leitura do GitHub',
    description: 'Tempo entre duas leituras do GitHub.',
    durationUnit: 's', min: 30, step: 30,
  },
  'GitHubLoop.MaxRounds': {
    group: 'Ciclo do GitHub', tier: 'advanced', control: 'number',
    dependsOn: { path: 'GitHubLoop.Enabled' },
    label: 'Rodadas de correção por PR',
    description: 'Máximo de rodadas de correção de um pull request.',
    min: 0, step: 1,
  },
  'GitHubLoop.WatchLabels': {
    group: 'Ciclo do GitHub', tier: 'advanced', control: 'ordered-list',
    dependsOn: { path: 'GitHubLoop.Enabled' },
    label: 'Labels observadas',
    description: 'Labels que fazem uma issue ser pega.',
  },
  'GitHubLoop.Repositories': {
    group: 'Ciclo do GitHub', tier: 'essential', control: 'ordered-list',
    dependsOn: { path: 'GitHubLoop.Enabled' },
    label: 'Repositórios acompanhados',
    description: 'Caminhos locais dos repositórios acompanhados.',
  },
  'GitHubLoop.OpenPullRequests': {
    group: 'Ciclo do GitHub', tier: 'advanced', control: 'switch',
    dependsOn: { path: 'GitHubLoop.Enabled' },
    label: 'Abrir pull request sozinho',
    description: 'Abre um pull request para os jobs que o ciclo inicia.',
  },
  'A2A.Enabled': {
    group: 'A2A', tier: 'essential', control: 'switch',
    label: 'Servir o protocolo A2A',
    description: 'Publica o agent card e as operações de tarefa do protocolo Agent2Agent.',
  },
  'A2A.PublicUrl': {
    group: 'A2A', tier: 'advanced', control: 'url',
    dependsOn: { path: 'A2A.Enabled' },
    label: 'Endereço público do A2A',
    description: 'Endereço escrito no agent card; vazio usa o endereço da requisição.',
  },
};
