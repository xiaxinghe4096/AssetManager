namespace AssetManager.Core;

/// <summary>
/// 对真实文件 / 文件夹的写操作（新建、重命名、移动、删除到回收站），
/// 每次操作都会同步更新索引并写入审计日志。
/// </summary>
public sealed class FileOperations
{
    private readonly LibraryPaths _paths;
    private readonly IndexStore _store;
    private readonly LibraryIndexer? _indexer;

    public FileOperations(LibraryPaths paths, IndexStore store, LibraryIndexer? indexer = null)
    {
        _paths = paths;
        _store = store;
        _indexer = indexer;
    }

    private static string CleanName(string? name, string what = "名称")
    {
        var trimmed = (name ?? "").Trim();
        if (!LibraryPaths.IsValidName(trimmed))
            throw new InvalidOperationException($"{what}不合法：不能为空，且不能包含 \\ / : * ? \" < > | 等字符");
        return trimmed;
    }

    public OperationResult CreateFolder(string parentRelative, string name, string actor = "ui")
    {
        var cleanName = CleanName(name, "文件夹名称");
        var parentRel = LibraryPaths.NormalizeRelative(parentRelative);
        var parentFull = _paths.ToFull(parentRel);
        if (!Directory.Exists(parentFull))
            return Fail($"父文件夹不存在：{Display(parentRel)}");

        var destFull = Path.Combine(parentFull, cleanName);
        if (File.Exists(destFull) || Directory.Exists(destFull))
            return Fail($"同名文件或文件夹已存在：{cleanName}");

        Directory.CreateDirectory(destFull);
        var destRel = _paths.ToRelative(destFull);
        var info = new DirectoryInfo(destFull);
        _store.Upsert(new AssetRecord
        {
            RelativePath = destRel,
            Name = info.Name,
            Extension = "",
            IsDirectory = true,
            Size = 0,
            ModifiedUtc = info.LastWriteTimeUtc,
            CreatedUtc = info.CreationTimeUtc
        });
        _store.AddAudit(actor, "create_folder", destRel, null);

        return new OperationResult
        {
            Success = true,
            Message = $"已新建文件夹：{destRel}",
            Steps = new[] { new OperationStep { Action = "create_folder", Destination = destRel } }
        };
    }

    /// <summary>按相对路径逐级创建文件夹（类似 mkdir -p），用于 Agent / CLI。</summary>
    public OperationResult CreateFolderPath(string relativePath, string actor = "mcp")
    {
        var rel = LibraryPaths.NormalizeRelative(relativePath);
        if (rel.Length == 0) return Fail("需要提供要创建的文件夹路径");

        var currentRel = "";
        foreach (var segment in rel.Split('/'))
        {
            var clean = CleanName(segment, "文件夹名称");
            var nextRel = LibraryPaths.CombineRelative(currentRel, clean);
            var full = _paths.ToFull(nextRel);
            if (File.Exists(full)) return Fail($"已存在同名文件：{nextRel}");
            if (!Directory.Exists(full))
            {
                Directory.CreateDirectory(full);
                var info = new DirectoryInfo(full);
                _store.Upsert(new AssetRecord
                {
                    RelativePath = nextRel,
                    Name = info.Name,
                    Extension = "",
                    IsDirectory = true,
                    Size = 0,
                    ModifiedUtc = info.LastWriteTimeUtc,
                    CreatedUtc = info.CreationTimeUtc
                });
            }
            currentRel = nextRel;
        }

        _store.AddAudit(actor, "create_folder", rel, null);
        return new OperationResult
        {
            Success = true,
            Message = $"已创建文件夹：{rel}",
            Steps = new[] { new OperationStep { Action = "create_folder", Destination = rel } }
        };
    }

