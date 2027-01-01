// English layer over ../sistema.ts, keyed by the same option paths.
export const EN: Record<string, { label?: string; description?: string; group?: string }> = {
  'Update.Repository': {
    group: 'Capataz updates',
    label: 'Source code folder',
    description: 'Copy of the repository used to publish a new version; empty uses the last destination or the source repository.',
  },
  'Update.InstallDirectory': {
    group: 'Capataz updates',
    label: 'Installation folder',
    description: "Folder where the new version is installed; empty uses the user's default folder.",
  },
  'Update.Channel': {
    group: 'Capataz updates',
    label: 'Release channel',
    description: 'stable follows only stable versions; beta also follows pre-releases.',
  },
  'Update.Check': {
    group: 'Capataz updates',
    label: 'Notify about new versions',
    description: 'The server looks for a newer version every 12 hours and notifies you; it never updates on its own.',
  },
  'Golden.AlertDropPoints': {
    group: 'Testing and debugging',
    label: 'Quality drop alert',
    description: 'Drop in the pass rate of the reference tasks, in percentage points, from which the report raises an alert.',
  },
  'Artifacts.MaxFileMb': {
    group: 'Artifacts',
    label: 'Maximum file size',
    description: 'Largest file a job can keep as an artifact.',
  },
  'Artifacts.MaxJobMb': {
    group: 'Artifacts',
    label: 'Maximum per job',
    description: 'Total size of artifacts a single job can keep.',
  },
  'Artifacts.MaxTotalGb': {
    group: 'Artifacts',
    label: 'Store limit',
    description: 'Total size of all kept artifacts.',
  },
  'Artifacts.KeepIntermediateDays': {
    group: 'Artifacts',
    label: 'Keep intermediate files',
    description: 'Days intermediate files are kept; 0 = forever.',
  },
  'Artifacts.KeepPreviewDays': {
    group: 'Artifacts',
    label: 'Keep previews',
    description: 'Days previews are kept; 0 = forever.',
  },
  'Artifacts.KeepFinalDays': {
    group: 'Artifacts',
    label: 'Keep final deliverables',
    description: 'Days final files are kept; 0 = forever.',
  },
  'Checks.MaxRepairRounds': {
    group: 'Verification',
    label: 'Repair rounds',
    description: 'How many times the findings of a check go back to the worker to be fixed.',
  },
  'Checks.StageTimeoutSeconds': {
    group: 'Verification',
    label: 'Stage time limit',
    description: 'Longest a verification stage may run.',
  },
  'Checks.RenderTimeoutSeconds': {
    group: 'Verification',
    label: 'Render time limit',
    description: 'Longest the final render may run.',
  },
  'Checks.StillScale': {
    group: 'Verification',
    label: 'Still scale',
    description: 'Size of the check stills relative to the video (1 = full size).',
  },
  'Checks.MaxStills': {
    group: 'Verification',
    label: 'Maximum stills',
    description: 'How many stills are rendered for checking.',
  },
  'Checks.ContactSheetFrames': {
    group: 'Verification',
    label: 'Contact sheet frames',
    description: 'How many frames go into each summary image. A video gets two; the rest, one.',
  },
  'Checks.PromoteWarnings': {
    group: 'Verification',
    label: 'Warnings that block in video',
    description: 'Rules of the HyperFrames check whose warnings fail it, being defects a viewer sees; empty, no warning fails it.',
  },
  'Checks.FactualAudit.Enabled': {
    group: 'Verification',
    label: 'Audit facts in documents',
    description: 'Looks in the document for contacts, dates and figures nobody gave, and for draft markers. Turn it off for fictional content or a template.',
  },
  'Checks.FactualAudit.Contacts': {
    group: 'Verification',
    label: 'Contact with no source',
    description: 'What happens to an e-mail, site or phone number that is not in the request, the attachments or the repository.',
  },
  'Checks.FactualAudit.DatesAndNumbers': {
    group: 'Verification',
    label: 'Date or figure with no source',
    description: 'What happens to a date, time, amount or percentage with no source; it may be the result of a sum. The list of figures not found only blocks when this is set to Blocks; otherwise it is a note.',
  },
  'Media.FfmpegPath': {
    group: 'Media',
    label: 'ffmpeg path',
    description: 'The ffmpeg program; a bare name is looked up on PATH.',
  },
  'Media.FfprobePath': {
    group: 'Media',
    label: 'ffprobe path',
    description: 'The ffprobe program; a bare name is looked up on PATH.',
  },
  'Media.MaxFreezeSeconds': {
    group: 'Media',
    label: 'Longest freeze',
    description: 'Longest frozen picture accepted in the video.',
  },
  'Media.MaxBlackSeconds': {
    group: 'Media',
    label: 'Longest black screen',
    description: 'Longest black picture accepted in the video.',
  },
  'Media.LoudnessTargetLufs': {
    group: 'Media',
    label: 'Target loudness',
    description: 'Expected average loudness of the audio, in LUFS.',
  },
  'EnableFakeWorker': {
    group: 'Testing and debugging',
    label: 'Enable fake worker',
    description: 'Registers a simulated worker, inside the server itself, for local experiments.',
  },
};
