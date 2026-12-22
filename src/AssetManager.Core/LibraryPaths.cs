namespace AssetManager.Core;

/// <summary>
/// 管理一个资产库的路径规则：库根目录下的隐藏目录 .assetmanager 存索引和缩略图缓存。
/// 所有对外路径都使用相对库根的路径，统一用 / 分隔。
/// </summary>
public sealed class LibraryPaths
{
    public const string MetaDirName = ".assetmanager";
    private static readonly char Sep = Path.DirectorySeparatorChar;

    public string RootPath { get; }

    public LibraryPaths(string rootPath)
    {
        if (string.IsNullOrWhiteSpace(rootPath))
            throw new ArgumentException("库根目录不能为空", nameof(rootPath));

        var full = Path.GetFullPath(rootPath);
        if (!Directory.Exists(full))
            throw new DirectoryNotFoundException($"库根目录不存在：{full}");

        if (full.Length > 3)
            full = full.TrimEnd(Sep, Path.AltDirectorySeparatorChar);
        RootPath = full;
    }

    public string MetaDir => Path.Combine(RootPath, MetaDirName);
    public string DbPath => Path.Combine(MetaDir, "index.db");
    public string ThumbsDir => Path.Combine(MetaDir, "thumbs");
    /// <summary>库内回收站目录：删除到“最近删除”的文件暂存在这里，可恢复。</summary>
    public string TrashDir => Path.Combine(MetaDir, "trash");

    public bool IsInsideRoot(string fullPath)
    {
        var full = Path.GetFullPath(fullPath);
        if (full.Equals(RootPath, StringComparison.OrdinalIgnoreCase)) return true;
        var prefix = RootPath.EndsWith(Sep) ? RootPath : RootPath + Sep;
        return full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>把相对路径规范化为 / 分隔、不带首尾斜杠的形式；禁止 .. 越界。</summary>
    public static string NormalizeRelative(string? relativePath)
    {
        var rel = (relativePath ?? "").Trim().Replace('\\', '/');
        var parts = rel.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var stack = new List<string>();
        foreach (var part in parts)
        {
            if (part == ".") continue;
            if (part == "..")
                throw new InvalidOperationException("路径不允许包含 ..");
            stack.Add(part);
        }
        return string.Join('/', stack);
    }

    public static bool IsValidName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        name = name.Trim();
        if (name is "." or "..") return false;
        if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return false;
        return true;
    }

    public string ToFull(string? relativePath)
    {
        var rel = NormalizeRelative(relativePath);
        var combined = rel.Length == 0
            ? RootPath
            : Path.Combine(RootPath, rel.Replace('/', Sep));
        var full = Path.GetFullPath(combined);
        if (!IsInsideRoot(full))
            throw new InvalidOperationException("路径越出库根目录");
        if (IsInMeta(full))
            throw new InvalidOperationException("不允许访问 .assetmanager 内部目录");
        return full;
    }

    public string ToRelative(string fullPath)
    {
        var full = Path.GetFullPath(fullPath);
        if (!IsInsideRoot(full))
            throw new InvalidOperationException("路径越出库根目录");
        var rel = Path.GetRelativePath(RootPath, full);
        if (rel == ".") return "";
        return rel.Replace('\\', '/');
    }

    public bool IsInMeta(string fullPath)
    {
        try
        {
            var rel = ToRelative(fullPath);
            return rel.Equals(MetaDirName, StringComparison.OrdinalIgnoreCase)
                || rel.StartsWith(MetaDirName + "/", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    public static string CombineRelative(string parent, string child)
    {
        var p = NormalizeRelative(parent);
        var c = NormalizeRelative(child);
        if (p.Length == 0) return c;
        if (c.Length == 0) return p;
        return p + "/" + c;
    }

    public static string GetParent(string relativePath)
    {
        var rel = NormalizeRelative(relativePath);
        var idx = rel.LastIndexOf('/');
        return idx < 0 ? "" : rel[..idx];
    }

    public static string GetName(string relativePath)
    {
        var rel = NormalizeRelative(relativePath);
        var idx = rel.LastIndexOf('/');
        return idx < 0 ? rel : rel[(idx + 1)..];
    }
}
