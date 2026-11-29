using TaskOrchestration.Core.Contracts;
using TaskOrchestration.Infrastructure.Configuration;
using TaskOrchestration.Infrastructure.Persistence;
using TaskOrchestration.Api.Endpoints;
using TaskOrchestration.Api.BackgroundServices;

var builder = WebApplication.CreateBuilder(args);
builder.Services.ConfigureHttpJsonOptions(options => ContractJson.Configure(options.SerializerOptions));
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
builder.Services.AddSingleton<ConfigurationService>();
builder.Services.AddSingleton<IWorkCompletionPolicy, DiagnosticCompletionPolicy>();
builder.Services.AddSingleton<WorkQueue>();
builder.Services.AddSingleton<RuntimeStatusService>();
builder.Services.AddHostedService<QueueMaintenance>();
builder.Services.AddExceptionHandler<DomainExceptionHandler>();

var app = builder.Build();
using (var initializationTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(60)))
    await app.Services.GetRequiredService<DatabaseStore>().InitializeAsync(initializationTimeout.Token);
app.UseExceptionHandler();
app.UseStatusCodePages();
app.MapGet(ApiRoutes.Health, () => new HealthResponse("ok", "TaskOrchestration.Api", "0.1.0", DateTimeOffset.UtcNow));
app.MapConfigurationEndpoints();
app.MapRunnerEndpoints();
app.Run();

public partial class Program;
