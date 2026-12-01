using System;
using System.Collections.Generic;
using System.Globalization;

namespace Arivi.Bencode;

public static class BencodeReader
{
    /// <summary>
    /// Maximum container nesting. Real torrents rarely exceed 5; the cap stops "llll…" input
    /// from overflowing the stack through recursion.
    /// </summary>
    public const int DefaultMaxDepth = 64;

    /// <summary>
    /// Parses <paramref name="data"/>. Malformed input is reported through the returned
    /// <see cref="ParseResult"/>, never by an exception, which suits untrusted peer/tracker data.
    /// The input is copied, so the document owns its buffer.
    /// </summary>
    public static ParseResult Parse(ReadOnlyMemory<byte> data, int maxDepth = DefaultMaxDepth)
    {
        byte[] buffer = data.ToArray();
        var parser = new Parser(buffer, maxDepth);
        NodeResult root = parser.ParseDocument();

        return root.Success
            ? new ParseResult(true, new BencodeDocument(buffer, root.Value, parser.InfoOffset, parser.InfoLength), null, 0)
            : new ParseResult(false, null, root.Message, root.Offset);
    }

    /// <summary>Outcome of parsing a single node. Internal to the parser; the public type is <see cref="ParseResult"/>.</summary>
    private readonly record struct NodeResult(bool Success, BValue Value, string Message, int Offset);

