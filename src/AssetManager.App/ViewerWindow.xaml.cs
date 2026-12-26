using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using AssetManager.Core;
using Windows.Data.Pdf;
using Windows.Storage;
using Windows.Storage.Streams;

namespace AssetManager.App;

/// <summary>软件内的大图 / 视频查看窗口。</summary>
public partial class ViewerWindow : Window
{
    private readonly AssetLibrary _library;
    private readonly List<AssetItem> _media;
    private readonly DispatcherTimer _timer;
    private readonly DispatcherTimer _slideshowTimer;
    private readonly List<Button> _viewerStarButtons = new();
    private static readonly SolidColorBrush StarBrush = new(Color.FromRgb(255, 209, 102));
    private readonly List<FilmItem> _filmItems = new();
    private bool _suppressFilmSelection;
    private CancellationTokenSource? _filmCts;
    private bool _compareOn;
    private bool _compareOverlay;
    private int _compareTargetIndex = -1;
    private int _compareVersion;
    private int _index;
    private int _loadVersion;
    private bool _isVideo;
    private bool _hasVideoSource;
    private bool _isPlaying;
    private bool _seeking;
    private double _scale = 1;
    private int _rotation;
    private bool _dragging;
    private Point _dragStart;
    private bool _slideshowOn;
    private bool _fullscreen;
    private bool _infoVisible;
    private AiGenerationInfo? _currentAiInfo;
    private bool _isAudio;
    private string _currentTextCopy = "";
    private bool _suppressFontSampleChange;
    private FontFamily? _currentFontFamily = null;
    private readonly ObservableCollection<PdfPageItemViewModel> _pdfPages = new();
    private PdfDocument? _pdfDocument;
    private int _pdfVersion;
    private int _pdfCurrentPage;
    private double _pdfZoom = 1.0;
    private double _pdfBaseWidth = 800;
    private readonly Dictionary<int, BitmapSource> _pdfImageCache = new();
    private readonly SemaphoreSlim _pdfRenderSemaphore = new(2, 2);
    private const int PdfCacheLimit = 24;
    private WindowStyle _savedStyle;
    private ResizeMode _savedResizeMode;
    private WindowState _savedState;

    public ViewerWindow(AssetLibrary library, IReadOnlyList<AssetItem> media, string startRelativePath)
    {
        InitializeComponent();
        _library = library;
        _media = media.ToList();
        _index = _media.FindIndex(m => m.RelativePath.Equals(startRelativePath, StringComparison.OrdinalIgnoreCase));
        if (_index < 0) _index = 0;

        _filmItems.AddRange(_media.Select(m => new FilmItem(m)));
        FilmStrip.ItemsSource = _filmItems;
        FilmstripBar.Visibility = _media.Count > 1 ? Visibility.Visible : Visibility.Collapsed;

        SourceInitialized += (_, _) => ThemeManager.SetWindowDarkTitleBar(this);
        PdfPagesList.ItemsSource = _pdfPages;
        BuildViewerStars();

        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        _timer.Tick += (_, _) => UpdateVideoProgress();

        _slideshowTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        _slideshowTimer.Tick += (_, _) =>
        {
            if (_slideshowOn && !_isVideo && _media.Count > 1) Next();
        };

        Loaded += (_, _) =>
        {
            LoadCurrent();
            LoadFilmstripThumbnails();
        };
        Closed += (_, _) =>
        {
            _timer.Stop();
            _slideshowTimer.Stop();
            try { _filmCts?.Cancel(); } catch { }
            try
            {
                Player.Stop();
                Player.Close();
            }
            catch
            {
                // 忽略关闭播放器时的异常
            }
            _pdfVersion++;
            _pdfDocument = null;
            _pdfPages.Clear();
            _pdfImageCache.Clear();
            ImageView.Source = null;
        };
    }

    private void BuildViewerStars()
    {
        ViewerRatingPanel.Children.Clear();
        _viewerStarButtons.Clear();
        var style = (Style)FindResource("ViewerButton");
        for (var i = 1; i <= 5; i++)
        {
            var value = i;
            var button = new Button
            {
                Content = "☆",
                Width = 24,
                Padding = new Thickness(0),
                Margin = new Thickness(0, 0, 1, 0),
                FontSize = 15,
                Style = style,
                Foreground = StarBrush,
                Focusable = false,
                ToolTip = $"{value} 星（再点一次清除）"
            };
            button.Click += async (_, _) => await SaveViewerRatingAsync(value);
            _viewerStarButtons.Add(button);
            ViewerRatingPanel.Children.Add(button);
        }
    }

    private void UpdateViewerStars(int rating)
    {
        for (var i = 0; i < _viewerStarButtons.Count; i++)
        {
            var active = i < rating;
            _viewerStarButtons[i].Content = active ? "★" : "☆";
            _viewerStarButtons[i].Opacity = active ? 1 : 0.72;
        }
    }

    private async Task SaveViewerRatingAsync(int star)
    {
        if (_media.Count == 0) return;
        var item = _media[_index];
        try
        {
            var current = _library.GetMetadata(item.RelativePath);
            var newRating = star == current.Rating ? 0 : star;
            var meta = await Task.Run(() => _library.SaveMetadata(item.RelativePath, current.Tags, current.Note, newRating, "ui"));
            var updated = item with { Tags = meta.Tags, Note = meta.Note, Rating = meta.Rating };
            _media[_index] = updated;
            UpdateViewerStars(updated.Rating);
            if (_infoVisible) _ = RefreshInfoAsync(updated, _loadVersion);
        }
        catch (Exception ex)
        {
            ShowError("保存评分失败：" + ex.Message);
        }
    }

