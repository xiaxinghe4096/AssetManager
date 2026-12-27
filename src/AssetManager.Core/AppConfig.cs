using System.Text.Json;

namespace AssetManager.Core;

public sealed class AppConfig
{
    public string? ActiveLibraryRoot { get; set; }

    /// <summary>system / light / dark</summary>
    public string? Theme { get; set; } = "system";

    /// <summary>双击图片或视频时是否在软件内打开大图 / 视频播放器</summary>
    public bool OpenMediaInApp { get; set; } = true;

    /// <summary>small / medium / large</summary>
    public string? ThumbnailSize { get; set; } = "medium";

    /// <summary>列表排序方式（名称/时间/大小/类型/评分）</summary>
    public string? Sort { get; set; } = "name_asc";

    /// <summary>导入同名项策略：keepboth / overwrite / skip</summary>
    public string? ImportConflict { get; set; } = "keepboth";

    /// <summary>视图模式：grid / list</summary>
    public string? ViewMode { get; set; } = "grid";

    /// <summary>缩略图宽度（像素），为空时使用 ThumbnailSize 预设</summary>
    public int? ThumbSizePx { get; set; }

    /// <summary>字体缩略图预览文字</summary>
    public string? FontPreviewText { get; set; } = "字体预览 123";

    /// <summary>最近搜索关键词（新的在前，最多 10 条）</summary>
    public List<string> SearchHistory { get; set; } = new();

    /// <summary>大模型 API（在线 / 本地）配置，用于智能命名、描述、标签与分类。</summary>
    public LlmSettings Llm { get; set; } = new();

    /// <summary>是否启用浏览器图片采集本地接收服务（仅监听 127.0.0.1）。</summary>
    public bool BrowserCaptureEnabled { get; set; } = true;
    /// <summary>浏览器图片采集服务端口，默认 52719；浏览器扩展里需填写同一端口。</summary>
    public int BrowserCapturePort { get; set; } = 52719;
    /// <summary>浏览器采集图片默认保存到库内哪个相对文件夹。</summary>
    public string BrowserCaptureFolder { get; set; } = "浏览器采集";

    /// <summary>左侧栏“快速视图”是否折叠（默认折叠，把空间留给文件夹目录树）。</summary>
    public bool LeftQuickViewsCollapsed { get; set; } = true;
    /// <summary>左侧栏“智能文件夹”是否折叠。</summary>
    public bool LeftSmartFoldersCollapsed { get; set; } = true;
    /// <summary>左侧栏“标签筛选”是否折叠。</summary>
    public bool LeftTagFilterCollapsed { get; set; } = true;
}

/// <summary>全局配置（默认打开的库根目录），供桌面端 / CLI / MCP 共享。</summary>
public static class ConfigStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    public static string ConfigDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "AssetManager");

    public static string ConfigFilePath => Path.Combine(ConfigDirectory, "settings.json");

    public static AppConfig Load()
    {
        try
        {
            if (!File.Exists(ConfigFilePath)) return new AppConfig();
            var json = File.ReadAllText(ConfigFilePath);
            return JsonSerializer.Deserialize<AppConfig>(json) ?? new AppConfig();
        }
        catch
        {
            return new AppConfig();
        }
    }

    public static void Save(AppConfig config)
    {
        Directory.CreateDirectory(ConfigDirectory);
        File.WriteAllText(ConfigFilePath, JsonSerializer.Serialize(config, JsonOptions));
    }

    public static string? GetActiveRoot() => Load().ActiveLibraryRoot;

    public static void SetActiveRoot(string rootPath)
    {
        var config = Load();
        config.ActiveLibraryRoot = Path.GetFullPath(rootPath);
        Save(config);
    }
}
