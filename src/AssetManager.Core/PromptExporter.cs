using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace AssetManager.Core;

/// <summary>把 AI 提示词 / 模型 / 采样参数 / 标签导出为 CSV 或 JSON 清单。</summary>
public static class PromptExporter
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private sealed record PromptExportRow
    {
        public string RelativePath { get; init; } = "";
        public string Name { get; init; } = "";
        public string Provider { get; init; } = "";
        public string Model { get; init; } = "";
        public string PositivePrompt { get; init; } = "";
        public string NegativePrompt { get; init; } = "";
        public string Sampler { get; init; } = "";
        public string Scheduler { get; init; } = "";
        public string Seed { get; init; } = "";
        public string Size { get; init; } = "";
        public int Width { get; init; }
        public int Height { get; init; }
        public string DominantColor { get; init; } = "";
        public string Tags { get; init; } = "";
        public string Note { get; init; } = "";
        public int Rating { get; init; }
    }

    public static PromptExportResult Export(IndexStore store, IEnumerable<string>? relativePaths, string destinationFile)
    {
        if (string.IsNullOrWhiteSpace(destinationFile))
            return new PromptExportResult { Success = false, Message = "导出路径不能为空" };

        IReadOnlyList<AssetMediaRecord> media;
        if (relativePaths is null)
        {
            media = store.GetAllMedia();
        }
        else
        {
            var map = store.GetMediaForPaths(relativePaths);
            media = map.Values.ToList();
        }

        var metadata = store.GetAllMetadata();
        var rows = new List<PromptExportRow>();
        foreach (var m in media
                     .Where(m => m.IsAi || !string.IsNullOrWhiteSpace(m.AiPositivePrompt) ||
                                 !string.IsNullOrWhiteSpace(m.AiNegativePrompt) || !string.IsNullOrWhiteSpace(m.AiModel))
                     .OrderBy(m => m.RelativePath, StringComparer.OrdinalIgnoreCase))
        {
            metadata.TryGetValue(m.RelativePath, out var meta);
            rows.Add(new PromptExportRow
            {
                RelativePath = m.RelativePath,
                Name = LibraryPaths.GetName(m.RelativePath),
                Provider = m.AiProvider,
                Model = m.AiModel,
                PositivePrompt = m.AiPositivePrompt,
                NegativePrompt = m.AiNegativePrompt,
                Sampler = m.AiSampler,
                Scheduler = m.AiScheduler,
                Seed = m.AiSeed,
                Size = m.Width > 0 && m.Height > 0 ? $"{m.Width}×{m.Height}" : "",
                Width = m.Width,
                Height = m.Height,
                DominantColor = m.DominantColor,
                Tags = meta is null ? "" : string.Join(", ", meta.Tags),
                Note = meta?.Note ?? "",
                Rating = meta?.Rating ?? 0
            });
        }

        try
        {
            var dir = Path.GetDirectoryName(destinationFile);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var isJson = string.Equals(Path.GetExtension(destinationFile), ".json", StringComparison.OrdinalIgnoreCase);
            if (isJson)
            {
                var json = JsonSerializer.Serialize(rows, JsonOptions);
                File.WriteAllText(destinationFile, json, new UTF8Encoding(false));
            }
            else
            {
                var sb = new StringBuilder();
                sb.AppendLine("relative_path,name,provider,model,positive_prompt,negative_prompt,sampler,scheduler,seed,size,width,height,dominant_color,tags,note,rating");
                foreach (var row in rows)
                {
                    sb.Append(Csv(row.RelativePath)).Append(',')
                        .Append(Csv(row.Name)).Append(',')
                        .Append(Csv(row.Provider)).Append(',')
                        .Append(Csv(row.Model)).Append(',')
                        .Append(Csv(row.PositivePrompt)).Append(',')
                        .Append(Csv(row.NegativePrompt)).Append(',')
                        .Append(Csv(row.Sampler)).Append(',')
                        .Append(Csv(row.Scheduler)).Append(',')
                        .Append(Csv(row.Seed)).Append(',')
                        .Append(Csv(row.Size)).Append(',')
                        .Append(row.Width.ToString(CultureInfo.InvariantCulture)).Append(',')
                        .Append(row.Height.ToString(CultureInfo.InvariantCulture)).Append(',')
                        .Append(Csv(row.DominantColor)).Append(',')
                        .Append(Csv(row.Tags)).Append(',')
                        .Append(Csv(row.Note)).Append(',')
                        .Append(row.Rating.ToString(CultureInfo.InvariantCulture))
                        .AppendLine();
                }
                File.WriteAllText(destinationFile, sb.ToString(), new UTF8Encoding(true));
            }

            return new PromptExportResult
            {
                Success = true,
                Count = rows.Count,
                FilePath = destinationFile,
                Message = rows.Count == 0
                    ? $"未发现带 AI 元数据的图片，已导出空清单：{destinationFile}"
                    : $"已导出 {rows.Count} 条 AI 提示词清单：{destinationFile}"
            };
        }
        catch (Exception ex)
        {
            return new PromptExportResult
            {
                Success = false,
                Count = rows.Count,
                FilePath = destinationFile,
                Message = "导出失败：" + ex.Message
            };
        }
    }

    private static string Csv(string? value)
    {
        var text = value ?? "";
        if (text.Contains(',') || text.Contains('"') || text.Contains('\n') || text.Contains('\r'))
            return "\"" + text.Replace("\"", "\"\"") + "\"";
        return text;
    }
}
