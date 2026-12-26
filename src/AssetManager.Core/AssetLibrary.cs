namespace AssetManager.Core;

/// <summary>
/// 资产库的统一入口：界面、CLI、MCP 都通过它操作同一个内核。
/// 目录浏览直接读真实磁盘；搜索 / 标签走 SQLite 索引；文件监听保持索引实时。
/// </summary>
public sealed class AssetLibrary : IDisposable
{
    private enum ChangeKind { Upsert, Delete, Rename, Resync }

    private sealed record FsChange(ChangeKind Kind, string Path, string? OldPath);

    private readonly object _changeLock = new();
    private readonly List<FsChange> _changes = new();
    private FileSystemWatcher? _watcher;
    private Timer? _debounceTimer;
    private bool _disposed;

    private readonly object _cacheLock = new();
    private readonly Dictionary<string, SubfolderContents> _subfolderCache = new(StringComparer.OrdinalIgnoreCase);
    private int _cacheVersion;
    private readonly object _mediaIndexLock = new();

    public LibraryPaths Paths { get; }
    public IndexStore Store { get; }
    public LibraryIndexer Indexer { get; }
    public FileOperations Files { get; }
    public ThumbnailService Thumbnails { get; }
    public DuplicateFinder Duplicates { get; }
    public string RootPath => Paths.RootPath;
    public bool IsWatching => _watcher is not null;

    /// <summary>文件监听发现变化并完成索引更新后触发（可能在后台线程）。</summary>
    public event Action? IndexChanged;

    public AssetLibrary(string rootPath)
    {
        Paths = new LibraryPaths(rootPath);
        Store = new IndexStore(Paths);
        Store.Initialize();
        Indexer = new LibraryIndexer(Paths, Store);
        Files = new FileOperations(Paths, Store, Indexer);
        Thumbnails = new ThumbnailService(Paths);
        Duplicates = new DuplicateFinder(Paths, Store);
    }

    public static AssetLibrary Open(string rootPath) => new(rootPath);

    public ScanResult SyncNow()
    {
        var result = Indexer.Sync();
        InvalidateCaches();
        return result;
    }

    /// <summary>文件 / 索引发生变化时调用：清空子文件夹内容缓存与文件夹预览签名缓存。</summary>
    public void InvalidateCaches()
    {
        lock (_cacheLock)
        {
            _cacheVersion++;
            _subfolderCache.Clear();
        }
        Thumbnails.InvalidateFolderPreviewCache();
    }

    private void InvalidateSubfolderCache()
    {
        lock (_cacheLock)
        {
            _cacheVersion++;
            _subfolderCache.Clear();
        }
    }

