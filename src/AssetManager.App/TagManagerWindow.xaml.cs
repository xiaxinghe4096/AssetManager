using System.Windows;
using AssetManager.Core;

namespace AssetManager.App;

public sealed class TagCountViewModel
{
    public string Tag { get; }
    public int Count { get; }
    public string CountText => $"{Count} 项";
    public TagCountViewModel(string tag, int count)
    {
        Tag = tag;
        Count = count;
    }
    public override string ToString() => Tag;
}

public partial class TagManagerWindow : Window
{
    private readonly AssetLibrary _library;

    public TagManagerWindow(AssetLibrary library)
    {
        InitializeComponent();
        _library = library;
        SourceInitialized += (_, _) => ThemeManager.SetWindowDarkTitleBar(this);
        RefreshList();
    }

    private void RefreshList()
    {
        var items = _library.GetTagCounts()
            .OrderByDescending(kv => kv.Value)
            .ThenBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
            .Select(kv => new TagCountViewModel(kv.Key, kv.Value))
            .ToList();
        ListTags.ItemsSource = items;
        BtnDeleteTag.IsEnabled = items.Count > 0;
        if (items.Count == 0) TxtTagStatus.Text = "库内还没有任何标签";
    }

    private void BtnRename_Click(object sender, RoutedEventArgs e)
    {
        if (ListTags.SelectedItem is not TagCountViewModel selected)
        {
            TxtTagStatus.Text = "请先在上方选择要重命名的标签";
            return;
        }
        var newTag = TxtNewTag.Text.Trim();
        if (newTag.Length == 0)
        {
            TxtTagStatus.Text = "请输入新的标签名称";
            return;
        }
        if (newTag.Equals(selected.Tag, StringComparison.OrdinalIgnoreCase))
        {
            TxtTagStatus.Text = "新名称与原标签相同";
            return;
        }
        var changed = _library.RenameTag(selected.Tag, newTag);
        TxtTagStatus.Text = $"已把 {changed} 个条目的标签 “{selected.Tag}” 改为 “{newTag}”";
        TxtNewTag.Text = "";
        RefreshList();
    }

    private void BtnDelete_Click(object sender, RoutedEventArgs e)
    {
        if (ListTags.SelectedItem is not TagCountViewModel selected)
        {
            TxtTagStatus.Text = "请先在上方选择要删除的标签";
            return;
        }
        var changed = _library.DeleteTag(selected.Tag);
        TxtTagStatus.Text = $"已从 {changed} 个条目中移除标签 “{selected.Tag}”";
        RefreshList();
    }

    private void BtnClose_Click(object sender, RoutedEventArgs e) => Close();
}
