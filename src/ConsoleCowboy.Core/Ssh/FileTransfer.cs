using Renci.SshNet;
using Renci.SshNet.Common;
using Renci.SshNet.Sftp;

namespace ConsoleCowboy.Core.Ssh;

public sealed record RemoteEntry(string Name, string FullPath, bool IsDirectory, bool IsSymbolicLink, long Size, DateTime Modified, string Permissions);

/// <summary>Progress of a transfer: the file being copied and total bytes done so far.</summary>
public readonly record struct TransferProgress(string CurrentFile, long BytesDone, long BytesTotal);

/// <summary>What to do about files a transfer would write over.</summary>
public enum ReplaceChoice { Replace, Skip, Cancel }

/// <summary>
/// Asked once per transfer, before anything is copied, about the files that are already there (out of
/// <paramref name="total"/> files to copy). Called on a background thread.
/// </summary>
public delegate ReplaceChoice ReplacePrompt(IReadOnlyList<string> existing, int total);

/// <summary>The server has no SFTP subsystem (common on network devices). SCP may still work.</summary>
public sealed class SftpUnavailableException : Exception
{
    public SftpUnavailableException(Exception inner)
        : base("This server doesn't offer SFTP, so its files can't be browsed. You can still copy files with SCP.", inner) { }
}

/// <summary>
/// A file-browsing session over SFTP. Operations are serialized; all are async and cancellable.
/// Paths are POSIX paths on the server.
/// </summary>
public sealed class SftpSession : IDisposable
{
    private readonly SshConnection<SftpClient> _connection;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private long _lastSign = Environment.TickCount64;
    private volatile bool _abandoned;
    private volatile Func<string?>? _ifGivenUp;

    /// <summary>More than any real folder tree needs; a server can make up folders without end.</summary>
    private const int MaxDepth = 256;

    /// <summary>
    /// How long a server may take over one answer. Long, because an upload's last wait covers everything still on its way
    /// (up to 2 MB over a slow link); Cancel doesn't wait for it.
    /// </summary>
    private static readonly TimeSpan AnswerTimeout = TimeSpan.FromMinutes(5);

    private SftpSession(SshConnection<SftpClient> connection) => _connection = connection;

    /// <summary>Raised when the connection drops (background thread).</summary>
    public event Action<string>? Disconnected;

    /// <summary>What was agreed on with the server.</summary>
    public SshEncryption Encryption => SshEncryption.Of(_connection.Client.ConnectionInfo);

    public bool IsConnected => !_abandoned && _connection.Client.IsConnected;

