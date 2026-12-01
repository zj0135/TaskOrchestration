// Generated from TaskOrchestration.Core.Contracts. Do not edit manually.

export interface AcknowledgeInputRequest {
  lease: LeaseReference
  inputId: string
  status: InputDeliveryStatus
}

export interface ActiveWorkDto {
  lease: LeaseReference
  status: RunStatus
  processId: number | null
  processStartedAtUtc: string | null
}

export interface AgentCapabilitySnapshot {
  protocolVersion: number
  name: string | null
  version: string | null
  loadSession: boolean
  agentCapabilities: unknown
  clientCapabilities: unknown
  negotiatedAtUtc: string
}

export interface AgentProbeDto {
  agentProfileId: string
  configurationVersion: number
  runnerId: string
  probedAtUtc: string
  succeeded: boolean
  capabilities: AgentCapabilitySnapshot | null
  error: ApiError | null
}

export interface AgentProbeOperationDto {
  configurationVersion: number
  operation: OperationDto
}

export interface AgentProbeWork {
  agent: AgentProfileDto
}

export interface AgentProfileDto {
  id: string
  name: string
  role: AgentRole
  executable: string
  arguments: Array<string>
  environment: Record<string, string>
  capabilityDescription: string
  capabilityTags: Array<string>
  instructions: string
  sessionOptions: unknown | null
  maxConcurrency: number
  timeouts: AgentTimeouts
  permissionPolicy: PermissionPolicy
  enabled: boolean
  version: number
}

export type AgentRole = 'Dispatcher' | 'Worker'

export interface AgentTimeouts {
  startupSeconds: number | null
  runMinutes: number | null
  cancellationGraceSeconds: number | null
}

export interface ApiError {
  type: string
  title: string
  status: number
  code: string
  detail: string
  traceId: string
  currentVersion: number | null
  errors: Record<string, Array<string>> | null
}

export interface ArtifactDto {
  id: string
  taskId: string
  runId: string
  kind: ArtifactKind
  requirementVersion: number
  revision: string
  name: string
  contentType: string
  lengthBytes: string
  sha256: string
  createdAtUtc: string
}

export type ArtifactKind = 'ChangeSet' | 'Report' | 'Validation' | 'Delivery' | 'Handoff'

export interface AttachmentDto {
  id: string
  taskId: string | null
  name: string
  contentType: string
  lengthBytes: string
  sha256: string
}

export type BoardColumn = 'Unassigned' | 'Queued' | 'Running' | 'WaitingInput' | 'Ready' | 'Completed'

export interface BoardColumnDto {
  column: BoardColumn
  totalCount: number
  items: Array<TaskCardDto>
  nextCursor: string | null
}

export interface BranchListDto {
  projectId: string
  projectVersion: number
  branches: Array<BranchReference>
  refreshedAtUtc: string | null
  operationId: string | null
}

export interface BranchQueryWork {
  project: ProjectDto
}

export interface BranchReference {
  repositoryType: RepositoryType
  key: string
  displayName: string
  location: string
}

export type ChangeKind = 'Added' | 'Modified' | 'Deleted' | 'Renamed' | 'Copied' | 'PropertyChanged'

export interface ClaimWorkRequest {
  runnerId: string
  supportedKinds: Array<WorkItemKind>
  availableSlots: number
}

export interface ClaimWorkResponse {
  items: Array<ClaimedWorkDto>
  pollAfterMilliseconds: number
}

export interface ClaimedWorkDto {
  work: WorkItemDto
  lease: LeaseReference
  leaseExpiresAtUtc: string
  settingsSnapshot: RuntimeSettingsDto
}

export interface CleanupSummaryDto {
  cleanedWorkspaces: number
  skippedWorkspaces: number
  cleanedAttachments: number
}

export interface CommandSpec {
  executable: string
  arguments: Array<string>
  workingDirectory: string | null
  environment: Record<string, string>
  timeoutSeconds: number
}

