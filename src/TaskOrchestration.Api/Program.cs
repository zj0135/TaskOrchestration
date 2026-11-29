using TaskOrchestration.Core.Contracts;
using TaskOrchestration.Infrastructure.Configuration;

var builder = WebApplication.CreateBuilder(args);
builder.Services.ConfigureHttpJsonOptions(options => ContractJson.Configure(options.SerializerOptions));
builder.Services.AddProblemDetails(options => options.CustomizeProblemDetails = context =>
{
    context.ProblemDetails.Extensions["code"] = context.ProblemDetails.Status == 404 ? "not_found" : "server_error";
    context.ProblemDetails.Extensions["traceId"] = context.HttpContext.TraceIdentifier;
});
var paths = StoragePaths.Create(builder.Configuration["Storage:Root"] ?? "../../data", builder.Environment.ContentRootPath);
builder.Services.AddSingleton(paths);

var app = builder.Build();
app.UseExceptionHandler();
app.UseStatusCodePages();
app.MapGet(ApiRoutes.Health, () => new HealthResponse("ok", "TaskOrchestration.Api", "0.1.0", DateTimeOffset.UtcNow));
app.Run();

public partial class Program;