    public OperationResult Rename(string relativePath, string newName, string actor = "ui")
    {
        var oldRel = LibraryPaths.NormalizeRelative(relativePath);
        if (oldRel.Length == 0) return Fail("不能重命名库根目录");

        var cleanName = CleanName(newName, "新名称");
        var oldFull = _paths.ToFull(oldRel);
        var isDir = Directory.Exists(oldFull);
        var isFile = File.Exists(oldFull);
        if (!isDir && !isFile) return Fail($"文件或文件夹不存在：{oldRel}");

        var parentRel = LibraryPaths.GetParent(oldRel);
        var newRel = LibraryPaths.CombineRelative(parentRel, cleanName);
        if (string.Equals(oldRel, newRel, StringComparison.Ordinal))
        {
            return new OperationResult
            {
                Success = true,
                Message = "名称没有变化",
                Steps = new[] { new OperationStep { Action = "rename", Source = oldRel, Destination = newRel } }
            };
        }

        var newFull = _paths.ToFull(newRel);
        var samePathIgnoreCase = string.Equals(oldFull, newFull, StringComparison.OrdinalIgnoreCase);
        if (!samePathIgnoreCase && (File.Exists(newFull) || Directory.Exists(newFull)))
            return Fail($"目标名称已存在：{cleanName}");

        try
        {
            if (samePathIgnoreCase)
            {
                // 仅大小写不同的重命名：先改成临时名，再改成目标名
                var tempFull = Path.Combine(_paths.ToFull(parentRel), "__renaming_" + Guid.NewGuid().ToString("N"));
                MoveOnDisk(oldFull, tempFull, isDir);
                MoveOnDisk(tempFull, newFull, isDir);
            }
            else
            {
                MoveOnDisk(oldFull, newFull, isDir);
            }
        }
        catch (Exception ex)
        {
            return Fail($"重命名失败：{ex.Message}");
        }

        _store.MovePaths(oldRel, newRel);
        _store.AddAudit(actor, "rename", newRel, $"从 {oldRel} 改名");

        return new OperationResult
        {
            Success = true,
            Message = $"已重命名：{oldRel} -> {newRel}",
            Steps = new[] { new OperationStep { Action = "rename", Source = oldRel, Destination = newRel } }
        };
    }

    public OperationResult Move(IReadOnlyList<string> relativePaths, string destinationFolderRelative,
        bool confirmed, string actor = "ui", bool dryRun = false)
    {
        var destRel = LibraryPaths.NormalizeRelative(destinationFolderRelative);
        var destFull = _paths.ToFull(destRel);
        if (!Directory.Exists(destFull))
            return Fail($"目标文件夹不存在：{Display(destRel)}");
        if (relativePaths.Count == 0)
            return Fail("需要至少提供一个要移动的路径");

        var errors = new List<string>();
        var planned = new List<(string OldRel, string NewRel, string OldFull, string NewFull, bool IsDir)>();
        var steps = new List<OperationStep>();

        foreach (var raw in relativePaths)
        {
            string oldRel;
            try { oldRel = LibraryPaths.NormalizeRelative(raw); }
            catch (Exception ex) { errors.Add(ex.Message); continue; }

            if (oldRel.Length == 0) { errors.Add("不能移动库根目录"); continue; }

            var oldFull = _paths.ToFull(oldRel);
            var isDir = Directory.Exists(oldFull);
            var isFile = File.Exists(oldFull);
            if (!isDir && !isFile) { errors.Add($"不存在：{oldRel}"); continue; }

            if (destRel.Equals(oldRel, StringComparison.OrdinalIgnoreCase)
                || destRel.StartsWith(oldRel + "/", StringComparison.OrdinalIgnoreCase))
            {
                errors.Add($"不能把文件夹移动到它自己或子文件夹里：{oldRel}");
                continue;
            }

            var newRel = LibraryPaths.CombineRelative(destRel, LibraryPaths.GetName(oldRel));
            if (string.Equals(newRel, oldRel, StringComparison.OrdinalIgnoreCase))
            {
                errors.Add($"已经在目标文件夹中：{oldRel}");
                continue;
            }

            var newFull = _paths.ToFull(newRel);
            if (File.Exists(newFull) || Directory.Exists(newFull))
            {
                errors.Add($"目标位置已存在同名项：{newRel}");
                continue;
            }

            planned.Add((oldRel, newRel, oldFull, newFull, isDir));
            steps.Add(new OperationStep { Action = "move", Source = oldRel, Destination = newRel });
        }

        if (errors.Count > 0)
        {
            return new OperationResult
            {
                Success = false,
                Message = "预检未通过，未执行任何移动",
                Steps = steps,
                Errors = errors
            };
        }

        if (dryRun || (planned.Count > 1 && !confirmed))
        {
            return new OperationResult
            {
                Success = true,
                DryRun = true,
                Message = $"预演：将移动 {planned.Count} 项。{(planned.Count > 1 && !confirmed ? "批量修改需要确认后执行（confirm=true / --confirm）。" : "")}",
                Steps = steps
            };
        }

        foreach (var item in planned)
        {
            try
            {
                MoveOnDisk(item.OldFull, item.NewFull, item.IsDir);
                _store.MovePaths(item.OldRel, item.NewRel);
                _store.AddAudit(actor, "move", item.NewRel, $"从 {item.OldRel} 移动");
            }
            catch (Exception ex)
            {
                errors.Add($"{item.OldRel} 移动失败：{ex.Message}");
            }
        }

        return new OperationResult
        {
            Success = errors.Count == 0,
            Message = errors.Count == 0 ? $"已移动 {planned.Count} 项" : $"有 {errors.Count} 项移动失败",
            Steps = steps,
            Errors = errors
        };
    }

