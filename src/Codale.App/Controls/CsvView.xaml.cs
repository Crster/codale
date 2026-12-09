using Codale.Core.Text;

using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace Codale.App.Controls;

/// <summary>
/// Read-only table preview for CSV/TSV files: the first row is a sticky header, the rest are
/// numbered rows. Only rows on screen get containers, so a large export scrolls smoothly.
/// </summary>
public sealed partial class CsvView : UserControl
{
    /// <summary>Column widths are estimated from this many rows; later rows simply trim.</summary>
    private const int SampleRows = 2000;
    private const double CharWidth = 7.4;
    private const double CellPadding = 20;
    private const double MinColumn = 44;
    private const double MaxColumn = 380;

    private double[] _widths = [];
    private double _numberWidth;
    private ScrollViewer? _rowScroller;
    private int _sequence;

    public CsvView()
    {
        InitializeComponent();
        Rows.Loaded += (_, _) => HookRowScroller();
    }

    /// <summary>One data row and its 1-based number, as the list's item.</summary>
    private sealed record Row(int Number, string[] Cells);

    /// <summary>Parses <paramref name="text"/> off the UI thread and shows it; a newer call wins.</summary>
    public async Task ShowAsync(string text, string path)
    {
        var sequence = ++_sequence;
        var (rows, widths) = await Task.Run(() =>
        {
            var parsed = CsvTable.Parse(text, CsvTable.DelimiterFor(path, text));
            return (parsed, MeasureColumns(parsed));
        });

        if (sequence != _sequence)
        {
            return;
        }

        _widths = widths;
        var dataRows = Math.Max(0, rows.Count - 1);
        _numberWidth = Math.Max(36, dataRows.ToString("N0").Length * CharWidth + CellPadding);

        BuildHeader(rows.Count > 0 ? rows[0] : []);
        Rows.ItemsSource = rows.Skip(1).Select((cells, i) => new Row(i + 1, cells)).ToList();

        EmptyNotice.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        HeaderBand.Visibility = rows.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        Summary.Text = rows.Count == 0
            ? ""
            : $"{dataRows:N0} {(dataRows == 1 ? "row" : "rows")}  ·  {widths.Length:N0} {(widths.Length == 1 ? "column" : "columns")}";
    }

    /// <summary>Drops the rows, so a closed or switched tab does not hold a large table.</summary>
    public void Clear()
    {
        ++_sequence;
        Rows.ItemsSource = null;
        HeaderPanel.Children.Clear();
        Summary.Text = "";
    }

    private static double[] MeasureColumns(List<string[]> rows)
    {
        var columns = rows.Count == 0 ? 0 : rows.Max(r => r.Length);
        var longest = new int[columns];
        foreach (var row in rows.Take(SampleRows))
        {
            for (var c = 0; c < row.Length; c++)
            {
                longest[c] = Math.Max(longest[c], FirstLine(row[c]).Length);
            }
        }

        return [.. longest.Select(chars => Math.Clamp(chars * CharWidth + CellPadding, MinColumn, MaxColumn))];
    }

    /// <summary>A multi-line cell shows its first line with a marker; the editor has the rest.</summary>
    private static string FirstLine(string cell)
    {
        var end = cell.IndexOfAny(['\r', '\n']);
        return end < 0 ? cell : cell[..end] + " ⏎";
    }

    private void BuildHeader(string[] header)
    {
        HeaderPanel.Children.Clear();
        HeaderPanel.Children.Add(Cell("#", _numberWidth, secondary: true));
        for (var c = 0; c < _widths.Length; c++)
        {
            var cell = Cell(c < header.Length ? FirstLine(header[c]) : "", _widths[c], secondary: false);
            cell.FontWeight = FontWeights.SemiBold;
            HeaderPanel.Children.Add(cell);
        }

        // Room for the rows' vertical scrollbar, so the header can scroll as far as the rows do.
        HeaderPanel.Children.Add(new Border { Width = 40 });
    }

    private static TextBlock Cell(string text, double width, bool secondary)
    {
        var block = new TextBlock
        {
            Text = text,
            Width = width,
            Padding = new Thickness(10, 5, 10, 5),
            FontSize = 13,
            MaxLines = 1,
            TextWrapping = TextWrapping.NoWrap,
            TextTrimming = TextTrimming.CharacterEllipsis,
            IsTextSelectionEnabled = !secondary,
            VerticalAlignment = VerticalAlignment.Center,
        };
        if (secondary)
        {
            block.TextAlignment = TextAlignment.Right;
            block.Opacity = 0.55; // inherits the theme's text colour, so a theme switch needs no refresh
        }

        return block;
    }

    private void OnContainerContentChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (args.InRecycleQueue || args.Item is not Row row ||
            args.ItemContainer.ContentTemplateRoot is not Grid { Children: [Border stripe, StackPanel panel] })
        {
            return;
        }

        stripe.Visibility = row.Number % 2 == 0 ? Visibility.Visible : Visibility.Collapsed;

        // Recycled containers keep their cells; only the count and the text change.
        var needed = _widths.Length + 1;
        while (panel.Children.Count > needed)
        {
            panel.Children.RemoveAt(panel.Children.Count - 1);
        }

        for (var i = 0; i < needed; i++)
        {
            var width = i == 0 ? _numberWidth : _widths[i - 1];
            var text = i == 0 ? row.Number.ToString("N0") : i - 1 < row.Cells.Length ? FirstLine(row.Cells[i - 1]) : "";
            if (i < panel.Children.Count && panel.Children[i] is TextBlock existing)
            {
                existing.Text = text;
                existing.Width = width;
            }
            else
            {
                panel.Children.Add(Cell(text, width, secondary: i == 0));
            }
        }

        // A cell trimmed by its column shows the whole value on hover.
        for (var i = 1; i < needed; i++)
        {
            var full = i - 1 < row.Cells.Length ? row.Cells[i - 1] : "";
            ToolTipService.SetToolTip(panel.Children[i], full.Length * CharWidth + CellPadding > _widths[i - 1] || full.Contains('\n') ? full : null);
        }

        args.Handled = true;
    }

    /// <summary>The header follows the rows' horizontal scroll.</summary>
    private void HookRowScroller()
    {
        if (_rowScroller is not null)
        {
            return;
        }

        _rowScroller = FindScroller(Rows);
        if (_rowScroller is not null)
        {
            _rowScroller.ViewChanging += (_, e) =>
                HeaderScroller.ChangeView(e.NextView.HorizontalOffset, null, null, disableAnimation: true);
            _rowScroller.ViewChanged += (_, _) =>
                HeaderScroller.ChangeView(_rowScroller.HorizontalOffset, null, null, disableAnimation: true);
        }
    }

    private static ScrollViewer? FindScroller(DependencyObject root)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is ScrollViewer scroller)
            {
                return scroller;
            }

            if (FindScroller(child) is { } found)
            {
                return found;
            }
        }

        return null;
    }
}
