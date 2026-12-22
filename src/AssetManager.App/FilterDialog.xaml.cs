using System.Globalization;
using System.Windows;
using AssetManager.Core;

namespace AssetManager.App;

public partial class FilterDialog : Window
{
    public FilterState Result { get; private set; } = new();

    public FilterDialog(FilterState initial, IEnumerable<string>? knownTags = null, IEnumerable<string>? knownModels = null)
    {
        InitializeComponent();
        SourceInitialized += (_, _) => ThemeManager.SetWindowDarkTitleBar(this);

        TxtTags.Text = string.Join(", ", initial.Tags);
        try { CmbTagMatch.SelectedIndex = initial.TagMatchAny ? 1 : 0; } catch { }
        CmbMinRating.SelectedIndex = Math.Clamp(initial.MinRating, 0, 5);
        TxtMinSize.Text = initial.MinSize.HasValue ? UiHelpers.FormatSize(initial.MinSize.Value) : "";
        TxtMaxSize.Text = initial.MaxSize.HasValue ? UiHelpers.FormatSize(initial.MaxSize.Value) : "";
        TxtAfter.Text = initial.ModifiedAfter ?? "";
        TxtBefore.Text = initial.ModifiedBefore ?? "";
        CmbAiOnly.SelectedIndex = initial.AiOnly ? 1 : 0;
        TxtAiModel.Text = initial.AiModel ?? "";
        CmbOrientation.SelectedIndex = Math.Max(0,
            Array.FindIndex(FilterLabels.OrientationKeys, k => k.Equals(initial.Orientation, StringComparison.OrdinalIgnoreCase)));
        CmbColor.SelectedIndex = Math.Max(0,
            Array.FindIndex(FilterLabels.ColorKeys, k => k.Equals(initial.Color, StringComparison.OrdinalIgnoreCase)));
        TxtPrompt.Text = initial.PromptKeyword ?? "";
        TxtMinWidth.Text = initial.MinWidth?.ToString(CultureInfo.InvariantCulture) ?? "";
        TxtMinHeight.Text = initial.MinHeight?.ToString(CultureInfo.InvariantCulture) ?? "";
        TxtMinDuration.Text = initial.MinDuration?.ToString("0.##", CultureInfo.InvariantCulture) ?? "";

        if (knownTags is not null)
        {
            var sample = knownTags.Take(12).ToList();
            if (sample.Count > 0)
                TxtTags.ToolTip = "库内已有标签：" + string.Join("、", sample);
        }
        if (knownModels is not null)
        {
            var sample = knownModels.Take(8).ToList();
            if (sample.Count > 0)
                TxtAiModel.ToolTip = "库内已有模型：" + string.Join("、", sample);
        }
    }

    private void BtnReset_Click(object sender, RoutedEventArgs e)
    {
        TxtTags.Text = "";
        CmbTagMatch.SelectedIndex = 0;
        CmbMinRating.SelectedIndex = 0;
        TxtMinSize.Text = "";
        TxtMaxSize.Text = "";
        TxtAfter.Text = "";
        TxtBefore.Text = "";
        CmbAiOnly.SelectedIndex = 0;
        TxtAiModel.Text = "";
        TxtPrompt.Text = "";
        CmbOrientation.SelectedIndex = 0;
        CmbColor.SelectedIndex = 0;
        TxtMinWidth.Text = "";
        TxtMinHeight.Text = "";
        TxtMinDuration.Text = "";
        TxtFilterError.Text = "";
    }

    private void BtnOk_Click(object sender, RoutedEventArgs e)
    {
        if (!UiHelpers.TryParseSize(TxtMinSize.Text, out var minSize))
        {
            TxtFilterError.Text = "最小大小格式不正确，示例：500kb、10mb";
            return;
        }
        if (!UiHelpers.TryParseSize(TxtMaxSize.Text, out var maxSize))
        {
            TxtFilterError.Text = "最大大小格式不正确，示例：500kb、10mb";
            return;
        }
        if (minSize.HasValue && maxSize.HasValue && minSize > maxSize)
        {
            TxtFilterError.Text = "最小大小不能大于最大大小";
            return;
        }
        if (!UiHelpers.TryParseFilterDate(TxtAfter.Text, endOfDay: false, out _))
        {
            TxtFilterError.Text = "“修改时间从”日期格式不正确，示例：2026-01-01";
            return;
        }
        if (!UiHelpers.TryParseFilterDate(TxtBefore.Text, endOfDay: true, out _))
        {
            TxtFilterError.Text = "“修改时间到”日期格式不正确，示例：2026-12-31";
            return;
        }
        if (!TryParseOptionalPositiveInt(TxtMinWidth.Text, out var minWidth) || minWidth == 0)
        {
            TxtFilterError.Text = "最小宽度必须是正整数，留空表示不限";
            return;
        }
        if (!TryParseOptionalPositiveInt(TxtMinHeight.Text, out var minHeight) || minHeight == 0)
        {
            TxtFilterError.Text = "最小高度必须是正整数，留空表示不限";
            return;
        }
        double? minDuration = null;
        if (!string.IsNullOrWhiteSpace(TxtMinDuration.Text))
        {
            if (!double.TryParse(TxtMinDuration.Text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var dur) || dur < 0)
            {
                TxtFilterError.Text = "最短时长格式不正确，示例：5 或 2.5（留空表示不限）";
                return;
            }
            if (dur > 0) minDuration = dur;
        }

        var colorIndex = Math.Clamp(CmbColor.SelectedIndex, 0, FilterLabels.ColorKeys.Length - 1);
        var orientationIndex = Math.Clamp(CmbOrientation.SelectedIndex, 0, FilterLabels.OrientationKeys.Length - 1);
        Result = new FilterState
        {
            Tags = TxtTags.Text
                .Split(new[] { ',', '，' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(t => t.Trim())
                .Where(t => t.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList(),
            TagMatchAny = CmbTagMatch.SelectedIndex == 1,
            MinRating = Math.Clamp(CmbMinRating.SelectedIndex, 0, 5),
            MinSize = minSize,
            MaxSize = maxSize,
            ModifiedAfter = TxtAfter.Text.Trim(),
            ModifiedBefore = TxtBefore.Text.Trim(),
            AiOnly = CmbAiOnly.SelectedIndex == 1,
            AiModel = TxtAiModel.Text.Trim(),
            PromptKeyword = TxtPrompt.Text.Trim(),
            Orientation = FilterLabels.OrientationKeys[orientationIndex],
            Color = FilterLabels.ColorKeys[colorIndex],
            MinWidth = minWidth,
            MinHeight = minHeight,
            MinDuration = minDuration
        };
        DialogResult = true;
    }

    private static bool TryParseOptionalPositiveInt(string? text, out int? value)
    {
        value = null;
        if (string.IsNullOrWhiteSpace(text)) return true;
        if (!int.TryParse(text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)) return false;
        if (parsed <= 0) return false;
        value = parsed;
        return true;
    }

    private void BtnCancel_Click(object sender, RoutedEventArgs e) => DialogResult = false;
}
