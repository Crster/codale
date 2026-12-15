using Codale.App.Services;
using Codale.Core.Text;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Codale.App.Views;

/// <summary>Shows and applies word completions and spelling corrections in a prompt editor.</summary>
internal sealed class PromptPrediction(PromptEditor editor, StackPanel panel, TextBlock label, Func<bool> isBlocked)
{
    private ComposerPrediction? _prediction;
    private (string Text, int Caret) _shownAt;
    private string? _dismissedPrediction;
    private int _request;

    public ComposerPredictor? Predictor
    {
        get;
        set
        {
            Hide();
            _dismissedPrediction = null;
            field = value;
        }
    }

    public void Update(Action? feedContext = null)
    {
        var request = ++_request;
        if (Predictor is not { } predictor || !CanPredict(out var text, out var caret))
        {
            Hide();
            return;
        }

        feedContext?.Invoke();
        if (_prediction is { IsCorrection: false } shown &&
            PromptWords.Before(text, caret) is { } word && word.Start == shown.Start &&
            word.Length < shown.Replacement.Length &&
            shown.Replacement.StartsWith(word.Text, StringComparison.Ordinal))
        {
            Show(shown with { Length = word.Length }, text, caret);
        }
        else
        {
            Clear();
        }

        predictor.Request(text, caret, prediction => editor.Box.DispatcherQueue.TryEnqueue(() =>
        {
            if (request != _request || !CanPredict(out var currentText, out var currentCaret) ||
                currentText != text || currentCaret != caret)
            {
                return;
            }

            if (prediction is null || DismissKey(prediction) == _dismissedPrediction)
                Clear();
            else
                Show(prediction, text, caret);
        }));
    }

    public bool TryDismiss()
    {
        if (_prediction is not { } shown) return false;
        _dismissedPrediction = DismissKey(shown);
        Hide();
        return true;
    }

    public bool TryAccept(Action<ComposerCompletion.Edit> apply)
    {
        if (_prediction is not { } prediction || !CanPredict(out var text, out var caret) ||
            _shownAt != (text, caret))
        {
            return false;
        }

        Hide();
        var updated = text[..prediction.Start] + prediction.Replacement + text[prediction.End..];
        apply(new ComposerCompletion.Edit(updated, caret + prediction.Replacement.Length - prediction.Length));
        return true;
    }

    public void Hide()
    {
        _request++;
        Clear();
    }

    private void Clear()
    {
        _prediction = null;
        _shownAt = default;
        panel.Visibility = Visibility.Collapsed;
    }

    private static string DismissKey(ComposerPrediction prediction) =>
        $"{prediction.Start}:{prediction.Length}:{prediction.Replacement}";

    private bool CanPredict(out string text, out int caret)
    {
        text = "";
        caret = 0;
        if (!editor.IsEnabled || editor.FocusState == FocusState.Unfocused || isBlocked() || editor.SelectionLength != 0)
            return false;

        text = editor.Text;
        caret = editor.SelectionStart;
        return caret == text.Length || text[caret] is '\r' or '\n';
    }

    private void Show(ComposerPrediction prediction, string text, int caret)
    {
        _prediction = prediction;
        _shownAt = (text, caret);
        label.Text = prediction.IsCorrection ? "→ " + prediction.Replacement : prediction.Replacement[prediction.Length..];
        PlacePrediction();
    }

    /// <summary>The box's own scroller: when it scrolls, the caret moves under the ghost.</summary>
    private ScrollViewer? _draftScroll;

    /// <summary>
    /// Puts the ghost at the caret. It runs again whenever the box grows, shrinks or scrolls:
    /// a prediction placed while the text was still wrapping onto a new line, before the box
    /// had grown to show it, stayed where the caret had been.
    /// </summary>
    private void PlacePrediction()
    {
        if (_prediction is not { } prediction)
        {
            return;
        }

        HookDraftLayout();
        editor.Box.Document.Selection.GetRect(Microsoft.UI.Text.PointOptions.ClientCoordinates, out var rect, out _);
        rect.Y = DrawnY(rect.Y);
        var padding = editor.Box.Padding;
        var textWidth = editor.Box.ActualWidth - padding.Left - padding.Right;
        var viewport = editor.Box.ActualHeight - padding.Top - padding.Bottom;

        // Scrolled out of view: nothing to sit next to.
        if (rect.Y < -1 || rect.Y > viewport)
        {
            panel.Visibility = Visibility.Collapsed;
            return;
        }

        label.MaxWidth = double.PositiveInfinity;
        panel.Measure(new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
        var panelWidth = panel.DesiredSize.Width;

        // After the caret, or - when the ghost can't fit before the right edge - at the start
        // of the next line, where the text itself would wrap to.
        var x = rect.X + (prediction.IsCorrection ? 6 : 1);
        var y = rect.Y;
        if (x + panelWidth > textWidth && x > textWidth / 2 && rect.Height > 0)
        {
            x = 0;
            y += rect.Height;
        }

        label.MaxWidth = Math.Max(40, textWidth - x - 48);
        Canvas.SetLeft(panel, padding.Left + x);
        Canvas.SetTop(panel, padding.Top + y);
        panel.Visibility = Visibility.Visible;
    }

    /// <summary>
    /// The document's reported line tops run a little ahead of the lines it draws - about a
    /// pixel a line - so a ghost right on line one sat visibly low by line four. The text's
    /// drawn height (the scroller's extent) over its reported height gives the true pitch;
    /// when they agree this changes nothing.
    /// </summary>
    private double DrawnY(double reportedY)
    {
        if (_draftScroll is not { ExtentHeight: > 0 } scroll)
        {
            return reportedY;
        }

        var document = editor.Box.Document;
        document.GetRange(0, 0).GetRect(Microsoft.UI.Text.PointOptions.ClientCoordinates, out var first, out _);
        var end = document.GetRange(0, 0);
        end.EndOf(Microsoft.UI.Text.TextRangeUnit.Story, false);
        end.GetRect(Microsoft.UI.Text.PointOptions.ClientCoordinates, out var last, out _);

        var reported = last.Y + last.Height - first.Y;
        var ratio = reported > 0 ? scroll.ExtentHeight / reported : 1;

        // One line, or a reading far from a small rounding drift: trust the document.
        if (last.Y - first.Y < 1 || ratio is < 0.85 or > 1.15)
        {
            return reportedY;
        }

        // Measured from the first line's drawn top, which sits a scroll offset above the view.
        return -scroll.VerticalOffset + (reportedY - first.Y) * ratio;
    }

    private void HookDraftLayout()
    {
        if (_draftScroll is not null)
        {
            return;
        }

        _draftScroll = FindDescendant<ScrollViewer>(editor.Box);
        if (_draftScroll is null)
        {
            return;
        }

        _draftScroll.ViewChanged += (_, _) => PlacePrediction();
        editor.Box.SizeChanged += (_, _) => PlacePrediction();
    }

    private static T? FindDescendant<T>(DependencyObject root) where T : DependencyObject
    {
        for (var i = 0; i < Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChild(root, i);
            if (child is T found)
            {
                return found;
            }

            if (FindDescendant<T>(child) is { } deeper)
            {
                return deeper;
            }
        }

        return null;
    }

}
