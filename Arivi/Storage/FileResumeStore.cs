using System;
using System.Buffers.Binary;
using System.IO;
using System.Security;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Arivi.MetaInfo;
using Arivi.Wire;

namespace Arivi.Storage;

/// <summary>
/// Keeps one small file per torrent in a directory, named after the torrent's info-hash.
/// <para>
/// Layout: magic "ARIVIRSM", format version, info-hash, piece count, the content fingerprint, the verified-piece bitmap
/// (exactly as it travels in a Bitfield message), then a SHA-256 of everything before it. Anything that does not check
/// out (wrong magic or version, another torrent, a different fingerprint, a bad checksum, a truncated file) is
/// treated as "no resume data": the caller falls back to hashing everything, which is always correct.
/// </para>
/// Saves write a temporary file and rename it over the old one, so a crash never leaves a half-written record.
/// </summary>
public sealed class FileResumeStore(string directory) : IResumeStore
{
    private static ReadOnlySpan<byte> Magic => "ARIVIRSM"u8;

    private const uint Version = 1;
    private const int MaxFileBytes = 64 * 1024 * 1024;   // a bitmap for 500 million pieces; anything bigger is not ours

    public async ValueTask<Bitfield> LoadAsync(Torrent torrent, string fingerprint, CancellationToken cancellationToken = default)
    {
        if (fingerprint is null)
            return null;       // the store cannot say whether its content changed, so saved data cannot be trusted

        try
        {
            string path = PathFor(torrent);
            if (!File.Exists(path) || new FileInfo(path).Length > MaxFileBytes)
                return null;

            byte[] bytes = await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false);
            return Parse(bytes, torrent, fingerprint);
        }
        catch (Exception ex) when (IsExpected(ex))
        {
            return null;
        }
    }

    public async ValueTask<IoResult> SaveAsync(Torrent torrent, Bitfield have, string fingerprint, CancellationToken cancellationToken = default)
    {
        if (fingerprint is null)
            return IoResult.Fail("No content fingerprint, so a resume record would be unverifiable");

        string temp = null;
        try
        {
            Directory.CreateDirectory(directory);

            string path = PathFor(torrent);
            temp = path + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";

            await File.WriteAllBytesAsync(temp, Serialize(torrent, have, fingerprint), cancellationToken).ConfigureAwait(false);
            File.Move(temp, path, overwrite: true);
            return IoResult.Ok;
        }
        catch (Exception ex) when (IsExpected(ex))
        {
            TryDelete(temp);
            return IoResult.Fail($"Cannot save resume data: {ex.Message}");
        }
    }

    public ValueTask<IoResult> DeleteAsync(Torrent torrent, CancellationToken cancellationToken = default)
    {
        try
        {
            File.Delete(PathFor(torrent));
            return new ValueTask<IoResult>(IoResult.Ok);
        }
        catch (Exception ex) when (IsExpected(ex))
        {
            return new ValueTask<IoResult>(IoResult.Fail($"Cannot delete resume data: {ex.Message}"));
        }
    }

    /// <summary>The file that holds a torrent's record.</summary>
    public string PathFor(Torrent torrent) => Path.Combine(directory, torrent.InfoHash.ToHexString() + ".resume");

    private static byte[] Serialize(Torrent torrent, Bitfield have, string fingerprint)
    {
        byte[] fingerprintBytes = Encoding.UTF8.GetBytes(fingerprint);
        byte[] bitmap = have.ToWire();

        int bodyLength = Magic.Length + 4 + InfoHash.Length + 4 + 4 + fingerprintBytes.Length + bitmap.Length;
        byte[] bytes = new byte[bodyLength + SHA256.HashSizeInBytes];
        Span<byte> span = bytes;
        int at = 0;

        Magic.CopyTo(span);
        at += Magic.Length;
        BinaryPrimitives.WriteUInt32LittleEndian(span[at..], Version);
        at += 4;
        torrent.InfoHash.Bytes.Span.CopyTo(span[at..]);
        at += InfoHash.Length;
        BinaryPrimitives.WriteInt32LittleEndian(span[at..], torrent.PieceCount);
        at += 4;
        BinaryPrimitives.WriteInt32LittleEndian(span[at..], fingerprintBytes.Length);
        at += 4;
        fingerprintBytes.CopyTo(span[at..]);
        at += fingerprintBytes.Length;
        bitmap.CopyTo(span[at..]);

        SHA256.HashData(span[..bodyLength], span[bodyLength..]);
        return bytes;
    }

    private static Bitfield Parse(byte[] bytes, Torrent torrent, string fingerprint)
    {
        ReadOnlySpan<byte> span = bytes;
        int header = Magic.Length + 4 + InfoHash.Length + 4 + 4;

        if (span.Length < header + SHA256.HashSizeInBytes)
            return null;

        // The checksum first: nothing below is trusted until the whole record is known to be intact.
        int bodyLength = span.Length - SHA256.HashSizeInBytes;
        Span<byte> expected = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(span[..bodyLength], expected);
        if (!CryptographicOperations.FixedTimeEquals(expected, span[bodyLength..]))
            return null;

        int at = 0;
        if (!span[..Magic.Length].SequenceEqual(Magic))
            return null;
        at += Magic.Length;

        if (BinaryPrimitives.ReadUInt32LittleEndian(span[at..]) != Version)
            return null;
        at += 4;

        if (!span.Slice(at, InfoHash.Length).SequenceEqual(torrent.InfoHash.Bytes.Span))
            return null;
        at += InfoHash.Length;

        if (BinaryPrimitives.ReadInt32LittleEndian(span[at..]) != torrent.PieceCount)
            return null;
        at += 4;

        int fingerprintLength = BinaryPrimitives.ReadInt32LittleEndian(span[at..]);
        at += 4;
        if (fingerprintLength < 0 || fingerprintLength > bodyLength - at)
            return null;

        if (!span.Slice(at, fingerprintLength).SequenceEqual(Encoding.UTF8.GetBytes(fingerprint)))
            return null;      // the files changed since this was saved
        at += fingerprintLength;

        return Bitfield.TryFromWire(span[at..bodyLength], torrent.PieceCount, out Bitfield have) ? have : null;
    }

    private static void TryDelete(string path)
    {
        if (path is null)
            return;

        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (IsExpected(ex))
        {
            // a leftover temporary file is harmless
        }
    }

    private static bool IsExpected(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException
            or SecurityException or OperationCanceledException;
}
