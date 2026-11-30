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
  items: Array<TaskDto>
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

export interface DeliverTaskRequest {
  operationId: string
  expectedVersion: number
  requirementVersion: number
  artifactId: string
  confirmUnverifiedCriteria: boolean
}

export type DeliveryMode = 'Manual' | 'Automatic'

export interface DeliverySettings {
  mode: DeliveryMode
  target: string | null
  commitMessageTemplate: string
}

export type DeliveryStatus = 'None' | 'Pending' | 'InProgress' | 'Uncertain' | 'Succeeded' | 'Failed'

export interface EventPage {
  items: Array<TaskEventDto>
  nextCursor: string | null
  hasMore: boolean
}

export interface FileChangeDto {
  id: string
  path: string
  previousPath: string | null
  kind: ChangeKind
  isBinary: boolean
  hasPropertyChanges: boolean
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
  items: Array<T | null>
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

export interface ReportEventsRequest {
  events: Array<RunnerEventDto>
}

export interface ReportEventsResponse {
  acknowledgedSourceEventIds: Array<string>
}

export type RepositoryType = 'Git' | 'Svn'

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

export interface TaskDetailDto {
  task: TaskDto
  eventCursor: string | null
  currentArtifactId: string | null
  validationSummary: string | null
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
