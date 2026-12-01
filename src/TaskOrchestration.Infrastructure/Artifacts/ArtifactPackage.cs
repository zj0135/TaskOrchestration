using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TaskOrchestration.Core.Abstractions;
using TaskOrchestration.Core.Contracts;

namespace TaskOrchestration.Infrastructure.Artifacts;

public sealed record ArtifactManifestFile(
    Guid FileId,
    string Path,
    string? PreviousPath,
    ChangeKind Kind,
    bool IsBinary,
    bool HasPropertyChanges,
    int AddedLines,
    int DeletedLines,
    long BeforeSizeBytes,
    long AfterSizeBytes,
    string? BeforeSha256,
    string? AfterSha256,
    bool Truncated,
    Dictionary<string, string> BeforeProperties,
    Dictionary<string, string> AfterProperties);

public sealed record ArtifactManifest(
    Guid ArtifactId,
    Guid TaskId,
    Guid RunId,
    int RequirementVersion,
    string BaseRevision,
    string? CurrentRevision,
    string Summary,
    int AddedLines,
    int DeletedLines,
    ArtifactManifestFile[] Files);

public static class ArtifactPackage
{
    public const int MaxPreviewBytes = 256 * 1024;
    private static readonly JsonSerializerOptions Json = ContractJson.Create();

    public static async Task<ArtifactManifest> ReadManifestAsync(string zipPath, CancellationToken ct = default)
    {
        using var zip = ZipFile.OpenRead(zipPath);
        var entry = zip.GetEntry("manifest.json") ?? throw new InvalidDataException("Artifact manifest is missing.");
        await using var stream = entry.Open();
        return await JsonSerializer.DeserializeAsync<ArtifactManifest>(stream, Json, ct)
            ?? throw new InvalidDataException("Artifact manifest is invalid.");
    }

    public static bool IsBinaryBytes(byte[]? bytes)
    {
        if (bytes is null || bytes.Length == 0) return false;
        var sample = Math.Min(bytes.Length, 8192);
        for (var i = 0; i < sample; i++)
            if (bytes[i] == 0) return true;
        try
        {
            var decoder = new UTF8Encoding(false, throwOnInvalidBytes: true);
            decoder.GetString(bytes, 0, sample);
            return false;
        }
        catch { return true; }
    }

