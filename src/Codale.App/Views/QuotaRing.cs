using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;

using Path = Microsoft.UI.Xaml.Shapes.Path;

using Windows.Foundation;

namespace Codale.App.Views;

/// <summary>
/// A small determinate ring with the percentage inside and a short caption beside it ("5h", "week").
/// Drawn with a path, not a ProgressRing: the native determinate ring can lose its position (see DeterminateRingSync).
/// The arc takes the session panel's usage colours (caution from 75%, critical from 90%), so a window close to
/// running out stands out the same way everywhere.
/// </summary>
public sealed partial class QuotaRing : StackPanel
{
    private const double Size = 26;
    private const double Stroke = 3;

    private static readonly UsageToBrushConverter Colours = new();

    private readonly Path _arc = new() { StrokeThickness = Stroke, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round };
    private readonly TextBlock _percent = new()
    {
        FontSize = 8.5,
        FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
        HorizontalAlignment = HorizontalAlignment.Center,
        VerticalAlignment = VerticalAlignment.Center,
    };
    private readonly TextBlock _caption = new() { FontSize = 10.5, VerticalAlignment = VerticalAlignment.Center };

    public QuotaRing()
    {
        Orientation = Orientation.Horizontal;
        Spacing = 4;
        VerticalAlignment = VerticalAlignment.Center;

        var track = new Ellipse { Width = Size, Height = Size, StrokeThickness = Stroke };
        track.Stroke = (Brush)Application.Current.Resources["SubtleFillColorSecondaryBrush"];
        _caption.Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"];

        var ring = new Grid { Width = Size, Height = Size };
        ring.Children.Add(track);
        ring.Children.Add(_arc);
        ring.Children.Add(_percent);
        Children.Add(ring);
        Children.Add(_caption);
        ShowCaption("");
        Redraw();
    }

    /// <summary>How much is used, 0 to 100.</summary>
    public double Value
    {
        get => (double)GetValue(ValueProperty);
        set => SetValue(ValueProperty, value);
    }

    public static readonly DependencyProperty ValueProperty = DependencyProperty.Register(
        nameof(Value), typeof(double), typeof(QuotaRing), new PropertyMetadata(0d, (d, _) => ((QuotaRing)d).Redraw()));

    /// <summary>The window it measures, beside the ring.</summary>
    public string Caption
    {
        get => (string)GetValue(CaptionProperty);
        set => SetValue(CaptionProperty, value);
    }

    public static readonly DependencyProperty CaptionProperty = DependencyProperty.Register(
        nameof(Caption), typeof(string), typeof(QuotaRing), new PropertyMetadata("", (d, e) => ((QuotaRing)d).ShowCaption(e.NewValue as string)));

    private void ShowCaption(string? caption)
    {
        _caption.Text = caption ?? "";
        _caption.Visibility = string.IsNullOrEmpty(caption) ? Visibility.Collapsed : Visibility.Visible;
    }

    private void Redraw()
    {
        var value = Math.Clamp(double.IsFinite(Value) ? Value : 0, 0, 100);
        _percent.Text = $"{value:0}";
        _arc.Stroke = (Brush)Colours.Convert(value, typeof(Brush), null!, "");

        var radius = (Size - Stroke) / 2;
        var centre = Size / 2;
        if (value <= 0)
        {
            _arc.Data = null;
            return;
        }

        // A full circle cannot be one arc segment: stop a hair short of it.
        var sweep = Math.Min(value / 100, 0.9999) * 2 * Math.PI;
        var end = new Point(centre + radius * Math.Sin(sweep), centre - radius * Math.Cos(sweep));
        var figure = new PathFigure { StartPoint = new Point(centre, centre - radius), IsClosed = false };
        figure.Segments.Add(new ArcSegment
        {
            Point = end,
            Size = new Size(radius, radius),
            IsLargeArc = sweep > Math.PI,
            SweepDirection = SweepDirection.Clockwise,
        });
        var geometry = new PathGeometry();
        geometry.Figures.Add(figure);
        _arc.Data = geometry;
    }
}
