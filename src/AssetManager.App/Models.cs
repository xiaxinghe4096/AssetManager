using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using AssetManager.Core;

namespace AssetManager.App;

/// <summary>左侧目录树节点：懒加载真实磁盘上的子文件夹，与本地目录结构保持一致。</summary>
public sealed class FolderNode : INotifyPropertyChanged
{
    private readonly LibraryPaths _paths;
    private bool _isExpanded;
    private bool _isSelected;
    private bool _loaded;

    public string Name { get; }
    public string RelativePath { get; }
    public string FullPath { get; }
    public bool IsPlaceholder { get; }
    public ObservableCollection<FolderNode> Children { get; } = new();

    public bool IsExpanded
    {
        get => _isExpanded;
        set
        {
            if (_isExpanded == value) return;
            _isExpanded = value;
            OnPropertyChanged();
            if (value) LoadChildren();
        }
    }

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (_isSelected == value) return;
            _isSelected = value;
            OnPropertyChanged();
        }
    }

    public FolderNode(string name, string relativePath, string fullPath, LibraryPaths paths, bool isPlaceholder = false)
    {
        Name = name;
        RelativePath = relativePath;
        FullPath = fullPath;
        _paths = paths;
        IsPlaceholder = isPlaceholder;
        if (!isPlaceholder)
        {
            // 占位子节点让 TreeView 显示展开箭头，实际展开时再读磁盘
            Children.Add(new FolderNode("…", "", "", paths, isPlaceholder: true));
        }
    }

    public void EnsureLoaded() => LoadChildren();

    private void LoadChildren()
    {
        if (_loaded || IsPlaceholder) return;
        _loaded = true;
        Children.Clear();

        try
        {
            var dir = new DirectoryInfo(FullPath);
            var subDirs = dir.EnumerateDirectories()
                .Where(d => !LibraryIndexer.ShouldSkip(d))
                .OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase);

            foreach (var sub in subDirs)
            {
                string rel;
                try { rel = _paths.ToRelative(sub.FullName); }
                catch { continue; }
                Children.Add(new FolderNode(sub.Name, rel, sub.FullName, _paths));
            }
        }
        catch
        {
            // 无权限或文件夹已被删除
        }
    }

    public override string ToString() => Name;

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

/// <summary>中间文件网格里的单个条目。</summary>
public sealed class AssetItemViewModel : INotifyPropertyChanged
{
    private BitmapSource? _thumbnail;
    private int _thumbnailState; // 0 未请求 / 1 加载中 / 2 已加载 / 3 失败
    private int _loadVersion;

    public AssetItem Item { get; private set; }

    public string Name => Item.Name;
    public string RelativePath => Item.RelativePath;
    public bool IsDirectory => Item.IsDirectory;
    public string Subtitle => IsDirectory
        ? "文件夹"
        : Item.Extension.Length > 0
            ? $"{Item.Extension.ToUpperInvariant()} · {UiHelpers.FormatSize(Item.Size)}"
            : UiHelpers.FormatSize(Item.Size);
    public string TagsText => Item.Tags.Count > 0 ? "  #" + string.Join(" #", Item.Tags) : "";
    public bool IsAiProcessed => Item.IsAiProcessed;
    public string AiProcessedTooltip => Item.AiProcessedUtc is { } time
        ? $"已被 AI 智能处理（{time.ToLocalTime():yyyy-MM-dd HH:mm}）"
        : "已被 AI 智能处理";
    public string Tooltip => RelativePath
                             + (LocationHint.Length > 0 ? "\n所属子文件夹：" + LocationHint : "")
                             + (TagsText.Length > 0 ? "\n" + TagsText.Trim() : "")
                             + (IsAiProcessed ? "\n" + AiProcessedTooltip : "");
    public int Rating => Item.Rating;
    public bool HasRating => Item.Rating > 0;
    public string RatingBadge => "★ " + Item.Rating;
    public bool HasTags => !IsDirectory && Item.Tags.Count > 0;
    public string TagBadge => Item.Tags.Count == 0 ? "" : "#" + Item.Tags[0] + (Item.Tags.Count > 1 ? $" +{Item.Tags.Count - 1}" : "");
    public string ExtensionLabel => Item.IsDirectory || Item.Extension.Length == 0 ? "" : Item.Extension.ToUpperInvariant();

