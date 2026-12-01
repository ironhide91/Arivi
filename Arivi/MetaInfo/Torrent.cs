using System;
using System.Collections.Generic;

namespace FlyingRaijin.Engine.MetaInfo;

/// <summary>
/// A validated, immutable view of a .torrent file (BEP 3). Create it with <see cref="TorrentReader"/>.
/// Every instance satisfies: PieceLength &gt; 0, at least one file, TotalLength &gt; 0, and
/// PieceCount == ceil(TotalLength / PieceLength).
/// </summary>
public sealed class Torrent
{
    internal Torrent(
        string announceUrl,
        IReadOnlyList<IReadOnlyList<string>> trackerTiers,
        DateTimeOffset? creationDate,
        string comment,
        string createdBy,
        string name,
        int pieceLength,
        bool isPrivate,
        PieceHashes pieces,
        IReadOnlyList<TorrentFile> files,
        long totalLength,
        bool isSingleFile,
        InfoHash infoHash)
    {
        AnnounceUrl = announceUrl;
        TrackerTiers = trackerTiers;
        CreationDate = creationDate;
        Comment = comment;
        CreatedBy = createdBy;
        Name = name;
        PieceLength = pieceLength;
        IsPrivate = isPrivate;
        Pieces = pieces;
        Files = files;
        TotalLength = totalLength;
        IsSingleFile = isSingleFile;
        InfoHash = infoHash;
    }

    /// <summary>Primary tracker URL; empty if absent. Per BEP 12, prefer <see cref="TrackerTiers"/> when it is non-empty.</summary>
    public string AnnounceUrl { get; }

    /// <summary>Backup trackers grouped by tier (BEP 12). Malformed tiers and entries are skipped. Empty if absent.</summary>
    public IReadOnlyList<IReadOnlyList<string>> TrackerTiers { get; }

    /// <summary>Null if absent or out of range.</summary>
    public DateTimeOffset? CreationDate { get; }

    public string Comment { get; }
    public string CreatedBy { get; }

    /// <summary>Suggested file name (single-file) or root directory name (multi-file).</summary>
    public string Name { get; }

    /// <summary>Bytes per piece; every piece except the last has exactly this size.</summary>
    public int PieceLength { get; }

    /// <summary>BEP 27 private flag: peers must come from the tracker only (no DHT or peer exchange).</summary>
    public bool IsPrivate { get; }

    public PieceHashes Pieces { get; }
    public int PieceCount => Pieces.Count;

    public IReadOnlyList<TorrentFile> Files { get; }
    public long TotalLength { get; }
    public bool IsSingleFile { get; }

    public InfoHash InfoHash { get; }

    /// <summary>Size of piece <paramref name="index"/>; the last piece is usually shorter. 0 for an out-of-range index.</summary>
    public int GetPieceSize(int index)
    {
        if ((uint)index >= (uint)PieceCount)
            return 0;

        return index == PieceCount - 1
            ? (int)(TotalLength - (long)index * PieceLength)
            : PieceLength;
    }
}