    public OperationResult Delete(IReadOnlyList<string> relativePaths, bool confirmed, string actor = "ui", bool dryRun = false)
    {
        if (relativePaths.Count == 0) return Fail("需要至少提供一个要删除的路径");

        var errors = new List<string>();
        var targets = new List<(string Rel, string Full)>();
        var steps = new List<OperationStep>();

        foreach (var raw in relativePaths)
        {
            string rel;
            try { rel = LibraryPaths.NormalizeRelative(raw); }
            catch (Exception ex) { errors.Add(ex.Message); continue; }

            if (rel.Length == 0) { errors.Add("不能删除库根目录"); continue; }
            var full = _paths.ToFull(rel);
            if (!File.Exists(full) && !Directory.Exists(full)) { errors.Add($"不存在：{rel}"); continue; }

            targets.Add((rel, full));
            steps.Add(new OperationStep { Action = "delete", Source = rel, Destination = "回收站" });
        }

        if (errors.Count > 0)
        {
            return new OperationResult
            {
                Success = false,
                Message = "预检未通过，未执行任何删除",
                Steps = steps,
                Errors = errors
            };
        }

        if (dryRun || !confirmed)
        {
            return new OperationResult
            {
                Success = true,
                DryRun = true,
                Message = $"预演：将把 {targets.Count} 项移入回收站（可恢复）。确认执行请传 confirm=true（或 --confirm）。",
                Steps = steps
            };
        }

        foreach (var (rel, full) in targets)
        {
            try
            {
                RecycleBin.Delete(full);
                _store.RemovePath(rel);
                _store.AddAudit(actor, "delete_to_recycle", rel, null);
            }
            catch (Exception ex)
            {
                errors.Add($"{rel} 删除失败：{ex.Message}");
            }
        }

        return new OperationResult
        {
            Success = errors.Count == 0,
            Message = errors.Count == 0 ? $"已移入回收站 {targets.Count} 项" : $"有 {errors.Count} 项删除失败",
            Steps = steps,
            Errors = errors
        };
    }

    // ---------- 库内回收站（最近删除，可恢复） ----------

    public IReadOnlyList<TrashEntry> GetTrash() => _store.GetTrashEntries();

