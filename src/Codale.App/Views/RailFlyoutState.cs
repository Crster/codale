using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;

namespace Codale.App.Views;

/// <summary>
/// What a session rail button looks like while its detail flyout is open: it keeps the hover
/// fill, so the flyout visibly belongs to it, and loses its tooltip, which would otherwise
/// cover the flyout. Both are put back when the flyout closes.
/// </summary>
internal sealed class RailFlyoutState
{
    private readonly Dictionary<FlyoutBase, (FrameworkElement Anchor, object? ToolTip)> _open = [];

    public void Opening(object sender)
    {
        if (sender is not FlyoutBase { Target: { } anchor } flyout || _open.ContainsKey(flyout))
        {
            return;
        }

        var content = ToolTipService.GetToolTip(anchor);
        if (content is ToolTip tip)
        {
            tip.IsOpen = false;
        }

        if (content is not null)
        {
            ToolTipService.SetToolTip(anchor, null);
        }

        _open[flyout] = (anchor, content);

        if (anchor is Control control &&
            Application.Current.Resources.TryGetValue("ShellSelectedBrush", out var brush) && brush is Brush fill)
        {
            control.Background = fill;
        }
    }

    public void Closed(object sender)
    {
        if (sender is not FlyoutBase flyout || !_open.Remove(flyout, out var state))
        {
            return;
        }

        if (state.ToolTip is not null)
        {
            ToolTipService.SetToolTip(state.Anchor, state.ToolTip);
        }

        (state.Anchor as Control)?.ClearValue(Control.BackgroundProperty);
    }
}
