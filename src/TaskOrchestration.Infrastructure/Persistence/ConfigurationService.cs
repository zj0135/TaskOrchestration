using Microsoft.EntityFrameworkCore;
using System.Diagnostics.CodeAnalysis;
using TaskOrchestration.Core.Contracts;

namespace TaskOrchestration.Infrastructure.Persistence;

public sealed class ConfigurationService(DatabaseStore store)
{
    public async Task<ProjectDto[]> ProjectsAsync(CancellationToken ct = default)
    {
        await using var db = store.CreateContext();
        return (await db.Projects.AsNoTracking().OrderBy(x => x.Name).ToListAsync(ct)).Select(ToDto).ToArray();
    }
    public async Task<AgentProfileDto[]> AgentsAsync(CancellationToken ct = default)
    {
        await using var db = store.CreateContext();
        return (await db.AgentProfiles.AsNoTracking().OrderBy(x => x.Name).ToListAsync(ct)).Select(ToDto).ToArray();
    }
    public async Task<RuntimeSettingsDto> RuntimeAsync(CancellationToken ct = default)
    {
        await using var db = store.CreateContext();
        return await RuntimeAsync(db, ct);
    }
    internal static async Task<RuntimeSettingsDto> RuntimeAsync(OrchestrationDbContext db, CancellationToken ct) =>
        ToDto(await db.RuntimeSettings.SingleAsync(ct));
    internal static RuntimeSettingsDto ToDto(RuntimeSettingsRecord row) => JsonData.Read<RuntimeSettingsDto>(row.ConfigurationJson) with { Version = row.Version };
    internal static ProjectDto ToDto(ProjectRecord row) => JsonData.Read<ProjectDto>(row.ConfigurationJson) with { Version = row.Version };
    internal static AgentProfileDto ToDto(AgentProfileRecord row) => JsonData.Read<AgentProfileDto>(row.ConfigurationJson) with { Version = row.Version };

    public Task<ProjectDto> SaveProjectAsync(Guid? id, SaveConfigurationRequest<ProjectDto> request, CancellationToken ct = default) => store.WriteAsync(async db =>
    {
        var scope = $"project:{id?.ToString() ?? "new"}";
        if (await Receipts.FindAsync<ProjectDto>(db, request.OperationId, scope, request, ct) is { } previous) return previous;
        var value = request.Value ?? throw new DomainException("validation_failed", "Project value is required.");
        ValidateProject(value);
        foreach (var agentId in value.CandidateAgentProfileIds)
            if (!await db.AgentProfiles.AnyAsync(x => x.Id == agentId && x.Role == AgentRole.Worker, ct))
                throw new DomainException("validation_failed", "Project candidates must reference existing Worker profiles.");
        var row = id is { } key ? await db.Projects.FindAsync([key], ct) ?? throw NotFound("Project") : new ProjectRecord { Id = Guid.NewGuid() };
        Receipts.CheckVersion(id is null ? 0 : row.Version, request.ExpectedVersion);
        if (id is not null && value.Id != id) throw new DomainException("validation_failed", "Body id must match route id.");
        value = value with { Id = row.Id, Name = value.Name.Trim(), Version = id is null ? 1 : row.Version + 1 };
        row.Name = value.Name; row.RepositoryType = value.RepositoryType; row.RepositoryUrl = value.RepositoryUrl;
        row.ConfigurationJson = JsonData.Write(value);
        row.BranchCacheJson = null;
        if (id is null) db.Projects.Add(row);
        Receipts.Add(db, request.OperationId, scope, request, value);
        return value;
    }, ct);

