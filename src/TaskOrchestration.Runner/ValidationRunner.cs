using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TaskOrchestration.Core.Abstractions;
using TaskOrchestration.Core.Contracts;
using TaskOrchestration.Infrastructure.Configuration;
using TaskOrchestration.Infrastructure.Repositories;
using TaskOrchestration.Infrastructure.Workspaces;

namespace TaskOrchestration.Runner;

public static class ValidationRunner
{
    public static async Task<(bool Configured, bool Passed, ValidationCommandResultDto[] Results, string[] UnverifiedReasons, string Summary)> RunAsync(
        ProjectDto project, string codePath, RepositoryCommand command, Func<string, object, Task> emit, CancellationToken ct)
    {
        if (project.ValidationCommands.Length == 0)
        {
            return (false, false, [], ["项目未配置自动验证命令，交付前需要人工确认。"], "项目未配置自动验证命令（待人工确认）。");
        }

        var results = new List<ValidationCommandResultDto>();
        var allPassed = true;
        foreach (var spec in project.ValidationCommands)
        {
            ct.ThrowIfCancellationRequested();
            var cwd = WorkspaceManager.ResolveDirectory(codePath, spec.WorkingDirectory);
            var sw = Stopwatch.StartNew();
            var res = await command.RunAsync(new(spec.Executable, spec.Arguments, cwd, spec.Environment), spec.TimeoutSeconds, ct);
            sw.Stop();
            var combined = string.IsNullOrEmpty(res.StandardError)
                ? res.StandardOutput
                : $"{res.StandardOutput}\n[stderr]\n{res.StandardError}".Trim();
            var truncated = res.OutputTruncated || res.ErrorTruncated;
            var exit = res.Completion == ProcessCompletion.Exited ? res.ExitCode : -1;
            var item = new ValidationCommandResultDto(spec.Executable, spec.Arguments, spec.WorkingDirectory, exit,
                sw.ElapsedMilliseconds, combined, truncated);
            results.Add(item);
            await emit("validation.command_completed", new { spec.Executable, exitCode = exit, durationMs = sw.ElapsedMilliseconds });
            if (res.Completion != ProcessCompletion.Exited || res.ExitCode != 0 || !res.ProcessTreeExitConfirmed)
            {
                allPassed = false;
                break;
            }
        }

        var summary = allPassed
            ? $"全部 {results.Count} 条验证命令通过。"
            : $"验证命令 '{results[^1].Executable}' 失败（退出码 {results[^1].ExitCode}）。";
        return (true, allPassed, [.. results], allPassed ? [] : [summary], summary);
    }

    public static async Task<ArtifactDto> UploadJsonArtifactAsync(RunnerApiClient api, LeaseReference lease, StoragePaths paths,
        Guid taskId, Guid runId, ArtifactKind kind, int requirementVersion, string revision, string name, object payload, CancellationToken ct)
    {
        var dir = Directory.CreateDirectory(Path.Combine(paths.Root, "runner", "tmp-artifacts")).FullName;
        var temp = Path.Combine(dir, $"{Guid.NewGuid():N}.json");
        try
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(payload, ContractJson.Create());
            await File.WriteAllBytesAsync(temp, bytes, ct);
            var sha = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
            return await api.UploadArtifactAsync(lease, taskId, runId, kind, requirementVersion, revision,
                name, "application/json", sha, bytes.LongLength, temp, ct);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }
}