    private double _masonryRatio = 0.75;
    private string _locationHint = "";

    public BitmapSource? Thumbnail
    {
        get => _thumbnail;
        set
        {
            if (ReferenceEquals(_thumbnail, value)) return;
            _thumbnail = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasThumbnail));
        }
    }

    public bool HasThumbnail => _thumbnail is not null;

    /// <summary>瀑布流卡片中图片区域的高宽比（高度 / 宽度）。</summary>
    public double MasonryRatio
    {
        get => _masonryRatio;
        set
        {
            if (Math.Abs(_masonryRatio - value) < 0.001) return;
            _masonryRatio = value;
            OnPropertyChanged();
        }
    }

    /// <summary>条目所属子文件夹提示（如“角色设定/云瓷”），仅递归展示时非空。</summary>
    public string LocationHint
    {
        get => _locationHint;
        set
        {
            if (_locationHint == value) return;
            _locationHint = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasLocationHint));
            OnPropertyChanged(nameof(WaterfallMeta));
            OnPropertyChanged(nameof(Tooltip));
        }
    }

    public bool HasLocationHint => _locationHint.Length > 0;
    public string WaterfallMeta => _locationHint.Length > 0 ? Subtitle + " · " + _locationHint : Subtitle;

    public AssetItemViewModel(AssetItem item)
    {
        Item = item;
    }

    /// <summary>条目容器当前是否处于可视树中（虚拟化滚动出视口时为 false）。</summary>
    public bool IsAttached { get; private set; }

    public void Attach() => IsAttached = true;

    /// <summary>离开视口时释放缩略图位图，避免大目录滚动过程中内存持续增长。</summary>
    public void Detach()
    {
        IsAttached = false;
        _loadVersion++;
        _thumbnailState = 0;
        Thumbnail = null;
    }

    /// <summary>只有条目进入可视区域时才请求缩略图（文件夹为内容预览），避免一次性加载整个大目录。</summary>
    public bool TryBeginThumbnailLoad(out int loadId)
    {
        loadId = 0;
        if (_thumbnailState != 0) return false;
        _thumbnailState = 1;
        loadId = ++_loadVersion;
        return true;
    }

    public bool IsCurrentLoad(int loadId) => loadId == _loadVersion && _thumbnailState == 1;

    public void SetThumbnail(BitmapSource? bitmap, int loadId)
    {
        if (loadId != _loadVersion) return;
        _thumbnailState = bitmap is null ? 3 : 2;
        Thumbnail = bitmap;
    }

    public void FailThumbnailLoad(int loadId)
    {
        if (loadId == _loadVersion) _thumbnailState = 3;
    }

    public void UpdateItem(AssetItem item)
    {
        Item = item;
        OnPropertyChanged(nameof(Name));
        OnPropertyChanged(nameof(Subtitle));
        OnPropertyChanged(nameof(WaterfallMeta));
        OnPropertyChanged(nameof(TagsText));
        OnPropertyChanged(nameof(Tooltip));
        OnPropertyChanged(nameof(IsAiProcessed));
        OnPropertyChanged(nameof(AiProcessedTooltip));
        OnPropertyChanged(nameof(Rating));
        OnPropertyChanged(nameof(HasRating));
        OnPropertyChanged(nameof(RatingBadge));
        OnPropertyChanged(nameof(HasTags));
        OnPropertyChanged(nameof(TagBadge));
        OnPropertyChanged(nameof(ExtensionLabel));
    }

    public override string ToString() => Name;

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public sealed class InverseBoolToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is bool b && b ? Visibility.Collapsed : Visibility.Visible;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

public enum SortMode
{
    NameAsc,
    NameDesc,
    ModifiedDesc,
    ModifiedAsc,
    SizeDesc,
    SizeAsc,
    TypeAsc,
    RatingDesc,
    ResolutionDesc,
    ResolutionAsc,
    ColorSort
}

public static class ItemSorter
{
    private static readonly Dictionary<string, int> ColorOrder = new(StringComparer.OrdinalIgnoreCase)
    {
        ["red"] = 0,
        ["orange"] = 1,
        ["yellow"] = 2,
        ["green"] = 3,
        ["cyan"] = 4,
        ["blue"] = 5,
        ["purple"] = 6,
        ["magenta"] = 7,
        ["monochrome"] = 8
    };

