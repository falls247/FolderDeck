using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using FolderDeck.Core.Listing;

namespace FolderDeck.Views;

/// <summary>
/// A text preview line in colour: <c>local:SyntaxText.Text</c> and <c>local:SyntaxText.Spans</c> on a
/// <see cref="TextBlock"/> build its runs (<see cref="SyntaxHighlight.Tokenize"/> made the spans). Without
/// spans the text is set as it is (no runs). The colours are for the preview's background, which is always
/// dark (Flyout.Bg), whatever the theme.
/// </summary>
public static class SyntaxText
{
    public static readonly DependencyProperty TextProperty = DependencyProperty.RegisterAttached(
        "Text", typeof(string), typeof(SyntaxText), new PropertyMetadata(string.Empty, OnChanged));

    public static readonly DependencyProperty SpansProperty = DependencyProperty.RegisterAttached(
        "Spans", typeof(IReadOnlyList<SyntaxSpan>), typeof(SyntaxText), new PropertyMetadata(null, OnChanged));

    public static string GetText(DependencyObject element) => (string)element.GetValue(TextProperty);

    public static void SetText(DependencyObject element, string value) => element.SetValue(TextProperty, value);

    public static IReadOnlyList<SyntaxSpan>? GetSpans(DependencyObject element) => (IReadOnlyList<SyntaxSpan>?)element.GetValue(SpansProperty);

    public static void SetSpans(DependencyObject element, IReadOnlyList<SyntaxSpan>? value) => element.SetValue(SpansProperty, value);

    private static void OnChanged(DependencyObject element, DependencyPropertyChangedEventArgs e)
    {
        if (element is TextBlock block)
        {
            Fill(block.Inlines, GetText(block) ?? string.Empty, GetSpans(block), () => block.Text = GetText(block) ?? string.Empty);
        }
    }

    /// <summary>
    /// Adds <paramref name="text"/> to <paramref name="inlines"/> as runs coloured by <paramref name="spans"/>
    /// (out-of-range spans are clipped: a line's text may change before its spans do). Without spans,
    /// <paramref name="plain"/> sets the text instead when given, else one plain run is added.
    /// </summary>
    public static void Fill(InlineCollection inlines, string text, IReadOnlyList<SyntaxSpan>? spans, Action? plain = null)
    {
        if (spans is not { Count: > 0 })
        {
            if (plain is not null)
            {
                plain();
            }
            else
            {
                inlines.Add(new Run(text));
            }

            return;
        }

        if (plain is not null)
        {
            inlines.Clear();
        }

        int at = 0;
        foreach (var span in spans)
        {
            int start = Math.Clamp(span.Start, at, text.Length);
            int end = Math.Clamp(span.Start + span.Length, start, text.Length);
            if (start > at)
            {
                inlines.Add(new Run(text[at..start]));
            }

            if (end > start)
            {
                inlines.Add(Coloured(text[start..end], span.Kind));
            }

            at = end;
        }

        if (at < text.Length)
        {
            inlines.Add(new Run(text[at..]));
        }
    }

    /// <summary>A run of <paramref name="text"/> in the colour (and weight) of <paramref name="kind"/>.</summary>
    public static Run Coloured(string text, SyntaxKind kind)
    {
        var run = new Run(text);
        if (BrushOf(kind) is { } brush)
        {
            run.Foreground = brush;
        }

        if (kind is SyntaxKind.Heading or SyntaxKind.Emphasis or SyntaxKind.Error)
        {
            run.FontWeight = FontWeights.SemiBold;
        }

        return run;
    }

    public static Brush? BrushOf(SyntaxKind kind) => kind switch
    {
        SyntaxKind.Keyword => Keyword,
        SyntaxKind.String => StringBrush,
        SyntaxKind.Number => Number,
        SyntaxKind.Comment => Comment,
        SyntaxKind.Tag => Tag,
        SyntaxKind.Attribute => Attribute,
        SyntaxKind.Key => Key,
        SyntaxKind.Heading => Heading,
        SyntaxKind.Code => Code,
        SyntaxKind.Link => Link,
        SyntaxKind.Date => Date,
        SyntaxKind.Error => Error,
        SyntaxKind.Warning => Warning,
        SyntaxKind.Inserted => Inserted,
        SyntaxKind.Deleted => Deleted,
        SyntaxKind.Meta => Meta,
        _ => null, // Plain, Emphasis: the text's own colour
    };

    private static SolidColorBrush Frozen(uint rgb)
    {
        var brush = new SolidColorBrush(Color.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb));
        brush.Freeze();
        return brush;
    }

    // on #0C0F14: each at least 4.5:1
    private static readonly SolidColorBrush Keyword = Frozen(0x6CA6E8);
    private static readonly SolidColorBrush StringBrush = Frozen(0xE0A07E);
    private static readonly SolidColorBrush Number = Frozen(0xB5CEA8);
    private static readonly SolidColorBrush Comment = Frozen(0x7FA86A);
    private static readonly SolidColorBrush Tag = Frozen(0x4EC9B0);
    private static readonly SolidColorBrush Attribute = Frozen(0xDCDCAA);
    private static readonly SolidColorBrush Key = Frozen(0x9CDCFE);
    private static readonly SolidColorBrush Heading = Frozen(0x79B8FF);
    private static readonly SolidColorBrush Code = Frozen(0xD7BA7D);
    private static readonly SolidColorBrush Link = Frozen(0x4FC1FF);
    private static readonly SolidColorBrush Date = Frozen(0x4EC9B0);
    private static readonly SolidColorBrush Error = Frozen(0xF87171);
    private static readonly SolidColorBrush Warning = Frozen(0xFBBF24);
    private static readonly SolidColorBrush Inserted = Frozen(0x6EE7A0);
    private static readonly SolidColorBrush Deleted = Frozen(0xF88E8E);
    private static readonly SolidColorBrush Meta = Frozen(0xC9A2E6);
}
