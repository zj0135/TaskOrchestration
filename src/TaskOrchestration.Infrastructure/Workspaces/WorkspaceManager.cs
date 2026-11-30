using System.Text.Json;
using TaskOrchestration.Core.Abstractions;
using TaskOrchestration.Core.Contracts;
using TaskOrchestration.Infrastructure.Configuration;
using TaskOrchestration.Infrastructure.Repositories;

namespace TaskOrchestration.Infrastructure.Workspaces;

public sealed record WorkspaceRequest(Guid TaskId, Guid RunId, int Generation, ProjectDto Project, BranchReference Branch, string BaseRevision, string Context);
public sealed record WorkspaceManifest(Guid TaskId, Guid? OwningRunId, int Generation, int ProjectVersion, string BaseRevision,
    BranchReference Branch, string State, RepositoryCheckout? Checkout, DateTimeOffset UpdatedAtUtc);
public sealed record SetupCommandResult(int Index, CommandSpec Command, ProcessResult Result);

// Keep this handle for the entire execution, including the Agent process and its exit confirmation.
public sealed class WorkspaceHandle(FileStream ownership, string metadataPath, WorkspaceManifest manifest, string codePath, string contextPath) : IAsyncDisposable
{
    private bool released;
    private bool disposed;
    public string CodePath { get; } = codePath;
    public string ContextPath { get; } = contextPath;
    public WorkspaceManifest Manifest { get; private set; } = manifest;
    public async Task ReleaseAsync(bool processExitConfirmed, CancellationToken ct = default)
    {
        if (released) return;
        ObjectDisposedException.ThrowIf(disposed, this);
        if (!processExitConfirmed) throw new RepositoryException("workspace_owner_unconfirmed", "Confirm the previous process tree has exited before releasing the workspace.");
        Manifest = Manifest with { OwningRunId = null, UpdatedAtUtc = DateTimeOffset.UtcNow };
        await WorkspaceManager.WriteAtomicAsync(metadataPath, Manifest, ct);
        await ownership.DisposeAsync();
        released = true;
    }
    // Disposing only closes the OS lock; durable ownership remains until explicitly released.
    public ValueTask DisposeAsync() { disposed = true; return ownership.DisposeAsync(); }
}

