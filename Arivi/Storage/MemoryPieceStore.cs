using System;
using System.Threading;
using System.Threading.Tasks;
using Arivi.MetaInfo;

namespace Arivi.Storage;

/// <summary>An in-memory store: for tests, tools, and anything that should not touch the disk.</summary>
public sealed class MemoryPieceStore : IPieceStore
{
    private readonly byte[] _data;

    /// <param name="initialContent">Existing content to start from (copied). Empty means a fresh, empty store.</param>
    public MemoryPieceStore(Torrent torrent, ReadOnlySpan<byte> initialContent = default)
    {
        _data = new byte[torrent.TotalLength];
        initialContent[..(int)Math.Min(initialContent.Length, _data.Length)].CopyTo(_data);
        IsNew = initialContent.IsEmpty;
    }

    public bool IsNew { get; }

    public ReadOnlyMemory<byte> Content => _data;

    public ValueTask<IoResult> WriteAsync(long offset, ReadOnlyMemory<byte> data, CancellationToken cancellationToken = default)
    {
        if (!InRange(offset, data.Length))
            return new ValueTask<IoResult>(IoResult.Fail("Write is outside the torrent's byte range"));

        data.CopyTo(_data.AsMemory((int)offset));
        return new ValueTask<IoResult>(IoResult.Ok);
    }

    public ValueTask<IoResult> ReadAsync(long offset, Memory<byte> destination, CancellationToken cancellationToken = default)
    {
        if (!InRange(offset, destination.Length))
            return new ValueTask<IoResult>(IoResult.Fail("Read is outside the torrent's byte range"));

        _data.AsMemory((int)offset, destination.Length).CopyTo(destination);
        return new ValueTask<IoResult>(IoResult.Ok);
    }

    public ValueTask<IoResult> FlushAsync(CancellationToken cancellationToken = default) => new(IoResult.Ok);

    // Memory has no files to inspect; the length at least distinguishes stores of different torrents.
    public string Fingerprint() => $"memory:{_data.Length}";

    private bool InRange(long offset, int length) => offset >= 0 && offset <= _data.Length - length;
}
