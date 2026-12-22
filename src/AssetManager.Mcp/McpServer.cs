using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using AssetManager.Core;

namespace AssetManager.Mcp;

/// <summary>
/// 极简 MCP（Model Context Protocol）stdio 服务端：换行分隔的 JSON-RPC 2.0。
/// 工具与桌面端、CLI 共用同一个 AssetLibrary 内核。
/// </summary>
internal sealed class McpServer
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private static readonly JsonSerializerOptions WireJsonOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private readonly AssetLibrary _lib;

    public McpServer(AssetLibrary library)
    {
        _lib = library;
    }

    public string? Handle(string line)
    {
        JsonNode? parsed;
        try
        {
            parsed = JsonNode.Parse(line);
        }
        catch (JsonException)
        {
            return Error(null, -32700, "JSON 解析失败");
        }

        if (parsed is not JsonObject obj)
            return Error(null, -32600, "无效请求");

        var hasId = obj.TryGetPropertyValue("id", out var idNode);
        var id = idNode?.DeepClone();

        var method = obj["method"] is JsonValue mv && mv.TryGetValue<string>(out var m) ? m : null;
        if (method is null)
            return hasId ? Error(id, -32600, "缺少 method") : null;

        var parameters = obj["params"] as JsonObject;

        try
        {
            switch (method)
            {
                case "initialize":
                    return Success(id, BuildInitializeResult(parameters));
                case "notifications/initialized":
                case "notifications/cancelled":
                case "notifications/progress":
                case "notifications/roots/list_changed":
                    return null;
                case "ping":
                    return Success(id, new JsonObject());
                case "tools/list":
                    return Success(id, new JsonObject
                    {
                        ["tools"] = JsonNode.Parse(ToolsJson)
                    });
                case "tools/call":
                    return HandleToolCall(id, parameters);
                default:
                    return hasId ? Error(id, -32601, $"未知方法：{method}") : null;
            }
        }
        catch (Exception ex)
        {
            return hasId ? Error(id, -32603, ex.Message) : null;
        }
    }

    private static JsonObject BuildInitializeResult(JsonObject? parameters)
    {
        var protocolVersion = "2025-06-18";
        if (parameters?["protocolVersion"] is JsonValue pv && pv.TryGetValue<string>(out var requested)
            && !string.IsNullOrWhiteSpace(requested))
        {
            protocolVersion = requested;
        }

        return new JsonObject
        {
            ["protocolVersion"] = protocolVersion,
            ["capabilities"] = new JsonObject
            {
                ["tools"] = new JsonObject()
            },
            ["serverInfo"] = new JsonObject
            {
                ["name"] = "asset-manager",
                ["version"] = "0.1.0"
            },
            ["instructions"] = "本地文件夹资产管理器。目录结构直接镜像磁盘，所有路径均相对库根目录（例如 \"素材/2026/海报.png\"）。删除和批量移动默认只返回预演计划，需要 confirm=true 才会执行；删除会移入 Windows 回收站。"
        };
    }

    private string HandleToolCall(JsonNode? id, JsonObject? parameters)
    {
        if (parameters is null) return Success(id, ToolContent("缺少 params", isError: true));

        var name = parameters["name"] is JsonValue nv && nv.TryGetValue<string>(out var n) ? n : null;
        if (string.IsNullOrWhiteSpace(name))
            return Success(id, ToolContent("缺少工具名称", isError: true));

        var args = parameters["arguments"] as JsonObject ?? new JsonObject();
        try
        {
            var result = Dispatch(name, args);
            return Success(id, ToolContent(result?.ToJsonString(JsonOptions) ?? "null"));
        }
        catch (Exception ex)
        {
            return Success(id, ToolContent("错误：" + ex.Message, isError: true));
        }
    }

    private JsonNode? Dispatch(string name, JsonObject args) => name switch
    {
        "list_directory" => ListDirectory(args),
        "search_assets" => SearchAssets(args),
        "get_asset_info" => GetAssetInfo(args),
        "update_metadata" => UpdateMetadata(args),
        "create_folder" => CreateFolder(args),
        "rename_asset" => RenameAsset(args),
        "move_assets" => MoveAssets(args),
        "delete_assets" => DeleteAssets(args),
        "get_thumbnail" => GetThumbnail(args),
        "get_library_stats" => Serialize(_lib.GetStats()),
        "scan_library" => Serialize(_lib.SyncNow()),
        "list_recent_operations" => ListRecentOperations(args),
        _ => throw new InvalidOperationException($"未知工具：{name}")
    };

    // ---------- 工具实现 ----------

    private JsonNode ListDirectory(JsonObject args)
    {
        var rel = LibraryPaths.NormalizeRelative(GetString(args, "path"));
        var items = _lib.ListDirectory(rel);
        var payload = new
        {
            path = rel,
            count = items.Count,
            items = items.Select(i => ToAssetDto(i)).ToList()
        };
        return Serialize(payload)!;
    }

    private object ToAssetDto(AssetItem item) => new
    {
        relativePath = item.RelativePath,
        fullPath = _lib.ToFullPath(item.RelativePath),
        name = item.Name,
        extension = item.Extension,
        isDirectory = item.IsDirectory,
        size = item.Size,
        modifiedUtc = item.ModifiedUtc.ToString("O", CultureInfo.InvariantCulture),
        createdUtc = item.CreatedUtc.ToString("O", CultureInfo.InvariantCulture),
        tags = item.Tags,
        note = item.Note,
        rating = item.Rating
    };

    private JsonNode SearchAssets(JsonObject args)
    {
        if (!_lib.IsWatching) _lib.SyncNow();

        var type = GetString(args, "type")?.Trim().ToLowerInvariant();
        bool? directoriesOnly = type switch
        {
            null or "" or "all" => null,
            "files" or "file" => false,
            "folders" or "folder" or "dirs" or "directories" => true,
            _ => throw new InvalidOperationException("type 只能是 all、files 或 folders")
        };

        var query = new SearchQuery
        {
            Text = GetString(args, "query"),
            Tag = GetString(args, "tag"),
            Tags = GetStringList(args, "tags"),
            MinRating = GetLong(args, "min_rating") is { } mr ? (int)Math.Clamp(mr, 0, 5) : null,
            Extensions = GetStringList(args, "extensions"),
            DirectoriesOnly = directoriesOnly,
            MinSize = GetLong(args, "min_size"),
            MaxSize = GetLong(args, "max_size"),
            ModifiedAfterUtc = ParseDate(GetString(args, "modified_after")),
            ModifiedBeforeUtc = ParseDate(GetString(args, "modified_before")),
            AiOnly = GetBool(args, "ai_only"),
            AiModel = GetString(args, "ai_model"),
            AiProvider = GetString(args, "ai_provider"),
            PromptText = GetString(args, "prompt"),
            Orientation = GetString(args, "orientation"),
            Color = GetString(args, "color"),
            MinWidth = GetLong(args, "min_width") is { } minW ? (int)minW : null,
            MaxWidth = GetLong(args, "max_width") is { } maxW ? (int)maxW : null,
            MinHeight = GetLong(args, "min_height") is { } minH ? (int)minH : null,
            MaxHeight = GetLong(args, "max_height") is { } maxH ? (int)maxH : null,
            MinDuration = GetDouble(args, "min_duration"),
            MaxDuration = GetDouble(args, "max_duration"),
            Limit = (int)Math.Clamp(GetLong(args, "limit") ?? 100, 1, 1000)
        };

        var results = _lib.Search(query);
        var payload = new
        {
            count = results.Count,
            items = results.Select(i => ToAssetDto(i)).ToList()
        };
        return Serialize(payload)!;
    }

    private JsonNode GetAssetInfo(JsonObject args)
    {
        var rel = RequireString(args, "path");
        var item = _lib.GetItem(rel)
                   ?? throw new InvalidOperationException($"文件或文件夹不存在：{rel}");
        var meta = _lib.GetMetadata(item.RelativePath);
        var technical = item.IsDirectory
            ? new Dictionary<string, string>()
            : _lib.GetTechnicalInfo(item.RelativePath).ToDictionary(kv => kv.Key, kv => kv.Value);
        var payload = new
        {
            relativePath = item.RelativePath,
            fullPath = _lib.ToFullPath(item.RelativePath),
            name = item.Name,
            extension = item.Extension,
            isDirectory = item.IsDirectory,
            size = item.Size,
            modifiedUtc = item.ModifiedUtc.ToString("O", CultureInfo.InvariantCulture),
            createdUtc = item.CreatedUtc.ToString("O", CultureInfo.InvariantCulture),
            tags = item.Tags,
            note = item.Note,
            rating = item.Rating,
            metadataUpdatedUtc = meta.UpdatedUtc.ToString("O", CultureInfo.InvariantCulture),
            technical
        };
        return Serialize(payload)!;
    }

    private JsonNode UpdateMetadata(JsonObject args)
    {
        var path = RequireString(args, "path");

        IReadOnlyList<string>? tags = null;
        if (args.TryGetPropertyValue("tags", out var tagsNode))
        {
            if (tagsNode is JsonArray array)
            {
                tags = array
                    .Select(x => x is JsonValue v && v.TryGetValue<string>(out var s) ? s : "")
                    .Where(s => !string.IsNullOrWhiteSpace(s))
                    .ToList();
            }
            else if (tagsNode is JsonValue tv && tv.TryGetValue<string>(out var tagString))
            {
                tags = tagString.Split(new[] { ',', '，' }, StringSplitOptions.RemoveEmptyEntries)
                    .Select(s => s.Trim()).Where(s => s.Length > 0).ToList();
            }
            else if (tagsNode is null)
            {
                tags = Array.Empty<string>();
            }
        }

        string? note = null;
        if (args.TryGetPropertyValue("note", out var noteNode))
        {
            note = noteNode is JsonValue nv && nv.TryGetValue<string>(out var s) ? s : "";
        }

        int? rating = null;
        if (args.TryGetPropertyValue("rating", out var ratingNode) && ratingNode is not null)
        {
            var value = GetLong(args, "rating") ?? throw new InvalidOperationException("rating 必须是 0-5 的整数");
            if (value < 0 || value > 5) throw new InvalidOperationException("rating 必须在 0-5 之间");
            rating = (int)value;
        }

        var meta = _lib.UpdateMetadata(path, tags, note, rating, "mcp");
        return Serialize(meta)!;
    }

    private JsonNode CreateFolder(JsonObject args)
    {
        var path = RequireString(args, "path");
        var result = _lib.Files.CreateFolderPath(path, "mcp");
        if (!result.Success) throw new InvalidOperationException(result.Message);
        return Serialize(result)!;
    }

    private JsonNode RenameAsset(JsonObject args)
    {
        var path = RequireString(args, "path");
        var newName = RequireString(args, "new_name");
        var result = _lib.Files.Rename(path, newName, "mcp");
        if (!result.Success)
            throw new InvalidOperationException(result.Message + (result.Errors.Count > 0 ? "：" + string.Join("；", result.Errors) : ""));
        return Serialize(result)!;
    }

    private JsonNode MoveAssets(JsonObject args)
    {
        var paths = GetStringList(args, "paths")
                    ?? throw new InvalidOperationException("缺少参数 paths（相对路径数组）");
        if (paths.Count == 0) throw new InvalidOperationException("paths 不能为空");
        var destination = RequireString(args, "destination");
        var dryRun = GetBool(args, "dry_run") ?? false;
        var confirm = GetBool(args, "confirm") ?? false;

        var result = _lib.Files.Move(paths, destination, confirm, "mcp", dryRun);
        return Serialize(result)!;
    }

    private JsonNode DeleteAssets(JsonObject args)
    {
        var paths = GetStringList(args, "paths")
                    ?? throw new InvalidOperationException("缺少参数 paths（相对路径数组）");
        if (paths.Count == 0) throw new InvalidOperationException("paths 不能为空");
        var confirm = GetBool(args, "confirm") ?? false;
        var dryRun = GetBool(args, "dry_run") ?? false;

        var result = _lib.Files.Delete(paths, confirm, "mcp", dryRun);
        return Serialize(result)!;
    }

    private JsonNode GetThumbnail(JsonObject args)
    {
        var path = RequireString(args, "path");
        var size = (int)Math.Clamp(GetLong(args, "size") ?? 256, 32, 1024);
        var thumb = _lib.Thumbnails.GetThumbnail(path, size)
                    ?? throw new InvalidOperationException($"无法为该文件生成缩略图：{path}");
        return Serialize(new { thumbnailPath = thumb, size })!;
    }

    private JsonNode ListRecentOperations(JsonObject args)
    {
        var limit = (int)Math.Clamp(GetLong(args, "limit") ?? 30, 1, 500);
        return Serialize(_lib.GetAudit(limit))!;
    }

    // ---------- 参数与响应辅助 ----------

    private static JsonNode? Serialize(object value) => JsonSerializer.SerializeToNode(value, JsonOptions);

    private static string? GetString(JsonObject args, string name)
    {
        if (!args.TryGetPropertyValue(name, out var node) || node is null) return null;
        if (node is JsonValue value)
        {
            if (value.TryGetValue<string>(out var s)) return s;
            return value.ToJsonString();
        }
        throw new InvalidOperationException($"参数 {name} 应为字符串");
    }

    private static string RequireString(JsonObject args, string name)
    {
        var value = GetString(args, name);
        if (string.IsNullOrWhiteSpace(value))
            throw new InvalidOperationException($"缺少参数 {name}");
        return value;
    }

    private static long? GetLong(JsonObject args, string name)
    {
        if (!args.TryGetPropertyValue(name, out var node) || node is null) return null;
        if (node is JsonValue value)
        {
            if (value.TryGetValue<long>(out var l)) return l;
            if (value.TryGetValue<int>(out var i)) return i;
            if (value.TryGetValue<double>(out var d)) return (long)d;
            if (value.TryGetValue<string>(out var s) && long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
                return parsed;
        }
        throw new InvalidOperationException($"参数 {name} 应为整数");
    }

    private static double? GetDouble(JsonObject args, string name)
    {
        if (!args.TryGetPropertyValue(name, out var node) || node is null) return null;
        if (node is JsonValue value)
        {
            if (value.TryGetValue<double>(out var d)) return d;
            if (value.TryGetValue<long>(out var l)) return l;
            if (value.TryGetValue<int>(out var i)) return i;
            if (value.TryGetValue<string>(out var s) && double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed))
                return parsed;
        }
        throw new InvalidOperationException($"参数 {name} 应为数字");
    }

    private static bool? GetBool(JsonObject args, string name)
    {
        if (!args.TryGetPropertyValue(name, out var node) || node is null) return null;
        if (node is JsonValue value)
        {
            if (value.TryGetValue<bool>(out var b)) return b;
            if (value.TryGetValue<string>(out var s) && bool.TryParse(s, out var parsed)) return parsed;
        }
        throw new InvalidOperationException($"参数 {name} 应为布尔值");
    }

    private static List<string>? GetStringList(JsonObject args, string name)
    {
        if (!args.TryGetPropertyValue(name, out var node) || node is null) return null;
        if (node is JsonArray array)
        {
            var list = new List<string>();
            foreach (var item in array)
            {
                if (item is JsonValue v && v.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s))
                    list.Add(s);
            }
            return list;
        }
        if (node is JsonValue single && single.TryGetValue<string>(out var text))
        {
            return text.Split(new[] { ',', '，' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(s => s.Trim()).Where(s => s.Length > 0).ToList();
        }
        throw new InvalidOperationException($"参数 {name} 应为字符串数组");
    }

    private static DateTime? ParseDate(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        if (!DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var dt))
            throw new InvalidOperationException($"无法识别日期：{text}");
        return dt.ToUniversalTime();
    }

    private static JsonObject ToolContent(string text, bool isError = false)
    {
        return new JsonObject
        {
            ["content"] = new JsonArray
            {
                new JsonObject
                {
                    ["type"] = "text",
                    ["text"] = text
                }
            },
            ["isError"] = isError
        };
    }

    private static string Success(JsonNode? id, JsonNode result)
    {
        var response = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id,
            ["result"] = result
        };
        return response.ToJsonString(WireJsonOptions);
    }

    private static string Error(JsonNode? id, int code, string message)
    {
        var response = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id,
            ["error"] = new JsonObject
            {
                ["code"] = code,
                ["message"] = message
            }
        };
        return response.ToJsonString(WireJsonOptions);
    }

    private const string ToolsJson = """
        [
          {
            "name": "list_directory",
            "description": "直接读取磁盘上某个文件夹的内容（与本地文件夹结构一致）。path 为相对库根目录的路径，省略或空字符串表示根目录。",
            "inputSchema": {
              "type": "object",
              "properties": {
                "path": { "type": "string", "description": "相对库根的文件夹路径，例如 素材/2026；根目录用空字符串或省略" }
              }
            }
          },
          {
            "name": "search_assets",
            "description": "在库内按名称/路径/备注/标签/AI 提示词/模型关键词、标签、最低评分、扩展名、大小、修改时间、AI 生成状态、分辨率、方向、主色调、时长搜索文件与文件夹。",
            "inputSchema": {
              "type": "object",
              "properties": {
                "query": { "type": "string", "description": "关键词，匹配文件名、相对路径、备注、标签、AI 提示词、模型与生成工具" },
                "tag": { "type": "string", "description": "按单个标签过滤" },
                "tags": { "type": "array", "items": { "type": "string" }, "description": "多个标签全部匹配" },
                "min_rating": { "type": "integer", "minimum": 0, "maximum": 5, "description": "最低评分" },
                "extensions": { "type": "array", "items": { "type": "string" }, "description": "扩展名列表，例如 [\"jpg\", \"png\"]" },
                "type": { "type": "string", "enum": ["all", "files", "folders"], "description": "搜索范围，默认 all" },
                "min_size": { "type": "integer", "description": "最小字节数" },
                "max_size": { "type": "integer", "description": "最大字节数" },
                "modified_after": { "type": "string", "description": "修改时间下限，如 2026-01-01" },
                "modified_before": { "type": "string", "description": "修改时间上限，如 2026-12-31" },
                "ai_only": { "type": "boolean", "description": "true 仅 AI 生成图片，false 排除 AI 生成图片" },
                "ai_model": { "type": "string", "description": "AI 模型名称包含匹配，如 flux / sdxl" },
                "ai_provider": { "type": "string", "description": "AI 工具名称包含匹配，如 ComfyUI / Stable Diffusion WebUI" },
                "prompt": { "type": "string", "description": "匹配 AI 正面或负面提示词关键词" },
                "orientation": { "type": "string", "enum": ["landscape", "portrait", "square"], "description": "画面方向" },
                "color": { "type": "string", "description": "主色调分类：red/orange/yellow/green/cyan/blue/purple/magenta/monochrome/dark/light" },
                "min_width": { "type": "integer", "description": "最小像素宽度" },
                "max_width": { "type": "integer", "description": "最大像素宽度" },
                "min_height": { "type": "integer", "description": "最小像素高度" },
                "max_height": { "type": "integer", "description": "最大像素高度" },
                "min_duration": { "type": "number", "description": "视频/音频最短时长（秒）" },
                "max_duration": { "type": "number", "description": "视频/音频最长时长（秒）" },
                "limit": { "type": "integer", "description": "返回上限，默认 100，最大 1000" }
              }
            }
          },
          {
            "name": "get_asset_info",
            "description": "读取单个文件或文件夹的实时信息，包括标签、备注、评分、完整路径，以及 technical 技术信息（图片宽高/EXIF、视频时长/分辨率、文档页数/作者、字体家族/样式/字形数、音频时长/比特率等）。",
            "inputSchema": {
              "type": "object",
              "properties": { "path": { "type": "string", "description": "相对库根的路径" } },
              "required": ["path"]
            }
          },
          {
            "name": "update_metadata",
            "description": "更新资产的标签、备注或评分，只传需要修改的字段。tags 为字符串数组，传空数组清空标签。",
            "inputSchema": {
              "type": "object",
              "properties": {
                "path": { "type": "string" },
                "tags": { "type": "array", "items": { "type": "string" } },
                "note": { "type": "string" },
                "rating": { "type": "integer", "minimum": 0, "maximum": 5 }
              },
              "required": ["path"]
            }
          },
          {
            "name": "create_folder",
            "description": "在库内按相对路径新建文件夹，可自动创建多级目录。",
            "inputSchema": {
              "type": "object",
              "properties": { "path": { "type": "string", "description": "相对库根的文件夹路径，例如 素材/2026/海报" } },
              "required": ["path"]
            }
          },
          {
            "name": "rename_asset",
            "description": "重命名同一目录下的文件或文件夹，标签等元数据会跟随。",
            "inputSchema": {
              "type": "object",
              "properties": {
                "path": { "type": "string" },
                "new_name": { "type": "string" }
              },
              "required": ["path", "new_name"]
            }
          },
          {
            "name": "move_assets",
            "description": "把一个或多个文件/文件夹移动到库内目标文件夹。单个移动直接执行；批量移动默认只返回预演计划，需要 confirm=true 才执行；dry_run=true 强制只预演。",
            "inputSchema": {
              "type": "object",
              "properties": {
                "paths": { "type": "array", "items": { "type": "string" } },
                "destination": { "type": "string", "description": "目标文件夹的相对路径" },
                "dry_run": { "type": "boolean" },
                "confirm": { "type": "boolean" }
              },
              "required": ["paths", "destination"]
            }
          },
          {
            "name": "delete_assets",
            "description": "把一个或多个文件/文件夹移入 Windows 回收站（可恢复）。默认只返回预演计划，必须传 confirm=true 才会真正执行。",
            "inputSchema": {
              "type": "object",
              "properties": {
                "paths": { "type": "array", "items": { "type": "string" } },
                "confirm": { "type": "boolean" },
                "dry_run": { "type": "boolean" }
              },
              "required": ["paths"]
            }
          },
          {
            "name": "get_thumbnail",
            "description": "获取文件缩略图的缓存 PNG 路径；尚未缓存时会调用系统缩略图能力生成。",
            "inputSchema": {
              "type": "object",
              "properties": {
                "path": { "type": "string" },
                "size": { "type": "integer", "description": "32-1024，默认 256" }
              },
              "required": ["path"]
            }
          },
          {
            "name": "get_library_stats",
            "description": "查看当前库根目录、文件数、文件夹数、总大小和带元数据的条目数。",
            "inputSchema": { "type": "object", "properties": {} }
          },
          {
            "name": "scan_library",
            "description": "重新扫描整个库（真实文件夹）并刷新索引。",
            "inputSchema": { "type": "object", "properties": {} }
          },
          {
            "name": "list_recent_operations",
            "description": "查看最近通过桌面界面、CLI 或 Agent 执行过的写操作记录。",
            "inputSchema": {
              "type": "object",
              "properties": { "limit": { "type": "integer" } }
            }
          }
        ]
        """;
}
