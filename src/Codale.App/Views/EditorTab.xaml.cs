using Codale.App.Controls;
using Codale.App.Controls.Editing;
using Codale.App.Services;
using Codale.App.ViewModels;
using Codale.Search;
using Codale.Search.Engine;

using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Controls;


namespace Codale.App.Views;

/// <summary>
/// A text editor, hosted in a centre-area tab. Created on demand from the + button
/// (open an existing file or start an untitled one); the file tree and search
/// results route through <see cref="OpenFile"/> on the live tab.
/// </summary>
public sealed partial class EditorTab : UserControl
{
    /// <summary>The project window that owns this view's pickers and attention feedback.</summary>
    public IWindowOwner? Owner { get; set; }

    /// <summary>
    /// Raised when the user changes the text or saves. The workspace listens for this
    /// to promote a preview tab to a pinned one: an edited file must survive the next
    /// file click, which would otherwise replace the preview's contents.
    /// </summary>
    public event EventHandler? Edited;

    /// <summary>Word counting defers until typing pauses; the count is not worth a stall per keystroke.</summary>
    private readonly DispatcherQueueTimer _wordCountTimer;
    private readonly DispatcherQueueTimer _fileCheckTimer;

    /// <summary>
    /// Zoom re-lays the text after the event, so the scroll re-anchor runs on a short
    /// delay with the new metrics, keeping the caret where it was on screen.
    /// </summary>
    private readonly DispatcherQueueTimer _zoomSettleTimer;
    private double _preZoomCaretViewPx = double.NaN;
    private int _preZoomCursorLine;
    private int _preZoomCursorCol;

    private int _wordCountSequence;

    /// <summary>Above this many characters the change bars refresh on load and save only, not while typing.</summary>
    private const int LiveDiffMaxChars = 4_000_000;

    /// <summary>True while LoadText runs: programmatic text changes are neither dirty nor a word-count event.</summary>
    private bool _loadingText;

    private readonly SmartExperienceHost _smart;

    private readonly SyntaxSelection _syntax;

    public EditorTab(SmartExperienceHost smart, SyntaxSelection syntax)
    {
        _smart = smart;
        _syntax = syntax;
        InitializeComponent();
        FileEditor.ApplyAppSettings(smart.Settings);

        _fileCheckTimer = DispatcherQueue.GetForCurrentThread().CreateTimer();
        _fileCheckTimer.Interval = TimeSpan.FromSeconds(1);
        _fileCheckTimer.Tick += (_, _) => _ = CheckAndUpdateIfModifiedAsync();
        Loaded += (_, _) => { _fileCheckTimer.Start(); _ = CheckAndUpdateIfModifiedAsync(); };
        Unloaded += (_, _) =>
        {
            _fileCheckTimer.Stop();
            // A tab that leaves the screen (switched away, closed, moved) must not keep playing.
            PauseMedia();
        };

        _zoomSettleTimer = DispatcherQueue.GetForCurrentThread().CreateTimer();
        _zoomSettleTimer.Interval = TimeSpan.FromMilliseconds(120);
        _zoomSettleTimer.IsRepeating = false;
        _zoomSettleTimer.Tick += (_, _) => OnZoomSettled();

        _wordCountTimer = DispatcherQueue.GetForCurrentThread().CreateTimer();
        _wordCountTimer.Interval = TimeSpan.FromMilliseconds(300);
        _wordCountTimer.IsRepeating = false;
        _wordCountTimer.Tick += async (_, _) =>
        {
            if (ViewModel is null)
            {
                return;
            }

            // The text is an immutable snapshot, so counting can run off the UI thread; a newer
            // count started meanwhile wins.
            var sequence = ++_wordCountSequence;
            var text = FileEditor.GetText();
            var count = await Task.Run(() => EditorViewModel.CountWords(text));
            if (sequence == _wordCountSequence && ViewModel is not null)
            {
                ViewModel.SetWordCount(count);
            }
        };

        // A grammar installed or replaced elsewhere (catalog, AI, import) recolours open files.
        Loaded += (_, _) => Codale.Core.Syntax.SyntaxService.Store.Changed += OnSyntaxStoreChanged;
        Unloaded += (_, _) => Codale.Core.Syntax.SyntaxService.Store.Changed -= OnSyntaxStoreChanged;

        BuildContextMenu();
        FileEditor.SelectionChanged += OnEditorSelectionChanged;
        FileEditor.TextChanged += _ => OnEditorTextChanged();
        FileEditor.ZoomChanged += (_, _) => OnZoomChanged();

        // Save lives on the control now that the toolbar button is gone; the
        // accelerator only fires while this tab's subtree has focus.
        var saveAccelerator = new Microsoft.UI.Xaml.Input.KeyboardAccelerator
        {
            Key = Windows.System.VirtualKey.S,
            Modifiers = Windows.System.VirtualKeyModifiers.Control,
        };
        saveAccelerator.Invoked += OnSaveAcceleratorInvoked;
        KeyboardAccelerators.Add(saveAccelerator);
        // WinUI otherwise pops an automatic "Ctrl+S" tooltip whenever the pointer rests on the tab.
        KeyboardAcceleratorPlacementMode = Microsoft.UI.Xaml.Input.KeyboardAcceleratorPlacementMode.Hidden;

        // Find (Ctrl+F by default) is a window shortcut: the workspace scopes the title bar box to this file.
        AddAccelerator(Windows.System.VirtualKey.F3, Windows.System.VirtualKeyModifiers.None, args =>
            args.Handled = MoveHighlight(+1));
        AddAccelerator(Windows.System.VirtualKey.F3, Windows.System.VirtualKeyModifiers.Shift, args =>
            args.Handled = MoveHighlight(-1));
        AddAccelerator(Windows.System.VirtualKey.Escape, Windows.System.VirtualKeyModifiers.None, args =>
        {
            // Esc is only claimed while there is something to clear.
            args.Handled = _highlights.Count > 0 || HighlightBar.Visibility == Microsoft.UI.Xaml.Visibility.Visible;
            ClearHighlights();
        });

        GotFocus += OnTabGotFocus;
        PointerPressed += OnTabPointerPressed;
    }