    private static long Pixels(AssetItem item) => (long)Math.Max(0, item.Width) * Math.Max(0, item.Height);

    public static List<AssetItem> Sort(IEnumerable<AssetItem> items, SortMode mode)
    {
        var ordered = mode switch
        {
            SortMode.NameDesc => items.OrderBy(i => i.IsDirectory ? 0 : 1).ThenByDescending(i => i.Name, StringComparer.OrdinalIgnoreCase),
            SortMode.ModifiedDesc => items.OrderBy(i => i.IsDirectory ? 0 : 1).ThenByDescending(i => i.ModifiedUtc).ThenBy(i => i.Name, StringComparer.OrdinalIgnoreCase),
            SortMode.ModifiedAsc => items.OrderBy(i => i.IsDirectory ? 0 : 1).ThenBy(i => i.ModifiedUtc).ThenBy(i => i.Name, StringComparer.OrdinalIgnoreCase),
            SortMode.SizeDesc => items.OrderBy(i => i.IsDirectory ? 0 : 1).ThenByDescending(i => i.Size).ThenBy(i => i.Name, StringComparer.OrdinalIgnoreCase),
            SortMode.SizeAsc => items.OrderBy(i => i.IsDirectory ? 0 : 1).ThenBy(i => i.Size).ThenBy(i => i.Name, StringComparer.OrdinalIgnoreCase),
            SortMode.TypeAsc => items.OrderBy(i => i.IsDirectory ? 0 : 1).ThenBy(i => i.Extension, StringComparer.OrdinalIgnoreCase).ThenBy(i => i.Name, StringComparer.OrdinalIgnoreCase),
            SortMode.RatingDesc => items.OrderBy(i => i.IsDirectory ? 0 : 1).ThenByDescending(i => i.Rating).ThenBy(i => i.Name, StringComparer.OrdinalIgnoreCase),
            SortMode.ResolutionDesc => items.OrderBy(i => i.IsDirectory ? 0 : 1).ThenByDescending(Pixels).ThenBy(i => i.Name, StringComparer.OrdinalIgnoreCase),
            SortMode.ResolutionAsc => items.OrderBy(i => i.IsDirectory ? 0 : 1).ThenBy(Pixels).ThenBy(i => i.Name, StringComparer.OrdinalIgnoreCase),
            SortMode.ColorSort => items.OrderBy(i => i.IsDirectory ? 0 : 1)
                .ThenBy(i => string.IsNullOrEmpty(i.ColorBucket) ? 99 : ColorOrder.TryGetValue(i.ColorBucket, out var order) ? order : 50)
                .ThenBy(i => i.Name, StringComparer.OrdinalIgnoreCase),
            _ => items.OrderBy(i => i.IsDirectory ? 0 : 1).ThenBy(i => i.Name, StringComparer.OrdinalIgnoreCase)
        };
        return ordered.ToList();
    }
}

/// <summary>已解码缩略图的内存 LRU 缓存，滚动回来时无需重新解码文件。</summary>
public sealed class ThumbnailMemoryCache
{
    private sealed record Entry(string Key, BitmapSource Bitmap);
    private readonly int _capacity;
    private readonly object _lock = new();
    private readonly Dictionary<string, LinkedListNode<Entry>> _map = new(StringComparer.Ordinal);
    private readonly LinkedList<Entry> _order = new();

    public ThumbnailMemoryCache(int capacity = 400) => _capacity = Math.Max(8, capacity);

    public BitmapSource? TryGet(string key)
    {
        lock (_lock)
        {
            if (!_map.TryGetValue(key, out var node)) return null;
            _order.Remove(node);
            _order.AddFirst(node);
            return node.Value.Bitmap;
        }
    }

    public void Add(string key, BitmapSource bitmap)
    {
        lock (_lock)
        {
            if (_map.TryGetValue(key, out var existing))
            {
                existing.Value = new Entry(key, bitmap);
                _order.Remove(existing);
                _order.AddFirst(existing);
                return;
            }
            var node = new LinkedListNode<Entry>(new Entry(key, bitmap));
            _order.AddFirst(node);
            _map[key] = node;
            while (_map.Count > _capacity && _order.Last is { } last)
            {
                _order.RemoveLast();
                _map.Remove(last.Value.Key);
            }
        }
    }

