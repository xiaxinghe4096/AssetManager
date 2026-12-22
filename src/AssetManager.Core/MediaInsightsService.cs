using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;

namespace AssetManager.Core;

/// <summary>
/// 为媒体索引提取尺寸、主色调、时长与 AI 生成信息。
/// 结果按文件大小 / 修改时间缓存到 SQLite，文件未变化时不重复解析。
/// </summary>
public static class MediaInsightsService
{
    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        "jpg", "jpeg", "jpe", "jfif", "png", "apng", "bmp", "dib", "gif", "webp",
        "tif", "tiff", "ico", "heic", "heif", "avif", "jxl", "psd",
        "raw", "cr2", "cr3", "crw", "nef", "nrw", "arw", "srf", "sr2",
        "raf", "orf", "rw2", "dng", "pef", "x3f", "3fr", "erf", "kdc", "mrw", "dcr", "wdp", "hdp"
    };

    private static readonly HashSet<string> TemporalExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        "mp4", "m4v", "mov", "avi", "mkv", "wmv", "flv", "webm", "mpg", "mpeg", "mts", "m2ts", "3gp", "rmvb", "ts",
        "mp3", "wav", "flac", "aac", "m4a", "ogg", "opus", "wma", "aiff", "aif", "mid", "midi"
    };

    public static IReadOnlyCollection<string> IndexedExtensions { get; } =
        ImageExtensions.Concat(TemporalExtensions).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

    public static bool IsIndexedExtension(string extension) => IndexedExtensions.Contains(extension);

    public static AssetMediaRecord Analyze(LibraryPaths paths, AssetRecord record)
    {
        var now = DateTime.UtcNow;
        var width = 0;
        var height = 0;
        double aspect = 0;
        double duration = 0;
        var dominantColor = "";
        var colorBucket = "";
        double brightness = 0;
        AiGenerationInfo? ai = null;

        try
        {
            var full = paths.ToFull(record.RelativePath);
            if (!File.Exists(full))
            {
                return new AssetMediaRecord
                {
                    RelativePath = record.RelativePath,
                    Size = record.Size,
                    ModifiedUtc = record.ModifiedUtc,
                    UpdatedUtc = now
                };
            }

            if (ImageExtensions.Contains(record.Extension))
            {
                TryReadImage(full, out width, out height, out dominantColor, out colorBucket, out brightness);
                if (width > 0 && height > 0) aspect = (double)height / width;

                try { ai = AiMetadataService.TryRead(full); }
                catch { ai = null; }
            }
            else if (TemporalExtensions.Contains(record.Extension))
            {
                try
                {
                    var info = MediaInfoService.Get(full);
                    TryParseMediaInfo(info, out width, out height, out duration);
                    if (width > 0 && height > 0) aspect = (double)height / width;
                }
                catch
                {
                    // Shell 属性读取失败时保留 0
                }
            }
        }
        catch
        {
            // 无法解析的媒体仍写入基础记录，避免每次都重试
        }

        var isAi = ai is not null && ai.HasAnyContent;
        return new AssetMediaRecord
        {
            RelativePath = record.RelativePath,
            Size = record.Size,
            ModifiedUtc = record.ModifiedUtc,
            Width = width,
            Height = height,
            Aspect = aspect,
            DurationSeconds = duration,
            IsAi = isAi,
            AiProvider = ai?.Provider ?? "",
            AiModel = ai?.Model ?? "",
            AiPositivePrompt = ai?.PositivePrompt ?? "",
            AiNegativePrompt = ai?.NegativePrompt ?? "",
            AiSampler = ai?.Sampler ?? "",
            AiScheduler = ai?.Scheduler ?? "",
            AiSeed = ai?.Seed ?? "",
            DominantColor = dominantColor,
            ColorBucket = colorBucket,
            Brightness = brightness,
            UpdatedUtc = now
        };
    }

    private static void TryReadImage(string fullPath, out int width, out int height,
        out string dominantColor, out string colorBucket, out double brightness)
    {
        width = 0;
        height = 0;
        dominantColor = "";
        colorBucket = "";
        brightness = 0;
        try
        {
            using var fs = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var image = Image.FromStream(fs, useEmbeddedColorManagement: false, validateImageData: false);
            if (image.Width <= 0 || image.Height <= 0) return;
            width = image.Width;
            height = image.Height;
            ExtractColor(image, out dominantColor, out colorBucket, out brightness);
        }
        catch
        {
            // 图片损坏或格式不受 GDI+ 支持
        }
    }

    private static void ExtractColor(Image image, out string dominantColor, out string colorBucket, out double brightness)
    {
        dominantColor = "";
        colorBucket = "";
        brightness = 0;
        const int size = 16;
        var bucketCounts = new int[8];
        var bucketR = new long[8];
        var bucketG = new long[8];
        var bucketB = new long[8];
        var totalR = 0L;
        var totalG = 0L;
        var totalB = 0L;
        var totalLuma = 0.0;
        var pixels = 0;

        try
        {
            using var small = new Bitmap(size, size, PixelFormat.Format24bppRgb);
            using (var gfx = Graphics.FromImage(small))
            {
                gfx.InterpolationMode = InterpolationMode.HighQualityBilinear;
                gfx.PixelOffsetMode = PixelOffsetMode.HighQuality;
                gfx.Clear(Color.Transparent);
                gfx.DrawImage(image, 0, 0, size, size);
            }

            for (var y = 0; y < size; y++)
            {
                for (var x = 0; x < size; x++)
                {
                    var c = small.GetPixel(x, y);
                    totalR += c.R;
                    totalG += c.G;
                    totalB += c.B;
                    totalLuma += 0.299 * c.R + 0.587 * c.G + 0.114 * c.B;
                    pixels++;

                    var (h, s, v) = RgbToHsv(c.R, c.G, c.B);
                    if (s < 0.18 || v < 0.15) continue;
                    var bucket = HueBucket(h);
                    bucketCounts[bucket]++;
                    bucketR[bucket] += c.R;
                    bucketG[bucket] += c.G;
                    bucketB[bucket] += c.B;
                }
            }
        }
        catch
        {
            return;
        }
        if (pixels == 0) return;

        brightness = totalLuma / pixels / 255.0;
        var best = -1;
        var bestCount = 0;
        for (var i = 0; i < bucketCounts.Length; i++)
        {
            if (bucketCounts[i] > bestCount)
            {
                bestCount = bucketCounts[i];
                best = i;
            }
        }

        int r, g, b;
        if (best >= 0 && bestCount >= pixels * 0.12)
        {
            colorBucket = BucketName(best);
            r = (int)(bucketR[best] / bestCount);
            g = (int)(bucketG[best] / bestCount);
            b = (int)(bucketB[best] / bestCount);
        }
        else
        {
            colorBucket = "monochrome";
            r = (int)(totalR / pixels);
            g = (int)(totalG / pixels);
            b = (int)(totalB / pixels);
        }

        r = Math.Clamp(r, 0, 255);
        g = Math.Clamp(g, 0, 255);
        b = Math.Clamp(b, 0, 255);
        dominantColor = $"#{r:X2}{g:X2}{b:X2}";
    }

    private static (double H, double S, double V) RgbToHsv(int r, int g, int b)
    {
        double rf = r / 255.0, gf = g / 255.0, bf = b / 255.0;
        var max = Math.Max(rf, Math.Max(gf, bf));
        var min = Math.Min(rf, Math.Min(gf, bf));
        var delta = max - min;
        double h = 0;
        if (delta > 0.0001)
        {
            if (max == rf) h = 60 * (((gf - bf) / delta) % 6);
            else if (max == gf) h = 60 * (((bf - rf) / delta) + 2);
            else h = 60 * (((rf - gf) / delta) + 4);
            if (h < 0) h += 360;
        }
        var s = max <= 0.0001 ? 0 : delta / max;
        return (h, s, max);
    }

    private static int HueBucket(double hue)
    {
        if (hue < 15 || hue >= 345) return 0; // red
        if (hue < 45) return 1;  // orange
        if (hue < 70) return 2;  // yellow
        if (hue < 165) return 3; // green
        if (hue < 195) return 4; // cyan
        if (hue < 255) return 5; // blue
        if (hue < 290) return 6; // purple
        return 7;                // magenta
    }

    private static string BucketName(int index) => index switch
    {
        0 => "red",
        1 => "orange",
        2 => "yellow",
        3 => "green",
        4 => "cyan",
        5 => "blue",
        6 => "purple",
        _ => "magenta"
    };

    private static void TryParseMediaInfo(IReadOnlyDictionary<string, string> info, out int width, out int height, out double duration)
    {
        width = 0;
        height = 0;
        duration = 0;
        foreach (var (key, value) in info)
        {
            if (width == 0 && IsWidthKey(key)) width = ParseLeadingInt(value);
            else if (height == 0 && IsHeightKey(key)) height = ParseLeadingInt(value);
            if (duration <= 0 && IsDurationKey(key)) duration = ParseDuration(value);
        }
    }

    private static bool IsWidthKey(string key) =>
        key is "宽度" or "帧宽度" or "视频宽度" or "Width" or "Frame width" or "Frame Width";

    private static bool IsHeightKey(string key) =>
        key is "高度" or "帧高度" or "视频高度" or "Height" or "Frame height" or "Frame Height";

    private static bool IsDurationKey(string key) =>
        key is "时长" or "长度" or "视频时长" or "音频时长" or "Duration" or "Length";

    private static int ParseLeadingInt(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return 0;
        var digits = 0;
        var started = false;
        foreach (var ch in text.Trim())
        {
            if (char.IsDigit(ch))
            {
                started = true;
                digits = digits * 10 + (ch - '0');
                if (digits > 1_000_000) return 0;
            }
            else if (started)
            {
                break;
            }
        }
        return digits;
    }

    private static double ParseDuration(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return 0;
        var s = text.Trim();
        if (s.Contains("毫秒"))
        {
            var ms = ParseLeadingInt(s);
            return ms / 1000.0;
        }
        if (TimeSpan.TryParseExact(s, new[] { @"hh\:mm\:ss", @"mm\:ss", @"h\:mm\:ss", @"m\:ss" },
                CultureInfo.InvariantCulture, out var ts))
            return Math.Max(0, ts.TotalSeconds);
        if (TimeSpan.TryParse(s, CultureInfo.InvariantCulture, out var parsed))
            return Math.Max(0, parsed.TotalSeconds);
        var numeric = ParseLeadingInt(s);
        return numeric > 0 ? numeric : 0;
    }
}
