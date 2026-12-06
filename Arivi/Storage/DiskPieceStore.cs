using System;
using System.Collections.Generic;
using System.IO;
using System.Security;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Arivi.MetaInfo;
using Microsoft.Win32.SafeHandles;

namespace Arivi.Storage;

/// <summary>
/// Stores a torrent's content in real files. One byte range of the torrent can span several files;
/// this class splits each read or write at the file boundaries. It uses offset-based
/// <see cref="RandomAccess"/> I/O, so concurrent operations need no locking and no seeking.
/// <para>
/// Files are created and preallocated up front, but only a bounded number are held open at once
/// (<c>maxOpenFiles</c>, least recently used closed first), so torrents with thousands of files work within OS handle limits.
/// </para>
/// Never throws: I/O failures are returned as failed <see cref="IoResult"/>s.
/// </summary>
public sealed class DiskPieceStore : IPieceStore, IDisposable
{
    /// <summary>Default for <c>maxOpenFiles</c>: comfortably below typical OS limits, well above what one torrent touches at once.</summary>
    public const int DefaultMaxOpenFiles = 64;

    private readonly TorrentFile[] _files;          // only non-empty files, in torrent order
    private readonly string[] _paths;               // parallel to _files
    private readonly FileHandleCache _handles;
    private readonly long _totalLength;

    private DiskPieceStore(TorrentFile[] files, string[] paths, long totalLength, bool isNew, int maxOpenFiles)
    {
        _files = files;
        _paths = paths;
        _totalLength = totalLength;
        IsNew = isNew;
        _handles = new FileHandleCache(maxOpenFiles, OpenFile);
    }

    public bool IsNew { get; }

    /// <summary>How many files are currently held open.</summary>
    public int OpenFileCount => _handles.OpenCount;

    /// <summary>
    /// Creates directories and files under <paramref name="rootDirectory"/> (preallocating each file to its full size).
    /// A multi-file torrent goes in a subdirectory named after the torrent.
    /// </summary>
    public static IoResult TryOpen(Torrent torrent, string rootDirectory, out DiskPieceStore store, int maxOpenFiles = DefaultMaxOpenFiles)
    {
        store = null;

        var files = new List<TorrentFile>();
        var paths = new List<string>();
        bool isNew = true;

        try
        {
            string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rootDirectory)) + Path.DirectorySeparatorChar;

            foreach (TorrentFile file in torrent.Files)
            {
                string relative = torrent.IsSingleFile ? file.Path : Path.Combine(torrent.Name, file.Path);
                string full = Path.GetFullPath(Path.Combine(root, relative));

                // Names are validated by the torrent reader; this is a second line of defence against escaping the root.
                if (!full.StartsWith(root, StringComparison.Ordinal))
                    return IoResult.Fail($"File path escapes the download directory: {file.Path}");

                Directory.CreateDirectory(Path.GetDirectoryName(full));
                isNew &= !File.Exists(full);

                // Create and preallocate now (this also surfaces permission and disk-space problems early),
                // then close: the handle cache reopens files on demand.
                using (SafeFileHandle handle = File.OpenHandle(full, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read))
                {
                    if (RandomAccess.GetLength(handle) < file.Length)
                        RandomAccess.SetLength(handle, file.Length);
                }

                if (file.Length == 0)
                    continue;   // created on disk, but there is never any data to read or write

                files.Add(file);
                paths.Add(full);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
                                       or NotSupportedException or SecurityException)
        {
            return IoResult.Fail($"Cannot open storage: {ex.Message}");
        }