    public void Clear()
    {
        lock (_lock)
        {
            _map.Clear();
            _order.Clear();
        }
    }
}

public static class FilterLabels
{
    public static readonly string[] ColorKeys = { "", "red", "orange", "yellow", "green", "cyan", "blue", "purple", "magenta", "monochrome", "dark", "light" };
    public static readonly string[] ColorNames = { "不限", "红色", "橙色", "黄色", "绿色", "青色", "蓝色", "紫色", "品红 / 粉色", "黑白 / 灰", "深色 / 暗调", "浅色 / 亮调" };
    public static readonly string[] OrientationKeys = { "", "landscape", "portrait", "square" };
    public static readonly string[] OrientationNames = { "不限", "横版", "竖版", "方形" };

    public static string ColorName(string key)
    {
        var index = Array.FindIndex(ColorKeys, k => k.Equals(key, StringComparison.OrdinalIgnoreCase));
        return index >= 0 ? ColorNames[index] : key;
    }

    public static string OrientationName(string key)
    {
        var index = Array.FindIndex(OrientationKeys, k => k.Equals(key, StringComparison.OrdinalIgnoreCase));
        return index >= 0 ? OrientationNames[index] : key;
    }
}

/// <summary>左侧标签筛选器中的一行：标签名、使用次数与勾选状态。</summary>
public sealed class TagFilterItem : INotifyPropertyChanged
{
    private bool _isSelected;
    public string Tag { get; }
    public int Count { get; }
    public string Display => "#" + Tag;
    public string CountText => Count.ToString();
    public string ToolTip => $"{Tag}（{Count} 项）";

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (_isSelected == value) return;
            _isSelected = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsSelected)));
            SelectionChanged?.Invoke(this);
        }
    }

    public TagFilterItem(string tag, int count, bool isSelected = false)
    {
        Tag = tag;
        Count = count;
        _isSelected = isSelected;
    }

    public event Action<TagFilterItem>? SelectionChanged;
    public event PropertyChangedEventHandler? PropertyChanged;
    public override string ToString() => Tag;
}

public sealed class FilterState
{
    public List<string> Tags { get; set; } = new();
    /// <summary>多标签匹配：true 任一匹配（OR），false 全部匹配（AND）。</summary>
    public bool TagMatchAny { get; set; }
    public int MinRating { get; set; }
    public string ModifiedAfter { get; set; } = "";
    public string ModifiedBefore { get; set; } = "";
    public long? MinSize { get; set; }
    public long? MaxSize { get; set; }
    public bool AiOnly { get; set; }
    public string AiModel { get; set; } = "";
    public string PromptKeyword { get; set; } = "";
    public string Orientation { get; set; } = "";
    public int? MinWidth { get; set; }
    public int? MinHeight { get; set; }
    public string Color { get; set; } = "";
    public double? MinDuration { get; set; }

    public bool IsActive =>
        Tags.Count > 0 || MinRating > 0 ||
        !string.IsNullOrWhiteSpace(ModifiedAfter) || !string.IsNullOrWhiteSpace(ModifiedBefore) ||
        MinSize.HasValue || MaxSize.HasValue ||
        AiOnly || !string.IsNullOrWhiteSpace(AiModel) || !string.IsNullOrWhiteSpace(PromptKeyword) ||
        !string.IsNullOrWhiteSpace(Orientation) || MinWidth.HasValue || MinHeight.HasValue ||
        !string.IsNullOrWhiteSpace(Color) || MinDuration.HasValue;

