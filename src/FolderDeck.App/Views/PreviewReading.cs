using System.Windows.Threading;
using FolderDeck.Core.Infrastructure;
using FolderDeck.Core.Listing;
using FolderDeck.ViewModels;

namespace FolderDeck.Views;

/// <summary>
/// Reads a text preview on past its excerpt (<see cref="TextPreview.ReadFrom"/>), a chunk at a time on
/// a worker, as far as the lines are wanted (<see cref="Want"/>: the start, then nearing the end of the
/// scrolled lines), up to <see cref="MaxLines"/> lines or <see cref="MaxBytes"/> bytes. The lines are
/// added to the preview's own list in slices at background priority, so a big chunk never holds up
/// input. One per preview, created by CascadeController.BeginReading; the preview's token stops it,
/// and after every wait it checks that its preview is still the open one. UI thread (the reads aside).
/// The chunks never go into the excerpt cache.
/// </summary>
internal sealed class PreviewReading
{
    /// <summary>Bytes read from the file at a time.</summary>
    public const int ChunkBytes = 128 * 1024;

    /// <summary>Most lines a preview shows (excerpt included).</summary>
    public const int MaxLines = 50_000;

    /// <summary>Most bytes read on (skipped ones included): bounds a file of a few huge lines too.</summary>
    public const long MaxBytes = 32L * 1024 * 1024;

    /// <summary>Lines read ahead of what is shown.</summary>
    public const int PrefetchLines = 1_000;

    /// <summary>Lines added per pass of the dispatcher.</summary>
    private const int AppendSlice = 500;

    /// <summary>A chunk slower than this (a share that stopped answering) ends reading on.</summary>
    private static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(5);

    private const string ReadingText = "読み込み中…";
    private const string MoreText = "（以下省略）";
    private const string EndText = "（ファイルの終わり）";
    private const string CappedText = "（以下省略：50,000 行・32 MB まで表示）";
    private const string FailedText = "続きを読めません";
    private const string TimedOutText = "応答がありません（続きを読めません）";

    private readonly string _path;
    private readonly PreviewViewModel _model;
    private readonly Func<bool> _isCurrent;
    private readonly CancellationToken _token;

    /// <summary>The lines the excerpt counted in its bytes (more than it shows): the info line never shows fewer.</summary>
    private readonly int _excerptLineCount;

    /// <summary>Where the next chunk starts; null at the end of the file or once stopped.</summary>
    private TextPosition? _next;

    /// <summary>The excerpt stopped inside its last line: the first line read replaces it.</summary>
    private bool _replaceLast;

    private long _bytes;
    private int _target;
    private bool _pumping;

    /// <summary>The reading under way (<see cref="_pumping"/>), for <see cref="ReadOnAsync"/> to wait on.</summary>
    private Task _pump = Task.CompletedTask;
    private bool _capped;

    public PreviewReading(string path, PreviewViewModel model, TextExcerpt excerpt, Func<bool> isCurrent, CancellationToken token)
    {
        _path = path;
        _model = model;
        _isCurrent = isCurrent;
        _token = token;
        _excerptLineCount = excerpt.LineCount;
        _next = excerpt.Continuation;
        _replaceLast = excerpt.LastLineContinues;
        if (_next is null)
        {
            _model.FooterText = EndText; // the whole file was in the excerpt: it only scrolls
        }
    }

    private int Loaded => _model.Lines?.Count ?? 0;

    /// <summary>The file goes on past the lines shown, and no limit or failure stopped the reading.</summary>
    public bool CanReadOn => _next is not null && !_capped;

    /// <summary>Reads on until at least <paramref name="lines"/> lines are shown (or the end, or a limit).</summary>
    public void Want(int lines)
    {
        _target = Math.Max(_target, Math.Min(lines, MaxLines));
        if (!_pumping && _next is not null && Loaded < _target)
        {
            _pump = PumpAsync();
        }
    }

    /// <summary>
    /// Reads on by <see cref="PrefetchLines"/> more lines and waits until that is done (or stopped):
    /// a search in the preview that ran out of loaded lines (PreviewSearch). Never throws.
    /// </summary>
    public Task ReadOnAsync()
    {
        Want(Loaded + PrefetchLines);
        return _pumping ? _pump : Task.CompletedTask;
    }

    private async Task PumpAsync()
    {
        _pumping = true;
        _model.FooterText = ReadingText;
        string? stopped = null;
        try
        {
            while (_next is { } from && Loaded < _target && !_capped)
            {
                TextChunk? chunk;
                try
                {
                    chunk = await Task.Run(() => TextPreview.ReadFrom(_path, from, ChunkBytes, _token), _token).WaitAsync(ReadTimeout, _token);
                }
                catch (TimeoutException)
                {
                    stopped = TimedOutText;
                    break;
                }

                if (!_isCurrent())
                {
                    return;
                }

                if (chunk is null)
                {
                    stopped = FailedText; // shrank, replaced, became cloud-only, or unreadable
                    break;
                }

                _bytes += chunk.BytesRead;
                if (!await AppendAsync(chunk.Lines))
                {
                    return;
                }

                _next = chunk.Next;
                _capped |= _next is not null && (Loaded >= MaxLines || _bytes >= MaxBytes);
                bool complete = _next is null && !_capped;
                _model.SetLineCount(complete ? Loaded : Math.Max(_excerptLineCount, Loaded), complete);
            }
        }
        catch (OperationCanceledException)
        {
            return; // the preview closed
        }
        catch (Exception ex)
        {
            AppLog.Warn($"Preview reading failed: {_path}", ex);
            stopped = FailedText;
        }
        finally
        {
            _pumping = false;
        }

        if (!_isCurrent())
        {
            return;
        }

        if (stopped is not null)
        {
            _next = null;
            _model.FooterText = stopped;
        }
        else
        {
            _model.FooterText = _capped ? CappedText : _next is null ? EndText : MoreText;
        }
    }

    /// <summary>Adds the lines a slice at a time (up to <see cref="MaxLines"/>); false when the preview is gone meanwhile.</summary>
    private async Task<bool> AppendAsync(IReadOnlyList<string> lines)
    {
        int start = 0;
        if (_replaceLast && lines.Count > 0)
        {
            _replaceLast = false;
            _model.ReplaceLast(lines[0]);
            start = 1;
        }

        int end = Math.Min(lines.Count, start + Math.Max(0, MaxLines - Loaded));
        if (end < lines.Count)
        {
            _capped = true;
        }

        for (int i = start; i < end; i += AppendSlice)
        {
            if (i > start)
            {
                await Dispatcher.Yield(DispatcherPriority.Background);
                if (!_isCurrent() || _token.IsCancellationRequested)
                {
                    return false;
                }
            }

            _model.AppendLines(lines.Skip(i).Take(Math.Min(AppendSlice, end - i)));
        }

        return true;
    }
}
