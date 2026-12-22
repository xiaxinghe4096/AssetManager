using AssetManager.Core;

namespace AssetManager.App;

/// <summary>资产的格式分类：图片 / 视频 / 文档 / 字体，覆盖各类型常见扩展名。</summary>
public static class MediaTypes
{
    public static readonly string[] ImageExtensions =
    {
        "jpg", "jpeg", "jpe", "jfif", "png", "apng", "bmp", "dib", "gif", "webp",
        "tif", "tiff", "ico", "cur", "svg", "svgz", "heic", "heif", "avif", "jxl",
        "psd", "psb", "raw", "cr2", "cr3", "crw", "nef", "nrw", "arw", "srf", "sr2",
        "raf", "orf", "rw2", "dng", "pef", "x3f", "3fr", "erf", "kdc", "mrw", "dcr",
        "mos", "iiq", "rwl", "wdp", "hdp"
    };

    public static readonly string[] VideoExtensions =
    {
        "mp4", "m4v", "mov", "qt", "avi", "mkv", "wmv", "asf", "flv", "f4v", "swf",
        "webm", "mpg", "mpeg", "mpe", "m2v", "m2ts", "mts", "ts", "vob", "3gp", "3g2",
        "rm", "rmvb", "ogv", "divx", "mxf"
    };

    public static readonly string[] AudioExtensions =
    {
        "mp3", "wav", "flac", "m4a", "aac", "ogg", "oga", "opus", "wma", "aif", "aiff",
        "ac3", "mka", "amr", "ape", "m4b", "mid", "midi"
    };

    public static readonly string[] DocumentExtensions =
    {
        "pdf", "doc", "docx", "docm", "dot", "dotx", "xls", "xlsx", "xlsm", "xlsb",
        "xlt", "xltx", "ppt", "pptx", "pptm", "pot", "potx", "pps", "ppsx",
        "txt", "text", "md", "markdown", "rtf", "csv", "tsv",
        "odt", "ods", "odp", "odg", "odf", "wps", "et", "dps", "pages", "numbers", "key",
        "epub", "mobi", "azw", "azw3", "djvu", "chm", "tex", "log",
        "json", "xml", "yaml", "yml", "html", "htm", "xps", "oxps", "ofd"
    };

    public static readonly string[] FontExtensions =
    {
        "ttf", "otf", "ttc", "otc", "woff", "woff2", "eot", "fon", "fnt",
        "pfb", "pfm", "afm", "bdf", "pcf"
    };

    private static readonly HashSet<string> ImageSet = new(ImageExtensions, StringComparer.OrdinalIgnoreCase);
    private static readonly HashSet<string> VideoSet = new(VideoExtensions, StringComparer.OrdinalIgnoreCase);
    private static readonly HashSet<string> AudioSet = new(AudioExtensions, StringComparer.OrdinalIgnoreCase);
    private static readonly HashSet<string> DocumentSet = new(DocumentExtensions, StringComparer.OrdinalIgnoreCase);
    private static readonly HashSet<string> FontSet = new(FontExtensions, StringComparer.OrdinalIgnoreCase);

    public static bool IsImage(AssetItem item) =>
        !item.IsDirectory && ImageSet.Contains(item.Extension);

    public static bool IsVideo(AssetItem item) =>
        !item.IsDirectory && VideoSet.Contains(item.Extension);

    public static bool IsAudio(AssetItem item) =>
        !item.IsDirectory && AudioSet.Contains(item.Extension);

    public static bool IsDocument(AssetItem item) =>
        !item.IsDirectory && DocumentSet.Contains(item.Extension);

    public static bool IsFont(AssetItem item) =>
        !item.IsDirectory && FontSet.Contains(item.Extension);

    public static bool IsPdf(AssetItem item) =>
        !item.IsDirectory && item.Extension.Equals("pdf", StringComparison.OrdinalIgnoreCase);

    public static bool IsText(AssetItem item) =>
        !item.IsDirectory && DocumentTextService.IsTextExtension(item.Extension);

    public static bool IsExtractableDocument(AssetItem item) =>
        !item.IsDirectory && DocumentTextService.CanExtractDocument(item.Extension);

    /// <summary>软件内查看器可处理的媒体类型（图片 / 视频 / 音频）。</summary>
    public static bool IsMedia(AssetItem item) => IsImage(item) || IsVideo(item) || IsAudio(item);
}
