namespace TaskOrchestration.Infrastructure.Configuration;

public sealed record StoragePaths(string Root, string Database, string Workspaces, string Artifacts, string Spool)
{
    public string Attachments => Path.Combine(Root, "attachments");
    public static StoragePaths Create(string configuredRoot, string contentRoot)
    {
        var root = Path.GetFullPath(configuredRoot, contentRoot);
        Directory.CreateDirectory(root);
        Directory.CreateDirectory(Path.Combine(root, "db"));
        Directory.CreateDirectory(Path.Combine(root, "attachments"));
        Directory.CreateDirectory(Path.Combine(root, "runner", "repositories"));
        Directory.CreateDirectory(Path.Combine(root, "runner", "manifests"));
        var workspaces = Directory.CreateDirectory(Path.Combine(root, "runner", "workspaces")).FullName;
        var artifacts = Directory.CreateDirectory(Path.Combine(root, "artifacts")).FullName;
        var spool = Directory.CreateDirectory(Path.Combine(root, "runner", "spool")).FullName;
        return new(root, Path.Combine(root, "db", "task-orchestration.db"), workspaces, artifacts, spool);
    }
}
