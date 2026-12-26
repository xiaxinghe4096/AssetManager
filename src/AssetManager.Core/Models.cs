namespace AssetManager.Core;

public sealed record AssetRecord
{
    public required string RelativePath { get; init; }
    public required string Name { get; init; }
    public string Extension { get; init; } = "";
    public bool IsDirectory { get; init; }
    public long Size { get; init; }
    public DateTime ModifiedUtc { get; init; }
    public DateTime CreatedUtc { get; init; }
}

public sealed record AssetMetadata
{
    public string RelativePath { get; init; } = "";
    public IReadOnlyList<string> Tags { get; init; } = Array.Empty<string>();
    public string Note { get; init; } = "";
    public int Rating { get; init; }
    public DateTime UpdatedUtc { get; init; }
    /// <summary>最近一次被 AI 智能处理（命名 / 描述 / 标签 / 分类）的时间。</summary>
    public DateTime? AiProcessedUtc { get; init; }
    public bool IsAiProcessed => AiProcessedUtc.HasValue;
    /// <summary>反推或手动记录的中文提示词。</summary>
    public string ReversePrompt { get; init; } = "";
}

public sealed record AssetItem
{
    public required string RelativePath { get; init; }
    public required string Name { get; init; }
    public string Extension { get; init; } = "";
    public bool IsDirectory { get; init; }
    public long Size { get; init; }
    public DateTime ModifiedUtc { get; init; }
    public DateTime CreatedUtc { get; init; }
    public IReadOnlyList<string> Tags { get; init; } = Array.Empty<string>();
    public string Note { get; init; } = "";
    public int Rating { get; init; }
    /// <summary>图片 / 视频宽度像素（来自媒体索引，未索引时为 0）。</summary>
    public int Width { get; init; }
    /// <summary>图片 / 视频高度像素（来自媒体索引，未索引时为 0）。</summary>
    public int Height { get; init; }
    /// <summary>高宽比（高度 / 宽度），用于瀑布流布局。</summary>
    public double Aspect { get; init; }
    /// <summary>主色调分类：red/orange/yellow/green/cyan/blue/purple/magenta/monochrome。</summary>
    public string ColorBucket { get; init; } = "";
    /// <summary>主色调十六进制，如 #A1B2C3。</summary>
    public string DominantColor { get; init; } = "";
    public bool IsAi { get; init; }
    public string AiModel { get; init; } = "";
    /// <summary>被 AI 智能处理过的时间；展示 AI 处理标志用。</summary>
    public DateTime? AiProcessedUtc { get; init; }
    public bool IsAiProcessed => AiProcessedUtc.HasValue;
    /// <summary>反推或手动记录的中文提示词。</summary>
    public string ReversePrompt { get; init; } = "";
}

/// <summary>媒体索引记录：尺寸、主色调、AI 生成信息等，按路径缓存到 SQLite。</summary>
public sealed record AssetMediaRecord
{
    public required string RelativePath { get; init; }
    public long Size { get; init; }
    public DateTime ModifiedUtc { get; init; }
    public long ModifiedTicks => ModifiedUtc.Ticks;
    public int Width { get; init; }
    public int Height { get; init; }
    public double Aspect { get; init; }
    public double DurationSeconds { get; init; }
    public bool IsAi { get; init; }
    public string AiProvider { get; init; } = "";
    public string AiModel { get; init; } = "";
    public string AiPositivePrompt { get; init; } = "";
    public string AiNegativePrompt { get; init; } = "";
    public string AiSampler { get; init; } = "";
    public string AiScheduler { get; init; } = "";
    public string AiSeed { get; init; } = "";
    public string DominantColor { get; init; } = "";
    public string ColorBucket { get; init; } = "";
    public double Brightness { get; init; }
    public DateTime UpdatedUtc { get; init; }
}

public sealed record MediaIndexResult
{
    public int Indexed { get; init; }
    public int Total { get; init; }
    public string Message { get; init; } = "";
}

public sealed record PromptExportResult
{
    public bool Success { get; init; }
    public int Count { get; init; }
    public string FilePath { get; init; } = "";
    public string Message { get; init; } = "";
}

public sealed record SearchQuery
{
    public string? Text { get; init; }
    public string? Tag { get; init; }
    /// <summary>多个标签的筛选列表；默认全部满足（AND），TagMatchAny=true 时任一满足（OR）。</summary>
    public IReadOnlyList<string>? Tags { get; init; }
    /// <summary>多个标签是否采用“任一匹配”（OR）；默认 false 为“全部匹配”（AND）。</summary>
    public bool TagMatchAny { get; init; }
    /// <summary>最低评分（0-5），达到或超过才返回。</summary>
    public int? MinRating { get; init; }
    public IReadOnlyList<string>? Extensions { get; init; }
    /// <summary>true 只搜文件夹，false 只搜文件，null 两者都搜。</summary>
    public bool? DirectoriesOnly { get; init; }
    public long? MinSize { get; init; }
    public long? MaxSize { get; init; }
    public DateTime? ModifiedAfterUtc { get; init; }
    public DateTime? ModifiedBeforeUtc { get; init; }
    /// <summary>按创建时间过滤（导入时间等）。</summary>
    public DateTime? CreatedAfterUtc { get; init; }
    /// <summary>true 只返回未标注（无标签、无评分、无备注）的条目。</summary>
    public bool UnannotatedOnly { get; init; }
    /// <summary>true 只看 AI 生成图片，false 排除 AI 生成图片，null 不限。</summary>
    public bool? AiOnly { get; init; }
    public string? AiModel { get; init; }
    public string? AiProvider { get; init; }
    /// <summary>在 AI 正面 / 负面提示词中匹配关键词。</summary>
    public string? PromptText { get; init; }
    public int? MinWidth { get; init; }
    public int? MaxWidth { get; init; }
    public int? MinHeight { get; init; }
    public int? MaxHeight { get; init; }
    /// <summary>landscape（横）/ portrait（竖）/ square（方）。</summary>
    public string? Orientation { get; init; }
    public double? MinDuration { get; init; }
    public double? MaxDuration { get; init; }
    /// <summary>主色调分类或 dark / light。</summary>
    public string? Color { get; init; }
    public int Limit { get; init; } = 200;

