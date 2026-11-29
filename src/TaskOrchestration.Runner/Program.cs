using TaskOrchestration.Infrastructure.Configuration;
using TaskOrchestration.Runner;
using TaskOrchestration.Core.Contracts;
using TaskOrchestration.Core.Abstractions;
using TaskOrchestration.Infrastructure.Processes;

var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddSingleton(StoragePaths.Create(builder.Configuration["Storage:Root"] ?? "../../data", builder.Environment.ContentRootPath));
var timing = builder.Configuration.GetSection("RunnerTiming").Get<RunnerConnectionOptions>() ?? new();
timing.Validate();
builder.Services.AddSingleton(timing);
builder.Services.AddSingleton<RunnerApiClient>();
builder.Services.AddSingleton<RunnerState>();
builder.Services.AddSingleton<IProcessHost, WindowsProcessHost>();
builder.Services.AddSingleton<IWorkHandler, AgentProbeHandler>();
builder.Services.Configure<HostOptions>(options => options.ShutdownTimeout = TimeSpan.FromSeconds(45));
builder.Services.AddHostedService<RunnerService>();
await builder.Build().RunAsync();
