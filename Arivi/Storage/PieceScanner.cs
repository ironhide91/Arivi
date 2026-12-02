using System;
using System.Buffers;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Arivi.MetaInfo;
using Arivi.Wire;

namespace Arivi.Storage;

/// <summary>Finds which pieces of a torrent are already present and correct in a store (used to resume).</summary>
public static class PieceScanner
{
    /// <summary>
    /// Hashes every piece in the store and returns the set whose SHA-1 matches the torrent.
    /// A piece that cannot be read counts as missing. If cancelled, returns what was verified so far.
    /// </summary>
    public static async ValueTask<Bitfield> ScanAsync(Torrent torrent, IPieceStore store, CancellationToken cancellationToken = default)
    {
        var have = new Bitfield(torrent.PieceCount);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(torrent.PieceLength);
        byte[] hash = new byte[PieceHashes.HashLength];

        try
        {
            for (int piece = 0; piece < torrent.PieceCount && !cancellationToken.IsCancellationRequested; piece++)
            {
                int size = torrent.GetPieceSize(piece);
                IoResult read = await store.ReadAsync((long)piece * torrent.PieceLength, buffer.AsMemory(0, size), cancellationToken)
                    .ConfigureAwait(false);

                if (!read.Success)
                    continue;

                SHA1.HashData(buffer.AsSpan(0, size), hash);
                if (torrent.Pieces.Matches(piece, hash))
                    have.Set(piece);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        return have;
    }
}
