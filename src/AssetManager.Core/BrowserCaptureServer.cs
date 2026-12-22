using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace AssetManager.Core;

public sealed record BrowserCaptureResult
{
    public required string RelativePath { get; init; }
    public required string Name { get; init; }
    public long Size { get; init; }
}

/// <summary>
/// 本地浏览器采集接收服务：仅监听 127.0.0.1，供浏览器扩展把网页图片保存到当前资产库。
/// 只接受来自浏览器扩展（chrome-extension:// / moz-extension://）的请求。
/// </summary>
public sealed class BrowserCaptureServer : IDisposable
{
    private const int MaxBodyBytes = 64 * 1024 * 1024;
    private const int MaxImageBytes = 48 * 1024 * 1024;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private readonly AssetLibrary _library;
    private readonly object _saveLock = new();
    private TcpListener? _listener;
    private CancellationTokenSource? _cts;
    private Task? _acceptTask;

    public int Port { get; private set; }
    public string DefaultFolder { get; private set; } = "浏览器采集";
    public bool IsRunning => _listener is not null;
    public string? LastError { get; private set; }

    /// <summary>成功采集一张图片后触发（可能在后台线程）。</summary>
    public event Action<BrowserCaptureResult>? ImageCaptured;

    public BrowserCaptureServer(AssetLibrary library)
    {
        _library = library;
    }

    public bool Start(int port, string? defaultFolder = null)
    {
        Stop();
        LastError = null;
        var folder = SanitizeFolder(defaultFolder);
        DefaultFolder = folder.Length > 0 ? folder : "浏览器采集";

        try
        {
            var listener = new TcpListener(IPAddress.Loopback, Math.Clamp(port, 0, 65535));
            listener.Start();
            _listener = listener;
            Port = ((IPEndPoint)listener.LocalEndpoint).Port;
            _cts = new CancellationTokenSource();
            _acceptTask = Task.Run(() => AcceptLoopAsync(listener, _cts.Token));
            return true;
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            _listener = null;
            return false;
        }
    }

    public void Stop()
    {
        try { _cts?.Cancel(); } catch { }
        try { _listener?.Stop(); } catch { }
        _listener = null;
        try { _cts?.Dispose(); } catch { }
        _cts = null;
        _acceptTask = null;
        Port = 0;
    }

    public void Dispose() => Stop();

