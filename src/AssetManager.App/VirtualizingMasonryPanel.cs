using System.Collections.Specialized;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;

namespace AssetManager.App;

/// <summary>
/// 可变高度虚拟化瀑布流面板：按条目宽高比排入当前最矮的一列，
/// 只创建视口附近的条目容器，适合展示大量子文件夹图片。
/// </summary>
public sealed class VirtualizingMasonryPanel : VirtualizingPanel, IScrollInfo
{
    public static readonly DependencyProperty ColumnWidthProperty = DependencyProperty.Register(
        nameof(ColumnWidth), typeof(double), typeof(VirtualizingMasonryPanel),
        new FrameworkPropertyMetadata(180.0, FrameworkPropertyMetadataOptions.AffectsMeasure));

    public static readonly DependencyProperty SpacingProperty = DependencyProperty.Register(
        nameof(Spacing), typeof(double), typeof(VirtualizingMasonryPanel),
        new FrameworkPropertyMetadata(10.0, FrameworkPropertyMetadataOptions.AffectsMeasure));

    public static readonly DependencyProperty CaptionHeightProperty = DependencyProperty.Register(
        nameof(CaptionHeight), typeof(double), typeof(VirtualizingMasonryPanel),
        new FrameworkPropertyMetadata(48.0, FrameworkPropertyMetadataOptions.AffectsMeasure));

    private readonly Dictionary<UIElement, int> _childItemIndex = new();
    private Rect[] _rects = Array.Empty<Rect>();
    private Size _extent;
    private Size _viewport;
    private Point _offset;
    private int _columns;
    private int _layoutCount = -1;
    private double _layoutWidth = -1;
    private double _layoutColumnWidth = -1;
    private double _layoutCaptionHeight = -1;

    public double ColumnWidth
    {
        get => (double)GetValue(ColumnWidthProperty);
        set => SetValue(ColumnWidthProperty, value);
    }

    public double Spacing
    {
        get => (double)GetValue(SpacingProperty);
        set => SetValue(SpacingProperty, value);
    }

    public double CaptionHeight
    {
        get => (double)GetValue(CaptionHeightProperty);
        set => SetValue(CaptionHeightProperty, value);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var itemsControl = ItemsControl.GetItemsOwner(this);
        var itemCount = itemsControl?.Items.Count ?? 0;

        var viewportWidth = double.IsInfinity(availableSize.Width) || availableSize.Width <= 0
            ? (_viewport.Width > 0 ? _viewport.Width : 800)
            : availableSize.Width;
        var viewportHeight = double.IsInfinity(availableSize.Height) || availableSize.Height <= 0
            ? (_viewport.Height > 0 ? _viewport.Height : 600)
            : availableSize.Height;

        var spacing = Math.Max(0, Spacing);
        var preferredWidth = Math.Max(60, ColumnWidth);
        var columns = Math.Max(1, (int)Math.Floor((viewportWidth + spacing) / (preferredWidth + spacing)));
        var columnWidth = Math.Max(40, (viewportWidth - spacing * (columns - 1)) / columns);

        if (itemCount == 0)
        {
            _rects = Array.Empty<Rect>();
            _layoutCount = 0;
            _extent = new Size(viewportWidth, 0);
            _viewport = new Size(viewportWidth, viewportHeight);
            if (InternalChildren.Count > 0) RemoveInternalChildRange(0, InternalChildren.Count);
            _childItemIndex.Clear();
            _viewport = new Size(viewportWidth, viewportHeight);
            ScrollOwner?.InvalidateScrollInfo();
            return new Size(viewportWidth, viewportHeight);
        }

        if (_layoutCount != itemCount || _columns != columns ||
            Math.Abs(_layoutWidth - viewportWidth) > 0.01 ||
            Math.Abs(_layoutColumnWidth - columnWidth) > 0.01 ||
            Math.Abs(_layoutCaptionHeight - CaptionHeight) > 0.01 ||
            _rects.Length != itemCount)
        {
            BuildLayout(itemsControl!, itemCount, columns, columnWidth, spacing, viewportWidth);
        }

        var viewport = new Size(viewportWidth, viewportHeight);
        var previousExtent = _extent;
        var previousViewport = _viewport;
        RecalculateExtent(itemCount, columns, columnWidth, spacing);
        _viewport = viewport;
        CoerceOffsets();
        if (previousExtent != _extent || previousViewport != viewport)
            ScrollOwner?.InvalidateScrollInfo();

        var viewTop = _offset.Y;
        var viewBottom = _offset.Y + viewportHeight;
        var firstIndex = -1;
        var lastIndex = -1;
        for (var i = 0; i < itemCount; i++)
        {
            var rect = _rects[i];
            if (rect.Bottom < viewTop - spacing || rect.Top > viewBottom + spacing) continue;
            if (firstIndex < 0) firstIndex = i;
            lastIndex = i;
        }
        if (firstIndex < 0)
        {
            firstIndex = 0;
            lastIndex = 0;
        }

        CleanupOutside(firstIndex, lastIndex);
        RealizeRange(firstIndex, lastIndex);

        foreach (UIElement child in InternalChildren)
        {
            if (!_childItemIndex.TryGetValue(child, out var index) || index >= _rects.Length) continue;
            var rect = _rects[index];
            child.Measure(new Size(rect.Width, rect.Height));
        }

        return viewport;
    }

