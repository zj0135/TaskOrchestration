using Microsoft.EntityFrameworkCore;
using TaskOrchestration.Core.Contracts;
using TaskOrchestration.Infrastructure.Configuration;
using TaskOrchestration.Infrastructure.Processes;
using TaskOrchestration.Infrastructure.Repositories;

namespace TaskOrchestration.Infrastructure.Persistence;

public sealed class RuntimeStatusService(DatabaseStore store, StoragePaths paths, RunnerConnectionOptions timing, TimeProvider clock,
    RepositoryOptions? repoOptions = null)
{
    private StorageUsageDto usage = new(paths.Database, paths.Workspaces, paths.Artifacts, null, null, null, null);
    public async Task<RuntimeStatusDto> ReadAsync(CancellationToken ct = default)
    {
        await using var db = store.CreateContext();
        var runners = await db.Runners.AsNoTracking().OrderByDescending(x => x.LastHeartbeatAtUtc).ToListAsync(ct);
        var runner = runners.FirstOrDefault();
        var active = await db.WorkItems.Where(x => x.Status == WorkItemStatus.Leased || x.Status == WorkItemStatus.Running || x.Status == WorkItemStatus.Reconciling).Select(x => x.TaskId).ToListAsync(ct);
        var queued = await db.WorkItems.CountAsync(x => x.Status == WorkItemStatus.Pending, ct);
        var runnerOnline = runner is not null && runner.LastHeartbeatAtUtc > clock.GetUtcNow().AddSeconds(-timing.OnlineTimeoutSeconds);

        var tools = new List<ToolDiagnosticDto>();
        var opts = repoOptions ?? new RepositoryOptions();
        var gitOk = WindowsProcessHost.CanResolveExecutable(opts.GitExecutable);
        var svnOk = WindowsProcessHost.CanResolveExecutable(opts.SvnExecutable);
        tools.Add(new("Git CLI", gitOk, gitOk ? opts.GitExecutable : $"未找到可执行文件 '{opts.GitExecutable}'，仓库执行受限（仅只读历史浏览可用）。"));
        tools.Add(new("SVN CLI", svnOk, svnOk ? opts.SvnExecutable : $"未找到可执行文件 '{opts.SvnExecutable}'，SVN 检出与交付不可用。"));

        var enabledAgents = await db.AgentProfiles.AsNoTracking().Where(a => a.Enabled).ToListAsync(ct);
        foreach (var row in enabledAgents)
        {
            var agent = ConfigurationService.ToDto(row);
            var exeOk = WindowsProcessHost.CanResolveExecutable(agent.Executable);
            tools.Add(new($"Agent: {agent.Name}", exeOk, exeOk ? agent.Executable : $"未在当前环境找到 '{agent.Executable}'，历史任务可正常查阅但无法执行新任务。"));
        }

        return new(runnerOnline, runner?.Id, runner?.LastHeartbeatAtUtc, active.Count, queued,
            active.OfType<Guid>().Distinct().ToArray(), Volatile.Read(ref usage), [.. tools]);
    }
    public void Sample(CancellationToken ct)
    {
        string? Measure(Func<long> calculate)
        {
            try { return calculate().ToString(System.Globalization.CultureInfo.InvariantCulture); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
        }
        var database = Measure(() =>
        {
            if (!File.Exists(paths.Database)) throw new FileNotFoundException("Database does not exist.");
            return new[] { paths.Database, paths.Database + "-wal", paths.Database + "-shm" }.Where(File.Exists).Sum(x => new FileInfo(x).Length);
        });
        var workspace = Measure(() => DirectorySize(paths.Workspaces, ct));
        var artifacts = Measure(() => DirectorySize(paths.Artifacts, ct));
        Volatile.Write(ref usage, new(paths.Database, paths.Workspaces, paths.Artifacts, database, workspace, artifacts, clock.GetUtcNow()));
    }
    private static long DirectorySize(string path, CancellationToken ct)
    {
        long size = 0;
        var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = false, AttributesToSkip = FileAttributes.ReparsePoint };
        foreach (var file in Directory.EnumerateFiles(path, "*", options))
        { ct.ThrowIfCancellationRequested(); size = checked(size + new FileInfo(file).Length); }
        return size;
    }
}
