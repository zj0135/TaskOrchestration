namespace TaskOrchestration.Infrastructure.Acp;

internal static class WorkspaceFiles
{
    public static string Resolve(string root, string requestedPath)
    {
        var path = Path.GetFullPath(requestedPath, root);
        var relative = Path.GetRelativePath(root, path);
        if (relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) || Path.IsPathRooted(relative))
            throw new AcpRemoteException(-32602, "File callback must stay inside the session workspace.");
        // Do not let client-mediated file operations walk junctions or symlinks outside the workspace.
        var current = new DirectoryInfo(root);
        for (var ancestor = current; ancestor is not null; ancestor = ancestor.Parent)
            if ((ancestor.Attributes & FileAttributes.ReparsePoint) != 0) throw new AcpRemoteException(-32602, "Workspace cannot contain reparse points.");
        var cursor = root;
        foreach (var component in relative.Split(Path.DirectorySeparatorChar))
        {
            cursor = Path.Combine(cursor, component);
            if ((File.Exists(cursor) || Directory.Exists(cursor)) && (File.GetAttributes(cursor) & FileAttributes.ReparsePoint) != 0)
                throw new AcpRemoteException(-32602, "File callbacks cannot follow reparse points.");
        }
        return path;
    }
}
