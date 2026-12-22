using System.IO;
using System.Windows;
using System.Windows.Controls;
using AssetManager.Core;
using Microsoft.Win32;

namespace AssetManager.App;

public partial class SettingsWindow : Window
{
    private readonly AssetLibrary? _library;
    private readonly string _rootPath;
    private readonly string? _mcpPath;
    private readonly string? _cliPath;

    public string SelectedThemeValue { get; private set; } = "system";
    public bool OpenMediaInApp { get; private set; } = true;
    public string SelectedThumbnailSizeValue { get; private set; } = "medium";
    public string SelectedImportConflictValue { get; private set; } = "keepboth";
    public string FontPreviewText { get; private set; } = ThumbnailService.DefaultFontPreviewText;
    public LlmSettings LlmSettings { get; private set; } = new();
    public bool BrowserCaptureEnabled { get; private set; } = true;
    public int BrowserCapturePort { get; private set; } = 52719;
    public string BrowserCaptureFolder { get; private set; } = "浏览器采集";
    private readonly string? _browserExtensionDir;

    public SettingsWindow(AppConfig config, AssetLibrary? library, string rootPath)
    {
        InitializeComponent();
        _library = library;
        _rootPath = rootPath;
        SourceInitialized += (_, _) => ThemeManager.SetWindowDarkTitleBar(this);

        CmbTheme.SelectedIndex = ThemeManager.Parse(config.Theme) switch
        {
            AppThemeMode.Light => 1,
            AppThemeMode.Dark => 2,
            _ => 0
        };
        ChkOpenInApp.IsChecked = config.OpenMediaInApp;
        CmbThumbSize.SelectedIndex = (config.ThumbnailSize ?? "medium").ToLowerInvariant() switch
        {
            "small" => 0,
            "large" => 2,
            _ => 1
        };
        CmbImportConflict.SelectedIndex = (config.ImportConflict ?? "keepboth").ToLowerInvariant() switch
        {
            "overwrite" => 1,
            "skip" => 2,
            _ => 0
        };

        TxtFontPreview.Text = string.IsNullOrWhiteSpace(config.FontPreviewText)
            ? ThumbnailService.DefaultFontPreviewText
            : config.FontPreviewText;

        var llm = config.Llm ?? new LlmSettings();
        CmbLlmMode.SelectedIndex = (llm.Mode ?? "off").Trim().ToLowerInvariant() switch
        {
            "online" => 1,
            "local" => 2,
            _ => 0
        };
        TxtOnlineLlmUrl.Text = llm.OnlineBaseUrl ?? "";
        PwdOnlineLlmKey.Password = llm.OnlineApiKey ?? "";
        TxtOnlineLlmModel.Text = llm.OnlineModel ?? "";
        TxtLocalLlmUrl.Text = llm.LocalBaseUrl ?? "";
        PwdLocalLlmKey.Password = llm.LocalApiKey ?? "";
        TxtLocalLlmModel.Text = llm.LocalModel ?? "";
        ChkOnlineVision.IsChecked = llm.OnlineVision ?? llm.SendImages;
        ChkLocalVision.IsChecked = llm.LocalVision ?? llm.SendImages;
        ChkOnlineReasoning.IsChecked = llm.OnlineReasoning ?? false;
        ChkLocalReasoning.IsChecked = llm.LocalReasoning ?? false;
        TxtOnlineContext.Text = Math.Max(0, llm.OnlineContextTokens ?? 0).ToString();
        TxtLocalContext.Text = Math.Max(0, llm.LocalContextTokens ?? 0).ToString();
        CmbOnlineReasoningEffort.SelectedIndex = EffortIndex(llm.OnlineReasoningEffort);
        CmbLocalReasoningEffort.SelectedIndex = EffortIndex(llm.LocalReasoningEffort);
        CmbOnlineReasoningEffort.IsEnabled = ChkOnlineReasoning.IsChecked == true;
        CmbLocalReasoningEffort.IsEnabled = ChkLocalReasoning.IsChecked == true;
        CmbOnlineModels.Visibility = Visibility.Collapsed;
        CmbLocalModels.Visibility = Visibility.Collapsed;

        ChkBrowserCapture.IsChecked = config.BrowserCaptureEnabled;
        TxtBrowserPort.Text = (config.BrowserCapturePort > 0 ? config.BrowserCapturePort : 52719).ToString();
        TxtBrowserFolder.Text = string.IsNullOrWhiteSpace(config.BrowserCaptureFolder)
            ? "浏览器采集"
            : config.BrowserCaptureFolder.Trim();
        _browserExtensionDir = AgentInfo.FindBrowserExtensionDirectory();
        TxtBrowserExtensionPath.Text = _browserExtensionDir ?? "未找到 browser-extension 目录，请确认已包含扩展文件（browser-extension/manifest.json）。";
        BtnOpenBrowserExtensionDir.IsEnabled = _browserExtensionDir is not null;
        BtnCopyBrowserExtensionHint.IsEnabled = _browserExtensionDir is not null;

        TxtLibraryPath.Text = string.IsNullOrWhiteSpace(rootPath) ? "（尚未选择库根目录）" : rootPath;
        BtnRescan.IsEnabled = library is not null;
        BtnClearThumbs.IsEnabled = library is not null;
        BtnExportMeta.IsEnabled = library is not null;
        BtnImportMeta.IsEnabled = library is not null;

        _mcpPath = AgentInfo.FindMcpExecutable();
        _cliPath = AgentInfo.FindCliExecutable();
        TxtMcpPath.Text = _mcpPath ?? $"{AgentInfo.McpExeName}（未找到，请先发布或编译 MCP 项目）";
        TxtCliPath.Text = _cliPath ?? $"{AgentInfo.CliExeName}（未找到，请先发布或编译 CLI 项目）";
        TxtAgentDescription.Text = AgentInfo.BuildDescription(_rootPath, _mcpPath, _cliPath);
    }