    /// <summary>After Cancel, how long the server may stay silent before the connection is given up.</summary>
    internal TimeSpan CancelPatience { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>The directory the server starts in (usually the user's home).</summary>
    public string HomeDirectory { get; private set; } = "/";

    public static async Task<SftpSession> ConnectAsync(SshConnectOptions options, IHostKeyVerifier verifier, CancellationToken cancellationToken = default)
    {
        SftpSession? session = null;
        SshConnection<SftpClient> connection;
        try
        {
            connection = await SshConnector.ConnectAsync(options, verifier, info => new SftpClient(info) { OperationTimeout = AnswerTimeout },
                client => client.ErrorOccurred += (_, e) => session?.Disconnected?.Invoke(SshConnector.DescribeError(e.Exception)),
                cancellationToken).ConfigureAwait(false);
        }
        catch (SshSessionException ex) when (IsSubsystemFailure(ex.InnerException))
        {
            throw new SftpUnavailableException(ex.InnerException!);
        }
        session = new SftpSession(connection);
        try
        {
            session.HomeDirectory = connection.Client.WorkingDirectory is { Length: > 0 } wd ? wd : "/";
        }
        catch
        {
            session.HomeDirectory = "/";
        }
        return session;
    }

    private static bool IsSubsystemFailure(Exception? ex) =>
        ex is SshException && ex.Message.Contains("subsystem", StringComparison.OrdinalIgnoreCase);

    public Task<IReadOnlyList<RemoteEntry>> ListAsync(string path, CancellationToken cancellationToken = default) =>
        Run<IReadOnlyList<RemoteEntry>>(client =>
        {
            var files = ListFolder(client, path, cancellationToken);
            var linkToFolder = LinksToFolders(client, files.Where(f => f.IsSymbolicLink).ToList(), cancellationToken);
            return files
                .Select(f => ToEntry(f, f.IsSymbolicLink ? linkToFolder.Contains(f.FullName) : f.IsDirectory))
                .OrderByDescending(e => e.IsDirectory)
                .ThenBy(e => e.Name, NaturalStringComparer.Instance)
                .ToList();
        }, cancellationToken);

    /// <summary>A folder's entries without "." and "..". Cancelling doesn't wait for the server's answer.</summary>
    private static List<ISftpFile> ListFolder(SftpClient client, string path, CancellationToken ct) =>
        client.ListDirectoryAsync(path, ct).ToBlockingEnumerable(ct).Where(f => f.Name is not ("." or "..")).ToList();

    /// <summary>
    /// Which of these links point at folders. The server is asked about all of them at once rather than one after
    /// another: a folder like /etc or /usr/lib holds dozens to hundreds of links, and each question is a round trip.
    /// </summary>
    private static HashSet<string> LinksToFolders(SftpClient client, IReadOnlyList<ISftpFile> links, CancellationToken cancellationToken)
    {
        var folders = new HashSet<string>(StringComparer.Ordinal);
        if (links.Count == 0) return folders;
        using var slots = new SemaphoreSlim(32); // plenty in flight, without flooding the server
        var checks = links.Select(async link =>
        {
            await slots.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                return (link.FullName, IsFolder: (await client.GetAsync(link.FullName, cancellationToken).ConfigureAwait(false)).IsDirectory);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return (link.FullName, IsFolder: false); // dangling link
            }
            finally
            {
                slots.Release();
            }
        }).ToList();
        foreach (var (name, isFolder) in Task.WhenAll(checks).GetAwaiter().GetResult())
        {
            if (isFolder) folders.Add(name);
        }
        return folders;
    }

    /// <summary>Resolves a path the user typed (relative to home, "~", "..").</summary>
    public Task<string> ResolveDirectoryAsync(string path, CancellationToken cancellationToken = default) =>
        Run(client =>
        {
            var p = (path ?? "").Trim();
            if (p is "" or "~") p = HomeDirectory;
            else if (p.StartsWith("~/", StringComparison.Ordinal)) p = Combine(HomeDirectory, p[2..]);
            else if (!p.StartsWith('/')) p = Combine(HomeDirectory, p);
            p = Normalize(p);
            if (p == HomeDirectory) return p; // the server named it: no need for another two round trips
            var attrs = client.GetAttributesAsync(p, cancellationToken).GetAwaiter().GetResult();
            if (!attrs.IsDirectory) throw new SshSessionException($"{p} is not a folder.");
            return p;
        }, cancellationToken);

    public Task CreateDirectoryAsync(string path, CancellationToken cancellationToken = default) =>
        Run(client => { client.CreateDirectory(path); return true; }, cancellationToken);

    public Task RenameAsync(string from, string to, CancellationToken cancellationToken = default, bool isLink = false) =>
        Run(client =>
        {
            if (isLink) LinkItself(client, from, cancellationToken).MoveTo(to);
            else client.RenameFile(from, to);
            return true;
        }, cancellationToken);

    /// <summary>Deletes a file, or a folder and everything in it.</summary>
    public Task DeleteAsync(RemoteEntry entry, CancellationToken cancellationToken = default) =>
        Run(client =>
        {
            if (entry.IsSymbolicLink) LinkItself(client, entry.FullPath, cancellationToken).Delete();
            else if (entry.IsDirectory) DeleteFolder(client, entry.FullPath, 0, cancellationToken);
            else client.DeleteFile(entry.FullPath);
            return true;
        }, cancellationToken);

    private static void DeleteFolder(SftpClient client, string path, int depth, CancellationToken ct)
    {
        CheckDepth(path, depth);
        foreach (var f in ListFolder(client, path, ct))
        {
            ct.ThrowIfCancellationRequested();
            if (f.IsDirectory) DeleteFolder(client, f.FullName, depth + 1, ct);
            else f.Delete(); // not client.DeleteFile: see LinkItself
        }
        client.DeleteDirectory(path);
    }

    /// <summary>
    /// A link, as its folder lists it. SSH.NET's calls that take a path have the server follow a link there first:
    /// deleting or renaming one by its path hits the file it points at.
    /// </summary>
    private static ISftpFile LinkItself(SftpClient client, string path, CancellationToken ct) =>
        ListFolder(client, Parent(path), ct).FirstOrDefault(f => f.Name == path[(path.LastIndexOf('/') + 1)..])
        ?? throw new SshSessionException($"Not found: {path}");

    private static void CheckDepth(string path, int depth)
    {
        if (depth > MaxDepth) throw new SshSessionException($"Folders are nested too deep (more than {MaxDepth} levels): {(path.Length > 80 ? path[..80] + "…" : path)}");
    }

    /// <summary>
    /// Uploads local files and folders (recursively) into <paramref name="remoteDirectory"/>. A file that gets replaced stays
    /// as it was until the new one is complete. Returns what was left out because of <paramref name="replace"/>.
    /// </summary>
    public Task<IReadOnlyList<string>> UploadAsync(IEnumerable<string> localPaths, string remoteDirectory, IProgress<TransferProgress>? progress,
        CancellationToken cancellationToken = default, ReplacePrompt? replace = null)
    {
        var items = localPaths.ToList();
        return Run<IReadOnlyList<string>>(client =>
        {
            var steps = new List<UploadStep>();
            PlanUpload(client, items, remoteDirectory, true, 0, steps, cancellationToken);
            var leftOut = new List<string>();
            var skip = AskReplace(steps.Where(s => !s.IsFolder && s.Exists).Select(s => s.Remote).ToList(), steps.Count(s => !s.IsFolder), replace, leftOut);

            var upload = new SafeUpload(client, steps.Where(s => !skip.Contains(s.Remote)).Sum(s => s.Size), progress, Alive,
                then => _ifGivenUp = then, cancellationToken);
            foreach (var step in steps)
            {
                if (step.IsFolder)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!step.Exists) client.CreateDirectory(step.Remote);
                }
                else if (!skip.Contains(step.Remote))
                {
                    upload.Send(step.Local, step.Remote, step.Exists);
                }
            }
            return leftOut;
        }, cancellationToken);
    }

    private sealed record UploadStep(string Local, string Remote, bool IsFolder, bool Exists, long Size);

    private static void PlanUpload(SftpClient client, IReadOnlyList<string> locals, string remoteDir, bool remoteDirExists, int depth,
        List<UploadStep> steps, CancellationToken ct)
    {
        CheckDepth(remoteDir, depth); // a local folder can contain a junction to itself
        Func<string, bool> exists = remoteDirExists ? ExistsIn(client, remoteDir, locals.Count, ct) : _ => false;
        foreach (var local in locals)
        {
            ct.ThrowIfCancellationRequested();
            var name = Path.GetFileName(local.TrimEnd('\\', '/'));
            var remote = Combine(remoteDir, name);
            if (Directory.Exists(local))
            {
                var there = exists(name);
                steps.Add(new UploadStep(local, remote, true, there, 0));
                PlanUpload(client, Directory.EnumerateFileSystemEntries(local).ToList(), remote, there, depth + 1, steps, ct);
            }
            else
            {
                var info = new FileInfo(local);
                steps.Add(new UploadStep(local, remote, false, exists(name), info.Exists ? info.Length : 0));
            }
        }
    }

    /// <summary>Tells whether a name is taken in a folder on the server: by asking about each, or with many by listing the folder.</summary>
    private static Func<string, bool> ExistsIn(SftpClient client, string folder, int names, CancellationToken ct)
    {
        bool Ask(string name) => client.Exists(Combine(folder, name));
        if (names < 10) return Ask;
        List<string> there;
        try
        {
            there = ListFolder(client, folder, ct).Select(f => f.Name).ToList();
        }
        catch (SftpPermissionDeniedException)
        {
            return Ask; // a folder may be writable but not readable
        }
        var exact = there.ToHashSet(StringComparer.Ordinal);
        var anyCase = there.ToHashSet(StringComparer.OrdinalIgnoreCase);
        return name => exact.Contains(name) || (anyCase.Contains(name) && Ask(name)); // the server may ignore case
    }

    /// <summary>The paths not to write, if the answer was to skip them.</summary>
    private static HashSet<string> AskReplace(List<string> existing, int total, ReplacePrompt? replace, List<string> leftOut)
    {
        if (existing.Count == 0 || replace is null) return [];
        switch (replace(existing, total))
        {
            case ReplaceChoice.Replace:
                return [];
            case ReplaceChoice.Skip:
                leftOut.AddRange(existing.Select(e => $"{e} (already there)"));
                return existing.ToHashSet(StringComparer.Ordinal);
            default:
                throw new OperationCanceledException();
        }
    }

    /// <summary>
    /// Downloads remote files and folders (recursively) into <paramref name="localDirectory"/>. Returns what was left out:
    /// links that don't lead to a file, things that aren't files, and what <paramref name="replace"/> skipped.
    /// </summary>
    public Task<IReadOnlyList<string>> DownloadAsync(IEnumerable<RemoteEntry> entries, string localDirectory, IProgress<TransferProgress>? progress,
        CancellationToken cancellationToken = default, ReplacePrompt? replace = null)
    {
        var items = entries.ToList();
        return Run<IReadOnlyList<string>>(client =>
        {
            var plan = new DownloadPlan(client, cancellationToken);
            foreach (var e in items) plan.Add(e.FullPath, e.Name, e.IsDirectory, e.IsSymbolicLink, e.Size, localDirectory, 0);
            var skip = AskReplace(plan.Steps.Where(s => !s.IsFolder && File.Exists(s.Local)).Select(s => s.Local).ToList(),
                plan.Steps.Count(s => !s.IsFolder), replace, plan.LeftOut);

            long total = plan.Steps.Where(s => !skip.Contains(s.Local)).Sum(s => s.Size), done = 0;
            foreach (var step in plan.Steps)
            {
                if (step.IsFolder) Directory.CreateDirectory(step.Local);
                else if (!skip.Contains(step.Local))
                {
                    try
                    {
                        DownloadOne(client, step.Remote, step.Local, total, ref done, progress, cancellationToken);
                    }
                    catch (SftpException ex) when (step.IsLink)
                    {
                        plan.LeftOut.Add($"{step.Remote} (a link; {ex.Message})");
                    }
                }
            }
            return plan.LeftOut;
        }, cancellationToken);
    }

    private sealed record DownloadStep(string Remote, string Local, bool IsFolder, bool IsLink, long Size);

    /// <summary>What a download copies, and where to: worked out first, so it can ask about files in the way and know the total size.</summary>
    private sealed class DownloadPlan(SftpClient client, CancellationToken ct)
    {
        private readonly HashSet<string> _taken = new(StringComparer.OrdinalIgnoreCase); // as Windows sees names

        public List<DownloadStep> Steps { get; } = new();

        public List<string> LeftOut { get; } = new();

        public void Add(string remote, string name, bool isFolder, bool isLink, long size, string localDir, int depth)
        {
            ct.ThrowIfCancellationRequested();
            CheckDepth(remote, depth);
            var local = FreeName(localDir, SafeLocalName(name), isFolder);
            Steps.Add(new DownloadStep(remote, local, isFolder, isLink, size));
            if (!isFolder) return;
            foreach (var f in ListFolder(client, remote, ct))
            {
                if (f.IsSymbolicLink)
                {
                    var to = TryGet(client, f.FullName);
                    if (to is null) LeftOut.Add($"{f.FullName} (a link to nothing)");
                    else if (to.IsDirectory) LeftOut.Add($"{f.FullName} (a link to a folder)"); // which may contain this one
                    else if (IsSpecial(to.Attributes)) LeftOut.Add($"{f.FullName} (a link to something that isn't a file)");
                    else Add(f.FullName, f.Name, false, true, to.IsSymbolicLink ? 0 : to.Length, local, depth + 1);
                }
                else if (IsSpecial(f.Attributes)) LeftOut.Add($"{f.FullName} (not a file)"); // reading a pipe would wait for ever
                else Add(f.FullName, f.Name, f.IsDirectory, false, f.IsDirectory ? 0 : f.Length, local, depth + 1);
            }
        }

        /// <summary>Names that differ on the server can be the same on Windows (A.txt and a.txt): the second gets a number.</summary>
        private string FreeName(string dir, string name, bool isFolder)
        {
            for (int n = 1; ; n++)
            {
                var path = Path.Combine(dir, n == 1 ? name
                    : isFolder ? $"{name} ({n})"
                    : $"{Path.GetFileNameWithoutExtension(name)} ({n}){Path.GetExtension(name)}");
                if ((isFolder ? !File.Exists(path) : !Directory.Exists(path)) && _taken.Add(path)) return path;
            }
        }
    }

    /// <summary>Downloads one remote file to an exact local path, over a file that is there.</summary>
    public Task DownloadFileAsync(RemoteEntry entry, string localPath, IProgress<TransferProgress>? progress, CancellationToken cancellationToken = default) =>
        Run(client =>
        {
            long done = 0;
            DownloadOne(client, entry.FullPath, localPath, entry.Size, ref done, progress, cancellationToken);
            return true;
        }, cancellationToken);

    private void DownloadOne(SftpClient client, string remote, string local, long total, ref long done, IProgress<TransferProgress>? progress, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var temp = PartName(local);
        try
        {
            using (var target = new ProgressStream(new FileStream(temp, FileMode.CreateNew), Path.GetFileName(local), total, done, progress, ct, Alive))
            {
                _ifGivenUp = () =>
                {
                    target.Dispose();
                    TryDeleteLocal(temp);
                    return null;
                };
                client.DownloadFile(remote, target);
                done += target.Transferred;
            }
            File.Move(temp, local, overwrite: true);
            MarkDownloaded(local, client.ConnectionInfo.Host, remote);
        }
        finally
        {
            _ifGivenUp = null;
            TryDeleteLocal(temp);
        }
    }

    /// <summary>What to tell the user if the app ends while a transfer is still cleaning up. Null if nothing is at risk.</summary>
    public string? IfGivenUpNow() => _ifGivenUp?.Invoke();

    internal static void TryDeleteLocal(string path)
    {
        try { File.Delete(path); } catch { /* best effort */ }
    }

    /// <summary>A name for an unfinished download, next to the finished one, that can't be anyone else's file.</summary>
    internal static string PartName(string local) =>
        Path.Combine(Path.GetDirectoryName(Path.GetFullPath(local))!, $".{Guid.NewGuid():N}.part");

    /// <summary>
    /// Marks a downloaded file as coming from another computer (the "Mark of the Web"), as a browser does: Windows then
    /// asks before running it, SmartScreen checks it, and Office opens it in Protected View with macros blocked.
    /// </summary>
    public static void MarkDownloaded(string localPath, string host, string remotePath)
    {
        try
        {
            File.WriteAllText(localPath + ":Zone.Identifier",
                "[ZoneTransfer]\r\nZoneId=3\r\nHostUrl=sftp://" + host + remotePath + "\r\n");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            // FAT/exFAT drives and some network shares have no room for the mark: nothing to do.
        }
    }

    internal static ISftpFile? TryGet(SftpClient client, string path)
    {
        try { return client.Get(path); }
        catch (SftpPathNotFoundException) { return null; }
    }

    /// <summary>A device, pipe or socket. (A server that doesn't report types leaves them all out: that's a file.)</summary>
    internal static bool IsSpecial(SftpFileAttributes a) => a.IsBlockDevice || a.IsCharacterDevice || a.IsNamedPipe || a.IsSocket;

    private void Alive() => Interlocked.Exchange(ref _lastSign, Environment.TickCount64);

    private async Task<T> Run<T>(Func<SftpClient, T> work, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var task = Task.Run(() => work(_connection.Client), cancellationToken);
            await WaitUnlessStuck(task, cancellationToken).ConfigureAwait(false);
            return await task.ConfigureAwait(false);
        }
        catch (OperationCanceledException) { throw; }
        catch (SshSessionException) { throw; }
        catch (SftpPathNotFoundException ex) { throw new SshSessionException($"Not found: {ex.Message}", ex); }
        catch (SftpPermissionDeniedException ex) { throw new SshSessionException($"Permission denied: {ex.Message}", ex); }
        catch (Exception ex) { throw new SshSessionException(SshConnector.DescribeError(ex), ex); }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Waits for the work, which cleans up after itself when cancelled. If the server goes silent meanwhile, gives up the
    /// connection: SSH.NET would wait on, and Cancel must always come back.
    /// </summary>
    private async Task WaitUnlessStuck(Task work, CancellationToken cancellationToken)
    {
        try
        {
            await work.WaitAsync(cancellationToken).ConfigureAwait(false);
            return;
        }
        catch (OperationCanceledException) when (!work.IsCompleted)
        {
        }

        Alive();
        while (!work.IsCompleted)
        {
            if (Environment.TickCount64 - Interlocked.Read(ref _lastSign) > CancelPatience.TotalMilliseconds)
            {
                _abandoned = true;
                _ = Task.Run(_connection.Dispose); // which can itself wait for the server
                _ = work.ContinueWith(t => t.Exception, TaskScheduler.Default); // nobody else looks at it
                if (_ifGivenUp?.Invoke() is { } message) throw new SshSessionException(message);
                throw new OperationCanceledException(cancellationToken);
            }
            await Task.WhenAny(work, Task.Delay(200, CancellationToken.None)).ConfigureAwait(false);
        }
    }

    private static RemoteEntry ToEntry(ISftpFile f, bool isDirectory) =>
        new(f.Name, f.FullName, isDirectory, f.IsSymbolicLink, isDirectory ? 0 : f.Length, f.LastWriteTime, PermissionString(f, isDirectory));

    private static string PermissionString(ISftpFile f, bool isDirectory)
    {
        char T(bool b, char c) => b ? c : '-';
        return (f.IsSymbolicLink ? 'l' : isDirectory ? 'd' : '-').ToString() +
               T(f.OwnerCanRead, 'r') + T(f.OwnerCanWrite, 'w') + T(f.OwnerCanExecute, 'x') +
               T(f.GroupCanRead, 'r') + T(f.GroupCanWrite, 'w') + T(f.GroupCanExecute, 'x') +
               T(f.OthersCanRead, 'r') + T(f.OthersCanWrite, 'w') + T(f.OthersCanExecute, 'x');
    }

    public static string Combine(string dir, string name) =>
        dir.EndsWith('/') ? dir + name : dir + "/" + name;

    public static string Parent(string path)
    {
        var p = path.TrimEnd('/');
        if (p.Length == 0) return "/";
        var i = p.LastIndexOf('/');
        return i <= 0 ? "/" : p[..i];
    }

    /// <summary>Collapses "." and ".." in an absolute POSIX path.</summary>
    public static string Normalize(string path)
    {
        var stack = new List<string>();
        foreach (var part in path.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (part == ".") continue;
            if (part == "..") { if (stack.Count > 0) stack.RemoveAt(stack.Count - 1); continue; }
            stack.Add(part);
        }
        return "/" + string.Join('/', stack);
    }

    /// <summary>
    /// Makes a remote name safe as a Windows file name: no path characters, no invisible formatting characters (a
    /// right-to-left override can make <c>report[U+202E]fdp.exe</c> look like <c>reportexe.pdf</c>), and no device names
    /// such as CON or NUL.
    /// </summary>
    public static string SafeLocalName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var safe = new string(name
                .Where(c => char.GetUnicodeCategory(c) != System.Globalization.UnicodeCategory.Format)
                .Select(c => invalid.Contains(c) ? '_' : c).ToArray())
            .TrimEnd('.', ' ');
        if (safe.Length == 0) return "_";
        var stem = safe.Split('.')[0].TrimEnd(' ').ToUpperInvariant();
        return ReservedNames.Contains(stem) ? "_" + safe : safe;
    }

    private static readonly HashSet<string> ReservedNames = new(
        new[] { "CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$" }
            .Concat(Enumerable.Range(0, 10).SelectMany(i => new[] { "COM" + i, "LPT" + i }))
            .Concat(new[] { "COM¹", "COM²", "COM³", "LPT¹", "LPT²", "LPT³" }));

    public void Dispose()
    {
        _connection.Dispose();
    }
}

