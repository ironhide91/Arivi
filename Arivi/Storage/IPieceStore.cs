using System;
using System.Threading;
using System.Threading.Tasks;

namespace Arivi.Storage;

/// <summary>Outcome of a storage operation. Storage never throws: I/O problems come back as a failed result.</summary>
public readonly record struct IoResult(bool Success, string Error)
{
    public static IoResult Ok => new(true, null);

    public static IoResult Fail(string error) => new(false, error);
}

/// <summary>
/// Random access to a torrent's content as one contiguous byte range, however it maps onto files.
/// Offsets are positions in that range (piece index * piece length + offset within the piece).
/// </summary>
public interface IPieceStore
{
    /// <summary>True when no data existed before this store was opened, so there is nothing to verify on startup.</summary>
    bool IsNew { get; }

    ValueTask<IoResult> WriteAsync(long offset, ReadOnlyMemory<byte> data, CancellationToken cancellationToken = default);

    /// <summary>Fills <paramref name="destination"/> completely, or fails.</summary>
    ValueTask<IoResult> ReadAsync(long offset, Memory<byte> destination, CancellationToken cancellationToken = default);
}
