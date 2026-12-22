using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using AssetManager.Core;

namespace AssetManager.App;

public sealed class DuplicateItemViewModel : INotifyPropertyChanged
{
    private bool _isChecked;
    private bool _isKeep;
    private BitmapSource? _thumbnail;

    public DuplicateItem Item { get; }
    public DuplicateGroupViewModel? Group { get; set; }

    public bool IsKeep
    {
        get => _isKeep;
        set
        {
            if (_isKeep == value) return;
            _isKeep = value;
            OnPropertyChanged();
        }
    }

    public bool IsChecked
    {
        get => _isChecked;
        set
        {
            if (_isChecked == value) return;
            _isChecked = value;
            OnPropertyChanged();
        }
    }

    public BitmapSource? Thumbnail
    {
        get => _thumbnail;
        set
        {
            if (ReferenceEquals(_thumbnail, value)) return;
            _thumbnail = value;
            OnPropertyChanged();
        }
    }

    public string Name => Item.Name;
    public string Detail => $"{Item.RelativePath} · {UiHelpers.FormatSize(Item.Size)}";

    public DuplicateItemViewModel(DuplicateItem item) => Item = item;

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public sealed class DuplicateGroupViewModel
{
    public string Kind { get; }
    public string Title { get; }
    public ObservableCollection<DuplicateItemViewModel> Items { get; } = new();

    public DuplicateGroupViewModel(DuplicateGroup group)
    {
        Kind = group.Kind;
        var kindText = group.Kind == "exact" ? "精确重复" : "相似图片";
        var first = group.Items.FirstOrDefault();
        var sizeText = first is null ? "" : UiHelpers.FormatSize(first.Size);
        var keyText = group.Kind == "exact"
            ? (first?.Sha256 is { Length: > 0 } sha ? $"SHA-256 {sha[..Math.Min(12, sha.Length)]}…" : "")
            : $"dHash {group.Key}";
        Title = $"{kindText} · {group.Items.Count} 项 · {sizeText} · {keyText}";
        foreach (var item in group.Items)
        {
            var vm = new DuplicateItemViewModel(item) { Group = this };
            Items.Add(vm);
        }
    }

    /// <summary>设置本组保留项：保留项不勾选删除，其余项默认勾选删除。</summary>
    public void SetKeep(DuplicateItemViewModel keep)
    {
        foreach (var item in Items)
        {
            var isKeep = ReferenceEquals(item, keep);
            item.IsKeep = isKeep;
            item.IsChecked = !isKeep;
        }
    }
}

public partial class DuplicateWindow : Window
{
    private readonly AssetLibrary _library;
    private readonly ObservableCollection<DuplicateGroupViewModel> _groups = new();
    private CancellationTokenSource? _scanCts;
    private bool _scanning;
    private int _thumbVersion;
    private readonly string? _similarTarget;

    public DuplicateWindow(AssetLibrary library, string? similarTarget = null, string? title = null)
    {
        InitializeComponent();
        _library = library;
        _similarTarget = similarTarget;
        if (!string.IsNullOrWhiteSpace(title)) Title = title;
        SourceInitialized += (_, _) => ThemeManager.SetWindowDarkTitleBar(this);
        ListGroups.ItemsSource = _groups;
        Closed += (_, _) => _scanCts?.Cancel();
        if (!string.IsNullOrWhiteSpace(_similarTarget))
        {
            if (string.IsNullOrWhiteSpace(title)) Title = "相似图片查找";
            TxtDupStatus.Text = "正在准备查找相似图片…";
            Loaded += async (_, _) => await ScanSimilarToAsync(_similarTarget);
        }
    }

    private async Task ScanSimilarToAsync(string relativePath)
    {
        var progress = new Progress<string>(msg => TxtDupStatus.Text = msg);
        await RunScanAsync(ct => _library.Duplicates.FindSimilarTo(relativePath, 8, null, 120, progress, ct));
    }

