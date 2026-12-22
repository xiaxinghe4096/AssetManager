using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace AssetManager.App;

public sealed class CommandPaletteItem
{
    public string Title { get; }
    public string Hint { get; }
    public string Shortcut { get; }
    public Action Action { get; }

    public CommandPaletteItem(string title, string hint, string shortcut, Action action)
    {
        Title = title;
        Hint = hint;
        Shortcut = shortcut;
        Action = action;
    }

    public override string ToString() => Title;
}

public partial class CommandPaletteWindow : Window
{
    private readonly List<CommandPaletteItem> _all;
    private List<CommandPaletteItem> _filtered;

    public Action? SelectedAction { get; private set; }

    public CommandPaletteWindow(IEnumerable<CommandPaletteItem> commands)
    {
        InitializeComponent();
        SourceInitialized += (_, _) => ThemeManager.SetWindowDarkTitleBar(this);
        _all = commands.ToList();
        _filtered = _all;
        ApplyFilter("");
        Loaded += (_, _) => TxtQuery.Focus();
    }

    private void ApplyFilter(string text)
    {
        var tokens = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        _filtered = _all.Where(item =>
            tokens.Length == 0 ||
            tokens.All(t => item.Title.Contains(t, StringComparison.OrdinalIgnoreCase)
                            || item.Hint.Contains(t, StringComparison.OrdinalIgnoreCase))).ToList();
        ListCommands.ItemsSource = _filtered;
        if (_filtered.Count > 0) ListCommands.SelectedIndex = 0;
    }

    private void TxtQuery_TextChanged(object sender, TextChangedEventArgs e) => ApplyFilter(TxtQuery.Text);

    private void ListCommands_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
    }

    private void ListCommands_MouseDoubleClick(object sender, MouseButtonEventArgs e) => ExecuteSelected();

    private void ExecuteSelected()
    {
        if (ListCommands.SelectedItem is not CommandPaletteItem item) return;
        SelectedAction = item.Action;
        DialogResult = true;
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            DialogResult = false;
            e.Handled = true;
        }
        else if (e.Key == Key.Enter)
        {
            ExecuteSelected();
            e.Handled = true;
        }
        else if (e.Key == Key.Down && ListCommands.Items.Count > 0)
        {
            ListCommands.SelectedIndex = Math.Min(ListCommands.Items.Count - 1, ListCommands.SelectedIndex + 1);
            ListCommands.ScrollIntoView(ListCommands.SelectedItem);
            e.Handled = true;
        }
        else if (e.Key == Key.Up && ListCommands.Items.Count > 0)
        {
            ListCommands.SelectedIndex = Math.Max(0, ListCommands.SelectedIndex - 1);
            ListCommands.ScrollIntoView(ListCommands.SelectedItem);
            e.Handled = true;
        }
    }
}
