using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using FolderDeck.Core.Listing;
using Markdig;
using Markdig.Extensions.Tables;
using Markdig.Extensions.TaskLists;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;
using MdBlock = Markdig.Syntax.Block;
using MdInline = Markdig.Syntax.Inlines.Inline;
using MdTable = Markdig.Extensions.Tables.Table;
using TableCell = Markdig.Extensions.Tables.TableCell;
using TableRow = Markdig.Extensions.Tables.TableRow;
using WpfInline = System.Windows.Documents.Inline;

namespace FolderDeck.Views;

/// <summary>
/// Draws a parsed Markdown file (setting MD プレビューを有効化する) as WPF elements for the preview:
/// headings, paragraphs, emphasis, code (coloured by <see cref="SyntaxHighlight"/>), quotes, lists, task
/// lists, pipe tables, rules and pictures. Plain elements, not a FlowDocument: the preview zooms them with a
/// layout transform at a fixed wrap width (no reflow), so a zoomed page pans like a picture
/// (PreviewView.SetMarkdown). Raw HTML, maths and diagrams stay as their text. Pictures are only local
/// files that are not online-only (<see cref="LoadImage"/>): nothing is fetched from the network.
/// Colours are for the preview's background, which is always dark.
/// </summary>
public sealed class MarkdownRenderer
{
    /// <summary>Blocks drawn at most (a huge file stops there: the footer says the rest is left out).</summary>
    public const int MaxBlocks = 1500;

    /// <summary>Pictures loaded at most; the others show their alternative text.</summary>
    private const int MaxImages = 24;

    private static readonly MarkdownPipeline Pipeline = new MarkdownPipelineBuilder()
        .UsePipeTables()
        .UseTaskLists()
        .UseEmphasisExtras()
        .UseAutoLinks()
        .Build();

    private static readonly FontFamily Mono = new("Cascadia Mono, Consolas, BIZ UDGothic");

    private static readonly Brush Muted = Frozen(0xB9, 0xC3, 0xD3);
    private static readonly Brush Divider = Frozen(0xFF, 0xFF, 0xFF, 0x26);
    private static readonly Brush CodeBack = Frozen(0xFF, 0xFF, 0xFF, 0x14);
    private static readonly Brush HeaderBack = Frozen(0xFF, 0xFF, 0xFF, 0x10);

    private readonly string _folder;
    private readonly double _width;
    private readonly Func<string, Task<ImageSource?>> _loadImage;
    private int _blocks;
    private int _images;

    /// <param name="folder">The Markdown file's folder: relative picture paths start there.</param>
    /// <param name="width">The wrap width (DIP) of the text; pictures fit it, a table may go past it.</param>
    /// <param name="loadImage">Loads a local picture file (already checked to be one), or null when it cannot.</param>
    public MarkdownRenderer(string folder, double width, Func<string, Task<ImageSource?>> loadImage)
    {
        _folder = folder;
        _width = Math.Max(80, width);
        _loadImage = loadImage;
    }

    /// <summary>A Markdown file by its name (.md, .markdown): the ones the setting renders.</summary>
    public static bool IsMarkdownFile(string name) => SyntaxHighlight.LanguageOf(name) == SyntaxLanguage.Markdown;

    /// <summary>Parses on any thread (the preview parses off the UI thread).</summary>
    public static MarkdownDocument Parse(string text) => Markdown.Parse(text, Pipeline);

    /// <summary>The blocks did not all fit in <see cref="MaxBlocks"/>.</summary>
    public bool Truncated { get; private set; }

    /// <summary>The document as one panel: blocks wrap at the width; a wide table goes past it (the preview scrolls sideways).</summary>
    public FrameworkElement Render(MarkdownDocument document)
    {
        var root = new StackPanel { MinWidth = _width, HorizontalAlignment = HorizontalAlignment.Left };
        AddBlocks(root, document, _width);
        foreach (FrameworkElement block in root.Children)
        {
            // A wide table makes the root wider than _width; a block narrower than its slot is then centred
            // (Stretch acts as Center once Width/MaxWidth caps it), so the text no longer lines up with the
            // table's left edge. Left keeps it in line; the fixed width still draws full-width rules (headings, ---).
            if (block.HorizontalAlignment == HorizontalAlignment.Stretch && !double.IsInfinity(block.MaxWidth))
            {
                block.Width = block.MaxWidth;
                block.HorizontalAlignment = HorizontalAlignment.Left;
            }
        }

        return root;
    }

    private static SolidColorBrush Frozen(byte r, byte g, byte b, byte a = 0xFF)
    {
        var brush = new SolidColorBrush(Color.FromArgb(a, r, g, b));
        brush.Freeze();
        return brush;
    }