export interface CompleteWorkRequest {
  lease: LeaseReference
  operationId: string
  status: WorkItemStatus
  result: unknown
  error: ApiError | null
  processExitConfirmed: boolean
}

export interface CompletionResponse {
  workItemId: string
  status: WorkItemStatus
}

export interface ContinueTaskRequest {
  operationId: string
  expectedVersion: number
  requirementVersion: number
  artifactId: string
  instructions: string
}

export interface CreateTaskRequest {
  operationId: string
  projectId: string
  sourceBranch: BranchReference
  title: string
  description: string
  acceptanceCriteria: string
  attachmentIds: Array<string>
}

export interface DeliverResult {
  outcome: DeliveryOutcome
  target: string
  revision: string | null
  branch: string | null
  commitMessage: string | null
  errorCode: string | null
  errorMessage: string | null
  deliveryArtifactId: string | null
}

export interface DeliverTaskRequest {
  operationId: string
  expectedVersion: number
  requirementVersion: number
  artifactId: string
  confirmUnverifiedCriteria: boolean
}

export interface DeliverWork {
  task: TaskDto
  project: ProjectDto
  artifactId: string
  requirementVersion: number
  deliveryKey: string
  target: string
  workspaceGeneration: number
  baseRevision: string
  inspectOnly: boolean
  completionSummary: string | null
}

export type DeliveryMode = 'Manual' | 'Automatic'

export type DeliveryOutcome = 'Succeeded' | 'Conflict' | 'Uncertain' | 'Failed'

export interface DeliveryRecordDto {
  artifactId: string
  target: string
  mode: DeliveryMode
  status: DeliveryStatus
  revision: string | null
  branch: string | null
  commitMessage: string | null
  errorMessage: string | null
  deliveredAtUtc: string | null
}

export interface DeliverySettings {
  mode: DeliveryMode
  target: string | null
  commitMessageTemplate: string
}

export type DeliveryStatus = 'None' | 'Pending' | 'InProgress' | 'Uncertain' | 'Succeeded' | 'Failed'

export interface DispatchResult {
  selectedAgentProfileId: string | null
  reason: string | null
  question: string | null
  sessionId: string | null
  rawOutput: string | null
}

export interface DispatchWork {
  task: TaskDto
  project: ProjectDto
  dispatcherAgent: AgentProfileDto
  candidateWorkers: Array<AgentProfileDto>
  inputs: Array<TaskInputDto>
  attachments: Array<AttachmentDto>
}

export interface EventPage {
  items: Array<TaskEventDto>
  nextCursor: string | null
  hasMore: boolean
}

export type ExecuteOutcome = 'ReadyForValidation' | 'WaitingInput' | 'Failed'

export interface ExecuteResult {
  outcome: ExecuteOutcome
  summary: string | null
  question: string | null
  sessionId: string | null
  workspaceId: string | null
  workspaceGeneration: number | null
  baseRevision: string | null
  activeElapsedMilliseconds: number
  report: ExecutionReportDto | null
  artifactId: string | null
  requirementVersion: number | null
}

export interface ExecuteWork {
  task: TaskDto
  project: ProjectDto
  workerAgent: AgentProfileDto
  pendingInputs: Array<TaskInputDto>
  attachments: Array<AttachmentDto>
  previousSessionId: string | null
  existingWorkspaceId: string | null
  existingGeneration: number | null
  existingBaseRevision: string | null
  previousActiveElapsedMilliseconds: number
  handoffSummary: string | null
  restoreFromArtifactId: string | null
  uncertainInputNotes: Array<string> | null
  uncertainInputs: Array<TaskInputDto> | null
}

export interface ExecutionReportDto {
  outcome: string
  summary: string
  artifacts: Array<string>
  validation: Array<string>
  blockers: Array<string>
  question: string | null
}

export interface FileChangeDto {
  id: string
  path: string
  previousPath: string | null
  kind: ChangeKind
  isBinary: boolean
  hasPropertyChanges: boolean
  addedLines: number
  deletedLines: number
  beforeSizeBytes: string
  afterSizeBytes: string
  truncated: boolean
}

