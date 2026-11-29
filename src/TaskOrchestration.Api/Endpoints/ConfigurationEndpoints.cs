using Microsoft.EntityFrameworkCore;
using TaskOrchestration.Core.Contracts;
using TaskOrchestration.Infrastructure.Persistence;

namespace TaskOrchestration.Api.Endpoints;

public static class ConfigurationEndpoints
{
    public static void MapConfigurationEndpoints(this WebApplication app)
    {
        app.MapGet(ApiRoutes.Projects, (ConfigurationService service, CancellationToken ct) => service.ProjectsAsync(ct));
        app.MapPost(ApiRoutes.Projects, async (SaveConfigurationRequest<ProjectDto> request, ConfigurationService service, CancellationToken ct) =>
        { var saved = await service.SaveProjectAsync(null, request, ct); return Results.Created($"/api/projects/{saved.Id}", saved); });
        app.MapPut(ApiRoutes.Project, (Guid id, SaveConfigurationRequest<ProjectDto> request, ConfigurationService service, CancellationToken ct) => service.SaveProjectAsync(id, request, ct));
        app.MapGet(ApiRoutes.AgentProfiles, (ConfigurationService service, CancellationToken ct) => service.AgentsAsync(ct));
        app.MapPost(ApiRoutes.AgentProfiles, async (SaveConfigurationRequest<AgentProfileDto> request, ConfigurationService service, CancellationToken ct) =>
        { var saved = await service.SaveAgentAsync(null, request, ct); return Results.Created($"/api/agent-profiles/{saved.Id}", saved); });
        app.MapPut(ApiRoutes.AgentProfile, (Guid id, SaveConfigurationRequest<AgentProfileDto> request, ConfigurationService service, CancellationToken ct) => service.SaveAgentAsync(id, request, ct));
        app.MapGet(ApiRoutes.RuntimeSettings, (ConfigurationService service, CancellationToken ct) => service.RuntimeAsync(ct));
        app.MapPut(ApiRoutes.RuntimeSettings, (SaveConfigurationRequest<RuntimeSettingsDto> request, ConfigurationService service, CancellationToken ct) => service.SaveRuntimeAsync(request, ct));
        app.MapGet(ApiRoutes.RuntimeStatus, (RuntimeStatusService service, CancellationToken ct) => service.ReadAsync(ct));
        app.MapPost(ApiRoutes.AgentProbe, async (Guid id, StartOperationRequest request, WorkQueue queue, CancellationToken ct) =>
        { var result = await queue.StartProbeAsync(id, request, ct); return Results.Accepted($"/api/operations/{result.Id}", new { operationId = result.Id }); });
        app.MapGet("/api/agent-profiles/{id:guid}/probe", (Guid id, ConfigurationService service, CancellationToken ct) => service.LastProbeAsync(id, ct));
        app.MapPost(ApiRoutes.RefreshBranches, async (Guid id, StartOperationRequest request, WorkQueue queue, CancellationToken ct) =>
        { var result = await queue.RefreshBranchesAsync(id, request, ct); return Results.Accepted($"/api/operations/{result.Id}", new { operationId = result.Id }); });
        app.MapGet(ApiRoutes.Branches, async (Guid id, DatabaseStore store, CancellationToken ct) =>
        {
            await using var db = store.CreateContext();
            var project = await db.Projects.FindAsync([id], ct) ?? throw ConfigurationService.NotFound("Project");
            // Actual branch cache is populated by the repository handlers introduced in M2.
            var work = await db.WorkItems.Where(x => x.ProjectId == id && x.Kind == WorkItemKind.QueryBranches).OrderByDescending(x => x.CreatedAtUtc).FirstOrDefaultAsync(ct);
            return new BranchListDto(id, project.Version, [], null, work?.Id);
        });
        app.MapGet(ApiRoutes.Operations, (Guid id, WorkQueue queue, CancellationToken ct) => queue.OperationAsync(id, ct));
    }
}
