using System.ComponentModel;
using System.Diagnostics;

using Codale.Agents;
using Codale.Agents.Codex;
using Codale.App.Controls;
using Codale.App.Services;
using Codale.App.Themes;
using Codale.App.ViewModels;
using Codale.Commands;
using Codale.Core.Agents;
using Codale.Core.Projects;
using Codale.Core.Syntax;
using Codale.Git;
using Codale.Search.Engine;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;

using Windows.Storage.Pickers;

namespace Codale.App.Views;

public sealed partial class WorkspacePage : Page
{
    // The status bar's divider after the timer only earns its place when something follows it.

    /// <summary>Every open chat tab, one conversation each; they all keep running in the background.</summary>
    private readonly List<ChatTabEntry> _chatTabs = [];
    private SearchTab? _searchTab;
    private MultiAgentTab? _multiAgentTab;
    private TabViewItem? _multiAgentTabItem;
    private FontIcon? _multiAgentIcon;
    private TabViewItem? _searchTabItem;

    /// <summary>The one centre diff tab; every git diff request replaces its contents.</summary>
    private DiffTab? _diffTab;
    private TabViewItem? _diffTabItem;

    /// <summary>The one centre plan tab; opening another plan replaces its contents.</summary>
    private ArtifactTab? _artifactTab;
    private TabViewItem? _artifactTabItem;

    /// <summary>The change the right-click menu is on, captured when the menu opens.</summary>
    private GitFileStatus? _changeMenuItem;
    private GitCommit? _commitMenuItem;

    /// <summary>Every open terminal tab; each one has its own shell.</summary>
    private readonly List<TerminalTabEntry> _terminalTabs = [];

    /// <summary>Every open file tab, preview and pinned alike.</summary>
    private readonly List<EditorTabEntry> _editorTabs = [];

    /// <summary>The left panel's column width, kept while the panel is hidden so it can come back as it was.</summary>
    private GridLength _leftPanelWidth = new(260);

    /// <summary>The one tab a file click may replace; null once its file is edited.</summary>
    private EditorTabEntry? _previewTab;

    /// <summary>The window that hosts this page; set from the navigation argument.</summary>
    private MainWindow? _window;

    public WorkspacePage()
    {
        InitializeComponent();
        InitializeTabGroups();
        Loaded += (_, _) => MarkdownView.FileLinkClicked += OnMarkdownFileLink;
        Unloaded += (_, _) => MarkdownView.FileLinkClicked -= OnMarkdownFileLink;
    }

    public WorkspaceViewModel ViewModel { get; private set; } = null!;