    private void OnTabGotFocus(object sender, Microsoft.UI.Xaml.RoutedEventArgs e) =>
        _ = CheckAndUpdateIfModifiedAsync();

    private void OnTabPointerPressed(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e) =>
        _ = CheckAndUpdateIfModifiedAsync();

    private void AddAccelerator(
        Windows.System.VirtualKey key,
        Windows.System.VirtualKeyModifiers modifiers,
        Action<Microsoft.UI.Xaml.Input.KeyboardAcceleratorInvokedEventArgs> invoked)
    {
        var accelerator = new Microsoft.UI.Xaml.Input.KeyboardAccelerator { Key = key, Modifiers = modifiers };
        accelerator.Invoked += (_, args) => invoked(args);
        KeyboardAccelerators.Add(accelerator);
    }

    /// <summary>Puts the caret back in the text, so F3 and Esc reach this tab.</summary>
    public void FocusText() => FileEditor.Focus(Microsoft.UI.Xaml.FocusState.Programmatic);

    public void CloseHost()
    {
        _wordCountTimer.Stop();
        _zoomSettleTimer.Stop();
        _fileCheckTimer.Stop();
        _diffTimer?.Stop();
        ++_loadSequence; // an open still in flight must not start playback after the tab is gone

        // Closing the tab must silence it and let go of the file: the player otherwise keeps
        // decoding (and playing sound) in the background, and the hex viewer keeps its handle.
        StopMedia();
        ImagePreview.Source = null;
        HexView.Close();
        CsvPreview.Clear();
        FileEditor.Close();
    }

    /// <summary>Live-applies Settings changes to the editor (font size, tabs, gutter, colours, wrap).</summary>
    public void ApplyAppSettings()
    {
        FileEditor.ApplyAppSettings(_smart.Settings);
        FileEditor.ShowInlineHint = _smart.Settings.SmartExperience && _smart.Settings.SmartCompletions;
        RenderHighlights();
    }

    private IReadOnlyList<LineSpan> _highlights = [];
    private int _currentHighlight = -1;
    private string _highlightLabel = "";
    private string _focusQuery = "";
    private IReadOnlyList<string> _focusLines = [];

    private bool _bands;
    private string _bandQuery = "";
    private IReadOnlyList<string>? _bandLines;

    private IReadOnlyList<string> BandLines() =>
        _bandLines ??= FileEditor.GetText().Split('\n').Select(l => l.TrimEnd('\r')).ToList();

    private int _targetColumn;
    private int _targetEndColumn;

