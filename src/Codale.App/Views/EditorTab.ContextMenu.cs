using Codale.Search.Engine;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Codale.App.Views;

/// <summary>
/// The editor's right-click menu: edit commands, references and rendered preview.
/// </summary>
public sealed partial class EditorTab
{
    /// <summary>True when <paramref name="view"/> is this tab's rendered Markdown preview.</summary>
    public bool ContainsPreview(MarkdownView view) => ReferenceEquals(view, MarkdownPreview);

    private MenuFlyoutItem _copyItem = null!;
    private MenuFlyoutItem _pasteItem = null!;
    private MenuFlyoutItem _previewItem = null!;

    private MenuFlyoutItem _referencesItem = null!;

    /// <summary>Raised with the selection, or the word under the cursor, when the user asks for its usages across the project.</summary>
    public event EventHandler<ReferenceQuery>? FindReferencesRequested;

    private bool _previewing;

    public string? ProjectRoot { get; set; }

    /// <summary>The project's knowledge index: related code for ghost text completions.</summary>
    public Codale.Search.ProjectKnowledgeIndex? Knowledge { get; set; }

    private static MenuFlyoutItem Item(string text, Action click, string? accelerator = null, string? glyph = null)
    {
        var item = new MenuFlyoutItem { Text = text, KeyboardAcceleratorTextOverride = accelerator ?? string.Empty };
        if (glyph is not null)
        {
            item.Icon = new FontIcon { Glyph = glyph };
        }
        item.Click += (_, _) => click();
        return item;
    }

    private readonly MenuFlyoutSeparator _previewSeparator = new();

    private void BuildContextMenu()
    {
        _copyItem = Item("Copy", FileEditor.CopyToClipboard, "Ctrl+C", "");
        _pasteItem = Item("Paste", FileEditor.PasteFromClipboard, "Ctrl+V", "");
        _referencesItem = Item("Find References", FindReferences, null, "");
        _previewItem = Item("Preview", TogglePreview, null, "");

        // Clipboard, navigation and preview.
        var menu = new MenuFlyout();
        foreach (var item in new MenuFlyoutItemBase[]
        {
            _copyItem, _pasteItem, new MenuFlyoutSeparator(),
            _referencesItem,
            _previewSeparator,
            _previewItem,
        })
        {
            menu.Items.Add(item);
        }

        menu.Opening += (_, _) => RefreshContextMenu();
        FileEditor.ContextFlyout = menu;

        // The preview can copy the source or return to editing.
        var back = new MenuFlyout();
        back.Items.Add(MarkdownPreview.CreateCopyMarkdownItem());
        back.Items.Add(Item("Edit Markdown", TogglePreview, null, ""));
        MarkdownPreviewHost.ContextFlyout = back;
    }

    private void RefreshContextMenu()
    {
        var editable = ViewModel is { CanEdit: true };
        var hasSelection = FileEditor.HasSelection;

        _copyItem.IsEnabled = hasSelection;
        _pasteItem.IsEnabled = editable;
        _referencesItem.IsEnabled = ReferenceTarget() is not null;


        var kind = PreviewKind();
        _previewItem.Visibility = kind == PreviewTarget.None ? Visibility.Collapsed : Visibility.Visible;
        _previewSeparator.Visibility = _previewItem.Visibility;
        _previewItem.Text = kind == PreviewTarget.Browser ? "Preview in Browser" : "Preview";
    }

    private ReferenceQuery? ReferenceTarget()
    {
        var (start, end) = FileEditor.SelectionOffsets;
        return ReferenceQuery.At(ViewModel?.FilePath, FileEditor.GetText(), start, end);
    }

    private void FindReferences()
    {
        if (ReferenceTarget() is { } target)
        {
            FindReferencesRequested?.Invoke(this, target);
        }
    }

    // ------------------------------------------------------------------ preview

    private enum PreviewTarget
    {
        None,
        Markdown,
        Table,
        Browser,
    }

    private PreviewTarget PreviewKind()
    {
        return ViewModel?.FilePath is not { } path
            ? PreviewTarget.None
            : Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".md" or ".markdown" => PreviewTarget.Markdown,
            ".csv" or ".tsv" => PreviewTarget.Table,
            ".html" or ".htm" => PreviewTarget.Browser,
            _ => PreviewTarget.None,
        };
    }

    /// <summary>Markdown and CSV render inside the tab; they open rendered and switch to the source on demand.</summary>
    private bool HasRenderedView =>
        PreviewKind() is PreviewTarget.Markdown or PreviewTarget.Table && ViewModel is { HasFile: true, CanEdit: true };

    private void TogglePreview()
    {
        switch (PreviewKind())
        {
            case PreviewTarget.Markdown or PreviewTarget.Table:
                SetRendered(!_previewing);
                break;

            case PreviewTarget.Browser:
                OpenExternally();
                break;
        }
    }

    private void OnPreviewModeClick(object sender, RoutedEventArgs e) => SetRendered(true);

    private void OnEditModeClick(object sender, RoutedEventArgs e) => SetRendered(false);

    /// <summary>
    /// Shows the rendered view (Markdown document or CSV table) or the source editor. Files
    /// without a rendered view always get the editor, and the Preview/Edit switch hides.
    /// </summary>
    private void SetRendered(bool rendered, bool focusEditor = true)
    {
        var kind = PreviewKind();
        rendered &= HasRenderedView;
        var changed = rendered != _previewing;
        _previewing = rendered;

        if (rendered)
        {
            RefreshRendered();
        }
        else
        {
            CsvPreview.Clear(); // a large table is rebuilt on the next preview, not kept alive behind the editor
        }

        MarkdownPreviewHost.Visibility = rendered && kind == PreviewTarget.Markdown ? Visibility.Visible : Visibility.Collapsed;
        CsvPreview.Visibility = rendered && kind == PreviewTarget.Table ? Visibility.Visible : Visibility.Collapsed;
        FileEditor.Visibility = rendered ? Visibility.Collapsed : Visibility.Visible;
        if (ViewModel is not null)
        {
            ViewModel.IsRendered = rendered;
        }

        var available = HasRenderedView;
        ModeSwitch.Visibility = available ? Visibility.Visible : Visibility.Collapsed;
        PreviewModeButton.IsChecked = rendered;
        EditModeButton.IsChecked = !rendered;

        // The search bar sits under the switch rather than on top of it.
        HighlightBar.Margin = new Thickness(0, available ? 46 : 6, 22, 0);

        if (!rendered && changed && focusEditor)
        {
            FileEditor.Focus(FocusState.Programmatic);
        }
    }

    /// <summary>Re-renders the preview from the editor's text, after a load or an outside change.</summary>
    private void RefreshRendered()
    {
        if (!_previewing || ViewModel?.FilePath is not { } path)
        {
            return;
        }

        var text = FileEditor.GetText();
        switch (PreviewKind())
        {
            case PreviewTarget.Markdown:
                MarkdownPreview.BasePath = Path.GetDirectoryName(path);
                MarkdownPreview.Markdown = text;
                break;

            case PreviewTarget.Table:
                _ = CsvPreview.ShowAsync(text, path);
                break;
        }
    }
}
