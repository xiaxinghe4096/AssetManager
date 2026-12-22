using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace AssetManager.Core;

/// <summary>大模型 API 设置：支持在线 OpenAI 兼容接口与本地模型（Ollama / LM Studio / vLLM 等）。</summary>
public sealed class LlmSettings
{
    /// <summary>off / online / local</summary>
    public string Mode { get; set; } = "off";
    public string OnlineBaseUrl { get; set; } = "https://api.openai.com/v1";
    public string OnlineApiKey { get; set; } = "";
    public string OnlineModel { get; set; } = "";
    public string LocalBaseUrl { get; set; } = "http://127.0.0.1:11434/v1";
    public string LocalApiKey { get; set; } = "";
    public string LocalModel { get; set; } = "";
    /// <summary>旧版全局图片理解开关，保留用于兼容旧配置。</summary>
    public bool SendImages { get; set; }

    /// <summary>在线模型是否启用图片识别（多模态）；为空时沿用旧版 SendImages。</summary>
    public bool? OnlineVision { get; set; }
    /// <summary>本地模型是否启用图片识别（多模态）；为空时沿用旧版 SendImages。</summary>
    public bool? LocalVision { get; set; }
    /// <summary>在线模型是否启用推理 / 深度思考。</summary>
    public bool? OnlineReasoning { get; set; }
    public bool? LocalReasoning { get; set; }
    /// <summary>模型上下文长度（tokens），0 或 null 表示使用模型默认。</summary>
    public int? OnlineContextTokens { get; set; }
    public int? LocalContextTokens { get; set; }
    /// <summary>思考强度：low / medium / high。</summary>
    public string? OnlineReasoningEffort { get; set; } = "medium";
    public string? LocalReasoningEffort { get; set; } = "medium";

    public LlmConnection? CreateConnection()
    {
        var mode = (Mode ?? "off").Trim().ToLowerInvariant();
        if (mode is "off" or "" or "none" or "disabled") return null;
        if (mode == "local")
        {
            var url = (LocalBaseUrl ?? "").Trim();
            var model = (LocalModel ?? "").Trim();
            if (url.Length == 0 || model.Length == 0) return null;
            return new LlmConnection
            {
                Mode = "local",
                BaseUrl = url,
                ApiKey = (LocalApiKey ?? "").Trim(),
                Model = model,
                SendImages = LocalVision ?? SendImages,
                EnableReasoning = LocalReasoning ?? false,
                ContextTokens = Math.Max(0, LocalContextTokens ?? 0),
                ReasoningEffort = NormalizeReasoningEffort(LocalReasoningEffort)
            };
        }

        var onlineUrl = (OnlineBaseUrl ?? "").Trim();
        var onlineModel = (OnlineModel ?? "").Trim();
        if (onlineUrl.Length == 0 || onlineModel.Length == 0) return null;
        return new LlmConnection
        {
            Mode = "online",
            BaseUrl = onlineUrl,
            ApiKey = (OnlineApiKey ?? "").Trim(),
            Model = onlineModel,
            SendImages = OnlineVision ?? SendImages,
            EnableReasoning = OnlineReasoning ?? false,
            ContextTokens = Math.Max(0, OnlineContextTokens ?? 0),
            ReasoningEffort = NormalizeReasoningEffort(OnlineReasoningEffort)
        };
    }

    public static string NormalizeReasoningEffort(string? effort)
    {
        var value = (effort ?? "").Trim().ToLowerInvariant();
        return value is "low" or "medium" or "high" ? value : "medium";
    }
}

public sealed class LlmConnection
{
    public string Mode { get; init; } = "online";
    public string BaseUrl { get; init; } = "";
    public string ApiKey { get; init; } = "";
    public string Model { get; init; } = "";
    public bool SendImages { get; init; }
    public bool EnableReasoning { get; init; }
    /// <summary>上下文长度（tokens），0 表示不限制。</summary>
    public int ContextTokens { get; init; }
    /// <summary>思考强度：low / medium / high。</summary>
    public string ReasoningEffort { get; init; } = "medium";
}

public sealed record LlmModelsResponse
{
    public bool Success { get; init; }
    public IReadOnlyList<string> Models { get; init; } = Array.Empty<string>();
    public string Error { get; init; } = "";
}

public sealed record LlmResponse
{
    public bool Success { get; init; }
    public string Content { get; init; } = "";
    public string Error { get; init; } = "";
}

/// <summary>OpenAI 兼容 Chat Completions / Ollama 原生 /api/chat 客户端。</summary>
public static class LlmService
{
    private static readonly HttpClient Http = CreateHttpClient();