    public Task<AgentProfileDto> SaveAgentAsync(Guid? id, SaveConfigurationRequest<AgentProfileDto> request, CancellationToken ct = default) => store.WriteAsync(async db =>
    {
        var scope = $"agent:{id?.ToString() ?? "new"}";
        if (await Receipts.FindAsync<AgentProfileDto>(db, request.OperationId, scope, request, ct) is { } previous) return previous;
        var value = request.Value ?? throw new DomainException("validation_failed", "Agent value is required.");
        ValidateAgent(value);
        var row = id is { } key ? await db.AgentProfiles.FindAsync([key], ct) ?? throw NotFound("Agent") : new AgentProfileRecord { Id = Guid.NewGuid() };
        Receipts.CheckVersion(id is null ? 0 : row.Version, request.ExpectedVersion);
        if (id is not null && value.Id != id) throw new DomainException("validation_failed", "Body id must match route id.");
        var settingsRow = await db.RuntimeSettings.SingleAsync(ct);
        var settings = ToDto(settingsRow);
        if (id is not null && row.Role != value.Role)
        {
            // Roles affect project eligibility; do not invalidate existing candidate references silently.
            var projects = await db.Projects.AsNoTracking().ToListAsync(ct);
            if (projects.Any(x => ToDto(x).CandidateAgentProfileIds.Contains(row.Id)))
                throw new DomainException("agent_in_use", "Remove this agent from project candidates before changing its role.", 409);
        }
        value = value with { Id = row.Id, Name = value.Name.Trim(), Version = id is null ? 1 : row.Version + 1 };
        row.Name = value.Name; row.Role = value.Role; row.Enabled = value.Enabled; row.MaxConcurrency = value.MaxConcurrency;
        row.ConfigurationJson = JsonData.Write(value);
        if (id is null) db.AgentProfiles.Add(row);
        if (settings.DispatcherAgentProfileId == row.Id && (!value.Enabled || value.Role != AgentRole.Dispatcher))
            settingsRow.ConfigurationJson = JsonData.Write(settings with { DispatcherAgentProfileId = null });
        else if (id is null && settings.DispatcherAgentProfileId is null && value.Enabled && value.Role == AgentRole.Dispatcher &&
                 !await db.AgentProfiles.AnyAsync(x => x.Enabled && x.Role == AgentRole.Dispatcher, ct))
        {
            settingsRow.ConfigurationJson = JsonData.Write(settings with { DispatcherAgentProfileId = row.Id });
            await db.SaveChangesAsync(ct);
            await OrchestrationWorkPlanner.UnblockPendingDispatchesAsync(db, DateTimeOffset.UtcNow, ct);
        }
        Receipts.Add(db, request.OperationId, scope, request, value);
        return value;
    }, ct);

    public Task<RuntimeSettingsDto> SaveRuntimeAsync(SaveConfigurationRequest<RuntimeSettingsDto> request, CancellationToken ct = default) => store.WriteAsync(async db =>
    {
        const string scope = "runtime";
        if (await Receipts.FindAsync<RuntimeSettingsDto>(db, request.OperationId, scope, request, ct) is { } previous) return previous;
        var value = request.Value ?? throw new DomainException("validation_failed", "Settings value is required.");
        var errors = value.Validate();
        if (errors.Length > 0) throw new DomainException("validation_failed", string.Join(" ", errors));
        if (value.DispatcherAgentProfileId is { } agentId && !await db.AgentProfiles.AnyAsync(x => x.Id == agentId && x.Enabled && x.Role == AgentRole.Dispatcher, ct))
            throw new DomainException("validation_failed", "Default dispatcher must be an enabled Dispatcher profile.");
        var row = await db.RuntimeSettings.SingleAsync(ct);
        Receipts.CheckVersion(row.Version, request.ExpectedVersion);
        value = value with { Version = row.Version + 1 };
        row.ConfigurationJson = JsonData.Write(value);
        if (value.DispatcherAgentProfileId is not null)
            await OrchestrationWorkPlanner.UnblockPendingDispatchesAsync(db, DateTimeOffset.UtcNow, ct);
        Receipts.Add(db, request.OperationId, scope, request, value);
        return value;
    }, ct);

