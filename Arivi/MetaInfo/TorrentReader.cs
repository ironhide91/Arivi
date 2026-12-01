using System;
using System.Collections.Generic;
using Arivi.Bencode;

namespace Arivi.MetaInfo;

/// <summary>
/// Validates a parsed bencode document and turns it into a <see cref="Torrent"/>.
/// Never throws: every problem is reported through the <c>error</c> out parameter.
/// </summary>
public static class TorrentReader
{
    // File data collected before offsets and piece indices are known.
    private readonly record struct FileEntry(string Path, long Length, string Md5Checksum);

    public static bool TryRead(BencodeDocument document, out Torrent torrent, out string error)
    {
        torrent = null;

        if (document is null)
            return Fail("Document is null", out error);

        if (document.Root is not BDictionary root)
            return Fail("Root value must be a dictionary", out error);

        // HasInfoDictionary means the parser saw a root "info" dictionary, so the info-hash is computable.
        if (!document.HasInfoDictionary || !root.TryGetValue("info", out BDictionary info))
            return Fail("Missing \"info\" dictionary", out error);

        if (!info.TryGetValue("piece length", out BInteger pieceLengthValue) || pieceLengthValue.Value is <= 0 or > int.MaxValue)
            return Fail("Missing or invalid \"piece length\"", out error);
        int pieceLength = (int)pieceLengthValue.Value;

        if (!info.TryGetValue("pieces", out BString pieces) ||
            pieces.Bytes.IsEmpty ||
            pieces.Bytes.Length % PieceHashes.HashLength != 0)
            return Fail("Missing or invalid \"pieces\" (must be a non-empty multiple of 20 bytes)", out error);

        if (!info.TryGetValue("name", out BString nameValue) || !IsSafePathComponent(nameValue.Utf8String))
            return Fail("Missing or unsafe \"name\"", out error);
        string name = nameValue.Utf8String;

        // A "files" list means multi-file; otherwise "length" describes the one file.
        bool isSingleFile = !info.TryGetValue("files", out BList fileList);
        bool filesOk = isSingleFile
            ? TryReadSingleFile(info, name, out List<FileEntry> entries, out error)
            : TryReadMultiFiles(fileList, out entries, out error);
        if (!filesOk)
            return false;

        // Total size, guarding against overflow from hostile length values.
        long totalLength = 0;
        foreach (FileEntry entry in entries)
        {
            if (entry.Length > long.MaxValue - totalLength)
                return Fail("Total length overflows", out error);

            totalLength += entry.Length;
        }

        if (totalLength == 0)
            return Fail("Torrent has no content", out error);

        // The piece count is fully determined by the sizes; a mismatch means a corrupt or lying file.
        long expectedPieces = (totalLength - 1) / pieceLength + 1;
        if (pieces.Bytes.Length / PieceHashes.HashLength != expectedPieces)
            return Fail("Number of piece hashes does not match the total length", out error);

        torrent = new Torrent(
            announceUrl: root.GetString("announce"),
            trackerTiers: ReadTrackerTiers(root),
            creationDate: ReadCreationDate(root),
            comment: root.GetString("comment"),
            createdBy: root.GetString("created by"),
            name: name,
            pieceLength: pieceLength,
            isPrivate: info.TryGetValue("private", out BInteger flag) && flag.Value == 1,
            pieces: new PieceHashes(pieces.Bytes),
            files: BuildFiles(entries, pieceLength),
            totalLength: totalLength,
            isSingleFile: isSingleFile,
            infoHash: new InfoHash(document.ComputeInfoHash()));

        error = null;
        return true;
    }

    // Single-file layout: "length" (and optional "md5sum") live directly in info.
    private static bool TryReadSingleFile(BDictionary info, string name, out List<FileEntry> entries, out string error)
    {
        entries = null;

        if (!info.TryGetValue("length", out BInteger length) || length.Value < 0)
            return Fail("Missing or invalid \"length\"", out error);

        entries = [new FileEntry(name, length.Value, info.GetString("md5sum"))];
        error = null;
        return true;
    }