    private void LoadCurrent()
    {
        if (_media.Count == 0)
        {
            Close();
            return;
        }

        if (_index < 0) _index = 0;
        if (_index >= _media.Count) _index = _media.Count - 1;
        if (_compareOn) ExitCompare();

        var item = _media[_index];
        UpdateFilmstripSelection();
        var version = ++_loadVersion;
        _currentAiInfo = null;
        BtnCopyPrompt.Visibility = Visibility.Collapsed;

        Title = item.Name + " - 查看";
        TxtViewerTitle.Text = item.Name;
        TxtViewerCounter.Text = _media.Count > 1 ? $"{_index + 1} / {_media.Count}" : "";
        BtnPrev.IsEnabled = _media.Count > 1;
        BtnNext.IsEnabled = _media.Count > 1;

        ResetImageTransform();
        ErrorPanel.Visibility = Visibility.Collapsed;
        TxtViewerError.Text = "";
        TxtViewerHint.Visibility = Visibility.Collapsed;
        ImageView.Source = null;
        ImageView.Visibility = Visibility.Collapsed;
        VideoHost.Visibility = Visibility.Collapsed;
        VideoControls.Visibility = Visibility.Collapsed;
        AudioHost.Visibility = Visibility.Collapsed;
        TextHost.Visibility = Visibility.Collapsed;
        FontHost.Visibility = Visibility.Collapsed;
        PdfHost.Visibility = Visibility.Collapsed;
        InfoHost.Visibility = Visibility.Collapsed;
        TextLinesList.ItemsSource = null;
        _currentTextCopy = "";
        _currentFontFamily = null;
        _pdfVersion++;
        _pdfDocument = null;
        _pdfPages.Clear();
        _pdfImageCache.Clear();
        _pdfCurrentPage = 0;
        _pdfZoom = 1.0;
        BtnPdfPrev.IsEnabled = false;
        BtnPdfNext.IsEnabled = false;
        UpdateViewerStars(item.Rating);

        _timer.Stop();
        _isPlaying = false;
        _hasVideoSource = false;
        _isVideo = false;
        _isAudio = false;
        try
        {
            Player.Stop();
            Player.Close();
            Player.Source = null;
        }
        catch
        {
            // 忽略切换媒体时的异常
        }

        var isImage = MediaTypes.IsImage(item);
        var isVideo = MediaTypes.IsVideo(item);
        var isAudio = MediaTypes.IsAudio(item);
        var isPdf = MediaTypes.IsPdf(item);
        var isFont = MediaTypes.IsFont(item);
        var isText = MediaTypes.IsText(item) || MediaTypes.IsExtractableDocument(item);

        BtnFit.IsEnabled = isImage;
        BtnActual.IsEnabled = isImage;
        BtnRotateLeft.IsEnabled = isImage;
        BtnRotateRight.IsEnabled = isImage;
        BtnSlideshow.IsEnabled = isImage && _media.Count > 1;
        var hasOtherImage = false;
        for (var i = 0; i < _media.Count; i++)
        {
            if (i != _index && MediaTypes.IsImage(_media[i])) { hasOtherImage = true; break; }
        }
        BtnCompare.IsEnabled = isImage && hasOtherImage;

        if (_infoVisible) _ = RefreshInfoAsync(item, version);
        else InfoOverlay.Visibility = Visibility.Collapsed;
        if (!item.IsDirectory && isImage) _ = LoadAiInfoAsync(item, version);

        if (isImage)
        {
            _isVideo = false;
            ImageView.Visibility = Visibility.Visible;
            TxtViewerHint.Text = "滚轮缩放 · 按住拖动 · 双击复位 · R 旋转 · F5 幻灯片";
            TxtViewerHint.Visibility = Visibility.Visible;
            _ = LoadImageAsync(item, version);
        }
        else if (isVideo)
        {
            _isVideo = true;
            VideoHost.Visibility = Visibility.Visible;
            VideoControls.Visibility = Visibility.Visible;
            LoadVideo(item);
        }
        else if (isAudio)
        {
            _isVideo = true;
            _isAudio = true;
            VideoHost.Visibility = Visibility.Visible;
            AudioHost.Visibility = Visibility.Visible;
            VideoControls.Visibility = Visibility.Visible;
            TxtAudioTitle.Text = item.Name;
            TxtAudioMeta.Text = $"{item.Extension.ToUpperInvariant()} 音频 · {UiHelpers.FormatSize(item.Size)}";
            LoadVideo(item);
        }
        else if (isPdf)
        {
            _isVideo = false;
            PdfHost.Visibility = Visibility.Visible;
            TxtViewerHint.Text = "内置 PDF 阅读器 · 上下滚动 / 上一页下一页 / 放大缩小 · Esc 关闭";
            TxtViewerHint.Visibility = Visibility.Visible;
            _ = LoadPdfAsync(item, version);
        }
        else if (isFont)
        {
            _isVideo = false;
            FontHost.Visibility = Visibility.Visible;
            TxtViewerHint.Text = "内置字体预览 · 可输入文字实时查看效果 · Esc 关闭";
            TxtViewerHint.Visibility = Visibility.Visible;
            _ = LoadFontAsync(item, version);
        }
        else if (isText)
        {
            _isVideo = false;
            TextHost.Visibility = Visibility.Visible;
            TxtViewerHint.Text = "内置文本 / 文档预览 · 可复制全文 · Esc 关闭";
            TxtViewerHint.Visibility = Visibility.Visible;
            _ = LoadTextPreviewAsync(item, version);
        }
        else
        {
            // 未知 / 二进制格式：优先使用系统缩略图预览，失败则显示内置文件信息卡
            _isVideo = false;
            ImageView.Visibility = Visibility.Visible;
            TxtViewerHint.Text = "内置预览 · 按 Esc 关闭 · 可用“用系统程序打开”查看原文件";
            TxtViewerHint.Visibility = Visibility.Visible;
            _ = LoadShellPreviewAsync(item, version);
        }
    }

