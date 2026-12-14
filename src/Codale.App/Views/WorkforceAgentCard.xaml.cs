using Codale.Agents.Workforce;
using Codale.App.ViewModels;
using Codale.Core.Shell;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Documents;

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

    private static readonly FontFamily MonoFont = new("Cascadia Mono, Consolas");

    /// <summary>
    /// The activity line. A command shows whole on a small card - parsed and coloured the way the task
    /// peek shows it, one command per line - and as just its program on a grown one, like the chat's
    /// "Running" row; the conversation below already carries the full text.
    /// </summary>
    private void UpdateStatusLine()
    {
        var status = Agent?.StatusText ?? "";
        const string prefix = "Running ";

        // Clear first: the attached property only redraws when its value changes.
        CommandText.SetCommand(StatusLine, null);
        StatusLine.ClearValue(TextBlock.FontFamilyProperty);

        if (status.StartsWith(prefix, StringComparison.Ordinal) && status.Length > prefix.Length)
        {
            var command = status[prefix.Length..];
            StatusPrefix.Visibility = Visibility.Visible;
            if (IsExpanded)
            {
                SetStatusWrapping(wrap: false);
                StatusLine.Text = ProgramOf(command);
            }
            else
            {
                SetStatusWrapping(wrap: true);
                StatusLine.FontFamily = MonoFont;
                CommandText.SetCommand(StatusLine, command);
            }
        }
        else
        {
            StatusPrefix.Visibility = Visibility.Collapsed;
            SetStatusWrapping(wrap: false);
            StatusLine.Text = status;
        }
    }

    private void SetStatusWrapping(bool wrap)
    {
        StatusLine.TextWrapping = wrap ? TextWrapping.Wrap : TextWrapping.NoWrap;
        StatusLine.TextTrimming = wrap ? TextTrimming.None : TextTrimming.CharacterEllipsis;
        StatusLine.VerticalAlignment = wrap ? VerticalAlignment.Top : VerticalAlignment.Center;
        StatusPrefix.VerticalAlignment = wrap ? VerticalAlignment.Top : VerticalAlignment.Center;
    }

    /// <summary>The program a command runs, wrapper peeled; the shortened command when none is found.</summary>
    private static string ProgramOf(string command)
    {
        var program = ReadableShellCommand.Parse(command).Lines.SelectMany(line => line.Parts)
            .FirstOrDefault(part => part.Kind == CommandPartKind.Program).Text;
        return program is { Length: > 0 } ? program : ShellCommandSummary.Shorten(command);
    }

    private void OnStepLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is not TextBlock text || text.Tag is not string activity) return;
        const string prefix = "Running ";
        if (!activity.StartsWith(prefix, StringComparison.Ordinal) || activity.Length == prefix.Length)
        {
            text.Text = activity;
            return;
        }

        var command = activity[prefix.Length..];
        var colored = new TextBlock();
        CommandText.SetCommand(colored, command);
        text.Inlines.Clear();
        text.Inlines.Add(new Run { Text = prefix });
        var offset = 0;
        foreach (var inline in colored.Inlines)
        {
            if (inline is not Run { Foreground: not null, Text.Length: > 0 } run) continue;
            var index = command.IndexOf(run.Text, offset, StringComparison.Ordinal);
            if (index < 0) continue;
            AddOriginal(text, command[offset..index]);
            AddOriginal(text, run.Text, run);
            offset = index + run.Text.Length;
        }
        AddOriginal(text, command[offset..]);
    }

    private static void AddOriginal(TextBlock text, string value, Run? style = null)
    {
        var lines = value.Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            if (i > 0) text.Inlines.Add(new LineBreak());
            if (lines[i].Length > 0)
                text.Inlines.Add(new Run { Text = lines[i], Foreground = style?.Foreground, FontWeight = style?.FontWeight ?? Microsoft.UI.Text.FontWeights.Normal, FontStyle = style?.FontStyle ?? Windows.UI.Text.FontStyle.Normal });
        }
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
            UpdateStatusLine();
            if (value) Wash.Opacity = 0;
            GrowHint.Glyph = ((char)(value ? 0xE73F : 0xE740)).ToString();
        }
    }

    public Visibility Not(bool value) => value ? Visibility.Collapsed : Visibility.Visible;

    private void OnShowActivityChanged(object sender, RoutedEventArgs e)
    {
        var shown = ShowActivity.IsChecked == true;
        ShowActivity.Content = shown ? "Hide activity" : "Show activity";
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(ShowActivity, ShowActivity.Content?.ToString());
        Agent?.SetShowActivity(shown);
    }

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
