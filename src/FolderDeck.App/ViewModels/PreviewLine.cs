using CommunityToolkit.Mvvm.ComponentModel;

namespace FolderDeck.ViewModels;

/// <summary>
/// A line of a text preview (<see cref="PreviewViewModel.Lines"/>). An object rather than a string:
/// the list recycles its rows, so what belongs to a line has to live on the line (the search's
/// match, <see cref="SetMatch"/>), and the last line of an excerpt that stopped inside it is
/// completed in place (<see cref="PreviewViewModel.ReplaceLast"/>).
/// </summary>
public sealed partial class PreviewLine(string text) : ObservableObject
{
    /// <summary>As shown: tabs expanded, control characters removed, cut at TextPreview.MaxLineChars characters with "…".</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Before), nameof(Hit), nameof(After))]
    private string _text = text;

    /// <summary>The coloured parts of <see cref="Text"/> (syntax highlighting); null: plain. Set before <see cref="Text"/> changes.</summary>
    [ObservableProperty]
    private IReadOnlyList<FolderDeck.Core.Listing.SyntaxSpan>? _spans;

    private int _matchStart = -1;
    private int _matchLength;

    /// <summary>The search in the preview found its current match on this line (shown highlighted).</summary>
    public bool HasMatch => _matchStart >= 0;

    /// <summary>Characters kept before a match far into its line (the rest of the start is "…").</summary>
    private const int KeptBeforeMatch = 8;

    /// <summary>
    /// The text before the match (all of it without one). The view does not scroll to the match
    /// sideways, so a match far into its line would be out of sight: then only the last few
    /// characters before it are shown, after "…".
    /// </summary>
    public string Before
    {
        get
        {
            if (!HasMatch)
            {
                return Text;
            }

            int start = Math.Min(_matchStart, Text.Length);
            return start <= KeptBeforeMatch * 2 ? Text[..start] : "…" + Text[(start - KeptBeforeMatch)..start];
        }
    }

    public string Hit => HasMatch ? Text.Substring(Math.Min(_matchStart, Text.Length), Math.Min(_matchLength, Text.Length - Math.Min(_matchStart, Text.Length))) : string.Empty;

    public string After => HasMatch ? Text[Math.Min(_matchStart + _matchLength, Text.Length)..] : string.Empty;

    /// <summary>Marks the current match (start and length in <see cref="Text"/>), or none with a negative start.</summary>
    public void SetMatch(int start, int length)
    {
        if (start == _matchStart && length == _matchLength)
        {
            return;
        }

        _matchStart = start < 0 ? -1 : start;
        _matchLength = start < 0 ? 0 : length;
        OnPropertyChanged(nameof(HasMatch));
        OnPropertyChanged(nameof(Before));
        OnPropertyChanged(nameof(Hit));
        OnPropertyChanged(nameof(After));
    }
}