    public async Task<AgentProbeDto?> LastProbeAsync(Guid id, CancellationToken ct = default)
    {
        await using var db = store.CreateContext();
        var row = await db.AgentProfiles.FindAsync([id], ct) ?? throw NotFound("Agent");
        return row.LastProbeJson is null ? null : JsonData.Read<AgentProbeDto>(row.LastProbeJson);
    }
    public async Task<AgentProbeOperationDto?> LastProbeOperationAsync(Guid id, CancellationToken ct = default)
    {
        await using var db = store.CreateContext();
        if (!await db.AgentProfiles.AnyAsync(x => x.Id == id, ct)) throw NotFound("Agent");
        var work = await db.WorkItems.AsNoTracking().Where(x => x.AgentProfileId == id && x.Kind == WorkItemKind.ProbeAgent).OrderByDescending(x => x.CreatedAtUtc).FirstOrDefaultAsync(ct);
        return work is null ? null : new(JsonData.Read<AgentProbeWork>(work.PayloadJson).Agent.Version,
            new(work.Id, work.Kind, work.Status, work.ResultJson is null ? null : JsonData.Read<System.Text.Json.JsonElement>(work.ResultJson), work.LastErrorJson is null ? null : JsonData.Read<ApiError>(work.LastErrorJson)));
    }
    public async Task<BranchListDto> BranchesAsync(Guid id, CancellationToken ct = default)
    {
        await using var db = store.CreateContext();
        var project = await db.Projects.FindAsync([id], ct) ?? throw NotFound("Project");
        var cache = project.BranchCacheJson is null ? null : JsonData.Read<BranchListDto>(project.BranchCacheJson);
        var works = await db.WorkItems.AsNoTracking().Where(x => x.ProjectId == id && x.Kind == WorkItemKind.QueryBranches)
            .OrderByDescending(x => x.CreatedAtUtc).Take(20).ToListAsync(ct);
        var latest = works.FirstOrDefault(x => JsonData.Read<BranchQueryWork>(x.PayloadJson).Project.Version == project.Version);
        return cache?.ProjectVersion == project.Version ? cache with { OperationId = latest?.Id } : new(id, project.Version, [], null, latest?.Id);
    }
    public static RuntimeSettingsDto EffectiveSettings(RuntimeSettingsDto settings, AgentProfileDto? agent) => agent is null ? settings : settings with
    {
        AgentStartupTimeoutSeconds = agent.Timeouts.StartupSeconds ?? settings.AgentStartupTimeoutSeconds,
        RunTimeoutMinutes = agent.Timeouts.RunMinutes ?? settings.RunTimeoutMinutes,
        CancellationGraceSeconds = agent.Timeouts.CancellationGraceSeconds ?? settings.CancellationGraceSeconds
    };
    private static void ValidateProject(ProjectDto value)
    {
        Require(!string.IsNullOrWhiteSpace(value.Name) && value.Name.Length <= 200, "Project name is required (max 200 characters).");
        Require(Enum.IsDefined(value.RepositoryType) && !string.IsNullOrWhiteSpace(value.RepositoryUrl) && !string.IsNullOrWhiteSpace(value.DefaultBranch), "Repository type, URL and default branch are required.");
        Require(value.CandidateAgentProfileIds is not null && value.SetupCommands is not null && value.ValidationCommands is not null && value.DeliverySettings is not null, "Project command/candidate/delivery fields are required.");
        Require(value.CandidateAgentProfileIds!.Distinct().Count() == value.CandidateAgentProfileIds.Length, "Candidate profiles must be unique.");
        foreach (var command in value.SetupCommands!.Concat(value.ValidationCommands!)) ValidateCommand(command);
        Require(Enum.IsDefined(value.DeliverySettings!.Mode) && !string.IsNullOrWhiteSpace(value.DeliverySettings.CommitMessageTemplate), "Delivery mode and commit template are required.");
        if (value.RepositoryType == RepositoryType.Svn)
        {
            var layout = value.SvnBranchLayout ?? throw new DomainException("validation_failed", "SVN branch layout is required.");
            Require(layout.ExplicitBranches is not null, "SVN explicitBranches must be an array.");
            foreach (var path in new[] { layout.TrunkPath, layout.BranchesPath, value.DefaultBranch }.Concat(layout.ExplicitBranches!.Select(x => x.Path)).Where(x => x is not null))
                Require(!string.IsNullOrWhiteSpace(path) && !path.StartsWith('/') && !path.Contains('\\') && !path.Split('/').Any(x => x is ".." or "."), "SVN paths must be relative repository paths without traversal.");
            Require(layout.TrunkPath is not null || layout.BranchesPath is not null || layout.ExplicitBranches.Length > 0, "At least one SVN branch mapping is required.");
            Require(layout.ExplicitBranches.All(x => !string.IsNullOrWhiteSpace(x.Name)), "Explicit branch names are required.");
        }
    }
    private static void ValidateAgent(AgentProfileDto value)
    {
        Require(!string.IsNullOrWhiteSpace(value.Name) && value.Name.Length <= 200 && Enum.IsDefined(value.Role), "Agent name and role are required.");
        Require(value.MaxConcurrency > 0 && value.Timeouts is not null && value.CapabilityTags is not null && Enum.IsDefined(value.PermissionPolicy), "Agent concurrency, timeouts, tags and permission policy are invalid.");
        ValidateCommand(new(value.Executable, value.Arguments, null, value.Environment, 1));
        Require(value.Timeouts!.StartupSeconds is null or > 0 && value.Timeouts.RunMinutes is null or > 0 && value.Timeouts.CancellationGraceSeconds is null or > 0, "Timeout overrides must be positive.");
    }
    private static void ValidateCommand(CommandSpec command)
    {
        Require(command is not null && !string.IsNullOrWhiteSpace(command.Executable) && command.Arguments is not null && command.Environment is not null && command.TimeoutSeconds > 0, "Commands require executable, arguments, environment and a positive timeout.");
        Require(!command!.Executable.Contains('\0') && command.Arguments.All(x => x is not null && !x.Contains('\0')) && command.Environment.All(x => !string.IsNullOrEmpty(x.Key) && !x.Key.Contains('=') && !x.Key.Contains('\0') && x.Value is not null && !x.Value.Contains('\0')), "Command arguments/environment contain invalid characters.");
    }
    internal static void Require([DoesNotReturnIf(false)] bool condition, string message) { if (!condition) throw new DomainException("validation_failed", message); }
    public static DomainException NotFound(string entity) => new("not_found", $"{entity} was not found.", 404);
}
