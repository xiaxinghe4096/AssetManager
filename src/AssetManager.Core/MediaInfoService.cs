using System.Collections.Concurrent;
using System.Drawing;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Globalization;
using System.Text;

namespace AssetManager.Core;

/// <summary>
/// 读取文件的技术信息：图片宽高与 EXIF、字体家族 / 样式 / 字形数，
/// 视频 / 音频 / 文档通过 Windows Shell 属性（详情列）读取时长、分辨率、编码、页数、作者等。
/// 结果带缓存，供详情面板、CLI 与 MCP 查询。
/// </summary>
public static class MediaInfoService
{
    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        "jpg", "jpeg", "jpe", "jfif", "png", "apng", "bmp", "dib", "gif", "webp",
        "tif", "tiff", "ico", "cur", "wdp", "hdp"
    };

    private static readonly HashSet<string> FontExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        "ttf", "otf", "ttc", "otc", "woff", "woff2", "eot", "fon", "fnt", "pfb", "pfm", "afm", "bdf", "pcf"
    };

    private sealed record CacheEntry(long Length, long Ticks, IReadOnlyDictionary<string, string> Info);

    private static readonly ConcurrentDictionary<string, CacheEntry> Cache = new(StringComparer.OrdinalIgnoreCase);

    private static readonly string[] IgnoredShellKeys =
    {
        "名称", "Name", "大小", "Size", "项目类型", "Item type", "修改日期", "Date modified",
        "创建日期", "Date created", "访问日期", "Date accessed", "属性", "Attributes",
        "文件夹", "Folder", "文件夹路径", "Folder path", "路径", "Path", "计算机", "Computer",
        "共享", "Shared", "共享状态", "Sharing status", "所有者", "Owner", "标记", "Tags",
        "分级", "Rating", "评星", "星级"
    };

    public static IReadOnlyDictionary<string, string> Get(string fullPath)
    {
        var result = new Dictionary<string, string>();
        try
        {
            if (!File.Exists(fullPath)) return result;

            var info = new FileInfo(fullPath);
            if (Cache.TryGetValue(fullPath, out var entry) && entry.Length == info.Length && entry.Ticks == info.LastWriteTimeUtc.Ticks)
                return entry.Info;

            var extension = info.Extension.TrimStart('.').ToLowerInvariant();
            if (ImageExtensions.Contains(extension))
            {
                var imageInfo = TryGetImageInfo(fullPath);
                if (imageInfo.Count > 0) result = imageInfo;
                try
                {
                    var ai = AiMetadataService.TryRead(fullPath);
                    if (ai is not null)
                    {
                        foreach (var pair in ai.ToInfoPairs())
                            result[pair.Key] = pair.Value;
                    }
                }
                catch
                {
                    // AI 生成元数据解析失败不影响基础技术信息
                }
            }
            else if (FontExtensions.Contains(extension))
            {
                var fontInfo = TryGetFontInfo(fullPath, extension);
                if (fontInfo.Count > 0) result = fontInfo;
            }

            if (result.Count == 0)
            {
                result = GetShellInfo(fullPath);
            }

            if (Cache.Count > 2000) Cache.Clear();
            Cache[fullPath] = new CacheEntry(info.Length, info.LastWriteTimeUtc.Ticks, result);
        }
        catch
        {
            // 读取失败时返回已获得的部分信息
        }
        return result;
    }

    // ---------- 图片 / EXIF ----------

    private static Dictionary<string, string> TryGetImageInfo(string fullPath)
    {
        var result = new Dictionary<string, string>();
        try
        {
            using var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var image = Image.FromStream(stream, useEmbeddedColorManagement: false, validateImageData: false);

            result["宽度"] = image.Width.ToString(CultureInfo.InvariantCulture) + " px";
            result["高度"] = image.Height.ToString(CultureInfo.InvariantCulture) + " px";
            result["像素格式"] = image.PixelFormat.ToString();
            if (image.HorizontalResolution > 0)
                result["分辨率"] = $"{image.HorizontalResolution:0.#} × {image.VerticalResolution:0.#} DPI";

            string? orientation = null;
            foreach (var item in image.PropertyItems)
            {
                try
                {
                    switch (item.Id)
                    {
                        case 0x010F:
                            AddIfNotEmpty(result, "相机厂商", ReadAscii(item));
                            break;
                        case 0x0110:
                            AddIfNotEmpty(result, "相机型号", ReadAscii(item));
                            break;
                        case 0x0112:
                            orientation = DescribeOrientation(ReadUInt16(item));
                            break;
                        case 0x0132:
                            AddIfNotEmpty(result, "修改时间", ReadAscii(item));
                            break;
                        case 0x9003:
                            AddIfNotEmpty(result, "拍摄时间", ReadAscii(item));
                            break;
                        case 0x9004:
                            AddIfNotEmpty(result, "数字化时间", ReadAscii(item));
                            break;
                        case 0x829A:
                            AddIfNotEmpty(result, "曝光时间", DescribeExposure(ReadRational(item)));
                            break;
                        case 0x829D:
                            AddIfNotEmpty(result, "光圈", DescribeFNumber(ReadRational(item)));
                            break;
                        case 0x8827:
                            AddIfNotEmpty(result, "ISO", ReadUInt16(item).ToString(CultureInfo.InvariantCulture));
                            break;
                        case 0x920A:
                            AddIfNotEmpty(result, "焦距", DescribeFocalLength(ReadRational(item)));
                            break;
                        case 0x010E:
                            AddIfNotEmpty(result, "图像描述", ReadAscii(item));
                            break;
                        case 0x013B:
                            AddIfNotEmpty(result, "作者", ReadAscii(item));
                            break;
                        case 0x8298:
                            AddIfNotEmpty(result, "版权", ReadAscii(item));
                            break;
                        case 0xA002:
                            AddIfNotEmpty(result, "EXIF 宽度", ReadUInt32(item).ToString(CultureInfo.InvariantCulture) + " px");
                            break;
                        case 0xA003:
                            AddIfNotEmpty(result, "EXIF 高度", ReadUInt32(item).ToString(CultureInfo.InvariantCulture) + " px");
                            break;
                    }
                }
                catch
                {
                    // 单个 EXIF 项解析失败不影响其他项
                }
            }
            if (!string.IsNullOrEmpty(orientation)) result["方向"] = orientation;
        }
        catch
        {
            result.Clear();
        }
        return result;
    }

    private static void AddIfNotEmpty(Dictionary<string, string> dict, string key, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value) && !dict.ContainsKey(key))
            dict[key] = value!.Trim();
    }

    private static string ReadAscii(PropertyItem item)
    {
        var bytes = item.Value ?? Array.Empty<byte>();
        var end = Array.IndexOf(bytes, (byte)0);
        if (end >= 0) bytes = bytes[..end];
        return Encoding.UTF8.GetString(bytes).Trim();
    }

    private static ushort ReadUInt16(PropertyItem item)
    {
        var bytes = item.Value ?? Array.Empty<byte>();
        if (bytes.Length < 2) return 0;
        return BitConverter.ToUInt16(bytes, 0);
    }

    private static uint ReadUInt32(PropertyItem item)
    {
        var bytes = item.Value ?? Array.Empty<byte>();
        if (bytes.Length < 4) return 0;
        return BitConverter.ToUInt32(bytes, 0);
    }

    private static (double Value, double Den)? ReadRational(PropertyItem item)
    {
        var bytes = item.Value ?? Array.Empty<byte>();
        if (bytes.Length < 8) return null;
        var num = BitConverter.ToUInt32(bytes, 0);
        var den = BitConverter.ToUInt32(bytes, 4);
        if (den == 0) return null;
        return (num / (double)den, num);
    }

    private static string? DescribeExposure((double Value, double Num)? r)
    {
        if (r is null || r.Value.Value <= 0) return null;
        var v = r.Value.Value;
        if (v < 1) return $"1/{Math.Round(1 / v)} 秒";
        return $"{v:0.##} 秒";
    }

    private static string? DescribeFNumber((double Value, double Num)? r)
    {
        if (r is null || r.Value.Value <= 0) return null;
        return $"f/{r.Value.Value:0.#}";
    }

    private static string? DescribeFocalLength((double Value, double Num)? r)
    {
        if (r is null || r.Value.Value <= 0) return null;
        return $"{r.Value.Value:0.#} mm";
    }

    private static string DescribeOrientation(ushort value) => value switch
    {
        1 => "正常",
        2 => "水平翻转",
        3 => "旋转 180°",
        4 => "垂直翻转",
        5 => "转置",
        6 => "顺时针旋转 90°",
        7 => "横向转置",
        8 => "逆时针旋转 90°",
        _ => value.ToString(CultureInfo.InvariantCulture)
    };

    // ---------- 字体 ----------

    private static Dictionary<string, string> TryGetFontInfo(string fullPath, string extension)
    {
        var result = new Dictionary<string, string>();
        try
        {
            if (extension is "ttf" or "otf" or "ttc" or "otc")
            {
                using var fonts = new PrivateFontCollection();
                fonts.AddFontFile(fullPath);
                if (fonts.Families.Length > 0)
                {
                    var names = fonts.Families.Select(f => f.Name).Distinct().ToList();
                    result["字体家族"] = string.Join(" / ", names);
                }
            }

            ParseSfnt(fullPath, result);
            result.TryAdd("字体格式", extension.ToUpperInvariant());
        }
        catch
        {
            // 非常规字体格式交回 Shell 属性
            result.Clear();
        }
        return result;
    }

    private static void ParseSfnt(string fullPath, Dictionary<string, string> result)
    {
        try
        {
            var bytes = File.ReadAllBytes(fullPath);
            if (bytes.Length < 12) return;

            int U16(int pos) => (bytes[pos] << 8) | bytes[pos + 1];
            uint U32(int pos) => ((uint)bytes[pos] << 24) | ((uint)bytes[pos + 1] << 16)
                                 | ((uint)bytes[pos + 2] << 8) | bytes[pos + 3];

            var offset = 0;
            if (bytes[0] == 't' && bytes[1] == 't' && bytes[2] == 'c' && bytes[3] == 'f')
            {
                var numFonts = U32(8);
                if (numFonts == 0) return;
                offset = (int)U32(12);
            }
            if (offset + 12 > bytes.Length) return;

            var numTables = U16(offset + 4);
            long maxpOffset = -1, maxpLength = 0, os2Offset = -1, os2Length = 0;
            for (var i = 0; i < numTables; i++)
            {
                var record = offset + 12 + i * 16;
                if (record + 16 > bytes.Length) break;
                var tableTag = Encoding.ASCII.GetString(bytes, record, 4);
                var tableOffset = U32(record + 8);
                var tableLength = U32(record + 12);
                if (tableTag == "maxp")
                {
                    maxpOffset = tableOffset;
                    maxpLength = tableLength;
                }
                else if (tableTag == "OS/2")
                {
                    os2Offset = tableOffset;
                    os2Length = tableLength;
                }
            }

            if (maxpOffset >= 0 && maxpLength >= 6 && maxpOffset + 6 <= bytes.Length)
            {
                result["字形数"] = U16((int)maxpOffset + 4).ToString(CultureInfo.InvariantCulture);
            }

            if (os2Offset >= 0 && os2Length >= 64 && os2Offset + 64 <= bytes.Length)
            {
                var fsSelection = U16((int)os2Offset + 62);
                var bold = (fsSelection & 0x20) != 0;
                var italic = (fsSelection & 0x01) != 0;
                result["字体样式"] = (bold, italic) switch
                {
                    (true, true) => "Bold Italic",
                    (true, false) => "Bold",
                    (false, true) => "Italic",
                    _ => "Regular"
                };
            }
        }
        catch
        {
            // 解析失败时保留已得到的信息
        }
    }

    // ---------- Shell 属性（视频 / 音频 / 文档等） ----------

    private static Dictionary<string, string> GetShellInfo(string fullPath)
    {
        Dictionary<string, string>? captured = null;
        var thread = new Thread(() =>
        {
            try
            {
                captured = ReadShellDetails(fullPath);
            }
            catch
            {
                captured = new Dictionary<string, string>();
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
        if (!thread.Join(TimeSpan.FromSeconds(6)))
            return new Dictionary<string, string>();
        return captured ?? new Dictionary<string, string>();
    }

    private static Dictionary<string, string> ReadShellDetails(string fullPath)
    {
        var result = new Dictionary<string, string>();
        var shellType = Type.GetTypeFromProgID("Shell.Application");
        if (shellType is null) return result;

        dynamic shell = Activator.CreateInstance(shellType)!;
        var dir = Path.GetDirectoryName(fullPath) ?? "";
        var fileName = Path.GetFileName(fullPath);
        dynamic? folder = shell.NameSpace(dir);
        if (folder is null) return result;
        dynamic? item = folder.ParseName(fileName);
        if (item is null) return result;

        var emptyStreak = 0;
        for (var i = 0; i < 330; i++)
        {
            string? key = null;
            string? value = null;
            try { key = folder.GetDetailsOf(null, i) as string; } catch { }
            try { value = folder.GetDetailsOf(item, i) as string; } catch { }

            if (string.IsNullOrWhiteSpace(key)) break;

            if (string.IsNullOrWhiteSpace(value))
            {
                emptyStreak++;
                if (emptyStreak > 60) break;
                continue;
            }
            emptyStreak = 0;

            var trimmedKey = key.Trim();
            if (IgnoredShellKeys.Any(k => k.Equals(trimmedKey, StringComparison.OrdinalIgnoreCase))) continue;
            if (!result.ContainsKey(trimmedKey))
                result[trimmedKey] = value!.Trim();
        }
        return result;
    }
}
