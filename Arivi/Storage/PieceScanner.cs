using System;
using System.Buffers;
using System.Collections.Generic;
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
                if (await IsValidAsync(torrent, store, piece, buffer, hash, cancellationToken).ConfigureAwait(false))
                    have.Set(piece);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        return have;
    }

    /// <summary>
    /// Re-hashes a few of the pieces <paramref name="claimed"/> to be present, spread evenly across them (always including
    /// the first and last). Used to decide whether saved resume data can be trusted without hashing the whole torrent:
    /// one bad piece means the claim is not to be believed. True if every sampled piece is intact (or none are claimed).
    /// </summary>
    public static async ValueTask<bool> SpotCheckAsync(
        Torrent torrent, IPieceStore store, Bitfield claimed, int samples, CancellationToken cancellationToken = default)
    {
        var present = new List<int>();
        for (int piece = 0; piece < claimed.Length; piece++)
        {
            if (claimed.Get(piece))
                present.Add(piece);
        }

        if (present.Count == 0)
            return true;

        int take = Math.Min(Math.Max(samples, 1), present.Count);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(torrent.PieceLength);
        byte[] hash = new byte[PieceHashes.HashLength];

        try
        {
            for (int k = 0; k < take; k++)
            {
                int piece = present[take == 1 ? 0 : (int)((long)k * (present.Count - 1) / (take - 1))];

                if (!await IsValidAsync(torrent, store, piece, buffer, hash, cancellationToken).ConfigureAwait(false))
                    return false;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        return true;
    }

    private static async ValueTask<bool> IsValidAsync(
        Torrent torrent, IPieceStore store, int piece, byte[] buffer, byte[] hash, CancellationToken cancellationToken)
    {
        int size = torrent.GetPieceSize(piece);
        IoResult read = await store.ReadAsync((long)piece * torrent.PieceLength, buffer.AsMemory(0, size), cancellationToken)
            .ConfigureAwait(false);

        if (!read.Success)
            return false;     // an unreadable piece counts as missing

        SHA1.HashData(buffer.AsSpan(0, size), hash);
        return torrent.Pieces.Matches(piece, hash);
    }
}