    /// <summary>把条目移入库内回收站（.assetmanager/trash），可在“最近删除”中恢复。</summary>
    public OperationResult DeleteToTrash(IReadOnlyList<string> relativePaths, bool confirmed, string actor = "ui", bool dryRun = false)
    {
        if (relativePaths.Count == 0) return Fail("需要至少提供一个要删除的路径");

        var errors = new List<string>();
        var targets = new List<(string Rel, string Full)>();
        var steps = new List<OperationStep>();

        foreach (var raw in relativePaths)
        {
            string rel;
            try { rel = LibraryPaths.NormalizeRelative(raw); }
            catch (Exception ex) { errors.Add(ex.Message); continue; }

            if (rel.Length == 0) { errors.Add("不能删除库根目录"); continue; }
            var full = _paths.ToFull(rel);
            if (!File.Exists(full) && !Directory.Exists(full)) { errors.Add($"不存在：{rel}"); continue; }

            targets.Add((rel, full));
            steps.Add(new OperationStep { Action = "delete_to_trash", Source = rel, Destination = "最近删除" });
        }

        if (errors.Count > 0)
        {
            return new OperationResult
            {
                Success = false,
                Message = "预检未通过，未执行任何删除",
                Steps = steps,
                Errors = errors
            };
        }

        if (dryRun || !confirmed)
        {
            return new OperationResult
            {
                Success = true,
                DryRun = true,
                Message = $"预演：将把 {targets.Count} 项移入最近删除（可恢复）。确认请传 confirm=true。",
                Steps = steps
            };
        }

        var trashDir = _paths.TrashDir;
        Directory.CreateDirectory(trashDir);
        var outSteps = new List<OperationStep>();
        var moved = new List<(string Rel, string TrashName, string Name, bool IsDir, long Size)>();
        foreach (var (rel, full) in targets)
        {
            try
            {
                var isDir = Directory.Exists(full);
                var name = LibraryPaths.GetName(rel);
                var trashName = Guid.NewGuid().ToString("N") + "__" + name;
                var trashFull = Path.Combine(trashDir, trashName);
                long size = 0;
                if (!isDir)
                {
                    try { size = new FileInfo(full).Length; } catch { }
                }
                MoveOnDisk(full, trashFull, isDir);
                moved.Add((rel, trashName, name, isDir, size));
            }
            catch (Exception ex)
            {
                errors.Add($"{rel} 删除失败：{ex.Message}");
            }
        }

        // 批量写回收站记录、清理索引与审计，避免大批量删除时逐文件多次打开 SQLite 连接
        if (moved.Count > 0)
        {
            try
            {
                var ids = _store.AddTrashEntries(moved
                    .Select(m => (m.Rel, m.TrashName, m.Name, m.IsDir, m.Size))
                    .ToList());
                _store.RemovePaths(moved.Select(m => m.Rel).ToList());
                _store.AddAudits(actor, "delete_to_trash", moved
                    .Select((m, i) => (m.Rel, (string?)($"trash_id={(i < ids.Count ? ids[i] : 0)}")))
                    .ToList());
                for (var i = 0; i < moved.Count; i++)
                {
                    var id = i < ids.Count ? ids[i] : 0;
                    outSteps.Add(new OperationStep
                    {
                        Action = "delete_to_trash",
                        Source = moved[i].Rel,
                        Destination = $"trash:{id}"
                    });
                }
            }
            catch (Exception ex)
            {
                errors.Add("写入删除记录失败：" + ex.Message);
            }
        }

        return new OperationResult
        {
            Success = errors.Count == 0,
            Message = errors.Count == 0 ? $"已移入“最近删除” {outSteps.Count} 项（可恢复）" : $"有 {errors.Count} 项删除失败",
            Steps = outSteps,
            Errors = errors
        };
    }

    public OperationResult RestoreTrash(long id, string actor = "ui")
    {
        var entry = _store.GetTrashEntries().FirstOrDefault(e => e.Id == id);
        if (entry is null) return Fail("找不到该删除记录（可能已被清理）");

        var trashFull = Path.Combine(_paths.TrashDir, entry.TrashRelativePath);
        var isDir = entry.IsDirectory || Directory.Exists(trashFull);
        if (!File.Exists(trashFull) && !Directory.Exists(trashFull))
        {
            _store.RemoveTrashEntry(id);
            return Fail($"回收站中的文件已不存在：{entry.Name}");
        }

        string origFull;
        try { origFull = _paths.ToFull(entry.OriginalRelativePath); }
        catch (Exception ex) { return Fail("原路径不合法：" + ex.Message); }

        if (File.Exists(origFull) || Directory.Exists(origFull))
            return Fail($"原位置已存在同名项，无法恢复：{entry.OriginalRelativePath}");

        try
        {
            var parent = Path.GetDirectoryName(origFull);
            if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
            MoveOnDisk(trashFull, origFull, isDir);
            _store.RemoveTrashEntry(id);
            if (_indexer is not null) _indexer.UpsertPathTree(origFull);
            _store.AddAudit(actor, "restore_trash", entry.OriginalRelativePath, $"trash_id={id}");
            return new OperationResult
            {
                Success = true,
                Message = $"已恢复到：{entry.OriginalRelativePath}",
                Steps = new[] { new OperationStep { Action = "restore_trash", Source = $"trash:{id}", Destination = entry.OriginalRelativePath } }
            };
        }
        catch (Exception ex)
        {
            return Fail($"恢复失败：{ex.Message}");
        }
    }

