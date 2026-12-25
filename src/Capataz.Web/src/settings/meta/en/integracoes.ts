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
  'GitHubLoop.Enabled': {
    group: 'GitHub loop',
    label: 'Follow GitHub PRs and issues',
    description: 'Follows the pull requests and issues of the listed repositories.',
  },
  'GitHubLoop.PollIntervalSeconds': {
    group: 'GitHub loop',
    label: 'GitHub reading interval',
    description: 'Time between two readings of GitHub.',
  },
  'GitHubLoop.MaxRounds': {
    group: 'GitHub loop',
    label: 'Correction rounds per PR',
    description: 'Most correction rounds of one pull request.',
  },
  'GitHubLoop.WatchLabels': {
    group: 'GitHub loop',
    label: 'Watched labels',
    description: 'Labels that make an issue be picked up.',
  },
  'GitHubLoop.Repositories': {
    group: 'GitHub loop',
    label: 'Followed repositories',
    description: 'Local paths of the followed repositories.',
  },
  'GitHubLoop.OpenPullRequests': {
    group: 'GitHub loop',
    label: 'Open pull requests automatically',
    description: 'Opens a pull request for the jobs the loop starts.',
  },
  'A2A.Enabled': {
    group: 'A2A',
    label: 'Serve the A2A protocol',
    description: 'Publishes the agent card and the task operations of the Agent2Agent protocol.',
  },
  'A2A.PublicUrl': {
    group: 'A2A',
    label: 'Public A2A address',
    description: 'Address written in the agent card; empty uses the request address.',
  },
};
