using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace LiteBrowser.Views;

public class PaletteEntry
{
    public string Icon { get; set; } = "⚡";
    public string Title { get; set; } = "";
    public string Subtitle { get; set; } = "";
    public string Category { get; set; } = "Lệnh";
    public Action Execute { get; set; } = () => { };
}

public partial class CommandPaletteWindow : Window
{
    private readonly List<PaletteEntry> _allEntries;
    private readonly Action<string> _navigateOrSearchAction;
    private bool _isClosing;

    public CommandPaletteWindow(List<PaletteEntry> entries, Action<string> navigateOrSearchAction)
    {
        InitializeComponent();
        _allEntries = entries;
        _navigateOrSearchAction = navigateOrSearchAction;
        Loaded += (_, _) =>
        {
            RefreshFilter("");
            SearchBox.Focus();
        };
    }

    private void RefreshFilter(string query)
    {
        PlaceholderText.Visibility = string.IsNullOrEmpty(query) ? Visibility.Visible : Visibility.Collapsed;
        var q = (query ?? "").Trim();

        List<PaletteEntry> filtered;
        if (string.IsNullOrEmpty(q))
        {
            filtered = _allEntries.Take(30).ToList();
        }
        else
        {
            filtered = _allEntries
                .Where(e => e.Title.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                            e.Subtitle.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                            e.Category.Contains(q, StringComparison.OrdinalIgnoreCase))
                .Take(25)
                .ToList();

            filtered.Add(new PaletteEntry
            {
                Icon = "🔍",
                Title = $"Đi tới hoặc Tìm kiếm: \"{q}\"",
                Subtitle = "Mở trong tab hiện tại",
                Category = "Web",
                Execute = () => _navigateOrSearchAction(q)
            });
        }

        ResultsList.ItemsSource = filtered;
        if (filtered.Count > 0) ResultsList.SelectedIndex = 0;
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        RefreshFilter(SearchBox.Text);
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            SafeClose();
        }
        else if (e.Key == Key.Down)
        {
            e.Handled = true;
            if (ResultsList.Items.Count > 0)
            {
                ResultsList.SelectedIndex = Math.Min(ResultsList.Items.Count - 1, ResultsList.SelectedIndex + 1);
                ResultsList.ScrollIntoView(ResultsList.SelectedItem);
            }
        }
        else if (e.Key == Key.Up)
        {
            e.Handled = true;
            if (ResultsList.Items.Count > 0)
            {
                ResultsList.SelectedIndex = Math.Max(0, ResultsList.SelectedIndex - 1);
                ResultsList.ScrollIntoView(ResultsList.SelectedItem);
            }
        }
        else if (e.Key == Key.Enter)
        {
            e.Handled = true;
            ExecuteSelected();
        }
    }

    private void ResultsList_MouseDoubleClick(object sender, MouseButtonEventArgs e) => ExecuteSelected();

    private void ResultsList_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (ResultsList.SelectedItem is PaletteEntry)
        {
            ExecuteSelected();
        }
    }

    private void ExecuteSelected()
    {
        if (ResultsList.SelectedItem is PaletteEntry entry)
        {
            var action = entry.Execute;
            SafeClose();
            action.Invoke();
        }
    }

    private void Window_Deactivated(object sender, EventArgs e) => SafeClose();

    private void SafeClose()
    {
        if (_isClosing) return;
        _isClosing = true;
        try { Close(); } catch { }
    }
}
