using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace AssetManager.Core;

public sealed record MetadataBackupResult
{
    public bool Success { get; init; }
    public string Message { get; init; } = "";
    public int Total { get; init; }
}

/// <summary>把元数据（标签 / 备注 / 评分）导出为 JSON，或从备份恢复 / 迁移到新库。</summary>
public static class MetadataBackup
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private sealed class BackupFile
    {
        public string Format { get; set; } = "asset-manager-metadata-backup";
        public int Version { get; set; } = 1;
        public string RootPath { get; set; } = "";
        public string ExportedUtc { get; set; } = "";
        public List<BackupEntry> Entries { get; set; } = new();
    }

    private sealed class BackupEntry
    {
        public string RelativePath { get; set; } = "";
        public List<string> Tags { get; set; } = new();
        public string Note { get; set; } = "";
        public int Rating { get; set; }
        public string UpdatedUtc { get; set; } = "";
        public string? AiProcessedUtc { get; set; }
        public string? ReversePrompt { get; set; }
    }

    public static MetadataBackupResult Export(IEnumerable<AssetMetadata> metadata, string rootPath, string destinationFile)
    {
        try
        {
            var file = new BackupFile
            {
                RootPath = rootPath,
                ExportedUtc = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture),
                Entries = metadata
                    .Where(m => m.RelativePath.Length > 0)
                    .Select(m => new BackupEntry
                    {
                        RelativePath = m.RelativePath,
                        Tags = m.Tags.ToList(),
                        Note = m.Note,
                        Rating = m.Rating,
                        UpdatedUtc = m.UpdatedUtc.ToString("O", CultureInfo.InvariantCulture),
                        AiProcessedUtc = m.AiProcessedUtc?.ToString("O", CultureInfo.InvariantCulture),
                        ReversePrompt = m.ReversePrompt
                    })
                    .ToList()
            };

            var dir = Path.GetDirectoryName(Path.GetFullPath(destinationFile));
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(destinationFile, JsonSerializer.Serialize(file, JsonOptions));
            return new MetadataBackupResult
            {
                Success = true,
                Total = file.Entries.Count,
                Message = $"已导出 {file.Entries.Count} 条元数据备份"
            };
        }
        catch (Exception ex)
        {
            return new MetadataBackupResult { Success = false, Message = "导出失败：" + ex.Message };
        }
    }

    public static MetadataBackupResult Import(IndexStore store, string backupFile, bool merge)
    {
        try
        {
            if (!File.Exists(backupFile))
                return new MetadataBackupResult { Success = false, Message = "备份文件不存在：" + backupFile };

            var json = File.ReadAllText(backupFile);
            var file = JsonSerializer.Deserialize<BackupFile>(json, JsonOptions);
            if (file?.Entries is null)
                return new MetadataBackupResult { Success = false, Message = "备份文件格式不正确" };

            var imported = 0;
            foreach (var entry in file.Entries)
            {
                string rel;
                try { rel = LibraryPaths.NormalizeRelative(entry.RelativePath); }
                catch { continue; }
                if (rel.Length == 0) continue;

                if (merge)
                {
                    var current = store.GetMetadata(rel);
                    var tags = current.Tags.ToList();
                    foreach (var tag in entry.Tags)
                    {
                        if (!tags.Any(t => t.Equals(tag, StringComparison.OrdinalIgnoreCase)))
                            tags.Add(tag);
                    }
                    var note = string.IsNullOrEmpty(current.Note) ? entry.Note : current.Note;
                    var rating = current.Rating > 0 ? current.Rating : entry.Rating;
                    store.SetMetadata(rel, tags, note, rating);
                }
                else
                {
                    store.SetMetadata(rel, entry.Tags, entry.Note, entry.Rating);
                }
                if (!string.IsNullOrWhiteSpace(entry.AiProcessedUtc) &&
                    DateTime.TryParse(entry.AiProcessedUtc, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var aiTime))
                {
                    store.MarkAiProcessed(rel, aiTime.ToUniversalTime());
                }
                if (!string.IsNullOrEmpty(entry.ReversePrompt))
                {
                    store.SetReversePrompt(rel, entry.ReversePrompt);
                }
                imported++;
            }

            store.AddAudit("ui", "import_metadata", null, $"从备份恢复 {imported} 条（{(merge ? "合并" : "覆盖")}）");
            return new MetadataBackupResult
            {
                Success = true,
                Total = imported,
                Message = $"已从备份恢复 {imported} 条元数据（{(merge ? "合并模式" : "覆盖模式")}）"
            };
        }
        catch (Exception ex)
        {
            return new MetadataBackupResult { Success = false, Message = "恢复失败：" + ex.Message };
        }
    }
}
