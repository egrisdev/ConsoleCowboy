using System.Runtime.ExceptionServices;
using Renci.SshNet;
using Renci.SshNet.Common;
using Renci.SshNet.Sftp;

namespace ConsoleCowboy.Core.Ssh;

/// <summary>
/// Puts local files on the server so that one already there survives a cancelled or failed upload: the data goes to a
/// temporary name beside it, which then takes its place.
/// <para>
/// Where that can't be done without changing what the file is (its folder takes no new files, it belongs to someone else,
/// the server won't rename or won't say where a link leads), the file itself is written, and a copy of the original kept
/// on this computer meanwhile is put back if that stops halfway.
/// </para>
/// </summary>
/// <param name="alive">Called whenever the server shows signs of life, so a stuck upload can be told from a slow one.</param>
/// <param name="ifGivenUp">Sets what to tell the user if the server goes silent now and the upload is given up.</param>
internal sealed class SafeUpload(SftpClient client, long total, IProgress<TransferProgress>? progress, Action alive,
    Action<Func<string?>?> ifGivenUp, CancellationToken ct)
{
    private long _done;

    /// <param name="exists">Whether <paramref name="remote"/> is there and may be replaced. If not, it must not get replaced.</param>
    public void Send(string local, string remote, bool exists)
    {
        ct.ThrowIfCancellationRequested();
        var original = exists ? SftpSession.TryGet(client, remote) : null;
        if (original is { IsDirectory: true }) throw new SshSessionException($"{remote} is a folder on the server; a file can't replace it.");
        if (original is not null && SftpSession.IsSpecial(original.Attributes)) throw new SshSessionException($"{remote} isn't a regular file on the server.");

        if (original is { IsSymbolicLink: true }) WriteDirectly(local, remote, exists: true); // renaming over it would end the link
        else if (!SwapIn(local, original?.FullName ?? remote, original?.Attributes)) WriteDirectly(local, remote, original is not null);
    }

    /// <summary>Returns false, with the server as it was, if it doesn't allow this way.</summary>
    private bool SwapIn(string local, string target, SftpFileAttributes? original)
    {
        var temp = Beside(target, "part");
        using var source = Open(local);
        try
        {
            if (original is not null)
            {
                // Made empty first, to see whether it can stand in for the original before sending it all, and then to
                // keep it closed meanwhile: the data may be as private as the file it replaces.
                client.UploadFile(Stream.Null, temp, canOverride: false);
                if (!TryMatch(temp, original))
                {
                    TryDelete(temp);
                    return false;
                }
                TrySetMode(temp, 600);
            }
            Copy(source, temp, canOverride: original is not null);
            ct.ThrowIfCancellationRequested();
            if (original is not null && !TryMatch(temp, original)) // again: writing clears setuid and setgid
            {
                TryDelete(temp);
                return false;
            }
        }
        catch (Exception ex)
        {
            TryDelete(temp);
            if (ex is SftpException && !source.Started) return false; // no new file allowed here
            throw;
        }

        // From here to the end it isn't cancelled: the data is all there.
        try
        {
            if (original is null) client.RenameFile(temp, target); // refused if a file got that name meanwhile
            else Replace(temp, target);
        }
        catch (SftpException)
        {
            TryDelete(temp);
            return false;
        }
        _done += source.Transferred;
        return true;
    }

    /// <exception cref="SftpException">Refused: both files are still where they were.</exception>
    /// <exception cref="SshSessionException">It stopped halfway; the message says where the files are.</exception>
    private void Replace(string temp, string target)
    {
        try
        {
            client.RenameFile(temp, target, isPosix: true);
            return;
        }
        catch (NotSupportedException)
        {
            // This server's rename can't replace a file: move the original aside first.
        }

        var aside = Beside(target, "old");
        var halfway = $"Replacing {target} stopped halfway. On the server, the old file is {aside} and the new one is {temp} (or already {target}).";
        ifGivenUp(() => halfway);
        try
        {
            client.RenameFile(target, aside);
            try
            {
                client.RenameFile(temp, target);
            }
            catch (Exception ex)
            {
                try { client.RenameFile(aside, target); }
                catch { throw new SshSessionException($"{halfway} ({SshConnector.DescribeError(ex)})", ex); }
                throw;
            }
        }
        finally
        {
            ifGivenUp(null);
        }
        try
        {
            client.DeleteFile(aside);
        }
        catch (Exception ex)
        {
            throw new SshSessionException($"{target} was replaced, but its old version could not be removed from the server: {aside}", ex);
        }
    }

    /// <summary>Gives the temporary file the original's owner, group and permissions. False if it doesn't end up with them.</summary>
    private bool TryMatch(string temp, SftpFileAttributes original)
    {
        try
        {
            var now = client.GetAttributes(temp);
            if (SameOwner(now, original) && Mode(now) == Mode(original)) return true;
            if (!SameOwner(now, original))
            {
                now.UserId = original.UserId;
                now.GroupId = original.GroupId;
                client.SetAttributes(temp, now);
                now = client.GetAttributes(temp);
            }
            if (Mode(now) != Mode(original)) // after the owner: changing that clears setuid and setgid
            {
                now.SetPermissions(Mode(original));
                client.SetAttributes(temp, now);
                now = client.GetAttributes(temp);
            }
            return SameOwner(now, original) && Mode(now) == Mode(original);
        }
        catch (SftpException)
        {
            return false;
        }
    }

    private static bool SameOwner(SftpFileAttributes a, SftpFileAttributes b) => a.UserId == b.UserId && a.GroupId == b.GroupId;

    /// <summary>The permissions the way <see cref="SftpFileAttributes.SetPermissions"/> takes them: 644 for rw-r--r--.</summary>
    private static short Mode(SftpFileAttributes a)
    {
        static int Digit(bool four, bool two, bool one) => (four ? 4 : 0) + (two ? 2 : 0) + (one ? 1 : 0);
        return (short)(1000 * Digit(a.IsUIDBitSet, a.IsGroupIDBitSet, a.IsStickyBitSet)
                       + 100 * Digit(a.OwnerCanRead, a.OwnerCanWrite, a.OwnerCanExecute)
                       + 10 * Digit(a.GroupCanRead, a.GroupCanWrite, a.GroupCanExecute)
                       + Digit(a.OthersCanRead, a.OthersCanWrite, a.OthersCanExecute));
    }

    private void TrySetMode(string path, short mode)
    {
        try
        {
            var attributes = client.GetAttributes(path);
            attributes.SetPermissions(mode);
            client.SetAttributes(path, attributes);
        }
        catch (SftpException)
        {
            // Not every server has permissions.
        }
    }

    private void WriteDirectly(string local, string target, bool exists)
    {
        using var source = Open(local);
        var kept = exists ? KeepCopy(target) : null;
        var incomplete = $"{target} on the server may be incomplete. Its original is kept on this computer: {kept}";
        try
        {
            if (kept is not null) ifGivenUp(() => incomplete);
            Copy(source, target, canOverride: exists);
        }
        catch (Exception ex)
        {
            // A file the server wouldn't open is as it was (and one that wasn't there isn't ours to remove).
            if (source.Started || ex is not SftpException)
            {
                if (kept is not null)
                {
                    try { PutBack(target, kept); }
                    catch (Exception failed) { throw new SshSessionException($"{incomplete} ({SshConnector.DescribeError(failed)})", ex); }
                }
                else if (source.Started)
                {
                    TryDelete(target);
                }
            }
            if (kept is not null) SftpSession.TryDeleteLocal(kept);
            throw;
        }
        finally
        {
            ifGivenUp(null);
        }
        if (kept is not null) SftpSession.TryDeleteLocal(kept);
        _done += source.Transferred;
    }

    private string KeepCopy(string target)
    {
        var name = SftpSession.SafeLocalName(target[(target.LastIndexOf('/') + 1)..]);
        if (name.Length > 60) name = name[^60..]; // with the rest, Windows takes 255
        var kept = Path.Combine(Path.GetTempPath(), $"console-cowboy-{Guid.NewGuid():N}-{name}");
        try
        {
            using (var copy = new ProgressStream(new FileStream(kept, FileMode.CreateNew), kept, 0, 0, null, ct, alive))
                client.DownloadFile(target, copy);
            return kept;
        }
        catch (Exception ex)
        {
            SftpSession.TryDeleteLocal(kept);
            if (ex is SftpException)
                throw new SshSessionException($"{target} can't be replaced safely: it would have to be overwritten in place, and it can't be read to keep a copy of it ({ex.Message}).", ex);
            throw;
        }
    }

    /// <summary>Cancelling doesn't stop this, or the original would be lost.</summary>
    private void PutBack(string target, string kept)
    {
        using var copy = File.OpenRead(kept);
        client.UploadFile(copy, target, canOverride: true, _ => alive());
    }

    private ProgressStream Open(string local) =>
        new(File.OpenRead(local), Path.GetFileName(local), total, _done, progress, ct, alive, endEarly: true);

    private void Copy(ProgressStream source, string target, bool canOverride)
    {
        client.UploadFile(source, target, canOverride, _ => alive());
        source.ThrowIfStopped();
    }

    private void TryDelete(string path)
    {
        try { client.DeleteFile(path); } catch { /* not there, or the connection is gone */ }
    }

    /// <summary>A name of our own in the same folder: short, hidden, and not one a folder's own rules (*.conf, cron.d) pick up.</summary>
    private static string Beside(string target, string extension) =>
        SftpSession.Combine(SftpSession.Parent(target), $".console-cowboy-{Guid.NewGuid():N}.{extension}");
}

