using System.Buffers.Binary;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Text;

using Codale.App.Themes;

using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;

using Windows.ApplicationModel.DataTransfer;
using Windows.Foundation;
using Windows.System;
using Windows.UI.Core;

namespace Codale.App.Controls;

/// <summary>
/// Read-only hex viewer for binary files: offset / hex / text columns with byte and range
/// selection (click, shift-click, drag, keyboard), go-to-offset, hex / text / UTF-16 search,
/// a data inspector, a strings list and several copy formats.
/// </summary>
/// <remarks>
/// Only the rows on screen exist. The dump is a handful of text blocks (one per byte colour,
/// overlaid in a monospace grid) refilled from a small read window on every scroll, and the
/// scrollbar counts rows rather than pixels, so a multi-GB file scrolls as smoothly as a
/// small one. Item containers per row (the old ListView) made huge files lag.
/// </remarks>
public sealed partial class HexViewer : UserControl
{
    private const double RowHeight = 20;
    private const double TextPad = 12;
    private const double ColumnGap = 20;
    private const int MaxCopyBytes = 16 * 1024 * 1024;
    private const int MaxStrings = 20_000;
    private const int MinStringLength = 5;
    private const int ReadWindow = 64 * 1024;

    private static readonly string[] HexPairs = [.. Enumerable.Range(0, 256).Select(i => i.ToString("X2"))];
    private static readonly int[] AutoWidths = [32, 24, 16, 8];

    private HexSource? _source;
    private string? _path;

    /// <summary>Bytes per row chosen in the toolbar; 0 picks the widest that fits.</summary>
    private int _perRowSetting;
    private int _perRow = 16;
    private int _offsetDigits = 8;

    /// <summary>First row on screen, how many rows fit whole, and how many are drawn (one may be cut off).</summary>
    private long _top;
    private int _fullRows = 1;
    private int _drawnRows = 1;

    // Column geometry, recomputed when the row width or file changes.
    private double _xOffset = TextPad;
    private double _xHex;
    private double _xAscii;

    /// <summary>The fixed end of the selection and the end that moves; -1 when nothing is selected.</summary>
    private long _anchor = -1;
    private long _caret = -1;
    private long _hover = -1;

    private bool _dragging;
    private bool _dragAscii;
    private Point _lastPointer;
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer _autoScroll;

    private bool _syncingScroll;
    private CancellationTokenSource? _findCts;

    /// <summary>Recently read bytes around the view; scrolling a few rows does not touch the disk.</summary>
    private long _windowStart = -1;
    private byte[] _window = [];

    private readonly TextBlock _offsetText;
    private readonly TextBlock[] _hexText = new TextBlock[4];
    private readonly TextBlock[] _asciiText = new TextBlock[4];
    private readonly List<Rectangle> _selectionRects = [];
    private readonly Rectangle[] _caretRects = new Rectangle[2];
    private readonly Rectangle[] _hoverRects = new Rectangle[2];

    public HexViewer()
    {
        InitializeComponent();
        MeasureCharWidth();

        _offsetText = DumpBlock();
        for (var k = 0; k < 4; k++)
        {
            _hexText[k] = DumpBlock();
            _asciiText[k] = DumpBlock();
        }

        for (var i = 0; i < 2; i++)
        {
            _hoverRects[i] = OverlayRect(0);
            _caretRects[i] = OverlayRect(2);
        }

        Layer.Children.Add(_offsetText);
        foreach (var block in _hexText.Concat(_asciiText))
        {
            Layer.Children.Add(block);
        }

        _autoScroll = DispatcherQueue.CreateTimer();
        _autoScroll.Interval = TimeSpan.FromMilliseconds(40);
        _autoScroll.Tick += (_, _) => AutoScrollTick();

        BuildInspectorRows();
        ApplyBrushes();
        ActualThemeChanged += (_, _) => ApplyBrushes();
        Unloaded += (_, _) => _autoScroll.Stop();
        StringsList.ItemsSource = _shownStrings;
    }

    private TextBlock DumpBlock()
    {
        var block = new TextBlock { Style = (Style)Resources["DumpText"] };
        Canvas.SetZIndex(block, 1);
        return block;
    }

    private Rectangle OverlayRect(int z)
    {
        var rect = new Rectangle { RadiusX = 2, RadiusY = 2, Visibility = Visibility.Collapsed, IsHitTestVisible = false };
        Canvas.SetZIndex(rect, z);
        Layer.Children.Add(rect);
        return rect;
    }

    private long SelStart => Math.Min(_anchor, _caret);

    private long SelEnd => Math.Max(_anchor, _caret);

    private bool HasSelection => _anchor >= 0;

    private long TotalRows => _source is null ? 0 : (_source.Length + _perRow - 1) / _perRow;

    private long MaxTop => Math.Max(0, TotalRows - _fullRows);

    // ---- open / close -----------------------------------------------------------------------

