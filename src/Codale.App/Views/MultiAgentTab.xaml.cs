using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Numerics;

using Codale.Agents.Workforce;
using Codale.App.Services;
using Codale.App.ViewModels;
using Codale.Core.Agents;
using Codale.Core.Text;

using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Geometry;
using Microsoft.Graphics.Canvas.UI.Xaml;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;

using Windows.ApplicationModel.DataTransfer;
using Windows.Foundation;
using Windows.Storage.Pickers;
using Windows.UI;

// A narrow alias: importing all of Windows.System would bring its DispatcherQueueTimer into conflict with Microsoft.UI.Dispatching's.
using VirtualKey = Windows.System.VirtualKey;


namespace Codale.App.Views;

/// <summary>
/// The Multi Agent tab: the team's cards (the manager in the centre, the specialists either side) and the
/// input box. One card at a time is grown and shows its agent's conversation. Behind the cards a canvas
/// draws the wires a request travels along (input to manager to specialists and back): a wire glows and
/// its current flows while its agent works, and a spark runs along it each time a message is handed over.
/// </summary>
public sealed partial class MultiAgentTab : UserControl
{
    private static readonly Color HumanColor = Color.FromArgb(255, 0x60, 0xA5, 0xFA);
    private const double SparkMilliseconds = 900;

    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly List<Spark> _sparks = [];
    private readonly CanvasStrokeStyle _round = new() { StartCap = CanvasCapStyle.Round, EndCap = CanvasCapStyle.Round, LineJoin = CanvasLineJoin.Round };
    private readonly CanvasStrokeStyle _current = new() { CustomDashStyle = [1.5f, 7f], DashCap = CanvasCapStyle.Round, LineJoin = CanvasLineJoin.Round };
    private DispatcherQueueTimer? _timer;
    private bool _closed;
    private WorkforceAgentItem? _memoryAgent;
    private int _memoryRequest;
    private bool _confirmMemoryClear;

    /// <summary>A message on its way along a wire; <paramref name="Reverse"/> runs it back towards the manager or the human.</summary>
    private sealed record Spark(string Wire, bool Reverse, double StartedAt, Color Color);

    /// <summary>The composer's text, with attachments held inline as pills, as in a chat's composer.</summary>
    private readonly PromptEditor _draft;
    private readonly PromptHistory _draftHistory;
    private readonly PromptPrediction _draftPrediction;

    public MultiAgentTab()
    {
        InitializeComponent();
        _draft = new PromptEditor(Input);
        _draftHistory = new PromptHistory(_draft);
        _draftPrediction = new PromptPrediction(_draft, PredictionPanel, PredictionText, () => _closed || _suggestArmed);
        _draft.TextChanged += OnDraftTextChanged;
        _draft.PillInvoked += OnPillInvoked;
        _draft.SelectionChanged += OnDraftSelectionChanged;
        SuggestList.ItemsSource = _suggestions;
        foreach (var card in Cards)
        {
            card.MemoryRequested += (_, agent) => _ = ShowAgentMemoryAsync(agent);
            card.NaturalHeightChanged += (_, _) => QueueFitRows();
            card.SignInRequested += (_, signIn) => _ = SignInAsync(signIn);
            card.RetryRequested += (_, signIn) => ViewModel.RetryAfterSignIn(signIn);
        }
        Board.LayoutUpdated += (_, _) =>
        {
            if (_closed) return;
            Wires.Invalidate();
            FitComposer();
        };
        ActualThemeChanged += (_, _) => { if (!_closed) Wires.Invalidate(); };
    }

    private async Task ShowAgentMemoryAsync(WorkforceAgentItem agent)
    {
        if (_closed || !IsLoaded || _memoryAgent is not null) return;

        _memoryAgent = agent;
        MemoryTitle.Text = $"What the {agent.Role.Name} has learned";
        MemoryShared.Visibility = agent.Role.MemoryId != agent.Role.Id || agent.Role.Id == "junior"
            ? Visibility.Visible : Visibility.Collapsed;
        MemoryOverlay.Visibility = Visibility.Visible;
        MemoryCloseButton.Focus(FocusState.Programmatic);
        await LoadAgentMemoryAsync(agent);
    }

    public static string MemoryDate(DateTimeOffset savedAt) => savedAt.LocalDateTime.ToString("d");

    private async Task LoadAgentMemoryAsync(WorkforceAgentItem agent)
    {
        var request = ++_memoryRequest;
        MemoryStatus.Text = "Loading saved lessons…";
        MemoryClearButton.IsEnabled = false;
        try
        {
            var notes = await ViewModel.LoadAgentMemoryAsync(agent.Role);
            if (request != _memoryRequest) return;
            MemoryNotes.ItemsSource = notes;
            MemoryStatus.Text = notes.Count == 0 ? "No saved lessons." : "";
            MemoryClearButton.IsEnabled = notes.Count > 0;
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            if (request == _memoryRequest) MemoryStatus.Text = $"Could not load memory. {e.Message}";
        }
    }

    private async void OnMemoryClearClick(object sender, RoutedEventArgs e)
    {
        if (_memoryAgent is not { } agent || !MemoryClearButton.IsEnabled) return;
        if (!_confirmMemoryClear)
        {
            _confirmMemoryClear = true;
            MemoryStatus.Text = "This permanently deletes this agent's global lessons and lessons for this workspace.";
            MemoryClearButton.Content = "Confirm clear";
            MemoryCloseButton.Focus(FocusState.Programmatic);
            return;
        }

        var request = ++_memoryRequest;
        _confirmMemoryClear = false;
        MemoryClearButton.Content = "Clear memory";
        MemoryClearButton.IsEnabled = false;
        MemoryStatus.Text = "Clearing saved lessons…";
        try
        {
            await ViewModel.ClearAgentMemoryAsync(agent.Role);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (request != _memoryRequest) return;
            MemoryClearButton.IsEnabled = true;
            MemoryStatus.Text = $"Could not clear memory. {ex.Message}";
            return;
        }

        if (request == _memoryRequest) await LoadAgentMemoryAsync(agent);
    }

    private void OnMemoryCloseClick(object sender, RoutedEventArgs e) => CloseAgentMemory(restoreFocus: true);

