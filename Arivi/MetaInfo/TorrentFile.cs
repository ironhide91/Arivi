namespace FlyingRaijin.Engine.MetaInfo;

/// <summary>
/// One file inside the torrent's single contiguous byte stream.
/// </summary>
public sealed record TorrentFile(
    string Path,
    long Length,
    long Offset,
    int FirstPiece,
    int LastPiece,
    string Md5Checksum);