/// <summary>SCP for servers without SFTP: copy one file each way. Each call uses its own connection.
/// Paths are shell-quoted so a file name can never inject a command on the server.
/// An upload writes over a file that is there as it goes: SCP can't rename, or tell whether there is one.</summary>
public static class ScpTransfer
{
    public static async Task UploadAsync(SshConnectOptions options, IHostKeyVerifier verifier, string localFile, string remotePath,
        IProgress<TransferProgress>? progress, CancellationToken cancellationToken = default)
    {
        var name = Path.GetFileName(localFile);
        var target = string.IsNullOrWhiteSpace(remotePath) ? name
            : remotePath.EndsWith('/') ? remotePath + name
            : remotePath;
        await CopyAsync(options, verifier, "SCP upload failed", client =>
        {
            using var source = new ProgressStream(File.OpenRead(localFile), name, new FileInfo(localFile).Length, 0, progress, cancellationToken);
            client.Upload(source, target);
        }, cancellationToken).ConfigureAwait(false);
    }

    public static async Task DownloadAsync(SshConnectOptions options, IHostKeyVerifier verifier, string remotePath, string localFile,
        IProgress<TransferProgress>? progress, CancellationToken cancellationToken = default)
    {
        var temp = SftpSession.PartName(localFile);
        try
        {
            // Closed here too, or a copy that was given up would keep the file open.
            using (var target = new ProgressStream(new FileStream(temp, FileMode.CreateNew), Path.GetFileName(localFile), 0, 0, progress, cancellationToken))
                await CopyAsync(options, verifier, "SCP download failed", client => client.Download(remotePath, target), cancellationToken).ConfigureAwait(false);
            File.Move(temp, localFile, overwrite: true);
            SftpSession.MarkDownloaded(localFile, options.Host.Trim(), remotePath);
        }
        finally
        {
            SftpSession.TryDeleteLocal(temp);
        }
    }

