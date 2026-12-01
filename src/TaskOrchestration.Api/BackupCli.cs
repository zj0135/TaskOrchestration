using System.Text.Json;
using TaskOrchestration.Core.Contracts;
using TaskOrchestration.Infrastructure.Configuration;
using TaskOrchestration.Infrastructure.Persistence;

namespace TaskOrchestration.Api;

internal static class BackupCli
{
    public static async Task<int> RunAsync(string[] args, IConfiguration config, string contentRoot)
    {
        var command = args[0];
        var sourceRoot = GetArg(args, "--source") ?? config["Storage:Root"] ?? "../../data";
        var output = GetArg(args, "--output") ?? GetArg(args, "--backup");
        var targetRoot = GetArg(args, "--target") ?? GetArg(args, "--data-root");
        var overwrite = args.Contains("--overwrite", StringComparer.OrdinalIgnoreCase);

        switch (command)
        {
            case "backup":
            {
                if (string.IsNullOrWhiteSpace(output))
                {
                    Console.Error.WriteLine("Usage: backup --output <backup-dir> [--source <data-root>]");
                    return 2;
                }
                var paths = StoragePaths.Create(sourceRoot, contentRoot);
                var manifest = await BackupService.CreateBackupAsync(paths.Root, Path.GetFullPath(output));
                Console.WriteLine(JsonSerializer.Serialize(manifest, ContractJson.Create()));
                return 0;
            }
            case "restore":
            {
                if (string.IsNullOrWhiteSpace(output) || string.IsNullOrWhiteSpace(targetRoot))
                {
                    Console.Error.WriteLine("Usage: restore --backup <backup-dir> --target <data-root> [--overwrite] [--source-isolated]");
                    return 2;
                }
                var verification = await BackupService.RestoreBackupAsync(Path.GetFullPath(output), Path.GetFullPath(targetRoot), overwrite,
                    sourceIsolated: args.Contains("--source-isolated", StringComparer.OrdinalIgnoreCase));
                Console.WriteLine(JsonSerializer.Serialize(verification, ContractJson.Create()));
                return verification.Passed ? 0 : 1;
            }
            case "verify-data":
            {
                var root = targetRoot ?? sourceRoot;
                var paths = StoragePaths.Create(root, contentRoot);
                var verification = await BackupService.VerifyDataDirectoryAsync(paths.Root);
                Console.WriteLine(JsonSerializer.Serialize(verification, ContractJson.Create()));
                return verification.Passed ? 0 : 1;
            }
            default:
                Console.Error.WriteLine($"Unknown backup command '{command}'.");
                return 2;
        }
    }

    private static string? GetArg(string[] args, string name)
    {
        for (var i = 0; i < args.Length - 1; i++)
            if (args[i].Equals(name, StringComparison.OrdinalIgnoreCase))
                return args[i + 1];
        return null;
    }
}
