using Codale.App.Services;
using Codale.Git;

using CommunityToolkit.Mvvm.ComponentModel;

namespace Codale.App.ViewModels;

/// <summary>
/// The workspace editor: opens the file a tree click or search result points at in the
/// native code editor, tracks unsaved changes, and writes them back.
/// </summary>
/// <remarks>
/// The view model deliberately knows only text and paths; highlighting is the control's
/// own (its built-in language set), chosen in the view by extension. Files beyond the
/// size guard are shown as a message rather than loaded; binary files open in the hex viewer.
/// </remarks>
public sealed partial class EditorViewModel : ObservableObject
{
    /// <summary>Anything larger is not loaded; editing it would stall the UI.</summary>
    private const int MaxEditBytes = 64 * 1024 * 1024;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TabState))]
    public partial string? FilePath { get; set; }

    [ObservableProperty]
    public partial string? FileName { get; set; }

    [ObservableProperty]
    public partial string? Message { get; set; }

    /// <summary>Headline of the centered notice shown when the file could not be opened; null otherwise.</summary>
    [ObservableProperty]
    public partial string? LoadErrorTitle { get; set; }

    [ObservableProperty]
    public partial string? LoadErrorDetail { get; set; }

    [ObservableProperty]
    public partial bool HasFile { get; set; }

    /// <summary>False for oversized and binary files: shown, but not editable.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowsEditorStatus))]
    public partial bool CanEdit { get; set; }

    /// <summary>Set when the file is an image the view can draw; the editor is hidden then.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsBinaryPlaceholder))]
    public partial bool IsImage { get; set; }

    /// <summary>Set for non-image binary files: shown in the hex viewer.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsBinaryPlaceholder))]
    public partial bool IsBinary { get; set; }

    /// <summary>True when the centre shows the hex viewer instead of the editor or an image.</summary>
    public bool IsBinaryPlaceholder => IsBinary && !IsImage && !IsMedia;

    /// <summary>Set when the file is audio or video the media player can play.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsBinaryPlaceholder))]
    public partial bool IsMedia { get; set; }

    private static readonly HashSet<string> MediaExtensions =
    [
        with(StringComparer.OrdinalIgnoreCase),
        ".mp3", ".wav", ".flac", ".m4a", ".aac", ".ogg", ".wma", ".opus",
        ".mp4", ".mkv", ".avi", ".mov", ".webm", ".m4v", ".wmv",
    ];

    public static bool IsMediaPath(string path) => MediaExtensions.Contains(Path.GetExtension(path));

    private static readonly HashSet<string> ImageExtensions =
    [
with(StringComparer.OrdinalIgnoreCase),         ".png", ".jpg", ".jpeg", ".gif", ".bmp", ".ico", ".webp", ".tif", ".tiff", ".svg",
    ];

    /// <summary>Extensions that are never text; skipped without reading the file.</summary>
    private static readonly HashSet<string> BinaryExtensions =
    [
        with(StringComparer.OrdinalIgnoreCase),
        ".exe", ".dll", ".pdb", ".zip", ".7z", ".rar", ".gz", ".tar", ".pdf", ".docx", ".xlsx", ".pptx",
        ".mp3", ".wav", ".flac", ".mp4", ".mkv", ".avi", ".mov", ".webm", ".ttf", ".otf", ".woff", ".woff2",
        ".msix", ".nupkg", ".bin", ".dat", ".db", ".sqlite", ".pfx", ".snk", ".obj", ".lib", ".pri",
    ];

    public static bool IsImagePath(string path) => ImageExtensions.Contains(Path.GetExtension(path));

    /// <summary>
    /// Whether this tab is still the replaceable preview. The workspace clears it the
    /// moment the file is claimed by an edit, a save, or a double-click on the header.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TabState))]
    public partial bool IsPreview { get; set; } = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TabState))]
    public partial bool IsDirty { get; set; }

    /// <summary>The file's working-tree state in git, or null when clean, untracked-by-nothing or outside a repository.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(GitBadge))]
    public partial GitChangeKind? GitStatus { get; set; }

    /// <summary>The one-letter decoration VS Code shows on a tab: M modified, U untracked, A added, D deleted, R renamed, ! conflict.</summary>
    public string GitBadge => GitStatus switch
    {
        GitChangeKind.Modified => "M",
        GitChangeKind.Untracked => "U",
        GitChangeKind.Added => "A",
        GitChangeKind.Deleted => "D",
        GitChangeKind.Renamed or GitChangeKind.Copied => "R",
        GitChangeKind.Conflicted => "!",
        _ => "",
    };

    /// <summary>Which tab icon fits: preview, untitled new file, edited, or saved.</summary>
    public string TabState => IsPreview ? "preview" : FilePath is null ? "new" : IsDirty ? "edited" : "saved";

    /// <summary>The text the view loaded into the editor; updated by the view on change.</summary>
    public string? LoadedText { get; private set; }

    /// <summary>
    /// Reads the editor's current content. When set, a save takes its text from here, so a
    /// save that the view did not trigger itself (close-time "Save all") never writes a
    /// stale <see cref="LoadedText"/>.
    /// </summary>
    public Func<string>? CurrentText { get; set; }

    /// <summary>How the file on disk is encoded and ended, restored on save so opening and saving does not rewrite it.</summary>
    private TextFileFormat _format = TextFileFormat.Default;

    /// <summary>The file's write time and size when it was loaded or last saved; a different pair on disk means someone else changed it.</summary>
    private (DateTime WriteUtc, long Length)? _diskStamp;

    /// <summary>Set after a save was refused for an on-disk change; the next save is the user confirming the overwrite.</summary>
    private bool _overwriteArmed;

    /// <summary>The encoding for the status bar, e.g. "UTF-8", "UTF-8 with BOM", "UTF-16 LE".</summary>
    public string EncodingLabel => _format.Encoding.CodePage switch
    {
        65001 => _format.HasBom ? "UTF-8 with BOM" : "UTF-8",
        1200 => "UTF-16 LE",
        1201 => "UTF-16 BE",
        12000 => "UTF-32 LE",
        12001 => "UTF-32 BE",
        _ => _format.Encoding.EncodingName,
    };

    /// <summary>The line ending for the status bar.</summary>
    public string LineEndingLabel => _format.LineEnding switch
    {
        "\r\n" => "CRLF",
        "\n" => "LF",
        _ => "CR",
    };

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SelectionSummary))]
    [NotifyPropertyChangedFor(nameof(EditorStatusText))]
    [NotifyPropertyChangedFor(nameof(ShowsEditorStatus))]
    public partial int CursorLine { get; set; } = 1;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SelectionSummary))]
    [NotifyPropertyChangedFor(nameof(EditorStatusText))]
    public partial int CursorColumn { get; set; } = 1;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SelectionSummary))]
    [NotifyPropertyChangedFor(nameof(EditorStatusText))]
    public partial int SelectionLength { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(WordCountText))]
    [NotifyPropertyChangedFor(nameof(EditorStatusText))]
    [NotifyPropertyChangedFor(nameof(ShowsEditorStatus))]
    public partial int WordCount { get; set; }

    /// <summary>False while another centre tab is in front, so the bar reflects the live tab.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowsEditorStatus))]
    public partial bool IsTabActive { get; set; }

    /// <summary>True while the tab shows a rendered Markdown or CSV view instead of the source text.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowsEditorStatus))]
    public partial bool IsRendered { get; set; }

    /// <summary>True only while the editor tab is in front and showing an editable file as text (no caret in a preview).</summary>
    public bool ShowsEditorStatus => HasFile && CanEdit && IsTabActive && !IsRendered;

    /// <summary>Cursor position, with the selection length appended while text is selected.</summary>
    public string SelectionSummary => SelectionLength > 0
        ? $"Ln {CursorLine}, Col {CursorColumn} ({SelectionLength} selected)"
        : $"Ln {CursorLine}, Col {CursorColumn}";

    public string WordCountText => $"{WordCount:N0} words";

    /// <summary>Position and word count as one string, so no separator is ever drawn alone.</summary>
    public string EditorStatusText => $"{SelectionSummary} · {WordCountText}";

    /// <summary>The view calls this on every editor selection or cursor move.</summary>
    public void UpdateCursorPosition(int line, int column, int selectionLength)
    {
        CursorLine = line;
        CursorColumn = column;
        SelectionLength = selectionLength;
    }

    public void SetWordCount(int count) => WordCount = count;

    /// <summary>Clears per-file state on load, so the bar never shows the previous file's numbers.</summary>
    private void ResetEditorStatus(string? textForWordCount)
    {
        CursorLine = 1;
        CursorColumn = 1;
        SelectionLength = 0;
        WordCount = CountWords(textForWordCount);
    }

    /// <summary>Closes the buffer: called when the editor tab is closed.</summary>
    public void Close()
    {
        FilePath = null;
        FileName = null;
        Message = null;
        LoadErrorTitle = null;
        LoadErrorDetail = null;
        IsDirty = false;
        IsPreview = true;
        HasFile = false;
        CanEdit = false;
        IsImage = false;
        IsMedia = false;
        IsBinary = false;
        IsRendered = false;
        LoadedText = null;
        IsTabActive = false;
        CurrentText = null;
        ResetFileState();
        ResetEditorStatus(null);
    }

    private void ResetFileState()
    {
        _format = TextFileFormat.Default;
        _diskStamp = null;
        _overwriteArmed = false;
        OnPropertyChanged(nameof(EncodingLabel));
        OnPropertyChanged(nameof(LineEndingLabel));
    }

    /// <summary>Whitespace transitions, no allocations: cheap enough to run debounced per keystroke.</summary>
    public static int CountWords(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return 0;
        }

        var count = 0;
        var inWord = false;

        for (var i = 0; i < text.Length; i++)
        {
            if (char.IsWhiteSpace(text[i]))
            {
                inWord = false;
            }
            else if (!inWord)
            {
                inWord = true;
                count++;
            }
        }

        return count;
    }

    public async Task LoadAsync(string path)
    {
        FilePath = path;
        FileName = Path.GetFileName(path);
        Message = null;
        LoadErrorTitle = null;
        LoadErrorDetail = null;
        IsDirty = false;
        LoadedText = null;
        IsImage = false;
        IsMedia = false;
        IsBinary = false;
        ResetFileState();
        ResetEditorStatus(null);

        try
        {
            var info = new FileInfo(path);

            if (!info.Exists)
            {
                LoadErrorTitle = "File not found";
                LoadErrorDetail = "It may have been moved, renamed or deleted.";
                HasFile = false;
                return;
            }

            // Images are drawn by the view whatever their size; the edit guard is for text.
            if (IsImagePath(path))
            {
                HasFile = true;
                CanEdit = false;
                IsImage = true;
                IsBinary = true;
                return;
            }

            if (IsMediaPath(path))
            {
                HasFile = true;
                CanEdit = false;
                IsMedia = true;
                IsBinary = true;
                return;
            }

            if (BinaryExtensions.Contains(Path.GetExtension(path)))
            {
                Message = null; // the hex viewer shows the file; it carries its own size line
                HasFile = true;
                CanEdit = false;
                IsBinary = true;
                return;
            }

            // A binary with an unknown extension is told apart by its first few KB, so a large
            // one opens in the hex viewer at once instead of being read and decoded whole
            // (or refused as too large to edit).
            if (await SniffBinaryAsync(path))
            {
                Message = null;
                HasFile = true;
                CanEdit = false;
                IsBinary = true;
                return;
            }

            if (info.Length > MaxEditBytes)
            {
                LoadErrorTitle = "File is too large";
                LoadErrorDetail = $"This file is {info.Length / 1024 / 1024} MB; files over {MaxEditBytes / 1024 / 1024} MB can't be opened in the editor.";
                HasFile = true;
                CanEdit = false;
                return;
            }

            // Async read: a multi-MB file (or a cold, AV-scanned one) must not freeze
            // the UI thread on every tree or search-result click. The stamp is taken
            // before the read, so a change that lands mid-read is caught on the next save.
            var stamp = (info.LastWriteTimeUtc, info.Length);
            var bytes = await File.ReadAllBytesAsync(path);
            // Decoding and the word count both walk the whole file: do them off the UI thread.
            var (text, format, words) = await Task.Run(() =>
            {
                var (decoded, detected) = TextFileCodec.Decode(bytes);
                return (decoded, detected, CountWords(decoded));
            });

            if (LooksBinary(text))
            {
                Message = null; // the hex viewer shows the file; it carries its own size line
                HasFile = true;
                CanEdit = false;
                IsBinary = true;
                return;
            }

            LoadedText = text;
            _format = format;
            _diskStamp = stamp;
            OnPropertyChanged(nameof(EncodingLabel));
            OnPropertyChanged(nameof(LineEndingLabel));
            HasFile = true;
            CanEdit = true;
            WordCount = words;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // ERROR_SHARING_VIOLATION (32) and ERROR_LOCK_VIOLATION (33)
            if (ex is IOException && (ex.HResult & 0xFFFF) is 32 or 33)
            {
                LoadErrorTitle = "File is locked";
                LoadErrorDetail = "Another program is using this file. Close it there and try again.";
            }
            else if (ex is UnauthorizedAccessException)
            {
                LoadErrorTitle = "Access denied";
                LoadErrorDetail = "You don't have permission to open this file.";
            }
            else
            {
                LoadErrorTitle = "Couldn't open file";
                LoadErrorDetail = ex.Message;
            }

            HasFile = false;
        }
    }

    /// <summary>The view calls this on every editor keystroke.</summary>
    public void MarkDirty() => IsDirty = true;

    /// <summary>The view calls this with the current editor content.</summary>
    public void SetText(string text)
    {
        LoadedText = text;
        IsDirty = true;
    }

    /// <summary>Read an external update without disturbing an edited buffer.</summary>
    public async Task<bool> RefreshFromDiskAsync()
    {
        if (IsDirty || !CanEdit || FilePath is not { } path)
        {
            return false;
        }

        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length > MaxEditBytes)
            {
                return false;
            }

            var stamp = (info.LastWriteTimeUtc, info.Length);
            var bytes = await File.ReadAllBytesAsync(path);
            var (text, format) = await Task.Run(() => TextFileCodec.Decode(bytes));
            var after = new FileInfo(path);
            if (IsDirty || FilePath != path || !after.Exists ||
                (after.LastWriteTimeUtc, after.Length) != stamp || LooksBinary(text))
            {
                return false;
            }

            LoadedText = text;
            _format = format;
            _diskStamp = stamp;
            _overwriteArmed = false;
            Message = null;
            WordCount = CountWords(text);
            OnPropertyChanged(nameof(EncodingLabel));
            OnPropertyChanged(nameof(LineEndingLabel));
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false; // A writer may still hold the file; the next check retries.
        }
    }

    /// <summary>
    /// Writes the buffer back in the encoding and line ending it was read in. Refuses once
    /// when the file changed on disk since it was opened (an agent or another editor wrote
    /// to it): the message says so, and saving again overwrites. True when the file was
    /// written.
    /// </summary>
    public event EventHandler? Saved;

    public async Task<bool> SaveAsync()
    {
        if (CurrentText is { } provider && FilePath is not null && CanEdit)
        {
            LoadedText = provider();
        }

        if (FilePath is not { } path || LoadedText is not { } text || !CanEdit)
        {
            return false;
        }

        try
        {
            if (!_overwriteArmed && ChangedOnDisk(path))
            {
                _overwriteArmed = true;
                Message = "This file changed on disk since you opened it. Save again to overwrite it with your version.";
                return false;
            }

            var format = _format;
            var bytes = TextFileCodec.Encode(text, ref format);
            _format = format;

            await Task.Run(() => WriteAtomically(path, bytes));
            var written = new FileInfo(path);
            _diskStamp = (written.LastWriteTimeUtc, written.Length);
            _overwriteArmed = false;

            IsDirty = false;
            OnPropertyChanged(nameof(EncodingLabel));
            Saved?.Invoke(this, EventArgs.Empty);

            // Stays silent on success: the tab glyph already shows saved state, and a
            // banner over the text was noise after every save. Only failures speak.
            Message = null;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Message = $"Save failed: {ex.Message}";
            return false;
        }
    }

    /// <summary>True when the file exists on disk and its write time or size differs from what was loaded or saved.</summary>
    public bool ChangedOnDisk()
    {
        return FilePath is { } path && ChangedOnDisk(path);
    }

    /// <summary>True when the file was loaded from disk but no longer exists on disk.</summary>
    public bool DeletedOnDisk()
    {
        return FilePath is { } path && _diskStamp is not null && !File.Exists(path);
    }

    private bool ChangedOnDisk(string path)
    {
        if (_diskStamp is not { } stamp)
        {
            return false;
        }

        var now = new FileInfo(path);
        return now.Exists && (now.LastWriteTimeUtc != stamp.WriteUtc || now.Length != stamp.Length);
    }

    /// <summary>
    /// Temp file plus replace, so a crash or a full disk mid-write leaves the old file
    /// intact instead of a truncated one. A symlinked file, or one another process holds
    /// open without share-delete, is written in place instead.
    /// </summary>
    private static void WriteAtomically(string path, byte[] bytes)
    {
        var existing = new FileInfo(path);
        if (existing.Exists && existing.LinkTarget is not null)
        {
            File.WriteAllBytes(path, bytes);
            return;
        }

        var temp = Path.Combine(Path.GetDirectoryName(path)!, $".{Path.GetFileName(path)}.{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllBytes(temp, bytes);
            if (existing.Exists)
            {
                File.Replace(temp, path, destinationBackupFileName: null);
            }
            else
            {
                File.Move(temp, path);
            }
        }
        catch (IOException) when (existing.Exists)
        {
            TryDelete(temp);
            File.WriteAllBytes(path, bytes);
        }
        catch
        {
            TryDelete(temp);
            throw;
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A stray temp file is harmless.
        }
    }

    /// <summary>A NUL byte in the first chunk is the usual heuristic for "not text".</summary>
    /// <summary>Decodes only the head of the file and applies the same test the full load does.</summary>
    private static async Task<bool> SniffBinaryAsync(string path)
    {
        var head = new byte[8192];
        int read;
        await using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 4096, useAsync: true))
        {
            read = await stream.ReadAtLeastAsync(head, head.Length, throwOnEndOfStream: false);
        }

        if (read == 0)
        {
            return false;
        }

        var (text, _) = TextFileCodec.Decode(head.AsSpan(0, read));
        return LooksBinary(text);
    }

    private static bool LooksBinary(string text)
    {
        var limit = Math.Min(text.Length, 8000);

        for (var i = 0; i < limit; i++)
        {
            if (text[i] == '\0')
            {
                return true;
            }
        }

        return false;
    }
}
