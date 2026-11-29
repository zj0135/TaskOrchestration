using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using TaskOrchestration.Core.Contracts;

namespace TaskOrchestration.Infrastructure.Persistence;

public static class JsonData
{
    public static readonly JsonSerializerOptions Options = ContractJson.Create();
    public static string Write<T>(T value) => JsonSerializer.Serialize(value, Options);
    public static T Read<T>(string json) => JsonSerializer.Deserialize<T>(json, Options) ?? throw new InvalidOperationException($"Missing {typeof(T).Name} data.");
    public static JsonElement Element<T>(T value) => JsonSerializer.SerializeToElement(value, Options);
    public static string Hash<T>(T value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Write(value))));
}

public sealed class DomainException(string code, string message, int status = 400, int? currentVersion = null) : Exception(message)
{
    public string Code { get; } = code;
    public int Status { get; } = status;
    public int? CurrentVersion { get; } = currentVersion;
}

internal static class Receipts
{
    public static async Task<T?> FindAsync<T>(OrchestrationDbContext db, Guid id, string scope, object request, CancellationToken ct) where T : class
    {
        if (id == Guid.Empty) throw new DomainException("invalid_operation_id", "operationId is required.");
        var receipt = await db.MutationReceipts.FindAsync([id], ct);
        if (receipt is null) return null;
        if (receipt.Scope != scope || receipt.RequestHash != JsonData.Hash(request))
            throw new DomainException("idempotency_conflict", "operationId was already used for a different request.", 409);
        return JsonData.Read<T>(receipt.ResponseJson);
    }
    public static void Add<T>(OrchestrationDbContext db, Guid id, string scope, object request, T response) =>
        db.MutationReceipts.Add(new() { Id = id, Scope = scope, RequestHash = JsonData.Hash(request), ResponseJson = JsonData.Write(response), CreatedAtUtc = DateTimeOffset.UtcNow });
    public static void CheckVersion(int actual, int expected)
    {
        if (actual != expected) throw new DomainException("version_conflict", "Configuration changed; reload before saving.", 409, actual);
    }
}