    private void BtnCopyAgentInfo_Click(object sender, RoutedEventArgs e)
    {
        CopyText(TxtAgentDescription.Text, "已复制 Agent 连接说明，可直接粘贴给 Agent。");
    }

    private void BtnCopyMcpConfig_Click(object sender, RoutedEventArgs e)
    {
        var json = AgentInfo.BuildMcpConfig(_rootPath, _mcpPath);
        CopyText(json, "已复制 MCP 配置 JSON。");
    }

    private void CopyText(string text, string successMessage)
    {
        try
        {
            Clipboard.SetDataObject(text, true);
            TxtAgentCopyStatus.Text = successMessage;
        }
        catch (Exception ex)
        {
            TxtAgentCopyStatus.Text = "复制失败：" + ex.Message;
        }
    }

    private void BtnOk_Click(object sender, RoutedEventArgs e)
    {
        SelectedThemeValue = CmbTheme.SelectedIndex switch
        {
            1 => "light",
            2 => "dark",
            _ => "system"
        };
        OpenMediaInApp = ChkOpenInApp.IsChecked == true;
        SelectedThumbnailSizeValue = CmbThumbSize.SelectedIndex switch
        {
            0 => "small",
            2 => "large",
            _ => "medium"
        };
        SelectedImportConflictValue = CmbImportConflict.SelectedIndex switch
        {
            1 => "overwrite",
            2 => "skip",
            _ => "keepboth"
        };
        FontPreviewText = string.IsNullOrWhiteSpace(TxtFontPreview.Text)
            ? ThumbnailService.DefaultFontPreviewText
            : TxtFontPreview.Text.Trim();
        if (!TryParseContext(TxtOnlineContext.Text, out _) || !TryParseContext(TxtLocalContext.Text, out _))
        {
            MessageBox.Show(this, "上下文长度必须是非负整数（单位 tokens），例如 8192、32768；0 表示使用模型默认。",
                "大模型 API 设置", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (!int.TryParse(TxtBrowserPort.Text.Trim(), out var browserPort) || browserPort < 1 || browserPort > 65535)
        {
            MessageBox.Show(this, "浏览器采集端口必须是 1-65535 之间的整数（默认 52719）。",
                "浏览器图片采集", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        BrowserCaptureEnabled = ChkBrowserCapture.IsChecked == true;
        BrowserCapturePort = browserPort;
        BrowserCaptureFolder = string.IsNullOrWhiteSpace(TxtBrowserFolder.Text)
            ? "浏览器采集"
            : TxtBrowserFolder.Text.Trim();
        LlmSettings = ReadLlmSettings();
        DialogResult = true;
    }

    private void BtnOpenBrowserExtensionDir_Click(object sender, RoutedEventArgs e)
    {
        if (_browserExtensionDir is null)
        {
            TxtBrowserCopyStatus.Text = "未找到扩展目录";
            return;
        }
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", $"\"{_browserExtensionDir}\"")
            {
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            TxtBrowserCopyStatus.Text = "打开目录失败：" + ex.Message;
        }
    }

    private void BtnCopyBrowserExtensionHint_Click(object sender, RoutedEventArgs e)
    {
        if (_browserExtensionDir is null)
        {
            TxtBrowserCopyStatus.Text = "未找到扩展目录";
            return;
        }
        var port = TxtBrowserPort.Text.Trim();
        var hint =
            $"【资产管理器 · 浏览器图片采集插件安装说明】\n" +
            $"1. 保持资产管理器已打开，并在“设置 → 浏览器图片采集插件”中启用服务（端口：{port}）。\n" +
            $"2. 在 Chrome / Edge 地址栏打开扩展管理页（chrome://extensions 或 edge://extensions），开启“开发者模式”。\n" +
            $"3. 点击“加载已解压的扩展程序”，选择目录：\n{_browserExtensionDir}\n" +
            $"4. 安装后点击工具栏中的扩展图标，确认显示“已连接”，点击“扫描当前页面图片”后勾选要采集的图片，再点击“采集选中的图片”；也可右键图片单张采集，或在页面空白处右键打开筛选采集面板。\n" +
            $"   扩展设置里可开启“Alt + 右键直接采集图片（穿透背景 / 遮罩）”：按住 Alt 在网页图片上点右键即可直接采集，无需弹出菜单；普通元素右键菜单也可选择“智能采集此处的图片（穿透遮罩）”。\n" +
            $"5. 无法直接获取图片的网页，可使用弹窗里的“截取当前可见画面”或“框选页面区域截图”；页面空白处右键也有“框选区域截图到资产管理器”。\n" +
            $"6. 如果修改了端口，请同步修改扩展弹窗中的端口。";
        try
        {
            Clipboard.SetDataObject(hint, true);
            TxtBrowserCopyStatus.Text = "已复制浏览器扩展安装说明";
        }
        catch (Exception ex)
        {
            TxtBrowserCopyStatus.Text = "复制失败：" + ex.Message;
        }
    }

    private void CmbLlmMode_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (TxtLlmStatus is not null) TxtLlmStatus.Text = "";
    }

    private static int EffortIndex(string? effort) =>
        LlmSettings.NormalizeReasoningEffort(effort) switch
        {
            "low" => 0,
            "high" => 2,
            _ => 1
        };

    private static string EffortValue(int index) => index switch
    {
        0 => "low",
        2 => "high",
        _ => "medium"
    };

    private static bool TryParseContext(string? text, out int? value)
    {
        value = null;
        if (string.IsNullOrWhiteSpace(text)) return true;
        if (!int.TryParse(text.Trim(), out var parsed) || parsed < 0) return false;
        if (parsed > 0) value = parsed;
        return true;
    }

    private static int? ParseContextOrNull(string? text) =>
        TryParseContext(text, out var value) ? value : null;

    private LlmSettings ReadLlmSettings()
    {
        var onlineVision = ChkOnlineVision.IsChecked == true;
        var localVision = ChkLocalVision.IsChecked == true;
        return new LlmSettings
        {
            Mode = CmbLlmMode.SelectedIndex switch
            {
                1 => "online",
                2 => "local",
                _ => "off"
            },
            OnlineBaseUrl = TxtOnlineLlmUrl.Text.Trim(),
            OnlineApiKey = PwdOnlineLlmKey.Password.Trim(),
            OnlineModel = TxtOnlineLlmModel.Text.Trim(),
            LocalBaseUrl = TxtLocalLlmUrl.Text.Trim(),
            LocalApiKey = PwdLocalLlmKey.Password.Trim(),
            LocalModel = TxtLocalLlmModel.Text.Trim(),
            SendImages = onlineVision || localVision,
            OnlineVision = onlineVision,
            LocalVision = localVision,
            OnlineReasoning = ChkOnlineReasoning.IsChecked == true,
            LocalReasoning = ChkLocalReasoning.IsChecked == true,
            OnlineContextTokens = ParseContextOrNull(TxtOnlineContext.Text),
            LocalContextTokens = ParseContextOrNull(TxtLocalContext.Text),
            OnlineReasoningEffort = EffortValue(CmbOnlineReasoningEffort.SelectedIndex),
            LocalReasoningEffort = EffortValue(CmbLocalReasoningEffort.SelectedIndex)
        };
    }

    private void ChkOnlineReasoning_Changed(object sender, RoutedEventArgs e)
    {
        if (CmbOnlineReasoningEffort is not null)
            CmbOnlineReasoningEffort.IsEnabled = ChkOnlineReasoning.IsChecked == true;
    }

    private void ChkLocalReasoning_Changed(object sender, RoutedEventArgs e)
    {
        if (CmbLocalReasoningEffort is not null)
            CmbLocalReasoningEffort.IsEnabled = ChkLocalReasoning.IsChecked == true;
    }

    private async void BtnFetchOnlineModels_Click(object sender, RoutedEventArgs e) => await FetchModelsAsync(true);
    private async void BtnFetchLocalModels_Click(object sender, RoutedEventArgs e) => await FetchModelsAsync(false);

    private async Task FetchModelsAsync(bool online)
    {
        var url = (online ? TxtOnlineLlmUrl.Text : TxtLocalLlmUrl.Text).Trim();
        var apiKey = (online ? PwdOnlineLlmKey.Password : PwdLocalLlmKey.Password).Trim();
        var modelBox = online ? TxtOnlineLlmModel : TxtLocalLlmModel;
        var combo = online ? CmbOnlineModels : CmbLocalModels;
        var button = online ? BtnFetchOnlineModels : BtnFetchLocalModels;
        var label = online ? "在线" : "本地";
        if (url.Length == 0)
        {
            TxtLlmStatus.Text = $"请先填写{label}接口地址，再获取模型列表。";
            return;
        }

        button.IsEnabled = false;
        TxtLlmStatus.Text = $"正在从 {url} 获取{label}模型列表…";
        try
        {
            var connection = new LlmConnection
            {
                Mode = online ? "online" : "local",
                BaseUrl = url,
                ApiKey = apiKey,
                Model = ""
            };
            var response = await LlmService.FetchModelsAsync(connection);
            if (!response.Success)
            {
                TxtLlmStatus.Text = "获取模型失败：" + response.Error;
                return;
            }

            combo.Items.Clear();
            var current = modelBox.Text.Trim();
            ComboBoxItem? matched = null;
            foreach (var model in response.Models)
            {
                var item = new ComboBoxItem { Content = model, ToolTip = model };
                combo.Items.Add(item);
                if (model.Equals(current, StringComparison.OrdinalIgnoreCase)) matched = item;
            }
            combo.Visibility = Visibility.Visible;
            combo.SelectedIndex = -1;
            if (matched is not null) combo.SelectedItem = matched;
            TxtLlmStatus.Text = $"已获取 {response.Models.Count} 个{label}模型，请在下方下拉框选择（也可继续手动输入）。";
        }
        catch (Exception ex)
        {
            TxtLlmStatus.Text = "获取模型失败：" + ex.Message;
        }
        finally
        {
            button.IsEnabled = true;
        }
    }

    private void CmbOnlineModels_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (CmbOnlineModels.SelectedItem is ComboBoxItem { Content: string model } && !string.IsNullOrWhiteSpace(model))
            TxtOnlineLlmModel.Text = model;
    }

    private void CmbLocalModels_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (CmbLocalModels.SelectedItem is ComboBoxItem { Content: string model } && !string.IsNullOrWhiteSpace(model))
            TxtLocalLlmModel.Text = model;
    }

