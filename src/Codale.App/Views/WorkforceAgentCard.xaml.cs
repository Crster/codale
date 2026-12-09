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
            if (field is not null) field.PropertyChanged -= OnAgentPropertyChanged;
            field = value;
            value.PropertyChanged += OnAgentPropertyChanged;
            EmptyTitle.Text = value.Role.IsManager ? "Your team is ready" : value.Role.Name + " is on call";
            EmptyText.Text = value.Role.IsManager
                ? "Describe what you want below. The manager plans the job, calls the specialists it needs, checks their reports and answers you here."
                : value.Role.Summary + " It starts when the manager calls it; its briefs, steps and reports show here.";
            Bindings.Update();
            UpdateTaskLine();
        }
    }

    /// <summary>At least this wide, the header lays who / what / usage side by side instead of stacking them.</summary>
    private const double WideWidth = 520;

    private bool? _wide;

    private void OnAgentPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(WorkforceAgentItem.TaskText) or null) UpdateTaskLine();
    }

    /// <summary>The task line shows on a small card that has a task; an empty one takes no room.</summary>
    private void UpdateTaskLine() =>
        TaskLine.Visibility = !IsExpanded && !string.IsNullOrWhiteSpace(Agent?.TaskText) ? Visibility.Visible : Visibility.Collapsed;

    private void OnSizeChanged(object sender, SizeChangedEventArgs e)
    {
        var wide = e.NewSize.Width >= WideWidth;
        if (wide == _wide) return;
        _wide = wide;

        // Wide: avatar · identity | activity | usage · hint, all in the first row.
        // Narrow: avatar · identity · hint, then activity, then usage, each across the card.
        IdentityColumn.Width = wide ? GridLength.Auto : new GridLength(1, GridUnitType.Star);
        ActivityColumn.Width = wide ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
        Header.RowSpacing = wide ? 0 : 7;

        Place(Activity, row: wide ? 0 : 1, column: wide ? 2 : 0, span: wide ? 1 : 5);
        Activity.BorderThickness = wide ? new Thickness(1, 0, 0, 0) : new Thickness(0);
        Activity.Padding = wide ? new Thickness(14, 2, 8, 2) : new Thickness(0);
        Activity.Margin = wide ? new Thickness(6, 0, 0, 0) : new Thickness(0);

        Place(Usage, row: wide ? 0 : 2, column: wide ? 3 : 0, span: wide ? 1 : 5);
        Usage.ColumnSpacing = wide ? 0 : 8;
        Place(Quota, row: wide ? 1 : 0, column: wide ? 0 : 1, span: 1);
        Tokens.HorizontalAlignment = wide ? HorizontalAlignment.Right : HorizontalAlignment.Left;
        Quota.HorizontalAlignment = wide ? HorizontalAlignment.Right : HorizontalAlignment.Stretch;
    }

    private static void Place(FrameworkElement element, int row, int column, int span)
    {
        Grid.SetRow(element, row);
        Grid.SetColumn(element, column);
        Grid.SetColumnSpan(element, span);
    }

    /// <summary>Grown: the conversation shows in place of the one-line task.</summary>
    public bool IsExpanded
    {
        get;
        set
        {
            field = value;
            // Only the grown card holds list rows: a small card's conversation costs nothing to keep off screen.
            TalkList.ItemsSource = value ? Agent.Shown : null;
            // Closed, it lets go of any earlier lines that were read back: they are still in the database.
            if (!value) Agent?.TrimToRecent();
            Talk.Visibility = value ? Visibility.Visible : Visibility.Collapsed;
            UpdateTaskLine();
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