    private void OnMemoryKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Escape) return;
        e.Handled = true;
        CloseAgentMemory(restoreFocus: true);
    }

    private void CloseAgentMemory(bool restoreFocus = false)
    {
        if (_memoryAgent is null) return;
        _memoryRequest++;
        _memoryAgent = null;
        _confirmMemoryClear = false;
        MemoryClearButton.Content = "Clear memory";
        MemoryNotes.ItemsSource = null;
        MemoryOverlay.Visibility = Visibility.Collapsed;
        if (restoreFocus) FocusInput();
    }

    /// <summary>The gear was clicked: the window opens Settings on Agents, where each agent's CLI, account, model and effort are set.</summary>
    public event EventHandler? SettingsRequested;

    /// <summary>A terminal tab should open with this command line (null: a plain shell) and title: an MCP server's sign-in for the CLI.</summary>
    public event Action<string?, string>? TerminalRequested;

    /// <summary>Signs a blocked task's MCP server in again, the way its route says.</summary>
    private async Task SignInAsync(WorkforceSignIn signIn)
    {
        var route = signIn.Route;
        switch (route.Kind)
        {
            case Codale.Agents.Workforce.McpSignInKind.Codale:
                await ViewModel.SignInCodaleServerAsync(signIn);
                break;
            case Codale.Agents.Workforce.McpSignInKind.Connectors when route.Url is { } url:
                await Windows.System.Launcher.LaunchUriAsync(new Uri(url));
                break;
            default:
                TerminalRequested?.Invoke(route.Command, $"Sign in to {route.Display}");
                break;
        }
    }

    /// <summary>The project window that owns this tab's file picker.</summary>
    public IWindowOwner? Owner { get; set; }

    public MultiAgentViewModel ViewModel
    {
        get => field!;
        set
        {
            if (field is { } previous)
            {
                previous.Signal -= OnSignal;
                previous.UsageChanged -= OnUsageChanged;
                previous.ActivityChanged -= OnActivityChanged;
                previous.PropertyChanged -= OnViewModelPropertyChanged;
                previous.Attachments.CollectionChanged -= OnAttachmentsChanged;
                previous.Manager.Conversation.CollectionChanged -= OnManagerConversationChanged;
            }

            field = value;
            _draftPrediction.Predictor = new ComposerPredictor(value.ProjectPath);
            value.Manager.Conversation.CollectionChanged += OnManagerConversationChanged;
            foreach (var item in value.Manager.Conversation) FeedPrediction(item);
            ManagerCard.Agent = value.Agent(WorkforceRole.ManagerId);
            SeniorCard.Agent = value.Agent("senior");
            JuniorCard.Agent = value.Agent("junior");
            Junior2Card.Agent = value.Agent(WorkforceRole.Junior2Id);
            DesignerCard.Agent = value.Agent("designer");
            TesterCard.Agent = value.Agent("tester");
            DevOpsCard.Agent = value.Agent(WorkforceRole.DevOpsId);
            value.Signal += OnSignal;
            value.UsageChanged += OnUsageChanged;
            value.ActivityChanged += OnActivityChanged;
            value.PropertyChanged += OnViewModelPropertyChanged;
            value.Attachments.CollectionChanged += OnAttachmentsChanged;
            Bindings.Update();
            ShowViewModelDraft();
            _draftHistory.Reset();
            OnUsageChanged(value, EventArgs.Empty);
            Grow(ManagerCard, animate: false);
        }
    }

    public Visibility Not(bool value) => value ? Visibility.Collapsed : Visibility.Visible;

    /// <summary>A usage meter's filled part, as the session panel draws it.</summary>
    public static GridLength Star(double percent) => new(Math.Clamp(percent, 0, 100), GridUnitType.Star);

    /// <summary>Visible when <paramref name="value"/> is false, for templates (x:Bind there needs a static function).</summary>
    public static Visibility Unless(bool value) => value ? Visibility.Collapsed : Visibility.Visible;

    /// <summary>The top bar's account button, read aloud: the account and its weekly window, or that it is not known yet.</summary>
    public static string WeeklyName(string label, bool hasWeekly, string title, double percent) =>
        hasWeekly ? $"{label}, {title.ToLowerInvariant()} {percent:0}% used" : $"{label}, {title.ToLowerInvariant()} not reported yet";

    /// <summary>The top bar's account tooltip: what the ring shows first, then every window.</summary>
    public static string WeeklyTip(string tip, bool hasWeekly, string title) =>
        (hasWeekly ? $"The ring shows the {title.ToLowerInvariant()}.\n" : $"{title} not reported yet: it shows once the CLI sends it.\n") + tip;

    /// <summary>A usage meter's empty part.</summary>
    public static GridLength Remainder(double percent) => Star(100 - percent);

    private void OnQuotaFlyoutOpening(object sender, object e)
    {
        if (sender is Flyout { Target.DataContext: WorkforceQuota quota }) quota.RefreshCountdowns();
    }

    public void FocusInput()
    {
        if (_memoryAgent is null) Input.Focus(FocusState.Programmatic);
        else MemoryCloseButton.Focus(FocusState.Programmatic);
    }

    /// <summary>The tab closed for good: the canvas gives its device resources back.</summary>
    public void Close()
    {
        if (_closed) return;
        _closed = true;
        CloseAgentMemory();
        _timer?.Stop();
        _growTimer?.Stop();
        _grown?.HideConversation();
        ViewModel.Signal -= OnSignal;
        ViewModel.UsageChanged -= OnUsageChanged;
        ViewModel.ActivityChanged -= OnActivityChanged;
        ViewModel.PropertyChanged -= OnViewModelPropertyChanged;
        ViewModel.Attachments.CollectionChanged -= OnAttachmentsChanged;
        ViewModel.Manager.Conversation.CollectionChanged -= OnManagerConversationChanged;
        _draftPrediction.Predictor = null;
        Wires.RemoveFromVisualTree();
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _targetSizes.CopyTo(_sizes, 0);
        ApplySizes();
        ShowGrownConversation();
        Animate();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _draftPrediction.Hide();
        CloseAgentMemory();
        _timer?.Stop();
        _growTimer?.Stop();
        _grown?.HideConversation();
    }

    private void OnAgentSettingsClick(object sender, RoutedEventArgs e) => SettingsRequested?.Invoke(this, EventArgs.Empty);

    /// <summary>Visible when false: the empty-state line of the task list.</summary>
    public static Visibility Collapsed(bool value) => value ? Visibility.Collapsed : Visibility.Visible;

    private void OnStopBackgroundTaskClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: WorkforceBackgroundTask task }) ViewModel.StopBackgroundTask(task);
    }

    private void OnStopAllTasksClick(object sender, RoutedEventArgs e) => ViewModel.StopAllBackgroundTasks();

    private void OnClearFinishedTasksClick(object sender, RoutedEventArgs e) => ViewModel.ClearFinishedTasks();

    /// <summary>Redraws the share bar: one segment per agent that has used tokens, as wide as its share.</summary>
    private void OnUsageChanged(object? sender, EventArgs e)
    {
        if (_closed) return;
        ShareBar.Children.Clear();
        ShareBar.ColumnDefinitions.Clear();
        foreach (var agent in ViewModel.Agents.Where(a => a.Tokens > 0))
        {
            ShareBar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(agent.Tokens, GridUnitType.Star) });
            var segment = new Border { Background = agent.Accent, Margin = new Thickness(0, 0, 1, 0) };
            ToolTipService.SetToolTip(segment, $"{agent.Role.Name}: {MultiAgentViewModel.Compact(agent.Tokens)} tokens, {agent.Turns} {(agent.Turns == 1 ? "turn" : "turns")} today");
            Grid.SetColumn(segment, ShareBar.ColumnDefinitions.Count - 1);
            ShareBar.Children.Add(segment);
        }
    }

    #region Growing A Card

    private const double Large = 2.4;
    private const double Tall = 5;

    /// <summary>The grown card: its column is the wide one and, on a side, its row the tall one.</summary>
    private WorkforceAgentCard? _grown;

    /// <summary>The sizes the board is easing towards, and where it is now: three columns, the left side's three rows, the right side's three.</summary>
    private readonly double[] _targetSizes = [1, Large, 1, 1, 1, 1, 1, 1, 1];
    private readonly double[] _sizes = [1, Large, 1, 1, 1, 1, 1, 1, 1];
    private DispatcherQueueTimer? _growTimer;
    private bool _fitRowsQueued;

    private WorkforceAgentCard[] Cards => [ManagerCard, SeniorCard, JuniorCard, Junior2Card, DesignerCard, TesterCard, DevOpsCard];

    private void OnCardToggled(object? sender, WorkforceAgentItem agent)
    {
        var card = (WorkforceAgentCard)sender!;
        // Clicking the grown card gives the room back to the manager, whose conversation is the main one.
        Grow(ReferenceEquals(card, _grown) ? ManagerCard : card, animate: true);
    }

    private void Grow(WorkforceAgentCard card, bool animate)
    {
        if (ReferenceEquals(card, _grown)) return;
        _grown?.IsExpanded = false;
        _grown = card;
        card.IsExpanded = true;
        FitRows();

        var left = ReferenceEquals(card, SeniorCard) || ReferenceEquals(card, JuniorCard) || ReferenceEquals(card, Junior2Card);
        var right = ReferenceEquals(card, DesignerCard) || ReferenceEquals(card, TesterCard) || ReferenceEquals(card, DevOpsCard);
        _targetSizes[0] = left ? Large : 1;
        _targetSizes[1] = left || right ? 1 : Large;
        _targetSizes[2] = right ? Large : 1;
        _targetSizes[3] = ReferenceEquals(card, SeniorCard) ? Tall : 1;
        _targetSizes[4] = ReferenceEquals(card, JuniorCard) ? Tall : 1;
        _targetSizes[5] = ReferenceEquals(card, DesignerCard) ? Tall : 1;
        _targetSizes[6] = ReferenceEquals(card, TesterCard) ? Tall : 1;
        _targetSizes[7] = ReferenceEquals(card, DevOpsCard) ? Tall : 1;
        _targetSizes[8] = ReferenceEquals(card, Junior2Card) ? Tall : 1;

        if (!animate || !IsLoaded)
        {
            _targetSizes.CopyTo(_sizes, 0);
            ApplySizes();
            ShowGrownConversation();
            return;
        }

        if (_growTimer is null)
        {
            _growTimer = DispatcherQueue.CreateTimer();
            _growTimer.Interval = TimeSpan.FromMilliseconds(16);
            _growTimer.Tick += (_, _) =>
            {
                if (_closed) return;
                var settled = true;
                for (var i = 0; i < _sizes.Length; i++)
                {
                    // Ease out: a quarter of what is left each frame, then snap.
                    var rest = _targetSizes[i] - _sizes[i];
                    if (Math.Abs(rest) < 0.01) _sizes[i] = _targetSizes[i];
                    else
                    {
                        _sizes[i] += rest * 0.26;
                        settled = false;
                    }
                }

                ApplySizes();
                if (!settled) return;
                _growTimer?.Stop();
                ShowGrownConversation();
            };
        }

        _growTimer.Start();
    }

    /// <summary>The least a side row may be: a compact card needs room for its whole header.</summary>
    private const double MinRow = 100;

    /// <summary>The least a grown side card may be: its whole header plus this much of its conversation.</summary>
    private const double GrownTalk = 180;

    /// <summary>
    /// A small card is as tall as what it says, and what it says can wrap over several lines (a task of up to 255
    /// characters). Its row is a star share of the board, so it is given at least the height the card needs: otherwise the
    /// card would be cut off at the share. A grown side card gets its header plus room to read its conversation.
    /// When a side's minimums add up to more than the window has, the side grows past it and scrolls (FitSide).
    /// </summary>
    private void FitRows()
    {
        if (_closed) return;
        static void Fit(RowDefinition row, WorkforceAgentCard card)
        {
            var header = Math.Ceiling(card.NaturalHeight);
            var needed = card.IsExpanded ? Math.Max(MinRow, header + GrownTalk) : Math.Max(MinRow, header);
            if (Math.Abs(row.MinHeight - needed) >= 1) row.MinHeight = needed;
        }

        Fit(LeftSide.RowDefinitions[0], SeniorCard);
        Fit(LeftSide.RowDefinitions[1], JuniorCard);
        Fit(LeftSide.RowDefinitions[2], Junior2Card);
        Fit(RightSide.RowDefinitions[0], DesignerCard);
        Fit(RightSide.RowDefinitions[1], TesterCard);
        Fit(RightSide.RowDefinitions[2], DevOpsCard);
        FitSide(LeftSide, LeftScroll);
        FitSide(RightSide, RightScroll);
    }

    /// <summary>
    /// A side is as tall as its viewport, so its star rows share the window as before, unless its rows' minimums need
    /// more: then it is that tall and its scroll viewer scrolls, so no card is cut off or overlaps the next.
    /// </summary>
    private static void FitSide(Grid side, ScrollViewer scroll)
    {
        if (scroll.ActualHeight <= 0) return;
        var rows = side.RowDefinitions;
        var least = rows.Sum(row => row.MinHeight) + side.RowSpacing * (rows.Count - 1);
        var height = Math.Max(scroll.ActualHeight, Math.Ceiling(least));
        if (double.IsNaN(side.Height) || Math.Abs(side.Height - height) >= 1) side.Height = height;
    }

    private void OnSideSizeChanged(object sender, SizeChangedEventArgs e) => QueueFitRows();

    /// <summary>A resize refits the rows. It never scrolls: the reader's place in a side or a card stays where it was.</summary>
    private void OnBoardSizeChanged(object sender, SizeChangedEventArgs e) => QueueFitRows();

    private void QueueFitRows()
    {
        if (_closed || _fitRowsQueued) return;
        // Changing the side's height during SizeChanged invalidates the layout measuring its transcript.
        _fitRowsQueued = DispatcherQueue.TryEnqueue(() =>
        {
            _fitRowsQueued = false;
            FitRows();
        });
    }

    /// <summary>The floor the team keeps: the composer's lists never take the board below this.</summary>
    private const double TeamFloor = 240;

    /// <summary>The todo and queue lists share one budget: its ceiling is the two former caps of 132.</summary>
    private const double ListBudgetMax = 264;
    private const double ListBudgetMin = 48;

    /// <summary>The input grows with a long draft, up to this; below it, a draft scrolls inside the box.</summary>
    private const double InputMaxHeight = 220;

    /// <summary>
    /// Shares the board's height between the composer and the team. The input takes a share of a short window (it scrolls
    /// a long draft). The todo and queue lists share what is left above the team's floor: a list that fits takes what it
    /// needs, and when both overflow the todos keep 60% and the queue the rest. Runs on layout, so a new todo or queued
    /// message is accounted for at once; it stops once the sizes are steady.
    /// </summary>
    private void FitComposer()
    {
        // Layout can run before the view model is set; there is nothing to fit until it is.
        if (Board.ActualHeight <= 0 || (MultiAgentViewModel?)ViewModel is null) return;

        var inputMax = Math.Clamp(Board.ActualHeight * 0.4, Input.MinHeight, InputMaxHeight);
        if (Math.Abs(Input.MaxHeight - inputMax) >= 1) Input.MaxHeight = inputMax;

        // What the composer takes apart from the two lists, and what the board keeps for itself.
        var fixedHeight = InputBox.ActualHeight - TodoScroll.ActualHeight - QueueScroll.ActualHeight;
        var room = Board.ActualHeight - Board.Padding.Top - Board.Padding.Bottom - Board.RowDefinitions[0].ActualHeight
            - Team.Margin.Top - Team.Margin.Bottom - fixedHeight - TeamFloor;
        var budget = Math.Clamp(room, ListBudgetMin, ListBudgetMax);

        // A hidden list keeps its last measured extent, so it counts only while it has items.
        var todoNeed = ViewModel.HasTodos ? TodoScroll.ExtentHeight : 0;
        var queueNeed = ViewModel.HasQueue ? QueueScroll.ExtentHeight : 0;
        double todoMax;
        double queueMax;
        if (todoNeed + queueNeed <= budget)
        {
            todoMax = budget;
            queueMax = budget;
        }
        else if (todoNeed <= budget / 2)
        {
            todoMax = todoNeed;
            queueMax = budget - todoNeed;
        }
        else if (queueNeed <= budget / 2)
        {
            queueMax = queueNeed;
            todoMax = budget - queueNeed;
        }
        else
        {
            todoMax = budget * 0.6;
            queueMax = budget - todoMax;
        }

        if (Math.Abs(TodoScroll.MaxHeight - todoMax) >= 1) TodoScroll.MaxHeight = todoMax;
        if (Math.Abs(QueueScroll.MaxHeight - queueMax) >= 1) QueueScroll.MaxHeight = queueMax;
    }

    /// <summary>
    /// Once the card has its expanded slot, attaches the live transcript and brings the card into view.
    /// </summary>
    private void ShowGrownConversation()
    {
        var card = _grown;
        if (card is null || !IsLoaded) return;
        DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            // Rapid switches can start another grow before this callback runs.
            if (_closed || !IsLoaded || !ReferenceEquals(card, _grown) || _growTimer is { IsRunning: true }) return;
            card.ShowConversation();
            if (!ReferenceEquals(card, ManagerCard))
                card.StartBringIntoView(new BringIntoViewOptions { VerticalAlignmentRatio = 0 });
        });
    }

    /// <summary>A side scrolled: its wires follow the cards.</summary>
    private void OnSideViewChanged(object? sender, ScrollViewerViewChangedEventArgs e)
    {
        if (!_closed) Wires.Invalidate();
    }

    private void ApplySizes()
    {
        static GridLength Star(double size) => new(size, GridUnitType.Star);
        LeftColumn.Width = Star(_sizes[0]);
        CentreColumn.Width = Star(_sizes[1]);
        RightColumn.Width = Star(_sizes[2]);
        LeftSide.RowDefinitions[0].Height = Star(_sizes[3]);
        LeftSide.RowDefinitions[1].Height = Star(_sizes[4]);
        LeftSide.RowDefinitions[2].Height = Star(_sizes[8]);
        RightSide.RowDefinitions[0].Height = Star(_sizes[5]);
        RightSide.RowDefinitions[1].Height = Star(_sizes[6]);
        RightSide.RowDefinitions[2].Height = Star(_sizes[7]);
    }

    #endregion

    #region Wires

    private void OnSignal(string from, string to)
    {
        // Every wire has the manager at one end; a spark towards the manager or the human runs it backwards.
        var human = from == MultiAgentViewModel.HumanId || to == MultiAgentViewModel.HumanId;
        var other = from == WorkforceRole.ManagerId ? to : from;
        var reverse = human ? from == WorkforceRole.ManagerId : to == WorkforceRole.ManagerId;
        var color = human ? (reverse ? ViewModel.Agent(WorkforceRole.ManagerId).AccentColor : HumanColor) : ViewModel.Agent(other).AccentColor;
        _sparks.Add(new(human ? MultiAgentViewModel.HumanId : other, reverse, _clock.Elapsed.TotalMilliseconds, color));
        Animate();
    }

    private void OnActivityChanged(object? sender, EventArgs e) => Animate();

    private bool NeedsFrames => _sparks.Count > 0 || ViewModel.IsBusy;

    /// <summary>Frames are drawn only while a wire is live; an idle board costs nothing.</summary>
    private void Animate()
    {
        if (_closed || !IsLoaded) return;
        Wires.Invalidate();
        if (!NeedsFrames) return;
        if (_timer is null)
        {
            _timer = DispatcherQueue.CreateTimer();
            _timer.Interval = TimeSpan.FromMilliseconds(16);
            _timer.Tick += (_, _) =>
            {
                if (_closed) return;
                Wires.Invalidate();
                if (!NeedsFrames) _timer?.Stop();
            };
        }
        _timer.Start();
    }

    private Rect Bounds(FrameworkElement element)
    {
        var origin = element.TransformToVisual(Wires).TransformPoint(new Point(0, 0));
        return new Rect(origin.X, origin.Y, element.ActualWidth, element.ActualHeight);
    }

    private void OnWiresDraw(CanvasControl sender, CanvasDrawEventArgs args)
    {
        if (_closed || ManagerCard.ActualWidth == 0) return;
        var session = args.DrawingSession;
        var now = _clock.Elapsed.TotalMilliseconds;
        _sparks.RemoveAll(spark => now - spark.StartedAt > SparkMilliseconds);

        var dark = ActualTheme != ElementTheme.Light;
        var idle = dark ? Color.FromArgb(0x38, 255, 255, 255) : Color.FromArgb(0x38, 0, 0, 0);
        var glint = dark ? Color.FromArgb(0xE6, 255, 255, 255) : Color.FromArgb(0xF0, 255, 255, 255);
        var manager = Bounds(ManagerCard);
        var managerItem = ViewModel.Agent(WorkforceRole.ManagerId);

        // The human's wire: straight up from the input box into the manager.
        var input = Bounds(InputBox);
        var centre = (float)(manager.X + manager.Width / 2);
        DrawWire(sender, session, MultiAgentViewModel.HumanId, [new(centre, (float)input.Y), new(centre, (float)manager.Bottom)],
            ViewModel.IsBusy, managerItem.AccentColor, idle, glint, now);

        // One wire per specialist, out of the manager's side and into the card's. They leave the manager in the
        // same order the cards are stacked, so no two wires cross.
        Side([SeniorCard, JuniorCard, Junior2Card], left: true);
        Side([DesignerCard, TesterCard, DevOpsCard], left: false);

        void Side(WorkforceAgentCard[] cards, bool left)
        {
            // A scrolled side: a wire to a card that is partly out of view meets it at the view's edge.
            var view = Bounds(left ? LeftScroll : RightScroll);
            for (var i = 0; i < cards.Length; i++)
            {
                var card = Bounds(cards[i]);
                var from = new Vector2((float)(left ? manager.X : manager.Right), (float)(manager.Y + manager.Height * (i + 1) / (cards.Length + 1)));
                var y = Math.Clamp(card.Y + card.Height / 2, view.Y + 12, Math.Max(view.Y + 12, view.Bottom - 12));
                var to = new Vector2((float)(left ? card.Right : card.X), (float)y);
                var agent = cards[i].Agent;
                DrawWire(sender, session, agent.Role.Id, Curve(from, to), agent.IsWorking, agent.AccentColor, idle, glint, now);
            }
        }
    }

    /// <summary>A wire that leaves and arrives level and bends in between.</summary>
    private static List<Vector2> Curve(Vector2 from, Vector2 to)
    {
        var reach = (to.X - from.X) * 0.5f;
        var first = new Vector2(from.X + reach, from.Y);
        var second = new Vector2(to.X - reach, to.Y);
        var points = new List<Vector2>(25);
        for (var step = 0; step <= 24; step++)
        {
            var t = step / 24f;
            var u = 1 - t;
            points.Add(u * u * u * from + 3 * u * u * t * first + 3 * u * t * t * second + t * t * t * to);
        }

        return points;
    }

    private void DrawWire(CanvasControl canvas, CanvasDrawingSession session, string id, List<Vector2> points, bool live, Color accent, Color idle, Color glint, double now)
    {
        using var builder = new CanvasPathBuilder(canvas);
        builder.BeginFigure(points[0]);
        for (var i = 1; i < points.Count; i++) builder.AddLine(points[i]);
        builder.EndFigure(CanvasFigureLoop.Open);
        using var path = CanvasGeometry.CreatePath(builder);

        if (live)
        {
            // A soft halo, the wire itself, then the current: bright dashes flowing away from the manager's side.
            session.DrawGeometry(path, Color.FromArgb(0x26, accent.R, accent.G, accent.B), 9, _round);
            session.DrawGeometry(path, Color.FromArgb(0x4D, accent.R, accent.G, accent.B), 4.5f, _round);
            session.DrawGeometry(path, accent, 1.8f, _round);
            _current.DashOffset = -(float)(now / 28 % 8.5);
            session.DrawGeometry(path, glint, 1.8f, _current);
        }
        else
        {
            session.DrawGeometry(path, idle, 1.4f, _round);
        }

        // The terminals where the wire meets its cards.
        session.FillCircle(points[0], 3, live ? accent : idle);
        session.FillCircle(points[^1], 3, live ? accent : idle);

        foreach (var spark in _sparks)
        {
            if (spark.Wire != id) continue;
            var progress = (float)Math.Clamp((now - spark.StartedAt) / SparkMilliseconds, 0, 1);
            // Ease in and out, so the spark leaves and arrives gently.
            progress = progress * progress * (3 - 2 * progress);
            for (var tail = 5; tail >= 0; tail--)
            {
                var at = progress - tail * 0.022f;
                if (at < 0) continue;
                var point = PointAt(points, spark.Reverse ? 1 - at : at);
                var fade = 1 - tail / 6f;
                session.FillCircle(point, 9 * fade, Color.FromArgb((byte)(0x30 * fade), spark.Color.R, spark.Color.G, spark.Color.B));
                session.FillCircle(point, 4.5f * fade, Color.FromArgb((byte)(0xC0 * fade), spark.Color.R, spark.Color.G, spark.Color.B));
                if (tail == 0) session.FillCircle(point, 2.2f, Color.FromArgb(255, 255, 255, 255));
            }
        }
    }

    /// <summary>The point a fraction of the way along a polyline, by length.</summary>
    private static Vector2 PointAt(List<Vector2> points, float fraction)
    {
        var total = 0f;
        for (var i = 1; i < points.Count; i++) total += Vector2.Distance(points[i - 1], points[i]);
        var target = total * Math.Clamp(fraction, 0, 1);
        for (var i = 1; i < points.Count; i++)
        {
            var length = Vector2.Distance(points[i - 1], points[i]);
            if (target <= length && length > 0) return Vector2.Lerp(points[i - 1], points[i], target / length);
            target -= length;
        }
        return points[^1];
    }

    #endregion

    #region Input

    private void OnEnterAccelerator(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;

        // With the popup up, Enter completes the selected row for review; it does not send.
        if (IsSuggestOpen && SuggestList.SelectedItem is SuggestionItem suggestion)
        {
            ApplySuggestion(suggestion);
            return;
        }

        _ = SendAsync();
    }

    /// <summary>The whole card types: a click anywhere on it lands in the text.</summary>
    private void OnComposerTapped(object sender, TappedRoutedEventArgs e)
    {
        for (var element = e.OriginalSource as DependencyObject; element is not null; element = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(element))
        {
            if (element is Button) return;
        }

        FocusInput();
    }

    /// <summary>The card, not the text box, shows focus: its border takes the accent colour.</summary>
    private void OnInputFocusChanged(object sender, RoutedEventArgs e)
    {
        InputBox.BorderBrush = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources[
            Input.FocusState != FocusState.Unfocused ? "AccentFillColorDefaultBrush" : "ShellInputStrokeBrush"];
        if (Input.FocusState == FocusState.Unfocused)
            _draftPrediction?.Hide();
        else
            RefreshSuggestions();
    }

    private void OnSendClick(object sender, RoutedEventArgs e) => _ = SendAsync();

    /// <summary>The attach button: the chat composer's picker, with the same file types.</summary>
    private async void OnAttachClick(object sender, RoutedEventArgs e)
    {
        var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.ComputerFolder };
        foreach (var type in TurnAttachment.PickerExtensions) picker.FileTypeFilter.Add(type);

        // A packaged picker needs to be told which window owns it.
        PickerOwner.Attach(picker, Owner?.WindowHandle);

        foreach (var file in await picker.PickMultipleFilesAsync())
        {
            ViewModel.TryAddAttachment(file.Path);
        }
    }

    /// <summary>
    /// Every paste route (Ctrl+V, Shift+Insert, the context menu) lands here, as in the chat's composer: copied files
    /// and images become attachment pills at the caret, long text is attached as a file, other text goes in as plain
    /// text. The decision is made synchronously (Handled set after an await is too late), and the clipboard is read
    /// through Win32 here: WinUI's Clipboard.GetContent inside the Paste event has an intermittent native crash.
    /// </summary>
    private void OnInputPaste(object sender, TextControlPasteEventArgs e)
    {
        if (!_draft.IsEnabled) { e.Handled = true; return; }

        var files = ClipboardReader.ContainsFiles;
        var text = ClipboardReader.ContainsText;
        var image = ClipboardReader.ContainsBitmap;
        if (!files && text)
        {
            // Rich text pastes as plain text: the rewrite waits until the native paste event has unwound.
            e.Handled = true;
            _ = DispatcherQueue.TryEnqueue(() => _ = PasteTextAsync());
            return;
        }

        if (!files && !image) return;

        e.Handled = true;
        // Leave the native paste event before calling even the WinRT clipboard API.
        _ = DispatcherQueue.TryEnqueue(() => _ = PasteSpecialAsync());
    }

    private async Task PasteTextAsync()
    {
        for (var attempt = 0; attempt < 6; attempt++)
        {
            if (ClipboardReader.TryGetText(out var text))
            {
                if (text.Length > ClipboardAttachments.MaxInlinePasteChars) await AttachTextAsync(text);
                else if (text.Length > 0) InsertAtCaret(text);
                return;
            }

            await Task.Delay(20 * (attempt + 1));
        }
    }

    private async Task AttachTextAsync(string text)
    {
        try
        {
            ViewModel.TryAddAttachment(await ClipboardAttachments.SaveTextAsync(text));
        }
        catch (IOException ex)
        {
            ViewModel.AttachmentNotice = "Couldn't attach the pasted text: " + ex.Message;
        }
    }

    private async Task PasteSpecialAsync()
    {
        DataPackageView content;
        bool files, image;
        try
        {
            content = Clipboard.GetContent();
            files = content.Contains(StandardDataFormats.StorageItems);
            image = !files && content.Contains(StandardDataFormats.Bitmap);
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidOperationException)
        {
            return;
        }

        if (files) await PasteFilesAsync(content);
        else if (image) await PasteImageAsync(content);
    }

    /// <summary>Attachable files become chips; anything else (a folder, an unsupported file) goes in as its path.</summary>
    private async Task PasteFilesAsync(DataPackageView content)
    {
        IReadOnlyList<Windows.Storage.IStorageItem> items;
        try
        {
            items = await content.GetStorageItemsAsync();
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidOperationException)
        {
            return;
        }

        var paths = new List<string>();
        foreach (var item in items)
        {
            if (item is Windows.Storage.IStorageFile file && TurnAttachment.KindOf(file.Path) is not null) ViewModel.TryAddAttachment(file.Path);
            else paths.Add(item.Path.Contains(' ') ? "\"" + item.Path + "\"" : item.Path);
        }

        if (paths.Count > 0) InsertAtCaret(string.Join(" ", paths));
    }

    private async Task PasteImageAsync(DataPackageView content)
    {
        if (await ClipboardAttachments.SaveImageAsync(content) is { } path) ViewModel.TryAddAttachment(path);
        else ViewModel.AttachmentNotice = "Couldn't read the image from the clipboard - it may be in use by another app. Try pasting again.";
    }

    /// <summary>Pasted text stays text: only attachments are pills.</summary>
    private void InsertAtCaret(string text)
    {
        var start = _draft.SelectionStart;
        var current = _draft.Text;
        ReplaceDraft(current[..start] + text + current[(start + _draft.SelectionLength)..], start + text.Length, []);
    }

    private void ReplaceDraft(string text, int caret, IReadOnlyCollection<string> newPills)
    {
        var kept = _draft.Pills.Select(p => p.Text).Concat(newPills).ToHashSet(StringComparer.Ordinal);
        _draftHistory.BreakGroup();
        _draft.SetText(text, Math.Clamp(caret, 0, text.Length), pill => kept.Contains(pill.Text));
        _draftHistory.BreakGroup();
    }

    /// <summary>The "@filename.ext" mention an attachment's pill stands for in the message.</summary>
    private static string AttachmentMention(string path) => PromptPills.Mention(Path.GetFileName(path));

    /// <summary>Set while the composer is made to show <see cref="MultiAgentViewModel.Draft"/>, or the attachments are matched to the pills.</summary>
    private bool _syncing;

    /// <summary>Attachments whose pill was deleted, by mention, so a pill that comes back brings its file back.</summary>
    private readonly Dictionary<string, string> _detached = new(StringComparer.Ordinal);

    private static string Normalise(string text) => text.Replace("\r\n", "\r").Replace('\n', '\r');

    /// <summary>Typing: the draft follows the text, and an attachment lives only as long as its pill.</summary>
    private void OnDraftTextChanged(object? sender, EventArgs e)
    {
        if (_syncing) return;
        _draftHistory.Record();
        _syncing = true;
        try
        {
            ViewModel.Draft = _draft.Text.Replace('\r', '\n');

            var mentioned = _draft.Pills.Select(p => p.Text).ToHashSet(StringComparer.Ordinal);
            foreach (var attachment in ViewModel.Attachments.ToList())
            {
                var mention = AttachmentMention(attachment.Path);
                if (mentioned.Contains(mention)) continue;
                _detached[mention] = attachment.Path;
                ViewModel.RemoveAttachment(attachment);
            }

            foreach (var mention in mentioned)
            {
                if (_detached.Remove(mention, out var path) &&
                    !ViewModel.Attachments.Any(a => string.Equals(a.Path, path, StringComparison.OrdinalIgnoreCase)))
                {
                    ViewModel.TryAddAttachment(path);
                }
            }
        }
        finally
        {
            _syncing = false;
        }

        RefreshSuggestions();
    }

    /// <summary>The view model changed the draft itself (cleared it after sending): show that.</summary>
    private void OnViewModelPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MultiAgentViewModel.Draft)) ShowViewModelDraft();
    }

    private void ShowViewModelDraft()
    {
        if (_syncing) return;
        var draft = ViewModel.Draft ?? "";
        if (Normalise(draft) == _draft.Text) return;
        _syncing = true;
        try
        {
            // The view model replaced the draft (sent, cleared, or restored): an open list belongs to the old text.
            CloseSuggestions();
            _draftPrediction.Hide();
            var attached = ViewModel.Attachments.Select(a => AttachmentMention(a.Path)).ToHashSet(StringComparer.Ordinal);
            _draft.SetText(draft, draft.Length, pill => attached.Contains(pill.Text));
            _draftHistory.Reset();
            _detached.Clear();
        }
        finally
        {
            _syncing = false;
        }
    }

    /// <summary>Every way a file gets attached (picker, paste) ends here: it shows as a pill at the caret.</summary>
    private void OnAttachmentsChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
    {
        if (_syncing || e.NewItems is null) return;
        foreach (ComposerAttachment attachment in e.NewItems)
        {
            var mention = AttachmentMention(attachment.Path);
            _detached.Remove(mention);
            if (_draft.Pills.Any(p => p.Text == mention)) continue;
            if (PromptPills.Find(_draft.Text).Any(p => p.Text == mention))
            {
                _draft.MakePills(p => p.Text == mention);
                continue;
            }

            var (text, caret) = Codale.Core.Helper.ComposerMentions.Insert(_draft.Text, _draft.SelectionStart, _draft.SelectionLength, mention);
            ReplaceDraft(text, caret, [mention]);
        }
    }

    /// <summary>A click on an attachment pill previews the file, as in a chat's composer.</summary>
    private async void OnPillInvoked(object? sender, PromptPill pill)
    {
        var attachment = ViewModel.Attachments.FirstOrDefault(a => AttachmentMention(a.Path) == pill.Text);
        await PromptPillVisuals.OpenAsync(XamlRoot, pill.Kind, pill.Title, attachment?.Path);
    }

    private void OnUndoAccelerator(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        _draftHistory.Undo();
    }

    private void OnRedoAccelerator(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        _draftHistory.Redo();
    }

    private void OnManagerConversationChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
    {
        if (e.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Reset)
        {
            _draftPrediction.Hide();
            _draftPrediction.Predictor?.ResetSession();
        }

        if (e.NewItems is { } items)
            foreach (WorkforceFeedItem item in items) FeedPrediction(item);
    }

    private void FeedPrediction(WorkforceFeedItem item)
    {
        if (item.Kind is WorkforceFeedKind.Human or WorkforceFeedKind.Manager)
            _draftPrediction.Predictor?.Feed(item.Text,
                item.Kind == WorkforceFeedKind.Human ? VocabularySource.User : VocabularySource.Assistant);
    }

    #region Suggestions: the / and @ popup, as in a chat's composer

    /// <summary>The rows the popup shows; the view model answers them, the popup only presents them.</summary>
    private readonly ObservableCollection<SuggestionItem> _suggestions = [];

    /// <summary>Set while a / or @ token is open: the popup may show, until it is dismissed.</summary>
    private bool _suggestArmed;

    /// <summary>The token the current request answers ("/" + query or "@" + query); a repeat of it asks nothing new.</summary>
    private string? _suggestKey;

    /// <summary>Counts every request and dismissal: an answer that is not the latest one never reopens the popup.</summary>
    private int _suggestRequest;

    private bool _suggestionRefreshQueued;

    private bool IsSuggestOpen => SuggestPopup.IsOpen;

    private void OnDraftSelectionChanged(object? sender, EventArgs e) => RefreshSuggestions();

    /// <summary>The / and @ buttons: type the trigger for the user, so the list opens as if they had.</summary>
    private void OnInsertTriggerClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string trigger } || trigger.Length == 0) return;

        _suggestArmed = true;
        var edit = ComposerCompletion.InsertTrigger(_draft.Text, _draft.SelectionStart, _draft.SelectionLength, trigger[0]);
        ReplaceDraft(edit.Text, edit.Caret, []);
        FocusInput();
        RefreshSuggestions();
    }

    /// <summary>
    /// Keys the composer takes for the popup, as the chat's composer does. Enter is an accelerator (it must not reach
    /// the send path while a row is chosen), so it is not handled here.
    /// </summary>
    private void OnComposerKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (!_draft.IsEnabled) return;

        if (e.Key is VirtualKey.Space && KeyChord.FromKeyPress(e.Key) is { Ctrl: true, Shift: false, Alt: false }
            && _draft.SelectionLength == 0
            && ComposerCompletion.FindToken(_draft.Text, Math.Min(_draft.SelectionStart, _draft.Text.Length)) is not null)
        {
            e.Handled = true;
            _suggestArmed = true;
            RunSuggestionRefresh();
            return;
        }

        if (!IsSuggestOpen)
        {
            if (e.Key is VirtualKey.Escape && _draftPrediction.TryDismiss())
                e.Handled = true;
            else if (e.Key is VirtualKey.Tab && !KeyChord.AnyModifierDown() &&
                _draftPrediction.TryAccept(edit => ReplaceDraft(edit.Text, edit.Caret, [])))
                e.Handled = true;
            else if (e.Key is VirtualKey.Tab or VirtualKey.Right && !KeyChord.AnyModifierDown() &&
                _draft.Text.Length == 0 && ViewModel.NextPromptSuggestion is { Length: > 0 } suggestion)
            {
                e.Handled = true;
                ViewModel.NextPromptSuggestion = null;
                ReplaceDraft(suggestion, suggestion.Length, []);
            }
            return;
        }

        if (e.Key is VirtualKey.Tab && SuggestList.SelectedItem is SuggestionItem picked)
        {
            // Tab completes the row without sending, so a command's arguments can still be typed.
            e.Handled = true;
            ApplySuggestion(picked);
        }
        else if (e.Key is VirtualKey.Escape)
        {
            e.Handled = true;
            CloseSuggestions();
        }
        else if (e.Key is VirtualKey.Up or VirtualKey.Down)
        {
            e.Handled = true;
            MoveSuggestion(e.Key == VirtualKey.Down ? 1 : -1);
        }
    }

    private void OnSuggestionClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is SuggestionItem suggestion) ApplySuggestion(suggestion);
    }

    /// <summary>Completes the active token and keeps the rest of the prompt; attachment pills stay where they are.</summary>
    private void ApplySuggestion(SuggestionItem suggestion)
    {
        var edit = ComposerCompletion.Apply(_draft.Text, _draft.SelectionStart, suggestion.Insert, suggestion.IsCommand);
        ReplaceDraft(edit.Text, edit.Caret, []);
        CloseSuggestions();
        FocusInput();
    }

    /// <summary>The draft changed or the caret moved: an open list follows its token, and closes when the caret leaves it.</summary>
    private void RefreshSuggestions()
    {
        if (_suggestionRefreshQueued) return;
        _suggestionRefreshQueued = true;
        if (!DispatcherQueue.TryEnqueue(RunSuggestionRefresh)) RunSuggestionRefresh();
    }

    private void RunSuggestionRefresh()
    {
        _suggestionRefreshQueued = false;
        if (_closed || _draftPrediction is null) return;

        if (_suggestArmed)
        {
            var text = _draft.Text;
            var token = ComposerCompletion.FindToken(text, Math.Min(_draft.SelectionStart, text.Length));
            if (token is null)
                CloseSuggestions();
            else
                RequestSuggestions(token.Value);
        }

        _draftPrediction.Update();
    }

    /// <summary>
    /// Asks the view model for the rows of this token. The answer lands only if it is still the latest request, the popup
    /// is still armed, and the caret still sits on the same token; otherwise it is dropped.
    /// </summary>
    private async void RequestSuggestions(ComposerCompletion.Token token)
    {
        var key = $"{token.Trigger}{token.Query}";
        if (key == _suggestKey) return;
        _suggestKey = key;
        var request = ++_suggestRequest;

        IReadOnlyList<SuggestionItem> items;
        try
        {
            items = await ViewModel.GetComposerSuggestionsAsync(token);
        }
        catch (Exception)
        {
            if (request == _suggestRequest) _suggestKey = null;
            return;
        }

        if (_closed || request != _suggestRequest || !_suggestArmed) return;

        var text = _draft.Text;
        var now = ComposerCompletion.FindToken(text, Math.Min(_draft.SelectionStart, text.Length));
        if (now is null || now.Value.Trigger != token.Trigger || now.Value.Query != token.Query) return;

        _suggestions.Clear();
        foreach (var item in items) _suggestions.Add(item);
        ShowSuggestions();
    }

    private void ShowSuggestions()
    {
        if (!_suggestArmed || _suggestions.Count == 0)
        {
            SuggestPopup.IsOpen = false;
            return;
        }

        SuggestHeader.Text = _suggestions[0].IsCommand ? "Commands" : "Files";
        if (!SuggestPopup.IsOpen)
        {
            SuggestPopup.IsOpen = true;
            PlaceSuggestions();
        }

        // Selection after opening: a closed popup's list has no containers yet.
        SuggestList.SelectedIndex = 0;
        SuggestList.ScrollIntoView(SuggestList.SelectedItem);
    }

    private void MoveSuggestion(int delta)
    {
        var count = _suggestions.Count;
        if (count == 0) return;

        SuggestList.SelectedIndex = Math.Clamp(SuggestList.SelectedIndex + delta, 0, count - 1);
        SuggestList.ScrollIntoView(SuggestList.SelectedItem);
    }

    /// <summary>
    /// Closes the list and forgets its token. Any request still in flight is invalidated, so its answer cannot reopen
    /// the popup.
    /// </summary>
    private void CloseSuggestions()
    {
        _suggestArmed = false;
        _suggestKey = null;
        _suggestRequest++;
        _suggestions.Clear();
        SuggestPopup.IsOpen = false;
    }

    private void OnSuggestPanelSizeChanged(object sender, SizeChangedEventArgs e) => PlaceSuggestions();

    /// <summary>Spans the card's width and sits just above it; the popup is offset from the card's top-left, its host.</summary>
    private void PlaceSuggestions()
    {
        if (!SuggestPopup.IsOpen) return;

        SuggestPanel.Width = Math.Max(InputBox.ActualWidth, 280);
        var origin = InputBox.TransformToVisual(ComposerHost).TransformPoint(new Point(0, 0));
        SuggestPopup.HorizontalOffset = origin.X;
        SuggestPopup.VerticalOffset = origin.Y - SuggestPanel.ActualHeight - 6;
    }

    #endregion

    /// <summary>Sends at any time: while the team works, the message waits for the manager with everything else.</summary>
    private Task SendAsync()
    {
        CloseSuggestions();
        if (ViewModel.Draft.Trim().Length == 0 && !ViewModel.HasAttachments) return Task.CompletedTask;
        try
        {
            // What you say and what the manager answers is the manager's conversation: it takes the room.
            Grow(ManagerCard, animate: true);
            ViewModel.Send();
        }
        catch (Exception e)
        {
            // The orchestrator reports its own failures; anything else is said too, and never takes the tab down.
            ViewModel.ReportError("The message could not be sent: " + e.Message + "\n\n```\n" + e.StackTrace + "\n```");
        }
        return Task.CompletedTask;
    }

    private async void OnStopClick(object sender, RoutedEventArgs e)
    {
        try
        {
            await ViewModel.StopAsync();
        }
        catch (Exception)
        {
        }
    }

    private void OnScheduleOpening(object sender, object e) => ViewModel.RefreshSchedule();

    /// <summary>A waiting message goes back into the composer to be changed and sent again.</summary>
    private void OnEditQueuedClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: WorkforceQueuedMessage message } && ViewModel.EditQueued(message)) FocusInput();
    }

    private void OnRemoveQueuedClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: WorkforceQueuedMessage message }) ViewModel.RemoveQueued(message);
    }

    private void OnRemoveTodoClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string id }) ViewModel.RemoveTodo(id);
    }

    private void OnApproveApprovalClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: int taskId }) ViewModel.AnswerApproval(taskId, approve: true);
    }

    private void OnRefuseApprovalClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: int taskId }) ViewModel.AnswerApproval(taskId, approve: false);
    }

    private void OnCancelScheduledClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string id }) ViewModel.CancelScheduled(id);
    }

    private async void OnStartOverClick(object sender, RoutedEventArgs e)
    {
        try
        {
            await ViewModel.StartOverAsync();
            _sparks.Clear();
            Wires.Invalidate();
            Grow(ManagerCard, animate: true);
            FocusInput();
        }
        catch (Exception)
        {
        }
    }

    #endregion
}