    private async void BtnTestLlm_Click(object sender, RoutedEventArgs e)
    {
        var settings = ReadLlmSettings();
        var connection = settings.CreateConnection();
        if (connection is null)
        {
            TxtLlmStatus.Text = CmbLlmMode.SelectedIndex == 0
                ? "请先选择“在线大模型 API”或“本地模型 API”。"
                : "请填写接口地址和模型名称后再测试连接。";
            return;
        }

        BtnTestLlm.IsEnabled = false;
        TxtLlmStatus.Text = $"正在连接 {connection.BaseUrl}（{connection.Model}）…";
        try
        {
            var response = await LlmService.TestConnectionAsync(connection);
            TxtLlmStatus.Text = response.Success
                ? $"连接成功，模型回复：{response.Content}"
                : "连接失败：" + response.Error;
        }
        catch (Exception ex)
        {
            TxtLlmStatus.Text = "连接失败：" + ex.Message;
        }
        finally
        {
            BtnTestLlm.IsEnabled = true;
        }
    }

    private void BtnCancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
    }

    private async void BtnRescan_Click(object sender, RoutedEventArgs e)
    {
        if (_library is null) return;
        BtnRescan.IsEnabled = false;
        BtnClearThumbs.IsEnabled = false;
        TxtSettingsStatus.Text = "正在扫描库…";
        try
        {
            var result = await Task.Run(() => _library.SyncNow());
            TxtSettingsStatus.Text = result.Message;
        }
        catch (Exception ex)
        {
            TxtSettingsStatus.Text = "扫描失败：" + ex.Message;
        }
        finally
        {
            BtnRescan.IsEnabled = true;
            BtnClearThumbs.IsEnabled = true;
        }
    }

    private async void BtnExportMeta_Click(object sender, RoutedEventArgs e)
    {
        if (_library is null) return;
        var dialog = new SaveFileDialog
        {
            Title = "导出元数据备份",
            Filter = "JSON 备份 (*.json)|*.json|所有文件 (*.*)|*.*",
            FileName = $"assetmanager-metadata-{DateTime.Now:yyyyMMdd}.json"
        };
        if (dialog.ShowDialog(this) != true) return;
        TxtMetaStatus.Text = "正在导出…";
        try
        {
            var file = dialog.FileName;
            var result = await Task.Run(() => _library.ExportMetadata(file));
            TxtMetaStatus.Text = result.Success ? result.Message + "：" + file : result.Message;
        }
        catch (Exception ex)
        {
            TxtMetaStatus.Text = "导出失败：" + ex.Message;
        }
    }

    private async void BtnImportMeta_Click(object sender, RoutedEventArgs e)
    {
        if (_library is null) return;
        var dialog = new OpenFileDialog
        {
            Title = "选择元数据备份文件",
            Filter = "JSON 备份 (*.json)|*.json|所有文件 (*.*)|*.*",
            CheckFileExists = true
        };
        if (dialog.ShowDialog(this) != true) return;

        var choice = MessageBox.Show(this,
            "选择恢复方式：\n\n“是”：合并模式 —— 保留已有备注 / 评分，仅补充缺失的标签；\n“否”：覆盖模式 —— 用备份中的备注 / 评分 / 标签覆盖同路径记录。",
            "从备份恢复元数据", MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
        if (choice == MessageBoxResult.Cancel) return;
        var merge = choice == MessageBoxResult.Yes;

        TxtMetaStatus.Text = "正在恢复…";
        try
        {
            var file = dialog.FileName;
            var result = await Task.Run(() => _library.ImportMetadata(file, merge));
            TxtMetaStatus.Text = result.Message;
        }
        catch (Exception ex)
        {
            TxtMetaStatus.Text = "恢复失败：" + ex.Message;
        }
    }

    private void BtnClearThumbs_Click(object sender, RoutedEventArgs e)
    {
        if (_library is null) return;
        try
        {
            var dir = _library.Paths.ThumbsDir;
            var count = 0;
            if (Directory.Exists(dir))
            {
                foreach (var file in Directory.EnumerateFiles(dir))
                {
                    try
                    {
                        File.Delete(file);
                        count++;
                    }
                    catch
                    {
                        // 单个缓存文件被占用时跳过
                    }
                }
            }
            TxtSettingsStatus.Text = $"已清理 {count} 个缩略图缓存文件，下次浏览时会自动重新生成。";
        }
        catch (Exception ex)
        {
            TxtSettingsStatus.Text = "清理失败：" + ex.Message;
        }
    }
}
