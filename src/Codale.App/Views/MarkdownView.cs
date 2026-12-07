using Codale.App.Themes;
using Codale.App.ViewModels;
using Codale.Core.Markdown;

using Microsoft.UI.Dispatching;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Shapes;

using Windows.Foundation;
using Windows.Storage.Streams;
using Windows.UI;

namespace Codale.App.Views;

/// <summary>
/// Renders markdown text as real blocks - headings, paragraphs, lists, fenced code,
/// quotes, rules - instead of the raw source. A StackPanel subclass because block
/// layout (a code fence's background, a quote's bar, hanging-indent list rows) cannot
/// live in one TextBlock's inlines; the parser lives in Codale.Core and is tested
/// there. Style colours resolve from the theme resources with fixed fallbacks, the
/// same "picked medium for both themes" trade CodeText's palette makes, and the view
/// rebuilds on theme change.
/// </summary>
public sealed class MarkdownView : StackPanel
{
    private static readonly FontFamily CodeFont = new("Cascadia Mono, Consolas");

    /// <summary>Document style: Windows 11's reading face for body text, its display cut for headings.</summary>
    private static readonly FontFamily DocumentFont = new("Segoe UI Variable Text, Segoe UI");

    private static readonly FontFamily DocumentHeadingFont = new("Segoe UI Variable Display, Segoe UI");

    /// <summary>Largest accepted data: URI payload, base64 characters; a screenshot fits,
    /// a paste that would wedge the stream does not.</summary>

    /// <summary>While a reply streams, deltas land many times a second; this debounces
    /// the rebuild so each frame parses at most once.</summary>
    private readonly DispatcherQueueTimer _debounce;

    public MarkdownView()
    {
        Spacing = 0;
        _debounce = DispatcherQueue.GetForCurrentThread().CreateTimer();
        _debounce.Interval = TimeSpan.FromMilliseconds(60);
        _debounce.Tick += (_, _) =>
        {
            _debounce.Stop();
            Rebuild();
        };
        ActualThemeChanged += (_, _) =>
        {
            _markdownStale = true;
            if (IsLoaded) Rebuild();
        };

        // A non-virtualized transcript accumulates hundreds of these over a session;
        // an offscreen or unloaded view must not keep a timer ticking (or rebuild at all).
        Loaded += (_, _) =>
        {
            Core.Syntax.SyntaxService.Store.Changed += OnGrammarsChanged;
            if (_markdownStale)
            {
                Rebuild();
            }
        };
        Unloaded += (_, _) =>
        {
            _debounce.Stop();
            Core.Syntax.SyntaxService.Store.Changed -= OnGrammarsChanged;
            // Recycled transcript rows must release native text and decoded images.
            Children.Clear();
            _images.Clear();
            _imagesInUse.Clear();
            _markdownStale = true;
        };
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        // A recycled row must have its real height on its first measure. Waiting for
        // Loaded first measures an empty row, then moves the viewport when text appears.
        if (!IsLoaded && _markdownStale) Rebuild();
        return base.MeasureOverride(availableSize);
    }

    /// <summary>A grammar was installed or replaced: fences may now colour differently.</summary>
    private void OnGrammarsChanged() => DispatcherQueue.TryEnqueue(() =>
    {
        _markdownStale = true;
        if (IsLoaded)
        {
            Rebuild();
        }
    });

    public static readonly DependencyProperty MarkdownProperty = DependencyProperty.Register(
        nameof(Markdown),
        typeof(string),
        typeof(MarkdownView),
        new PropertyMetadata(null, OnMarkdownChanged));

    /// <summary>The markdown source to render; null or empty renders nothing.</summary>
    public string? Markdown
    {
        get => (string?)GetValue(MarkdownProperty);
        set => SetValue(MarkdownProperty, value);
    }

    public static readonly DependencyProperty BaseFontSizeProperty = DependencyProperty.Register(
        nameof(BaseFontSize),
        typeof(double),
        typeof(MarkdownView),
        new PropertyMetadata(12.5, OnMarkdownChanged));

    /// <summary>Body text size; headings scale off this.</summary>
    public double BaseFontSize
    {
        get => (double)GetValue(BaseFontSizeProperty);
        set => SetValue(BaseFontSizeProperty, value);
    }

    public static readonly DependencyProperty BasePathProperty = DependencyProperty.Register(
        nameof(BasePath),
        typeof(string),
        typeof(MarkdownView),
        new PropertyMetadata(null, OnMarkdownChanged));

    /// <summary>The folder relative image paths resolve against; null leaves them unresolved.</summary>
    public string? BasePath
    {
        get => (string?)GetValue(BasePathProperty);
        set => SetValue(BasePathProperty, value);
    }

    public static readonly DependencyProperty DocumentStyleProperty = DependencyProperty.Register(
        nameof(DocumentStyle),
        typeof(bool),
        typeof(MarkdownView),
        new PropertyMetadata(false, OnMarkdownChanged));

    /// <summary>
    /// Renders as a document rather than a chat reply: a reading font, neutral headings with
    /// rules under the top two levels, paragraph spacing and roomier code blocks. Chat keeps
    /// the compact, colour-coded look; the editor's Preview turns this on.
    /// </summary>
    public bool DocumentStyle
    {
        get => (bool)GetValue(DocumentStyleProperty);
        set => SetValue(DocumentStyleProperty, value);
    }

    /// <summary>Space between document blocks, scaled with the text.</summary>
    private double BlockGap(double size) => DocumentStyle ? Math.Round(size * 0.9) : 2;

    /// <summary>
    /// The host shows its own menu on right-click (e.g. the plan tab's annotations), so
    /// selectable text drops its built-in Copy flyout, which would open over it.
    /// </summary>
    public bool HostOwnsTextMenu { get; set; }

