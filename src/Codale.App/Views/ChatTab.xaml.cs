using System.Collections.Specialized;
using System.Windows.Input;

using Codale.App.Controls;
using Codale.App.Services;
using Codale.App.ViewModels;
using Codale.Core.Agents;
using Codale.Core.Projects;
using Codale.Core.Text;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;

using Windows.ApplicationModel.DataTransfer;
using Windows.Graphics.Imaging;
using Windows.Storage.Pickers;
using Windows.System;

namespace Codale.App.Views;

/// <summary>
/// A workspace file a transcript tool call points at; IsEdit asks for the diff view.
/// Diff, when present, is the call's own change - shown instead of git's whole-file diff.
/// </summary>
public sealed class ToolFileRequestEventArgs(
    string path,
    bool isEdit,
    Codale.Git.FileDiff? diff = null,
    int line = 0,
    int column = 0,
    int endLine = 0,
    int endColumn = 0) : EventArgs
{
    public string Path { get; } = path;

    /// <summary>1-based line to reveal and mark, or 0 for the top of the file.</summary>
    public int Line { get; } = line;
    public int Column { get; } = column;
    public int EndLine { get; } = endLine;
    public int EndColumn { get; } = endColumn;
    public bool IsEdit { get; } = isEdit;
    public Codale.Git.FileDiff? Diff { get; } = diff;
}

/// <summary>
/// One chat conversation, hosted in a centre-area tab. The tab is created on demand
/// from the + button; the CLI connects the first time a chat tab appears.
/// </summary>
public sealed partial class ChatTab : UserControl
{
    /// <summary>The project window that owns this chat's pickers and attention feedback; forwarded to its session panel.</summary>
    public IWindowOwner? Owner
    {
        get;
        set
        {
            field = value;
            SessionPanel.Owner = value;
        }
    }

    private ChatViewModel? _viewModel;

    /// <summary>The prompt box: text with attachments, mentions and links held as pills.</summary>
    private readonly PromptEditor _draftBox;

    /// <summary>Whether the / and @ suggestion popup is on screen.</summary>
    private bool IsSuggestOpen => SuggestPopup.IsOpen;

    /// <summary>The host opens a diff (edits) or the file itself (reads) from a transcript chip.</summary>
    private void OnComposerModelClick(object sender, RoutedEventArgs e) =>
        SessionPanel.ShowModelPicker(ComposerModelButton, above: true);

    private void OnComposerModeClick(object sender, RoutedEventArgs e) =>
        SessionPanel.ShowModePicker(ComposerModeButton, above: true);

    public event EventHandler<ToolFileRequestEventArgs>? ToolFileRequested;

    public event EventHandler<PromptChangeGroup>? PromptChangesRequested;

    /// <summary>
    /// Live-applies the chat font settings: the family on the tab root (inherited by
    /// every row), and the scale through each open row's <c>RaiseTextScale</c>, which
    /// the OneWay size bindings follow - MarkdownView re-renders from its new base.
    /// </summary>
    public void ApplyAppSettings()
    {
        ApplyChatTypography();

        if (ViewModel is not { } viewModel)
        {
            return;
        }

        foreach (var item in viewModel.Items)
        {
            item.RaiseTextScale();
        }
    }

    private void ApplyChatTypography() =>
        FontFamily = new FontFamily(Codale.App.Services.InstalledFonts.Resolve(_settings.ChatFontFamily, "Segoe UI"));

    /// <summary>The host opens a plan in its own tab, from the plan step's link.</summary>
    public event EventHandler<ToolCallItem>? PlanOpenRequested;

    /// <summary>An artifact was clicked in the session panel.</summary>
    public event EventHandler<SessionArtifact>? ArtifactRequested;

    /// <summary>A running task was clicked to peek at it.</summary>
    public event EventHandler<RunningTaskItem>? RunningTaskPeekRequested;

    /// <summary>The parent workspace.</summary>
    public WorkspaceViewModel? Workspace
    {
        get => SessionPanel.Workspace;
        set => SessionPanel.Workspace = value;
    }

    /// <summary>CLI update was requested from the session panel.</summary>
    public event EventHandler<string>? UpdateCliRequested;
    public event EventHandler<ProviderChoice>? AccountSignInRequested;

    /// <summary>The conversation has just been opened or replaced and should start at its latest row.</summary>
    private bool _showLatestTranscript = true;
    private bool _showLatestQueued;

    private bool _followTail = true;
    private bool _followQueued;
    private bool _draggingScrollBar;
    private bool _panningTranscript;
    private double _lastScrollOffset;

    private const double FollowThreshold = 4;

    /// <summary>Question cards whose visibility is already watched; a card can load more than once.</summary>
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<FrameworkElement, object> _hookedCards = [];

    private readonly AppSettingsStore _settings;
    private readonly KeyboardShortcuts _shortcuts;

    public ChatTab(AppSettingsStore settings, KeyboardShortcuts shortcuts)
    {
        _settings = settings;
        _shortcuts = shortcuts;
        InitializeComponent();

        _draftBox = new PromptEditor(DraftEditor);
        _draftBox.TextChanged += OnDraftTextChanged;
        _draftBox.SelectionChanged += OnDraftSelectionChanged;
        _draftBox.PillInvoked += OnComposerPillInvoked;

        SessionPanel.PromptChangesRequested += (_, group) => PromptChangesRequested?.Invoke(this, group);
        SessionPanel.ArtifactRequested += (_, artifact) => ArtifactRequested?.Invoke(this, artifact);
        SessionPanel.TaskPeekRequested += (_, task) => RunningTaskPeekRequested?.Invoke(this, task);
        SessionPanel.UpdateCliRequested += (_, cmd) => UpdateCliRequested?.Invoke(this, cmd);
        SessionPanel.AccountSignInRequested += (_, choice) => AccountSignInRequested?.Invoke(this, choice);

        // The transcript reads in the chat font from Settings; FontFamily set here
        // inherits to every row that does not pin its own (the monospaced runs do).
        ApplyChatTypography();

        // The popup is sized to the composer and has to follow it when the pane resizes.
        ComposerBorder.SizeChanged += (_, _) => PlaceSuggestions();
        SizeChanged += (_, e) =>
        {
            StatusInteractionScroller.MaxHeight = Math.Min(480, e.NewSize.Height * 0.55);
            StatusQuestionHost.MaxHeight = Math.Min(720, e.NewSize.Height * 0.7);
            FitStatusDiffs();
        };
        DraftEditor.LostFocus += (_, _) => DispatcherQueue.TryEnqueue(() =>
        {
            if (_draftBox.FocusState == FocusState.Unfocused)
            {
                HidePrediction();
            }

            // A click on a row keeps focus in the draft (the list never takes it), so
            // losing focus means the user went elsewhere.
            if (_draftBox.FocusState == FocusState.Unfocused)
            {
                CloseSuggestions();
            }
        });

        Transcript.Layout = new TranscriptLayout();
        TranscriptEnd.Loaded += (_, _) =>
        {
            QueueInitialTranscriptPosition();
            FollowTail();
        };

        // Rows grow without adding items, so follow by size rather than by collection changes.
        TranscriptContent.SizeChanged += (_, _) => FollowTail();
        ChatScroller.SizeChanged += (_, _) => FollowTail();
        ChatScroller.ViewChanged += OnChatScrollerViewChanged;
        ChatScroller.AddHandler(PointerWheelChangedEvent, new PointerEventHandler(OnChatScrollerWheel), handledEventsToo: true);
        ChatScroller.AddHandler(PointerPressedEvent, new PointerEventHandler(OnChatScrollerPointerPressed), handledEventsToo: true);
        ChatScroller.AddHandler(PointerReleasedEvent, new PointerEventHandler(OnChatScrollerPointerReleased), handledEventsToo: true);
        ChatScroller.AddHandler(PointerCanceledEvent, new PointerEventHandler(OnChatScrollerPointerReleased), handledEventsToo: true);
        ChatScroller.AddHandler(PointerCaptureLostEvent, new PointerEventHandler(OnChatScrollerPointerReleased), handledEventsToo: true);
        ChatScroller.DirectManipulationStarted += (_, _) =>
        {
            _panningTranscript = true;
            SetFollowTail(false);
        };
        ChatScroller.DirectManipulationCompleted += (_, _) =>
        {
            _panningTranscript = false;
            ResumeFollowAtEnd();
        };
        ChatScroller.Unloaded += (_, _) => _draggingScrollBar = _panningTranscript = false;
        ChatScroller.AddHandler(KeyDownEvent, new KeyEventHandler(OnChatScrollerKeyDown), handledEventsToo: true);

        // Only Esc presses nothing else claimed (a popup, a question card) reach this.
        KeyDown += OnChatKeyDown;
    }

