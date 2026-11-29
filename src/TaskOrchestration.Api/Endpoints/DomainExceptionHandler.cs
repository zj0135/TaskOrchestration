using Microsoft.AspNetCore.Diagnostics;
using Microsoft.EntityFrameworkCore;
using TaskOrchestration.Infrastructure.Persistence;

namespace TaskOrchestration.Api.Endpoints;

public sealed class DomainExceptionHandler : IExceptionHandler
{
    public async ValueTask<bool> TryHandleAsync(HttpContext context, Exception exception, CancellationToken ct)
    {
        var failure = exception as DomainException;
        if (exception is DbUpdateConcurrencyException) failure = new("version_conflict", "The record changed during this operation.", 409);
        if (exception is Microsoft.Data.Sqlite.SqliteException { SqliteErrorCode: 5 or 6 }) failure = new("database_busy", "Database is busy; retry this operation with the same operationId.", 503);
        if (failure is null) return false;
        var extensions = new Dictionary<string, object?> { ["code"] = failure.Code, ["traceId"] = context.TraceIdentifier };
        if (failure.CurrentVersion is { } version) extensions["currentVersion"] = version;
        await Results.Problem(statusCode: failure.Status, title: failure.Code, detail: failure.Message, extensions: extensions).ExecuteAsync(context);
        return true;
    }
}
