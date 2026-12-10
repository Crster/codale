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

    /// <summary>A human's prompt: said only in the manager's conversation, so it is the one with a themed surface.</summary>
    public DataTemplate? HumanPrompt { get; set; }

    protected override DataTemplate? SelectTemplateCore(object item) => item switch
    {
        WorkforceFeedItem { Kind: WorkforceFeedKind.Step } => Step,
        WorkforceFeedItem { Kind: WorkforceFeedKind.Human } => HumanPrompt ?? Bubble,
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
            HumanPrompt = (DataTemplate)Resources["HumanPromptTemplate"],
            Folded = (DataTemplate)Resources["FoldedTemplate"],
            Step = (DataTemplate)Resources["StepTemplate"],
        };
    }

    /// <summary>The card was clicked: the tab grows it, or shrinks it if it is the grown one.</summary>
    public event EventHandler<WorkforceAgentItem>? Toggled;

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
            EmptyTitle.Text = value.Role.IsManager ? "Your team is ready" : value.Role.Name + " is on call";
            EmptyText.Text = value.Role.IsManager
                ? "Describe what you want below. The manager plans the job, calls the specialists it needs, checks their reports and answers you here."
                : value.Role.Summary + " It starts when the manager calls it; its briefs, steps and reports show here.";
            Bindings.Update();
            UpdateTaskLine();
        }
    }

    /// <summary>At least this wide, a grown card lays its activity into the first row instead of under it.</summary>
    private const double WideWidth = 560;

    private bool? _wide;

    private void OnAgentPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(WorkforceAgentItem.TaskText) or nameof(WorkforceAgentItem.State)
            or nameof(WorkforceAgentItem.StatusText) or null)
        {
            UpdateTaskLine();
        }
    }

    /// <summary>A status at most this long, with no path or quoted argument in it, is already a short label.</summary>
    private const int ShortStatusLength = 24;

    /// <summary>
    /// The status line. A small card shows the status as it comes (trimmed to one line). A grown card that is working
    /// shows only a short label: "Thinking" or "Starting Codex" stay as they are, a long detail such as
    /// <c>Running "C:\…\pwsh.exe" …</c> becomes its first word, "Running". The full detail is the step in the
    /// conversation below, and the tooltip.
    /// </summary>
    private void UpdateStatusLine()
    {
        var status = Agent?.StatusText ?? "";
        StatusLine.Text = IsExpanded && Agent is { State: WorkforceAgentState.Working } ? ShortLabel(status) : status;
    }

    private static string ShortLabel(string status)
    {
        status = status.Trim();
        if (status.Length <= ShortStatusLength && status.IndexOfAny(['"', '\\', '/']) < 0) return status;
        var space = status.IndexOf(' ');
        var word = (space > 0 ? status[..space] : status).TrimEnd('.', '…', ':');
        return word.Length is > 0 and <= ShortStatusLength ? word : "Working";
    }

    /// <summary>
    /// The task line shows on a small card only, and only while the agent is working on its task. TaskText keeps
    /// the last task after it ends, so a done, failed or idle agent shows just its status ("Idle", "Reported to
    /// the manager", the error): an old task is never shown as current work. A grown card leaves it out: the
    /// brief is the first entry of the conversation right below, so the header stays one compact row.
    /// </summary>
    private void UpdateTaskLine()
    {
        TaskLine.Visibility = !IsExpanded && Agent is { State: WorkforceAgentState.Working } agent
            && !string.IsNullOrWhiteSpace(agent.TaskText) ? Visibility.Visible : Visibility.Collapsed;
        UpdateStatusLine();
    }

    private void OnSizeChanged(object sender, SizeChangedEventArgs e) => Arrange(e.NewSize.Width);

    /// <summary>
    /// How tall the card has to be to show its header whole, wrapped task line included (plus its border). The header sits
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
            UpdateTaskLine();
            _wide = null;
            Arrange(ActualWidth);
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