    /// <summary>Selectable text, minus the built-in flyout when the host owns the menu.</summary>
    private void Selectable(TextBlock text)
    {
        text.IsTextSelectionEnabled = true;
        if (HostOwnsTextMenu)
        {
            text.ContextFlyout = null;
            text.SelectionFlyout = null;
        }
        else
        {
            var menu = new MenuFlyout();
            menu.Items.Add(CreateCopyMarkdownItem());
            ChatSelectionAnnotation.AddTo(menu, text, () => text.SelectedText);
            text.ContextFlyout = menu;
            var selectionMenu = new MenuFlyout();
            selectionMenu.Items.Add(CreateCopyMarkdownItem());
            ChatSelectionAnnotation.AddTo(selectionMenu, text, () => text.SelectedText);
            text.SelectionFlyout = selectionMenu;
        }
    }

    internal void CopyMarkdown()
    {
        var data = new Windows.ApplicationModel.DataTransfer.DataPackage();
        data.SetText(Markdown ?? "");
        Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(data);
    }

    internal MenuFlyoutItem CreateCopyMarkdownItem()
    {
        var item = new MenuFlyoutItem { Text = "Copy", Icon = new FontIcon { Glyph = "\uE8C8" } };
        item.Click += (_, _) => CopyMarkdown();
        return item;
    }

    private static void OnMarkdownChanged(DependencyObject sender, DependencyPropertyChangedEventArgs e)
    {
        if (sender is MarkdownView view)
        {
            // Restart rather than render: deltas arriving in a burst pay for one parse.
            view._markdownStale = true;
            view._debounce.Stop();

            if (view.IsLoaded)
            {
                view._debounce.Start();
            }
        }
    }

    /// <summary>Text or theme changed while the view was not loaded; rebuilt on Loaded.</summary>
    private bool _markdownStale;

    /// <summary>
    /// Bitmaps the last rebuild drew, by source key. A streaming reply rebuilds every few
    /// frames; without this each rebuild re-decoded every data: URI (megabytes of base64)
    /// and re-read every file image on the UI thread. Only keys still referenced survive.
    /// </summary>
    private Dictionary<string, BitmapImage> _images = [];

    private Dictionary<string, BitmapImage> _imagesInUse = [];

    /// <summary>Sources that failed to decode: they stay alt-text links on later rebuilds.</summary>
    private readonly HashSet<string> _failedImages = [];

    private void Rebuild()
    {
        _markdownStale = false;
        Children.Clear();
        _imagesInUse = [];

        if (!HostOwnsTextMenu && ContextFlyout is null)
        {
            var menu = new MenuFlyout();
            menu.Items.Add(CreateCopyMarkdownItem());
            ContextFlyout = menu;
        }

        if (!string.IsNullOrEmpty(Markdown))
        {
            var changes = _revision is { } revision ? PlanDiff.Compute(revision.PreviousMarkdown, Markdown) : null;
            RenderBlocks(Children, MarkdownParser.Parse(Markdown), BaseFontSize, topBlock: true, changes);
        }

        _images = _imagesInUse;
    }

    private void RenderBlocks(
        UIElementCollection into,
        IReadOnlyList<MarkdownBlock> blocks,
        double size,
        bool topBlock,
        IReadOnlyDictionary<int, PlanBlockChange>? changes = null)
    {
        for (var index = 0; index < blocks.Count; index++)
        {
            var block = blocks[index];
            var first = into.Count;

            switch (block)
            {
                case MarkdownBlock.Heading heading:
                    into.Add(Heading(heading, size, topBlock));
                    break;

                case MarkdownBlock.Paragraph paragraph:
                    AddWithImages(into, paragraph.Content, content => Prose(content, size, (0, 0, 0, (int)BlockGap(size))));
                    break;

                case MarkdownBlock.ListItem item:
                    {
                        var row = ListRow(item, size);
                        if (DocumentStyle && (index + 1 >= blocks.Count || blocks[index + 1] is not MarkdownBlock.ListItem))
                        {
                            var m = row.Margin;
                            row.Margin = new Thickness(m.Left, m.Top, m.Right, BlockGap(size));
                        }

                        into.Add(row);
                        break;
                    }

                case MarkdownBlock.CodeBlock code:
                    into.Add(CodeFence(code, size));
                    break;

                case MarkdownBlock.Quote quote:
                    into.Add(Quoted(quote, size));
                    break;

                case MarkdownBlock.Table table:
                    into.Add(TableGrid(table, size));
                    break;

                case MarkdownBlock.ThematicBreak:
                    into.Add(new Rectangle
                    {
                        Height = 1,
                        Margin = DocumentStyle ? new Thickness(0, size * 0.6, 0, size * 1.4) : new Thickness(2, 3, 2, 3),
                        Fill = ThemeBrush("DividerStrokeColorDefaultBrush", 0x50, 0x55, 0x60),
                    });
                    break;
            }

            if (changes is not null && changes.TryGetValue(index, out var change) && into.Count > first)
            {
                var rendered = new List<UIElement>();
                for (var k = first; k < into.Count; k++)
                {
                    rendered.Add(into[k]);
                }

                while (into.Count > first)
                {
                    into.RemoveAt(into.Count - 1);
                }

                into.Add(ChangeMarker(rendered, change));
            }

            topBlock = false;
        }
    }

    private PlanRevision? _revision;

    /// <summary>
    /// Marks what this plan changed against the plan it replaced: a flag in the margin of
    /// each changed block that shows the old wording and what the reader asked on hover.
    /// Null turns the markers off.
    /// </summary>
    internal void SetRevision(PlanRevision? revision)
    {
        if (ReferenceEquals(_revision, revision))
        {
            return;
        }

        _revision = revision;
        _debounce.Stop();
        if (IsLoaded)
        {
            Rebuild();
        }
        else
        {
            _markdownStale = true;
        }
    }