    private void BuildLayout(ItemsControl itemsControl, int itemCount, int columns, double columnWidth, double spacing, double viewportWidth)
    {
        _columns = columns;
        _layoutCount = itemCount;
        _layoutWidth = viewportWidth;
        _layoutColumnWidth = columnWidth;
        _layoutCaptionHeight = CaptionHeight;
        _rects = new Rect[itemCount];
        var columnHeights = new double[columns];

        for (var i = 0; i < itemCount; i++)
        {
            var item = itemsControl.Items[i];
            var ratio = 0.75;
            if (item is AssetItemViewModel vm) ratio = vm.MasonryRatio;
            ratio = Math.Clamp(ratio, 0.38, 2.0);
            var height = Math.Round(columnWidth * ratio) + CaptionHeight;

            var targetColumn = 0;
            for (var c = 1; c < columns; c++)
            {
                if (columnHeights[c] < columnHeights[targetColumn] - 0.01)
                    targetColumn = c;
            }

            var x = targetColumn * (columnWidth + spacing);
            var y = columnHeights[targetColumn];
            _rects[i] = new Rect(x, y, columnWidth, height);
            columnHeights[targetColumn] = y + height + spacing;
        }
    }

    private void RecalculateExtent(int itemCount, int columns, double columnWidth, double spacing)
    {
        var maxBottom = 0.0;
        for (var i = 0; i < itemCount && i < _rects.Length; i++)
            maxBottom = Math.Max(maxBottom, _rects[i].Bottom);
        var width = columns * columnWidth + Math.Max(0, columns - 1) * spacing;
        _extent = new Size(width, maxBottom);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        foreach (UIElement child in InternalChildren)
        {
            if (!_childItemIndex.TryGetValue(child, out var index) || index >= _rects.Length) continue;
            var rect = _rects[index];
            child.Arrange(new Rect(rect.X - _offset.X, rect.Y - _offset.Y, rect.Width, rect.Height));
        }
        return finalSize;
    }

    private IItemContainerGenerator? GetGenerator() =>
        ItemContainerGenerator ?? ItemsControl.GetItemsOwner(this)?.ItemContainerGenerator;

    private void RealizeRange(int firstIndex, int lastIndex)
    {
        var generator = GetGenerator();
        if (generator is null) return;
        var startPosition = generator.GeneratorPositionFromIndex(firstIndex);
        var childIndex = startPosition.Offset == 0 ? startPosition.Index : startPosition.Index + 1;
        var itemIndex = firstIndex;

        using (generator.StartAt(startPosition, GeneratorDirection.Forward, allowStartAtRealizedItem: true))
        {
            while (itemIndex <= lastIndex)
            {
                var child = generator.GenerateNext(out var isNewlyRealized) as UIElement;
                if (child is null) break;

                if (isNewlyRealized)
                {
                    if (childIndex >= InternalChildren.Count) AddInternalChild(child);
                    else InsertInternalChild(childIndex, child);
                    generator.PrepareItemContainer(child);
                }
                else
                {
                    var existingIndex = InternalChildren.IndexOf(child);
                    if (existingIndex >= 0) childIndex = existingIndex;
                }

                _childItemIndex[child] = itemIndex;
                childIndex++;
                itemIndex++;
            }
        }
    }

    private void CleanupOutside(int firstIndex, int lastIndex)
    {
        var generator = GetGenerator();
        if (generator is null) return;
        for (var i = InternalChildren.Count - 1; i >= 0; i--)
        {
            var child = InternalChildren[i];
            if (_childItemIndex.TryGetValue(child, out var index) && index >= firstIndex && index <= lastIndex)
                continue;

            _childItemIndex.Remove(child);
            generator.Remove(new GeneratorPosition(i, 0), 1);
            RemoveInternalChildRange(i, 1);
        }
    }