    /// <summary>Shows <paramref name="path"/>; the previous file's handle and selection are dropped.</summary>
    public void Open(string path)
    {
        Close();

        try
        {
            _source = new HexSource(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            SizeText.Text = ex.Message;
            return;
        }

        _path = path;
        _offsetDigits = Math.Max(8, (_source.Length - 1).ToString("X").Length);
        SizeText.Text = FormatSize(_source.Length);
        TypeText.Text = HexSignatures.Detect(_source.Read(0, 16)) ?? "";
        UpdateLayoutGeometry();
        Render();

        if (_source.Length > 0)
        {
            Select(0, 0, scroll: false);
        }
        else
        {
            RefreshSelectionUi();
        }

        if (StringsToggle.IsChecked == true)
        {
            StartStringsScan();
        }
    }

    /// <summary>Releases the file; called when the tab shows something else or closes.</summary>
    public void Close()
    {
        _findCts?.Cancel();
        _findCts = null;
        StopStringsScan();
        _autoScroll.Stop();
        _source?.Dispose();
        _source = null;
        _path = null;
        _window = [];
        _windowStart = -1;
        _top = 0;
        _anchor = _caret = _hover = -1;
        _dragging = false;
        SizeText.Text = "";
        SelectionText.Text = "";
        TypeText.Text = "";
        FindStatus.Text = "";
        FindProgress.IsActive = false;
        _allStrings.Clear();
        _shownStrings.Clear();
        StringsStatus.Text = "";
        RefreshInspector();
        Render();
    }

    // ---- geometry ---------------------------------------------------------------------------

    /// <summary>All geometry is character arithmetic, so the font's real width is measured once.</summary>
    private static void MeasureCharWidth()
    {
        var probe = new TextBlock
        {
            FontFamily = new FontFamily("Cascadia Mono, Consolas"),
            FontSize = 13,
            Text = new string('0', 64),
        };
        probe.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        HexLayout.CharWidth = probe.DesiredSize.Width / 64;
    }

    private double WidthFor(int perRow)
    {
        var cw = HexLayout.CharWidth;
        return TextPad + _offsetDigits * cw + ColumnGap + (HexLayout.HexColumn(perRow - 1) + 2) * cw + ColumnGap + perRow * cw + TextPad;
    }

    /// <summary>Picks the row width (auto fits the pane) and places the columns and ruler.</summary>
    private void UpdateLayoutGeometry()
    {
        var perRow = _perRowSetting;
        if (perRow == 0)
        {
            var available = Surface.ActualWidth;
            perRow = available <= 0 ? 16 : AutoWidths.FirstOrDefault(n => WidthFor(n) <= available, 8);
        }

        if (perRow != _perRow)
        {
            // Keep the byte at the top of the view in view across the change.
            var topByte = _top * _perRow;
            _perRow = perRow;
            _top = topByte / _perRow;
        }

        var cw = HexLayout.CharWidth;
        _xOffset = TextPad;
        _xHex = _xOffset + _offsetDigits * cw + ColumnGap;
        _xAscii = _xHex + (HexLayout.HexColumn(_perRow - 1) + 2) * cw + ColumnGap;

        Canvas.SetLeft(_offsetText, _xOffset);
        foreach (var block in _hexText)
        {
            Canvas.SetLeft(block, _xHex);
        }

        foreach (var block in _asciiText)
        {
            Canvas.SetLeft(block, _xAscii);
        }

        Canvas.SetLeft(RulerOffset, _xOffset);
        Canvas.SetLeft(RulerHex, _xHex);
        Canvas.SetLeft(RulerAscii, _xAscii);
        RulerHex.Text = BuildRuler();
        UpdateScrollBar();
    }

    private string BuildRuler()
    {
        var sb = new StringBuilder();
        for (var i = 0; i < _perRow; i++)
        {
            sb.Append(HexPairs[i]).Append(' ');
            if (i % HexLayout.GroupSize == HexLayout.GroupSize - 1 && i < _perRow - 1)
            {
                sb.Append(' ');
            }
        }

        return sb.ToString();
    }

    private void OnSurfaceSizeChanged(object sender, SizeChangedEventArgs e)
    {
        var height = Math.Max(0, e.NewSize.Height);
        _fullRows = Math.Max(1, (int)Math.Floor(height / RowHeight));
        _drawnRows = Math.Max(1, (int)Math.Ceiling(height / RowHeight));
        Layer.Clip = new RectangleGeometry { Rect = new Rect(0, 0, e.NewSize.Width, e.NewSize.Height) };
        RulerCanvas.Clip = new RectangleGeometry { Rect = new Rect(0, 0, e.NewSize.Width, 28) };

        UpdateLayoutGeometry();
        _top = Math.Clamp(_top, 0, MaxTop);
        Render();
    }

    private void UpdateScrollBar()
    {
        _syncingScroll = true;
        try
        {
            VScroll.Maximum = MaxTop;
            VScroll.ViewportSize = _fullRows;
            VScroll.LargeChange = Math.Max(1, _fullRows - 1);
            VScroll.Value = Math.Min(_top, MaxTop);
            VScroll.IsEnabled = MaxTop > 0;
        }
        finally
        {
            _syncingScroll = false;
        }
    }

    private void OnScrollValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (_syncingScroll)
        {
            return;
        }

        var row = (long)Math.Round(e.NewValue);
        if (row != _top)
        {
            _top = Math.Clamp(row, 0, MaxTop);
            Render();
        }
    }

    private void ScrollToRow(long row)
    {
        row = Math.Clamp(row, 0, MaxTop);
        if (row == _top)
        {
            return;
        }

        _top = row;
        _syncingScroll = true;
        VScroll.Value = row;
        _syncingScroll = false;
        Render();
    }

    private void ScrollTo(long offset, bool center)
    {
        var row = offset / _perRow;
        if (center)
        {
            ScrollToRow(row - _fullRows / 3);
        }
        else if (row < _top)
        {
            ScrollToRow(row);
        }
        else if (row >= _top + _fullRows)
        {
            ScrollToRow(row - _fullRows + 1);
        }
    }

    // ---- drawing ----------------------------------------------------------------------------

    /// <summary>The bytes for [offset, offset + count), from the read window when it covers them.</summary>
    private byte[] ReadRange(long offset, int count, out int start)
    {
        if (_window.Length == 0 || offset < _windowStart || offset + count > _windowStart + _window.Length)
        {
            // Centre a fresh window on the request so small scrolls either way stay inside it.
            var from = Math.Max(0, offset - (ReadWindow - count) / 2);
            _window = _source!.Read(from, Math.Max(ReadWindow, count));
            _windowStart = from;
        }

        start = (int)(offset - _windowStart);
        return _window;
    }