    protected override async void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);

        if (e.Parameter is not WorkspaceNavigation navigation)
        {
            return;
        }

        _window = navigation.Window;
        ViewModel = navigation.Workspace;
        ViewModel.PropertyChanged += OnWorkspacePropertyChanged;
        ViewModel.ChatActivationRequested += OnChatActivationRequested;
        ViewModel.AgentTerminalOpened += OnAgentTerminalOpened;
        Bindings.Update();

        UpdateEmptyState();

        if (_window is { } window)
        {
            window.CommandsRequested += OnTitleBarCommandsRequested;
            window.McpToolsRequested += OnTitleBarMcpToolsRequested;
            window.LeftPanelToggled += OnTitleBarLeftPanelToggled;
            window.SetQuickSearchSource(this);
            window.ShortcutInvoked += OnShortcutInvoked;
        }

        // The Settings window writes app-level preferences; this page applies them
        // live to the tabs it owns. All windows share one UI thread.
        ViewModel.Smart.Settings.Changed += OnAppSettingsChanged;
        ViewModel.Smart.Status.Changed += OnSmartStatusChanged;
        RefreshSmartStatus();

        // Everything except the CLI: no agent session starts until the user opens a
        // chat tab and asks for one. An exception escaping this async void would kill
        // the process with nothing but a stowed XAML exception in its wake, so it is
        // logged and the panels that did load stay usable.
        try
        {
            await ViewModel.InitializeAsync();
        }
        catch (Exception)
        {
        }
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        base.OnNavigatedFrom(e);

        if (ViewModel is not null)
        {
            ViewModel.Smart.Settings.Changed -= OnAppSettingsChanged;
            ViewModel.AgentTerminalOpened -= OnAgentTerminalOpened;
            ViewModel.Smart.Status.Changed -= OnSmartStatusChanged;
            if (ViewModel.MultiAgent is { } team)
            {
                team.PropertyChanged -= OnMultiAgentPropertyChanged;
                team.AttentionRequested -= OnTeamAttention;
            }
        }
        foreach (var entry in _terminalTabs) entry.Tab.CloseHost();
        foreach (var entry in _editorTabs) entry.Tab.CloseHost();

        if (_window is { } window)
        {
            window.CommandsRequested -= OnTitleBarCommandsRequested;
            window.McpToolsRequested -= OnTitleBarMcpToolsRequested;
            window.LeftPanelToggled -= OnTitleBarLeftPanelToggled;
            window.SetQuickSearchSource(null);
            window.ShortcutInvoked -= OnShortcutInvoked;
            window.Activated -= OnWindowActivated;
        }

        if (ViewModel is not null)
        {
            ViewModel.PropertyChanged -= OnWorkspacePropertyChanged;
            ViewModel.ChatActivationRequested -= OnChatActivationRequested;
            _planWatchedChat?.PlanReplaced -= OnPlanReplaced;
            _planWatchedChat = null;

            foreach (var entry in _chatTabs)
            {
                entry.Chat.LoginRequired -= OnChatLoginRequired;
                entry.Chat.AttentionNeeded -= OnChatAttentionNeeded;
                entry.Chat.PlanProposed -= OnChatPlanProposed;
                entry.Chat.SpecialistDetailsRequested -= OnChatSpecialistOpenRequested;
                entry.Chat.PropertyChanged -= OnChatPropertyChanged;
            }
        }
    }

    /// <summary>
    /// A setting was written in the Settings window: apply it to the tabs that are
    /// already open. New tabs read the settings themselves when they are created.
    /// </summary>
    private void OnAppSettingsChanged(object? sender, EventArgs e)
    {
        foreach (var entry in _chatTabs)
        {
            entry.Tab.ApplyAppSettings();
            RefreshChatTabIcon(entry);
        }

        foreach (var entry in _editorTabs)
        {
            entry.Tab.ApplyAppSettings();
        }

        foreach (var entry in _terminalTabs)
        {
            entry.Tab.ApplyAppSettings();
        }

        ViewModel?.Git.ApplyPollInterval();
    }

    private void OnSmartStatusChanged(object? sender, EventArgs e) => DispatcherQueue.TryEnqueue(RefreshSmartStatus);

    private void RefreshSmartStatus()
    {
        var (text, detail, visible) = ViewModel.Smart.Status.Snapshot();
        SmartStatusText.Text = text;
        ToolTipService.SetToolTip(SmartStatusChip, new TextBlock
        {
            Text = detail,
            TextWrapping = TextWrapping.Wrap,
            MaxWidth = 480,
        });
        SmartStatusHost.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>
    /// The placeholder and the tab strip trade places: with no tabs the whole strip
    /// (including its + button) is gone and the placeholder's buttons are the entry
    /// point; with tabs the placeholder disappears and + comes back.
    /// </summary>
    private void UpdateEmptyState()
    {
        NormalizeTabGroups();
        var hasTabs = CentreTabs.TabItems.Count > 0;
        EmptyState.Visibility = hasTabs ? Visibility.Collapsed : Visibility.Visible;
        TabGroups.Visibility = hasTabs ? Visibility.Visible : Visibility.Collapsed;
        CentreTabs.IsAddTabButtonVisible = hasTabs;

        if (!hasTabs)
        {
            RefreshCliLabels();
        }
    }

    /// <summary>
    /// The status bar shows cursor and word counts only while an editor tab is in
    /// front, reading that tab's own view model through <see cref="WorkspaceViewModel.ActiveEditor"/>.
    /// </summary>
    private void OnCentreTabSelectionChanged(object sender, SelectionChangedEventArgs e) => OnActiveTabChanged();

    /// <summary>Re-reads the tab in front (of the active group, when the centre is split).</summary>
    private void OnActiveTabChanged()
    {
        if (ViewModel is null)
        {
            return;
        }

        var activeItem = ActiveTabItem as TabViewItem;
        var active = _editorTabs.FirstOrDefault(t => ReferenceEquals(t.Item, activeItem))?.Tab;

        foreach (var entry in _editorTabs)
        {
            entry.Tab.ViewModel.IsTabActive = ReferenceEquals(entry.Tab, active);
        }

        ViewModel.ActiveEditor = active?.ViewModel;
        UpdateLanguageButton();

        // The status bar follows the chat in front; the session panel follows the agent session in front
        // (a chat tab's own, or the terminal CLI's), so it is chosen there.
        if (ChatTabInFront() is { } chatEntry)
        {
            ViewModel.Chat = chatEntry.Chat;
        }

        UpdateSessionPanelForActiveTab();

        if (active is not null)
        {
            _ = active.CheckAndUpdateIfModifiedAsync();
        }
    }

    private EditorTab? ActiveEditorTab() =>
        _editorTabs.FirstOrDefault(t => ReferenceEquals(t.Item, ActiveTabItem))?.Tab;

    /// <summary>
    /// Shows the language colouring the file in front, hiding the chip and its divider
    /// when no saved file is active. A language picked by hand is marked as manual.
    /// </summary>
    private void UpdateLanguageButton()
    {
        if (ActiveEditorTab() is not { } tab || !tab.ViewModel.HasFile)
        {
            LanguageHost.Visibility = Visibility.Collapsed;
            LanguageButton.IsEnabled = false;
            return;
        }

        LanguageHost.Visibility = Visibility.Visible;
        LanguageButton.IsEnabled = true;

        var name = SyntaxService.Catalog.ById(tab.LanguageId)?.Name ?? "Plain Text";
        LanguageText.Text = tab.HasManualLanguage ? $"{name} (manual)" : name;
    }

    private void OnLanguageFlyoutOpening(object? sender, object e)
    {
        if (ActiveEditorTab() is not { } tab || !tab.ViewModel.HasFile)
        {
            return;
        }

        LanguagePickerControl.Load(tab.LanguageId, tab.HasManualLanguage, tab.ViewModel.FileName ?? "Untitled");
        LanguagePickerControl.LanguageChosen -= OnLanguageChosen;
        LanguagePickerControl.LanguageChosen += OnLanguageChosen;

        if (!_languageActionsAdded)
        {
            _languageActionsAdded = true;
            LanguagePickerControl.AddAction("Download grammars…", () =>
            {
                LanguageFlyout.Hide();
                _ = SyntaxDialogs.ShowCatalogAsync(XamlRoot);
            });
        }
    }

    private bool _languageActionsAdded;

    private void OnLanguageChosen(string? languageId)
    {
        LanguageFlyout.Hide();
        ActiveEditorTab()?.SetLanguage(languageId);
    }

    private void OnCentreAddTabClick(TabView sender, object args)
    {
        // A new tab opens in the group whose + was clicked.
        SetActiveGroup(sender);

        // Anchor to the + button itself: showing at the TabView drops the menu at
        // the bottom of the whole centre area. The button lives in the control's
        // template, so fall back to the TabView if the template ever renames it.
        if (FindTemplateChild(sender, "AddButton") is FrameworkElement addButton)
        {
            NewTabMenuFlyout.ShowAt(addButton);
            return;
        }

        NewTabMenuFlyout.ShowAt(sender);
    }

    private static DependencyObject? FindTemplateChild(DependencyObject parent, string name)
    {
        var count = VisualTreeHelper.GetChildrenCount(parent);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);

            if (child is FrameworkElement { Name: var childName } && childName == name)
            {
                return child;
            }

            var found = FindTemplateChild(child, name);
            if (found is not null)
            {
                return found;
            }
        }

        return null;
    }

    private async void OnNewTabMenuItemClick(object sender, RoutedEventArgs e)
    {
        NewTabMenuFlyout.Hide();

        switch ((sender as FrameworkElement)?.Tag as string)
        {
            case "chat":
                await OpenChatOrOfferInstallAsync();
                break;
            case "claude":
                await OpenChatOrOfferInstallAsync("claude");
                break;
            case "codex":
                await OpenChatOrOfferInstallAsync("codex");
                break;
            case "multiagent":
                OpenMultiAgentTab();
                break;
            case "terminal":
                OpenTerminalTab();
                break;
            case "openfile":
                await OpenFileFromPickerAsync();
                break;
            case "newfile":
                OpenNewFileTab();
                break;
            case "search":
                OpenSearchTab();
                _window?.FocusSearch();
                break;
        }
    }

    /// <summary>
    /// Refreshes the single Chat entry when the menu opens.
    /// </summary>
    private void OnNewTabMenuOpening(object? sender, object e) => RefreshCliLabels();

    private void RefreshCliLabels()
    {
        ClaudeMenuItem.Text = "Chat";
        ClaudeEmptyLabel.Text = "Start a chat";
    }

    /// <summary>
    /// Opens the chat when the CLI exists; otherwise offers to install it, running the
    /// installer in a new terminal tab so the user sees its output.
    /// </summary>
    private async Task OpenChatOrOfferInstallAsync(string? cliId = null)
    {
        if (cliId is null)
        {
            var (chatCli, provider) = await ViewModel.Smart.Settings.ResolveChatProfileAsync();
            ViewModel.Smart.Settings.SetCliProvider(chatCli, provider);
            cliId = chatCli;
        }
        var cli = CliLocator.KnownClis.First(known => known.Id == cliId);
        if (CliLocator.Find(cliId) is not null)
        {
            await OpenChatTabAsync(cliId);
            return;
        }

        var command = cli.InstallCommand;
        var dialog = AppDialog.Apply(new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = $"{cli.DisplayName} not found",
            Content = command is { Length: > 0 }
                ? AppDialog.Stack(
                    AppDialog.Message($"The '{cli.Executable}' command isn't on this system's PATH. Install it now? This runs the following in a new terminal:"),
                    AppDialog.Code(command))
                : $"The '{cli.Executable}' command isn't on this system's PATH. Install the {cli.DisplayName} CLI, then try again.",
            PrimaryButtonText = command is { Length: > 0 } ? "Install" : "Close",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
        }, DialogTone.Warning, AppDialog.Glyphs.Download);

        if (await dialog.ShowAsync() != ContentDialogResult.Primary || command is not { Length: > 0 })
        {
            return;
        }

        await RunInNewTerminalAsync(command);
    }

    /// <summary>Runs interactive CLI login and keeps failed output visible for troubleshooting.</summary>
    public async Task<bool> RunAccountSignInAsync(string cliId, string? accountId = null)
    {
        var cli = CliLocator.KnownClis.First(known => known.Id == cliId);
        var terminal = ViewModel.CreateTerminal(CodaleAccountCli.LoginCommand(cliId, accountId), $"{cli.DisplayName} sign in", cliId);
        var keepTerminal = false;
        try
        {
            AddTerminalTab(terminal);
            if (terminal.StartupError is { Length: > 0 } error)
            {
                throw new InvalidOperationException(error);
            }

            // Closing the tab cancels login. Leaving the workspace also ends the wait.
            while (terminal.IsRunning && IsLoaded)
            {
                await Task.Delay(500);
            }
            keepTerminal = IsLoaded && terminal.ExitCode is not null and not 0;
            return terminal.ExitCode == 0;
        }
        finally
        {
            if (!keepTerminal)
            {
                if (_terminalTabs.FirstOrDefault(entry => ReferenceEquals(entry.Terminal, terminal)) is { } entry)
                    CloseTerminalTab(entry);
                else
                    terminal.Close();
            }
        }
    }

    /// <summary>
    /// Updates a CLI. Its chats and terminal sessions close first, and any process still running is stopped, since
    /// Windows will not overwrite a running executable. A busy session asks first; idle ones close without asking.
    /// </summary>
    private async Task UpdateCliAsync(string command)
    {
        if (CliLocator.KnownClis.FirstOrDefault(known => CliVersionCheck.UpdateCommand(known) == command) is not { } cli)
        {
            AddTerminalTab(ViewModel.CreateTerminal(command, "Update CLI"));
            return;
        }

        var chats = ViewModel.Chats.Where(chat => chat.CliId == cli.Id).ToList();
        var sessions = ViewModel.TerminalSessions.Where(session => session.CliId == cli.Id).ToList();
        var terminals = _terminalTabs.Where(entry => entry.Terminal.CliId == cli.Id).ToList();

        var busy = chats.Where(chat => chat.IsBusyWorking).Select(chat => $"Chat: {chat.TabTitle}")
            .Concat(sessions.Where(session => session.IsBusyWorking).Select(session => $"Chat: {session.TabTitle}"))
            .Concat(terminals.Where(entry => entry.Terminal.Activity == TerminalActivity.Busy)
                .Select(entry => $"Terminal: {entry.Terminal.CommandName ?? cli.DisplayName}"))
            .ToList();
        if (busy.Count > 0 && !await Codale.App.Controls.RunningWorkPrompt.ConfirmAsync(XamlRoot, busy, $"Updating {cli.DisplayName}"))
        {
            return;
        }

        foreach (var entry in terminals)
        {
            CloseTerminalTab(entry);
        }

        foreach (var session in sessions)
        {
            _ = RemoveCliSessionAsync(session);
        }

        foreach (var chat in chats)
        {
            if (_chatTabs.FirstOrDefault(t => ReferenceEquals(t.Chat, chat)) is { } tab)
            {
                RemoveTab(tab.Item);
                DetachChatTab(tab);
            }
            else
            {
                _ = ViewModel.CloseChatAsync(chat);
            }
        }

        UpdateEmptyState();
        UpdateSessionPanelForActiveTab();

        // The command is an encoded wrapper, so the tab is named rather than titled with it.
        AddTerminalTab(ViewModel.CreateTerminal(CliVersionCheck.UpdateCommandStoppingSessions(cli), "Update CLI"));
    }

    /// <summary>Ends one chat's tab bookkeeping and closes its conversation. The caller removes the tab item.</summary>
    private void DetachChatTab(ChatTabEntry chatEntry)
    {
        // Closing a chat ends that conversation only - the others keep running -
        // and it stays reachable through the session list. Fire and forget: a tab
        // close cannot await.
        _chatTabs.Remove(chatEntry);
        chatEntry.Chat.LoginRequired -= OnChatLoginRequired;
        chatEntry.Chat.AttentionNeeded -= OnChatAttentionNeeded;
        chatEntry.Chat.PlanProposed -= OnChatPlanProposed;
        chatEntry.Chat.SpecialistDetailsRequested -= OnChatSpecialistOpenRequested;
        chatEntry.Chat.PropertyChanged -= OnChatPropertyChanged;

        if (ReferenceEquals(_attentionChat, chatEntry.Chat))
        {
            _attentionChat = null;
        }
        _ = ViewModel.CloseChatAsync(chatEntry.Chat);
    }

    /// <summary>MCP commands run hidden and appear in their chat's background task tray.</summary>
    private void OnAgentTerminalOpened(object? sender, TerminalViewModel terminal) =>
        DispatcherQueue.TryEnqueue(() => terminal.BackgroundTaskOwner?.StartBackgroundTerminal(terminal));

    private Task RunInNewTerminalAsync(string command)
    {
        // A command tab: the command fills the tab as a plain terminal, started when the tab opens.
        AddTerminalTab(ViewModel.CreateTerminal(command));
        return Task.CompletedTask;
    }

    private bool _loginPromptOpen;
    private bool _accountSignInRunning;

    private async Task SignInToProfileAsync(ChatViewModel chat, string cliId, string accountId)
    {
        if (_accountSignInRunning) return;
        _accountSignInRunning = true;
        try
        {
            var completed = await RunAccountSignInAsync(cliId, accountId);
            if (!IsLoaded) return;

            var (signedIn, email) = completed
                ? await CodaleAccountCli.GetAccountAsync(cliId, accountId: accountId)
                : (false, null);
            if (!IsLoaded) return;
            if (!signedIn)
            {
                await AppDialog.AlertAsync(XamlRoot, "Sign-in incomplete",
                    "Complete the browser sign-in and follow any instructions in the sign-in terminal. Open the account picker to retry.");
                return;
            }

            var settings = ViewModel.Smart.Settings;
            ChatViewModel.ClearAccountRejection(cliId, accountId);
            if (accountId.Length == 0) settings.SetAccountLabel(cliId, email);
            ChatViewModel.ForgetCatalogue(cliId);
            var currentProfile = settings.FindByok(chat.EndpointName);
            if (_chatTabs.Any(entry => ReferenceEquals(entry.Chat, chat)) &&
                chat.CanChangeMode && !chat.IsSwitchingProfile && chat.CliId == cliId &&
                currentProfile is not { IsAccount: false } &&
                (currentProfile?.AccountId ?? "") == accountId)
            {
                if (chat.IsConnected) await chat.RestartWithCurrentConfigAsync();
                else await chat.ConnectAsync();
            }
        }
        catch (Exception ex)
        {
            if (IsLoaded) await AppDialog.AlertAsync(XamlRoot, "Could not sign in", ex.Message);
        }
        finally
        {
            _accountSignInRunning = false;
        }
    }

    /// <summary>
    /// Offers interactive sign-in for the chat's CLI profile when its credentials are rejected.
    /// </summary>
    private void OnChatLoginRequired(object? sender, string? _) =>
        DispatcherQueue.TryEnqueue(async () =>
        {
            if (_loginPromptOpen || _accountSignInRunning || sender is not ChatViewModel chat || chat.IsTerminalSession)
            {
                return;
            }

            var cliId = chat.CliId;
            var accountId = ViewModel.Smart.Settings.FindByok(chat.EndpointName)?.AccountId ?? "";

            _loginPromptOpen = true;
            try
            {
                var dialog = AppDialog.Apply(new ContentDialog
                {
                    XamlRoot = XamlRoot,
                    Title = $"Sign in to {chat.ProviderName}",
                    Content = AppDialog.Message("This chat needs a valid sign-in. Continue in the terminal to reconnect its account."),
                    PrimaryButtonText = "Sign in",
                    SecondaryButtonText = "Open Settings",
                    CloseButtonText = "Not now",
                    DefaultButton = ContentDialogButton.Primary,
                }, DialogTone.Info, AppDialog.Glyphs.Account);
                var result = await dialog.ShowAsync();
                if (result == ContentDialogResult.Primary)
                {
                    await SignInToProfileAsync(chat, cliId, accountId);
                }
                else if (result == ContentDialogResult.Secondary)
                {
                    _window?.OpenAccountSettings();
                }
            }
            finally
            {
                _loginPromptOpen = false;
            }
        });

    /// <summary>
    /// The + menu's chat entries: a new conversation in its own tab, so a running one
    /// is never replaced. The chat in front is reused only while it holds nothing yet.
    /// </summary>
    private async Task OpenChatTabAsync(string cliId = "claude")
    {

        var chat = ViewModel.FreshChat(cliId);

        // The picked CLI names the session: it lands before the first connect, and a
        // blank chat reused from another CLI's pick is (re)connected under this one.
        chat.CliId = cliId;

        await ViewModel.ApplyDefaultsToEmptyChatAsync(chat);
        ShowChatTab(chat);

        // The CLI connects the first time a chat tab exists, not on window load.
        if (!chat.IsConnected)
        {
            await chat.ConnectAsync();
        }
    }

    /// <summary>The chat that last asked for the reader while the window was elsewhere; shown when they come back.</summary>
    private ChatViewModel? _attentionChat;

    private bool _watchingActivation;

    /// <summary>
    /// A chat needs the reader. When Codale is the window in front, the transcript
    /// already shows it (the question card, the amber status and tab title), so nothing
    /// more is said unless the reader needs to switch to Codale Browser. When Codale
    /// is in the background, the taskbar button flashes until the window is brought
    /// forward, a notification says what is waiting - clicking it opens this project's
    /// window - and on return the chat that asked is brought to the front.
    /// </summary>
    private void OnChatAttentionNeeded(object? sender, AttentionRequest request)
    {
        if (sender is not ChatViewModel chat || _window?.WindowHandle is not { } hwnd)
        {
            return;
        }

        var isForeground = Services.Attention.IsForeground(hwnd);
        if (isForeground && request.Kind != AttentionKind.BrowserHandoff)
        {
            return;
        }

        if (!isForeground) Services.Attention.FlashTaskbar(hwnd);

        var who = chat.ProviderName;
        var title = request.Kind switch
        {
            AttentionKind.Question => $"{who} has a question for you",
            AttentionKind.Permission => $"{who} needs your permission",
            AttentionKind.Plan => $"{who} has a plan for you to review",
            AttentionKind.BrowserHandoff => "Codale Browser needs your input",
            AttentionKind.TurnFinished => $"{who} finished",
            _ => $"{who} stopped with an error",
        };

        Services.Attention.Notify(
            title,
            $"{request.Message}\n{chat.TabTitle} · {ViewModel.DisplayName}",
            ActivationRequest.ToUri(ViewModel.ProjectPath));

        if (isForeground) return;

        // A turn that merely finished is not worth yanking the reader's tab around.
        if (request.NeedsAnswer)
        {
            _attentionChat = chat;
        }

        if (!_watchingActivation && _window is { } window)
        {
            _watchingActivation = true;
            window.Activated += OnWindowActivated;
        }
    }

    private void OnWindowActivated(object sender, WindowActivatedEventArgs args)
    {
        if (args.WindowActivationState == WindowActivationState.Deactivated)
        {
            return;
        }

        if (ActiveEditorTab() is { } activeTab)
        {
            _ = activeTab.CheckAndUpdateIfModifiedAsync();
        }

        if (_attentionChat is not { } chat)
        {
            return;
        }

        _attentionChat = null;

        // Still waiting? Then that is what the reader came back for.
        if (chat.IsWaitingForYou && _chatTabs.Any(e => ReferenceEquals(e.Chat, chat)))
        {
            ShowChatTab(chat);
        }
    }

    /// <summary>The workspace brought a chat forward (history, resume, new session): show its tab.</summary>
    private void OnChatActivationRequested(object? sender, ChatViewModel chat) => ShowChatTab(chat);

    /// <summary>
    /// Brings a chat's tab to the front, creating it the first time.
    /// </summary>
    private void ShowChatTab(ChatViewModel chat)
    {
        var entry = _chatTabs.FirstOrDefault(e => ReferenceEquals(e.Chat, chat));

        if (entry is null)
        {
            var tab = new ChatTab(ViewModel.Smart.Settings, ViewModel.Shortcuts) { ViewModel = chat, Workspace = ViewModel, Owner = _window };
            tab.ToolFileRequested += OnChatToolFileRequested;
            tab.PromptChangesRequested += (_, group) => ShowPromptChangesBeside(group);
            tab.PlanOpenRequested += OnChatPlanOpenRequested;
            tab.TaskPeekRequested += OnChatTaskPeekRequested;
            tab.ArtifactRequested += (_, artifact) => ShowArtifactFromChat(artifact);
            tab.UpdateCliRequested += (_, cmd) => _ = UpdateCliAsync(cmd);
            tab.AccountSignInRequested += (_, choice) =>
                _ = SignInToProfileAsync(chat, choice.CliId, choice.AccountId!);
            tab.RunningTaskPeekRequested += (_, task) => SetPeek(ReferenceEquals(PeekPane.Task, task) && PeekPane.Visibility == Visibility.Visible ? null : task);
            chat.LoginRequired += OnChatLoginRequired;
            chat.AttentionNeeded += OnChatAttentionNeeded;
            chat.PlanProposed += OnChatPlanProposed;
            chat.SpecialistDetailsRequested += OnChatSpecialistOpenRequested;
            chat.PropertyChanged += OnChatPropertyChanged;

            // A composed header rather than IconSource: the icon has to be a live element to pulse.
            var icon = new FontIcon { FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
            var item = new TabViewItem
            {
                IsClosable = true,
                Header = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 6,
                    Children = { icon, ChatTabHeader(chat) },
                },
                Content = tab,
            };
            entry = new ChatTabEntry(item, tab, chat, icon);
            RefreshChatTabIcon(entry);
            _chatTabs.Add(entry);
            AddTab(item);
            UpdateEmptyState();
        }

        ViewModel.Chat = chat;
        SelectTab(entry.Item);
    }

    private void OnChatPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(ChatViewModel.CliId):
            case nameof(ChatViewModel.EndpointName):
                if (_chatTabs.FirstOrDefault(t => ReferenceEquals(t.Chat, sender)) is { } providerTab)
                {
                    RefreshChatTabIcon(providerTab);
                }
                break;
            case nameof(ChatViewModel.IsWaitingForYou):
            case nameof(ChatViewModel.IsBusyWorking):
            case nameof(ChatViewModel.ComposerNotice):
                if (_chatTabs.FirstOrDefault(t => ReferenceEquals(t.Chat, sender)) is { } statusTab)
                {
                    RefreshChatTabIcon(statusTab);
                }
                break;
        }
    }

    /// <summary>
    /// The chat tab's icon is the provider glyph in the provider's colour. Needs-you and
    /// failed swap in a status glyph; working keeps the provider glyph and pulses it. The
    /// tab's text is never recoloured.
    /// </summary>
    private static void RefreshChatTabIcon(ChatTabEntry entry)
    {
        var chat = entry.Chat;
        var icon = entry.Icon;
        var failed = chat.ComposerNotice is { Severity: NoticeSeverity.Error or NoticeSeverity.Warning };

        if (chat.IsWaitingForYou)
        {
            icon.Glyph = "\uE7BA";
            icon.Foreground = ChatPaletteTheme.Brush("StatusWarnBrush");
        }
        else if (failed)
        {
            icon.Glyph = "\uEA39";
            icon.Foreground = ChatPaletteTheme.Brush("StatusFailedBrush");
        }
        else
        {
            icon.Glyph = "\uE8BD";
            icon.Foreground = CliEndpointViewModel.ProfileBrush(chat.CliId, false);
        }

        Pulse.SetIsActive(icon, chat.IsBusyWorking && !chat.IsWaitingForYou && !failed);
    }

    private static TextBlock ChatTabHeader(ChatViewModel chat)
    {
        var title = new TextBlock
        {
            MaxWidth = 180,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        title.SetBinding(TextBlock.TextProperty, new Binding { Path = new PropertyPath(nameof(ChatViewModel.TabTitle)), Source = chat });
        title.SetBinding(ToolTipService.ToolTipProperty, new Binding { Path = new PropertyPath(nameof(ChatViewModel.TabTitle)), Source = chat });

        return title;
    }

    private ChatTabEntry? ChatTabInFront() =>
        _chatTabs.FirstOrDefault(e => ReferenceEquals(e.Item, ActiveTabItem));

    private TerminalTabEntry? TerminalTabInFront() =>
        _terminalTabs.FirstOrDefault(e => ReferenceEquals(e.Item, ActiveTabItem));

    private bool IsCliInSession()
    {
        if (ViewModel is null)
        {
            return false;
        }

        // 1. Is there an active agent chat session connected or working?
        if (ViewModel.Chat.IsConnected || _chatTabs.Any(t => t.Chat.IsConnected))
        {
            return true;
        }

        // 2. Is an agent CLI running in a terminal (it has a session of its own), or a terminal started for the agent?
        return ViewModel.TerminalSessions.Count > 0 || _terminalTabs.Any(t => t.Terminal.IsAgentTerminal);
    }

    /// <summary>The terminal CLI session of the tab in front, while that CLI is still running; null for any other tab.</summary>
    private ChatViewModel? CliSessionInFront() =>
        TerminalTabInFront()?.Terminal.AgentSession is { } session && ViewModel.TerminalSessions.Contains(session) ? session : null;

    private void OpenTerminalTab() => AddTerminalTab(ViewModel.CreateTerminal());

    /// <summary>
    /// Shows a terminal - shell or command - as a centre tab. Every invocation is
    /// a new session: terminals stack as tabs like in VS Code.
    /// </summary>
    /// <param name="select">False for a tab the agent opened: it appears without taking the user's focus.</param>
    private void AddTerminalTab(TerminalViewModel terminal, int insertIndex = -1, bool select = true)
    {
        // An agent CLI typed at this terminal's prompt is launched in its own tab with its own
        // session's MCP servers (see TryOpenCliTab), so nothing is written for it here.
        terminal.LaunchRewriter ??= OnTerminalLaunchTyped;

        ITerminalHost tab;
        if (terminal.IsCliTerminal)
        {
            // An agent CLI: its TUI in a rounded card beside the session panel.
            var cli = new CliTerminalTab(ViewModel.Smart.Settings) { ViewModel = terminal, Workspace = ViewModel };
            cli.ArtifactRequested += (_, artifact) => ShowArtifactFromChat(artifact);
            cli.UpdateCliRequested += (_, cmd) => _ = UpdateCliAsync(cmd);
            cli.TaskPeekRequested += (_, task) => SetPeek(ReferenceEquals(PeekPane.Task, task) && PeekPane.Visibility == Visibility.Visible ? null : task);
            cli.ResumeRequested += (_, resume) =>
            {
                // A past conversation resumes natively: the CLI is launched again with its own resume
                // arguments, through the same path as a launch typed at a shell prompt.
                if (ViewModel is { } workspace)
                {
                    TryOpenCliTab($"PS {workspace.ProjectPath}> {resume.Cli.Executable} {resume.Arguments}", TerminalTabInFront());
                }
            };
            tab = cli;
        }
        else
        {
            var notebook = new TerminalTab(ViewModel.Smart) { ViewModel = terminal, Owner = _window, WorkspaceRoots = () => ViewModel.ExtraFolders.Roots };
            notebook.BlockPopOutRequested += (_, block) => OpenBlockInNewTab(terminal, block);
            notebook.BlockDockRequested += (_, request) => DockBlock(terminal, request.Block, request.Dock);
            notebook.BlockDragStarted += (_, block) => BeginDockDrag(terminal, block);
            notebook.BlockDragEnded += (_, _) => EndDockDrag();
            tab = notebook;
        }

        tab.LinkActivated += OnTerminalLinkActivated;
        var item = new TabViewItem { IsClosable = true, Header = BuildTerminalHeader(terminal) };
        item.ContextRequested += (_, args) => tab.ShowContextMenu(item, args);
        item.Content = (UIElement)tab;

        var entry = new TerminalTabEntry(item, tab, terminal);
        _terminalTabs.Add(entry);
        AddTab(item, insertIndex);

        UpdateEmptyState();
        if (select)
        {
            SelectTab(item);
        }

        // The shell lives exactly as long as its tab: started when the tab first
        // appears, terminated when the tab is closed.
        if (!terminal.IsOpen)
        {
            terminal.Toggle();
        }
    }

    /// <summary>
    /// "Maximize in new tab": moves a command block - running or finished - out of its notebook into a
    /// terminal tab of its own, opened right after the source tab, where it fills the tab and its own
    /// input cell follows it. The process keeps running through the move.
    /// </summary>
    private void OpenBlockInNewTab(TerminalViewModel source, CommandBlockViewModel block)
    {
        if (ViewModel is null || !source.Blocks.Contains(block))
        {
            return;
        }

        var sourceEntry = _terminalTabs.FirstOrDefault(t => ReferenceEquals(t.Terminal, source));
        var group = sourceEntry is null ? null : GroupOf(sourceEntry.Item);
        var index = sourceEntry is not null && group is not null ? group.TabItems.IndexOf(sourceEntry.Item) + 1 : -1;
        if (group is not null)
        {
            SelectTab(sourceEntry!.Item);
        }

        UndockBlock(block);
        source.ReleaseBlock(block);
        block.Size = BlockSize.Fill;

        var terminal = ViewModel.CreateTerminal();
        terminal.IsSingleBlock = true;
        terminal.AdoptBlock(block);
        AddTerminalTab(terminal, index);
    }

    /// <summary>
    /// Closes a terminal tab: unhooks events, tears down the display host, terminates the shell,
    /// and removes it from the tab strip.
    /// </summary>
    private void CloseTerminalTab(TerminalTabEntry entry)
    {
        _terminalTabs.Remove(entry);
        EndCliSession(entry.Terminal);

        RemoveTab(entry.Item);

        UpdateEmptyState();
        UpdateSessionPanelForActiveTab();
        entry.Tab.LinkActivated -= OnTerminalLinkActivated;
        entry.Tab.CloseHost();
        ViewModel.RemoveTerminal(entry.Terminal);
    }

    /// <summary>
    /// Called when Enter is pressed at a terminal's shell prompt. A known agent CLI typed there
    /// opens the session panel and gets Codale's MCP servers before it starts: attached as a launch
    /// argument where the CLI takes one (the returned command), otherwise through the config files
    /// it reads at startup. Returns null to run the line as typed.
    /// </summary>
    private string? OnTerminalLaunchTyped(string promptLine)
    {
        // Called for every line submitted at a shell prompt. A CLI launch is taken out of this shell
        // and run in a dedicated tab (the returned empty line clears what was typed); its exit is
        // tracked there, so any other line is simply run as typed.
        return !TryOpenCliTab(promptLine, TerminalTabInFront()) ? null : "";
    }

    /// <summary>
    /// Runs an agent CLI launch in its own terminal tab whose shell exits with the CLI: the session
    /// panel mirrors it while it lives and the tab closes when it finishes. False when the line is not
    /// a CLI session launch.
    /// </summary>
    private bool TryOpenCliTab(string promptLine, TerminalTabEntry? origin)
    {
        if (ViewModel is null ||
            CliLocator.DetectLaunch(promptLine) is not ({ } cli, var args) ||
            !McpServerSettings.IsSessionLaunch(promptLine))
        {
            return false;
        }

        if (cli.Id == "codex" && CodexTerminalLaunch.NeedsNoDaemon(args))
        {
            _ = OpenCodexYoloTabAsync(promptLine, cli, args, origin);
            return true;
        }

        return OpenCliTab(promptLine, cli, args, origin);
    }

    private async Task OpenCodexYoloTabAsync(string promptLine, CliDescriptor cli, string args, TerminalTabEntry? origin)
    {
        var workspace = ViewModel;
        var version = await CliVersionCheck.InstalledAsync(cli);
        if (ViewModel == workspace)
        {
            var updatedArgs = CodexTerminalLaunch.AddNoDaemon(args, version);
            OpenCliTab(promptLine[..^args.Length] + updatedArgs, cli, updatedArgs, origin);
        }
    }

    private bool OpenCliTab(string promptLine, CliDescriptor cli, string args, TerminalTabEntry? origin)
    {
        ChatViewModel? session = null;
        try
        {
            // Every CLI launch is its own agent session: its own task host for what the CLI reports, its
            // own changes, its own simple panel. The tab selecting itself is what brings that panel up.
            session = ViewModel.CreateTerminalSession(cli);

            var command = ViewModel.RewriteCliLaunch(promptLine, session) ?? cli.Executable + args;
            var directory = PromptDirectory(promptLine);
            if (string.IsNullOrWhiteSpace(directory) ||
                directory.StartsWith(McpServerSettings.CodaleDataRoot(), StringComparison.OrdinalIgnoreCase) ||
                !Directory.Exists(directory))
            {
                directory = ViewModel.ProjectPath;
            }

            var terminal = ViewModel.RunCliTerminal(command, cli, directory, session);
            _ = ViewModel.BeginTerminalCliSessionAsync(session, terminal);
            terminal.Exited += (_, _) => DispatcherQueue.TryEnqueue(() => OnCliTerminalExited(terminal));
            WatchCliForTaskCompletion(cli, session, terminal);
            AddTerminalTab(terminal);

            // A plain shell that only existed to launch the CLI is not left behind; closed after the
            // key handler that got us here has returned.
            if (origin is { Terminal.IsCommandTerminal: false, Terminal.Blocks.Count: 0 })
            {
                DispatcherQueue.TryEnqueue(() =>
                {
                    if (_terminalTabs.Contains(origin))
                    {
                        CloseTerminalTab(origin);
                    }
                });
            }

            return true;
        }
        catch (Exception)
        {
            if (session is not null)
            {
                _ = RemoveCliSessionAsync(session);
            }

            return false;
        }
    }

    /// <summary>
    /// Notifies the user when the CLI in a terminal tab reports that its tasks are complete via todos_set.
    /// Nothing is said while Codale is the window in front.
    /// </summary>
    private void WatchCliForTaskCompletion(CliDescriptor cli, ChatViewModel session, TerminalViewModel terminal)
    {
        var wasComplete = false;
        void OnTodosChanged(object? sender, IReadOnlyList<TodoItem> todos)
        {
            if (todos.Count == 0)
            {
                return;
            }

            var isComplete = todos.All(t => t.IsDone);
            if (isComplete && !wasComplete)
            {
                wasComplete = true;
                var summary = todos.Count == 1 ? todos[0].Content : $"{todos.Count} tasks completed";
                NotifyAttention($"{cli.DisplayName} finished", summary);
            }
            else if (!isComplete)
            {
                wasComplete = false;
            }
        }

        session.TodosChanged += OnTodosChanged;
        terminal.Exited += (_, _) => session.TodosChanged -= OnTodosChanged;
    }

    /// <summary>Flashes the taskbar and raises a Windows notification, unless Codale is already in front.</summary>
    private void NotifyAttention(string title, string detail)
    {
        if (ViewModel is null || _window?.WindowHandle is not { } hwnd || Services.Attention.IsForeground(hwnd))
        {
            return;
        }

        Services.Attention.FlashTaskbar(hwnd);
        Services.Attention.Notify(title, $"{detail}\n{ViewModel.DisplayName}", ActivationRequest.ToUri(ViewModel.ProjectPath));
    }

    /// <summary>The CLI ended: the panel stops mirroring it, and the tab goes with it unless it failed (its output is the error).</summary>
    private void OnCliTerminalExited(TerminalViewModel terminal)
    {
        if (_terminalTabs.FirstOrDefault(t => ReferenceEquals(t.Terminal, terminal)) is not { } entry)
        {
            return;
        }

        var name = terminal.CommandName ?? terminal.CliId;
        NotifyAttention(
            terminal.ExitCode == 0 ? $"{name} session ended" : $"{name} stopped with an error",
            terminal.ExitCode == 0 ? "The CLI exited" : $"Exit code {terminal.ExitCode}");
        EndCliSession(terminal);
        UpdateSessionPanelForActiveTab();
        if (terminal.ExitCode != 0)
        {
            return;
        }

        CloseTerminalTab(entry);
    }

    /// <summary>
    /// A CLI's tab ended: its session goes with it (its pipe, task host and panel), and only its.
    /// A panel that was showing it falls back to the chat; the caller refreshes the panel.
    /// </summary>
    private void EndCliSession(TerminalViewModel closing)
    {
        if (closing.AgentSession is not { } session || !ViewModel.TerminalSessions.Contains(session))
        {
            return;
        }

        if (ReferenceEquals(ViewModel.Panel, session))
        {
            ViewModel.Panel = ViewModel.Chat;
        }

        _ = RemoveCliSessionAsync(session);
    }

    private async Task RemoveCliSessionAsync(ChatViewModel session)
    {
        try
        {
            await ViewModel.RemoveTerminalSessionAsync(session);
        }
        catch (Exception)
        {
        }
    }

    /// <summary>The directory a default shell prompt line shows, when it exists.</summary>
    private static string? PromptDirectory(string promptLine)
    {
        var match = System.Text.RegularExpressions.Regex.Match(promptLine, @"^(?:PS )?(?<dir>[A-Za-z]:\\[^>]*)>");
        return match.Success && Directory.Exists(match.Groups["dir"].Value) ? match.Groups["dir"].Value : null;
    }

    /// <summary>

    /// <summary>
    /// Tab chrome for a terminal: the terminal glyph, plus a "Terminal" title. While busy the
    /// glyph pulses; it turns red only when the shell failed. A command tab titles itself with
    /// the command's name and wears the play glyph instead.
    /// </summary>
    private object BuildTerminalHeader(TerminalViewModel terminal)
    {
        var icon = new FontIcon
        {
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
        };
        icon.SetBinding(FontIcon.GlyphProperty, new Binding
        {
            Path = new PropertyPath("Activity"),
            Source = terminal,
            Converter = (IValueConverter)Resources["TerminalActivityGlyph"],
            ConverterParameter = terminal.IsCommandTerminal ? "\uE768" : "\uE756",
        });

        // Set in code rather than bound: a bound converter cannot hand the colour back once
        // a failed shell is replaced, and the pulse is driven the same way.
        void SyncActivity()
        {
            Pulse.SetIsActive(icon, terminal.Activity == TerminalActivity.Busy);
            if (terminal.Activity == TerminalActivity.Error)
            {
                icon.Foreground = ChatPaletteTheme.Brush("StatusFailedBrush");
            }
            else
            {
                icon.ClearValue(FontIcon.ForegroundProperty);
            }
        }

        SyncActivity();
        terminal.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(TerminalViewModel.Activity))
            {
                SyncActivity();
            }
        };

        var name = new TextBlock
        {
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
        };

        if (terminal.IsCommandTerminal)
        {
            // The command's name is the stable title; what is executing underneath
            // ("node") is less meaningful than what the user clicked.
            name.SetBinding(TextBlock.TextProperty, new Binding
            {
                Path = new PropertyPath("CommandName"),
                Source = terminal,
            });
        }
        else
        {
            name.Text = "Terminal";
        }

        // The "(exited)" marker updates through its own binding; a pathless binding
        // would read the view model once and never hear the state's updates.
        var suffix = new TextBlock
        {
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
        };
        suffix.SetBinding(TextBlock.TextProperty, new Binding
        {
            Path = new PropertyPath("Activity"),
            Source = terminal,
            Converter = (IValueConverter)Resources["TerminalExitSuffix"],
        });

        return new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            Children = { icon, name, suffix },
        };
    }

    private async Task OpenFileFromPickerAsync()
    {
        var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.ComputerFolder };
        picker.FileTypeFilter.Add("*");

        // A packaged picker needs to be told which window owns it.
        PickerOwner.Attach(picker, _window?.WindowHandle);

        if (await picker.PickSingleFileAsync() is { } file)
        {
            ShowFile(file.Path);
        }
    }

    private void OpenNewFileTab()
    {
        // Untitled buffers are born pinned: there is nothing on disk to preview, and
        // every click of "New file" means one more buffer.
        var entry = CreateEditorTab(isPreview: false);
        SelectTab(entry.Item);
        entry.Tab.StartNewFile();
    }

    /// <summary>
    /// The Multi Agent tab: one per window, since the team is one workforce and two jobs in the
    /// same project would edit over each other. Its icon pulses while the team works.
    /// </summary>
    private void OpenMultiAgentTab()
    {
        if (_multiAgentTab is null)
        {
            var team = ViewModel.OpenMultiAgent();
            _multiAgentTab = new MultiAgentTab { ViewModel = team, Owner = _window };
            _multiAgentTab.SettingsRequested += (_, _) => _window?.OpenAgentSettings();
            _multiAgentTab.TerminalRequested += (command, title) =>
                AddTerminalTab(command is null ? ViewModel.CreateTerminal() : ViewModel.CreateTerminal(command, title));
            var icon = _multiAgentIcon = new FontIcon { FontSize = 12, Glyph = ((char)0xE716).ToString(), VerticalAlignment = VerticalAlignment.Center };
            team.PropertyChanged += OnMultiAgentPropertyChanged;
            team.AttentionRequested += OnTeamAttention;
            _multiAgentTabItem = new TabViewItem
            {
                IsClosable = true,
                Header = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 6,
                    Children = { icon, new TextBlock { Text = "Multi Agent", VerticalAlignment = VerticalAlignment.Center } },
                },
                Content = _multiAgentTab,
            };
            AddTab(_multiAgentTabItem);
            UpdateEmptyState();
        }

        SelectTab(_multiAgentTabItem);
        _multiAgentTab.FocusInput();
    }

    private void OnMultiAgentPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MultiAgentViewModel.IsBusy) && _multiAgentIcon is { } icon && sender is MultiAgentViewModel team)
        {
            Pulse.SetIsActive(icon, team.IsBusy);
        }
    }

    /// <summary>The team finished, or cannot go on without the human: the only times the Multi Agent tab asks for attention.</summary>
    private void OnTeamAttention(string title, string detail) => NotifyAttention(title, detail);

    private void CloseMultiAgentTab()
    {
        if (ViewModel.MultiAgent is { } team)
        {
            team.PropertyChanged -= OnMultiAgentPropertyChanged;
            team.AttentionRequested -= OnTeamAttention;
        }

        _multiAgentTab?.Close();
        _multiAgentTab = null;
        _multiAgentTabItem = null;
        _multiAgentIcon = null;
        _ = ViewModel.CloseMultiAgentAsync();
    }

    private void OpenSearchTab()
    {
        if (_searchTab is null)
        {
            _searchTab = new SearchTab { ViewModel = ViewModel.Search };
            _searchTab.FileOpenRequested += async (_, request) =>
            {
                try
                {
                    await ShowSearchResultAsync(request);
                }
                catch (Exception)
                {
                }
            };
            _searchTabItem = new TabViewItem
            {
                Header = "Search",
                IsClosable = true,
                IconSource = new FontIconSource { Glyph = "\uE721" },
                Content = _searchTab
            };
            AddTab(_searchTabItem);
            UpdateEmptyState();
        }

        SelectTab(_searchTabItem);
    }

    /// <summary>
    /// The centre diff tab: one instance for every diff the git panel asks for, the way
    /// a single preview tab serves every file click. Its header title follows the diff
    /// currently loaded.
    /// </summary>
    private void EnsureDiffTab()
    {
        if (_diffTab is not null)
        {
            return;
        }

        _diffTab = new DiffTab().WithViewModel(ViewModel.DiffViewer);
        _diffTab.FileOpenRequested += (_, relativePath) => OpenRepositoryFile(relativePath, beside: false);

        var icon = new FontIcon { FontSize = 12, VerticalAlignment = VerticalAlignment.Center, Glyph = "\uE8A5" };
        var name = new TextBlock { FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
        name.SetBinding(TextBlock.TextProperty, new Binding
        {
            Path = new PropertyPath("Title"),
            Source = ViewModel.DiffViewer,
            FallbackValue = "Diff",
        });

        _diffTabItem = new TabViewItem
        {
            IsClosable = true,
            Header = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { icon, name } },
            Content = _diffTab
        };
        AddTab(_diffTabItem);
        UpdateEmptyState();
    }

    /// <summary>Click on a change in the git panel: show its diff in the centre.</summary>
    private async void OnGitChangeClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is GitFileStatus change)
        {
            // The Staged list has no selection of its own; clicking there still targets the toolbar.
            ViewModel.Git.SelectedChange = change;
            await ShowChangeDiffAsync(change);
        }
    }

    /// <summary>
    /// A file chip in the transcript: edits open the diff, reads open the file. The
    /// chip carries the path as the agent reported it - absolute, or relative to the
    /// repository - so both directions get resolved before the view loads.
    /// </summary>
    private async void OnChatToolFileRequested(object? sender, ToolFileRequestEventArgs e)
    {
        // From a conversation, the file opens beside it rather than over it.
        if (sender is ChatTab or CliTerminalTab)
        {
            try
            {
                if (e.IsEdit && (e.Diff is { Hunks.Count: > 0 } || ToRepoRelative(e.Path) is not null))
                {
                    await ShowDiffBesideAsync(e.Path, e.Diff);
                }
                else
                {
                    await OpenFileAtAsync(e.Path, e.Line, e.Column, e.EndLine, e.EndColumn, beside: true);
                }
            }
            catch (Exception)
            {
                // async void: an escaping exception would take the process down.
            }

            return;
        }

        // The call's own change, when the transcript has it: what this one edit did,
        // not everything uncommitted in the file.
        if (e.IsEdit && e.Diff is { Hunks.Count: > 0 } diff)
        {
            ShowAgentDiff(e.Path, diff);
            return;
        }

        if (e.IsEdit && ToRepoRelative(ResolveWorkspacePath(e.Path)) is { } relative)
        {
            EnsureDiffTab();
            SelectTab(_diffTabItem);
            var absolute = ResolveWorkspacePath(e.Path);
            await ViewModel.DiffViewer.LoadFileAsync(relative, File.Exists(absolute), RepositoryFolderOf(absolute));
        }
        else if (e.Line > 0 || !File.Exists(ResolveWorkspacePath(e.Path)))
        {
            // Also for a bare name like test.cs that only a search of the repo can place.
            await OpenFileAtAsync(e.Path, e.Line, e.Column, e.EndLine, e.EndColumn);
        }
        else
        {
            ShowFile(ResolveWorkspacePath(e.Path));
        }
    }

    /// <summary>A file link in markdown (chat history, plan view, or markdown preview) was clicked.</summary>
    private async void OnMarkdownFileLink(MarkdownView source, LinkMatch link)
    {
        if (link.Path is null || !IsAncestorOf(source))
        {
            return;
        }

        // A link in the conversation opens beside it.
        if (IsInChat(source))
        {
            await OpenFileAtAsync(link.Path, link.Line, link.Column, link.EndLine, link.EndColumn, source.BasePath, link.LineRanges, beside: true);
            return;
        }

        // A link followed from a rendered file must not replace that file: pin the tab
        // it was clicked in, so the target opens as a fresh preview beside it.
        if (_editorTabs.FirstOrDefault(t => t.Tab.ContainsPreview(source)) is { } host)
        {
            PromoteEditorTab(host);
        }

        await OpenFileAtAsync(link.Path, link.Line, link.Column, link.EndLine, link.EndColumn, source.BasePath, link.LineRanges);
    }

    private bool IsAncestorOf(DependencyObject node)
    {
        for (var parent = VisualTreeHelper.GetParent(node); parent is not null;
             parent = VisualTreeHelper.GetParent(parent))
        {
            if (ReferenceEquals(parent, this))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Ctrl+click on a URL or path in a terminal.</summary>
    private async void OnTerminalLinkActivated(object? sender, LinkMatch link)
    {
        if (link.Url is { } url)
        {
            await OpenUrlAsync(url);
        }
        else if (link.Path is { } path)
        {
            await OpenFileAtAsync(path, link.Line, link.Column, link.EndLine, link.EndColumn, lineRanges: link.LineRanges);
        }
    }

    private static async Task OpenUrlAsync(string url)
    {
        // Only web links launch from text: a path-shaped "URL" could be any registered protocol.
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https")
        {
            await Windows.System.Launcher.LaunchUriAsync(uri);
        }
    }

    /// <summary>
    /// Opens a file a person clicked in text and, when the text named a line, scrolls to
    /// it and marks it. The path is as printed - absolute, relative to the project, or a
    /// bare name - so it is resolved before giving up.
    /// </summary>
    private async Task OpenFileAtAsync(
        string path,
        int line,
        int column = 0,
        int endLine = 0,
        int endColumn = 0,
        string? basePath = null,
        IReadOnlyList<Codale.Core.Text.FileLineRange>? lineRanges = null,
        bool beside = false)
    {
        var normalized = path.Replace('/', '\\');
        string resolved;
        if (!string.IsNullOrEmpty(basePath) && !Path.IsPathRooted(normalized))
        {
            var combined = WorkspacePaths.ResolveUnder(basePath, normalized);
            resolved = combined is not null && File.Exists(combined) ? combined : ResolveWorkspacePath(normalized);
        }
        else
        {
            resolved = ResolveWorkspacePath(normalized);
        }

        if (!File.Exists(resolved))
        {
            var root = ViewModel.Git.RepositoryRoot ?? ViewModel.ProjectPath;
            resolved = await Task.Run(() => FindByName(root, path)) ?? resolved;
        }

        if (!File.Exists(resolved))
        {
            return;
        }

        var editor = beside ? await ShowFileBesideAsync(resolved) : (await ShowFileTabAsync(resolved)).Tab;
        if (line > 0)
        {
            var end = endLine >= line ? endLine : line;
            var label = end > line
                ? $"lines {line}–{end}"
                : column > 0
                    ? (endColumn > column ? $"line {line}:{column}–{endColumn}" : $"line {line}:{column}")
                    : $"line {line}";

            var spans = lineRanges is { Count: > 0 }
                ? [.. lineRanges.Select(range => new Codale.Search.LineSpan(range.Start, range.End))]
                : new List<Codale.Search.LineSpan> { new(line, end) };
            if (spans.Count > 1)
            {
                label = "lines " + string.Join(", ", spans.Select(span => span.Start == span.End ? $"{span.Start}" : $"{span.Start}–{span.End}"));
            }

            editor.ShowHighlights(
                spans,
                label,
                reveal: true,
                busy: false,
                current: 0,
                moveCaret: true,
                column: column,
                endColumn: endColumn,
                bands: true);
        }
    }

    private static readonly HashSet<string> SkippedFolders =
        [with(StringComparer.OrdinalIgnoreCase), ".git", "node_modules", "bin", "obj", ".vs"];

    /// <summary>
    /// A relative path whose folders differ from the project's - or a bare file name -
    /// found by its trailing segments. First match wins; build output is skipped.
    /// </summary>
    private static string? FindByName(string root, string path)
    {
        if (string.IsNullOrEmpty(root) || !Directory.Exists(root))
        {
            return null;
        }

        var tail = path.Replace('/', '\\').TrimStart('.', '\\');
        var name = Path.GetFileName(tail);
        if (name.Length == 0)
        {
            return null;
        }

        var pending = new Stack<string>();
        pending.Push(root);

        while (pending.Count > 0)
        {
            var dir = pending.Pop();
            try
            {
                foreach (var file in Directory.EnumerateFiles(dir, name))
                {
                    if (file.EndsWith(tail, StringComparison.OrdinalIgnoreCase))
                    {
                        return file;
                    }
                }

                foreach (var sub in Directory.EnumerateDirectories(dir))
                {
                    if (!SkippedFolders.Contains(Path.GetFileName(sub)))
                    {
                        pending.Push(sub);
                    }
                }
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
            }
        }

        return null;
    }

    /// <summary>An agent-made diff - one edit, or a file's whole session - in the diff tab.</summary>
    private void ShowAgentDiff(string path, Codale.Git.FileDiff diff)
    {
        var absolute = ResolveWorkspacePath(path);
        EnsureDiffTab();
        SelectTab(_diffTabItem);
        ViewModel.DiffViewer.LoadDiffs(
            Path.GetFileName(absolute),
            ToRepoRelative(absolute) ?? absolute,
            [diff with { Path = ToRepoRelative(absolute) ?? absolute }],
            File.Exists(absolute));
    }

    /// <summary>Clicking an explore or subagent entry in the chat opens its peek, as selecting it in the task list does.</summary>
    private void OnChatTaskPeekRequested(object? sender, ToolCallItem call)
    {
        if (sender is ChatTab { ViewModel: { } chat })
        {
            var task = chat.TaskForCall(call);

            if (task is null && call.IsShellTool)
            {
                task = new RunningTaskItem
                {
                    ToolUseId = call.ToolUseId,
                    Kind = RunningTaskKind.Shell,
                    Title = call.Command,
                    Header = RunningTaskItem.CommandHeader(call.Command),
                    Status = call.IsWorking ? RunningTaskStatus.Running
                        : call.Status == ToolCallStatus.Succeeded ? RunningTaskStatus.Completed : RunningTaskStatus.Failed,
                };
                if (call.Output is { Length: > 0 } output)
                    task.AppendOutput(output);
            }

            if (task is not null)
            {
                SetPeek(task);
            }
        }
    }

    /// <summary>A live plan proposal opens beside its chat, when that chat is the one on screen.</summary>
    private void OnChatPlanProposed(object? sender, SessionArtifact plan)
    {
        if (ReferenceEquals(sender, ViewModel.Chat))
        {
            ShowArtifactBeside(plan);
        }
    }

    private void OnChatPlanOpenRequested(object? sender, ToolCallItem call)
    {
        var artifact = ViewModel.Chat.Artifacts.FirstOrDefault(a => a.ToolUseId == call.ToolUseId)
            ?? new SessionArtifact { Kind = SessionArtifactKind.Plan, ToolUseId = call.ToolUseId, Markdown = call.PlanText ?? "" };
        ShowArtifactFromChat(artifact);
    }

    /// <summary>An artifact clicked in a conversation: plans and documents open beside it; files keep their own handling.</summary>
    private void ShowArtifactFromChat(SessionArtifact artifact)
    {
        if (artifact.Kind == SessionArtifactKind.File)
        {
            ShowArtifact(artifact);
            return;
        }

        ShowArtifactBeside(artifact);
    }

    private void ShowArtifact(SessionArtifact artifact)
    {
        if (artifact.Kind == SessionArtifactKind.File)
        {
            // The path is chosen by the agent, so it is revealed rather than launched: opening it
            // would run an .exe, .bat or .ps1 on a click.
            if (artifact.SourcePath is { } output && File.Exists(output))
            {
                // Images peek in place, the same preview as pasted images in the chat.
                if (Path.GetExtension(output).ToLowerInvariant() is ".png" or ".jpg" or ".jpeg" or ".gif" or ".bmp" or ".webp")
                {
                    ImageLightbox.Show(XamlRoot, output);
                    return;
                }

                try
                {
                    Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{output}\"") { UseShellExecute = true });
                }
                catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
                {
                    // Explorer unavailable: nothing to show.
                }
            }

            return;
        }

        if (_artifactTab is null)
        {
            _artifactTab = new ArtifactTab();
            _artifactTab.RevisionRequested += (plan, message) =>
                _ = ViewModel.Chat.SendPlanRevisionAsync(message, plan);
            _artifactTabItem = new TabViewItem
            {
                IsClosable = true,
                IconSource = new FontIconSource { Glyph = "\uE8FD" },
                Content = _artifactTab,
            };
            AddTab(_artifactTabItem);
            UpdateEmptyState();
        }

        _artifactTab.Show(artifact);
        _artifactTabItem!.Header = artifact.Title.Length > 28 ? artifact.Title[..28] + "…" : artifact.Title;
        SelectTab(_artifactTabItem);

        // The tab follows plan takeovers, so it must listen to the chat the plan came
        // from; switching to another chat's plan re-aims the subscription.
        if (!ReferenceEquals(_planWatchedChat, ViewModel.Chat))
        {
            _planWatchedChat?.PlanReplaced -= OnPlanReplaced;

            _planWatchedChat = ViewModel.Chat;
            _planWatchedChat.PlanReplaced += OnPlanReplaced;
        }
    }

    private ChatViewModel? _planWatchedChat;

    /// <summary>A proposal replaced a listed plan: a tab still showing the old one follows it.</summary>
    private void OnPlanReplaced(object? sender, (SessionArtifact OldPlan, SessionArtifact NewPlan) e)
    {
        if (_artifactTab is not null && ReferenceEquals(_artifactTab.Artifact, e.OldPlan))
        {
            ShowArtifact(e.NewPlan);
        }
    }

    /// <summary>Tool paths may be bare relative names; they live under the project.</summary>
    private string ResolveWorkspacePath(string path)
    {
        if (File.Exists(path))
        {
            return path;
        }

        // A relative path is tried under the primary project first, then under each linked folder.
        foreach (var root in ViewModel.ExtraFolders.Roots.Select(r => r.Path).Prepend(ViewModel.Git.RepositoryRoot ?? ViewModel.ProjectPath))
        {
            var candidate = Path.Combine(root, path.Replace('/', '\\'));
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        return path;
    }

    /// <summary>
    /// Absolute tool path back to relative to the repository that holds it (the project's or a linked
    /// folder's, see <see cref="RepositoryFolderOf"/>); null when the file sits outside every repository.
    /// </summary>
    private string? ToRepoRelative(string path)
    {
        var root = ViewModel.Git.RepositoryFor(path)?.Root ?? ViewModel.Git.RepositoryRoot ?? ViewModel.ProjectPath;
        if (string.IsNullOrEmpty(root))
        {
            return null;
        }

        try
        {
            return WorkspacePaths.RelativeWithin(root, path);
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>The folder of the repository holding <paramref name="absolutePath"/>; the one the panel shows when none is known to.</summary>
    private string RepositoryFolderOf(string absolutePath) =>
        ViewModel.Git.RepositoryFor(absolutePath)?.Directory ?? ViewModel.Git.ActiveRepositoryPath;

    private async Task ShowChangeDiffAsync(GitFileStatus change)
    {
        var absolute = ResolveGitPath(change.Path);
        EnsureDiffTab();
        SelectTab(_diffTabItem);
        await ViewModel.DiffViewer.LoadFileAsync(change.Path, absolute is not null && File.Exists(absolute), ViewModel.Git.ActiveRepositoryPath);
    }

    /// <summary>View diff on a file-tree node: same diff tab, path rewritten to relative to the repository holding it.</summary>
    private async Task ShowNodeDiffAsync(FileNode node)
    {
        var item = ViewModel.Git.RepositoryFor(node.FullPath);
        var root = item?.Root ?? ViewModel.Git.RepositoryRoot ?? ViewModel.ProjectPath;
        var relative = Path.GetRelativePath(root, node.FullPath).Replace('\\', '/');
        EnsureDiffTab();
        SelectTab(_diffTabItem);
        await ViewModel.DiffViewer.LoadFileAsync(relative, File.Exists(node.FullPath), item?.Directory ?? ViewModel.Git.ActiveRepositoryPath);
    }

    private bool CanCommit(bool isBusy, bool isGeneratingCommitMessage) =>
        !isBusy && !isGeneratingCommitMessage;

    /// <summary>Click on a commit in the history graph: show everything it changed.</summary>
    private async void OnGitCommitClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is not GitCommit commit)
        {
            return;
        }

        EnsureDiffTab();
        SelectTab(_diffTabItem);
        await ViewModel.DiffViewer.LoadCommitAsync(commit);
    }

    /// <summary>The history menu is one shared flyout; remember which commit row opened it.</summary>
    private void OnCommitMenuOpening(object? sender, object e) =>
        _commitMenuItem = ((sender as MenuFlyout)?.Target as FrameworkElement)?.DataContext as GitCommit;

    private async void OnCommitMenuViewChanges(object sender, RoutedEventArgs e)
    {
        if (_commitMenuItem is not { } commit)
        {
            return;
        }

        EnsureDiffTab();
        SelectTab(_diffTabItem);
        await ViewModel.DiffViewer.LoadCommitAsync(commit);
    }

    private static void CopyToClipboard(string text)
    {
        var package = new Windows.ApplicationModel.DataTransfer.DataPackage();
        package.SetText(text);
        Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(package);
    }

    private void OnCommitMenuCopySha(object sender, RoutedEventArgs e)
    {
        if (_commitMenuItem is { } commit)
        {
            CopyToClipboard(commit.Sha);
        }
    }

    private void OnCommitMenuCopyMessage(object sender, RoutedEventArgs e)
    {
        if (_commitMenuItem is { } commit)
        {
            CopyToClipboard(commit.Subject);
        }
    }

    private async void OnCommitMenuNewBranch(object sender, RoutedEventArgs e)
    {
        if (_commitMenuItem is { } commit &&
            await PromptTextAsync($"New branch at {commit.ShortSha}", "Branch name") is { } name)
        {
            await ViewModel.Git.CreateBranchAtAsync(name, commit);
        }
    }

    private async void OnCommitMenuCheckout(object sender, RoutedEventArgs e)
    {
        if (_commitMenuItem is { } commit)
        {
            await ViewModel.Git.CheckoutCommitAsync(commit);
        }
    }

    private async void OnCommitMenuCherryPick(object sender, RoutedEventArgs e)
    {
        if (_commitMenuItem is { } commit)
        {
            await ViewModel.Git.CherryPickAsync(commit);
        }
    }

    private async void OnCommitMenuRevert(object sender, RoutedEventArgs e)
    {
        if (_commitMenuItem is { } commit)
        {
            await ViewModel.Git.RevertCommitAsync(commit);
        }
    }

    /// <summary>Reset rewrites the branch (and, hard, the working tree), so it always asks.</summary>
    private async void OnCommitMenuReset(object sender, RoutedEventArgs e)
    {
        if (_commitMenuItem is not { } commit || (sender as FrameworkElement)?.Tag is not string mode)
        {
            return;
        }

        var consequence = mode switch
        {
            "soft" => "Commits after it are undone; their changes stay staged.",
            "mixed" => "Commits after it are undone; their changes stay in your working tree, unstaged.",
            _ => "Commits after it are undone and every uncommitted change is thrown away for good.",
        };

        var dialog = AppDialog.Apply(new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = $"Reset to {commit.ShortSha}?",
            Content = $"Move the current branch back to \"{commit.Subject}\". {consequence}",
            PrimaryButtonText = "Reset",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
        }, mode is "soft" or "mixed" ? DialogTone.Warning : DialogTone.Danger, AppDialog.Glyphs.Undo);

        if (await dialog.ShowAsync() == ContentDialogResult.Primary)
        {
            await ViewModel.Git.ResetToAsync(commit, mode);
        }
    }

    /// <summary>Change paths are relative to the repository root, which may sit above the project folder.</summary>
    /// <summary>Opens a file the diff shows, by its repository-relative path: in the main editor, or beside it.</summary>
    private void OpenRepositoryFile(string relativePath, bool beside)
    {
        if (ResolveGitPath(relativePath) is not { } absolute)
        {
            return;
        }

        if (beside)
        {
            _ = ShowFileBesideAsync(absolute);
        }
        else
        {
            ShowFile(absolute);
        }
    }

    /// <summary>
    /// A repository-relative path made absolute: under the repository the diff tab last read, else the one
    /// the panel shows, else whichever other repository of the workspace has the file.
    /// </summary>
    private string? ResolveGitPath(string relativePath)
    {
        var roots = new List<string>();
        foreach (var folder in new[] { ViewModel.DiffViewer.RepositoryPath, _sideDiffViewModel?.RepositoryPath })
        {
            if (folder is not null && ViewModel.Git.RepositoryFor(folder)?.Root is { } viewerRoot)
            {
                roots.Add(viewerRoot);
            }
        }

        if (ViewModel.Git.RepositoryRoot is { } activeRoot)
        {
            roots.Add(activeRoot);
        }

        roots.AddRange(ViewModel.Git.KnownRepositories().Select(known => known.Root));

        string? first = null;
        foreach (var root in roots)
        {
            if (WorkspacePaths.ResolveUnder(root, relativePath) is { } candidate)
            {
                first ??= candidate;
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
        }

        return first;
    }


    /// <summary>
    /// Opens a file the way a preview tab works: the click shows it in the single
    /// preview tab (italic header), and each further click replaces that tab's
    /// contents. Editing the file pins its tab, so the next click opens a fresh
    /// preview and the edited file stays open.
    /// </summary>
    private void ShowFile(string path, bool revealInTree = true) => _ = ShowFileTabAsync(path, revealInTree);

    private async Task<EditorTabEntry> ShowFileTabAsync(string path, bool revealInTree = true)
    {
        if (revealInTree)
        {
            RevealFileInFilesPanel(path);
        }

        // A pinned tab already showing this file wins over the preview tab.
        var open = _editorTabs.FirstOrDefault(t =>
            !t.Tab.ViewModel.IsPreview && PathsEqual(t.Tab.ViewModel.FilePath, path));
        if (open is not null)
        {
            SelectTab(open.Item);
            _ = open.Tab.CheckAndUpdateIfModifiedAsync();
            return open;
        }

        if (_previewTab is { } preview)
        {
            // The preview is always read from disk: it cannot hold unsaved edits,
            // because the first keystroke pins the tab. Re-clicking picks up outside
            // changes instead of showing stale text.
            await preview.Tab.OpenFileAsync(path);
            SelectTab(preview.Item);
            return preview;
        }

        var entry = CreateEditorTab(isPreview: true);
        await entry.Tab.OpenFileAsync(path);
        SelectTab(entry.Item);
        return entry;
    }

    /// <summary>A search result: open the file and mark what the search found in it.</summary>
    private async Task ShowSearchResultAsync(SearchOpenRequest request, SearchViewModel? source = null)
    {
        var query = (source ?? ViewModel.Search).Query.ReplaceLineEndings(" ");
        var entry = await ShowFileTabAsync(request.FilePath);
        var count = request.Spans.Count;
        var label = source == ViewModel.References && request.Reason.Length > 0
            ? request.Reason
            : count == 1 ? "1 match" : $"{count} matches";

        entry.Tab.ShowHighlights(
            request.Spans,
            $"{label} · {query}",
            reveal: true,
            current: request.Current,
            moveCaret: true,
            bands: true,
            query: request.Terms);
    }

    /// <summary>Creates an editor tab with its own view model and registers it.</summary>
    private EditorTabEntry CreateEditorTab(bool isPreview) => AdoptEditorTab(NewEditorSurface(isPreview), isPreview);

    /// <summary>An editor surface with its own view model, not yet in any tab: the tab strip or the side preview hosts it.</summary>
    private EditorTab NewEditorSurface(bool isPreview)
    {
        var editor = new EditorViewModel { IsPreview = isPreview };

        // A save changes the working tree, so git re-colours the file tree now rather than on the next poll.
        editor.Saved += (_, _) => _ = ViewModel.Git.RefreshAsync();
        var tab = new EditorTab(ViewModel.Smart, ViewModel.Syntax) { ProjectRoot = ViewModel.ProjectPath, Knowledge = ViewModel.Features.Knowledge, Owner = _window }.WithViewModel(editor);
        tab.FindReferencesRequested += (_, reference) => ShowReferences(reference);
        return tab;
    }

    /// <summary>Puts an editor surface in a tab of its own and registers it: a fresh one, or one moved out of the side preview.</summary>
    private EditorTabEntry AdoptEditorTab(EditorTab tab, bool isPreview)
    {
        tab.ViewModel.IsPreview = isPreview;
        var item = new TabViewItem
        {
            IsClosable = true,
            Content = tab
        };
        item.DoubleTapped += OnEditorTabDoubleTapped;
        item.PointerPressed += (_, _) => _ = tab.CheckAndUpdateIfModifiedAsync();
        item.GotFocus += (_, _) => _ = tab.CheckAndUpdateIfModifiedAsync();

        var entry = new EditorTabEntry(item, tab);
        tab.Edited += (_, _) => PromoteEditorTab(entry);
        tab.LanguageChanged += (_, _) =>
        {
            if (ReferenceEquals(ActiveEditorTab(), tab))
            {
                UpdateLanguageButton();
            }
        };

        _editorTabs.Add(entry);
        if (isPreview)
        {
            _previewTab = entry;
        }

        ApplyHeader(entry);
        AddTab(item);
        UpdateEmptyState();
        return entry;
    }

    /// <summary>
    /// The first edit (or save, or a double-click on the header) claims the tab: it
    /// stops being the preview, so replacing the preview on the next file click can
    /// no longer touch it. The header's bindings pick the change up on their own.
    /// </summary>
    private void PromoteEditorTab(EditorTabEntry entry)
    {
        if (_previewTab != entry)
        {
            return;
        }

        _previewTab = null;
        entry.Tab.ViewModel.IsPreview = false;
    }

    private void OnEditorTabDoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if (sender is TabViewItem item &&
            _editorTabs.FirstOrDefault(t => ReferenceEquals(t.Item, item)) is { } entry)
        {
            PromoteEditorTab(entry);
        }
    }

    /// <summary>
    /// Tab chrome: a state icon (preview, new file, edited, saved) and the file name,
    /// italic while it is still a preview. All of it binds against the tab's own view
    /// model, so promotions, edits and save-as renames update the tab on their own.
    /// </summary>
    private void ApplyHeader(EditorTabEntry entry)
    {
        var vm = entry.Tab.ViewModel;

        var icon = new FontIcon { FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
        icon.SetBinding(FontIcon.GlyphProperty, new Binding
        {
            Path = new PropertyPath("TabState"),
            Source = vm,
            Converter = (IValueConverter)Resources["TabStateToGlyph"],
        });

        icon.SetBinding(FontIcon.FontFamilyProperty, new Binding
        {
            Path = new PropertyPath("TabState"),
            Source = vm,
            Converter = (IValueConverter)Resources["TabStateToFontFamily"],
        });

        icon.SetBinding(FontIcon.ForegroundProperty, new Binding
        {
            Path = new PropertyPath("TabState"),
            Source = vm,
            Converter = (IValueConverter)Resources["TabStateToBrush"],
        });

        var name = new TextBlock
        {
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
        };
        name.SetBinding(TextBlock.TextProperty, new Binding
        {
            Path = new PropertyPath("FileName"),
            Source = vm,
            TargetNullValue = "Untitled",
        });
        name.SetBinding(TextBlock.FontStyleProperty, new Binding
        {
            Path = new PropertyPath("IsPreview"),
            Source = vm,
            Converter = (IValueConverter)Resources["PreviewToItalic"],
        });

        // The file's git state, as VS Code decorates a tab: name coloured (struck through when
        // deleted) and a one-letter badge. Clean files keep the theme's own text colour.
        var badge = new TextBlock
        {
            FontSize = 10,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
        };

        void ApplyGit()
        {
            var brush = GitStatusBrushConverter.ForChange(vm.GitStatus);
            if (brush is null)
            {
                name.ClearValue(TextBlock.ForegroundProperty);
            }
            else
            {
                name.Foreground = brush;
            }

            name.TextDecorations = vm.GitStatus == GitChangeKind.Deleted
                ? Windows.UI.Text.TextDecorations.Strikethrough
                : Windows.UI.Text.TextDecorations.None;
            badge.Text = vm.GitBadge;
            badge.Foreground = brush;
            badge.Visibility = vm.GitBadge.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        ApplyGit();
        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(EditorViewModel.GitStatus))
            {
                ApplyGit();
            }
        };

        entry.Item.Header = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            Children = { icon, name, badge },
        };
    }

    /// <summary>Windows paths: case-insensitive comparison.</summary>
    private static bool PathsEqual(string? a, string? b) =>
        string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private void OnCentreTabCloseRequested(TabView sender, TabViewTabCloseRequestedEventArgs args)
    {
        // Closing a working chat or a terminal with a command running kills it: ask first. A
        // terminal whose shell exited, or whose command has finished, closes without asking.
        var running = new List<string>();
        if (_chatTabs.FirstOrDefault(t => ReferenceEquals(t.Item, args.Item)) is { } busyChat)
        {
            if (busyChat.Chat.IsBusy)
            {
                running.Add($"Chat: {busyChat.Chat.TabTitle}");
            }

        }
        else if (_terminalTabs.FirstOrDefault(t => ReferenceEquals(t.Item, args.Item)) is { } busyTerminal
            && busyTerminal.Terminal.Activity == TerminalActivity.Busy
            && busyTerminal.Terminal.IsCommandRunning)
        {
            running.Add($"Command: {busyTerminal.Terminal.CommandName ?? "terminal"}");
        }
        else if (ReferenceEquals(args.Item, _multiAgentTabItem) && ViewModel.MultiAgent is { IsBusy: true })
        {
            running.Add("Multi Agent: the team is working");
        }

        if (running.Count > 0 && !_closeTabConfirmed)
        {
            _ = ConfirmThenCloseTabAsync(sender, args, running);
            return;
        }

        _closeTabConfirmed = false;
        sender.TabItems.Remove(args.Item);
        UpdateEmptyState();
        UpdateSessionPanelForActiveTab();

        if (_editorTabs.FirstOrDefault(t => ReferenceEquals(t.Item, args.Item)) is { } entry)
        {
            _editorTabs.Remove(entry);

            if (_previewTab == entry)
            {
                _previewTab = null;
            }

            entry.Tab.ViewModel.Close();
            entry.Tab.CloseHost();

            if (ReferenceEquals(ViewModel.ActiveEditor, entry.Tab.ViewModel))
            {
                ViewModel.ActiveEditor = null;
            }

            return;
        }

        if (_chatTabs.FirstOrDefault(t => ReferenceEquals(t.Item, args.Item)) is { } chatEntry)
        {
            DetachChatTab(chatEntry);
        }
        else if (ReferenceEquals(args.Item, _diffTabItem))
        {
            _diffTab = null;
            _diffTabItem = null;
        }
        else if (ReferenceEquals(args.Item, _artifactTabItem))
        {
            _artifactTab = null;
            _artifactTabItem = null;
            _planWatchedChat?.PlanReplaced -= OnPlanReplaced;
            _planWatchedChat = null;
        }
        else if (_terminalTabs.FirstOrDefault(t => ReferenceEquals(t.Item, args.Item)) is { } terminalEntry)
        {
            CloseTerminalTab(terminalEntry);
        }
        else if (ReferenceEquals(args.Item, _searchTabItem))
        {
            _searchTab = null;
            _searchTabItem = null;
        }
        else if (ReferenceEquals(args.Item, _multiAgentTabItem))
        {
            CloseMultiAgentTab();
        }
    }

    private bool _closeTabConfirmed;

    private async Task ConfirmThenCloseTabAsync(TabView sender, TabViewTabCloseRequestedEventArgs args, List<string> running)
    {
        if (!await Codale.App.Controls.RunningWorkPrompt.ConfirmAsync(XamlRoot, running, "Closing this tab"))
        {
            return;
        }

        _closeTabConfirmed = true;
        OnCentreTabCloseRequested(sender, args);
    }

    private void OnTitleBarMcpToolsRequested(object? sender, EventArgs e)
    {
        if (sender is MainWindow window)
        {
            if (FlyoutBase.GetAttachedFlyout(McpToolsHost) is { } flyout)
            {
                flyout.ShowAt(window.McpToolsButtonAnchor);
            }
        }
    }

    private void OnServeProjectSplitClick(SplitButton sender, SplitButtonClickEventArgs e) => ServeProjectFolder();

    private void OnServeProjectFolderClick(object sender, RoutedEventArgs e) => ServeProjectFolder();

    private void ServeProjectFolder()
    {
        if (ViewModel is { } vm)
        {
            vm.McpTools.ServeFolder(vm.McpTools.ProjectPath);
        }
    }

    private async void OnServeOtherFolderClick(object sender, RoutedEventArgs e)
    {
        // The picker would light-dismiss the flyout anyway; close it so it does not flicker back.
        FlyoutBase.GetAttachedFlyout(McpToolsHost)?.Hide();
        try
        {
            var picker = new FolderPicker { SuggestedStartLocation = PickerLocationId.ComputerFolder };
            picker.FileTypeFilter.Add("*");

            PickerOwner.Attach(picker, _window?.WindowHandle);

            if (await picker.PickSingleFolderAsync() is { } folder)
            {
                ViewModel?.McpTools.ServeFolder(folder.Path);
            }
        }
        catch (Exception)
        {
        }
    }

    private void OnOpenServedClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: ServedFolderItem item })
        {
            McpToolsViewModel.OpenUrl(item.Url);
        }
    }

    private void OnCopyServedClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: ServedFolderItem item })
        {
            McpToolsViewModel.CopyUrl(item.Url);
        }
    }

    private void OnStopServedClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: ServedFolderItem item })
        {
            ViewModel?.McpTools.StopServing(item.Id);
        }
    }

    private void OnTitleBarCommandsRequested(object? sender, EventArgs e)
    {
        if (sender is MainWindow window)
        {
            ShowCommandsFlyout(window.CommandsButtonAnchor);
        }
    }

    /// <summary>The commands menu while it is on screen, so its shortcut can close it again.</summary>
    private MenuFlyout? _commandsFlyout;

    private void ToggleCommandsFlyout()
    {
        if (_commandsFlyout is { IsOpen: true } open)
        {
            open.Hide();
        }
        else if (_window is { } window)
        {
            ShowCommandsFlyout(window.CommandsButtonAnchor);
        }
    }

    /// <summary>
    /// The commands menu: what is running, what can run, and the files both came
    /// from. Built fresh on every open, so a config edited anywhere is current.
    /// </summary>
    private void ShowCommandsFlyout(FrameworkElement anchor)
    {
        var menu = new MenuFlyout { Placement = FlyoutPlacementMode.Bottom };

        // Same rounded presenter as the + button's menu, which lives in XAML.
        var presenterStyle = new Style(typeof(MenuFlyoutPresenter));
        presenterStyle.Setters.Add(new Setter(Control.CornerRadiusProperty, new CornerRadius(8)));
        menu.MenuFlyoutPresenterStyle = presenterStyle;

        var running = ViewModel.RunningCommands;
        if (running.Count > 0)
        {
            AddFlyoutHeader(menu, "Running");
            foreach (var run in running)
            {
                var item = new MenuFlyoutItem
                {
                    Text = run.CommandName,
                    Tag = run,
                    Icon = new FontIcon { Glyph = "\uE76C" },
                };
                ToolTipService.SetToolTip(item, run.CommandText);
                item.Click += OnRunningCommandClick;
                menu.Items.Add(item);
            }

            menu.Items.Add(new MenuFlyoutSeparator());
        }

        var commands = ViewModel.SavedCommands();
        IReadOnlyList<(WorkspaceRoot Root, IReadOnlyList<ProjectCommand> Commands)> linked;
        try
        {
            linked = ViewModel.LinkedFolderCommands();
        }
        catch (Exception)
        {
            linked = [];
        }

        MenuFlyoutItem CommandItem(ProjectCommand command, string text)
        {
            var item = new MenuFlyoutItem
            {
                Text = text,
                Tag = command,
                Icon = new FontIcon { Glyph = "\uE768" },
            };
            // A saved script's command line is Codale's own interpreter invocation; show the script instead.
            ToolTipService.SetToolTip(item, (command.Script ?? command.Command) +
                (command.Folder is { } folder ? $"\nRuns in {ProjectCommandRun.WorkingDirectoryFor(command, folder)}" : ""));
            item.Click += OnCommandItemClick;
            return item;
        }

        if (commands.Count == 0 && linked.Count == 0)
        {
            AddFlyoutHeader(menu, "No saved commands");
        }
        else
        {
            if (linked.Count > 0 && commands.Count > 0)
            {
                AddFlyoutHeader(menu, ViewModel.DisplayName);
            }

            foreach (var command in commands)
            {
                menu.Items.Add(CommandItem(command, command.Name));
            }

            // Each linked folder gets a submenu: its saved commands first, then the ones found in its files.
            foreach (var (root, folderCommands) in linked)
            {
                var sub = new MenuFlyoutSubItem
                {
                    Text = root.Label,
                    Icon = new FontIcon { Glyph = "\uE8B7" },
                };
                ToolTipService.SetToolTip(sub, root.Path);

                var saved = folderCommands.Where(c => c.Source == CommandSource.Codale).ToList();
                var detected = folderCommands.Where(c => c.Source != CommandSource.Codale).ToList();
                foreach (var command in saved)
                {
                    sub.Items.Add(CommandItem(command, command.ShortName));
                }

                if (saved.Count > 0 && detected.Count > 0)
                {
                    sub.Items.Add(new MenuFlyoutSeparator());
                }

                foreach (var command in detected)
                {
                    sub.Items.Add(CommandItem(command, $"{command.ShortName}  \u00B7  {command.SourceLabel}"));
                }

                menu.Items.Add(sub);
            }
        }

        menu.Items.Add(new MenuFlyoutSeparator());

        // Several commands at once - the backend's and the app's dev servers - each in its own tab.
        if (commands.Count + linked.Sum(entry => entry.Commands.Count) > 1)
        {
            var together = new MenuFlyoutItem
            {
                Text = "Run several together…",
                Icon = new FontIcon { Glyph = "" },
            };
            together.Click += (_, _) =>
            {
                _commandsFlyout?.Hide();
                _ = ShowRunTogetherAsync();
            };
            menu.Items.Add(together);
        }

        var edit = new MenuFlyoutItem
        {
            Text = "Edit commands…",
            Icon = new FontIcon { Glyph = "\uE70F" },
        };
        edit.Click += OnEditCommandsClick;
        menu.Items.Add(edit);

        // The open menu holds the keyboard focus in its own popup, out of reach of the
        // window's key handler; a menu item's accelerator is how the chord reaches it.
        if (KeyChord.Parse(ViewModel.Shortcuts.Get(KeyboardShortcuts.ToggleCommands)) is { } toggle)
        {
            var accelerator = new KeyboardAccelerator
            {
                Key = toggle.Key,
                Modifiers = (toggle.Ctrl ? Windows.System.VirtualKeyModifiers.Control : 0)
                    | (toggle.Shift ? Windows.System.VirtualKeyModifiers.Shift : 0)
                    | (toggle.Alt ? Windows.System.VirtualKeyModifiers.Menu : 0),
            };
            accelerator.Invoked += (_, args) =>
            {
                args.Handled = true;
                menu.Hide();
            };
            edit.KeyboardAccelerators.Add(accelerator);
            edit.KeyboardAcceleratorTextOverride = " ";
        }

        _commandsFlyout = menu;
        menu.ShowAt(anchor);
    }

    /// <summary>A quiet label row; menu flyouts have no section header of their own.</summary>
    private static void AddFlyoutHeader(MenuFlyout menu, string text) =>
        menu.Items.Add(new MenuFlyoutItem { Text = text, IsEnabled = false });

    private void OnRunningCommandClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: TerminalViewModel terminal })
        {
            RevealTerminal(terminal);
        }
    }

    private void OnCommandItemClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: ProjectCommand command })
        {
            OpenCommandTab(command);
        }
    }

    private void OnEditCommandsClick(object sender, RoutedEventArgs e)
    {
        // The dialog must not open while the menu's popup still holds focus.
        _commandsFlyout?.Hide();
        _ = ShowCommandEditorAsync();
    }

    /// <summary>
    /// Opens the command in a terminal tab - or brings the live terminal for it to
    /// the front: one command, one tab, so a second click never starts a second copy.
    /// </summary>
    private void OpenCommandTab(ProjectCommand command)
    {
        var terminal = ViewModel.RunProjectCommand(command);

        if (_terminalTabs.FirstOrDefault(t => ReferenceEquals(t.Terminal, terminal)) is { } existing)
        {
            SelectTab(existing.Item);
            return;
        }

        AddTerminalTab(terminal);
    }

    /// <summary>Brings a terminal's tab to the front; its output has been growing off-screen.</summary>
    private void RevealTerminal(TerminalViewModel terminal)
    {
        if (_terminalTabs.FirstOrDefault(t => ReferenceEquals(t.Terminal, terminal)) is { } existing)
        {
            SelectTab(existing.Item);
        }
    }

    /// <summary>The running-command count rides from the workspace onto the title-bar badge.</summary>
    private void OnWorkspacePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(WorkspaceViewModel.RunningCommandCount))
        {
            _window?.SetCommandsBadge(ViewModel.RunningCommandCount);
        }
        else if (e.PropertyName == nameof(WorkspaceViewModel.Panel))
        {
            // The peek belongs to a session's task list: reset when the active session changes.
            SetPeek(null);
        }
    }

    /// <summary>Git panel's History: a collapsed list must give its star row back, not leave a blank band.</summary>
    private void OnGitHistorySectionClick(object sender, RoutedEventArgs e) =>
        GitHistoryRow.Height = GitHistorySection.IsChecked == true ? new GridLength(1, GridUnitType.Star) : GridLength.Auto;

    /// <summary>
    /// The session panel belongs to an agent session, and follows the tab in front: a Claude chat tab shows
    /// that chat's full panel, a terminal CLI's tab shows that CLI's own simple panel.
    /// </summary>
    private void UpdateSessionPanelForActiveTab()
    {
        if (ViewModel is null)
        {
            return;
        }

        var chatInFront = ChatTabInFront();
        var cliInFront = CliSessionInFront();
        if (chatInFront is not null)
        {
            ViewModel.Panel = chatInFront.Chat;
        }
        else if (cliInFront is not null)
        {
            ViewModel.Panel = cliInFront;
        }
        else if (IsCliInSession())
        {
            // The session on the panel may have ended while another tab was in front.
            if (ViewModel.Panel is { IsTerminalSession: true } shown && !ViewModel.TerminalSessions.Contains(shown))
            {
                ViewModel.Panel = ViewModel.Chat;
            }
        }

        // The peek belongs to a session's task list: it goes when that session's tab does.
        if (chatInFront is null && cliInFront is null)
        {
            SetPeek(null);
        }
    }

    /// <summary>
    /// Opens the peek beside the chat at half width (the splitter can move it), swaps
    /// to another task, or - with null - closes it and gives the tabs the full width.
    /// </summary>
    private void SetPeek(RunningTaskItem? task)
    {
        if (task is null)
        {
            PeekPane.Detach();
            PeekPane.Visibility = Visibility.Collapsed;
            if (ReferencesPane.Visibility != Visibility.Visible && !IsSidePreviewOpen)
            {
                CloseSideColumn();
            }

            return;
        }

        // The side column holds one thing at a time: the peek, the references or a preview.
        YieldSidePreview();
        ReferencesPane.Visibility = Visibility.Collapsed;
        OpenSideColumn();
        PeekPane.Visibility = Visibility.Visible;
        var owner = ViewModel.Chats.Concat(ViewModel.TerminalSessions)
            .FirstOrDefault(chat => chat.RunningTasks.Contains(task)) ?? ViewModel.Panel;
        PeekPane.Show(task, ViewModel.ProjectPath, ViewModel.ExtraFolders.Folders);
    }

    private void OpenSideColumn()
    {
        if (PeekSplitter.Visibility == Visibility.Visible)
        {
            return;
        }

        CentreTabsColumn.Width = new GridLength(1, GridUnitType.Star);
        PeekSplitterColumn.Width = GridLength.Auto;
        PeekColumn.Width = new GridLength(1, GridUnitType.Star);
        PeekSplitter.Visibility = Visibility.Visible;
    }

    private void CloseSideColumn()
    {
        PeekSplitter.Visibility = Visibility.Collapsed;
        PeekSplitterColumn.Width = new GridLength(0);
        PeekColumn.Width = new GridLength(0);
        CentreTabsColumn.Width = new GridLength(1, GridUnitType.Star);
    }

    /// <summary>
    /// Shows the reference path beside the editor, with each result opening its source.
    /// </summary>
    private void ShowReferences(ReferenceQuery reference)
    {
        if (ReferencesList.ViewModel is null)
        {
            ReferencesList.ViewModel = ViewModel.References;
            ReferencesList.FileOpenRequested += async (_, request) =>
            {
                try
                {
                    await ShowSearchResultAsync(request, ViewModel.References);
                }
                catch (Exception)
                {
                }
            };
        }

        if (PeekPane.Visibility == Visibility.Visible)
        {
            PeekPane.Detach();
            PeekPane.Visibility = Visibility.Collapsed;
        }

        YieldSidePreview();
        OpenSideColumn();
        ReferencesPane.Visibility = Visibility.Visible;
        ReferencesTitle.Text = $"References · {reference.Text.ReplaceLineEndings(" ")}";
        ViewModel.References.FindReferences(reference);
    }

    private void OnReferencesCloseClick(object sender, RoutedEventArgs e)
    {
        _ = ViewModel.References.StopCommand.ExecuteAsync(null);
        ReferencesPane.Visibility = Visibility.Collapsed;
        if (!IsSidePreviewOpen && PeekPane.Visibility != Visibility.Visible)
        {
            CloseSideColumn();
        }
    }

    private void OnPeekCloseRequested(object? sender, EventArgs e) => SetPeek(null);

    private async void OnPeekStopRequested(object? sender, RunningTaskItem task)
    {
        if (ViewModel is not null)
        {
            await ViewModel.Panel.StopTaskAsync(task);
        }
    }

    /// <summary>
    /// The chat that was last in front if it still has a tab, else any chat tab, else a
    /// new conversation (offering the CLI install when it is missing).
    /// </summary>
    private async Task BringChatToFrontAsync()
    {
        if ((_chatTabs.FirstOrDefault(e => ReferenceEquals(e.Chat, ViewModel.Chat)) ?? _chatTabs.LastOrDefault()) is { } existing)
        {
            ShowChatTab(existing.Chat);
            return;
        }

        await OpenChatOrOfferInstallAsync();
    }

    private void OnTitleBarLeftPanelToggled(object? sender, EventArgs e) => ToggleLeftPanel();

    private void ToggleLeftPanel()
    {
        var visible = LeftPanel.Visibility == Visibility.Visible;
        LeftPanel.Visibility = visible ? Visibility.Collapsed : Visibility.Visible;
        LeftSplitter.Visibility = LeftPanel.Visibility;

        // The column keeps an explicit width (the splitter writes pixel widths as
        // the panel is dragged), so it stays put when the pivot is hidden; zero it
        // and restore what it was.
        if (visible)
        {
            _leftPanelWidth = LeftColumn.Width;
            // MinWidth would otherwise keep reserving space at zero width.
            LeftColumn.MinWidth = 0;
            LeftColumn.Width = new GridLength(0);
        }
        else
        {
            LeftColumn.MinWidth = 200;
            LeftColumn.Width = _leftPanelWidth;
        }

        // The centre card's left margin only exists next to the splitter; when the
        // panel is gone it needs its own gap from the window edge.
        CentreCard.Margin = visible ? new Thickness(0) : new Thickness(6, 0, 0, 0);
    }

    /// <summary>Runs the window-wide keyboard shortcut the user pressed (chords come from Settings).</summary>
    private void OnShortcutInvoked(object? sender, ShortcutEventArgs e)
    {
        if (ViewModel is null)
        {
            return;
        }

        e.Handled = true;
        switch (e.ActionId)
        {
            case KeyboardShortcuts.OpenTerminal:
                OpenTerminalTab();
                break;
            case KeyboardShortcuts.FocusShellCommand:
                OpenTerminalTab();
                break;
            case KeyboardShortcuts.ToggleLeftPanel:
                ToggleLeftPanel();
                break;
            case KeyboardShortcuts.NewFile:
                OpenNewFileTab();
                break;
            case KeyboardShortcuts.OpenChat:
                RunShortcut(OpenChatAndFocusAsync);
                break;
            case KeyboardShortcuts.ToggleCommands:
                ToggleCommandsFlyout();
                break;
            case KeyboardShortcuts.Search:
                FocusSearchFromShortcut();
                break;
            case KeyboardShortcuts.OpenBrowser:
                ViewModel.McpTools.OpenBrowserCommand.Execute(null);
                break;
            case KeyboardShortcuts.CycleMode:
                RunShortcut(CycleChatModeAsync);
                break;
            case KeyboardShortcuts.ShowGit:
                ShowGitPanel();
                break;
            case KeyboardShortcuts.StopChat:
                (ChatTabInFront()?.Chat ?? ViewModel.Chat).InterruptCommand.Execute(null);
                break;
            default:
                e.Handled = false;
                break;
        }
    }

    /// <summary>Starts an async shortcut; its failure is logged, not thrown into the key event.</summary>
    private static async void RunShortcut(Func<Task> action)
    {
        try
        {
            await action();
        }
        catch (Exception)
        {
        }
    }

    /// <summary>Chat in front: focus its prompt. Otherwise bring a chat up first, then focus.</summary>
    private async Task OpenChatAndFocusAsync()
    {
        if (ChatTabInFront() is null)
        {
            await BringChatToFrontAsync();
        }

        ChatTabInFront()?.Tab.FocusDraft();
    }

    /// <summary>
    /// Ctrl+F: with an editor in front the title bar box searches that file; otherwise
    /// the Search tab opens and the box takes the project query.
    /// </summary>
    private void FocusSearchFromShortcut()
    {
        var window = _window;
        if (window is null)
        {
            return;
        }

        if (_editorTabs.FirstOrDefault(t => ReferenceEquals(t.Item, ActiveTabItem)) is { } editor)
        {
            window.FocusSearch(editor.Tab.ViewModel.FileName ?? "this file");
            return;
        }

        window.FocusSearch();
    }

    /// <summary>The mode chip's order; the flyout lists them the same way.</summary>
    private static readonly string[] ModeCycle =
        [ChatViewModel.AutomaticMode, "manual", "plan", "auto"];

    private async Task CycleChatModeAsync()
    {
        var chat = ViewModel.Chat;
        if (!chat.CanChangeMode)
        {
            return;
        }

        // The CLI's older names for manual and full sit at the same stops.
        var current = chat.PermissionMode switch
        {
            "default" => "manual",
            "dontAsk" or "bypassPermissions" => "auto",
            var mode => mode,
        };

        var next = ModeCycle[(Array.IndexOf(ModeCycle, current) + 1) % ModeCycle.Length];
        await chat.SetPermissionModeAsync(next, remember: true);
    }

    private void ShowGitPanel()
    {
        if (LeftPanel.Visibility != Visibility.Visible)
        {
            ToggleLeftPanel();
        }

        GitTabButton.IsChecked = true;
    }

    /// <summary>The left panel's segmented switch: shows one page, and the Files actions only beside Files.</summary>
    private void OnLeftTabChecked(object sender, RoutedEventArgs e)
    {
        if (sender is not RadioButton { Tag: string page } || FilesPage is null || GitPage is null || HistoryPage is null || FilesActions is null)
        {
            return;
        }

        FilesPage.Visibility = page == "Files" ? Visibility.Visible : Visibility.Collapsed;
        GitPage.Visibility = page == "Git" ? Visibility.Visible : Visibility.Collapsed;
        HistoryPage.Visibility = page == "Session" ? Visibility.Visible : Visibility.Collapsed;
        FilesActions.Visibility = FilesPage.Visibility;
        if (page == "Session")
        {
            RefreshKnowledge();
        }
    }

    /// <summary>
    /// Expands the LeftPanel to the Files tab if collapsed or hidden, reveals the file
    /// in the tree hierarchy, selects it, and scrolls it into view.
    /// </summary>
    private void RevealFileInFilesPanel(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        var targetNode = ViewModel.Files.RevealPath(path);
        if (targetNode is null)
        {
            return;
        }

        if (LeftPanel.Visibility != Visibility.Visible)
        {
            ToggleLeftPanel();
        }

        FilesTabButton.IsChecked = true;

        if (ViewModel.Files.IsSearching || !string.IsNullOrEmpty(ViewModel.Files.SearchText))
        {
            ViewModel.Files.SearchText = "";
        }

        FileTree.SelectedItem = targetNode;

        void ScrollTargetIntoView()
        {
            if (FindDescendant<ListViewBase>(FileTree) is { } list)
            {
                list.ScrollIntoView(targetNode);
            }

            if (FileTree.ContainerFromItem(targetNode) is UIElement container)
            {
                container.StartBringIntoView();
            }
        }

        FileTree.UpdateLayout();
        ScrollTargetIntoView();

        // Folders expanded just above realize their children over several layout passes, so the first
        // assignments can be dropped: keep re-selecting until the target's own container exists and shows selected.
        var attempts = 0;
        void ApplySelection()
        {
            FileTree.UpdateLayout();

            if (!ReferenceEquals(FileTree.SelectedItem, targetNode))
            {
                FileTree.SelectedItem = targetNode;
                FileTree.UpdateLayout();
            }

            ScrollTargetIntoView();

            // Children of a just-expanded folder join the tree's node list a pass later, so SelectedItem
            // is ignored until then. Once the container exists, select through it and its node directly.
            if (FileTree.ContainerFromItem(targetNode) is TreeViewItem container)
            {
                if (FileTree.NodeFromContainer(container) is { } treeNode &&
                    !ReferenceEquals(FileTree.SelectedNode, treeNode))
                {
                    FileTree.SelectedNode = treeNode;
                }

                if (!container.IsSelected)
                {
                    container.IsSelected = true;
                }
            }

            var settled = FileTree.ContainerFromItem(targetNode) is TreeViewItem { IsSelected: true };
            if (!settled && ++attempts < 12)
            {
                var timer = DispatcherQueue.CreateTimer();
                timer.Interval = TimeSpan.FromMilliseconds(60);
                timer.IsRepeating = false;
                timer.Tick += (t, _) =>
                {
                    t.Stop();
                    ApplySelection();
                };
                timer.Start();
            }
        }

        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, ApplySelection);
    }

    private static T? FindDescendant<T>(DependencyObject element) where T : DependencyObject
    {
        var count = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChildrenCount(element);
        for (var i = 0; i < count; i++)
        {
            var child = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChild(element, i);
            if (child is T match)
            {
                return match;
            }

            var found = FindDescendant<T>(child);
            if (found is not null)
            {
                return found;
            }
        }

        return null;
    }


    private async void OnTitleBarSearchSubmitted(object? sender, SearchSubmission submission)
    {
        var query = submission.Query;

        // Scoped with Ctrl+F: the editor in front marks what in its file relates to the
        // query, and keeps focus so F3 and Esc work straight away.
        if (submission.InFile &&
            _editorTabs.FirstOrDefault(t => ReferenceEquals(t.Item, ActiveTabItem)) is { } editor &&
            !string.IsNullOrWhiteSpace(query))
        {
            editor.Tab.FocusText();

            try
            {
                var found = await editor.Tab.FocusOnQueryAsync(query);

                // Several results are stepped through with the arrows, so the box is free for the next search.
                if (found > 1 && sender is MainWindow window)
                {
                    window.ClearSearchText();
                }
            }
            catch (Exception)
            {
                // async void: an escaping exception would take the process down.
            }

            return;
        }

        OpenSearchTab();
        ViewModel.Search.Query = query;

        if (ViewModel.Search.RunCommand.CanExecute(null))
        {
            ViewModel.Search.RunCommand.Execute(null);

            // The query lives in the Search tab now; the box is free for the next search.
            if (sender is MainWindow window && !string.IsNullOrWhiteSpace(query))
            {
                window.ClearSearchText();
            }
        }
    }

    /// <summary>Escape clears the filter and brings the tree back.</summary>
    private void OnFileSearchKeyDown(object sender, Microsoft.UI.Xaml.Input.KeyRoutedEventArgs e)
    {
        if (e.Key != Windows.System.VirtualKey.Escape)
        {
            return;
        }

        e.Handled = true;
        ViewModel.Files.SearchText = "";
    }

    private void OnFileSearchHitClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is FileSearchHit hit)
        {
            ShowFile(hit.FullPath);
        }
    }

    /// <summary>Rescans the disk, re-reads git, and re-runs the filter if one is up.</summary>
    /// <summary>
    /// Adds a folder next to the project: shown in the tree and granted to the Claude and
    /// Codex agents to read and write. Held in memory only - it is gone when Codale closes.
    /// </summary>
    private async void OnFilesAddFolderClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var picker = new FolderPicker { SuggestedStartLocation = PickerLocationId.ComputerFolder };
            picker.FileTypeFilter.Add("*");

            PickerOwner.Attach(picker, _window?.WindowHandle);

            if (await picker.PickSingleFolderAsync() is { } folder && ViewModel is { } vm)
            {
                if (!vm.ExtraFolders.Add(folder.Path))
                {
                    var note = AppDialog.Apply(new ContentDialog
                    {
                        XamlRoot = XamlRoot,
                        Title = "Folder not added",
                        Content = $"{folder.Path} is already part of the workspace, or no longer exists.",
                        CloseButtonText = "Close",
                    }, DialogTone.Warning, AppDialog.Glyphs.Warning);
                    await note.ShowAsync();
                }
            }
        }
        catch (Exception)
        {
        }
    }

    /// <summary>Renames the short label a linked folder goes by in Source Control, the commands menu and the agent's note.</summary>
    private async Task RenameLinkedFolderAsync(string path)
    {
        try
        {
            var current = ViewModel.ExtraFolders.LabelOf(path) ?? Path.GetFileName(path);
            var box = new TextBox { Text = current, PlaceholderText = Path.GetFileName(path.TrimEnd('\\')) };
            box.Loaded += (_, _) =>
            {
                box.Focus(FocusState.Programmatic);
                box.SelectAll();
            };

            var dialog = AppDialog.Apply(new ContentDialog
            {
                XamlRoot = XamlRoot,
                Title = "Rename label",
                Content = new StackPanel
                {
                    Width = 360,
                    Spacing = 8,
                    Children =
                    {
                        new TextBlock
                        {
                            Text = $"A short name for {path}, such as \"server\" or \"app\". Source Control, the commands menu and the agent use it.",
                            TextWrapping = TextWrapping.Wrap,
                            FontSize = 12,
                        },
                        box,
                    },
                },
                PrimaryButtonText = "Save",
                CloseButtonText = "Cancel",
                DefaultButton = ContentDialogButton.Primary,
            }, DialogTone.Info, AppDialog.Glyphs.Rename);

            if (await dialog.ShowAsync() == ContentDialogResult.Primary)
            {
                ViewModel.ExtraFolders.Rename(path, box.Text);
            }
        }
        catch (Exception)
        {
        }
    }

    /// <summary>
    /// Unlinks a folder. Its commands still running, or uncommitted work in its repository, are named first:
    /// the folder leaves the agent's reach and Source Control, though nothing on disk changes.
    /// </summary>
    private async Task RemoveLinkedFolderAsync(string path)
    {
        try
        {
            var concerns = new List<string>();
            foreach (var terminal in ViewModel.RunningCommands)
            {
                if (terminal.State.Cwd is { Length: > 0 } cwd && ProjectPaths.IsInside(path, cwd))
                {
                    concerns.Add($"Command running: {terminal.CommandName ?? "terminal"}");
                }
            }

            if (ViewModel.Git.Repositories.FirstOrDefault(item => item.Root is not null && ProjectPaths.IsInside(path, item.Directory)) is { HasChanges: true } repository)
            {
                concerns.Add($"{repository.ChangeCount} uncommitted change{(repository.ChangeCount == 1 ? "" : "s")} on {repository.Branch}");
            }

            if (concerns.Count > 0)
            {
                var dialog = AppDialog.Apply(new ContentDialog
                {
                    XamlRoot = XamlRoot,
                    Title = $"Remove {ViewModel.ExtraFolders.LabelOf(path) ?? Path.GetFileName(path)} from the workspace?",
                    Content = AppDialog.List(
                        "Nothing on disk changes, but the agent loses access to the folder and Source Control stops showing it:",
                        concerns),
                    PrimaryButtonText = "Remove",
                    CloseButtonText = "Cancel",
                    DefaultButton = ContentDialogButton.Close,
                }, DialogTone.Warning, AppDialog.Glyphs.Warning);

                if (await dialog.ShowAsync() != ContentDialogResult.Primary)
                {
                    return;
                }
            }

            ViewModel.ExtraFolders.Remove(path);
        }
        catch (Exception)
        {
        }
    }

    private FileNode SelectedFileFolder()
    {
        var selected = ViewModel.Files.IsSearching
            ? (FileFilterResults.SelectedItem as FileSearchHit)?.Node
            : FileTree.SelectedItem as FileNode;
        return selected is null || selected.IsPlaceholder || selected.IsDraft
            ? ViewModel.Files.Root
            : selected.IsDirectory
            ? selected
            : ViewModel.Files.RevealPath(Path.GetDirectoryName(selected.FullPath)!) ?? ViewModel.Files.Root;
    }

    private void OnFilesNewFileClick(object sender, RoutedEventArgs e) => CreateFromFileToolbar(file: true);

    private void OnFilesNewFolderClick(object sender, RoutedEventArgs e) => CreateFromFileToolbar(file: false);

    private void CreateFromFileToolbar(bool file)
    {
        var parent = SelectedFileFolder();
        ViewModel.Files.SearchText = "";
        BeginCreate(parent, file);
    }

    private void OnFilesExploreClick(object sender, RoutedEventArgs e) => ExploreFolder(SelectedFileFolder().FullPath);

    private async void OnFilesRefreshClick(object sender, RoutedEventArgs e)
    {
        ViewModel.Files.Reload();

        try
        {
            await ViewModel.Git.RefreshAsync();
        }
        catch (Exception)
        {
        }
    }

    /// <summary>Folds every open folder; the project and added folder roots stay open so the tree is never blank.</summary>
    private void OnFilesCollapseClick(object sender, RoutedEventArgs e)
    {
        var open = new List<TreeViewItem>();
        CollectTreeItems(FileTree, open);

        // Deepest first, so a parent folding does not hide children still to be reached.
        for (var i = open.Count - 1; i >= 0; i--)
        {
            if (open[i].DataContext is FileNode { IsRootEntry: false } node)
            {
                open[i].IsExpanded = false;
                node.IsExpanded = false;
            }
        }

        CollapseLoadedSubnodes(ViewModel.Files.Nodes);

        FileTree.UpdateLayout();
    }

    private static void CollapseLoadedSubnodes(IEnumerable<FileNode> nodes)
    {
        foreach (var node in nodes)
        {
            if (!node.IsRootEntry)
            {
                node.IsExpanded = false;
            }

            if (node.IsDirectory && node.IsLoaded)
            {
                CollapseLoadedSubnodes(node.Children);
            }
        }
    }

    private static void CollectTreeItems(DependencyObject parent, List<TreeViewItem> into)
    {
        var count = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChildrenCount(parent);
        for (var i = 0; i < count; i++)
        {
            var child = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChild(parent, i);
            if (child is TreeViewItem item)
            {
                into.Add(item);
            }

            CollectTreeItems(child, into);
        }
    }

    private void OnTreeExpanding(TreeView sender, TreeViewExpandingEventArgs args)
    {
        if (args.Item is FileNode node)
        {
            node.LoadChildren();

            // Freshly loaded children need the git colours the rest of the tree has.
            ViewModel.Files.RefreshGitStatus();
        }
    }

    /// <summary>
    /// The file tree's right-click menu: the actions that make a tree worth having.
    /// Building it per tap keeps the contents honest - a folder offers creation, a
    /// file offers chat, clipboard and lifecycle entries.
    /// </summary>
    private void OnHistorySessionClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is SessionListItem item &&
            ViewModel.Sessions.OpenCommand.CanExecute(item))
        {
            ViewModel.Sessions.OpenCommand.Execute(item);
        }
    }

    private async void OnRetitleSessionClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not SessionListItem session)
        {
            return;
        }

        var input = new TextBox
        {
            Text = session.Title,
            PlaceholderText = "Give this history a short name",
            SelectionStart = 0,
            SelectionLength = session.Title.Length,
        };

        var suggestButton = new Button
        {
            Content = "Suggest with AI",
            Margin = new Thickness(0, 8, 0, 0),
        };

        var hint = AppDialog.Note();
        hint.Margin = new Thickness(0, 4, 0, 0);

        var content = new StackPanel
        {
            Width = 380,
            Spacing = 4,
            Children = { input, suggestButton, hint },
        };

        var dialog = AppDialog.Apply(new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = "Rename history",
            Content = content,
            PrimaryButtonText = "Save",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
        }, DialogTone.Info, AppDialog.Glyphs.Rename);

        using var cts = new CancellationTokenSource();
        dialog.Closing += (_, _) => cts.Cancel();

        suggestButton.Click += async (_, _) =>
        {
            suggestButton.IsEnabled = false;
            hint.Text = "Thinking of a title…";
            try
            {
                var suggestion = await ViewModel.SuggestTitleAsync(session, cts.Token);
                if (suggestion is { Length: > 0 })
                {
                    input.Text = suggestion;
                    input.SelectAll();
                    hint.Text = "";
                }
                else
                {
                    hint.Text = "This history has no description to name it from.";
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                hint.Text = $"Could not suggest title: {ex.Message}";
            }
            finally
            {
                suggestButton.IsEnabled = true;
            }
        };

        if (await dialog.ShowAsync() != ContentDialogResult.Primary || string.IsNullOrWhiteSpace(input.Text))
        {
            return;
        }

        try
        {
            await ViewModel.Sessions.RetitleAsync(session, input.Text);
        }
        catch (Exception ex)
        {
            await AppDialog.AlertAsync(XamlRoot, "Could not rename history", ex.Message);
        }
    }

    private async void OnDeleteSessionClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not SessionListItem session)
        {
            return;
        }

        var dialog = AppDialog.Apply(new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = $"Delete \"{session.Title}\"?",
            Content = "This removes this history's summary, turns and file index. The work it did in your workspace is kept. Open chats stay open and are detached from this history.",
            PrimaryButtonText = "Delete",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
        }, DialogTone.Danger, AppDialog.Glyphs.Delete);

        if (await dialog.ShowAsync() == ContentDialogResult.Primary)
        {
            try
            {
                ViewModel.Sessions.Delete(session);
            }
            catch (Exception ex)
            {
                await AppDialog.AlertAsync(XamlRoot, "Could not delete history", ex.Message);
            }
        }
    }

    private void OnTreeRightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        // Right-clicking empty space acts on the project root.
        var context = (e.OriginalSource as FrameworkElement)?.DataContext;
        var hit = context as FileNode ?? (context as FileSearchHit)?.Node;
        if (hit is { IsPlaceholder: true } or { IsDraft: true } or { IsEditing: true })
        {
            return;
        }

        var isRoot = hit is null || ReferenceEquals(hit, ViewModel.Files.Root);
        var node = hit ?? ViewModel.Files.Root;
        var menu = new MenuFlyout();

        if (node.IsDirectory)
        {
            menu.Items.Add(MenuAction("New file", () => BeginCreate(node, file: true), ""));
            menu.Items.Add(MenuAction("New folder", () => BeginCreate(node, file: false), ""));
        }
        else
        {
            menu.Items.Add(MenuAction("Open", () => ShowFile(node.FullPath), ""));

            // A modified tracked file can go straight to the diff instead of the editor.
            if (node.GitStatus is GitChangeKind.Modified or GitChangeKind.Renamed or GitChangeKind.Copied)
            {
                menu.Items.Add(MenuAction("View diff", () => _ = ShowNodeDiffAsync(node), ""));
            }

            menu.Items.Add(MenuAction("Open with default app", () => _ = OpenWithDefaultAppAsync(node), ""));

            if (TurnAttachment.KindOf(node.FullPath) is not null)
            {
                menu.Items.Add(MenuAction("Attach to chat", () => ViewModel.Chat.TryAddAttachment(node.FullPath), ""));
            }
        }

        menu.Items.Add(new MenuFlyoutSeparator());

        var isFolderRoot = node.IsWorkspaceRoot;

        if (!isRoot && !isFolderRoot)
        {
            menu.Items.Add(MenuAction("Cut", () => CopyToClipboard(node, move: true), ""));
            menu.Items.Add(MenuAction("Copy", () => CopyToClipboard(node, move: false), ""));
        }

        var paste = MenuAction("Paste", () => _ = PasteAsync(node), "");
        paste.IsEnabled = Windows.ApplicationModel.DataTransfer.Clipboard.GetContent()
            .Contains(Windows.ApplicationModel.DataTransfer.StandardDataFormats.StorageItems);
        menu.Items.Add(paste);
        menu.Items.Add(new MenuFlyoutSeparator());

        if (node.IsDirectory)
        {
            menu.Items.Add(MenuAction("Explore", () => ExploreFolder(node.FullPath)));
        }

        menu.Items.Add(MenuAction("Copy full path", () => CopyText(node.FullPath)));
        menu.Items.Add(MenuAction("Copy relative path", () => CopyText(isRoot ? "." : RelativeToProject(node.FullPath))));

        if (!isRoot)
        {
            menu.Items.Add(new MenuFlyoutSeparator());

            if (isFolderRoot)
            {
                menu.Items.Add(MenuAction("Rename label…", () => _ = RenameLinkedFolderAsync(node.FullPath), ""));
                menu.Items.Add(MenuAction("Remove from workspace", () => _ = RemoveLinkedFolderAsync(node.FullPath), ""));
            }
            else
            {
                menu.Items.Add(MenuAction("Rename…", () => BeginRename(node), ""));
                menu.Items.Add(MenuAction("Delete", () => _ = DeleteAsync(node), ""));
            }
        }

        menu.ShowAt(
            (FrameworkElement)sender,
            new Microsoft.UI.Xaml.Controls.Primitives.FlyoutShowOptions
            {
                Position = e.GetPosition((FrameworkElement)sender),
            });
        e.Handled = true;
    }

    /// <summary>Opens the folder in Windows Explorer.</summary>
    private static void ExploreFolder(string path)
    {
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{path}\"") { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            // Explorer unavailable: nothing to show.
        }
    }

    private static async Task OpenWithDefaultAppAsync(FileNode node)
    {
        var file = await Windows.Storage.StorageFile.GetFileFromPathAsync(node.FullPath);
        await Windows.System.Launcher.LaunchFileAsync(file);
    }

    /// <summary>Puts the node on the system clipboard as a storage item, so Explorer can paste it too.</summary>
    private async void CopyToClipboard(FileNode node, bool move)
    {
        try
        {
            Windows.Storage.IStorageItem item = node.IsDirectory
                ? await Windows.Storage.StorageFolder.GetFolderFromPathAsync(node.FullPath)
                : await Windows.Storage.StorageFile.GetFileFromPathAsync(node.FullPath);

            var package = new Windows.ApplicationModel.DataTransfer.DataPackage
            {
                RequestedOperation = move
                    ? Windows.ApplicationModel.DataTransfer.DataPackageOperation.Move
                    : Windows.ApplicationModel.DataTransfer.DataPackageOperation.Copy,
            };
            package.SetStorageItems([item], readOnly: false);
            Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(package);
        }
        catch (Exception ex)
        {
            await ShowTreeErrorAsync($"Could not {(move ? "cut" : "copy")} {node.Name}", ex.Message);
        }
    }

    private async Task PasteAsync(FileNode target)
    {
        var directory = target.IsDirectory
            ? target.FullPath
            : Path.GetDirectoryName(target.FullPath) ?? ViewModel.ProjectPath;

        try
        {
            var view = Windows.ApplicationModel.DataTransfer.Clipboard.GetContent();
            var move = view.RequestedOperation.HasFlag(Windows.ApplicationModel.DataTransfer.DataPackageOperation.Move);
            var items = await view.GetStorageItemsAsync();

            foreach (var item in items)
            {
                var isFolder = item is Windows.Storage.StorageFolder;
                var destination = Path.Combine(directory, item.Name);

                if (move && string.Equals(destination, item.Path, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (isFolder && IsInside(directory, item.Path))
                {
                    throw new IOException("A folder cannot be pasted into itself.");
                }

                destination = UniquePath(destination, isFolder);

                if (isFolder && move)
                {
                    Directory.Move(item.Path, destination);
                }
                else if (isFolder)
                {
                    CopyDirectory(item.Path, destination);
                }
                else if (move)
                {
                    File.Move(item.Path, destination);
                }
                else
                {
                    File.Copy(item.Path, destination);
                }
            }

            if (move)
            {
                Windows.ApplicationModel.DataTransfer.Clipboard.Clear();
            }

            AfterTreeMutation();
        }
        catch (Exception ex)
        {
            await ShowTreeErrorAsync("Could not paste", ex.Message);
        }
    }

    /// <summary>True when <paramref name="path"/> is the folder itself or lies beneath it.</summary>
    private static bool IsInside(string path, string folder) => WorkspacePaths.IsWithin(path, folder);

    private static string UniquePath(string path, bool isFolder)
    {
        static bool Taken(string p) => File.Exists(p) || Directory.Exists(p);

        if (!Taken(path))
        {
            return path;
        }

        var dir = Path.GetDirectoryName(path)!;
        var stem = isFolder ? Path.GetFileName(path) : Path.GetFileNameWithoutExtension(path);
        var ext = isFolder ? "" : Path.GetExtension(path);

        for (var n = 1; ; n++)
        {
            var candidate = Path.Combine(dir, $"{stem} - Copy{(n > 1 ? $" ({n})" : "")}{ext}");
            if (!Taken(candidate))
            {
                return candidate;
            }
        }
    }

    private static void CopyDirectory(string source, string destination)
    {
        Directory.CreateDirectory(destination);

        foreach (var file in Directory.EnumerateFiles(source))
        {
            File.Copy(file, Path.Combine(destination, Path.GetFileName(file)));
        }

        foreach (var dir in Directory.EnumerateDirectories(source))
        {
            CopyDirectory(dir, Path.Combine(destination, Path.GetFileName(dir)));
        }
    }

    private MenuFlyoutItem MenuAction(string text, Action action, string? glyph = null)
    {
        var item = new MenuFlyoutItem { Text = text };
        if (glyph is not null)
        {
            item.Icon = new FontIcon { Glyph = glyph };
        }
        item.Click += (_, _) => action();
        return item;
    }

    /// <summary>The @-reference the composer's own autocomplete would have inserted.</summary>
    private string RelativeToProject(string path) =>
        Path.GetRelativePath(ViewModel.ProjectPath, path).Replace('\\', '/');

    private void CopyText(string text)
    {
        var package = new Windows.ApplicationModel.DataTransfer.DataPackage
        {
            RequestedOperation = Windows.ApplicationModel.DataTransfer.DataPackageOperation.Copy,
        };
        package.SetText(text);
        Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(package);
    }


    /// <summary>Adds an empty, editable row under <paramref name="parent"/>; the entry is created when it is named.</summary>
    private void BeginCreate(FileNode parent, bool file) => ViewModel.Files.BeginDraft(parent, isDirectory: !file);

    private void BeginRename(FileNode node)
    {
        node.EditText = node.Name;
        node.IsEditing = true;
    }

    private DateTime _nameEditLoadedAt;

    private void OnNameEditLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is not TextBox { DataContext: FileNode node } box)
        {
            return;
        }

        _nameEditLoadedAt = DateTime.UtcNow;
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            box.Focus(FocusState.Programmatic);

            // Renaming selects the name without its extension, like an explorer.
            var dot = node.IsDirectory ? -1 : box.Text.LastIndexOf('.');
            box.Select(0, dot > 0 ? dot : box.Text.Length);
            box.StartBringIntoView();
        });
    }

    private async void OnNameEditKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (sender is not TextBox { DataContext: FileNode node } box)
        {
            return;
        }

        if (e.Key == Windows.System.VirtualKey.Enter)
        {
            e.Handled = true;
            var text = box.Text;

            // Removing the focused row from inside its own key event tears the TextBox down
            // mid-dispatch; let the event unwind first.
            await Task.Yield();
            try
            {
                await CommitNameEditAsync(node, text);
            }
            catch (Exception ex)
            {
                await ShowTreeErrorAsync("Could not apply the name", ex.Message);
            }
        }
        else if (e.Key == Windows.System.VirtualKey.Escape)
        {
            e.Handled = true;
            CancelNameEdit(node);
        }
    }

    private async void OnNameEditLostFocus(object sender, RoutedEventArgs e)
    {
        if (sender is not TextBox { DataContext: FileNode node } box || !node.IsEditing)
        {
            return;
        }

        // Closing the context menu hands focus back to the tree a moment after the box
        // opened; that must not read as the user walking away from it.
        if (DateTime.UtcNow - _nameEditLoadedAt < TimeSpan.FromMilliseconds(500))
        {
            DispatcherQueue.TryEnqueue(() => box.Focus(FocusState.Programmatic));
            return;
        }

        var text = box.Text;
        await Task.Yield();
        try
        {
            await CommitNameEditAsync(node, text);
        }
        catch (Exception ex)
        {
            await ShowTreeErrorAsync("Could not apply the name", ex.Message);
        }
    }

    private void CancelNameEdit(FileNode node)
    {
        node.IsEditing = false;
        if (node.IsDraft)
        {
            ViewModel.Files.RemoveDraft(node);
        }
    }

    private async Task CommitNameEditAsync(FileNode node, string text)
    {
        if (!node.IsEditing)
        {
            return;
        }

        // Cleared first: removing the box fires LostFocus again.
        node.IsEditing = false;
        var name = text.Trim();

        if (node.IsDraft)
        {
            ViewModel.Files.RemoveDraft(node);
            if (name.Length > 0 && node.DraftParent is { } parent)
            {
                await CreateEntryAsync(parent, name, file: !node.IsDirectory);
            }

            return;
        }

        if (name.Length > 0 && !string.Equals(name, node.Name, StringComparison.Ordinal))
        {
            await RenameEntryAsync(node, name);
        }
    }

    private static string? NameProblem(string name)
    {
        return name is "." or ".." || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ? $"\"{name}\" is not a valid name." : null;
    }

    private async Task CreateEntryAsync(FileNode parent, string name, bool file)
    {
        var path = Path.Combine(parent.FullPath, name);

        try
        {
            if (NameProblem(name) is { } problem)
            {
                await ShowTreeErrorAsync($"Could not create {name}", problem);
                return;
            }

            if (File.Exists(path) || Directory.Exists(path))
            {
                await ShowTreeErrorAsync($"Could not create {name}", $"{name} already exists.");
                return;
            }

            if (file)
            {
                File.WriteAllText(path, "");
            }
            else
            {
                Directory.CreateDirectory(path);
            }

            AfterTreeMutation();

            if (file)
            {
                ShowFile(path);
            }
        }
        catch (Exception ex)
        {
            await ShowTreeErrorAsync($"Could not create {name}", ex.Message);
        }
    }

    private async Task RenameEntryAsync(FileNode node, string name)
    {
        var target = Path.Combine(Path.GetDirectoryName(node.FullPath) ?? ViewModel.ProjectPath, name);

        try
        {
            if (NameProblem(name) is { } problem)
            {
                await ShowTreeErrorAsync($"Could not rename {node.Name}", problem);
                return;
            }

            if (File.Exists(target) || Directory.Exists(target))
            {
                await ShowTreeErrorAsync($"Could not rename {node.Name}", $"{name} already exists.");
                return;
            }

            if (node.IsDirectory)
            {
                Directory.Move(node.FullPath, target);
            }
            else
            {
                File.Move(node.FullPath, target);
            }

            AfterTreeMutation();
        }
        catch (Exception ex)
        {
            await ShowTreeErrorAsync($"Could not rename {node.Name}", ex.Message);
        }
    }

    private async Task DeleteAsync(FileNode node)
    {
        var dialog = AppDialog.Apply(new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = $"Delete {node.Name}?",
            Content = node.IsDirectory
                ? "The folder and everything in it will be removed."
                : "This cannot be undone.",
            PrimaryButtonText = "Delete",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
        }, DialogTone.Danger, AppDialog.Glyphs.Delete);

        if (await dialog.ShowAsync() != ContentDialogResult.Primary)
        {
            return;
        }

        try
        {
            if (node.IsDirectory)
            {
                Directory.Delete(node.FullPath, recursive: true);
            }
            else
            {
                File.Delete(node.FullPath);
            }

            AfterTreeMutation();
        }
        catch (Exception ex)
        {
            await ShowTreeErrorAsync($"Could not delete {node.Name}", ex.Message);
        }
    }

    /// <summary>The tree rescans from disk, and git re-colours what changed.</summary>
    private void AfterTreeMutation()
    {
        ViewModel.Files.Reload();
        _ = ViewModel.Git.RefreshAsync();
    }

    private async Task<string?> PromptTextAsync(string title, string placeholder, string initial = "")
    {
        var box = new TextBox { PlaceholderText = placeholder, Text = initial };

        var dialog = AppDialog.Apply(new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = title,
            Content = box,
            PrimaryButtonText = "OK",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
        }, DialogTone.Info, AppDialog.Glyphs.Rename);
        dialog.Opened += (_, _) => box.Focus(FocusState.Programmatic);

        if (await dialog.ShowAsync() != ContentDialogResult.Primary)
        {
            return null;
        }

        var name = box.Text.Trim();
        return name.Length == 0 ? null : name;
    }

    private async Task ShowTreeErrorAsync(string title, string message)
    {
        await AppDialog.AlertAsync(XamlRoot, title, message);
    }

    private void OnTreeItemInvoked(TreeView sender, TreeViewItemInvokedEventArgs args)
    {
        // The template root is a TreeViewItem (needed so Children bind), so the invoked
        // item can be either the FileNode itself or that inner control. Resolve both
        // to a node plus the TreeViewItem that actually expands.
        TreeViewItem? container;
        FileNode? node;

        switch (args.InvokedItem)
        {
            case FileNode direct:
                node = direct;
                container = sender.ContainerFromItem(direct) as TreeViewItem;
                break;
            case TreeViewItem inner when inner.DataContext is FileNode fromInner:
                node = fromInner;
                container = inner;
                break;
            default:
                return;
        }

        if (node.IsPlaceholder || node.IsDraft)
        {
            return;
        }

        if (node.IsDirectory)
        {
            container?.IsExpanded = !container.IsExpanded;
        }
        else
        {
            ShowFile(node.FullPath, revealInTree: false);
        }
    }

    /// <summary>Picks a branch from the flyout; the flyout only closes once git accepts.</summary>
    /// <summary>A repository in the Source Control switcher: the panel's lists and actions move to it.</summary>
    private void OnGitRepositoryClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is GitRepositoryItem item)
        {
            ViewModel.Git.ActiveRepository = item;
        }
    }

    private async void OnBranchClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is not GitBranch branch)
        {
            return;
        }

        if (await ViewModel.Git.SwitchBranchAsync(branch) && BranchButton.Flyout is { } flyout)
        {
            flyout.Hide();
        }
    }

    /// <summary>A fresh opening should not show a failure from an earlier attempt.</summary>
    private void OnBranchFlyoutOpening(object? sender, object e)
    {
        ViewModel.Git.ActionError = null;
        BranchFilterBox.Text = "";
        BranchList.ItemsSource = ViewModel.Git.Branches;
    }

    private async void OnStashFlyoutOpening(object? sender, object e)
    {
        ViewModel.Git.ActionError = null;
        await ViewModel.Git.LoadStashesAsync();
    }

    private async void OnStashChangesClick(object sender, RoutedEventArgs e) =>
        await ViewModel.Git.StashChangesAsync();

    private async void OnPopStashClick(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is GitStash stash)
        {
            await ViewModel.Git.PopStashAsync(stash);
        }
    }

    private async void OnDropStashClick(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is GitStash stash)
        {
            await ViewModel.Git.DropStashAsync(stash);
        }
    }

    private void OnBranchFilterChanged(object sender, TextChangedEventArgs e)
    {
        var filter = BranchFilterBox.Text.Trim();
        BranchList.ItemsSource = filter.Length == 0
            ? ViewModel.Git.Branches
            : ViewModel.Git.Branches
                .Where(b => b.Name.Contains(filter, StringComparison.OrdinalIgnoreCase))
                .ToList();
    }

    private async void OnBranchFilterKeyDown(object sender, Microsoft.UI.Xaml.Input.KeyRoutedEventArgs e)
    {
        if (e.Key == Windows.System.VirtualKey.Enter
            && BranchList.ItemsSource is IEnumerable<GitBranch> shown
            && shown.Take(2).ToList() is [var only]
            && await ViewModel.Git.SwitchBranchAsync(only)
            && BranchButton.Flyout is { } flyout)
        {
            flyout.Hide();
        }
    }

    private async void OnCreateBranchClick(object sender, RoutedEventArgs e) => await CreateBranchAsync();

    private async void OnNewBranchBoxKeyDown(object sender, Microsoft.UI.Xaml.Input.KeyRoutedEventArgs e)
    {
        if (e.Key == Windows.System.VirtualKey.Enter)
        {
            await CreateBranchAsync();
        }
    }

    private async Task CreateBranchAsync()
    {
        if (await ViewModel.Git.CreateBranchAsync(NewBranchBox.Text) && BranchButton.Flyout is { } flyout)
        {
            NewBranchBox.Text = "";
            flyout.Hide();
        }
    }

    /// <summary>Ctrl+Enter in the message box commits, the way a chat draft sends.</summary>


    private void OnCommitAccelerator(Microsoft.UI.Xaml.Input.KeyboardAccelerator sender,
        Microsoft.UI.Xaml.Input.KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;

        if (ViewModel.Git.CommitCommand.CanExecute(null))
        {
            ViewModel.Git.CommitCommand.Execute(null);
        }
    }

    private void OnGenerateCommitAccelerator(Microsoft.UI.Xaml.Input.KeyboardAccelerator sender,
        Microsoft.UI.Xaml.Input.KeyboardAcceleratorInvokedEventArgs args)
    {
        if (!CommitMessageBox.FocusState.Equals(Microsoft.UI.Xaml.FocusState.Unfocused))
        {
            args.Handled = true;
            if (ViewModel.Git.GenerateCommitMessageCommand.CanExecute(null))
                ViewModel.Git.GenerateCommitMessageCommand.Execute(null);
        }
    }

    /// <summary>
    /// The change list's context menu is one shared flyout; remember which row opened it,
    /// since the template's bindings reach the data, not the view model.
    /// </summary>
    private void OnChangeMenuOpening(object? sender, object e)
    {
        var target = (sender as MenuFlyout)?.Target as FrameworkElement;
        _changeMenuItem = target is { DataContext: GitFileStatus change }
            ? change
            : ViewModel.Git.SelectedChange;

        // Rows in the Staged list carry Tag="staged": they can only be unstaged.
        var staged = target?.Tag is "staged";
        StageItem.Visibility = staged ? Visibility.Collapsed : Visibility.Visible;
        UnstageItem.Visibility = staged ? Visibility.Visible : Visibility.Collapsed;

        // Folder ignores only make sense for a nested path: "folder" is the entry's own
        // directory, "root folder" the top-level one, hidden when that is the same thing.
        var path = _changeMenuItem?.Path;
        var firstSlash = path?.IndexOf('/') ?? -1;
        IgnoreFolderItem.Visibility = firstSlash > 0 ? Visibility.Visible : Visibility.Collapsed;
        var rootSlash = path is null ? -1 : path.IndexOf('/', firstSlash + 1);
        IgnoreRootFolderItem.Visibility = rootSlash > firstSlash ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnMenuViewDiff(object sender, RoutedEventArgs e)
    {
        if (_changeMenuItem is { } change)
        {
            _ = ShowChangeDiffAsync(change);
        }
    }

    private void OnMenuStage(object sender, RoutedEventArgs e)
    {
        if (_changeMenuItem is { } change &&
            ViewModel.Git.StageChangeCommand.CanExecute(change))
        {
            ViewModel.Git.StageChangeCommand.Execute(change);
        }
    }

    private void OnMenuUnstage(object sender, RoutedEventArgs e)
    {
        if (_changeMenuItem is { } change &&
            ViewModel.Git.UnstageChangeCommand.CanExecute(change))
        {
            ViewModel.Git.UnstageChangeCommand.Execute(change);
        }
    }

    /// <summary>Discard deletes untracked files outright, so it asks first.</summary>
    private async void OnMenuDiscard(object sender, RoutedEventArgs e)
    {
        if (_changeMenuItem is not { } change)
        {
            return;
        }

        var dialog = AppDialog.Apply(new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = "Discard changes?",
            Content = $"Throw away every uncommitted change to {change.FileName}? Untracked files are deleted for good.",
            PrimaryButtonText = "Discard",
            CloseButtonText = "Keep",
            DefaultButton = ContentDialogButton.Close,
        }, DialogTone.Danger, AppDialog.Glyphs.Undo);

        if (await dialog.ShowAsync() == ContentDialogResult.Primary)
        {
            await ViewModel.Git.DiscardChangeAsync(change);
        }
    }

    private async void OnMenuIgnore(object sender, RoutedEventArgs e)
    {
        if (_changeMenuItem is { } change)
        {
            await ViewModel.Git.IgnoreChangeAsync(change);
        }
    }

    private async void OnMenuIgnoreFolder(object sender, RoutedEventArgs e)
    {
        if (_changeMenuItem is { } change && change.Directory is { } folder)
        {
            await ViewModel.Git.IgnoreFolderAsync(change, $"{folder}/");
        }
    }

    private async void OnMenuIgnoreRootFolder(object sender, RoutedEventArgs e)
    {
        if (_changeMenuItem is { } change)
        {
            var slash = change.Path.IndexOf('/');
            if (slash > 0)
            {
                await ViewModel.Git.IgnoreFolderAsync(change, $"{change.Path[..(slash + 1)]}");
            }
        }
    }

    /// <summary>One open chat tab: its <see cref="TabViewItem"/>, its transcript view and its conversation.</summary>
    private sealed class ChatTabEntry(TabViewItem item, ChatTab tab, ChatViewModel chat, FontIcon icon)
    {
        public TabViewItem Item { get; } = item;

        public ChatTab Tab { get; } = tab;

        public ChatViewModel Chat { get; } = chat;

        /// <summary>The state icon in the tab header; pulses while the chat is working.</summary>
        public FontIcon Icon { get; } = icon;
    }

    /// <summary>
    /// One open file tab: its <see cref="TabViewItem"/> and its editor surface with
    /// its own view model. Preview state lives on the view model, where the header
    /// bindings can see it.
    /// </summary>
    private sealed class EditorTabEntry(TabViewItem item, EditorTab tab)
    {
        public TabViewItem Item { get; } = item;

        public EditorTab Tab { get; } = tab;
    }

    /// <summary>
    /// One open terminal tab: its <see cref="TabViewItem"/>, its display surface and
    /// the shell view model whose lifetime matches the tab.
    /// </summary>
    private sealed class TerminalTabEntry(TabViewItem item, ITerminalHost tab, TerminalViewModel terminal)
    {
        public TabViewItem Item { get; } = item;

        public ITerminalHost Tab { get; } = tab;

        public TerminalViewModel Terminal { get; } = terminal;
    }
}
