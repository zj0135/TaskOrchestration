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
