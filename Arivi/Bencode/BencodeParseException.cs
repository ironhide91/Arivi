#nullable enable
using System;

namespace Arivi.Bencode;

public sealed class BencodeParseException(string message, int offset)
    : FormatException($"{message} (offset {offset}).")
{
    public int Offset { get; } = offset;
}
