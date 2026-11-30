using System.Text.Json;
using System.Text.Json.Serialization;

namespace TaskOrchestration.Core.Contracts;

// RFC 9457-compatible error shape; code/traceId/currentVersion are extension members.
public sealed record ApiError(string Type, string Title, int Status, string Code, string Detail, string TraceId,
    int? CurrentVersion = null, Dictionary<string, string[]>? Errors = null);
public sealed record PageRequest(int Page = 1, int PageSize = 30);
public sealed record PageResponse<T>(T[] Items, int Page, int PageSize, int TotalCount) where T : notnull;
public sealed record EventPage(TaskEventDto[] Items, string? NextCursor, bool HasMore);
public sealed record SaveConfigurationRequest<T>(Guid OperationId, int ExpectedVersion, T Value);

public static class ContractJson
{
    public static JsonSerializerOptions Create()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        Configure(options);
        return options;
    }

    public static void Configure(JsonSerializerOptions options)
    {
        options.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
        options.Converters.Add(new JsonStringEnumConverter(allowIntegerValues: false));
    }
}

public static class ApiRoutes
{
    public const string Health = "/api/health";
    public const string Projects = "/api/projects";
    public const string Project = "/api/projects/{id:guid}";
    public const string Branches = "/api/projects/{id:guid}/branches";
    public const string RefreshBranches = "/api/projects/{id:guid}/branches/refresh";
    public const string AgentProfiles = "/api/agent-profiles";
    public const string AgentProfile = "/api/agent-profiles/{id:guid}";
    public const string AgentProbe = "/api/agent-profiles/{id:guid}/probe";
    public const string Operations = "/api/operations/{id:guid}";
    public const string RuntimeSettings = "/api/settings/runtime";
    public const string RuntimeStatus = "/api/runtime/status";
    public const string CleanupWorkspaces = "/api/runtime/cleanup";
    public const string Tasks = "/api/tasks";
    public const string TaskLimits = "/api/tasks/limits";
    public const string Task = "/api/tasks/{id:guid}";
    public const string TaskHub = "/hubs/tasks";
    public const string Board = "/api/tasks/board";
    public const string Inputs = "/api/tasks/{id:guid}/inputs";
    public const string Cancel = "/api/tasks/{id:guid}/cancel";
    public const string Retry = "/api/tasks/{id:guid}/retry";
    public const string Deliver = "/api/tasks/{id:guid}/deliver";
    public const string VerifyDelivery = "/api/tasks/{id:guid}/deliver/verify";
    public const string ContinueTask = "/api/tasks/{id:guid}/continue";
    public const string Events = "/api/tasks/{id:guid}/events";
    public const string Runs = "/api/tasks/{id:guid}/runs";
    public const string Artifacts = "/api/tasks/{id:guid}/artifacts";
    public const string Changes = "/api/tasks/{id:guid}/changes";
    public const string Validation = "/api/tasks/{id:guid}/validation";
    public const string ArtifactDiff = "/api/artifacts/{id:guid}/diff";
    public const string ArtifactContent = "/api/artifacts/{id:guid}/content";
    public const string Attachments = "/api/attachments";
    public const string AttachmentContent = "/api/attachments/{id:guid}/content";
    public const string ClaimWork = "/api/runner/work/claim";
    public const string Heartbeat = "/api/runner/heartbeat";
    public const string ReportEvents = "/api/runner/events";
    public const string WorkControl = "/api/runner/work/{id:guid}/control";
    public const string AcknowledgeInput = "/api/runner/work/{id:guid}/inputs/ack";
    public const string RegisterArtifact = "/api/runner/artifacts";
    public const string CompleteWork = "/api/runner/work/{id:guid}/complete";
    public const string ReserveWorkspace = "/api/runner/workspaces/reserve";
    public const string PreparedWorkspace = "/api/runner/workspaces/{id:guid}/prepared";
    public const string ReleaseWorkspace = "/api/runner/workspaces/{id:guid}/release";
    public const string UpdateRunState = "/api/runner/runs/{id:guid}/state";
    public const string RunnerAttachmentContent = "/api/runner/attachments/{id:guid}/content";
    public const string RunnerArtifactContent = "/api/runner/artifacts/{id:guid}/content";
    public const string ReconcileRunner = "/api/runner/reconcile";
}