    /// <summary>
    /// Connects and copies. Stops waiting when cancelled or when the connection drops: SSH.NET's SCP would wait for the
    /// server's next answer for ever.
    /// </summary>
    private static async Task CopyAsync(SshConnectOptions options, IHostKeyVerifier verifier, string failed, Action<ScpClient> copy, CancellationToken ct)
    {
        var dropped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = dropped.Task.ContinueWith(t => t.Exception, TaskScheduler.Default); // it may never be waited for
        var connecting = SshConnector.ConnectAsync(options, verifier, info => new ScpClient(info, RemotePathTransformation.ShellQuote),
            client => client.ErrorOccurred += (_, e) => dropped.TrySetException(e.Exception), ct);
        SshConnection<ScpClient> connection;
        try
        {
            connection = await connecting.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (Exception) when (ct.IsCancellationRequested)
        {
            _ = connecting.ContinueWith(t =>
            {
                if (t.IsCompletedSuccessfully) t.Result.Dispose();
                else _ = t.Exception;
            }, TaskScheduler.Default);
            throw new OperationCanceledException(ct);
        }

        // Its own thread: one that is given up can stay blocked.
        var copying = Task.Factory.StartNew(() => copy(connection.Client), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        _ = copying.ContinueWith(t => t.Exception, TaskScheduler.Default);
        try
        {
            await FinishAsync(copying, dropped.Task, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            ct.ThrowIfCancellationRequested();
            throw new SshSessionException($"{failed}: {SshConnector.DescribeError(ex)}", ex);
        }
        finally
        {
            _ = Task.Run(connection.Dispose); // which can itself wait for the server
        }
    }

    /// <summary>Waits for the copy, or for the loss of the connection if it doesn't end by itself then.</summary>
    internal static async Task FinishAsync(Task copying, Task dropped, CancellationToken ct)
    {
        if (await Task.WhenAny(copying, dropped).WaitAsync(ct).ConfigureAwait(false) != copying)
        {
            // Some devices close the connection right after the last byte: a copy that is complete gets to say so.
            await Task.WhenAny(copying, Task.Delay(2000, ct)).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
        }
        await (copying.IsCompleted ? copying : dropped).ConfigureAwait(false);
    }
}
