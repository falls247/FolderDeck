using System.Collections.ObjectModel;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using FolderDeck.Core.Listing;
using FolderDeck.Core.Text;

namespace FolderDeck.ViewModels;

/// <summary>What the preview card shows below its title.</summary>
public enum PreviewContent
{
    /// <summary>Nothing (yet): the status line says loading, empty or failed.</summary>
    None,

    /// <summary>A picture: the image itself, a shell thumbnail or an embedded cover.</summary>
    Image,

    /// <summary>The first lines of a text file, or the first paragraphs of a Word document.</summary>
    Text,

    /// <summary>The top-left cells of a workbook's first sheet.</summary>
    Table,
}

/// <summary>The preview shown next to a previewable file row of the cascade.</summary>
public sealed partial class PreviewViewModel : ObservableObject
{
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowStatus), nameof(ShowDocument), nameof(HasLines), nameof(ShowDocumentBlocks))]
    private PreviewContent _content;

    [ObservableProperty]
    private ImageSource? _image;

    /// <summary>
    /// Lines of a text file (monospace, not wrapped): the excerpt's, then the ones read on
    /// (<see cref="AppendLines"/>). Only added to, never rebuilt (the cached excerpt's own list stays as it is).
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasLines), nameof(ShowDocumentBlocks))]
    private ObservableCollection<PreviewLine>? _lines;

    /// <summary>The text file's excerpt (where reading on starts: <see cref="TextExcerpt.Continuation"/>).</summary>
    public TextExcerpt? Excerpt { get; private set; }

    /// <summary>The text is being read on past the excerpt and scrolls (CascadeController.BeginReading).</summary>
    [ObservableProperty]
    private bool _isReading;

    /// <summary>The line under the text: "（以下省略）", or how reading on goes (PreviewReading).</summary>
    [ObservableProperty]
    private string _footerText = "（以下省略）";

    /// <summary>Paragraphs of a Word document (wrapped; headings bold).</summary>
    [ObservableProperty]
    private IReadOnlyList<WordParagraph>? _paragraphs;

    [ObservableProperty]
    private SheetExcerpt? _sheet;

    /// <summary>Above a table: "sheet name（ほか N シート）".</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowCaption))]
    private string _caption = string.Empty;

    /// <summary>The file goes on past what is shown.</summary>
    [ObservableProperty]
    private bool _isTruncated;

    [ObservableProperty]
    private bool _isLoading = true;

    [ObservableProperty]
    private string _statusText = "読み込み中…";

    public PreviewViewModel(EntryRowViewModel row)
    {
        Row = row;
        Title = row.Name;
        _baseInfo = $"{Formatting.FileSize(row.Length)} · {Formatting.DateTimeText(new DateTimeOffset(DateTime.SpecifyKind(row.ModifiedUtc, DateTimeKind.Utc)))}";
        _infoText = _baseInfo;
    }

    /// <summary>Size and modified time, from the listing.</summary>
    private readonly string _baseInfo;

    public EntryRowViewModel Row { get; }

    public string Title { get; }

    /// <summary>Size · modified time, then what was learnt of the content (lines, pixels, pages, files) once read.</summary>
    [ObservableProperty]
    private string _infoText;

    /// <summary>Adds <paramref name="detail"/> (e.g. "120 行", "1920 × 1080") after the size and time; empty: just those.</summary>
    public void SetDetail(string? detail) =>
        InfoText = string.IsNullOrEmpty(detail) ? _baseInfo : $"{_baseInfo} · {detail}";

    public string ToolTipText => $"{Row.Path}\nクリックで開く";

    public bool ShowStatus => Content == PreviewContent.None;

    /// <summary>Text or table content (the footer line belongs to it).</summary>
    public bool ShowDocument => Content is PreviewContent.Text or PreviewContent.Table;

    /// <summary>A text file's lines (in their own area, which can scroll once reading on).</summary>
    public bool HasLines => Content == PreviewContent.Text && Lines is not null;

    /// <summary>A Word document's paragraphs or a sheet (laid out in the clipped document area).</summary>
    public bool ShowDocumentBlocks => ShowDocument && !HasLines;

    public bool ShowCaption => Caption.Length > 0;

    public void Show(ImageSource image)
    {
        Image = image;
        IsLoading = false;
        Content = PreviewContent.Image;
    }

    public void ShowLines(TextExcerpt text)
    {
        Excerpt = text;
        Lines = new ObservableCollection<PreviewLine>(text.Lines.Select(line => new PreviewLine(line)));
        IsTruncated = text.Truncated;
        SetDetail(text.LineCountText);
        IsLoading = false;
        Content = PreviewContent.Text;
    }

    /// <summary>Lines read on past the excerpt: added at the end.</summary>
    public void AppendLines(IEnumerable<string> lines)
    {
        if (Lines is not { } shown)
        {
            return;
        }

        foreach (string line in lines)
        {
            shown.Add(new PreviewLine(line));
        }
    }

    /// <summary>The excerpt stopped inside its last line: that line, now read whole.</summary>
    public void ReplaceLast(string line)
    {
        if (Lines is { Count: > 0 } shown)
        {
            shown[^1].Text = line;
        }
    }

    /// <summary>The info line's count while reading on: "N 行以上", and "N 行" once the whole file is read.</summary>
    public void SetLineCount(int count, bool complete) =>
        SetDetail(complete ? $"{count:N0} 行" : $"{count:N0} 行以上");

    public void ShowParagraphs(WordExcerpt document)
    {
        Paragraphs = document.Paragraphs;
        IsTruncated = document.Truncated;
        IsLoading = false;
        Content = PreviewContent.Text;
    }

    public void ShowSheet(SheetExcerpt sheet)
    {
        Sheet = sheet;
        Caption = sheet.SheetCount > 1 ? $"{sheet.SheetName}（ほか {sheet.SheetCount - 1} シート）" : sheet.SheetName;
        IsTruncated = sheet.Truncated;
        IsLoading = false;
        Content = PreviewContent.Table;
    }

    /// <summary>Still loading: an online-only picture is being downloaded for the preview (the spinner stays).</summary>
    public void ShowDownloading()
    {
        if (IsLoading)
        {
            StatusText = "ダウンロード中…";
        }
    }

    /// <summary>Nothing to show: says why (by default, that the file cannot be previewed).</summary>
    public void Fail(string? reason = null)
    {
        Image = null;
        IsLoading = false;
        StatusText = reason ?? "プレビューを表示できません";
        Content = PreviewContent.None;
    }
}
