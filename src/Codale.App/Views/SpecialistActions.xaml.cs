using Codale.App.ViewModels;

using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;

using Windows.System;
using Windows.UI.Core;

namespace Codale.App.Views;

public sealed partial class SpecialistActions : UserControl
{
    public SpecialistActions() => InitializeComponent();

    private void OnReviseClick(object sender, RoutedEventArgs e)
    {
        if (DataContext is not SpecialistItem specialist) return;

        specialist.BeginReviseCommand.Execute(null);
        DispatcherQueue.TryEnqueue(() => InputBox.Focus(FocusState.Programmatic));
    }

    private void OnInputKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (DataContext is not SpecialistItem specialist) return;

        if (e.Key == VirtualKey.Escape && specialist.IsRevising)
        {
            e.Handled = true;
            specialist.CancelReviseCommand.Execute(null);
            return;
        }

        if (e.Key == VirtualKey.Enter && !InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift)
            .HasFlag(CoreVirtualKeyStates.Down) && specialist.CanSend && specialist.SendInputCommand.CanExecute(null))
        {
            e.Handled = true;
            specialist.SendInputCommand.Execute(null);
        }
    }
}