    private void AddBlocks(Panel panel, ContainerBlock container, double width)
    {
        foreach (var block in container)
        {
            if (_blocks >= MaxBlocks)
            {
                Truncated = true;
                return;
            }

            _blocks++;
            if (BlockOf(block, width) is { } element)
            {
                panel.Children.Add(element);
            }
        }
    }

    private FrameworkElement? BlockOf(MdBlock block, double width)
    {
        switch (block)
        {
            case HeadingBlock heading:
            {
                double size = heading.Level switch { 1 => 20, 2 => 17, 3 => 15, 4 => 13.5, _ => 12.5 };
                var text = Text(heading.Inline, width);
                text.FontSize = size;
                text.FontWeight = FontWeights.SemiBold;
                text.Margin = new Thickness(0, heading.Level <= 2 ? 10 : 8, 0, 4);
                if (heading.Level > 2)
                {
                    return text;
                }

                return new Border
                {
                    BorderBrush = Divider,
                    BorderThickness = new Thickness(0, 0, 0, 1),
                    Padding = new Thickness(0, 0, 0, 3),
                    Margin = new Thickness(0, 0, 0, 6),
                    MaxWidth = width,
                    Child = text,
                };
            }

            case ParagraphBlock paragraph:
            {
                var text = Text(paragraph.Inline, width);
                text.Margin = new Thickness(0, 0, 0, 8);
                return text;
            }

            case FencedCodeBlock fenced:
                return CodeOf(fenced, LanguageOfFence(fenced.Info), width);

            case HtmlBlock html:
                return CodeOf(html, SyntaxLanguage.Markup, width); // raw HTML: shown as its source, in colour

            case CodeBlock code:
                return CodeOf(code, SyntaxLanguage.None, width);

            case ThematicBreakBlock:
                return new Border { Height = 1, Background = Divider, Margin = new Thickness(0, 6, 0, 10), MaxWidth = width };

            case QuoteBlock quote:
            {
                var inner = new StackPanel();
                AddBlocks(inner, quote, width - 14);
                TextElement.SetForeground(inner, Muted);
                return new Border
                {
                    BorderBrush = Divider,
                    BorderThickness = new Thickness(3, 0, 0, 0),
                    Padding = new Thickness(10, 2, 0, 0),
                    Margin = new Thickness(0, 0, 0, 8),
                    MaxWidth = width,
                    Child = inner,
                };
            }

            case ListBlock list:
                return ListOf(list, width);

            case MdTable table:
                return TableOf(table);

            case ContainerBlock other:
            {
                var inner = new StackPanel { MaxWidth = width };
                AddBlocks(inner, other, width);
                return inner;
            }

            case LeafBlock leaf when leaf.Inline is not null:
                return Text(leaf.Inline, width);

            default:
                return null; // link reference definitions and the like: nothing to draw
        }
    }