    public OperationResult RestoreAllTrash(string actor = "ui")
    {
        var entries = _store.GetTrashEntries().OrderBy(e => e.Id).ToList();
        if (entries.Count == 0) return new OperationResult { Success = true, Message = "“最近删除”是空的" };

        var errors = new List<string>();
        var restored = 0;
        var steps = new List<OperationStep>();
        foreach (var entry in entries)
        {
            var result = RestoreTrash(entry.Id, actor);
            if (result.Success)
            {
                restored++;
                steps.AddRange(result.Steps);
            }
            else
            {
                errors.Add(result.Message);
            }
        }
        return new OperationResult
        {
            Success = errors.Count == 0,
            Message = errors.Count == 0 ? $"已恢复 {restored} 项" : $"已恢复 {restored} 项，{errors.Count} 项失败",
            Steps = steps,
            Errors = errors
        };
    }

    public OperationResult EmptyTrash(string actor = "ui")
    {
        var entries = _store.GetTrashEntries();
        var removed = 0;
        var errors = new List<string>();
        foreach (var entry in entries)
        {
            try
            {
                var full = Path.Combine(_paths.TrashDir, entry.TrashRelativePath);
                if (Directory.Exists(full)) Directory.Delete(full, recursive: true);
                else if (File.Exists(full)) File.Delete(full);
                _store.RemoveTrashEntry(entry.Id);
                removed++;
            }
            catch (Exception ex)
            {
                errors.Add($"{entry.Name}：{ex.Message}");
            }
        }
        _store.AddAudit(actor, "empty_trash", null, $"removed={removed}");
        return new OperationResult
        {
            Success = errors.Count == 0,
            Message = errors.Count == 0 ? $"已彻底清空 {removed} 项" : $"已清理 {removed} 项，{errors.Count} 项失败",
            Errors = errors
        };
    }

    /// <summary>
    /// 按明确的目标相对路径批量移动 / 改名（撤销、重命名批次复用）。
    /// 采用两阶段临时名，避免互相覆盖或大小写改名冲突。
    /// </summary>
    public OperationResult RenameMany(IReadOnlyList<(string From, string To)> moves, string actor = "ui")
    {
        if (moves.Count == 0)
            return new OperationResult { Success = true, Message = "没有需要改名的项" };

        var errors = new List<string>();
        var planned = new List<(string OldRel, string NewRel, string OldFull, string NewFull, bool IsDir)>();
        var targetSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var sourceSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var (rawFrom, rawTo) in moves)
        {
            string oldRel, newRel;
            try
            {
                oldRel = LibraryPaths.NormalizeRelative(rawFrom);
                newRel = LibraryPaths.NormalizeRelative(rawTo);
            }
            catch (Exception ex)
            {
                errors.Add(ex.Message);
                continue;
            }
            if (oldRel.Length == 0 || newRel.Length == 0)
            {
                errors.Add("不能移动或重命名库根目录");
                continue;
            }
            if (string.Equals(oldRel, newRel, StringComparison.Ordinal))
                continue;

            var oldFull = _paths.ToFull(oldRel);
            var isDir = Directory.Exists(oldFull);
            var isFile = File.Exists(oldFull);
            if (!isDir && !isFile)
            {
                errors.Add($"不存在：{oldRel}");
                continue;
            }
            if (!sourceSet.Add(oldRel))
            {
                errors.Add($"重复的源路径：{oldRel}");
                continue;
            }
            if (!targetSet.Add(newRel))
            {
                errors.Add($"目标路径重复：{newRel}");
                continue;
            }

            var newFull = _paths.ToFull(newRel);
            planned.Add((oldRel, newRel, oldFull, newFull, isDir));
        }

        if (errors.Count > 0)
        {
            return new OperationResult
            {
                Success = false,
                Message = "预检未通过，未执行任何移动",
                Errors = errors
            };
        }

