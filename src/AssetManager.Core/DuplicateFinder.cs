using System.Drawing;
using System.Drawing.Drawing2D;
using System.Numerics;
using System.Security.Cryptography;

namespace AssetManager.Core;

public sealed record DuplicateItem
{
    public required string RelativePath { get; init; }
    public string Name => LibraryPaths.GetName(RelativePath);
    public long Size { get; init; }
    public string? MatchKey { get; init; }
    public string? Sha256 { get; init; }
    public string? DHash { get; init; }
}

public sealed record DuplicateGroup
{
    /// <summary>exact（精确重复）或 similar（相似图片）。</summary>
    public required string Kind { get; init; }
    public required string Key { get; init; }
    public IReadOnlyList<DuplicateItem> Items { get; init; } = Array.Empty<DuplicateItem>();
}

public sealed record DuplicateScanResult
{
    public IReadOnlyList<DuplicateGroup> Groups { get; init; } = Array.Empty<DuplicateGroup>();
    public int ScannedFiles { get; init; }
    public int DuplicateFileCount { get; init; }
    public long ReclaimableBytes { get; init; }
    public string Message { get; init; } = "";
    public bool Cancelled { get; init; }
}

/// <summary>
/// 重复 / 相似文件检测：精确重复按 大小 + SHA-256；相似图片按 64 位感知哈希（dHash）。
/// 哈希结果缓存到 SQLite asset_hashes 表，文件未变化时不重复计算。
/// </summary>
public sealed class DuplicateFinder
{
    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        "jpg", "jpeg", "jpe", "jfif", "png", "apng", "bmp", "dib", "gif", "webp",
        "tif", "tiff", "ico", "heic", "heif", "avif", "jxl", "psd",
        "raw", "cr2", "cr3", "crw", "nef", "nrw", "arw", "srf", "sr2",
        "raf", "orf", "rw2", "dng", "pef", "x3f", "3fr", "erf", "kdc", "mrw", "dcr", "wdp", "hdp"
    };

    private readonly LibraryPaths _paths;
    private readonly IndexStore _store;

    public DuplicateFinder(LibraryPaths paths, IndexStore store)
    {
        _paths = paths;
        _store = store;
    }

    public static bool IsSimilarImageExtension(string extension) => ImageExtensions.Contains(extension);

    /// <summary>精确重复：大小相同再比较 SHA-256。</summary>
    public DuplicateScanResult FindExact(IProgress<string>? progress = null, CancellationToken cancellationToken = default)
    {
        var scanned = 0;
        var cancelled = false;
        var cache = _store.GetAllHashRecords();
        var dirty = new Dictionary<string, FileHashRecord>(StringComparer.OrdinalIgnoreCase);

        try
        {
            var files = _store.GetAllAssets()
                .Where(a => !a.IsDirectory && a.Size > 0)
                .ToList();

            var sizeGroups = files
                .GroupBy(f => f.Size)
                .Where(g => g.Count() > 1)
                .OrderByDescending(g => g.Key)
                .ToList();

            var totalCandidates = sizeGroups.Sum(g => g.Count());
            var processed = 0;

            var resultGroups = new List<DuplicateGroup>();
            var duplicateCount = 0;
            long reclaimable = 0;

            foreach (var sizeGroup in sizeGroups)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    cancelled = true;
                    break;
                }

                var byHash = new Dictionary<string, List<AssetRecord>>(StringComparer.OrdinalIgnoreCase);
                foreach (var record in sizeGroup)
                {
                    if (cancellationToken.IsCancellationRequested)
                    {
                        cancelled = true;
                        break;
                    }

                    processed++;
                    if (processed % 10 == 0 || processed == totalCandidates)
                    {
                        progress?.Report($"计算哈希 {processed}/{totalCandidates}：{record.Name}");
                    }

                    var full = _paths.ToFull(record.RelativePath);
                    if (!File.Exists(full)) continue;

                    var sha = GetSha256(full, record, cache, dirty, cancellationToken);
                    if (sha is null) continue;

                    scanned++;
                    if (!byHash.TryGetValue(sha, out var list))
                    {
                        list = new List<AssetRecord>();
                        byHash[sha] = list;
                    }
                    list.Add(record);
                }
                if (cancelled) break;

                foreach (var (hash, list) in byHash)
                {
                    if (list.Count < 2) continue;
                    var items = list
                        .OrderBy(r => r.RelativePath.Length)
                        .ThenBy(r => r.RelativePath, StringComparer.OrdinalIgnoreCase)
                        .Select(r => new DuplicateItem
                        {
                            RelativePath = r.RelativePath,
                            Size = r.Size,
                            MatchKey = hash,
                            Sha256 = hash
                        })
                        .ToList();
                    resultGroups.Add(new DuplicateGroup { Kind = "exact", Key = hash, Items = items });
                    duplicateCount += items.Count;
                    reclaimable += sizeGroup.Key * (items.Count - 1);
                }
            }

            if (!cancelled)
            {
                progress?.Report("精确重复扫描完成");
            }

            return new DuplicateScanResult
            {
                Groups = resultGroups.OrderByDescending(g => g.Items[0].Size).ThenByDescending(g => g.Items.Count).ToList(),
                ScannedFiles = scanned,
                DuplicateFileCount = duplicateCount,
                ReclaimableBytes = reclaimable,
                Cancelled = cancelled,
                Message = cancelled
                    ? "已取消扫描"
                    : resultGroups.Count == 0
                        ? "未发现精确重复文件"
                        : $"发现 {resultGroups.Count} 组精确重复，共 {duplicateCount} 个文件，可释放约 {FormatSize(reclaimable)}"
            };
        }
        catch (OperationCanceledException)
        {
            cancelled = true;
            return new DuplicateScanResult { Cancelled = true, Message = "已取消扫描" };
        }
        finally
        {
            if (dirty.Count > 0)
            {
                try { _store.UpsertHashRecords(dirty.Values); } catch { }
            }
        }
    }

    private static string? GetSha256(string fullPath, AssetRecord record, Dictionary<string, FileHashRecord> cache,
        Dictionary<string, FileHashRecord> dirty, CancellationToken ct)
    {
        if (cache.TryGetValue(record.RelativePath, out var cached)
            && cached.Size == record.Size
            && cached.ModifiedTicks == record.ModifiedUtc.Ticks
            && !string.IsNullOrEmpty(cached.Sha256))
        {
            return cached.Sha256;
        }

        try
        {
            using var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024, FileOptions.SequentialScan);
            using var sha = SHA256.Create();
            var buffer = new byte[1024 * 1024];
            int read;
            while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
            {
                ct.ThrowIfCancellationRequested();
                sha.TransformBlock(buffer, 0, read, null, 0);
            }
            sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
            var hash = Convert.ToHexString(sha.Hash!).ToLowerInvariant();

            var preservedDHash = cached is not null && cached.Size == record.Size && cached.ModifiedTicks == record.ModifiedUtc.Ticks
                ? cached.DHash
                : null;
            var updated = new FileHashRecord
            {
                RelativePath = record.RelativePath,
                Size = record.Size,
                ModifiedTicks = record.ModifiedUtc.Ticks,
                Sha256 = hash,
                DHash = preservedDHash,
                UpdatedUtc = DateTime.UtcNow
            };
            cache[record.RelativePath] = updated;
            dirty[record.RelativePath] = updated;
            return hash;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>相似图片：按 dHash 感知哈希距离归组，maxDistance 为汉明距离阈值（0-64，越小越严格）。</summary>
    public DuplicateScanResult FindSimilar(int maxDistance = 8, IProgress<string>? progress = null,
        CancellationToken cancellationToken = default)
    {
        maxDistance = Math.Clamp(maxDistance, 0, 32);
        var cancelled = false;
        var cache = _store.GetAllHashRecords();
        var dirty = new Dictionary<string, FileHashRecord>(StringComparer.OrdinalIgnoreCase);
        var scanned = 0;

        try
        {
            var files = _store.GetAllAssets()
                .Where(a => !a.IsDirectory && a.Size > 0 && ImageExtensions.Contains(a.Extension))
                .ToList();

            var buckets = new List<SimilarBucket>();
            for (var i = 0; i < files.Count; i++)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    cancelled = true;
                    break;
                }

                var record = files[i];
                progress?.Report($"分析图片 {i + 1}/{files.Count}：{record.Name}");

                var hashHex = GetDHash(record, cache, dirty, cancellationToken);
                if (hashHex is null) continue;

                scanned++;
                var hash = Convert.ToUInt64(hashHex, 16);

                SimilarBucket? best = null;
                var bestDistance = int.MaxValue;
                foreach (var bucket in buckets)
                {
                    var distance = BitOperations.PopCount(bucket.Representative ^ hash);
                    if (distance <= maxDistance && distance < bestDistance)
                    {
                        best = bucket;
                        bestDistance = distance;
                        if (distance == 0) break;
                    }
                }

                if (best is null)
                {
                    best = new SimilarBucket(hash);
                    buckets.Add(best);
                }
                else if (bestDistance <= maxDistance / 2)
                {
                    // 每加入几张图后把代表哈希向组内靠拢，减少链式误合并
                    best.Representative = hash;
                }

                best.Items.Add(new DuplicateItem
                {
                    RelativePath = record.RelativePath,
                    Size = record.Size,
                    MatchKey = hashHex,
                    DHash = hashHex
                });
            }

            var groups = buckets
                .Where(b => b.Items.Count >= 2)
                .OrderByDescending(b => b.Items.Count)
                .Select(b => new DuplicateGroup { Kind = "similar", Key = b.Representative.ToString("X16"), Items = b.Items })
                .ToList();

            long reclaimable = 0;
            var duplicateCount = 0;
            foreach (var g in groups)
            {
                duplicateCount += g.Items.Count;
                var ordered = g.Items.OrderByDescending(x => x.Size).ToList();
                reclaimable += ordered.Skip(1).Sum(x => x.Size);
            }

            if (!cancelled) progress?.Report("相似图片扫描完成");

            return new DuplicateScanResult
            {
                Groups = groups,
                ScannedFiles = scanned,
                DuplicateFileCount = duplicateCount,
                ReclaimableBytes = reclaimable,
                Cancelled = cancelled,
                Message = cancelled
                    ? "已取消扫描"
                    : groups.Count == 0
                        ? "未发现相似图片"
                        : $"发现 {groups.Count} 组相似图片，共 {duplicateCount} 张，可释放约 {FormatSize(reclaimable)}"
            };
        }
        catch (OperationCanceledException)
        {
            return new DuplicateScanResult { Cancelled = true, Message = "已取消扫描" };
        }
        finally
        {
            if (dirty.Count > 0)
            {
                try { _store.UpsertHashRecords(dirty.Values); } catch { }
            }
        }
    }

    /// <summary>
    /// 查找与指定图片相似的图片（按 dHash 汉明距离）。scopeFolder 为空时搜索全库，否则仅搜索该文件夹（含子目录）。
    /// 返回一个 similar 分组，第一项为目标图片，其余按相似度排序。
    /// </summary>
    public DuplicateScanResult FindSimilarTo(string relativePath, int maxDistance = 8, string? scopeFolder = null,
        int limit = 120, IProgress<string>? progress = null, CancellationToken cancellationToken = default)
    {
        maxDistance = Math.Clamp(maxDistance, 0, 32);
        limit = Math.Clamp(limit, 1, 1000);
        var rel = LibraryPaths.NormalizeRelative(relativePath);
        var targetRecord = _store.GetAsset(rel);
        var full = _paths.ToFull(rel);
        if (targetRecord is null && File.Exists(full))
        {
            var info = new FileInfo(full);
            targetRecord = new AssetRecord
            {
                RelativePath = rel,
                Name = info.Name,
                Extension = info.Extension.TrimStart('.').ToLowerInvariant(),
                IsDirectory = false,
                Size = info.Length,
                ModifiedUtc = info.LastWriteTimeUtc,
                CreatedUtc = info.CreationTimeUtc
            };
        }
        if (targetRecord is null || targetRecord.IsDirectory || !ImageExtensions.Contains(targetRecord.Extension))
        {
            return new DuplicateScanResult { Message = "请选择一张受支持的图片作为相似查找目标" };
        }
        if (!File.Exists(full))
        {
            return new DuplicateScanResult { Message = "目标图片不存在：" + rel };
        }

        var dirty = new Dictionary<string, FileHashRecord>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var cache = _store.GetAllHashRecords();
            progress?.Report($"分析目标图片：{targetRecord.Name}");
            var targetHashHex = GetDHash(targetRecord, cache, dirty, cancellationToken);
            if (targetHashHex is null)
            {
                return new DuplicateScanResult { Message = "无法读取目标图片，可能格式不受支持或文件已损坏" };
            }
            var targetHash = Convert.ToUInt64(targetHashHex, 16);

            var scope = scopeFolder is null ? null : LibraryPaths.NormalizeRelative(scopeFolder);
            var files = _store.GetAllAssets()
                .Where(a => !a.IsDirectory && a.Size > 0 && ImageExtensions.Contains(a.Extension))
                .Where(a => scope is null || scope.Length == 0 ||
                            a.RelativePath.StartsWith(scope + "/", StringComparison.OrdinalIgnoreCase))
                .Where(a => !a.RelativePath.Equals(rel, StringComparison.OrdinalIgnoreCase))
                .ToList();

            var matches = new List<(AssetRecord Record, string HashHex, int Distance)>();
            for (var i = 0; i < files.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var record = files[i];
                progress?.Report($"比对相似图片 {i + 1}/{files.Count}：{record.Name}");
                var hashHex = GetDHash(record, cache, dirty, cancellationToken);
                if (hashHex is null) continue;
                var distance = BitOperations.PopCount(Convert.ToUInt64(hashHex, 16) ^ targetHash);
                if (distance <= maxDistance)
                    matches.Add((record, hashHex, distance));
            }

            var ordered = matches
                .OrderBy(m => m.Distance)
                .ThenByDescending(m => m.Record.Size)
                .ThenBy(m => m.Record.RelativePath, StringComparer.OrdinalIgnoreCase)
                .Take(limit)
                .ToList();

            if (ordered.Count == 0)
            {
                return new DuplicateScanResult
                {
                    ScannedFiles = files.Count,
                    Message = "未找到相似图片"
                };
            }

            var items = new List<DuplicateItem>
            {
                new()
                {
                    RelativePath = targetRecord.RelativePath,
                    Size = targetRecord.Size,
                    MatchKey = targetHashHex,
                    DHash = targetHashHex
                }
            };
            foreach (var match in ordered)
            {
                items.Add(new DuplicateItem
                {
                    RelativePath = match.Record.RelativePath,
                    Size = match.Record.Size,
                    MatchKey = match.HashHex,
                    DHash = match.HashHex
                });
            }

            var group = new DuplicateGroup
            {
                Kind = "similar",
                Key = targetHashHex,
                Items = items
            };
            return new DuplicateScanResult
            {
                Groups = new[] { group },
                ScannedFiles = files.Count + 1,
                DuplicateFileCount = ordered.Count + 1,
                Message = $"找到 {ordered.Count} 张与“{targetRecord.Name}”相似的图片（阈值 {maxDistance}，已比对 {files.Count} 张）"
            };
        }
        catch (OperationCanceledException)
        {
            return new DuplicateScanResult { Cancelled = true, Message = "已取消查找" };
        }
        finally
        {
            if (dirty.Count > 0)
            {
                try { _store.UpsertHashRecords(dirty.Values); } catch { }
            }
        }
    }

    private sealed class SimilarBucket
    {
        public ulong Representative;
        public List<DuplicateItem> Items { get; } = new();
        public SimilarBucket(ulong representative) => Representative = representative;
    }

    private string? GetDHash(AssetRecord record, Dictionary<string, FileHashRecord> cache,
        Dictionary<string, FileHashRecord> dirty, CancellationToken ct)
    {
        if (cache.TryGetValue(record.RelativePath, out var cached)
            && cached.Size == record.Size
            && cached.ModifiedTicks == record.ModifiedUtc.Ticks
            && !string.IsNullOrEmpty(cached.DHash))
        {
            return cached.DHash;
        }

        try
        {
            ct.ThrowIfCancellationRequested();
            var full = _paths.ToFull(record.RelativePath);
            if (!File.Exists(full)) return null;

            ulong hash;
            using (var stream = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (var image = Image.FromStream(stream, useEmbeddedColorManagement: false, validateImageData: false))
            using (var small = new Bitmap(9, 8, System.Drawing.Imaging.PixelFormat.Format24bppRgb))
            {
                using (var g = Graphics.FromImage(small))
                {
                    g.InterpolationMode = InterpolationMode.HighQualityBilinear;
                    g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                    g.DrawImage(image, 0, 0, 9, 8);
                }

                var gray = new int[9, 8];
                for (var x = 0; x < 9; x++)
                {
                    for (var y = 0; y < 8; y++)
                    {
                        var c = small.GetPixel(x, y);
                        gray[x, y] = (int)(0.299 * c.R + 0.587 * c.G + 0.114 * c.B);
                    }
                }

                hash = 0;
                for (var y = 0; y < 8; y++)
                {
                    for (var x = 0; x < 8; x++)
                    {
                        hash <<= 1;
                        if (gray[x, y] > gray[x + 1, y]) hash |= 1;
                    }
                }
            }

            var hashHex = hash.ToString("X16");
            var preservedSha = cached is not null && cached.Size == record.Size && cached.ModifiedTicks == record.ModifiedUtc.Ticks
                ? cached.Sha256
                : null;
            var updated = new FileHashRecord
            {
                RelativePath = record.RelativePath,
                Size = record.Size,
                ModifiedTicks = record.ModifiedUtc.Ticks,
                Sha256 = preservedSha,
                DHash = hashHex,
                UpdatedUtc = DateTime.UtcNow
            };
            cache[record.RelativePath] = updated;
            dirty[record.RelativePath] = updated;
            return hashHex;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    private static string FormatSize(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        double value = bytes;
        string[] units = { "KB", "MB", "GB", "TB" };
        var index = -1;
        do
        {
            value /= 1024;
            index++;
        } while (value >= 1024 && index < units.Length - 1);
        return $"{value:0.##} {units[index]}";
    }
}
