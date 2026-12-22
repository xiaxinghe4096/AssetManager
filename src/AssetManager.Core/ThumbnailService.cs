using System.Collections.Concurrent;
using System.Drawing;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace AssetManager.Core;

/// <summary>
/// 通过 Windows Shell 缩略图接口（IShellItemImageFactory）生成普通文件缩略图，
/// 图片 / 视频 / Office / PDF 等只要系统装了对应预览组件即可出图。结果缓存到 .assetmanager/thumbs。
/// </summary>
public sealed class ThumbnailService
{
    private static readonly HashSet<string> FontPreviewExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        "ttf", "otf", "ttc", "otc"
    };

    private static readonly HashSet<string> FolderPreviewExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        "jpg", "jpeg", "jpe", "jfif", "png", "apng", "bmp", "dib", "gif", "tif", "tiff", "ico"
    };

    private sealed record AspectCacheEntry(long Length, long Ticks, double Aspect);
    private sealed record FolderPreviewCacheEntry(string? CachePath, long DirTicks);

    private readonly LibraryPaths _paths;
    private readonly ConcurrentDictionary<string, AspectCacheEntry> _aspectCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, FolderPreviewCacheEntry> _folderPreviewCache = new(StringComparer.OrdinalIgnoreCase);

    public ThumbnailService(LibraryPaths paths)
    {
        _paths = paths;
        Directory.CreateDirectory(_paths.ThumbsDir);
    }

    public const string DefaultFontPreviewText = "字体预览 123";

    /// <summary>返回缩略图缓存文件的绝对路径；无法生成时返回 null。</summary>
    public string? GetThumbnail(string relativePath, int size = 256, string? fontPreviewText = null)
    {
        var rel = LibraryPaths.NormalizeRelative(relativePath);
        if (rel.Length == 0) return null;

        string full;
        try { full = _paths.ToFull(rel); }
        catch { return null; }

        if (!File.Exists(full)) return null;
        size = Math.Clamp(size, 32, 1024);

        FileInfo info;
        try { info = new FileInfo(full); }
        catch { return null; }

        var extension = info.Extension.TrimStart('.').ToLowerInvariant();
        var isFont = FontPreviewExtensions.Contains(extension);
        var previewText = string.IsNullOrWhiteSpace(fontPreviewText) ? DefaultFontPreviewText : fontPreviewText.Trim();

        var key = BuildKey(rel, size, info.Length, info.LastWriteTimeUtc.Ticks, isFont ? previewText : null);
        var cachePath = Path.Combine(_paths.ThumbsDir, key + ".png");
        if (File.Exists(cachePath) && new FileInfo(cachePath).Length > 0) return cachePath;

        // 字体文件优先绘制可识别的字体预览卡片，失败时再退回系统图标
        byte[]? bytes = isFont ? TryGenerateFontPreview(full, size, previewText) : null;
        bytes ??= GenerateOnStaThread(full, size);
        if (bytes is null || bytes.Length == 0) return null;

        try
        {
            Directory.CreateDirectory(_paths.ThumbsDir);
            var tempPath = cachePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllBytes(tempPath, bytes);
            File.Move(tempPath, cachePath, overwrite: true);
            return cachePath;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>尝试读取图片的高宽比（高度 / 宽度），用于瀑布流布局；失败返回 false。</summary>
    public bool TryGetImageAspect(string relativePath, out double aspect)
    {
        aspect = 0;
        try
        {
            var rel = LibraryPaths.NormalizeRelative(relativePath);
            var full = _paths.ToFull(rel);
            if (!File.Exists(full)) return false;
            var info = new FileInfo(full);
            return TryGetImageAspect(rel, info.Length, info.LastWriteTimeUtc.Ticks, out aspect);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 带内存缓存的高宽比读取：已知文件大小 / 修改时间时无需再次访问磁盘解码图片。
    /// 缓存键包含 rel + size + mtime，文件变化后自动失效。
    /// </summary>
    public bool TryGetImageAspect(string relativePath, long size, long modifiedTicks, out double aspect)
    {
        aspect = 0;
        try
        {
            var rel = LibraryPaths.NormalizeRelative(relativePath);
            if (_aspectCache.TryGetValue(rel, out var cached) &&
                cached.Length == size && cached.Ticks == modifiedTicks && cached.Aspect > 0)
            {
                aspect = cached.Aspect;
                return true;
            }

            var full = _paths.ToFull(rel);
            if (!File.Exists(full)) return false;
            using var fs = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var image = Image.FromStream(fs);
            if (image.Width <= 0 || image.Height <= 0) return false;
            aspect = (double)image.Height / image.Width;
            var info = new FileInfo(full);
            if (_aspectCache.Count > 50000) _aspectCache.Clear();
            _aspectCache[rel] = new AspectCacheEntry(info.Length, info.LastWriteTimeUtc.Ticks, aspect);
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>清空文件夹预览签名缓存（文件变化时由 AssetLibrary 调用）。</summary>
    public void InvalidateFolderPreviewCache() => _folderPreviewCache.Clear();

    /// <summary>
    /// 生成文件夹预览（最多拼接 4 张内容图）。优先直接子文件，不足时再浅层递归子文件夹。
    /// 返回缓存 PNG 路径；没有可预览图片时返回 null。
    /// </summary>
    public string? GetFolderPreview(string relativePath, int size = 256)
    {
        var rel = LibraryPaths.NormalizeRelative(relativePath);
        string full;
        try { full = _paths.ToFull(rel); }
        catch { return null; }
        if (!Directory.Exists(full)) return null;
        size = Math.Clamp(size, 64, 1024);

        long dirTicks;
        try { dirTicks = new DirectoryInfo(full).LastWriteTimeUtc.Ticks; }
        catch { dirTicks = 0; }
        var cacheKey = rel.ToLowerInvariant() + "|" + size;
        if (_folderPreviewCache.TryGetValue(cacheKey, out var cached) &&
            cached.DirTicks == dirTicks &&
            (cached.CachePath is null || File.Exists(cached.CachePath)))
        {
            return cached.CachePath;
        }

        string? result = null;
        List<FileInfo> candidates;
        try { candidates = CollectPreviewImages(full, 6); }
        catch { candidates = new List<FileInfo>(); }

        if (candidates.Count > 0)
        {
            var signature = new StringBuilder();
            signature.Append(rel.ToLowerInvariant()).Append('|').Append(size);
            foreach (var file in candidates)
            {
                signature.Append('|').Append(file.FullName.ToLowerInvariant())
                    .Append('@').Append(file.Length)
                    .Append('@').Append(file.LastWriteTimeUtc.Ticks);
            }
            var hash = SHA256.HashData(Encoding.UTF8.GetBytes(signature.ToString()));
            var cachePath = Path.Combine(_paths.ThumbsDir,
                "folder_" + Convert.ToHexString(hash, 0, 16).ToLowerInvariant() + ".png");
            if (File.Exists(cachePath) && new FileInfo(cachePath).Length > 0)
            {
                result = cachePath;
            }
            else
            {
                var bytes = GenerateFolderPreview(candidates, size);
                if (bytes is { Length: > 0 })
                {
                    try
                    {
                        Directory.CreateDirectory(_paths.ThumbsDir);
                        var tempPath = cachePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
                        File.WriteAllBytes(tempPath, bytes);
                        File.Move(tempPath, cachePath, overwrite: true);
                        result = cachePath;
                    }
                    catch
                    {
                        result = null;
                    }
                }
            }
        }

        if (_folderPreviewCache.Count > 4000) _folderPreviewCache.Clear();
        _folderPreviewCache[cacheKey] = new FolderPreviewCacheEntry(result, dirTicks);
        return result;
    }

    private static List<FileInfo> CollectPreviewImages(string rootFull, int max)
    {
        var result = new List<FileInfo>();
        var queue = new Queue<(DirectoryInfo Dir, int Depth)>();
        queue.Enqueue((new DirectoryInfo(rootFull), 0));
        var visited = 0;

        while (queue.Count > 0 && result.Count < max && visited < 60)
        {
            var (dir, depth) = queue.Dequeue();
            visited++;
            try
            {
                foreach (var file in dir.EnumerateFiles()
                             .Where(f => !LibraryIndexer.ShouldSkip(f) &&
                                         FolderPreviewExtensions.Contains(f.Extension.TrimStart('.').ToLowerInvariant()))
                             .OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase))
                {
                    if (result.Count >= max) break;
                    result.Add(file);
                }
                if (depth >= 3) continue;
                foreach (var sub in dir.EnumerateDirectories()
                             .Where(d => !LibraryIndexer.ShouldSkip(d))
                             .OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase))
                {
                    queue.Enqueue((sub, depth + 1));
                }
            }
            catch
            {
                // 无权限或目录已删除时跳过
            }
        }
        return result;
    }

    private static byte[]? GenerateFolderPreview(List<FileInfo> candidates, int size)
    {
        var images = new List<Image>(4);
        try
        {
            foreach (var file in candidates)
            {
                if (images.Count >= 4) break;
                try
                {
                    using var fs = new FileStream(file.FullName, FileMode.Open, FileAccess.Read,
                        FileShare.ReadWrite | FileShare.Delete);
                    using var image = Image.FromStream(fs);
                    images.Add(new Bitmap(image));
                }
                catch
                {
                    // 单张图片无法解码时跳过
                }
            }
            if (images.Count == 0) return null;

            using var bitmap = new Bitmap(size, size, PixelFormat.Format32bppArgb);
            using var g = Graphics.FromImage(bitmap);
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
            g.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.HighQuality;
            g.Clear(Color.FromArgb(255, 30, 34, 42));

            var gap = Math.Max(2, size / 64);
            var half = size / 2;
            var right = size - half - gap / 2;
            var bottom = size - half - gap / 2;
            var leftW = half - gap / 2;
            var topH = half - gap / 2;
            Rectangle[] rects = images.Count switch
            {
                1 => new[] { new Rectangle(0, 0, size, size) },
                2 => new[]
                {
                    new Rectangle(0, 0, leftW, size),
                    new Rectangle(half + gap / 2, 0, right, size)
                },
                3 => new[]
                {
                    new Rectangle(0, 0, leftW, size),
                    new Rectangle(half + gap / 2, 0, right, topH),
                    new Rectangle(half + gap / 2, half + gap / 2, right, bottom)
                },
                _ => new[]
                {
                    new Rectangle(0, 0, leftW, topH),
                    new Rectangle(half + gap / 2, 0, right, topH),
                    new Rectangle(0, half + gap / 2, leftW, bottom),
                    new Rectangle(half + gap / 2, half + gap / 2, right, bottom)
                }
            };

            for (var i = 0; i < images.Count && i < rects.Length; i++)
                DrawImageCropped(g, images[i], rects[i]);

            using var ms = new MemoryStream();
            bitmap.Save(ms, ImageFormat.Png);
            return ms.ToArray();
        }
        catch
        {
            return null;
        }
        finally
        {
            foreach (var image in images) image.Dispose();
        }
    }

    private static void DrawImageCropped(Graphics g, Image image, Rectangle dest)
    {
        if (dest.Width <= 0 || dest.Height <= 0 || image.Width <= 0 || image.Height <= 0) return;
        var scale = Math.Max((double)dest.Width / image.Width, (double)dest.Height / image.Height);
        var sourceWidth = Math.Min(image.Width, dest.Width / scale);
        var sourceHeight = Math.Min(image.Height, dest.Height / scale);
        var sourceX = (image.Width - sourceWidth) / 2;
        var sourceY = (image.Height - sourceHeight) / 2;
        g.DrawImage(image, dest,
            new RectangleF((float)sourceX, (float)sourceY, (float)sourceWidth, (float)sourceHeight),
            GraphicsUnit.Pixel);
    }

    private static string BuildKey(string rel, int size, long length, long ticks, string? extra = null)
    {
        var text = $"{rel.ToLowerInvariant()}|{size}|{length}|{ticks}";
        if (!string.IsNullOrEmpty(extra)) text += "|" + extra;
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(text));
        return Convert.ToHexString(hash, 0, 16).ToLowerInvariant();
    }

    /// <summary>用 GDI+ 私有字体集合渲染字体预览卡片（支持 ttf / otf / ttc / otc）。</summary>
    private static byte[]? TryGenerateFontPreview(string fullPath, int size, string previewText)
    {
        try
        {
            using var fonts = new PrivateFontCollection();
            fonts.AddFontFile(fullPath);
            if (fonts.Families.Length == 0) return null;
            var family = fonts.Families[0];

            using var bitmap = new Bitmap(size, size, PixelFormat.Format32bppArgb);
            using var g = Graphics.FromImage(bitmap);
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;

            using (var background = new SolidBrush(Color.FromArgb(255, 26, 31, 41)))
                g.FillRectangle(background, 0, 0, size, size);
            using (var border = new Pen(Color.FromArgb(255, 96, 165, 250), Math.Max(1f, size / 64f)))
                g.DrawRectangle(border, 0, 0, size - 1, size - 1);

            using var white = new SolidBrush(Color.FromArgb(255, 242, 244, 247));
            using var muted = new SolidBrush(Color.FromArgb(255, 166, 174, 187));
            using var centered = new StringFormat
            {
                Alignment = StringAlignment.Center,
                LineAlignment = StringAlignment.Center
            };
            using var ellipsis = new StringFormat
            {
                Alignment = StringAlignment.Center,
                Trimming = StringTrimming.EllipsisCharacter,
                FormatFlags = StringFormatFlags.NoWrap
            };

            using (var glyphFont = new Font(family, Math.Max(10f, size * 0.42f), FontStyle.Regular, GraphicsUnit.Pixel))
                g.DrawString("Aa", glyphFont, white, new RectangleF(0, size * 0.05f, size, size * 0.56f), centered);

            using (var labelFont = new Font("Segoe UI", Math.Max(8f, size * 0.075f), FontStyle.Regular, GraphicsUnit.Pixel))
                g.DrawString(family.Name, labelFont, white,
                    new RectangleF(size * 0.08f, size * 0.64f, size * 0.84f, size * 0.17f), ellipsis);

            using (var sampleFont = new Font(family, Math.Max(7f, size * 0.07f), FontStyle.Regular, GraphicsUnit.Pixel))
                g.DrawString(previewText, sampleFont, muted,
                    new RectangleF(size * 0.08f, size * 0.81f, size * 0.84f, size * 0.13f), ellipsis);

            using var ms = new MemoryStream();
            bitmap.Save(ms, ImageFormat.Png);
            return ms.ToArray();
        }
        catch
        {
            return null;
        }
    }

    private static byte[]? GenerateOnStaThread(string fullPath, int size)
    {
        byte[]? result = null;
        var thread = new Thread(() =>
        {
            try
            {
                result = Generate(fullPath, size);
            }
            catch
            {
                result = null;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
        thread.Join(TimeSpan.FromSeconds(15));
        return result;
    }

    private static byte[]? Generate(string fullPath, int size)
    {
        // 先要缩略图，失败再退回图标
        using var bitmap = TryGetShellBitmap(fullPath, size, SIIGBF.THUMBNAILONLY | SIIGBF.BIGGERSIZEOK)
                          ?? TryGetShellBitmap(fullPath, size, SIIGBF.ICONONLY | SIIGBF.BIGGERSIZEOK);
        if (bitmap is null) return null;

        using var ms = new MemoryStream();
        bitmap.Save(ms, ImageFormat.Png);
        return ms.ToArray();
    }

    private static Bitmap? TryGetShellBitmap(string fullPath, int size, SIIGBF flags)
    {
        var iid = new Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b");
        var hr = SHCreateItemFromParsingName(fullPath, IntPtr.Zero, ref iid, out var factory);
        if (hr != 0 || factory is null) return null;

        try
        {
            var hrImage = factory.GetImage(new SIZE { cx = size, cy = size }, flags, out var hBitmap);
            if (hrImage != 0 || hBitmap == IntPtr.Zero) return null;

            try
            {
                using var raw = Bitmap.FromHbitmap(hBitmap);
                return new Bitmap(raw);
            }
            finally
            {
                DeleteObject(hBitmap);
            }
        }
        finally
        {
            Marshal.ReleaseComObject(factory);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SIZE
    {
        public int cx;
        public int cy;
    }

    [Flags]
    private enum SIIGBF
    {
        BIGGERSIZEOK = 0x01,
        ICONONLY = 0x04,
        THUMBNAILONLY = 0x08
    }

    [ComImport]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    [Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b")]
    private interface IShellItemImageFactory
    {
        [PreserveSig]
        int GetImage(SIZE size, SIIGBF flags, out IntPtr phbm);
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = true)]
    private static extern int SHCreateItemFromParsingName(
        string pszPath, IntPtr pbc, ref Guid riid,
        [MarshalAs(UnmanagedType.Interface)] out IShellItemImageFactory? ppv);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr hObject);
}
