using System.Text.Json;
using TaskOrchestration.Core.Abstractions;
using TaskOrchestration.Core.Contracts;
using TaskOrchestration.Infrastructure.Configuration;

namespace TaskOrchestration.Runner;

public sealed record WorkManifest(ClaimedWorkDto Work, RunStatus Status, ProcessIdentity? Process, DateTimeOffset UpdatedAtUtc,
    int WorkspaceGeneration = 0, bool ProcessExitConfirmed = false);
public sealed record PendingDeliveryReport(LeaseReference Lease, Guid TaskId, Guid RunId, int RequirementVersion, string BaseRevision, DeliverResult Result);
public sealed class RunnerState : IDisposable
{
    private readonly FileStream ownerLock;
    private readonly JsonSerializerOptions json = ContractJson.Create();
    private long eventSequence;
    public string RunnerId { get; }
    public string EventsDirectory { get; }
    public string CompletionsDirectory { get; }
    public string RejectedDirectory { get; }
    public string ManifestsDirectory { get; }
    public string DeliveryReportsDirectory { get; }
    public RunnerState(StoragePaths paths)
    {
        var root = Directory.CreateDirectory(Path.Combine(paths.Root, "runner")).FullName;
        ownerLock = new(Path.Combine(root, "owner.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        try
        {
            var idFile = Path.Combine(root, "runner-id");
            if (!File.Exists(idFile)) File.WriteAllText(idFile, $"runner-{Guid.NewGuid():N}");
            RunnerId = File.ReadAllText(idFile).Trim();
            if (string.IsNullOrWhiteSpace(RunnerId) || RunnerId.Length > 200) throw new InvalidDataException("Invalid persisted runner-id.");
            EventsDirectory = Directory.CreateDirectory(Path.Combine(paths.Spool, "events")).FullName;
            CompletionsDirectory = Directory.CreateDirectory(Path.Combine(paths.Spool, "completions")).FullName;
            RejectedDirectory = Directory.CreateDirectory(Path.Combine(paths.Spool, "rejected")).FullName;
            ManifestsDirectory = Directory.CreateDirectory(Path.Combine(root, "manifests")).FullName;
            DeliveryReportsDirectory = Directory.CreateDirectory(Path.Combine(paths.Spool, "deliveries")).FullName;
        }
        catch { ownerLock.Dispose(); throw; }
    }
    public Task SaveManifestAsync(WorkManifest value, CancellationToken ct = default) => WriteAsync(Path.Combine(ManifestsDirectory, $"{value.Work.Work.Id}.json"), value, ct);
    public Task AppendEventAsync(RunnerEventDto value, CancellationToken ct = default)
    {
        var seq = Interlocked.Increment(ref eventSequence);
        var name = $"{value.OccurredAtUtc.UtcTicks:D20}-{seq:D6}-{value.SourceEventId:N}.json";
        return WriteAsync(Path.Combine(EventsDirectory, name), value, ct);
    }
    public Task SaveCompletionAsync(CompleteWorkRequest value, CancellationToken ct = default) => WriteAsync(Path.Combine(CompletionsDirectory, $"{value.Lease.WorkItemId}.json"), value, ct);
    public string DeliveryReportPath(Guid workId) => Path.Combine(DeliveryReportsDirectory, $"{workId}.json");
    public Task SaveDeliveryReportAsync(PendingDeliveryReport value) => WriteAsync(DeliveryReportPath(value.Lease.WorkItemId), value);
    public static int WorkspaceGenerationFor(ClaimedWorkDto claim)
    {
        var property = claim.Work.Kind == WorkItemKind.Execute ? "existingGeneration" : "workspaceGeneration";
        return claim.Work.Payload.ValueKind == JsonValueKind.Object && claim.Work.Payload.TryGetProperty(property, out var generation) &&
            generation.ValueKind == JsonValueKind.Number && generation.TryGetInt32(out var value) && value > 0 ? value : Math.Max(1, claim.Work.Generation);
    }
    public async Task<T> ReadAsync<T>(string path, CancellationToken ct) => JsonSerializer.Deserialize<T>(await File.ReadAllTextAsync(path, ct), json) ?? throw new InvalidDataException($"Invalid spool entry {Path.GetFileName(path)}.");
    public void RemoveManifest(Guid id) => File.Delete(Path.Combine(ManifestsDirectory, $"{id}.json"));
    public void Reject(string path) => File.Move(path, Path.Combine(RejectedDirectory, Path.GetFileName(Path.GetDirectoryName(path)) + "-" + Path.GetFileName(path)), true);
    public async Task WriteAsync<T>(string path, T value, CancellationToken ct = default)
    {
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                await JsonSerializer.SerializeAsync(stream, value, json, ct);
                await stream.FlushAsync(ct);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, path, true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
    public void Dispose() => ownerLock.Dispose();
}
