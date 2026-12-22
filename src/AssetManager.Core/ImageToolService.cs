using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;

namespace AssetManager.Core;

/// <summary>图片格式转换 / 压缩选项。</summary>
public sealed class ImageToolOptions
{
    /// <summary>keep / jpg / png / bmp / tif</summary>
    public string OutputFormat { get; set; } = "keep";
    /// <summary>JPG 质量 1-100。</summary>
    public int Quality { get; set; } = 82;
    /// <summary>最长边限制（像素），0 表示不缩放。</summary>
    public int MaxSide { get; set; }
    /// <summary>目标文件大小（KB），仅 JPG 输出生效；0 或 null 表示按质量压缩。</summary>
    public int? TargetSizeKb { get; set; }
    /// <summary>覆盖原文件（仅同格式）。</summary>
    public bool Overwrite { get; set; }
}

public sealed record ImageToolResult
{
    public bool Success { get; init; }
    public string Error { get; init; } = "";
    public string Message { get; init; } = "";
    public long OriginalBytes { get; init; }
    public long OutputBytes { get; init; }
    public int OutputWidth { get; init; }
    public int OutputHeight { get; init; }
    /// <summary>指定了目标大小时，是否成功压到目标大小以内。</summary>
    public bool TargetMet { get; init; } = true;
}

