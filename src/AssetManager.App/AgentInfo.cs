using System.IO;

namespace AssetManager.App;

/// <summary>生成给 Agent 看的连接说明（MCP / CLI），并定位随软件发布的 Agent 可执行文件。</summary>
public static class AgentInfo
{
    public const string McpExeName = "asset-manager-mcp.exe";
    public const string CliExeName = "amcli.exe";

    public static string? FindMcpExecutable() => FindTool(McpExeName, "AssetManager.Mcp");

    public static string? FindCliExecutable() => FindTool(CliExeName, "AssetManager.Cli");

    /// <summary>定位随软件发布 / 工作区中的浏览器扩展目录。</summary>
    public static string? FindBrowserExtensionDirectory()
    {
        var baseDir = AppContext.BaseDirectory;
        var candidates = new List<string>
        {
            Path.Combine(baseDir, "browser-extension")
        };
        var dir = new DirectoryInfo(baseDir);
        for (var i = 0; i < 7 && dir is not null; i++, dir = dir.Parent)
        {
            candidates.Add(Path.Combine(dir.FullName, "browser-extension"));
            candidates.Add(Path.Combine(dir.FullName, "dist", "AssetManager.App", "browser-extension"));
        }
        foreach (var candidate in candidates)
        {
            try
            {
                var full = Path.GetFullPath(candidate);
                if (File.Exists(Path.Combine(full, "manifest.json"))) return full;
            }
            catch
            {
                // 忽略非法路径
            }
        }
        return null;
    }

    private static string? FindTool(string exeName, string projectDirName)
    {
        var baseDir = AppContext.BaseDirectory;
        var candidates = new List<string>
        {
            Path.Combine(baseDir, exeName),
            Path.Combine(baseDir, "..", projectDirName, exeName)
        };

        var dir = new DirectoryInfo(baseDir);
        for (var i = 0; i < 6 && dir is not null; i++, dir = dir.Parent)
        {
            candidates.Add(Path.Combine(dir.FullName, "dist", projectDirName, exeName));
            candidates.Add(Path.Combine(dir.FullName, "src", projectDirName, "bin", "Release", "net11.0-windows", exeName));
            candidates.Add(Path.Combine(dir.FullName, "src", projectDirName, "bin", "Debug", "net11.0-windows", exeName));
        }

        foreach (var candidate in candidates)
        {
            try
            {
                var full = Path.GetFullPath(candidate);
                if (File.Exists(full)) return full;
            }
            catch
            {
                // 忽略非法路径
            }
        }
        return null;
    }

    private static string JsonEscape(string text) =>
        text.Replace("\\", "\\\\").Replace("\"", "\\\"");

    public static string BuildMcpConfig(string? rootPath, string? mcpPath)
    {
        var command = string.IsNullOrWhiteSpace(mcpPath) ? McpExeName : mcpPath!;
        var root = string.IsNullOrWhiteSpace(rootPath) ? "" : rootPath!;
        return $$"""
            {
              "mcpServers": {
                "asset-manager": {
                  "command": "{{JsonEscape(command)}}",
                  "args": ["--root", "{{JsonEscape(root)}}"]
                }
              }
            }
            """;
    }

    public static string BuildDescription(string? rootPath, string? mcpPath, string? cliPath)
    {
        var hasRoot = !string.IsNullOrWhiteSpace(rootPath);
        var root = hasRoot ? rootPath! : "<请先在软件中选择库根目录>";
        var mcp = mcpPath ?? $"{McpExeName}（未找到，请先发布或编译 MCP 项目）";
        var cli = cliPath ?? $"{CliExeName}（未找到，请先发布或编译 CLI 项目）";
        var mcpConfig = BuildMcpConfig(hasRoot ? rootPath : "", mcpPath);
        var cliQuoted = cliPath is null ? CliExeName : $"\"{cli}\"";
        var mcpQuoted = mcpPath is null ? McpExeName : $"\"{mcp}\"";

        return $$"""
            【资产管理器 · Agent 连接说明】
            资产库根目录：{{root}}

            一、MCP 服务（推荐 Agent 使用）
            传输方式：stdio 子进程，换行分隔的 JSON-RPC 2.0（MCP 协议）。
            程序路径：{{mcp}}
            启动命令：{{mcpQuoted}} --root "{{root}}"
            MCP 配置示例（可直接复制到支持 MCP 的客户端）：
            {{mcpConfig}}

            可用工具（12 个）：
            - list_directory(path)：浏览目录；path 为相对库根目录的路径，根目录传 ""
            - search_assets(query, tag, tags, min_rating, extensions, type, min_size, max_size, modified_after, modified_before, limit)：搜索文件
            - get_asset_info(path)：获取条目详情、标签、备注、评分，以及 technical 技术信息（图片宽高/EXIF、视频时长/分辨率、文档页数/作者、字体家族/样式/字形数、音频时长/比特率等）
            - update_metadata(path, tags, note, rating)：写标签 / 备注 / 评分
            - create_folder(path)：新建文件夹（支持多级）
            - rename_asset(path, new_name)：重命名
            - move_assets(paths, destination, dry_run, confirm)：移动文件或文件夹
            - delete_assets(paths, dry_run, confirm)：删除；默认只预演，confirm=true 才移入 Windows 回收站
            - get_thumbnail(path, size)：生成 / 获取缩略图缓存
            - get_library_stats()：库统计
            - scan_library()：重新扫描磁盘并刷新索引
            - list_recent_operations(limit)：最近操作审计

            二、CLI 命令行（适合脚本或快速操作）
            命令程序：{{cli}}
            示例：
              {{cliQuoted}} list "素材/2026"
              {{cliQuoted}} search "海报" --ext jpg,png --limit 50
              {{cliQuoted}} info "素材/2026/海报.png"
              {{cliQuoted}} tag "素材/2026/海报.png" --add 精选
              {{cliQuoted}} move "归档" "素材/2026/海报.png" --confirm
              {{cliQuoted}} delete "素材/2026/海报.png" --confirm
              {{cliQuoted}} stats / scan / audit / export-meta / import-meta
            不传 --root 时，CLI / MCP 会自动使用桌面端当前打开的库（也可用环境变量 ASSET_MANAGER_ROOT）。

            三、操作规则
            1. 所有路径相对库根目录，统一用 / 分隔，例如 "素材/2026/海报.png"。
            2. 不要访问 .assetmanager 隐藏目录；包含 .. 或越出库根的路径会被拒绝。
            3. delete_assets 和 CLI delete 默认只返回预演计划，必须 confirm=true（CLI 用 --confirm）才会执行，删除进入 Windows 回收站。
            4. 批量 move_assets 未传 confirm=true 时同样只预演。
            5. 资产类型不限：图片、视频、文档、字体及其他文件都可以管理。
            """;
    }
}