    /// <summary>
    /// Marks line spans in the open file and, when <paramref name="reveal"/> is set,
    /// scrolls the first one into the middle of the view.
    /// </summary>
    public void ShowHighlights(
        IReadOnlyList<LineSpan> spans,
        string status,
        bool reveal,
        bool busy = false,
        int current = 0,
        bool moveCaret = false,
        int column = 0,
        int endColumn = 0,
        bool bands = false,
        string query = "")
    {
        // Global results underline matching rows; in-file search marks only the keyword.
        _bands = bands;
        _bandQuery = query;
        _bandLines = null;
        if (bands)
        {
            _focusQuery = "";
        }

        // Jumping to a match needs the source text, not the rendered view.
        ExitRenderedPreview();

        _highlights = spans;
        _currentHighlight = spans.Count > 0 ? Math.Clamp(current, 0, spans.Count - 1) : -1;
        _targetColumn = column;
        _targetEndColumn = endColumn;
        PushSearchMarks();

        _highlightLabel = status;
        HighlightStatus.Text = status;
        HighlightProgress.IsActive = busy;
        HighlightProgress.Visibility = busy ? Microsoft.UI.Xaml.Visibility.Visible : Microsoft.UI.Xaml.Visibility.Collapsed;
        HighlightBar.Visibility = Microsoft.UI.Xaml.Visibility.Visible;

        RenderHighlights();

        if (reveal && spans.Count > 0)
        {
            // A file loaded a moment ago has no line metrics yet; reveal after layout.
            DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () => Reveal(_currentHighlight, moveCaret));
        }
    }

    /// <summary>Back from the rendered Markdown or table to the editor, without taking focus.</summary>
    private void ExitRenderedPreview()
    {
        if (_previewing)
        {
            SetRendered(false, focusEditor: false);
        }
    }

    public void ClearHighlights()
    {
        _highlights = [];
        _focusQuery = "";
        _currentHighlight = -1;
        PushSearchMarks();
        FileEditor.SetResultHighlights([], []);
        HighlightBar.Visibility = Microsoft.UI.Xaml.Visibility.Collapsed;
    }

    /// <summary>Mirrors the highlighted spans onto the editor's scrollbar track (spans are 1-based lines).</summary>
    private void PushSearchMarks() =>
        FileEditor.SetSearchMarks(
            _highlights.Select(span => (Math.Max(0, span.Start - 1), Math.Max(0, span.End - 1))).ToList(),
            _currentHighlight);

    /// <summary>Highlights matching words in the open file.</summary>
    public Task<int> FocusOnQueryAsync(string query)
    {
        var lines = FileEditor.GetText().Split('\n').Select(l => l.TrimEnd('\r')).ToList();
        _focusQuery = query;
        _focusLines = lines;
        var spans = FileFocus.Instant(query, lines);
        ShowHighlights(spans, spans.Count == 1 ? "1 match" : $"{spans.Count} matches", reveal: spans.Count > 0);
        return Task.FromResult(spans.Count);
    }

    private void OnPreviousHighlightClick(object sender, Microsoft.UI.Xaml.RoutedEventArgs e) => MoveHighlight(-1);

    private void OnNextHighlightClick(object sender, Microsoft.UI.Xaml.RoutedEventArgs e) => MoveHighlight(+1);

    private void OnClearHighlightClick(object sender, Microsoft.UI.Xaml.RoutedEventArgs e) => ClearHighlights();

    private bool MoveHighlight(int step)
    {
        if (_highlights.Count == 0)
        {
            return false;
        }

        _targetColumn = 0;
        _targetEndColumn = 0;
        Reveal((_currentHighlight + step + _highlights.Count) % _highlights.Count, moveCaret: true);
        return true;
    }

    private void Reveal(int index, bool moveCaret)
    {
        if (index < 0 || index >= _highlights.Count)
        {
            return;
        }

        _currentHighlight = index;
        PushSearchMarks();
        var line = Math.Clamp(_highlights[index].Start - 1, 0, Math.Max(0, FileEditor.NumberOfLines - 1));

        // Centre the span; the caret only follows on explicit navigation. Results
        // arriving on their own (the instant pool, or the model finishing seconds
        // later while the user types) must scroll only - parking the caret at the
        // span start would yank it away from the position being typed at.
        FileEditor.ScrollLineToCenter(line);
        if (moveCaret)
        {
            var col = Math.Max(0, _targetColumn > 0 ? _targetColumn - 1 : 0);
            FileEditor.SetCursorPosition(line, col, false, false);

            if (_targetEndColumn > _targetColumn && _highlights[index].End == _highlights[index].Start)
            {
                FileEditor.SetCursorPosition(line, Math.Max(0, _targetEndColumn - 1), true, false);
            }
        }

        if (_highlights.Count > 1)
        {
            HighlightStatus.Text = $"{index + 1} of {_highlights.Count} · {_highlightLabel}";
        }

        RenderHighlights();
    }

    /// <summary>
    /// Marks the search's own terms (newline separated) the way the search preview does:
    /// longest first, no overlaps, short words only at a word start.
    /// </summary>
    private static List<(int Line, int Col, int Length)> TermOccurrences(
        string terms, IReadOnlyList<string> lines, int firstLine, int lastLine)
    {
        var hits = new List<(int Line, int Col, int Length)>();
        lastLine = Math.Min(lastLine, lines.Count - 1);

        foreach (var term in terms.Split('\n', StringSplitOptions.RemoveEmptyEntries).OrderByDescending(t => t.Length))
        {
            var wordStart = term.Length <= 5 && char.IsLetterOrDigit(term[0]);
            for (var n = Math.Max(0, firstLine); n <= lastLine; n++)
            {
                var line = lines[n];
                var index = 0;
                while ((index = line.IndexOf(term, index, StringComparison.OrdinalIgnoreCase)) >= 0)
                {
                    var at = index;
                    var overlaps = hits.Any(h => h.Line == n && at < h.Col + h.Length && h.Col < at + term.Length);
                    var midWord = wordStart && at > 0 && (char.IsLetterOrDigit(line[at - 1]) || line[at - 1] == '_');
                    if (!overlaps && !midWord)
                    {
                        hits.Add((n, at, term.Length));
                    }

                    index += term.Length;
                }
            }
        }

        return hits;
    }

    private void RenderHighlights()
    {
        var hits = new List<(int Line, int Col, int Length)>();
        var rows = new List<(int StartLine, int EndLine)>();
        foreach (var span in _highlights)
        {
            var first = Math.Max(0, span.Start - 1);
            var last = Math.Max(first, span.End - 1);
            var matches = _bands
                ? TermOccurrences(_bandQuery, BandLines(), first, last)
                : [.. FileFocus.Occurrences(_focusQuery, _focusLines, first, last)];
            hits.AddRange(matches);
            if (_bands)
            {
                if (matches.Count == 0)
                    rows.Add((first, last));
                else
                    rows.AddRange(matches.Select(hit => hit.Line).Distinct().Select(line => (line, line)));
            }
        }
        FileEditor.SetResultHighlights(rows.Distinct().ToList(), hits.Distinct().ToList());
    }

    public EditorViewModel ViewModel { get; private set; } = null!;

    public EditorTab WithViewModel(EditorViewModel viewModel)
    {
        ViewModel = viewModel;
        Bindings.Update();
        ViewModel.Saved += (_, _) => _ = RefreshDiffMarkersAsync(refetchHead: true);
        FileEditor.WorkspaceSuggest = ProjectSuggestions;
        FileEditor.InlineCompleter = CompleteInlineAsync;
        FileEditor.ShowInlineHint = _smart.Settings.SmartExperience && _smart.Settings.SmartCompletions;
        return this;
    }

    /// <summary>
    /// Ghost text from the completion model (fill-in-the-middle, or a chat model through an insertion prompt): the project
    /// index's header for this file (path, language, declarations and related code used nearby) leads the code before
    /// the caret. Returns the text to show: the rest of the line, or the whole block the developer is starting.
    /// </summary>
    private async Task<string?> CompleteInlineAsync(string prefix, string suffix, IReadOnlyList<string> rejected, CancellationToken ct)
    {
        var smart = _smart.Instance;
        if (!_smart.Settings.SmartExperience || !_smart.Settings.SmartCompletions || smart.Status.State != Codale.Smart.SmartState.Ready)
        {
            return null;
        }

        var root = !string.IsNullOrEmpty(ProjectRoot) && Directory.Exists(ProjectRoot) ? ProjectRoot : null;
        var path = ViewModel?.FilePath;
        var nearby = prefix.Length > 1500 ? prefix[^1500..] : prefix;
        string header;
        try
        {
            var snapshot = root is null ? null : SourceIndex.For(root).Current;
            var related = root is null ? null : await RelatedCodeAsync(root, nearby, ct);
            header = CompletionContext.Build(snapshot, root ?? "", path, FileEditor.LanguageId, nearby, related);
        }
        catch (Exception)
        {
            header = "";
        }

        var name = path is null ? null : root is null ? Path.GetFileName(path) : Path.GetRelativePath(root, path);
        var directory = root ?? (path is null ? Environment.CurrentDirectory : Path.GetDirectoryName(path)!);
        var raw = await smart.FillInMiddleAsync(new(directory, directory, "completion"), header + prefix, suffix, name, rejected, ct);
        if (raw is null || IsChatReply(raw))
        {
            return null;
        }

        // Code after the caret on its line: just the rest of that line; otherwise the whole block, cut where it runs into the code below.
        var text = Codale.Core.Text.FimText.Tidy(raw, prefix, suffix);
        return text.Length == 0 || rejected.Contains(text.Trim()) ? null : text;
    }

    /// <summary>An instruct model that answered instead of inserting ("Sure, here is…", a fenced block). Comments and strings in code are fine.</summary>
    private static bool IsChatReply(string raw)
    {
        var first = raw.Replace("\r\n", "\n").TrimStart('\n', ' ', '\t').Split('\n')[0];
        return raw.Contains("```", StringComparison.Ordinal) || raw.Contains("<think>", StringComparison.Ordinal) ||
            System.Text.RegularExpressions.Regex.IsMatch(first, @"^(Sure|Certainly|Here('s| is)|It looks like|I('ll| will| can)|Let me)\b",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase);
    }

    private string _relatedKey = "";
    private IReadOnlyList<(string Path, string Text)> _relatedCode = [];

    /// <summary>
    /// Chunks of the project's knowledge index related to the identifiers just before the caret. The lookup is
    /// repeated only when those identifiers change, so typing within a word costs nothing.
    /// </summary>
    private async Task<IReadOnlyList<(string Path, string Text)>?> RelatedCodeAsync(string root, string nearby, CancellationToken ct)
    {
        if (Knowledge is not { } knowledge)
        {
            return null;
        }

        var words = System.Text.RegularExpressions.Regex.Matches(nearby, @"[A-Za-z_][A-Za-z0-9_]{3,}")
            .Select(m => m.Value).Reverse().Distinct(StringComparer.Ordinal).Take(6).ToList();
        if (words.Count == 0)
        {
            return null;
        }

        var key = string.Join(' ', words);
        if (key == _relatedKey)
        {
            return _relatedCode;
        }

        try
        {
            var chunks = await knowledge.SearchAsync(root, key, "", maxFiles: 4, maxChunksPerFile: 1, ct);
            _relatedCode = [.. chunks.Select(c => (c.Path, c.Text))];
            _relatedKey = key;
            return _relatedCode;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }
    }

    /// <summary>
    /// Names from the project's workspace model, ranked with the word before the cursor. The model loads
    /// with the first scan, so until then there is nothing to offer.
    /// </summary>
    private IReadOnlyList<Codale.Search.Engine.WorkspaceSuggestion> ProjectSuggestions(string prefix, string? previousWord)
    {
        return string.IsNullOrEmpty(ProjectRoot) || !Directory.Exists(ProjectRoot)
            ? []
            : Codale.Search.Engine.SourceIndex.For(ProjectRoot).Suggest(prefix, previousWord);
    }

    // ------------------------------------------------------------------ diff gutter

    private DispatcherQueueTimer? _diffTimer;
    private string? _headText;
    private int _diffSequence;

    /// <summary>
    /// Recomputes the change bars in the editor gutter against the file's text at HEAD. The
    /// baseline is only re-read from git when the file was loaded or saved; plain typing just
    /// re-diffs the buffer against the cached one.
    /// </summary>
    private async Task RefreshDiffMarkersAsync(bool refetchHead)
    {
        if (ViewModel?.FilePath is not { } path || ViewModel.LoadedText is null)
        {
            FileEditor.SetDiffMarkers([]);
            return;
        }

        var sequence = ++_diffSequence;
        try
        {
            if (refetchHead)
            {
                var directory = System.IO.Path.GetDirectoryName(path);
                _headText = directory is null || !System.IO.Directory.Exists(directory)
                    ? null
                    : await new Codale.Git.GitRepository(directory).GetHeadTextAsync(path);
            }

            if (sequence != _diffSequence)
            {
                return;
            }

            if (_headText is not { } head)
            {
                FileEditor.SetDiffMarkers([]);
                return;
            }

            var current = FileEditor.GetText();
            var markers = await Task.Run(() => DiffMarkers.Build(head, current));
            if (sequence == _diffSequence)
            {
                FileEditor.SetDiffMarkers(markers);
            }
        }
        catch
        {
            // A missing git or a locked repository just means no bars.
            if (sequence == _diffSequence)
            {
                FileEditor.SetDiffMarkers([]);
            }
        }
    }

    private void ScheduleDiffRefresh()
    {
        if (_diffTimer is null)
        {
            _diffTimer = DispatcherQueue.GetForCurrentThread().CreateTimer();
            _diffTimer.Interval = TimeSpan.FromMilliseconds(400);
            _diffTimer.IsRepeating = false;
            _diffTimer.Tick += (_, _) => _ = RefreshDiffMarkersAsync(refetchHead: false);
        }

        _diffTimer.Stop();
        _diffTimer.Start();
    }

    /// <summary>Loads a file into this tab and applies per-language highlighting.</summary>
    public async Task OpenFileAsync(string path)
    {
        // Highlights belong to the file they were found in, and so does a rendered preview.
        ClearHighlights();
        ExitRenderedPreview();
        ImagePreview.Source = null;
        StopMedia();
        HexView.Close();

        var sequence = ++_loadSequence;
        await ViewModel.LoadAsync(path);

        if (sequence != _loadSequence)
        {
            return; // a newer open superseded this one while the read was in flight
        }

        if (ViewModel.IsImage)
        {
            _ = ShowImageAsync(path);
        }
        else if (ViewModel.IsMedia)
        {
            PlayMedia(path);
        }
        else if (ViewModel.IsBinaryPlaceholder)
        {
            HexView.Open(path);
        }

        if (ViewModel.LoadedText is { } text)
        {
            _loadingText = true;
            try
            {
                FileEditor.LoadText(text);
            }
            finally
            {
                _loadingText = false;
            }

            ApplyHighlighting(path);
            _ = RefreshDiffMarkersAsync(refetchHead: true);
        }

        // Markdown and CSV open rendered; the switch (or a search jump) goes to the source.
        // Anything else just hides the switch.
        SetRendered(true, focusEditor: false);
    }

    private bool _isCheckingUpdate;

    /// <summary>
    /// Checks if the open file has been modified on disk by an agent or other program,
    /// and reloads the display if so.
    /// </summary>
    public async Task<bool> CheckAndUpdateIfModifiedAsync()
    {
        if (ViewModel is null || !ViewModel.HasFile || ViewModel.FilePath is not { })
        {
            return false;
        }

        if (_isCheckingUpdate)
        {
            return false;
        }

        _isCheckingUpdate = true;
        try
        {
            if (ViewModel.DeletedOnDisk())
            {
                ViewModel.Message = "File was deleted on disk.";
                return false;
            }

            if (!ViewModel.ChangedOnDisk())
            {
                return false;
            }

            // If the user has unsaved changes in Codale, don't silently overwrite them.
            if (ViewModel.IsDirty)
            {
                ViewModel.Message = "This file changed on disk since you opened it. Save again to overwrite it with your version.";
                return false;
            }

            var cursor = FileEditor.CursorPosition;
            var scroll = FileEditor.VerticalScroll;
            if (!await ViewModel.RefreshFromDiskAsync() || ViewModel.LoadedText is not { } text)
            {
                return false;
            }

            _loadingText = true;
            try
            {
                FileEditor.LoadText(text);
                FileEditor.SetCursorPosition(cursor.LineNumber, Math.Max(0, cursor.CharacterPositionInLine - 1), select: false, scrollIntoView: false);
                FileEditor.SetVerticalScroll(scroll);
            }
            finally
            {
                _loadingText = false;
            }
            RefreshRendered();
            _ = RefreshDiffMarkersAsync(refetchHead: true);
            return true;
        }
        finally
        {
            _isCheckingUpdate = false;
        }
    }

    /// <summary>
    /// Reloads the file from disk while preserving the cursor position and scroll offset if possible.
    /// </summary>
    public async Task ReloadAsync()
    {
        if (ViewModel.FilePath is not { } path)
        {
            return;
        }

        var cursor = FileEditor.CursorPosition;
        var scroll = FileEditor.VerticalScroll;

        ClearHighlights();
        ImagePreview.Source = null;
        StopMedia();
        HexView.Close();

        var sequence = ++_loadSequence;
        await ViewModel.LoadAsync(path);

        if (sequence != _loadSequence)
        {
            return;
        }

        if (ViewModel.IsImage)
        {
            _ = ShowImageAsync(path);
        }
        else if (ViewModel.IsMedia)
        {
            PlayMedia(path);
        }
        else if (ViewModel.IsBinaryPlaceholder)
        {
            HexView.Open(path);
        }

        if (ViewModel.LoadedText is { } text)
        {
            _loadingText = true;
            try
            {
                FileEditor.LoadText(text);
                FileEditor.SetCursorPosition(cursor.LineNumber, Math.Max(0, cursor.CharacterPositionInLine - 1), select: false, scrollIntoView: false);
                FileEditor.SetVerticalScroll(scroll);
            }
            finally
            {
                _loadingText = false;
            }

            ApplyHighlighting(path);
            _ = RefreshDiffMarkersAsync(refetchHead: true);
        }

        // Keeps the current mode and re-renders it from the reloaded text.
        SetRendered(_previewing, focusEditor: false);
    }

    private void PauseMedia()
    {
        try
        {
            MediaPlayer.MediaPlayer?.Pause();
        }
        catch (System.Runtime.InteropServices.COMException)
        {
            // A player with no source has nothing to pause.
        }
    }

    /// <summary>Releases the player so the file isn't locked and nothing keeps playing in a closed tab.</summary>
    private void StopMedia()
    {
        PauseMedia();
        if (MediaPlayer.MediaPlayer is { } player)
        {
            // The element's Source only detaches its own reference; the underlying player
            // keeps the stream open (and audible) until its source is cleared too.
            player.Source = null;
        }

        if (MediaPlayer.Source is IDisposable disposable)
        {
            MediaPlayer.Source = null;
            disposable.Dispose();
        }
        else
        {
            MediaPlayer.Source = null;
        }

        AudioPlaceholder.Visibility = Microsoft.UI.Xaml.Visibility.Collapsed;
    }

    private static readonly HashSet<string> AudioExtensions =
        new(StringComparer.OrdinalIgnoreCase) { ".mp3", ".wav", ".flac", ".m4a", ".aac", ".ogg", ".wma", ".opus" };

    private void PlayMedia(string path)
    {
        try
        {
            MediaPlayer.Source = Windows.Media.Core.MediaSource.CreateFromUri(new Uri(path));
            var audio = AudioExtensions.Contains(Path.GetExtension(path));
            AudioTitle.Text = Path.GetFileName(path);
            AudioPlaceholder.Visibility = audio ? Microsoft.UI.Xaml.Visibility.Visible : Microsoft.UI.Xaml.Visibility.Collapsed;
        }
        catch (Exception ex) when (ex is UriFormatException or System.Runtime.InteropServices.COMException)
        {
            ViewModel.Message = "This media file could not be played.";
            ViewModel.IsMedia = false;
        }
    }

    /// <summary>Guards against two overlapping async opens of the same preview tab.</summary>
    private int _loadSequence;

    /// <summary>
    /// Decodes from a stream rather than a file URI: works for any path the app can read
    /// and leaves the file unlocked, so an agent can keep overwriting it.
    /// </summary>
    private async Task ShowImageAsync(string path)
    {
        ImageInfo.Text = "";
        ImageZoomText.Text = "";
        try
        {
            var bytes = await File.ReadAllBytesAsync(path);
            using var stream = new MemoryStream(bytes);
            using var random = stream.AsRandomAccessStream();

            Microsoft.UI.Xaml.Media.ImageSource source;
            double width, height;
            if (string.Equals(Path.GetExtension(path), ".svg", StringComparison.OrdinalIgnoreCase))
            {
                var svg = new Microsoft.UI.Xaml.Media.Imaging.SvgImageSource();
                await svg.SetSourceAsync(random);
                source = svg;
                (width, height) = (svg.RasterizePixelWidth, svg.RasterizePixelHeight);
            }
            else
            {
                var bitmap = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage();
                await bitmap.SetSourceAsync(random);
                source = bitmap;
                (width, height) = (bitmap.PixelWidth, bitmap.PixelHeight);
            }

            // A newer file may have been opened while this one decoded.
            if (ViewModel.FilePath != path)
            {
                return;
            }

            ImagePreview.Source = source;
            var kind = Path.GetExtension(path).TrimStart('.').ToUpperInvariant();
            ImageInfo.Text = width > 0 && height > 0
                ? $"{width:0} × {height:0} px  ·  {kind}  ·  {FormatBytes(bytes.Length)}"
                : $"{kind}  ·  {FormatBytes(bytes.Length)}";
            _imageFitPending = true;
            DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, FitImage);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException)
        {
            if (ViewModel.FilePath == path)
            {
                ViewModel.Message = "This image could not be displayed.";
                ViewModel.IsImage = false;
            }
        }
    }

    /// <summary>True until the user zooms by hand: resizing the tab keeps a fitted image fitted.</summary>
    private bool _imageFitPending;

    private void OnImageFitClick(object sender, Microsoft.UI.Xaml.RoutedEventArgs e)
    {
        _imageFitPending = true;
        FitImage();
    }

    private void OnImageActualSizeClick(object sender, Microsoft.UI.Xaml.RoutedEventArgs e)
    {
        _imageFitPending = false;
        ImageScroller.ChangeView(null, null, 1f, disableAnimation: true);
        ImageZoomText.Text = "100%";
    }

    private void OnImageScrollerSizeChanged(object sender, Microsoft.UI.Xaml.SizeChangedEventArgs e)
    {
        if (_imageFitPending)
        {
            FitImage();
        }
    }

    private void OnImageViewChanged(object? sender, ScrollViewerViewChangedEventArgs e)
    {
        if (ImagePreview.Source is not null)
        {
            ImageZoomText.Text = $"{ImageScroller.ZoomFactor * 100:0}%";
        }
    }

    /// <summary>Shrinks a large image to the visible area; small ones stay at their real size, never blown up.</summary>
    private void FitImage()
    {
        if (ImagePreview.Source is null || ImageScroller.ViewportWidth <= 0 || ImageScroller.ViewportHeight <= 0)
        {
            return;
        }

        ImagePreview.Measure(new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
        var size = ImagePreview.DesiredSize;
        if (size.Width <= 0 || size.Height <= 0)
        {
            return;
        }

        var fit = Math.Min(1.0, Math.Min((ImageScroller.ViewportWidth - 16) / size.Width, (ImageScroller.ViewportHeight - 16) / size.Height));
        var zoom = (float)Math.Clamp(fit, ImageScroller.MinZoomFactor, 1.0);
        ImageScroller.ChangeView(0, 0, zoom, disableAnimation: true);
        ImageZoomText.Text = $"{zoom * 100:0}%";
    }

    private static string FormatBytes(long bytes) => bytes switch
    {
        < 1024 => $"{bytes:N0} bytes",
        < 1024 * 1024 => $"{bytes / 1024.0:0.#} KB",
        < 1024L * 1024 * 1024 => $"{bytes / 1024.0 / 1024.0:0.#} MB",
        _ => $"{bytes / 1024.0 / 1024.0 / 1024.0:0.##} GB",
    };

    private void OpenExternally()
    {
        if (ViewModel.FilePath is not { } path)
        {
            return;
        }

        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException)
        {
            ViewModel.Message = ex.Message;
        }
    }

    /// <summary>Starts an empty untitled buffer; the first save asks for a path.</summary>
    public void StartNewFile()
    {
        ViewModel.FileName = "Untitled";
        ViewModel.Message = null;
        ViewModel.HasFile = true;
        ViewModel.CanEdit = true;
        ViewModel.IsDirty = false;
        ViewModel.SetWordCount(0);
        ViewModel.UpdateCursorPosition(1, 1, 0);

        _loadingText = true;
        try
        {
            FileEditor.LoadText(string.Empty);
        }
        finally
        {
            _loadingText = false;
        }
    }

    /// <summary>
    /// Cursor moves are cheap; the control reports the line 0-based and the column already 1-based.
    /// </summary>
    private void OnEditorSelectionChanged(CodeEditor sender, EditorSelectionEventArgs args)
    {
        if (_loadingText)
        {
            ViewModel.UpdateCursorPosition(1, 1, 0);
            return;
        }

        ViewModel.UpdateCursorPosition(
            args.LineNumber + 1, args.CharacterPositionInLine,
            sender.HasSelection ? sender.SelectedTextLength : 0);
    }

    private void OnEditorTextChanged()
    {
        if (!_loadingText)
        {
            ViewModel.MarkDirty();
            Edited?.Invoke(this, EventArgs.Empty);
        }

        if (!_loadingText && _headText is { Length: < LiveDiffMaxChars })
        {
            ScheduleDiffRefresh();
        }

        // Restarting on every keystroke leaves only the last one counted.
        _wordCountTimer.Stop();
        _wordCountTimer.Start();
    }

    /// <summary>
    /// Zoom: keep the caret where it was on screen once the control has re-laid the
    /// text at the new metrics - it re-lays after the event, so the scroll re-anchor
    /// runs on a short delay with the new metrics. The anchor is the caret's visual
    /// row (a wrapped line spans several), remembered in view pixels.
    /// </summary>
    private void OnZoomChanged()
    {
        var lineHeight = FileEditor.ActualLineHeight;
        if (lineHeight > 0)
        {
            _preZoomCursorLine = FileEditor.CursorPosition.LineNumber;
            _preZoomCursorCol = FileEditor.CursorPosition.CharacterPositionInLine - 1;
            _preZoomCaretViewPx = FileEditor.VisualRowOfPosition(_preZoomCursorLine, _preZoomCursorCol) * lineHeight
                - FileEditor.VerticalScroll;
        }

        _zoomSettleTimer.Stop();
        _zoomSettleTimer.Start();
    }

    private void OnZoomSettled()
    {
        var lineHeight = FileEditor.ActualLineHeight;
        if (double.IsFinite(_preZoomCaretViewPx) && lineHeight > 0)
        {
            // Scroll so the caret's visual row lands back where it sat before the
            // zoom; with wrap on, the same character can fold to a different row now.
            var row = FileEditor.VisualRowOfPosition(_preZoomCursorLine, _preZoomCursorCol);
            FileEditor.SetVerticalScroll(row * lineHeight - _preZoomCaretViewPx);
            FileEditor.ScrollIntoViewHorizontally();
        }

        _preZoomCaretViewPx = double.NaN;
    }

    private async void OnSaveAcceleratorInvoked(Microsoft.UI.Xaml.Input.KeyboardAccelerator sender,
        Microsoft.UI.Xaml.Input.KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        await SaveAsync();
    }

    /// <summary>
    /// Saves the buffer, asking for a path the first time an untitled one is saved.
    /// </summary>
    private async Task SaveAsync()
    {
        if (ViewModel is null || !ViewModel.CanEdit)
        {
            return;
        }

        if (ViewModel.FilePath is null)
        {
            // The App SDK picker, unlike the WinRT one, can open in an arbitrary folder,
            // so an untitled buffer starts out in the workspace it was created from.
            var windowId = PickerOwner.WindowId(Owner?.WindowHandle);
            var picker = new Microsoft.Windows.Storage.Pickers.FileSavePicker(windowId)
            {
                SuggestedFileName = ViewModel.FileName ?? "Untitled",
            };
            picker.FileTypeChoices.Add("Any file", [".txt"]);
            if (!string.IsNullOrEmpty(ProjectRoot) && Directory.Exists(ProjectRoot))
            {
                picker.SuggestedFolder = ProjectRoot;
            }

            if (await picker.PickSaveFileAsync() is not { } file)
            {
                return;
            }

            ViewModel.FilePath = file.Path;
            ViewModel.FileName = Path.GetFileName(file.Path);

            // Keep a hand-picked language across the first save, otherwise detect from the new name.
            if (_untitledLanguage is not null)
            {
                _syntax.SetOverride(file.Path, _untitledLanguage);
                _untitledLanguage = null;
            }

            ApplyHighlighting(file.Path);
        }

        // Saving claims the tab even with no edits behind it, matching the pin-on-save
        // behaviour the preview flow relies on.
        ViewModel.SetText(FileEditor.GetText());
        Edited?.Invoke(this, EventArgs.Empty);
        await ViewModel.SaveAsync();
    }

    private void OnSyntaxStoreChanged()
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            if (!string.IsNullOrEmpty(ViewModel?.FilePath))
            {
                ApplyHighlighting(ViewModel.FilePath);
            }
        });
    }

    /// <summary>The id of the language colouring this file, or null for plain text.</summary>
    public string? LanguageId => FileEditor.LanguageId;

    /// <summary>Raised when the language colouring this tab changes (opened, overridden, or its grammar replaced).</summary>
    public event EventHandler? LanguageChanged;

    private void ApplyHighlighting(string path)
    {
        var id = _syntax.IdFor(path);
        if (id is null && !_syntax.HasOverride(path) && FileEditor.GetText() is { Length: > 0 } text)
        {
            // Only files the name does not identify pay for reading a first line (a shebang, "<?xml").
            var end = text.IndexOf('\n');
            id = _syntax.IdFor(path, text[..Math.Min(end < 0 ? text.Length : end, 200)]);
        }

        FileEditor.SelectSyntaxHighlightingById(id);
        LanguageChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Colours this file with <paramref name="languageId"/> (null re-detects it) and remembers the choice.</summary>
    public void SetLanguage(string? languageId)
    {
        if (string.IsNullOrEmpty(ViewModel.FilePath))
        {
            // An untitled buffer has no path to key an override on: hold the pick until the first save.
            if (!ViewModel.HasFile)
            {
                return;
            }

            _untitledLanguage = languageId;
            FileEditor.SelectSyntaxHighlightingById(languageId == SyntaxSelection.PlainText ? null : languageId);
            LanguageChanged?.Invoke(this, EventArgs.Empty);
            return;
        }

        _syntax.SetOverride(ViewModel.FilePath, languageId);
        ApplyHighlighting(ViewModel.FilePath);
    }

    private string? _untitledLanguage;

    /// <summary>True when the language was picked by hand rather than detected from the file.</summary>
    public bool HasManualLanguage => string.IsNullOrEmpty(ViewModel.FilePath)
        ? _untitledLanguage is not null
        : _syntax.HasOverride(ViewModel.FilePath);
}