    private async Task AcceptLoopAsync(TcpListener listener, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                var client = await listener.AcceptTcpClientAsync(token).ConfigureAwait(false);
                _ = Task.Run(() => HandleClientAsync(client), CancellationToken.None);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (SocketException)
            {
                if (token.IsCancellationRequested) break;
            }
            catch
            {
                // 单个监听异常不影响服务继续运行
            }
        }
    }

    private async Task HandleClientAsync(TcpClient client)
    {
        try
        {
            using (client)
            {
                client.ReceiveTimeout = 30000;
                client.SendTimeout = 30000;
                var stream = client.GetStream();

                var headerBytes = new List<byte>(1024);
                var one = new byte[1];
                while (true)
                {
                    var n = await stream.ReadAsync(one.AsMemory(0, 1)).ConfigureAwait(false);
                    if (n <= 0) return;
                    headerBytes.Add(one[0]);
                    var c = headerBytes.Count;
                    if (c > 64 * 1024)
                    {
                        await WriteJsonAsync(stream, 431, new { success = false, error = "请求头过大" }).ConfigureAwait(false);
                        return;
                    }
                    if (c >= 4 && headerBytes[c - 4] == 13 && headerBytes[c - 3] == 10 &&
                        headerBytes[c - 2] == 13 && headerBytes[c - 1] == 10)
                        break;
                }

                var headerText = Encoding.ASCII.GetString(headerBytes.ToArray());
                var lines = headerText.Split(new[] { "\r\n" }, StringSplitOptions.RemoveEmptyEntries);
                var firstLine = lines.FirstOrDefault() ?? "";
                var parts = firstLine.Split(' ');
                var method = parts.Length > 0 ? parts[0].ToUpperInvariant() : "GET";
                var rawTarget = parts.Length > 1 ? parts[1] : "/";
                var path = rawTarget.Split('?')[0];
                var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var line in lines.Skip(1))
                {
                    var idx = line.IndexOf(':');
                    if (idx <= 0) continue;
                    headers[line[..idx].Trim()] = line[(idx + 1)..].Trim();
                }

                headers.TryGetValue("Origin", out var origin);
                var originAllowed = IsAllowedOrigin(origin ?? "");

                if (method == "OPTIONS")
                {
                    if (!originAllowed)
                    {
                        await WriteJsonAsync(stream, 403, new { success = false, error = "仅允许浏览器扩展访问" }).ConfigureAwait(false);
                        return;
                    }
                    await WriteResponseAsync(stream, 204, "No Content", Array.Empty<byte>(), "application/json; charset=utf-8").ConfigureAwait(false);
                    return;
                }

                var contentLength = 0;
                if (headers.TryGetValue("Content-Length", out var cl) && int.TryParse(cl, out var parsed))
                    contentLength = Math.Max(0, parsed);
                if (contentLength > MaxBodyBytes)
                {
                    await WriteJsonAsync(stream, 413, new { success = false, error = "请求内容过大" }).ConfigureAwait(false);
                    return;
                }

                var bodyBytes = new byte[contentLength];
                var read = 0;
                while (read < contentLength)
                {
                    var n = await stream.ReadAsync(bodyBytes.AsMemory(read, contentLength - read)).ConfigureAwait(false);
                    if (n <= 0) break;
                    read += n;
                }

                // 读取完请求体后再拒绝外部网页来源，避免客户端发送大请求体时连接被重置
                if (!originAllowed)
                {
                    await WriteJsonAsync(stream, 403, new { success = false, error = "仅允许浏览器扩展访问" }).ConfigureAwait(false);
                    return;
                }

                if (method == "GET" && (path == "/ping" || path == "/api/ping" || path == "/"))
                {
                    await WriteJsonAsync(stream, 200, new
                    {
                        ok = true,
                        app = "AssetManager",
                        version = "1.0",
                        defaultFolder = DefaultFolder,
                        libraryName = Path.GetFileName(_library.RootPath),
                        port = Port
                    }).ConfigureAwait(false);
                    return;
                }

                if (method == "POST" && (path == "/capture" || path == "/api/capture"))
                {
                    await HandleCaptureAsync(stream, bodyBytes, read).ConfigureAwait(false);
                    return;
                }

                await WriteJsonAsync(stream, 404, new { success = false, error = "接口不存在：" + path }).ConfigureAwait(false);
            }
        }
        catch
        {
            // 连接异常时直接断开
        }
    }

    private async Task HandleCaptureAsync(NetworkStream stream, byte[] bodyBytes, int length)
    {
        try
        {
            var body = Encoding.UTF8.GetString(bodyBytes, 0, length);
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                await WriteJsonAsync(stream, 400, new { success = false, error = "请求格式不正确" }).ConfigureAwait(false);
                return;
            }

            var dataUrl = GetString(root, "dataUrl") ?? GetString(root, "dataURL");
            var base64 = GetString(root, "base64") ?? GetString(root, "data");
            var contentType = GetString(root, "contentType") ?? GetString(root, "mimeType") ?? "";
            var filename = GetString(root, "filename") ?? GetString(root, "alt") ?? "";
            var sourceUrl = GetString(root, "url") ?? "";
            var pageUrl = GetString(root, "pageUrl") ?? "";
            var pageTitle = GetString(root, "pageTitle") ?? "";
            var folderOverride = GetString(root, "folder");

            if (string.IsNullOrWhiteSpace(dataUrl) && string.IsNullOrWhiteSpace(base64))
            {
                await WriteJsonAsync(stream, 400, new { success = false, error = "缺少图片数据" }).ConfigureAwait(false);
                return;
            }

            string? mime = contentType;
            if (!string.IsNullOrWhiteSpace(dataUrl))
            {
                if (!dataUrl.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
                {
                    base64 = dataUrl;
                }
                else
                {
                    var comma = dataUrl.IndexOf(',');
                    if (comma < 0)
                    {
                        await WriteJsonAsync(stream, 400, new { success = false, error = "图片 dataUrl 格式不正确" }).ConfigureAwait(false);
                        return;
                    }
                    var header = dataUrl[5..comma];
                    var semi = header.IndexOf(';');
                    mime = string.IsNullOrWhiteSpace(mime) ? (semi >= 0 ? header[..semi] : header) : mime;
                    base64 = dataUrl[(comma + 1)..];
                }
            }

            if (string.IsNullOrWhiteSpace(base64))
            {
                await WriteJsonAsync(stream, 400, new { success = false, error = "图片数据为空" }).ConfigureAwait(false);
                return;
            }

            byte[] bytes;
            try
            {
                bytes = Convert.FromBase64String(base64);
            }
            catch
            {
                await WriteJsonAsync(stream, 400, new { success = false, error = "图片 base64 数据不正确" }).ConfigureAwait(false);
                return;
            }
            if (bytes.Length == 0)
            {
                await WriteJsonAsync(stream, 400, new { success = false, error = "图片数据为空" }).ConfigureAwait(false);
                return;
            }
            if (bytes.Length > MaxImageBytes)
            {
                await WriteJsonAsync(stream, 413, new { success = false, error = "单张图片超过 48MB 限制" }).ConfigureAwait(false);
                return;
            }

            var ext = ExtensionFromMime(mime) ?? ExtensionFromUrl(sourceUrl) ?? ExtensionFromName(filename);
            var mimeIsImage = !string.IsNullOrWhiteSpace(mime) &&
                              mime.Trim().StartsWith("image/", StringComparison.OrdinalIgnoreCase);
            if (ext is null && !mimeIsImage)
            {
                await WriteJsonAsync(stream, 400, new { success = false, error = "不是可识别的图片格式" }).ConfigureAwait(false);
                return;
            }
            ext ??= ".png";

            var folderRel = folderOverride is null
                ? DefaultFolder
                : (SanitizeFolder(folderOverride) is { Length: > 0 } f ? f : DefaultFolder);
            string folderFull;
            try { folderFull = _library.ToFullPath(folderRel); }
            catch
            {
                folderRel = DefaultFolder;
                folderFull = _library.ToFullPath(folderRel);
            }

            var baseName = BuildBaseName(filename, sourceUrl);
            BrowserCaptureResult saved;
            lock (_saveLock)
            {
                Directory.CreateDirectory(folderFull);
                var candidateName = baseName + ext;
                var index = 1;
                while (File.Exists(Path.Combine(folderFull, candidateName)))
                    candidateName = $"{baseName} ({index++}){ext}";
                var fullPath = Path.Combine(folderFull, candidateName);
                var tempPath = fullPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try
                {
                    File.WriteAllBytes(tempPath, bytes);
                    File.Move(tempPath, fullPath, overwrite: true);
                }
                catch
                {
                    try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
                    throw;
                }

                var relative = _library.ToRelativePath(fullPath);
                _library.Indexer.UpsertPathTree(fullPath);
                _library.InvalidateCaches();
                var detail = $"来源：{Truncate(sourceUrl, 300)}" +
                             (string.IsNullOrWhiteSpace(pageUrl) ? "" : $"；页面：{Truncate(pageUrl, 300)}") +
                             (string.IsNullOrWhiteSpace(pageTitle) ? "" : $"；标题：{Truncate(pageTitle, 150)}");
                try { _library.Store.AddAudit("browser-extension", "capture_browser_image", relative, detail); } catch { }
                saved = new BrowserCaptureResult
                {
                    RelativePath = relative,
                    Name = candidateName,
                    Size = bytes.Length
                };
            }

            try { ImageCaptured?.Invoke(saved); } catch { }
            await WriteJsonAsync(stream, 200, new
            {
                success = true,
                relativePath = saved.RelativePath,
                name = saved.Name,
                size = saved.Size,
                folder = folderRel
            }).ConfigureAwait(false);
        }
        catch (JsonException)
        {
            await WriteJsonAsync(stream, 400, new { success = false, error = "JSON 格式不正确" }).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            await WriteJsonAsync(stream, 500, new { success = false, error = "保存失败：" + ex.Message }).ConfigureAwait(false);
        }
    }

    private static bool IsAllowedOrigin(string origin)
    {
        var value = (origin ?? "").Trim();
        if (value.Length == 0) return true;
        return value.StartsWith("chrome-extension://", StringComparison.OrdinalIgnoreCase)
               || value.StartsWith("moz-extension://", StringComparison.OrdinalIgnoreCase)
               || value.StartsWith("safari-web-extension://", StringComparison.OrdinalIgnoreCase);
    }

    private static string? GetString(JsonElement root, string name)
    {
        foreach (var prop in root.EnumerateObject())
        {
            if (!prop.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) continue;
            if (prop.Value.ValueKind == JsonValueKind.String) return prop.Value.GetString() ?? "";
            if (prop.Value.ValueKind == JsonValueKind.Null) return "";
        }
        return null;
    }

    private string SanitizeFolder(string? raw)
    {
        try
        {
            var rel = LibraryPaths.NormalizeRelative(raw);
            if (rel.Length == 0) return "";
            if (rel.Equals(LibraryPaths.MetaDirName, StringComparison.OrdinalIgnoreCase) ||
                rel.StartsWith(LibraryPaths.MetaDirName + "/", StringComparison.OrdinalIgnoreCase))
                return "";
            _ = _library.Paths.ToFull(rel);
            return rel;
        }
        catch
        {
            return "";
        }
    }

    private static string BuildBaseName(string? filename, string? sourceUrl)
    {
        var raw = "";
        if (!string.IsNullOrWhiteSpace(filename))
        {
            var name = Path.GetFileName(filename.Trim());
            if (!string.IsNullOrWhiteSpace(name)) raw = name;
        }
        if (raw.Length == 0 && !string.IsNullOrWhiteSpace(sourceUrl))
        {
            try
            {
                var uri = new Uri(sourceUrl, UriKind.Absolute);
                var segment = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? "";
                raw = Uri.UnescapeDataString(segment);
            }
            catch
            {
                // URL 解析失败时使用默认名称
            }
        }
        if (raw.Length == 0) raw = "browser_image_" + DateTime.Now.ToString("yyyyMMdd_HHmmss_fff");

        var ext = Path.GetExtension(raw);
        if (ext.Length > 0 && ExtensionFromName(ext) is not null)
            raw = raw[..^ext.Length];

        var invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(raw.Length);
        foreach (var ch in raw)
        {
            if (char.IsControl(ch) || invalid.Contains(ch) || ch is '/' or '\\' or ':' or '*' or '?' or '"' or '<' or '>' or '|')
                sb.Append(' ');
            else
                sb.Append(ch);
        }
        var cleaned = System.Text.RegularExpressions.Regex.Replace(sb.ToString(), @"\s+", " ").Trim().Trim('.', ' ');
        if (cleaned.Length == 0) cleaned = "browser_image_" + DateTime.Now.ToString("yyyyMMdd_HHmmss_fff");
        if (cleaned.Length > 80) cleaned = cleaned[..80].Trim().Trim('.', ' ');
        if (cleaned.Length == 0) cleaned = "browser_image";
        return cleaned;
    }

    private static string? ExtensionFromMime(string? mime)
    {
        var value = (mime ?? "").Trim().ToLowerInvariant();
        var semi = value.IndexOf(';');
        if (semi >= 0) value = value[..semi].Trim();
        return value switch
        {
            "image/jpeg" or "image/jpg" or "image/pjpeg" => ".jpg",
            "image/png" => ".png",
            "image/webp" => ".webp",
            "image/gif" => ".gif",
            "image/bmp" or "image/x-ms-bmp" => ".bmp",
            "image/svg+xml" => ".svg",
            "image/tiff" => ".tif",
            "image/avif" => ".avif",
            "image/x-icon" or "image/vnd.microsoft.icon" => ".ico",
            "image/heic" or "image/heif" => ".heic",
            "image/jxl" => ".jxl",
            _ when value.StartsWith("image/", StringComparison.Ordinal) => ".png",
            _ => null
        };
    }

    private static string? ExtensionFromUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return null;
        try
        {
            var uri = new Uri(url, UriKind.Absolute);
            return ExtensionFromName(uri.AbsolutePath);
        }
        catch
        {
            return null;
        }
    }

    private static string? ExtensionFromName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        var ext = Path.GetExtension(name.Trim().TrimEnd('/')).ToLowerInvariant();
        return ext switch
        {
            ".jpg" or ".jpeg" or ".jpe" or ".jfif" => ".jpg",
            ".png" or ".apng" => ".png",
            ".webp" => ".webp",
            ".gif" => ".gif",
            ".bmp" or ".dib" => ".bmp",
            ".svg" => ".svg",
            ".tif" or ".tiff" => ".tif",
            ".avif" => ".avif",
            ".ico" => ".ico",
            ".heic" or ".heif" => ".heic",
            ".jxl" => ".jxl",
            _ => null
        };
    }

    private static string Truncate(string? text, int max) =>
        string.IsNullOrEmpty(text) || text.Length <= max ? text ?? "" : text[..max] + "…";

    private static async Task WriteJsonAsync(NetworkStream stream, int status, object payload)
    {
        var json = JsonSerializer.Serialize(payload, JsonOptions);
        var bytes = Encoding.UTF8.GetBytes(json);
        await WriteResponseAsync(stream, status, StatusText(status), bytes, "application/json; charset=utf-8").ConfigureAwait(false);
    }

    private static async Task WriteResponseAsync(NetworkStream stream, int status, string statusText, byte[] body, string contentType)
    {
        var header = new StringBuilder();
        header.Append("HTTP/1.1 ").Append(status).Append(' ').Append(statusText).Append("\r\n");
        header.Append("Content-Type: ").Append(contentType).Append("\r\n");
        header.Append("Content-Length: ").Append(body.Length).Append("\r\n");
        header.Append("Access-Control-Allow-Origin: *\r\n");
        header.Append("Access-Control-Allow-Methods: GET, POST, OPTIONS\r\n");
        header.Append("Access-Control-Allow-Headers: Content-Type\r\n");
        header.Append("Access-Control-Max-Age: 86400\r\n");
        header.Append("Cache-Control: no-store\r\n");
        header.Append("Connection: close\r\n\r\n");
        var headerBytes = Encoding.ASCII.GetBytes(header.ToString());
        await stream.WriteAsync(headerBytes).ConfigureAwait(false);
        if (body.Length > 0) await stream.WriteAsync(body).ConfigureAwait(false);
        await stream.FlushAsync().ConfigureAwait(false);
    }

    private static string StatusText(int status) => status switch
    {
        200 => "OK",
        204 => "No Content",
        400 => "Bad Request",
        403 => "Forbidden",
        404 => "Not Found",
        413 => "Payload Too Large",
        431 => "Request Header Fields Too Large",
        500 => "Internal Server Error",
        _ => "OK"
    };
}