    public static async Task<(string ZipPath, string Sha256, long LengthBytes, ArtifactManifest Manifest)> CreateChangeSetZipAsync(
        Guid artifactId, Guid taskId, Guid runId, int requirementVersion, string summary, CollectedChanges changes,
        string tempDirectory, CancellationToken ct)
    {
        Directory.CreateDirectory(tempDirectory);
        var staging = Directory.CreateDirectory(Path.Combine(tempDirectory, artifactId.ToString("N"))).FullName;
        var filesDir = Directory.CreateDirectory(Path.Combine(staging, "files")).FullName;

        var manifestFiles = new List<ArtifactManifestFile>();
        var totalAdded = 0;
        var totalDeleted = 0;

        foreach (var file in changes.Files)
        {
            var fileDir = Directory.CreateDirectory(Path.Combine(filesDir, file.FileId.ToString("N"))).FullName;
            string? beforeHash = null;
            string? afterHash = null;
            if (file.BeforeBytes is not null)
            {
                await File.WriteAllBytesAsync(Path.Combine(fileDir, "before.bin"), file.BeforeBytes, ct);
                beforeHash = Convert.ToHexString(SHA256.HashData(file.BeforeBytes)).ToLowerInvariant();
            }
            if (file.AfterBytes is not null)
            {
                await File.WriteAllBytesAsync(Path.Combine(fileDir, "after.bin"), file.AfterBytes, ct);
                afterHash = Convert.ToHexString(SHA256.HashData(file.AfterBytes)).ToLowerInvariant();
            }

            var beforeLen = file.BeforeBytes?.LongLength ?? 0L;
            var afterLen = file.AfterBytes?.LongLength ?? 0L;
            var truncated = !file.IsBinary && (beforeLen > MaxPreviewBytes || afterLen > MaxPreviewBytes);

            var (added, deleted) = (0, 0);
            if (!file.IsBinary && !truncated)
            {
                var beforeText = file.BeforeBytes is null ? "" : Encoding.UTF8.GetString(file.BeforeBytes);
                var afterText = file.AfterBytes is null ? "" : Encoding.UTF8.GetString(file.AfterBytes);
                (added, deleted, _) = ComputeDiff(beforeText, afterText, file.PreviousPath ?? file.Path, file.Path);
            }
            totalAdded += added;
            totalDeleted += deleted;

            manifestFiles.Add(new(
                file.FileId, file.Path, file.PreviousPath, file.Kind, file.IsBinary, file.HasPropertyChanges,
                added, deleted, beforeLen, afterLen, beforeHash, afterHash, truncated,
                file.BeforeProperties, file.AfterProperties));
        }

        var manifest = new ArtifactManifest(artifactId, taskId, runId, requirementVersion, changes.BaseRevision,
            changes.CurrentRevision, summary, totalAdded, totalDeleted, [.. manifestFiles]);
        await File.WriteAllTextAsync(Path.Combine(staging, "manifest.json"), JsonSerializer.Serialize(manifest, Json), new UTF8Encoding(false), ct);

        var zipPath = Path.Combine(tempDirectory, $"{artifactId:N}.zip");
        if (File.Exists(zipPath)) File.Delete(zipPath);
        ZipFile.CreateFromDirectory(staging, zipPath, CompressionLevel.Optimal, includeBaseDirectory: false);
        Directory.Delete(staging, true);

        var zipBytes = await File.ReadAllBytesAsync(zipPath, ct);
        var sha = Convert.ToHexString(SHA256.HashData(zipBytes)).ToLowerInvariant();
        return (zipPath, sha, zipBytes.LongLength, manifest);
    }

    public static FileChangeDto ToFileChangeDto(ArtifactManifestFile f) => new(
        f.FileId, f.Path, f.PreviousPath, f.Kind, f.IsBinary, f.HasPropertyChanges,
        f.AddedLines, f.DeletedLines,
        f.BeforeSizeBytes.ToString(CultureInfo.InvariantCulture),
        f.AfterSizeBytes.ToString(CultureInfo.InvariantCulture),
        f.Truncated);

    public static async Task<FileDiffDto> ReadFileDiffAsync(string artifactDirectory, Guid artifactId, Guid fileId, CancellationToken ct)
    {
        var manifestPath = Path.Combine(artifactDirectory, "manifest.json");
        var manifest = JsonSerializer.Deserialize<ArtifactManifest>(await File.ReadAllTextAsync(manifestPath, ct), Json)
            ?? throw new InvalidDataException("Missing artifact manifest.");
        var file = manifest.Files.SingleOrDefault(x => x.FileId == fileId)
            ?? throw new KeyNotFoundException("Changed file not found in artifact.");

        var fileDir = Path.Combine(artifactDirectory, "files", fileId.ToString("N"));
        var beforePath = Path.Combine(fileDir, "before.bin");
        var afterPath = Path.Combine(fileDir, "after.bin");

        string? beforeText = null;
        string? afterText = null;
        string? unified = null;
        if (!file.IsBinary)
        {
            if (!file.Truncated)
            {
                if (File.Exists(beforePath)) beforeText = await File.ReadAllTextAsync(beforePath, Encoding.UTF8, ct);
                if (File.Exists(afterPath)) afterText = await File.ReadAllTextAsync(afterPath, Encoding.UTF8, ct);
            }
            else
            {
                const int truncatedPreviewLimit = 64 * 1024;
                if (File.Exists(beforePath)) beforeText = await ReadPrefixTextAsync(beforePath, truncatedPreviewLimit, ct);
                if (File.Exists(afterPath)) afterText = await ReadPrefixTextAsync(afterPath, truncatedPreviewLimit, ct);
            }
            (_, _, unified) = ComputeDiff(beforeText ?? "", afterText ?? "", file.PreviousPath ?? file.Path, file.Path);
        }

        return new(artifactId, fileId, file.Path, file.PreviousPath, file.Kind, file.IsBinary, file.HasPropertyChanges,
            beforeText, afterText, unified, file.Truncated,
            file.BeforeSizeBytes.ToString(CultureInfo.InvariantCulture),
            file.AfterSizeBytes.ToString(CultureInfo.InvariantCulture),
            file.BeforeProperties, file.AfterProperties);
    }

