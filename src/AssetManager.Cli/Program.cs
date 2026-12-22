using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using AssetManager.Core;

namespace AssetManager.Cli;

internal static class Program
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private static int Main(string[] args)
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        try
        {
            return Run(args);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("错误：" + ex.Message);
            return 1;
        }
    }

    private static int Run(string[] rawArgs)
    {
        string? rootOverride = null;
        var json = false;
        var rest = new List<string>();

        for (var i = 0; i < rawArgs.Length; i++)
        {
            if (rawArgs[i] == "--root")
            {
                if (i + 1 >= rawArgs.Length) throw new InvalidOperationException("--root 缺少路径参数");
                rootOverride = rawArgs[++i];
            }
            else if (rawArgs[i] == "--json")
            {
                json = true;
            }
            else
            {
                rest.Add(rawArgs[i]);
            }
        }

        if (rest.Count == 0 || rest[0] is "help" or "-h" or "--help")
        {
            PrintHelp();
            return 0;
        }

        var command = rest[0].ToLowerInvariant();
        var reader = new ArgReader(rest.Skip(1));

        string ResolveRoot()
        {
            if (!string.IsNullOrWhiteSpace(rootOverride)) return rootOverride!;
            var env = Environment.GetEnvironmentVariable("ASSET_MANAGER_ROOT");
            if (!string.IsNullOrWhiteSpace(env)) return env;
            var active = ConfigStore.GetActiveRoot();
            if (!string.IsNullOrWhiteSpace(active)) return active;
            throw new InvalidOperationException("尚未设置库根目录。请先执行 amcli root <路径>，或加 --root <路径>。");
        }

        switch (command)
        {
            case "root":
            {
                var path = reader.Positionals.FirstOrDefault();
                if (path is null)
                {
                    var active = ConfigStore.GetActiveRoot();
                    Console.WriteLine(string.IsNullOrWhiteSpace(active) ? "（尚未设置库根目录）" : active);
                    return 0;
                }
                var full = Path.GetFullPath(path);
                if (!Directory.Exists(full))
                {
                    Console.Error.WriteLine($"错误：目录不存在：{full}");
                    return 1;
                }
                ConfigStore.SetActiveRoot(full);
                Console.WriteLine("当前库根目录已设置为：" + full);
                return 0;
            }
            case "scan":
            {
                using var lib = AssetLibrary.Open(ResolveRoot());
                var result = lib.SyncNow();
                if (json) PrintJson(result);
                else Console.WriteLine($"{result.Message}，新增/更新 {result.Upserted} 条，移除 {result.Removed} 条");
                return 0;
            }
            case "list":
            {
                using var lib = AssetLibrary.Open(ResolveRoot());
                var rel = reader.Positionals.FirstOrDefault() ?? "";
                var items = lib.ListDirectory(rel);
                if (json)
                {
                    PrintJson(items);
                }
                else
                {
                    Console.WriteLine($"目录：{(rel.Length == 0 ? "（库根目录）" : rel)}（{items.Count} 项）");
                    foreach (var item in items)
                    {
                        if (item.IsDirectory) Console.WriteLine($"[文件夹]  {item.Name}");
                        else
                        {
                            var tags = item.Tags.Count > 0 ? "  #" + string.Join(" #", item.Tags) : "";
                            Console.WriteLine($"{FormatSize(item.Size),10}  {item.ModifiedUtc.ToLocalTime():yyyy-MM-dd HH:mm}  {item.Name}{tags}");
                        }
                    }
                }
                return 0;
            }
            case "search":
            {
                var ext = reader.TakeOption("--ext");
                var tag = reader.TakeOption("--tag");
                var tagsFilter = reader.TakeOption("--tags");
                var minRatingText = reader.TakeOption("--min-rating");
                var minSize = reader.TakeOption("--min-size");
                var maxSize = reader.TakeOption("--max-size");
                var after = reader.TakeOption("--after");
                var before = reader.TakeOption("--before");
                var type = reader.TakeOption("--type");
                var aiOnlyFlag = reader.HasFlag("--ai-only");
                var notAiFlag = reader.HasFlag("--no-ai");
                var model = reader.TakeOption("--model");
                var provider = reader.TakeOption("--provider");
                var prompt = reader.TakeOption("--prompt");
                var color = reader.TakeOption("--color");
                var orientation = reader.TakeOption("--orientation");
                var minWidth = reader.TakeOption("--min-width");
                var maxWidth = reader.TakeOption("--max-width");
                var minHeight = reader.TakeOption("--min-height");
                var maxHeight = reader.TakeOption("--max-height");
                var minDuration = reader.TakeOption("--min-duration");
                var limit = reader.TakeOption("--limit");
                var query = reader.Positionals.FirstOrDefault();

                using var lib = AssetLibrary.Open(ResolveRoot());
                lib.SyncNow();
                var searchQuery = new SearchQuery
                {
                    Text = query,
                    Tag = tag,
                    Tags = tagsFilter is null ? null : SplitTags(tagsFilter).ToList(),
                    MinRating = minRatingText is null ? null : int.Parse(minRatingText, CultureInfo.InvariantCulture),
                    Extensions = ext?.Split(new[] { ',', '，' }, StringSplitOptions.RemoveEmptyEntries).ToList(),
                    DirectoriesOnly = type?.ToLowerInvariant() switch
                    {
                        "files" => false,
                        "folders" or "dirs" => true,
                        _ => null
                    },
                    MinSize = minSize is null ? null : ParseSize(minSize),
                    MaxSize = maxSize is null ? null : ParseSize(maxSize),
                    ModifiedAfterUtc = after is null ? null : ParseDate(after),
                    ModifiedBeforeUtc = before is null ? null : ParseDate(before),
                    AiOnly = aiOnlyFlag ? true : notAiFlag ? false : null,
                    AiModel = model,
                    AiProvider = provider,
                    PromptText = prompt,
                    Color = color,
                    Orientation = orientation,
                    MinWidth = minWidth is null ? null : int.Parse(minWidth, CultureInfo.InvariantCulture),
                    MaxWidth = maxWidth is null ? null : int.Parse(maxWidth, CultureInfo.InvariantCulture),
                    MinHeight = minHeight is null ? null : int.Parse(minHeight, CultureInfo.InvariantCulture),
                    MaxHeight = maxHeight is null ? null : int.Parse(maxHeight, CultureInfo.InvariantCulture),
                    MinDuration = minDuration is null ? null : double.Parse(minDuration, CultureInfo.InvariantCulture),
                    Limit = limit is null ? 200 : int.Parse(limit, CultureInfo.InvariantCulture)
                };
                var results = lib.Search(searchQuery);
                if (json)
                {
                    PrintJson(results);
                }
                else
                {
                    Console.WriteLine($"找到 {results.Count} 项：");
                    foreach (var item in results)
                    {
                        var tags = item.Tags.Count > 0 ? "  #" + string.Join(" #", item.Tags) : "";
                        if (item.IsDirectory) Console.WriteLine($"[文件夹]  {item.RelativePath}");
                        else Console.WriteLine($"{FormatSize(item.Size),10}  {item.RelativePath}{tags}");
                    }
                }
                return 0;
            }
            case "info":
            {
                var rel = RequirePositional(reader, "info <路径>");
                using var lib = AssetLibrary.Open(ResolveRoot());
                var item = lib.GetItem(rel) ?? throw new InvalidOperationException($"文件或文件夹不存在：{rel}");
                var fullPath = lib.ToFullPath(item.RelativePath);
                var technical = item.IsDirectory
                    ? new Dictionary<string, string>()
                    : lib.GetTechnicalInfo(item.RelativePath).ToDictionary(kv => kv.Key, kv => kv.Value);
                if (json)
                {
                    PrintJson(new { item, fullPath, technical });
                }
                else
                {
                    Console.WriteLine($"名称：{item.Name}");
                    Console.WriteLine($"类型：{(item.IsDirectory ? "文件夹" : item.Extension.Length > 0 ? item.Extension : "文件")}");
                    Console.WriteLine($"相对路径：{item.RelativePath}");
                    Console.WriteLine($"完整路径：{fullPath}");
                    if (!item.IsDirectory) Console.WriteLine($"大小：{FormatSize(item.Size)}（{item.Size} 字节）");
                    Console.WriteLine($"修改时间：{item.ModifiedUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss}");
                    Console.WriteLine($"创建时间：{item.CreatedUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss}");
                    Console.WriteLine($"标签：{(item.Tags.Count == 0 ? "（无）" : string.Join(", ", item.Tags))}");
                    Console.WriteLine($"评分：{item.Rating}");
                    Console.WriteLine($"备注：{(item.Note.Length == 0 ? "（无）" : item.Note)}");
                    if (technical.Count > 0)
                    {
                        Console.WriteLine("技术信息：");
                        foreach (var (k, v) in technical)
                            Console.WriteLine($"  {k}：{v}");
                    }
                }
                return 0;
            }
            case "tag":
            {
                var rel = RequirePositional(reader, "tag <路径> --set/--add/--remove");
                var set = reader.TakeOption("--set");
                var add = reader.TakeOption("--add");
                var remove = reader.TakeOption("--remove");
                if (set is null && add is null && remove is null)
                    throw new InvalidOperationException("请至少指定 --set、--add 或 --remove");

                using var lib = AssetLibrary.Open(ResolveRoot());
                var current = lib.Store.GetMetadata(lib.ToRelativePath(lib.ToFullPath(rel)));
                var tags = set is not null
                    ? SplitTags(set).ToList()
                    : current.Tags.ToList();

                if (add is not null)
                {
                    foreach (var t in SplitTags(add))
                        if (!tags.Any(x => x.Equals(t, StringComparison.OrdinalIgnoreCase))) tags.Add(t);
                }
                if (remove is not null)
                {
                    var removeSet = new HashSet<string>(SplitTags(remove), StringComparer.OrdinalIgnoreCase);
                    tags = tags.Where(t => !removeSet.Contains(t)).ToList();
                }

                var meta = lib.SaveMetadata(rel, tags, current.Note, current.Rating, "cli");
                if (json) PrintJson(meta);
                else Console.WriteLine($"标签已更新：{(meta.Tags.Count == 0 ? "（无）" : string.Join(", ", meta.Tags))}");
                return 0;
            }
            case "note":
            {
                var rel = RequirePositional(reader, "note <路径> --set \"内容\"");
                var text = reader.TakeOption("--set") ?? throw new InvalidOperationException("请提供 --set \"内容\"");
                using var lib = AssetLibrary.Open(ResolveRoot());
                var current = lib.Store.GetMetadata(lib.ToRelativePath(lib.ToFullPath(rel)));
                var meta = lib.SaveMetadata(rel, current.Tags, text, current.Rating, "cli");
                if (json) PrintJson(meta);
                else Console.WriteLine("备注已保存");
                return 0;
            }
            case "rate":
            {
                if (reader.Positionals.Count < 2) throw new InvalidOperationException("用法：rate <路径> <0-5>");
                var rel = reader.Positionals[0];
                if (!int.TryParse(reader.Positionals[1], out var rating))
                    throw new InvalidOperationException("评分必须是 0-5 的整数");
                using var lib = AssetLibrary.Open(ResolveRoot());
                var current = lib.Store.GetMetadata(lib.ToRelativePath(lib.ToFullPath(rel)));
                var meta = lib.SaveMetadata(rel, current.Tags, current.Note, rating, "cli");
                if (json) PrintJson(meta);
                else Console.WriteLine($"评分已设置为：{meta.Rating}");
                return 0;
            }
            case "mkdir":
            {
                var rel = RequirePositional(reader, "mkdir <相对路径>");
                using var lib = AssetLibrary.Open(ResolveRoot());
                var result = lib.Files.CreateFolderPath(rel, "cli");
                return PrintOperation(result, json);
            }
            case "rename":
            {
                if (reader.Positionals.Count < 2) throw new InvalidOperationException("用法：rename <路径> <新名称>");
                using var lib = AssetLibrary.Open(ResolveRoot());
                var result = lib.Files.Rename(reader.Positionals[0], reader.Positionals[1], "cli");
                return PrintOperation(result, json);
            }
            case "move":
            {
                var confirmed = reader.HasFlag("--confirm");
                if (reader.Positionals.Count < 2) throw new InvalidOperationException("用法：move <目标文件夹> <路径...> [--confirm]");
                var dest = reader.Positionals[0];
                var sources = reader.Positionals.Skip(1).ToList();
                using var lib = AssetLibrary.Open(ResolveRoot());
                var result = lib.Files.Move(sources, dest, confirmed, "cli");
                return PrintOperation(result, json);
            }
            case "delete":
            {
                var confirmed = reader.HasFlag("--confirm");
                if (reader.Positionals.Count == 0) throw new InvalidOperationException("用法：delete <路径...> [--confirm]");
                using var lib = AssetLibrary.Open(ResolveRoot());
                var result = lib.Files.Delete(reader.Positionals.ToList(), confirmed, "cli");
                return PrintOperation(result, json);
            }
            case "thumb":
            {
                var rel = RequirePositional(reader, "thumb <路径> [--size 256]");
                var size = reader.TakeOption("--size") is { } s ? int.Parse(s, CultureInfo.InvariantCulture) : 256;
                using var lib = AssetLibrary.Open(ResolveRoot());
                var path = lib.Thumbnails.GetThumbnail(rel, size);
                if (path is null)
                {
                    Console.Error.WriteLine("错误：无法为该文件生成缩略图");
                    return 2;
                }
                if (json) PrintJson(new { thumbnailPath = path });
                else Console.WriteLine(path);
                return 0;
            }
            case "prompts":
            {
                var file = RequirePositional(reader, "prompts <输出文件.csv|json> [--all] [路径...]");
                var all = reader.HasFlag("--all");
                var paths = reader.Positionals.Skip(1).ToList();
                using var lib = AssetLibrary.Open(ResolveRoot());
                var result = lib.ExportPrompts(all || paths.Count == 0 ? null : paths, file);
                if (json) PrintJson(result);
                else Console.WriteLine(result.Message);
                return result.Success ? 0 : 1;
            }
            case "similar":
            {
                var rel = RequirePositional(reader, "similar <图片路径> [--distance 8] [--scope 文件夹] [--limit 120]");
                var distance = reader.TakeOption("--distance") is { } d ? int.Parse(d, CultureInfo.InvariantCulture) : 8;
                var scope = reader.TakeOption("--scope");
                var limitText = reader.TakeOption("--limit");
                var limit = limitText is null ? 120 : int.Parse(limitText, CultureInfo.InvariantCulture);
                using var lib = AssetLibrary.Open(ResolveRoot());
                var result = lib.Duplicates.FindSimilarTo(rel, distance, scope, limit);
                if (json)
                {
                    PrintJson(result);
                }
                else
                {
                    Console.WriteLine(result.Message);
                    foreach (var group in result.Groups)
                    {
                        foreach (var item in group.Items)
                            Console.WriteLine($"  {FormatSize(item.Size),10}  {item.RelativePath}");
                    }
                }
                return result.Groups.Count > 0 ? 0 : 2;
            }
            case "export-meta":
            {
                var file = RequirePositional(reader, "export-meta <备份文件路径>");
                using var lib = AssetLibrary.Open(ResolveRoot());
                var result = lib.ExportMetadata(file);
                if (json) PrintJson(result);
                else Console.WriteLine(result.Message);
                return result.Success ? 0 : 1;
            }
            case "import-meta":
            {
                var file = RequirePositional(reader, "import-meta <备份文件路径> [--merge]");
                var merge = reader.HasFlag("--merge");
                using var lib = AssetLibrary.Open(ResolveRoot());
                var result = lib.ImportMetadata(file, merge);
                if (json) PrintJson(result);
                else Console.WriteLine(result.Message);
                return result.Success ? 0 : 1;
            }
            case "stats":
            {
                using var lib = AssetLibrary.Open(ResolveRoot());
                var stats = lib.GetStats();
                if (json) PrintJson(stats);
                else
                {
                    Console.WriteLine($"库根目录：{stats.RootPath}");
                    Console.WriteLine($"文件：{stats.FileCount} 个，文件夹：{stats.DirectoryCount} 个");
                    Console.WriteLine($"总大小：{FormatSize(stats.TotalBytes)}");
                    Console.WriteLine($"已标注元数据：{stats.MetadataCount} 项");
                }
                return 0;
            }
            case "audit":
            {
                var limit = reader.TakeOption("--limit") is { } l ? int.Parse(l, CultureInfo.InvariantCulture) : 30;
                using var lib = AssetLibrary.Open(ResolveRoot());
                var entries = lib.GetAudit(limit);
                if (json) PrintJson(entries);
                else
                {
                    foreach (var e in entries)
                    {
                        var detail = e.Detail is null ? "" : "  " + e.Detail;
                        Console.WriteLine($"{e.TimestampUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss}  [{e.Actor}] {e.Action}  {e.RelativePath}{detail}");
                    }
                }
                return 0;
            }
            default:
                Console.Error.WriteLine($"未知命令：{command}");
                PrintHelp();
                return 1;
        }
    }

    private static string RequirePositional(ArgReader reader, string usage)
    {
        if (reader.Positionals.Count == 0) throw new InvalidOperationException("用法：" + usage);
        return reader.Positionals[0];
    }

    private static IEnumerable<string> SplitTags(string text) =>
        text.Split(new[] { ',', '，' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(t => t.Trim())
            .Where(t => t.Length > 0);

    private static int PrintOperation(OperationResult result, bool json)
    {
        if (json)
        {
            PrintJson(result);
        }
        else
        {
            var prefix = result.DryRun ? "[预演] " : "";
            Console.WriteLine(prefix + result.Message);
            foreach (var step in result.Steps)
            {
                var from = step.Source is null ? "" : step.Source;
                var to = step.Destination is null ? "" : " -> " + step.Destination;
                Console.WriteLine($"  {step.Action}: {from}{to}");
            }
            foreach (var error in result.Errors) Console.Error.WriteLine("  " + error);
        }
        return result.Success ? 0 : 1;
    }

    private static void PrintJson(object value) => Console.WriteLine(JsonSerializer.Serialize(value, JsonOptions));

    private static long ParseSize(string text)
    {
        var s = text.Trim().ToLowerInvariant().Replace(" ", "");
        long multiplier = 1;
        if (s.EndsWith("gb") || s.EndsWith("g")) { multiplier = 1024L * 1024 * 1024; s = s.TrimEnd('b').TrimEnd('g'); }
        else if (s.EndsWith("mb") || s.EndsWith("m")) { multiplier = 1024L * 1024; s = s.TrimEnd('b').TrimEnd('m'); }
        else if (s.EndsWith("kb") || s.EndsWith("k")) { multiplier = 1024L; s = s.TrimEnd('b').TrimEnd('k'); }
        else if (s.EndsWith("b")) { s = s.TrimEnd('b'); }
        if (!long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number))
            throw new InvalidOperationException($"无法识别大小：{text}（示例：500kb、10mb、1gb）");
        return number * multiplier;
    }

    private static DateTime ParseDate(string text)
    {
        if (!DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var dt))
            throw new InvalidOperationException($"无法识别日期：{text}（示例：2026-01-01）");
        return dt.ToUniversalTime();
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

    private static void PrintHelp()
    {
        Console.WriteLine("""
            amcli - 资产管理器命令行（与桌面端、MCP 共用同一内核）

            用法：
              amcli [--root <库根目录>] [--json] <命令> [参数]

            命令：
              root [路径]                    查看或设置当前库根目录
              scan                           重新扫描库并刷新索引
              list [相对路径]                列出文件夹内容（直接读取磁盘）
              search [关键词] [--ext jpg,png] [--tag 标签] [--tags a,b]
                     [--min-rating 3] [--min-size 1mb] [--max-size 10mb]
                     [--after 2026-01-01] [--before 2026-12-31]
                     [--ai-only | --no-ai] [--model 模型] [--provider 工具]
                     [--prompt 提示词关键词] [--color red|blue|...|dark|light]
                     [--orientation landscape|portrait|square]
                     [--min-width 1024] [--max-width 4096]
                     [--min-height 1024] [--max-height 4096] [--min-duration 5]
                     [--type files|folders|all] [--limit 200]
              prompts <输出文件.csv|json> [--all] [路径...]
                                             导出 AI 提示词清单（--all 或无路径时导出全库）
              similar <图片路径> [--distance 8] [--scope 文件夹] [--limit 120]
                                             查找相似图片（基于 dHash 感知哈希）
              info <路径>                    查看条目详情、标签/评分与技术信息（EXIF/时长/字体等）
              tag <路径> --set a,b | --add x | --remove y
              note <路径> --set "内容"
              rate <路径> <0-5>
              mkdir <相对路径>               新建文件夹（可多级）
              rename <路径> <新名称>
              move <目标文件夹> <路径...> [--confirm]
              delete <路径...> [--confirm]   移入回收站；不带 --confirm 只预演
              thumb <路径> [--size 256]      生成/取回缩略图缓存路径
              stats                          库统计
              export-meta <文件>             导出标签/备注/评分 JSON 备份
              import-meta <文件> [--merge]   从备份恢复元数据（--merge 合并标签）
              audit [--limit 30]             最近操作记录

            说明：
              --root 指定库根目录；不指定时依次使用环境变量 ASSET_MANAGER_ROOT、桌面端当前打开的库。
              路径默认使用相对库根目录的路径，例如 "素材/2026/海报.png"。
            """);
    }

    private sealed class ArgReader
    {
        private readonly List<string> _args;

        public ArgReader(IEnumerable<string> args)
        {
            _args = args.ToList();
        }

        public List<string> Positionals => _args;

        public bool HasFlag(string name)
        {
            var index = _args.IndexOf(name);
            if (index < 0) return false;
            _args.RemoveAt(index);
            return true;
        }

        public string? TakeOption(string name)
        {
            var index = _args.IndexOf(name);
            if (index < 0) return null;
            if (index + 1 >= _args.Count)
                throw new InvalidOperationException($"选项 {name} 缺少参数值");
            var value = _args[index + 1];
            _args.RemoveAt(index);
            _args.RemoveAt(index);
            return value;
        }
    }
}
