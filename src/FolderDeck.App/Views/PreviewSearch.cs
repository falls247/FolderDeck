using System.Windows.Threading;
using FolderDeck.Core.Infrastructure;
using FolderDeck.Core.Listing;
using FolderDeck.ViewModels;

namespace FolderDeck.Views;

/// <summary>
/// The search inside a held text preview (F3, CascadeController.BeginHold): finds the query in the
/// shown lines (<see cref="TextFind"/>) and marks the current match on its line
/// (<see cref="PreviewLine.SetMatch"/>), which the view scrolls to. Typing searches the lines loaded
/// so far, from the current match on, a moment after the last change (<see cref="TypingDelay"/>: an
/// IME commits its text in pieces); <see cref="StepAsync"/> (Enter / F3, Shift for back) goes to the
/// next or previous match and, forward, reads the file on (<see cref="PreviewReading.ReadOnAsync"/>)
/// when the loaded lines have none, then starts again from the top. Beside the box goes the current
/// match's place among all the matches in the loaded lines ("3/12", <see cref="TextFind.All"/>;
/// "3/12+" while the file reads on further or the count hit its cap). The lines are copied (their
/// strings only) and searched on a worker. Only these asks read on: nothing is added continuously
/// while the box has the keyboard (overview §7). UI thread. Where the text comes from (a box in
/// the preview) is the view's business: this only takes the query.
/// </summary>
internal sealed class PreviewSearch
{
    /// <summary>The wait after the last change of the query before it is searched.</summary>
    private static readonly TimeSpan TypingDelay = TimeSpan.FromMilliseconds(120);

    private const string WrappedToTopText = "先頭から検索しました";
    private const string WrappedToEndText = "末尾から検索しました";
    private const string NotFoundText = "見つかりません";
    private const string ReadingText = "読み込み中…";

    private readonly PreviewViewModel _model;
    private readonly PreviewView _view;
    private readonly Func<PreviewReading?> _reading;
    private readonly Func<bool> _isCurrent;
    private readonly DispatcherTimer _typing;

    private string _query = string.Empty;
    private TextMatch? _match;
    private PreviewLine? _marked;

    /// <summary>The matches counted last, and the query and lines they were counted in.</summary>
    private TextMatchList? _counted;
    private CountKey _countedKey;

    /// <summary>The count running on a worker (one at a time), and what it counts.</summary>
    private CancellationTokenSource? _counting;
    private CountKey _countingKey;

    /// <summary>Raised per search: a result of an older one (the query changed meanwhile) is dropped.</summary>
    private int _generation;
    private bool _stepping;

    /// <param name="query">The query the box opens with (the last one searched): Enter / F3 searches it before anything is typed.</param>
    public PreviewSearch(PreviewViewModel model, PreviewView view, Func<PreviewReading?> reading, Func<bool> isCurrent, string query)
    {
        _query = query;
        _model = model;
        _view = view;
        _reading = reading;
        _isCurrent = isCurrent;
        _typing = new DispatcherTimer(DispatcherPriority.Input, view.Dispatcher) { Interval = TypingDelay };
        _typing.Tick += (_, _) =>
        {
            _typing.Stop();
            _ = SearchTypedAsync();
        };
    }

    /// <summary>The query searched last (the next hold's box starts with it).</summary>
    public string Query => _query;

    /// <summary>The query changed (typed in the box): searched after <see cref="TypingDelay"/>.</summary>
    public void SetQuery(string query)
    {
        _query = query;
        _generation++;
        _typing.Stop();
        _typing.Start();
    }

    /// <summary>The box closed: the highlight goes, the query stays for the next time.</summary>
    public void Clear()
    {
        _typing.Stop();
        _generation++;
        StopCounting();
        Mark(null);
        _view.SetSearchStatus(string.Empty, string.Empty);
    }

    /// <summary>The next (or, <paramref name="back"/>, the previous) match, reading on and wrapping around.</summary>
    public async Task StepAsync(bool back)
    {
        if (_stepping || _query.Length == 0)
        {
            return;
        }

        _typing.Stop();
        int generation = ++_generation;
        string query = _query;
        _stepping = true;
        try
        {
            string status = string.Empty;
            var found = await FindAsync(query, _match, back, 0);
            while (found is null && !back && _reading() is { CanReadOn: true } reading)
            {
                int before = Loaded;
                _view.SearchStatus = ReadingText;
                await reading.ReadOnAsync();
                if (!IsStill(generation))
                {
                    return;
                }

                if (Loaded <= before)
                {
                    break; // stopped (a limit, a failure): the footer says why
                }

                // the last line may have been completed by the read (an excerpt cut inside it)
                found = await FindAsync(query, _match, false, Math.Max(0, before - 1));
            }

            if (!IsStill(generation))
            {
                return;
            }

            if (found is null)
            {
                found = await FindAsync(query, null, back, 0);
                if (!IsStill(generation))
                {
                    return;
                }

                status = found is null ? NotFoundText : back ? WrappedToEndText : WrappedToTopText;
            }

            Show(found, status, query);
        }
        catch (Exception ex)
        {
            AppLog.Warn("Preview search failed", ex);
        }
        finally
        {
            _stepping = false;
        }
    }