    private static HttpClient CreateHttpClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(120) };
        try { client.DefaultRequestHeaders.UserAgent.ParseAdd("AssetManager/1.0"); } catch { }
        return client;
    }

    private static (string Url, bool OllamaNative)[] BuildEndpoints(string baseUrl)
    {
        var url = (baseUrl ?? "").Trim();
        if (url.Length == 0) return Array.Empty<(string, bool)>();
        if (!url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
            !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            url = "http://" + url;
        }
        url = url.TrimEnd('/');

        if (url.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase))
            return new[] { (url, false) };
        if (url.EndsWith("/api/chat", StringComparison.OrdinalIgnoreCase))
            return new[] { (url, true) };
        if (url.EndsWith("/api", StringComparison.OrdinalIgnoreCase))
            return new[] { (url + "/chat", true) };

        var openAiUrl = url.EndsWith("/v1", StringComparison.OrdinalIgnoreCase)
            ? url + "/chat/completions"
            : url + "/v1/chat/completions";
        var list = new List<(string, bool)> { (openAiUrl, false) };
        if (IsLocalUrl(url))
            list.Add((url + "/api/chat", true));
        return list.ToArray();
    }

    private static bool IsLocalUrl(string url)
    {
        try
        {
            var uri = new Uri(url);
            var host = uri.Host;
            return host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
                   || host.Equals("127.0.0.1", StringComparison.OrdinalIgnoreCase)
                   || host.Equals("::1", StringComparison.OrdinalIgnoreCase)
                   || host.StartsWith("192.168.", StringComparison.OrdinalIgnoreCase)
                   || host.StartsWith("10.", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    public static async Task<LlmResponse> ChatAsync(LlmConnection connection, string systemPrompt, string userPrompt,
        string? imageDataUrl = null, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(connection.BaseUrl))
            return new LlmResponse { Error = "接口地址不能为空" };
        if (string.IsNullOrWhiteSpace(connection.Model))
            return new LlmResponse { Error = "模型名称不能为空" };

        var endpoints = BuildEndpoints(connection.BaseUrl);
        if (endpoints.Length == 0)
            return new LlmResponse { Error = "接口地址不合法" };

        LlmResponse? last = null;
        foreach (var (url, ollamaNative) in endpoints)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var result = await SendOnceAsync(url, ollamaNative, connection, systemPrompt, userPrompt, imageDataUrl,
                cancellationToken).ConfigureAwait(false);
            if (result.Success) return result;
            last = result;
            // 仅在接口路径不存在时尝试下一种协议（例如本地地址未带 /v1 时回退 Ollama 原生接口）
            if (!result.Error.StartsWith("HTTP 404", StringComparison.Ordinal) &&
                !result.Error.StartsWith("HTTP 405", StringComparison.Ordinal))
                break;
        }
        return last ?? new LlmResponse { Error = "请求失败" };
    }

    /// <summary>获取接口可用模型列表：兼容 OpenAI /v1/models、本地 Ollama /api/tags 等。</summary>
    public static async Task<LlmModelsResponse> FetchModelsAsync(LlmConnection connection,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(connection.BaseUrl))
            return new LlmModelsResponse { Error = "接口地址不能为空" };

        var urls = BuildModelsEndpoints(connection.BaseUrl);
        if (urls.Length == 0)
            return new LlmModelsResponse { Error = "接口地址不合法" };

        LlmModelsResponse? last = null;
        foreach (var url in urls)
        {
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                if (!string.IsNullOrWhiteSpace(connection.ApiKey))
                    request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", connection.ApiKey.Trim());
                using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                    .ConfigureAwait(false);
                var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                {
                    var detail = ExtractErrorMessage(text);
                    last = new LlmModelsResponse
                    {
                        Error = $"HTTP {(int)response.StatusCode} {response.ReasonPhrase}" +
                                (string.IsNullOrWhiteSpace(detail) ? "" : "：" + detail)
                    };
                    if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed)
                        continue;
                    break;
                }

                var models = ParseModelList(text);
                if (models.Count > 0)
                    return new LlmModelsResponse { Success = true, Models = models };
                last = new LlmModelsResponse { Error = "接口返回了空的模型列表" };
                continue;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return new LlmModelsResponse { Error = "已取消请求" };
            }
            catch (TaskCanceledException)
            {
                return new LlmModelsResponse { Error = "请求超时，请检查网络或模型服务是否响应过慢" };
            }
            catch (Exception ex)
            {
                last = new LlmModelsResponse { Error = "请求失败：" + ex.Message };
                break;
            }
        }
        return last ?? new LlmModelsResponse { Error = "获取模型列表失败" };
    }

    private static string[] BuildModelsEndpoints(string baseUrl)
    {
        var url = (baseUrl ?? "").Trim();
        if (url.Length == 0) return Array.Empty<string>();
        if (!url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
            !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            url = "http://" + url;
        }
        url = url.TrimEnd('/');
        var list = new List<string>();
        void Add(string candidate)
        {
            var cleaned = candidate.TrimEnd('/');
            if (cleaned.Length > 0 && !list.Any(x => x.Equals(cleaned, StringComparison.OrdinalIgnoreCase)))
                list.Add(cleaned);
        }

        var local = IsLocalUrl(url);
        var baseUrlWithoutChat = url;
        if (baseUrlWithoutChat.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase))
            baseUrlWithoutChat = baseUrlWithoutChat[..^"/chat/completions".Length];

        if (baseUrlWithoutChat.EndsWith("/api/chat", StringComparison.OrdinalIgnoreCase))
        {
            var apiBase = baseUrlWithoutChat[..^"/chat".Length];
            Add(apiBase + "/tags");
            if (apiBase.EndsWith("/api", StringComparison.OrdinalIgnoreCase))
                Add(apiBase[..^"/api".Length] + "/v1/models");
        }
        else if (baseUrlWithoutChat.EndsWith("/api", StringComparison.OrdinalIgnoreCase))
        {
            Add(baseUrlWithoutChat + "/tags");
            Add(baseUrlWithoutChat[..^"/api".Length] + "/v1/models");
        }
        else if (baseUrlWithoutChat.EndsWith("/v1", StringComparison.OrdinalIgnoreCase))
        {
            Add(baseUrlWithoutChat + "/models");
            if (local)
                Add(baseUrlWithoutChat[..^"/v1".Length] + "/api/tags");
        }
        else if (baseUrlWithoutChat.EndsWith("/models", StringComparison.OrdinalIgnoreCase))
        {
            Add(baseUrlWithoutChat);
        }
        else
        {
            Add(baseUrlWithoutChat + "/v1/models");
            Add(baseUrlWithoutChat + "/models");
            if (local) Add(baseUrlWithoutChat + "/api/tags");
        }
        return list.ToArray();
    }

    private static IReadOnlyList<string> ParseModelList(string responseText)
    {
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void AddModel(string? value)
        {
            var id = (value ?? "").Trim();
            if (id.Length == 0) return;
            if (seen.Add(id)) result.Add(id);
        }

        void ParseArray(JsonElement array)
        {
            if (array.ValueKind != JsonValueKind.Array) return;
            foreach (var item in array.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String)
                {
                    AddModel(item.GetString());
                    continue;
                }
                if (item.ValueKind != JsonValueKind.Object) continue;
                string? id = null;
                foreach (var key in new[] { "id", "name", "model", "model_name" })
                {
                    if (TryGetPropertyIgnoreCase(item, key, out var prop) && prop.ValueKind == JsonValueKind.String)
                    {
                        id = prop.GetString();
                        if (!string.IsNullOrWhiteSpace(id)) break;
                    }
                }
                AddModel(id);
            }
        }

        try
        {
            using var doc = JsonDocument.Parse(responseText);
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Array)
            {
                ParseArray(root);
            }
            else if (root.ValueKind == JsonValueKind.Object)
            {
                if (TryGetPropertyIgnoreCase(root, "data", out var data) && data.ValueKind == JsonValueKind.Array)
                    ParseArray(data);
                if (result.Count == 0 && TryGetPropertyIgnoreCase(root, "models", out var models) &&
                    models.ValueKind == JsonValueKind.Array)
                    ParseArray(models);
                if (result.Count == 0 && TryGetPropertyIgnoreCase(root, "id", out var singleId) &&
                    singleId.ValueKind == JsonValueKind.String)
                    AddModel(singleId.GetString());
            }
        }
        catch
        {
            return Array.Empty<string>();
        }

        result.Sort(StringComparer.OrdinalIgnoreCase);
        return result;
    }

    private static async Task<LlmResponse> SendOnceAsync(string url, bool ollamaNative, LlmConnection connection,
        string systemPrompt, string userPrompt, string? imageDataUrl, CancellationToken cancellationToken)
    {
        try
        {
            var body = BuildRequestBody(ollamaNative, connection, systemPrompt, userPrompt, imageDataUrl);
            using var request = new HttpRequestMessage(HttpMethod.Post, url);
            if (!string.IsNullOrWhiteSpace(connection.ApiKey))
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", connection.ApiKey.Trim());
            request.Content = new StringContent(body, Encoding.UTF8, "application/json");

            using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);
            var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                var detail = ExtractErrorMessage(text);
                return new LlmResponse
                {
                    Error = $"HTTP {(int)response.StatusCode} {response.ReasonPhrase}" +
                            (string.IsNullOrWhiteSpace(detail) ? "" : "：" + detail)
                };
            }

            var content = ExtractContent(text);
            if (string.IsNullOrWhiteSpace(content))
            {
                var detail = ExtractErrorMessage(text);
                return new LlmResponse { Error = "模型没有返回内容" + (string.IsNullOrWhiteSpace(detail) ? "" : "：" + detail) };
            }
            return new LlmResponse { Success = true, Content = content.Trim() };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new LlmResponse { Error = "已取消请求" };
        }
        catch (TaskCanceledException)
        {
            return new LlmResponse { Error = "请求超时，请检查网络或模型服务是否响应过慢" };
        }
        catch (Exception ex)
        {
            return new LlmResponse { Error = "请求失败：" + ex.Message };
        }
    }

    private static string BuildRequestBody(bool ollamaNative, LlmConnection connection, string systemPrompt,
        string userPrompt, string? imageDataUrl)
    {
        if (ollamaNative)
        {
            var userMessage = new JsonObject
            {
                ["role"] = "user",
                ["content"] = userPrompt
            };
            if (!string.IsNullOrWhiteSpace(imageDataUrl))
            {
                var base64 = StripDataUrl(imageDataUrl);
                if (base64.Length > 0)
                    userMessage["images"] = new JsonArray(base64);
            }
            var options = new JsonObject { ["temperature"] = 0.2 };
            if (connection.ContextTokens > 0)
                options["num_ctx"] = connection.ContextTokens;
            var root = new JsonObject
            {
                ["model"] = connection.Model,
                ["stream"] = false,
                ["messages"] = new JsonArray(
                    new JsonObject { ["role"] = "system", ["content"] = systemPrompt },
                    userMessage),
                ["options"] = options
            };
            if (connection.EnableReasoning)
                root["think"] = LlmSettings.NormalizeReasoningEffort(connection.ReasoningEffort);
            return root.ToJsonString();
        }

        JsonNode userContent;
        if (!string.IsNullOrWhiteSpace(imageDataUrl))
        {
            userContent = new JsonArray(
                new JsonObject { ["type"] = "text", ["text"] = userPrompt },
                new JsonObject
                {
                    ["type"] = "image_url",
                    ["image_url"] = new JsonObject { ["url"] = imageDataUrl }
                });
        }
        else
        {
            userContent = JsonValue.Create(userPrompt)!;
        }

        var payload = new JsonObject
        {
            ["model"] = connection.Model,
            ["stream"] = false,
            ["temperature"] = 0.2,
            ["messages"] = new JsonArray(
                new JsonObject { ["role"] = "system", ["content"] = systemPrompt },
                new JsonObject { ["role"] = "user", ["content"] = userContent })
        };
        if (connection.EnableReasoning)
            payload["reasoning_effort"] = LlmSettings.NormalizeReasoningEffort(connection.ReasoningEffort);
        return payload.ToJsonString();
    }

    private static string StripDataUrl(string dataUrl)
    {
        var text = (dataUrl ?? "").Trim();
        var comma = text.IndexOf(',');
        return comma >= 0 ? text[(comma + 1)..] : text;
    }

    private static string ExtractContent(string responseText)
    {
        try
        {
            using var doc = JsonDocument.Parse(responseText);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return "";

            if (root.TryGetProperty("choices", out var choices) && choices.ValueKind == JsonValueKind.Array &&
                choices.GetArrayLength() > 0)
            {
                var first = choices[0];
                if (TryGetPropertyIgnoreCase(first, "message", out var message) &&
                    TryGetPropertyIgnoreCase(message, "content", out var content))
                {
                    var text = ReadContentNode(content);
                    if (!string.IsNullOrWhiteSpace(text)) return text;
                }
                if (TryGetPropertyIgnoreCase(first, "text", out var legacyText) && legacyText.ValueKind == JsonValueKind.String)
                    return legacyText.GetString() ?? "";
            }

            if (TryGetPropertyIgnoreCase(root, "message", out var ollamaMessage) &&
                TryGetPropertyIgnoreCase(ollamaMessage, "content", out var ollamaContent))
            {
                var text = ReadContentNode(ollamaContent);
                if (!string.IsNullOrWhiteSpace(text)) return text;
            }

            if (TryGetPropertyIgnoreCase(root, "response", out var responseNode) && responseNode.ValueKind == JsonValueKind.String)
                return responseNode.GetString() ?? "";
        }
        catch
        {
            // 非 JSON 响应由调用方继续处理
        }
        return "";
    }

    private static string ReadContentNode(JsonElement content)
    {
        if (content.ValueKind == JsonValueKind.String) return content.GetString() ?? "";
        if (content.ValueKind != JsonValueKind.Array) return "";
        var sb = new StringBuilder();
        foreach (var item in content.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String)
            {
                sb.Append(item.GetString());
                continue;
            }
            if (item.ValueKind != JsonValueKind.Object) continue;
            if (TryGetPropertyIgnoreCase(item, "text", out var text) && text.ValueKind == JsonValueKind.String)
                sb.Append(text.GetString());
            else if (TryGetPropertyIgnoreCase(item, "content", out var nested) && nested.ValueKind == JsonValueKind.String)
                sb.Append(nested.GetString());
        }
        return sb.ToString();
    }

    private static string ExtractErrorMessage(string responseText)
    {
        if (string.IsNullOrWhiteSpace(responseText)) return "";
        try
        {
            using var doc = JsonDocument.Parse(responseText);
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Object)
            {
                if (TryGetPropertyIgnoreCase(root, "error", out var error))
                {
                    if (error.ValueKind == JsonValueKind.String) return error.GetString() ?? "";
                    if (error.ValueKind == JsonValueKind.Object &&
                        TryGetPropertyIgnoreCase(error, "message", out var msg) && msg.ValueKind == JsonValueKind.String)
                        return msg.GetString() ?? "";
                    return error.ToString();
                }
                if (TryGetPropertyIgnoreCase(root, "message", out var rootMsg) && rootMsg.ValueKind == JsonValueKind.String)
                    return rootMsg.GetString() ?? "";
                if (TryGetPropertyIgnoreCase(root, "detail", out var detail) && detail.ValueKind == JsonValueKind.String)
                    return detail.GetString() ?? "";
            }
        }
        catch
        {
            // 非 JSON 错误响应
        }
        var trimmed = responseText.Trim();
        return trimmed.Length > 300 ? trimmed[..300] + "…" : trimmed;
    }

    private static bool TryGetPropertyIgnoreCase(JsonElement obj, string name, out JsonElement value)
    {
        if (obj.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in obj.EnumerateObject())
            {
                if (string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase))
                {
                    value = prop.Value;
                    return true;
                }
            }
        }
        value = default;
        return false;
    }

    public static async Task<LlmResponse> TestConnectionAsync(LlmConnection connection, CancellationToken cancellationToken = default)
    {
        var response = await ChatAsync(connection, "你是连接测试助手。", "请只回复：OK", null, cancellationToken)
            .ConfigureAwait(false);
        if (!response.Success) return response;
        var text = response.Content.Trim();
        if (text.Length > 100) text = text[..100] + "…";
        return new LlmResponse { Success = true, Content = text };
    }
}

