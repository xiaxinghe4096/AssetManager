using System.Collections.Specialized;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;

namespace AssetManager.App;

/// <summary>
/// 固定格子尺寸的虚拟化换行面板：只创建视口内的条目容器，
/// 让上万文件的目录也能流畅滚动，不会一次性实例化全部缩略图控件。
/// </summary>
public sealed class VirtualizingWrapPanel : VirtualizingPanel, IScrollInfo
{
    public static readonly DependencyProperty ItemWidthProperty = DependencyProperty.Register(
        nameof(ItemWidth), typeof(double), typeof(VirtualizingWrapPanel),
        new FrameworkPropertyMetadata(160.0, FrameworkPropertyMetadataOptions.AffectsMeasure));

    public static readonly DependencyProperty ItemHeightProperty = DependencyProperty.Register(
        nameof(ItemHeight), typeof(double), typeof(VirtualizingWrapPanel),
        new FrameworkPropertyMetadata(190.0, FrameworkPropertyMetadataOptions.AffectsMeasure));

    private readonly Dictionary<UIElement, int> _childItemIndex = new();
    private Size _extent;
    private Size _viewport;
    private Point _offset;
    private int _columns = 1;

    public double ItemWidth
    {
        get => (double)GetValue(ItemWidthProperty);
        set => SetValue(ItemWidthProperty, value);
    }

    public double ItemHeight
    {
        get => (double)GetValue(ItemHeightProperty);
        set => SetValue(ItemHeightProperty, value);
    }

    private double SlotWidth => Math.Max(1, ItemWidth);
    private double SlotHeight => Math.Max(1, ItemHeight);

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

        _columns = Math.Max(1, (int)Math.Floor(viewportWidth / SlotWidth));
        var rows = (int)Math.Ceiling(itemCount / (double)_columns);
        var extent = new Size(_columns * SlotWidth, rows * SlotHeight);
        var viewport = new Size(viewportWidth, viewportHeight);

        var changed = extent != _extent || viewport != _viewport;
        _extent = extent;
        _viewport = viewport;
        CoerceOffsets();
        if (changed) ScrollOwner?.InvalidateScrollInfo();

        if (itemCount == 0)
        {
            if (InternalChildren.Count > 0) RemoveInternalChildRange(0, InternalChildren.Count);
            _childItemIndex.Clear();
            return viewport;
        }

        var firstRow = Math.Clamp((int)Math.Floor(_offset.Y / SlotHeight), 0, Math.Max(0, rows - 1));
        var lastRow = Math.Clamp((int)Math.Floor((_offset.Y + viewportHeight) / SlotHeight), 0, Math.Max(0, rows - 1));
        var firstIndex = firstRow * _columns;
        var lastIndex = Math.Min(itemCount - 1, (lastRow + 1) * _columns - 1);

        CleanupOutside(firstIndex, lastIndex);
        RealizeRange(firstIndex, lastIndex);

        foreach (UIElement child in InternalChildren)
            child.Measure(new Size(SlotWidth, SlotHeight));

        return viewport;
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        foreach (UIElement child in InternalChildren)
        {
            if (!_childItemIndex.TryGetValue(child, out var index)) continue;
            var row = index / _columns;
            var column = index % _columns;
            var x = column * SlotWidth - _offset.X;
            var y = row * SlotHeight - _offset.Y;
            child.Arrange(new Rect(x, y, SlotWidth, SlotHeight));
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

    public void LineUp() => SetVerticalOffset(VerticalOffset - SlotHeight);
    public void LineDown() => SetVerticalOffset(VerticalOffset + SlotHeight);
    public void LineLeft() => SetHorizontalOffset(HorizontalOffset - SlotWidth);
    public void LineRight() => SetHorizontalOffset(HorizontalOffset + SlotWidth);
    public void PageUp() => SetVerticalOffset(VerticalOffset - ViewportHeight);
    public void PageDown() => SetVerticalOffset(VerticalOffset + ViewportHeight);
    public void PageLeft() => SetHorizontalOffset(HorizontalOffset - ViewportWidth);
    public void PageRight() => SetHorizontalOffset(HorizontalOffset + ViewportWidth);
    public void MouseWheelUp() => SetVerticalOffset(VerticalOffset - SlotHeight * 3);
    public void MouseWheelDown() => SetVerticalOffset(VerticalOffset + SlotHeight * 3);
    public void MouseWheelLeft() => SetHorizontalOffset(HorizontalOffset - SlotWidth * 3);
    public void MouseWheelRight() => SetHorizontalOffset(HorizontalOffset + SlotWidth * 3);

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
        while (current is not null && !(current is UIElement realized && _childItemIndex.ContainsKey(realized)))
            current = VisualTreeHelper.GetParent(current);

        if (current is UIElement child && _childItemIndex.TryGetValue(child, out var index))
        {
            var row = index / _columns;
            var top = row * SlotHeight;
            if (top < VerticalOffset) SetVerticalOffset(top);
            else if (top + SlotHeight > VerticalOffset + ViewportHeight)
                SetVerticalOffset(top + SlotHeight - ViewportHeight);
            return new Rect(0, top - VerticalOffset, SlotWidth, SlotHeight);
        }
        return rectangle;
    }

    protected override void BringIndexIntoView(int index)
    {
        if (index < 0) return;
        var row = index / _columns;
        var top = row * SlotHeight;
        if (top < VerticalOffset) SetVerticalOffset(top);
        else if (top + SlotHeight > VerticalOffset + ViewportHeight)
            SetVerticalOffset(top + SlotHeight - ViewportHeight);
    }
}
