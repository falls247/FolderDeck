using FolderDeck.Core.Infrastructure;
using FolderDeck.Core.Paths;

namespace FolderDeck.Core.Listing;

/// <summary>
/// The folded text (<see cref="ContentMatch.Fold"/>) of the documents read by the search of the
/// contents, so that searching again with other words, or the same folder again, does not read the
/// files again. A file is known by its path, size and last write time (a changed file is read
/// again). The least recently used texts are dropped beyond <see cref="MaxChars"/> characters in
/// all. A file that gave no text is remembered as empty. Thread-safe.
/// </summary>
public sealed class ContentTextCache
{
    /// <summary>Characters kept in all (two bytes each).</summary>
    public const long MaxChars = 32L * 1024 * 1024;

    private readonly object _gate = new();
    private readonly Dictionary<string, LinkedListNode<Item>> _items = new(PathTools.Comparer);
    private readonly LinkedList<Item> _order = new(); // most recently used first
    private readonly long _maxChars;
    private long _chars;

    public ContentTextCache(long maxChars = MaxChars) => _maxChars = Math.Max(0, maxChars);

    /// <summary>Texts held now.</summary>
    public int Count
    {
        get
        {
            lock (_gate)
            {
                return _items.Count;
            }
        }
    }

    /// <summary>
    /// The folded text of <paramref name="entry"/>: the remembered one when the file did not change,
    /// otherwise <paramref name="read"/> (null = no text) folded and remembered.
    /// </summary>
    public string GetOrRead(in FsEntry entry, Func<string, CancellationToken, string?> read, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            if (_items.TryGetValue(entry.FullPath, out var node))
            {
                if (node.Value.Length == entry.Length && node.Value.Modified == entry.LastWriteTimeUtc)
                {
                    _order.Remove(node);
                    _order.AddFirst(node);
                    return node.Value.Text;
                }

                Drop(node);
            }
        }

        string text = ContentMatch.Fold(read(entry.FullPath, cancellationToken) ?? string.Empty);
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            if (_items.TryGetValue(entry.FullPath, out var other))
            {
                Drop(other); // read at the same time by another search
            }

            if (text.Length <= _maxChars)
            {
                _items[entry.FullPath] = _order.AddFirst(new Item(entry.FullPath, entry.Length, entry.LastWriteTimeUtc, text));
                _chars += text.Length;
                while (_chars > _maxChars && _order.Last is { } oldest)
                {
                    Drop(oldest);
                }
            }
        }

        return text;
    }

    private void Drop(LinkedListNode<Item> node)
    {
        _order.Remove(node);
        _items.Remove(node.Value.Path);
        _chars -= node.Value.Text.Length;
    }

    private sealed record Item(string Path, long Length, DateTime Modified, string Text);
}