    private void Render()
    {
        if (_source is null || _source.Length == 0)
        {
            _offsetText.Text = "";
            foreach (var block in _hexText.Concat(_asciiText))
            {
                block.Text = "";
            }

            UpdateHighlights();
            return;
        }

        var rows = (int)Math.Min(_drawnRows, TotalRows - _top);
        var firstByte = _top * _perRow;
        var wanted = (int)Math.Min((long)rows * _perRow, _source.Length - firstByte);
        var data = ReadRange(firstByte, wanted, out var at);
        var available = Math.Min(wanted, Math.Max(0, data.Length - at));

        var offsets = new StringBuilder(rows * (_offsetDigits + 1));
        var hex = new StringBuilder[4];
        var ascii = new StringBuilder[4];
        for (var k = 0; k < 4; k++)
        {
            hex[k] = new StringBuilder(rows * (HexLayout.HexColumn(_perRow - 1) + 4));
            ascii[k] = new StringBuilder(rows * (_perRow + 1));
        }

        var format = "X" + _offsetDigits;
        for (var r = 0; r < rows; r++)
        {
            if (r > 0)
            {
                offsets.Append('\n');
                for (var k = 0; k < 4; k++)
                {
                    hex[k].Append('\n');
                    ascii[k].Append('\n');
                }
            }

            offsets.Append((firstByte + (long)r * _perRow).ToString(format, CultureInfo.InvariantCulture));

            for (var i = 0; i < _perRow; i++)
            {
                var index = r * _perRow + i;
                if (index < available)
                {
                    var b = data[at + index];
                    var cls = (int)HexBytes.Classify(b);
                    var shown = b is >= 0x20 and < 0x7F ? (char)b : '·';
                    for (var k = 0; k < 4; k++)
                    {
                        hex[k].Append(k == cls ? HexPairs[b] : "  ");
                        ascii[k].Append(k == cls ? shown : ' ');
                    }
                }

                // Separators only matter before the next byte; trailing ones are harmless.
                for (var k = 0; k < 4; k++)
                {
                    hex[k].Append(i % HexLayout.GroupSize == HexLayout.GroupSize - 1 ? "  " : " ");
                }
            }
        }

        _offsetText.Text = offsets.ToString();
        for (var k = 0; k < 4; k++)
        {
            _hexText[k].Text = hex[k].ToString();
            _asciiText[k].Text = ascii[k].ToString();
        }

        UpdateHighlights();
    }

    private void UpdateHighlights()
    {
        var used = 0;
        var cw = HexLayout.CharWidth;

        if (_source is not null && HasSelection)
        {
            var lastByte = _source.Length - 1;
            for (var r = 0; r < _drawnRows; r++)
            {
                var rowStart = (_top + r) * _perRow;
                if (rowStart > lastByte)
                {
                    break;
                }

                var rowEnd = Math.Min(rowStart + _perRow - 1, lastByte);
                if (SelEnd < rowStart || SelStart > rowEnd)
                {
                    continue;
                }

                var first = (int)(Math.Max(SelStart, rowStart) - rowStart);
                var last = (int)(Math.Min(SelEnd, rowEnd) - rowStart);
                PlaceHex(SelectionRect(used++), r, first, last);
                PlaceAscii(SelectionRect(used++), r, first, last);
            }
        }

        for (var i = used; i < _selectionRects.Count; i++)
        {
            _selectionRects[i].Visibility = Visibility.Collapsed;
        }

        PlaceMarker(_caretRects, _caret);
        PlaceMarker(_hoverRects, _dragging || _hover == _caret ? -1 : _hover);

        void PlaceMarker(Rectangle[] pair, long offset)
        {
            var row = offset < 0 ? -1 : offset / _perRow - _top;
            if (_source is null || offset < 0 || offset >= _source.Length || row < 0 || row >= _drawnRows)
            {
                pair[0].Visibility = pair[1].Visibility = Visibility.Collapsed;
                return;
            }

            var column = (int)(offset % _perRow);
            PlaceHex(pair[0], (int)row, column, column);
            PlaceAscii(pair[1], (int)row, column, column);
        }

        void PlaceHex(Rectangle rect, int row, int first, int last)
        {
            var left = _xHex + HexLayout.HexColumn(first) * cw - 3;
            var width = (HexLayout.HexColumn(last) + 2 - HexLayout.HexColumn(first)) * cw + 6;
            Place(rect, left, row, width);
        }

        void PlaceAscii(Rectangle rect, int row, int first, int last) =>
            Place(rect, _xAscii + first * cw - 1, row, (last - first + 1) * cw + 2);

        static void Place(Rectangle rect, double left, int row, double width)
        {
            Canvas.SetLeft(rect, left);
            Canvas.SetTop(rect, row * RowHeight + 1);
            rect.Width = Math.Max(0, width);
            rect.Height = RowHeight - 2;
            rect.Visibility = Visibility.Visible;
        }
    }

    private Rectangle SelectionRect(int index)
    {
        while (_selectionRects.Count <= index)
        {
            var rect = OverlayRect(0);
            rect.Fill = _selectionBrush;
            _selectionRects.Add(rect);
        }

        return _selectionRects[index];
    }

    private Brush? _selectionBrush;