/// <summary>基于 GDI+ 的图片格式转换与压缩（JPG / PNG / BMP / TIFF）。</summary>
public static class ImageToolService
{
    private static readonly HashSet<string> SupportedSourceExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        "jpg", "jpeg", "jpe", "jfif", "png", "apng", "bmp", "dib", "tif", "tiff"
    };

    public static bool IsSupportedExtension(string? extension)
    {
        var ext = (extension ?? "").Trim().TrimStart('.').ToLowerInvariant();
        return SupportedSourceExtensions.Contains(ext);
    }

    public static string NormalizeExtension(string? extension)
    {
        var ext = (extension ?? "").Trim().TrimStart('.').ToLowerInvariant();
        return ext switch
        {
            "jpeg" or "jpe" or "jfif" => "jpg",
            "apng" => "png",
            "dib" => "bmp",
            "tiff" => "tif",
            _ => ext
        };
    }

    /// <summary>根据源扩展名与目标格式返回最终扩展名（jpg/png/bmp/tif）；无法转换时返回 null。</summary>
    public static string? ResolveTargetExtension(string? sourceExtension, string? outputFormat)
    {
        var sourceExt = (sourceExtension ?? "").Trim().TrimStart('.').ToLowerInvariant();
        if (!SupportedSourceExtensions.Contains(sourceExt)) return null;
        var format = (outputFormat ?? "keep").Trim().ToLowerInvariant();
        if (format is "jpg" or "jpeg") return "jpg";
        if (format == "png") return "png";
        if (format == "bmp") return "bmp";
        if (format is "tif" or "tiff") return "tif";
        // keep：按原格式输出
        return NormalizeExtension(sourceExt) switch
        {
            "jpg" => "jpg",
            "png" => "png",
            "bmp" => "bmp",
            "tif" => "tif",
            _ => null
        };
    }

    public static ImageToolResult Process(string sourceFullPath, string destinationFullPath, ImageToolOptions options,
        CancellationToken cancellationToken = default)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!File.Exists(sourceFullPath))
                return Fail("源文件不存在");
            var sourceExt = Path.GetExtension(sourceFullPath).TrimStart('.').ToLowerInvariant();
            var format = ResolveTargetExtension(sourceExt, options.OutputFormat);
            if (format is null)
                return Fail($"不支持的图片格式或无法保持原格式：{sourceExt}");

            var isJpeg = format == "jpg";
            var quality = Math.Clamp(options.Quality, 1, 100);
            var maxSide = Math.Max(0, options.MaxSide);
            long targetBytes = options.TargetSizeKb is > 0 ? options.TargetSizeKb.Value * 1024L : 0;
            if (targetBytes > 0 && !isJpeg)
                return Fail("目标大小压缩仅支持 JPG 输出，请把目标格式设为 JPG（或保持原格式为 JPG）");

            var originalBytes = new FileInfo(sourceFullPath).Length;
            Bitmap source;
            try
            {
                using var fs = new FileStream(sourceFullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var image = Image.FromStream(fs, useEmbeddedColorManagement: false, validateImageData: false);
                source = new Bitmap(image);
            }
            catch (Exception ex)
            {
                return Fail("无法读取图片：" + ex.Message);
            }

            try
            {
                var (width, height) = ScaleSize(source.Width, source.Height, maxSide);
                byte[]? bytes = null;
                var finalWidth = width;
                var finalHeight = height;
                var targetMet = true;

                if (isJpeg && targetBytes > 0)
                {
                    for (var attempt = 0; ; attempt++)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        using var bitmap = RenderBitmap(source, width, height, transparent: false);
                        int low = 5, high = 95;
                        byte[]? best = null;
                        while (low <= high)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            var mid = (low + high) / 2;
                            var candidate = Encode(bitmap, format, mid);
                            if (candidate.Length <= targetBytes)
                            {
                                best = candidate;
                                low = mid + 1;
                            }
                            else
                            {
                                high = mid - 1;
                            }
                        }

                        if (best is not null)
                        {
                            bytes = best;
                            finalWidth = width;
                            finalHeight = height;
                            targetMet = true;
                            break;
                        }

                        if (attempt >= 6 || Math.Max(width, height) <= 64)
                        {
                            bytes = Encode(bitmap, format, 5);
                            finalWidth = width;
                            finalHeight = height;
                            targetMet = bytes.Length <= targetBytes;
                            break;
                        }

                        width = Math.Max(1, (int)Math.Round(width * 0.82));
                        height = Math.Max(1, (int)Math.Round(height * 0.82));
                    }
                }
                else
                {
                    using var bitmap = RenderBitmap(source, width, height, transparent: format == "png");
                    bytes = Encode(bitmap, format, quality);
                    finalWidth = width;
                    finalHeight = height;
                }

                if (bytes is null || bytes.Length == 0)
                    return Fail("图片编码失败");

                var destDir = Path.GetDirectoryName(destinationFullPath);
                if (!string.IsNullOrEmpty(destDir)) Directory.CreateDirectory(destDir);
                var tempPath = destinationFullPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try
                {
                    File.WriteAllBytes(tempPath, bytes);
                    if (options.Overwrite)
                    {
                        File.Move(tempPath, destinationFullPath, overwrite: true);
                    }
                    else
                    {
                        if (File.Exists(destinationFullPath))
                        {
                            try { File.Delete(tempPath); } catch { }
                            return Fail("目标文件已存在：" + Path.GetFileName(destinationFullPath));
                        }
                        File.Move(tempPath, destinationFullPath);
                    }
                }
                catch
                {
                    try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
                    throw;
                }

                var ratio = originalBytes > 0 ? (double)bytes.Length / originalBytes : 1;
                var changeText = ratio < 1
                    ? $"压缩至 {ratio * 100:0.#}%"
                    : $"体积变为 {ratio * 100:0.#}%";
                var targetText = targetBytes > 0 && !targetMet
                    ? $"（未达到目标 {options.TargetSizeKb} KB，已尽量压缩）"
                    : "";
                return new ImageToolResult
                {
                    Success = true,
                    Message = $"已生成 {Path.GetFileName(destinationFullPath)}：{FormatSize(originalBytes)} → {FormatSize(bytes.Length)}，" +
                              $"{finalWidth}×{finalHeight}，{changeText}{targetText}",
                    OriginalBytes = originalBytes,
                    OutputBytes = bytes.Length,
                    OutputWidth = finalWidth,
                    OutputHeight = finalHeight,
                    TargetMet = targetMet
                };
            }
            finally
            {
                source.Dispose();
            }
        }
        catch (OperationCanceledException)
        {
            return Fail("已取消");
        }
        catch (Exception ex)
        {
            return Fail("处理失败：" + ex.Message);
        }
    }

    private static (int Width, int Height) ScaleSize(int width, int height, int maxSide)
    {
        if (width <= 0 || height <= 0) return (1, 1);
        if (maxSide <= 0 || Math.Max(width, height) <= maxSide) return (width, height);
        var scale = maxSide / (double)Math.Max(width, height);
        return (Math.Max(1, (int)Math.Round(width * scale)), Math.Max(1, (int)Math.Round(height * scale)));
    }

    private static Bitmap RenderBitmap(Image source, int width, int height, bool transparent)
    {
        var bitmap = new Bitmap(width, height, transparent ? PixelFormat.Format32bppArgb : PixelFormat.Format24bppRgb);
        using var g = Graphics.FromImage(bitmap);
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.CompositingQuality = CompositingQuality.HighQuality;
        g.SmoothingMode = SmoothingMode.HighQuality;
        g.Clear(transparent ? Color.Transparent : Color.White);
        g.DrawImage(source, new Rectangle(0, 0, width, height), 0, 0, source.Width, source.Height, GraphicsUnit.Pixel);
        return bitmap;
    }

    private static byte[] Encode(Bitmap bitmap, string format, int quality)
    {
        using var ms = new MemoryStream();
        switch (format)
        {
            case "jpg":
            {
                var encoder = ImageCodecInfo.GetImageEncoders().FirstOrDefault(c => c.FormatID == ImageFormat.Jpeg.Guid);
                if (encoder is not null)
                {
                    using var parameters = new EncoderParameters(1);
                    parameters.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, (long)Math.Clamp(quality, 1, 100));
                    bitmap.Save(ms, encoder, parameters);
                }
                else
                {
                    bitmap.Save(ms, ImageFormat.Jpeg);
                }
                break;
            }
            case "png":
                bitmap.Save(ms, ImageFormat.Png);
                break;
            case "bmp":
                bitmap.Save(ms, ImageFormat.Bmp);
                break;
            case "tif":
                bitmap.Save(ms, ImageFormat.Tiff);
                break;
            default:
                throw new InvalidOperationException("不支持的输出格式：" + format);
        }
        return ms.ToArray();
    }

    private static ImageToolResult Fail(string error) => new() { Success = false, Error = error, Message = error };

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
