using System;
using System.IO;
using System.Security;
using System.Threading;
using System.Threading.Tasks;
using Arivi.MetaInfo;
using Microsoft.Win32.SafeHandles;

namespace Arivi.Storage;

/// <summary>
/// Stores a torrent's content in real files. One byte range of the torrent can span several files;
/// this class splits each read or write at the file boundaries. It uses offset-based
/// <see cref="RandomAccess"/> I/O, so concurrent operations need no locking and no seeking.
/// Never throws: I/O failures are returned as failed <see cref="IoResult"/>s.
/// </summary>
public sealed class DiskPieceStore : IPieceStore, IDisposable
{
    private readonly TorrentFile[] _files;          // only non-empty files, in torrent order
    private readonly SafeFileHandle[] _handles;     // parallel to _files
    private readonly long _totalLength;

    private DiskPieceStore(TorrentFile[] files, SafeFileHandle[] handles, long totalLength, bool isNew)
    {
        _files = files;
        _handles = handles;
        _totalLength = totalLength;
        IsNew = isNew;
    }

    public bool IsNew { get; }

    /// <summary>
    /// Creates directories and files under <paramref name="rootDirectory"/> (preallocating each file to its full size)
    /// and opens them. A multi-file torrent goes in a subdirectory named after the torrent.
    /// </summary>
    public static IoResult TryOpen(Torrent torrent, string rootDirectory, out DiskPieceStore store)
    {
        store = null;

        var files = new System.Collections.Generic.List<TorrentFile>();
        var handles = new System.Collections.Generic.List<SafeFileHandle>();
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
                    return Abort(handles, $"File path escapes the download directory: {file.Path}");

                Directory.CreateDirectory(Path.GetDirectoryName(full));
                isNew &= !File.Exists(full);

                SafeFileHandle handle = File.OpenHandle(
                    full, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read, FileOptions.Asynchronous);

                if (RandomAccess.GetLength(handle) < file.Length)
                    RandomAccess.SetLength(handle, file.Length);

                if (file.Length == 0)
                {
                    handle.Dispose();   // created on disk, but there is never any data to read or write
                    continue;
                }

                files.Add(file);
                handles.Add(handle);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
                                       or NotSupportedException or SecurityException)
        {
            return Abort(handles, $"Cannot open storage: {ex.Message}");
        }

        store = new DiskPieceStore(files.ToArray(), handles.ToArray(), torrent.TotalLength, isNew);
        return IoResult.Ok;
    }

    private static IoResult Abort(System.Collections.Generic.List<SafeFileHandle> handles, string error)
    {
        foreach (SafeFileHandle handle in handles)
            handle.Dispose();

        return IoResult.Fail(error);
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

                await RandomAccess.WriteAsync(_handles[index], data[..count], within, cancellationToken).ConfigureAwait(false);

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

                // RandomAccess may return fewer bytes than asked for, so loop until the segment is full.
                int done = 0;
                while (done < count)
                {
                    int read = await RandomAccess.ReadAsync(
                        _handles[index], destination.Slice(done, count - done), within + done, cancellationToken).ConfigureAwait(false);

                    if (read == 0)
                        return IoResult.Fail("Unexpected end of file");

                    done += read;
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

    public void Dispose()
    {
        foreach (SafeFileHandle handle in _handles)
            handle.Dispose();
    }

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
