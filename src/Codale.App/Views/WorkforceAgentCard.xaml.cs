using Codale.App.ViewModels;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

namespace Codale.App.Views;

/// <summary>Picks how one entry of an agent's conversation is drawn: a step line, a folded hand-off, or a bubble.</summary>
public sealed partial class WorkforceFeedTemplateSelector : DataTemplateSelector
{
    public DataTemplate? Bubble { get; set; }
    public DataTemplate? Folded { get; set; }
    public DataTemplate? Step { get; set; }

    protected override DataTemplate? SelectTemplateCore(object item) => item switch
    {
        WorkforceFeedItem { Kind: WorkforceFeedKind.Step } => Step,
        WorkforceFeedItem { IsFolded: true } => Folded,
        _ => Bubble,
    };

    protected override DataTemplate? SelectTemplateCore(object item, DependencyObject container) => SelectTemplateCore(item);
}

/// <summary>
/// A team member's card on the Multi Agent board. Small it shows the agent's status; grown (one card at a
/// time, chosen by the tab) it shows the agent's conversation.
/// </summary>
public sealed partial class WorkforceAgentCard : UserControl
{
    public WorkforceAgentCard()
    {
        InitializeComponent();
        TalkList.ItemTemplateSelector = new WorkforceFeedTemplateSelector
        {
            Bubble = (DataTemplate)Resources["BubbleTemplate"],
            Folded = (DataTemplate)Resources["FoldedTemplate"],
            Step = (DataTemplate)Resources["StepTemplate"],
        };
    }

    /// <summary>The card was clicked: the tab grows it, or shrinks it if it is the grown one.</summary>
    public event EventHandler<WorkforceAgentItem>? Toggled;

    public WorkforceAgentItem Agent
    {
        get => field!;
        set
        {
            field = value;
            EmptyTitle.Text = value.Role.IsManager ? "Your team is ready" : value.Role.Name + " is on call";
            EmptyText.Text = value.Role.IsManager
                ? "Describe what you want below. The manager plans the job, calls the specialists it needs, checks their reports and answers you here."
                : value.Role.Summary + " It starts when the manager calls it; its briefs, steps and reports show here.";
            Bindings.Update();
        }
    }

    /// <summary>Grown: the conversation shows in place of the one-line task.</summary>
    public bool IsExpanded
    {
        get;
        set
        {
            field = value;
            // Only the grown card holds list rows: a small card's conversation costs nothing to keep off screen.
            TalkList.ItemsSource = value ? Agent.Conversation : null;
            // Closed, it lets go of any earlier lines that were read back: they are still in the database.
            if (!value) Agent?.TrimToRecent();
            Talk.Visibility = value ? Visibility.Visible : Visibility.Collapsed;
            TaskLine.Visibility = value ? Visibility.Collapsed : Visibility.Visible;
            if (value) Wash.Opacity = 0;
            GrowHint.Glyph = ((char)(value ? 0xE73F : 0xE740)).ToString();
        }
    }

    public Visibility Not(bool value) => value ? Visibility.Collapsed : Visibility.Visible;

    private async void OnShowEarlierClick(object sender, RoutedEventArgs e)
    {
        try
        {
            await Agent.ShowEarlierAsync();
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or InvalidOperationException)
        {
            // Nothing more could be read now; the button stays for another try.
        }
    }

    /// <summary>A small card is one big button. A grown one toggles from its header only, so its conversation can be read and selected.</summary>
    private void OnTapped(object sender, TappedRoutedEventArgs e)
    {
        if (IsExpanded)
        {
            for (var element = e.OriginalSource as DependencyObject; element is not null; element = VisualTreeHelper.GetParent(element))
            {
                if (ReferenceEquals(element, Talk)) return;
            }
        }

        Toggled?.Invoke(this, Agent);
    }

    private void OnPointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (!IsExpanded) Wash.Opacity = 1;
        GrowHint.Opacity = 0.9;
    }

    private void OnPointerLeft(object sender, PointerRoutedEventArgs e)
    {
        Wash.Opacity = 0;
        GrowHint.Opacity = 0;
    }
}