        // 检查目标是否与未参与本次操作的现存文件冲突
        foreach (var item in planned)
        {
            if (File.Exists(item.NewFull) || Directory.Exists(item.NewFull))
            {
                var sameCaseOnly = string.Equals(item.OldFull, item.NewFull, StringComparison.OrdinalIgnoreCase);
                if (!sameCaseOnly && !sourceSet.Contains(item.NewRel))
                    errors.Add($"目标位置已存在同名项：{item.NewRel}");
            }
        }
        if (errors.Count > 0)
        {
            return new OperationResult
            {
                Success = false,
                Message = "目标位置存在同名项，未执行任何移动",
                Errors = errors
            };
        }

        // 第一阶段：全部改到各自目录下的唯一临时名
        var temps = new List<(string OldRel, string NewRel, string TempFull, string OldFull, string NewFull, bool IsDir)>();
        foreach (var item in planned)
        {
            try
            {
                var parentFull = Path.GetDirectoryName(item.OldFull) ?? _paths.RootPath;
                var tempFull = Path.Combine(parentFull, "__am_tmp_" + Guid.NewGuid().ToString("N"));
                MoveOnDisk(item.OldFull, tempFull, item.IsDir);
                temps.Add((item.OldRel, item.NewRel, tempFull, item.OldFull, item.NewFull, item.IsDir));
            }
            catch (Exception ex)
            {
                errors.Add($"{item.OldRel} 移动失败：{ex.Message}");
            }
        }

        if (errors.Count > 0)
        {
            // 回滚第一阶段
            foreach (var t in temps)
            {
                try { MoveOnDisk(t.TempFull, t.OldFull, t.IsDir); } catch { }
            }
            return new OperationResult
            {
                Success = false,
                Message = "移动失败，已回滚",
                Errors = errors
            };
        }

        // 第二阶段：临时名 -> 最终目标
        var succeeded = new List<(string OldRel, string NewRel)>();
        foreach (var t in temps)
        {
            try
            {
                var destParent = Path.GetDirectoryName(t.NewFull);
                if (!string.IsNullOrEmpty(destParent)) Directory.CreateDirectory(destParent);
                MoveOnDisk(t.TempFull, t.NewFull, t.IsDir);
                _store.MovePaths(t.OldRel, t.NewRel);
                _store.AddAudit(actor, "rename", t.NewRel, $"从 {t.OldRel} 改名");
                succeeded.Add((t.OldRel, t.NewRel));
            }
            catch (Exception ex)
            {
                errors.Add($"{t.OldRel} 移动失败：{ex.Message}");
                try { MoveOnDisk(t.TempFull, t.OldFull, t.IsDir); } catch { }
            }
        }