public sealed class WorkspaceManager(StoragePaths paths, IRepositoryAdapter adapter, RepositoryCommand command)
{
    private static readonly JsonSerializerOptions Json = ContractJson.Create();
    public async Task<WorkspaceHandle> PrepareAsync(WorkspaceRequest request, Func<string, object, Task>? emit = null, CancellationToken ct = default)
    {
        if (request.TaskId == Guid.Empty || request.RunId == Guid.Empty || request.Generation < 1 || request.Branch.RepositoryType != adapter.Type || request.Project.RepositoryType != adapter.Type)
            throw new ArgumentException("Invalid workspace identity or repository type.");
        var root = Directory.CreateDirectory(Path.Combine(paths.Workspaces, request.TaskId.ToString("N"), $"g{request.Generation}")).FullName;
        FileStream ownership;
        try { ownership = new(Path.Combine(root, "owner.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException) { throw new RepositoryException("workspace_in_use", "Another run holds the workspace lock."); }
        var metadata = Path.Combine(root, "workspace.json");
        var code = Path.Combine(root, "code");
        var context = Directory.CreateDirectory(Path.Combine(root, "context")).FullName;
        Directory.CreateDirectory(Path.Combine(root, "handoff"));
        Directory.CreateDirectory(Path.Combine(root, "logs"));
        WorkspaceManifest? manifest = null;
        var mayChangeManifest = false;
        try
        {
            if (File.Exists(metadata))
            {
                manifest = JsonSerializer.Deserialize<WorkspaceManifest>(await File.ReadAllTextAsync(metadata, ct), Json) ?? throw new InvalidDataException("Invalid workspace manifest.");
                if (manifest.OwningRunId is not null) throw new RepositoryException("workspace_owner_unconfirmed", "Previous owner has not confirmed process exit; reconcile before reuse.");
                if (manifest.TaskId != request.TaskId || manifest.Generation != request.Generation || manifest.BaseRevision != request.BaseRevision || manifest.Branch != request.Branch || manifest.ProjectVersion != request.Project.Version)
                    throw new RepositoryException("workspace_snapshot_mismatch", "Workspace snapshot differs; preserve it and use a new generation.");
                var inspection = await adapter.InspectAsync(request.Branch, code, ct);
                var changes = await adapter.StatusAsync(code, ct);
                if (emit is not null) await emit("workspace.inspected", new { inspection, changes });
                if (manifest.State != "Ready") throw new RepositoryException("workspace_recovery_required", "Previous preparation was interrupted or failed. Existing files and command logs were preserved; choose a new generation after inspection.");
                // Never checkout/reset or repeat setup over an existing working copy, including local commits.
                manifest = manifest with { OwningRunId = request.RunId, UpdatedAtUtc = DateTimeOffset.UtcNow };
                mayChangeManifest = true;
            }
            else
            {
                if (Directory.Exists(code)) throw new RepositoryException("workspace_recovery_required", "An untracked working directory exists; inspect it before recovery.");
                manifest = new(request.TaskId, request.RunId, request.Generation, request.Project.Version, request.BaseRevision, request.Branch, "Preparing", null, DateTimeOffset.UtcNow);
                mayChangeManifest = true;
                await WriteAtomicAsync(metadata, manifest, ct);
                if (emit is not null) await emit("workspace.preparing", manifest);
                var checkout = await adapter.CheckoutAsync(request.Branch, request.BaseRevision, code, $"task/{request.TaskId:N}/g{request.Generation}", ct);
                manifest = manifest with { Checkout = checkout };
                await WriteAtomicAsync(metadata, manifest, ct);
                if (emit is not null) await emit("workspace.checked_out", checkout);
                for (var i = 0; i < request.Project.SetupCommands.Length; i++)
                {
                    var setup = request.Project.SetupCommands[i];
                    var cwd = ResolveDirectory(code, setup.WorkingDirectory);
                    var result = await command.RunAsync(new(setup.Executable, setup.Arguments, cwd, setup.Environment), setup.TimeoutSeconds, ct);
                    var record = new SetupCommandResult(i, setup, result);
                    await WriteAtomicAsync(Path.Combine(root, "logs", $"setup-{i + 1}.json"), record, CancellationToken.None);
                    if (emit is not null) await emit("workspace.setup_completed", record);
                    if (result.Completion != ProcessCompletion.Exited || result.ExitCode != 0 || !result.ProcessTreeExitConfirmed)
                        throw new RepositoryException("workspace_setup_failed", $"Setup command {i + 1} failed ({result.Completion}, exit {result.ExitCode}). See preserved setup log.");
                }
                manifest = manifest with { State = "Ready", UpdatedAtUtc = DateTimeOffset.UtcNow };
            }
            await File.WriteAllTextAsync(Path.Combine(context, "task.md"), request.Context, ct);
            await WriteAtomicAsync(Path.Combine(context, "snapshot.json"), new { request.TaskId, request.RunId, request.Generation, request.Project, request.Branch, request.BaseRevision }, ct);
            await WriteAtomicAsync(metadata, manifest, ct);
            if (emit is not null) await emit("workspace.ready", manifest);
            return new(ownership, metadata, manifest, code, context);
        }
        catch
        {
            if (mayChangeManifest && manifest is not null)
                await WriteAtomicAsync(metadata, manifest with { State = "Failed", OwningRunId = command.ProcessExitConfirmed ? null : request.RunId, UpdatedAtUtc = DateTimeOffset.UtcNow }, CancellationToken.None);
            await ownership.DisposeAsync();
            throw;
        }
    }
    public static string ResolveDirectory(string code, string? relative)
    {
        var directory = Path.GetFullPath(string.IsNullOrWhiteSpace(relative) ? "." : relative, code);
        var prefix = Path.GetFullPath(code).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (!directory.Equals(code, StringComparison.OrdinalIgnoreCase) && !directory.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            throw new RepositoryException("setup_directory_invalid", "Setup working directory must stay inside the workspace code directory.");
        if (!Directory.Exists(directory)) throw new DirectoryNotFoundException(directory);
        return directory;
    }
    internal static async Task WriteAtomicAsync<T>(string path, T value, CancellationToken ct)
    {
        var temporary = path + ".tmp";
        await using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            await JsonSerializer.SerializeAsync(stream, value, Json, ct);
            await stream.FlushAsync(ct);
            stream.Flush(flushToDisk: true);
        }
        File.Move(temporary, path, true);
    }
}
