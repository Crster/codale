using Codale.App.Controls;
using Codale.App.Services;
using Codale.App.Themes;
using Codale.App.ViewModels;
using Codale.App.Views;

using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media.Animation;

namespace Codale.App;

/// <summary>Navigation argument for the workspace page: the project and the window that hosts it.</summary>
public sealed record WorkspaceNavigation(WorkspaceViewModel Workspace, MainWindow Window);

/// <summary>Navigation argument for the project picker: the recent projects and the window that opens them.</summary>
public sealed record ProjectPickerNavigation(RecentProjects Recents, MainWindow Window);

/// <summary>A title bar search: the query, and whether it is scoped to the open file.</summary>
public sealed record SearchSubmission(string Query, bool InFile);

/// <summary>A keyboard shortcut fired; the workspace sets <see cref="Handled"/> when it acted on it.</summary>
public sealed class ShortcutEventArgs(string actionId) : EventArgs
{
    public string ActionId { get; } = actionId;

    public bool Handled { get; set; }
}

/// <summary>
/// The project window. One of these exists per project; the launcher variant shows the
/// picker until a project is chosen.
/// </summary>
public sealed partial class MainWindow : Window, IWindowOwner
{
    private WorkspaceViewModel? _workspace;
    private readonly ApplicationServices _services;
    private readonly List<Task> _retiringWorkspaces = [];

    public MainWindow(ActivationRequest request, ApplicationServices services)
    {
        _services = services;
        InitializeComponent();
        SettingsHost.InitializeServices(services.Smart, services.AgentSessions, services.Settings, services.Shortcuts, services.Syntax, this, new(services.Database), new Codale.Settings.WorkforceStore(services.Database));

        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);
        AppWindow.SetIcon("Assets/AppIcon.ico");
        // The TitleBar's content slot sizes to its child, so the search + buttons group takes its width from the window:
        // about three tenths of it, never cramped and never wider than reads well.
        RootGrid.SizeChanged += (_, e) => CenterGroup.Width = Math.Clamp(e.NewSize.Width * 0.3, 280, 560);

        ApplyTheme();
        RootGrid.ActualThemeChanged += (_, _) => ChatPaletteTheme.Apply(RootGrid.ActualTheme == ElementTheme.Light);
        _services.Settings.Changed += OnAppSettingsChanged;

        // Closing (not Closed) is where unsaved edits are asked about and the sessions are
        // stopped: it can still be cancelled, and the process outlives it.
        AppWindow.Closing += OnAppWindowClosing;
        Closed += OnClosed;

        SettingsHost.CloseRequested += OnSettingsCloseRequested;
        SettingsHost.SignInAsync = RunAccountSignInAsync;
        RootGrid.KeyDown += OnRootKeyDown;

        // Tunnelling, so a shortcut wins over the focused control (the terminal and
        // editor would otherwise consume Ctrl+letter chords themselves).
        RootGrid.PreviewKeyDown += OnRootPreviewKeyDown;

        UpdateSearchShortcutText();

