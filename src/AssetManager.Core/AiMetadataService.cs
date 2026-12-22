using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace AssetManager.Core;

/// <summary>从图片元数据中识别出的 AI 生成信息（提示词、模型、采样参数等）。</summary>
public sealed class AiGenerationInfo
{
    public string Provider { get; init; } = "";
    public string PositivePrompt { get; init; } = "";
    public string NegativePrompt { get; init; } = "";
    public string Model { get; init; } = "";
    public string Sampler { get; init; } = "";
    public string Scheduler { get; init; } = "";
    public string Steps { get; init; } = "";
    public string CfgScale { get; init; } = "";
    public string Seed { get; init; } = "";
    public string Size { get; init; } = "";
    public string Denoise { get; init; } = "";
    public string ClipSkip { get; init; } = "";
    public IReadOnlyList<string> Loras { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> ExtraParameters { get; init; } = Array.Empty<string>();
    public string RawText { get; init; } = "";

    public bool HasAnyContent =>
        !string.IsNullOrWhiteSpace(Provider) || !string.IsNullOrWhiteSpace(PositivePrompt) ||
        !string.IsNullOrWhiteSpace(NegativePrompt) || !string.IsNullOrWhiteSpace(Model) ||
        !string.IsNullOrWhiteSpace(Sampler) || !string.IsNullOrWhiteSpace(Scheduler) ||
        !string.IsNullOrWhiteSpace(Steps) || !string.IsNullOrWhiteSpace(CfgScale) ||
        !string.IsNullOrWhiteSpace(Seed) || !string.IsNullOrWhiteSpace(Size) ||
        !string.IsNullOrWhiteSpace(Denoise) || !string.IsNullOrWhiteSpace(ClipSkip) ||
        !string.IsNullOrWhiteSpace(RawText) || Loras.Count > 0 || ExtraParameters.Count > 0;

    public bool HasPrompt => !string.IsNullOrWhiteSpace(PositivePrompt) || !string.IsNullOrWhiteSpace(NegativePrompt);

    /// <summary>用于“复制提示词”：优先复制正 / 负面提示词。</summary>
    public string BuildCopyText()
    {
        var sb = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(PositivePrompt)) sb.Append(PositivePrompt.Trim());
        if (!string.IsNullOrWhiteSpace(NegativePrompt))
        {
            if (sb.Length > 0) sb.Append("\n\n");
            sb.Append("负面提示词：\n").Append(NegativePrompt.Trim());
        }
        if (sb.Length == 0 && !string.IsNullOrWhiteSpace(RawText)) sb.Append(RawText.Trim());
        return sb.ToString();
    }

    public IReadOnlyList<KeyValuePair<string, string>> ToInfoPairs()
    {
        var pairs = new List<KeyValuePair<string, string>>();
        void Add(string key, string? value)
        {
            if (!string.IsNullOrWhiteSpace(value))
                pairs.Add(new KeyValuePair<string, string>(key, value!.Trim()));
        }

        Add("AI 生成工具", Provider);
        Add("正面提示词", PositivePrompt);
        Add("负面提示词", NegativePrompt);
        Add("生成模型", Model);
        Add("采样器", Sampler);
        Add("调度器", Scheduler);
        Add("采样步数", Steps);
        Add("CFG 系数", CfgScale);
        Add("随机种子", Seed);
        Add("生成尺寸", Size);
        Add("重绘幅度", Denoise);
        Add("Clip Skip", ClipSkip);
        if (Loras.Count > 0) Add("LoRA", string.Join("\n", Loras));
        if (ExtraParameters.Count > 0) Add("其他生成参数", string.Join("\n", ExtraParameters));
        if (string.IsNullOrWhiteSpace(PositivePrompt)) Add("生成参数原文", RawText);
        return pairs;
    }

    public string ToDisplayText() => string.Join("\n", ToInfoPairs().Select(kv => $"{kv.Key}：{kv.Value}"));
}

internal sealed class AiInfoBuilder
{
    public string Provider = "";
    public string PositivePrompt = "";
    public string NegativePrompt = "";
    public string Model = "";
    public string Sampler = "";
    public string Scheduler = "";
    public string Steps = "";
    public string CfgScale = "";
    public string Seed = "";
    public string Size = "";
    public string Denoise = "";
    public string ClipSkip = "";
    public string RawText = "";
    public List<string> Loras = new();
    public List<string> ExtraParameters = new();

    public bool HasPrompt => PositivePrompt.Length > 0 || NegativePrompt.Length > 0;

    public bool HasAny =>
        PositivePrompt.Length > 0 || NegativePrompt.Length > 0 || Model.Length > 0 ||
        Sampler.Length > 0 || Scheduler.Length > 0 || Steps.Length > 0 || CfgScale.Length > 0 ||
        Seed.Length > 0 || Size.Length > 0 || Denoise.Length > 0 || ClipSkip.Length > 0 ||
        RawText.Length > 0 || Loras.Count > 0 || ExtraParameters.Count > 0;

    public void SetIfEmpty(ref string field, string? value)
    {
        if (field.Length == 0 && !string.IsNullOrWhiteSpace(value)) field = value!.Trim();
    }

    public void AddExtra(string key, string? value)
    {
        if (string.IsNullOrWhiteSpace(key) || string.IsNullOrWhiteSpace(value)) return;
        var item = $"{key.Trim()}: {value!.Trim()}";
        if (!ExtraParameters.Contains(item)) ExtraParameters.Add(item);
    }

    public void AddLora(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return;
        var v = value.Trim();
        if (!Loras.Contains(v)) Loras.Add(v);
    }

    public void ExtractLorasFromPrompt()
    {
        if (string.IsNullOrWhiteSpace(PositivePrompt)) return;
        foreach (Match m in Regex.Matches(PositivePrompt, @"<(?:lora|lycoris):([^:>]+)(?::([^>]+))?>", RegexOptions.IgnoreCase))
        {
            var name = m.Groups[1].Value.Trim();
            var weight = m.Groups[2].Success ? m.Groups[2].Value.Trim() : "";
            if (name.Length == 0) continue;
            AddLora(string.IsNullOrEmpty(weight) ? name : $"{name} ({weight})");
        }
    }

    public AiGenerationInfo Build()
    {
        ExtractLorasFromPrompt();
        return new AiGenerationInfo
        {
            Provider = Provider.Trim(),
            PositivePrompt = PositivePrompt.Trim(),
            NegativePrompt = NegativePrompt.Trim(),
            Model = Model.Trim(),
            Sampler = Sampler.Trim(),
            Scheduler = Scheduler.Trim(),
            Steps = Steps.Trim(),
            CfgScale = CfgScale.Trim(),
            Seed = Seed.Trim(),
            Size = Size.Trim(),
            Denoise = Denoise.Trim(),
            ClipSkip = ClipSkip.Trim(),
            Loras = Loras.ToList(),
            ExtraParameters = ExtraParameters.ToList(),
            RawText = RawText.Trim()
        };
    }
}

/// <summary>
/// 读取 AI 绘图工具写入图片的生成元数据：ComfyUI、Stable Diffusion WebUI (A1111 / Forge / SD.Next)、
/// Fooocus、InvokeAI、NovelAI 等，支持 PNG tEXt / zTXt / iTXt、JPEG COM / EXIF / XMP、WebP EXIF / XMP。
/// </summary>
public static class AiMetadataService
{
    private sealed record CacheEntry(long Length, long Ticks, AiGenerationInfo? Info);

