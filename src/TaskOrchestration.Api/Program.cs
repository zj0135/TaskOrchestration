using TaskOrchestration.Core.Contracts;
using TaskOrchestration.Infrastructure.Configuration;
using TaskOrchestration.Infrastructure.Persistence;
using TaskOrchestration.Infrastructure.Repositories;
using TaskOrchestration.Api;
using TaskOrchestration.Api.Endpoints;
using TaskOrchestration.Api.BackgroundServices;
using TaskOrchestration.Api.Hubs;

var builder = WebApplication.CreateBuilder(args);
if (args.Length > 0 && args[0] is "backup" or "restore" or "verify-data")
{
    var exitCode = await BackupCli.RunAsync(args, builder.Configuration, builder.Environment.ContentRootPath);
    Environment.Exit(exitCode);
    return;
}
builder.Services.ConfigureHttpJsonOptions(options => ContractJson.Configure(options.SerializerOptions));
builder.Services.AddSignalR().AddJsonProtocol(options => ContractJson.Configure(options.PayloadSerializerOptions));
builder.Services.AddProblemDetails(options => options.CustomizeProblemDetails = context =>
{
    context.ProblemDetails.Extensions.TryAdd("code", context.ProblemDetails.Status == 404 ? "not_found" : "server_error");
    context.ProblemDetails.Extensions["traceId"] = context.HttpContext.TraceIdentifier;
});
var paths = StoragePaths.Create(builder.Configuration["Storage:Root"] ?? "../../data", builder.Environment.ContentRootPath);
builder.Services.AddSingleton(paths);
var timing = builder.Configuration.GetSection("RunnerTiming").Get<RunnerConnectionOptions>() ?? new();
timing.Validate();
builder.Services.AddSingleton(timing);
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<DatabaseStore>();
builder.Services.AddSingleton<ITaskEventNotifier, SignalRTaskEventNotifier>();
builder.Services.AddSingleton<ConfigurationService>();
builder.Services.AddSingleton<IWorkCompletionPolicy, OrchestrationCompletionPolicy>();
builder.Services.AddSingleton<WorkQueue>();
builder.Services.AddSingleton<WorkspaceRegistry>();
builder.Services.AddSingleton<AttachmentService>();
builder.Services.AddSingleton<ArtifactService>();
builder.Services.AddSingleton<TaskService>();
builder.Services.AddSingleton(builder.Configuration.GetSection("Repositories").Get<RepositoryOptions>() ?? new());
builder.Services.AddSingleton<RuntimeStatusService>();
builder.Services.AddSingleton<WorkspaceCleanupService>();
builder.Services.AddHostedService<QueueMaintenance>();
builder.Services.AddExceptionHandler<DomainExceptionHandler>();

var app = builder.Build();
using (var initializationTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(60)))
    await app.Services.GetRequiredService<DatabaseStore>().InitializeAsync(initializationTimeout.Token);
app.UseExceptionHandler();
app.UseStatusCodePages();
app.MapGet(ApiRoutes.Health, () => new HealthResponse("ok", "TaskOrchestration.Api", "0.1.0", DateTimeOffset.UtcNow));
app.MapConfigurationEndpoints();
app.MapTaskEndpoints();
app.MapAttachmentEndpoints();
app.MapArtifactEndpoints();
app.MapRunnerEndpoints();
app.MapHub<TaskHub>(ApiRoutes.TaskHub);

var webRoot = new[]
{
    Path.Combine(app.Environment.ContentRootPath, "wwwroot"),
    Path.Combine(AppContext.BaseDirectory, "wwwroot"),
    Path.GetFullPath(Path.Combine(app.Environment.ContentRootPath, "..", "..", "web", "dist")),
}.FirstOrDefault(dir => Directory.Exists(dir) && File.Exists(Path.Combine(dir, "index.html")));

if (webRoot is not null)
{
    var provider = new Microsoft.Extensions.FileProviders.PhysicalFileProvider(webRoot);
    app.UseDefaultFiles(new DefaultFilesOptions { FileProvider = provider });
    app.UseStaticFiles(new StaticFileOptions { FileProvider = provider });
    app.MapFallback(async context =>
    {
        if (context.Request.Path.StartsWithSegments("/api") || context.Request.Path.StartsWithSegments("/hubs"))
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }
        context.Response.ContentType = "text/html; charset=utf-8";
        await context.Response.SendFileAsync(Path.Combine(webRoot, "index.html"), context.RequestAborted);
    });
}

app.Run();

public partial class Program;