export interface FileDiffDto {
  artifactId: string
  fileId: string
  path: string
  previousPath: string | null
  kind: ChangeKind
  isBinary: boolean
  hasPropertyChanges: boolean
  beforeText: string | null
  afterText: string | null
  unifiedDiff: string | null
  truncated: boolean
  beforeSizeBytes: string
  afterSizeBytes: string
  beforeProperties: Record<string, string>
  afterProperties: Record<string, string>
}

export interface HealthResponse {
  status: string
  service: string
  version: string
  timestampUtc: string
}

export type InputDeliveryStatus = 'Pending' | 'Sent' | 'Acknowledged' | 'Uncertain'

export interface LeaseReference {
  workItemId: string
  runnerId: string
  generation: number
  leaseToken: string
}

export interface LeaseRenewalDto {
  lease: LeaseReference
  accepted: boolean
  expiresAtUtc: string | null
}

export interface OperationDto {
  id: string
  kind: WorkItemKind
  status: WorkItemStatus
  result: unknown | null
  error: ApiError | null
}

export interface PageRequest {
  page: number
  pageSize: number
}

export interface PageResponse<T> {
  items: Array<T>
  page: number
  pageSize: number
  totalCount: number
}

export type PermissionPolicy = 'AllowOnce' | 'Reject'

export interface ProjectDto {
  id: string
  name: string
  description: string
  repositoryType: RepositoryType
  repositoryUrl: string
  defaultBranch: string
  svnBranchLayout: SvnBranchLayout | null
  setupCommands: Array<CommandSpec>
  validationCommands: Array<CommandSpec>
  instructions: string
  candidateAgentProfileIds: Array<string>
  deliverySettings: DeliverySettings
  version: number
}

export interface ReconcileDecisionDto {
  workItemId: string
  keepRunning: boolean
  cancelWork: boolean
  leaseExpiresAtUtc: string | null
  reason: string | null
}

export interface ReconcileRunnerRequest {
  runnerId: string
  manifests: Array<RunnerManifestReportDto>
}

export interface ReconcileRunnerResponse {
  decisions: Array<ReconcileDecisionDto>
}

export interface ReleaseWorkspaceRequest {
  lease: LeaseReference
  runId: string
  processExitConfirmed: boolean
}

export interface ReportEventsRequest {
  events: Array<RunnerEventDto>
}

export interface ReportEventsResponse {
  acknowledgedSourceEventIds: Array<string>
}

export interface ReportWorkspacePreparedRequest {
  lease: LeaseReference
  taskId: string
  owningRunId: string | null
  generation: number
  projectVersion: number
  baseRevision: string
  branch: BranchReference
  state: string
  checkout: WorkspaceCheckoutDto
  updatedAtUtc: string
}

export type RepositoryType = 'Git' | 'Svn'

export interface ReserveWorkspaceRequest {
  lease: LeaseReference
  taskId: string
  runId: string
  generation: number
  project: ProjectDto
  branch: BranchReference
  baseRevision: string
  context: string
}

export interface RunDto {
  id: string
  taskId: string
  role: AgentRole
  attempt: number
  agentProfileId: string
  runnerId: string
  sessionId: string | null
  workspaceId: string | null
  workspacePath: string | null
  baseRevision: string | null
  requirementVersion: number
  configurationSnapshot: unknown
  status: RunStatus
  startedAtUtc: string | null
  finishedAtUtc: string | null
  lastHeartbeatAtUtc: string | null
  activeElapsedMilliseconds: number
  lastAcknowledgedInputId: string | null
  error: ApiError | null
}

export type RunStatus = 'Preparing' | 'Running' | 'Waiting' | 'Finished' | 'Failed' | 'Interrupted' | 'Cancelling' | 'Cancelled'

export interface RunnerConnectionOptions {
  heartbeatSeconds: number
  onlineTimeoutSeconds: number
  leaseSeconds: number
}