    private FrameworkElement ListOf(ListBlock list, double width)
    {
        var grid = new Grid { MaxWidth = width, Margin = new Thickness(0, 0, 0, 6) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        int number = list.IsOrdered && int.TryParse(list.OrderedStart, out int start) ? start : 1;
        int row = 0;
        foreach (var item in list.OfType<ListItemBlock>())
        {
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            bool task = item.FirstOrDefault() is ParagraphBlock { Inline.FirstChild: TaskList };
            string marker = task ? string.Empty : list.IsOrdered ? $"{number}{list.OrderedDelimiter}" : "•";
            var bullet = new TextBlock
            {
                Text = marker,
                Foreground = SyntaxText.BrushOf(SyntaxKind.Keyword),
                Margin = new Thickness(4, 0, 6, 0),
                MinWidth = list.IsOrdered ? 18 : 10,
                TextAlignment = list.IsOrdered ? TextAlignment.Right : TextAlignment.Center,
            };
            var content = new StackPanel();
            AddBlocks(content, item, width - 30);
            if (content.Children.Count > 0 && content.Children[^1] is FrameworkElement last)
            {
                // a tight list: the last paragraph of an item does not keep the paragraph gap
                last.Margin = new Thickness(last.Margin.Left, last.Margin.Top, last.Margin.Right, Math.Min(last.Margin.Bottom, 2));
            }

            Grid.SetRow(bullet, row);
            Grid.SetRow(content, row);
            Grid.SetColumn(content, 1);
            grid.Children.Add(bullet);
            grid.Children.Add(content);
            row++;
            number++;
        }

        return grid;
    }

    private FrameworkElement TableOf(MdTable table)
    {
        var grid = new Grid();
        int columns = table.ColumnDefinitions.Count;
        foreach (var row in table.OfType<TableRow>())
        {
            columns = Math.Max(columns, row.Count);
        }

        for (int c = 0; c < columns; c++)
        {
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        }

        int r = 0;
        foreach (var row in table.OfType<TableRow>())
        {
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            int c = 0;
            foreach (var cell in row.OfType<TableCell>())
            {
                var content = new StackPanel();
                AddBlocks(content, cell, 240);
                foreach (var child in content.Children.OfType<FrameworkElement>())
                {
                    child.Margin = new Thickness(0);
                    if (child is TextBlock text)
                    {
                        text.MaxWidth = 240;
                        text.FontWeight = row.IsHeader ? FontWeights.SemiBold : text.FontWeight;
                        var alignment = c < table.ColumnDefinitions.Count ? table.ColumnDefinitions[c].Alignment : null;
                        text.TextAlignment = alignment switch
                        {
                            TableColumnAlign.Center => TextAlignment.Center,
                            TableColumnAlign.Right => TextAlignment.Right,
                            _ => TextAlignment.Left,
                        };
                    }
                }

                var border = new Border
                {
                    BorderBrush = Divider,
                    BorderThickness = new Thickness(c == 0 ? 1 : 0, r == 0 ? 1 : 0, 1, 1),
                    Padding = new Thickness(6, 2, 6, 2),
                    Background = row.IsHeader ? HeaderBack : null,
                    Child = content,
                };
                Grid.SetRow(border, r);
                Grid.SetColumn(border, Math.Clamp(cell.ColumnIndex >= 0 ? cell.ColumnIndex : c, 0, columns - 1));
                if (cell.ColumnSpan > 1)
                {
                    Grid.SetColumnSpan(border, cell.ColumnSpan);
                }

                grid.Children.Add(border);
                c++;
            }

            r++;
        }

        return new Border { Child = grid, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 0, 0, 10) };
    }

    private static SyntaxLanguage LanguageOfFence(string? info)
    {
        string name = (info ?? string.Empty).Trim().Split(' ', 2)[0].ToLowerInvariant();
        name = name switch
        {
            "csharp" or "c#" => "cs",
            "javascript" or "node" => "js",
            "typescript" => "ts",
            "python" or "py3" => "py",
            "powershell" or "pwsh" or "ps" => "ps1",
            "shell" or "console" or "shellscript" or "zsh" => "sh",
            "batch" or "dos" => "bat",
            "c++" => "cpp",
            "rust" => "rs",
            "golang" => "go",
            "kotlin" => "kt",
            "ruby" => "rb",
            "markdown" => "md",
            "jsonlines" => "jsonl",
            "docker" => "dockerfile",
            _ => name,
        };
        return name.Length == 0 ? SyntaxLanguage.None : SyntaxHighlight.LanguageOf("x." + name);
    }

    private static FrameworkElement CodeOf(LeafBlock block, SyntaxLanguage language, double width)
    {
        var text = new TextBlock { FontFamily = Mono, FontSize = 11.5, TextWrapping = TextWrapping.Wrap };
        var state = default(LexState);
        var lines = block.Lines;
        for (int i = 0; i < lines.Count; i++)
        {
            string line = lines.Lines[i].Slice.ToString().Replace("\t", "    ");
            if (i > 0)
            {
                text.Inlines.Add(new LineBreak());
            }

            var spans = language == SyntaxLanguage.None ? null : SyntaxHighlight.Tokenize(line, language, ref state);
            SyntaxText.Fill(text.Inlines, line, spans);
        }

        return new Border
        {
            Background = CodeBack,
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(8, 6, 8, 6),
            Margin = new Thickness(0, 0, 0, 8),
            MaxWidth = width,
            Child = text,
        };
    }

    private TextBlock Text(ContainerInline? inlines, double width)
    {
        var text = new TextBlock { TextWrapping = TextWrapping.Wrap, MaxWidth = width, LineHeight = 18 };
        if (inlines is not null)
        {
            AddInlines(text.Inlines, inlines, width);
        }

        return text;
    }

    private void AddInlines(InlineCollection target, ContainerInline container, double width)
    {
        foreach (var inline in container)
        {
            if (InlineOf(inline, width) is { } shown)
            {
                target.Add(shown);
            }
        }
    }