    /// <summary>The typed query, from the current match's start on (it stays when it still matches), then from the top.</summary>
    private async Task SearchTypedAsync()
    {
        int generation = _generation;
        string query = _query;
        if (query.Length == 0)
        {
            Show(null, string.Empty, query);
            return;
        }

        try
        {
            TextMatch? from = _match is { } m ? m with { Length = 0 } : null;
            var found = await FindAsync(query, from, false, 0);
            if (found is null && from is not null && IsStill(generation))
            {
                found = await FindAsync(query, null, false, 0);
            }

            if (IsStill(generation))
            {
                Show(found, found is null ? NotFoundText : string.Empty, query);
            }
        }
        catch (Exception ex)
        {
            AppLog.Warn("Preview search failed", ex);
        }
    }

    private int Loaded => _model.Lines?.Count ?? 0;

    private bool IsStill(int generation) => generation == _generation && _isCurrent();

    /// <summary>Searches a copy of the shown lines' text on a worker (up to 50,000 lines: not on the UI thread).</summary>
    private Task<TextMatch?> FindAsync(string query, TextMatch? from, bool back, int startLine)
    {
        if (CopyLines() is not { } texts)
        {
            return Task.FromResult<TextMatch?>(null);
        }

        return Task.Run(() => TextFind.Next(texts, query, from, back, startLine, texts.Length));
    }

    /// <summary>The shown lines' text, copied for a worker; null without lines.</summary>
    private string[]? CopyLines()
    {
        if (_model.Lines is not { } lines)
        {
            return null;
        }

        var texts = new string[lines.Count];
        for (int i = 0; i < texts.Length; i++)
        {
            texts[i] = lines[i].Text;
        }

        return texts;
    }

    /// <summary>
    /// Marks <paramref name="found"/>, scrolls to it and says <paramref name="status"/> at once.
    /// The count beside it ("3/12") comes at once when the matches of these lines were counted
    /// already (a step to the next match), else from a count on a worker (<see cref="CountLaterAsync"/>):
    /// meanwhile the older count of the same query gives the place, with "+" (no flicker), and a new
    /// query shows none. The
    /// count never holds a step up: Enter / F3 pressed during it are taken.
    /// </summary>
    private void Show(TextMatch? found, string status, string query)
    {
        _match = found;
        Mark(found);
        if (found is not { } m || CopyLines() is not { } texts)
        {
            StopCounting();
            _view.SetSearchStatus(string.Empty, status);
            return;
        }

        _view.ScrollToLine(m.Line);
        var key = new CountKey(query, texts.Length, texts.Length > 0 ? texts[^1] : null);
        if (_counted is { } counted && IsSame(_countedKey, key))
        {
            _view.SetSearchStatus(FormatCount(counted, counted.PlaceOf(m), MayHaveMore(counted)), status);
            return;
        }

        // the same query in more lines (read on): the older count gives the place for now, with "+"
        string interim = _counted is { } older && _countedKey.Query == query ? FormatCount(older, older.PlaceOf(m), true) : string.Empty;
        _view.SetSearchStatus(interim, status);
        if (_counting is null || !IsSame(_countingKey, key))
        {
            _ = CountLaterAsync(texts, key);
        }
    }

    /// <summary>Counts the matches of <paramref name="texts"/> on a worker (one count at a time), then shows the current match's place.</summary>
    private async Task CountLaterAsync(string[] texts, CountKey key)
    {
        StopCounting();
        var cts = new CancellationTokenSource();
        _counting = cts;
        _countingKey = key;
        try
        {
            var all = await Task.Run(() => TextFind.All(texts, key.Query, cts.Token), cts.Token);
            if (cts.IsCancellationRequested || !_isCurrent())
            {
                return;
            }

            _counted = all;
            _countedKey = key;
            if (_match is { } m && _query == key.Query && _view.IsSearchOpen)
            {
                _view.SetSearchCount(FormatCount(all, all.PlaceOf(m), MayHaveMore(all)));
            }
        }
        catch (OperationCanceledException)
        {
            // a newer count, or the box closing, took over
        }
        catch (Exception ex)
        {
            AppLog.Warn("Preview search count failed", ex);
        }
        finally
        {
            if (ReferenceEquals(_counting, cts))
            {
                _counting = null;
            }

            cts.Dispose();
        }
    }

    private void StopCounting()
    {
        _counting?.Cancel();
        _counting = null;
    }

    private static bool IsSame(CountKey a, CountKey b) =>
        a.Query == b.Query && a.Lines == b.Lines && ReferenceEquals(a.LastLine, b.LastLine);

    /// <summary>More matches than counted may exist: the count hit its cap, or the file reads on further.</summary>
    private bool MayHaveMore(TextMatchList counted) => counted.IsCapped || _reading() is { CanReadOn: true };

    /// <summary>"3/12", or "3/12+" when there may be more matches than counted.</summary>
    private static string FormatCount(TextMatchList counted, int place, bool more) =>
        counted.Matches.Count == 0 ? string.Empty : $"{place}/{counted.Matches.Count}{(more ? "+" : string.Empty)}";

    /// <summary>
    /// Which lines a count belongs to: the query, how many lines were loaded, and the last line's
    /// string (a read can complete the last line in place: PreviewViewModel.ReplaceLast).
    /// </summary>
    private readonly record struct CountKey(string Query, int Lines, string? LastLine);

    private void Mark(TextMatch? match)
    {
        _marked?.SetMatch(-1, 0);
        _marked = null;
        if (match is { } m && _model.Lines is { } lines && m.Line < lines.Count)
        {
            _marked = lines[m.Line];
            _marked.SetMatch(m.Start, m.Length);
        }
    }
}
