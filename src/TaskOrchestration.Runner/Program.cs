using TaskOrchestration.Infrastructure.Configuration;
using TaskOrchestration.Runner;

var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddSingleton(StoragePaths.Create(builder.Configuration["Storage:Root"] ?? "../../data", builder.Environment.ContentRootPath));
builder.Services.AddHostedService<RunnerService>();
await builder.Build().RunAsync();
