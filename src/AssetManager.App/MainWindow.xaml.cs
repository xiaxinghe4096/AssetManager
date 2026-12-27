using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using AssetManager.Core;
using Microsoft.Win32;

namespace AssetManager.App;

public partial class MainWindow : Window
{
    private const string InternalPathsFormat = "AssetManager.InternalRelativePaths";

    private AssetLibrary? _library;
    private FolderNode? _rootNode;
    private FolderNode? _treeContextNode;
    private Point _treeDragStart;
    private FolderNode? _treeDragCandidate;
    private bool _treeDragArmed;
    private string _currentFolderRel = "";
    private AssetItemViewModel? _selectedVm;
    private AssetItem? _selectedItem;
    private AppConfig _config = new();
    private int _thumbDecodeSize = 192;

    private readonly DispatcherTimer _searchTimer;
    private readonly DispatcherTimer _watchRefreshTimer;
    private readonly DispatcherTimer _detailMediaTimer;
    private readonly SemaphoreSlim _thumbSemaphore = new(4, 4);
    private readonly ThumbnailMemoryCache _thumbBitmapCache = new(500);
    private CancellationTokenSource _thumbCts = new();
    private BrowserCaptureServer? _captureServer;
    private int _mediaWarmVersion;
    private AssetItem? _detailMediaItem;
    private bool _detailMediaIsAudio;
    private bool _detailMediaPlaying;
    private bool _detailSeeking;

    private bool _uiReady;
    private bool _suppressFilter;
    private bool _suppressTreeEvents;
    private bool _suppressSelection;
    private bool _pendingWatcherRefresh;
    private bool _loadingLibrary;
    private int _thumbGeneration;
    private int _previewGeneration;
    private int _listVersion;
    private int _statsVersion;

    private Point _dragStart;
    private AssetItemViewModel? _dragCandidate;
    private bool _dragArmed;
    private List<AssetItemViewModel>? _dragSelectionSnapshot;
    private string _lastDropHint = "";
    private string _pendingHintAfterRefresh = "";
    private string _pendingSelectAfterRefresh = "";
    private bool _deleting;

    // 鼠标框选状态
    private bool _marqueeCandidate;
    private bool _marqueeActive;
    private bool _marqueeCapturing;
    private bool _marqueeAdditive;
    private Point _marqueeStart;
    private HashSet<AssetItemViewModel> _marqueeBaseSelection = new();
    private List<AssetItemViewModel> _marqueeCurrentHits = new();

    private enum AiSmartAction
    {
        Rename,
        Describe,
        Tag,
        Classify,
        Full
    }

    // ---------- P0 新增状态 ----------
    private const string SmartFoldersSettingKey = "smart_folders";
    private FilterState _filter = new();
    private SortMode _sort = SortMode.NameAsc;
    private readonly ObservableCollection<SmartFolder> _smartFolders = new();
    private readonly List<string> _backStack = new();
    private readonly List<string> _forwardStack = new();
    private readonly List<UndoRecord> _undoStack = new();
    private readonly List<UndoRecord> _redoStack = new();
    private CancellationTokenSource? _importCts;
    private int _techGeneration;
    private bool _suppressSmartFolder;
    private bool _suppressSort;
    private bool _suppressBuiltin;
    private bool _suppressThumbSlider;
    private bool _listViewMode;
    private string _builtinView = "";
    private List<string> _knownTags = new();
    private List<TagFilterItem> _allTagFilters = new();
    private bool _suppressTagFilter;
    private string _tagSearchText = "";
    private AiGenerationInfo? _selectedAiInfo;
    private readonly ObservableCollection<SearchSuggestion> _searchSuggestions = new();
    private readonly List<Button> _starButtons = new();
    private static readonly SolidColorBrush StarBrush = new(Color.FromRgb(224, 168, 46));

    public MainWindow()
    {
        InitializeComponent();
        ListSmartFolders.ItemsSource = _smartFolders;
        ListSearchSuggest.ItemsSource = _searchSuggestions;
        BuildStarButtons();
        SourceInitialized += (_, _) => ThemeManager.SetWindowDarkTitleBar(this);

        _searchTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(350) };
        _searchTimer.Tick += (_, _) =>
        {
            _searchTimer.Stop();
            if (_uiReady && _library != null) _ = RefreshListAsync();
        };

