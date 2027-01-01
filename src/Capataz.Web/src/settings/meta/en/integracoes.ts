// English layer over ../integracoes.ts, keyed by the same option paths.
export const EN: Record<string, { label?: string; description?: string; group?: string }> = {
  'Remote.Listen': {
    group: 'Remote access',
    label: 'Remote access address',
    description: 'Extra address the server listens on, requiring a token from outside this machine; empty turns remote access off.',
  },
  'Fleet.Receive': {
    group: 'Several installations',
    label: 'Receive data from other installations',
    description: 'This installation gathers the usage data of the others in Statistics. They need the token that "capataz remote fleet-token" prints here, and remote access turned on.',
  },
  'Fleet.Hub': {
    group: 'Several installations',
    label: 'Send usage data to',
    description: 'Address of the central installation. Tokens, cost, duration, model and outcome go; never requests, answers, code or file names. Empty sends nothing.',
  },
  'Fleet.Token': {
    group: 'Several installations',
    label: 'Token of the central installation',
    description: 'What "capataz remote fleet-token" prints on the central installation; it only allows sending usage data.',
  },
  'Fleet.Name': {
    group: 'Several installations',
    label: 'Name of this installation',
    description: 'Name it shows on the central installation; empty uses the name of the computer.',
  },
  'Fleet.IntervalSeconds': {
    group: 'Several installations',
    label: 'Sending interval',
    description: 'Time between two sendings of usage data to the central installation.',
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
  'Backup.Enabled': { group: 'Backup', label: 'Automatic backups', description: 'Periodically back up data while the server is running.' },
  'Backup.IntervalHours': { group: 'Backup', label: 'Interval in hours', description: 'Time since the last successful backup.' },
  'Backup.Keep': { group: 'Backup', label: 'Backups to keep', description: 'Keep the most recent backups. Pre-restore copies are exempt from this limit.' },
  'Backup.Directory': { group: 'Backup', label: 'Backup destination', description: 'Folder on this or another drive. Leave empty to use backups in the data directory.' },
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
