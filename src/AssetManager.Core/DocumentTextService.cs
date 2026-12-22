using System.IO.Compression;
using System.Text;
using System.Xml.Linq;

namespace AssetManager.Core;

/// <summary>内置文本 / 文档预览数据。</summary>
public sealed class DocumentTextPreview
{
    public List<string> Lines { get; init; } = new();
    public string FormatName { get; init; } = "";
    public string EncodingName { get; init; } = "";
    public bool IsTruncated { get; init; }
    public bool IsBinary { get; init; }
    public string Note { get; init; } = "";
    public bool Success { get; init; }
    public int TotalChars { get; init; }
}

/// <summary>
/// 为内置查看器提供高性能的文本 / 文档内容提取：
/// 文本 / 代码 / Markdown / JSON / CSV、RTF、docx / xlsx / pptx、odt / ods / odp 等。
/// 只做轻量解析，限制读取量与行数，避免大文件拖慢界面。
/// </summary>
public static class DocumentTextService
{
    public const int MaxBytes = 4 * 1024 * 1024;
    public const int MaxLines = 60000;
    public const int MaxLineLength = 2000;

    private static readonly HashSet<string> TextExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        "txt", "text", "md", "markdown", "log", "csv", "tsv", "json", "jsonc", "json5",
        "xml", "yaml", "yml", "toml", "ini", "cfg", "conf", "config", "env", "properties",
        "html", "htm", "xhtml", "css", "scss", "less", "sass",
        "js", "mjs", "cjs", "jsx", "ts", "tsx", "vue", "svelte",
        "py", "pyw", "java", "kt", "kts", "scala", "groovy", "gradle",
        "c", "h", "cc", "cpp", "cxx", "hpp", "hh", "cs", "vb", "fs",
        "go", "rs", "rb", "php", "swift", "dart", "lua", "r", "pl", "pm",
        "sh", "bash", "zsh", "fish", "bat", "cmd", "ps1", "psm1", "psd1",
        "sql", "graphql", "gql", "proto", "thrift", "dockerfile", "mod", "sum",
        "tex", "latex", "bib", "rst", "adoc", "org", "srt", "vtt", "ass", "ssa",
        "svg", "svgz", "gitignore", "gitattributes", "editorconfig", "license", "readme",
        "url", "desktop", "reg", "inf", "manifest", "plist", "strings", "po", "pot",
        "diff", "patch", "sln", "csproj", "vbproj", "fsproj", "props", "targets", "xaml"
    };

    private static readonly HashSet<string> XmlOfficeExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        "docx", "docm", "dotx", "dotm", "xlsx", "xlsm", "xltx", "xltm", "pptx", "pptm", "potx", "potm", "ppsx", "ppsm"
    };

    private static readonly HashSet<string> OpenDocumentExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        "odt", "ods", "odp", "odg"
    };

    public static bool IsTextExtension(string extension) => TextExtensions.Contains(extension);

    public static bool CanExtractDocument(string extension) =>
        XmlOfficeExtensions.Contains(extension) || OpenDocumentExtensions.Contains(extension) ||
        extension.Equals("rtf", StringComparison.OrdinalIgnoreCase) ||
        extension.Equals("epub", StringComparison.OrdinalIgnoreCase);

    public static string DescribeFormat(string extension)
    {
        var ext = extension.ToLowerInvariant();
        return ext switch
        {
            "md" or "markdown" => "Markdown 文档",
            "json" or "jsonc" or "json5" => "JSON 数据",
            "xml" or "xaml" or "csproj" or "props" or "targets" or "sln" => "XML 文档",
            "yaml" or "yml" => "YAML 文档",
            "toml" or "ini" or "cfg" or "conf" or "config" or "env" or "properties" => "配置文件",
            "csv" or "tsv" => "表格文本",
            "html" or "htm" or "xhtml" => "HTML 文档",
            "css" or "scss" or "less" or "sass" => "样式表",
            "js" or "mjs" or "cjs" or "jsx" or "ts" or "tsx" or "vue" or "svelte" => "前端源码",
            "py" or "pyw" => "Python 源码",
            "cs" or "vb" or "fs" => "C# / .NET 源码",
            "java" or "kt" or "kts" or "scala" or "groovy" => "JVM 源码",
            "c" or "h" or "cc" or "cpp" or "cxx" or "hpp" or "hh" => "C / C++ 源码",
            "go" => "Go 源码",
            "rs" => "Rust 源码",
            "rb" => "Ruby 源码",
            "php" => "PHP 源码",
            "sh" or "bash" or "zsh" or "fish" or "bat" or "cmd" or "ps1" or "psm1" => "脚本文件",
            "sql" => "SQL 脚本",
            "log" => "日志文件",
            "srt" or "vtt" or "ass" or "ssa" => "字幕文件",
            "svg" or "svgz" => "SVG 矢量图源码",
            "docx" or "docm" or "dotx" or "dotm" => "Word 文档",
            "xlsx" or "xlsm" or "xltx" or "xltm" => "Excel 工作簿",
            "pptx" or "pptm" or "potx" or "potm" or "ppsx" or "ppsm" => "PowerPoint 演示文稿",
            "odt" => "OpenDocument 文档",
            "ods" => "OpenDocument 表格",
            "odp" or "odg" => "OpenDocument 演示 / 绘图",
            "rtf" => "RTF 富文本",
            "epub" => "EPUB 电子书",
            _ => "文本文件"
        };
    }

    /// <summary>读取文本文件（自动识别 UTF-8 / UTF-16 / UTF-32 / GB18030 / Big5 等编码）。</summary>
    public static DocumentTextPreview ReadTextFile(string fullPath)
    {
        try
        {
            var info = new FileInfo(fullPath);
            var extension = info.Extension.TrimStart('.').ToLowerInvariant();
            var formatName = DescribeFormat(extension);
            using var fs = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var totalLength = fs.Length;
            var toRead = (int)Math.Min(totalLength, MaxBytes);
            var bytes = new byte[toRead];
            var read = 0;
            while (read < toRead)
            {
                var n = fs.Read(bytes, read, toRead - read);
                if (n <= 0) break;
                read += n;
            }
            if (read == 0)
                return new DocumentTextPreview { Success = true, FormatName = formatName, Lines = new List<string> { "（空文件）" }, Note = "空文件" };

            if (IsBinaryData(bytes, read))
            {
                return new DocumentTextPreview
                {
                    Success = false, IsBinary = true, FormatName = formatName,
                    Note = "文件内容包含二进制数据，无法作为文本预览"
                };
            }

            var text = DecodeText(bytes, read, out var encodingName);
            return BuildPreview(text, formatName, encodingName, totalLength > read, "");
        }
        catch (Exception ex)
        {
            return new DocumentTextPreview { Success = false, Note = "读取失败：" + ex.Message };
        }
    }

    /// <summary>尝试提取文档文本：Office OpenXML、OpenDocument、RTF、EPUB。</summary>
    public static DocumentTextPreview ExtractDocument(string fullPath)
    {
        try
        {
            var info = new FileInfo(fullPath);
            var ext = info.Extension.TrimStart('.').ToLowerInvariant();
            if (ext == "rtf") return ExtractRtf(fullPath);
            if (ext == "epub") return ExtractEpub(fullPath);
            if (XmlOfficeExtensions.Contains(ext)) return ExtractOpenXml(fullPath, ext);
            if (OpenDocumentExtensions.Contains(ext))
            {
                using var odZip = ZipFile.OpenRead(fullPath);
                return ExtractOpenDocument(odZip, ext);
            }
            return new DocumentTextPreview { Success = false, Note = "不支持的文档格式" };
        }
        catch (Exception ex)
        {
            return new DocumentTextPreview { Success = false, Note = "文档解析失败：" + ex.Message };
        }
    }

    // ---------- 编码检测 ----------

    private static bool IsBinaryData(byte[] bytes, int length)
    {
        if (length == 0) return false;
        // BOM 开头的 Unicode 文本
        if (length >= 2 && ((bytes[0] == 0xFF && bytes[1] == 0xFE) || (bytes[0] == 0xFE && bytes[1] == 0xFF)))
            return false;
        if (length >= 4 && bytes[0] == 0 && bytes[1] == 0 && bytes[2] == 0xFE && bytes[3] == 0xFF)
            return false;
        var sample = Math.Min(length, 8192);
        var zeros = 0;
        var control = 0;
        for (var i = 0; i < sample; i++)
        {
            var b = bytes[i];
            if (b == 0) zeros++;
            else if (b < 0x09 || (b > 0x0D && b < 0x20))
                control++;
        }
        if (zeros > sample * 0.05) return true;
        if (control > sample * 0.1) return true;
        return false;
    }

    private static string DecodeText(byte[] bytes, int length, out string encodingName)
    {
        try
        {
            if (length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            {
                encodingName = "UTF-8 (BOM)";
                return new UTF8Encoding(false).GetString(bytes, 3, length - 3);
            }
            if (length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
            {
                encodingName = "UTF-16 LE";
                return Encoding.Unicode.GetString(bytes, 2, length - 2);
            }
            if (length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
            {
                encodingName = "UTF-16 BE";
                return Encoding.BigEndianUnicode.GetString(bytes, 2, length - 2);
            }
            if (length >= 4 && bytes[0] == 0xFF && bytes[1] == 0xFE && bytes[2] == 0 && bytes[3] == 0)
            {
                encodingName = "UTF-32 LE";
                return Encoding.UTF32.GetString(bytes, 4, length - 4);
            }

            // 严格 UTF-8 校验
            try
            {
                var utf8 = new UTF8Encoding(false, true);
                var text = utf8.GetString(bytes, 0, length);
                encodingName = "UTF-8";
                return text;
            }
            catch
            {
                // 尝试中文 / 日文 / 韩文常见代码页
            }
            try
            {
                Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
                foreach (var name in new[] { "GB18030", "GBK", "Big5", "Shift_JIS", "EUC-KR" })
                {
                    try
                    {
                        var enc = Encoding.GetEncoding(name);
                        var text = enc.GetString(bytes, 0, length);
                        encodingName = name;
                        return text;
                    }
                    catch
                    {
                        // 当前平台不支持该代码页时继续尝试下一个
                    }
                }
            }
            catch
            {
                // 忽略代码页注册失败
            }
            encodingName = "Latin-1（编码未识别）";
            return Encoding.Latin1.GetString(bytes, 0, length);
        }
        catch
        {
            encodingName = "未知";
            return Encoding.UTF8.GetString(bytes, 0, length);
        }
    }

    private static DocumentTextPreview BuildPreview(string text, string formatName, string encodingName,
        bool truncated, string note = "", int totalChars = 0)
    {
        text = text.Replace("\r\n", "\n").Replace('\r', '\n');
        var rawLines = text.Split('\n');
        var rawLineCount = rawLines.Length;
        if (rawLineCount > 1 && rawLines[^1].Length == 0) rawLineCount--;
        var lines = new List<string>(Math.Min(rawLineCount, MaxLines));
        var lineTruncated = false;
        for (var i = 0; i < rawLineCount && lines.Count < MaxLines; i++)
        {
            var line = rawLines[i];
            if (line.Length > MaxLineLength)
            {
                line = line[..MaxLineLength] + " …";
                lineTruncated = true;
            }
            lines.Add(line);
        }
        var linesTruncated = rawLineCount > MaxLines;
        var notes = new List<string>();
        if (truncated) notes.Add("文件较大，仅显示前 4 MB");
        if (linesTruncated) notes.Add($"仅显示前 {MaxLines} 行");
        if (lineTruncated) notes.Add($"超长行截断至 {MaxLineLength} 字");
        if (note.Length > 0) notes.Add(note);
        return new DocumentTextPreview
        {
            Success = true,
            FormatName = formatName,
            EncodingName = encodingName,
            Lines = lines,
            IsTruncated = truncated || linesTruncated || lineTruncated,
            Note = string.Join(" · ", notes),
            TotalChars = totalChars > 0 ? totalChars : text.Length
        };
    }

    // ---------- Office OpenXML ----------

    private static DocumentTextPreview ExtractOpenXml(string fullPath, string ext)
    {
        using var zip = ZipFile.OpenRead(fullPath);
        if (ext is "docx" or "docm" or "dotx" or "dotm")
            return ExtractDocx(zip);
        if (ext is "xlsx" or "xlsm" or "xltx" or "xltm")
            return ExtractXlsx(zip);
        return ExtractPptx(zip);
    }

    private static DocumentTextPreview ExtractDocx(ZipArchive zip)
    {
        var entry = zip.GetEntry("word/document.xml");
        if (entry is null) return new DocumentTextPreview { Success = false, Note = "未找到 Word 正文内容" };
        using var stream = entry.Open();
        var doc = XDocument.Load(stream);
        XNamespace w = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
        var body = doc.Root?.Element(w + "body");
        var lines = new List<string>();
        var truncated = false;
        var totalChars = 0;

        void AddLine(string line)
        {
            if (lines.Count >= MaxLines) { truncated = true; return; }
            if (line.Length > MaxLineLength) { line = line[..MaxLineLength] + " …"; truncated = true; }
            totalChars += line.Length;
            lines.Add(line);
        }

        string ParagraphText(XElement p)
        {
            var sb = new StringBuilder();
            foreach (var node in p.Descendants())
            {
                if (node.Name == w + "t") sb.Append(node.Value);
                else if (node.Name == w + "tab") sb.Append('\t');
                else if (node.Name == w + "br" || node.Name == w + "cr") sb.Append('\n');
            }
            return sb.ToString();
        }

        void Walk(XElement element)
        {
            foreach (var child in element.Elements())
            {
                if (child.Name == w + "p")
                {
                    var text = ParagraphText(child);
                    foreach (var l in text.Split('\n'))
                        AddLine(l);
                }
                else if (child.Name == w + "tbl")
                {
                    foreach (var row in child.Elements(w + "tr"))
                    {
                        if (lines.Count >= MaxLines) return;
                        var cells = row.Elements(w + "tc")
                            .Select(tc => string.Join(" ", tc.Elements(w + "p").Select(ParagraphText).Where(t => t.Length > 0)))
                            .ToList();
                        AddLine(string.Join(" | ", cells));
                    }
                }
                else
                {
                    Walk(child);
                }
            }
        }

        if (body is not null) Walk(body);
        if (lines.Count == 0) AddLine("（文档没有可提取的文字内容）");
        return BuildExtracted(lines, "Word 文档", truncated, totalChars);
    }

    private static DocumentTextPreview ExtractPptx(ZipArchive zip)
    {
        var slides = zip.Entries
            .Where(e => e.FullName.StartsWith("ppt/slides/slide", StringComparison.OrdinalIgnoreCase) &&
                        e.FullName.EndsWith(".xml", StringComparison.OrdinalIgnoreCase))
            .OrderBy(e => ExtractTrailingNumber(e.FullName))
            .ToList();
        if (slides.Count == 0) return new DocumentTextPreview { Success = false, Note = "未找到幻灯片内容" };
        XNamespace a = "http://schemas.openxmlformats.org/drawingml/2006/main";
        var lines = new List<string>();
        var truncated = false;
        var totalChars = 0;
        var slideNo = 1;
        foreach (var entry in slides)
        {
            if (lines.Count >= MaxLines) { truncated = true; break; }
            if (lines.Count > 0) lines.Add("");
            lines.Add($"━━ 幻灯片 {slideNo} ━━");
            using var stream = entry.Open();
            try
            {
                var doc = XDocument.Load(stream);
                foreach (var p in doc.Descendants(a + "p"))
                {
                    if (lines.Count >= MaxLines) { truncated = true; break; }
                    var text = string.Concat(p.Descendants(a + "t").Select(t => t.Value)).Trim();
                    if (text.Length == 0) continue;
                    if (text.Length > MaxLineLength) { text = text[..MaxLineLength] + " …"; truncated = true; }
                    totalChars += text.Length;
                    lines.Add(text);
                }
            }
            catch
            {
                lines.Add("（本页解析失败）");
            }
            slideNo++;
        }
        if (lines.Count == 0) lines.Add("（演示文稿没有可提取的文字内容）");
        return BuildExtracted(lines, $"PowerPoint 演示文稿（{slides.Count} 页）", truncated, totalChars);
    }

    private static DocumentTextPreview ExtractXlsx(ZipArchive zip)
    {
        var shared = new List<string>();
        var sharedEntry = zip.GetEntry("xl/sharedStrings.xml");
        if (sharedEntry is not null)
        {
            using var ss = sharedEntry.Open();
            try
            {
                var sdoc = XDocument.Load(ss);
                foreach (var si in sdoc.Descendants().Where(e => e.Name.LocalName == "si"))
                {
                    shared.Add(string.Concat(si.Descendants().Where(e => e.Name.LocalName == "t").Select(e => e.Value)));
                }
            }
            catch
            {
                // 共享字符串解析失败时按空处理
            }
        }

        var sheets = zip.Entries
            .Where(e => e.FullName.StartsWith("xl/worksheets/sheet", StringComparison.OrdinalIgnoreCase) &&
                        e.FullName.EndsWith(".xml", StringComparison.OrdinalIgnoreCase))
            .OrderBy(e => ExtractTrailingNumber(e.FullName))
            .ToList();
        if (sheets.Count == 0) return new DocumentTextPreview { Success = false, Note = "未找到工作表内容" };

        var sheetNames = ParseSheetNames(zip);
        var lines = new List<string>();
        var truncated = false;
        var totalChars = 0;
        var sheetNo = 1;
        foreach (var entry in sheets)
        {
            if (lines.Count >= MaxLines) { truncated = true; break; }
            var sheetName = sheetNo - 1 < sheetNames.Count ? sheetNames[sheetNo - 1] : $"Sheet{sheetNo}";
            if (lines.Count > 0) lines.Add("");
            lines.Add($"━━ 工作表：{sheetName} ━━");
            using var stream = entry.Open();
            try
            {
                var doc = XDocument.Load(stream);
                var rowCount = 0;
                foreach (var row in doc.Descendants().Where(e => e.Name.LocalName == "row"))
                {
                    if (lines.Count >= MaxLines || rowCount >= 800) { truncated = true; break; }
                    rowCount++;
                    var cells = new SortedDictionary<int, string>();
                    var maxCol = 0;
                    foreach (var c in row.Elements().Where(e => e.Name.LocalName == "c"))
                    {
                        var cellRef = c.Attribute("r")?.Value ?? "";
                        var col = ColumnIndexFromRef(cellRef, maxCol + 1);
                        var type = c.Attribute("t")?.Value ?? "";
                        string value;
                        if (type == "s")
                        {
                            var v = c.Elements().FirstOrDefault(e => e.Name.LocalName == "v")?.Value ?? "";
                            value = int.TryParse(v, out var idx) && idx >= 0 && idx < shared.Count ? shared[idx] : v;
                        }
                        else if (type == "inlineStr" || type == "str")
                        {
                            value = c.Descendants().Where(e => e.Name.LocalName == "t").Aggregate("", (a, b) => a + b.Value);
                            if (value.Length == 0) value = c.Elements().FirstOrDefault(e => e.Name.LocalName == "v")?.Value ?? "";
                        }
                        else if (type == "b")
                        {
                            value = (c.Elements().FirstOrDefault(e => e.Name.LocalName == "v")?.Value ?? "0") == "1" ? "TRUE" : "FALSE";
                        }
                        else
                        {
                            value = c.Descendants().FirstOrDefault(e => e.Name.LocalName == "v")?.Value ?? "";
                        }
                        if (value.Length > 0) cells[col] = value.Replace("\r", " ").Replace("\n", " ");
                        if (col > maxCol) maxCol = col;
                    }
                    if (cells.Count == 0) continue;
                    var parts = new List<string>();
                    var last = -1;
                    foreach (var kv in cells)
                    {
                        while (++last < kv.Key && parts.Count < 80) parts.Add("");
                        if (parts.Count >= 80) break;
                        parts.Add(kv.Value);
                    }
                    var line = string.Join("\t", parts);
                    if (line.Length > MaxLineLength) { line = line[..MaxLineLength] + " …"; truncated = true; }
                    totalChars += line.Length;
                    lines.Add(line);
                }
            }
            catch
            {
                lines.Add("（本工作表解析失败）");
            }
            sheetNo++;
        }
        if (lines.Count == 0) lines.Add("（工作簿没有可提取的内容）");
        return BuildExtracted(lines, "Excel 工作簿", truncated, totalChars);
    }

    private static List<string> ParseSheetNames(ZipArchive zip)
    {
        var names = new List<string>();
        var entry = zip.GetEntry("xl/workbook.xml");
        if (entry is null) return names;
        try
        {
            using var s = entry.Open();
            var doc = XDocument.Load(s);
            foreach (var sheet in doc.Descendants().Where(e => e.Name.LocalName == "sheet"))
            {
                var name = sheet.Attribute("name")?.Value;
                if (!string.IsNullOrWhiteSpace(name)) names.Add(name!);
            }
        }
        catch
        {
            // 忽略
        }
        return names;
    }

    private static int ColumnIndexFromRef(string cellRef, int fallback)
    {
        var col = 0;
        var hasLetters = false;
        foreach (var ch in cellRef)
        {
            if (ch >= 'A' && ch <= 'Z') { col = col * 26 + (ch - 'A' + 1); hasLetters = true; }
            else if (ch >= 'a' && ch <= 'z') { col = col * 26 + (ch - 'a' + 1); hasLetters = true; }
            else break;
        }
        if (!hasLetters) return fallback;
        col = Math.Max(0, col - 1);
        return Math.Clamp(col, 0, 79);
    }

    private static int ExtractTrailingNumber(string path)
    {
        var name = Path.GetFileNameWithoutExtension(path);
        var digits = new string(name.Reverse().TakeWhile(char.IsDigit).Reverse().ToArray());
        return int.TryParse(digits, out var n) ? n : int.MaxValue;
    }

    // ---------- OpenDocument ----------

    private static DocumentTextPreview ExtractOpenDocument(ZipArchive zip, string ext)
    {
        var entry = zip.GetEntry("content.xml");
        if (entry is null) return new DocumentTextPreview { Success = false, Note = "未找到文档内容" };
        using var stream = entry.Open();
        var doc = XDocument.Load(stream);
        var lines = new List<string>();
        var truncated = false;
        var totalChars = 0;

        void AddLine(string line)
        {
            if (lines.Count >= MaxLines) { truncated = true; return; }
            if (line.Length > MaxLineLength) { line = line[..MaxLineLength] + " …"; truncated = true; }
            totalChars += line.Length;
            lines.Add(line);
        }

        string OdtInlineText(XElement element)
        {
            var sb = new StringBuilder();
            foreach (var node in element.DescendantNodes())
            {
                if (node is XText text) sb.Append(text.Value);
                else if (node is XElement child)
                {
                    var local = child.Name.LocalName;
                    if (local == "s")
                    {
                        var count = 1;
                        var attr = child.Attribute("c")?.Value;
                        if (int.TryParse(attr, out var c) && c > 0) count = Math.Min(c, 40);
                        sb.Append(' ', count);
                    }
                    else if (local == "tab") sb.Append('\t');
                    else if (local == "line-break") sb.Append('\n');
                }
            }
            return sb.ToString();
        }

        string CellText(XElement cell) =>
            string.Join(" ", cell.Descendants().Where(e => e.Name.LocalName == "p").Select(OdtInlineText));

        foreach (var el in doc.Descendants())
        {
            var name = el.Name.LocalName;
            if (name == "p" && el.Name.NamespaceName.Contains("text", StringComparison.OrdinalIgnoreCase))
            {
                if (el.Ancestors().Any(a => a.Name.LocalName == "table" &&
                                            a.Name.NamespaceName.Contains("table", StringComparison.OrdinalIgnoreCase)))
                    continue;
                foreach (var line in OdtInlineText(el).Split('\n'))
                {
                    var text = line.Trim();
                    if (text.Length > 0) AddLine(text);
                }
            }
            else if (name == "table" && (el.Name.NamespaceName.Contains("table", StringComparison.OrdinalIgnoreCase)))
            {
                foreach (var row in el.Descendants().Where(e => e.Name.LocalName == "table-row"))
                {
                    if (lines.Count >= MaxLines) break;
                    var cells = row.Descendants().Where(e => e.Name.LocalName == "table-cell")
                        .Select(CellText).ToList();
                    if (cells.Count > 0) AddLine(string.Join("\t", cells));
                }
            }
        }
        if (lines.Count == 0) lines.Add("（文档没有可提取的文字内容）");
        return BuildExtracted(lines, DescribeFormat(ext), truncated, totalChars);
    }

    // ---------- RTF ----------

    private static DocumentTextPreview ExtractRtf(string fullPath)
    {
        var bytes = File.ReadAllBytes(fullPath);
        var raw = Encoding.Latin1.GetString(bytes, 0, Math.Min(bytes.Length, MaxBytes));
        var sb = new StringBuilder();
        var stack = new Stack<bool>(); // true = skip group
        var skip = false;
        var totalChars = 0;
        var skipDestinations = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "fonttbl", "colortbl", "stylesheet", "info", "pict", "object", "header", "footer",
            "headerl", "headerr", "footerl", "footerr", "listtable", "listoverridetable",
            "revtbl", "rsidtbl", "generator", "xmlnstbl", "datastore", "themedata", "colorschememapping",
            "latentstyles", "panose", "fldinst", "fldpriv"
        };
        for (var i = 0; i < raw.Length; i++)
        {
            var c = raw[i];
            if (c == '{')
            {
                stack.Push(skip);
                // 检测 {\* 目标组
                var j = i + 1;
                while (j < raw.Length && raw[j] == ' ') j++;
                if (j < raw.Length && raw[j] == '\\' && j + 1 < raw.Length && raw[j + 1] == '*')
                    skip = true;
                continue;
            }
            if (c == '}')
            {
                skip = stack.Count > 0 && stack.Pop();
                continue;
            }
            if (c == '\\')
            {
                if (i + 1 >= raw.Length) break;
                var next = raw[++i];
                if (next == '\\' || next == '{' || next == '}')
                {
                    if (!skip) sb.Append(next);
                }
                else if (next == '\'')
                {
                    if (i + 2 < raw.Length && byte.TryParse(raw.AsSpan(i + 1, 2), System.Globalization.NumberStyles.HexNumber, null, out var b))
                    {
                        i += 2;
                        if (!skip) sb.Append((char)b);
                    }
                }
                else if (next == '~')
                {
                    if (!skip) sb.Append(' ');
                }
                else if (char.IsLetter(next))
                {
                    var start = i;
                    while (i + 1 < raw.Length && char.IsLetter(raw[i + 1])) i++;
                    var word = raw.Substring(start, i - start + 1);
                    var numStart = i + 1;
                    while (i + 1 < raw.Length && (char.IsDigit(raw[i + 1]) || raw[i + 1] == '-')) i++;
                    var numText = raw[numStart..(i + 1)];
                    if (i + 1 < raw.Length && raw[i + 1] == ' ') i++;
                    if (skipDestinations.Contains(word)) { skip = true; continue; }
                    if (word == "par" || word == "line") { if (!skip) sb.Append('\n'); }
                    else if (word == "tab") { if (!skip) sb.Append('\t'); }
                    else if (word == "u" && int.TryParse(numText, out var code))
                    {
                        if (!skip) sb.Append((char)(code < 0 ? code + 65536 : code));
                        if (i + 2 < raw.Length && raw[i + 1] == '?') i++; // skip fallback char
                    }
                }
                continue;
            }
            if (c == '\r' || c == '\n')
                continue;
            if (!skip) sb.Append(c);
        }
        var text = sb.ToString();
        var preview = BuildPreview(text, "RTF 富文本", "", false, "", totalChars);
        return preview;
    }

    // ---------- EPUB ----------

    private static DocumentTextPreview ExtractEpub(string fullPath)
    {
        using var zip = ZipFile.OpenRead(fullPath);
        var entries = zip.Entries
            .Where(e => e.FullName.EndsWith(".xhtml", StringComparison.OrdinalIgnoreCase) ||
                        e.FullName.EndsWith(".html", StringComparison.OrdinalIgnoreCase) ||
                        e.FullName.EndsWith(".htm", StringComparison.OrdinalIgnoreCase))
            .OrderBy(e => e.FullName, StringComparer.OrdinalIgnoreCase)
            .Take(60)
            .ToList();
        if (entries.Count == 0) return new DocumentTextPreview { Success = false, Note = "未找到电子书正文" };
        var lines = new List<string>();
        var truncated = false;
        var totalChars = 0;
        foreach (var entry in entries)
        {
            if (lines.Count >= MaxLines) { truncated = true; break; }
            using var stream = entry.Open();
            try
            {
                var doc = XDocument.Load(stream);
                foreach (var p in doc.Descendants().Where(e => e.Name.LocalName is "p" or "h1" or "h2" or "h3" or "li" or "div"))
                {
                    if (lines.Count >= MaxLines) { truncated = true; break; }
                    var text = p.Value.Trim();
                    if (text.Length == 0) continue;
                    if (text.Length > MaxLineLength) { text = text[..MaxLineLength] + " …"; truncated = true; }
                    totalChars += text.Length;
                    lines.Add(text);
                }
            }
            catch
            {
                // 跳过无法解析的章节
            }
        }
        if (lines.Count == 0) lines.Add("（电子书没有可提取的文字内容）");
        return BuildExtracted(lines, "EPUB 电子书", truncated, totalChars);
    }

    private static DocumentTextPreview BuildExtracted(List<string> lines, string formatName, bool truncated, int totalChars)
    {
        return new DocumentTextPreview
        {
            Success = true,
            FormatName = formatName,
            Lines = lines,
            IsTruncated = truncated,
            Note = truncated ? "内容较多，已截断显示" : "内置文档文本提取",
            TotalChars = totalChars
        };
    }
}