    /// <summary>直接读取磁盘上某个文件夹的直接子项（保证与本地文件夹结构完全一致）。</summary>
    public IReadOnlyList<AssetItem> ListDirectory(string relativeFolder)
    {
        var rel = LibraryPaths.NormalizeRelative(relativeFolder);
        var full = Paths.ToFull(rel);
        if (!Directory.Exists(full))
            throw new DirectoryNotFoundException($"文件夹不存在：{Display(rel)}");

        var metadata = Store.GetAllMetadata();
        var records = new List<(AssetRecord Record, AssetMetadata? Meta)>();

        IEnumerable<FileSystemInfo> entries;
        try
        {
            entries = new DirectoryInfo(full).EnumerateFileSystemInfos();
        }
        catch
        {
            return Array.Empty<AssetItem>();
        }

        foreach (var info in entries)
        {
            if (LibraryIndexer.ShouldSkip(info)) continue;
            var record = Indexer.TryCreateRecord(info);
            if (record is null) continue;

            metadata.TryGetValue(record.RelativePath, out var meta);
            records.Add((record, meta));
        }

        var media = Store.GetMediaForPaths(records.Where(r => !r.Record.IsDirectory).Select(r => r.Record.RelativePath));
        var items = records.Select(r =>
        {
            media.TryGetValue(r.Record.RelativePath, out var mediaRecord);
            return ToItem(r.Record, r.Meta, mediaRecord);
        });

        return items
            .OrderByDescending(i => i.IsDirectory)
            .ThenBy(i => i.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// 递归收集某文件夹下所有子文件夹中的文件（不包含当前目录的直接文件），用于文件夹统一视图。
    /// </summary>
    public SubfolderContents ListSubfolderContents(string relativeFolder, int limit = 400)
    {
        var rel = LibraryPaths.NormalizeRelative(relativeFolder);
        limit = Math.Max(1, limit);
        string cacheKey;
        lock (_cacheLock)
        {
            cacheKey = $"{_cacheVersion}|{limit}|{rel}";
            if (_subfolderCache.TryGetValue(cacheKey, out var cached))
                return cached;
        }

        var full = Paths.ToFull(rel);
        if (!Directory.Exists(full)) return new SubfolderContents();

        var metadata = Store.GetAllMetadata();
        var collected = new List<(AssetRecord Record, AssetMetadata? Meta)>();
        var hasMore = false;
        var queue = new Queue<DirectoryInfo>();
        try
        {
            foreach (var sub in new DirectoryInfo(full).EnumerateDirectories()
                         .Where(d => !LibraryIndexer.ShouldSkip(d))
                         .OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase))
                queue.Enqueue(sub);
        }
        catch
        {
            return new SubfolderContents();
        }

        while (queue.Count > 0 && !hasMore)
        {
            var dir = queue.Dequeue();
            try
            {
                foreach (var sub in dir.EnumerateDirectories()
                             .Where(d => !LibraryIndexer.ShouldSkip(d))
                             .OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase))
                    queue.Enqueue(sub);

                foreach (var file in dir.EnumerateFiles()
                             .Where(f => !LibraryIndexer.ShouldSkip(f))
                             .OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase))
                {
                    var record = Indexer.TryCreateRecord(file);
                    if (record is null) continue;
                    if (collected.Count >= limit)
                    {
                        hasMore = true;
                        break;
                    }
                    metadata.TryGetValue(record.RelativePath, out var meta);
                    collected.Add((record, meta));
                }
            }
            catch
            {
                // 无权限目录跳过
            }
        }

        var media = Store.GetMediaForPaths(collected.Select(c => c.Record.RelativePath));
        var items = new List<AssetItem>(collected.Count);
        foreach (var entry in collected)
        {
            media.TryGetValue(entry.Record.RelativePath, out var mediaRecord);
            items.Add(ToItem(entry.Record, entry.Meta, mediaRecord));
        }

