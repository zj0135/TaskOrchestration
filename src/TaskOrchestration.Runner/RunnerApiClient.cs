using System.Net.Http.Json;
using System.Text.Json;
using TaskOrchestration.Core.Contracts;

namespace TaskOrchestration.Runner;

public sealed class RunnerApiException(int status, string code, string message) : Exception(message)
{
    public int Status { get; } = status;
    public string Code { get; } = code;
}
public sealed class RunnerApiClient : IDisposable
{
    private readonly HttpClient http;
    private readonly JsonSerializerOptions json = ContractJson.Create();
    public RunnerApiClient(IConfiguration configuration) => http = new()
    { BaseAddress = new Uri(configuration["Runner:ApiBaseUrl"] ?? "http://localhost:5080"), Timeout = TimeSpan.FromSeconds(10) };
    public async Task<T> PostAsync<T>(string route, object request, CancellationToken ct)
    {
        using var response = await http.PostAsJsonAsync(route, request, json, ct);
        return await ReadAsync<T>(response, ct);
    }
    public async Task<WorkControlDto> ControlAsync(LeaseReference lease, CancellationToken ct)
    {
        var route = $"/api/runner/work/{lease.WorkItemId}/control?runnerId={Uri.EscapeDataString(lease.RunnerId)}&generation={lease.Generation}&leaseToken={lease.LeaseToken}";
        using var response = await http.GetAsync(route, ct);
        return await ReadAsync<WorkControlDto>(response, ct);
    }
    public async Task PostNoContentAsync(string route, object request, CancellationToken ct)
    {
        using var response = await http.PostAsJsonAsync(route, request, json, ct);
        if (!response.IsSuccessStatusCode) await ReadAsync<object>(response, ct);
    }
    public Task<WorkspaceReservationDto> ReserveWorkspaceAsync(ReserveWorkspaceRequest request, CancellationToken ct) =>
        PostAsync<WorkspaceReservationDto>(ApiRoutes.ReserveWorkspace, request, ct);
    public Task ReportWorkspacePreparedAsync(Guid workspaceId, ReportWorkspacePreparedRequest request, CancellationToken ct) =>
        PostNoContentAsync($"/api/runner/workspaces/{workspaceId}/prepared", request, ct);
    public Task ReleaseWorkspaceAsync(Guid workspaceId, ReleaseWorkspaceRequest request, CancellationToken ct) =>
        PostNoContentAsync($"/api/runner/workspaces/{workspaceId}/release", request, ct);
    public Task UpdateRunStateAsync(Guid runId, UpdateRunStateRequest request, CancellationToken ct) =>
        PostNoContentAsync($"/api/runner/runs/{runId}/state", request, ct);
    public Task AcknowledgeInputAsync(Guid workItemId, AcknowledgeInputRequest request, CancellationToken ct) =>
        PostNoContentAsync($"/api/runner/work/{workItemId}/inputs/ack", request, ct);
    public Task<ReconcileRunnerResponse> ReconcileAsync(ReconcileRunnerRequest request, CancellationToken ct) =>
        PostAsync<ReconcileRunnerResponse>(ApiRoutes.ReconcileRunner, request, ct);
    public async Task DownloadArtifactAsync(Guid artifactId, string destinationPath, CancellationToken ct)
    {
        using var response = await http.GetAsync($"/api/runner/artifacts/{artifactId}/content", HttpCompletionOption.ResponseHeadersRead, ct);
        if (!response.IsSuccessStatusCode) await ReadAsync<object>(response, ct);
        Directory.CreateDirectory(Path.GetDirectoryName(destinationPath)!);
        await using var source = await response.Content.ReadAsStreamAsync(ct);
        await using var target = new FileStream(destinationPath, FileMode.Create, FileAccess.Write, FileShare.None);
        await source.CopyToAsync(target, ct);
    }
    public async Task DownloadAttachmentAsync(Guid attachmentId, string destinationPath, CancellationToken ct)
    {
        using var response = await http.GetAsync($"/api/runner/attachments/{attachmentId}/content", HttpCompletionOption.ResponseHeadersRead, ct);
        if (!response.IsSuccessStatusCode) await ReadAsync<object>(response, ct);
        Directory.CreateDirectory(Path.GetDirectoryName(destinationPath)!);
        await using var source = await response.Content.ReadAsStreamAsync(ct);
        await using var target = new FileStream(destinationPath, FileMode.Create, FileAccess.Write, FileShare.None);
        await source.CopyToAsync(target, ct);
    }
    public async Task<ArtifactDto> UploadArtifactAsync(LeaseReference lease, Guid taskId, Guid runId, ArtifactKind kind,
        int requirementVersion, string revision, string name, string contentType, string sha256, long lengthBytes,
        string filePath, CancellationToken ct)
    {
        using var form = new MultipartFormDataContent();
        form.Add(new StringContent(JsonSerializer.Serialize(lease, json)), "lease");
        form.Add(new StringContent(taskId.ToString()), "taskId");
        form.Add(new StringContent(runId.ToString()), "runId");
        form.Add(new StringContent(kind.ToString()), "kind");
        form.Add(new StringContent(requirementVersion.ToString(System.Globalization.CultureInfo.InvariantCulture)), "requirementVersion");
        form.Add(new StringContent(revision), "revision");
        form.Add(new StringContent(name), "name");
        form.Add(new StringContent(contentType), "contentType");
        form.Add(new StringContent(sha256), "sha256");
        form.Add(new StringContent(lengthBytes.ToString(System.Globalization.CultureInfo.InvariantCulture)), "lengthBytes");
        await using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        form.Add(new StreamContent(fs), "file", name);
        using var response = await http.PostAsync(ApiRoutes.RegisterArtifact, form, ct);
        return await ReadAsync<ArtifactDto>(response, ct);
    }
    private async Task<T> ReadAsync<T>(HttpResponseMessage response, CancellationToken ct)
    {
        if (!response.IsSuccessStatusCode)
        {
            ApiError? error = null;
            try { error = await response.Content.ReadFromJsonAsync<ApiError>(json, ct); } catch (JsonException) { }
            throw new RunnerApiException((int)response.StatusCode, error?.Code ?? "http_error", error?.Detail ?? $"API returned HTTP {(int)response.StatusCode}.");
        }
        return await response.Content.ReadFromJsonAsync<T>(json, ct) ?? throw new IOException("API response body was empty.");
    }
    public void Dispose() => http.Dispose();
}
