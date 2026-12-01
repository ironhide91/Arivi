using Arivi.Bencode.BObject;
using Arivi.Bencode.Read;
using Arivi.Engine.Torrent;
using System;
using System.IO;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;

namespace Arivi.Engine.Bencode;

// Minimal fix for the legacy engine: drops the shared (non thread-safe) SHA1Managed instance,
// the dead StringBuilder, and the MemoryPool rent for a 20 byte hash.
internal static class BencodeEngine
{
    internal static ParseResult<BDictionary> Parse(ReadOnlySpan<byte> data) =>
        BencodeParser.Parse<BDictionary>(data);

    internal static ParseResult<BDictionary> Parse(string filePath) =>
        BencodeParser.Parse<BDictionary>(File.ReadAllBytes(filePath));

    internal static MetaData ReadMetaData(ReadOnlySpan<byte> data, ParseResult<BDictionary> result) =>
        new(result.BObject, GenerateInfoHash(result, data));

    internal static MetaData ParseAndReadMetaData(ReadOnlySpan<byte> data) =>
        ReadMetaData(data, Parse(data));

    private static InfoHash GenerateInfoHash(ParseResult result, ReadOnlySpan<byte> bytes)
    {
        if (result.Error != ErrorType.None || result.InfoBeginIndex < 0 || result.InfoEndIndex < result.InfoBeginIndex)
            return null;

        // SHA1.HashData is stateless and thread-safe (the shared SHA1Managed instance was not, and Akka actors run concurrently).
        byte[] hash = SHA1.HashData(bytes.Slice(result.InfoBeginIndex, result.InfoEndIndex - result.InfoBeginIndex + 1));
        return new InfoHash(hash);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void GenerateHash(ReadOnlySpan<byte> source, Span<byte> destination) =>
        SHA1.HashData(source, destination);
}