    // Multi-file layout: info.files is a list of { length, path: [dir..., file], md5sum? }.
    private static bool TryReadMultiFiles(BList fileList, out List<FileEntry> entries, out string error)
    {
        entries = null;

        if (fileList.Count == 0)
            return Fail("\"files\" is empty", out error);

        var result = new List<FileEntry>(fileList.Count);

        foreach (BValue item in fileList)
        {
            if (item is not BDictionary file)
                return Fail("Each entry in \"files\" must be a dictionary", out error);

            if (!file.TryGetValue("length", out BInteger length) || length.Value < 0)
                return Fail("File entry has a missing or invalid \"length\"", out error);

            if (!TryReadPath(file, out string path))
                return Fail("File entry has a missing or unsafe \"path\"", out error);

            result.Add(new FileEntry(path, length.Value, file.GetString("md5sum")));
        }

        entries = result;
        error = null;
        return true;
    }

    // Joins path components with '/'. Rejects anything that could escape the download directory.
    private static bool TryReadPath(BDictionary file, out string path)
    {
        path = null;

        if (!file.TryGetValue("path", out BList parts) || parts.Count == 0)
            return false;

        var components = new string[parts.Count];
        for (int i = 0; i < components.Length; i++)
        {
            if (parts[i] is not BString part || !IsSafePathComponent(part.Utf8String))
                return false;

            components[i] = part.Utf8String;
        }

        path = string.Join('/', components);
        return true;
    }

    // Rejects "", ".", ".." and separators, which would allow writing outside the target directory.
    private static bool IsSafePathComponent(string component) =>
        component.Length > 0 &&
        component is not ("." or "..") &&
        component.AsSpan().IndexOfAny('/', '\\', '\0') < 0;

    // Offsets are cumulative. All arithmetic is safe: totals were checked for overflow and the
    // piece count was validated, so every piece index fits in an int.
    private static List<TorrentFile> BuildFiles(List<FileEntry> entries, int pieceLength)
    {
        var files = new List<TorrentFile>(entries.Count);
        long offset = 0;

        foreach (FileEntry entry in entries)
        {
            int firstPiece = (int)(offset / pieceLength);
            int lastPiece = entry.Length == 0
                ? firstPiece - 1
                : (int)((offset + entry.Length - 1) / pieceLength);

            files.Add(new TorrentFile(entry.Path, entry.Length, offset, firstPiece, lastPiece, entry.Md5Checksum));
            offset += entry.Length;
        }

        return files;
    }

    // Lenient on purpose: a bad tier or tracker entry is skipped rather than discarding the whole list.
    private static IReadOnlyList<IReadOnlyList<string>> ReadTrackerTiers(BDictionary root)
    {
        if (!root.TryGetValue("announce-list", out BList list))
            return Array.Empty<IReadOnlyList<string>>();

        var tiers = new List<IReadOnlyList<string>>();

        foreach (BValue item in list)
        {
            if (item is not BList tier)
                continue;

            var trackers = new List<string>();
            foreach (BValue tracker in tier)
            {
                if (tracker is BString { Bytes.IsEmpty: false } url)
                    trackers.Add(url.Utf8String);
            }

            if (trackers.Count > 0)
                tiers.Add(trackers);
        }

        return tiers;
    }

    // DateTimeOffset.FromUnixTimeSeconds throws outside this range, so check first.
    private static DateTimeOffset? ReadCreationDate(BDictionary root) =>
        root.TryGetValue("creation date", out BInteger seconds) &&
        seconds.Value is >= -62135596800L and <= 253402300799L
            ? DateTimeOffset.FromUnixTimeSeconds(seconds.Value)
            : null;

    private static bool Fail(string message, out string error)
    {
        error = message;
        return false;
    }
}
