using System.Collections;
using FolderDeck.Core.Layout;

namespace FolderDeck.ViewModels;

/// <summary>
/// One heading of a grouped list as the views draw it: <see cref="Start"/> and <see cref="Count"/>
/// are positions in the shown cards (<see cref="Count"/> is 0 while collapsed), <see cref="Total"/>
/// is the number of items of the group either way (the heading's 「(n)」).
/// </summary>
public sealed record CardGroupView(string Key, string Label, int Total, bool IsCollapsed, int Start, int Count)
{
    public string HeaderText => $"{Label} ({Total:N0})";

    public string Glyph => IsCollapsed ? "▶" : "▼";
}

/// <summary>
/// The shown cards of a grouped pane (<see cref="PaneViewModel.Cards"/>): the items of the expanded
/// groups, group after group, with the headings beside them, so that a view gets both in one
/// assignment (the items and the groups never disagree). Ungrouped panes show a plain list.
/// </summary>
public sealed class GroupedCards(IReadOnlyList<CardViewModel> items, IReadOnlyList<CardGroupView> groups) : IReadOnlyList<CardViewModel>
{
    public IReadOnlyList<CardGroupView> Groups { get; } = groups;

    public CardViewModel this[int index] => items[index];

    public int Count => items.Count;

    public IEnumerator<CardViewModel> GetEnumerator() => items.GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    /// <summary>The groups of <paramref name="items"/> for <see cref="RowMap.Build"/>: null when the list is not grouped.</summary>
    public static IReadOnlyList<GroupSpan>? SpansOf(IReadOnlyList<CardViewModel>? items) =>
        items is GroupedCards { Groups.Count: > 0 } g ? g.Groups.Select(x => new GroupSpan(x.Start, x.Count, HasHeader: true)).ToList() : null;
}