/// <summary>Wraps a local stream to report progress and to abort a blocking SSH.NET transfer on cancellation.</summary>
internal sealed class ProgressStream : Stream
{
    private readonly Stream _inner;
    private readonly string _name;
    private readonly long _total;
    private readonly long _baseDone;
    private readonly IProgress<TransferProgress>? _progress;
    private readonly CancellationToken _ct;
    private readonly Action? _alive;
    private readonly bool _endEarly;
    private ExceptionDispatchInfo? _stopped;
    private long _lastReport = -1;

    /// <param name="endEarly">
    /// When cancelled or failing, reading reports the end of the file instead of throwing; see <see cref="ThrowIfStopped"/>.
    /// SSH.NET then finishes what it has sent and closes the file on the server: some can't remove an open one.
    /// </param>
    public ProgressStream(Stream inner, string name, long total, long baseDone, IProgress<TransferProgress>? progress, CancellationToken ct,
        Action? alive = null, bool endEarly = false)
    {
        _inner = inner;
        _name = name;
        _total = total;
        _baseDone = baseDone;
        _progress = progress;
        _ct = ct;
        _alive = alive;
        _endEarly = endEarly;
        Report(force: true);
    }

    public long Transferred { get; private set; }

    /// <summary>Reading has begun, so the file was opened at the other end.</summary>
    public bool Started { get; private set; }

