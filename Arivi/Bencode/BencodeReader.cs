#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;

namespace Arivi.Bencode;

public static class BencodeReader
{
    /// <summary>Maximum container nesting. Real torrents rarely exceed 5; this stops "llll…" stack-overflow attacks.</summary>
    public const int DefaultMaxDepth = 64;

    /// <summary>Parses <paramref name="data"/>. The input is copied so the document owns its buffer.</summary>
    public static BencodeDocument Parse(ReadOnlyMemory<byte> data, int maxDepth = DefaultMaxDepth) =>
        ParseOwned(data.ToArray(), maxDepth);

    /// <summary>
    /// Zero-copy overload: the document keeps <paramref name="buffer"/>, so the caller must not modify it afterwards.
    /// </summary>
    public static BencodeDocument ParseOwned(byte[] buffer, int maxDepth = DefaultMaxDepth)
    {
        var parser = new Parser(buffer, maxDepth);
        return parser.TryParseDocument(out var document)
            ? document
            : throw new BencodeParseException(parser.ErrorMessage!, parser.ErrorOffset);
    }

    /// <summary>Non-throwing parse: malformed input costs no exception, which matters for untrusted peer/tracker data.</summary>
    public static bool TryParse(
        ReadOnlyMemory<byte> data,
        [NotNullWhen(true)] out BencodeDocument? document,
        [NotNullWhen(false)] out BencodeParseException? error,
        int maxDepth = DefaultMaxDepth)
    {
        var parser = new Parser(data.ToArray(), maxDepth);
        if (parser.TryParseDocument(out document))
        {
            error = null;
            return true;
        }

        error = new BencodeParseException(parser.ErrorMessage!, parser.ErrorOffset);
        return false;
    }

    private ref struct Parser(byte[] data, int maxDepth)
    {
        private const byte IntStart = (byte)'i';
        private const byte ListStart = (byte)'l';
        private const byte DictStart = (byte)'d';
        private const byte End = (byte)'e';
        private const byte Colon = (byte)':';
        private const int MaxLengthDigits = 10; // int.MaxValue

        private int _pos;
        private int _infoOffset = -1;
        private int _infoLength;

        public string? ErrorMessage { get; private set; }
        public int ErrorOffset { get; private set; }

        public bool TryParseDocument([NotNullWhen(true)] out BencodeDocument? document)
        {
            document = null;

            if (data.Length == 0)
                return Fail("Input is empty", 0);

            if (ParseValue(depth: 0) is not { } root)
                return false;

            if (_pos != data.Length)
                return Fail("Trailing data after the root value", _pos);

            document = new BencodeDocument(data, root, _infoOffset, _infoLength);
            return true;
        }

        // Every Parse* returns null on failure with ErrorMessage/ErrorOffset set; no exceptions on the hot path.
        private BValue? ParseValue(int depth)
        {
            if ((uint)_pos >= (uint)data.Length)
            {
                Fail("Unexpected end of input", _pos);
                return null;
            }

            switch (data[_pos])
            {
                case IntStart: return ParseInteger();
                case ListStart: return ParseList(depth);
                case DictStart: return ParseDictionary(depth);
                case >= (byte)'0' and <= (byte)'9': return ParseString();
                default:
                    Fail("Unexpected token", _pos);
                    return null;
            }
        }

        private BInteger? ParseInteger()
        {
            int start = ++_pos;
            int length = data.AsSpan(start).IndexOf(End);
            if (length < 0)
            {
                Fail("Unterminated integer", start);
                return null;
            }

            ReadOnlySpan<byte> text = data.AsSpan(start, length);
            ReadOnlySpan<byte> digits = text is [(byte)'-', ..] ? text[1..] : text;

            if (digits.IsEmpty ||
                digits.ContainsAnyExceptInRange((byte)'0', (byte)'9') ||
                (digits[0] == (byte)'0' && (digits.Length > 1 || digits.Length != text.Length))) // "01", "-0"
            {
                Fail("Invalid or non-canonical integer", start);
                return null;
            }

            if (!long.TryParse(text, CultureInfo.InvariantCulture, out long value))
            {
                Fail("Integer is outside Int64 range", start);
                return null;
            }

            _pos = start + length + 1;
            return new BInteger(value);
        }

        private BString? ParseString()
        {
            int start = _pos;

            // The length prefix is at most 10 digits, so never scan further than that for the colon.
            int window = Math.Min(MaxLengthDigits + 1, data.Length - start);
            int colon = data.AsSpan(start, window).IndexOf(Colon);
            if (colon <= 0)
            {
                Fail("Invalid string length", start);
                return null;
            }

            ReadOnlySpan<byte> digits = data.AsSpan(start, colon);
            if (digits.ContainsAnyExceptInRange((byte)'0', (byte)'9') || (digits.Length > 1 && digits[0] == (byte)'0'))
            {
                Fail("Invalid or non-canonical string length", start);
                return null;
            }

            if (!int.TryParse(digits, CultureInfo.InvariantCulture, out int length))
            {
                Fail("String length is too large", start);
                return null;
            }

            int bodyStart = start + colon + 1;
            if (length > data.Length - bodyStart)
            {
                Fail("String extends beyond end of input", bodyStart);
                return null;
            }

            _pos = bodyStart + length;
            return length == 0 ? BString.Empty : new BString(new ReadOnlyMemory<byte>(data, bodyStart, length));
        }

        private BList? ParseList(int depth)
        {
            if (depth >= maxDepth)
            {
                Fail("Maximum nesting depth exceeded", _pos);
                return null;
            }

            _pos++;
            List<BValue> items = [];

            while (true)
            {
                if ((uint)_pos >= (uint)data.Length)
                {
                    Fail("Unterminated list", _pos);
                    return null;
                }

                if (data[_pos] == End)
                {
                    _pos++;
                    return new BList(items);
                }

                if (ParseValue(depth + 1) is not { } item)
                    return null;

                items.Add(item);
            }
        }

        private BDictionary? ParseDictionary(int depth)
        {
            if (depth >= maxDepth)
            {
                Fail("Maximum nesting depth exceeded", _pos);
                return null;
            }

            _pos++;
            List<KeyValuePair<BString, BValue>> entries = [];

            while (true)
            {
                if ((uint)_pos >= (uint)data.Length)
                {
                    Fail("Unterminated dictionary", _pos);
                    return null;
                }

                if (data[_pos] == End)
                {
                    _pos++;
                    return new BDictionary(entries);
                }

                if (data[_pos] is < (byte)'0' or > (byte)'9')
                {
                    Fail("Dictionary key must be a byte string", _pos);
                    return null;
                }

                if (ParseString() is not { } key)
                    return null;

                int valueStart = _pos;
                if (ParseValue(depth + 1) is not { } value)
                    return null;

                // Only the ROOT dictionary's "info" entry counts (a nested "info" key elsewhere must not hijack the hash).
                if (depth == 0 && _infoOffset < 0 && value is BDictionary && key.ValueEquals("info"u8))
                {
                    _infoOffset = valueStart;
                    _infoLength = _pos - valueStart;
                }

                entries.Add(new(key, value));
            }
        }

        private bool Fail(string message, int offset)
        {
            ErrorMessage = message;
            ErrorOffset = offset;
            return false;
        }
    }
}