    public static (int Added, int Deleted, string UnifiedDiff) ComputeDiff(string beforeText, string afterText, string oldName, string newName)
    {
        var a = SplitLines(beforeText);
        var b = SplitLines(afterText);
        if (a.Length == 0 && b.Length == 0) return (0, 0, "");

        // Myers/LCS DP bounded to reasonable text line counts; falls back to full block diff for very large files.
        if ((long)a.Length * b.Length > 1_500_000)
        {
            var sbLarge = new StringBuilder();
            sbLarge.AppendLine($"--- a/{oldName}");
            sbLarge.AppendLine($"+++ b/{newName}");
            foreach (var line in a) sbLarge.AppendLine("-" + line);
            foreach (var line in b) sbLarge.AppendLine("+" + line);
            return (b.Length, a.Length, sbLarge.ToString());
        }

        var n = a.Length;
        var m = b.Length;
        var dp = new int[n + 1, m + 1];
        for (var i = n - 1; i >= 0; i--)
        {
            for (var j = m - 1; j >= 0; j--)
            {
                dp[i, j] = a[i] == b[j]
                    ? dp[i + 1, j + 1] + 1
                    : Math.Max(dp[i + 1, j], dp[i, j + 1]);
            }
        }

        var ops = new List<(char Op, string Line)>();
        int x = 0, y = 0;
        var added = 0;
        var deleted = 0;
        while (x < n && y < m)
        {
            if (a[x] == b[y]) { ops.Add((' ', a[x])); x++; y++; }
            else if (dp[x + 1, y] >= dp[x, y + 1]) { ops.Add(('-', a[x])); deleted++; x++; }
            else { ops.Add(('+', b[y])); added++; y++; }
        }
        while (x < n) { ops.Add(('-', a[x++])); deleted++; }
        while (y < m) { ops.Add(('+', b[y++])); added++; }

        var sb = new StringBuilder();
        sb.AppendLine($"--- a/{oldName}");
        sb.AppendLine($"+++ b/{newName}");
        sb.AppendLine($"@@ -1,{n} +1,{m} @@");
        foreach (var (op, line) in ops)
            sb.Append(op).AppendLine(line);
        return (added, deleted, sb.ToString());
    }

    private static async Task<string> ReadPrefixTextAsync(string path, int maxBytes, CancellationToken ct)
    {
        var buffer = new byte[maxBytes];
        await using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        var read = await fs.ReadAsync(buffer.AsMemory(0, maxBytes), ct);
        // Trim any trailing incomplete multi-byte UTF-8 sequence before decoding.
        while (read > 0 && (buffer[read - 1] & 0b1100_0000) == 0b1000_0000) read--;
        if (read > 0 && (buffer[read - 1] & 0b1000_0000) != 0 && (buffer[read - 1] & 0b1100_0000) == 0b1100_0000) read--;
        return Encoding.UTF8.GetString(buffer, 0, read);
    }

    private static string[] SplitLines(string text)
    {
        if (string.IsNullOrEmpty(text)) return [];
        var normalized = text.Replace("\r\n", "\n");
        var lines = normalized.Split('\n');
        if (lines.Length > 0 && lines[^1] == "") lines = lines[..^1];
        return lines;
    }
}