    protected override void OnItemsChanged(object sender, ItemsChangedEventArgs args)
    {
        if (InternalChildren.Count > 0)
        {
            switch (args.Action)
            {
                case NotifyCollectionChangedAction.Remove:
                case NotifyCollectionChangedAction.Replace:
                case NotifyCollectionChangedAction.Move:
                    if (args.Position.Index >= 0 && args.Position.Index < InternalChildren.Count)
                    {
                        RemoveInternalChildRange(args.Position.Index,
                            Math.Min(args.ItemUICount, InternalChildren.Count - args.Position.Index));
                    }
                    break;
                case NotifyCollectionChangedAction.Reset:
                    RemoveInternalChildRange(0, InternalChildren.Count);
                    break;
            }
        }

        _childItemIndex.Clear();
        _layoutCount = -1;
        _rects = Array.Empty<Rect>();
        if (args.Action == NotifyCollectionChangedAction.Reset) _offset = new Point(0, 0);
        InvalidateMeasure();
        ScrollOwner?.InvalidateScrollInfo();
    }

    private void CoerceOffsets()
    {
        var maxX = Math.Max(0, _extent.Width - _viewport.Width);
        var maxY = Math.Max(0, _extent.Height - _viewport.Height);
        _offset.X = Math.Clamp(_offset.X, 0, maxX);
        _offset.Y = Math.Clamp(_offset.Y, 0, maxY);
    }

    // ---------- IScrollInfo ----------

    public bool CanVerticallyScroll { get; set; }
    public bool CanHorizontallyScroll { get; set; }
    public double ExtentWidth => _extent.Width;
    public double ExtentHeight => _extent.Height;
    public double ViewportWidth => _viewport.Width;
    public double ViewportHeight => _viewport.Height;
    public double HorizontalOffset => _offset.X;
    public double VerticalOffset => _offset.Y;
    public ScrollViewer? ScrollOwner { get; set; }

    public void LineUp() => SetVerticalOffset(VerticalOffset - 48);
    public void LineDown() => SetVerticalOffset(VerticalOffset + 48);
    public void LineLeft() => SetHorizontalOffset(HorizontalOffset - 48);
    public void LineRight() => SetHorizontalOffset(HorizontalOffset + 48);
    public void PageUp() => SetVerticalOffset(VerticalOffset - ViewportHeight);
    public void PageDown() => SetVerticalOffset(VerticalOffset + ViewportHeight);
    public void PageLeft() => SetHorizontalOffset(HorizontalOffset - ViewportWidth);
    public void PageRight() => SetHorizontalOffset(HorizontalOffset + ViewportWidth);
    public void MouseWheelUp() => SetVerticalOffset(VerticalOffset - 120);
    public void MouseWheelDown() => SetVerticalOffset(VerticalOffset + 120);
    public void MouseWheelLeft() => SetHorizontalOffset(HorizontalOffset - 120);
    public void MouseWheelRight() => SetHorizontalOffset(HorizontalOffset + 120);

    public void SetHorizontalOffset(double offset)
    {
        var value = Math.Clamp(offset, 0, Math.Max(0, ExtentWidth - ViewportWidth));
        if (Math.Abs(value - _offset.X) < 0.5) return;
        _offset.X = value;
        InvalidateMeasure();
        ScrollOwner?.InvalidateScrollInfo();
    }

    public void SetVerticalOffset(double offset)
    {
        var value = Math.Clamp(offset, 0, Math.Max(0, ExtentHeight - ViewportHeight));
        if (Math.Abs(value - _offset.Y) < 0.5) return;
        _offset.Y = value;
        InvalidateMeasure();
        ScrollOwner?.InvalidateScrollInfo();
    }

    public Rect MakeVisible(Visual visual, Rect rectangle)
    {
        DependencyObject? current = visual;
        while (current is not null && !(current is UIElement element && _childItemIndex.ContainsKey(element)))
            current = VisualTreeHelper.GetParent(current);

        if (current is UIElement child && _childItemIndex.TryGetValue(child, out var index) && index < _rects.Length)
        {
            var rect = _rects[index];
            if (rect.Top < VerticalOffset) SetVerticalOffset(rect.Top);
            else if (rect.Bottom > VerticalOffset + ViewportHeight)
                SetVerticalOffset(rect.Bottom - ViewportHeight);
            return new Rect(rect.X - _offset.X, rect.Y - _offset.Y, rect.Width, rect.Height);
        }
        return rectangle;
    }

    protected override void BringIndexIntoView(int index)
    {
        if (index < 0 || index >= _rects.Length) return;
        var rect = _rects[index];
        if (rect.Top < VerticalOffset) SetVerticalOffset(rect.Top);
        else if (rect.Bottom > VerticalOffset + ViewportHeight)
            SetVerticalOffset(rect.Bottom - ViewportHeight);
    }
}