    private async Task RefreshInfoAsync(AssetItem item, int version)
    {
        try
        {
            var text = await Task.Run(() =>
            {
                var sb = new StringBuilder();
                sb.AppendLine(item.Name);
                sb.AppendLine("相对路径：" + item.RelativePath);
                try { sb.AppendLine("完整路径：" + _library.ToFullPath(item.RelativePath)); } catch { }
                if (!item.IsDirectory) sb.AppendLine("大小：" + UiHelpers.FormatSize(item.Size));
                sb.AppendLine("修改时间：" + item.ModifiedUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"));
                var meta = _library.GetMetadata(item.RelativePath);
                if (meta.Tags.Count > 0) sb.AppendLine("标签：" + string.Join(", ", meta.Tags));
                if (meta.Rating > 0) sb.AppendLine("评分：" + meta.Rating + " 星");
                if (!string.IsNullOrWhiteSpace(meta.Note)) sb.AppendLine("备注：" + meta.Note);
                try
                {
                    var full = _library.ToFullPath(item.RelativePath);
                    var info = MediaInfoService.Get(full);
                    var technical = info.Where(kv => !AiMetadataService.IsAiFieldKey(kv.Key)).ToList();
                    var aiPairs = info.Where(kv => AiMetadataService.IsAiFieldKey(kv.Key)).ToList();
                    if (technical.Count > 0)
                    {
                        sb.AppendLine();
                        sb.AppendLine("技术信息 / EXIF：");
                        foreach (var kv in technical) sb.AppendLine($"{kv.Key}：{kv.Value}");
                    }
                    if (aiPairs.Count > 0)
                    {
                        sb.AppendLine();
                        sb.AppendLine("AI 生成信息：");
                        foreach (var kv in aiPairs) sb.AppendLine($"{kv.Key}：{kv.Value}");
                    }
                }
                catch
                {
                    // 技术信息失败不影响基础信息
                }
                return sb.ToString().TrimEnd();
            });
            if (version != _loadVersion || !_infoVisible) return;
            TxtInfoOverlay.Text = text;
            InfoOverlay.Visibility = Visibility.Visible;
        }
        catch
        {
            // 忽略信息读取失败
        }
    }

    private async Task LoadAiInfoAsync(AssetItem item, int version)
    {
        try
        {
            var full = _library.ToFullPath(item.RelativePath);
            var ai = await Task.Run(() => AiMetadataService.TryRead(full));
            if (version != _loadVersion) return;
            _currentAiInfo = ai;
            if (ai is not null && ai.HasAnyContent)
            {
                BtnCopyPrompt.Content = ai.HasPrompt ? "复制提示词" : "复制参数";
                BtnCopyPrompt.Visibility = Visibility.Visible;
            }
            else
            {
                BtnCopyPrompt.Visibility = Visibility.Collapsed;
            }
        }
        catch
        {
            if (version == _loadVersion) BtnCopyPrompt.Visibility = Visibility.Collapsed;
        }
    }

    private void BtnCopyPrompt_Click(object sender, RoutedEventArgs e)
    {
        if (_currentAiInfo is null) return;
        var text = _currentAiInfo.BuildCopyText();
        if (string.IsNullOrWhiteSpace(text)) return;
        try
        {
            Clipboard.SetText(text);
            TxtViewerHint.Text = "已复制 AI 提示词 / 参数";
            TxtViewerHint.Visibility = Visibility.Visible;
        }
        catch (Exception ex)
        {
            TxtViewerHint.Text = "复制失败：" + ex.Message;
            TxtViewerHint.Visibility = Visibility.Visible;
        }
    }

    private async Task LoadShellPreviewAsync(AssetItem item, int version)
    {
        try
        {
            BitmapSource? bitmap = null;
            string? previewError = null;
            try
            {
                bitmap = await Task.Run(() => LoadShellPreview(item.RelativePath));
            }
            catch (Exception ex)
            {
                previewError = ex.Message;
            }
            if (version != _loadVersion) return;
            if (bitmap is null)
            {
                ShowInfoFallback(item, previewError ?? "该格式暂无内容预览缩略图");
                return;
            }
            ImageView.Source = bitmap;
            UpdateZoomLabel();
        }
        catch (Exception ex)
        {
            if (version == _loadVersion) ShowInfoFallback(item, "预览失败：" + ex.Message);
        }
    }

    private async Task LoadImageAsync(AssetItem item, int version)
    {
        try
        {
            var fullPath = _library.ToFullPath(item.RelativePath);
            BitmapSource? bitmap = null;
            string? decodeError = null;
            try
            {
                bitmap = await Task.Run(() => LoadFullBitmap(fullPath));
            }
            catch (Exception ex)
            {
                decodeError = ex.Message;
            }
            if (version != _loadVersion) return;

            if (bitmap is null)
            {
                // WPF 原生解码不支持的格式（如 SVG / HEIC / PSD / RAW），尝试用 Windows 系统的预览缩略图显示
                bitmap = await Task.Run(() => LoadShellPreview(item.RelativePath));
                if (version != _loadVersion) return;
                if (bitmap is null)
                    throw new InvalidOperationException(decodeError ?? "此格式无法在软件内解码，可用“用系统程序打开”查看原文件");
                TxtViewerHint.Text = "此格式使用系统预览 · 可用“用系统程序打开”查看原文件";
            }

            ImageView.Source = bitmap;
            UpdateZoomLabel();
            if (_compareOn) UpdateCompareImages();
        }
        catch (Exception ex)
        {
            if (version != _loadVersion) return;
            if (MediaTypes.IsText(item))
            {
                // SVG 等无法用 WPF 图片解码器渲染的文本型图片，回退到内置文本预览
                TextHost.Visibility = Visibility.Visible;
                TxtViewerHint.Text = "内置源码预览 · Esc 关闭";
                TxtViewerHint.Visibility = Visibility.Visible;
                _ = LoadTextPreviewAsync(item, version);
                return;
            }
            ShowInfoFallback(item, "无法解码这张图片：" + ex.Message);
        }
    }

    private async Task LoadTextPreviewAsync(AssetItem item, int version)
    {
        try
        {
            var fullPath = _library.ToFullPath(item.RelativePath);
            var isOffice = MediaTypes.IsExtractableDocument(item);
            var isText = MediaTypes.IsText(item);
            var preview = await Task.Run(() =>
            {
                if (isOffice)
                {
                    var doc = DocumentTextService.ExtractDocument(fullPath);
                    if (doc.Success) return doc;
                    if (isText) return DocumentTextService.ReadTextFile(fullPath);
                    return doc;
                }
                return DocumentTextService.ReadTextFile(fullPath);
            });
            if (version != _loadVersion) return;
            if (!preview.Success || preview.IsBinary)
            {
                ShowInfoFallback(item, preview.Note.Length > 0 ? preview.Note : "该文件无法作为文本预览");
                return;
            }

            TextHost.Visibility = Visibility.Visible;
            var lines = new List<TextLineViewModel>(preview.Lines.Count);
            for (var i = 0; i < preview.Lines.Count; i++)
            {
                var line = preview.Lines[i];
                lines.Add(new TextLineViewModel(i + 1, line.Length == 0 ? " " : line));
            }
            TextLinesList.ItemsSource = lines;
            _currentTextCopy = string.Join("\n", preview.Lines);

            var info = new StringBuilder();
            info.Append(preview.FormatName);
            info.Append(" · ").Append(preview.Lines.Count).Append(" 行");
            if (!string.IsNullOrWhiteSpace(preview.EncodingName))
                info.Append(" · ").Append(preview.EncodingName);
            if (!string.IsNullOrWhiteSpace(preview.Note))
                info.Append(" · ").Append(preview.Note);
            TxtTextInfo.Text = info.ToString();
            if (lines.Count > 0) TextLinesList.ScrollIntoView(lines[0]);
        }
        catch (Exception ex)
        {
            if (version == _loadVersion) ShowInfoFallback(item, "文本预览失败：" + ex.Message);
        }
    }

    private void BtnCopyTextContent_Click(object sender, RoutedEventArgs e)
    {
        if (_currentTextCopy.Length == 0)
        {
            TxtViewerHint.Text = "当前没有可复制的文本内容";
            TxtViewerHint.Visibility = Visibility.Visible;
            return;
        }
        try
        {
            Clipboard.SetText(_currentTextCopy);
            TxtViewerHint.Text = "已复制全文";
            TxtViewerHint.Visibility = Visibility.Visible;
        }
        catch (Exception ex)
        {
            TxtViewerHint.Text = "复制失败：" + ex.Message;
            TxtViewerHint.Visibility = Visibility.Visible;
        }
    }

    private async Task LoadFontAsync(AssetItem item, int version)
    {
        try
        {
            var fullPath = _library.ToFullPath(item.RelativePath);
            var result = await Task.Run(() =>
            {
                FontFamily? family = null;
                var meta = new StringBuilder();
                try
                {
                    var glyph = new GlyphTypeface(new Uri(fullPath, UriKind.Absolute));
                    var names = glyph.FamilyNames;
                    string familyName = names.Count > 0
                        ? (names.TryGetValue(CultureInfo.CurrentUICulture, out var localized)
                            ? localized
                            : names.TryGetValue(CultureInfo.GetCultureInfo("en-US"), out var en) ? en : names.Values.First())
                        : Path.GetFileNameWithoutExtension(fullPath);
                    var directory = Path.GetDirectoryName(fullPath) ?? "";
                    var baseUri = new Uri(directory.EndsWith(Path.DirectorySeparatorChar.ToString()) ? directory : directory + Path.DirectorySeparatorChar,
                        UriKind.Absolute);
                    family = new FontFamily(baseUri, "./#" + familyName);
                    meta.Append(familyName);
                    if (!string.IsNullOrWhiteSpace(glyph.FaceNames.FirstOrDefault().Value))
                        meta.Append(" · ").Append(glyph.FaceNames.FirstOrDefault().Value);
                    meta.Append(" · ").Append(glyph.Style).Append(" / ").Append(glyph.Weight);
                    meta.Append(" · 字形数 ").Append(glyph.GlyphCount);
                    meta.Append(" · 格式 ").Append(item.Extension.ToUpperInvariant());
                }
                catch
                {
                    family = null;
                }

                string sample = ThumbnailService.DefaultFontPreviewText;
                try
                {
                    var configured = ConfigStore.Load().FontPreviewText;
                    if (!string.IsNullOrWhiteSpace(configured)) sample = configured.Trim();
                }
                catch
                {
                    // 使用默认字体预览文字
                }
                return (Family: family, Meta: meta.ToString(), Sample: sample);
            });
            if (version != _loadVersion) return;
            if (result.Family is null)
            {
                ShowInfoFallback(item, "无法解析这个字体文件（可能格式不受支持或文件损坏）");
                return;
            }

            _currentFontFamily = result.Family;
            TxtFontName.Text = item.Name;
            TxtFontMeta.Text = result.Meta;
            _suppressFontSampleChange = true;
            TxtFontSample.Text = result.Sample;
            _suppressFontSampleChange = false;
            ApplyFontSamples(result.Sample);
        }
        catch (Exception ex)
        {
            if (version == _loadVersion) ShowInfoFallback(item, "字体预览失败：" + ex.Message);
        }
    }

    private void TxtFontSample_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_suppressFontSampleChange || _currentFontFamily is null) return;
        ApplyFontSamples(string.IsNullOrWhiteSpace(TxtFontSample.Text) ? " " : TxtFontSample.Text);
    }

    private void ApplyFontSamples(string sample)
    {
        if (_currentFontFamily is null) return;
        foreach (var block in new[] { FontSample72, FontSample48, FontSample32, FontSample24, FontSample16 })
        {
            block.FontFamily = _currentFontFamily;
            block.Text = sample;
        }
        TxtFontSampleHint.Text = "提示：在上方输入任意文字可实时预览当前字体；左右方向键可切换同目录的其它字体。";
    }

    private void ShowInfoFallback(AssetItem item, string reason)
    {
        ImageView.Source = null;
        ImageView.Visibility = Visibility.Collapsed;
        VideoHost.Visibility = Visibility.Collapsed;
        VideoControls.Visibility = Visibility.Collapsed;
        AudioHost.Visibility = Visibility.Collapsed;
        TextHost.Visibility = Visibility.Collapsed;
        FontHost.Visibility = Visibility.Collapsed;
        PdfHost.Visibility = Visibility.Collapsed;
        ErrorPanel.Visibility = Visibility.Collapsed;
        TxtViewerHint.Visibility = Visibility.Collapsed;
        InfoHost.Visibility = Visibility.Visible;
        TxtInfoHostTitle.Text = item.Name;
        var ext = item.Extension.Length > 0 ? item.Extension.ToUpperInvariant() : "未知格式";
        var size = item.IsDirectory ? "" : " · " + UiHelpers.FormatSize(item.Size);
        TxtInfoHostBody.Text = (string.IsNullOrWhiteSpace(reason) ? "暂无内置内容预览" : reason) +
                               $"\n{ext}{size}";
    }

    // ---------- PDF 内置阅读器 ----------

    private async Task LoadPdfAsync(AssetItem item, int version)
    {
        try
        {
            var fullPath = _library.ToFullPath(item.RelativePath);
            var file = await StorageFile.GetFileFromPathAsync(fullPath);
            var document = await PdfDocument.LoadFromFileAsync(file);
            if (version != _loadVersion) return;

            _pdfDocument = document;
            var pdfVersion = ++_pdfVersion;
            _pdfZoom = 1.0;
            _pdfBaseWidth = Math.Max(360, Viewport.ActualWidth - 96);
            _pdfCurrentPage = 0;
            _pdfImageCache.Clear();
            _pdfPages.Clear();
            var count = (int)document.PageCount;
            for (var i = 0; i < count; i++)
            {
                double aspect = 1.414;
                try
                {
                    using var page = document.GetPage((uint)i);
                    var sz = page.Size;
                    if (sz.Width > 0) aspect = sz.Height / sz.Width;
                }
                catch
                {
                    // 使用默认 A4 比例
                }
                _pdfPages.Add(new PdfPageItemViewModel(i, aspect, $"第 {i + 1} 页 / 共 {count} 页"));
            }
            UpdatePdfPageSizes();
            TxtPdfInfo.Text = $"共 {count} 页 · 内置 PDF 阅读器";
            BtnPdfPrev.IsEnabled = count > 0;
            BtnPdfNext.IsEnabled = count > 0;
            UpdatePdfPageLabel();
            if (pdfVersion != _pdfVersion) return;
            if (count == 0)
            {
                ShowInfoFallback(item, "这个 PDF 没有页面内容");
                return;
            }
        }
        catch (Exception ex)
        {
            if (version == _loadVersion) ShowInfoFallback(item, "无法打开 PDF：" + ex.Message);
        }
    }

    private void UpdatePdfPageSizes()
    {
        var width = Math.Max(240, _pdfBaseWidth * _pdfZoom);
        foreach (var page in _pdfPages)
        {
            page.DisplayWidth = width;
            page.DisplayHeight = Math.Round(width * page.AspectRatio);
        }
        TxtPdfZoom.Text = $"{_pdfZoom * 100:0}%";
    }

    private void UpdatePdfPageLabel()
    {
        if (_pdfPages.Count == 0)
        {
            TxtPdfPage.Text = "";
            return;
        }
        _pdfCurrentPage = Math.Clamp(_pdfCurrentPage, 0, _pdfPages.Count - 1);
        TxtPdfPage.Text = $"{_pdfCurrentPage + 1} / {_pdfPages.Count}";
    }

    private void BtnPdfPrev_Click(object sender, RoutedEventArgs e) => GoToPdfPage(_pdfCurrentPage - 1);
    private void BtnPdfNext_Click(object sender, RoutedEventArgs e) => GoToPdfPage(_pdfCurrentPage + 1);

    private void GoToPdfPage(int index)
    {
        if (_pdfPages.Count == 0) return;
        index = Math.Clamp(index, 0, _pdfPages.Count - 1);
        _pdfCurrentPage = index;
        UpdatePdfPageLabel();
        PdfPagesList.ScrollIntoView(_pdfPages[index]);
        _ = RenderPdfPageAsync(_pdfPages[index]);
    }

    private void BtnPdfZoomIn_Click(object sender, RoutedEventArgs e)
    {
        _pdfZoom = Math.Clamp(_pdfZoom * 1.15, 0.5, 2.5);
        RefreshPdfZoom();
    }

    private void BtnPdfZoomOut_Click(object sender, RoutedEventArgs e)
    {
        _pdfZoom = Math.Clamp(_pdfZoom / 1.15, 0.5, 2.5);
        RefreshPdfZoom();
    }

    private void RefreshPdfZoom()
    {
        if (_pdfDocument is null || _pdfPages.Count == 0) return;
        _pdfImageCache.Clear();
        foreach (var page in _pdfPages)
        {
            page.Image = null;
            page.DisplayWidth = Math.Max(240, _pdfBaseWidth * _pdfZoom);
            page.DisplayHeight = Math.Round(page.DisplayWidth * page.AspectRatio);
        }
        TxtPdfZoom.Text = $"{_pdfZoom * 100:0}%";
        PdfPagesList.UpdateLayout();
        foreach (var page in _pdfPages)
        {
            if (PdfPagesList.ItemContainerGenerator.ContainerFromItem(page) is not null)
                _ = RenderPdfPageAsync(page);
        }
    }

    private void PdfPage_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement element && element.DataContext is PdfPageItemViewModel page)
            _ = RenderPdfPageAsync(page);
    }

    private void PdfPage_DataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is PdfPageItemViewModel page)
            _ = RenderPdfPageAsync(page);
    }

    private void PdfPage_Unloaded(object sender, RoutedEventArgs e)
    {
        // 已渲染页面保留在缓存中，滚回时直接复用
    }

    private async Task RenderPdfPageAsync(PdfPageItemViewModel page)
    {
        if (_pdfDocument is null || page.Image is not null) return;
        var document = _pdfDocument;
        var version = _pdfVersion;
        var width = page.DisplayWidth;
        if (width <= 0) return;
        if (_pdfImageCache.TryGetValue(page.Index, out var cached))
        {
            if (version == _pdfVersion && ReferenceEquals(document, _pdfDocument) && page.Image is null)
                page.Image = cached;
            return;
        }

        await _pdfRenderSemaphore.WaitAsync();
        try
        {
            if (version != _pdfVersion || !ReferenceEquals(document, _pdfDocument) || page.Image is not null) return;
            if (_pdfImageCache.TryGetValue(page.Index, out cached))
            {
                page.Image = cached;
                return;
            }
            using var pdfPage = document.GetPage((uint)page.Index);
            using var randomStream = new InMemoryRandomAccessStream();
            var options = new PdfPageRenderOptions
            {
                DestinationWidth = (uint)Math.Clamp(Math.Round(width * 1.4), 64, 2600)
            };
            await pdfPage.RenderToStreamAsync(randomStream, options);
            if (version != _pdfVersion || !ReferenceEquals(document, _pdfDocument)) return;

            randomStream.Seek(0);
            using var netStream = randomStream.AsStreamForRead();
            using var memory = new MemoryStream();
            await netStream.CopyToAsync(memory);
            memory.Position = 0;
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.StreamSource = memory;
            bitmap.EndInit();
            bitmap.Freeze();
            if (version != _pdfVersion || !ReferenceEquals(document, _pdfDocument)) return;

            if (_pdfImageCache.Count >= PdfCacheLimit) _pdfImageCache.Clear();
            _pdfImageCache[page.Index] = bitmap;
            page.Image = bitmap;
        }
        catch
        {
            // 单页渲染失败时保留占位
        }
        finally
        {
            _pdfRenderSemaphore.Release();
        }
    }

    private BitmapSource? LoadShellPreview(string relativePath)
    {
        var path = _library.Thumbnails.GetThumbnail(relativePath, 1024);
        return path is null ? null : LoadBitmapFile(path, 1024);
    }

    private static BitmapSource? LoadBitmapFile(string path, int decodeWidth)
    {
        try
        {
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.DecodePixelWidth = decodeWidth;
            bitmap.UriSource = new Uri(path);
            bitmap.EndInit();
            bitmap.Freeze();
            return bitmap;
        }
        catch
        {
            return null;
        }
    }

    private static BitmapSource? LoadFullBitmap(string fullPath)
    {
        var bitmap = new BitmapImage();
        bitmap.BeginInit();
        bitmap.CacheOption = BitmapCacheOption.OnLoad;
        bitmap.UriSource = new Uri(fullPath);
        bitmap.EndInit();
        bitmap.Freeze();
        return bitmap;
    }

    private void LoadVideo(AssetItem item)
    {
        try
        {
            var fullPath = _library.ToFullPath(item.RelativePath);
            SeekSlider.Minimum = 0;
            SeekSlider.Maximum = 1;
            SeekSlider.Value = 0;
            TxtTime.Text = "00:00 / 00:00";
            BtnPlayPause.Content = "暂停";
            Player.Source = new Uri(fullPath, UriKind.Absolute);
            Player.SpeedRatio = SelectedSpeed();
            _hasVideoSource = true;
            _isPlaying = true;
            Player.Play();
            _timer.Start();
        }
        catch (Exception ex)
        {
            ShowError((_isAudio ? "无法播放这个音频：" : "无法播放这个视频：") + ex.Message);
        }
    }

    private double SelectedSpeed() => CmbSpeed.SelectedIndex switch
    {
        0 => 0.5,
        2 => 1.5,
        3 => 2.0,
        _ => 1.0
    };

    private void CmbSpeed_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_hasVideoSource) return;
        try { Player.SpeedRatio = SelectedSpeed(); } catch { }
    }

    private void ShowError(string message)
    {
        TxtViewerError.Text = message;
        ErrorPanel.Visibility = Visibility.Visible;
        TxtViewerHint.Visibility = Visibility.Collapsed;
        if (_isVideo)
        {
            _isPlaying = false;
            BtnPlayPause.Content = "播放";
            _timer.Stop();
        }
    }

    // ---------- 视频控制 ----------

    private void Player_MediaOpened(object sender, RoutedEventArgs e)
    {
        if (!_isVideo) return;
        if (Player.NaturalDuration.HasTimeSpan)
        {
            var total = Player.NaturalDuration.TimeSpan.TotalSeconds;
            SeekSlider.Maximum = Math.Max(total, 0.001);
            if (_isAudio && _media.Count > 0)
            {
                var item = _media[_index];
                TxtAudioMeta.Text = $"{item.Extension.ToUpperInvariant()} 音频 · {UiHelpers.FormatSize(item.Size)} · 时长 {FormatTime(total)}";
            }
        }
        if (_isPlaying) Player.Play();
        UpdateVideoProgress();
    }

    private void Player_MediaEnded(object sender, RoutedEventArgs e)
    {
        if (_isVideo && ChkLoop.IsChecked == true)
        {
            try
            {
                Player.Position = TimeSpan.Zero;
                Player.Play();
                _isPlaying = true;
                BtnPlayPause.Content = "暂停";
                return;
            }
            catch
            {
                // 循环失败时按普通结束处理
            }
        }
        _isPlaying = false;
        BtnPlayPause.Content = "播放";
        try { Player.Position = TimeSpan.Zero; } catch { }
        SeekSlider.Value = 0;
        UpdateTimeText();
    }

    private void Player_MediaFailed(object sender, ExceptionRoutedEventArgs e)
    {
        ShowError((_isAudio ? "无法播放这个音频：" : "无法播放这个视频：") + (e.ErrorException?.Message ?? "格式或编码不受支持"));
    }

    private void BtnPlayPause_Click(object sender, RoutedEventArgs e) => TogglePlay();

    private void TogglePlay()
    {
        if (!_isVideo || !_hasVideoSource) return;

        if (_isPlaying)
        {
            Player.Pause();
            _isPlaying = false;
            BtnPlayPause.Content = "播放";
        }
        else
        {
            if (Player.NaturalDuration.HasTimeSpan && Player.Position >= Player.NaturalDuration.TimeSpan)
                Player.Position = TimeSpan.Zero;
            Player.Play();
            _isPlaying = true;
            BtnPlayPause.Content = "暂停";
        }
    }

    private void UpdateVideoProgress()
    {
        if (!_isVideo || !_hasVideoSource) return;
        try
        {
            if (!_seeking)
            {
                var total = Player.NaturalDuration.HasTimeSpan ? Player.NaturalDuration.TimeSpan.TotalSeconds : 0;
                if (total > 0)
                {
                    SeekSlider.Maximum = total;
                    SeekSlider.Value = Math.Clamp(Player.Position.TotalSeconds, 0, total);
                }
            }
            UpdateTimeText();
        }
        catch
        {
            // 忽略播放器状态异常
        }
    }

    private void UpdateTimeText()
    {
        TxtTime.Text = $"{FormatTime(SeekSlider.Value)} / {FormatTime(SeekSlider.Maximum)}";
    }

    private static string FormatTime(double seconds)
    {
        if (double.IsNaN(seconds) || double.IsInfinity(seconds) || seconds < 0) return "00:00";
        var t = TimeSpan.FromSeconds(seconds);
        return t.TotalHours >= 1
            ? $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}"
            : $"{t.Minutes:00}:{t.Seconds:00}";
    }

    private void SeekSlider_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (UiHelpers.IsSliderThumbSource(e.OriginalSource))
        {
            _seeking = true;
            return;
        }
        // 直接点击轨道：按点击位置立即定位，避免默认小步长导致定位不准
        UiHelpers.SetSliderValueFromPoint(SeekSlider, e);
        _seeking = false;
        SeekVideoToSlider();
        e.Handled = true;
    }

    private void SeekSlider_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_seeking) return;
        _seeking = false;
        SeekVideoToSlider();
    }

    private void SeekVideoToSlider()
    {
        if (!_hasVideoSource) return;
        try
        {
            Player.Position = TimeSpan.FromSeconds(SeekSlider.Value);
            UpdateTimeText();
            if (!_isPlaying)
            {
                // 暂停 / 播放结束后定位：短暂播放再暂停，刷新画面与播放器位置
                Player.Play();
                Player.Pause();
            }
        }
        catch
        {
            // 忽略跳转异常
        }
    }

    // ---------- 图片缩放 / 拖动 / 旋转 ----------

    private void ResetImageTransform()
    {
        _scale = 1;
        _rotation = 0;
        _dragging = false;
        ImageScale.ScaleX = 1;
        ImageScale.ScaleY = 1;
        ImageRotate.Angle = 0;
        ImageTranslate.X = 0;
        ImageTranslate.Y = 0;
        ImageView.Cursor = Cursors.Arrow;
        UpdateZoomLabel();
    }

    private void UpdateZoomLabel()
    {
        if (TxtZoom is null) return;
        if (_isVideo || ImageView.Source is not BitmapSource bmp || bmp.PixelWidth <= 0 || bmp.PixelHeight <= 0)
        {
            TxtZoom.Text = "";
            return;
        }
        var vw = Math.Max(1, Viewport.ActualWidth - 16);
        var vh = Math.Max(1, Viewport.ActualHeight - 16);
        var fit = Math.Min(vw / bmp.PixelWidth, vh / bmp.PixelHeight);
        var percent = _scale * fit * 100;
        TxtZoom.Text = _scale <= 1.001 && Math.Abs(percent - fit * 100) < 0.01
            ? $"适应 {percent:0}%"
            : $"{percent:0}%";
    }

    private void Viewport_SizeChanged(object sender, SizeChangedEventArgs e) => UpdateZoomLabel();

    private void Viewport_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (_isVideo || _compareOn || ImageView.Source is null) return;
        e.Handled = true;

        var factor = e.Delta > 0 ? 1.15 : 1 / 1.15;
        var next = Math.Clamp(_scale * factor, 0.1, 20);
        if (Math.Abs(next - _scale) < 0.001) return;

        _scale = next;
        ImageScale.ScaleX = _scale;
        ImageScale.ScaleY = _scale;
        ImageView.Cursor = _scale > 1.001 ? Cursors.SizeAll : Cursors.Arrow;
        UpdateZoomLabel();
    }

    private void ImageView_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_isVideo || ImageView.Source is null) return;

        if (e.ClickCount == 2)
        {
            if (_scale > 1.001)
            {
                _scale = 1;
                ImageScale.ScaleX = 1;
                ImageScale.ScaleY = 1;
                ImageTranslate.X = 0;
                ImageTranslate.Y = 0;
                ImageView.Cursor = Cursors.Arrow;
            }
            else
            {
                _scale = 2;
                ImageScale.ScaleX = 2;
                ImageScale.ScaleY = 2;
                ImageView.Cursor = Cursors.SizeAll;
            }
            UpdateZoomLabel();
            e.Handled = true;
            return;
        }

        if (_scale <= 1.001) return;
        _dragging = true;
        _dragStart = e.GetPosition(Viewport);
        ImageView.CaptureMouse();
        e.Handled = true;
    }

    private void ImageView_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_dragging) return;
        var pos = e.GetPosition(Viewport);
        ImageTranslate.X += pos.X - _dragStart.X;
        ImageTranslate.Y += pos.Y - _dragStart.Y;
        _dragStart = pos;
    }

    private void ImageView_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_dragging) return;
        _dragging = false;
        ImageView.ReleaseMouseCapture();
    }

    private void BtnFit_Click(object sender, RoutedEventArgs e)
    {
        if (_media.Count == 0 || !MediaTypes.IsImage(_media[_index])) return;
        _scale = 1;
        ImageScale.ScaleX = 1;
        ImageScale.ScaleY = 1;
        ImageTranslate.X = 0;
        ImageTranslate.Y = 0;
        ImageView.Cursor = Cursors.Arrow;
        UpdateZoomLabel();
    }

    private void BtnActual_Click(object sender, RoutedEventArgs e)
    {
        if (_media.Count == 0 || !MediaTypes.IsImage(_media[_index])) return;
        if (ImageView.Source is not BitmapSource bmp || bmp.PixelWidth <= 0) return;
        var vw = Math.Max(1, Viewport.ActualWidth - 16);
        var vh = Math.Max(1, Viewport.ActualHeight - 16);
        var fit = Math.Min(vw / bmp.PixelWidth, vh / bmp.PixelHeight);
        if (fit <= 0) return;
        _scale = Math.Clamp(1 / fit, 0.1, 20);
        ImageScale.ScaleX = _scale;
        ImageScale.ScaleY = _scale;
        ImageView.Cursor = _scale > 1.001 ? Cursors.SizeAll : Cursors.Arrow;
        UpdateZoomLabel();
    }

    private void BtnRotateLeft_Click(object sender, RoutedEventArgs e) => RotateBy(-90);
    private void BtnRotateRight_Click(object sender, RoutedEventArgs e) => RotateBy(90);

    private void RotateBy(int delta)
    {
        if (_isVideo || _media.Count == 0 || !MediaTypes.IsImage(_media[_index])) return;
        _rotation = ((_rotation + delta) % 360 + 360) % 360;
        ImageRotate.Angle = _rotation;
    }

    private void BtnSlideshow_Click(object sender, RoutedEventArgs e) => ToggleSlideshow();

    private void ToggleSlideshow()
    {
        if (_media.Count <= 1 || _isVideo || !MediaTypes.IsImage(_media[_index])) return;
        _slideshowOn = !_slideshowOn;
        if (_slideshowOn)
        {
            _slideshowTimer.Start();
            BtnSlideshow.Content = "停止幻灯片 ■";
            TxtViewerHint.Text = "幻灯片播放中（每 3 秒切换）· 按 F5 / Space 停止";
            TxtViewerHint.Visibility = Visibility.Visible;
        }
        else
        {
            _slideshowTimer.Stop();
            BtnSlideshow.Content = "幻灯片 ▶";
        }
    }

    private void BtnFullscreen_Click(object sender, RoutedEventArgs e) => ToggleFullscreen();

    private void ToggleFullscreen()
    {
        if (!_fullscreen)
        {
            _savedStyle = WindowStyle;
            _savedResizeMode = ResizeMode;
            _savedState = WindowState;
            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.NoResize;
            WindowState = WindowState.Maximized;
            _fullscreen = true;
            BtnFullscreen.Content = "退出全屏";
        }
        else
        {
            WindowStyle = _savedStyle;
            ResizeMode = _savedResizeMode;
            WindowState = _savedState;
            _fullscreen = false;
            BtnFullscreen.Content = "全屏";
        }
    }

    private void BtnInfo_Click(object sender, RoutedEventArgs e) => ToggleInfo();

    private void ToggleInfo()
    {
        _infoVisible = !_infoVisible;
        InfoOverlay.Visibility = _infoVisible ? Visibility.Visible : Visibility.Collapsed;
        if (_infoVisible && _media.Count > 0)
            _ = RefreshInfoAsync(_media[_index], _loadVersion);
    }

    // ---------- 胶片条 ----------

    private async void LoadFilmstripThumbnails()
    {
        var lib = _library;
        if (lib is null || _filmItems.Count == 0) return;
        try { _filmCts?.Cancel(); } catch { }
        var cts = new CancellationTokenSource();
        _filmCts = cts;
        var token = cts.Token;
        var semaphore = new SemaphoreSlim(3, 3);
        try
        {
            var tasks = _filmItems.Select(async film =>
            {
                await semaphore.WaitAsync(token);
                try
                {
                    if (token.IsCancellationRequested) return;
                    var rel = film.Item.RelativePath;
                    var path = await Task.Run(() => lib.Thumbnails.GetThumbnail(rel, 96), token);
                    if (token.IsCancellationRequested || path is null) return;
                    var bitmap = await Task.Run(() => LoadBitmapFile(path, 96), token);
                    if (bitmap is not null && !token.IsCancellationRequested) film.Thumb = bitmap;
                }
                catch
                {
                    // 单个缩略图失败不影响其它项
                }
                finally
                {
                    semaphore.Release();
                }
            }).ToList();
            await Task.WhenAll(tasks);
        }
        catch
        {
            // 取消或窗口关闭时忽略
        }
    }

    private void UpdateFilmstripSelection()
    {
        if (FilmStrip is null) return;
        _suppressFilmSelection = true;
        try
        {
            FilmStrip.SelectedIndex = _index;
            if (_index >= 0 && _index < _filmItems.Count) FilmStrip.ScrollIntoView(_filmItems[_index]);
        }
        finally
        {
            _suppressFilmSelection = false;
        }
    }

    private void FilmStrip_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressFilmSelection) return;
        var index = FilmStrip.SelectedIndex;
        if (index < 0 || index == _index) return;
        _index = index;
        LoadCurrent();
    }

    private void FilmStrip_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        // 胶片条禁用了焦点（避免抢占方向键），这里显式处理点击切换
        DependencyObject? current = e.OriginalSource as DependencyObject;
        while (current is not null && current is not ListBoxItem)
            current = VisualTreeHelper.GetParent(current);
        if (current is not ListBoxItem container || container.DataContext is not FilmItem film) return;
        var index = _filmItems.IndexOf(film);
        if (index < 0 || index == _index) return;
        _index = index;
        e.Handled = true;
        LoadCurrent();
    }

    // ---------- 图片对比 ----------

    private void BtnCompare_Click(object sender, RoutedEventArgs e) => ToggleCompare();

    private void ToggleCompare()
    {
        if (_compareOn) ExitCompare();
        else EnterCompare();
    }

    private void EnterCompare()
    {
        if (_media.Count < 2 || _isVideo || _media.Count == 0) return;
        if (!MediaTypes.IsImage(_media[_index])) return;
        var target = FindCompareTarget(1);
        if (target < 0) return;

        if (_slideshowOn) ToggleSlideshow();
        _compareOn = true;
        _compareTargetIndex = target;
        _compareOverlay = false;
        ErrorPanel.Visibility = Visibility.Collapsed;
        ImageView.Visibility = Visibility.Collapsed;
        CompareHost.Visibility = Visibility.Visible;
        CompareControls.Visibility = Visibility.Visible;
        TxtViewerHint.Visibility = Visibility.Collapsed;
        InfoOverlay.Visibility = Visibility.Collapsed;
        BtnCompare.Content = "退出对比";
        BtnFit.IsEnabled = false;
        BtnActual.IsEnabled = false;
        BtnRotateLeft.IsEnabled = false;
        BtnRotateRight.IsEnabled = false;
        BtnSlideshow.IsEnabled = false;
        CompareOpacity.Value = 0.5;
        UpdateCompareModeUi();
        UpdateCompareImages();
        _ = LoadCompareTargetAsync();
    }

    private void ExitCompare()
    {
        if (!_compareOn) return;
        _compareOn = false;
        _compareVersion++;
        CompareHost.Visibility = Visibility.Collapsed;
        CompareControls.Visibility = Visibility.Collapsed;
        CompareLeft.Source = null;
        CompareRight.Source = null;
        CompareBase.Source = null;
        CompareTop.Source = null;
        BtnCompare.Content = "对比";
        if (!_isVideo)
        {
            ImageView.Visibility = Visibility.Visible;
            BtnFit.IsEnabled = true;
            BtnActual.IsEnabled = true;
            BtnRotateLeft.IsEnabled = true;
            BtnRotateRight.IsEnabled = true;
            BtnSlideshow.IsEnabled = _media.Count > 1;
            TxtViewerHint.Text = "滚轮缩放 · 按住拖动 · 双击复位 · R 旋转 · F5 幻灯片";
            TxtViewerHint.Visibility = Visibility.Visible;
        }
        if (_infoVisible) InfoOverlay.Visibility = Visibility.Visible;
    }

    private int FindCompareTarget(int direction)
    {
        var count = _media.Count;
        if (count < 2) return -1;
        var baseIndex = _compareTargetIndex >= 0 && _compareTargetIndex < count ? _compareTargetIndex : _index;
        for (var step = 1; step <= count; step++)
        {
            var candidate = ((baseIndex + direction * step) % count + count) % count;
            if (candidate == _index) continue;
            if (MediaTypes.IsImage(_media[candidate])) return candidate;
        }
        return -1;
    }

    private void UpdateCompareModeUi()
    {
        CompareSideGrid.Visibility = _compareOverlay ? Visibility.Collapsed : Visibility.Visible;
        CompareOverlayGrid.Visibility = _compareOverlay ? Visibility.Visible : Visibility.Collapsed;
        BtnCompareMode.Content = _compareOverlay ? "模式：叠加" : "模式：并排";
        LblCompareOpacity.Visibility = _compareOverlay ? Visibility.Visible : Visibility.Collapsed;
        CompareOpacity.Visibility = _compareOverlay ? Visibility.Visible : Visibility.Collapsed;
        if (CompareTop is not null && CompareOpacity is not null)
            CompareTop.Opacity = CompareOpacity.Value;
    }

    private void BtnCompareMode_Click(object sender, RoutedEventArgs e)
    {
        if (!_compareOn) return;
        _compareOverlay = !_compareOverlay;
        UpdateCompareModeUi();
    }

    private void BtnCompareTargetPrev_Click(object sender, RoutedEventArgs e) => MoveCompareTarget(-1);
    private void BtnCompareTargetNext_Click(object sender, RoutedEventArgs e) => MoveCompareTarget(1);

    private void MoveCompareTarget(int direction)
    {
        if (!_compareOn) return;
        var target = FindCompareTarget(direction);
        if (target < 0) return;
        _compareTargetIndex = target;
        _ = LoadCompareTargetAsync();
    }

    private void CompareOpacity_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (CompareTop is null || CompareOpacity is null) return;
        CompareTop.Opacity = CompareOpacity.Value;
    }

    private void BtnCompareExit_Click(object sender, RoutedEventArgs e) => ExitCompare();

    private void UpdateCompareImages()
    {
        var source = ImageView.Source;
        CompareLeft.Source = source;
        CompareBase.Source = source;
        if (_media.Count == 0) return;
        CompareLeftLabel.Text = _media[_index].Name;
        if (_compareTargetIndex >= 0 && _compareTargetIndex < _media.Count)
            CompareRightLabel.Text = _media[_compareTargetIndex].Name;
    }

    private void UpdateCompareTargetText()
    {
        if (!_compareOn || _media.Count == 0) return;
        var currentName = _media[_index].Name;
        if (_compareTargetIndex >= 0 && _compareTargetIndex < _media.Count)
        {
            var target = _media[_compareTargetIndex];
            TxtCompareTarget.Text = $"当前：{currentName}  ↔  对比：{target.Name}";
            CompareRightLabel.Text = target.Name;
        }
        else
        {
            TxtCompareTarget.Text = "当前：" + currentName;
        }
        CompareLeftLabel.Text = currentName;
    }

    private async Task LoadCompareTargetAsync()
    {
        if (!_compareOn || _media.Count == 0) return;
        var version = ++_compareVersion;
        if (_compareTargetIndex < 0 || _compareTargetIndex >= _media.Count || _compareTargetIndex == _index) return;
        var target = _media[_compareTargetIndex];
        UpdateCompareTargetText();
        try
        {
            var bitmap = await Task.Run(() =>
            {
                try
                {
                    var full = _library.ToFullPath(target.RelativePath);
                    return LoadFullBitmap(full);
                }
                catch
                {
                    // 原生解码失败时退回系统预览缩略图
                    var path = _library.Thumbnails.GetThumbnail(target.RelativePath, 1024);
                    return path is null ? null : LoadBitmapFile(path, 1024);
                }
            });
            if (version != _compareVersion || !_compareOn) return;
            if (bitmap is null)
            {
                ShowError("无法加载对比图片：" + target.Name);
                return;
            }
            CompareRight.Source = bitmap;
            CompareTop.Source = bitmap;
        }
        catch (Exception ex)
        {
            if (version == _compareVersion && _compareOn) ShowError("无法加载对比图片：" + ex.Message);
        }
    }

    // ---------- 顶部栏与快捷键 ----------

    private void BtnClose_Click(object sender, RoutedEventArgs e) => Close();

    private void BtnExternal_Click(object sender, RoutedEventArgs e)
    {
        if (_media.Count == 0) return;
        try
        {
            var full = _library.ToFullPath(_media[_index].RelativePath);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(full) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            ShowError("无法用系统程序打开：" + ex.Message);
        }
    }

    private void BtnPrev_Click(object sender, RoutedEventArgs e) => Previous();

    private void BtnNext_Click(object sender, RoutedEventArgs e) => Next();

    private void Previous()
    {
        if (_media.Count <= 1) return;
        _index = (_index - 1 + _media.Count) % _media.Count;
        LoadCurrent();
    }

    private void Next()
    {
        if (_media.Count <= 1) return;
        _index = (_index + 1) % _media.Count;
        LoadCurrent();
    }

    private void Window_KeyDown(object sender, KeyEventArgs e)
    {
        if (Keyboard.FocusedElement is ComboBox && e.Key is Key.Left or Key.Right or Key.Up or Key.Down) return;
        switch (e.Key)
        {
            case Key.Escape:
                if (_compareOn) ExitCompare();
                else if (_fullscreen) ToggleFullscreen();
                else Close();
                e.Handled = true;
                break;
            case Key.C:
                if (BtnCompare.IsEnabled) ToggleCompare();
                e.Handled = true;
                break;
            case Key.Left:
                if (_media.Count > 1)
                {
                    Previous();
                    e.Handled = true;
                }
                break;
            case Key.Right:
                if (_media.Count > 1)
                {
                    Next();
                    e.Handled = true;
                }
                break;
            case Key.Space:
                if (_isVideo)
                {
                    TogglePlay();
                    e.Handled = true;
                }
                else if (_media.Count > 1 && MediaTypes.IsImage(_media[_index]))
                {
                    ToggleSlideshow();
                    e.Handled = true;
                }
                break;
            case Key.PageUp:
                if (PdfHost.Visibility == Visibility.Visible)
                {
                    GoToPdfPage(_pdfCurrentPage - 1);
                    e.Handled = true;
                }
                break;
            case Key.PageDown:
                if (PdfHost.Visibility == Visibility.Visible)
                {
                    GoToPdfPage(_pdfCurrentPage + 1);
                    e.Handled = true;
                }
                break;
            case Key.R:
                RotateBy(90);
                e.Handled = true;
                break;
            case Key.F5:
                ToggleSlideshow();
                e.Handled = true;
                break;
            case Key.F11:
                ToggleFullscreen();
                e.Handled = true;
                break;
            case Key.I:
                ToggleInfo();
                e.Handled = true;
                break;
            case Key.D0:
                BtnFit_Click(sender, e);
                e.Handled = true;
                break;
            case Key.D1:
                BtnActual_Click(sender, e);
                e.Handled = true;
                break;
        }
    }
}

