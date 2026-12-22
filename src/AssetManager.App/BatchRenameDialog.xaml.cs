using System.Windows;
using System.Windows.Controls;
using AssetManager.Core;

namespace AssetManager.App;

public partial class BatchRenameDialog : Window
{
    private readonly IReadOnlyList<(string Name, bool IsDirectory)> _items;
    private bool _ready;

    public BatchRenameOptions Options { get; private set; } = new();

    public BatchRenameDialog(IReadOnlyList<(string Name, bool IsDirectory)> items)
    {
        InitializeComponent();
        _items = items;
        SourceInitialized += (_, _) => ThemeManager.SetWindowDarkTitleBar(this);
        TxtCount.Text = $"将处理选中的 {items.Count} 项";
        CmbMode.SelectedIndex = 0;
        TxtTemplate.Text = "{name}_{n}";
        TxtStart.Text = "1";
        TxtPadding.Text = "3";
        _ready = true;
        UpdateModeFields();
        UpdatePreview();
    }

    private BatchRenameOptions BuildOptions(int start, int padding) => new()
    {
        Mode = CmbMode.SelectedIndex switch
        {
            1 => BatchRenameMode.FindReplace,
            2 => BatchRenameMode.Numbering,
            _ => BatchRenameMode.PrefixSuffix
        },
        Prefix = TxtPrefix.Text,
        Suffix = TxtSuffix.Text,
        Find = TxtFind.Text,
        ReplaceWith = TxtReplace.Text,
        FindCaseSensitive = ChkCaseSensitive.IsChecked == true,
        NumberTemplate = TxtTemplate.Text,
        StartNumber = start,
        Padding = padding,
        PreserveExtension = ChkPreserveExt.IsChecked == true
    };

    private void CheckOrMode_Changed(object sender, RoutedEventArgs e) => OnChanged();

    private void Text_Changed(object sender, TextChangedEventArgs e) => OnChanged();

    private void OnChanged()
    {
        if (!_ready) return;
        if (CmbMode is not null && CmbMode.SelectedIndex >= 0)
            UpdateModeFields();
        UpdatePreview();
    }

    private void UpdateModeFields()
    {
        var mode = CmbMode.SelectedIndex;
        TxtPrefix.IsEnabled = mode == 0;
        TxtSuffix.IsEnabled = mode == 0;
        TxtFind.IsEnabled = mode == 1;
        TxtReplace.IsEnabled = mode == 1;
        ChkCaseSensitive.IsEnabled = mode == 1;
        TxtTemplate.IsEnabled = mode == 2;
        TxtStart.IsEnabled = mode == 2;
        TxtPadding.IsEnabled = mode == 2;
    }

    private void UpdatePreview()
    {
        if (!_ready) return;
        TxtRenameError.Text = "";
        if (!int.TryParse(TxtStart.Text, out var start)) start = 1;
        if (!int.TryParse(TxtPadding.Text, out var padding)) padding = 3;
        var options = BuildOptions(start, padding);
        var lines = new List<string>();
        var number = start;
        foreach (var item in _items.Take(8))
        {
            var newName = FileOperations.ComputeBatchRename(item.Name, item.IsDirectory, options, number);
            number++;
            var marker = LibraryPaths.IsValidName(newName) ? "" : "  ✗ 名称不合法";
            lines.Add($"{item.Name}  →  {newName}{marker}");
        }
        if (_items.Count > 8) lines.Add($"… 其余 {_items.Count - 8} 项");
        TxtPreview.Text = string.Join("\n", lines);
    }

    private void BtnOk_Click(object sender, RoutedEventArgs e)
    {
        if (!int.TryParse(TxtStart.Text, out var start) || start < 0)
        {
            TxtRenameError.Text = "起始序号必须是非负整数";
            return;
        }
        if (!int.TryParse(TxtPadding.Text, out var padding) || padding < 1 || padding > 10)
        {
            TxtRenameError.Text = "编号位数必须在 1-10 之间";
            return;
        }

        var options = BuildOptions(start, padding);
        var number = start;
        foreach (var item in _items)
        {
            var newName = FileOperations.ComputeBatchRename(item.Name, item.IsDirectory, options, number);
            number++;
            if (!LibraryPaths.IsValidName(newName))
            {
                TxtRenameError.Text = $"生成的新名称不合法：{newName}";
                return;
            }
        }

        Options = options;
        DialogResult = true;
    }

    private void BtnCancel_Click(object sender, RoutedEventArgs e) => DialogResult = false;
}
