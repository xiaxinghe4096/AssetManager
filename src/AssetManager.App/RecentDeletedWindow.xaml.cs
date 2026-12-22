using System.Windows;
using AssetManager.Core;

namespace AssetManager.App;

public sealed class TrashItemViewModel
{
    public TrashEntry Entry { get; }
    public string Name => Entry.Name;
    public string OriginalPath => "原位置：" + Entry.OriginalRelativePath;
    public string Detail =>
        $"{UiHelpers.FormatSize(Entry.Size)} · 删除于 {Entry.DeletedUtc.ToLocalTime():yyyy-MM-dd HH:mm}" +
        (Entry.IsDirectory ? " · 文件夹" : "");

    public TrashItemViewModel(TrashEntry entry) => Entry = entry;
}

public partial class RecentDeletedWindow : Window
{
    private readonly AssetLibrary _library;

    public RecentDeletedWindow(AssetLibrary library)
    {
        InitializeComponent();
        _library = library;
        SourceInitialized += (_, _) => ThemeManager.SetWindowDarkTitleBar(this);
        RefreshList();
    }

    private void RefreshList()
    {
        var entries = _library.GetTrash();
        var items = entries.Select(e => new TrashItemViewModel(e)).ToList();
        ListTrash.ItemsSource = items;
        TxtTrashStatus.Text = items.Count == 0 ? "“最近删除”是空的" : $"共 {items.Count} 项";
        BtnRestoreSelected.IsEnabled = items.Count > 0;
        BtnRestoreAll.IsEnabled = items.Count > 0;
        BtnEmptyTrash.IsEnabled = items.Count > 0;
    }

    private async void BtnRestoreSelected_Click(object sender, RoutedEventArgs e)
    {
        if (ListTrash.SelectedItem is not TrashItemViewModel vm)
        {
            TxtTrashStatus.Text = "请先选择要恢复的项";
            return;
        }
        var result = await Task.Run(() => _library.RestoreTrash(vm.Entry.Id));
        TxtTrashStatus.Text = result.Message;
        RefreshList();
    }

    private async void BtnRestoreAll_Click(object sender, RoutedEventArgs e)
    {
        TxtTrashStatus.Text = "正在恢复…";
        var result = await Task.Run(() => _library.RestoreAllTrash());
        TxtTrashStatus.Text = result.Message;
        RefreshList();
        if (!result.Success && result.Errors.Count > 0)
            MessageBox.Show(this, result.Message + "\n" + string.Join("\n", result.Errors.Take(8)),
                "最近删除", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    private async void BtnEmptyTrash_Click(object sender, RoutedEventArgs e)
    {
        var count = _library.GetTrash().Count;
        if (count == 0) return;
        var confirm = MessageBox.Show(this, $"确定彻底清空“最近删除”中的 {count} 项吗？\n此操作无法恢复。",
            "清空回收站", MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (confirm != MessageBoxResult.Yes) return;
        var result = await Task.Run(() => _library.EmptyTrash());
        TxtTrashStatus.Text = result.Message;
        RefreshList();
    }

    private void BtnClose_Click(object sender, RoutedEventArgs e) => Close();
}
