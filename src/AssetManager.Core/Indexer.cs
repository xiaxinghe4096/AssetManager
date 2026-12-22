namespace AssetManager.Core;

/// <summary>扫描真实文件夹并维护 SQLite 索引。</summary>
public sealed class LibraryIndexer
{
    private readonly LibraryPaths _paths;
    private readonly IndexStore _store;
    private readonly object _syncRoot = new();

    public LibraryIndexer(LibraryPaths paths, IndexStore store)
    {
        _paths = paths;
        _store = store;
    }

    public static bool ShouldSkipName(string name) =>
        name.Equals(LibraryPaths.MetaDirName, StringComparison.OrdinalIgnoreCase);

    public static bool ShouldSkip(FileSystemInfo info)
    {
        if (ShouldSkipName(info.Name)) return true;
        try
        {
            // 跳过符号链接 / 联接点，避免循环和越界
            if ((info.Attributes & FileAttributes.ReparsePoint) != 0) return true;
        }
        catch
        {
            return true;
        }
        return false;
    }

    public AssetRecord? TryCreateRecord(FileSystemInfo info)
    {
        try
        {
            var full = info.FullName;
            if (!_paths.IsInsideRoot(full) || _paths.IsInMeta(full)) return null;

            if (info is DirectoryInfo dir)
            {
                var rel = _paths.ToRelative(full);
                if (rel.Length == 0) return null;
                return new AssetRecord
                {
                    RelativePath = rel,
                    Name = dir.Name,
                    Extension = "",
                    IsDirectory = true,
                    Size = 0,
                    ModifiedUtc = dir.LastWriteTimeUtc,
                    CreatedUtc = dir.CreationTimeUtc
                };
            }

            if (info is FileInfo file)
            {
                var rel = _paths.ToRelative(full);
                if (rel.Length == 0) return null;
                return new AssetRecord
                {
                    RelativePath = rel,
                    Name = file.Name,
                    Extension = file.Extension.TrimStart('.').ToLowerInvariant(),
                    IsDirectory = false,
                    Size = file.Length,
                    ModifiedUtc = file.LastWriteTimeUtc,
                    CreatedUtc = file.CreationTimeUtc
                };
            }
        }
        catch
        {
            // 文件可能刚被删除或无权限，忽略
        }
        return null;
    }

    private void Walk(DirectoryInfo dir, Dictionary<string, AssetRecord> snapshot)
    {
        IEnumerable<FileSystemInfo> entries;
        try
        {
            entries = dir.EnumerateFileSystemInfos();
        }
        catch
        {
            return;
        }

        foreach (var info in entries)
        {
            if (ShouldSkip(info)) continue;

            if (info is DirectoryInfo sub)
            {
                var record = TryCreateRecord(sub);
                if (record is not null) snapshot[record.RelativePath] = record;
                Walk(sub, snapshot);
            }
            else if (info is FileInfo)
            {
                var record = TryCreateRecord(info);
                if (record is not null) snapshot[record.RelativePath] = record;
            }
        }
    }

    /// <summary>全量扫描并用当前磁盘状态重建索引。</summary>
    public ScanResult Sync()
    {
        lock (_syncRoot)
        {
            var snapshot = new Dictionary<string, AssetRecord>(StringComparer.OrdinalIgnoreCase);
            Walk(new DirectoryInfo(_paths.RootPath), snapshot);
            var diff = _store.ReplaceAll(snapshot);
            ReconcileFileLinks(snapshot, diff);
            var files = snapshot.Values.Count(r => !r.IsDirectory);
            var dirs = snapshot.Count - files;
            return new ScanResult
            {
                FileCount = files,
                DirectoryCount = dirs,
                Upserted = diff.Upserted,
                Removed = diff.Removed,
                Message = $"索引完成：{files} 个文件，{dirs} 个文件夹"
            };
        }
    }