export interface RunnerEventDto {
  sourceEventId: string
  lease: LeaseReference
  taskId: string | null
  runId: string | null
  type: string
  payload: unknown
  isReplay: boolean
  occurredAtUtc: string
}

export interface RunnerHeartbeatRequest {
  runnerId: string
  activeWork: Array<ActiveWorkDto>
  sentAtUtc: string
}

export interface RunnerHeartbeatResponse {
  leases: Array<LeaseRenewalDto>
  serverTimeUtc: string
}

export interface RunnerManifestReportDto {
  lease: LeaseReference
  status: RunStatus
  taskId: string | null
  runId: string | null
  workspaceGeneration: number
  processExitConfirmed: boolean
  processAlive: boolean
  updatedAtUtc: string
}

export interface RuntimeSettingsDto {
  maxConcurrentRuns: number
  dispatcherReservedSlots: number
  transientRetryLimit: number
  agentStartupTimeoutSeconds: number
  runTimeoutMinutes: number
  cancellationGraceSeconds: number
  completedWorkspaceRetentionDays: number
  failedWorkspaceRetentionDays: number
  autoCleanupWorkspaces: boolean
  dispatcherAgentProfileId: string | null
  version: number
}

export interface RuntimeStatusDto {
  runnerOnline: boolean
  runnerId: string | null
  lastHeartbeatAtUtc: string | null
  activeWorkCount: number
  queuedWorkCount: number
  activeTaskIds: Array<string>
  storage: StorageUsageDto
  tools: Array<ToolDiagnosticDto> | null
}

export interface SaveConfigurationRequest<T> {
  operationId: string
  expectedVersion: number
  value: T | null
}

export interface StartOperationRequest {
  operationId: string
  expectedVersion: number
}

export interface StorageUsageDto {
  databasePath: string
  workspacePath: string
  artifactPath: string
  databaseBytes: string | null
  workspaceBytes: string | null
  artifactBytes: string | null
  sampledAtUtc: string | null
}

export interface SvnBranchLayout {
  trunkPath: string | null
  branchesPath: string | null
  explicitBranches: Array<SvnBranchMapping>
}

export interface SvnBranchMapping {
  name: string
  path: string
}

export type TaskAction = 'AddInput' | 'Cancel' | 'Retry' | 'Deliver' | 'Continue'

export interface TaskBoardDto {
  columns: Array<BoardColumnDto>
  failedCount: number
  cancelledCount: number
}

export interface TaskCardDto {
  id: string
  displayNumber: string
  title: string
  projectId: string
  projectName: string
  repositoryType: RepositoryType
  sourceBranch: BranchReference
  status: TaskStatus
  displayStage: string
  selectedAgentName: string | null
  latestProgress: string | null
  waitingReason: string | null
  cancelRequested: boolean
  deliveryStatus: DeliveryStatus
  updatedAtUtc: string
  version: number
}

export interface TaskChangesDto {
  taskId: string
  artifactId: string | null
  requirementVersion: number
  baseRevision: string | null
  changes: Array<FileChangeDto>
  addedLines: number
  deletedLines: number
  summary: string | null
}

export interface TaskDetailDto {
  task: TaskDto
  projectName: string
  repositoryType: RepositoryType
  selectedAgentName: string | null
  displayStage: string
  attachments: Array<AttachmentDto>
  inputs: Array<TaskInputDto>
  eventCursor: string | null
  currentArtifactId: string | null
  validationSummary: string | null
  delivery: DeliveryRecordDto | null
}

export interface TaskDto {
  id: string
  displayNumber: string
  projectId: string
  title: string
  description: string
  acceptanceCriteria: string
  sourceBranch: BranchReference
  requirementVersion: number
  status: TaskStatus
  waitingReason: string | null
  selectedAgentProfileId: string | null
  currentRunId: string | null
  cancellationRequested: boolean
  deliveryStatus: DeliveryStatus
  boardColumn: BoardColumn | null
  allowedActions: Array<TaskAction>
  version: number
  createdAtUtc: string
  updatedAtUtc: string
}