public sealed class LlmAnalysisResult
{
    public string Title { get; init; } = "";
    public string Description { get; init; } = "";
    public IReadOnlyList<string> Tags { get; init; } = Array.Empty<string>();
    public string Category { get; init; } = "";
}

public sealed record LlmAnalysisOutcome
{
    public bool Success { get; init; }
    public LlmAnalysisResult? Result { get; init; }
    public string Error { get; init; } = "";
}

public sealed class LlmReversePromptResult
{
    /// <summary>最终用于存储的中文提示词。</summary>
    public string Prompt { get; init; } = "";
    /// <summary>十个维度的中文反推结果。</summary>
    public IReadOnlyList<KeyValuePair<string, string>> Dimensions { get; init; } = Array.Empty<KeyValuePair<string, string>>();
}

public sealed record LlmReversePromptOutcome
{
    public bool Success { get; init; }
    public LlmReversePromptResult? Result { get; init; }
    public string Error { get; init; } = "";
}

/// <summary>结合文件名、AI 生成元数据、尺寸 / 主色调和可选图片，让大模型生成标题、描述、标签和分类。</summary>
public static class LlmSmartService
{
    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        "jpg", "jpeg", "jpe", "jfif", "png", "apng", "bmp", "gif", "webp", "tif", "tiff"
    };

    private static readonly HashSet<string> TextExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        "txt", "md", "markdown", "json", "csv", "tsv", "log", "xml", "yaml", "yml", "ini", "toml", "cs", "js", "ts", "py", "html", "css"
    };

    private const string SystemPrompt = """
        你是一个专业的数字资产管理助手。请根据提供的素材信息（文件名、AI 生成参数、尺寸、主色调、已有标签备注，以及可选的图片）进行分析，并且只返回一个 JSON 对象，不要输出解释文字或 Markdown 代码块。

        JSON 结构必须包含以下字段：
        {
          "title": "适合作为文件名的简短中文标题，8-24 个字符，概括画面主体或用途，不包含扩展名，不包含 \\ / : * ? \" < > | 等非法字符",
          "description": "60-160 字中文描述，客观说明画面主体、风格、氛围或用途，不要编造无法判断的细节",
          "tags": ["3 到 8 个简短中文标签，每个 2-8 字，优先复用已有标签"],
          "category": "一个简洁的分类名称，2-8 字，例如 人像、风景、插画、海报、界面、产品、建筑设计、文档、字体等"
        }

        要求：
        1. title 要简洁、有辨识度，不要包含原文件扩展名或路径。
        2. tags 使用常见、可复用的中文标签，避免重复或过于宽泛的标签。
        3. category 只给出一个分类，用于自动归档到子文件夹。
        4. 如果信息不足，请基于文件名、AI 提示词和已有信息做合理推断，不要拒绝回答。
        5. 所有字段必须输出，即使部分字段内容较少也要给出合理结果。
        """;

    public static async Task<LlmAnalysisOutcome> AnalyzeAssetAsync(AssetLibrary library, string relativePath,
        LlmConnection connection, CancellationToken cancellationToken = default)
    {
        AssetItem? item;
        try { item = library.GetItem(relativePath); }
        catch (Exception ex) { return new LlmAnalysisOutcome { Error = ex.Message }; }
        if (item is null)
            return new LlmAnalysisOutcome { Error = "文件或文件夹不存在：" + relativePath };
        if (item.IsDirectory)
            return new LlmAnalysisOutcome { Error = "AI 智能处理目前只支持文件，不支持直接处理文件夹" };

        var fullPath = library.ToFullPath(item.RelativePath);
        var context = new StringBuilder();
        context.AppendLine("素材信息：");
        context.AppendLine("文件名：" + item.Name);
        context.AppendLine("相对路径：" + item.RelativePath);
        context.AppendLine("扩展名：" + (item.Extension.Length == 0 ? "无" : item.Extension));
        context.AppendLine("大小：" + FormatSize(item.Size));
        if (item.Tags.Count > 0) context.AppendLine("已有标签：" + string.Join("、", item.Tags));
        if (!string.IsNullOrWhiteSpace(item.Note)) context.AppendLine("已有备注：" + Truncate(item.Note, 1000));

        AssetMediaRecord? media = null;
        try { media = library.Store.GetMedia(item.RelativePath); } catch { }
        if (media is not null)
        {
            if (media.Width > 0 && media.Height > 0)
                context.AppendLine($"尺寸：{media.Width} × {media.Height} px");
            if (!string.IsNullOrWhiteSpace(media.DominantColor))
                context.AppendLine($"主色调：{ColorName(media.ColorBucket)} {media.DominantColor}");
            if (media.DurationSeconds > 0)
                context.AppendLine($"时长：{media.DurationSeconds:0.#} 秒");
        }

        AiGenerationInfo? ai = null;
        try { ai = library.GetAiMetadata(item.RelativePath); } catch { }
        if (ai is not null && ai.HasAnyContent)
        {
            context.AppendLine("AI 生成信息：");
            if (!string.IsNullOrWhiteSpace(ai.Provider)) context.AppendLine("生成工具：" + ai.Provider);
            if (!string.IsNullOrWhiteSpace(ai.Model)) context.AppendLine("生成模型：" + ai.Model);
            if (!string.IsNullOrWhiteSpace(ai.PositivePrompt)) context.AppendLine("正面提示词：" + Truncate(ai.PositivePrompt, 2000));
            if (!string.IsNullOrWhiteSpace(ai.NegativePrompt)) context.AppendLine("负面提示词：" + Truncate(ai.NegativePrompt, 500));
            if (!string.IsNullOrWhiteSpace(ai.Sampler)) context.AppendLine("采样器：" + ai.Sampler);
            if (!string.IsNullOrWhiteSpace(ai.Steps)) context.AppendLine("采样步数：" + ai.Steps);
            if (!string.IsNullOrWhiteSpace(ai.Size)) context.AppendLine("生成尺寸：" + ai.Size);
            if (ai.Loras.Count > 0) context.AppendLine("LoRA：" + string.Join("、", ai.Loras));
        }

        if (TextExtensions.Contains(item.Extension))
        {
            var excerpt = TryReadTextExcerpt(fullPath);
            if (!string.IsNullOrWhiteSpace(excerpt))
            {
                context.AppendLine("文本内容摘录：");
                context.AppendLine(excerpt);
            }
        }

        string? imageDataUrl = null;
        if (connection.SendImages && ImageExtensions.Contains(item.Extension))
            imageDataUrl = TryCreateImageDataUrl(fullPath);
        if (connection.SendImages && imageDataUrl is null && ImageExtensions.Contains(item.Extension))
            context.AppendLine("（已启用图片理解，但该图片无法读取或格式不受支持，请改为仅根据以上信息分析。）");

        context.AppendLine();
        context.AppendLine("请输出 JSON：");
        var userPrompt = context.ToString();
        if (connection.ContextTokens > 0)
        {
            // 按设置的上下文长度粗略限制输入长度（约 1 token ≈ 1.5 个字符），避免超出模型上下文窗口
            var maxChars = Math.Max(1200, (int)(connection.ContextTokens * 1.5));
            if (userPrompt.Length > maxChars)
                userPrompt = userPrompt[..maxChars] + "\n…（上下文已按设置的上下文长度截断）";
        }
        var response = await LlmService.ChatAsync(connection, SystemPrompt, userPrompt, imageDataUrl, cancellationToken)
            .ConfigureAwait(false);
        if (!response.Success)
            return new LlmAnalysisOutcome { Error = response.Error };

        try
        {
            var parsed = ParseAnalysis(response.Content);
            if (parsed is null)
            {
                return new LlmAnalysisOutcome
                {
                    Error = "模型返回内容不是有效的 JSON：" + Truncate(response.Content, 200)
                };
            }
            return new LlmAnalysisOutcome { Success = true, Result = parsed };
        }
        catch (Exception ex)
        {
            return new LlmAnalysisOutcome { Error = "解析模型返回失败：" + ex.Message };
        }
    }

    private static LlmAnalysisResult? ParseAnalysis(string raw)
    {
        var text = (raw ?? "").Trim();
        if (text.Length == 0) return null;

        // 去掉推理模型可能输出的 <think>...</think> 思考段
        if (text.Contains("<think", StringComparison.OrdinalIgnoreCase))
            text = Regex.Replace(text, @"<think>[\s\S]*?</think>", "", RegexOptions.IgnoreCase).Trim();
        if (text.Length == 0) return null;

        // 去掉 Markdown 代码块围栏
        if (text.StartsWith("```", StringComparison.Ordinal))
        {
            var firstNewline = text.IndexOf('\n');
            if (firstNewline >= 0) text = text[(firstNewline + 1)..];
            if (text.TrimEnd().EndsWith("```", StringComparison.Ordinal))
                text = text.TrimEnd()[..^3];
            text = text.Trim();
        }

        var start = text.IndexOf('{');
        var end = text.LastIndexOf('}');
        if (start < 0 || end <= start) return null;
        var json = text[start..(end + 1)];

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object) return null;

        var title = SanitizeFileNameComponent(GetString(root, "title", "name", "title_name", "标题", "文件名"), 48);
        var description = NormalizeText(GetString(root, "description", "desc", "caption", "summary", "描述", "备注"), 500);
        var category = SanitizeFileNameComponent(GetString(root, "category", "classification", "class", "folder", "分类", "类别"), 20);
        var tags = NormalizeTags(GetTags(root));

        if (title.Length == 0 && description.Length == 0 && tags.Count == 0 && category.Length == 0)
            return null;

        return new LlmAnalysisResult
        {
            Title = title,
            Description = description,
            Tags = tags,
            Category = category
        };
    }

    private static string GetString(JsonElement root, params string[] names)
    {
        foreach (var prop in root.EnumerateObject())
        {
            if (!names.Any(n => n.Equals(prop.Name, StringComparison.OrdinalIgnoreCase))) continue;
            if (prop.Value.ValueKind == JsonValueKind.String) return prop.Value.GetString() ?? "";
            if (prop.Value.ValueKind == JsonValueKind.Number || prop.Value.ValueKind == JsonValueKind.True ||
                prop.Value.ValueKind == JsonValueKind.False)
                return prop.Value.GetRawText();
        }
        return "";
    }

    private static List<string> GetTags(JsonElement root)
    {
        var result = new List<string>();
        foreach (var prop in root.EnumerateObject())
        {
            if (!new[] { "tags", "tag", "keywords", "labels", "标签" }
                    .Any(n => n.Equals(prop.Name, StringComparison.OrdinalIgnoreCase)))
                continue;
            if (prop.Value.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in prop.Value.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String)
                    {
                        var s = item.GetString() ?? "";
                        if (s.Trim().Length > 0) result.Add(s);
                    }
                    else if (item.ValueKind == JsonValueKind.Object)
                    {
                        var s = GetString(item, "name", "tag", "value", "label");
                        if (s.Trim().Length > 0) result.Add(s);
                    }
                }
            }
            else if (prop.Value.ValueKind == JsonValueKind.String)
            {
                var s = prop.Value.GetString() ?? "";
                result.AddRange(s.Split(new[] { ',', '，', '、', ';', '；' }, StringSplitOptions.RemoveEmptyEntries));
            }
            if (result.Count > 0) break;
        }
        return result;
    }

    public static string SanitizeFileNameComponent(string? raw, int maxLength = 48)
    {
        var text = (raw ?? "").Trim().Trim('"', '\'', '`');
        if (text.Length == 0) return "";
        var invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(text.Length);
        foreach (var ch in text)
        {
            if (ch is '\r' or '\n' or '\t') { sb.Append(' '); continue; }
            if (char.IsControl(ch) || invalid.Contains(ch) || ch is '/' or '\\' or ':' or '*' or '?' or '"' or '<' or '>' or '|')
                sb.Append(' ');
            else
                sb.Append(ch);
        }
        var cleaned = System.Text.RegularExpressions.Regex.Replace(sb.ToString(), @"\s+", " ").Trim().Trim('.', ' ');
        if (cleaned is "." or "..") return "";
        if (cleaned.Length > maxLength) cleaned = cleaned[..maxLength].Trim().Trim('.', ' ');
        return cleaned;
    }

    private static string NormalizeText(string? raw, int maxLength)
    {
        var text = (raw ?? "").Replace("\r\n", "\n").Replace('\r', '\n').Trim();
        if (text.Length > maxLength) text = text[..maxLength].TrimEnd() + "…";
        return text;
    }

    private static IReadOnlyList<string> NormalizeTags(IEnumerable<string> raw)
    {
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var tag in raw)
        {
            var cleaned = (tag ?? "").Trim().TrimStart('#').Trim();
            if (cleaned.Length == 0) continue;
            cleaned = cleaned.Replace("\r", " ").Replace("\n", " ");
            if (cleaned.Length > 24) cleaned = cleaned[..24].Trim();
            if (cleaned.Length == 0) continue;
            if (seen.Add(cleaned)) result.Add(cleaned);
            if (result.Count >= 8) break;
        }
        return result;
    }

    private static string TryReadTextExcerpt(string fullPath)
    {
        try
        {
            var info = new FileInfo(fullPath);
            if (!info.Exists || info.Length > 128 * 1024) return "";
            var text = File.ReadAllText(fullPath);
            if (string.IsNullOrWhiteSpace(text)) return "";
            return Truncate(text.Trim(), 1500);
        }
        catch
        {
            return "";
        }
    }

    private static string? TryCreateImageDataUrl(string fullPath)
    {
        try
        {
            using var fs = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var image = Image.FromStream(fs, useEmbeddedColorManagement: false, validateImageData: false);
            if (image.Width <= 0 || image.Height <= 0) return null;

            const int maxSide = 768;
            var scale = Math.Min(1.0, maxSide / (double)Math.Max(image.Width, image.Height));
            var width = Math.Max(1, (int)Math.Round(image.Width * scale));
            var height = Math.Max(1, (int)Math.Round(image.Height * scale));

            using var bitmap = new Bitmap(width, height, PixelFormat.Format24bppRgb);
            using (var g = Graphics.FromImage(bitmap))
            {
                g.Clear(Color.White);
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.DrawImage(image, 0, 0, width, height);
            }

            using var ms = new MemoryStream();
            var encoder = ImageCodecInfo.GetImageEncoders().FirstOrDefault(c => c.FormatID == ImageFormat.Jpeg.Guid);
            if (encoder is not null)
            {
                using var parameters = new EncoderParameters(1);
                parameters.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, 78L);
                bitmap.Save(ms, encoder, parameters);
            }
            else
            {
                bitmap.Save(ms, ImageFormat.Jpeg);
            }
            if (ms.Length > 4 * 1024 * 1024) return null;
            return "data:image/jpeg;base64," + Convert.ToBase64String(ms.ToArray());
        }
        catch
        {
            return null;
        }
    }

    private const string ReversePromptSystemPrompt = """
        你是一位专业的 AI 绘画提示词反推专家。请从以下十个维度分析图片（结合可见图片与提供的素材信息），并输出中文提示词。不要输出英文长句，必要的风格 / 技术术语可以保留原文。

        十个反推维度：
        1. 主体与数量
        2. 姿势 / 动作 / 视线
        3. 外观 / 服装 / 材质与细节
        4. 道具与物件
        5. 构图 / 机位 / 景别 / 景深 / 空间层次
        6. 环境与背景
        7. 光线（方向、软硬、色温、阴影）
        8. 配色（主色、辅助色、对比与饱和度）
        9. 氛围与情绪
        10. 风格与媒介（摄影 / 插画 / 3D / 绘画风格、画质与质感）

        只返回一个 JSON 对象，不要输出解释文字或 Markdown 代码块：
        {
          "dimensions": {
            "主体与数量": "……",
            "姿势/动作/视线": "……",
            "外观/服装/材质与细节": "……",
            "道具与物件": "……",
            "构图/机位/景别/景深/空间层次": "……",
            "环境与背景": "……",
            "光线": "……",
            "配色": "……",
            "氛围与情绪": "……",
            "风格与媒介": "……"
          },
          "prompt": "把十个维度自然融合成一段流畅的中文提示词，约 100-220 字，适合直接用于中文生图或图生图。只描述画面中存在的内容，不要编造无法判断的人物身份、品牌、具体镜头参数或原模型；不要写负面词；主要内容必须使用中文。"
        }

        要求：
        1. 所有维度都尽量填写，信息不足时基于可见画面与已有信息合理描述，不要拒绝回答。
        2. 最终 prompt 必须自然连贯，不要写成字段清单，不要出现英文段落。
        3. 只写画面中存在的内容；看不清的细节不要臆测。
        """;

    /// <summary>图片提示词反推：按十个维度分析并生成中文提示词。</summary>
    public static async Task<LlmReversePromptOutcome> ReversePromptAsync(AssetLibrary library, string relativePath,
        LlmConnection connection, CancellationToken cancellationToken = default)
    {
        AssetItem? item;
        try { item = library.GetItem(relativePath); }
        catch (Exception ex) { return new LlmReversePromptOutcome { Error = ex.Message }; }
        if (item is null)
            return new LlmReversePromptOutcome { Error = "文件或文件夹不存在：" + relativePath };
        if (item.IsDirectory)
            return new LlmReversePromptOutcome { Error = "提示词反推只支持图片或文件，不支持文件夹" };

        var fullPath = library.ToFullPath(item.RelativePath);
        var context = new StringBuilder();
        context.AppendLine("素材信息：");
        context.AppendLine("文件名：" + item.Name);
        context.AppendLine("相对路径：" + item.RelativePath);
        context.AppendLine("扩展名：" + (item.Extension.Length == 0 ? "无" : item.Extension));
        if (item.Tags.Count > 0) context.AppendLine("已有标签：" + string.Join("、", item.Tags));
        if (!string.IsNullOrWhiteSpace(item.Note)) context.AppendLine("已有备注：" + Truncate(item.Note, 1000));

        AssetMediaRecord? media = null;
        try { media = library.Store.GetMedia(item.RelativePath); } catch { }
        if (media is not null)
        {
            if (media.Width > 0 && media.Height > 0)
                context.AppendLine($"尺寸：{media.Width} × {media.Height} px");
            if (!string.IsNullOrWhiteSpace(media.DominantColor))
                context.AppendLine($"主色调：{ColorName(media.ColorBucket)} {media.DominantColor}");
        }

        AiGenerationInfo? ai = null;
        try { ai = library.GetAiMetadata(item.RelativePath); } catch { }
        if (ai is not null && ai.HasAnyContent)
        {
            context.AppendLine("已有 AI 生成信息：");
            if (!string.IsNullOrWhiteSpace(ai.Model)) context.AppendLine("生成模型：" + ai.Model);
            if (!string.IsNullOrWhiteSpace(ai.PositivePrompt)) context.AppendLine("原始提示词：" + Truncate(ai.PositivePrompt, 2000));
            if (!string.IsNullOrWhiteSpace(ai.NegativePrompt)) context.AppendLine("原始负面提示词：" + Truncate(ai.NegativePrompt, 500));
            if (!string.IsNullOrWhiteSpace(ai.Size)) context.AppendLine("生成尺寸：" + ai.Size);
        }

        var isImage = ImageExtensions.Contains(item.Extension);
        string? imageDataUrl = null;
        if (connection.SendImages && isImage)
            imageDataUrl = TryCreateImageDataUrl(fullPath);
        if (connection.SendImages && isImage && imageDataUrl is null)
            context.AppendLine("（当前图片无法读取或格式不受支持，请根据以上文字信息尽量反推。）");
        if (!connection.SendImages)
            context.AppendLine("（当前未启用图片识别，请仅依据以上文字信息尽量推断画面，不要编造无法判断的细节。）");

        context.AppendLine();
        context.AppendLine("请按十个维度反推，并输出中文 JSON：");
        var userPrompt = context.ToString();
        if (connection.ContextTokens > 0)
        {
            var maxChars = Math.Max(1200, (int)(connection.ContextTokens * 1.5));
            if (userPrompt.Length > maxChars)
                userPrompt = userPrompt[..maxChars] + "\n…（上下文已按设置的上下文长度截断）";
        }

        var response = await LlmService.ChatAsync(connection, ReversePromptSystemPrompt, userPrompt, imageDataUrl, cancellationToken)
            .ConfigureAwait(false);
        if (!response.Success)
            return new LlmReversePromptOutcome { Error = response.Error };

        var parsed = ParseReversePrompt(response.Content);
        if (parsed is null)
            return new LlmReversePromptOutcome { Error = "模型返回内容无法解析为中文提示词：" + Truncate(response.Content, 200) };
        return new LlmReversePromptOutcome { Success = true, Result = parsed };
    }

    private static LlmReversePromptResult? ParseReversePrompt(string raw)
    {
        var text = CleanModelOutput(raw);
        if (text.Length == 0) return null;

        var start = text.IndexOf('{');
        var end = text.LastIndexOf('}');
        if (start >= 0 && end > start)
        {
            var json = text[start..(end + 1)];
            try
            {
                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;
                if (root.ValueKind == JsonValueKind.Object)
                {
                    var prompt = GetString(root, "prompt", "reverse_prompt", "positive_prompt", "中文提示词", "提示词", "反推提示词").Trim();
                    var dimensions = new List<KeyValuePair<string, string>>();

                    JsonElement dimsRoot = default;
                    var hasDims = false;
                    foreach (var prop in root.EnumerateObject())
                    {
                        if (!new[] { "dimensions", "dimension", "维度", "分析", "analysis", "breakdown" }
                                .Any(n => n.Equals(prop.Name, StringComparison.OrdinalIgnoreCase)))
                            continue;
                        if (prop.Value.ValueKind == JsonValueKind.Object)
                        {
                            dimsRoot = prop.Value;
                            hasDims = true;
                            break;
                        }
                    }
                    if (!hasDims)
                    {
                        // 有些模型把十个维度直接放在根对象上，兼容这种结构
                        dimsRoot = root;
                        hasDims = true;
                    }
                    if (hasDims)
                    {
                        foreach (var prop in dimsRoot.EnumerateObject())
                        {
                            if (new[] { "prompt", "reverse_prompt", "positive_prompt", "中文提示词", "提示词", "反推提示词" }
                                    .Any(n => n.Equals(prop.Name, StringComparison.OrdinalIgnoreCase)))
                                continue;
                            string value;
                            if (prop.Value.ValueKind == JsonValueKind.String)
                                value = prop.Value.GetString() ?? "";
                            else if (prop.Value.ValueKind == JsonValueKind.Array)
                                value = string.Join("，", prop.Value.EnumerateArray()
                                    .Where(x => x.ValueKind == JsonValueKind.String)
                                    .Select(x => x.GetString()));
                            else
                                continue;
                            value = value.Trim();
                            if (value.Length > 0)
                                dimensions.Add(new KeyValuePair<string, string>(prop.Name, value));
                        }
                    }

                    if (prompt.Length == 0 && dimensions.Count > 0)
                    {
                        prompt = string.Join("；", dimensions.Select(kv => $"{kv.Key}：{kv.Value}")) + "。";
                    }
                    if (prompt.Length > 0)
                    {
                        return new LlmReversePromptResult
                        {
                            Prompt = Truncate(prompt, 2000),
                            Dimensions = dimensions
                        };
                    }
                }
            }
            catch
            {
                // JSON 解析失败时，如果不是 JSON 开头则按普通文本处理
                if (text.StartsWith("{", StringComparison.Ordinal) || text.StartsWith("[", StringComparison.Ordinal))
                    return null;
            }
        }

        // 模型直接返回普通中文描述时也接受为提示词
        if (text.StartsWith("{", StringComparison.Ordinal) || text.StartsWith("[", StringComparison.Ordinal))
            return null;
        return new LlmReversePromptResult { Prompt = Truncate(text, 2000) };
    }

    private static string CleanModelOutput(string? raw)
    {
        var text = (raw ?? "").Trim();
        if (text.Length == 0) return "";
        if (text.Contains("<think", StringComparison.OrdinalIgnoreCase))
            text = Regex.Replace(text, @"<think>[\s\S]*?</think>", "", RegexOptions.IgnoreCase).Trim();
        if (text.StartsWith("```", StringComparison.Ordinal))
        {
            var firstNewline = text.IndexOf('\n');
            if (firstNewline >= 0) text = text[(firstNewline + 1)..];
            if (text.TrimEnd().EndsWith("```", StringComparison.Ordinal))
                text = text.TrimEnd()[..^3];
            text = text.Trim();
        }
        return text;
    }

    private static string ColorName(string bucket) => bucket switch
    {
        "red" => "红色",
        "orange" => "橙色",
        "yellow" => "黄色",
        "green" => "绿色",
        "cyan" => "青色",
        "blue" => "蓝色",
        "purple" => "紫色",
        "magenta" => "品红/粉色",
        "monochrome" => "黑白/灰",
        _ => bucket
    };

    private static string Truncate(string? text, int max) =>
        string.IsNullOrEmpty(text) || text.Length <= max ? text ?? "" : text[..max] + "…";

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