    /// <summary>Theme-dependent colours: re-read whenever the theme flips.</summary>
    private void ApplyBrushes()
    {
        var classBrushes = ClassBrushes();
        for (var k = 0; k < 4; k++)
        {
            _hexText[k].Foreground = classBrushes[k];
            _asciiText[k].Foreground = classBrushes[k];
        }

        _offsetText.Foreground = ThemedBrush("TextFillColorTertiaryBrush");

        var accent = ((SolidColorBrush)ThemedBrush("AccentFillColorDefaultBrush")).Color;
        _selectionBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(0x66, accent.R, accent.G, accent.B));
        foreach (var rect in _selectionRects)
        {
            rect.Fill = _selectionBrush;
        }

        foreach (var rect in _caretRects)
        {
            rect.Stroke = new SolidColorBrush(accent);
            rect.StrokeThickness = 1.5;
            rect.Fill = null;
        }

        var hover = ((SolidColorBrush)ThemedBrush("TextFillColorPrimaryBrush")).Color;
        foreach (var rect in _hoverRects)
        {
            rect.Fill = new SolidColorBrush(Windows.UI.Color.FromArgb(0x22, hover.R, hover.G, hover.B));
        }

        BuildLegend();
    }

    private static Brush ThemedBrush(string key) =>
        ChatPaletteTheme.TryGetBrush(key, out var brush) ? brush : new SolidColorBrush(Microsoft.UI.Colors.Gray);

    /// <summary>Zero, printable, control and high bytes: dim, plain, teal and amber.</summary>
    private static Brush[] ClassBrushes() =>
    [
        ThemedBrush("TextFillColorDisabledBrush"),
        ThemedBrush("TextFillColorPrimaryBrush"),
        ThemedBrush("MdHeading3Brush"),
        ThemedBrush("MdCodeBrush"),
    ];

    private void BuildLegend()
    {
        if (Legend is null)
        {
            return;
        }

        Legend.Children.Clear();
        var brushes = ClassBrushes();
        (string Sample, string Meaning)[] entries =
        [
            ("00", "Zero bytes"),
            ("41", "Printable ASCII"),
            ("0A", "Control and whitespace"),
            ("FF", "High bytes (0x80–0xFF)"),
        ];

        for (var k = 0; k < entries.Length; k++)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
            row.Children.Add(new TextBlock
            {
                Text = entries[k].Sample,
                FontFamily = new FontFamily("Cascadia Mono, Consolas"),
                FontSize = 12,
                Foreground = brushes[k],
            });
            row.Children.Add(new TextBlock
            {
                Text = entries[k].Meaning,
                FontSize = 12,
                Foreground = ThemedBrush("TextFillColorSecondaryBrush"),
            });
            Legend.Children.Add(row);
        }
    }

    // ---- selection ----------------------------------------------------------------------

    private void Select(long anchor, long caret, bool scroll)
    {
        if (_source is null || _source.Length == 0)
        {
            return;
        }

        var max = _source.Length - 1;
        _anchor = Math.Clamp(anchor, 0, max);
        _caret = Math.Clamp(caret, 0, max);
        RefreshSelectionUi();

        if (scroll)
        {
            ScrollTo(_caret, center: false);
        }

        // Scrolling already redrew; the highlight still has to follow when it did not move.
        UpdateHighlights();
    }

    private void RefreshSelectionUi()
    {
        if (!HasSelection)
        {
            SelectionText.Text = "";
        }
        else
        {
            var length = SelEnd - SelStart + 1;
            SelectionText.Text = length == 1
                ? $"Offset 0x{SelStart:X} ({SelStart:N0})"
                : $"0x{SelStart:X} – 0x{SelEnd:X} · {length:N0} bytes";
        }

        RefreshInspector();
    }

    // ---- pointer ------------------------------------------------------------------------

    /// <summary>The byte under a point; <paramref name="ascii"/> pins the column a drag started in.</summary>
    private long HitTest(Point point, bool? ascii, out bool inAscii)
    {
        var cw = HexLayout.CharWidth;
        var row = Math.Clamp(_top + (long)Math.Floor(point.Y / RowHeight), 0, Math.Max(0, TotalRows - 1));
        inAscii = ascii ?? point.X >= _xAscii - ColumnGap / 2;

        int column;
        if (inAscii)
        {
            column = Math.Clamp((int)Math.Floor((point.X - _xAscii) / cw), 0, _perRow - 1);
        }
        else if (point.X >= _xHex - ColumnGap / 2 || ascii is not null)
        {
            column = HexLayout.ByteAtHexColumn((int)Math.Floor(Math.Max(0, point.X - _xHex) / cw), _perRow);
        }
        else
        {
            column = 0; // the offset column picks the row's first byte
        }

        return Math.Clamp(row * _perRow + column, 0, Math.Max(0, (_source?.Length ?? 1) - 1));
    }

    private void OnSurfacePointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (_source is null || _source.Length == 0)
        {
            return;
        }

        var point = e.GetCurrentPoint(Surface);
        Focus(FocusState.Pointer);
        var offset = HitTest(point.Position, null, out var inAscii);

        if (point.Properties.IsRightButtonPressed)
        {
            // Right-click inside the selection keeps it for the copy menu; outside, it moves.
            if (!HasSelection || offset < SelStart || offset > SelEnd)
            {
                Select(offset, offset, scroll: false);
            }

            return;
        }

        if (!point.Properties.IsLeftButtonPressed)
        {
            return;
        }

        if (IsKeyDown(VirtualKey.Shift) && HasSelection)
        {
            Select(_anchor, offset, scroll: false);
        }
        else
        {
            Select(offset, offset, scroll: false);
        }

        _dragging = true;
        _dragAscii = inAscii;
        _lastPointer = point.Position;
        Surface.CapturePointer(e.Pointer);
        e.Handled = true;
    }

    private void OnSurfacePointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (_source is null)
        {
            return;
        }

        var position = e.GetCurrentPoint(Surface).Position;
        if (!_dragging)
        {
            var hover = position.X >= _xHex - ColumnGap / 2 && position.Y < (TotalRows - _top) * RowHeight
                ? HitTest(position, null, out _)
                : -1;
            if (hover != _hover)
            {
                _hover = hover;
                UpdateHighlights();
            }

            return;
        }

        _lastPointer = position;
        var outside = position.Y < 0 || position.Y > Surface.ActualHeight;
        if (outside && !_autoScroll.IsRunning)
        {
            _autoScroll.Start();
        }
        else if (!outside)
        {
            _autoScroll.Stop();
        }

        ExtendDragTo(position);
    }

    private void ExtendDragTo(Point position)
    {
        var clamped = new Point(position.X, Math.Clamp(position.Y, 0, Math.Max(0, Surface.ActualHeight - 1)));
        var offset = HitTest(clamped, _dragAscii, out _);
        if (offset != _caret)
        {
            Select(_anchor, offset, scroll: false);
        }
    }

    /// <summary>Dragging past the top or bottom keeps scrolling, faster the further out the pointer is.</summary>
    private void AutoScrollTick()
    {
        if (!_dragging)
        {
            _autoScroll.Stop();
            return;
        }

        var y = _lastPointer.Y;
        var distance = y < 0 ? y : y - Surface.ActualHeight;
        if (distance == 0)
        {
            return;
        }

        var step = Math.Sign(distance) * Math.Max(1, (long)(Math.Abs(distance) / RowHeight) * 2);
        ScrollToRow(_top + step);
        ExtendDragTo(_lastPointer);
    }

    private void OnSurfacePointerReleased(object sender, PointerRoutedEventArgs e)
    {
        _dragging = false;
        _autoScroll.Stop();
        Surface.ReleasePointerCapture(e.Pointer);
    }

    private void OnSurfacePointerCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        _dragging = false;
        _autoScroll.Stop();
    }

    private void OnSurfacePointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (_hover >= 0)
        {
            _hover = -1;
            UpdateHighlights();
        }
    }

    private double _wheelRemainder;

    private void OnSurfacePointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        var properties = e.GetCurrentPoint(Surface).Properties;
        if (properties.IsHorizontalMouseWheel)
        {
            return;
        }

        // Three rows per notch; touchpads send small deltas, which add up.
        _wheelRemainder += -properties.MouseWheelDelta / 120.0 * 3;
        var rows = (long)Math.Truncate(_wheelRemainder);
        _wheelRemainder -= rows;
        if (rows != 0)
        {
            ScrollToRow(_top + rows);
        }

        e.Handled = true;
    }

    // ---- keyboard -----------------------------------------------------------------------

    private static bool IsKeyDown(VirtualKey key) =>
        InputKeyboardSource.GetKeyStateForCurrentThread(key).HasFlag(CoreVirtualKeyStates.Down);

    private void OnViewerKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (_source is null || e.OriginalSource is TextBox or ComboBox or ComboBoxItem or ListViewItem)
        {
            return;
        }

        var ctrl = IsKeyDown(VirtualKey.Control);
        var shift = IsKeyDown(VirtualKey.Shift);
        var page = (long)_perRow * Math.Max(1, _fullRows - 1);
        long? target = e.Key switch
        {
            VirtualKey.Left => _caret - 1,
            VirtualKey.Right => _caret + 1,
            VirtualKey.Up => _caret - _perRow,
            VirtualKey.Down => _caret + _perRow,
            VirtualKey.PageUp => _caret - page,
            VirtualKey.PageDown => _caret + page,
            VirtualKey.Home => ctrl ? 0 : _caret - _caret % _perRow,
            VirtualKey.End => ctrl ? _source.Length - 1 : _caret - _caret % _perRow + _perRow - 1,
            _ => null,
        };

        if (target is { } next && HasSelection)
        {
            Select(shift ? _anchor : next, next, scroll: true);
            e.Handled = true;
            return;
        }

        switch (e.Key)
        {
            case VirtualKey.A when ctrl && _source.Length > 0:
                Select(0, _source.Length - 1, scroll: false);
                break;
            case VirtualKey.C when ctrl:
                CopySelection(CopyFormat.Hex);
                break;
            case VirtualKey.G when ctrl:
                GoToBox.Focus(FocusState.Keyboard);
                GoToBox.SelectAll();
                break;
            case VirtualKey.F when ctrl:
                FindBox.Focus(FocusState.Keyboard);
                FindBox.SelectAll();
                break;
            case VirtualKey.F3:
                _ = FindAsync(forward: !shift);
                break;
            default:
                return;
        }

        e.Handled = true;
    }

    // ---- go to ---------------------------------------------------------------------------

    private void OnGoToClick(object sender, RoutedEventArgs e) => GoTo();

    private void OnGoToKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter)
        {
            GoTo();
            e.Handled = true;
        }
    }

    private void GoTo()
    {
        if (_source is null || _source.Length == 0)
        {
            return;
        }

        if (!TryParseOffset(GoToBox.Text, out var offset, out var relative))
        {
            FindStatus.Text = "Not an offset. Use 0x1F0, 1F0h or 496; prefix + or - to move from the selection.";
            return;
        }

        var target = relative ? (HasSelection ? SelStart : 0) + offset : offset;
        target = Math.Clamp(target, 0, _source.Length - 1);
        FindStatus.Text = "";
        JumpTo(target, target);
        Focus(FocusState.Programmatic);
    }

    /// <summary>Selects a range and scrolls it into the upper part of the view.</summary>
    private void JumpTo(long start, long end)
    {
        ScrollTo(start, center: true);
        Select(start, end, scroll: false);
    }

    private static bool TryParseOffset(string text, out long value, out bool relative)
    {
        value = 0;
        text = text.Trim().Replace("_", "").Replace(",", "");
        relative = text.StartsWith('+') || text.StartsWith('-');
        var sign = 1L;

        if (relative)
        {
            sign = text[0] == '-' ? -1 : 1;
            text = text[1..].Trim();
        }

        var hex = text.StartsWith("0x", StringComparison.OrdinalIgnoreCase);
        if (hex)
        {
            text = text[2..];
        }
        else if (text.EndsWith('h') || text.EndsWith('H'))
        {
            hex = true;
            text = text[..^1];
        }
        else if (text.Any(char.IsAsciiHexDigitLower) || text.Any(char.IsAsciiHexDigitUpper))
        {
            hex = text.All(char.IsAsciiHexDigit); // "1F0" with no prefix: only letters can mean hex
        }

        var ok = long.TryParse(text, hex ? NumberStyles.AllowHexSpecifier : NumberStyles.None, CultureInfo.InvariantCulture, out var parsed);
        value = parsed * sign;
        return ok;
    }

    // ---- find ----------------------------------------------------------------------------

    private void OnFindKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter)
        {
            _ = FindAsync(forward: !IsKeyDown(VirtualKey.Shift));
            e.Handled = true;
        }
    }

    private void OnFindNextClick(object sender, RoutedEventArgs e) => _ = FindAsync(forward: true);

    private void OnFindPreviousClick(object sender, RoutedEventArgs e) => _ = FindAsync(forward: false);

    private void OnFindModeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (MatchCase is null)
        {
            return; // fired while the XAML is still loading
        }

        MatchCase.IsEnabled = FindMode.SelectedIndex != 0;
        FindBox.PlaceholderText = FindMode.SelectedIndex == 0 ? "Find  DE AD BE EF" : "Find text";

        // A new mode invalidates the old status; re-run the search so the switch visibly does something.
        FindStatus.Text = "";
        if (_source is not null && FindBox.Text.Length > 0)
        {
            _ = FindAsync(forward: true, includeSelection: true);
        }
    }

    private byte[]? BuildPattern()
    {
        var text = FindBox.Text;
        if (text.Length == 0)
        {
            return null;
        }

        switch (FindMode.SelectedIndex)
        {
            case 0:
                var bytes = HexSearch.ParseHex(text);
                if (bytes is null)
                {
                    FindStatus.Text = "Enter whole hex bytes, e.g. DE AD BE EF.";
                }

                return bytes;
            case 1:
                return Encoding.UTF8.GetBytes(text);
            default:
                return Encoding.Unicode.GetBytes(text);
        }
    }

    private async Task FindAsync(bool forward, bool includeSelection = false)
    {
        if (_source is not { } source || BuildPattern() is not { } pattern)
        {
            return;
        }

        _findCts?.Cancel();
        var cts = _findCts = new CancellationTokenSource();
        var ignoreCase = FindMode.SelectedIndex != 0 && MatchCase.IsChecked != true;
        var from = HasSelection ? SelStart - (includeSelection ? 1 : 0) : (forward ? -1 : source.Length);

        FindProgress.IsActive = true;
        FindProgress.Visibility = Visibility.Visible;
        FindStatus.Text = "Searching…";

        try
        {
            var hit = await Task.Run(() => HexSearch.Find(source, pattern, from, forward, ignoreCase, cts.Token), cts.Token);
            if (cts.IsCancellationRequested || source != _source)
            {
                return;
            }

            if (hit < 0)
            {
                FindStatus.Text = "No match.";
                return;
            }

            JumpTo(hit, hit + pattern.Length - 1);
            FindStatus.Text = $"Match at 0x{hit:X}";
        }
        catch (OperationCanceledException)
        {
            // A newer search or a new file superseded this one.
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ObjectDisposedException)
        {
            if (source == _source)
            {
                FindStatus.Text = ex.Message;
            }
        }
        finally
        {
            if (_findCts == cts)
            {
                FindProgress.IsActive = false;
                FindProgress.Visibility = Visibility.Collapsed;
            }
        }
    }

    // ---- layout toolbar -------------------------------------------------------------------

    private void OnRowWidthChanged(object sender, SelectionChangedEventArgs e)
    {
        if (RowWidth.SelectedItem is not ComboBoxItem { Tag: string tag } || !int.TryParse(tag, out var width) || Layer is null)
        {
            return;
        }

        _perRowSetting = width;
        UpdateLayoutGeometry();
        _top = Math.Clamp(_top, 0, MaxTop);
        if (HasSelection)
        {
            ScrollTo(_caret, center: false);
        }

        Render();
    }

    // ---- side panel -------------------------------------------------------------------------

    private void OnInspectorToggleClick(object sender, RoutedEventArgs e)
    {
        if (InspectorToggle.IsChecked == true)
        {
            StringsToggle.IsChecked = false;
        }

        UpdateSidePanel();
    }

    private void OnStringsToggleClick(object sender, RoutedEventArgs e)
    {
        if (StringsToggle.IsChecked == true)
        {
            InspectorToggle.IsChecked = false;
            if (_source is not null && _stringsCts is null && _allStrings.Count == 0)
            {
                StartStringsScan();
            }
        }

        UpdateSidePanel();
    }

    private void UpdateSidePanel()
    {
        var inspector = InspectorToggle.IsChecked == true;
        var strings = StringsToggle.IsChecked == true;
        InspectorPanel.Visibility = inspector ? Visibility.Visible : Visibility.Collapsed;
        StringsPanel.Visibility = strings ? Visibility.Visible : Visibility.Collapsed;
        SidePanel.Visibility = inspector || strings ? Visibility.Visible : Visibility.Collapsed;
    }

    // ---- strings ----------------------------------------------------------------------------

    private readonly List<HexString> _allStrings = [];
    private ObservableCollection<HexString> _shownStrings = [];
    private CancellationTokenSource? _stringsCts;

    private void StartStringsScan()
    {
        if (_source is not { } source)
        {
            return;
        }

        StopStringsScan();
        _allStrings.Clear();
        _shownStrings.Clear();
        var cts = _stringsCts = new CancellationTokenSource();
        var queue = DispatcherQueue;
        StringsProgress.IsActive = true;
        StringsProgress.Visibility = Visibility.Visible;
        StringsStatus.Text = "Scanning…";

        _ = Task.Run(() =>
        {
            try
            {
                var found = HexStrings.Scan(source, MinStringLength, MaxStrings, batch => queue.TryEnqueue(() =>
                {
                    if (_stringsCts != cts)
                    {
                        return;
                    }

                    _allStrings.AddRange(batch);
                    var filter = StringsFilter.Text;
                    foreach (var item in batch)
                    {
                        if (Matches(item, filter))
                        {
                            _shownStrings.Add(item);
                        }
                    }

                    StringsStatus.Text = $"Scanning…  {_allStrings.Count:N0} found";
                }), cts.Token);

                queue.TryEnqueue(() =>
                {
                    if (_stringsCts != cts)
                    {
                        return;
                    }

                    _stringsCts = null;
                    StringsProgress.IsActive = false;
                    StringsProgress.Visibility = Visibility.Collapsed;
                    StringsStatus.Text = found >= MaxStrings
                        ? $"First {MaxStrings:N0} strings of {MinStringLength}+ characters"
                        : $"{found:N0} strings of {MinStringLength}+ characters";
                });
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or IOException or UnauthorizedAccessException)
            {
                // Closed or superseded: the next file starts its own scan.
            }
        });
    }

    private void StopStringsScan()
    {
        _stringsCts?.Cancel();
        _stringsCts = null;
        if (StringsProgress is not null)
        {
            StringsProgress.IsActive = false;
            StringsProgress.Visibility = Visibility.Collapsed;
        }
    }

    private static bool Matches(HexString item, string filter) =>
        filter.Length == 0 || item.Text.Contains(filter, StringComparison.OrdinalIgnoreCase);

    private void OnStringsFilterChanged(object sender, TextChangedEventArgs e)
    {
        var filter = StringsFilter.Text;
        _shownStrings = new ObservableCollection<HexString>(_allStrings.Where(s => Matches(s, filter)));
        StringsList.ItemsSource = _shownStrings;
    }

    private void OnStringClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is HexString item && _source is not null)
        {
            JumpTo(item.Offset, item.Offset + Math.Max(1, item.ByteLength) - 1);
        }
    }

    // ---- inspector -------------------------------------------------------------------------

    private readonly Dictionary<string, TextBlock> _inspector = [];

    private static readonly string[] InspectorLabels =
    [
        "Binary", "Int8", "UInt8", "Int16", "UInt16", "Int32", "UInt32", "Int64", "UInt64",
        "Float32", "Float64", "Unix time", "FILETIME", "UTF-8",
    ];

    private void BuildInspectorRows()
    {
        for (var i = 0; i < InspectorLabels.Length; i++)
        {
            InspectorGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            var label = new TextBlock
            {
                Text = InspectorLabels[i],
                FontSize = 12,
                Foreground = ThemedBrush("TextFillColorSecondaryBrush"),
            };
            var value = new TextBlock
            {
                FontFamily = new FontFamily("Cascadia Mono, Consolas"),
                FontSize = 12,
                IsTextSelectionEnabled = true,
                TextWrapping = TextWrapping.Wrap,
            };

            Grid.SetRow(label, i);
            Grid.SetRow(value, i);
            Grid.SetColumn(value, 1);
            InspectorGrid.Children.Add(label);
            InspectorGrid.Children.Add(value);
            _inspector[InspectorLabels[i]] = value;
        }

        InspectorGrid.Visibility = Visibility.Collapsed;
    }

    private void OnEndianChanged(object sender, SelectionChangedEventArgs e) => RefreshInspector();

    private void RefreshInspector()
    {
        if (InspectorGrid is null || _inspector.Count == 0)
        {
            return;
        }

        if (_source is null || !HasSelection)
        {
            InspectorGrid.Visibility = Visibility.Collapsed;
            InspectorHint.Visibility = Visibility.Visible;
            return;
        }

        var data = _source.Read(SelStart, 64);
        if (data.Length == 0)
        {
            return; // the file shrank under the selection
        }

        InspectorHint.Visibility = Visibility.Collapsed;
        InspectorGrid.Visibility = Visibility.Visible;
        var big = EndianBox?.SelectedIndex == 1;

        void Set(string label, string? text) => _inspector[label].Text = text ?? "–";

        string? Need(int n, Func<ReadOnlySpan<byte>, string?> read) => data.Length >= n ? read(data) : null;

        Set("Binary", Convert.ToString(data[0], 2).PadLeft(8, '0'));
        Set("Int8", ((sbyte)data[0]).ToString(CultureInfo.CurrentCulture));
        Set("UInt8", data[0].ToString(CultureInfo.CurrentCulture));
        Set("Int16", Need(2, d => (big ? BinaryPrimitives.ReadInt16BigEndian(d) : BinaryPrimitives.ReadInt16LittleEndian(d)).ToString("N0")));
        Set("UInt16", Need(2, d => (big ? BinaryPrimitives.ReadUInt16BigEndian(d) : BinaryPrimitives.ReadUInt16LittleEndian(d)).ToString("N0")));
        Set("Int32", Need(4, d => (big ? BinaryPrimitives.ReadInt32BigEndian(d) : BinaryPrimitives.ReadInt32LittleEndian(d)).ToString("N0")));
        Set("UInt32", Need(4, d => (big ? BinaryPrimitives.ReadUInt32BigEndian(d) : BinaryPrimitives.ReadUInt32LittleEndian(d)).ToString("N0")));
        Set("Int64", Need(8, d => (big ? BinaryPrimitives.ReadInt64BigEndian(d) : BinaryPrimitives.ReadInt64LittleEndian(d)).ToString("N0")));
        Set("UInt64", Need(8, d => (big ? BinaryPrimitives.ReadUInt64BigEndian(d) : BinaryPrimitives.ReadUInt64LittleEndian(d)).ToString("N0")));
        Set("Float32", Need(4, d => (big ? BinaryPrimitives.ReadSingleBigEndian(d) : BinaryPrimitives.ReadSingleLittleEndian(d)).ToString("G9", CultureInfo.InvariantCulture)));
        Set("Float64", Need(8, d => (big ? BinaryPrimitives.ReadDoubleBigEndian(d) : BinaryPrimitives.ReadDoubleLittleEndian(d)).ToString("G17", CultureInfo.InvariantCulture)));
        Set("Unix time", Need(4, d => FormatUnix(big ? BinaryPrimitives.ReadUInt32BigEndian(d) : BinaryPrimitives.ReadUInt32LittleEndian(d))));
        Set("FILETIME", Need(8, d => FormatFileTime(big ? BinaryPrimitives.ReadInt64BigEndian(d) : BinaryPrimitives.ReadInt64LittleEndian(d))));

        var utf8Length = (int)Math.Min(data.Length, Math.Min(32, SelEnd - SelStart + 1));
        var decoded = Encoding.UTF8.GetString(data, 0, utf8Length);
        Set("UTF-8", string.Concat(decoded.Select(c => char.IsControl(c) ? '·' : c)));
    }

    private static string? FormatUnix(uint seconds) =>
        seconds == 0 ? null : DateTimeOffset.FromUnixTimeSeconds(seconds).ToString("yyyy-MM-dd HH:mm:ss 'UTC'", CultureInfo.InvariantCulture);

    private static string? FormatFileTime(long ticks) =>
        ticks is <= 0 or > 2650467743999999999
            ? null
            : DateTime.FromFileTimeUtc(ticks).ToString("yyyy-MM-dd HH:mm:ss 'UTC'", CultureInfo.InvariantCulture);

    // ---- copy -------------------------------------------------------------------------------

    private enum CopyFormat
    {
        Hex,
        Ascii,
        CArray,
        Base64,
    }

    private void OnCopyHexClick(object sender, RoutedEventArgs e) => CopySelection(CopyFormat.Hex);

    private void OnCopyAsciiClick(object sender, RoutedEventArgs e) => CopySelection(CopyFormat.Ascii);

    private void OnCopyCArrayClick(object sender, RoutedEventArgs e) => CopySelection(CopyFormat.CArray);

    private void OnCopyBase64Click(object sender, RoutedEventArgs e) => CopySelection(CopyFormat.Base64);

    private void OnCopyOffsetClick(object sender, RoutedEventArgs e)
    {
        if (HasSelection)
        {
            SetClipboard($"0x{SelStart:X}");
        }
    }

    private void CopySelection(CopyFormat format)
    {
        if (_source is null || !HasSelection)
        {
            return;
        }

        var length = SelEnd - SelStart + 1;
        if (length > MaxCopyBytes)
        {
            FindStatus.Text = $"Selection is too large to copy ({length / 1024 / 1024} MB); limit is {MaxCopyBytes / 1024 / 1024} MB.";
            return;
        }

        var data = _source.Read(SelStart, (int)length);
        var text = format switch
        {
            CopyFormat.Hex => string.Join(' ', data.Select(b => HexPairs[b])),
            CopyFormat.Ascii => new string([.. data.Select(b => b is >= 0x20 and < 0x7F ? (char)b : '.')]),
            CopyFormat.Base64 => Convert.ToBase64String(data),
            _ => ToCArray(data),
        };

        SetClipboard(text);
        FindStatus.Text = $"Copied {data.Length:N0} byte{(data.Length == 1 ? "" : "s")}.";
    }

    private static string ToCArray(byte[] data)
    {
        var sb = new StringBuilder("unsigned char data[] = {");
        for (var i = 0; i < data.Length; i++)
        {
            sb.Append(i % 12 == 0 ? "\n    " : " ");
            sb.Append("0x").Append(HexPairs[data[i]]);
            if (i < data.Length - 1)
            {
                sb.Append(',');
            }
        }

        return sb.Append("\n};").ToString();
    }

    private static void SetClipboard(string text)
    {
        var package = new DataPackage();
        package.SetText(text);
        Clipboard.SetContent(package);
    }

    // ---- misc ---------------------------------------------------------------------------------

    private void OnOpenExternallyClick(object sender, RoutedEventArgs e)
    {
        if (_path is null)
        {
            return;
        }

        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(_path) { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException)
        {
            FindStatus.Text = ex.Message;
        }
    }

    private static string FormatSize(long bytes) => bytes switch
    {
        < 1024 => $"{bytes:N0} bytes",
        < 1024 * 1024 => $"{bytes / 1024.0:0.#} KB ({bytes:N0} bytes)",
        < 1024L * 1024 * 1024 => $"{bytes / 1024.0 / 1024.0:0.#} MB ({bytes:N0} bytes)",
        _ => $"{bytes / 1024.0 / 1024.0 / 1024.0:0.##} GB ({bytes:N0} bytes)",
    };
}