    /// <summary>Throws what made reading end early, if anything did.</summary>
    public void ThrowIfStopped() => _stopped?.Throw();

    private void Advance(int count)
    {
        _ct.ThrowIfCancellationRequested();
        Transferred += count;
        Report(force: false);
    }

    private void Report(bool force)
    {
        if (_progress is null) return;
        var done = _baseDone + Transferred;
        // Throttle: report every 256 KB.
        if (!force && done - _lastReport < 256 * 1024) return;
        _lastReport = done;
        _progress.Report(new TransferProgress(_name, done, Math.Max(_total, done)));
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        Started = true;
        try
        {
            _ct.ThrowIfCancellationRequested();
            var n = _inner.Read(buffer, offset, count);
            Advance(n);
            return n;
        }
        catch (Exception ex) when (_endEarly)
        {
            _stopped ??= ExceptionDispatchInfo.Capture(ex);
            return 0;
        }
    }

    public override void Write(byte[] buffer, int offset, int count)
    {
        _alive?.Invoke();
        _ct.ThrowIfCancellationRequested();
        _inner.Write(buffer, offset, count);
        Advance(count);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            Report(force: true);
            _inner.Dispose();
        }
        base.Dispose(disposing);
    }

    public override bool CanRead => _inner.CanRead;
    public override bool CanSeek => _inner.CanSeek;
    public override bool CanWrite => _inner.CanWrite;
    public override long Length => _inner.Length;
    public override long Position { get => _inner.Position; set => _inner.Position = value; }
    public override void Flush() => _inner.Flush();
    public override long Seek(long offset, SeekOrigin origin) => _inner.Seek(offset, origin);
    public override void SetLength(long value) => _inner.SetLength(value);
}