        store = new DiskPieceStore(files.ToArray(), paths.ToArray(), torrent.TotalLength, isNew, maxOpenFiles);
        return IoResult.Ok;
    }

    public async ValueTask<IoResult> WriteAsync(long offset, ReadOnlyMemory<byte> data, CancellationToken cancellationToken = default)
    {
        if (!InRange(offset, data.Length))
            return IoResult.Fail("Write is outside the torrent's byte range");

        try
        {
            int index = FindFile(offset);
            while (!data.IsEmpty)
            {
                long within = offset - _files[index].Offset;
                int count = (int)Math.Min(data.Length, _files[index].Length - within);

                using (FileHandleCache.Lease lease = _handles.Acquire(index))
                {
                    lease.MarkDirty();
                    await RandomAccess.WriteAsync(lease.Handle, data[..count], within, cancellationToken).ConfigureAwait(false);
                }

                data = data[count..];
                offset += count;
                index++;
            }

            return IoResult.Ok;
        }
        catch (Exception ex) when (IsExpected(ex))
        {
            return IoResult.Fail($"Write failed: {ex.Message}");
        }
    }

    public async ValueTask<IoResult> ReadAsync(long offset, Memory<byte> destination, CancellationToken cancellationToken = default)
    {
        if (!InRange(offset, destination.Length))
            return IoResult.Fail("Read is outside the torrent's byte range");

        try
        {
            int index = FindFile(offset);
            while (!destination.IsEmpty)
            {
                long within = offset - _files[index].Offset;
                int count = (int)Math.Min(destination.Length, _files[index].Length - within);

                using (FileHandleCache.Lease lease = _handles.Acquire(index))
                {
                    // RandomAccess may return fewer bytes than asked for, so loop until the segment is full.
                    int done = 0;
                    while (done < count)
                    {
                        int read = await RandomAccess.ReadAsync(
                            lease.Handle, destination.Slice(done, count - done), within + done, cancellationToken).ConfigureAwait(false);

                        if (read == 0)
                            return IoResult.Fail("Unexpected end of file");

                        done += read;
                    }
                }

                destination = destination[count..];
                offset += count;
                index++;
            }

            return IoResult.Ok;
        }
        catch (Exception ex) when (IsExpected(ex))
        {
            return IoResult.Fail($"Read failed: {ex.Message}");
        }
    }

    /// <summary>
    /// Flushes every file with unflushed writes to disk, including ones the handle cache has since closed, then closes
    /// idle handles so file metadata (last-write times) is final.
    /// </summary>
    public async ValueTask<IoResult> FlushAsync(CancellationToken cancellationToken = default)
    {
        (List<FileHandleCache.Lease> open, int[] closed) = _handles.TakeUnflushed();

        try
        {
            // fsync blocks, so keep it off the caller's thread.
            await Task.Run(() =>
            {
                foreach (FileHandleCache.Lease lease in open)
                    RandomAccess.FlushToDisk(lease.Handle);

                foreach (int index in closed)
                {
                    // A file closed while it had unflushed writes: reopen it just to flush it.
                    using SafeFileHandle handle = OpenFile(index);
                    RandomAccess.FlushToDisk(handle);
                }
            }, cancellationToken).ConfigureAwait(false);

            return IoResult.Ok;
        }
        catch (Exception ex) when (IsExpected(ex))
        {
            _handles.Requeue(open, closed);      // nothing is lost: the next flush tries again
            return IoResult.Fail($"Flush failed: {ex.Message}");
        }
        finally
        {
            foreach (FileHandleCache.Lease lease in open)
                lease.Dispose();

            _handles.CloseIdle();
        }
    }

    public string Fingerprint()
    {
        try
        {
            var description = new StringBuilder();

            for (int i = 0; i < _files.Length; i++)
            {
                var info = new FileInfo(_paths[i]);
                if (!info.Exists)
                    return null;

                description.Append(_files[i].Path).Append('|').Append(info.Length).Append('|').Append(info.LastWriteTimeUtc.Ticks).Append('\n');
            }

            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(description.ToString())));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    public void Dispose() => _handles.Dispose();

    private SafeFileHandle OpenFile(int index) =>
        File.OpenHandle(_paths[index], FileMode.Open, FileAccess.ReadWrite, FileShare.Read, FileOptions.Asynchronous);

    private bool InRange(long offset, int length) => offset >= 0 && offset <= _totalLength - length;

    // Last non-empty file whose start is <= offset. Callers have already checked the range, and files are contiguous.
    private int FindFile(long offset)
    {
        int low = 0, high = _files.Length - 1;
        while (low < high)
        {
            int mid = (low + high + 1) >> 1;
            if (_files[mid].Offset <= offset)
                low = mid;
            else
                high = mid - 1;
        }

        return low;
    }

    private static bool IsExpected(Exception ex) =>
        ex is IOException or ObjectDisposedException or UnauthorizedAccessException
            or NotSupportedException or OperationCanceledException;
}