    private WpfInline? InlineOf(MdInline inline, double width)
    {
        switch (inline)
        {
            case LiteralInline literal:
                return new Run(literal.Content.ToString());

            case CodeInline code:
                return new Run(code.Content)
                {
                    FontFamily = Mono,
                    Background = CodeBack,
                    Foreground = SyntaxText.BrushOf(SyntaxKind.Code),
                };

            case TaskList task:
                return new Run(task.Checked ? "☑ " : "☐ ") { Foreground = SyntaxText.BrushOf(SyntaxKind.Keyword) };

            case LineBreakInline lineBreak:
                return lineBreak.IsHard ? new LineBreak() : new Run(" ");

            case HtmlEntityInline entity:
                return new Run(entity.Transcoded.ToString());

            case HtmlInline html:
                return new Run(html.Tag) { Foreground = Muted };

            case AutolinkInline auto:
                return new Run(auto.Url) { Foreground = SyntaxText.BrushOf(SyntaxKind.Link), TextDecorations = TextDecorations.Underline };

            case LinkInline { IsImage: true } image:
                return ImageOf(image, width);

            case LinkInline link:
            {
                var span = new Span { Foreground = SyntaxText.BrushOf(SyntaxKind.Link), TextDecorations = TextDecorations.Underline };
                AddInlines(span.Inlines, link, width);
                if (span.Inlines.Count == 0)
                {
                    span.Inlines.Add(new Run(link.Url ?? string.Empty));
                }

                return span;
            }

            case EmphasisInline emphasis:
            {
                var span = new Span();
                switch (emphasis.DelimiterChar)
                {
                    case '~' when emphasis.DelimiterCount >= 2:
                        span.TextDecorations = TextDecorations.Strikethrough;
                        break;
                    case '=':
                        span.Background = HeaderBack;
                        break;
                    case '*' or '_' when emphasis.DelimiterCount >= 2:
                        span.FontWeight = FontWeights.Bold;
                        break;
                    case '*' or '_':
                        span.FontStyle = FontStyles.Italic;
                        break;
                }

                AddInlines(span.Inlines, emphasis, width);
                return span;
            }

            case ContainerInline other:
            {
                var span = new Span();
                AddInlines(span.Inlines, other, width);
                return span;
            }

            default:
                return null;
        }
    }

    /// <summary>A picture: a local file loads in the background (the alternative text shows until then, and stays when it cannot).</summary>
    private WpfInline ImageOf(LinkInline image, double width)
    {
        string alt = string.Concat(image.Descendants<LiteralInline>().Select(l => l.Content.ToString()));
        var placeholder = new TextBlock
        {
            Text = $"[画像: {(alt.Length > 0 ? alt : image.Url)}]",
            Foreground = Muted,
            TextWrapping = TextWrapping.Wrap,
        };
        var host = new Border { Child = placeholder, MaxWidth = width };
        if (_images < MaxImages && LocalPath(image.Url) is { } path)
        {
            _images++;
            _ = ShowImageAsync(host, path, width);
        }

        return new InlineUIContainer(host) { BaselineAlignment = BaselineAlignment.Bottom };
    }

    private async Task ShowImageAsync(Border host, string path, double width)
    {
        ImageSource? source;
        try
        {
            source = await _loadImage(path);
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            return; // closed, or the picture cannot be read: the alternative text stays
        }

        if (source is not null)
        {
            host.Child = new Image
            {
                Source = source,
                Stretch = Stretch.Uniform,
                StretchDirection = StretchDirection.DownOnly,
                MaxWidth = width,
                HorizontalAlignment = HorizontalAlignment.Left,
            };
            RenderOptions.SetBitmapScalingMode(host.Child, BitmapScalingMode.HighQuality);
        }
    }

    /// <summary>
    /// The full path of a picture given by <paramref name="url"/> when it is a local file (relative to the
    /// Markdown file, absolute or file:) of a picture type; null for web addresses, data: and the rest.
    /// </summary>
    private string? LocalPath(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return null;
        }

        string path = url.Trim();
        if (Uri.TryCreate(path, UriKind.Absolute, out var uri) && !(uri.IsFile || (path.Length > 2 && path[1] == ':')))
        {
            return null; // http(s), data:, mailto:…: never fetched
        }

        try
        {
            if (uri is { IsFile: true })
            {
                path = uri.LocalPath;
            }
            else
            {
                int cut = path.IndexOfAny(['?', '#']);
                path = Uri.UnescapeDataString(cut >= 0 ? path[..cut] : path).Replace('/', '\\');
                path = Path.GetFullPath(Path.IsPathRooted(path) && !path.StartsWith('\\') ? path : Path.Combine(_folder, path.TrimStart('\\')));
            }
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or UriFormatException)
        {
            return null;
        }

        return PreviewKinds.KindOf(path) == PreviewKind.Image ? path : null;
    }
}