    private void SetScanning(bool scanning)
    {
        _scanning = scanning;
        BtnScanExact.IsEnabled = !scanning;
        BtnScanSimilar.IsEnabled = !scanning && string.IsNullOrWhiteSpace(_similarTarget);
        CmbSimilarity.IsEnabled = !scanning;
        BtnApplyRule.IsEnabled = !scanning && _groups.Count > 0;
        BtnCancelScan.IsEnabled = scanning;
        DupProgress.Visibility = scanning ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void BtnScanExact_Click(object sender, RoutedEventArgs e)
    {
        var progress = new Progress<string>(msg => TxtDupStatus.Text = msg);
        await RunScanAsync(ct => _library.Duplicates.FindExact(progress, ct));
    }

    private async void BtnScanSimilar_Click(object sender, RoutedEventArgs e)
    {
        var maxDistance = CmbSimilarity.SelectedIndex switch { 0 => 4, 2 => 12, _ => 8 };
        var progress = new Progress<string>(msg => TxtDupStatus.Text = msg);
        await RunScanAsync(ct => _library.Duplicates.FindSimilar(maxDistance, progress, ct));
    }

    private async Task RunScanAsync(Func<CancellationToken, DuplicateScanResult> work)
    {
        if (_scanning) return;
        _scanCts?.Dispose();
        _scanCts = new CancellationTokenSource();
        var ct = _scanCts.Token;
        SetScanning(true);
        TxtDupStatus.Text = "正在扫描…";
        _groups.Clear();
        BtnRecycle.IsEnabled = false;
        BtnMerge.IsEnabled = false;
        BtnApplyRule.IsEnabled = false;

        DuplicateScanResult? result = null;
        try
        {
            result = await Task.Run(() => work(ct));
        }
        catch (Exception ex)
        {
            TxtDupStatus.Text = "扫描失败：" + ex.Message;
        }
        finally
        {
            SetScanning(false);
        }

        if (result is null) return;
        BindGroups(result);
        TxtDupStatus.Text = result.Message + (result.ScannedFiles > 0 ? $"（已扫描 {result.ScannedFiles} 个文件）" : "");
    }

    private void BindGroups(DuplicateScanResult result)
    {
        _groups.Clear();
        _thumbVersion++;
        foreach (var group in result.Groups)
        {
            var vm = new DuplicateGroupViewModel(group);
            if (vm.Items.Count > 0) vm.SetKeep(vm.Items[0]);
            _groups.Add(vm);
        }
        UpdateActionButtons();
        _ = LoadThumbnailsAsync(_thumbVersion, _groups.SelectMany(g => g.Items).Take(180).ToList());
    }

    private async Task LoadThumbnailsAsync(int version, List<DuplicateItemViewModel> items)
    {
        var lib = _library;
        using var semaphore = new SemaphoreSlim(4, 4);
        var tasks = items.Select(async vm =>
        {
            await semaphore.WaitAsync();
            try
            {
                if (version != _thumbVersion) return;
                var rel = vm.Item.RelativePath;
                var bitmap = await Task.Run(() =>
                {
                    var path = lib.Thumbnails.GetThumbnail(rel, 160);
                    if (path is null) return null;
                    try
                    {
                        var image = new BitmapImage();
                        image.BeginInit();
                        image.CacheOption = BitmapCacheOption.OnLoad;
                        image.DecodePixelWidth = 160;
                        image.UriSource = new Uri(path);
                        image.EndInit();
                        image.Freeze();
                        return image;
                    }
                    catch
                    {
                        return null;
                    }
                });
                if (version == _thumbVersion && bitmap is not null) vm.Thumbnail = bitmap;
            }
            catch
            {
                // 单个缩略图失败忽略
            }
            finally
            {
                semaphore.Release();
            }
        });
        await Task.WhenAll(tasks);
    }

    private void UpdateActionButtons()
    {
        var hasChecked = _groups.Any(g => g.Items.Any(i => i.IsChecked));
        BtnRecycle.IsEnabled = !_scanning && hasChecked;
        BtnMerge.IsEnabled = !_scanning && _groups.Count > 0;
        BtnApplyRule.IsEnabled = !_scanning && _groups.Count > 0;
    }

    private void KeepRadio_Checked(object sender, RoutedEventArgs e)
    {
        if (sender is RadioButton { DataContext: DuplicateItemViewModel vm } && vm.Group is not null && !vm.IsKeep)
        {
            vm.Group.SetKeep(vm);
            UpdateActionButtons();
        }
    }

    private void BtnApplyRule_Click(object sender, RoutedEventArgs e)
    {
        if (_scanning || _groups.Count == 0) return;
        var rule = CmbKeepRule.SelectedIndex;
        foreach (var group in _groups)
        {
            if (group.Items.Count == 0) continue;
            DuplicateItemViewModel keep = rule switch
            {
                1 => group.Items.OrderBy(i => i.Item.RelativePath.Length).ThenBy(i => i.Item.RelativePath, StringComparer.OrdinalIgnoreCase).First(),
                2 => group.Items.OrderByDescending(i =>
                {
                    try { return _library.GetItem(i.Item.RelativePath)?.ModifiedUtc ?? DateTime.MinValue; }
                    catch { return DateTime.MinValue; }
                }).First(),
                3 => group.Items.OrderByDescending(i => i.Item.Size).First(),
                _ => group.Items[0]
            };
            group.SetKeep(keep);
        }
        UpdateActionButtons();
        TxtDupStatus.Text = "已按规则重新设置每组的保留项（未勾选保留、其余勾选待删除）。";
    }

    private void DupLocate_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: DuplicateItemViewModel vm }) return;
        try
        {
            var full = _library.ToFullPath(vm.Item.RelativePath);
            if (File.Exists(full) || Directory.Exists(full))
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", $"/select,\"{full}\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            TxtDupStatus.Text = "定位失败：" + ex.Message;
        }
    }

    private void BtnCancelScan_Click(object sender, RoutedEventArgs e)
    {
        _scanCts?.Cancel();
        TxtDupStatus.Text = "正在取消扫描…";
    }

    private async void BtnRecycle_Click(object sender, RoutedEventArgs e)
    {
        if (_scanning) return;
        var checkedItems = _groups
            .SelectMany(g => g.Items)
            .Where(i => i.IsChecked)
            .ToList();
        if (checkedItems.Count == 0) return;

        var confirm = MessageBox.Show(this,
            $"确定把勾选的 {checkedItems.Count} 个文件移入 Windows 回收站吗？\n（可在回收站恢复）",
            "重复文件", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (confirm != MessageBoxResult.Yes) return;

        var paths = checkedItems.Select(i => i.Item.RelativePath).ToList();
        var result = await Task.Run(() => _library.Files.Delete(paths, confirmed: true, actor: "ui"));

        foreach (var group in _groups.ToList())
        {
            foreach (var item in group.Items.Where(i => i.IsChecked).ToList())
            {
                // 仅移除删除成功的项
                if (result.Steps.Any(s => s.Source is not null
                        && s.Source.Equals(item.Item.RelativePath, StringComparison.OrdinalIgnoreCase)))
                    group.Items.Remove(item);
            }
            if (group.Items.Count < 2) _groups.Remove(group);
            else if (!group.Items.Any(i => i.IsKeep)) group.SetKeep(group.Items[0]);
        }

        UpdateActionButtons();
        TxtDupStatus.Text = result.Message;
        if (!result.Success)
            MessageBox.Show(this, result.Message + (result.Errors.Count > 0 ? "\n" + string.Join("\n", result.Errors) : ""),
                "重复文件", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    private async void BtnMerge_Click(object sender, RoutedEventArgs e)
    {
        if (_scanning || _groups.Count == 0) return;

        var snapshot = _groups.Select(g => new
        {
            Kind = g.Kind,
            Keep = g.Items.FirstOrDefault(i => i.IsKeep) ?? g.Items.FirstOrDefault(),
            Others = g.Items.Where(i => i != (g.Items.FirstOrDefault(x => x.IsKeep) ?? g.Items.FirstOrDefault())).ToList()
        }).Where(x => x.Keep is not null).ToList();

        var merged = await Task.Run(() =>
        {
            var count = 0;
            foreach (var g in snapshot)
            {
                var keepRel = g.Keep!.Item.RelativePath;
                try
                {
                    var keepItem = _library.GetItem(keepRel);
                    if (keepItem is null) continue;

                    var tags = keepItem.Tags.ToList();
                    var notes = new List<string>();
                    if (!string.IsNullOrWhiteSpace(keepItem.Note)) notes.Add(keepItem.Note.Trim());
                    var rating = keepItem.Rating;

                    foreach (var other in g.Others)
                    {
                        var item = _library.GetItem(other.Item.RelativePath);
                        if (item is null) continue;
                        foreach (var tag in item.Tags)
                        {
                            if (!tags.Any(t => t.Equals(tag, StringComparison.OrdinalIgnoreCase))) tags.Add(tag);
                        }
                        if (!string.IsNullOrWhiteSpace(item.Note))
                        {
                            var note = item.Note.Trim();
                            if (!notes.Contains(note, StringComparer.Ordinal)) notes.Add(note);
                        }
                        rating = Math.Max(rating, item.Rating);
                    }

                    _library.UpdateMetadata(keepRel, tags, string.Join("\n", notes), rating, "ui");
                    count++;
                }
                catch
                {
                    // 单个文件合并失败不影响其他组
                }
            }
            return count;
        });

        TxtDupStatus.Text = $"已把 {merged} 组的标签 / 备注 / 评分合并到各组保留项。";
    }

    private void BtnClose_Click(object sender, RoutedEventArgs e) => Close();
}