        var result = new SubfolderContents { Items = items, HasMore = hasMore };
        lock (_cacheLock)
        {
            if (_subfolderCache.Count > 24) _subfolderCache.Clear();
            _subfolderCache[cacheKey] = result;
        }
        return result;
    }

    /// <summary>
    /// 文件夹统一视图：直接子项（子文件夹与文件）加上所有子文件夹内的文件，供单窗口一次展示。
    /// </summary>
    public FolderContents ListFolderContents(string relativeFolder, int subfolderLimit = 5000)
    {
        var direct = ListDirectory(relativeFolder);
        var sub = ListSubfolderContents(relativeFolder, subfolderLimit);
        if (sub.Items.Count == 0)
            return new FolderContents { Items = direct, HasMore = false };

        var combined = new List<AssetItem>(direct.Count + sub.Items.Count);
        combined.AddRange(direct);
        combined.AddRange(sub.Items);
        return new FolderContents { Items = combined, HasMore = sub.HasMore };
    }

    /// <summary>读取单个条目的实时信息（磁盘优先，元数据来自索引）。</summary>
    public AssetItem? GetItem(string relativePath)
    {
        var rel = LibraryPaths.NormalizeRelative(relativePath);
        if (rel.Length == 0) return null;

        var full = Paths.ToFull(rel);
        AssetRecord? record = null;
        if (Directory.Exists(full)) record = Indexer.TryCreateRecord(new DirectoryInfo(full));
        else if (File.Exists(full)) record = Indexer.TryCreateRecord(new FileInfo(full));
        record ??= Store.GetAsset(rel);
        if (record is null) return null;

        var meta = Store.GetMetadata(record.RelativePath);
        var media = record.IsDirectory ? null : Store.GetMedia(record.RelativePath);
        return ToItem(record, meta, media);
    }

    private static AssetItem ToItem(AssetRecord record, AssetMetadata? meta, AssetMediaRecord? media = null) => new()
    {
        RelativePath = record.RelativePath,
        Name = record.Name,
        Extension = record.Extension,
        IsDirectory = record.IsDirectory,
        Size = record.Size,
        ModifiedUtc = record.ModifiedUtc,
        CreatedUtc = record.CreatedUtc,
        Tags = meta?.Tags ?? Array.Empty<string>(),
        Note = meta?.Note ?? "",
        Rating = meta?.Rating ?? 0,
        Width = media?.Width ?? 0,
        Height = media?.Height ?? 0,
        Aspect = media?.Aspect ?? 0,
        ColorBucket = media?.ColorBucket ?? "",
        DominantColor = media?.DominantColor ?? "",
        IsAi = media?.IsAi ?? false,
        AiModel = media?.AiModel ?? "",
        AiProcessedUtc = meta?.AiProcessedUtc,
        ReversePrompt = meta?.ReversePrompt ?? ""
    };

    public AssetMetadata GetMetadata(string relativePath) => Store.GetMetadata(relativePath);

    public AssetMetadata SaveMetadata(string relativePath, IEnumerable<string>? tags, string? note, int rating,
        string actor = "ui", string? reversePrompt = null)
    {
        var rel = LibraryPaths.NormalizeRelative(relativePath);
        if (rel.Length == 0) throw new InvalidOperationException("不能给库根目录设置元数据");

        var full = Paths.ToFull(rel);
        if (!File.Exists(full) && !Directory.Exists(full))
            throw new FileNotFoundException($"资产不存在：{rel}");

        var meta = Store.SetMetadata(rel, tags, note, rating, reversePrompt);
        Store.SetFileLink(rel, FileIdentity.Get(full));
        Store.AddAudit(actor, "update_metadata", rel, $"tags=[{string.Join(",", meta.Tags)}] rating={meta.Rating}");
        InvalidateSubfolderCache();
        return meta;
    }

    /// <summary>保存 / 清除素材的中文提示词（反推提示词框），保留其它元数据。</summary>
    public AssetMetadata SaveReversePrompt(string relativePath, string? prompt, string actor = "ui")
    {
        var rel = LibraryPaths.NormalizeRelative(relativePath);
        if (rel.Length == 0) throw new InvalidOperationException("不能给库根目录设置元数据");
        var full = Paths.ToFull(rel);
        if (!File.Exists(full) && !Directory.Exists(full))
            throw new FileNotFoundException($"资产不存在：{rel}");
        var meta = Store.SetReversePrompt(rel, prompt);
        Store.AddAudit(actor, "update_prompt", rel, "更新提示词");
        InvalidateSubfolderCache();
        return meta;
    }

    /// <summary>把素材标记为“已被 AI 智能处理”，用于在缩略图上显示 AI 标志；保留已有标签 / 备注 / 评分。</summary>
    public AssetMetadata MarkAiProcessed(string relativePath, string actor = "ui", DateTime? timestamp = null)
    {
        var rel = LibraryPaths.NormalizeRelative(relativePath);
        if (rel.Length == 0) throw new InvalidOperationException("不能给库根目录设置元数据");
        var meta = Store.MarkAiProcessed(rel, timestamp);
        Store.AddAudit(actor, "ai_process", rel, "标记为已由 AI 智能处理");
        InvalidateSubfolderCache();
        return meta;
    }

    /// <summary>
    /// 增量建立媒体索引（尺寸 / 主色调 / 时长 / AI 提示词与模型），只处理新增或已变化的文件。
    /// </summary>
    public MediaIndexResult EnsureMediaIndex(IProgress<string>? progress = null, CancellationToken cancellationToken = default)
    {
        lock (_mediaIndexLock)
        {
            var dirty = Store.GetAssetsNeedingMediaIndex(MediaInsightsService.IndexedExtensions);
            if (dirty.Count == 0)
                return new MediaIndexResult { Indexed = 0, Total = 0, Message = "媒体 / AI 索引已是最新" };

            var processed = 0;
            var batch = new List<AssetMediaRecord>(32);
            foreach (var record in dirty)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    batch.Add(MediaInsightsService.Analyze(Paths, record));
                }
                catch
                {
                    batch.Add(new AssetMediaRecord
                    {
                        RelativePath = record.RelativePath,
                        Size = record.Size,
                        ModifiedUtc = record.ModifiedUtc,
                        UpdatedUtc = DateTime.UtcNow
                    });
                }
                processed++;
                if (processed % 20 == 0 || processed == dirty.Count)
                    progress?.Report($"正在分析媒体 / AI 信息 {processed}/{dirty.Count}：{record.Name}");
                if (batch.Count >= 32)
                {
                    Store.UpsertMediaRecords(batch);
                    batch.Clear();
                }
            }
            if (batch.Count > 0) Store.UpsertMediaRecords(batch);
            return new MediaIndexResult
            {
                Indexed = processed,
                Total = dirty.Count,
                Message = $"媒体 / AI 索引已更新 {processed} 项"
            };
        }
    }

    /// <summary>只为指定路径刷新媒体索引（未变化的文件跳过）。</summary>
    public MediaIndexResult EnsureMediaForPaths(IEnumerable<string> relativePaths, IProgress<string>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var paths = relativePaths
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(LibraryPaths.NormalizeRelative)
            .Where(p => p.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (paths.Count == 0)
            return new MediaIndexResult { Indexed = 0, Total = 0, Message = "没有需要分析的路径" };

        lock (_mediaIndexLock)
        {
            var existing = Store.GetMediaForPaths(paths);
            var batch = new List<AssetMediaRecord>();
            var processed = 0;
            foreach (var rel in paths)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    var full = Paths.ToFull(rel);
                    if (!File.Exists(full) && !Directory.Exists(full)) continue;
                    var info = new FileInfo(full);
                    if (existing.TryGetValue(rel, out var cached) &&
                        cached.Size == info.Length && cached.ModifiedTicks == info.LastWriteTimeUtc.Ticks)
                        continue;
                    var record = Indexer.TryCreateRecord(info);
                    if (record is null) continue;
                    batch.Add(MediaInsightsService.Analyze(Paths, record));
                    processed++;
                    if (processed % 20 == 0) progress?.Report($"正在分析媒体 / AI 信息 {processed}/{paths.Count}：{record.Name}");
                }
                catch
                {
                    // 单个文件失败不影响其他文件
                }
            }
            if (batch.Count > 0) Store.UpsertMediaRecords(batch);
            return new MediaIndexResult
            {
                Indexed = batch.Count,
                Total = paths.Count,
                Message = batch.Count == 0 ? "所选条目媒体索引已是最新" : $"媒体 / AI 索引已更新 {batch.Count} 项"
            };
        }
    }

    /// <summary>导出 AI 提示词清单。relativePaths 为 null 时导出全库所有带 AI 元数据的图片。</summary>
    public PromptExportResult ExportPrompts(IEnumerable<string>? relativePaths, string destinationFile,
        IProgress<string>? progress = null)
    {
        if (relativePaths is not null)
        {
            EnsureMediaForPaths(relativePaths, progress);
            return PromptExporter.Export(Store, relativePaths, destinationFile);
        }
        EnsureMediaIndex(progress);
        return PromptExporter.Export(Store, null, destinationFile);
    }

    public IReadOnlyList<string> GetAiModels() => Store.GetDistinctAiModels();
    public IReadOnlyList<string> GetAiProviders() => Store.GetDistinctAiProviders();

    /// <summary>读取文件的技术信息（图片尺寸 / EXIF、视频、文档、字体、音频等）。</summary>
    public IReadOnlyDictionary<string, string> GetTechnicalInfo(string relativePath)
    {
        var full = Paths.ToFull(relativePath);
        return MediaInfoService.Get(full);
    }

    /// <summary>读取 AI 绘图工具写入图片的生成信息（提示词、模型、采样参数等）；没有则返回 null。</summary>
    public AiGenerationInfo? GetAiMetadata(string relativePath)
    {
        try
        {
            var full = Paths.ToFull(relativePath);
            return AiMetadataService.TryRead(full);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>把库内所有元数据（标签 / 备注 / 评分）导出为 JSON 备份。</summary>
    public MetadataBackupResult ExportMetadata(string destinationFile)
    {
        return MetadataBackup.Export(Store.GetAllMetadata().Values, RootPath, destinationFile);
    }

    /// <summary>从 JSON 备份恢复元数据；merge=true 合并标签而保留已有备注/评分，false 直接覆盖。</summary>
    public MetadataBackupResult ImportMetadata(string backupFile, bool merge)
    {
        return MetadataBackup.Import(Store, backupFile, merge);
    }

    public AssetMetadata UpdateMetadata(string relativePath, IEnumerable<string>? tags = null,
        string? note = null, int? rating = null, string actor = "mcp")
    {
        var current = Store.GetMetadata(relativePath);
        return SaveMetadata(
            relativePath,
            tags ?? current.Tags,
            note ?? current.Note,
            rating ?? current.Rating,
            actor);
    }

    public IReadOnlyList<AssetItem> Search(SearchQuery query)
    {
        if (query.NeedsMediaIndex) EnsureMediaIndex();
        return Store.Search(query);
    }

    public LibraryStats GetStats() => Store.GetStats();

    public IReadOnlyList<AuditEntry> GetAudit(int limit = 50) => Store.GetAudit(limit);

    // ---------- 最近删除 / 标签管理 ----------

    public IReadOnlyList<TrashEntry> GetTrash() => Files.GetTrash();
    public OperationResult RestoreTrash(long id, string actor = "ui") => Files.RestoreTrash(id, actor);
    public OperationResult RestoreAllTrash(string actor = "ui") => Files.RestoreAllTrash(actor);
    public OperationResult EmptyTrash(string actor = "ui") => Files.EmptyTrash(actor);

    public IReadOnlyDictionary<string, int> GetTagCounts() => Store.GetTagCounts();
    public int RenameTag(string oldTag, string newTag) => Store.RenameTag(oldTag, newTag);
    public int DeleteTag(string tag) => Store.DeleteTag(tag);

    public string ToFullPath(string relativePath) => Paths.ToFull(relativePath);
    public string ToRelativePath(string fullPath) => Paths.ToRelative(fullPath);

    /// <summary>
    /// 从资源管理器 / 桌面 / 其他软件导入文件或文件夹到库内指定目录。
    /// 库外来源采用复制（不改动原文件）；已经在库内的来源按移动处理，避免重复副本。
    /// 目标同名时自动追加 “ (1)” 之类的后缀。
    /// </summary>
    public OperationResult ImportExternal(IReadOnlyList<string> sourcePaths, string destinationFolderRelative, string actor = "ui",
        IProgress<string>? progress = null, CancellationToken cancellationToken = default, bool copyInternal = false,
        ImportConflictPolicy conflictPolicy = ImportConflictPolicy.KeepBoth)
    {
        var destRel = LibraryPaths.NormalizeRelative(destinationFolderRelative);
        var destFull = Paths.ToFull(destRel);
        if (!Directory.Exists(destFull))
            return new OperationResult { Success = false, Message = $"目标文件夹不存在：{Display(destRel)}" };
        if (sourcePaths.Count == 0)
            return new OperationResult { Success = false, Message = "没有可导入的文件或文件夹" };

        var errors = new List<string>();
        var steps = new List<OperationStep>();
        var internalRels = new List<string>();
        var externalPaths = new List<string>();
        var rootPrefix = Paths.RootPath.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;

        foreach (var raw in sourcePaths)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            string full;
            try { full = Path.GetFullPath(raw); }
            catch (Exception ex) { errors.Add($"{raw}：{ex.Message}"); continue; }

            if (!File.Exists(full) && !Directory.Exists(full))
            {
                errors.Add($"不存在：{full}");
                continue;
            }

            if (Paths.IsInsideRoot(full))
            {
                if (Paths.IsInMeta(full))
                {
                    errors.Add("不允许导入 .assetmanager 内部文件");
                    continue;
                }
                if (!copyInternal)
                {
                    internalRels.Add(Paths.ToRelative(full));
                    continue;
                }
                if (Directory.Exists(full))
                {
                    var srcPrefix = full.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
                    var targetPrefix = destFull.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
                    if (targetPrefix.StartsWith(srcPrefix, StringComparison.OrdinalIgnoreCase))
                    {
                        errors.Add($"不能把文件夹复制到它自己或子文件夹里：{Paths.ToRelative(full)}");
                        continue;
                    }
                }
            }

            // 防止把“包含库根目录的上级文件夹”复制进库内造成循环
            if (Directory.Exists(full))
            {
                var sourcePrefix = full.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
                if (rootPrefix.StartsWith(sourcePrefix, StringComparison.OrdinalIgnoreCase))
                {
                    errors.Add($"不能导入包含当前库根目录的文件夹：{full}");
                    continue;
                }
            }
            externalPaths.Add(full);
        }

        if (cancellationToken.IsCancellationRequested)
            return new OperationResult { Success = false, Cancelled = true, Message = "已取消导入" };

        var moved = 0;
        if (internalRels.Count > 0)
        {
            var moveResult = Files.Move(internalRels, destRel, confirmed: true, actor: actor);
            steps.AddRange(moveResult.Steps);
            errors.AddRange(moveResult.Errors);
            if (moveResult.Success) moved = moveResult.Steps.Count;
        }

        var copied = 0;
        var skipped = 0;
        var cancelled = false;
        var total = externalPaths.Count;
        for (var index = 0; index < total; index++)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                cancelled = true;
                break;
            }

            var full = externalPaths[index];
            string? destPath = null;
            var isDir = false;
            try
            {
                isDir = Directory.Exists(full);
                var name = isDir ? new DirectoryInfo(full).Name : Path.GetFileName(full);
                if (string.IsNullOrWhiteSpace(name)) continue;

                progress?.Report($"正在导入 {index + 1}/{total}：{name}");
                var directDest = Path.Combine(destFull, name);
                var conflict = File.Exists(directDest) || Directory.Exists(directDest);
                if (conflict)
                {
                    if (conflictPolicy == ImportConflictPolicy.Skip)
                    {
                        skipped++;
                        progress?.Report($"已跳过同名项：{name}");
                        continue;
                    }
                    if (conflictPolicy == ImportConflictPolicy.Overwrite)
                    {
                        try
                        {
                            if (Directory.Exists(directDest)) Directory.Delete(directDest, recursive: true);
                            else File.Delete(directDest);
                            if (Paths.IsInsideRoot(directDest) && !Paths.IsInMeta(directDest))
                                Indexer.RemovePath(directDest);
                            destPath = directDest;
                        }
                        catch (Exception ex)
                        {
                            errors.Add($"{name} 覆盖失败：{ex.Message}");
                            continue;
                        }
                    }
                    else
                    {
                        destPath = GetUniqueDestination(destFull, name, isDir);
                    }
                }
                else
                {
                    destPath = directDest;
                }

                CopyExternalEntry(full, destPath, isDir, name, progress, cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();

                var itemRel = Paths.ToRelative(destPath);
                Indexer.UpsertPathTree(destPath);
                Store.AddAudit(actor, "import", itemRel, $"从 {full} 复制导入");
                steps.Add(new OperationStep { Action = "import_copy", Source = full, Destination = itemRel });
                copied++;
            }
            catch (OperationCanceledException)
            {
                cancelled = true;
                SafeDeleteEntry(destPath, isDir);
                break;
            }
            catch (Exception ex)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    cancelled = true;
                    SafeDeleteEntry(destPath, isDir);
                    break;
                }
                errors.Add($"{full} 导入失败：{ex.Message}");
                SafeDeleteEntry(destPath, isDir);
            }
        }

        if (cancelled)
        {
            errors.Add("已取消导入");
            progress?.Report("已取消导入");
        }

        var parts = new List<string>();
        if (moved > 0) parts.Add($"已移动 {moved} 项");
        if (copied > 0) parts.Add($"已导入 {copied} 项（复制）");
        if (skipped > 0) parts.Add($"跳过同名 {skipped} 项");
        var message = cancelled
            ? (parts.Count > 0 ? string.Join("，", parts) + "，已取消剩余导入" : "已取消导入")
            : parts.Count > 0
                ? string.Join("，", parts) + (errors.Count > 0 ? $"；{errors.Count} 项失败" : "")
                : errors.Count > 0 ? "导入失败" : "没有可导入的文件或文件夹";

        return new OperationResult
        {
            Success = !cancelled && errors.Count == 0 && moved + copied + skipped > 0,
            Cancelled = cancelled,
            Message = message,
            Steps = steps,
            Errors = errors
        };
    }

    private static void SafeDeleteEntry(string? destPath, bool isDir)
    {
        if (string.IsNullOrEmpty(destPath)) return;
        try
        {
            if (isDir && Directory.Exists(destPath)) Directory.Delete(destPath, recursive: true);
            else if (File.Exists(destPath)) File.Delete(destPath);
        }
        catch
        {
            // 取消时清理未完成的副本失败不影响主流程
        }
    }

    private static string GetUniqueDestination(string destDir, string name, bool isDir)
    {
        var candidate = Path.Combine(destDir, name);
        if (!File.Exists(candidate) && !Directory.Exists(candidate)) return candidate;

        var baseName = isDir ? name : Path.GetFileNameWithoutExtension(name);
        var extension = isDir ? "" : Path.GetExtension(name);
        for (var i = 1; i < 100000; i++)
        {
            var next = Path.Combine(destDir, $"{baseName} ({i}){extension}");
            if (!File.Exists(next) && !Directory.Exists(next)) return next;
        }
        throw new IOException("无法生成不重复的文件名：" + name);
    }

    private static void CopyExternalEntry(string sourceFull, string destFull, bool isDir, string label,
        IProgress<string>? progress, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!isDir)
        {
            CopyFileStreaming(sourceFull, destFull, pct => progress?.Report($"正在复制：{label}（{pct}%）"), cancellationToken);
            return;
        }

        Directory.CreateDirectory(destFull);
        var sourceDir = new DirectoryInfo(sourceFull);
        foreach (var info in sourceDir.EnumerateFileSystemInfos())
        {
            if (LibraryIndexer.ShouldSkip(info)) continue;
            var childDest = Path.Combine(destFull, info.Name);
            if (info is DirectoryInfo sub)
                CopyExternalEntry(sub.FullName, childDest, isDir: true, label + "/" + info.Name, progress, cancellationToken);
            else if (info is FileInfo file)
                CopyExternalEntry(file.FullName, childDest, isDir: false, label + "/" + info.Name, progress, cancellationToken);
        }
    }

    private static void CopyFileStreaming(string sourceFull, string destFull, Action<int>? reportPercent,
        CancellationToken cancellationToken)
    {
        const int bufferSize = 1024 * 1024;
        using var source = new FileStream(sourceFull, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize, FileOptions.SequentialScan);
        using var target = new FileStream(destFull, FileMode.CreateNew, FileAccess.Write, FileShare.None, bufferSize);
        var buffer = new byte[bufferSize];
        var total = source.Length;
        long done = 0;
        var lastPercent = -1;
        int read;
        while ((read = source.Read(buffer, 0, buffer.Length)) > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            target.Write(buffer, 0, read);
            done += read;
            if (total > 0)
            {
                var percent = (int)(done * 100 / total);
                if (percent != lastPercent && (lastPercent < 0 || percent - lastPercent >= 5 || percent == 100))
                {
                    lastPercent = percent;
                    reportPercent?.Invoke(percent);
                }
            }
        }
    }

    // ---------- 文件监听 ----------

    public void StartWatching()
    {
        if (_disposed) throw new ObjectDisposedException(nameof(AssetLibrary));
        if (_watcher is not null) return;

        _debounceTimer = new Timer(_ => FlushChanges(), null, Timeout.Infinite, Timeout.Infinite);
        _watcher = new FileSystemWatcher(Paths.RootPath)
        {
            IncludeSubdirectories = true,
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName
                           | NotifyFilters.Size | NotifyFilters.LastWrite | NotifyFilters.CreationTime,
            InternalBufferSize = 64 * 1024
        };
        _watcher.Created += (_, e) => Enqueue(new FsChange(ChangeKind.Upsert, e.FullPath, null));
        _watcher.Changed += (_, e) => Enqueue(new FsChange(ChangeKind.Upsert, e.FullPath, null));
        _watcher.Deleted += (_, e) => Enqueue(new FsChange(ChangeKind.Delete, e.FullPath, null));
        _watcher.Renamed += (_, e) => Enqueue(new FsChange(ChangeKind.Rename, e.FullPath, e.OldFullPath));
        _watcher.Error += (_, _) => Enqueue(new FsChange(ChangeKind.Resync, "", null));
        _watcher.EnableRaisingEvents = true;
    }

    public void StopWatching()
    {
        if (_watcher is not null)
        {
            _watcher.EnableRaisingEvents = false;
            _watcher.Dispose();
            _watcher = null;
        }
        if (_debounceTimer is not null)
        {
            _debounceTimer.Dispose();
            _debounceTimer = null;
        }
    }

    private void Enqueue(FsChange change)
    {
        if (_disposed) return;

        if (change.Kind != ChangeKind.Resync)
        {
            if (IsInMetaArea(change.Path)) return;
            if (change.OldPath is not null && IsInMetaArea(change.OldPath)) return;
        }

        lock (_changeLock)
        {
            _changes.Add(change);
        }
        try
        {
            _debounceTimer?.Change(450, Timeout.Infinite);
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private bool IsInMetaArea(string fullPath)
    {
        try { return Paths.IsInMeta(fullPath); }
        catch { return false; }
    }

    private void FlushChanges()
    {
        List<FsChange> batch;
        lock (_changeLock)
        {
            if (_changes.Count == 0) return;
            batch = new List<FsChange>(_changes);
            _changes.Clear();
        }

        try
        {
            if (batch.Any(c => c.Kind == ChangeKind.Resync))
            {
                Indexer.Sync();
            }
            else
            {
                foreach (var change in batch)
                {
                    switch (change.Kind)
                    {
                        case ChangeKind.Upsert:
                            Indexer.UpsertPathTree(change.Path);
                            break;
                        case ChangeKind.Delete:
                            Indexer.RemovePath(change.Path);
                            break;
                        case ChangeKind.Rename:
                            if (change.OldPath is not null)
                                Indexer.HandleRenamed(change.OldPath, change.Path);
                            break;
                    }
                }
            }
        }
        catch
        {
            // 监听事件顺序错乱时退回全量同步
            try { Indexer.Sync(); } catch { }
        }

        InvalidateCaches();
        IndexChanged?.Invoke();
    }

    private static string Display(string rel) => rel.Length == 0 ? "（库根目录）" : rel;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        StopWatching();
    }
}
