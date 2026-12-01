using System;
using System.Text;

namespace Arivi.Bencode;

public sealed class BString : BValue
{
    public static readonly BString Empty = new(ReadOnlyMemory<byte>.Empty);

    internal BString(ReadOnlyMemory<byte> bytes) => Bytes = bytes;

    public ReadOnlyMemory<byte> Bytes { get; }
    public ReadOnlySpan<byte> Span => Bytes.Span;
    public int Length => Bytes.Length;

    public string Utf8String => Encoding.UTF8.GetString(Bytes.Span);

    public string GetString(Encoding encoding)
    {
        ArgumentNullException.ThrowIfNull(encoding);
        return encoding.GetString(Bytes.Span);
    }

    public bool ValueEquals(ReadOnlySpan<byte> other) => Bytes.Span.SequenceEqual(other);

    public override string ToString() => Utf8String;
}
