using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using TaskOrchestration.Core.Contracts;
using TaskOrchestration.Infrastructure.Configuration;

namespace TaskOrchestration.Infrastructure.Persistence;

public sealed class DatabaseStore
{
    private readonly DbContextOptions<OrchestrationDbContext> options;
    public DatabaseStore(StoragePaths paths)
    {
        var connection = new SqliteConnectionStringBuilder { DataSource = paths.Database, DefaultTimeout = 5, ForeignKeys = true, Pooling = false }.ToString();
        options = new DbContextOptionsBuilder<OrchestrationDbContext>().UseSqlite(connection).Options;
    }
    public OrchestrationDbContext CreateContext() => new(options);

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        await using var db = CreateContext();
        await db.Database.MigrateAsync(cancellationToken);
        await db.Database.ExecuteSqlRawAsync("PRAGMA journal_mode=WAL;", cancellationToken);
        await WriteAsync(async context =>
        {
            if (!await context.RuntimeSettings.AnyAsync(cancellationToken))
                context.RuntimeSettings.Add(new() { ConfigurationJson = JsonData.Write(new RuntimeSettingsDto()) });
            if (!await context.NumberSequences.AnyAsync(cancellationToken)) context.NumberSequences.Add(new());
            return true;
        }, cancellationToken);
    }

    // BEGIN IMMEDIATE serializes writers before reading the state they will modify. No process-local mutex is required.
    public async Task<T> WriteAsync<T>(Func<OrchestrationDbContext, Task<T>> action, CancellationToken cancellationToken = default)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                await using var db = CreateContext();
                await db.Database.OpenConnectionAsync(cancellationToken);
                await using var transaction = ((SqliteConnection)db.Database.GetDbConnection()).BeginTransaction(deferred: false);
                await db.Database.UseTransactionAsync(transaction, cancellationToken);
                var result = await action(db);
                await db.SaveChangesAsync(cancellationToken);
                await transaction.CommitAsync(cancellationToken);
                return result;
            }
            catch (SqliteException ex) when (ex.SqliteErrorCode is 5 or 6 && attempt < 2)
            { await Task.Delay(TimeSpan.FromMilliseconds(50 * (attempt + 1)), cancellationToken); }
        }
    }
}

public sealed class DesignTimeDbContextFactory : IDesignTimeDbContextFactory<OrchestrationDbContext>
{
    public OrchestrationDbContext CreateDbContext(string[] args)
    {
        var root = Path.GetFullPath(Path.Combine(Directory.GetCurrentDirectory(), "data", "design-time"));
        return new DatabaseStore(StoragePaths.Create(root, Directory.GetCurrentDirectory())).CreateContext();
    }
}