        _watchRefreshTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(600) };
        _watchRefreshTimer.Tick += (_, _) =>
        {
            _watchRefreshTimer.Stop();
            if (!_pendingWatcherRefresh) return;
            _pendingWatcherRefresh = false;
            if (_library != null) RefreshTreeAndList();
        };

        _detailMediaTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        _detailMediaTimer.Tick += (_, _) => UpdateDetailMediaProgress();
    }

    // ---------- 生命周期 ----------

    private async void Window_Loaded(object sender, RoutedEventArgs e)
    {
        _config = ConfigStore.Load();
        _config.Llm ??= new LlmSettings();
        ApplyLeftPanelState();
        ApplyThumbnailSizeSetting();
        ApplySortFromConfig();
        ApplyViewModeFromConfig();
        _uiReady = true;
        var root = _config.ActiveLibraryRoot;
        if (!string.IsNullOrWhiteSpace(root) && Directory.Exists(root))
        {
            await LoadLibraryAsync(root);
        }
        else
        {
            TxtStatus.Text = "请点击“选择库根目录”，选择一个本地文件夹作为资产库。";
        }
    }

    private void Window_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        _searchTimer.Stop();
        _watchRefreshTimer.Stop();
        _detailMediaTimer.Stop();
        try { _thumbCts.Cancel(); _thumbCts.Dispose(); } catch { }
        _thumbBitmapCache.Clear();
        StopCaptureServer();
        try
        {
            DetailPlayer.Stop();
            DetailPlayer.Close();
        }
        catch
        {
            // 忽略关闭预览播放器时的异常
        }
        if (_library != null)
        {
            _library.IndexChanged -= OnLibraryIndexChanged;
            _library.Dispose();
            _library = null;
        }
    }

    private async Task LoadLibraryAsync(string rootPath)
    {
        if (_loadingLibrary) return;
        _loadingLibrary = true;
        try
        {
            StopCaptureServer();
            if (_library != null)
            {
                _library.IndexChanged -= OnLibraryIndexChanged;
                _library.Dispose();
                _library = null;
            }

            TxtStatus.Text = "正在打开库并扫描索引…";
            TxtRoot.Text = rootPath;
            TxtLocation.Text = "正在扫描…";
            ClearDetail();
            _suppressSelection = true;
            ListItems.ItemsSource = null;
            _suppressSelection = false;

            var lib = await Task.Run(() =>
            {
                var l = new AssetLibrary(rootPath);
                l.SyncNow();
                return l;
            });

            _library = lib;
            _config.ActiveLibraryRoot = lib.RootPath;
            ConfigStore.SetActiveRoot(lib.RootPath);
            lib.IndexChanged += OnLibraryIndexChanged;
            try { lib.StartWatching(); }
            catch (Exception ex) { TxtHint.Text = "文件监听启动失败：" + ex.Message; }

            TxtRoot.Text = lib.RootPath;
            _filter = new FilterState();
            _builtinView = "";
            SetBuiltinSelectionSilently(-1);
            _backStack.Clear();
            _forwardStack.Clear();
            _undoStack.Clear();
            _redoStack.Clear();
            UpdateUndoButton();
            ClearSearchSilently();
            RefreshKnownTags();
            LoadSmartFolders();
            _currentFolderRel = "";
            RebuildTree("");
            UpdateStatusFromStats();
            UpdateNavButtons();
            _ = WarmMediaIndexAsync(lib);
            StartCaptureServer();
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "打开库失败：" + ex.Message, "资产管理器", MessageBoxButton.OK, MessageBoxImage.Error);
            TxtStatus.Text = "打开库失败";
        }
        finally
        {
            _loadingLibrary = false;
        }
    }

    // ---------- 目录树 ----------

    private void RebuildTree(string selectRelative)
    {
        if (_library == null) return;

        _suppressTreeEvents = true;
        try
        {
            var rootInfo = new DirectoryInfo(_library.RootPath);
            var rootName = string.IsNullOrEmpty(rootInfo.Name) ? _library.RootPath : rootInfo.Name;
            _rootNode = new FolderNode(rootName, "", _library.RootPath, _library.Paths);
            TreeFolders.ItemsSource = new[] { _rootNode };
            _rootNode.IsExpanded = true;

            var target = FindAndExpand(_rootNode, selectRelative);
            if (target is not null) target.IsSelected = true;
            else _rootNode.IsSelected = true;
        }
        finally
        {
            _suppressTreeEvents = false;
        }

        ShowFolder(selectRelative);
    }

    private static FolderNode? FindAndExpand(FolderNode root, string relativePath)
    {
        var normalized = LibraryPaths.NormalizeRelative(relativePath);
        if (normalized.Length == 0) return root;

        var current = root;
        var combined = "";
        foreach (var segment in normalized.Split('/'))
        {
            combined = combined.Length == 0 ? segment : combined + "/" + segment;
            current.EnsureLoaded();
            var next = current.Children.FirstOrDefault(c =>
                !c.IsPlaceholder && c.RelativePath.Equals(combined, StringComparison.OrdinalIgnoreCase));
            if (next is null) return null;
            current.IsExpanded = true;
            current = next;
        }
        return current;
    }

    private void TreeFolders_SelectedItemChanged(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        if (_suppressTreeEvents || !_uiReady || _library == null) return;
        if (TreeFolders.SelectedItem is FolderNode node && !node.IsPlaceholder)
        {
            if (node.RelativePath.Equals(_currentFolderRel, StringComparison.OrdinalIgnoreCase) && !IsSearchMode())
                return;
            ClearAllFiltersSilently();
            NavigateToFolder(node.RelativePath, recordHistory: true, rebuildTree: false);
        }
    }

    private void ShowFolder(string relativePath)
    {
        if (_library == null) return;
        _currentFolderRel = LibraryPaths.NormalizeRelative(relativePath);
        UpdateBreadcrumb();
        _ = RefreshListAsync();
    }

    private void NavigateToFolder(string relativePath, bool recordHistory = true, bool rebuildTree = true)
    {
        if (_library == null) return;
        var target = LibraryPaths.NormalizeRelative(relativePath);
        if (recordHistory && !target.Equals(_currentFolderRel, StringComparison.OrdinalIgnoreCase))
        {
            _backStack.Add(_currentFolderRel);
            _forwardStack.Clear();
        }
        if (rebuildTree) RebuildTree(target);
        else ShowFolder(target);
        UpdateNavButtons();
    }

    private void GoBack()
    {
        if (_library == null || _backStack.Count == 0) return;
        var target = _backStack[^1];
        _backStack.RemoveAt(_backStack.Count - 1);
        _forwardStack.Add(_currentFolderRel);
        ClearAllFiltersSilently();
        RebuildTree(target);
        UpdateNavButtons();
    }

    private void GoForward()
    {
        if (_library == null || _forwardStack.Count == 0) return;
        var target = _forwardStack[^1];
        _forwardStack.RemoveAt(_forwardStack.Count - 1);
        _backStack.Add(_currentFolderRel);
        ClearAllFiltersSilently();
        RebuildTree(target);
        UpdateNavButtons();
    }

    private void UpdateNavButtons()
    {
        if (BtnBack is null) return;
        BtnBack.IsEnabled = _backStack.Count > 0;
        BtnForward.IsEnabled = _forwardStack.Count > 0;
    }

    private void UpdateBreadcrumb()
    {
        if (BreadcrumbPanel is null) return;
        BreadcrumbPanel.Children.Clear();
        if (_library is null) return;

        var rootName = new DirectoryInfo(_library.RootPath).Name;
        if (string.IsNullOrEmpty(rootName)) rootName = "库根目录";
        AddCrumb(rootName, "");
        if (_currentFolderRel.Length > 0)
        {
            var combined = "";
            foreach (var segment in _currentFolderRel.Split('/'))
            {
                combined = combined.Length == 0 ? segment : combined + "/" + segment;
                BreadcrumbPanel.Children.Add(new TextBlock
                {
                    Text = " / ",
                    VerticalAlignment = VerticalAlignment.Center,
                    Foreground = (Brush)FindResource("TextMutedBrush"),
                    FontSize = 12
                });
                AddCrumb(segment, combined);
            }
        }
    }

    private void AddCrumb(string text, string relativePath)
    {
        var button = new Button
        {
            Content = text,
            Style = (Style)FindResource("CrumbButton"),
            VerticalAlignment = VerticalAlignment.Center,
            FontSize = 12
        };
        button.Click += (_, _) => NavigateToFolder(relativePath);
        BreadcrumbPanel.Children.Add(button);
    }

    private void BtnBack_Click(object sender, RoutedEventArgs e) => GoBack();
    private void BtnForward_Click(object sender, RoutedEventArgs e) => GoForward();

    // ---------- 列表与搜索 ----------

    private bool IsSearchMode() =>
        !string.IsNullOrWhiteSpace(TxtSearch.Text)
        || (CmbType is not null && CmbType.SelectedIndex > 0)
        || _filter.IsActive
        || _builtinView.Length > 0;

    private SearchQuery BuildSearchQuery()
    {
        DateTime? afterUtc = UiHelpers.TryParseFilterDate(_filter.ModifiedAfter, false, out var after) ? after : null;
        DateTime? beforeUtc = UiHelpers.TryParseFilterDate(_filter.ModifiedBefore, true, out var before) ? before : null;
        DateTime? createdAfterUtc = null;
        bool unannotated = false;
        int? minRating = _filter.MinRating > 0 ? _filter.MinRating : null;
        long? minSize = _filter.MinSize;
        switch (_builtinView)
        {
            case "recent": afterUtc = DateTime.UtcNow.AddDays(-7); break;
            case "week": createdAfterUtc = DateTime.UtcNow.AddDays(-7); break;
            case "rating": minRating = 4; break;
            case "unannotated": unannotated = true; break;
            case "large": minSize = 50L * 1024 * 1024; break;
        }
        return new SearchQuery
        {
            Text = TxtSearch.Text.Trim() is { Length: > 0 } text ? text : null,
            Extensions = SelectedExtensions(),
            Tags = _filter.Tags.Count > 0 ? _filter.Tags : null,
            TagMatchAny = _filter.TagMatchAny,
            MinRating = minRating,
            MinSize = minSize,
            MaxSize = _filter.MaxSize,
            ModifiedAfterUtc = afterUtc,
            ModifiedBeforeUtc = beforeUtc,
            CreatedAfterUtc = createdAfterUtc,
            UnannotatedOnly = unannotated,
            AiOnly = _filter.AiOnly ? true : null,
            AiModel = string.IsNullOrWhiteSpace(_filter.AiModel) ? null : _filter.AiModel.Trim(),
            PromptText = string.IsNullOrWhiteSpace(_filter.PromptKeyword) ? null : _filter.PromptKeyword.Trim(),
            Orientation = string.IsNullOrWhiteSpace(_filter.Orientation) ? null : _filter.Orientation,
            MinWidth = _filter.MinWidth,
            MinHeight = _filter.MinHeight,
            Color = string.IsNullOrWhiteSpace(_filter.Color) ? null : _filter.Color,
            MinDuration = _filter.MinDuration,
            Limit = 5000
        };
    }

    /// <summary>目录读取 / 搜索放到后台线程，大目录或大量结果也不会阻塞界面。</summary>
    private async Task RefreshListAsync()
    {
        var lib = _library;
        if (lib is null) return;

        var version = ++_listVersion;
        var searchMode = IsSearchMode();
        var folder = _currentFolderRel;

        try
        {
            if (searchMode)
            {
                TxtLocation.Text = "正在搜索…";
                var query = BuildSearchQuery();
                var results = await Task.Run(() => lib.Search(query));
                if (version != _listVersion || !ReferenceEquals(_library, lib)) return;
                var sorted = ItemSorter.Sort(results, _sort);
                var suffix = _filter.IsActive ? $" · 筛选：{_filter.Summary}" : "";
                if (_builtinView.Length > 0 && ListBuiltinViews.SelectedItem is ListBoxItem bi)
                    suffix = $" · 快速视图：{bi.Content}";
                BindItems(sorted, $"搜索结果（库内全部目录）：{results.Count} 项{suffix}");
            }
            else
            {
                var location = folder.Length == 0 ? "库根目录" : folder;
                TxtLocation.Text = $"正在读取：{location}…";
                var contents = await Task.Run(() => lib.ListFolderContents(folder));
                if (version != _listVersion || !ReferenceEquals(_library, lib)) return;
                var sorted = ItemSorter.Sort(contents.Items, _sort);
                var more = contents.HasMore ? "，仅显示前 " + contents.Items.Count + " 项" : "";
                BindItems(sorted, $"当前位置：{location}（{contents.Items.Count} 项{more}）", folder);
            }
        }
        catch (Exception ex)
        {
            if (version == _listVersion)
            {
                TxtLocation.Text = "读取失败";
                TxtStatus.Text = "读取失败：" + ex.Message;
            }
        }
    }

    private IReadOnlyList<string>? SelectedExtensions() => CmbType?.SelectedIndex switch
    {
        1 => MediaTypes.ImageExtensions,
        2 => MediaTypes.VideoExtensions,
        3 => MediaTypes.DocumentExtensions,
        4 => MediaTypes.FontExtensions,
        _ => null
    };

    private void BindItems(IReadOnlyList<AssetItem> items, string locationText, string? locationBaseRel = null)
    {
        CancelMarquee();
        _thumbGeneration++;
        var previousCts = _thumbCts;
        _thumbCts = new CancellationTokenSource();
        try { previousCts.Cancel(); previousCts.Dispose(); } catch { }

        var vms = items.Select(i => CreateItemViewModel(i, locationBaseRel)).ToList();

        _suppressSelection = true;
        ListItems.ItemsSource = vms;
        _suppressSelection = false;

        EmptyStatePanel.Visibility = vms.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        TxtEmptyState.Text = IsSearchMode() ? "没有匹配的内容" : "这里还没有文件";
        UpdateBatchBar();
        TxtLocation.Text = locationText;
        ClearDetail();
        if (_pendingSelectAfterRefresh.Length > 0)
        {
            var pendingRel = _pendingSelectAfterRefresh;
            _pendingSelectAfterRefresh = "";
            var target = vms.FirstOrDefault(v => v.RelativePath.Equals(pendingRel, StringComparison.OrdinalIgnoreCase));
            if (target is not null)
            {
                _suppressSelection = true;
                try
                {
                    ListItems.SelectedItem = target;
                    ListItems.ScrollIntoView(target);
                }
                finally
                {
                    _suppressSelection = false;
                }
                ShowItemDetail(target);
            }
        }
        if (_pendingHintAfterRefresh.Length > 0)
        {
            TxtHint.Text = _pendingHintAfterRefresh;
            _pendingHintAfterRefresh = "";
        }
        RebuildFilterChips();
    }

    private static AssetItemViewModel CreateItemViewModel(AssetItem item, string? locationBaseRel)
    {
        var vm = new AssetItemViewModel(item);
        if (locationBaseRel is null) return vm;
        var parent = LibraryPaths.GetParent(item.RelativePath);
        if (parent.Equals(locationBaseRel, StringComparison.OrdinalIgnoreCase)) return vm;
        var prefix = locationBaseRel.Length == 0 ? "" : locationBaseRel + "/";
        vm.LocationHint = prefix.Length > 0 && parent.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            ? parent[prefix.Length..]
            : parent;
        return vm;
    }

    private void ThumbTile_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement element && element.DataContext is AssetItemViewModel vm)
        {
            vm.Attach();
            RequestThumbnail(vm);
        }
    }

    private void ThumbTile_Unloaded(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement element && element.DataContext is AssetItemViewModel vm)
            vm.Detach();
    }

    private void ThumbTile_DataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is AssetItemViewModel vm)
        {
            vm.Attach();
            RequestThumbnail(vm);
        }
    }

    /// <summary>只有当条目容器进入可视区域时才排队生成缩略图（虚拟化面板 + 并发限制 + 取消离线任务）。</summary>
    private void RequestThumbnail(AssetItemViewModel vm)
    {
        var lib = _library;
        if (lib is null || !vm.IsAttached || !vm.TryBeginThumbnailLoad(out var loadId)) return;
        _ = LoadThumbnailAsync(lib, vm, _thumbGeneration, _thumbDecodeSize, loadId, _thumbCts.Token);
    }

    private async Task LoadThumbnailAsync(AssetLibrary lib, AssetItemViewModel vm, int generation, int decodeSize,
        int loadId, CancellationToken token)
    {
        try
        {
            await _thumbSemaphore.WaitAsync(token);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        try
        {
            if (generation != _thumbGeneration || !vm.IsAttached || !vm.IsCurrentLoad(loadId)) return;
            var rel = vm.RelativePath;
            var fontPreviewText = _config.FontPreviewText;
            string? path;
            if (vm.IsDirectory)
                path = await Task.Run(() => lib.Thumbnails.GetFolderPreview(rel, decodeSize), token);
            else
                path = await Task.Run(() => lib.Thumbnails.GetThumbnail(rel, decodeSize, fontPreviewText), token);
            if (generation != _thumbGeneration || !vm.IsAttached || !vm.IsCurrentLoad(loadId)) return;
            if (path is null)
            {
                vm.FailThumbnailLoad(loadId);
                return;
            }

            var cacheKey = path + "|" + decodeSize;
            var cached = _thumbBitmapCache.TryGet(cacheKey);
            if (cached is not null)
            {
                vm.SetThumbnail(cached, loadId);
                return;
            }

            var bitmap = await Task.Run(() => LoadBitmap(path, decodeSize), token);
            if (generation != _thumbGeneration || !vm.IsAttached || !vm.IsCurrentLoad(loadId)) return;
            if (bitmap is null)
            {
                vm.FailThumbnailLoad(loadId);
            }
            else
            {
                _thumbBitmapCache.Add(cacheKey, bitmap);
                vm.SetThumbnail(bitmap, loadId);
            }
        }
        catch (OperationCanceledException)
        {
            // 切换目录或条目已离开视口，放弃本次加载
        }
        catch
        {
            if (generation == _thumbGeneration && vm.IsAttached) vm.FailThumbnailLoad(loadId);
        }
        finally
        {
            _thumbSemaphore.Release();
        }
    }

    private static BitmapSource? LoadBitmap(string path, int decodeWidth)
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

    private void TxtSearch_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!_uiReady || _suppressFilter) return;
        ClearBuiltinViewSilently();
        _searchTimer.Stop();
        _searchTimer.Start();
        if (TxtSearch.IsKeyboardFocusWithin) ShowSearchPopup();
    }

    private void TxtSearch_GotKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (!_uiReady) return;
        ShowSearchPopup();
    }

    private void TxtSearch_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (!TxtSearch.IsKeyboardFocusWithin && !ListSearchSuggest.IsKeyboardFocusWithin)
                SearchPopup.IsOpen = false;
        }), DispatcherPriority.Input);
    }

    private void SearchPopup_Closed(object? sender, EventArgs e)
    {
        ListSearchSuggest.SelectedIndex = -1;
    }

    private void ShowSearchPopup()
    {
        if (!_uiReady || _suppressFilter) return;
        var query = TxtSearch.Text.Trim();
        _searchSuggestions.Clear();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        const int max = 12;

        void Add(string value, string kind)
        {
            if (_searchSuggestions.Count >= max) return;
            if (string.IsNullOrWhiteSpace(value)) return;
            if (query.Length > 0 && !value.Contains(query, StringComparison.OrdinalIgnoreCase)) return;
            if (!seen.Add(value)) return;
            _searchSuggestions.Add(new SearchSuggestion(value, kind));
        }

        foreach (var item in _config.SearchHistory ?? new List<string>())
        {
            if (_searchSuggestions.Count >= max) break;
            Add(item, "历史");
        }
        foreach (var tag in _knownTags) Add(tag, "标签");
        if (ListItems.ItemsSource is IEnumerable<AssetItemViewModel> vms)
        {
            foreach (var vm in vms)
            {
                if (_searchSuggestions.Count >= max) break;
                if (!vm.IsDirectory) Add(vm.Name, "文件");
            }
        }

        if (_searchSuggestions.Count == 0)
        {
            SearchPopup.IsOpen = false;
            return;
        }
        ListSearchSuggest.SelectedIndex = -1;
        SearchPopup.IsOpen = true;
    }

    private void MoveSearchSuggestion(int delta)
    {
        if (_searchSuggestions.Count == 0) return;
        var index = ListSearchSuggest.SelectedIndex + delta;
        if (index < 0) index = _searchSuggestions.Count - 1;
        if (index >= _searchSuggestions.Count) index = 0;
        ListSearchSuggest.SelectedIndex = index;
        ListSearchSuggest.ScrollIntoView(_searchSuggestions[index]);
    }

    private void SearchSuggest_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is not DependencyObject source) return;
        if (FindAncestor<ListBoxItem>(source)?.DataContext is not SearchSuggestion suggestion) return;
        e.Handled = true;
        ApplySearchSuggestion(suggestion);
    }

    private void ApplySearchSuggestion(SearchSuggestion suggestion)
    {
        _suppressFilter = true;
        try { TxtSearch.Text = suggestion.Text; }
        finally { _suppressFilter = false; }
        ClearBuiltinViewSilently();
        _searchTimer.Stop();
        SearchPopup.IsOpen = false;
        RecordSearch(suggestion.Text);
        if (_library != null) _ = RefreshListAsync();
        TxtSearch.CaretIndex = TxtSearch.Text.Length;
    }

    private void RecordSearch(string? raw)
    {
        var text = (raw ?? "").Trim();
        if (text.Length == 0) return;
        var history = _config.SearchHistory ??= new List<string>();
        var existing = history.FindIndex(h => h.Equals(text, StringComparison.OrdinalIgnoreCase));
        if (existing == 0) return;
        if (existing > 0) history.RemoveAt(existing);
        history.Insert(0, text);
        while (history.Count > 10) history.RemoveAt(history.Count - 1);
        try { ConfigStore.Save(_config); } catch { }
    }

    private void TxtSearch_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Down && SearchPopup.IsOpen)
        {
            MoveSearchSuggestion(1);
            e.Handled = true;
            return;
        }
        if (e.Key == Key.Up && SearchPopup.IsOpen)
        {
            MoveSearchSuggestion(-1);
            e.Handled = true;
            return;
        }
        if (e.Key == Key.Escape && SearchPopup.IsOpen)
        {
            SearchPopup.IsOpen = false;
            e.Handled = true;
            return;
        }
        if (e.Key != Key.Enter) return;
        if (SearchPopup.IsOpen && ListSearchSuggest.SelectedItem is SearchSuggestion suggestion)
        {
            e.Handled = true;
            ApplySearchSuggestion(suggestion);
            return;
        }
        _searchTimer.Stop();
        SearchPopup.IsOpen = false;
        RecordSearch(TxtSearch.Text);
        if (_library != null) _ = RefreshListAsync();
    }

    private void Filter_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!_uiReady || _suppressFilter) return;
        ClearBuiltinViewSilently();
        _searchTimer.Stop();
        _searchTimer.Start();
    }

    private void SetBuiltinSelectionSilently(int index)
    {
        if (ListBuiltinViews is null) return;
        _suppressBuiltin = true;
        try { ListBuiltinViews.SelectedIndex = index; }
        finally { _suppressBuiltin = false; }
    }

    private void ClearBuiltinViewSilently()
    {
        if (_builtinView.Length == 0 && (ListBuiltinViews is null || ListBuiltinViews.SelectedIndex < 0)) return;
        _builtinView = "";
        SetBuiltinSelectionSilently(-1);
    }

    private void ClearSearchSilently()
    {
        if (SearchPopup is not null) SearchPopup.IsOpen = false;
        _suppressFilter = true;
        try
        {
            TxtSearch.Text = "";
            if (CmbType is not null) CmbType.SelectedIndex = 0;
        }
        finally
        {
            _suppressFilter = false;
        }
        _searchTimer.Stop();
    }

    private void ClearAllFiltersSilently()
    {
        ClearSearchSilently();
        _filter = new FilterState();
        SetQuickAiSilently(false);
        SyncTagFilterSelection();
        SetSmartFolderSelectionSilently(-1);
        ClearBuiltinViewSilently();
    }

    private void SetQuickAiSilently(bool value)
    {
        if (ChkAiOnly is null) return;
        _suppressFilter = true;
        try { ChkAiOnly.IsChecked = value; }
        finally { _suppressFilter = false; }
    }

    private void QuickAiOnly_Changed(object sender, RoutedEventArgs e)
    {
        if (!_uiReady || _suppressFilter) return;
        _filter.AiOnly = ChkAiOnly.IsChecked == true;
        ClearBuiltinViewSilently();
        _searchTimer.Stop();
        if (_library != null) _ = RefreshListAsync();
    }

    private void SetSmartFolderSelectionSilently(int index)
    {
        if (ListSmartFolders is null) return;
        _suppressSmartFolder = true;
        try { ListSmartFolders.SelectedIndex = index; }
        finally { _suppressSmartFolder = false; }
    }

    // ---------- 筛选 / 排序 / 智能文件夹 ----------

    private void BtnFilter_Click(object sender, RoutedEventArgs e)
    {
        if (_library == null) return;
        List<string>? knownTags = null;
        try
        {
            knownTags = _library.Store.GetAllMetadata().Values
                .SelectMany(m => m.Tags)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(t => t, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        catch
        {
            // 读取标签建议失败不影响筛选
        }

        List<string>? knownModels = null;
        try { knownModels = _library.GetAiModels().ToList(); }
        catch { /* 读取模型建议失败不影响筛选 */ }

        var dialog = new FilterDialog(_filter, knownTags, knownModels) { Owner = this };
        if (dialog.ShowDialog() != true) return;
        _filter = dialog.Result;
        SetQuickAiSilently(_filter.AiOnly);
        SyncTagFilterSelection();
        SetSmartFolderSelectionSilently(-1);
        ClearBuiltinViewSilently();
        _ = RefreshListAsync();
    }

    private void BtnClearFilter_Click(object sender, RoutedEventArgs e)
    {
        if (_library == null) return;
        ClearAllFiltersSilently();
        _ = RefreshListAsync();
    }

    private static SortMode SortFromIndex(int index) => index switch
    {
        1 => SortMode.NameDesc,
        2 => SortMode.ModifiedDesc,
        3 => SortMode.ModifiedAsc,
        4 => SortMode.SizeDesc,
        5 => SortMode.SizeAsc,
        6 => SortMode.TypeAsc,
        7 => SortMode.RatingDesc,
        8 => SortMode.ResolutionDesc,
        9 => SortMode.ResolutionAsc,
        10 => SortMode.ColorSort,
        _ => SortMode.NameAsc
    };

    private static int SortToIndex(SortMode mode) => mode switch
    {
        SortMode.NameDesc => 1,
        SortMode.ModifiedDesc => 2,
        SortMode.ModifiedAsc => 3,
        SortMode.SizeDesc => 4,
        SortMode.SizeAsc => 5,
        SortMode.TypeAsc => 6,
        SortMode.RatingDesc => 7,
        SortMode.ResolutionDesc => 8,
        SortMode.ResolutionAsc => 9,
        SortMode.ColorSort => 10,
        _ => 0
    };

    private static SortMode ParseSortKey(string? key) => key switch
    {
        "name_desc" => SortMode.NameDesc,
        "modified_desc" => SortMode.ModifiedDesc,
        "modified_asc" => SortMode.ModifiedAsc,
        "size_desc" => SortMode.SizeDesc,
        "size_asc" => SortMode.SizeAsc,
        "type_asc" => SortMode.TypeAsc,
        "rating_desc" => SortMode.RatingDesc,
        "resolution_desc" => SortMode.ResolutionDesc,
        "resolution_asc" => SortMode.ResolutionAsc,
        "color" => SortMode.ColorSort,
        _ => SortMode.NameAsc
    };

    private static string SortKey(SortMode mode) => mode switch
    {
        SortMode.NameDesc => "name_desc",
        SortMode.ModifiedDesc => "modified_desc",
        SortMode.ModifiedAsc => "modified_asc",
        SortMode.SizeDesc => "size_desc",
        SortMode.SizeAsc => "size_asc",
        SortMode.TypeAsc => "type_asc",
        SortMode.RatingDesc => "rating_desc",
        SortMode.ResolutionDesc => "resolution_desc",
        SortMode.ResolutionAsc => "resolution_asc",
        SortMode.ColorSort => "color",
        _ => "name_asc"
    };

    private void ApplySortFromConfig()
    {
        _sort = ParseSortKey(_config.Sort);
        if (CmbSort is null) return;
        _suppressSort = true;
        try { CmbSort.SelectedIndex = SortToIndex(_sort); }
        finally { _suppressSort = false; }
    }

    private void CmbSort_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_uiReady || _suppressSort) return;
        _sort = SortFromIndex(CmbSort.SelectedIndex);
        _config.Sort = SortKey(_sort);
        try { ConfigStore.Save(_config); } catch { }
        if (_library != null) _ = RefreshListAsync();
    }

    private void LoadSmartFolders()
    {
        _smartFolders.Clear();
        if (_library is null)
        {
            RefreshSmartFolderSectionVisibility();
            return;
        }
        try
        {
            var json = _library.Store.GetSetting(SmartFoldersSettingKey);
            if (string.IsNullOrWhiteSpace(json))
            {
                RefreshSmartFolderSectionVisibility();
                return;
            }
            var list = JsonSerializer.Deserialize<List<SmartFolder>>(json, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            if (list is not null)
            {
                foreach (var sf in list)
                    if (!string.IsNullOrWhiteSpace(sf.Name)) _smartFolders.Add(sf);
            }
        }
        catch
        {
            // 智能文件夹配置损坏时忽略
        }
        RefreshSmartFolderSectionVisibility();
    }

    private void SaveSmartFolders()
    {
        if (_library is null) return;
        try
        {
            var json = JsonSerializer.Serialize(_smartFolders.ToList());
            _library.Store.SetSetting(SmartFoldersSettingKey, json);
        }
        catch (Exception ex)
        {
            TxtHint.Text = "保存智能文件夹失败：" + ex.Message;
        }
    }

    private void ListSmartFolders_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressSmartFolder || !_uiReady || _library == null) return;
        if (ListSmartFolders.SelectedItem is SmartFolder folder) ApplySmartFolder(folder);
    }

    private void ApplySmartFolder(SmartFolder folder)
    {
        _suppressFilter = true;
        try
        {
            TxtSearch.Text = folder.Text ?? "";
            if (CmbType is not null) CmbType.SelectedIndex = Math.Clamp(folder.TypeIndex, 0, 4);
        }
        finally
        {
            _suppressFilter = false;
        }
        _filter = new FilterState
        {
            Tags = (folder.Tags ?? new List<string>()).Where(t => !string.IsNullOrWhiteSpace(t)).ToList(),
            TagMatchAny = folder.TagMatchAny,
            MinRating = Math.Clamp(folder.MinRating, 0, 5),
            ModifiedAfter = folder.ModifiedAfter ?? "",
            ModifiedBefore = folder.ModifiedBefore ?? "",
            MinSize = folder.MinSize,
            MaxSize = folder.MaxSize,
            AiOnly = folder.AiOnly,
            AiModel = folder.AiModel ?? "",
            PromptKeyword = folder.PromptKeyword ?? "",
            Orientation = folder.Orientation ?? "",
            MinWidth = folder.MinWidth,
            MinHeight = folder.MinHeight,
            Color = folder.Color ?? "",
            MinDuration = folder.MinDuration
        };
        SetQuickAiSilently(_filter.AiOnly);
        SyncTagFilterSelection();
        _searchTimer.Stop();
        ClearBuiltinViewSilently();
        if (_library != null) _ = RefreshListAsync();
    }

    private void ListSmartFolders_PreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        var item = FindAncestor<ListBoxItem>(e.OriginalSource as DependencyObject);
        if (item is null) return;
        _suppressSmartFolder = true;
        try { ListSmartFolders.SelectedItem = item.DataContext; }
        finally { _suppressSmartFolder = false; }
    }

    private void SmartFolderApply_Click(object sender, RoutedEventArgs e)
    {
        if (ListSmartFolders.SelectedItem is SmartFolder folder) ApplySmartFolder(folder);
    }

    private void SmartFolderDelete_Click(object sender, RoutedEventArgs e)
    {
        if (ListSmartFolders.SelectedItem is not SmartFolder folder) return;
        _smartFolders.Remove(folder);
        SetSmartFolderSelectionSilently(-1);
        SaveSmartFolders();
        RefreshSmartFolderSectionVisibility();
        TxtHint.Text = $"已删除智能文件夹：{folder.Name}";
    }

    private void BtnSaveSmartFolder_Click(object sender, RoutedEventArgs e)
    {
        if (_library == null) return;
        if (!IsSearchMode())
        {
            var confirm = MessageBox.Show(this, "当前没有搜索或筛选条件，保存后会匹配当前整个库的全部内容。仍要保存吗？",
                "保存为智能文件夹", MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (confirm != MessageBoxResult.Yes) return;
        }

        var defaultName = string.IsNullOrWhiteSpace(TxtSearch.Text)
            ? $"智能文件夹 {_smartFolders.Count + 1}"
            : TxtSearch.Text.Trim();
        var name = PromptText("保存为智能文件夹", "名称（会显示在左侧智能文件夹列表）", defaultName);
        if (string.IsNullOrWhiteSpace(name)) return;

        var folder = new SmartFolder
        {
            Name = name.Trim(),
            Text = TxtSearch.Text.Trim(),
            TypeIndex = CmbType?.SelectedIndex ?? 0,
            Tags = _filter.Tags.ToList(),
            TagMatchAny = _filter.TagMatchAny,
            MinRating = _filter.MinRating,
            ModifiedAfter = _filter.ModifiedAfter,
            ModifiedBefore = _filter.ModifiedBefore,
            MinSize = _filter.MinSize,
            MaxSize = _filter.MaxSize,
            AiOnly = _filter.AiOnly,
            AiModel = _filter.AiModel,
            PromptKeyword = _filter.PromptKeyword,
            Orientation = _filter.Orientation,
            MinWidth = _filter.MinWidth,
            MinHeight = _filter.MinHeight,
            Color = _filter.Color,
            MinDuration = _filter.MinDuration
        };
        var existing = _smartFolders.FirstOrDefault(x => x.Name.Equals(folder.Name, StringComparison.OrdinalIgnoreCase));
        if (existing is not null) _smartFolders.Remove(existing);
        _smartFolders.Add(folder);
        SaveSmartFolders();
        // 保存后展开智能文件夹区，方便立即看到新条目
        _config.LeftSmartFoldersCollapsed = false;
        SaveConfigQuietly();
        ApplyLeftPanelState();
        TxtHint.Text = $"已保存智能文件夹：{folder.Name}";
        TxtStatus.Text = TxtHint.Text;
    }

    private void RefreshTreeAndList()
    {
        if (_library == null) return;
        _library.InvalidateCaches();
        var select = _currentFolderRel;
        _suppressTreeEvents = true;
        RebuildTree(select);
        UpdateStatusFromStats();
    }

    // ---------- 快速视图 / 视图切换 / 缩略图大小 ----------

    private void ListBuiltinViews_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressBuiltin || !_uiReady || _library == null) return;
        var index = ListBuiltinViews.SelectedIndex;
        if (index < 0 || index >= 5) return;
        ClearSearchSilently();
        _filter = new FilterState();
        SetQuickAiSilently(false);
        SyncTagFilterSelection();
        SetSmartFolderSelectionSilently(-1);
        _builtinView = index switch
        {
            0 => "recent",
            1 => "week",
            2 => "rating",
            3 => "unannotated",
            4 => "large",
            _ => ""
        };
        _ = RefreshListAsync();
    }

    private void ApplyViewModeFromConfig()
    {
        _listViewMode = string.Equals(_config.ViewMode, "list", StringComparison.OrdinalIgnoreCase);
        ApplyViewMode();
    }

    private void ApplyViewMode()
    {
        if (ListItems is null) return;
        ListItems.ItemsPanel = (ItemsPanelTemplate)FindResource(_listViewMode ? "ListPanelTemplate" : "GridPanelTemplate");
        ListItems.ItemTemplate = (DataTemplate)FindResource(_listViewMode ? "ListItemTemplate" : "GridItemTemplate");
        ListItems.ItemContainerStyle = (Style)FindResource(_listViewMode ? "AssetListRowStyle" : "AssetItemStyle");
        BtnToggleView.Content = _listViewMode ? "网格视图" : "列表视图";
        ThumbSizeSlider.IsEnabled = !_listViewMode;
    }

    private void BtnToggleView_Click(object sender, RoutedEventArgs e)
    {
        _listViewMode = !_listViewMode;
        _config.ViewMode = _listViewMode ? "list" : "grid";
        try { ConfigStore.Save(_config); } catch { }
        ApplyViewMode();
    }

    private void ThumbSizeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_uiReady || _suppressThumbSlider) return;
        var width = Math.Round(ThumbSizeSlider.Value);
        _config.ThumbSizePx = (int)width;
        ApplyThumbResources(width);
        try { ConfigStore.Save(_config); } catch { }
    }

    private void ApplyThumbResources(double width)
    {
        var imageHeight = Math.Round(width * 0.7);
        Resources["ThumbItemWidth"] = width;
        Resources["ThumbImageHeight"] = imageHeight;
        Resources["ThumbTileWidth"] = width + 4;
        Resources["ThumbTileHeight"] = imageHeight + 78;
        _thumbDecodeSize = Math.Max(128, (int)Math.Round(width * 1.3));
    }

    // ---------- 筛选标签 / 批量操作栏 ----------

    private void RebuildFilterChips()
    {
        if (FilterChipsPanel is null) return;
        FilterChipsPanel.Children.Clear();

        void AddChip(string text, Action remove)
        {
            var button = new Button
            {
                Content = text + "  ×",
                Style = (Style)FindResource("ChipButton"),
                Focusable = false,
                ToolTip = "点击移除该条件"
            };
            button.Click += (_, _) =>
            {
                remove();
                if (_library != null) _ = RefreshListAsync();
            };
            FilterChipsPanel.Children.Add(button);
        }

        if (_library is null)
        {
            FilterChipsPanel.Visibility = Visibility.Collapsed;
            return;
        }

        if (_builtinView.Length > 0 && ListBuiltinViews.SelectedItem is ListBoxItem builtin)
            AddChip("快速视图：" + builtin.Content, () =>
            {
                _builtinView = "";
                SetBuiltinSelectionSilently(-1);
            });

        var searchText = TxtSearch.Text.Trim();
        if (searchText.Length > 0)
            AddChip("搜索：" + searchText, () =>
            {
                _suppressFilter = true;
                try { TxtSearch.Text = ""; } finally { _suppressFilter = false; }
                _searchTimer.Stop();
            });

        if (CmbType is not null && CmbType.SelectedIndex > 0 && CmbType.SelectedItem is ComboBoxItem typeItem)
            AddChip("类型：" + typeItem.Content, () =>
            {
                _suppressFilter = true;
                try { CmbType.SelectedIndex = 0; } finally { _suppressFilter = false; }
            });

        foreach (var tag in _filter.Tags.ToList())
        {
            var captured = tag;
            AddChip("标签：" + captured, () =>
            {
                _filter.Tags.RemoveAll(t => t.Equals(captured, StringComparison.OrdinalIgnoreCase));
                SyncTagFilterSelection();
                SetSmartFolderSelectionSilently(-1);
            });
        }
        if (_filter.MinRating > 0)
            AddChip($"评分 ≥ {_filter.MinRating} 星", () => _filter.MinRating = 0);
        if (!string.IsNullOrWhiteSpace(_filter.ModifiedAfter))
            AddChip("修改 ≥ " + _filter.ModifiedAfter, () => _filter.ModifiedAfter = "");
        if (!string.IsNullOrWhiteSpace(_filter.ModifiedBefore))
            AddChip("修改 ≤ " + _filter.ModifiedBefore, () => _filter.ModifiedBefore = "");
        if (_filter.MinSize.HasValue)
            AddChip("大小 ≥ " + UiHelpers.FormatSize(_filter.MinSize.Value), () => _filter.MinSize = null);
        if (_filter.MaxSize.HasValue)
            AddChip("大小 ≤ " + UiHelpers.FormatSize(_filter.MaxSize.Value), () => _filter.MaxSize = null);
        if (_filter.AiOnly)
            AddChip("仅 AI 生成", () =>
            {
                _filter.AiOnly = false;
                SetQuickAiSilently(false);
            });
        if (!string.IsNullOrWhiteSpace(_filter.AiModel))
            AddChip("AI 模型：" + _filter.AiModel, () => _filter.AiModel = "");
        if (!string.IsNullOrWhiteSpace(_filter.PromptKeyword))
            AddChip("提示词：" + _filter.PromptKeyword, () => _filter.PromptKeyword = "");
        if (!string.IsNullOrWhiteSpace(_filter.Orientation))
            AddChip("方向：" + FilterLabels.OrientationName(_filter.Orientation), () => _filter.Orientation = "");
        if (_filter.MinWidth.HasValue)
            AddChip($"宽度 ≥ {_filter.MinWidth}px", () => _filter.MinWidth = null);
        if (_filter.MinHeight.HasValue)
            AddChip($"高度 ≥ {_filter.MinHeight}px", () => _filter.MinHeight = null);
        if (!string.IsNullOrWhiteSpace(_filter.Color))
            AddChip("主色调：" + FilterLabels.ColorName(_filter.Color), () => _filter.Color = "");
        if (_filter.MinDuration.HasValue)
            AddChip($"时长 ≥ {_filter.MinDuration:0.#}s", () => _filter.MinDuration = null);

        FilterChipsPanel.Visibility = FilterChipsPanel.Children.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdateBatchBar()
    {
        if (BatchBar is null) return;
        var count = ListItems.SelectedItems.Count;
        BatchBar.Visibility = count > 1 ? Visibility.Visible : Visibility.Collapsed;
        if (count > 1) TxtBatchCount.Text = $"已选择 {count} 项";
    }

    private void BtnClearSelection_Click(object sender, RoutedEventArgs e)
    {
        ListItems.UnselectAll();
        UpdateBatchBar();
        ClearDetail();
    }

    private void BtnBatchCopyPaths_Click(object sender, RoutedEventArgs e)
    {
        if (_library is null) return;
        var selected = SelectedItemViewModels();
        if (selected.Count == 0) { TxtHint.Text = "请先选择要复制路径的项"; return; }
        var lines = new List<string>();
        foreach (var vm in selected)
        {
            try { lines.Add(_library.ToFullPath(vm.RelativePath)); }
            catch { lines.Add(vm.RelativePath); }
        }
        CopyText(string.Join("\n", lines), $"已复制 {lines.Count} 条完整路径");
    }

    // ---------- 常用标签 / 星级评分 ----------

    private void RefreshKnownTags()
    {
        if (_library is null)
        {
            _knownTags = new List<string>();
            RefreshTagFilters();
            return;
        }
        try
        {
            _knownTags = _library.GetTagCounts()
                .OrderByDescending(kv => kv.Value)
                .ThenBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
                .Select(kv => kv.Key)
                .Take(24)
                .ToList();
        }
        catch
        {
            _knownTags = new List<string>();
        }
        RefreshTagFilters();
        RebuildTagChips();
    }

    // ---------- 左侧标签筛选器 ----------

    private void RefreshTagFilters()
    {
        if (ListTagFilters is null) return;
        _suppressTagFilter = true;
        try
        {
            var selected = new HashSet<string>(_filter.Tags, StringComparer.OrdinalIgnoreCase);
            _allTagFilters = new List<TagFilterItem>();
            if (_library is not null)
            {
                try
                {
                    foreach (var (tag, count) in _library.GetTagCounts()
                                 .OrderByDescending(kv => kv.Value)
                                 .ThenBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase))
                    {
                        var item = new TagFilterItem(tag, count, selected.Contains(tag));
                        item.SelectionChanged += OnTagFilterItemChanged;
                        _allTagFilters.Add(item);
                    }
                }
                catch
                {
                    _allTagFilters = new List<TagFilterItem>();
                }
            }
            ApplyTagFilterSearch();
        }
        finally
        {
            _suppressTagFilter = false;
        }
        UpdateClearTagButton();
    }

    private void ApplyTagFilterSearch()
    {
        if (ListTagFilters is null) return;
        var query = (_tagSearchText ?? "").Trim();
        var items = query.Length == 0
            ? _allTagFilters.ToList()
            : _allTagFilters.Where(t => t.Tag.Contains(query, StringComparison.OrdinalIgnoreCase)).ToList();
        ListTagFilters.ItemsSource = items;
        if (TxtTagFilterHint is not null)
        {
            if (_allTagFilters.Count == 0)
            {
                TxtTagFilterHint.Text = "还没有标签，可在详情面板为素材添加标签";
                TxtTagFilterHint.Visibility = Visibility.Visible;
            }
            else if (items.Count == 0)
            {
                TxtTagFilterHint.Text = "没有匹配的标签";
                TxtTagFilterHint.Visibility = Visibility.Visible;
            }
            else
            {
                TxtTagFilterHint.Visibility = Visibility.Collapsed;
            }
        }
    }

    private void OnTagFilterItemChanged(TagFilterItem item)
    {
        if (_suppressTagFilter || !_uiReady || _library is null) return;
        _filter.Tags = _allTagFilters.Where(t => t.IsSelected).Select(t => t.Tag).ToList();
        UpdateClearTagButton();
        SetSmartFolderSelectionSilently(-1);
        ClearBuiltinViewSilently();
        _searchTimer.Stop();
        _ = RefreshListAsync();
    }

    private void SyncTagFilterSelection()
    {
        _suppressTagFilter = true;
        try
        {
            foreach (var item in _allTagFilters)
            {
                var selected = _filter.Tags.Any(t => t.Equals(item.Tag, StringComparison.OrdinalIgnoreCase));
                if (item.IsSelected != selected) item.IsSelected = selected;
            }
            if (CmbTagMatch is not null)
                CmbTagMatch.SelectedIndex = _filter.TagMatchAny ? 1 : 0;
        }
        finally
        {
            _suppressTagFilter = false;
        }
        UpdateClearTagButton();
    }

    private void UpdateClearTagButton()
    {
        if (BtnClearTagFilter is not null)
            BtnClearTagFilter.Visibility = _filter.Tags.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void TxtTagSearch_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (ListTagFilters is null || TxtTagSearchHint is null) return;
        _tagSearchText = TxtTagSearch.Text;
        TxtTagSearchHint.Visibility = string.IsNullOrEmpty(_tagSearchText) ? Visibility.Visible : Visibility.Collapsed;
        ApplyTagFilterSearch();
    }

    // ---------- 左侧栏折叠区（快速视图 / 智能文件夹 / 标签筛选） ----------

    private void ApplyLeftPanelState()
    {
        SetLeftSectionExpanded(BtnToggleQuickViews, ListBuiltinViews, TxtQuickViewsHeader, "快速视图", !_config.LeftQuickViewsCollapsed);
        SetLeftSectionExpanded(BtnToggleSmartFolders, ListSmartFolders, TxtSmartFoldersHeader, "智能文件夹", !_config.LeftSmartFoldersCollapsed);
        SetLeftSectionExpanded(BtnToggleTagPanel, TagFilterBody, TxtTagPanelHeader, "标签筛选", !_config.LeftTagFilterCollapsed);
        RefreshSmartFolderSectionVisibility();
    }

    private static void SetLeftSectionExpanded(ToggleButton? toggle, UIElement? body, TextBlock? header, string title, bool expanded)
    {
        if (toggle is null || body is null || header is null) return;
        toggle.IsChecked = expanded;
        body.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
        header.Text = title + (expanded ? " ▾" : " ▸");
    }

    private void RefreshSmartFolderSectionVisibility()
    {
        if (SmartFolderSection is null) return;
        SmartFolderSection.Visibility = _smartFolders.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void SaveConfigQuietly()
    {
        try { ConfigStore.Save(_config); } catch { }
    }

    private void BtnToggleQuickViews_Click(object sender, RoutedEventArgs e)
    {
        _config.LeftQuickViewsCollapsed = BtnToggleQuickViews.IsChecked != true;
        SetLeftSectionExpanded(BtnToggleQuickViews, ListBuiltinViews, TxtQuickViewsHeader, "快速视图", !_config.LeftQuickViewsCollapsed);
        SaveConfigQuietly();
    }

    private void BtnToggleSmartFolders_Click(object sender, RoutedEventArgs e)
    {
        _config.LeftSmartFoldersCollapsed = BtnToggleSmartFolders.IsChecked != true;
        SetLeftSectionExpanded(BtnToggleSmartFolders, ListSmartFolders, TxtSmartFoldersHeader, "智能文件夹", !_config.LeftSmartFoldersCollapsed);
        SaveConfigQuietly();
    }

    private void BtnToggleTagPanel_Click(object sender, RoutedEventArgs e)
    {
        _config.LeftTagFilterCollapsed = BtnToggleTagPanel.IsChecked != true;
        SetLeftSectionExpanded(BtnToggleTagPanel, TagFilterBody, TxtTagPanelHeader, "标签筛选", !_config.LeftTagFilterCollapsed);
        SaveConfigQuietly();
    }

    private void BtnClearTagFilter_Click(object sender, RoutedEventArgs e)
    {
        if (_library is null) return;
        _filter.Tags.Clear();
        _filter.TagMatchAny = false;
        SyncTagFilterSelection();
        SetSmartFolderSelectionSilently(-1);
        ClearBuiltinViewSilently();
        _searchTimer.Stop();
        _ = RefreshListAsync();
    }

    private void CmbTagMatch_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressTagFilter || !_uiReady || _library is null) return;
        var any = CmbTagMatch.SelectedIndex == 1;
        if (_filter.TagMatchAny == any) return;
        _filter.TagMatchAny = any;
        SetSmartFolderSelectionSilently(-1);
        ClearBuiltinViewSilently();
        if (_filter.Tags.Count > 0)
        {
            _searchTimer.Stop();
            _ = RefreshListAsync();
        }
    }

    private static List<string> ParseTags(string? text) =>
        (text ?? "")
            .Split(new[] { ',', '，' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(t => t.Trim())
            .Where(t => t.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

    private void RebuildTagChips()
    {
        if (TagChipsPanel is null) return;
        TagChipsPanel.Children.Clear();
        if (_library is null || _selectedVm is null) return;
        var current = new HashSet<string>(ParseTags(TxtTags.Text), StringComparer.OrdinalIgnoreCase);
        foreach (var tag in _knownTags)
        {
            var active = current.Contains(tag);
            var button = new Button
            {
                Content = (active ? "✓ " : "+ ") + tag,
                Style = (Style)FindResource("ChipButton"),
                Focusable = false,
                ToolTip = active ? "点击从当前条目移除该标签" : "点击把该标签加到当前条目"
            };
            if (active) button.Foreground = (Brush)FindResource("AccentBrush");
            button.Click += (_, _) => ToggleTagChip(tag);
            TagChipsPanel.Children.Add(button);
        }
    }

    private void ToggleTagChip(string tag)
    {
        var tags = ParseTags(TxtTags.Text);
        var existing = tags.FirstOrDefault(t => t.Equals(tag, StringComparison.OrdinalIgnoreCase));
        if (existing is not null) tags.Remove(existing);
        else tags.Add(tag);
        TxtTags.Text = string.Join(", ", tags);
        RebuildTagChips();
    }

    private void BuildStarButtons()
    {
        if (RatingStarsPanel is null) return;
        RatingStarsPanel.Children.Clear();
        _starButtons.Clear();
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
                Focusable = false,
                IsEnabled = false,
                Foreground = StarBrush,
                ToolTip = $"{value} 星（再点一次清除）"
            };
            button.Click += async (_, _) => await SetRatingFromStarsAsync(value);
            _starButtons.Add(button);
            RatingStarsPanel.Children.Add(button);
        }
    }

    private void UpdateStarDisplay(int rating, bool enabled)
    {
        for (var i = 0; i < _starButtons.Count; i++)
        {
            var button = _starButtons[i];
            var active = i < rating;
            button.Content = active ? "★" : "☆";
            button.IsEnabled = enabled;
            button.Opacity = active ? 1 : 0.72;
        }
    }

    private async Task SetRatingFromStarsAsync(int star)
    {
        if (_library is null || _selectedVm is null || _selectedItem is null) return;
        var lib = _library;
        var item = _selectedItem;
        var rel = item.RelativePath;
        var tags = ParseTags(TxtTags.Text);
        var note = TxtNote.Text;
        var beforeMeta = lib.GetMetadata(rel);
        var newRating = star == beforeMeta.Rating ? 0 : star;
        var before = new MetadataSnapshot
        {
            RelativePath = rel,
            Tags = beforeMeta.Tags.ToList(),
            Note = beforeMeta.Note,
            Rating = beforeMeta.Rating
        };
        try
        {
            var meta = await Task.Run(() => lib.SaveMetadata(rel, tags, note, newRating, "ui"));
            if (!ReferenceEquals(_library, lib) || _selectedVm is null || !_selectedVm.RelativePath.Equals(rel, StringComparison.OrdinalIgnoreCase)) return;
            var after = new MetadataSnapshot { RelativePath = rel, Tags = meta.Tags.ToList(), Note = meta.Note, Rating = meta.Rating };
            PushMetadataUndo(before, after, "修改评分 " + item.Name);
            var updated = item with { Tags = meta.Tags, Note = meta.Note, Rating = meta.Rating };
            _selectedItem = updated;
            _selectedVm.UpdateItem(updated);
            CmbRating.SelectedIndex = Math.Clamp(meta.Rating, 0, 5);
            TxtTags.Text = string.Join(", ", meta.Tags);
            UpdateStarDisplay(meta.Rating, true);
            RebuildTagChips();
            RefreshKnownTags();
            TxtHint.Text = meta.Rating == 0 ? "已清除评分" : $"评分已保存：{meta.Rating} 星";
            TxtStatus.Text = TxtHint.Text;
            UpdateStatusFromStats();
        }
        catch (Exception ex)
        {
            TxtHint.Text = "保存评分失败：" + ex.Message;
        }
    }

    private void PushMetadataUndo(MetadataSnapshot before, MetadataSnapshot after, string label)
    {
        _redoStack.Clear();
        _undoStack.Add(new UndoRecord
        {
            Label = label,
            MetadataChanges = new List<MetadataChange>
            {
                new() { RelativePath = after.RelativePath, Before = before, After = after }
            }
        });
        if (_undoStack.Count > 50) _undoStack.RemoveAt(0);
        UpdateUndoButton();
    }

    // ---------- 命令面板 / 快捷键帮助 ----------

    private void OpenCommandPalette()
    {
        if (_library is null) return;
        var commands = new List<CommandPaletteItem>
        {
            new("设置", "主题 · 缩略图 · 导入策略 · Agent 连接", "Ctrl+,", () => BtnSettings_Click(this, new RoutedEventArgs())),
            new("刷新", "重新扫描当前文件夹", "F5", () => BtnRefresh_Click(this, new RoutedEventArgs())),
            new("新建文件夹", "在当前目录下创建", "", () => BtnNewFolder_Click(this, new RoutedEventArgs())),
            new("最近删除", "查看并恢复删除的文件", "", () => BtnRecentDeleted_Click(this, new RoutedEventArgs())),
            new("标签管理", "重命名 / 合并 / 删除标签", "", () => BtnTagManager_Click(this, new RoutedEventArgs())),
            new("重复 / 相似检测", "查找精确重复与相似图片", "", () => BtnDuplicates_Click(this, new RoutedEventArgs())),
            new("切换网格 / 列表视图", "改变中间文件区显示方式", "", () => BtnToggleView_Click(this, new RoutedEventArgs())),
            new("自动整理：按类型", "把当前文件夹的文件移入图片 / 视频 / 文档 / 字体子文件夹", "", () => _ = OrganizeCurrentFolderAsync(true)),
            new("自动整理：按修改日期", "把当前文件夹的文件按 yyyy-MM 移入子文件夹", "", () => _ = OrganizeCurrentFolderAsync(false)),
            new("查找相似图片", "在全库查找与选中图片相似的图片", "", () => _ = FindSimilarToSelectedAsync()),
            new("AI 智能命名", "用大模型为选中文件生成新名称", "", () => _ = RunAiSmartAsync(AiSmartAction.Rename)),
            new("AI 智能描述", "用大模型生成描述并写入备注", "", () => _ = RunAiSmartAsync(AiSmartAction.Describe)),
            new("AI 智能打标签", "用大模型生成标签并合并到现有标签", "", () => _ = RunAiSmartAsync(AiSmartAction.Tag)),
            new("AI 智能分类", "用大模型判断分类并移动到分类子文件夹", "", () => _ = RunAiSmartAsync(AiSmartAction.Classify)),
            new("AI 提示词反推", "按十个维度反推图片提示词（中文），保存到提示词框", "", () => _ = RunAiReversePromptAsync()),
            new("AI 一键智能整理", "用大模型完成命名、描述、标签与分类", "", () => _ = RunAiSmartAsync(AiSmartAction.Full)),
            new("导出 AI 提示词清单", "把选中项（未选中则全库）的提示词 / 模型导出为 CSV 或 JSON", "", () => _ = ExportPromptListAsync()),
            new("图片格式转换 / 压缩", "把选中的 JPG / PNG / BMP / TIFF 转换格式、压缩质量或按目标大小压缩", "", () => _ = RunImageToolsAsync()),
            new("导出联系表", "把选中或当前文件夹的图片排成一张总览图", "", () => _ = ExportContactSheetAsync()),
            new("粘贴剪贴板图片", "把剪贴板里的图片保存到当前文件夹", "Ctrl+V", () => _ = PasteFromClipboardAsync()),
            new("快捷键说明", "查看所有键盘快捷键", "?", ShowShortcutsHelp)
        };

        var dialog = new CommandPaletteWindow(commands) { Owner = this };
        if (dialog.ShowDialog() == true && dialog.SelectedAction is not null)
            dialog.SelectedAction();
    }

    private void ShowShortcutsHelp()
    {
        MessageBox.Show(this,
            "Ctrl+K        打开命令面板\n" +
            "Ctrl+Z        撤销\n" +
            "Ctrl+Y        重做\n" +
            "Ctrl+A        全选\n" +
            "Ctrl+C        复制选中的文件\n" +
            "Ctrl+V        粘贴文件 / 剪贴板图片\n" +
            "Space         快速预览\n" +
            "F2            重命名\n" +
            "Delete        删除到“最近删除”\n" +
            "Enter         打开\n" +
            "Backspace     返回上级文件夹\n" +
            "Alt+← / Alt+→ 后退 / 前进\n" +
            "方向键        在网格中移动选择\n" +
            "鼠标拖动空白  框选多个素材（按住 Alt 可从任意位置框选）\n" +
            "?             显示本帮助\n\n" +
            "查重窗口与查看器也有各自的快捷键提示。",
            "快捷键说明", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private void TilePreview_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement element || element.DataContext is not AssetItemViewModel vm) return;
        if (vm.IsDirectory)
        {
            ClearAllFiltersSilently();
            NavigateToFolder(vm.RelativePath);
            return;
        }
        OpenViewerForItem(vm.Item);
    }

    private void MenuQuickPreview_Click(object sender, RoutedEventArgs e) => QuickPreviewSelected();

    private void OpenViewerForItem(AssetItem item)
    {
        if (_library is null) return;
        var items = new List<AssetItem> { item };
        if (ListItems.ItemsSource is IEnumerable<AssetItemViewModel> all)
        {
            foreach (var vm in all)
            {
                if (!vm.IsDirectory && !vm.RelativePath.Equals(item.RelativePath, StringComparison.OrdinalIgnoreCase))
                    items.Add(vm.Item);
            }
        }
        var viewer = new ViewerWindow(_library, items, item.RelativePath) { Owner = this };
        viewer.ShowDialog();
    }

    // ---------- 自动整理 / 联系表 / 最近删除 / 标签管理 ----------

    private async Task OrganizeCurrentFolderAsync(bool byType)
    {
        var lib = _library;
        if (lib is null) return;
        var folder = _currentFolderRel;
        IReadOnlyList<AssetItem> items;
        try
        {
            items = await Task.Run(() => lib.ListDirectory(folder));
        }
        catch (Exception ex)
        {
            TxtHint.Text = "读取文件夹失败：" + ex.Message;
            return;
        }
        var files = items.Where(i => !i.IsDirectory).ToList();
        if (files.Count == 0) { TxtHint.Text = "当前文件夹没有可整理的文件"; TxtStatus.Text = TxtHint.Text; return; }

        var confirm = MessageBox.Show(this,
            $"把当前文件夹的 {files.Count} 个文件按{(byType ? "类型" : "修改日期")}移动到子文件夹吗？\n（可用 Ctrl+Z 撤销）",
            "自动整理", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (confirm != MessageBoxResult.Yes) return;

        var moves = new List<(string From, string To)>();
        foreach (var file in files)
        {
            string sub;
            if (byType)
            {
                sub = MediaTypes.IsImage(file) ? "图片"
                    : MediaTypes.IsVideo(file) ? "视频"
                    : MediaTypes.IsDocument(file) ? "文档"
                    : MediaTypes.IsFont(file) ? "字体"
                    : "其他";
            }
            else
            {
                sub = file.ModifiedUtc.ToLocalTime().ToString("yyyy-MM");
            }
            var destFolder = LibraryPaths.CombineRelative(folder, sub);
            var dest = LibraryPaths.CombineRelative(destFolder, file.Name);
            if (!dest.Equals(file.RelativePath, StringComparison.OrdinalIgnoreCase))
                moves.Add((file.RelativePath, dest));
        }
        if (moves.Count == 0) return;

        TxtStatus.Text = "正在自动整理…";
        OperationResult result;
        try
        {
            result = await Task.Run(() => lib.Files.RenameMany(moves, "ui"));
        }
        catch (Exception ex)
        {
            result = new OperationResult { Success = false, Message = "自动整理失败：" + ex.Message, Errors = new[] { ex.Message } };
        }
        if (!ReferenceEquals(_library, lib)) return;

        TxtHint.Text = result.Message;
        TxtStatus.Text = result.Message;
        if (!result.Success)
        {
            MessageBox.Show(this, result.Message + (result.Errors.Count > 0 ? "\n" + string.Join("\n", result.Errors) : ""),
                "自动整理", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (result.Steps.Count > 0)
            PushUndo(new UndoRecord { Label = byType ? "自动整理（按类型）" : "自动整理（按日期）", Moves = result.Steps.ToList() });
        RefreshTreeAndList();
    }

    private async Task ExportContactSheetAsync()
    {
        var lib = _library;
        if (lib is null) return;
        var selected = SelectedItemViewModels().Where(v => !v.IsDirectory).Select(v => v.Item).ToList();
        if (selected.Count == 0 && ListItems.ItemsSource is IEnumerable<AssetItemViewModel> all)
            selected = all.Where(v => !v.IsDirectory && MediaTypes.IsImage(v.Item)).Select(v => v.Item).ToList();
        if (selected.Count == 0)
        {
            TxtHint.Text = "没有可用于联系表的图片（先选中图片，或切到含图片的文件夹）";
            TxtStatus.Text = TxtHint.Text;
            return;
        }

        var dialog = new SaveFileDialog
        {
            Title = "导出联系表",
            Filter = "PNG 图片 (*.png)|*.png|JPEG 图片 (*.jpg)|*.jpg",
            FileName = $"contact-sheet-{DateTime.Now:yyyyMMdd-HHmmss}.png"
        };
        if (dialog.ShowDialog(this) != true) return;

        TxtStatus.Text = "正在生成联系表…";
        try
        {
            var file = dialog.FileName;
            var count = await Task.Run(() => ContactSheet.Generate(lib.Paths, lib.Thumbnails, selected, file));
            var msg = $"已导出联系表（{count} 张）：{file}";
            TxtHint.Text = msg;
            TxtStatus.Text = msg;
        }
        catch (Exception ex)
        {
            TxtHint.Text = "生成联系表失败：" + ex.Message;
            MessageBox.Show(this, "生成联系表失败：" + ex.Message, "联系表", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void MenuContactSheet_Click(object sender, RoutedEventArgs e) => _ = ExportContactSheetAsync();

    private void BtnExportPrompts_Click(object sender, RoutedEventArgs e) => _ = ExportPromptListAsync();
    private void MenuExportPrompts_Click(object sender, RoutedEventArgs e) => _ = ExportPromptListAsync();

    private async Task ExportPromptListAsync()
    {
        var lib = _library;
        if (lib is null) return;
        var selected = SelectedItemViewModels()
            .Where(v => !v.IsDirectory)
            .Select(v => v.RelativePath)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        var exportAll = selected.Count == 0;

        var dialog = new SaveFileDialog
        {
            Title = exportAll ? "导出全库 AI 提示词清单" : $"导出 {selected.Count} 项 AI 提示词清单",
            Filter = "CSV 表格 (*.csv)|*.csv|JSON 文件 (*.json)|*.json",
            FileName = $"ai-prompts-{DateTime.Now:yyyyMMdd-HHmmss}.csv",
            DefaultExt = "csv"
        };
        if (dialog.ShowDialog(this) != true) return;

        var file = dialog.FileName;
        TxtStatus.Text = "正在分析并导出 AI 提示词…";
        try
        {
            var result = await Task.Run(() => lib.ExportPrompts(exportAll ? null : selected, file));
            if (!ReferenceEquals(_library, lib)) return;
            TxtHint.Text = result.Message;
            TxtStatus.Text = result.Message;
            if (!result.Success)
                MessageBox.Show(this, result.Message, "导出 AI 提示词", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        catch (Exception ex)
        {
            var msg = "导出 AI 提示词失败：" + ex.Message;
            TxtHint.Text = msg;
            TxtStatus.Text = msg;
            MessageBox.Show(this, msg, "导出 AI 提示词", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void BtnFindSimilar_Click(object sender, RoutedEventArgs e) => _ = FindSimilarToSelectedAsync();
    private void MenuFindSimilar_Click(object sender, RoutedEventArgs e) => _ = FindSimilarToSelectedAsync();

    private async Task FindSimilarToSelectedAsync()
    {
        var lib = _library;
        if (lib is null) return;
        var selected = SelectedItemViewModels();
        var target = selected.FirstOrDefault(v => !v.IsDirectory && MediaTypes.IsImage(v.Item))?.Item
                     ?? (selected.Count == 0 ? _selectedItem : null);
        if (target is null || target.IsDirectory || !MediaTypes.IsImage(target))
        {
            TxtHint.Text = "请先选择一张图片，再查找相似图片";
            TxtStatus.Text = TxtHint.Text;
            return;
        }

        TxtStatus.Text = $"正在准备查找与“{target.Name}”相似的图片…";
        await Task.Yield();
        if (!ReferenceEquals(_library, lib)) return;
        var dialog = new DuplicateWindow(lib, similarTarget: target.RelativePath,
            title: $"相似图片 - {target.Name}") { Owner = this };
        dialog.ShowDialog();
        RefreshTreeAndList();
    }

    // ---------- 大模型智能处理 ----------

    private void BtnAiSmart_Click(object sender, RoutedEventArgs e) => ShowAiSmartMenu(BtnAiSmart);
    private void BtnDetailAiSmart_Click(object sender, RoutedEventArgs e) => ShowAiSmartMenu(BtnDetailAiSmart);

    private void ShowAiSmartMenu(FrameworkElement target)
    {
        var menu = new ContextMenu
        {
            PlacementTarget = target,
            Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom
        };
        var header = new MenuItem
        {
            Header = "使用已配置的大模型处理选中素材",
            IsEnabled = false
        };
        menu.Items.Add(header);
        menu.Items.Add(new Separator());

        void AddItem(string text, AiSmartAction action)
        {
            var item = new MenuItem { Header = text };
            item.Click += (_, _) => _ = RunAiSmartAsync(action);
            menu.Items.Add(item);
        }

        AddItem("智能命名（AI 重命名）", AiSmartAction.Rename);
        AddItem("智能描述（写入备注）", AiSmartAction.Describe);
        AddItem("智能打标签（合并标签）", AiSmartAction.Tag);
        AddItem("智能分类（移动到分类子文件夹）", AiSmartAction.Classify);
        var reverseItem = new MenuItem { Header = "提示词反推（中文，写入提示词框）" };
        reverseItem.Click += (_, _) => _ = RunAiReversePromptAsync();
        menu.Items.Add(reverseItem);
        menu.Items.Add(new Separator());
        AddItem("一键智能整理（命名 + 描述 + 标签 + 分类）", AiSmartAction.Full);
        menu.IsOpen = true;
    }

    private void MenuAiRename_Click(object sender, RoutedEventArgs e) => _ = RunAiSmartAsync(AiSmartAction.Rename);
    private void MenuAiDescribe_Click(object sender, RoutedEventArgs e) => _ = RunAiSmartAsync(AiSmartAction.Describe);
    private void MenuAiTag_Click(object sender, RoutedEventArgs e) => _ = RunAiSmartAsync(AiSmartAction.Tag);
    private void MenuAiClassify_Click(object sender, RoutedEventArgs e) => _ = RunAiSmartAsync(AiSmartAction.Classify);
    private void MenuAiReversePrompt_Click(object sender, RoutedEventArgs e) => _ = RunAiReversePromptAsync();
    private void MenuAiFull_Click(object sender, RoutedEventArgs e) => _ = RunAiSmartAsync(AiSmartAction.Full);

    private static string AiActionName(AiSmartAction action) => action switch
    {
        AiSmartAction.Rename => "智能命名",
        AiSmartAction.Describe => "智能描述",
        AiSmartAction.Tag => "智能打标签",
        AiSmartAction.Classify => "智能分类",
        _ => "一键智能整理"
    };

    private async Task RunAiSmartAsync(AiSmartAction action)
    {
        var lib = _library;
        if (lib is null) return;
        var selectedVms = SelectedItemViewModels()
            .Where(v => !v.IsDirectory)
            .GroupBy(v => v.RelativePath, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .ToList();
        if (selectedVms.Count == 0)
        {
            TxtHint.Text = "请先选择要交给 AI 处理的文件（文件夹不支持智能处理）";
            TxtStatus.Text = TxtHint.Text;
            return;
        }

        var settings = _config.Llm ?? new LlmSettings();
        var connection = settings.CreateConnection();
        if (connection is null)
        {
            var goSettings = MessageBox.Show(this,
                "尚未配置大模型 API。\n请先在“设置 → 大模型 API”中选择在线 API 或本地模型，并填写接口地址和模型名称。\n\n现在打开设置吗？",
                "AI 智能处理", MessageBoxButton.YesNo, MessageBoxImage.Information);
            if (goSettings == MessageBoxResult.Yes) BtnSettings_Click(this, new RoutedEventArgs());
            return;
        }

        var actionName = AiActionName(action);
        var needsConfirm = action is AiSmartAction.Rename or AiSmartAction.Classify or AiSmartAction.Full
                           || selectedVms.Count > 1;
        if (needsConfirm)
        {
            var effect = action switch
            {
                AiSmartAction.Rename => "让大模型生成新文件名（保留扩展名）并重命名；",
                AiSmartAction.Describe => "让大模型生成描述并写入备注；",
                AiSmartAction.Tag => "让大模型生成标签并合并到已有标签；",
                AiSmartAction.Classify => "让大模型判断分类，并把文件移动到当前目录下的分类子文件夹；",
                _ => "让大模型生成名称 / 描述 / 标签 / 分类，并执行重命名、写入元数据与移动到分类子文件夹；"
            };
            var confirm = MessageBox.Show(this,
                $"将使用模型“{connection.Model}”对 {selectedVms.Count} 个文件执行“{actionName}”：\n{effect}\n\n重命名、移动和元数据修改都可以用 Ctrl+Z 撤销。是否继续？",
                "AI 智能处理", MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (confirm != MessageBoxResult.Yes) return;
        }

        var moves = new List<OperationStep>();
        var metadataChanges = new List<MetadataChange>();
        var errors = new List<string>();
        var successCount = 0;
        var processed = 0;
        TxtHint.Text = "";
        TxtStatus.Text = $"AI 正在分析 0/{selectedVms.Count}…";

        foreach (var vm in selectedVms)
        {
            if (!ReferenceEquals(_library, lib)) return;
            processed++;
            TxtStatus.Text = $"AI 正在处理 {processed}/{selectedVms.Count}：{vm.Name}…";

            var originalRel = vm.RelativePath;
            LlmAnalysisOutcome outcome;
            try
            {
                outcome = await LlmSmartService.AnalyzeAssetAsync(lib, originalRel, connection);
            }
            catch (Exception ex)
            {
                outcome = new LlmAnalysisOutcome { Error = ex.Message };
            }
            if (!outcome.Success || outcome.Result is null)
            {
                errors.Add($"{vm.Name}：{(string.IsNullOrWhiteSpace(outcome.Error) ? "模型未返回结果" : outcome.Error)}");
                continue;
            }

            var result = outcome.Result;
            var currentRel = originalRel;
            var itemSuccess = true;

            // 1. 写入标签 / 备注（重命名 / 移动前先写，索引迁移会自动跟随）
            if (action is AiSmartAction.Describe or AiSmartAction.Tag or AiSmartAction.Full)
            {
                try
                {
                    var beforeMeta = lib.GetMetadata(currentRel);
                    var before = new MetadataSnapshot
                    {
                        RelativePath = currentRel,
                        Tags = beforeMeta.Tags.ToList(),
                        Note = beforeMeta.Note,
                        Rating = beforeMeta.Rating
                    };
                    var newTags = beforeMeta.Tags.ToList();
                    if (action is AiSmartAction.Tag or AiSmartAction.Full)
                    {
                        foreach (var tag in result.Tags)
                        {
                            if (!newTags.Any(t => t.Equals(tag, StringComparison.OrdinalIgnoreCase)))
                                newTags.Add(tag);
                        }
                    }
                    var newNote = beforeMeta.Note;
                    if (action is AiSmartAction.Describe or AiSmartAction.Full &&
                        !string.IsNullOrWhiteSpace(result.Description))
                    {
                        newNote = result.Description;
                    }

                    var changed = newTags.Count != beforeMeta.Tags.Count ||
                                  !newNote.Equals(beforeMeta.Note, StringComparison.Ordinal);
                    if (changed)
                    {
                        var meta = lib.SaveMetadata(currentRel, newTags, newNote, beforeMeta.Rating, "llm");
                        metadataChanges.Add(new MetadataChange
                        {
                            RelativePath = currentRel,
                            Before = before,
                            After = new MetadataSnapshot
                            {
                                RelativePath = currentRel,
                                Tags = meta.Tags.ToList(),
                                Note = meta.Note,
                                Rating = meta.Rating
                            }
                        });
                    }
                }
                catch (Exception ex)
                {
                    errors.Add($"{vm.Name} 写入元数据失败：{ex.Message}");
                    itemSuccess = false;
                }
            }

            // 2. 重命名 / 分类移动（一次原子移动完成，撤销时也只需一步）
            if (itemSuccess && (action is AiSmartAction.Rename or AiSmartAction.Classify or AiSmartAction.Full))
            {
                try
                {
                    var targetRel = BuildAiTargetRelativePath(lib, currentRel, result, action);
                    if (!targetRel.Equals(currentRel, StringComparison.OrdinalIgnoreCase))
                    {
                        var destFolder = LibraryPaths.GetParent(targetRel);
                        var destFull = lib.ToFullPath(destFolder);
                        if (!Directory.Exists(destFull) &&
                            (action is AiSmartAction.Classify or AiSmartAction.Full) &&
                            !string.IsNullOrWhiteSpace(result.Category))
                        {
                            var srcParent = LibraryPaths.GetParent(currentRel);
                            var catName = LlmSmartService.SanitizeFileNameComponent(result.Category, 20);
                            if (catName.Length > 0)
                            {
                                var create = lib.Files.CreateFolder(srcParent, catName, "llm");
                                if (!create.Success && !Directory.Exists(destFull))
                                    errors.Add($"{vm.Name} 创建分类文件夹失败：{create.Message}");
                            }
                        }

                        if (Directory.Exists(destFull))
                        {
                            var moveResult = lib.Files.RenameMany(new[] { (currentRel, targetRel) }, "llm");
                            if (moveResult.Success)
                            {
                                var step = moveResult.Steps.FirstOrDefault(s =>
                                    (s.Action is "rename" or "move") && s.Source is not null && s.Destination is not null &&
                                    !s.Source.Equals(s.Destination, StringComparison.OrdinalIgnoreCase));
                                if (step is not null)
                                {
                                    moves.Add(step);
                                    currentRel = step.Destination!;
                                }
                            }
                            else
                            {
                                errors.Add($"{vm.Name} 重命名 / 移动失败：{moveResult.Message}" +
                                           (moveResult.Errors.Count > 0 ? "（" + string.Join("；", moveResult.Errors) + "）" : ""));
                                itemSuccess = false;
                            }
                        }
                        else if (itemSuccess)
                        {
                            errors.Add($"{vm.Name} 目标文件夹不存在：{destFolder}");
                            itemSuccess = false;
                        }
                    }
                }
                catch (Exception ex)
                {
                    errors.Add($"{vm.Name} 重命名 / 分类失败：{ex.Message}");
                    itemSuccess = false;
                }
            }

            if (itemSuccess)
            {
                try { lib.MarkAiProcessed(currentRel, "llm"); }
                catch (Exception ex) { errors.Add($"{vm.Name} 记录 AI 处理标记失败：{ex.Message}"); }
                successCount++;
            }
        }

        // 分两条撤销记录压栈：先元数据、后文件移动；撤销时先恢复文件位置再恢复元数据
        if (metadataChanges.Count > 0)
        {
            PushUndo(new UndoRecord
            {
                Label = $"AI {actionName}（元数据 {metadataChanges.Count} 项）",
                MetadataChanges = metadataChanges
            });
        }
        if (moves.Count > 0)
        {
            PushUndo(new UndoRecord
            {
                Label = $"AI {actionName}（文件 {moves.Count} 项）",
                Moves = moves
            });
        }

        var summary = $"AI {actionName}完成：成功 {successCount}/{selectedVms.Count} 项" +
                      (errors.Count > 0 ? $"，{errors.Count} 项失败" : "");
        _pendingHintAfterRefresh = summary;
        RefreshKnownTags();
        RefreshTreeAndList();
        TxtHint.Text = summary;
        TxtStatus.Text = summary;
        if (errors.Count > 0)
        {
            var detail = string.Join("\n", errors.Take(10)) +
                         (errors.Count > 10 ? $"\n…其余 {errors.Count - 10} 项失败" : "");
            MessageBox.Show(this, summary + "\n\n" + detail, "AI 智能处理", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    // ---------- AI 提示词反推 ----------

    private async Task RunAiReversePromptAsync()
    {
        var lib = _library;
        if (lib is null) return;
        var selected = SelectedItemViewModels()
            .Where(v => !v.IsDirectory)
            .GroupBy(v => v.RelativePath, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .ToList();
        if (selected.Count == 0)
        {
            TxtHint.Text = "请先选择要反推提示词的图片文件";
            TxtStatus.Text = TxtHint.Text;
            return;
        }
        var imageVms = selected.Where(v => MediaTypes.IsImage(v.Item)).ToList();
        if (imageVms.Count == 0)
        {
            TxtHint.Text = "提示词反推目前只支持图片文件（JPG / PNG / WebP / BMP / TIFF 等）";
            TxtStatus.Text = TxtHint.Text;
            return;
        }
        var skipped = selected.Count - imageVms.Count;

        var settings = _config.Llm ?? new LlmSettings();
        var connection = settings.CreateConnection();
        if (connection is null)
        {
            var goSettings = MessageBox.Show(this,
                "尚未配置大模型 API。\n请先在“设置 → 大模型 API”中选择在线 API 或本地模型，并填写接口地址和模型名称。\n\n现在打开设置吗？",
                "AI 提示词反推", MessageBoxButton.YesNo, MessageBoxImage.Information);
            if (goSettings == MessageBoxResult.Yes) BtnSettings_Click(this, new RoutedEventArgs());
            return;
        }

        if (imageVms.Count > 1)
        {
            var confirm = MessageBox.Show(this,
                $"将使用模型“{connection.Model}”对 {imageVms.Count} 张图片按十个维度反推中文提示词，并写入各自的提示词框。\n\n写入后可手动编辑，并可按 Ctrl+Z 撤销。是否继续？",
                "AI 提示词反推", MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (confirm != MessageBoxResult.Yes) return;
        }

        var metadataChanges = new List<MetadataChange>();
        var errors = new List<string>();
        var successCount = 0;
        var firstSuccessfulRel = "";
        TxtHint.Text = "";
        TxtStatus.Text = $"AI 正在反推 0/{imageVms.Count}…";

        for (var index = 0; index < imageVms.Count; index++)
        {
            if (!ReferenceEquals(_library, lib)) return;
            var vm = imageVms[index];
            TxtStatus.Text = $"AI 正在反推提示词 {index + 1}/{imageVms.Count}：{vm.Name}…";
            var rel = vm.RelativePath;
            LlmReversePromptOutcome outcome;
            try
            {
                outcome = await LlmSmartService.ReversePromptAsync(lib, rel, connection);
            }
            catch (Exception ex)
            {
                outcome = new LlmReversePromptOutcome { Error = ex.Message };
            }
            if (!outcome.Success || outcome.Result is null || string.IsNullOrWhiteSpace(outcome.Result.Prompt))
            {
                errors.Add($"{vm.Name}：{(string.IsNullOrWhiteSpace(outcome.Error) ? "模型未返回提示词" : outcome.Error)}");
                continue;
            }

            try
            {
                var prompt = outcome.Result.Prompt.Trim();
                var beforeMeta = lib.GetMetadata(rel);
                var before = new MetadataSnapshot
                {
                    RelativePath = rel,
                    Tags = beforeMeta.Tags.ToList(),
                    Note = beforeMeta.Note,
                    Rating = beforeMeta.Rating,
                    ReversePrompt = beforeMeta.ReversePrompt
                };
                var meta = lib.SaveReversePrompt(rel, prompt, "llm");
                metadataChanges.Add(new MetadataChange
                {
                    RelativePath = rel,
                    Before = before,
                    After = new MetadataSnapshot
                    {
                        RelativePath = rel,
                        Tags = meta.Tags.ToList(),
                        Note = meta.Note,
                        Rating = meta.Rating,
                        ReversePrompt = meta.ReversePrompt
                    }
                });
                try { lib.MarkAiProcessed(rel, "llm"); } catch { }
                if (firstSuccessfulRel.Length == 0) firstSuccessfulRel = rel;
                successCount++;
            }
            catch (Exception ex)
            {
                errors.Add($"{vm.Name} 保存提示词失败：{ex.Message}");
            }
        }

        if (metadataChanges.Count > 0)
        {
            PushUndo(new UndoRecord
            {
                Label = $"AI 提示词反推 {metadataChanges.Count} 项",
                MetadataChanges = metadataChanges
            });
        }

        var summary = $"AI 提示词反推完成：成功 {successCount}/{imageVms.Count} 项";
        if (skipped > 0) summary += $"，跳过 {skipped} 个非图片文件";
        if (!connection.SendImages) summary += "（未启用图片识别，仅依据已有信息推断）";
        if (errors.Count > 0) summary += $"，{errors.Count} 项失败";
        _pendingHintAfterRefresh = summary;
        if (firstSuccessfulRel.Length > 0) _pendingSelectAfterRefresh = firstSuccessfulRel;
        RefreshTreeAndList();
        TxtHint.Text = summary;
        TxtStatus.Text = summary;
        if (errors.Count > 0)
        {
            var detail = string.Join("\n", errors.Take(10)) +
                         (errors.Count > 10 ? $"\n…其余 {errors.Count - 10} 项失败" : "");
            MessageBox.Show(this, summary + "\n\n" + detail, "AI 提示词反推", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private static string BuildAiTargetRelativePath(AssetLibrary lib, string currentRel, LlmAnalysisResult result,
        AiSmartAction action)
    {
        var parent = LibraryPaths.GetParent(currentRel);
        var oldName = LibraryPaths.GetName(currentRel);
        var extension = Path.GetExtension(oldName);
        var oldBase = Path.GetFileNameWithoutExtension(oldName);
        var targetFolder = parent;

        var doRename = action is AiSmartAction.Rename or AiSmartAction.Full &&
                       !string.IsNullOrWhiteSpace(result.Title);
        var doClassify = action is AiSmartAction.Classify or AiSmartAction.Full &&
                         !string.IsNullOrWhiteSpace(result.Category);

        if (doClassify)
        {
            var category = LlmSmartService.SanitizeFileNameComponent(result.Category, 20);
            if (category.Length > 0 &&
                !category.Equals(LibraryPaths.GetName(parent), StringComparison.OrdinalIgnoreCase))
            {
                targetFolder = LibraryPaths.CombineRelative(parent, category);
            }
        }

        var baseName = oldBase;
        if (doRename)
        {
            var sanitized = LlmSmartService.SanitizeFileNameComponent(result.Title, 48);
            if (sanitized.Length > 0) baseName = sanitized;
            if (extension.Length > 0 && baseName.EndsWith(extension, StringComparison.OrdinalIgnoreCase))
                baseName = baseName[..^extension.Length].Trim().Trim('.', ' ');
            if (baseName.Length == 0) baseName = oldBase;
        }

        var candidate = LibraryPaths.CombineRelative(targetFolder, baseName + extension);
        if (candidate.Equals(currentRel, StringComparison.OrdinalIgnoreCase)) return currentRel;

        bool Exists(string rel)
        {
            try
            {
                var full = lib.ToFullPath(rel);
                return File.Exists(full) || Directory.Exists(full);
            }
            catch
            {
                return true;
            }
        }

        if (Exists(candidate))
        {
            for (var i = 1; i < 10000; i++)
            {
                var next = LibraryPaths.CombineRelative(targetFolder, $"{baseName} ({i}){extension}");
                if (next.Equals(currentRel, StringComparison.OrdinalIgnoreCase)) return currentRel;
                if (!Exists(next))
                {
                    candidate = next;
                    break;
                }
            }
        }
        return candidate;
    }

    // ---------- 图片格式转换 / 压缩 ----------

    private void BtnImageTools_Click(object sender, RoutedEventArgs e) => _ = RunImageToolsAsync();
    private void MenuImageTools_Click(object sender, RoutedEventArgs e) => _ = RunImageToolsAsync();

    private async Task RunImageToolsAsync()
    {
        var lib = _library;
        if (lib is null) return;
        var selected = SelectedItemViewModels().Where(v => !v.IsDirectory).ToList();
        if (selected.Count == 0)
        {
            TxtHint.Text = "请先选择要转换或压缩的图片文件";
            TxtStatus.Text = TxtHint.Text;
            return;
        }
        var supported = selected.Where(v => ImageToolService.IsSupportedExtension(v.Item.Extension)).ToList();
        if (supported.Count == 0)
        {
            TxtHint.Text = "选中的文件中没有可处理的图片（支持 JPG / PNG / BMP / TIFF）";
            TxtStatus.Text = TxtHint.Text;
            return;
        }
        var skipped = selected.Count - supported.Count;

        var dialog = new ImageToolsDialog(supported.Select(v => v.Item.Extension), supported.Count) { Owner = this };
        if (dialog.ShowDialog() != true) return;
        var options = dialog.Result;

        if (options.Overwrite)
        {
            var confirm = MessageBox.Show(this,
                $"将覆盖 {supported.Count} 个原文件，覆盖后无法通过 Ctrl+Z 恢复。\n\n确定继续吗？",
                "覆盖原文件", MessageBoxButton.YesNo, MessageBoxImage.Warning);
            if (confirm != MessageBoxResult.Yes) return;
        }

        var created = new List<string>();
        var affected = new List<string>();
        var errors = new List<string>();
        long totalBefore = 0, totalAfter = 0;
        var successCount = 0;
        var warnings = 0;
        TxtHint.Text = "";

        for (var index = 0; index < supported.Count; index++)
        {
            if (!ReferenceEquals(_library, lib)) return;
            var vm = supported[index];
            TxtStatus.Text = $"正在转换 / 压缩 {index + 1}/{supported.Count}：{vm.Name}…";

            var sourceRel = vm.RelativePath;
            var sourceFull = lib.ToFullPath(sourceRel);
            var targetExt = ImageToolService.ResolveTargetExtension(vm.Item.Extension, options.OutputFormat);
            if (targetExt is null)
            {
                errors.Add($"{vm.Name}：不支持的图片格式或无法保持原格式");
                continue;
            }

            string destRel;
            string destFull;
            try
            {
                destRel = BuildImageOutputRelativePath(lib, sourceRel, targetExt, options.Overwrite);
                destFull = lib.ToFullPath(destRel);
            }
            catch (Exception ex)
            {
                errors.Add($"{vm.Name}：无法确定输出路径（{ex.Message}）");
                continue;
            }

            ImageToolResult result;
            try
            {
                result = await Task.Run(() => ImageToolService.Process(sourceFull, destFull, options));
            }
            catch (Exception ex)
            {
                result = new ImageToolResult { Success = false, Error = ex.Message };
            }
            if (!result.Success)
            {
                errors.Add($"{vm.Name}：{result.Error}");
                continue;
            }

            successCount++;
            totalBefore += result.OriginalBytes;
            totalAfter += result.OutputBytes;
            if (!result.TargetMet) warnings++;

            try
            {
                lib.Indexer.UpsertPathTree(destFull);
                affected.Add(destRel);
                if (!options.Overwrite)
                {
                    var meta = lib.GetMetadata(sourceRel);
                    if (meta.Tags.Count > 0 || !string.IsNullOrWhiteSpace(meta.Note) || meta.Rating > 0)
                        lib.SaveMetadata(destRel, meta.Tags, meta.Note, meta.Rating, "image-tools");
                    created.Add(destRel);
                }
            }
            catch (Exception ex)
            {
                errors.Add($"{vm.Name} 写入索引失败：{ex.Message}");
            }
        }

        if (created.Count > 0)
        {
            PushUndo(new UndoRecord
            {
                Label = $"图片转换 / 压缩 {created.Count} 项",
                Created = created
            });
        }

        if (affected.Count > 0)
        {
            try { await Task.Run(() => lib.EnsureMediaForPaths(affected)); } catch { }
        }
        if (!ReferenceEquals(_library, lib)) return;

        var summary = $"图片转换 / 压缩完成：成功 {successCount}/{supported.Count} 项";
        if (successCount > 0)
            summary += $"，总计 {UiHelpers.FormatSize(totalBefore)} → {UiHelpers.FormatSize(totalAfter)}";
        if (skipped > 0) summary += $"，跳过 {skipped} 个非图片文件";
        if (warnings > 0) summary += $"，{warnings} 项未达到目标大小";
        if (errors.Count > 0) summary += $"，{errors.Count} 项失败";

        _pendingHintAfterRefresh = summary;
        RefreshKnownTags();
        RefreshTreeAndList();
        TxtHint.Text = summary;
        TxtStatus.Text = summary;
        if (errors.Count > 0)
        {
            var detail = string.Join("\n", errors.Take(10)) +
                         (errors.Count > 10 ? $"\n…其余 {errors.Count - 10} 项失败" : "");
            MessageBox.Show(this, summary + "\n\n" + detail, "图片转换 / 压缩", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private static string BuildImageOutputRelativePath(AssetLibrary lib, string sourceRel, string targetExt, bool overwrite)
    {
        if (overwrite) return sourceRel;
        var normalizedTarget = ImageToolService.NormalizeExtension(targetExt);
        var parent = LibraryPaths.GetParent(sourceRel);
        var name = LibraryPaths.GetName(sourceRel);
        var sourceExt = ImageToolService.NormalizeExtension(Path.GetExtension(name).TrimStart('.'));
        var baseName = Path.GetFileNameWithoutExtension(name);
        var sameFormat = sourceExt.Equals(normalizedTarget, StringComparison.OrdinalIgnoreCase);
        var stem = sameFormat ? baseName + "_compressed" : baseName;

        bool Exists(string rel)
        {
            try
            {
                var full = lib.ToFullPath(rel);
                return File.Exists(full) || Directory.Exists(full);
            }
            catch
            {
                return true;
            }
        }

        var candidate = LibraryPaths.CombineRelative(parent, $"{stem}.{normalizedTarget}");
        if (!Exists(candidate)) return candidate;
        for (var i = 1; i < 100000; i++)
        {
            var next = LibraryPaths.CombineRelative(parent, $"{stem} ({i}).{normalizedTarget}");
            if (!Exists(next)) return next;
        }
        throw new IOException("无法生成不重复的输出文件名");
    }

    private void MenuOrganizeByType_Click(object sender, RoutedEventArgs e) => _ = OrganizeCurrentFolderAsync(true);
    private void MenuOrganizeByDate_Click(object sender, RoutedEventArgs e) => _ = OrganizeCurrentFolderAsync(false);

    private void BtnRecentDeleted_Click(object sender, RoutedEventArgs e)
    {
        if (_library is null) return;
        var dialog = new RecentDeletedWindow(_library) { Owner = this };
        dialog.ShowDialog();
        RefreshTreeAndList();
    }

    private void BtnTagManager_Click(object sender, RoutedEventArgs e)
    {
        if (_library is null) return;
        var dialog = new TagManagerWindow(_library) { Owner = this };
        dialog.ShowDialog();
        RefreshKnownTags();
        RefreshTreeAndList();
    }

    // ---------- 选中与详情 ----------

    private void ListItems_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_uiReady) return;
        UpdateBatchBar();
        if (_suppressSelection) return;
        ShowItemDetail(ListItems.SelectedItem as AssetItemViewModel);
    }

    private void ShowItemDetail(AssetItemViewModel? vm)
    {
        _selectedVm = vm;
        if (vm is null || _library == null)
        {
            ClearDetail();
            return;
        }

        var item = vm.Item;
        _selectedItem = item;

        TxtDetailName.Text = item.Name;
        string fullPath;
        try { fullPath = _library.ToFullPath(item.RelativePath); }
        catch { fullPath = item.RelativePath; }
        TxtDetailPath.Text = fullPath;
        TxtDetailPath.ToolTip = fullPath;

        var typeText = item.IsDirectory ? "文件夹" : (item.Extension.Length > 0 ? item.Extension.ToUpperInvariant() + " 文件" : "文件");
        var sizeText = item.IsDirectory ? "" : $" · {UiHelpers.FormatSize(item.Size)}";
        var aiMark = item.IsAiProcessed ? " · 已被 AI 智能处理" : "";
        TxtDetailMeta.Text = $"{typeText}{sizeText} · 修改于 {item.ModifiedUtc.ToLocalTime():yyyy-MM-dd HH:mm}{aiMark}";

        TxtTags.Text = string.Join(", ", item.Tags);
        TxtNote.Text = item.Note;
        TxtReversePrompt.Text = item.ReversePrompt;
        CmbRating.SelectedIndex = Math.Clamp(item.Rating, 0, 5);
        UpdateStarDisplay(item.Rating, true);
        RebuildTagChips();

        TxtTags.IsEnabled = true;
        TxtNote.IsEnabled = true;
        TxtReversePrompt.IsEnabled = true;
        BtnCopyReversePrompt.IsEnabled = true;
        CmbRating.IsEnabled = true;
        BtnSaveMeta.IsEnabled = true;
        BtnOpen.IsEnabled = true;
        BtnOpenExternal.IsEnabled = true;
        BtnCopyPath.IsEnabled = true;
        BtnReveal.IsEnabled = true;
        BtnRename.IsEnabled = true;
        BtnMove.IsEnabled = true;
        BtnFindSimilar.IsEnabled = !item.IsDirectory && MediaTypes.IsImage(item);
        BtnDetailAiSmart.IsEnabled = !item.IsDirectory;
        BtnDelete.IsEnabled = true;

        TxtHint.Text = "";
        TechPanel.Visibility = Visibility.Collapsed;
        TxtDetailTech.Text = "";
        _selectedAiInfo = null;
        AiPanel.Visibility = Visibility.Collapsed;
        TxtDetailAi.Text = "";
        ResetDetailMedia();
        _ = LoadPreviewAsync(vm);
        _ = LoadTechnicalInfoAsync(vm);
    }

    private async Task LoadTechnicalInfoAsync(AssetItemViewModel vm)
    {
        var lib = _library;
        if (lib is null) return;
        var generation = ++_techGeneration;
        if (vm.IsDirectory) return;

        try
        {
            var rel = vm.RelativePath;
            var result = await Task.Run(() => (
                Info: lib.GetTechnicalInfo(rel),
                Ai: lib.GetAiMetadata(rel)));
            if (generation != _techGeneration || !ReferenceEquals(_library, lib) || !ReferenceEquals(_selectedVm, vm)) return;

            var technical = result.Info.Where(kv => !AiMetadataService.IsAiFieldKey(kv.Key)).ToList();
            if (technical.Count > 0)
            {
                TxtDetailTech.Text = string.Join("\n", technical.Select(kv => $"{kv.Key}：{kv.Value}"));
                TechPanel.Visibility = Visibility.Visible;
            }
            else
            {
                TechPanel.Visibility = Visibility.Collapsed;
                TxtDetailTech.Text = "";
            }

            var ai = result.Ai;
            _selectedAiInfo = ai;
            if (ai is not null && ai.HasAnyContent)
            {
                TxtDetailAi.Text = ai.ToDisplayText();
                BtnCopyPrompt.Content = ai.HasPrompt ? "复制提示词" : "复制参数";
                AiPanel.Visibility = Visibility.Visible;
            }
            else
            {
                AiPanel.Visibility = Visibility.Collapsed;
                TxtDetailAi.Text = "";
            }
        }
        catch
        {
            // 技术信息读取失败时保持隐藏
        }
    }

    private void BtnCopyReversePrompt_Click(object sender, RoutedEventArgs e)
    {
        var text = TxtReversePrompt?.Text ?? "";
        if (string.IsNullOrWhiteSpace(text))
        {
            TxtHint.Text = "提示词框是空的，可先运行“AI 提示词反推”或手动填写";
            return;
        }
        CopyText(text.Trim(), "已复制提示词框内容");
    }

    private void BtnCopyPrompt_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedAiInfo is null) return;
        var text = _selectedAiInfo.BuildCopyText();
        if (string.IsNullOrWhiteSpace(text))
        {
            TxtHint.Text = "当前图片没有可复制的提示词";
            return;
        }
        CopyText(text, "已复制 AI 提示词");
    }

    private async Task LoadPreviewAsync(AssetItemViewModel vm)
    {
        var lib = _library;
        if (lib is null) return;

        var generation = ++_previewGeneration;
        PreviewImage.Source = null;
        PreviewImage.Visibility = Visibility.Visible;
        PreviewFolderIcon.Visibility = vm.IsDirectory ? Visibility.Visible : Visibility.Collapsed;
        PreviewFileIcon.Visibility = vm.IsDirectory ? Visibility.Collapsed : Visibility.Visible;
        DetailAudioCard.Visibility = Visibility.Collapsed;
        DetailMediaControls.Visibility = Visibility.Collapsed;
        BtnDetailPlayOverlay.Visibility = Visibility.Collapsed;
        DetailPlayer.Visibility = Visibility.Collapsed;
        _detailMediaItem = null;
        _detailMediaIsAudio = false;
        _detailMediaPlaying = false;
        _detailMediaTimer.Stop();

        try
        {
            var rel = vm.RelativePath;
            var isDirectory = vm.IsDirectory;
            if (isDirectory)
            {
                var path = await Task.Run(() => lib.Thumbnails.GetFolderPreview(rel, 512));
                if (path is null || generation != _previewGeneration) return;
                var bitmap = await Task.Run(() => LoadBitmap(path, 512));
                if (bitmap is null || generation != _previewGeneration) return;
                PreviewImage.Source = bitmap;
                PreviewFolderIcon.Visibility = Visibility.Collapsed;
                PreviewFileIcon.Visibility = Visibility.Collapsed;
                return;
            }

            var item = vm.Item;
            var isAudio = MediaTypes.IsAudio(item);
            var isVideo = MediaTypes.IsVideo(item);
            if (isAudio || isVideo)
            {
                _detailMediaItem = item;
                _detailMediaIsAudio = isAudio;
                DetailMediaControls.Visibility = Visibility.Visible;
                DetailSeek.Value = 0;
                DetailSeek.Maximum = 1;
                TxtDetailMediaTime.Text = "00:00 / 00:00";
                BtnDetailPlayPause.Content = "▶ 播放";
                DetailPlayer.Source = null;

                if (isAudio)
                {
                    PreviewImage.Source = null;
                    PreviewImage.Visibility = Visibility.Collapsed;
                    PreviewFolderIcon.Visibility = Visibility.Collapsed;
                    PreviewFileIcon.Visibility = Visibility.Collapsed;
                    TxtDetailAudioMeta.Text = $"{item.Extension.ToUpperInvariant()} 音频 · {UiHelpers.FormatSize(item.Size)}";
                    DetailAudioCard.Visibility = Visibility.Visible;
                    DetailPlayer.Visibility = Visibility.Visible; // 位于音频卡片下层，用于播放音频
                    return;
                }

                // 视频：先用缩略图作为封面，中央提供播放按钮，点击后再显示 MediaElement
                BtnDetailPlayOverlay.Visibility = Visibility.Visible;
            }

            var thumbPath = await Task.Run(() => lib.Thumbnails.GetThumbnail(rel, 512, _config.FontPreviewText));
            if (thumbPath is null || generation != _previewGeneration) return;
            var thumb = await Task.Run(() => LoadBitmap(thumbPath, 512));
            if (thumb is null || generation != _previewGeneration) return;
            PreviewImage.Source = thumb;
            PreviewFolderIcon.Visibility = Visibility.Collapsed;
            PreviewFileIcon.Visibility = Visibility.Collapsed;
        }
        catch
        {
            // 保持默认图标
        }
    }

    // ---------- 详情面板内嵌视频 / 音频预览 ----------

    private void ResetDetailMedia()
    {
        _detailMediaItem = null;
        _detailMediaIsAudio = false;
        _detailMediaPlaying = false;
        _detailSeeking = false;
        _detailMediaTimer.Stop();
        try
        {
            DetailPlayer.Stop();
            DetailPlayer.Close();
        }
        catch
        {
            // 忽略停止播放器异常
        }
        DetailPlayer.Source = null;
        DetailPlayer.Visibility = Visibility.Collapsed;
        DetailAudioCard.Visibility = Visibility.Collapsed;
        DetailMediaControls.Visibility = Visibility.Collapsed;
        BtnDetailPlayOverlay.Visibility = Visibility.Collapsed;
        BtnDetailPlayPause.Content = "▶ 播放";
        DetailSeek.Value = 0;
        TxtDetailMediaTime.Text = "00:00 / 00:00";
        PreviewImage.Visibility = Visibility.Visible;
    }

    private void BtnDetailPlayPause_Click(object sender, RoutedEventArgs e)
    {
        if (_detailMediaItem is null || _library is null) return;
        try
        {
            if (_detailMediaPlaying)
            {
                DetailPlayer.Pause();
                _detailMediaPlaying = false;
                BtnDetailPlayPause.Content = "▶ 播放";
                _detailMediaTimer.Stop();
                return;
            }

            if (DetailPlayer.Source is null)
            {
                var full = _library.ToFullPath(_detailMediaItem.RelativePath);
                DetailPlayer.Source = new Uri(full, UriKind.Absolute);
            }

            DetailPlayer.Visibility = Visibility.Visible;
            if (!_detailMediaIsAudio)
            {
                PreviewImage.Visibility = Visibility.Collapsed;
                PreviewFileIcon.Visibility = Visibility.Collapsed;
                BtnDetailPlayOverlay.Visibility = Visibility.Collapsed;
            }
            if (DetailPlayer.NaturalDuration.HasTimeSpan && DetailPlayer.Position >= DetailPlayer.NaturalDuration.TimeSpan)
                DetailPlayer.Position = TimeSpan.Zero;
            DetailPlayer.SpeedRatio = 1.0;
            DetailPlayer.Play();
            _detailMediaPlaying = true;
            BtnDetailPlayPause.Content = "⏸ 暂停";
            _detailMediaTimer.Start();
        }
        catch (Exception ex)
        {
            TxtHint.Text = "预览播放失败：" + ex.Message;
        }
    }

    private void DetailPlayer_MediaOpened(object sender, RoutedEventArgs e)
    {
        if (_detailMediaItem is null) return;
        if (DetailPlayer.NaturalDuration.HasTimeSpan)
        {
            var total = DetailPlayer.NaturalDuration.TimeSpan.TotalSeconds;
            DetailSeek.Maximum = Math.Max(total, 0.001);
            if (_detailMediaIsAudio)
                TxtDetailAudioMeta.Text = $"{_detailMediaItem.Extension.ToUpperInvariant()} 音频 · {UiHelpers.FormatSize(_detailMediaItem.Size)} · 时长 {FormatDetailTime(total)}";
        }
        UpdateDetailMediaProgress();
    }

    private void DetailPlayer_MediaEnded(object sender, RoutedEventArgs e)
    {
        _detailMediaPlaying = false;
        _detailMediaTimer.Stop();
        BtnDetailPlayPause.Content = "▶ 播放";
        try { DetailPlayer.Position = TimeSpan.Zero; } catch { }
        DetailSeek.Value = 0;
        UpdateDetailMediaProgress();
    }

    private void DetailPlayer_MediaFailed(object sender, ExceptionRoutedEventArgs e)
    {
        _detailMediaPlaying = false;
        _detailMediaTimer.Stop();
        BtnDetailPlayPause.Content = "▶ 播放";
        TxtHint.Text = (_detailMediaIsAudio ? "无法预览音频：" : "无法预览视频：") +
                       (e.ErrorException?.Message ?? "格式或编码不受支持");
        if (!_detailMediaIsAudio)
        {
            DetailPlayer.Visibility = Visibility.Collapsed;
            PreviewImage.Visibility = Visibility.Visible;
            BtnDetailPlayOverlay.Visibility = _detailMediaItem is not null ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private void UpdateDetailMediaProgress()
    {
        if (_detailMediaItem is null) return;
        try
        {
            if (!_detailSeeking)
            {
                var total = DetailPlayer.NaturalDuration.HasTimeSpan ? DetailPlayer.NaturalDuration.TimeSpan.TotalSeconds : 0;
                if (total > 0)
                {
                    DetailSeek.Maximum = total;
                    DetailSeek.Value = Math.Clamp(DetailPlayer.Position.TotalSeconds, 0, total);
                }
            }
            TxtDetailMediaTime.Text = $"{FormatDetailTime(DetailSeek.Value)} / {FormatDetailTime(DetailSeek.Maximum)}";
        }
        catch
        {
            // 忽略播放器状态异常
        }
    }

    private void DetailSeek_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (UiHelpers.IsSliderThumbSource(e.OriginalSource))
        {
            _detailSeeking = true;
            return;
        }
        // 直接点击轨道：按点击位置立即定位，避免默认小步长导致定位不准
        UiHelpers.SetSliderValueFromPoint(DetailSeek, e);
        _detailSeeking = false;
        SeekDetailToSlider();
        e.Handled = true;
    }

    private void DetailSeek_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_detailSeeking) return;
        _detailSeeking = false;
        SeekDetailToSlider();
    }

    private void SeekDetailToSlider()
    {
        if (_detailMediaItem is null) return;
        try
        {
            DetailPlayer.Position = TimeSpan.FromSeconds(DetailSeek.Value);
            TxtDetailMediaTime.Text = $"{FormatDetailTime(DetailSeek.Value)} / {FormatDetailTime(DetailSeek.Maximum)}";
            if (!_detailMediaIsAudio && !_detailMediaPlaying)
            {
                // 暂停状态下拖动后短暂播放再暂停以刷新视频帧
                DetailPlayer.Play();
                DetailPlayer.Pause();
            }
        }
        catch
        {
            // 忽略跳转异常
        }
    }

    private static string FormatDetailTime(double seconds)
    {
        if (double.IsNaN(seconds) || double.IsInfinity(seconds) || seconds < 0) return "00:00";
        var t = TimeSpan.FromSeconds(seconds);
        return t.TotalHours >= 1
            ? $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}"
            : $"{t.Minutes:00}:{t.Seconds:00}";
    }

    private void ClearDetail()
    {
        _selectedVm = null;
        _selectedItem = null;
        _previewGeneration++;
        _techGeneration++;

        TxtDetailName.Text = "未选择";
        TxtDetailPath.Text = "";
        TxtDetailPath.ToolTip = null;
        TxtDetailMeta.Text = "";
        TxtDetailTech.Text = "";
        TechPanel.Visibility = Visibility.Collapsed;
        _selectedAiInfo = null;
        TxtDetailAi.Text = "";
        AiPanel.Visibility = Visibility.Collapsed;
        TxtTags.Text = "";
        TxtNote.Text = "";
        TxtReversePrompt.Text = "";
        CmbRating.SelectedIndex = 0;
        UpdateStarDisplay(0, false);
        TagChipsPanel?.Children.Clear();

        TxtTags.IsEnabled = false;
        TxtNote.IsEnabled = false;
        TxtReversePrompt.IsEnabled = false;
        BtnCopyReversePrompt.IsEnabled = false;
        CmbRating.IsEnabled = false;
        BtnSaveMeta.IsEnabled = false;
        BtnOpen.IsEnabled = false;
        BtnOpenExternal.IsEnabled = false;
        BtnCopyPath.IsEnabled = false;
        BtnReveal.IsEnabled = false;
        BtnRename.IsEnabled = false;
        BtnMove.IsEnabled = false;
        BtnFindSimilar.IsEnabled = false;
        BtnDetailAiSmart.IsEnabled = false;
        BtnDelete.IsEnabled = false;

        ResetDetailMedia();
        PreviewImage.Source = null;
        PreviewFolderIcon.Visibility = Visibility.Collapsed;
        PreviewFileIcon.Visibility = Visibility.Collapsed;
        TxtHint.Text = "";
    }

    // ---------- 元数据保存 ----------

    private void BtnSaveMeta_Click(object sender, RoutedEventArgs e)
    {
        if (_library == null || _selectedVm == null || _selectedItem == null) return;

        var tags = ParseTags(TxtTags.Text);
        var note = TxtNote.Text;
        var reversePrompt = TxtReversePrompt.Text.Trim();
        var rating = Math.Clamp(CmbRating.SelectedIndex, 0, 5);
        var rel = _selectedItem.RelativePath;

        try
        {
            var beforeMeta = _library.GetMetadata(rel);
            var before = new MetadataSnapshot
            {
                RelativePath = rel,
                Tags = beforeMeta.Tags.ToList(),
                Note = beforeMeta.Note,
                Rating = beforeMeta.Rating,
                ReversePrompt = beforeMeta.ReversePrompt
            };
            var meta = _library.SaveMetadata(rel, tags, note, rating, "ui", reversePrompt);
            var after = new MetadataSnapshot
            {
                RelativePath = rel,
                Tags = meta.Tags.ToList(),
                Note = meta.Note,
                Rating = meta.Rating,
                ReversePrompt = meta.ReversePrompt
            };
            PushMetadataUndo(before, after, "编辑元数据 " + _selectedItem.Name);
            var updated = _selectedItem with
            {
                Tags = meta.Tags,
                Note = meta.Note,
                Rating = meta.Rating,
                ReversePrompt = meta.ReversePrompt
            };
            _selectedItem = updated;
            _selectedVm.UpdateItem(updated);
            TxtTags.Text = string.Join(", ", meta.Tags);
            UpdateStarDisplay(meta.Rating, true);
            RebuildTagChips();
            RefreshKnownTags();
            TxtHint.Text = "标签 / 备注 / 评分 / 提示词已保存（可按 Ctrl+Z 撤销）";
            TxtStatus.Text = TxtHint.Text;
            UpdateStatusFromStats();
        }
        catch (Exception ex)
        {
            TxtHint.Text = "保存失败：" + ex.Message;
        }
    }

    // ---------- 工具栏 ----------

    private async void BtnSelectRoot_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog
        {
            Title = "选择资产库根目录",
            Multiselect = false
        };
        if (_library != null && Directory.Exists(_library.RootPath))
            dialog.InitialDirectory = _library.RootPath;

        if (dialog.ShowDialog(this) == true)
        {
            await LoadLibraryAsync(dialog.FolderName);
        }
    }

    private void BtnRefresh_Click(object sender, RoutedEventArgs e)
    {
        if (_library == null) return;
        RefreshTreeAndList();
    }

    private void BtnNewFolder_Click(object sender, RoutedEventArgs e)
    {
        CreateFolderUnder(_currentFolderRel, "新建文件夹", selectNew: false);
    }

    private void CreateFolderUnder(string parentRelative, string title, bool selectNew)
    {
        if (_library == null) return;
        var parentRel = LibraryPaths.NormalizeRelative(parentRelative);
        var display = parentRel.Length == 0 ? "库根目录" : parentRel;
        var name = PromptText(title, $"在“{display}”下新建文件夹", "新建文件夹");
        if (string.IsNullOrWhiteSpace(name)) return;

        OperationResult result;
        try
        {
            result = _library.Files.CreateFolder(parentRel, name, "ui");
        }
        catch (Exception ex)
        {
            result = new OperationResult { Success = false, Message = "新建文件夹失败：" + ex.Message };
        }
        if (!result.Success)
        {
            MessageBox.Show(this, result.Message + (result.Errors.Count > 0 ? "\n" + string.Join("\n", result.Errors) : ""),
                title, MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        TxtHint.Text = result.Message;
        if (selectNew)
        {
            ClearSearchSilently();
            var newRel = result.Steps.FirstOrDefault()?.Destination
                         ?? LibraryPaths.CombineRelative(parentRel, name.Trim());
            RebuildTree(newRel);
        }
        else
        {
            RefreshTreeAndList();
        }
    }

    private void BtnSettings_Click(object sender, RoutedEventArgs e)
    {
        var root = _library?.RootPath ?? _config.ActiveLibraryRoot ?? "";
        var dialog = new SettingsWindow(_config, _library, root) { Owner = this };
        if (dialog.ShowDialog() != true) return;

        _config.Theme = dialog.SelectedThemeValue;
        _config.OpenMediaInApp = dialog.OpenMediaInApp;
        _config.ThumbnailSize = dialog.SelectedThumbnailSizeValue;
        _config.ImportConflict = dialog.SelectedImportConflictValue;
        _config.FontPreviewText = dialog.FontPreviewText;
        _config.Llm = dialog.LlmSettings;
        _config.BrowserCaptureEnabled = dialog.BrowserCaptureEnabled;
        _config.BrowserCapturePort = dialog.BrowserCapturePort;
        _config.BrowserCaptureFolder = dialog.BrowserCaptureFolder;
        ConfigStore.Save(_config);

        ThemeManager.ApplyMode(ThemeManager.Parse(_config.Theme));
        ApplyThumbnailSizeSetting();
        var captureStatus = StartCaptureServer();
        if (_library != null) _ = RefreshListAsync();
        TxtHint.Text = "设置已保存" + (captureStatus.Length > 0 ? "；" + captureStatus : "");
        TxtStatus.Text = TxtHint.Text;
    }

    private void StopCaptureServer()
    {
        var server = _captureServer;
        _captureServer = null;
        if (server is null) return;
        try
        {
            server.ImageCaptured -= OnBrowserImageCaptured;
            server.Dispose();
        }
        catch
        {
            // 忽略停止本地采集服务时的异常
        }
    }

    private string StartCaptureServer()
    {
        StopCaptureServer();
        var lib = _library;
        if (lib is null) return "";
        if (!_config.BrowserCaptureEnabled) return "浏览器图片采集服务未启用";
        var port = _config.BrowserCapturePort is > 0 and <= 65535 ? _config.BrowserCapturePort : 52719;
        var folder = string.IsNullOrWhiteSpace(_config.BrowserCaptureFolder) ? "浏览器采集" : _config.BrowserCaptureFolder.Trim();
        var server = new BrowserCaptureServer(lib);
        server.ImageCaptured += OnBrowserImageCaptured;
        if (!server.Start(port, folder))
        {
            var error = server.LastError ?? "端口可能已被占用";
            server.ImageCaptured -= OnBrowserImageCaptured;
            server.Dispose();
            return $"浏览器图片采集服务启动失败（端口 {port}）：{error}";
        }
        _captureServer = server;
        return $"浏览器图片采集服务已启动（127.0.0.1:{server.Port} → {server.DefaultFolder}）";
    }

    private void OnBrowserImageCaptured(BrowserCaptureResult result)
    {
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (_library is null) return;
            _library.InvalidateCaches();
            _pendingHintAfterRefresh = $"已从浏览器采集图片：{result.RelativePath}";
            _pendingWatcherRefresh = true;
            _watchRefreshTimer.Stop();
            _watchRefreshTimer.Start();
        }));
    }

    private void ApplyThumbnailSizeSetting()
    {
        var size = (_config.ThumbnailSize ?? "medium").ToLowerInvariant();
        double width = size switch
        {
            "small" => 118.0,
            "large" => 204.0,
            _ => 150.0
        };
        if (_config.ThumbSizePx is int px) width = Math.Clamp(px, 96, 260);
        ApplyThumbResources(width);
        if (ThumbSizeSlider is not null)
        {
            _suppressThumbSlider = true;
            try { ThumbSizeSlider.Value = width; }
            finally { _suppressThumbSlider = false; }
        }
    }

    // ---------- 条目操作 ----------

    private void ListItems_PreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        var item = FindAncestor<ListViewItem>(e.OriginalSource as DependencyObject);
        if (item is null) return;
        if (ListItems.SelectedItems.Count > 1 || !item.IsSelected)
        {
            ListItems.SelectedItems.Clear();
            item.IsSelected = true;
        }
    }

    private void ListItems_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject source && FindAncestor<Button>(source) is not null) return;
        var container = FindAncestor<ListViewItem>(e.OriginalSource as DependencyObject);
        if (container?.DataContext is not AssetItemViewModel vm) return;
        if (vm.IsDirectory)
        {
            ClearAllFiltersSilently();
            NavigateToFolder(vm.RelativePath);
        }
        else OpenItem(vm);
    }

    private static T? FindAncestor<T>(DependencyObject? current) where T : DependencyObject
    {
        while (current is not null)
        {
            if (current is T match) return match;
            current = VisualTreeHelper.GetParent(current);
        }
        return null;
    }

    private void OpenItem(AssetItemViewModel vm)
    {
        if (_library == null) return;
        if (vm.IsDirectory)
        {
            ClearAllFiltersSilently();
            NavigateToFolder(vm.RelativePath);
            return;
        }

        if (_config.OpenMediaInApp)
        {
            OpenViewer(vm.Item);
            return;
        }

        OpenExternal(vm.Item);
    }

    private void OpenExternal(AssetItem item)
    {
        if (_library == null) return;
        try
        {
            var full = _library.ToFullPath(item.RelativePath);
            Process.Start(new ProcessStartInfo(full) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "打开失败：" + ex.Message, "资产管理器", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void OpenViewer(AssetItem item)
    {
        if (_library == null) return;

        var media = new List<AssetItem>();
        if (ListItems.ItemsSource is IEnumerable<AssetItemViewModel> vms)
        {
            media.AddRange(vms.Where(v => !v.IsDirectory).Select(v => v.Item));
        }
        if (!media.Any(m => m.RelativePath.Equals(item.RelativePath, StringComparison.OrdinalIgnoreCase)))
        {
            media.Insert(0, item);
        }

        var viewer = new ViewerWindow(_library, media, item.RelativePath) { Owner = this };
        viewer.ShowDialog();
    }

    private void BtnOpen_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedVm is not null) OpenItem(_selectedVm);
    }

    private void MenuOpen_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedVm is not null) OpenItem(_selectedVm);
    }

    private void BtnOpenExternal_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedItem is not null) OpenExternal(_selectedItem);
    }

    private void MenuOpenExternal_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedItem is not null) OpenExternal(_selectedItem);
    }

    private void BtnReveal_Click(object sender, RoutedEventArgs e)
    {
        if (_library == null || _selectedItem == null) return;
        try
        {
            var full = _library.ToFullPath(_selectedItem.RelativePath);
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{full}\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "定位失败：" + ex.Message, "资产管理器", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void MenuReveal_Click(object sender, RoutedEventArgs e) => BtnReveal_Click(sender, e);

    private void BtnRename_Click(object sender, RoutedEventArgs e)
    {
        if (_library == null) return;
        var selected = SelectedItemViewModels();
        var target = selected.FirstOrDefault()?.Item ?? _selectedItem;
        if (target == null) return;

        var newName = PromptText("重命名", "新名称", target.Name);
        if (string.IsNullOrWhiteSpace(newName) || newName.Trim() == target.Name) return;

        var result = _library.Files.Rename(target.RelativePath, newName, "ui");
        if (!result.Success)
        {
            MessageBox.Show(this, result.Message + (result.Errors.Count > 0 ? "\n" + string.Join("\n", result.Errors) : ""),
                "重命名", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var moves = result.Steps
            .Where(s => s.Source is not null && s.Destination is not null
                        && !s.Source.Equals(s.Destination, StringComparison.Ordinal))
            .ToList();
        if (moves.Count > 0)
            PushUndo(new UndoRecord { Label = "重命名 " + target.Name, Moves = moves });

        TxtHint.Text = result.Message;
        TxtStatus.Text = result.Message;
        RefreshTreeAndList();
    }

    private void MenuRename_Click(object sender, RoutedEventArgs e) => BtnRename_Click(sender, e);

    // ---------- 撤销 ----------

    private void PushUndo(UndoRecord record)
    {
        if (record.IsEmpty) return;
        _undoStack.Add(record);
        if (_undoStack.Count > 50) _undoStack.RemoveAt(0);
        _redoStack.Clear();
        UpdateUndoButton();
    }

    private void UpdateUndoButton()
    {
        if (BtnUndo is null) return;
        BtnUndo.IsEnabled = _undoStack.Count > 0;
        BtnUndo.ToolTip = _undoStack.Count > 0 ? "撤销上一步：" + _undoStack[^1].Label : "没有可撤销的操作";
        if (BtnRedo is not null)
        {
            BtnRedo.IsEnabled = _redoStack.Count > 0;
            BtnRedo.ToolTip = _redoStack.Count > 0 ? "重做下一步：" + _redoStack[^1].Label : "没有可重做的操作";
        }
    }

    private async void BtnUndo_Click(object sender, RoutedEventArgs e) => await UndoLastAsync();
    private async void BtnRedo_Click(object sender, RoutedEventArgs e) => await RedoLastAsync();
    private async void BtnCancelImport_Click(object sender, RoutedEventArgs e)
    {
        try { _importCts?.Cancel(); } catch { }
        TxtStatus.Text = "正在取消导入…";
    }

    private async Task UndoLastAsync()
    {
        if (_library == null || _undoStack.Count == 0) return;
        var record = _undoStack[^1];
        _undoStack.RemoveAt(_undoStack.Count - 1);
        UpdateUndoButton();
        var success = await ApplyHistoryAsync(record, redo: false);
        if (success && record.Created.Count == 0 && record.TrashIds.Count == 0)
        {
            _redoStack.Add(record);
            if (_redoStack.Count > 50) _redoStack.RemoveAt(0);
        }
        UpdateUndoButton();
        RefreshTreeAndList();
    }

    private async Task RedoLastAsync()
    {
        if (_library == null || _redoStack.Count == 0) return;
        var record = _redoStack[^1];
        _redoStack.RemoveAt(_redoStack.Count - 1);
        UpdateUndoButton();
        var success = await ApplyHistoryAsync(record, redo: true);
        if (success)
        {
            _undoStack.Add(record);
            if (_undoStack.Count > 50) _undoStack.RemoveAt(0);
        }
        UpdateUndoButton();
        RefreshTreeAndList();
    }

    private async Task<bool> ApplyHistoryAsync(UndoRecord record, bool redo)
    {
        var lib = _library;
        if (lib == null) return false;
        TxtStatus.Text = (redo ? "正在重做：" : "正在撤销：") + record.Label + "…";

        OperationResult result;
        try
        {
            result = await Task.Run(() =>
            {
                var errors = new List<string>();
                if (record.Created.Count > 0 && !redo)
                {
                    var del = lib.Files.Delete(record.Created, confirmed: true, actor: "ui");
                    errors.AddRange(del.Errors);
                }
                if (record.Moves.Count > 0)
                {
                    var pairs = record.Moves
                        .Where(s => s.Source is not null && s.Destination is not null)
                        .Select(s => redo
                            ? (From: s.Source!, To: s.Destination!)
                            : (From: s.Destination!, To: s.Source!))
                        .ToList();
                    var renamed = lib.Files.RenameMany(pairs, "ui");
                    errors.AddRange(renamed.Errors);
                }
                foreach (var change in record.MetadataChanges)
                {
                    var snap = redo ? change.After : change.Before;
                    try { lib.SaveMetadata(change.RelativePath, snap.Tags, snap.Note, snap.Rating, "ui", snap.ReversePrompt); }
                    catch (Exception ex) { errors.Add($"{change.RelativePath}：{ex.Message}"); }
                }
                if (record.TrashIds.Count > 0 && !redo)
                {
                    foreach (var id in record.TrashIds)
                    {
                        var restored = lib.RestoreTrash(id, "ui");
                        errors.AddRange(restored.Errors);
                    }
                }
                return new OperationResult
                {
                    Success = errors.Count == 0,
                    Message = errors.Count == 0
                        ? $"已{(redo ? "重做" : "撤销")}：{record.Label}"
                        : $"{(redo ? "重做" : "撤销")} {record.Label} 时有 {errors.Count} 项失败",
                    Errors = errors
                };
            });
        }
        catch (Exception ex)
        {
            result = new OperationResult { Success = false, Message = (redo ? "重做失败：" : "撤销失败：") + ex.Message, Errors = new[] { ex.Message } };
        }

        if (!ReferenceEquals(_library, lib)) return false;
        TxtHint.Text = result.Message;
        TxtStatus.Text = result.Message;
        if (!result.Success)
        {
            MessageBox.Show(this, result.Message + (result.Errors.Count > 0 ? "\n" + string.Join("\n", result.Errors) : ""),
                redo ? "重做" : "撤销", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        return result.Success;
    }

    private List<AssetItemViewModel> SelectedItemViewModels()
    {
        var list = ListItems.SelectedItems.OfType<AssetItemViewModel>().ToList();
        if (list.Count == 0 && _selectedVm is not null) list.Add(_selectedVm);
        return list;
    }

    private async void BtnMove_Click(object sender, RoutedEventArgs e)
    {
        var lib = _library;
        if (lib == null) return;
        var selected = SelectedItemViewModels();
        if (selected.Count == 0) return;

        var first = selected[0].Item;
        var parentRel = LibraryPaths.GetParent(first.RelativePath);
        var dialog = new OpenFolderDialog
        {
            Title = selected.Count == 1 ? $"把“{first.Name}”移动到…" : $"把选中的 {selected.Count} 项移动到…",
            Multiselect = false
        };
        try { dialog.InitialDirectory = lib.ToFullPath(parentRel); }
        catch { dialog.InitialDirectory = lib.RootPath; }

        if (dialog.ShowDialog(this) != true) return;

        var targetFull = dialog.FolderName;
        if (!lib.Paths.IsInsideRoot(targetFull) || lib.Paths.IsInMeta(targetFull))
        {
            MessageBox.Show(this, "目标文件夹必须在当前库根目录内。", "移动", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        string destRel;
        try { destRel = lib.ToRelativePath(targetFull); }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "移动", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var paths = selected.Select(v => v.RelativePath).ToList();
        await MoveInternalAsync(lib, paths, destRel);
    }

    private void MenuMove_Click(object sender, RoutedEventArgs e) => BtnMove_Click(sender, e);

    private async void TreeMoveFolder_Click(object sender, RoutedEventArgs e)
    {
        var lib = _library;
        if (lib is null) return;
        var node = TreeContextTarget;
        if (node is null) return;
        if (node.RelativePath.Length == 0)
        {
            TxtHint.Text = "不能移动库根目录";
            TxtStatus.Text = TxtHint.Text;
            return;
        }

        var oldRel = node.RelativePath;
        var name = LibraryPaths.GetName(oldRel);
        var parentRel = LibraryPaths.GetParent(oldRel);
        var dialog = new OpenFolderDialog
        {
            Title = $"把文件夹“{name}”移动到…",
            Multiselect = false
        };
        try { dialog.InitialDirectory = lib.ToFullPath(parentRel); }
        catch { dialog.InitialDirectory = lib.RootPath; }

        if (dialog.ShowDialog(this) != true) return;

        var targetFull = dialog.FolderName;
        if (!lib.Paths.IsInsideRoot(targetFull) || lib.Paths.IsInMeta(targetFull))
        {
            MessageBox.Show(this, "目标文件夹必须在当前库根目录内。", "移动", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        string destRel;
        try { destRel = lib.ToRelativePath(targetFull); }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "移动", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (!CanMoveAny(new[] { oldRel }, destRel))
        {
            TxtHint.Text = "没有可移动的项（可能已在目标文件夹中，或不能移动到自身 / 子文件夹）";
            TxtStatus.Text = TxtHint.Text;
            return;
        }

        // 如果当前正在查看被移动的文件夹或其子文件夹，移动后跟随到新位置
        var newRel = LibraryPaths.CombineRelative(destRel, name);
        var current = _currentFolderRel;
        string? navigateAfter = null;
        if (current.Equals(oldRel, StringComparison.OrdinalIgnoreCase))
            navigateAfter = newRel;
        else if (current.StartsWith(oldRel + "/", StringComparison.OrdinalIgnoreCase))
            navigateAfter = newRel + current[oldRel.Length..];

        await MoveInternalAsync(lib, new[] { oldRel }, destRel, navigateAfter);
    }

    private async void BtnDelete_Click(object sender, RoutedEventArgs e)
    {
        await DeleteSelectedToTrashAsync();
    }

    private async Task DeleteSelectedToTrashAsync()
    {
        var lib = _library;
        if (lib == null || _deleting) return;
        var selected = SelectedItemViewModels();
        if (selected.Count == 0) return;
        await DeletePathsToTrashAsync(selected.Select(v => v.RelativePath).ToList());
    }

    private async Task DeletePathsToTrashAsync(IReadOnlyList<string> paths, string? navigateAfterDelete = null)
    {
        var lib = _library;
        if (lib == null || _deleting || paths.Count == 0) return;

        _deleting = true;
        var previousDeleteEnabled = BtnDelete?.IsEnabled ?? false;
        if (BtnDelete != null) BtnDelete.IsEnabled = false;
        try
        {
            TxtHint.Text = $"正在删除 {paths.Count} 项，请稍候…";
            TxtStatus.Text = TxtHint.Text;
            var result = await Task.Run(() => lib.Files.DeleteToTrash(paths, confirmed: true, actor: "ui"));
            if (!ReferenceEquals(_library, lib)) return;
            if (!result.Success)
            {
                MessageBox.Show(this, result.Message + (result.Errors.Count > 0 ? "\n" + string.Join("\n", result.Errors) : ""),
                    "删除", MessageBoxButton.OK, MessageBoxImage.Warning);
                TxtHint.Text = result.Message;
                TxtStatus.Text = TxtHint.Text;
                return;
            }

            var trashIds = new List<long>();
            foreach (var step in result.Steps)
            {
                if (step.Action == "delete_to_trash" && step.Destination is { } dest && dest.StartsWith("trash:", StringComparison.Ordinal)
                    && long.TryParse(dest[6..], out var id))
                    trashIds.Add(id);
            }
            if (trashIds.Count > 0)
                PushUndo(new UndoRecord { Label = $"删除 {trashIds.Count} 项", TrashIds = trashIds });

            var deleteMessage = result.Message + "（可在“最近删除”或按 Ctrl+Z 恢复）";
            _pendingHintAfterRefresh = deleteMessage;
            TxtHint.Text = deleteMessage;
            TxtStatus.Text = deleteMessage;
            if (navigateAfterDelete is not null)
            {
                ClearAllFiltersSilently();
                NavigateToFolder(navigateAfterDelete, recordHistory: false, rebuildTree: true);
            }
            else
            {
                RefreshTreeAndList();
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "删除失败：" + ex.Message, "删除", MessageBoxButton.OK, MessageBoxImage.Warning);
            TxtHint.Text = "删除失败：" + ex.Message;
            TxtStatus.Text = TxtHint.Text;
        }
        finally
        {
            _deleting = false;
            if (BtnDelete != null) BtnDelete.IsEnabled = previousDeleteEnabled;
        }
    }

    private void MenuDelete_Click(object sender, RoutedEventArgs e) => BtnDelete_Click(sender, e);

    // ---------- 复制路径 ----------

    private void CopyText(string text, string hint)
    {
        try
        {
            Clipboard.SetDataObject(text, true);
            TxtHint.Text = hint;
            TxtStatus.Text = hint;
        }
        catch (Exception ex)
        {
            TxtHint.Text = "复制失败：" + ex.Message;
        }
    }

    private void CopyItemPath(AssetItem? item, bool relative)
    {
        if (_library == null || item == null) return;
        try
        {
            if (relative)
            {
                CopyText(item.RelativePath, "已复制相对路径：" + item.RelativePath);
            }
            else
            {
                var full = _library.ToFullPath(item.RelativePath);
                CopyText(full, "已复制完整路径：" + full);
            }
        }
        catch (Exception ex)
        {
            TxtHint.Text = "复制失败：" + ex.Message;
        }
    }

    private void BtnCopyPath_Click(object sender, RoutedEventArgs e) => CopyItemPath(_selectedItem, relative: false);

    private void MenuCopyFullPath_Click(object sender, RoutedEventArgs e) => CopyItemPath(_selectedItem, relative: false);

    private void MenuCopyRelativePath_Click(object sender, RoutedEventArgs e) => CopyItemPath(_selectedItem, relative: true);

    private void TileCopyPath_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement element && element.DataContext is AssetItemViewModel vm)
            CopyItemPath(vm.Item, relative: false);
    }

    // ---------- 左侧目录树右键菜单 ----------

    private void TreeFolders_PreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        var item = FindAncestor<TreeViewItem>(e.OriginalSource as DependencyObject);
        _treeContextNode = item?.DataContext as FolderNode;
        if (item is not null && !item.IsSelected) item.IsSelected = true;
    }

    private FolderNode? TreeContextTarget =>
        _treeContextNode is { IsPlaceholder: false } node ? node : _rootNode;

    private void TreeNewSubfolder_Click(object sender, RoutedEventArgs e)
    {
        var node = TreeContextTarget;
        if (node is null) return;
        CreateFolderUnder(node.RelativePath, "新建子文件夹", selectNew: true);
    }

    private void TreeNewRootFolder_Click(object sender, RoutedEventArgs e)
    {
        CreateFolderUnder("", "新建文件夹", selectNew: true);
    }

    private void TreeRenameFolder_Click(object sender, RoutedEventArgs e)
    {
        if (_library is null) return;
        var node = TreeContextTarget;
        if (node is null) return;
        if (node.RelativePath.Length == 0)
        {
            TxtHint.Text = "不能重命名库根目录";
            TxtStatus.Text = TxtHint.Text;
            return;
        }

        var oldName = LibraryPaths.GetName(node.RelativePath);
        var newName = PromptText("重命名文件夹", "新文件夹名称", oldName);
        if (string.IsNullOrWhiteSpace(newName)) return;
        var trimmed = newName.Trim();
        if (trimmed == oldName) return;

        var oldRel = node.RelativePath;
        var parent = LibraryPaths.GetParent(oldRel);
        var newRel = LibraryPaths.CombineRelative(parent, trimmed);
        var result = _library.Files.Rename(oldRel, trimmed, "ui");
        if (!result.Success)
        {
            MessageBox.Show(this, result.Message + (result.Errors.Count > 0 ? "\n" + string.Join("\n", result.Errors) : ""),
                "重命名文件夹", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var current = _currentFolderRel;
        var target = current;
        if (current.Equals(oldRel, StringComparison.OrdinalIgnoreCase) ||
            current.StartsWith(oldRel + "/", StringComparison.OrdinalIgnoreCase))
        {
            target = newRel + current[oldRel.Length..];
        }
        _pendingHintAfterRefresh = result.Message;
        TxtHint.Text = result.Message;
        TxtStatus.Text = TxtHint.Text;
        RebuildTree(target);
        UpdateNavButtons();
    }

    private async void TreeDeleteFolder_Click(object sender, RoutedEventArgs e)
    {
        await TreeDeleteFolderAsync();
    }

    private async Task TreeDeleteFolderAsync()
    {
        var lib = _library;
        if (lib is null || _deleting) return;
        var node = TreeContextTarget;
        if (node is null) return;
        var rel = node.RelativePath;
        if (rel.Length == 0)
        {
            TxtHint.Text = "不能删除库根目录";
            TxtStatus.Text = TxtHint.Text;
            return;
        }

        var current = _currentFolderRel;
        string? navigateAfter = null;
        if (current.Equals(rel, StringComparison.OrdinalIgnoreCase) ||
            current.StartsWith(rel + "/", StringComparison.OrdinalIgnoreCase))
        {
            navigateAfter = LibraryPaths.GetParent(rel);
        }
        await DeletePathsToTrashAsync(new[] { rel }, navigateAfterDelete: navigateAfter);
    }

    private void TreeCopyPath_Click(object sender, RoutedEventArgs e)
    {
        if (_library is null) return;
        var node = TreeContextTarget;
        if (node is null) return;
        try
        {
            var full = node.RelativePath.Length == 0 ? _library.RootPath : _library.ToFullPath(node.RelativePath);
            CopyText(full, "已复制路径：" + full);
        }
        catch (Exception ex)
        {
            TxtHint.Text = "复制失败：" + ex.Message;
        }
    }

    private void TreeRefresh_Click(object sender, RoutedEventArgs e)
    {
        if (_library != null) RefreshTreeAndList();
    }

    // ---------- 拖放：外部导入 / 内部移动 ----------

    private void ListItems_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject source && FindAncestor<Button>(source) is not null)
        {
            CancelMarquee();
            _dragArmed = false;
            _dragCandidate = null;
            _dragSelectionSnapshot = null;
            return;
        }
        var item = FindAncestor<ListViewItem>(e.OriginalSource as DependencyObject);
        var alt = (Keyboard.Modifiers & ModifierKeys.Alt) != 0;
        // 从空白区域拖动，或按住 Alt 从任意位置拖动：开始鼠标框选
        if (item is null || alt)
        {
            _dragArmed = false;
            _dragCandidate = null;
            _dragSelectionSnapshot = null;
            _marqueeCandidate = true;
            _marqueeActive = false;
            _marqueeStart = e.GetPosition(ListItems);
            _marqueeAdditive = (Keyboard.Modifiers & (ModifierKeys.Control | ModifierKeys.Shift)) != 0;
            _marqueeBaseSelection = new HashSet<AssetItemViewModel>(ListItems.SelectedItems.OfType<AssetItemViewModel>());
            _marqueeCurrentHits = new List<AssetItemViewModel>();
            // Alt+在条目上拖动时由框选接管，避免先触发普通点选
            if (item is not null) e.Handled = true;
            return;
        }
        CancelMarquee();
        _dragCandidate = item.DataContext as AssetItemViewModel;
        _dragStart = e.GetPosition(ListItems);
        _dragArmed = _dragCandidate is not null;
        // 在已多选的情况下按住其中一个条目拖拽时，ListView 会把选择折叠成单项；
        // 这里先记下完整多选集合，真正开始拖拽时恢复并拖出所有选中项。
        _dragSelectionSnapshot = _dragArmed && item.IsSelected && ListItems.SelectedItems.Count > 1
            ? ListItems.SelectedItems.OfType<AssetItemViewModel>().ToList()
            : null;
    }

    private void ListItems_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        _dragSelectionSnapshot = null;
        if (_marqueeActive)
        {
            FinishMarquee();
            e.Handled = true;
            return;
        }
        _marqueeCandidate = false;
        _dragArmed = false;
        _dragCandidate = null;
    }

    private void ListItems_LostMouseCapture(object sender, MouseEventArgs e)
    {
        // 只处理 ListView 自身丢失捕获；子元素丢失捕获冒泡或捕获失败时忽略
        if (!_marqueeActive || _marqueeCapturing) return;
        if (!ReferenceEquals(e.OriginalSource, ListItems)) return;
        FinishMarquee();
    }

    private void CancelMarquee()
    {
        _marqueeCandidate = false;
        if (_marqueeActive)
        {
            _marqueeActive = false;
            if (SelectionMarqueeRect is not null) SelectionMarqueeRect.Visibility = Visibility.Collapsed;
            if (Mouse.Captured == ListItems) ListItems.ReleaseMouseCapture();
        }
        _marqueeCurrentHits = new List<AssetItemViewModel>();
    }

    private void StartMarquee()
    {
        _marqueeCandidate = false;
        _marqueeActive = true;
        _marqueeCurrentHits = new List<AssetItemViewModel>();
        if (Mouse.LeftButton == MouseButtonState.Pressed)
        {
            _marqueeCapturing = true;
            try { ListItems.CaptureMouse(); } catch { }
            finally { _marqueeCapturing = false; }
        }
        if (SelectionMarqueeRect is not null) SelectionMarqueeRect.Visibility = Visibility.Visible;
    }

    private void UpdateMarquee(Point current)
    {
        if (ListItems is null || SelectionMarqueeRect is null) return;
        var maxX = Math.Max(1, ListItems.ActualWidth);
        var maxY = Math.Max(1, ListItems.ActualHeight);
        var x1 = Math.Clamp(_marqueeStart.X, 0, maxX);
        var y1 = Math.Clamp(_marqueeStart.Y, 0, maxY);
        var x2 = Math.Clamp(current.X, 0, maxX);
        var y2 = Math.Clamp(current.Y, 0, maxY);
        var rect = new Rect(Math.Min(x1, x2), Math.Min(y1, y2),
            Math.Abs(x2 - x1), Math.Abs(y2 - y1));
        Canvas.SetLeft(SelectionMarqueeRect, rect.X);
        Canvas.SetTop(SelectionMarqueeRect, rect.Y);
        SelectionMarqueeRect.Width = rect.Width;
        SelectionMarqueeRect.Height = rect.Height;
        UpdateMarqueeSelection(rect);
    }

    private void UpdateMarqueeSelection(Rect rect)
    {
        if (rect.Width < 1 && rect.Height < 1) return;
        var hits = new List<AssetItemViewModel>();
        var count = ListItems.Items.Count;
        for (var i = 0; i < count; i++)
        {
            if (ListItems.ItemContainerGenerator.ContainerFromIndex(i) is not ListViewItem container) continue;
            if (container.ActualWidth <= 0 || container.ActualHeight <= 0) continue;
            try
            {
                var bounds = container.TransformToAncestor(ListItems)
                    .TransformBounds(new Rect(0, 0, container.ActualWidth, container.ActualHeight));
                if (rect.IntersectsWith(bounds) && container.DataContext is AssetItemViewModel vm)
                    hits.Add(vm);
            }
            catch
            {
                // 容器正在回收时忽略
            }
        }
        _marqueeCurrentHits = hits;

        var selection = _marqueeAdditive
            ? new HashSet<AssetItemViewModel>(_marqueeBaseSelection)
            : new HashSet<AssetItemViewModel>();
        foreach (var vm in hits) selection.Add(vm);

        _suppressSelection = true;
        try
        {
            foreach (var selected in ListItems.SelectedItems.OfType<AssetItemViewModel>().ToList())
            {
                if (!selection.Contains(selected)) ListItems.SelectedItems.Remove(selected);
            }
            foreach (var vm in selection)
            {
                if (!ListItems.SelectedItems.Contains(vm)) ListItems.SelectedItems.Add(vm);
            }
        }
        finally
        {
            _suppressSelection = false;
        }
        UpdateBatchBar();
    }

    private void FinishMarquee()
    {
        if (!_marqueeActive)
        {
            _marqueeCandidate = false;
            return;
        }
        _marqueeActive = false;
        _marqueeCandidate = false;
        if (SelectionMarqueeRect is not null) SelectionMarqueeRect.Visibility = Visibility.Collapsed;
        if (Mouse.Captured == ListItems) ListItems.ReleaseMouseCapture();

        var first = ListItems.SelectedItems.OfType<AssetItemViewModel>().FirstOrDefault();
        if (first is null) ClearDetail();
        else ShowItemDetail(first);
        UpdateBatchBar();
    }

    private void ListItems_MouseMove(object sender, MouseEventArgs e)
    {
        var pos = e.GetPosition(ListItems);
        if (_marqueeCandidate && e.LeftButton == MouseButtonState.Pressed)
        {
            if (!_marqueeActive)
            {
                if (Math.Abs(pos.X - _marqueeStart.X) < SystemParameters.MinimumHorizontalDragDistance &&
                    Math.Abs(pos.Y - _marqueeStart.Y) < SystemParameters.MinimumVerticalDragDistance)
                    return;
                StartMarquee();
            }
            UpdateMarquee(pos);
            e.Handled = true;
            return;
        }
        if (_marqueeActive)
        {
            if (e.LeftButton == MouseButtonState.Pressed)
            {
                UpdateMarquee(pos);
                e.Handled = true;
            }
            else FinishMarquee();
            return;
        }
        if (!_dragArmed || e.LeftButton != MouseButtonState.Pressed || _library is null) return;
        if (Math.Abs(pos.X - _dragStart.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(pos.Y - _dragStart.Y) < SystemParameters.MinimumVerticalDragDistance) return;

        _dragArmed = false;
        var snapshot = _dragSelectionSnapshot;
        _dragSelectionSnapshot = null;
        // 鼠标按下时 ListView 已把多选折叠成点击的那一项，这里恢复完整多选再拖出
        if (snapshot is { Count: > 1 } && ListItems.SelectedItems.Count < snapshot.Count)
        {
            _suppressSelection = true;
            try
            {
                foreach (var vm in snapshot)
                {
                    if (ListItems.Items.Contains(vm) && !ListItems.SelectedItems.Contains(vm))
                        ListItems.SelectedItems.Add(vm);
                }
            }
            finally
            {
                _suppressSelection = false;
            }
            UpdateBatchBar();
        }

        var dragVms = snapshot ?? ListItems.SelectedItems.OfType<AssetItemViewModel>().ToList();
        var paths = dragVms
            .Where(v => ListItems.Items.Contains(v))
            .Select(v => v.RelativePath)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (paths.Count == 0 && _dragCandidate is not null) paths.Add(_dragCandidate.RelativePath);
        paths = paths.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (paths.Count == 0) return;

        var data = CreateInternalDragData(_library, paths);

        try
        {
            DragDrop.DoDragDrop(ListItems, data, DragDropEffects.Move | DragDropEffects.Copy);
        }
        finally
        {
            HideDropOverlay();
        }
    }

    private static DataObject CreateInternalDragData(AssetLibrary lib, IReadOnlyList<string> paths)
    {
        var data = new DataObject();
        data.SetData(InternalPathsFormat, string.Join("\n", paths));
        var files = new StringCollection();
        foreach (var rel in paths)
        {
            try
            {
                var full = lib.ToFullPath(rel);
                if (File.Exists(full) || Directory.Exists(full)) files.Add(full);
            }
            catch
            {
                // 忽略无法解析的路径
            }
        }
        if (files.Count > 0) data.SetFileDropList(files);
        return data;
    }

    private void TreeFolders_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject source && FindAncestor<ToggleButton>(source) is not null)
        {
            _treeDragArmed = false;
            _treeDragCandidate = null;
            return;
        }
        var item = FindAncestor<TreeViewItem>(e.OriginalSource as DependencyObject);
        var node = item?.DataContext as FolderNode;
        if (node is null || node.IsPlaceholder || node.RelativePath.Length == 0)
        {
            _treeDragArmed = false;
            _treeDragCandidate = null;
            return;
        }
        _treeDragCandidate = node;
        _treeDragStart = e.GetPosition(TreeFolders);
        _treeDragArmed = true;
    }

    private void TreeFolders_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_treeDragArmed || e.LeftButton != MouseButtonState.Pressed || _library is null) return;
        var pos = e.GetPosition(TreeFolders);
        if (Math.Abs(pos.X - _treeDragStart.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(pos.Y - _treeDragStart.Y) < SystemParameters.MinimumVerticalDragDistance) return;

        _treeDragArmed = false;
        var node = _treeDragCandidate;
        _treeDragCandidate = null;
        if (node is null || node.RelativePath.Length == 0) return;

        var data = CreateInternalDragData(_library, new[] { node.RelativePath });
        try
        {
            DragDrop.DoDragDrop(TreeFolders, data, DragDropEffects.Move | DragDropEffects.Copy);
        }
        finally
        {
            HideDropOverlay();
        }
    }

    private static string[]? GetInternalPaths(IDataObject data)
    {
        if (!data.GetDataPresent(InternalPathsFormat)) return null;
        if (data.GetData(InternalPathsFormat) is not string raw || raw.Length == 0) return null;
        var paths = raw.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        return paths.Length == 0 ? null : paths;
    }

    private static string DisplayFolder(string relativePath) => relativePath.Length == 0 ? "库根目录" : relativePath;

    private string ResolveTreeDropTarget(DragEventArgs e)
    {
        var hit = TreeFolders.InputHitTest(e.GetPosition(TreeFolders)) as DependencyObject;
        var item = FindAncestor<TreeViewItem>(hit);
        if (item?.DataContext is FolderNode node && !node.IsPlaceholder) return node.RelativePath;
        return _rootNode?.RelativePath ?? "";
    }

    private string ResolveListDropTarget(DragEventArgs e)
    {
        var hit = ListItems.InputHitTest(e.GetPosition(ListItems)) as DependencyObject;
        var item = FindAncestor<ListViewItem>(hit);
        if (item?.DataContext is AssetItemViewModel vm && vm.IsDirectory) return vm.RelativePath;
        return _currentFolderRel;
    }

    private static bool CanMoveAny(IReadOnlyList<string> paths, string destRel)
    {
        string dest;
        try { dest = LibraryPaths.NormalizeRelative(destRel); }
        catch { return false; }

        foreach (var raw in paths)
        {
            string path;
            try { path = LibraryPaths.NormalizeRelative(raw); }
            catch { continue; }
            if (path.Length == 0) continue;
            if (dest.Equals(path, StringComparison.OrdinalIgnoreCase)
                || dest.StartsWith(path + "/", StringComparison.OrdinalIgnoreCase))
                continue;
            if (LibraryPaths.GetParent(path).Equals(dest, StringComparison.OrdinalIgnoreCase))
                continue;
            return true;
        }
        return false;
    }

    private void HandleDragOver(DragEventArgs e, string targetRel)
    {
        if (_library is null)
        {
            e.Effects = DragDropEffects.None;
            e.Handled = true;
            return;
        }

        var internalPaths = GetInternalPaths(e.Data);
        if (internalPaths is not null)
        {
            if (CanMoveAny(internalPaths, targetRel))
            {
                e.Effects = DragDropEffects.Move;
                ShowDropOverlay($"松开以移动到：{DisplayFolder(targetRel)}");
            }
            else
            {
                e.Effects = DragDropEffects.None;
                ShowDropOverlay($"不能移动到：{DisplayFolder(targetRel)}");
            }
        }
        else if (e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            e.Effects = DragDropEffects.Copy;
            ShowDropOverlay($"松开以导入（复制）到：{DisplayFolder(targetRel)}");
        }
        else
        {
            e.Effects = DragDropEffects.None;
        }
        e.Handled = true;
    }

    private void ShowDropOverlay(string text)
    {
        if (_lastDropHint == text && DropOverlay.Visibility == Visibility.Visible) return;
        _lastDropHint = text;
        TxtDropOverlay.Text = text;
        DropOverlay.Visibility = Visibility.Visible;
    }

    private void HideDropOverlay()
    {
        _lastDropHint = "";
        if (DropOverlay is not null) DropOverlay.Visibility = Visibility.Collapsed;
    }

    private void Window_DragOver(object sender, DragEventArgs e) => HandleDragOver(e, _currentFolderRel);
    private void TreeFolders_DragOver(object sender, DragEventArgs e) => HandleDragOver(e, ResolveTreeDropTarget(e));
    private void ListItems_DragOver(object sender, DragEventArgs e) => HandleDragOver(e, ResolveListDropTarget(e));
    private void Window_DragLeave(object sender, DragEventArgs e) => HideDropOverlay();
    private void TreeFolders_DragLeave(object sender, DragEventArgs e) => HideDropOverlay();
    private void ListItems_DragLeave(object sender, DragEventArgs e) => HideDropOverlay();

    private async void Window_Drop(object sender, DragEventArgs e)
    {
        e.Handled = true;
        HideDropOverlay();
        await HandleDropAsync(e.Data, _currentFolderRel);
    }

    private async void TreeFolders_Drop(object sender, DragEventArgs e)
    {
        e.Handled = true;
        var target = ResolveTreeDropTarget(e);
        HideDropOverlay();
        await HandleDropAsync(e.Data, target);
    }

    private async void ListItems_Drop(object sender, DragEventArgs e)
    {
        e.Handled = true;
        var target = ResolveListDropTarget(e);
        HideDropOverlay();
        await HandleDropAsync(e.Data, target);
    }

    private async Task HandleDropAsync(IDataObject data, string targetRel)
    {
        var lib = _library;
        if (lib is null) return;

        var internalPaths = GetInternalPaths(data);
        if (internalPaths is not null)
        {
            if (!CanMoveAny(internalPaths, targetRel))
            {
                TxtHint.Text = "没有可移动的项（可能已在目标文件夹中，或不能移动到自身 / 子文件夹）";
                return;
            }
            await MoveInternalAsync(lib, internalPaths, targetRel);
            return;
        }

        if (data.GetDataPresent(DataFormats.FileDrop) &&
            data.GetData(DataFormats.FileDrop) is string[] files && files.Length > 0)
        {
            await ImportExternalAsync(lib, files, targetRel);
        }
    }

    private async Task MoveInternalAsync(AssetLibrary lib, IReadOnlyList<string> paths, string destRel, string? navigateAfter = null)
    {
        var dest = LibraryPaths.NormalizeRelative(destRel);
        TxtStatus.Text = $"正在移动 {paths.Count} 项到“{DisplayFolder(dest)}”…";

        OperationResult result;
        try
        {
            result = await Task.Run(() => lib.Files.Move(paths, dest, confirmed: true, actor: "ui"));
        }
        catch (Exception ex)
        {
            result = new OperationResult { Success = false, Message = "移动失败：" + ex.Message };
        }
        if (!ReferenceEquals(_library, lib)) return;

        TxtHint.Text = result.Message;
        TxtStatus.Text = result.Message;
        if (result.Success)
        {
            PushUndo(new UndoRecord { Label = $"移动 {result.Steps.Count} 项", Moves = result.Steps.ToList() });
            if (navigateAfter is not null)
                _currentFolderRel = LibraryPaths.NormalizeRelative(navigateAfter);
        }
        else
        {
            MessageBox.Show(this, result.Message + (result.Errors.Count > 0 ? "\n" + string.Join("\n", result.Errors) : ""),
                "移动", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        RefreshTreeAndList();
    }

    private void PushImportUndo(OperationResult result)
    {
        var moves = result.Steps
            .Where(s => s.Action == "move" && s.Source is not null && s.Destination is not null)
            .ToList();
        var created = result.Steps
            .Where(s => s.Action == "import_copy" && s.Destination is not null)
            .Select(s => s.Destination!)
            .ToList();
        var label = created.Count > 0 ? $"导入 {created.Count} 项" : $"移动 {moves.Count} 项";
        PushUndo(new UndoRecord { Label = label, Moves = moves, Created = created });
    }

    private async Task ImportExternalAsync(AssetLibrary lib, IReadOnlyList<string> files, string destRel, bool copyInternal = false)
    {
        var dest = LibraryPaths.NormalizeRelative(destRel);
        using var cts = new CancellationTokenSource();
        _importCts = cts;
        ImportProgressPanel.Visibility = Visibility.Visible;
        BtnCancelImport.IsEnabled = true;
        var hint = copyInternal ? "粘贴（复制）" : "导入";
        TxtStatus.Text = $"正在{hint} {files.Count} 项到“{DisplayFolder(dest)}”…";
        var progress = new Progress<string>(msg =>
        {
            if (ReferenceEquals(_importCts, cts)) TxtStatus.Text = msg;
        });

        var conflictPolicy = (_config.ImportConflict ?? "keepboth").ToLowerInvariant() switch
        {
            "overwrite" => ImportConflictPolicy.Overwrite,
            "skip" => ImportConflictPolicy.Skip,
            _ => ImportConflictPolicy.KeepBoth
        };

        OperationResult result;
        try
        {
            result = await Task.Run(() => lib.ImportExternal(files, dest, "ui", progress, cts.Token, copyInternal, conflictPolicy));
        }
        catch (Exception ex)
        {
            result = new OperationResult { Success = false, Message = hint + "失败：" + ex.Message };
        }
        finally
        {
            if (ReferenceEquals(_importCts, cts)) _importCts = null;
            ImportProgressPanel.Visibility = Visibility.Collapsed;
        }
        if (!ReferenceEquals(_library, lib)) return;

        TxtHint.Text = result.Message;
        TxtStatus.Text = result.Message;
        if (result.Cancelled)
        {
            RefreshTreeAndList();
            return;
        }
        if (!result.Success)
        {
            MessageBox.Show(this, result.Message + (result.Errors.Count > 0 ? "\n" + string.Join("\n", result.Errors) : ""),
                "导入", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        else
        {
            PushImportUndo(result);
        }
        RefreshTreeAndList();
    }

    // ---------- 批量操作 / 重复检测 ----------

    private async void BtnBatchTag_Click(object sender, RoutedEventArgs e)
    {
        if (_library is null) return;
        var selected = SelectedItemViewModels();
        if (selected.Count == 0)
        {
            TxtHint.Text = "请先在列表中选择要批量加标签的文件";
            return;
        }

        var prompt = PromptBatchTags(selected.Count);
        if (prompt is null) return;
        var (inputTags, mode) = prompt.Value;
        if (mode != 1 && inputTags.Count == 0)
        {
            MessageBox.Show(this, "请输入至少一个标签。", "批量标签", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var items = selected.Select(v => v.Item).ToList();
        var lib = _library;
        TxtStatus.Text = $"正在更新 {items.Count} 项的标签…";

        var batchResult = await Task.Run(() =>
        {
            var result = new List<AssetItem>();
            var changes = new List<MetadataChange>();
            foreach (var item in items)
            {
                try
                {
                    var current = lib.GetMetadata(item.RelativePath);
                    var before = new MetadataSnapshot
                    {
                        RelativePath = item.RelativePath,
                        Tags = current.Tags.ToList(),
                        Note = current.Note,
                        Rating = current.Rating
                    };
                    List<string> tags;
                    if (mode == 2)
                    {
                        tags = inputTags.ToList();
                    }
                    else if (mode == 1)
                    {
                        var removeSet = new HashSet<string>(inputTags, StringComparer.OrdinalIgnoreCase);
                        tags = current.Tags.Where(t => !removeSet.Contains(t)).ToList();
                    }
                    else
                    {
                        tags = current.Tags.ToList();
                        foreach (var tag in inputTags)
                        {
                            if (!tags.Any(t => t.Equals(tag, StringComparison.OrdinalIgnoreCase))) tags.Add(tag);
                        }
                    }
                    var meta = lib.SaveMetadata(item.RelativePath, tags, current.Note, current.Rating, "ui");
                    result.Add(item with { Tags = meta.Tags });
                    changes.Add(new MetadataChange
                    {
                        RelativePath = item.RelativePath,
                        Before = before,
                        After = new MetadataSnapshot { RelativePath = item.RelativePath, Tags = meta.Tags.ToList(), Note = meta.Note, Rating = meta.Rating }
                    });
                }
                catch
                {
                    // 单个条目失败时跳过
                }
            }
            return (Items: result, Changes: changes);
        });
        if (!ReferenceEquals(_library, lib)) return;
        var updatedItems = batchResult.Items;
        if (batchResult.Changes.Count > 0)
        {
            _redoStack.Clear();
            _undoStack.Add(new UndoRecord { Label = $"批量标签 {batchResult.Changes.Count} 项", MetadataChanges = batchResult.Changes });
            if (_undoStack.Count > 50) _undoStack.RemoveAt(0);
            UpdateUndoButton();
        }

        foreach (var updated in updatedItems)
        {
            var vm = selected.FirstOrDefault(v => v.RelativePath.Equals(updated.RelativePath, StringComparison.OrdinalIgnoreCase));
            vm?.UpdateItem(updated);
            if (_selectedItem is not null && _selectedItem.RelativePath.Equals(updated.RelativePath, StringComparison.OrdinalIgnoreCase))
            {
                _selectedItem = updated;
                TxtTags.Text = string.Join(", ", updated.Tags);
            }
        }
        RefreshKnownTags();
        RebuildTagChips();

        var msg = $"已为 {updatedItems.Count} 项{(mode == 2 ? "覆盖" : mode == 1 ? "移除" : "添加")}标签（可按 Ctrl+Z 撤销）";
        TxtHint.Text = msg;
        TxtStatus.Text = msg;
    }

    private async void BtnBatchRate_Click(object sender, RoutedEventArgs e)
    {
        if (_library is null) return;
        var selected = SelectedItemViewModels();
        if (selected.Count == 0)
        {
            TxtHint.Text = "请先在列表中选择要批量评分的文件";
            return;
        }

        var rating = PromptBatchRating(selected.Count);
        if (rating is null) return;

        var items = selected.Select(v => v.Item).ToList();
        var lib = _library;
        TxtStatus.Text = $"正在更新 {items.Count} 项的评分…";
        var batchResult = await Task.Run(() =>
        {
            var result = new List<AssetItem>();
            var changes = new List<MetadataChange>();
            foreach (var item in items)
            {
                try
                {
                    var current = lib.GetMetadata(item.RelativePath);
                    var before = new MetadataSnapshot
                    {
                        RelativePath = item.RelativePath,
                        Tags = current.Tags.ToList(),
                        Note = current.Note,
                        Rating = current.Rating
                    };
                    var meta = lib.SaveMetadata(item.RelativePath, current.Tags, current.Note, rating.Value, "ui");
                    result.Add(item with { Rating = meta.Rating });
                    changes.Add(new MetadataChange
                    {
                        RelativePath = item.RelativePath,
                        Before = before,
                        After = new MetadataSnapshot { RelativePath = item.RelativePath, Tags = meta.Tags.ToList(), Note = meta.Note, Rating = meta.Rating }
                    });
                }
                catch
                {
                    // 单个条目失败时跳过
                }
            }
            return (Items: result, Changes: changes);
        });
        if (!ReferenceEquals(_library, lib)) return;
        var updatedItems = batchResult.Items;
        if (batchResult.Changes.Count > 0)
        {
            _redoStack.Clear();
            _undoStack.Add(new UndoRecord { Label = $"批量评分 {batchResult.Changes.Count} 项", MetadataChanges = batchResult.Changes });
            if (_undoStack.Count > 50) _undoStack.RemoveAt(0);
            UpdateUndoButton();
        }

        foreach (var updated in updatedItems)
        {
            var vm = selected.FirstOrDefault(v => v.RelativePath.Equals(updated.RelativePath, StringComparison.OrdinalIgnoreCase));
            vm?.UpdateItem(updated);
            if (_selectedItem is not null && _selectedItem.RelativePath.Equals(updated.RelativePath, StringComparison.OrdinalIgnoreCase))
            {
                _selectedItem = updated;
                CmbRating.SelectedIndex = Math.Clamp(updated.Rating, 0, 5);
                UpdateStarDisplay(updated.Rating, true);
            }
        }

        var msg = $"已为 {updatedItems.Count} 项设置评分：{(rating.Value == 0 ? "未评分" : rating.Value + " 星")}（可按 Ctrl+Z 撤销）";
        TxtHint.Text = msg;
        TxtStatus.Text = msg;
    }

    private int? PromptBatchRating(int count)
    {
        var dialog = new Window
        {
            Title = "批量评分",
            Width = 380,
            Height = 190,
            Owner = this,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = false,
            FontFamily = FontFamily,
            FontSize = 13
        };
        dialog.SetResourceReference(Window.BackgroundProperty, "WindowBackgroundBrush");
        dialog.SetResourceReference(Window.ForegroundProperty, "TextBrush");
        dialog.SourceInitialized += (_, _) => ThemeManager.SetWindowDarkTitleBar(dialog);

        var panel = new StackPanel { Margin = new Thickness(16) };
        var label = new TextBlock { Text = $"为选中的 {count} 项设置评分", Margin = new Thickness(0, 0, 0, 8) };
        label.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
        panel.Children.Add(label);

        var combo = new ComboBox { Width = 140, HorizontalAlignment = HorizontalAlignment.Left };
        combo.Items.Add(new ComboBoxItem { Content = "清除评分" });
        for (var i = 1; i <= 5; i++) combo.Items.Add(new ComboBoxItem { Content = i + " 星" });
        combo.SelectedIndex = 5;
        panel.Children.Add(combo);

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 18, 0, 0)
        };
        var okButton = new Button { Content = "确定", Width = 76, Padding = new Thickness(0, 4, 0, 4), IsDefault = true, Margin = new Thickness(0, 0, 8, 0) };
        var cancelButton = new Button { Content = "取消", Width = 76, Padding = new Thickness(0, 4, 0, 4), IsCancel = true };
        buttons.Children.Add(okButton);
        buttons.Children.Add(cancelButton);
        panel.Children.Add(buttons);
        dialog.Content = panel;

        okButton.Click += (_, _) => dialog.DialogResult = true;
        if (dialog.ShowDialog() != true) return null;
        return Math.Clamp(combo.SelectedIndex, 0, 5);
    }

    private (List<string> Tags, int Mode)? PromptBatchTags(int count)
    {
        var dialog = new Window
        {
            Title = "批量标签",
            Width = 440,
            Height = 250,
            Owner = this,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = false,
            FontFamily = FontFamily,
            FontSize = 13
        };
        dialog.SetResourceReference(Window.BackgroundProperty, "WindowBackgroundBrush");
        dialog.SetResourceReference(Window.ForegroundProperty, "TextBrush");
        dialog.SourceInitialized += (_, _) => ThemeManager.SetWindowDarkTitleBar(dialog);

        var panel = new StackPanel { Margin = new Thickness(16) };
        var label = new TextBlock { Text = $"为选中的 {count} 项设置标签（多个用逗号分隔）", Margin = new Thickness(0, 0, 0, 8) };
        label.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
        panel.Children.Add(label);

        var modeBox = new ComboBox { Margin = new Thickness(0, 0, 0, 10) };
        modeBox.Items.Add(new ComboBoxItem { Content = "添加标签（保留原有标签）" });
        modeBox.Items.Add(new ComboBoxItem { Content = "移除标签" });
        modeBox.Items.Add(new ComboBoxItem { Content = "覆盖标签（替换原有标签）" });
        modeBox.SelectedIndex = 0;
        panel.Children.Add(modeBox);

        var textBox = new TextBox { Padding = new Thickness(6, 4, 6, 4) };
        panel.Children.Add(textBox);

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 16, 0, 0)
        };
        var okButton = new Button { Content = "确定", Width = 76, Padding = new Thickness(0, 4, 0, 4), IsDefault = true, Margin = new Thickness(0, 0, 8, 0) };
        var cancelButton = new Button { Content = "取消", Width = 76, Padding = new Thickness(0, 4, 0, 4), IsCancel = true };
        buttons.Children.Add(okButton);
        buttons.Children.Add(cancelButton);
        panel.Children.Add(buttons);
        dialog.Content = panel;

        okButton.Click += (_, _) => dialog.DialogResult = true;
        dialog.Loaded += (_, _) => textBox.Focus();
        if (dialog.ShowDialog() != true) return null;

        var tags = textBox.Text
            .Split(new[] { ',', '，' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(t => t.Trim())
            .Where(t => t.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        return (tags, Math.Clamp(modeBox.SelectedIndex, 0, 2));
    }

    private async void BtnBatchRename_Click(object sender, RoutedEventArgs e)
    {
        if (_library is null) return;
        var selected = SelectedItemViewModels();
        if (selected.Count == 0)
        {
            TxtHint.Text = "请先在列表中选择要批量重命名的文件或文件夹";
            return;
        }

        var previewItems = selected.Select(v => (v.Item.Name, v.Item.IsDirectory)).ToList();
        var dialog = new BatchRenameDialog(previewItems) { Owner = this };
        if (dialog.ShowDialog() != true) return;

        var lib = _library;
        var paths = selected.Select(v => v.RelativePath).ToList();
        var options = dialog.Options;
        TxtStatus.Text = $"正在批量重命名 {paths.Count} 项…";
        OperationResult result;
        try
        {
            result = await Task.Run(() => lib.Files.RenameBatch(paths, options, "ui"));
        }
        catch (Exception ex)
        {
            result = new OperationResult { Success = false, Message = "批量重命名失败：" + ex.Message, Errors = new[] { ex.Message } };
        }
        if (!ReferenceEquals(_library, lib)) return;

        TxtHint.Text = result.Message;
        TxtStatus.Text = result.Message;
        if (!result.Success)
        {
            MessageBox.Show(this, result.Message + (result.Errors.Count > 0 ? "\n" + string.Join("\n", result.Errors) : ""),
                "批量重命名", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (result.Steps.Count > 0)
            PushUndo(new UndoRecord { Label = $"批量重命名 {result.Steps.Count} 项", Moves = result.Steps.ToList() });
        RefreshTreeAndList();
    }

    private void BtnDuplicates_Click(object sender, RoutedEventArgs e)
    {
        if (_library is null) return;
        var dialog = new DuplicateWindow(_library) { Owner = this };
        dialog.ShowDialog();
        RefreshTreeAndList();
    }

    // ---------- 快捷键 / 快速预览 / 剪贴板 ----------

    private void SelectAllItems()
    {
        if (ListItems.Items.Count == 0) return;
        ListItems.SelectAll();
    }

    private int SelectionRowSize()
    {
        try
        {
            var tileWidth = Resources["ThumbTileWidth"] is double w ? w : 154;
            var columns = (int)Math.Floor((ListItems.ActualWidth - 20) / Math.Max(1, tileWidth));
            return Math.Max(1, columns);
        }
        catch
        {
            return 1;
        }
    }

    private void MoveSelection(int delta)
    {
        var count = ListItems.Items.Count;
        if (count == 0) return;
        var index = ListItems.SelectedIndex;
        if (index < 0) index = delta > 0 ? 0 : count - 1;
        else index = Math.Clamp(index + delta, 0, count - 1);
        ListItems.SelectedIndex = index;
        if (ListItems.Items[index] is { } item)
        {
            ListItems.ScrollIntoView(item);
            if (ListItems.ItemContainerGenerator.ContainerFromIndex(index) is ListViewItem container)
                container.Focus();
        }
    }

    private void GoParentFolder()
    {
        if (_library is null || _currentFolderRel.Length == 0) return;
        var parent = LibraryPaths.GetParent(_currentFolderRel);
        ClearAllFiltersSilently();
        NavigateToFolder(parent);
    }

    private void OpenSelectedFromList()
    {
        var selected = SelectedItemViewModels();
        if (selected.Count > 0) OpenItem(selected[0]);
    }

    private void QuickPreviewSelected()
    {
        if (_library is null) return;
        var selected = SelectedItemViewModels();
        var start = selected.FirstOrDefault(v => !v.IsDirectory) ?? selected.FirstOrDefault();
        if (start is null || start.IsDirectory) return;

        var items = new List<AssetItem>();
        if (ListItems.ItemsSource is IEnumerable<AssetItemViewModel> all)
            items.AddRange(all.Where(v => !v.IsDirectory).Select(v => v.Item));
        if (!items.Any(i => i.RelativePath.Equals(start.RelativePath, StringComparison.OrdinalIgnoreCase)))
            items.Insert(0, start.Item);

        var viewer = new ViewerWindow(_library, items, start.RelativePath) { Owner = this };
        viewer.ShowDialog();
    }

    private void CopySelectedFilesToClipboard()
    {
        if (_library is null) return;
        var selected = SelectedItemViewModels();
        if (selected.Count == 0) return;

        var files = new StringCollection();
        var rels = new List<string>();
        foreach (var vm in selected)
        {
            try
            {
                var full = _library.ToFullPath(vm.RelativePath);
                if (File.Exists(full) || Directory.Exists(full))
                {
                    files.Add(full);
                    rels.Add(vm.RelativePath);
                }
            }
            catch
            {
                // 忽略无法解析的路径
            }
        }
        if (rels.Count == 0) return;

        try
        {
            var data = new DataObject();
            data.SetFileDropList(files);
            data.SetData(InternalPathsFormat, string.Join("\n", rels));
            Clipboard.SetDataObject(data, true);
            var msg = $"已复制 {rels.Count} 项，按 Ctrl+V 粘贴到当前文件夹";
            TxtHint.Text = msg;
            TxtStatus.Text = msg;
        }
        catch (Exception ex)
        {
            TxtHint.Text = "复制失败：" + ex.Message;
        }
    }

    private async Task PasteFromClipboardAsync()
    {
        var lib = _library;
        if (lib is null) return;
        try
        {
            var data = Clipboard.GetDataObject();
            if (data is null) return;

            var internalPaths = GetInternalPaths(data);
            if (internalPaths is not null)
            {
                var fulls = new List<string>();
                foreach (var rel in internalPaths)
                {
                    try
                    {
                        var full = lib.ToFullPath(rel);
                        if (File.Exists(full) || Directory.Exists(full)) fulls.Add(full);
                    }
                    catch
                    {
                        // 忽略
                    }
                }
                if (fulls.Count > 0) await ImportExternalAsync(lib, fulls, _currentFolderRel, copyInternal: true);
                return;
            }

            if (data.GetDataPresent(DataFormats.FileDrop) &&
                data.GetData(DataFormats.FileDrop) is string[] files && files.Length > 0)
            {
                await ImportExternalAsync(lib, files, _currentFolderRel);
                return;
            }

            if (await TryPasteClipboardImageAsync(lib)) return;
        }
        catch (Exception ex)
        {
            TxtHint.Text = "粘贴失败：" + ex.Message;
        }
    }

    private async Task<bool> TryPasteClipboardImageAsync(AssetLibrary lib)
    {
        if (!Clipboard.ContainsImage()) return false;
        var image = Clipboard.GetImage();
        if (image is null) return false;

        var baseName = $"剪贴板图片_{DateTime.Now:yyyyMMdd_HHmmss}";
        var destRel = LibraryPaths.CombineRelative(_currentFolderRel, baseName + ".png");
        var full = lib.ToFullPath(destRel);
        var i = 1;
        while (File.Exists(full))
        {
            destRel = LibraryPaths.CombineRelative(_currentFolderRel, $"{baseName} ({i++}).png");
            full = lib.ToFullPath(destRel);
        }
        try
        {
            var dir = Path.GetDirectoryName(full);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            await Task.Run(() =>
            {
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(image));
                using var fs = new FileStream(full, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                encoder.Save(fs);
            });
            lib.Indexer.UpsertPathTree(full);
            PushUndo(new UndoRecord { Label = "粘贴剪贴板图片", Created = new() { destRel } });
            var msg = "已把剪贴板图片保存为：" + destRel;
            TxtHint.Text = msg;
            TxtStatus.Text = msg;
            RefreshTreeAndList();
            return true;
        }
        catch (Exception ex)
        {
            TxtHint.Text = "保存剪贴板图片失败：" + ex.Message;
            return false;
        }
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (!_uiReady || _library is null) return;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        var focused = Keyboard.FocusedElement;
        var ctrl = (Keyboard.Modifiers & ModifierKeys.Control) != 0;
        var alt = (Keyboard.Modifiers & ModifierKeys.Alt) != 0;

        if (ctrl && key == Key.K) { OpenCommandPalette(); e.Handled = true; return; }
        if (focused is TextBox or ComboBox or ComboBoxItem) return;
        if (focused is TreeViewItem or TreeView) return;
        if (focused is Button && key is Key.Space or Key.Enter) return;

        if (ctrl && key == Key.A) { SelectAllItems(); e.Handled = true; return; }
        if (ctrl && key == Key.C) { CopySelectedFilesToClipboard(); e.Handled = true; return; }
        if (ctrl && key == Key.V) { _ = PasteFromClipboardAsync(); e.Handled = true; return; }
        if (ctrl && key == Key.Z) { _ = UndoLastAsync(); e.Handled = true; return; }
        if (ctrl && key == Key.Y) { _ = RedoLastAsync(); e.Handled = true; return; }
        if (alt && key == Key.Left) { GoBack(); e.Handled = true; return; }
        if (alt && key == Key.Right) { GoForward(); e.Handled = true; return; }
        if (ctrl || alt) return;

        switch (key)
        {
            case Key.OemQuestion:
                ShowShortcutsHelp();
                e.Handled = true;
                break;
            case Key.Space:
                QuickPreviewSelected();
                e.Handled = true;
                break;
            case Key.Left:
                MoveSelection(-1);
                e.Handled = true;
                break;
            case Key.Right:
                MoveSelection(1);
                e.Handled = true;
                break;
            case Key.Up:
                MoveSelection(-SelectionRowSize());
                e.Handled = true;
                break;
            case Key.Down:
                MoveSelection(SelectionRowSize());
                e.Handled = true;
                break;
            case Key.F2:
                BtnRename_Click(sender, e);
                e.Handled = true;
                break;
            case Key.Delete:
                BtnDelete_Click(sender, e);
                e.Handled = true;
                break;
            case Key.Enter:
                OpenSelectedFromList();
                e.Handled = true;
                break;
            case Key.Back:
                GoParentFolder();
                e.Handled = true;
                break;
        }
    }

    // ---------- 文件监听回调 ----------

    private void OnLibraryIndexChanged()
    {
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (_library == null) return;
            _library.InvalidateCaches();
            _pendingWatcherRefresh = true;
            _watchRefreshTimer.Stop();
            _watchRefreshTimer.Start();
        }));
    }

    private async Task WarmMediaIndexAsync(AssetLibrary lib)
    {
        var version = ++_mediaWarmVersion;
        try
        {
            await Task.Run(() => lib.EnsureMediaIndex());
            if (version != _mediaWarmVersion || !ReferenceEquals(lib, _library)) return;
        }
        catch
        {
            // 后台预热失败不影响正常浏览
        }
    }

    private async void UpdateStatusFromStats()
    {
        var lib = _library;
        if (lib is null) return;
        var version = ++_statsVersion;
        try
        {
            var stats = await Task.Run(() => lib.GetStats());
            if (version != _statsVersion || !ReferenceEquals(lib, _library)) return;
            TxtStatus.Text = $"库：{stats.RootPath}   |   文件 {stats.FileCount}   |   文件夹 {stats.DirectoryCount}   |   " +
                             $"大小 {UiHelpers.FormatSize(stats.TotalBytes)}   |   已标注 {stats.MetadataCount}   |   " +
                             (lib.IsWatching ? "实时监听中" : "监听未启动");
        }
        catch
        {
            // 忽略统计失败
        }
    }

    // ---------- 输入对话框 ----------

    private string? PromptText(string title, string label, string initial)
    {
        var dialog = new Window
        {
            Title = title,
            Width = 440,
            Height = 180,
            Owner = this,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = false,
            FontFamily = FontFamily,
            FontSize = 13
        };
        dialog.SetResourceReference(Window.BackgroundProperty, "WindowBackgroundBrush");
        dialog.SetResourceReference(Window.ForegroundProperty, "TextBrush");
        dialog.SourceInitialized += (_, _) => ThemeManager.SetWindowDarkTitleBar(dialog);

        var panel = new StackPanel { Margin = new Thickness(16) };
        var labelBlock = new TextBlock { Text = label, Margin = new Thickness(0, 0, 0, 6) };
        labelBlock.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
        panel.Children.Add(labelBlock);
        var textBox = new TextBox { Text = initial, Padding = new Thickness(6, 4, 6, 4) };
        panel.Children.Add(textBox);

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 16, 0, 0)
        };
        var okButton = new Button
        {
            Content = "确定", Width = 76, Padding = new Thickness(0, 4, 0, 4), IsDefault = true,
            Margin = new Thickness(0, 0, 8, 0)
        };
        var cancelButton = new Button
        {
            Content = "取消", Width = 76, Padding = new Thickness(0, 4, 0, 4), IsCancel = true
        };
        buttons.Children.Add(okButton);
        buttons.Children.Add(cancelButton);
        panel.Children.Add(buttons);

        dialog.Content = panel;
        okButton.Click += (_, _) => dialog.DialogResult = true;
        dialog.Loaded += (_, _) =>
        {
            textBox.Focus();
            textBox.SelectAll();
        };

        return dialog.ShowDialog() == true ? textBox.Text.Trim() : null;
    }
}

/// <summary>搜索框下拉建议项。</summary>
public sealed class SearchSuggestion
{
    public SearchSuggestion(string text, string kind)
    {
        Text = text;
        Kind = kind;
    }

    public string Text { get; }
    public string Kind { get; }
}