    private static readonly ConcurrentDictionary<string, CacheEntry> Cache = new(StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> AiFieldKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "AI 生成工具", "正面提示词", "负面提示词", "生成模型", "采样器", "调度器", "采样步数",
        "CFG 系数", "随机种子", "生成尺寸", "重绘幅度", "Clip Skip", "LoRA", "其他生成参数", "生成参数原文"
    };

    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        "jpg", "jpeg", "jpe", "jfif", "png", "apng", "webp", "tif", "tiff"
    };

    private static readonly string[] KnownAiSoftwareHints =
    {
        "comfyui", "automatic1111", "stable diffusion", "stable-diffusion", "sd webui", "sd-webui",
        "forge", "sd.next", "novelai", "fooocus", "invokeai", "draw things", "krita", "diffusion",
        "firefly", "leonardo", "flux", "midjourney", "dall-e", "dall·e", "openai", "imagen"
    };

    public static bool IsAiFieldKey(string key) =>
        key.StartsWith("AI ", StringComparison.OrdinalIgnoreCase) || AiFieldKeys.Contains(key);

    public static AiGenerationInfo? TryRead(string fullPath)
    {
        try
        {
            if (!File.Exists(fullPath)) return null;
            var extension = Path.GetExtension(fullPath).TrimStart('.').ToLowerInvariant();
            if (!ImageExtensions.Contains(extension)) return null;

            var info = new FileInfo(fullPath);
            if (Cache.TryGetValue(fullPath, out var entry) &&
                entry.Length == info.Length && entry.Ticks == info.LastWriteTimeUtc.Ticks)
                return entry.Info;

            Dictionary<string, string> metadata;
            try { metadata = ImageMetadataReader.Read(fullPath); }
            catch { metadata = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase); }

            var result = Analyze(metadata, extension);
            if (Cache.Count > 2000) Cache.Clear();
            Cache[fullPath] = new CacheEntry(info.Length, info.LastWriteTimeUtc.Ticks, result);
            return result;
        }
        catch
        {
            return null;
        }
    }

    // ================= 分析入口 =================

    private static AiGenerationInfo? Analyze(Dictionary<string, string> meta, string extension)
    {
        var xmpFields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (meta.TryGetValue("__xmp", out var xmp) && !string.IsNullOrWhiteSpace(xmp))
            xmpFields = ParseXmp(xmp);

        var software = FirstNonEmpty(meta, "Software", "XmpSoftware", "XmpCreatorTool", "CreatorTool")
                       ?? FirstNonEmpty(xmpFields, "CreatorTool", "software", "creator")
                       ?? "";

        // 1. ComfyUI：prompt / workflow JSON 直接在 PNG 文本块中
        var promptRaw = GetValue(meta, "prompt");
        if (!string.IsNullOrWhiteSpace(promptRaw) && promptRaw.TrimStart().StartsWith("{"))
        {
            var b = new AiInfoBuilder();
            if (TryParseJsonGeneration(promptRaw, b, allowComfy: true))
            {
                if (b.Provider.Length == 0) b.Provider = "ComfyUI";
                return Finalize(b);
            }
        }

        var workflowRaw = GetValue(meta, "workflow");
        if (!string.IsNullOrWhiteSpace(workflowRaw) && workflowRaw.TrimStart().StartsWith("{"))
        {
            var b = new AiInfoBuilder();
            if (TryParseComfyWorkflow(workflowRaw, b))
            {
                b.Provider = "ComfyUI";
                return Finalize(b);
            }
        }

        // 2. InvokeAI / OpenAI 等结构化 JSON 键
        foreach (var key in new[] { "invokeai_metadata", "sd-metadata", "generation_data", "openai" })
        {
            var raw = GetValue(meta, key);
            if (string.IsNullOrWhiteSpace(raw) || !raw.TrimStart().StartsWith("{")) continue;
            var b = new AiInfoBuilder();
            if (TryParseJsonGeneration(raw, b, allowComfy: true))
            {
                if (b.Provider.Length == 0) b.Provider = key.Equals("invokeai_metadata", StringComparison.OrdinalIgnoreCase)
                    ? "InvokeAI" : key.Equals("sd-metadata", StringComparison.OrdinalIgnoreCase) ? "InvokeAI" : "AI 生成参数";
                return Finalize(b);
            }
        }

        // 3. 已知软件专有字段
        var isNovelAi = software.Contains("NovelAI", StringComparison.OrdinalIgnoreCase) ||
                        (GetValue(meta, "Source")?.Contains("NovelAI", StringComparison.OrdinalIgnoreCase) ?? false);
        if (isNovelAi)
        {
            var b = new AiInfoBuilder { Provider = "NovelAI" };
            var desc = FirstNonEmpty(meta, "Description", "ImageDescription");
            b.PositivePrompt = desc ?? "";
            var comment = GetValue(meta, "Comment");
            if (!string.IsNullOrWhiteSpace(comment))
            {
                if (comment.TrimStart().StartsWith("{"))
                {
                    var cb = new AiInfoBuilder();
                    if (TryParseJsonGeneration(comment, cb, allowComfy: false))
                    {
                        if (cb.PositivePrompt.Length > 0 && b.PositivePrompt.Length == 0) b.PositivePrompt = cb.PositivePrompt;
                        if (cb.NegativePrompt.Length > 0) b.NegativePrompt = cb.NegativePrompt;
                        b.Steps = cb.Steps; b.CfgScale = cb.CfgScale; b.Seed = cb.Seed;
                        b.Sampler = cb.Sampler; b.Scheduler = cb.Scheduler; b.Size = cb.Size;
                        b.Model = cb.Model; b.Denoise = cb.Denoise; b.ClipSkip = cb.ClipSkip;
                        b.ExtraParameters.AddRange(cb.ExtraParameters);
                    }
                }
                else
                {
                    b.AddExtra("Comment", comment);
                }
            }
            if (b.HasPrompt || b.Steps.Length > 0 || b.Sampler.Length > 0)
                return Finalize(b);
        }

        // 4. parameters 字段（A1111 / Forge / SD.Next / Fooocus / 其它）
        var parameters = FirstNonEmpty(meta, "parameters", "XmpParameters");
        if (!string.IsNullOrWhiteSpace(parameters))
        {
            var b = new AiInfoBuilder();
            if (TryParseParametersText(parameters, b, software))
            {
                if (b.Provider.Length == 0) b.Provider = GuessProviderFromSoftware(software) ?? "Stable Diffusion WebUI";
                return Finalize(b);
            }
        }

        // 5. 其它文本字段（EXIF UserComment / ImageDescription / JPEG COM / XMP description）
        var candidates = new List<string?>();
        candidates.Add(GetValue(meta, "UserComment"));
        candidates.Add(GetValue(meta, "ImageDescription"));
        candidates.Add(GetValue(meta, "Comment"));
        candidates.Add(GetValue(meta, "XmpDescription"));
        candidates.Add(FirstNonEmpty(xmpFields, "description", "comment", "headline"));
        foreach (var candidate in candidates)
        {
            if (string.IsNullOrWhiteSpace(candidate)) continue;
            var trimmed = candidate.Trim();
            if (trimmed.StartsWith("{") || trimmed.StartsWith("["))
            {
                var b = new AiInfoBuilder();
                if (TryParseJsonGeneration(trimmed, b, allowComfy: true))
                {
                    if (b.Provider.Length == 0) b.Provider = GuessProviderFromSoftware(software) ?? "AI 生成参数";
                    return Finalize(b);
                }
            }
            var ab = new AiInfoBuilder();
            if (TryParseParametersText(trimmed, ab, software))
            {
                if (ab.Provider.Length == 0) ab.Provider = GuessProviderFromSoftware(software) ?? "Stable Diffusion WebUI";
                return Finalize(ab);
            }
        }

        // 6. XMP prompt / positive_prompt 等字段
        var xmpPrompt = FirstNonEmpty(xmpFields, "positive_prompt", "prompt", "Prompt");
        var xmpNegative = FirstNonEmpty(xmpFields, "negative_prompt", "negative");
        if (!string.IsNullOrWhiteSpace(xmpPrompt) || !string.IsNullOrWhiteSpace(xmpNegative))
        {
            var b = new AiInfoBuilder
            {
                Provider = GuessProviderFromSoftware(software) ?? (software.Length > 0 ? software : "XMP 元数据"),
                PositivePrompt = xmpPrompt ?? "",
                NegativePrompt = xmpNegative ?? ""
            };
            b.Steps = FirstNonEmpty(xmpFields, "steps", "Steps") ?? "";
            b.Sampler = FirstNonEmpty(xmpFields, "sampler", "Sampler") ?? "";
            b.Scheduler = FirstNonEmpty(xmpFields, "scheduler", "Scheduler") ?? "";
            b.CfgScale = FirstNonEmpty(xmpFields, "cfg", "cfg_scale", "CFG Scale") ?? "";
            b.Seed = FirstNonEmpty(xmpFields, "seed", "Seed") ?? "";
            b.Size = FirstNonEmpty(xmpFields, "size", "Size", "resolution", "Resolution") ?? "";
            b.Model = FirstNonEmpty(xmpFields, "model", "Model") ?? "";
            return Finalize(b);
        }

        // 7. 普通键值对格式（prompt / negative_prompt / steps / seed ...）
        {
            var b = new AiInfoBuilder();
            if (TryFillFromKeyValues(meta, b, software))
            {
                if (b.Provider.Length == 0)
                    b.Provider = GuessProviderFromSoftware(software) ?? "AI 生成参数";
                return Finalize(b);
            }
        }

        // 8. 已知 AI 软件的图片描述直接当作提示词（如 Adobe Firefly 等把提示词放进 XMP / EXIF 描述）
        var softwareKnown = GuessProviderFromSoftware(software);
        if (softwareKnown is not null)
        {
            var desc = FirstNonEmpty(meta, "ImageDescription", "XmpDescription") ??
                       FirstNonEmpty(xmpFields, "description");
            var userComment = GetValue(meta, "UserComment");
            var prompt = !string.IsNullOrWhiteSpace(desc) ? desc : userComment;
            if (!string.IsNullOrWhiteSpace(prompt) && prompt!.Trim().Length > 0)
            {
                var b = new AiInfoBuilder { Provider = softwareKnown, PositivePrompt = prompt.Trim() };
                return Finalize(b);
            }
        }

        return null;
    }

    private static AiGenerationInfo? Finalize(AiInfoBuilder b)
    {
        if (!b.HasAny) return null;
        var info = b.Build();
        return info.HasAnyContent ? info : null;
    }

    // ================= 文本 / 参数解析 =================

    private static bool TryParseParametersText(string text, AiInfoBuilder b, string software)
    {
        var trimmed = text.Trim();
        if (trimmed.StartsWith("{") || trimmed.StartsWith("["))
            return TryParseJsonGeneration(trimmed, b, allowComfy: true);

        var replaced = trimmed.Replace("\r\n", "\n").Replace('\r', '\n');
        if (!LooksLikeA1111(replaced)) return false;
        return TryParseA1111Parameters(replaced, b, software);
    }

    private static bool LooksLikeA1111(string text)
    {
        if (!Regex.IsMatch(text, @"(?:^|\n)Steps:\s*\d+", RegexOptions.IgnoreCase)) return false;
        return Regex.IsMatch(text, @"(?:Sampler|Seed|CFG scale)\s*:", RegexOptions.IgnoreCase);
    }

    private static bool TryParseA1111Parameters(string text, AiInfoBuilder b, string software)
    {
        // 参数行通常位于最后，找到最后一个以 Steps: 开头的行
        var matches = Regex.Matches(text, @"(?m)^Steps:\s*.+$");
        if (matches.Count == 0) return false;
        var paramsMatch = matches[^1];
        var paramsLine = paramsMatch.Value.Trim();
        var promptPart = text[..paramsMatch.Index].TrimEnd();

        b.RawText = text.Trim();
        var negMatch = Regex.Match(promptPart, @"(?:^|\n)Negative prompt:\s*");
        if (negMatch.Success)
        {
            b.SetIfEmpty(ref b.PositivePrompt, promptPart[..negMatch.Index]);
            b.SetIfEmpty(ref b.NegativePrompt, promptPart[(negMatch.Index + negMatch.Length)..]);
        }
        else
        {
            b.SetIfEmpty(ref b.PositivePrompt, promptPart);
        }

        var parsed = 0;
        foreach (Match m in Regex.Matches(paramsLine,
                     @"(?<key>[A-Za-z][A-Za-z0-9 _\-./()]*):\s*(?<val>""(?:[^""\\]|\\.)*""|.*?)(?=,\s*[A-Za-z][A-Za-z0-9 _\-./()]*:\s|$)"))
        {
            var key = m.Groups["key"].Value.Trim();
            var value = m.Groups["val"].Value.Trim();
            if (value.Length >= 2 && value.StartsWith('"') && value.EndsWith('"'))
                value = value[1..^1].Replace("\\\"", "\"");
            if (value.Length == 0) continue;
            parsed++;
            var lower = key.ToLowerInvariant();
            switch (lower)
            {
                case "steps":
                    b.SetIfEmpty(ref b.Steps, value);
                    break;
                case "sampler":
                    b.SetIfEmpty(ref b.Sampler, value);
                    break;
                case "scheduler":
                    b.SetIfEmpty(ref b.Scheduler, value);
                    break;
                case "cfg scale":
                case "cfg":
                    b.SetIfEmpty(ref b.CfgScale, value);
                    break;
                case "seed":
                    b.SetIfEmpty(ref b.Seed, value);
                    break;
                case "size":
                    b.SetIfEmpty(ref b.Size, value);
                    break;
                case "model":
                    b.SetIfEmpty(ref b.Model, value);
                    break;
                case "denoising strength":
                    b.SetIfEmpty(ref b.Denoise, value);
                    break;
                case "clip skip":
                    b.SetIfEmpty(ref b.ClipSkip, value);
                    break;
                default:
                    b.AddExtra(key, value);
                    break;
            }
        }

        if (parsed == 0 && b.PositivePrompt.Length == 0) return false;

        var softwareProvider = GuessProviderFromSoftware(software);
        b.Provider = softwareProvider ?? "Stable Diffusion WebUI";
        return b.HasAny;
    }

    private static bool TryFillFromKeyValues(Dictionary<string, string> meta, AiInfoBuilder b, string software)
    {
        var prompt = FirstNonEmpty(meta, "prompt", "positive_prompt", "positive", "prompt_text");
        var negative = FirstNonEmpty(meta, "negative_prompt", "negative", "uc");
        if (string.IsNullOrWhiteSpace(prompt) && string.IsNullOrWhiteSpace(negative)) return false;
        if (prompt is not null && (prompt.Contains("class_type") || prompt.Contains("\"nodes\""))) return false;

        b.SetIfEmpty(ref b.PositivePrompt, prompt);
        b.SetIfEmpty(ref b.NegativePrompt, negative);
        b.SetIfEmpty(ref b.Steps, FirstNonEmpty(meta, "steps"));
        b.SetIfEmpty(ref b.Sampler, FirstNonEmpty(meta, "sampler", "sampler_name"));
        b.SetIfEmpty(ref b.Scheduler, FirstNonEmpty(meta, "scheduler"));
        b.SetIfEmpty(ref b.CfgScale, FirstNonEmpty(meta, "cfg", "cfg_scale", "scale"));
        b.SetIfEmpty(ref b.Seed, FirstNonEmpty(meta, "seed"));
        b.SetIfEmpty(ref b.Model, FirstNonEmpty(meta, "model", "model_name", "ckpt_name"));
        b.SetIfEmpty(ref b.Denoise, FirstNonEmpty(meta, "denoise", "denoising_strength"));
        b.SetIfEmpty(ref b.ClipSkip, FirstNonEmpty(meta, "clip_skip"));
        var size = FirstNonEmpty(meta, "size", "resolution");
        if (size is null)
        {
            var w = FirstNonEmpty(meta, "width");
            var h = FirstNonEmpty(meta, "height");
            if (w is not null && h is not null) size = $"{w} × {h}";
        }
        b.SetIfEmpty(ref b.Size, size);

        var settingCount = 0;
        foreach (var s in new[] { b.Steps, b.Sampler, b.Scheduler, b.CfgScale, b.Seed, b.Model, b.Size, b.Denoise })
            if (s.Length > 0) settingCount++;
        return b.PositivePrompt.Length > 0 && (settingCount > 0 || b.NegativePrompt.Length > 0);
    }

    // ================= JSON 解析 =================

    private static readonly string[] PositivePromptKeys =
        { "positive_prompt", "positive prompt", "positive", "prompt", "Prompt", "Prompt Text", "positive_prompt_text" };
    private static readonly string[] NegativePromptKeys =
        { "negative_prompt", "negative prompt", "negative", "uc", "Negative Prompt", "undesired_content" };
    private static readonly string[] ModelKeys =
        { "model", "model_name", "Model", "ckpt_name", "checkpoint", "base_model", "Base Model", "unet_name" };
    private static readonly string[] SamplerKeys =
        { "sampler", "sampler_name", "Sampler", "sampling_method" };
    private static readonly string[] SchedulerKeys =
        { "scheduler", "Scheduler", "schedule" };
    private static readonly string[] StepsKeys =
        { "steps", "Steps", "num_steps" };
    private static readonly string[] CfgKeys =
        { "cfg_scale", "cfg", "CFG Scale", "cfg scale", "scale", "guidance_scale" };
    private static readonly string[] SeedKeys =
        { "seed", "Seed" };
    private static readonly string[] SizeKeys =
        { "size", "Size", "resolution", "Resolution", "image_size" };
    private static readonly string[] DenoiseKeys =
        { "denoising_strength", "Denoising strength", "denoise", "strength", "Strength" };
    private static readonly string[] ClipSkipKeys =
        { "clip_skip", "Clip skip", "clip skip" };
    private static readonly string[] LoraKeys =
        { "loras", "Loras", "lora", "lora_models" };

    private static bool TryParseJsonGeneration(string json, AiInfoBuilder b, bool allowComfy)
    {
        try
        {
            using var doc = JsonDocument.Parse(json, new JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip,
                MaxDepth = 128
            });
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return false;

            if (allowComfy && LooksLikeComfyPrompt(root))
                return TryFillComfyPrompt(root, b);
            if (allowComfy && LooksLikeComfyWorkflow(root))
                return TryFillComfyWorkflow(root, b);

            return TryFillJsonInfo(root, b);
        }
        catch
        {
            return false;
        }
    }

    private static bool TryFillJsonInfo(JsonElement root, AiInfoBuilder b)
    {
        var positiveEl = FindJsonElement(root, PositivePromptKeys, out var positiveKey);
        var negativeEl = FindJsonElement(root, NegativePromptKeys, out _);
        var modelEl = FindJsonElement(root, ModelKeys, out _);
        var samplerEl = FindJsonElement(root, SamplerKeys, out _);
        var schedulerEl = FindJsonElement(root, SchedulerKeys, out _);
        var stepsEl = FindJsonElement(root, StepsKeys, out _);
        var cfgEl = FindJsonElement(root, CfgKeys, out _);
        var seedEl = FindJsonElement(root, SeedKeys, out _);
        var sizeEl = FindJsonElement(root, SizeKeys, out _);
        var denoiseEl = FindJsonElement(root, DenoiseKeys, out _);
        var clipSkipEl = FindJsonElement(root, ClipSkipKeys, out _);

        b.SetIfEmpty(ref b.PositivePrompt, ExtractPromptText(positiveEl));
        b.SetIfEmpty(ref b.NegativePrompt, ExtractPromptText(negativeEl));
        b.SetIfEmpty(ref b.Model, ExtractModelText(modelEl));
        b.SetIfEmpty(ref b.Sampler, ScalarToString(samplerEl));
        b.SetIfEmpty(ref b.Scheduler, ScalarToString(schedulerEl));
        b.SetIfEmpty(ref b.Steps, ScalarToString(stepsEl));
        b.SetIfEmpty(ref b.CfgScale, ScalarToString(cfgEl));
        b.SetIfEmpty(ref b.Seed, ScalarToString(seedEl));
        b.SetIfEmpty(ref b.Size, ScalarToString(sizeEl));
        b.SetIfEmpty(ref b.Denoise, ScalarToString(denoiseEl));
        b.SetIfEmpty(ref b.ClipSkip, ScalarToString(clipSkipEl));

        if (b.Size.Length == 0)
        {
            var widthEl = FindJsonElement(root, new[] { "width", "Width" }, out _);
            var heightEl = FindJsonElement(root, new[] { "height", "Height" }, out _);
            var w = ScalarToString(widthEl);
            var h = ScalarToString(heightEl);
            if (!string.IsNullOrWhiteSpace(w) && !string.IsNullOrWhiteSpace(h))
                b.Size = $"{w} × {h}";
        }

        var loraEl = FindJsonElement(root, LoraKeys, out _);
        if (loraEl is JsonElement lora)
        {
            if (lora.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in lora.EnumerateArray())
                {
                    var name = item.ValueKind == JsonValueKind.Object
                        ? ScalarToString(GetProp(item, "name") ?? GetProp(item, "model") ?? GetProp(item, "lora"))
                        : ScalarToString(item);
                    if (!string.IsNullOrWhiteSpace(name)) b.AddLora(name!);
                }
            }
            else if (lora.ValueKind == JsonValueKind.String)
            {
                foreach (var part in lora.GetString()!.Split(new[] { ',', '，' }, StringSplitOptions.RemoveEmptyEntries))
                    b.AddLora(part.Trim());
            }
        }

        // 统计与判断是否真的是生成参数
        var settings = new[] { b.Model, b.Sampler, b.Scheduler, b.Steps, b.CfgScale, b.Seed, b.Size, b.Denoise, b.ClipSkip };
        var settingCount = settings.Count(s => s.Length > 0);
        var hasPrompt = b.PositivePrompt.Length > 0 || b.NegativePrompt.Length > 0;
        if (!hasPrompt && settingCount == 0) return false;
        if (hasPrompt && settingCount == 0 && b.Loras.Count == 0 && b.NegativePrompt.Length == 0) return false;

        // 推断来源
        var provider = "";
        if (positiveKey is not null && positiveKey.Equals("Prompt", StringComparison.OrdinalIgnoreCase) &&
            cfgEl is not null && HasPropertyNamed(root, "CFG Scale"))
            provider = "Fooocus";
        else if (FindJsonElement(root, new[] { "positive_prompt" }, out _) is not null ||
                 FindJsonElement(root, new[] { "negative_prompt" }, out _) is not null)
            provider = "InvokeAI";
        else if (FindJsonElement(root, new[] { "uc" }, out _) is not null &&
                 FindJsonElement(root, new[] { "scale" }, out _) is not null)
            provider = "NovelAI";
        else if (FindJsonElement(root, new[] { "Fooocus V2 Expansion" }, out _) is not null)
            provider = "Fooocus";

        if (provider.Length > 0)
            b.Provider = provider;
        return true;
    }

    private static bool LooksLikeComfyPrompt(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) return false;
        var found = 0;
        foreach (var prop in root.EnumerateObject())
        {
            if (prop.Value.ValueKind != JsonValueKind.Object) continue;
            if (!prop.Value.TryGetProperty("class_type", out var ct) || ct.ValueKind != JsonValueKind.String) continue;
            found++;
            if (found >= 1 && prop.Value.TryGetProperty("inputs", out var inputs) && inputs.ValueKind == JsonValueKind.Object)
                return true;
        }
        return found > 0;
    }

    private static bool LooksLikeComfyWorkflow(JsonElement root) =>
        root.TryGetProperty("nodes", out var nodes) && nodes.ValueKind == JsonValueKind.Array &&
        root.TryGetProperty("links", out _);

    private static bool TryFillComfyPrompt(JsonElement root, AiInfoBuilder b)
    {
        var nodes = new Dictionary<string, JsonElement>();
        foreach (var prop in root.EnumerateObject())
        {
            if (prop.Value.ValueKind == JsonValueKind.Object &&
                prop.Value.TryGetProperty("class_type", out var ct) && ct.ValueKind == JsonValueKind.String)
                nodes[prop.Name] = prop.Value;
        }
        if (nodes.Count == 0) return false;

        string? samplerId = null;
        foreach (var kv in nodes)
        {
            if (IsComfySamplerType(GetClassType(kv.Value))) { samplerId = kv.Key; break; }
        }

        if (samplerId is not null)
        {
            var node = nodes[samplerId];
            b.SetIfEmpty(ref b.Seed, GetInputScalar(nodes, samplerId, "seed", 0) ?? GetInputScalar(nodes, samplerId, "noise_seed", 0));
            b.SetIfEmpty(ref b.Steps, GetInputScalar(nodes, samplerId, "steps", 0) ?? ResolveLinkedScalar(nodes, samplerId, "sigmas", "steps"));
            b.SetIfEmpty(ref b.CfgScale, GetInputScalar(nodes, samplerId, "cfg", 0));
            b.SetIfEmpty(ref b.Sampler, GetInputScalar(nodes, samplerId, "sampler_name", 0) ?? ResolveLinkedScalar(nodes, samplerId, "sampler", "sampler_name"));
            b.SetIfEmpty(ref b.Scheduler, GetInputScalar(nodes, samplerId, "scheduler", 0) ?? ResolveLinkedScalar(nodes, samplerId, "sigmas", "scheduler"));
            b.SetIfEmpty(ref b.Denoise, GetInputScalar(nodes, samplerId, "denoise", 0) ?? ResolveLinkedScalar(nodes, samplerId, "sigmas", "denoise"));
            b.SetIfEmpty(ref b.Seed, ResolveLinkedScalar(nodes, samplerId, "latent_image", "seed"));

            var positiveTexts = new List<string>();
            CollectComfyConditioningText(nodes, samplerId, "positive", positiveTexts, new HashSet<string>(), 0);
            b.SetIfEmpty(ref b.PositivePrompt, string.Join("\n", positiveTexts.Where(t => t.Length > 0).Distinct()));

            var negativeTexts = new List<string>();
            CollectComfyConditioningText(nodes, samplerId, "negative", negativeTexts, new HashSet<string>(), 0);
            b.SetIfEmpty(ref b.NegativePrompt, string.Join("\n", negativeTexts.Where(t => t.Length > 0).Distinct()));

            var model = TraceComfyModel(nodes, samplerId, b, new HashSet<string>(), 0);
            b.SetIfEmpty(ref b.Model, model);

            var size = TraceComfyLatentSize(nodes, samplerId, new HashSet<string>(), 0);
            b.SetIfEmpty(ref b.Size, size);
            b.Provider = "ComfyUI";
        }

        if (!b.HasAny)
        {
            // 兜底：没有典型 KSampler，但仍提取文本编码器与模型
            foreach (var kv in nodes)
            {
                var type = GetClassType(kv.Value);
                if (type.Contains("CLIPTextEncode", StringComparison.OrdinalIgnoreCase))
                {
                    var text = GetInputString(kv.Value, "text");
                    if (!string.IsNullOrWhiteSpace(text))
                    {
                        if (b.PositivePrompt.Length == 0) b.PositivePrompt = text!;
                        else if (!b.PositivePrompt.Contains(text!)) b.PositivePrompt += "\n" + text;
                    }
                }
                if (type.Contains("CheckpointLoader", StringComparison.OrdinalIgnoreCase) ||
                    type.Contains("UNETLoader", StringComparison.OrdinalIgnoreCase))
                {
                    b.SetIfEmpty(ref b.Model, GetInputString(kv.Value, "ckpt_name") ?? GetInputString(kv.Value, "unet_name"));
                }
            }
        }

        b.Provider = "ComfyUI";
        return b.HasAny;
    }

    private static bool TryParseComfyWorkflow(string json, AiInfoBuilder b)
    {
        try
        {
            using var doc = JsonDocument.Parse(json, new JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip,
                MaxDepth = 128
            });
            return TryFillComfyWorkflow(doc.RootElement, b);
        }
        catch
        {
            return false;
        }
    }

    private static bool TryFillComfyWorkflow(JsonElement root, AiInfoBuilder b)
    {
        if (!LooksLikeComfyWorkflow(root)) return false;
        var nodeMap = new Dictionary<string, JsonElement>();
        foreach (var node in root.GetProperty("nodes").EnumerateArray())
        {
            if (!node.TryGetProperty("id", out var idEl)) continue;
            var id = ScalarToString(idEl);
            if (!string.IsNullOrEmpty(id)) nodeMap[id!] = node;
        }
        if (nodeMap.Count == 0) return false;

        // 解析 links：[linkId, originId, originSlot, targetId, targetSlot, type]
        var linkOrigin = new Dictionary<string, string>();
        if (root.TryGetProperty("links", out var links) && links.ValueKind == JsonValueKind.Array)
        {
            foreach (var link in links.EnumerateArray())
            {
                if (link.ValueKind != JsonValueKind.Array || link.GetArrayLength() < 2) continue;
                var arr = link.EnumerateArray().ToList();
                var linkId = ScalarToString(arr[0]);
                var originId = ScalarToString(arr[1]);
                if (!string.IsNullOrEmpty(linkId) && !string.IsNullOrEmpty(originId))
                    linkOrigin[linkId!] = originId!;
            }
        }

        string? FindLinkedNodeId(JsonElement node, string inputName)
        {
            if (!node.TryGetProperty("inputs", out var inputs) || inputs.ValueKind != JsonValueKind.Array) return null;
            foreach (var input in inputs.EnumerateArray())
            {
                if (!input.TryGetProperty("name", out var nameEl)) continue;
                if (!string.Equals(nameEl.GetString(), inputName, StringComparison.OrdinalIgnoreCase)) continue;
                if (!input.TryGetProperty("link", out var linkEl)) continue;
                var linkId = ScalarToString(linkEl);
                if (linkId is not null && linkOrigin.TryGetValue(linkId, out var origin)) return origin;
            }
            return null;
        }

        string? GetWidgetString(JsonElement node, int index)
        {
            if (!node.TryGetProperty("widgets_values", out var widgets) || widgets.ValueKind != JsonValueKind.Array) return null;
            var list = widgets.EnumerateArray().ToList();
            if (index < 0 || index >= list.Count) return null;
            return ScalarToString(list[index]);
        }

        string? kSamplerId = null;
        JsonElement samplerNode = default;
        foreach (var kv in nodeMap)
        {
            var type = kv.Value.TryGetProperty("type", out var t) ? t.GetString() ?? "" : "";
            if (type.Contains("KSampler", StringComparison.OrdinalIgnoreCase) ||
                type.Contains("SamplerCustom", StringComparison.OrdinalIgnoreCase))
            {
                kSamplerId = kv.Key;
                samplerNode = kv.Value;
                break;
            }
        }
        if (kSamplerId is null) return false;

        var typeName = samplerNode.TryGetProperty("type", out var st) ? st.GetString() ?? "" : "";
        if (typeName.Contains("KSamplerAdvanced", StringComparison.OrdinalIgnoreCase))
        {
            b.SetIfEmpty(ref b.Seed, GetWidgetString(samplerNode, 1));
            b.SetIfEmpty(ref b.Steps, GetWidgetString(samplerNode, 3));
            b.SetIfEmpty(ref b.CfgScale, GetWidgetString(samplerNode, 4));
            b.SetIfEmpty(ref b.Sampler, GetWidgetString(samplerNode, 5));
            b.SetIfEmpty(ref b.Scheduler, GetWidgetString(samplerNode, 6));
        }
        else if (typeName.Contains("KSampler", StringComparison.OrdinalIgnoreCase))
        {
            b.SetIfEmpty(ref b.Seed, GetWidgetString(samplerNode, 0));
            b.SetIfEmpty(ref b.Steps, GetWidgetString(samplerNode, 2));
            b.SetIfEmpty(ref b.CfgScale, GetWidgetString(samplerNode, 3));
            b.SetIfEmpty(ref b.Sampler, GetWidgetString(samplerNode, 4));
            b.SetIfEmpty(ref b.Scheduler, GetWidgetString(samplerNode, 5));
            b.SetIfEmpty(ref b.Denoise, GetWidgetString(samplerNode, 6));
        }
        else if (typeName.Contains("SamplerCustom", StringComparison.OrdinalIgnoreCase))
        {
            b.SetIfEmpty(ref b.Seed, GetWidgetString(samplerNode, 0));
            b.SetIfEmpty(ref b.CfgScale, GetWidgetString(samplerNode, 2));
        }

        string? ReadPromptFromInput(string inputName)
        {
            var originId = FindLinkedNodeId(samplerNode, inputName);
            if (originId is null || !nodeMap.TryGetValue(originId, out var originNode)) return null;
            var type = originNode.TryGetProperty("type", out var t) ? t.GetString() ?? "" : "";
            if (type.Contains("CLIPTextEncode", StringComparison.OrdinalIgnoreCase) ||
                type.Contains("TextEncode", StringComparison.OrdinalIgnoreCase))
                return GetWidgetString(originNode, 0);
            // 若链接到 conditioning 组合节点，尝试其输入
            foreach (var candidate in new[] { "positive", "negative", "conditioning", "conditioning_1", "conditioning_2", "conditioning_to", "conditioning_from", "text", "value" })
            {
                var linked = FindLinkedNodeId(originNode, candidate);
                if (linked is null) continue;
                if (!nodeMap.TryGetValue(linked, out var next)) continue;
                var nextType = next.TryGetProperty("type", out var nt) ? nt.GetString() ?? "" : "";
                if (nextType.Contains("CLIPTextEncode", StringComparison.OrdinalIgnoreCase))
                    return GetWidgetString(next, 0);
            }
            return null;
        }

        b.SetIfEmpty(ref b.PositivePrompt, ReadPromptFromInput("positive"));
        b.SetIfEmpty(ref b.NegativePrompt, ReadPromptFromInput("negative"));

        // 模型与尺寸从链接节点里尽量补全
        var modelOrigin = FindLinkedNodeId(samplerNode, "model");
        var probeId = modelOrigin;
        var guard = 0;
        while (probeId is not null && guard++ < 8)
        {
            if (!nodeMap.TryGetValue(probeId, out var mnode)) break;
            var mtype = mnode.TryGetProperty("type", out var mt) ? mt.GetString() ?? "" : "";
            if (mtype.Contains("CheckpointLoader", StringComparison.OrdinalIgnoreCase) ||
                mtype.Contains("UNETLoader", StringComparison.OrdinalIgnoreCase))
            {
                b.SetIfEmpty(ref b.Model, GetWidgetString(mnode, 0));
                break;
            }
            if (mtype.Contains("LoraLoader", StringComparison.OrdinalIgnoreCase))
            {
                var loraName = GetWidgetString(mnode, 0);
                if (!string.IsNullOrEmpty(loraName))
                    b.AddLora($"{loraName} ({GetWidgetString(mnode, 1) ?? "?"})");
            }
            probeId = FindLinkedNodeId(mnode, "model");
        }

        var latentOrigin = FindLinkedNodeId(samplerNode, "latent_image");
        if (latentOrigin is not null && nodeMap.TryGetValue(latentOrigin, out var lnode))
        {
            var w = GetWidgetString(lnode, 0);
            var h = GetWidgetString(lnode, 1);
            if (!string.IsNullOrWhiteSpace(w) && !string.IsNullOrWhiteSpace(h) &&
                int.TryParse(w, out _) && int.TryParse(h, out _))
                b.Size = $"{w} × {h}";
        }

        b.Provider = "ComfyUI";
        return b.HasAny;
    }

    // ================= ComfyUI 图遍历辅助 =================

    private static bool IsComfySamplerType(string type) =>
        type.Contains("KSampler", StringComparison.OrdinalIgnoreCase) ||
        type.Contains("SamplerCustom", StringComparison.OrdinalIgnoreCase);

    private static string GetClassType(JsonElement node) =>
        node.TryGetProperty("class_type", out var ct) && ct.ValueKind == JsonValueKind.String ? ct.GetString() ?? "" : "";

    private static JsonElement? GetInputElement(JsonElement node, string name)
    {
        if (!node.TryGetProperty("inputs", out var inputs) || inputs.ValueKind != JsonValueKind.Object) return null;
        foreach (var prop in inputs.EnumerateObject())
        {
            if (string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase))
                return prop.Value;
        }
        return null;
    }

    private static string? GetInputString(JsonElement node, string name)
    {
        var el = GetInputElement(node, name);
        if (el is null) return null;
        if (el.Value.ValueKind == JsonValueKind.String) return el.Value.GetString();
        return null;
    }

    private static string? GetInputScalar(Dictionary<string, JsonElement> nodes, string nodeId, string inputName, int depth)
    {
        if (!nodes.TryGetValue(nodeId, out var node)) return null;
        var el = GetInputElement(node, inputName);
        if (el is null) return null;
        if (el.Value.ValueKind == JsonValueKind.Array)
        {
            if (depth >= 8) return null;
            var linked = LinkTarget(el.Value);
            if (linked is null || !nodes.TryGetValue(linked, out var linkedNode)) return null;
            return GetLinkedScalarValue(linkedNode, inputName, nodes, depth + 1);
        }
        return ScalarToString(el.Value);
    }

    private static string? ResolveLinkedScalar(Dictionary<string, JsonElement> nodes, string nodeId, string inputName, string targetKey)
    {
        if (!nodes.TryGetValue(nodeId, out var node)) return null;
        var el = GetInputElement(node, inputName);
        if (el is null || el.Value.ValueKind != JsonValueKind.Array) return null;
        var linked = LinkTarget(el.Value);
        if (linked is null || !nodes.TryGetValue(linked, out var linkedNode)) return null;
        return GetLinkedScalarValue(linkedNode, targetKey, nodes, 0);
    }

    private static string? GetLinkedScalarValue(JsonElement node, string key, Dictionary<string, JsonElement> nodes, int depth)
    {
        if (depth > 8) return null;
        var direct = GetInputElement(node, key);
        if (direct is not null)
        {
            if (direct.Value.ValueKind != JsonValueKind.Array) return ScalarToString(direct.Value);
            var linked = LinkTarget(direct.Value);
            if (linked is not null && nodes.TryGetValue(linked, out var next))
                return GetLinkedScalarValue(next, key, nodes, depth + 1);
            return null;
        }

        // 按属性找相近别名
        var type = GetClassType(node);
        string[] candidates = key.ToLowerInvariant() switch
        {
            "sampler_name" => new[] { "sampler_name", "sampler" },
            "scheduler" => new[] { "scheduler", "scheduler_name" },
            "steps" => new[] { "steps" },
            "denoise" => new[] { "denoise", "denoising_strength" },
            _ => new[] { key, "value" }
        };
        foreach (var cand in candidates)
        {
            var el = GetInputElement(node, cand);
            if (el is null) continue;
            if (el.Value.ValueKind != JsonValueKind.Array) return ScalarToString(el.Value);
            var linked = LinkTarget(el.Value);
            if (linked is not null && nodes.TryGetValue(linked, out var next))
                return GetLinkedScalarValue(next, key, nodes, depth + 1);
        }

        // PrimitiveNode / String / 选择器类节点
        foreach (var propName in new[] { "value", "text", "string", "prompt", "seed", "int", "number" })
        {
            var el = GetInputElement(node, propName);
            if (el is null) continue;
            if (el.Value.ValueKind == JsonValueKind.Array) continue;
            return ScalarToString(el.Value);
        }
        return null;
    }

    private static string? LinkTarget(JsonElement linkArray)
    {
        if (linkArray.ValueKind != JsonValueKind.Array) return null;
        var first = linkArray.EnumerateArray().FirstOrDefault();
        if (first.ValueKind == JsonValueKind.Undefined) return null;
        return ScalarToString(first);
    }

    private static void CollectComfyConditioningText(
        Dictionary<string, JsonElement> nodes,
        string nodeId,
        string inputName,
        List<string> texts,
        HashSet<string> visited,
        int depth)
    {
        if (depth > 16) return;
        if (!nodes.TryGetValue(nodeId, out var node)) return;
        var input = GetInputElement(node, inputName);
        if (input is null) return;

        var polarity = inputName.Equals("negative", StringComparison.OrdinalIgnoreCase) ? "negative" : "positive";
        CollectComfyValueText(nodes, input.Value, polarity, texts, visited, depth + 1);
    }

    private static void CollectComfyValueText(
        Dictionary<string, JsonElement> nodes,
        JsonElement value,
        string polarity,
        List<string> texts,
        HashSet<string> visited,
        int depth)
    {
        if (depth > 18) return;
        if (value.ValueKind == JsonValueKind.String)
        {
            var s = value.GetString();
            if (!string.IsNullOrWhiteSpace(s)) AddPromptPart(texts, s!);
            return;
        }
        if (value.ValueKind != JsonValueKind.Array) return;

        var targetId = LinkTarget(value);
        if (targetId is null) return;
        var visitKey = targetId + "|" + depth;
        if (!visited.Add(visitKey)) return;
        if (!nodes.TryGetValue(targetId, out var node)) return;

        var type = GetClassType(node);
        var handled = false;

        if (type.Contains("CLIPTextEncode", StringComparison.OrdinalIgnoreCase) ||
            type.Contains("TextEncode", StringComparison.OrdinalIgnoreCase) ||
            type.Contains("TextEncoder", StringComparison.OrdinalIgnoreCase))
        {
            handled = true;
            foreach (var textKey in new[] { "text", "text_g", "text_l", "prompt", "positive", "t5xxl" })
            {
                var el = GetInputElement(node, textKey);
                if (el is null) continue;
                if (el.Value.ValueKind == JsonValueKind.String)
                {
                    var s = el.Value.GetString();
                    if (!string.IsNullOrWhiteSpace(s)) AddPromptPart(texts, s!);
                }
                else if (el.Value.ValueKind == JsonValueKind.Array)
                {
                    CollectComfyValueText(nodes, el.Value, polarity, texts, visited, depth + 1);
                }
            }
            return;
        }

        // 文本来源节点：String / Primitive / Prompt / Wildcard 等
        if (type.Contains("String", StringComparison.OrdinalIgnoreCase) ||
            type.Contains("Primitive", StringComparison.OrdinalIgnoreCase) ||
            type.Contains("Prompt", StringComparison.OrdinalIgnoreCase) ||
            type.Contains("Text", StringComparison.OrdinalIgnoreCase) ||
            type.Contains("Wildcard", StringComparison.OrdinalIgnoreCase))
        {
            foreach (var key in new[] { "text", "value", "string", "prompt", "positive_prompt" })
            {
                var el = GetInputElement(node, key);
                if (el is null) continue;
                if (el.Value.ValueKind == JsonValueKind.String)
                {
                    var s = el.Value.GetString();
                    if (!string.IsNullOrWhiteSpace(s)) AddPromptPart(texts, s!);
                    handled = true;
                }
                else if (el.Value.ValueKind == JsonValueKind.Array)
                {
                    CollectComfyValueText(nodes, el.Value, polarity, texts, visited, depth + 1);
                    handled = true;
                }
            }
            if (handled) return;
        }

        // 条件组合 / 控制网 / 区域设置等：沿条件输入继续追踪
        string[] conditioningKeys = polarity == "negative"
            ? new[] { "negative", "conditioning", "conditioning_1", "conditioning_2", "conditioning_to", "conditioning_from", "conditioning_input", "input", "conditioning_negative" }
            : new[] { "positive", "conditioning", "conditioning_1", "conditioning_2", "conditioning_to", "conditioning_from", "conditioning_input", "input", "conditioning_positive" };

        var traversed = false;
        foreach (var key in conditioningKeys)
        {
            var el = GetInputElement(node, key);
            if (el is null) continue;
            if (el.Value.ValueKind == JsonValueKind.Array)
            {
                CollectComfyValueText(nodes, el.Value, polarity, texts, visited, depth + 1);
                traversed = true;
            }
            else if (el.Value.ValueKind == JsonValueKind.String && key.StartsWith("conditioning_", StringComparison.Ordinal))
            {
                var s = el.Value.GetString();
                if (!string.IsNullOrWhiteSpace(s)) AddPromptPart(texts, s!);
                traversed = true;
            }
        }

        // 兜底：没有命中已知结构时，追踪非模型/图片/潜空间类的链接输入
        if (!traversed)
        {
            if (!node.TryGetProperty("inputs", out var inputs) || inputs.ValueKind != JsonValueKind.Object) return;
            foreach (var prop in inputs.EnumerateObject())
            {
                if (prop.Value.ValueKind != JsonValueKind.Array) continue;
                var lower = prop.Name.ToLowerInvariant();
                if (lower is "model" or "clip" or "vae" or "image" or "control_net" or "latent_image" or "mask" or "samples" or "noise")
                    continue;
                if (polarity == "positive" && lower.Contains("negative")) continue;
                if (polarity == "negative" && lower.Contains("positive")) continue;
                CollectComfyValueText(nodes, prop.Value, polarity, texts, visited, depth + 1);
            }
        }
    }

    private static void AddPromptPart(List<string> texts, string text)
    {
        var trimmed = text.Trim();
        if (trimmed.Length == 0) return;
        if (!texts.Contains(trimmed)) texts.Add(trimmed);
    }

    private static string? TraceComfyModel(
        Dictionary<string, JsonElement> nodes,
        string nodeId,
        AiInfoBuilder b,
        HashSet<string> visited,
        int depth)
    {
        if (depth > 12 || !nodes.TryGetValue(nodeId, out var node)) return null;
        var input = GetInputElement(node, "model");
        if (input is null) return null;

        string? targetId;
        if (input.Value.ValueKind == JsonValueKind.Object)
        {
            targetId = LinkTarget(input.Value);
        }
        else if (input.Value.ValueKind == JsonValueKind.Array)
        {
            targetId = LinkTarget(input.Value);
        }
        else
        {
            return ScalarToString(input.Value);
        }
        if (targetId is null || !visited.Add(targetId)) return null;
        if (!nodes.TryGetValue(targetId, out var linked)) return null;

        var type = GetClassType(linked);
        var direct = GetInputString(linked, "ckpt_name") ?? GetInputString(linked, "unet_name") ??
                     GetInputString(linked, "model_name") ?? GetInputString(linked, "name");
        if (!string.IsNullOrWhiteSpace(direct)) return direct!.Trim();

        if (type.Contains("LoraLoader", StringComparison.OrdinalIgnoreCase) ||
            type.Contains("LoRALoader", StringComparison.OrdinalIgnoreCase))
        {
            var lora = GetInputString(linked, "lora_name");
            if (!string.IsNullOrWhiteSpace(lora))
            {
                var strength = GetInputScalar(nodes, targetId, "strength_model", 0);
                b.AddLora(strength is null ? lora! : $"{lora} ({strength})");
            }
        }

        // 继续沿 model 链接向上游追踪（LoRA / 模型合并 / 切换节点）
        return TraceComfyLinkKeyed(nodes, linked, "model", b, visited, depth + 1);
    }

    private static string? TraceComfyLinkKeyed(
        Dictionary<string, JsonElement> nodes,
        JsonElement node,
        string inputKey,
        AiInfoBuilder b,
        HashSet<string> visited,
        int depth)
    {
        if (depth > 12) return null;
        var input = GetInputElement(node, inputKey);
        if (input is null) return null;
        if (input.Value.ValueKind != JsonValueKind.Array) return ScalarToString(input.Value);
        var targetId = LinkTarget(input.Value);
        if (targetId is null || !visited.Add(targetId)) return null;
        if (!nodes.TryGetValue(targetId, out var linked)) return null;

        var type = GetClassType(linked);
        var direct = GetInputString(linked, "ckpt_name") ?? GetInputString(linked, "unet_name") ??
                     GetInputString(linked, "model_name") ?? GetInputString(linked, "name");
        if (!string.IsNullOrWhiteSpace(direct)) return direct!.Trim();

        if (type.Contains("LoraLoader", StringComparison.OrdinalIgnoreCase))
        {
            var lora = GetInputString(linked, "lora_name");
            if (!string.IsNullOrWhiteSpace(lora))
            {
                var strength = GetInputScalar(nodes, targetId, "strength_model", 0);
                b.AddLora(strength is null ? lora! : $"{lora} ({strength})");
            }
        }
        return TraceComfyLinkKeyed(nodes, linked, inputKey, b, visited, depth + 1);
    }

    private static string? TraceComfyLatentSize(
        Dictionary<string, JsonElement> nodes,
        string samplerId,
        HashSet<string> visited,
        int depth)
    {
        if (depth > 10 || !nodes.TryGetValue(samplerId, out var node)) return null;
        var input = GetInputElement(node, "latent_image");
        if (input is null) return null;
        if (input.Value.ValueKind != JsonValueKind.Array) return null;
        var targetId = LinkTarget(input.Value);
        if (targetId is null || !visited.Add(targetId)) return null;
        if (!nodes.TryGetValue(targetId, out var latent)) return null;

        var w = GetInputScalarByNode(latent, "width", nodes, 0);
        var h = GetInputScalarByNode(latent, "height", nodes, 0);
        if (!string.IsNullOrWhiteSpace(w) && !string.IsNullOrWhiteSpace(h))
            return $"{w} × {h}";

        // 继续向 latent 上游追踪
        foreach (var key in new[] { "latent_image", "samples", "latent" })
        {
            if (GetInputElement(latent, key) is null) continue;
            var next = nodes.TryGetValue(targetId, out var dummy)
                ? TraceComfyLatentFromNode(nodes, latent, key, visited, depth + 1)
                : null;
            if (!string.IsNullOrWhiteSpace(next)) return next;
        }
        return null;
    }

    private static string? TraceComfyLatentFromNode(
        Dictionary<string, JsonElement> nodes,
        JsonElement node,
        string inputKey,
        HashSet<string> visited,
        int depth)
    {
        if (depth > 10) return null;
        var input = GetInputElement(node, inputKey);
        if (input is null || input.Value.ValueKind != JsonValueKind.Array) return null;
        var targetId = LinkTarget(input.Value);
        if (targetId is null || !visited.Add(targetId)) return null;
        if (!nodes.TryGetValue(targetId, out var next)) return null;
        var w = GetInputScalarByNode(next, "width", nodes, 0);
        var h = GetInputScalarByNode(next, "height", nodes, 0);
        if (!string.IsNullOrWhiteSpace(w) && !string.IsNullOrWhiteSpace(h))
            return $"{w} × {h}";
        foreach (var key in new[] { "latent_image", "samples", "latent" })
        {
            if (GetInputElement(next, key) is null) continue;
            var found = TraceComfyLatentFromNode(nodes, next, key, visited, depth + 1);
            if (!string.IsNullOrWhiteSpace(found)) return found;
        }
        return null;
    }

    private static string? GetInputScalarByNode(JsonElement node, string inputName, Dictionary<string, JsonElement> nodes, int depth)
    {
        var el = GetInputElement(node, inputName);
        if (el is null) return null;
        if (el.Value.ValueKind != JsonValueKind.Array) return ScalarToString(el.Value);
        if (depth > 6) return null;
        var target = LinkTarget(el.Value);
        if (target is null || !nodes.TryGetValue(target, out var linked)) return null;
        foreach (var key in new[] { inputName, "value", "int", "number" })
        {
            var inner = GetInputElement(linked, key);
            if (inner is null) continue;
            if (inner.Value.ValueKind != JsonValueKind.Array) return ScalarToString(inner.Value);
        }
        return null;
    }

    // ================= JSON 通用辅助 =================

    private static JsonElement? FindJsonElement(JsonElement root, string[] names, out string? matchedKey)
    {
        matchedKey = null;
        var queue = new Queue<(JsonElement El, int Depth)>();
        queue.Enqueue((root, 0));
        var visited = 0;
        while (queue.Count > 0 && visited++ < 4000)
        {
            var (el, depth) = queue.Dequeue();
            if (el.ValueKind == JsonValueKind.Object)
            {
                foreach (var name in names)
                {
                    if (!TryGetPropertyIgnoreCase(el, name, out var value)) continue;
                    matchedKey = name;
                    return value;
                }
                if (depth >= 5) continue;
                foreach (var prop in el.EnumerateObject())
                {
                    if (prop.Value.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
                        queue.Enqueue((prop.Value, depth + 1));
                }
            }
            else if (el.ValueKind == JsonValueKind.Array && depth < 5)
            {
                foreach (var item in el.EnumerateArray())
                {
                    if (item.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
                        queue.Enqueue((item, depth + 1));
                }
            }
        }
        return null;
    }

    private static bool HasPropertyNamed(JsonElement root, string name) =>
        root.ValueKind == JsonValueKind.Object && TryGetPropertyIgnoreCase(root, name, out _);

    private static bool TryGetPropertyIgnoreCase(JsonElement obj, string name, out JsonElement value)
    {
        foreach (var prop in obj.EnumerateObject())
        {
            if (!string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase)) continue;
            value = prop.Value;
            return true;
        }
        value = default;
        return false;
    }

    private static JsonElement? GetProp(JsonElement obj, string name)
    {
        if (obj.ValueKind != JsonValueKind.Object) return null;
        return TryGetPropertyIgnoreCase(obj, name, out var value) ? value : null;
    }

    private static string? ScalarToString(JsonElement? element)
    {
        if (element is null) return null;
        var el = element.Value;
        return el.ValueKind switch
        {
            JsonValueKind.String => el.GetString()?.Trim(),
            JsonValueKind.Number => el.GetRawText(),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            JsonValueKind.Object => ExtractModelText(el),
            JsonValueKind.Array => string.Join(" ", el.EnumerateArray()
                .Select(item => ScalarToString(item)).Where(s => !string.IsNullOrWhiteSpace(s))),
            _ => null
        };
    }

    private static string? ExtractModelText(JsonElement? element)
    {
        if (element is null) return null;
        var el = element.Value;
        if (el.ValueKind == JsonValueKind.String) return el.GetString()?.Trim();
        if (el.ValueKind != JsonValueKind.Object) return ScalarToString(el);
        foreach (var key in new[] { "name", "model_name", "model", "title", "value", "checkpoint", "ckpt_name" })
        {
            if (!TryGetPropertyIgnoreCase(el, key, out var inner)) continue;
            var s = ScalarToString(inner);
            if (!string.IsNullOrWhiteSpace(s)) return s;
        }
        return null;
    }

    private static string? ExtractPromptText(JsonElement? element)
    {
        if (element is null) return null;
        var el = element.Value;
        if (el.ValueKind == JsonValueKind.String) return el.GetString()?.Trim();
        if (el.ValueKind == JsonValueKind.Array)
        {
            var parts = new List<string>();
            foreach (var item in el.EnumerateArray())
            {
                var s = item.ValueKind == JsonValueKind.Object
                    ? ExtractPromptText(GetProp(item, "prompt") ?? GetProp(item, "text") ?? GetProp(item, "value"))
                    : ScalarToString(item);
                if (!string.IsNullOrWhiteSpace(s)) parts.Add(s!.Trim());
            }
            return parts.Count > 0 ? string.Join("\n", parts.Distinct()) : null;
        }
        if (el.ValueKind == JsonValueKind.Object)
            return ExtractPromptText(GetProp(el, "prompt") ?? GetProp(el, "text") ?? GetProp(el, "value") ?? GetProp(el, "positive_prompt"));
        return ScalarToString(el);
    }

    // ================= XMP =================

    private static Dictionary<string, string> ParseXmp(string xmp)
    {
        var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var cleaned = xmp.Replace("\0", "");
        var start = cleaned.IndexOf("<x:xmpmeta", StringComparison.OrdinalIgnoreCase);
        if (start < 0) start = cleaned.IndexOf("<rdf:RDF", StringComparison.OrdinalIgnoreCase);
        if (start < 0) start = cleaned.IndexOf('<');
        if (start < 0) return fields;
        var end = cleaned.LastIndexOf("</x:xmpmeta>", StringComparison.OrdinalIgnoreCase);
        if (end > start) end += "</x:xmpmeta>".Length;
        else
        {
            end = cleaned.LastIndexOf("</rdf:RDF>", StringComparison.OrdinalIgnoreCase);
            if (end > start) end += "</rdf:RDF>".Length;
            else end = cleaned.LastIndexOf('>') + 1;
        }
        if (end <= start) return fields;
        var fragment = cleaned[start..end].Trim();
        try
        {
            var doc = XDocument.Parse(fragment, LoadOptions.PreserveWhitespace);
            var wanted = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "parameters", "prompt", "positive_prompt", "negative_prompt", "negative",
                "description", "creatortool", "software", "creator", "headline", "comment", "usercomment",
                "steps", "sampler", "scheduler", "cfg", "cfg_scale", "seed", "size", "model", "resolution"
            };
            foreach (var el in doc.Descendants())
            {
                var local = el.Name.LocalName;
                if (wanted.Contains(local))
                {
                    var text = el.Value.Trim();
                    if (text.Length == 0) continue;
                    // rdf:Description 是容器，跳过其拼接文本，只取其属性或子节点
                    var isRdfContainer = local.Equals("Description", StringComparison.OrdinalIgnoreCase) &&
                                         el.Name.NamespaceName.Contains("rdf-syntax-ns", StringComparison.OrdinalIgnoreCase);
                    if (!isRdfContainer)
                        AddXmpField(fields, local, text);
                }
                foreach (var attr in el.Attributes())
                {
                    var alocal = attr.Name.LocalName;
                    if (wanted.Contains(alocal))
                        AddXmpField(fields, alocal, attr.Value.Trim());
                }
            }
        }
        catch
        {
            // 非标准 XMP，使用简单正则兜底
            foreach (var key in new[] { "parameters", "prompt", "description", "CreatorTool", "software", "UserComment" })
            {
                var m = Regex.Match(cleaned, $@"<[^>]*{Regex.Escape(key)}[^>]*>(?<v>[^<]*)</", RegexOptions.IgnoreCase);
                if (m.Success && !string.IsNullOrWhiteSpace(m.Groups["v"].Value))
                    AddXmpField(fields, key, m.Groups["v"].Value.Trim());
            }
        }
        return fields;
    }

    private static void AddXmpField(Dictionary<string, string> fields, string key, string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return;
        // dc:description 等可能有多个 rdf:li，优先取最长/非空文本
        if (!fields.TryGetValue(key, out var existing))
        {
            fields[key] = value;
        }
        else if (value.Length > existing.Length && !value.Contains("rdf:", StringComparison.OrdinalIgnoreCase))
        {
            fields[key] = value;
        }
    }

    // ================= 二进制图片元数据读取 =================

    private static class ImageMetadataReader
    {
        public static Dictionary<string, string> Read(string fullPath)
        {
            var meta = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            using var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var header = new byte[12];
            var read = stream.Read(header, 0, header.Length);
            if (read < 3) return meta;
            stream.Position = 0;

            if (header.Length >= 8 &&
                header[0] == 0x89 && header[1] == 0x50 && header[2] == 0x4E && header[3] == 0x47)
            {
                ReadPng(stream, meta);
            }
            else if (read >= 12 && header[0] == 'R' && header[1] == 'I' && header[2] == 'F' && header[3] == 'F' &&
                     header[8] == 'W' && header[9] == 'E' && header[10] == 'B' && header[11] == 'P')
            {
                ReadWebp(stream, meta);
            }
            else if (read >= 2 && header[0] == 0xFF && header[1] == 0xD8)
            {
                ReadJpeg(stream, meta);
            }
            return meta;
        }

        private static bool ReadExact(Stream s, byte[] buffer, int count)
        {
            var offset = 0;
            while (offset < count)
            {
                var n = s.Read(buffer, offset, count - offset);
                if (n <= 0) return false;
                offset += n;
            }
            return true;
        }

        // ---- PNG ----
        private static void ReadPng(Stream s, Dictionary<string, string> meta)
        {
            s.Position = 8;
            var lenBuf = new byte[4];
            var typeBuf = new byte[4];
            while (s.Position + 12 <= s.Length)
            {
                if (!ReadExact(s, lenBuf, 4)) break;
                var length = BinaryPrimitives.ReadUInt32BigEndian(lenBuf);
                if (!ReadExact(s, typeBuf, 4)) break;
                var type = Encoding.ASCII.GetString(typeBuf);
                var dataStart = s.Position;
                if (length > int.MaxValue) break;
                if (type == "IEND") break;

                if (type is "tEXt" or "zTXt" or "iTXt")
                {
                    if (length > 16 * 1024 * 1024)
                    {
                        s.Position = Math.Min(s.Length, dataStart + length + 4);
                        continue;
                    }
                    var data = new byte[length];
                    if (!ReadExact(s, data, (int)length)) break;
                    ParsePngTextChunk(type, data, meta);
                }
                else
                {
                    s.Position = Math.Min(s.Length, dataStart + length);
                }
                if (s.Position + 4 <= s.Length) s.Position += 4;
                else break;
            }
        }

        private static void ParsePngTextChunk(string type, byte[] data, Dictionary<string, string> meta)
        {
            var nul = Array.IndexOf(data, (byte)0);
            if (nul <= 0) return;
            var keyword = Encoding.UTF8.GetString(data, 0, nul).Trim();
            if (keyword.Length == 0) return;

            var targetKey = keyword.StartsWith("XML:", StringComparison.OrdinalIgnoreCase) ? "__xmp" : keyword;
            if (type == "tEXt")
            {
                var text = Encoding.UTF8.GetString(data, nul + 1, data.Length - nul - 1);
                PutMeta(meta, targetKey, text);
                return;
            }
            if (type == "zTXt")
            {
                if (nul + 2 > data.Length || data[nul + 1] != 0) return;
                var decompressed = TryDecompressZlib(data.AsSpan(nul + 2).ToArray(), 8 * 1024 * 1024);
                if (decompressed is null) return;
                PutMeta(meta, targetKey, Encoding.UTF8.GetString(decompressed));
                return;
            }
            // iTXt: keyword\0 compressionFlag compressionMethod languageTag\0 translatedKeyword\0 text
            var p = nul + 1;
            if (p + 2 > data.Length) return;
            var flag = data[p];
            // var method = data[p + 1];
            p += 2;
            var langEnd = Array.IndexOf(data, (byte)0, p);
            if (langEnd < 0) return;
            p = langEnd + 1;
            var transEnd = Array.IndexOf(data, (byte)0, p);
            if (transEnd < 0) return;
            p = transEnd + 1;
            var textBytes = data.AsSpan(p).ToArray();
            if (flag == 1)
            {
                var decompressed = TryDecompressZlib(textBytes, 8 * 1024 * 1024);
                if (decompressed is null) return;
                textBytes = decompressed;
            }
            PutMeta(meta, targetKey, Encoding.UTF8.GetString(textBytes));
        }

        private static byte[]? TryDecompressZlib(byte[] compressed, int maxBytes)
        {
            try
            {
                using var input = new MemoryStream(compressed);
                using var zlib = new ZLibStream(input, CompressionMode.Decompress);
                using var output = new MemoryStream();
                var buffer = new byte[81920];
                var total = 0;
                int read;
                while ((read = zlib.Read(buffer, 0, buffer.Length)) > 0)
                {
                    total += read;
                    if (total > maxBytes) return null;
                    output.Write(buffer, 0, read);
                }
                return output.ToArray();
            }
            catch
            {
                return null;
            }
        }

        // ---- WebP ----
        private static void ReadWebp(Stream s, Dictionary<string, string> meta)
        {
            s.Position = 12;
            var hdr = new byte[8];
            while (s.Position + 8 <= s.Length)
            {
                if (!ReadExact(s, hdr, 8)) break;
                var fourcc = Encoding.ASCII.GetString(hdr, 0, 4);
                var size = (long)BinaryPrimitives.ReadUInt32LittleEndian(hdr.AsSpan(4, 4));
                var dataStart = s.Position;
                if (dataStart + size > s.Length) break;

                if (fourcc == "EXIF" && size > 0 && size <= 16 * 1024 * 1024)
                {
                    var data = new byte[size];
                    if (!ReadExact(s, data, (int)size)) break;
                    ParseExifBlock(data, meta);
                }
                else if (fourcc == "XMP " && size > 0 && size <= 16 * 1024 * 1024)
                {
                    var data = new byte[size];
                    if (!ReadExact(s, data, (int)size)) break;
                    PutMeta(meta, "__xmp", Encoding.UTF8.GetString(data));
                }
                s.Position = dataStart + size + (size & 1);
            }
        }

        // ---- JPEG ----
        private static void ReadJpeg(Stream s, Dictionary<string, string> meta)
        {
            s.Position = 2;
            while (true)
            {
                var b = s.ReadByte();
                if (b < 0) break;
                if (b != 0xFF) continue;
                int marker;
                do { marker = s.ReadByte(); } while (marker == 0xFF);
                if (marker < 0) break;
                if (marker == 0xD9 || marker == 0xDA) break; // EOI / SOS
                if (marker is >= 0xD0 and <= 0xD8 or 0x01) continue;

                var hi = s.ReadByte();
                var lo = s.ReadByte();
                if (hi < 0 || lo < 0) break;
                var len = (hi << 8) | lo;
                if (len < 2) break;
                var payloadLen = len - 2;

                if (marker is 0xE1 or 0xFE) // APP1 / COM
                {
                    if (payloadLen > 16 * 1024 * 1024)
                    {
                        s.Position = Math.Min(s.Length, s.Position + payloadLen);
                        continue;
                    }
                    var payload = new byte[payloadLen];
                    if (!ReadExact(s, payload, payloadLen)) break;

                    if (marker == 0xFE)
                    {
                        var text = Encoding.UTF8.GetString(payload).Trim('\0', ' ', '\r', '\n');
                        if (text.Length > 0) PutMeta(meta, "Comment", text);
                        continue;
                    }

                    if (payload.Length >= 6 && payload[0] == 'E' && payload[1] == 'x' && payload[2] == 'i' &&
                        payload[3] == 'f' && payload[4] == 0 && payload[5] == 0)
                    {
                        ParseExifBlock(payload, meta);
                    }
                    else
                    {
                        var head = Encoding.ASCII.GetString(payload, 0, Math.Min(payload.Length, 40));
                        if (head.Contains("http://ns.adobe.com/xap/1.0/", StringComparison.OrdinalIgnoreCase))
                        {
                            var nulPos = Array.IndexOf(payload, (byte)0);
                            var start = nulPos >= 0 ? nulPos + 1 : 0;
                            var xmp = Encoding.UTF8.GetString(payload, start, payload.Length - start);
                            PutMeta(meta, "__xmp", xmp);
                        }
                    }
                }
                else
                {
                    s.Position = Math.Min(s.Length, s.Position + payloadLen);
                }
            }
        }

        // ---- EXIF / TIFF ----
        private static void ParseExifBlock(byte[] data, Dictionary<string, string> meta)
        {
            var start = 0;
            if (data.Length >= 6 && data[0] == 'E' && data[1] == 'x' && data[2] == 'i' && data[3] == 'f' &&
                data[4] == 0 && data[5] == 0)
                start = 6;
            if (start + 8 > data.Length) return;
            var little = data[start] == 'I' && data[start + 1] == 'I';
            if (!little && !(data[start] == 'M' && data[start + 1] == 'M')) return;
            var magic = ReadU16(data, start + 2, little);
            if (magic != 42) return;
            var ifd0 = ReadU32(data, start + 4, little);
            ParseIfd(data, start, (int)ifd0, little, meta, 0);
        }

        private static void ParseIfd(byte[] data, int tiffStart, int ifdOffset, bool little,
            Dictionary<string, string> meta, int depth)
        {
            if (depth > 4) return;
            var pos = tiffStart + ifdOffset;
            if (pos < 0 || pos + 2 > data.Length) return;
            var count = ReadU16(data, pos, little);
            pos += 2;
            for (var i = 0; i < count; i++)
            {
                var entry = pos + i * 12;
                if (entry + 12 > data.Length) break;
                var tag = ReadU16(data, entry, little);
                var type = ReadU16(data, entry + 2, little);
                var valueCount = ReadU32(data, entry + 4, little);
                var valueField = entry + 8;
                try
                {
                    switch (tag)
                    {
                        case 0x8769: // Exif IFD pointer
                        {
                            var off = ReadU32(data, valueField, little);
                            ParseIfd(data, tiffStart, (int)off, little, meta, depth + 1);
                            break;
                        }
                        case 0x010E:
                        {
                            var str = DecodeExifString(ReadExifTagBytes(data, tiffStart, type, valueCount, valueField, little));
                            PutMeta(meta, "ImageDescription", str);
                            break;
                        }
                        case 0x0131:
                        {
                            var str = DecodeExifString(ReadExifTagBytes(data, tiffStart, type, valueCount, valueField, little));
                            PutMeta(meta, "Software", str);
                            break;
                        }
                        case 0x013B:
                            PutMeta(meta, "Artist", DecodeExifString(ReadExifTagBytes(data, tiffStart, type, valueCount, valueField, little)));
                            break;
                        case 0x8298:
                            PutMeta(meta, "Copyright", DecodeExifString(ReadExifTagBytes(data, tiffStart, type, valueCount, valueField, little)));
                            break;
                        case 0x02BC: // XMP packet
                        {
                            var bytes = ReadExifTagBytes(data, tiffStart, type, valueCount, valueField, little);
                            if (bytes is not null) PutMeta(meta, "__xmp", Encoding.UTF8.GetString(bytes).Trim('\0'));
                            break;
                        }
                        case 0x9286: // UserComment
                        {
                            var bytes = ReadExifTagBytes(data, tiffStart, type, valueCount, valueField, little);
                            if (bytes is not null)
                            {
                                var str = DecodeUserComment(bytes);
                                PutMeta(meta, "UserComment", str);
                            }
                            break;
                        }
                        case 0x9C9C: // XPComment (UTF-16LE)
                        {
                            var bytes = ReadExifTagBytes(data, tiffStart, type, valueCount, valueField, little);
                            if (bytes is not null)
                            {
                                var str = Encoding.Unicode.GetString(bytes).Trim('\0', ' ', '\r', '\n');
                                PutMeta(meta, "Comment", str);
                            }
                            break;
                        }
                    }
                }
                catch
                {
                    // 单个 EXIF 项解析失败不影响其他项
                }
            }
        }

        private static ushort ReadU16(byte[] data, int pos, bool little)
        {
            if (pos < 0 || pos + 2 > data.Length) return 0;
            var span = data.AsSpan(pos, 2);
            return little ? BinaryPrimitives.ReadUInt16LittleEndian(span) : BinaryPrimitives.ReadUInt16BigEndian(span);
        }

        private static uint ReadU32(byte[] data, int pos, bool little)
        {
            if (pos < 0 || pos + 4 > data.Length) return 0;
            var span = data.AsSpan(pos, 4);
            return little ? BinaryPrimitives.ReadUInt32LittleEndian(span) : BinaryPrimitives.ReadUInt32BigEndian(span);
        }

        private static byte[]? ReadExifTagBytes(byte[] data, int tiffStart, ushort type, uint count, int valueField, bool little)
        {
            if (count == 0) return null;
            var unit = type switch
            {
                1 => 1, 2 => 1, 3 => 2, 4 => 4, 5 => 8, 6 => 1, 7 => 1, 8 => 2,
                9 => 4, 10 => 8, 11 => 4, 12 => 8, _ => 1
            };
            var total = (long)unit * count;
            if (total <= 0 || total > 16 * 1024 * 1024) return null;
            if (total <= 4) return data.AsSpan(valueField, (int)total).ToArray();
            var offset = ReadU32(data, valueField, little);
            var pos = tiffStart + (long)offset;
            if (pos < 0 || pos + total > data.Length) return null;
            return data.AsSpan((int)pos, (int)total).ToArray();
        }

        private static string DecodeExifString(byte[]? bytes)
        {
            if (bytes is null || bytes.Length == 0) return "";
            var text = Encoding.UTF8.GetString(bytes);
            var nul = text.IndexOf('\0');
            if (nul >= 0) text = text[..nul];
            return text.Trim();
        }

        private static string DecodeUserComment(byte[] bytes)
        {
            if (bytes.Length >= 8)
            {
                var prefix = Encoding.ASCII.GetString(bytes, 0, 8);
                if (prefix.StartsWith("ASCII", StringComparison.OrdinalIgnoreCase))
                    return DecodeExifString(bytes[8..]);
                if (prefix.StartsWith("UNICODE", StringComparison.OrdinalIgnoreCase))
                {
                    var payload = bytes[8..];
                    if (payload.Length >= 2 && payload[0] == 0xFF && payload[1] == 0xFE)
                        return Encoding.Unicode.GetString(payload, 2, payload.Length - 2).Trim('\0').Trim();
                    if (payload.Length >= 2 && payload[0] == 0xFE && payload[1] == 0xFF)
                        return Encoding.BigEndianUnicode.GetString(payload, 2, payload.Length - 2).Trim('\0').Trim();
                    return Encoding.Unicode.GetString(payload).Trim('\0').Trim();
                }
                if (prefix.StartsWith("JIS", StringComparison.OrdinalIgnoreCase))
                    return DecodeExifString(bytes[8..]);
            }
            return DecodeExifString(bytes);
        }

        private static void PutMeta(Dictionary<string, string> meta, string key, string? value)
        {
            if (string.IsNullOrWhiteSpace(value)) return;
            var cleaned = value.Trim().Trim('\0').Trim();
            if (cleaned.Length == 0) return;
            if (!meta.TryGetValue(key, out var existing) || cleaned.Length > existing.Length)
                meta[key] = cleaned;
        }
    }

    // ================= 通用辅助 =================

    private static string? GetValue(Dictionary<string, string> dict, string key) =>
        dict.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value) ? value : null;

    private static string? FirstNonEmpty(Dictionary<string, string> dict, params string[] keys)
    {
        foreach (var key in keys)
        {
            var v = GetValue(dict, key);
            if (!string.IsNullOrWhiteSpace(v)) return v;
        }
        return null;
    }

    private static string? GuessProviderFromSoftware(string? software)
    {
        if (string.IsNullOrWhiteSpace(software)) return null;
        var lower = software.ToLowerInvariant();
        if (lower.Contains("forge")) return "Stable Diffusion WebUI Forge";
        if (lower.Contains("sd.next")) return "SD.Next";
        if (lower.Contains("comfyui")) return "ComfyUI";
        if (lower.Contains("novelai")) return "NovelAI";
        if (lower.Contains("fooocus")) return "Fooocus";
        if (lower.Contains("invokeai")) return "InvokeAI";
        if (lower.Contains("draw things")) return "Draw Things";
        if (lower.Contains("automatic1111") || lower.Contains("stable diffusion") || lower.Contains("sd webui") || lower.Contains("sd-webui"))
            return "Stable Diffusion WebUI";
        foreach (var hint in KnownAiSoftwareHints)
        {
            if (lower.Contains(hint)) return software.Trim();
        }
        return null;
    }
}
