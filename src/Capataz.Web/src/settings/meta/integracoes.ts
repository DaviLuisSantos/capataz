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
};