    public string Summary
    {
        get
        {
            var parts = new List<string>();
            if (Tags.Count > 0) parts.Add((TagMatchAny ? "标签(任一): " : "标签: ") + string.Join(", ", Tags));
            if (MinRating > 0) parts.Add($"评分≥{MinRating}");
            if (!string.IsNullOrWhiteSpace(ModifiedAfter)) parts.Add($"修改≥{ModifiedAfter}");
            if (!string.IsNullOrWhiteSpace(ModifiedBefore)) parts.Add($"修改≤{ModifiedBefore}");
            if (MinSize.HasValue) parts.Add($"大小≥{UiHelpers.FormatSize(MinSize.Value)}");
            if (MaxSize.HasValue) parts.Add($"大小≤{UiHelpers.FormatSize(MaxSize.Value)}");
            if (AiOnly) parts.Add("仅 AI 生成");
            if (!string.IsNullOrWhiteSpace(AiModel)) parts.Add("AI 模型: " + AiModel);
            if (!string.IsNullOrWhiteSpace(PromptKeyword)) parts.Add("提示词: " + PromptKeyword);
            if (!string.IsNullOrWhiteSpace(Orientation)) parts.Add("方向: " + FilterLabels.OrientationName(Orientation));
            if (MinWidth.HasValue) parts.Add($"宽度≥{MinWidth}px");
            if (MinHeight.HasValue) parts.Add($"高度≥{MinHeight}px");
            if (!string.IsNullOrWhiteSpace(Color)) parts.Add("主色调: " + FilterLabels.ColorName(Color));
            if (MinDuration.HasValue) parts.Add($"时长≥{MinDuration:0.#}s");
            return parts.Count == 0 ? "无筛选条件" : string.Join("；", parts);
        }
    }
}

public sealed class SmartFolder
{
    public string Name { get; set; } = "";
    public string Text { get; set; } = "";
    public int TypeIndex { get; set; }
    public List<string> Tags { get; set; } = new();
    public bool TagMatchAny { get; set; }
    public int MinRating { get; set; }
    public string ModifiedAfter { get; set; } = "";
    public string ModifiedBefore { get; set; } = "";
    public long? MinSize { get; set; }
    public long? MaxSize { get; set; }
    public bool AiOnly { get; set; }
    public string AiModel { get; set; } = "";
    public string PromptKeyword { get; set; } = "";
    public string Orientation { get; set; } = "";
    public int? MinWidth { get; set; }
    public int? MinHeight { get; set; }
    public string Color { get; set; } = "";
    public double? MinDuration { get; set; }

    public string Description
    {
        get
        {
            var parts = new List<string>();
            if (!string.IsNullOrWhiteSpace(Text)) parts.Add($"“{Text}”");
            if (TypeIndex > 0) parts.Add(new[] { "", "图片", "视频", "文档", "字体" }[Math.Clamp(TypeIndex, 0, 4)]);
            if (Tags.Count > 0) parts.Add((TagMatchAny ? "标签(任一): " : "标签: ") + string.Join(", ", Tags));
            if (MinRating > 0) parts.Add($"评分≥{MinRating}");
            if (!string.IsNullOrWhiteSpace(ModifiedAfter)) parts.Add($"修改≥{ModifiedAfter}");
            if (!string.IsNullOrWhiteSpace(ModifiedBefore)) parts.Add($"修改≤{ModifiedBefore}");
            if (MinSize.HasValue) parts.Add($"大小≥{UiHelpers.FormatSize(MinSize.Value)}");
            if (MaxSize.HasValue) parts.Add($"大小≤{UiHelpers.FormatSize(MaxSize.Value)}");
            if (AiOnly) parts.Add("仅 AI 生成");
            if (!string.IsNullOrWhiteSpace(AiModel)) parts.Add("AI 模型: " + AiModel);
            if (!string.IsNullOrWhiteSpace(PromptKeyword)) parts.Add("提示词: " + PromptKeyword);
            if (!string.IsNullOrWhiteSpace(Orientation)) parts.Add("方向: " + FilterLabels.OrientationName(Orientation));
            if (MinWidth.HasValue) parts.Add($"宽度≥{MinWidth}px");
            if (MinHeight.HasValue) parts.Add($"高度≥{MinHeight}px");
            if (!string.IsNullOrWhiteSpace(Color)) parts.Add("主色调: " + FilterLabels.ColorName(Color));
            if (MinDuration.HasValue) parts.Add($"时长≥{MinDuration:0.#}s");
            return parts.Count == 0 ? "全部文件" : string.Join(" · ", parts);
        }
    }

    public override string ToString() => Name;
}