        if (request.ProjectPath is { } path)
        {
            // Navigating here, mid-constructor, would run the workspace's
            // OnNavigatedTo before App.MainWindow exists: the page would start
            // without its title-bar wiring and panel sync. Wait for the queue.
            DispatcherQueue.TryEnqueue(() => OpenProject(path));
        }
        else
        {
            Title = "Codale";
            RootFrame.Navigate(typeof(ProjectPickerPage), new ProjectPickerNavigation(_services.RecentProjects, this));
        }
    }

    public void OpenProject(string projectPath) => _ = OpenProjectAsync(projectPath);

    private async Task OpenProjectAsync(string projectPath)
    {
        try
        {
            // A folder linked into another project's workspace opens that workspace (when the user agrees):
            // its sessions, history and commands live with the project it was linked to.
            if (await ResolveLinkedFolderAsync(projectPath) is not { } target)
            {
                return;
            }

            if (_workspace is { RunningActivities.Count: > 0 } && !await ConfirmRunningWorkAsync("Opening another project"))
            {
                return;
            }

            OpenProjectCore(target);
        }
        catch (Exception)
        {
            // async void at the root: an escaping exception would take the process down.
        }
    }

    /// <summary>
    /// The folder to open for <paramref name="projectPath"/>: the project it is linked to, the folder itself
    /// (not linked, or the user wants it alone), or null when the user cancelled.
    /// </summary>
    private async Task<string?> ResolveLinkedFolderAsync(string projectPath)
    {
        string? primary;
        try
        {
            primary = _services.LinkedWorkspaces.PrimaryFor(projectPath);
        }
        catch (Exception)
        {
            return projectPath;
        }

        if (primary is null || !Directory.Exists(primary))
        {
            return projectPath;
        }

        // Its workspace is the one already open here: the folder is in it, so there is nothing to open.
        if (string.Equals(_workspace?.ProjectPath, primary, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        // At launch the window may not be on screen yet; the dialog needs its XamlRoot.
        if (RootGrid.XamlRoot is null)
        {
            var loaded = new TaskCompletionSource();
            void OnLoaded(object sender, RoutedEventArgs e)
            {
                RootGrid.Loaded -= OnLoaded;
                loaded.TrySetResult();
            }

            RootGrid.Loaded += OnLoaded;
            await loaded.Task.WaitAsync(TimeSpan.FromSeconds(5)).ContinueWith(_ => { }, TaskScheduler.Default);
            if (RootGrid.XamlRoot is null)
            {
                return primary;
            }
        }

        var folderName = Codale.Core.Projects.ProjectPaths.DisplayName(projectPath);
        var primaryName = Codale.Core.Projects.ProjectPaths.DisplayName(primary);
        var choice = await AppDialog.Apply(new ContentDialog
        {
            XamlRoot = RootGrid.XamlRoot,
            Title = $"Open the {primaryName} workspace?",
            Content = new TextBlock
            {
                Text = $"{folderName} is linked to the {primaryName} workspace. Sessions, history, git and commands for both folders " +
                    $"are kept there. Opening {folderName} alone starts a separate history.",
                TextWrapping = TextWrapping.Wrap,
            },
            PrimaryButtonText = $"Open {primaryName}",
            SecondaryButtonText = $"Open {folderName} alone",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
        }, DialogTone.Info, AppDialog.Glyphs.Info).ShowAsync();

        return choice switch
        {
            ContentDialogResult.Primary => primary,
            ContentDialogResult.Secondary => projectPath,
            _ => null,
        };
    }

    private void OpenProjectCore(string projectPath)
    {
        // Opening over a project that is still open would leak its sessions and terminals.
        if (_workspace is { } previous)
        {
            _workspace = null;
            _retiringWorkspaces.RemoveAll(task => task.IsCompleted);
            _retiringWorkspaces.Add(DisposeWorkspaceAsync(previous));
        }

        _services.RecentProjects.Record(projectPath);
        _workspace = _services.CreateWorkspace(projectPath);

        // Project chrome (panel toggles, folder switch, search) only exists once
        // there is something to act on.
        LeftPanelButton.Visibility = Visibility.Visible;
        TitleBarExtras.Visibility = Visibility.Visible;
        TitleBarCenter.Visibility = Visibility.Visible;
        ProjectChip.Visibility = Visibility.Visible;
        AppNameText.Visibility = Visibility.Collapsed;

        // Window.Title alone is not enough when the TitleBar control owns the caption:
        // the taskbar / alt-tab caption follows AppWindow.Title, which Window.Title does
        // not reliably update once ExtendsContentIntoTitleBar is on.
        var title = $"{_workspace.DisplayName} — Codale";
        Title = title;
        AppWindow.Title = title;
        // The bar shows a project chip instead of a title + full-path subtitle; the path is its tooltip.
        ProjectNameText.Text = _workspace.DisplayName;
        ToolTipService.SetToolTip(ProjectChip, $"{_workspace.ProjectPath}\nClick to open another folder");

        RootFrame.Navigate(typeof(WorkspacePage), new WorkspaceNavigation(_workspace, this));
    }

    /// <summary>Called when a second launch for this project was redirected here.</summary>
    /// <inheritdoc />
    public IntPtr? WindowHandle => WinRT.Interop.WindowNative.GetWindowHandle(this);

    public void BringToFront()
    {
        if (AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized } presenter)
        {
            presenter.Restore();
        }

        Activate();
    }

    /// <summary>The title-bar Commands button was clicked; the workspace page owns the flyout.</summary>
    public event EventHandler? CommandsRequested;

    /// <summary>The commands flyout anchors here, at the button the click came from.</summary>
    public FrameworkElement CommandsButtonAnchor => CommandsButton;


    /// <summary>The title-bar left-panel button was clicked; the workspace page owns the panel.</summary>
    public event EventHandler? LeftPanelToggled;

    /// <summary>A search was submitted from the title bar; the workspace page runs it.</summary>

    /// <summary>The user is typing a search - true when it is scoped to the open file - so the model can get ready.</summary>

    /// <summary>The page that answers the search palette's queries; set by the workspace while it is open.</summary>
    public void SetQuickSearchSource(IQuickSearchSource? source)
    {
        QuickSearchHost.Source = source;
        if (source is null)
        {
            QuickSearchHost.Close();
        }
    }

    private void OnSearchLauncherClick(object sender, RoutedEventArgs e) => FocusSearch();

    /// <summary>The launcher shows the chord that opens it, as configured in Settings.</summary>
    private void UpdateSearchShortcutText()
    {
        var chord = _services.Shortcuts.Get(KeyboardShortcuts.Search);
        SearchShortcutText.Text = string.IsNullOrWhiteSpace(chord) ? "" : chord;
        SearchShortcutText.Visibility = string.IsNullOrWhiteSpace(chord) ? Visibility.Collapsed : Visibility.Visible;
    }

    private void OnTitleBarCommandsClick(object sender, RoutedEventArgs e) =>
        CommandsRequested?.Invoke(this, EventArgs.Empty);

    /// <summary>Shows the running-command count on the button; zero hides the badge.</summary>
    public void SetCommandsBadge(int count)
    {
        CommandsBadgeText.Text = count.ToString();
        CommandsBadge.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>The title-bar Browser button was clicked; the workspace page owns the flyout.</summary>
    public event EventHandler? McpToolsRequested;

    /// <summary>The tools flyout anchors here, at the button the click came from.</summary>
    public FrameworkElement McpToolsButtonAnchor => BrowserButton;

    private void OnTitleBarBrowserClick(object sender, RoutedEventArgs e) =>
        McpToolsRequested?.Invoke(this, EventArgs.Empty);


    private void OnTitleBarLeftPanelClick(object sender, RoutedEventArgs e) =>
        LeftPanelToggled?.Invoke(this, EventArgs.Empty);

    private const double SettingsWidth = 880;

    private bool _settingsOpen;

    private Storyboard? _settingsAnimation;

    private void OnSettingsClick(object sender, RoutedEventArgs e) => SetSettingsOpen(!_settingsOpen);

    /// <summary>Opens Settings on the AI &amp; Providers tab, where accounts are added.</summary>
    public void OpenAccountSettings()
    {
        SetSettingsOpen(true);
        SettingsHost.ShowAccountSetup();
    }

    /// <summary>Opens Settings on Agents, where the Multi Agent team is set up.</summary>
    public void OpenAgentSettings()
    {
        SetSettingsOpen(true);
        SettingsHost.ShowAgents();
    }

    private void OnSettingsBackdropTapped(object sender, TappedRoutedEventArgs e) => SetSettingsOpen(false);

    /// <summary>Slides the Settings pane in from (or out to) the right edge.</summary>
    public void SetSettingsOpen(bool open)
    {
        if (open == _settingsOpen)
        {
            return;
        }

        _settingsOpen = open;
        _settingsAnimation?.Stop();

        if (open)
        {
            SettingsHost.Reload();
            _ = SettingsHost.RefreshAccountsAsync();
            SettingsHost.Visibility = Visibility.Visible;
            SettingsBackdrop.Visibility = Visibility.Visible;
        }

        var slide = new DoubleAnimation
        {
            From = SettingsSlide.X,
            To = open ? 0 : SettingsWidth,
            Duration = TimeSpan.FromMilliseconds(open ? 260 : 200),
            EasingFunction = new CubicEase
            {
                EasingMode = open
                    ? EasingMode.EaseOut
                    : EasingMode.EaseIn,
            },
        };
        Storyboard.SetTarget(slide, SettingsSlide);
        Storyboard.SetTargetProperty(slide, "X");

        var fade = new DoubleAnimation
        {
            From = SettingsBackdrop.Opacity,
            To = open ? 1.0 : 0.0,
            Duration = TimeSpan.FromMilliseconds(open ? 240 : 180),
        };
        Storyboard.SetTarget(fade, SettingsBackdrop);
        Storyboard.SetTargetProperty(fade, "Opacity");

        var storyboard = new Storyboard();
        storyboard.Children.Add(slide);
        storyboard.Children.Add(fade);
        storyboard.Completed += (_, _) =>
        {
            // Hidden once off-screen so it stops taking focus and hit-tests.
            if (!_settingsOpen)
            {
                SettingsHost.Visibility = Visibility.Collapsed;
                SettingsBackdrop.Visibility = Visibility.Collapsed;
            }
        };
        _settingsAnimation = storyboard;
        storyboard.Begin();

        if (open)
        {
            SettingsHost.Focus(FocusState.Programmatic);
        }
    }

    private void OnSettingsCloseRequested(object? sender, EventArgs e) => SetSettingsOpen(false);

    private async Task<bool> RunAccountSignInAsync(string cliId, string? accountId = null)
    {
        if (RootFrame.Content is WorkspacePage workspace)
        {
            SetSettingsOpen(false);
            return await workspace.RunAccountSignInAsync(cliId, accountId);
        }

        // The project picker has no embedded terminal. Shell execution gives login
        // a visible console there, rather than an invisible child of this GUI app.
        using var login = await Codale.Core.Processes.ProcessUtil.StartAsync(
            new System.Diagnostics.ProcessStartInfo("cmd.exe", "/c " + Codale.Agents.CodaleAccountCli.LoginCommand(cliId, accountId))
            {
                UseShellExecute = true,
                WindowStyle = System.Diagnostics.ProcessWindowStyle.Normal,
            }) ?? throw new InvalidOperationException("The sign-in console did not start.");
        await login.WaitForExitAsync();
        return login.ExitCode == 0;
    }

    /// <summary>A configured keyboard shortcut was pressed; the open workspace runs it.</summary>
    public event EventHandler<ShortcutEventArgs>? ShortcutInvoked;

    private void OnRootPreviewKeyDown(object _, KeyRoutedEventArgs e)
    {
        if (_services.Shortcuts.IsRecording || ShortcutInvoked is null ||
            KeyChord.FromKeyPress(e.Key, usableOnly: true) is not { IsUsable: true } chord ||
            _services.Shortcuts.Find(chord) is not { } actionId)
        {
            return;
        }

        // Holding the chord must not run the action again and again.
        if (e.KeyStatus.WasKeyDown)
        {
            e.Handled = true;
            return;
        }

        var args = new ShortcutEventArgs(actionId);
        ShortcutInvoked.Invoke(this, args);
        e.Handled = args.Handled;
    }

    private void OnRootKeyDown(object _, KeyRoutedEventArgs e)
    {
        if (e.Key == Windows.System.VirtualKey.Escape && _settingsOpen)
        {
            e.Handled = true;
            SetSettingsOpen(false);
        }
    }

    /// <summary>
    /// Applies the theme choice to this window and re-colours the shared palette
    /// brushes (converters read Application.Resources, so the palette follows the
    /// resolved theme rather than any one window's).
    /// </summary>
    private void OnAppSettingsChanged(object? sender, EventArgs e)
    {
        ApplyTheme();
        UpdateSearchShortcutText();
    }

    private void ApplyTheme()
    {
        var syntaxThemeChanged = Codale.App.Controls.Editing.CodePalette.ApplyThemes(_services.Settings.EditorDarkSyntaxTheme, _services.Settings.EditorLightSyntaxTheme);
        RootGrid.RequestedTheme = _services.Settings.Theme switch
        {
            "Light" => ElementTheme.Light,
            "Dark" => ElementTheme.Dark,
            _ => ElementTheme.Default,
        };
        var light = RootGrid.ActualTheme == ElementTheme.Light;
        ChatPaletteTheme.Apply(light);
        if (syntaxThemeChanged) Codale.Core.Syntax.SyntaxService.Store.NotifyChanged();

        // The caption buttons are drawn by the system from the app's theme, not the grid's,
        // so colour them for the resolved theme.
        if (Microsoft.UI.Windowing.AppWindowTitleBar.IsCustomizationSupported())
        {
            var bar = AppWindow.TitleBar;
            var fg = light ? Windows.UI.Color.FromArgb(255, 0x1E, 0x1E, 0x1E) : Windows.UI.Color.FromArgb(255, 255, 255, 255);
            var inactive = light ? Windows.UI.Color.FromArgb(255, 0x80, 0x80, 0x80) : Windows.UI.Color.FromArgb(255, 0x9A, 0x9A, 0x9A);
            var hover = light ? Windows.UI.Color.FromArgb(0x1A, 0, 0, 0) : Windows.UI.Color.FromArgb(0x1A, 255, 255, 255);
            var pressed = light ? Windows.UI.Color.FromArgb(0x33, 0, 0, 0) : Windows.UI.Color.FromArgb(0x33, 255, 255, 255);
            bar.ButtonBackgroundColor = Microsoft.UI.Colors.Transparent;
            bar.ButtonInactiveBackgroundColor = Microsoft.UI.Colors.Transparent;
            bar.ButtonForegroundColor = fg;
            bar.ButtonInactiveForegroundColor = inactive;
            bar.ButtonHoverForegroundColor = fg;
            bar.ButtonHoverBackgroundColor = hover;
            bar.ButtonPressedForegroundColor = fg;
            bar.ButtonPressedBackgroundColor = pressed;
        }
    }

    /// <summary>Opens the search palette over the whole project.</summary>
    public void FocusSearch() => FocusSearch(fileName: null);

    /// <summary>Opens the search palette, scoped to one open file when <paramref name="fileName"/> is given.</summary>
    public void FocusSearch(string? fileName)
    {
        if (QuickSearchHost.Source is null)
        {
            return;
        }

        QuickSearchHost.Open(fileName);
    }

    /// <summary>Kept for callers that cleared the old search box; the palette clears itself.</summary>
    public void ClearSearchText()
    {
    }

    /// <summary>
    /// Back to the project picker: the open workspace (and its agent processes) is torn
    /// down first so nothing outlives the folder it belonged to. Unsaved edits are asked about first.
    /// </summary>
    private async void OnChangeFolderClick(object sender, RoutedEventArgs e)
    {
        try
        {
            if (!await ConfirmUnsavedEditsAsync() || !await ConfirmRunningWorkAsync("Changing folder"))
            {
                return;
            }

            if (_workspace is { } workspace)
            {
                _workspace = null;
                await DisposeWorkspaceAsync(workspace);
            }

            Title = "Codale";
            ProjectChip.Visibility = Visibility.Collapsed;
            AppNameText.Visibility = Visibility.Visible;
            LeftPanelButton.Visibility = Visibility.Collapsed;
            TitleBarExtras.Visibility = Visibility.Collapsed;
            TitleBarCenter.Visibility = Visibility.Collapsed;
            QuickSearchHost.Close();
            QuickSearchHost.Source = null;
            RootFrame.Navigate(typeof(ProjectPickerPage), new ProjectPickerNavigation(_services.RecentProjects, this));
        }
        catch (Exception)
        {
        }
    }

    /// <summary>True once the close was confirmed and the workspace torn down; the next Closing passes through.</summary>
    private bool _closeConfirmed;
    private bool _isClosing;

    private void OnAppWindowClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (_closeConfirmed)
        {
            return;
        }

        args.Cancel = true;
        _ = CloseAfterCleanupAsync();
    }

    /// <summary>
    /// Asks about unsaved edits, then stops every agent process and terminal before the
    /// window really closes: doing it in Closed raced the process exit, so a CLI could outlive the app.
    /// </summary>
    private async Task CloseAfterCleanupAsync()
    {
        if (_isClosing)
        {
            return;
        }

        _isClosing = true;
        try
        {
            if (!await ConfirmUnsavedEditsAsync() ||
                !await ConfirmRunningWorkAsync("Closing Codale"))
            {
                return;
            }

            // The decision is made: the window goes away at once, the cleanup finishes behind it.
            AppWindow.Hide();

            if (_workspace is { } workspace)
            {
                _workspace = null;
                await DisposeWorkspaceAsync(workspace);
            }

            await Task.WhenAll(_retiringWorkspaces);
            await _services.DisposeAsync();
        }
        catch (Exception)
        {
        }
        finally
        {
            _isClosing = false;
        }

        _closeConfirmed = true;
        Close();
    }

    private static async Task DisposeWorkspaceAsync(WorkspaceViewModel workspace)
    {
        try
        {
            await workspace.DisposeAsync();
        }
        catch (Exception)
        {
        }
    }

    private Task<bool> ConfirmRunningWorkAsync(string action) =>
        Codale.App.Controls.RunningWorkPrompt.ConfirmAsync(
            RootGrid.XamlRoot, _workspace?.RunningActivities ?? [], action);

    /// <summary>
    /// Save / Don't save / Cancel for edits that are not on disk. True to go ahead (saved or
    /// discarded), false to stay.
    /// </summary>
    private async Task<bool> ConfirmUnsavedEditsAsync()
    {
        if (_workspace is not { HasDirtyEditors: true } workspace)
        {
            return true;
        }

        try
        {
            var names = workspace.DirtyEditorNames;
            var dialog = AppDialog.Apply(new ContentDialog
            {
                XamlRoot = RootGrid.XamlRoot,
                Title = "Save your changes?",
                Content = AppDialog.List("These files have unsaved changes:", names),
                PrimaryButtonText = "Save all",
                SecondaryButtonText = "Don't save",
                CloseButtonText = "Cancel",
                DefaultButton = ContentDialogButton.Primary,
            }, DialogTone.Warning, AppDialog.Glyphs.Save);

            var choice = await dialog.ShowAsync();
            if (choice == ContentDialogResult.None)
            {
                return false;
            }

            if (choice == ContentDialogResult.Secondary)
            {
                return true;
            }

            var unsaved = await workspace.SaveAllEditorsAsync();
            if (unsaved.Count == 0)
            {
                return true;
            }

            await AppDialog.Apply(new ContentDialog
            {
                XamlRoot = RootGrid.XamlRoot,
                Title = "Some files were not saved",
                Content = AppDialog.List(
                    "These could not be saved (untitled, changed on disk, or write failed). " +
                    "Save them from their tabs, or close again to discard them:",
                    unsaved),
                CloseButtonText = "OK",
                DefaultButton = ContentDialogButton.Close,
            }, DialogTone.Danger).ShowAsync();
            return false;
        }
        catch (Exception)
        {
            // Another dialog is already up, or the window is going away: stay open rather than lose edits.
            return false;
        }
    }

    private async void OnClosed(object sender, WindowEventArgs args)
    {
        _services.Settings.Changed -= OnAppSettingsChanged;

        // Normally already torn down by CloseAfterCleanupAsync; this catches any other way out.
        if (_workspace is { } workspace)
        {
            _workspace = null;
            await DisposeWorkspaceAsync(workspace);
        }
    }
}
