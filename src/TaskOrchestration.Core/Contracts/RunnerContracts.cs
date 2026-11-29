using System.Text.Json;

namespace TaskOrchestration.Core.Contracts;

public sealed record LeaseReference(Guid WorkItemId, string RunnerId, int Generation, Guid LeaseToken);
public sealed record WorkItemDto(Guid Id, Guid? TaskId, WorkItemKind Kind, int Generation, WorkItemStatus Status,
    DateTimeOffset AvailableAtUtc, string IdempotencyKey, Guid? RunId, JsonElement Payload, int RetryCount, int Version);
public sealed record ClaimWorkRequest(string RunnerId, WorkItemKind[] SupportedKinds, int AvailableSlots);
public sealed record ClaimedWorkDto(WorkItemDto Work, LeaseReference Lease, DateTimeOffset LeaseExpiresAtUtc, RuntimeSettingsDto SettingsSnapshot);
public sealed record ClaimWorkResponse(ClaimedWorkDto[] Items, int PollAfterMilliseconds);
public sealed record ActiveWorkDto(LeaseReference Lease, RunStatus Status, int? ProcessId, DateTimeOffset? ProcessStartedAtUtc);
public sealed record RunnerHeartbeatRequest(string RunnerId, ActiveWorkDto[] ActiveWork, DateTimeOffset SentAtUtc);
public sealed record LeaseRenewalDto(LeaseReference Lease, bool Accepted, DateTimeOffset? ExpiresAtUtc);
public sealed record RunnerHeartbeatResponse(LeaseRenewalDto[] Leases, DateTimeOffset ServerTimeUtc);
public sealed record WorkControlDto(bool LeaseValid, bool CancellationRequested, DateTimeOffset? LeaseExpiresAtUtc, TaskInputDto[] PendingInputs);
public sealed record RunnerEventDto(Guid SourceEventId, LeaseReference Lease, Guid? TaskId, Guid? RunId,
    string Type, JsonElement Payload, bool IsReplay, DateTimeOffset OccurredAtUtc);
public sealed record ReportEventsRequest(RunnerEventDto[] Events);
public sealed record ReportEventsResponse(Guid[] AcknowledgedSourceEventIds);
public sealed record AcknowledgeInputRequest(LeaseReference Lease, Guid InputId, InputDeliveryStatus Status);
public sealed record CompleteWorkRequest(LeaseReference Lease, Guid OperationId, WorkItemStatus Status,
    JsonElement Result, ApiError? Error, bool ProcessExitConfirmed);
public sealed record OperationDto(Guid Id, WorkItemKind Kind, WorkItemStatus Status, JsonElement? Result, ApiError? Error);