        var steps = succeeded.Select(s => new OperationStep { Action = "rename", Source = s.OldRel, Destination = s.NewRel }).ToList();
        return new OperationResult
        {
            Success = errors.Count == 0,
            Message = errors.Count == 0 ? $"已重命名 {succeeded.Count} 项" : $"有 {errors.Count} 项移动失败",
            Steps = steps,
            Errors = errors
        };
    }

    /// <summary>计算批量重命名后的新文件名（供批量重命名与预览共用）。</summary>
    public static string ComputeBatchRename(string currentName, bool isDirectory, BatchRenameOptions options, int number,
        IReadOnlyDictionary<string, string>? tokens = null)
    {
        var extension = isDirectory || !options.PreserveExtension ? "" : Path.GetExtension(currentName);
        var baseName = extension.Length > 0 ? currentName[..^extension.Length] : currentName;
        string newBase;
        switch (options.Mode)
        {
            case BatchRenameMode.FindReplace:
                if (string.IsNullOrEmpty(options.Find))
                {
                    newBase = baseName;
                }
                else
                {
                    newBase = options.FindCaseSensitive
                        ? baseName.Replace(options.Find, options.ReplaceWith, StringComparison.Ordinal)
                        : baseName.Replace(options.Find, options.ReplaceWith, StringComparison.OrdinalIgnoreCase);
                }
                break;
            case BatchRenameMode.Numbering:
            {
                var padded = number.ToString().PadLeft(Math.Clamp(options.Padding, 1, 10), '0');
                var template = string.IsNullOrWhiteSpace(options.NumberTemplate) ? "{name}_{n}" : options.NumberTemplate;
                newBase = template.Replace("{name}", baseName).Replace("{n}", padded);
                break;
            }
            default:
                newBase = options.Prefix + baseName + options.Suffix;
                break;
        }
        var result = newBase + extension;
        if (tokens is not null)
        {
            foreach (var (key, value) in tokens)
                result = result.Replace("{" + key + "}", value, StringComparison.OrdinalIgnoreCase);
        }
        return result;
    }

    private static bool UsesExtraTokens(BatchRenameOptions options)
    {
        var combined = string.Join("|", options.Prefix, options.Suffix, options.Find, options.ReplaceWith, options.NumberTemplate);
        return combined.Contains("{date}", StringComparison.OrdinalIgnoreCase)
               || combined.Contains("{ext}", StringComparison.OrdinalIgnoreCase)
               || combined.Contains("{width}", StringComparison.OrdinalIgnoreCase)
               || combined.Contains("{height}", StringComparison.OrdinalIgnoreCase);
    }

    private static Dictionary<string, string> BuildRenameTokens(string fullPath, bool isDirectory, string name)
    {
        var tokens = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var extension = isDirectory ? "" : Path.GetExtension(name).TrimStart('.');
        tokens["ext"] = extension;
        try
        {
            tokens["date"] = File.GetLastWriteTime(fullPath).ToString("yyyyMMdd");
        }
        catch
        {
            tokens["date"] = DateTime.Now.ToString("yyyyMMdd");
        }
        tokens["width"] = "";
        tokens["height"] = "";
        if (!isDirectory && extension.Length > 0)
        {
            try
            {
                using var fs = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using var image = System.Drawing.Image.FromStream(fs, false, false);
                tokens["width"] = image.Width.ToString();
                tokens["height"] = image.Height.ToString();
            }
            catch
            {
                // 非图片或无法解码时宽高留空
            }
        }
        return tokens;
    }

    /// <summary>批量重命名：支持前后缀、查找替换、编号模板，默认保留扩展名。</summary>
    public OperationResult RenameBatch(IReadOnlyList<string> relativePaths, BatchRenameOptions options, string actor = "ui")
    {
        if (relativePaths.Count == 0) return Fail("需要至少选择一个要重命名的文件或文件夹");

        var errors = new List<string>();
        var moves = new List<(string From, string To)>();
        var number = options.StartNumber;

        foreach (var raw in relativePaths)
        {
            string oldRel;
            try { oldRel = LibraryPaths.NormalizeRelative(raw); }
            catch (Exception ex) { errors.Add(ex.Message); continue; }
            if (oldRel.Length == 0) { errors.Add("不能重命名库根目录"); continue; }

            var oldFull = _paths.ToFull(oldRel);
            var isDir = Directory.Exists(oldFull);
            if (!isDir && !File.Exists(oldFull)) { errors.Add($"不存在：{oldRel}"); continue; }

            var name = LibraryPaths.GetName(oldRel);
            IReadOnlyDictionary<string, string>? tokens = UsesExtraTokens(options) ? BuildRenameTokens(oldFull, isDir, name) : null;
            var newName = ComputeBatchRename(name, isDir, options, number, tokens);
            number++;
            if (!LibraryPaths.IsValidName(newName))
            {
                errors.Add($"{oldRel} 生成的新名称不合法：{newName}");
                continue;
            }

            var parentRel = LibraryPaths.GetParent(oldRel);
            var newRel = LibraryPaths.CombineRelative(parentRel, newName.Trim());
            if (string.Equals(newRel, oldRel, StringComparison.Ordinal)) continue;
            moves.Add((oldRel, newRel));
        }

        if (errors.Count > 0)
        {
            return new OperationResult
            {
                Success = false,
                Message = "预检未通过，未执行任何重命名",
                Errors = errors
            };
        }
        if (moves.Count == 0)
        {
            return new OperationResult { Success = true, Message = "名称没有变化" };
        }

        var result = RenameMany(moves, actor);
        if (result.Success)
            return result with { Message = $"已批量重命名 {result.Steps.Count} 项" };
        return result;
    }

    private static void MoveOnDisk(string oldFull, string newFull, bool isDir)
    {
        if (isDir) Directory.Move(oldFull, newFull);
        else File.Move(oldFull, newFull);
    }

    private static string Display(string rel) => rel.Length == 0 ? "（库根目录）" : rel;

    private static OperationResult Fail(string message) => new()
    {
        Success = false,
        Message = message,
        Errors = new[] { message }
    };
}
