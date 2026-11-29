using CommunityToolkit.Mvvm.ComponentModel;

namespace FolderDeck.ViewModels;

/// <summary>
/// A line of a text preview (<see cref="PreviewViewModel.Lines"/>). An object rather than a string:
/// the list recycles its rows, so what belongs to a line has to live on the line, and the last line
/// of an excerpt that stopped inside it is completed in place (<see cref="PreviewViewModel.ReplaceLast"/>).
/// </summary>
public sealed partial class PreviewLine(string text) : ObservableObject
{
    /// <summary>As shown: tabs expanded, control characters removed, cut at 200 characters with "…".</summary>
    [ObservableProperty]
    private string _text = text;
}