    /// <summary>
    /// Recursive-descent parser over a byte array. Every Parse* method returns a
    /// <see cref="NodeResult"/>, so malformed input never throws. A failed result is
    /// passed up unchanged by returning it directly.
    /// </summary>
    private ref struct Parser(byte[] data, int maxDepth)
    {
        private const byte IntStart = (byte)'i';
        private const byte ListStart = (byte)'l';
        private const byte DictStart = (byte)'d';
        private const byte End = (byte)'e';
        private const byte Colon = (byte)':';
        private const int MaxLengthDigits = 10; // digits in int.MaxValue

        private int _pos;
        private int _infoOffset = -1; // -1 means "not seen"
        private int _infoLength;

        // Location of the root dictionary's "info" value, so the info-hash can be computed
        // over its exact original bytes.
        public readonly int InfoOffset => _infoOffset;
        public readonly int InfoLength => _infoLength;

        public NodeResult ParseDocument()
        {
            if (data.Length == 0)
                return Fail("Input is empty", 0);

            NodeResult root = ParseValue(depth: 0);
            if (!root.Success)
                return root;

            // A bencode document is exactly one value; anything after it is an error.
            return _pos == data.Length
                ? root
                : Fail("Trailing data after the root value", _pos);
        }

        // The first byte of a value tells us its type: i, l, d, or a digit (string length).
        private NodeResult ParseValue(int depth)
        {
            if (_pos >= data.Length)
                return Fail("Unexpected end of input", _pos);

            byte token = data[_pos];
            return token switch
            {
                IntStart => ParseInteger(),
                ListStart => ParseList(depth),
                DictStart => ParseDictionary(depth),
                _ when IsDigit(token) => ParseString(),
                _ => Fail("Unexpected token", _pos),
            };
        }

        // Format: i<digits>e, optionally with a leading '-'. Canonical form only.
        private NodeResult ParseInteger()
        {
            int start = ++_pos; // skip 'i'

            int length = data.AsSpan(start).IndexOf(End);
            if (length < 0)
                return Fail("Unterminated integer", start);

            ReadOnlySpan<byte> text = data.AsSpan(start, length);
            bool negative = text is [(byte)'-', ..];
            ReadOnlySpan<byte> digits = negative ? text[1..] : text;

            // Rejects "", "i-e", "01", and "-0" (negative zero is non-canonical).
            if (!IsCanonicalNumber(digits) || (negative && digits[0] == (byte)'0'))
                return Fail("Invalid or non-canonical integer", start);

            // Syntax is valid at this point, so a failure here can only mean overflow.
            if (!long.TryParse(text, CultureInfo.InvariantCulture, out long value))
                return Fail("Integer is outside Int64 range", start);

            _pos = start + length + 1; // skip digits and 'e'
            return Ok(new BInteger(value));
        }

        // Format: <length>:<bytes>. The body is a slice of the input buffer, not a copy.
        private NodeResult ParseString()
        {
            int start = _pos;

            // The length prefix is at most 10 digits, so never scan further than that for the colon.
            int window = Math.Min(MaxLengthDigits + 1, data.Length - start);
            int colon = data.AsSpan(start, window).IndexOf(Colon);
            if (colon <= 0)
                return Fail("Invalid string length", start);

            ReadOnlySpan<byte> digits = data.AsSpan(start, colon);
            if (!IsCanonicalNumber(digits))
                return Fail("Invalid or non-canonical string length", start);

            if (!int.TryParse(digits, CultureInfo.InvariantCulture, out int length))
                return Fail("String length is too large", start);

            int bodyStart = start + colon + 1;

            // Compare against the remaining bytes rather than computing bodyStart + length, which could overflow.
            if (length > data.Length - bodyStart)
                return Fail("String extends beyond end of input", bodyStart);

            _pos = bodyStart + length;
            return Ok(length == 0
                ? BString.Empty
                : new BString(new ReadOnlyMemory<byte>(data, bodyStart, length)));
        }

        // Format: l<value>*e
        private NodeResult ParseList(int depth)
        {
            if (depth >= maxDepth)
                return Fail("Maximum nesting depth exceeded", _pos);

            _pos++; // skip 'l'
            List<BValue> items = [];

            while (true)
            {
                if (_pos >= data.Length)
                    return Fail("Unterminated list", _pos);

                if (data[_pos] == End)
                {
                    _pos++;
                    return Ok(new BList(items));
                }

                NodeResult item = ParseValue(depth + 1);
                if (!item.Success)
                    return item;

                items.Add(item.Value);
            }
        }

        // Format: d(<string key><value>)*e
        private NodeResult ParseDictionary(int depth)
        {
            if (depth >= maxDepth)
                return Fail("Maximum nesting depth exceeded", _pos);

            _pos++; // skip 'd'
            List<KeyValuePair<BString, BValue>> entries = [];

            while (true)
            {
                if (_pos >= data.Length)
                    return Fail("Unterminated dictionary", _pos);

                if (data[_pos] == End)
                {
                    _pos++;
                    return Ok(new BDictionary(entries));
                }

                // Checked up front so the error names the real problem instead of a generic string-length one.
                if (!IsDigit(data[_pos]))
                    return Fail("Dictionary key must be a byte string", _pos);

                NodeResult keyResult = ParseString();
                if (!keyResult.Success)
                    return keyResult;

                int valueStart = _pos;
                NodeResult valueResult = ParseValue(depth + 1);
                if (!valueResult.Success)
                    return valueResult;

                // ParseString only ever produces a BString, so this cast cannot fail.
                var key = (BString)keyResult.Value;
                BValue value = valueResult.Value;

                // Only the ROOT dictionary's "info" entry counts. A nested "info" key elsewhere
                // must not hijack the info-hash. The first occurrence wins.
                if (depth == 0 && _infoOffset < 0 && value is BDictionary && key.ValueEquals("info"u8))
                {
                    _infoOffset = valueStart;
                    _infoLength = _pos - valueStart;
                }

                entries.Add(new(key, value));
            }
        }

        private static bool IsDigit(byte b) => b is >= (byte)'0' and <= (byte)'9';

        // Non-empty, ASCII digits only, and no leading zero unless the number is exactly "0".
        private static bool IsCanonicalNumber(ReadOnlySpan<byte> digits) =>
            !digits.IsEmpty &&
            !digits.ContainsAnyExceptInRange((byte)'0', (byte)'9') &&
            (digits[0] != (byte)'0' || digits.Length == 1);

        private static NodeResult Ok(BValue value) => new(true, value, null, 0);

        private static NodeResult Fail(string message, int offset) => new(false, null, message, offset);
    }
}