export interface TaskEventDto {
  eventId: string
  sourceEventId: string
  taskId: string
  runId: string | null
  type: string
  payload: unknown
  isReplay: boolean
  createdAtUtc: string
}

export interface TaskInputDto {
  id: string
  taskId: string
  operationId: string
  kind: TaskInputKind
  content: string
  requirementVersion: number
  deliveryStatus: InputDeliveryStatus
  createdAtUtc: string
}

export type TaskInputKind = 'Supplement' | 'Answer' | 'Rework' | 'Continue'

export interface TaskInputRequest {
  operationId: string
  expectedVersion: number
  kind: TaskInputKind
  content: string
  attachmentIds: Array<string>
}

export interface TaskMutationRequest {
  operationId: string
  expectedVersion: number
}

export type TaskStatus = 'Submitted' | 'Dispatching' | 'Queued' | 'Running' | 'WaitingInput' | 'Verifying' | 'Ready' | 'Delivering' | 'Completed' | 'Failed' | 'Cancelled'

export interface TaskValidationDto {
  taskId: string
  artifactId: string | null
  requirementVersion: number
  configured: boolean
  passed: boolean
  status: string
  commands: Array<ValidationCommandResultDto>
  unverifiedReasons: Array<string>
  message: string | null
}

export interface TaskValidationLimitsDto {
  titleMaxLength: number
  descriptionMaxLength: number
  acceptanceCriteriaMaxLength: number
  inputMaxLength: number
  attachmentMaxBytes: string
}

export interface ToolDiagnosticDto {
  name: string
  available: boolean
  detail: string
}

export interface UpdateRunStateRequest {
  lease: LeaseReference
  sessionId: string | null
  status: RunStatus | null
  activeElapsedMilliseconds: number | null
  workspaceId: string | null
  baseRevision: string | null
}

export interface ValidateResult {
  artifactId: string | null
  requirementVersion: number
  configured: boolean
  passed: boolean
  commands: Array<ValidationCommandResultDto>
  unverifiedReasons: Array<string>
  summary: string
  validationArtifactId: string | null
}

export interface ValidateWork {
  taskId: string
  project: ProjectDto
  branch: BranchReference
  requirementVersion: number
  artifactId: string | null
  workspaceGeneration: number
  baseRevision: string
  reworkAttempt: number
}

export interface ValidationCommandResultDto {
  executable: string
  arguments: Array<string>
  workingDirectory: string | null
  exitCode: number
  durationMilliseconds: number
  output: string
  truncated: boolean
}

export interface WorkControlDto {
  leaseValid: boolean
  cancellationRequested: boolean
  leaseExpiresAtUtc: string | null
  pendingInputs: Array<TaskInputDto>
}

export interface WorkItemDto {
  id: string
  taskId: string | null
  kind: WorkItemKind
  generation: number
  status: WorkItemStatus
  availableAtUtc: string
  idempotencyKey: string
  runId: string | null
  payload: unknown
  retryCount: number
  version: number
}

export type WorkItemKind = 'Dispatch' | 'Execute' | 'Validate' | 'Deliver' | 'QueryBranches' | 'ProbeAgent'

export type WorkItemStatus = 'Pending' | 'Leased' | 'Running' | 'Succeeded' | 'Failed' | 'Cancelled' | 'Reconciling'

export interface WorkspaceCheckoutDto {
  branch: BranchReference
  revision: string
  taskBranch: string | null
  dependencies: Array<WorkspaceDependencyDto>
}

export type WorkspaceCleanupStatus = 'Active' | 'PendingCleanup' | 'Cleaned' | 'Skipped'

export interface WorkspaceDependencyDto {
  path: string
  location: string
  revision: string
}

export interface WorkspaceReservationDto {
  workspaceId: string
  generation: number
  path: string
  state: string
}
