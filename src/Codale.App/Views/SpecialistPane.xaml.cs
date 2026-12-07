using Codale.App.ViewModels;
using Codale.App.Services;
using System.Collections.Specialized;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Codale.App.Views;

/// <summary>A specialist conversation occupying the existing plan/document preview column.</summary>
public sealed partial class SpecialistPane : UserControl
{
    private bool _followEnd = true;

    public SpecialistPane(SpecialistItem specialist)
    {
        InitializeComponent();
        DataContext = specialist;
        // Questions and plan actions may take most of the pane; the conversation above
        // keeps the rest and scrolls.
        SizeChanged += (_, e) => Actions.MaxHeight = Math.Max(200, e.NewSize.Height * 0.7);
        Loaded += (_, _) =>
        {
            specialist.Messages.CollectionChanged += OnMessagesChanged;
            FollowEnd();
        };
        Unloaded += (_, _) =>
        {
            specialist.Messages.CollectionChanged -= OnMessagesChanged;
        };
    }

    private async void OnCopyMessageClick(object sender, RoutedEventArgs e)
    {
        var text = (sender as FrameworkElement)?.Tag switch
        {
            UserMessageItem user => user.Text,
            SpecialistAnswersItem answers => string.Join("\n\n", answers.Pairs.Select(p => $"{p.Question}\n→ {p.Answer}")),
            AssistantMessageItem assistant => assistant.Text,
            _ => "",
        };
        await ClipboardWriter.SetTextAsync(text);
    }

    private void OnConversationViewChanged(object? sender, ScrollViewerViewChangedEventArgs e) =>
        _followEnd = ConversationScroller.ScrollableHeight - ConversationScroller.VerticalOffset < 32;

    private void OnMessagesChanged(object? sender, NotifyCollectionChangedEventArgs e) => FollowEnd();
    private void FollowEnd()
    {
        if (_followEnd) DispatcherQueue.TryEnqueue(() =>
        {
            ConversationScroller.UpdateLayout();
            ConversationScroller.ChangeView(null, ConversationScroller.ScrollableHeight, null, true);
        });
    }
}