    /// <summary>查询是否需要读取媒体 / AI / 色彩索引。</summary>
    public bool NeedsMediaIndex =>
        !string.IsNullOrWhiteSpace(Text) || AiOnly.HasValue ||
        !string.IsNullOrWhiteSpace(AiModel) || !string.IsNullOrWhiteSpace(AiProvider) ||
        !string.IsNullOrWhiteSpace(PromptText) || MinWidth.HasValue || MaxWidth.HasValue ||
        MinHeight.HasValue || MaxHeight.HasValue || !string.IsNullOrWhiteSpace(Orientation) ||
        MinDuration.HasValue || MaxDuration.HasValue || !string.IsNullOrWhiteSpace(Color);
}

/// <summary>导入时目标位置已有同名项的处理策略。</summary>
public enum ImportConflictPolicy
{
    /// <summary>保留两者：自动追加 “ (1)” 之类的后缀。</summary>
    KeepBoth,
    /// <summary>覆盖已有文件 / 文件夹。</summary>
    Overwrite,
    /// <summary>跳过同名项。</summary>
    Skip
}

/// <summary>“最近删除”（库内回收站）中的一条记录。</summary>
public sealed record TrashEntry
{
    public long Id { get; init; }
    public required string OriginalRelativePath { get; init; }
    public required string TrashRelativePath { get; init; }
    public required string Name { get; init; }
    public bool IsDirectory { get; init; }
    public long Size { get; init; }
    public DateTime DeletedUtc { get; init; }
}

public enum BatchRenameMode
{
    PrefixSuffix,
    FindReplace,
    Numbering
}

public sealed record BatchRenameOptions
{
    public BatchRenameMode Mode { get; init; } = BatchRenameMode.PrefixSuffix;
    public string Prefix { get; init; } = "";
    public string Suffix { get; init; } = "";
    public string Find { get; init; } = "";
    public string ReplaceWith { get; init; } = "";
    public bool FindCaseSensitive { get; init; }
    /// <summary>编号模板，支持 {name}（原主文件名）与 {n}（序号）占位符，例如 "{name}_{n}"。</summary>
    public string NumberTemplate { get; init; } = "{name}_{n}";
    public int StartNumber { get; init; } = 1;
    public int Padding { get; init; } = 3;
    public bool PreserveExtension { get; init; } = true;
}

public sealed record OperationStep
{
    public required string Action { get; init; }
    public string? Source { get; init; }
    public string? Destination { get; init; }
    public string? Message { get; init; }
}

public sealed record OperationResult
{
    public bool Success { get; init; }
    public bool DryRun { get; init; }
    public bool Cancelled { get; init; }
    public string Message { get; init; } = "";
    public IReadOnlyList<OperationStep> Steps { get; init; } = Array.Empty<OperationStep>();
    public IReadOnlyList<string> Errors { get; init; } = Array.Empty<string>();
}

/// <summary>某个文件夹下所有子文件夹中的文件。</summary>
public sealed record SubfolderContents
{
    public IReadOnlyList<AssetItem> Items { get; init; } = Array.Empty<AssetItem>();
    public bool HasMore { get; init; }
}

/// <summary>文件夹统一视图内容：直接子项（子文件夹与文件）+ 所有子文件夹中的文件。</summary>
public sealed record FolderContents
{
    public IReadOnlyList<AssetItem> Items { get; init; } = Array.Empty<AssetItem>();
    public bool HasMore { get; init; }
}

public sealed record ScanResult
{
    public int FileCount { get; init; }
    public int DirectoryCount { get; init; }
    public int Upserted { get; init; }
    public int Removed { get; init; }
    public string Message { get; init; } = "";
}

public sealed record IndexReplaceResult
{
    public int Upserted { get; init; }
    public int Removed { get; init; }
    public IReadOnlyList<string> AddedPaths { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> RemovedPaths { get; init; } = Array.Empty<string>();
}

public sealed record FileHashRecord
{
    public required string RelativePath { get; init; }
    public long Size { get; init; }
    public long ModifiedTicks { get; init; }
    public string? Sha256 { get; init; }
    public string? DHash { get; init; }
    public DateTime UpdatedUtc { get; init; }
}

public sealed record LibraryStats
{
    public string RootPath { get; init; } = "";
    public int FileCount { get; init; }
    public int DirectoryCount { get; init; }
    public int MetadataCount { get; init; }
    public long TotalBytes { get; init; }
}

public sealed record AuditEntry
{
    public long Id { get; init; }
    public DateTime TimestampUtc { get; init; }
    public string Actor { get; init; } = "";
    public string Action { get; init; } = "";
    public string? RelativePath { get; init; }
    public string? Detail { get; init; }
}