    private Grid ChangeMarker(IReadOnlyList<UIElement> rendered, PlanBlockChange change)
    {
        var color = change.Kind switch
        {
            PlanChangeKind.Added => ThemeBrush("MdChangeAddedBrush", 0x6E, 0xDD, 0xC8),
            PlanChangeKind.Edited => ThemeBrush("MdChangeEditedBrush", 0xF2, 0xC0, 0x30),
            _ => ThemeBrush("MdChangeDroppedBrush", 0xE0, 0x7A, 0x7A),
        };

        var body = new StackPanel();
        foreach (var element in rendered)
        {
            body.Children.Add(element);
        }

        var marker = new Border
        {
            Width = 12,
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            Child = new Rectangle
            {
                Width = 3,
                RadiusX = 1.5,
                RadiusY = 1.5,
                Fill = color,
                HorizontalAlignment = HorizontalAlignment.Left,
            },
        };
        ToolTipService.SetToolTip(marker, ChangeTip(change));

        var grid = new Grid { Margin = new Thickness(-12, 0, 0, 0) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Grid.SetColumn(body, 1);
        grid.Children.Add(marker);
        grid.Children.Add(body);
        return grid;
    }

    private ToolTip ChangeTip(PlanBlockChange change)
    {
        var tertiary = ChatPaletteTheme.Brush("TextFillColorTertiaryBrush");
        var panel = new StackPanel { Spacing = 6, MaxWidth = 440 };

        void Add(string label, string text)
        {
            panel.Children.Add(new TextBlock { Text = label, FontSize = 11, FontWeight = FontWeights.SemiBold, Foreground = tertiary });
            panel.Children.Add(new TextBlock { Text = text, FontSize = 12.5, TextWrapping = TextWrapping.Wrap });
        }

        var asked = new List<PlanAnnotation>();
        foreach (var note in _revision?.Notes ?? [])
        {
            if (note.Quote.Length > 0 &&
                ((change.Was?.Contains(note.Quote, StringComparison.Ordinal) ?? false) ||
                 change.Removed.Any(r => r.Contains(note.Quote, StringComparison.Ordinal))))
            {
                asked.Add(note);
            }
        }

        switch (change.Kind)
        {
            case PlanChangeKind.Added:
                Add("NEW IN THIS VERSION", "This block was not in the previous plan.");
                break;

            case PlanChangeKind.Edited:
                Add("PREVIOUSLY", change.Was ?? "");
                break;

            default:
                Add("REMOVED AFTER THIS", string.Join("\n\n", change.Removed));
                break;
        }

        if (change.Kind != PlanChangeKind.DroppedAfter && change.Removed.Count > 0)
        {
            Add("ALSO REMOVED HERE", string.Join("\n\n", change.Removed));
        }

        foreach (var note in asked)
        {
            Add("YOU ASKED", note.Note);
        }

        return new ToolTip { Content = panel };
    }

    private FrameworkElement Heading(MarkdownBlock.Heading heading, double size, bool topBlock)
    {
        if (DocumentStyle)
        {
            return DocumentHeading(heading, size, topBlock);
        }

        var text = Prose(heading.Content, HeadingSize(heading.Level, size), (0, topBlock ? 0 : 8, 0, 2));
        text.FontWeight = FontWeights.Bold;
        text.Foreground = heading.Level switch
        {
            1 => ThemeBrush("MdHeading1Brush", 0x9D, 0xB8, 0xFF),
            2 => ThemeBrush("MdHeading2Brush", 0x7C, 0xC4, 0xFA),
            _ => ThemeBrush("MdHeading3Brush", 0x6E, 0xDD, 0xC8),
        };
        return text;
    }

    /// <summary>
    /// A document heading: neutral colour, a clear size ladder, more space above than
    /// below so it binds to the text it introduces, and a hairline under the top two levels.
    /// </summary>
    private FrameworkElement DocumentHeading(MarkdownBlock.Heading heading, double size, bool topBlock)
    {
        var headingSize = heading.Level switch
        {
            1 => Math.Round(size * 2.0),
            2 => Math.Round(size * 1.5),
            3 => Math.Round(size * 1.25),
            4 => Math.Round(size * 1.1),
            _ => size,
        };
        var above = topBlock ? 0 : heading.Level <= 2 ? size * 1.6 : size * 1.2;
        var text = Prose(heading.Content, headingSize, (0, 0, 0, 0));
        text.FontFamily = heading.Level <= 3 ? DocumentHeadingFont : DocumentFont;
        text.FontWeight = FontWeights.SemiBold;
        text.LineHeight = Math.Round(headingSize * 1.3);
        text.Foreground = heading.Level >= 5
            ? ThemeBrush("TextFillColorSecondaryBrush", 0xA0, 0xA6, 0xB0)
            : ThemeBrush("MdStrongBrush", 0xFF, 0xFF, 0xFF);

        if (heading.Level > 2)
        {
            text.Margin = new Thickness(0, above, 0, size * 0.5);
            return text;
        }

        return new Border
        {
            Margin = new Thickness(0, above, 0, size * 0.75),
            Padding = new Thickness(0, 0, 0, size * 0.35),
            BorderThickness = new Thickness(0, 0, 0, 1),
            BorderBrush = ThemeBrush("DividerStrokeColorDefaultBrush", 0x50, 0x55, 0x60),
            Child = text,
        };
    }

    private double HeadingSize(int level, double size) => level switch
    {
        1 => size + 5,
        2 => size + 3,
        3 => size + 1.5,
        _ => size + 0.5,
    };

    private TextBlock Prose(IReadOnlyList<MarkdownInline> content, double size, (int L, int T, int R, int B) margin)
    {
        var text = new TextBlock
        {
            FontSize = size,
            TextWrapping = TextWrapping.Wrap,
            Foreground = ThemeBrush("MdBodyBrush", 0xD4, 0xD7, 0xDF),
            Margin = new Thickness(margin.L, margin.T, margin.R, margin.B),
        };
        if (DocumentStyle)
        {
            text.FontFamily = DocumentFont;
            text.LineHeight = Math.Round(size * 1.65);
        }
        // Roomier leading for the large reading size; chat's compact size keeps its default.
        else if (size >= 15)
        {
            text.LineHeight = size * 1.55;
        }

        Selectable(text);
        FillInlines(text.Inlines, content, size);
        Highlight(text);
        return text;
    }

    private IReadOnlyList<string> _highlights = [];

    /// <summary>Passages to mark, e.g. annotated plan text; matched against each block's plain text.</summary>
    public void SetHighlights(IReadOnlyList<string> passages)
    {
        _highlights = passages;
        _debounce.Stop();
        if (IsLoaded)
        {
            Rebuild();
        }
        else
        {
            _markdownStale = true;
        }
    }

    /// <summary>A block's text as the reader sees it, which is what a quote is taken from.</summary>
    internal static string PlainText(TextBlock block) => string.Concat(block.Inlines.Select(PlainText));

    private static string PlainText(Inline inline) => inline switch
    {
        Run run => run.Text,
        Span span => string.Concat(span.Inlines.Select(PlainText)),
        _ => "",
    };

    private void Highlight(TextBlock block)
    {
        if (_highlights.Count == 0)
        {
            return;
        }

        var plain = PlainText(block);
        TextHighlighter? highlighter = null;

        foreach (var passage in _highlights)
        {
            var at = passage.Length == 0 ? -1 : plain.IndexOf(passage, StringComparison.Ordinal);
            if (at < 0)
            {
                continue;
            }

            highlighter ??= new TextHighlighter { Background = new SolidColorBrush(Color.FromArgb(0x66, 0xF2, 0xC0, 0x30)) };
            highlighter.Ranges.Add(new TextRange { StartIndex = at, Length = passage.Length });
        }

        if (highlighter is not null)
        {
            block.TextHighlighters.Add(highlighter);
        }
    }

    private Grid ListRow(MarkdownBlock.ListItem item, double size)
    {
        var numbered = item.Number > 0;
        var marker = numbered ? $"{item.Number}." : DepthMarker(item.Depth);

        // The star column gives wrapped lines a hanging indent: they return under the
        // text, not under the marker. Numbers right-align so 9. and 10. stay flush.
        var document = DocumentStyle;
        var row = new Grid
        {
            Margin = document ? new Thickness(4 + item.Depth * 22, 0, 0, Math.Round(size * 0.3)) : new Thickness(item.Depth * 14, 0, 0, 2),
            ColumnSpacing = document ? 10 : 6,
        };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var bullet = new TextBlock
        {
            Text = marker,
            FontSize = size,
            MinWidth = numbered ? 16 : 10,
            TextAlignment = numbered ? TextAlignment.Right : TextAlignment.Left,
            Foreground = ThemeBrush("MdBulletBrush", 0x8B, 0x97, 0xF8),
            FontWeight = FontWeights.SemiBold,
        };
        if (document)
        {
            // Same face and leading as the text, so the marker sits on the first line's baseline.
            bullet.FontFamily = DocumentFont;
            bullet.LineHeight = Math.Round(size * 1.65);
            bullet.MinWidth = numbered ? 20 : 12;
            bullet.FontWeight = numbered ? FontWeights.Normal : FontWeights.Bold;
            bullet.Foreground = ThemeBrush("TextFillColorSecondaryBrush", 0xA0, 0xA6, 0xB0);
            if (!numbered)
            {
                bullet.Text = item.Depth switch { 0 => "\u2022", 1 => "\u25E6", _ => "\u25AA" };
            }
        }

        Grid.SetColumn(bullet, 0);

        var content = Prose(item.Content, size, (0, 0, 0, 0));
        Grid.SetColumn(content, 1);

        row.Children.Add(bullet);
        row.Children.Add(content);
        return row;
    }

    /// <summary>• at the outer level, then alternating dash and wedge for the nesting
    /// the parser flattens to depths.</summary>
    private static string DepthMarker(int depth) => depth switch
    {
        1 => "\u2013",  // en dash
        2 => "\u25AA",  // small square
        _ => "\u2022",  // bullet
    };

    private Border CodeFence(MarkdownBlock.CodeBlock code, double size)
    {
        var light = ActualTheme == ElementTheme.Light;
        var defaultStyle = Controls.Editing.CodePalette.Theme(light)?.Defaults.FontStyle ?? Core.Syntax.SyntaxFontStyle.None;
        var text = new TextBlock
        {
            FontFamily = CodeFont,
            // Code runs a hair under the prose size, the same relation inline code has.
            FontSize = size - 0.5,
            TextWrapping = TextWrapping.Wrap,
            FontWeight = defaultStyle.HasFlag(Core.Syntax.SyntaxFontStyle.Bold) ? FontWeights.Bold : FontWeights.Normal,
            FontStyle = defaultStyle.HasFlag(Core.Syntax.SyntaxFontStyle.Italic) ? Windows.UI.Text.FontStyle.Italic : Windows.UI.Text.FontStyle.Normal,
            TextDecorations = (defaultStyle.HasFlag(Core.Syntax.SyntaxFontStyle.Underline) ? Windows.UI.Text.TextDecorations.Underline : 0)
                | (defaultStyle.HasFlag(Core.Syntax.SyntaxFontStyle.Strikethrough) ? Windows.UI.Text.TextDecorations.Strikethrough : 0),
        };
        Selectable(text);

        // A fence naming a language the catalog knows is coloured by its grammar; a shell fence with
        // no usable grammar keeps the command-row colours, and everything else stays plain so prose
        // fences ("text", "diff output") stay calm.
        var language = Core.Syntax.SyntaxService.Catalog.ByName(code.Language);
        if (language is not null && Core.Syntax.SyntaxService.Tokenizer.Supports(language.Id))
        {
            text.SetValue(CodeText.CodeProperty, code.Text);
            text.SetValue(CodeText.SyntaxProperty, CodeText.ForLanguage(language.Id));
        }
        else if (code.Language?.ToLowerInvariant() is "shell" or "sh" or "bash" or "powershell" or "pwsh" or "cmd" or "zsh")
        {
            text.SetValue(CodeText.CodeProperty, code.Text);
            text.SetValue(CodeText.SyntaxProperty, "shell");
        }
        else
        {
            text.Text = code.Text;
        }

        var copy = new Button
        {
            Content = new FontIcon { Glyph = "\uE8C8", FontSize = 12 },
            Padding = new Thickness(6),
            MinWidth = 0,
            MinHeight = 0,
            VerticalAlignment = VerticalAlignment.Top,
        };
        ToolTipService.SetToolTip(copy, "Copy code");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(copy, "Copy code");
        copy.Click += (_, _) =>
        {
            var data = new Windows.ApplicationModel.DataTransfer.DataPackage();
            data.SetText(code.Text);
            Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(data);
        };

        var content = new Grid { ColumnSpacing = 8 };
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(copy, 1);
        content.Children.Add(text);
        content.Children.Add(copy);

        text.Foreground = new SolidColorBrush(Controls.Editing.CodePalette.EditorColor("editor.foreground", ((SolidColorBrush)ThemeBrush("MdBodyBrush", 0xD4, 0xD7, 0xDF)).Color, light));
        if (DocumentStyle)
        {
            text.FontSize = Math.Round(size * 0.87 * 2) / 2;
            text.LineHeight = Math.Round(text.FontSize * 1.55);
        }

        return new Border
        {
            Background = new SolidColorBrush(Controls.Editing.CodePalette.EditorColor("editor.background", ((SolidColorBrush)ThemeBrush("SubtleFillColorSecondaryBrush", 0x2B, 0x2F, 0x38)).Color, light)),
            BorderBrush = DocumentStyle ? ThemeBrush("CardStrokeColorDefaultBrush", 0x30, 0x34, 0x3C) : null,
            BorderThickness = DocumentStyle ? new Thickness(1) : new Thickness(0),
            CornerRadius = new CornerRadius(DocumentStyle ? 6 : 4),
            Padding = DocumentStyle ? new Thickness(16, 12, 10, 12) : new Thickness(8, 6, 8, 6),
            Margin = DocumentStyle ? new Thickness(0, 2, 0, BlockGap(size)) : new Thickness(0, 2, 0, 2),
            Child = content,
        };
    }

    /// <summary>
    /// A grid of bordered cells; the header row is bold on a subtle fill. Columns size
    /// the way a browser's auto table layout does (see <see cref="TableViewport"/>).
    /// </summary>
    private Border TableGrid(MarkdownBlock.Table table, double size)
    {
        var line = ThemeBrush("DividerStrokeColorDefaultBrush", 0x50, 0x55, 0x60);
        var grid = new Grid();
        var columns = table.Alignments.Count;
        var cells = new List<TableCell>();

        for (var c = 0; c < columns; c++)
        {
            grid.ColumnDefinitions.Add(new ColumnDefinition());
        }

        void AddRow(IReadOnlyList<IReadOnlyList<MarkdownInline>> row, int index, bool header)
        {
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            for (var c = 0; c < columns; c++)
            {
                var text = Prose(row[c], size, (0, 0, 0, 0));
                text.TextAlignment = table.Alignments[c] switch
                {
                    TableAlignment.Center => TextAlignment.Center,
                    TableAlignment.Right => TextAlignment.Right,
                    _ => TextAlignment.Left,
                };

                if (header)
                {
                    text.FontWeight = FontWeights.SemiBold;
                }

                var cell = new Border
                {
                    BorderBrush = line,
                    BorderThickness = new Thickness(c == 0 ? 0 : 1, index == 0 ? 0 : 1, 0, 0),
                    Padding = new Thickness(10, 5, 10, 5),
                    Background = header
                        ? ThemeBrush("SubtleFillColorSecondaryBrush", 0x2B, 0x2F, 0x38)
                        : index % 2 == 0 ? ThemeBrush("SubtleFillColorTertiaryBrush", 0x24, 0x27, 0x2E) : null,
                    Child = text,
                };
                Grid.SetRow(cell, index);
                Grid.SetColumn(cell, c);
                grid.Children.Add(cell);
                cells.Add(new TableCell(cell, text, c, Words(row[c]), header));
            }
        }

        AddRow(table.Header, 0, header: true);

        for (var r = 0; r < table.Rows.Count; r++)
        {
            AddRow(table.Rows[r], r + 1, header: false);
        }

        return new Border
        {
            BorderBrush = line,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(4),
            Margin = DocumentStyle ? new Thickness(0, 2, 0, BlockGap(size)) : new Thickness(0, 4, 0, 6),
            HorizontalAlignment = HorizontalAlignment.Left,
            Child = new TableViewport(grid, cells, size),
        };
    }

    /// <summary>A cell and the unbreakable words its text holds, for column sizing.</summary>
    private sealed record TableCell(Border Cell, TextBlock Text, int Column, IReadOnlyList<(string Word, bool Code)> Words, bool Header);

    /// <summary>The cell's text split on whitespace; code spans keep their monospace flag.</summary>
    private static List<(string Word, bool Code)> Words(IReadOnlyList<MarkdownInline> content)
    {
        var words = new List<(string, bool)>();

        void Walk(IReadOnlyList<MarkdownInline> inlines)
        {
            foreach (var inline in inlines)
            {
                switch (inline)
                {
                    case MarkdownInline.Text text:
                        Split(text.Value, code: false);
                        break;
                    case MarkdownInline.CodeSpan code:
                        Split(code.Value, code: true);
                        break;
                    case MarkdownInline.Emphasis emphasis:
                        Walk(emphasis.Content);
                        break;
                    case MarkdownInline.Strike strike:
                        Walk(strike.Content);
                        break;
                    case MarkdownInline.Link link:
                        Walk(link.Content);
                        break;
                    case MarkdownInline.Image image:
                        Walk(image.Content);
                        break;
                }
            }
        }

        void Split(string value, bool code)
        {
            foreach (var word in value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
            {
                words.Add((word, code));
            }
        }

        Walk(content);
        return words;
    }

    /// <summary>
    /// Lays a table's columns out like CSS auto table layout. Each column has a minimum
    /// (its longest word, so words never split mid-way unless one is huge) and a
    /// preferred width (its widest cell on one line). When the preferred widths fit,
    /// columns get them; otherwise the spare room above the minimums is shared in
    /// proportion to how much each column wants, so a long-text column wraps first and
    /// a short one keeps its words whole. Below the minimums the table scrolls sideways.
    /// </summary>
    private sealed class TableViewport : Grid
    {
        private readonly Grid _table;
        private readonly IReadOnlyList<TableCell> _cells;
        private readonly double _fontSize;
        private double[]? _minimum;
        private double[]? _preferred;
        private double _lastWidth = double.NaN;

        public TableViewport(Grid table, IReadOnlyList<TableCell> cells, double fontSize)
        {
            _table = table;
            _cells = cells;
            _fontSize = fontSize;
            var scroller = new ScrollViewer
            {
                Content = table,
                HorizontalScrollMode = ScrollMode.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                VerticalScrollMode = ScrollMode.Disabled,
                VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
                ZoomMode = ZoomMode.Disabled,
            };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(scroller, "Markdown table");
            Children.Add(scroller);
        }

        private void MeasureColumns()
        {
            var count = _table.ColumnDefinitions.Count;
            var minimum = new double[count];
            var preferred = new double[count];
            var unbounded = new Size(double.PositiveInfinity, double.PositiveInfinity);

            // Long URLs and paths may break rather than force a huge column; every column
            // keeps room for a few characters so it never collapses to a sliver.
            var wordCap = _fontSize * 18;
            var floor = _fontSize * 3;
            var probe = new TextBlock { FontSize = _fontSize, TextWrapping = TextWrapping.NoWrap };

            foreach (var entry in _cells)
            {
                entry.Cell.Measure(unbounded);
                var chrome = entry.Cell.DesiredSize.Width - entry.Text.DesiredSize.Width;
                var natural = Math.Ceiling(entry.Cell.DesiredSize.Width) + 1;
                preferred[entry.Column] = Math.Max(preferred[entry.Column], natural);

                var longest = 0.0;
                foreach (var (word, code) in entry.Words.OrderByDescending(w => w.Word.Length).Take(4))
                {
                    probe.Text = word;
                    probe.FontFamily = code ? CodeFont : entry.Text.FontFamily;
                    probe.FontSize = code ? _fontSize - 0.5 : _fontSize;
                    probe.FontWeight = entry.Header ? FontWeights.SemiBold : FontWeights.Normal;
                    probe.Measure(unbounded);
                    longest = Math.Max(longest, probe.DesiredSize.Width);
                }

                var least = Math.Ceiling(Math.Max(Math.Min(longest, wordCap), floor) + chrome) + 1;
                minimum[entry.Column] = Math.Max(minimum[entry.Column], Math.Min(least, natural));
            }

            for (var c = 0; c < count; c++)
            {
                preferred[c] = Math.Max(preferred[c], minimum[c]);
            }

            _minimum = minimum;
            _preferred = preferred;
        }

        protected override Size MeasureOverride(Size availableSize)
        {
            if (_minimum is null || _preferred is null)
            {
                MeasureColumns();
            }

            var (minimum, preferred) = (_minimum!, _preferred!);
            var width = availableSize.Width;
            if (width != _lastWidth)
            {
                _lastWidth = width;
                var minimumTotal = minimum.Sum();
                var preferredTotal = preferred.Sum();
                var fraction = preferredTotal <= minimumTotal
                    ? 1
                    : Math.Clamp((width - minimumTotal) / (preferredTotal - minimumTotal), 0, 1);

                for (var c = 0; c < minimum.Length; c++)
                {
                    var column = minimum[c] + Math.Floor((preferred[c] - minimum[c]) * fraction);
                    var definition = _table.ColumnDefinitions[c];
                    if (!definition.Width.IsAbsolute || definition.Width.Value != column)
                    {
                        definition.Width = new GridLength(column);
                    }
                }
            }

            return base.MeasureOverride(availableSize);
        }
    }

    private Border Quoted(MarkdownBlock.Quote quote, double size)
    {
        var inner = new StackPanel { Opacity = DocumentStyle ? 0.72 : 0.85 };
        RenderBlocks(inner.Children, quote.Content, size, topBlock: true);
        if (DocumentStyle)
        {
            // The last paragraph's own gap would pad the bar's bottom; the quote supplies it instead.
            if (inner.Children.Count > 0 && inner.Children[^1] is FrameworkElement last)
            {
                var m = last.Margin;
                last.Margin = new Thickness(m.Left, m.Top, m.Right, 0);
            }

            return new Border
            {
                BorderThickness = new Thickness(3, 0, 0, 0),
                BorderBrush = ThemeBrush("DividerStrokeColorDefaultBrush", 0x50, 0x55, 0x60),
                Padding = new Thickness(16, 2, 0, 2),
                Margin = new Thickness(0, 0, 0, BlockGap(size)),
                Child = inner,
            };
        }

        return new Border
        {
            BorderThickness = new Thickness(2, 0, 0, 0),
            BorderBrush = ThemeBrush("AccentFillColorDefaultBrush", 0x61, 0xAF, 0xEF),
            Padding = new Thickness(8, 1, 0, 1),
            Margin = new Thickness(0, 2, 0, 2),
            Child = inner,
        };
    }

    private void FillInlines(InlineCollection into, IReadOnlyList<MarkdownInline> content, double size, bool strike = false, bool linkify = true)
    {
        foreach (var inline in content)
        {
            switch (inline)
            {
                case MarkdownInline.Text text:
                    {
                        var decorations = strike ? Windows.UI.Text.TextDecorations.Strikethrough : Windows.UI.Text.TextDecorations.None;
                        var at = 0;

                        // Bare URLs and paths the agent wrote outside backticks are clickable too.
                        foreach (var match in linkify ? LinkFinder.Find(text.Value) : [])
                        {
                            if (match.Index > at)
                            {
                                into.Add(new Run { Text = text.Value[at..match.Index], TextDecorations = decorations });
                            }

                            into.Add(MakeLink(match, match.Text, null));
                            at = match.Index + match.Length;
                        }

                        if (at < text.Value.Length)
                        {
                            into.Add(new Run { Text = text.Value[at..], TextDecorations = decorations });
                        }

                        break;
                    }

                case MarkdownInline.Emphasis emphasis:
                    {
                        var span = new Span();
                        if (emphasis.Strong)
                        {
                            span.FontWeight = DocumentStyle ? FontWeights.SemiBold : FontWeights.Bold;
                            span.Foreground = ThemeBrush("MdStrongBrush", 0xFF, 0xFF, 0xFF);
                        }
                        else
                        {
                            span.FontStyle = Windows.UI.Text.FontStyle.Italic;
                        }

                        FillInlines(span.Inlines, emphasis.Content, size, strike, linkify);
                        into.Add(span);
                        break;
                    }

                case MarkdownInline.Strike struck:
                    FillInlines(into, struck.Content, size, strike: true, linkify);
                    break;

                case MarkdownInline.CodeSpan code:
                    {
                        var run = new Run
                        {
                            Text = code.Value,
                            FontFamily = CodeFont,
                            FontSize = size - 0.5,
                            TextDecorations = strike ? Windows.UI.Text.TextDecorations.Strikethrough : Windows.UI.Text.TextDecorations.None,
                        };

                        // `src/Foo.cs:42` is how agents name a place; make it a way there.
                        if (linkify && LinkFinder.AsFileReference(code.Value) is { } reference)
                        {
                            into.Add(MakeLink(reference, null, run));
                        }
                        else
                        {
                            run.Foreground = ThemeBrush("MdCodeBrush", 0xF2, 0xC0, 0x78);
                            into.Add(run);
                        }

                        break;
                    }

                case MarkdownInline.Link link:
                    {
                        var hyperlink = new Hyperlink();
                        FillInlines(hyperlink.Inlines, link.Content, size, strike, linkify: false);

                        if (Uri.TryCreate(link.Url, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https")
                        {
                            hyperlink.NavigateUri = uri;
                        }
                        else if (MarkdownLinks.FileTarget(link.Url) is { } target)
                        {
                            hyperlink.Click += (_, _) => FileLinkClicked?.Invoke(this, target);
                        }

                        into.Add(hyperlink);
                        break;
                    }

                case MarkdownInline.Image image:
                    // A table cell, list row or heading cannot host the Image control; the
                    // alt text stays as the link it came from instead of vanishing.
                    into.Add(ImageFallbackLink(image, size));
                    break;
            }
        }
    }

    /// <summary>
    /// Prose is a TextBlock, which cannot host the Image control an image inline needs,
    /// so a paragraph that mixes words and pictures splits at every picture. One that must
    /// not load (a remote URL) falls back into the prose as linked alt text instead.
    /// </summary>
    private void AddWithImages(UIElementCollection into, IReadOnlyList<MarkdownInline> content, Func<IReadOnlyList<MarkdownInline>, TextBlock> prose)
    {
        var pending = new List<MarkdownInline>();

        void Flush()
        {
            if (pending.Count > 0)
            {
                into.Add(prose(pending));
                pending.Clear();
            }
        }

        foreach (var inline in content)
        {
            if (inline is MarkdownInline.Image image && ImageFrame(image) is { } frame)
            {
                Flush();
                into.Add(frame);
            }
            else
            {
                pending.Add(inline);
            }
        }

        Flush();
    }

    /// <summary>
    /// The Image for an ![alt](url) inline, or null when the URL should not load: remote
    /// images stay links, because agent-written markdown must not be able to make the
    /// transcript phone home. An image that fails to decode swaps to linked alt text.
    /// </summary>
    private Microsoft.UI.Xaml.Controls.Image? ImageFrame(MarkdownInline.Image image)
    {
        var isData = image.Url.StartsWith("data:", StringComparison.OrdinalIgnoreCase);

        // A data URI is its own key, checked before the costly decode; a file's key
        // carries its write time, so an edited picture redraws on the next rebuild.
        string key;
        string? path = null;
        if (isData)
        {
            key = image.Url;
        }
        else if (LocalImagePath(image.Url) is { } local)
        {
            path = local;
            key = $"{local}|{System.IO.File.GetLastWriteTimeUtc(local).Ticks}";
        }
        else
        {
            return null;
        }

        if (_failedImages.Contains(key))
        {
            return null;
        }

        var frame = new Microsoft.UI.Xaml.Controls.Image
        {
            Stretch = Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Left,
            MaxHeight = DocumentStyle ? 560 : 320,
            Margin = DocumentStyle ? new Thickness(0, 4, 0, BlockGap(BaseFontSize)) : new Thickness(0, 2, 0, 4),
        };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(frame, MarkdownLinks.InlineText(image.Content));

        if (_images.TryGetValue(key, out var cached) || _imagesInUse.TryGetValue(key, out cached))
        {
            _imagesInUse[key] = cached;
            frame.Source = cached;
            return frame;
        }

        // Frames from later rebuilds may share this bitmap, so a failure rebuilds once
        // and the source, now marked failed, draws as its linked alt text everywhere.
        void Failed()
        {
            if (_failedImages.Add(key))
            {
                _imagesInUse.Remove(key);
                _images.Remove(key);
                _markdownStale = true;
                if (IsLoaded)
                {
                    _debounce.Start();
                }
            }
        }

        if (isData)
        {
            if (MarkdownLinks.DecodeDataImage(image.Url) is not { } bytes)
            {
                _failedImages.Add(key);
                return null;
            }

            // Decode at twice the displayed height for high-DPI screens, rather than
            // retaining the full-resolution screenshot for every transcript row.
            var bitmap = new BitmapImage { DecodePixelHeight = 640 };
            _imagesInUse[key] = bitmap;
            frame.Source = bitmap;
            _ = LoadDataImageAsync(bitmap, bytes, Failed);
        }
        else
        {
            var bitmap = new BitmapImage { DecodePixelHeight = 640 };
            bitmap.ImageFailed += (_, _) => Failed();
            _imagesInUse[key] = bitmap;
            frame.Source = bitmap;
            bitmap.UriSource = new Uri(path!);
        }

        return frame;
    }

    /// <summary>
    /// Where an image URL lands on disk — an absolute or document-relative path, or a
    /// file: URI — or null when it should not render as a picture.
    /// </summary>
    private string? LocalImagePath(string url)
    {
        if (url.StartsWith("http:", StringComparison.OrdinalIgnoreCase) || url.StartsWith("https:", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        string path;
        if (url.StartsWith("file:", StringComparison.OrdinalIgnoreCase)
            && Uri.TryCreate(url, UriKind.Absolute, out var file))
        {
            path = file.LocalPath; // already unescaped
        }
        else
        {
            path = Uri.UnescapeDataString(url);
        }

        try
        {
            if (!System.IO.Path.IsPathRooted(path))
            {
                if (BasePath is not { } dir)
                {
                    return null;
                }

                path = System.IO.Path.GetFullPath(System.IO.Path.Combine(dir, path));
            }
        }
        catch (Exception)
        {
            return null;
        }

        return System.IO.File.Exists(path) ? path : null;
    }

    /// <summary>The bytes of a data:image/...;base64 URI, or null when malformed or oversized.</summary>

    /// <summary>A data URI decodes from bytes rather than a file, so the bitmap fills from a
    /// stream after the frame is placed; a corrupt payload reports through <paramref name="failed"/>.</summary>
    private static async Task LoadDataImageAsync(BitmapImage bitmap, byte[] bytes, Action failed)
    {
        try
        {
            var stream = new InMemoryRandomAccessStream();
            using (var writer = new DataWriter(stream))
            {
                writer.WriteBytes(bytes);
                await writer.StoreAsync();
                await writer.FlushAsync();
                writer.DetachStream();
            }

            stream.Seek(0);
            await bitmap.SetSourceAsync(stream);
        }
        catch (Exception)
        {
            failed();
        }
    }

    /// <summary>Where an image cannot draw — a remote URL, a nested cell, a load failure —
    /// its alt text stays on screen as the link it came from.</summary>
    private Hyperlink ImageFallbackLink(MarkdownInline.Image image, double size)
    {
        var hyperlink = new Hyperlink();
        FillInlines(hyperlink.Inlines, image.Content, size, linkify: false);

        if (Uri.TryCreate(image.Url, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https")
        {
            hyperlink.NavigateUri = uri;
        }
        else if (MarkdownLinks.FileTarget(image.Url) is { } target)
        {
            hyperlink.Click += (_, _) => FileLinkClicked?.Invoke(this, target);
        }

        return hyperlink;
    }

    /// <summary>An inline list as plain text — an image's alt line, for tools that read it.</summary>


    /// <summary>
    /// A file path or line in the transcript was clicked. Static because the view is
    /// built by a data template, far from the tab that knows how to open files; the
    /// tab filters by whether the sender sits inside it.
    /// </summary>
    public static event Action<MarkdownView, LinkMatch>? FileLinkClicked;

    /// <summary>A link for a match: a web URL navigates, a file reference asks the host to open it.</summary>
    private Hyperlink MakeLink(LinkMatch match, string? text, Run? styled)
    {
        var hyperlink = new Hyperlink();
        hyperlink.Inlines.Add(styled ?? new Run { Text = text ?? match.Text });

        if (match.Url is { } url && Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            hyperlink.NavigateUri = uri;
        }
        else if (match.Path is not null)
        {
            hyperlink.Click += (_, _) => FileLinkClicked?.Invoke(this, match);
        }

        return hyperlink;
    }


    /// <summary>Theme brushes by name where the lookup reaches them, fixed colours
    /// where it does not - the fallbacks read on dark and light alike.</summary>
    private static Brush ThemeBrush(string key, byte r, byte g, byte b)
    {
        return ChatPaletteTheme.TryGetBrush(key, out var brush) ? brush : new SolidColorBrush(Color.FromArgb(255, r, g, b));
    }
}
