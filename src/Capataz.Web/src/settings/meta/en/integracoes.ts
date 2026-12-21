// English layer over ../integracoes.ts, keyed by the same option paths.
export const EN: Record<string, { label?: string; description?: string; group?: string }> = {
  'Remote.Listen': {
    group: 'Remote access',
    label: 'Remote access address',
    description: 'Extra address the server listens on, requiring a token from outside this machine; empty turns remote access off.',
  },
  'Notifiers': {
    group: 'Notifications',
    label: 'Notification webhooks',
    description: 'Addresses that receive Capataz alerts by webhook.',
  },
  'Telemetry.Otlp.Endpoint': {
    group: 'Telemetry',
    label: 'Telemetry export address',
    description: 'OpenTelemetry (OTLP) address the traces are sent to; empty turns telemetry off.',
  },
  'Telemetry.Otlp.Protocol': {
    group: 'Telemetry',
    label: 'Telemetry protocol',
    description: 'Export protocol, gRPC or HTTP; only takes effect when the export address is filled in.',
  },
  'Telemetry.Otlp.Headers': {
    group: 'Telemetry',
    label: 'Telemetry headers',
    description: 'Comma-separated name=value headers, such as an API key; only take effect when the export address is filled in.',
  },
  'Telemetry.Otlp.ServiceName': {
    group: 'Telemetry',
    label: 'Telemetry service name',
    description: 'Name under which Capataz appears in the traces; only takes effect when the export address is filled in.',
  },
};
