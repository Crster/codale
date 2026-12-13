using Codale.Agents.Workforce;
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
    public DataTemplate? HumanPrompt { get; set; }
    public DataTemplate? ManagerReply { get; set; }

    protected override DataTemplate? SelectTemplateCore(object item) => item switch
    {
        WorkforceFeedItem { Kind: WorkforceFeedKind.Step } => Step,
        WorkforceFeedItem { Kind: WorkforceFeedKind.Human } => HumanPrompt ?? Bubble,
        WorkforceFeedItem { IsFolded: true } => Folded,
        WorkforceFeedItem { Kind: WorkforceFeedKind.Manager, Attachments.Count: 0, SignIn: null } => ManagerReply ?? Bubble,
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
            HumanPrompt = (DataTemplate)Resources["HumanPromptTemplate"],
            ManagerReply = (DataTemplate)Resources["ManagerReplyTemplate"],
            Folded = (DataTemplate)Resources["FoldedTemplate"],
            Step = (DataTemplate)Resources["StepTemplate"],
        };
    }

    /// <summary>The card was clicked: the tab grows it, or shrinks it if it is the grown one.</summary>
    public event EventHandler<WorkforceAgentItem>? Toggled;

    public event EventHandler<WorkforceAgentItem>? MemoryRequested;

    private void OnMemoryClick(object sender, RoutedEventArgs e)
    {
        MemoryRequested?.Invoke(this, Agent);
    }

    /// <summary>The human chose to sign an MCP server in again from a blocked task's notice.</summary>
    public event EventHandler<WorkforceSignIn>? SignInRequested;

    /// <summary>The human signed the server in elsewhere and wants the blocked task retried.</summary>
    public event EventHandler<WorkforceSignIn>? RetryRequested;

    private void OnSignInClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is WorkforceSignIn signIn) SignInRequested?.Invoke(this, signIn);
    }

    private void OnRetryClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is WorkforceSignIn signIn) RetryRequested?.Invoke(this, signIn);
    }

    public WorkforceAgentItem Agent
    {
        get => field!;
        set
        {
            if (field is not null) field.PropertyChanged -= OnAgentPropertyChanged;
            field = value;
            value.PropertyChanged += OnAgentPropertyChanged;
            TranscriptToolbar.Visibility = value.Role.IsManager ? Visibility.Visible : Visibility.Collapsed;
            value.SetShowActivity(ShowActivity.IsChecked == true);
            EmptyTitle.Text = value.Role.IsManager ? "No messages here yet" : value.Role.Name + " is on call";
            EmptyText.Text = value.Role.IsManager
                ? "Send a message below to start working with the team."
                : value.Role.Summary + " It starts when the manager calls it; its briefs, steps and reports show here.";
            Bindings.Update();
            UpdateStatusLine();
            if (IsExpanded) TalkList.ItemsSource = value.Shown;
        }
    }

    /// <summary>At least this wide, a grown card lays its activity into the first row instead of under it.</summary>
    private const double WideWidth = 560;

    private bool? _wide;

    private void OnAgentPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(WorkforceAgentItem.StatusText) or null)
        {
            UpdateStatusLine();
        }
    }

    /// <summary>Show the current activity on both card sizes; the tooltip retains any clipped text.</summary>
    private void UpdateStatusLine()
    {
        StatusLine.Text = Agent?.StatusText ?? "";
    }

    private void OnSizeChanged(object sender, SizeChangedEventArgs e) => Arrange(e.NewSize.Width);

    /// <summary>
    /// How tall the card has to be to show its header whole, wrapped status included (plus its border). The header sits
    /// in an Auto row, so this is what it needs even when the slot it was given is shorter.
    /// </summary>
    public double NaturalHeight => Header.DesiredSize.Height + 2;

    /// <summary>The header grew or shrank (its text wrapped differently): the board makes the card's slot fit.</summary>
    public event EventHandler? NaturalHeightChanged;

    private void OnHeaderSizeChanged(object sender, SizeChangedEventArgs e) => NaturalHeightChanged?.Invoke(this, EventArgs.Empty);

    private void Arrange(double width)
    {
        var wide = IsExpanded && width >= WideWidth;
        if (wide == _wide) return;
        _wide = wide;

        // Wide: avatar · identity | activity | tokens · rings · hint, all in one row.
        // Otherwise: avatar · identity · rings · hint, and the activity across the card under them.
        IdentityColumn.Width = wide ? GridLength.Auto : new GridLength(1, GridUnitType.Star);
        ActivityColumn.Width = wide ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
        Header.RowSpacing = wide ? 0 : 8;

        Grid.SetRow(Activity, wide ? 0 : 1);
        Grid.SetColumn(Activity, wide ? 2 : 0);
        Grid.SetColumnSpan(Activity, wide ? 1 : 6);
        Activity.BorderThickness = wide ? new Thickness(1, 0, 0, 0) : new Thickness(0);
        Activity.Padding = wide ? new Thickness(14, 2, 8, 2) : new Thickness(0);
        Activity.Margin = wide ? new Thickness(6, 0, 0, 0) : new Thickness(0);
    }

    /// <summary>Grown: the conversation shows under the header, which keeps a one-line status; the task is in the conversation.</summary>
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
            // Small, the card is as tall as what it says, not as its slot on the board; grown, it fills the slot.
            VerticalAlignment = value ? VerticalAlignment.Stretch : VerticalAlignment.Center;
            Tokens.Visibility = value ? Visibility.Visible : Visibility.Collapsed;
            _wide = null;
            Arrange(ActualWidth);
            if (value) Wash.Opacity = 0;
            GrowHint.Glyph = ((char)(value ? 0xE73F : 0xE740)).ToString();
        }
    }

    public Visibility Not(bool value) => value ? Visibility.Collapsed : Visibility.Visible;

    private void OnShowActivityChanged(object sender, RoutedEventArgs e) => Agent?.SetShowActivity(ShowActivity.IsChecked == true);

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
        for (var element = e.OriginalSource as DependencyObject; element is not null; element = VisualTreeHelper.GetParent(element))
            if (ReferenceEquals(element, Memory)) return;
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