public sealed record MetadataSnapshot
{
    public required string RelativePath { get; init; }
    public IReadOnlyList<string> Tags { get; init; } = Array.Empty<string>();
    public string Note { get; init; } = "";
    public int Rating { get; init; }
    /// <summary>为空时撤销不改动提示词框内容；显式值（包括空字符串）会恢复提示词。</summary>
    public string? ReversePrompt { get; init; }
}

public sealed class MetadataChange
{
    public required string RelativePath { get; init; }
    public required MetadataSnapshot Before { get; init; }
    public required MetadataSnapshot After { get; init; }
}

public sealed class UndoRecord
{
    public string Label { get; init; } = "";
    /// <summary>移动 / 重命名步骤（Source=旧路径，Destination=新路径），撤销时反向执行。</summary>
    public List<OperationStep> Moves { get; init; } = new();
    /// <summary>导入复制创建出的目标相对路径，撤销时移入回收站。</summary>
    public List<string> Created { get; init; } = new();
    /// <summary>元数据（标签 / 备注 / 评分）修改前后的快照。</summary>
    public List<MetadataChange> MetadataChanges { get; init; } = new();
    /// <summary>删除到“最近删除”的项目 ID，撤销时恢复。</summary>
    public List<long> TrashIds { get; init; } = new();

    public bool IsEmpty => Moves.Count == 0 && Created.Count == 0 && MetadataChanges.Count == 0 && TrashIds.Count == 0;
}

public static class UiHelpers
{
    public static string FormatSize(long bytes)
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

    public static bool TryParseSize(string? text, out long? bytes)
    {
        bytes = null;
        if (string.IsNullOrWhiteSpace(text)) return true;
        var s = text.Trim().ToLowerInvariant().Replace(" ", "");
        long multiplier = 1;
        if (s.EndsWith("gb") || s.EndsWith("g")) { multiplier = 1024L * 1024 * 1024; s = s.TrimEnd('b').TrimEnd('g'); }
        else if (s.EndsWith("mb") || s.EndsWith("m")) { multiplier = 1024L * 1024; s = s.TrimEnd('b').TrimEnd('m'); }
        else if (s.EndsWith("kb") || s.EndsWith("k")) { multiplier = 1024L; s = s.TrimEnd('b').TrimEnd('k'); }
        else if (s.EndsWith("b")) { s = s.TrimEnd('b'); }
        if (!long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number)) return false;
        bytes = number * multiplier;
        return true;
    }

    /// <summary>判断事件源是否落在 Slider 的滑块上（拖动滑块时不要按点击位置跳转）。</summary>
    public static bool IsSliderThumbSource(object? source)
    {
        for (var current = source as DependencyObject; current is not null; current = VisualTreeHelper.GetParent(current))
        {
            if (current is Thumb) return true;
        }
        return false;
    }

    /// <summary>按鼠标在进度条轨道上的位置计算对应值，用于点击进度条直接定位。</summary>
    public static void SetSliderValueFromPoint(Slider slider, MouseButtonEventArgs e)
    {
        if (slider.ActualWidth <= 0) return;
        var x = e.GetPosition(slider).X;
        const double padding = 6 + 7; // 模板轨道左右边距 6 + 滑块半径 7
        var span = Math.Max(1, slider.ActualWidth - padding * 2);
        var ratio = Math.Clamp((x - padding) / span, 0, 1);
        slider.Value = slider.Minimum + (slider.Maximum - slider.Minimum) * ratio;
    }

    public static bool TryParseFilterDate(string? text, bool endOfDay, out DateTime? utc)
    {
        utc = null;
        if (string.IsNullOrWhiteSpace(text)) return true;
        var trimmed = text.Trim();
        string[] formats = { "yyyy-MM-dd", "yyyy/M/d", "yyyy-M-d", "yyyy.M.d", "yyyyMMdd" };
        DateTime date;
        if (!DateTime.TryParseExact(trimmed, formats, CultureInfo.InvariantCulture, DateTimeStyles.None, out date)
            && !DateTime.TryParse(trimmed, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out date))
            return false;
        var local = DateTime.SpecifyKind(date.Date, DateTimeKind.Local);
        if (endOfDay) local = local.AddDays(1).AddTicks(-1);
        utc = local.ToUniversalTime();
        return true;
    }
}