    /// <summary>
    /// 离线移动 / 改名不丢元数据：扫描后对新增路径计算 NTFS 文件 ID，
    /// 与“元数据存在但路径已消失”的旧路径按文件 ID 匹配并迁移元数据。
    /// </summary>
    private void ReconcileFileLinks(Dictionary<string, AssetRecord> snapshot, IndexReplaceResult diff)
    {
        try
        {
            var metadata = _store.GetAllMetadata();
            if (metadata.Count == 0) return;

            var links = _store.GetAllFileLinks();

            // 为已有元数据但缺 link 的记录补写文件 ID
            foreach (var rel in metadata.Keys)
            {
                if (links.ContainsKey(rel)) continue;
                if (!snapshot.ContainsKey(rel)) continue;
                try
                {
                    var id = FileIdentity.Get(_paths.ToFull(rel));
                    if (id is null) continue;
                    _store.SetFileLink(rel, id);
                    links[rel] = id;
                }
                catch
                {
                    // 单个文件无法打开时跳过
                }
            }

            if (diff.AddedPaths.Count == 0) return;

            var missingByLink = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (rel, id) in links)
            {
                if (snapshot.ContainsKey(rel)) continue;
                if (!missingByLink.ContainsKey(id)) missingByLink[id] = rel;
            }
            if (missingByLink.Count == 0) return;

            foreach (var newRel in diff.AddedPaths)
            {
                if (missingByLink.Count == 0) break;
                if (!snapshot.TryGetValue(newRel, out var record) || record.IsDirectory) continue;

                string? id;
                try { id = FileIdentity.Get(_paths.ToFull(newRel)); }
                catch { id = null; }
                if (id is null) continue;

                if (missingByLink.Remove(id, out var oldRel))
                {
                    _store.MovePaths(oldRel, newRel);
                    _store.AddAudit("system", "relink_metadata", newRel, $"文件 ID 匹配，从 {oldRel} 恢复元数据");
                }
            }
        }
        catch
        {
            // 文件 ID 跟踪失败不应影响正常扫描
        }
    }

    /// <summary>对单个路径（若是文件夹则连同子树）增量更新索引。</summary>
    public void UpsertPathTree(string fullPath)
    {
        if (!_paths.IsInsideRoot(fullPath) || _paths.IsInMeta(fullPath)) return;

        var records = new List<AssetRecord>();

        if (Directory.Exists(fullPath))
        {
            var dir = new DirectoryInfo(fullPath);
            var own = TryCreateRecord(dir);
            if (own is not null) records.Add(own);
            CollectTree(dir, records);
        }
        else if (File.Exists(fullPath))
        {
            var record = TryCreateRecord(new FileInfo(fullPath));
            if (record is not null) records.Add(record);
        }
        else
        {
            RemovePath(fullPath);
            return;
        }

        if (records.Count > 0) _store.UpsertMany(records);
    }

    private void CollectTree(DirectoryInfo dir, List<AssetRecord> records)
    {
        IEnumerable<FileSystemInfo> entries;
        try
        {
            entries = dir.EnumerateFileSystemInfos();
        }
        catch
        {
            return;
        }

        foreach (var info in entries)
        {
            if (ShouldSkip(info)) continue;
            var record = TryCreateRecord(info);
            if (record is not null) records.Add(record);
            if (info is DirectoryInfo sub) CollectTree(sub, records);
        }
    }

    public void RemovePath(string fullPath)
    {
        try
        {
            if (!_paths.IsInsideRoot(fullPath) || _paths.IsInMeta(fullPath)) return;
            var rel = _paths.ToRelative(fullPath);
            if (rel.Length == 0) return;
            _store.RemovePath(rel);
        }
        catch
        {
            // 忽略越界或非法路径
        }
    }

    /// <summary>处理外部（资源管理器等）对文件的重命名 / 移动，保留标签元数据。</summary>
    public void HandleRenamed(string oldFullPath, string newFullPath)
    {
        try
        {
            if (_paths.IsInMeta(oldFullPath)) return;

            if (!File.Exists(newFullPath) && !Directory.Exists(newFullPath))
            {
                RemovePath(oldFullPath);
                return;
            }

            if (_paths.IsInMeta(newFullPath)) return;

            var oldRel = _paths.ToRelative(oldFullPath);
            var newRel = _paths.ToRelative(newFullPath);
            if (oldRel.Length == 0) return;

            _store.MovePaths(oldRel, newRel);
            UpsertPathTree(newFullPath);
        }
        catch
        {
            // 忽略越界或并发变化
        }
    }
}
