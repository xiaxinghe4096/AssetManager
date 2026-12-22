using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using AssetManager.Core;

namespace AssetManager.App;

public partial class ImageToolsDialog : Window
{
    private readonly List<string> _sourceExtensions;

    public ImageToolOptions Result { get; private set; } = new();

    public ImageToolsDialog(IEnumerable<string> sourceExtensions, int selectedCount)
    {
        InitializeComponent();
        SourceInitialized += (_, _) => ThemeManager.SetWindowDarkTitleBar(this);
        _sourceExtensions = sourceExtensions
            .Select(e => (e ?? "").Trim().TrimStart('.').ToLowerInvariant())
            .Where(e => e.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        TxtSelectionInfo.Text = $"将对选中的 {selectedCount} 个图片文件进行转换 / 压缩。";
    }

    private void QualitySlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (TxtQuality is not null) TxtQuality.Text = ((int)Math.Round(e.NewValue)).ToString(CultureInfo.InvariantCulture);
    }

    private void CmbFormat_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (TxtError is not null) TxtError.Text = "";
    }

    private void BtnOk_Click(object sender, RoutedEventArgs e)
    {
        if (!int.TryParse(TxtMaxSide.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var maxSide) || maxSide < 0)
        {
            TxtError.Text = "最长边限制必须是非负整数，例如 1920；0 表示不缩放";
            return;
        }
        if (!int.TryParse(TxtTargetKb.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var targetKb) || targetKb < 0)
        {
            TxtError.Text = "目标大小必须是非负整数（单位 KB），例如 500；0 表示按质量压缩";
            return;
        }

        var outputFormat = CmbFormat.SelectedIndex switch
        {
            1 => "jpg",
            2 => "png",
            3 => "bmp",
            4 => "tif",
            _ => "keep"
        };
        var overwrite = CmbSaveMode.SelectedIndex == 1;
        if (overwrite)
        {
            foreach (var ext in _sourceExtensions)
            {
                var target = ImageToolService.ResolveTargetExtension(ext, outputFormat);
                if (target is null || !target.Equals(ImageToolService.NormalizeExtension(ext), StringComparison.OrdinalIgnoreCase))
                {
                    TxtError.Text = "覆盖原文件只支持保持原扩展名的处理；如果要转换格式 / 改变扩展名，请选择“另存为新文件”。";
                    return;
                }
            }
        }

        if (targetKb > 0)
        {
            foreach (var ext in _sourceExtensions)
            {
                var target = ImageToolService.ResolveTargetExtension(ext, outputFormat);
                if (!string.Equals(target, "jpg", StringComparison.OrdinalIgnoreCase))
                {
                    TxtError.Text = "目标大小压缩仅支持输出 JPG：请把目标格式设为 JPG（或保证原文件都是 JPG）。";
                    return;
                }
            }
        }

        Result = new ImageToolOptions
        {
            OutputFormat = outputFormat,
            Quality = Math.Clamp((int)Math.Round(QualitySlider.Value), 1, 100),
            MaxSide = maxSide,
            TargetSizeKb = targetKb > 0 ? targetKb : null,
            Overwrite = overwrite
        };
        DialogResult = true;
    }

    private void BtnCancel_Click(object sender, RoutedEventArgs e) => DialogResult = false;
}