    private static readonly TimeSpan DoubleEscapeWindow = TimeSpan.FromMilliseconds(600);

    private DateTime _lastEscape;

    /// <summary>Esc twice in quick succession stops the running turn, unless the user turned that off in Settings.</summary>
    private void OnChatKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Handled || e.Key != VirtualKey.Escape || !_shortcuts.StopOnDoubleEscape)
        {
            return;
        }

        var now = DateTime.UtcNow;
        if (now - _lastEscape > DoubleEscapeWindow)
        {
            _lastEscape = now;
            return;
        }

        _lastEscape = default;
        if (ViewModel.ShowStop)
        {
            ViewModel.InterruptCommand.Execute(null);
            e.Handled = true;
        }
    }

    public ChatViewModel ViewModel
    {
        get => _viewModel!;
        set
        {
            if (_viewModel is not null)
            {
                _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
                _viewModel.Suggestions.CollectionChanged -= OnSuggestionsChanged;
                _viewModel.Attachments.CollectionChanged -= OnAttachmentsChanged;
                _viewModel.Items.CollectionChanged -= OnTranscriptChanged;
                _viewModel.FilesChanged -= OnSessionFilesChanged;
            }

            _viewModel = value;
            _predictor = string.IsNullOrEmpty(value.ProjectPath) ? null : new ComposerPredictor(value.ProjectPath);
            _fedContext.Clear();
            _contextDirty = true;
            _viewModel.Items.CollectionChanged += OnTranscriptChanged;
            _viewModel.FilesChanged += OnSessionFilesChanged;
            HidePrediction();
            _viewModel.PropertyChanged += OnViewModelPropertyChanged;
            _viewModel.Suggestions.CollectionChanged += OnSuggestionsChanged;
            _viewModel.Attachments.CollectionChanged += OnAttachmentsChanged;
            ShowViewModelDraft();
            _showLatestTranscript = true;
            Transcript.ItemsSource = value.Items;
            SessionPanel.Session = value;
            Bindings.Update();
            QueueInitialTranscriptPosition();
        }
    }

    private static void AnswerFeatureJump(object sender, FeatureJumpChoice choice)
    {
        if (((FrameworkElement)sender).Tag is FeatureJumpItem item)
        {
            item.Choose(choice);
        }
    }

    private void OnFeatureJumpClick(object sender, RoutedEventArgs e) => AnswerFeatureJump(sender, FeatureJumpChoice.Jump);

    private void OnFeatureJumpNewClick(object sender, RoutedEventArgs e) => AnswerFeatureJump(sender, FeatureJumpChoice.New);

    private void OnFeatureJumpStayClick(object sender, RoutedEventArgs e) => AnswerFeatureJump(sender, FeatureJumpChoice.Stay);

    private void OnViewModelPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is null or nameof(ChatViewModel.Draft))
        {
            ShowViewModelDraft();
        }
    }

    private void QueueInitialTranscriptPosition()
    {
        if (!_showLatestTranscript || _showLatestQueued || !TranscriptEnd.IsLoaded ||
            _viewModel is not { Items.Count: > 0 })
        {
            return;
        }

        // History is replayed as a batch. Bring the measured end into view once all rows
        // are bound, then let the scroller anchor the streaming tail or the history in view.
        _showLatestQueued = DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            _showLatestQueued = false;
            if (!TranscriptEnd.IsLoaded || _viewModel is not { Items.Count: > 0 }) return;

            _showLatestTranscript = false;
            SetFollowTail(true);
            TranscriptEnd.UpdateLayout();
            TranscriptEnd.StartBringIntoView(new BringIntoViewOptions
            {
                AnimationDesired = false,
                VerticalAlignmentRatio = 1,
            });
        });
    }

    private void OnChatScrollerViewChanged(object? sender, ScrollViewerViewChangedEventArgs e)
    {
        var offset = ChatScroller.VerticalOffset;
        if (offset > _lastScrollOffset)
            ResumeFollowAtEnd();
        _lastScrollOffset = offset;
    }

    private void OnChatScrollerWheel(object sender, PointerRoutedEventArgs e)
    {
        var wheel = e.GetCurrentPoint(ChatScroller).Properties;
        if (wheel.IsHorizontalMouseWheel || wheel.MouseWheelDelta <= 0) return;

        for (var element = e.OriginalSource as DependencyObject; element is not null; element = VisualTreeHelper.GetParent(element))
        {
            if (ReferenceEquals(element, ChatScroller))
            {
                SetFollowTail(false);
                return;
            }

            if (element is ScrollViewer { VerticalScrollMode: not ScrollMode.Disabled, VerticalOffset: > 0.5 })
                return;
        }
    }

    private void OnChatScrollerPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        ScrollBar? bar = null;
        for (var element = e.OriginalSource as DependencyObject; element is not null; element = VisualTreeHelper.GetParent(element))
        {
            bar ??= element as ScrollBar;
            if (element is ScrollViewer viewer)
            {
                if (ReferenceEquals(viewer, ChatScroller) && bar is not null)
                {
                    _draggingScrollBar = true;
                    SetFollowTail(false);
                }

                return;
            }
        }
    }

    private void OnChatScrollerPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_draggingScrollBar) return;
        _draggingScrollBar = false;
        ResumeFollowAtEnd();
    }

    private void OnChatScrollerKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key is not (VirtualKey.Up or VirtualKey.PageUp or VirtualKey.Home)) return;

        for (var element = e.OriginalSource as DependencyObject; element is not null; element = VisualTreeHelper.GetParent(element))
        {
            if (element is ScrollViewer viewer)
            {
                if (ReferenceEquals(viewer, ChatScroller)) SetFollowTail(false);
                return;
            }
        }
    }

    private void ResumeFollowAtEnd()
    {
        if (!_draggingScrollBar && !_panningTranscript && ChatScroller.ScrollableHeight - ChatScroller.VerticalOffset <= FollowThreshold)
        {
            SetFollowTail(true);
            FollowTail();
        }
    }

    private void SetFollowTail(bool follow)
    {
        if (_followTail == follow) return;
        _followTail = follow;
        ChatScroller.VerticalAnchorRatio = follow ? 1 : 0;
    }

    private void FollowTail()
    {
        if (!_followTail || _followQueued || _showLatestTranscript) return;

        // Low priority so the grown row is measured first; one snap per burst of deltas.
        _followQueued = DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            _followQueued = false;
            if (!_followTail || _showLatestTranscript || !ChatScroller.IsLoaded) return;
            if (ChatScroller.ScrollableHeight - ChatScroller.VerticalOffset < 0.5) return;
            ChatScroller.ChangeView(null, ChatScroller.ScrollableHeight, null, disableAnimation: true);
        });
    }

    private void OnBriefingToggleClick(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).Tag is FeatureBriefingItem briefing)
        {
            briefing.IsExpanded = !briefing.IsExpanded;
        }
    }

    private void OnHandoffBriefToggleClick(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).Tag is HandoffBriefItem brief)
        {
            brief.IsExpanded = !brief.IsExpanded;
        }
    }

    private async void OnBriefingBackClick(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).Tag is FeatureBriefingItem { BackAction: { } back })
        {
            await back();
        }
    }

    private void OnExpandActivityClick(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).Tag is HiddenActivityItem placeholder)
        {
            ViewModel.LoadActivity(placeholder);
        }
    }

    /// <summary>The feature's whole log, newest page first, read only when asked for: a chat never loads it by itself.</summary>
    private async void OnViewFeatureHistoryClick(object sender, RoutedEventArgs e)
    {
        const int page = 150;
        var count = page;

        var text = new TextBlock { TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true, FontSize = 12 };
        var more = new HyperlinkButton { Content = "Load earlier", Padding = new Thickness(0), Visibility = Visibility.Collapsed };
        var body = new StackPanel { Spacing = 8, Width = 560, Children = { more, text } };
        var scroller = new ScrollViewer { MaxHeight = 480, Content = body };

        void Load()
        {
            var (history, hasMore) = ViewModel.FeatureHistoryText(count);
            text.Text = history.Length > 0 ? history : "Nothing recorded for this history yet.";
            more.Visibility = hasMore ? Visibility.Visible : Visibility.Collapsed;
        }

        more.Click += (_, _) =>
        {
            count += page;
            Load();
        };

        Load();
        await AppDialog.Apply(new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = ViewModel.FeatureName,
            Content = scroller,
            CloseButtonText = "Close",
            DefaultButton = ContentDialogButton.Close,
        }, DialogTone.Info, AppDialog.Glyphs.History).ShowAsync();
    }

    private static void SetClipboardText(string text)
    {
        try
        {
            var package = new DataPackage();
            package.SetText(text);
            Clipboard.SetContent(package);
        }
        catch (Exception)
        {
        }
    }

    private void OnCopyAssistantTextClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: AssistantMessageItem item } && !string.IsNullOrEmpty(item.Text))
        {
            SetClipboardText(item.Text);
        }
    }

    private void OnCopyUserTextClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: UserMessageItem item } && !string.IsNullOrEmpty(item.Text))
        {
            SetClipboardText(item.Text);
        }
    }

    private void OnCopyToolCommandClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: ToolCallItem item } && !string.IsNullOrEmpty(item.Command))
        {
            SetClipboardText(item.Command);
        }
    }

    private void OnCopyToolOutputClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: ToolCallItem item } && !string.IsNullOrEmpty(item.Output))
        {
            SetClipboardText(item.Output);
        }
    }

    private void OnStarterPromptClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string prompt } && ViewModel is not null)
        {
            ViewModel.Draft = prompt;
            _draftBox.Focus(FocusState.Programmatic);
            _draftBox.SelectionStart = _draftBox.Text.Length;
            _draftBox.SelectionLength = 0;
        }
    }

    private void OnToolFileClick(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).Tag is ToolCallItem { PrimaryFile: { } file } call)
        {
            ToolFileRequested?.Invoke(this, new ToolFileRequestEventArgs(file.Path, file.IsEdit, file.IsEdit ? call.Diff : null));
        }
    }

    /// <summary>"Open in diff tab" under an inline diff.</summary>
    private void OnOpenToolDiffClick(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).Tag is ToolCallItem { Diff: { } diff } call)
        {
            ToolFileRequested?.Invoke(this, new ToolFileRequestEventArgs(call.PrimaryFile?.Path ?? diff.Path, isEdit: true, diff));
        }
    }

    private void OnOpenPlanClick(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).Tag is ToolCallItem call)
        {
            PlanOpenRequested?.Invoke(this, call);
        }
    }


    /// <summary>A background task in the tray above the composer: peek at its output.</summary>
    private void OnTrayTaskClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is RunningTaskItem task)
        {
            RunningTaskPeekRequested?.Invoke(this, task);
        }
    }

    private async void OnTrayStopTaskClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: RunningTaskItem task } && ViewModel is { } chat)
        {
            await chat.StopTaskAsync(task);
        }
    }

    /// <summary>A step's row: fold or unfold its body. Once done by hand, the step stays as the reader left it.</summary>
    private void OnToolToggleClick(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).Tag is ToolCallItem call)
        {
            call.ToggleExpanded();
        }
    }

    private void OnToolParameterClick(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).Tag is ToolCallItem { CanPeekParameter: true } call)
        {
            TaskPeekRequested?.Invoke(this, call);
        }
    }

    /// <summary>A task parameter was clicked: the workspace opens its peek pane.</summary>
    public event EventHandler<ToolCallItem>? TaskPeekRequested;

    /// <summary>A turn's header: opens the folded timeline, or folds it again.</summary>
    private void OnTurnToggleClick(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).Tag is TurnActivityItem turn)
        {
            ViewModel.ToggleTurn(turn);
        }
    }

    private void OnExploreToggleClick(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).Tag is ExploreGroupStep group)
        {
            group.IsExpanded = !group.IsExpanded;
        }
    }

    // Inline approval: the card under the tool call is the whole dialog.
    private void OnApprovalAllow(object sender, RoutedEventArgs e) =>
        RespondToApproval(((FrameworkElement)sender).Tag as ApprovalRequestItem, ApprovalDecision.Allow());

    /// <summary>Allows this confirmation and the rest of the turn's, so the agent carries on unattended.</summary>
    private void OnApprovalAllowTurn(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).Tag is ApprovalRequestItem approval)
        {
            ViewModel.AllowRestOfTurn(approval.RequestId);
            DispatcherQueue.TryEnqueue(FocusDraft);
        }
    }

    private void OnApprovalDeny(object sender, RoutedEventArgs e) =>
        RespondToApproval(
            ((FrameworkElement)sender).Tag as ApprovalRequestItem,
            ApprovalDecision.Deny("The user denied this from Codale."));

    /// <summary>A question the reader chose not to answer: the agent carries on without it.</summary>
    private void OnApprovalSkip(object sender, RoutedEventArgs e) =>
        RespondToApproval(
            ((FrameworkElement)sender).Tag as ApprovalRequestItem,
            ApprovalDecision.Deny("The user chose not to answer. Continue with your best judgement."));

    private void OnApprovalStartRevise(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).Tag is ApprovalRequestItem approval)
        {
            approval.IsRevising = true;
        }
    }

    private void OnQuestionNext(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).Tag is ApprovalRequestItem approval)
        {
            approval.Next();
            if (sender is FrameworkElement el)
            {
                FocusPromptCardPositiveButton(el);
            }
        }
    }

    private void OnQuestionBack(object sender, RoutedEventArgs e) =>
        (((FrameworkElement)sender).Tag as ApprovalRequestItem)?.Back();

    /// <summary>
    /// Keyboard on the question card: 1-9 pick an answer, Enter moves on (or submits
    /// on the last question), Esc skips. Typing in the "Other" box is left alone.
    /// </summary>
    private void OnQuestionCardKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (((FrameworkElement)sender).Tag is not ApprovalRequestItem { CurrentQuestion: { } question } approval)
        {
            return;
        }

        var typing = e.OriginalSource is TextBox;

        if (!typing && e.Key is >= VirtualKey.Number1 and <= VirtualKey.Number9 or >= VirtualKey.NumberPad1 and <= VirtualKey.NumberPad9)
        {
            var index = e.Key >= VirtualKey.NumberPad1 ? e.Key - VirtualKey.NumberPad1 : e.Key - VirtualKey.Number1;
            if (index < question.Options.Count)
            {
                question.Toggle(question.Options[index]);
                e.Handled = true;
            }

            return;
        }

        switch (e.Key)
        {
            case VirtualKey.Enter when approval.IsLast && approval.CanSubmit:
                ViewModel.RespondToAskUserQuestion(approval);
                DispatcherQueue.TryEnqueue(FocusDraft);
                e.Handled = true;
                break;

            case VirtualKey.Enter when !approval.IsLast && approval.CanAdvance:
                approval.Next();
                if (sender is FrameworkElement card)
                {
                    DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => FindPositiveButton(card)?.Focus(FocusState.Programmatic));
                }
                e.Handled = true;
                break;

            case VirtualKey.Escape when !typing:
                OnApprovalSkip(sender, e);
                e.Handled = true;
                break;
        }
    }

    private void OnQuestionCardLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement card)
        {
            HookPromptCardFocus(card);
        }
    }

    private void OnQuestionOptionsLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is not ContentControl options || !_hookedCards.TryAdd(options, new object())) return;

        options.RegisterPropertyChangedCallback(ContentControl.ContentProperty, (_, _) =>
        {
            for (var element = VisualTreeHelper.GetParent(options); element is not null; element = VisualTreeHelper.GetParent(element))
            {
                if (element is not ScrollViewer viewer) continue;
                viewer.ChangeView(null, 0, null, true);
                break;
            }
        });
    }

    private void OnPlanCardLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement card)
        {
            HookPromptCardFocus(card);
        }
    }

    private void OnPermissionCardLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement card)
        {
            HookPromptCardFocus(card);
        }
    }

    private void OnPermissionCardKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (((FrameworkElement)sender).Tag is not ApprovalRequestItem approval)
        {
            return;
        }

        switch (e.Key)
        {
            case VirtualKey.Enter when Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift)
                .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down):
                ViewModel.AllowRestOfTurn(approval.RequestId);
                DispatcherQueue.TryEnqueue(FocusDraft);
                e.Handled = true;
                break;

            case VirtualKey.Enter:
                RespondToApproval(approval, ApprovalDecision.Allow());
                e.Handled = true;
                break;

            case VirtualKey.Escape:
                RespondToApproval(approval, ApprovalDecision.Deny("The user denied this from Codale."));
                e.Handled = true;
                break;
        }
    }

    private void OnPlanCardKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (((FrameworkElement)sender).Tag is not ApprovalRequestItem approval)
        {
            return;
        }

        var typing = e.OriginalSource is TextBox;
        if (typing)
        {
            if (e.Key is VirtualKey.Escape)
            {
                approval.IsRevising = false;
                e.Handled = true;
            }
            return;
        }

        switch (e.Key)
        {
            case VirtualKey.Enter:
                ViewModel.RespondToApproval(
                    approval.RequestId,
                    new ApprovalDecision { Behavior = ApprovalBehavior.Allow, SwitchToMode = "manual" });
                DispatcherQueue.TryEnqueue(FocusDraft);
                e.Handled = true;
                break;

            case VirtualKey.Escape:
                ViewModel.RespondToApproval(
                    approval.RequestId,
                    ApprovalDecision.Deny("The user declined this plan from Codale."));
                DispatcherQueue.TryEnqueue(FocusDraft);
                e.Handled = true;
                break;
        }
    }

    /// <summary>
    /// When an approval prompt card appears (permission, question, or plan), automatically
    /// focus its positive/accent button so the user can immediately press Enter to accept
    /// or Esc to decline, without having to grab the mouse.
    /// </summary>
    private void HookPromptCardFocus(FrameworkElement card)
    {
        if (!_hookedCards.TryAdd(card, new object()))
        {
            return;
        }

        void FocusIfShown()
        {
            if (card.Visibility != Visibility.Visible ||
                (_draftBox.FocusState != FocusState.Unfocused && _draftBox.Text.Length > 0))
            {
                return;
            }

            void TryFocus()
            {
                if (card.Visibility != Visibility.Visible)
                {
                    return;
                }

                var btn = FindPositiveButton(card);
                btn?.Focus(FocusState.Programmatic);
            }

            DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, TryFocus);
        }

        card.RegisterPropertyChangedCallback(VisibilityProperty, (_, _) => FocusIfShown());
        FocusIfShown();
    }

    private void FocusPromptCardPositiveButton(FrameworkElement element)
    {
        for (DependencyObject? current = element; current is not null; current = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(current))
        {
            if (current is Border { Tag: ApprovalRequestItem } card)
            {
                DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => FindPositiveButton(card)?.Focus(FocusState.Programmatic));
                break;
            }
        }
    }

    private static Button? FindPositiveButton(DependencyObject root)
    {
        Button? accentButton = null;
        Button? fallbackButton = null;

        void Traverse(DependencyObject parent)
        {
            var count = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChildrenCount(parent);
            for (var i = 0; i < count; i++)
            {
                var child = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChild(parent, i);
                if (child is Button b && b.Visibility == Visibility.Visible && b.IsEnabled)
                {
                    if (b.Tag is not ApprovalQuestionOption and not SuggestionOption)
                    {
                        var text = b.Content as string;
                        if (text is not null &&
                            (string.Equals(text, "Allow", StringComparison.OrdinalIgnoreCase) ||
                             // The plan card's safe default, not the first "Accept · …" (it sits last now).
                             text.StartsWith("Accept · review", StringComparison.OrdinalIgnoreCase) ||
                             string.Equals(text, "Submit", StringComparison.OrdinalIgnoreCase) ||
                             string.Equals(text, "Next", StringComparison.OrdinalIgnoreCase)))
                        {
                            accentButton = b;
                            return;
                        }

                        if (Application.Current.Resources.TryGetValue("AccentButtonStyle", out var styleObj) &&
                            b.Style == styleObj as Style)
                        {
                            accentButton = b;
                            return;
                        }

                        fallbackButton ??= b;
                    }
                }

                Traverse(child);
                if (accentButton is not null)
                {
                    return;
                }
            }
        }

        Traverse(root);
        return accentButton ?? fallbackButton;
    }

    private void OnApprovalSuggestion(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).Tag is SuggestionOption option)
        {
            ViewModel.RespondToApproval(
                option.RequestId,
                new ApprovalDecision { Behavior = ApprovalBehavior.Allow, AcceptedSuggestion = option.Suggestion });
        }
    }

    /// <summary>
    /// Plan flow: "Accept (edit mode)" / "Accept (auto)" approve the plan and put the
    /// session straight into the chosen work mode, so the follow-up turn runs under it.
    /// The parameter is a host mode id ("manual", <see cref="ChatViewModel.AutomaticMode"/>, "auto");
    /// the CLI half is translated at the switch, not stored raw.
    /// </summary>
    private void OnApprovalPlanAccept(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).Tag is ApprovalRequestItem approval &&
            ((ButtonBase)sender).CommandParameter is string mode)
        {
            ViewModel.RespondToApproval(
                approval.RequestId,
                new ApprovalDecision { Behavior = ApprovalBehavior.Allow, SwitchToMode = mode });
            DispatcherQueue.TryEnqueue(FocusDraft);
        }
    }

    /// <summary>
    /// Plan flow: "Revise plan" refuses the plan but tells the model why, so it comes
    /// back with a revision instead of stopping.
    /// </summary>
    private void OnApprovalRevise(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).Tag is ApprovalRequestItem approval)
        {
            var feedback = approval.RevisionFeedback.Trim();
            var message = feedback.Length > 0
                ? $"The user reviewed the plan and asked for revisions: {feedback}"
                : "The user reviewed the plan and asked for revisions before it is executed. Revise the plan and present it again.";

            ViewModel.RespondToApproval(
                approval.RequestId,
                new ApprovalDecision { Behavior = ApprovalBehavior.Deny, Message = message });
        }
    }

    /// <summary>Answer row on an AskUserQuestion card; the question normalises siblings.</summary>
    private void OnQuestionOptionClick(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).Tag is ApprovalQuestionOption option)
        {
            option.Owner?.Toggle(option);

            if (sender is FrameworkElement el)
            {
                FocusPromptCardPositiveButton(el);
            }
        }
    }

    private void OnApprovalSubmitAnswers(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).Tag is ApprovalRequestItem approval)
        {
            ViewModel.RespondToAskUserQuestion(approval);
            DispatcherQueue.TryEnqueue(FocusDraft);
        }
    }

    private void RespondToApproval(ApprovalRequestItem? approval, ApprovalDecision decision)
    {
        if (approval is not null)
        {
            ViewModel.RespondToApproval(approval.RequestId, decision);
            DispatcherQueue.TryEnqueue(FocusDraft);
        }
    }

    private void OnDraftKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (!_draftBox.IsEnabled) return;
        if (e.Key is VirtualKey.Space && KeyChord.FromKeyPress(e.Key) is { Ctrl: true, Shift: false, Alt: false }
            && _draftBox.SelectionLength == 0
            && ComposerCompletion.FindToken(_draftBox.Text, Math.Min(_draftBox.SelectionStart, _draftBox.Text.Length)) is not null)
        {
            e.Handled = true;
            _suggestArmed = true;
            ViewModel.Draft = _draftBox.Text;
            ViewModel.UpdateSuggestions(_draftBox.SelectionStart);
            ShowSuggestions();
            return;
        }
        // Tab accepts the highlighted / or @ row like Enter does, but only completes it:
        // a command is not sent, so its arguments can still be typed.
        if (e.Key is VirtualKey.Tab && IsSuggestOpen && SuggestList.SelectedItem is SuggestionItem picked)
        {
            e.Handled = true;
            ApplySuggestion(picked);

            return;
        }

        // Tab takes the prediction at the caret: the rest of the word, or the spelling fix.
        if (e.Key is VirtualKey.Tab && !IsSuggestOpen && _prediction is not null && !KeyChord.AnyModifierDown())
        {
            e.Handled = true;
            AcceptPrediction();
            return;
        }

        if (e.Key is VirtualKey.Escape && _prediction is { } shown)
        {
            e.Handled = true;
            _dismissedPrediction = DismissKey(shown);
            HidePrediction();
            return;
        }

        // Tab (or Right) in an empty composer takes the suggested next prompt.
        if (e.Key is VirtualKey.Tab or VirtualKey.Right && !IsSuggestOpen && ViewModel.AcceptSuggestion())
        {
            e.Handled = true;
            _draftBox.SelectionStart = _draftBox.Text.Length;
            return;
        }

        if (e.Key is VirtualKey.Escape)
        {
            if (IsSuggestOpen)
            {
                e.Handled = true;
                CloseSuggestions();
                return;
            }

            if (string.IsNullOrWhiteSpace(_draftBox.Text) && ViewModel.DeclineActiveApproval())
            {
                e.Handled = true;
                DispatcherQueue.TryEnqueue(FocusDraft);
                return;
            }
        }

        if (e.Key is VirtualKey.Up or VirtualKey.Down && IsSuggestOpen)
        {
            e.Handled = true;
            MoveSuggestion(e.Key == VirtualKey.Down ? 1 : -1);
            return;
        }
    }

    private void OnEnterAccelerator(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        if (!_draftBox.IsEnabled) return;

        // With the popup up, Enter completes the selected row for review before sending.
        if (IsSuggestOpen && SuggestList.SelectedItem is SuggestionItem suggestion)
        {
            ApplySuggestion(suggestion);

            return;
        }

        CloseSuggestions();

        if (string.IsNullOrWhiteSpace(_draftBox.Text) && ViewModel.AcceptActiveApproval())
        {
            DispatcherQueue.TryEnqueue(FocusDraft);
            return;
        }

        ExecuteIfCan(ViewModel.SendCommand);
    }

    private void OnPlanEnterAccelerator(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        if (!_draftBox.IsEnabled) return;
        CloseSuggestions();
        ExecuteIfCan(ViewModel.SendPlanCommand);
    }

    private static void ExecuteIfCan(ICommand? command)
    {
        if (command?.CanExecute(null) == true)
        {
            command.Execute(null);
        }
    }

    /// <summary>A composer state for undo: the text, the caret, and which runs of it were pills.</summary>
    private readonly record struct DraftSnapshot(string Text, int Caret, IReadOnlySet<string>? Pills = null);

    private const int MaxDraftHistory = 200;
    private static readonly TimeSpan DraftCoalesceWindow = TimeSpan.FromMilliseconds(900);

    private readonly List<DraftSnapshot> _draftUndo = [];
    private readonly List<DraftSnapshot> _draftRedo = [];
    private DraftSnapshot _draftLast = new("", 0);
    private DateTime _draftLastChange;
    private bool _restoringDraft;

    /// <summary>
    /// The composer keeps its own history: the text is rewritten programmatically
    /// (suggestions, paste, send), which leaves the TextBox's native undo unreliable.
    /// Quick single-character typing coalesces into one step.
    /// </summary>
    private void RecordDraftChange()
    {
        var text = _draftBox.Text;
        if (_restoringDraft || text == _draftLast.Text)
        {
            return;
        }

        var now = DateTime.UtcNow;
        var small = Math.Abs(text.Length - _draftLast.Text.Length) <= 1;
        var coalesce = small && _draftUndo.Count > 0 && now - _draftLastChange < DraftCoalesceWindow;
        if (!coalesce)
        {
            _draftUndo.Add(_draftLast);
            if (_draftUndo.Count > MaxDraftHistory)
            {
                _draftUndo.RemoveAt(0);
            }
        }

        _draftRedo.Clear();
        _draftLast = CurrentDraft();
        _draftLastChange = now;
    }

    private void RestoreDraft(DraftSnapshot snapshot)
    {
        _restoringDraft = true;
        try
        {
            _draftBox.SetText(snapshot.Text, Math.Min(snapshot.Caret, snapshot.Text.Length),
                pill => snapshot.Pills?.Contains(pill.Text) == true);
            _draftLast = snapshot;
            _draftLastChange = default;
        }
        finally
        {
            _restoringDraft = false;
        }
    }

    private void OnUndoAccelerator(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        if (_draftUndo.Count == 0)
        {
            return;
        }

        var current = CurrentDraft();
        var previous = _draftUndo[^1];
        _draftUndo.RemoveAt(_draftUndo.Count - 1);
        _draftRedo.Add(current);
        RestoreDraft(previous);
    }

    private void OnRedoAccelerator(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        if (_draftRedo.Count == 0)
        {
            return;
        }

        var current = CurrentDraft();
        var next = _draftRedo[^1];
        _draftRedo.RemoveAt(_draftRedo.Count - 1);
        _draftUndo.Add(current);
        RestoreDraft(next);
    }

    private DraftSnapshot CurrentDraft() =>
        new(_draftBox.Text, _draftBox.SelectionStart, _draftBox.Pills.Select(p => p.Text).ToHashSet(StringComparer.Ordinal));

    private void OnDraftTextChanged(object? sender, EventArgs e)
    {
        RecordDraftChange();
        if (!_showingViewModelDraft)
        {
            ReconcileAttachments();
        }

        RefreshSuggestions();
    }

    private void OnDraftSelectionChanged(object? sender, EventArgs e) => RefreshSuggestions();

    /// <summary>Set while the composer is being made to show <see cref="ChatViewModel.Draft"/>.</summary>
    private bool _showingViewModelDraft;

    /// <summary>
    /// The view model set the draft itself (a restored prompt, a starter, a cleared composer
    /// after sending): show it, with its mentions and links as pills.
    /// </summary>
    private void ShowViewModelDraft()
    {
        if (_viewModel is null || _draftBox is null)
        {
            return;
        }

        var draft = ViewModel.Draft ?? "";
        if (draft.Replace("\r\n", "\r").Replace('\n', '\r') == _draftBox.Text)
        {
            return;
        }

        _showingViewModelDraft = true;
        _suppressSuggestions = true;
        try
        {
            CloseSuggestions();
            var attached = ViewModel.Attachments.Select(a => AttachmentMention(a.Path)).ToHashSet(StringComparer.Ordinal);
            _draftBox.SetText(draft, draft.Length, pill => attached.Contains(pill.Text));
        }
        finally
        {
            _suppressSuggestions = false;
            _showingViewModelDraft = false;
        }

        // No pills for the attachments still listed: sending clears the draft before the
        // attachment list, and a restored prompt adds its attachments after the text, each
        // reaching OnAttachmentsChanged, which finds the pill its mention already made.
    }

    /// <summary>Attachments the user took out of the text, by mention, so undo can bring them back.</summary>
    private readonly Dictionary<string, string> _detachedAttachments = [with(StringComparer.Ordinal)];

    /// <summary>Set while <see cref="ReconcileAttachments"/> changes the attachment list to match the text.</summary>
    private bool _reconciling;

    /// <summary>
    /// An attachment lives as its pill: deleting the pill drops the attachment, and a pill that
    /// comes back (undo, redo) brings its attachment back.
    /// </summary>
    private void ReconcileAttachments()
    {
        if (_viewModel is null)
        {
            return;
        }

        var mentioned = _draftBox.Pills.Select(p => p.Text).ToHashSet(StringComparer.Ordinal);
        _reconciling = true;
        try
        {
            foreach (var attachment in ViewModel.Attachments.ToList())
            {
                var mention = AttachmentMention(attachment.Path);
                if (!mentioned.Contains(mention))
                {
                    _detachedAttachments[mention] = attachment.Path;
                    ViewModel.RemoveAttachment(attachment);
                }
            }

            foreach (var mention in mentioned)
            {
                if (_detachedAttachments.Remove(mention, out var path) &&
                    !ViewModel.Attachments.Any(a => string.Equals(a.Path, path, StringComparison.OrdinalIgnoreCase)))
                {
                    ViewModel.TryAddAttachment(path);
                }
            }
        }
        finally
        {
            _reconciling = false;
        }
    }

    /// <summary>
    /// Every way a file gets attached - picker, paste, drop, the file tree's "Attach to chat" -
    /// ends here: the attachment shows as a pill at the caret, unless its pill is already there.
    /// </summary>
    private void OnAttachmentsChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
    {
        if (_reconciling || e.NewItems is null)
        {
            return;
        }

        foreach (ComposerAttachment attachment in e.NewItems)
        {
            EnsureAttachmentPill(attachment);
        }
    }

    private void EnsureAttachmentPill(ComposerAttachment attachment)
    {
        var mention = AttachmentMention(attachment.Path);
        _detachedAttachments.Remove(mention);
        if (_draftBox.Pills.Any(p => p.Text == mention))
        {
            return;
        }

        // A restored prompt sets its text before re-adding its attachments: the mention is
        // already there as words, and becomes the pill rather than getting a second one.
        if (Codale.Core.Text.PromptPills.Find(_draftBox.Text).Any(p => p.Text == mention))
        {
            _draftBox.MakePills(p => p.Text == mention);
            return;
        }

        InsertMentionsAtCaret([mention]);
    }

    /// <summary>A click on an attachment pill previews it, as the chips above the box used to.</summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Style", "IDE0060", Justification = "Event handler: the signature is fixed by the event delegate.")]
    private async void OnComposerPillInvoked(object? sender, PromptPill pill)
    {
        var attachment = ViewModel.Attachments.FirstOrDefault(a => AttachmentMention(a.Path) == pill.Text);
        await PromptPillVisuals.OpenAsync(XamlRoot, pill.Kind, pill.Title, attachment?.Path);
    }

    /// <summary>Set while a paste rewrites the draft: the suggestion popup must neither open nor
    /// be reshaped mid-edit (a second pasted image arrives with the @-popup of the first still live).</summary>
    private bool _suppressSuggestions;

    private void RefreshSuggestions()
    {
        if (_viewModel is null || SuggestPopup is null) return;
        if (_suppressSuggestions)
        {
            ViewModel.Draft = _draftBox.Text;
            return;
        }

        // The draft stays current at once (Enter sends it); the popup waits for the edit to
        // settle, since one keystroke raises both TextChanged and SelectionChanged.
        ViewModel.Draft = _draftBox.Text;
        if (_suggestionRefreshQueued)
        {
            return;
        }

        _suggestionRefreshQueued = true;
        if (!DispatcherQueue.TryEnqueue(RunSuggestionRefresh))
        {
            RunSuggestionRefresh();
        }
    }

    private bool _suggestionRefreshQueued;

    private void RunSuggestionRefresh()
    {
        _suggestionRefreshQueued = false;
        if (_viewModel is null || SuggestPopup is null || _suppressSuggestions)
        {
            return;
        }

        // The / and @ lists open from their buttons or Ctrl+Space; typing the trigger is just text. Once
        // open, typing filters the list, and moving off the token closes it.
        if (_suggestArmed)
        {
            var text = _draftBox.Text;
            if (ComposerCompletion.FindToken(text, Math.Min(_draftBox.SelectionStart, text.Length)) is null)
            {
                CloseSuggestions();
            }
            else
            {
                ViewModel.UpdateSuggestions(_draftBox.SelectionStart);
                ShowSuggestions();
            }
        }

        UpdatePrediction();
    }

    /// <summary>Set when suggestions are requested; the list may show until it is closed.</summary>
    private bool _suggestArmed;

    private ComposerPredictor? _predictor;

    /// <summary>The prediction on screen, in <see cref="PromptEditor.Text"/> offsets.</summary>
    private ComposerPrediction? _prediction;

    /// <summary>Esc on a prediction keeps that one away until the word changes.</summary>
    private string? _dismissedPrediction;

    private static string DismissKey(ComposerPrediction p) => $"{p.Start}:{p.Length}:{p.Replacement}";

    /// <summary>
    /// Follows the caret: keeps a completion the user is typing along with, then asks the predictor
    /// (off the UI thread) for the current word. A stale answer is dropped when it lands.
    /// </summary>
    private void UpdatePrediction()
    {
        if (_predictor is null || !CanPredict(out var text, out var caret))
        {
            HidePrediction();
            return;
        }

        FeedPredictorContext();

        // Typing the predicted letters: shrink the ghost at once rather than wait for the answer.
        // Ordinal: the ghost only ever extends exactly what was typed, so a letter in another case is a different word.
        if (_prediction is { IsCorrection: false } shown &&
            PromptWords.Before(text, caret) is { } word && word.Start == shown.Start &&
            word.Length < shown.Replacement.Length &&
            shown.Replacement.StartsWith(word.Text, StringComparison.Ordinal))
        {
            ShowPrediction(shown with { Length = word.Length });
        }
        else if (_prediction is not null)
        {
            HidePrediction();
        }

        var predictor = _predictor;
        predictor.Request(text, caret, prediction => DispatcherQueue.TryEnqueue(() =>
        {
            if (!ReferenceEquals(predictor, _predictor) || !CanPredict(out var nowText, out var nowCaret) ||
                nowText != text || nowCaret != caret)
            {
                return;
            }

            if (prediction is null || DismissKey(prediction) == _dismissedPrediction)
            {
                HidePrediction();
                return;
            }

            ShowPrediction(prediction);
        }));
    }

    /// <summary>Transcript items (and finished tool calls) already handed to the predictor.</summary>
    private readonly HashSet<object> _fedContext = [with(ReferenceEqualityComparer.Instance)];

    private bool _contextDirty = true;
    private long _contextFedAt;

    private void OnTranscriptChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action == NotifyCollectionChangedAction.Reset)
        {
            _fedContext.Clear();
            _predictor?.ResetSession();
            _showLatestTranscript = true;
        }

        QueueInitialTranscriptPosition();

        _contextDirty = true;
    }

    private void OnSessionFilesChanged(object? sender, EventArgs e) => _contextDirty = true;

    /// <summary>
    /// Hands the predictor this session's words it has not seen yet: sent prompts, finished replies,
    /// and the files and code the agent touched. Only references are gathered here; the worker reads them.
    /// A streaming reply or a running tool is picked up on a later pass, once it is final.
    /// </summary>
    private void FeedPredictorContext()
    {
        if (_predictor is not { } predictor || _viewModel is null)
        {
            return;
        }

        var now = Environment.TickCount64;
        if (!_contextDirty && now - _contextFedAt < 3000)
        {
            return;
        }

        _contextDirty = false;
        _contextFedAt = now;
        foreach (var item in _viewModel.Items)
        {
            switch (item)
            {
                case UserMessageItem user when _fedContext.Add(user):
                    predictor.Feed(user.Text, VocabularySource.User);
                    break;
                case AssistantMessageItem reply:
                    FeedReply(predictor, reply);
                    break;
                case TurnActivityItem turn:
                    foreach (var step in turn.Steps)
                    {
                        if (step is AssistantMessageItem narration)
                        {
                            FeedReply(predictor, narration);
                        }
                    }

                    foreach (var tool in turn.AllTools)
                    {
                        FeedTool(predictor, tool);
                    }

                    break;
                case ToolCallItem tool:
                    FeedTool(predictor, tool);
                    break;
            }
        }
    }

    private void FeedReply(ComposerPredictor predictor, AssistantMessageItem reply)
    {
        if (!reply.IsStreaming && reply.Text.Length > 0 && _fedContext.Add(reply))
        {
            predictor.Feed(reply.Text, VocabularySource.Assistant);
        }
    }

    private void FeedTool(ComposerPredictor predictor, ToolCallItem tool)
    {
        if (!tool.IsFinished || !_fedContext.Add(tool))
        {
            return;
        }

        foreach (var file in tool.Files)
        {
            predictor.Feed(file.Path, VocabularySource.FileName);
        }

        if (tool.Diff is { Hunks.Count: > 0 } diff)
        {
            // An edited file counts again on top of its mention: what the agent changed is the topic.
            predictor.Feed(diff.Path, VocabularySource.FileName);
            var added = string.Join('\n', diff.Hunks
                .SelectMany(h => h.Lines)
                .Where(l => l.Kind == Codale.Git.DiffLineKind.Added)
                .Select(l => l.Text));
            predictor.Feed(added, VocabularySource.Code);
        }
    }

    /// <summary>A prediction only makes sense with a caret (no selection) at the end of a line, in a focused box, with no list open.</summary>
    private bool CanPredict(out string text, out int caret)
    {
        text = "";
        caret = 0;
        if (!_draftBox.IsEnabled || _draftBox.FocusState == FocusState.Unfocused || IsSuggestOpen || _draftBox.SelectionLength != 0)
        {
            return false;
        }

        text = _draftBox.Text;
        caret = _draftBox.SelectionStart;
        return caret == text.Length || text[caret] is '\r' or '\n';
    }

    private void ShowPrediction(ComposerPrediction prediction)
    {
        _prediction = prediction;
        PredictionText.Text = prediction.IsCorrection
            ? "→ " + prediction.Replacement
            : prediction.Replacement[prediction.Length..];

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
        DraftEditor.Document.Selection.GetRect(Microsoft.UI.Text.PointOptions.ClientCoordinates, out var rect, out _);
        rect.Y = DrawnY(rect.Y);
        var padding = DraftEditor.Padding;
        var textWidth = DraftEditor.ActualWidth - padding.Left - padding.Right;
        var viewport = DraftEditor.ActualHeight - padding.Top - padding.Bottom;

        // Scrolled out of view: nothing to sit next to.
        if (rect.Y < -1 || rect.Y > viewport)
        {
            PredictionPanel.Visibility = Visibility.Collapsed;
            return;
        }

        PredictionText.MaxWidth = double.PositiveInfinity;
        PredictionPanel.Measure(new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
        var panelWidth = PredictionPanel.DesiredSize.Width;

        // After the caret, or - when the ghost can't fit before the right edge - at the start
        // of the next line, where the text itself would wrap to.
        var x = rect.X + (prediction.IsCorrection ? 6 : 1);
        var y = rect.Y;
        if (x + panelWidth > textWidth && x > textWidth / 2 && rect.Height > 0)
        {
            x = 0;
            y += rect.Height;
        }

        PredictionText.MaxWidth = Math.Max(40, textWidth - x - 48);
        Canvas.SetLeft(PredictionPanel, padding.Left + x);
        Canvas.SetTop(PredictionPanel, padding.Top + y);
        PredictionPanel.Visibility = Visibility.Visible;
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

        var document = DraftEditor.Document;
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

        _draftScroll = FindDescendant<ScrollViewer>(DraftEditor);
        if (_draftScroll is null)
        {
            return;
        }

        _draftScroll.ViewChanged += (_, _) => PlacePrediction();
        DraftEditor.SizeChanged += (_, _) => PlacePrediction();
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

    private void HidePrediction()
    {
        _prediction = null;
        PredictionPanel?.Visibility = Visibility.Collapsed;
    }

    private void AcceptPrediction()
    {
        if (_prediction is not { } prediction)
        {
            return;
        }

        HidePrediction();
        var text = _draftBox.Text;
        if (prediction.End > text.Length)
        {
            return;
        }

        var caret = _draftBox.SelectionStart;
        var updated = text[..prediction.Start] + prediction.Replacement + text[prediction.End..];
        var newCaret = caret + prediction.Replacement.Length - prediction.Length;
        ApplyDraftEdit(new ComposerCompletion.Edit(updated, newCaret));
    }

    private void OnSuggestionsChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e) =>
        ShowSuggestions();

    private void ShowSuggestions()
    {
        if (_viewModel is null || SuggestPopup is null) return;
        if (_suggestArmed && ViewModel.Suggestions.Count > 0)
        {
            HidePrediction();
            SuggestHeader.Text = ViewModel.Suggestions[0].IsCommand ? "Commands" : "Files";

            if (!IsSuggestOpen)
            {
                SuggestPopup.IsOpen = true;
                PlaceSuggestions();
            }

            // Selection after opening: a closed popup's list has no containers yet.
            SuggestList.SelectedIndex = 0;
            SuggestList.ScrollIntoView(SuggestList.SelectedItem);
        }
        else
        {
            // Not CloseSuggestions: after the @ button the file list may still be loading, and
            // it should open once it lands.
            SuggestPopup.IsOpen = false;
        }
    }

    private void OnSuggestionClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is not SuggestionItem suggestion)
        {
            return;
        }

        ApplySuggestion(suggestion);
    }

    /// <summary>Completes the active token, preserving the rest of the prompt.</summary>
    private void ApplySuggestion(SuggestionItem suggestion)
    {
        var edit = ComposerCompletion.Apply(_draftBox.Text, _draftBox.SelectionStart, suggestion.Insert, suggestion.IsCommand);
        ApplyDraftEdit(edit);
        CloseSuggestions();
    }

    /// <summary>A completion edit: the file it inserts is an "@path" mention in text; attachment pills are kept.</summary>
    private void ApplyDraftEdit(ComposerCompletion.Edit edit)
    {
        var kept = _draftBox.Pills.Select(p => p.Text).ToHashSet(StringComparer.Ordinal);
        _draftBox.SetText(edit.Text, edit.Caret, pill => kept.Contains(pill.Text));
        ViewModel.Draft = _draftBox.Text;
        _draftBox.Focus(FocusState.Programmatic);
        RefreshSuggestions();
    }

    private void MoveSuggestion(int delta)
    {
        var count = ViewModel.Suggestions.Count;
        if (count == 0)
        {
            return;
        }

        SuggestList.SelectedIndex = Math.Clamp(SuggestList.SelectedIndex + delta, 0, count - 1);
        SuggestList.ScrollIntoView(SuggestList.SelectedItem);
    }

    private void CloseSuggestions()
    {
        _suggestArmed = false;
        SuggestPopup.IsOpen = false;
    }

    // Room the approval card needs around its diff: the tool header, the "Open in diff
    // tab" link, the Allow / Deny bar and the spacing between them.
    private const double StatusDiffChrome = 150;
    private const double StatusDiffMin = 96;

    private void OnStatusInteractionPanelSizeChanged(object sender, SizeChangedEventArgs e) => FitStatusDiffs();

    /// <summary>
    /// Caps every scroller nested in the pending-approval area (the diff preview) so
    /// the whole card, its buttons included, fits the area without scrolling it.
    /// </summary>
    private void FitStatusDiffs()
    {
        var budget = Math.Max(StatusDiffMin, StatusInteractionScroller.MaxHeight - StatusDiffChrome);
        foreach (var scroller in DescendantScrollers(StatusInteractionPanel))
        {
            if (Math.Abs(scroller.MaxHeight - budget) > 0.5)
            {
                scroller.MaxHeight = budget;
            }
        }
    }

    private static IEnumerable<ScrollViewer> DescendantScrollers(DependencyObject parent)
    {
        var count = VisualTreeHelper.GetChildrenCount(parent);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is ScrollViewer scroller)
            {
                yield return scroller;
            }

            foreach (var nested in DescendantScrollers(child))
            {
                yield return nested;
            }
        }
    }

    private void OnSuggestPanelSizeChanged(object sender, SizeChangedEventArgs e) => PlaceSuggestions();

    /// <summary>Spans the composer's width and sits just above it; the popup's origin is the composer's top-left.</summary>
    private void PlaceSuggestions()
    {
        if (!SuggestPopup.IsOpen)
        {
            return;
        }

        SuggestPanel.Width = Math.Max(ComposerBorder.ActualWidth, 280);
        SuggestPopup.HorizontalOffset = 0;
        SuggestPopup.VerticalOffset = -SuggestPanel.ActualHeight - 6;
    }

    /// <summary>The / and @ buttons: type the trigger for the user, so the list opens as if they had.</summary>
    private void OnInsertTriggerClick(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).Tag is not string trigger)
        {
            return;
        }

        _suggestArmed = true;
        ApplyDraftEdit(ComposerCompletion.InsertTrigger(
            _draftBox.Text, _draftBox.SelectionStart, _draftBox.SelectionLength, trigger[0]));
    }

    /// <summary>Puts the caret at the end of the prompt box; waits for the tab to load when it was only just shown.</summary>
    public void FocusDraft()
    {
        static void Focus(PromptEditor box)
        {
            if (box.IsEnabled && box.Focus(FocusState.Programmatic))
            {
                box.SelectionStart = box.Text.Length;
            }
        }

        if (IsLoaded)
        {
            Focus(_draftBox);
            return;
        }

        void OnLoaded(object _1, RoutedEventArgs _2)
        {
            Loaded -= OnLoaded;
            DispatcherQueue.TryEnqueue(() => Focus(_draftBox));
        }

        Loaded += OnLoaded;
    }

    internal void AppendSelectionAnnotation(string quote, string note)
    {
        if (_viewModel is null) return;
        var reference = string.Join("\n", quote.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n').Select(line => "> " + line));
        var addition = $"{reference}\n{note}";
        _viewModel.Draft = string.IsNullOrWhiteSpace(_viewModel.Draft)
            ? addition
            : _viewModel.Draft.TrimEnd() + "\n\n" + addition;
    }

    private void OnDraftFocusChanged(object sender, RoutedEventArgs e) =>
        VisualStateManager.GoToState(
            this,
            _draftBox.FocusState == FocusState.Unfocused ? "ComposerUnfocused" : "ComposerFocused",
            useTransitions: false);

    /// <summary>
    /// The composer card is the input: a tap on any of its dead space (padding, empty
    /// text rows, placeholder) puts the caret in the draft. Buttons swallow their own
    /// taps, so they never reach here.
    /// </summary>
    private void OnComposerTapped(object sender, TappedRoutedEventArgs e)
    {
        // Button Click and Tapped are separate routed events. A selector tap must
        // not return focus to the editor while its flyout is opening.
        for (var source = e.OriginalSource as DependencyObject; source is not null && !ReferenceEquals(source, sender);
             source = VisualTreeHelper.GetParent(source))
        {
            if (source is ButtonBase)
            {
                return;
            }
        }

        if (_draftBox.FocusState == FocusState.Unfocused && _draftBox.IsEnabled)
        {
            _draftBox.Focus(FocusState.Pointer);
        }
    }

    private void OnCloseComposerNotice(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: NoticeItem notice }) ViewModel.DismissNotice(notice);
    }

    private async void OnComposerNoticeAction(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: NoticeItem { Action: { } action } notice } && ViewModel.DismissNotice(notice))
        {
            try
            {
                await action();
            }
            catch (Exception ex)
            {
                ViewModel.ComposerNotice = new NoticeItem { Text = ex.Message, Severity = NoticeSeverity.Error };
            }
        }
    }

    private async void OnComposerNoticeSecondaryAction(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: NoticeItem { SecondaryAction: { } action } notice } && ViewModel.DismissNotice(notice))
        {
            try
            {
                await action();
            }
            catch (Exception ex)
            {
                ViewModel.ComposerNotice = new NoticeItem { Text = ex.Message, Severity = NoticeSeverity.Error };
            }
        }
    }

    /// <summary>Where pasted text and images are written, created on demand.</summary>
    private static string PasteDirectory() =>
        Directory.CreateDirectory(Path.Combine(CodalePaths.TempDirectory, "paste")).FullName;

    private async void OnAttachClick(object sender, RoutedEventArgs e)
    {
        var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.ComputerFolder };

        foreach (var type in TurnAttachment.PickerExtensions)
        {
            picker.FileTypeFilter.Add(type);
        }

        // A packaged picker needs to be told which window owns it.
        PickerOwner.Attach(picker, Owner?.WindowHandle);

        // Each attachment shows up as a pill at the caret (OnAttachmentsChanged).
        foreach (var file in await picker.PickMultipleFilesAsync())
        {
            ViewModel.TryAddAttachment(file.Path);
        }
    }

    /// <summary>
    /// Every paste route (Ctrl+V, Shift+Insert, the context menu) lands here. The
    /// decision is made synchronously - Handled set after an await is too late, and
    /// the TextBox would paste as well. Files and images become attachment chips the
    /// way the picker adds them; text, including text that arrives with a bitmap
    /// rendering of itself (Office, browsers), pastes natively.
    /// </summary>
    private void OnDraftPaste(object sender, TextControlPasteEventArgs e)
    {
        if (!_draftBox.IsEnabled) { e.Handled = true; return; }

        // Plain text is the common case, including text copied from rich editors that also
        // publish HTML/RTF. Read it through Win32: Clipboard.GetContent called inside this
        // Paste event has an intermittent native crash in WinUI that managed catches cannot
        // intercept. Defer both the clipboard read and document rewrite until XAML unwinds.
        var files = ClipboardReader.ContainsFiles;
        var text = ClipboardReader.ContainsText;
        var image = ClipboardReader.ContainsBitmap;
        if (!files && text)
        {
            e.Handled = true;
            _ = DispatcherQueue.TryEnqueue(() => _ = PasteTextFromClipboardAsync());
            return;
        }

        if (!files && !image)
        {
            return;
        }

        e.Handled = true;

        // Leave the native paste event before calling even the WinRT clipboard API.
        // XAML/WinUI has an open intermittent crash report for GetContent from Paste.
        _ = DispatcherQueue.TryEnqueue(() => _ = PasteSpecialClipboardAsync());
    }

    private async Task PasteSpecialClipboardAsync()
    {
        DataPackageView content;
        bool files, text, image;
        try
        {
            content = Clipboard.GetContent();
            files = content.Contains(StandardDataFormats.StorageItems);
            text = !files && content.Contains(StandardDataFormats.Text);
            image = !files && !text && content.Contains(StandardDataFormats.Bitmap);
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidOperationException)
        {
            return;
        }

        if (files)
        {
            await PasteFilesAsync(content);
        }
        else if (text)
        {
            await PasteTextAsync(content);
        }
        else if (image)
        {
            await PasteImageAsync(content);
        }
    }

    private async Task PasteTextFromClipboardAsync()
    {
        for (var attempt = 0; attempt < 6; attempt++)
        {
            if (ClipboardReader.TryGetText(out var text))
            {
                if (text.Length > 0)
                {
                    await PasteTextAsync(text);
                }

                return;
            }

            await Task.Delay(20 * (attempt + 1));
        }
    }

    /// <summary>Longest clipboard text, in characters, that goes straight into the composer.</summary>
    private const int MaxInlinePasteChars = 255;

    /// <summary>
    /// Long text would swamp the composer (and a WinUI TextBox hangs or crashes natively
    /// on megabytes of wrapped text), so a paste past the limit is saved to a temp file
    /// and attached, the way a picked text file is, showing as a chip.
    /// </summary>
    private async Task PasteTextAsync(DataPackageView content)
    {
        try
        {
            await PasteTextAsync(await content.GetTextAsync());
        }
        catch (Exception)
        {
        }
    }

    private async Task PasteTextAsync(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return;
        }

        if (text.Length <= MaxInlinePasteChars)
        {
            // Compose the replacement in managed code and rewrite after the native paste event.
            InsertAtCaret(text);
            return;
        }

        var path = Path.Combine(PasteDirectory(), $"pasted-{Guid.NewGuid().ToString("N")[..6]}.txt");
        await File.WriteAllTextAsync(path, text);
        ViewModel.TryAddAttachment(path);
    }

    /// <summary>Attachable files become chips; anything else goes in as an @path mention.</summary>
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

        try
        {
            var mentions = new List<string>();
            foreach (var item in items)
            {
                if (item is Windows.Storage.IStorageFile file && TurnAttachment.KindOf(file.Path) is not null)
                {
                    // Its pill comes with the attachment (OnAttachmentsChanged).
                    ViewModel.TryAddAttachment(file.Path);
                }
                else
                {
                    mentions.Add(PromptPills.Mention(item.Path));
                }
            }

            if (mentions.Count > 0)
            {
                InsertMentionsAtCaret(mentions, asPills: false);
            }
        }
        catch (Exception)
        {
        }
    }

    private async Task PasteImageAsync(DataPackageView content)
    {
        try
        {
            if (await SaveClipboardImageAsync(content) is { } path)
            {
                ViewModel.TryAddAttachment(path);
            }
            else
            {
                ViewModel.ComposerNotice = new NoticeItem
                {
                    Text = "Couldn't read the image from the clipboard - it may be in use by another app. Try pasting again.",
                    Severity = NoticeSeverity.Error,
                };
            }
        }
        catch (Exception)
        {
        }
    }

    /// <summary>The "@filename.ext" mention an attachment's pill stands for in the prompt.</summary>
    private static string AttachmentMention(string path) => PromptPills.Mention(Path.GetFileName(path));

    /// <summary>
    /// Inserts "@file" mentions as words of their own (<see cref="Codale.Core.Helper.ComposerMentions"/>):
    /// as pills for attachments, as plain text for other files and folders.
    /// </summary>
    private void InsertMentionsAtCaret(IEnumerable<string> mentions, bool asPills = true)
    {
        var list = mentions.ToList();
        var (text, caret) = Codale.Core.Helper.ComposerMentions.Insert(
            _draftBox.Text, _draftBox.SelectionStart, _draftBox.SelectionLength, string.Join(" ", list));
        ReplaceDraft(text, caret, asPills ? list : []);
    }

    private void InsertAtCaret(string text)
    {
        // Pasted text stays text: only attachments are pills.
        var start = _draftBox.SelectionStart;
        var current = _draftBox.Text;
        ReplaceDraft(current[..start] + text + current[(start + _draftBox.SelectionLength)..], start + text.Length, []);
    }

    /// <summary>Programmatic draft rewrite for pastes; closes the suggestion popup first and keeps it shut.</summary>
    private void ReplaceDraft(string text, int caret, IReadOnlyCollection<string> newPills)
    {
        _suppressSuggestions = true;
        try
        {
            CloseSuggestions();
            var kept = _draftBox.Pills.Select(p => p.Text).Concat(newPills).ToHashSet(StringComparer.Ordinal);
            _draftBox.SetText(text, Math.Clamp(caret, 0, text.Length), pill => kept.Contains(pill.Text));
        }
        finally
        {
            _suppressSuggestions = false;
        }
    }

    /// <summary>
    /// Writes the clipboard bitmap to a temp PNG. Re-encodes through a decoder
    /// rather than copying the raw stream, because whatever the source application
    /// wrote - PNG, BMP, a bare DIB - has to come out a real PNG: the attachment
    /// pipeline reads the media type from the extension.
    /// </summary>
    private static async Task<string?> SaveClipboardImageAsync(DataPackageView content)
    {
        try
        {
            // The clipboard is often still locked by the app that just wrote it (a
            // screenshot tool, a browser), so a first read can fail; retry briefly.
            Windows.Storage.Streams.IRandomAccessStreamWithContentType? clipboard = null;
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    var reference = await content.GetBitmapAsync();
                    clipboard = await reference.OpenReadAsync();
                    break;
                }
                catch (Exception ex) when (attempt < 5 && ex is System.Runtime.InteropServices.COMException or InvalidOperationException or UnauthorizedAccessException or IOException)
                {
                    await Task.Delay(150 * (attempt + 1));
                }
            }

            using var _ = clipboard;

            var name = $"{Guid.NewGuid().ToString("N")[..6]}.png";
            var tempFolder = await Windows.Storage.StorageFolder.GetFolderFromPathAsync(PasteDirectory());
            var file = await tempFolder.CreateFileAsync(
                name, Windows.Storage.CreationCollisionOption.ReplaceExisting);
            using var target = await file.OpenAsync(Windows.Storage.FileAccessMode.ReadWrite);

            var decoder = await BitmapDecoder.CreateAsync(clipboard);
            var pixels = (await decoder.GetPixelDataAsync()).DetachPixelData();

            var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, target);
            encoder.SetPixelData(
                decoder.BitmapPixelFormat,
                BitmapAlphaMode.Premultiplied,
                decoder.PixelWidth,
                decoder.PixelHeight,
                decoder.DpiX,
                decoder.DpiY,
                pixels);
            await encoder.FlushAsync();

            return file.Path;
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or TaskCanceledException
            or InvalidOperationException or UnauthorizedAccessException or IOException)
        {
            return null;
        }
    }
}