/// <summary>查看器底部胶片条项。</summary>
public sealed class FilmItem : INotifyPropertyChanged
{
    private BitmapSource? _thumb;

    public FilmItem(AssetItem item)
    {
        Item = item;
        KindGlyph = MediaTypes.IsVideo(item) ? "▶"
            : MediaTypes.IsAudio(item) ? "♪"
            : MediaTypes.IsPdf(item) ? "PDF"
            : MediaTypes.IsFont(item) ? "Aa"
            : MediaTypes.IsImage(item) ? ""
            : MediaTypes.IsText(item) || MediaTypes.IsExtractableDocument(item) ? "TXT"
            : "预览";
    }

    public AssetItem Item { get; }
    public string Name => Item.Name;
    public string KindGlyph { get; }

    public BitmapSource? Thumb
    {
        get => _thumb;
        set
        {
            if (ReferenceEquals(_thumb, value)) return;
            _thumb = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Thumb)));
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
}

/// <summary>内置文本查看器的一行。</summary>
public sealed class TextLineViewModel
{
    public TextLineViewModel(int number, string text)
    {
        NumberText = number.ToString(CultureInfo.InvariantCulture);
        Text = text;
    }

    public string NumberText { get; }
    public string Text { get; }
}

/// <summary>PDF 虚拟化页面列表中的一页。</summary>
public sealed class PdfPageItemViewModel : INotifyPropertyChanged
{
    private double _displayWidth;
    private double _displayHeight;
    private BitmapSource? _image;

    public PdfPageItemViewModel(int index, double aspectRatio, string label)
    {
        Index = index;
        AspectRatio = aspectRatio > 0 ? aspectRatio : 1.414;
        Label = label;
    }

    public int Index { get; }
    public double AspectRatio { get; }
    public string Label { get; }

    public double DisplayWidth
    {
        get => _displayWidth;
        set
        {
            if (Math.Abs(_displayWidth - value) < 0.01) return;
            _displayWidth = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(DisplayWidth)));
        }
    }

    public double DisplayHeight
    {
        get => _displayHeight;
        set
        {
            if (Math.Abs(_displayHeight - value) < 0.01) return;
            _displayHeight = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(DisplayHeight)));
        }
    }

    public BitmapSource? Image
    {
        get => _image;
        set
        {
            if (ReferenceEquals(_image, value)) return;
            _image = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Image)));
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
}
