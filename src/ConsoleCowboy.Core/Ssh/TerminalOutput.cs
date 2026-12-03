using System.Text;

namespace ConsoleCowboy.Core.Ssh;

/// <summary>
/// A terminal's output on its way to the page that draws it. Nothing is dropped or reordered: the session waits (which
/// holds its server back) while too much is queued, the page gets one chunk at a time, and a chunk is kept until the page
/// says it was drawn, so a page that had to be reloaded gets it again.
/// </summary>
public sealed class TerminalOutput
{
    /// <summary>Characters that may wait before <see cref="Add"/> does.</summary>
    public const int Limit = 4 * 1024 * 1024;

    private readonly object _gate = new();
    private readonly StringBuilder _waiting = new();
    private string? _sent;
    private long _sentId;
    private bool _pageReady;

    /// <summary>
    /// Queues a session's output, waiting for room first (call it on the session's own thread). False, and nothing
    /// queued, once <paramref name="closed"/> is cancelled: the session was closed here, so nobody waits for the rest.
    /// </summary>
    public bool Add(string text, CancellationToken closed)
    {
        lock (_gate)
        {
            if (_waiting.Length < Limit && !closed.IsCancellationRequested)
            {
                _waiting.Append(text);
                return true;
            }
        }
        using var wake = closed.Register(() =>
        {
            lock (_gate) Monitor.PulseAll(_gate);
        });
        lock (_gate)
        {
            while (_waiting.Length >= Limit && !closed.IsCancellationRequested) Monitor.Wait(_gate);
            if (closed.IsCancellationRequested) return false;
            _waiting.Append(text);
            return true;
        }
    }

    /// <summary>Queues a line of the app's own (a status message) behind everything queued so far. Never waits.</summary>
    public void AddNow(string text)
    {
        lock (_gate) _waiting.Append(text);
    }

    /// <summary>The next chunk for the page, if it is ready for one. Report it with <see cref="Drawn"/> once drawn.</summary>
    public bool TryTake(int max, out long id, out string chunk)
    {
        lock (_gate)
        {
            id = 0;
            chunk = "";
            if (!_pageReady || _sent is not null || _waiting.Length == 0) return false;
            var length = Math.Min(max, _waiting.Length);
            // Half a surrogate pair doesn't survive the trip (JSON) to the page.
            if (length < _waiting.Length && char.IsHighSurrogate(_waiting[length - 1])) length += length == 1 ? 1 : -1;
            _sent = chunk = _waiting.ToString(0, length);
            id = ++_sentId;
            _waiting.Remove(0, length);
            Monitor.PulseAll(_gate);
            return true;
        }
    }

    /// <summary>The page has drawn this chunk. (A late report for a chunk that was sent again is ignored.)</summary>
    public void Drawn(long id)
    {
        lock (_gate)
        {
            if (id == _sentId) _sent = null;
        }
    }

    /// <summary>A page (a new one, after a crash) is ready to draw.</summary>
    public void PageReady() => SetPage(ready: true);

    /// <summary>The page is gone; output waits for the next one.</summary>
    public void PageLost() => SetPage(ready: false);

    private void SetPage(bool ready)
    {
        lock (_gate)
        {
            _pageReady = ready;
            if (_sent is null) return;
            _waiting.Insert(0, _sent);
            _sent = null;
            _sentId++;
        }
    }
}
