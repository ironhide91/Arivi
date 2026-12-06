using System;

namespace Arivi.Bencode.Flat;

/// <summary>
/// Parses bencode into a flat token array without copying the supplied input memory.
/// The caller must keep the backing memory alive and unchanged for the document's lifetime.
/// </summary>
public sealed class BencodeReader
{
    public const int DefaultMaxDepth = 64;

    private readonly ReadOnlyMemory<byte> _data;
    private readonly int _maxDepth;
    private int[] _tokens;
    private int _tokenCount;
    private int _position;
    private int _infoOffset;
    private int _infoLength;
    private string _error;
    private int _errorOffset;

    private BencodeReader(ReadOnlyMemory<byte> data, int maxDepth)
    {
        _data = data;
        _maxDepth = maxDepth;
        _tokens = new int[64 * BencodeDocument.TokenSize];
        _infoOffset = -1;
    }

    public static BencodeDocument Parse(
        ReadOnlyMemory<byte> data,
        int maxDepth = DefaultMaxDepth)
    {
        if (TryParse(data, out BencodeDocument document, out string error, out int offset, maxDepth))
        {
            return document;
        }

        throw new FormatException(error + " (offset " + offset + ").");
    }

    public static bool TryParse(
        ReadOnlyMemory<byte> data,
        out BencodeDocument document,
        out string error,
        out int offset,
        int maxDepth = DefaultMaxDepth)
    {
        if (maxDepth < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxDepth));
        }

        BencodeReader reader = new(data, maxDepth);

        if (!reader.ParseDocument(out int rootIndex))
        {
            document = null;
            error = reader._error;
            offset = reader._errorOffset;
            return false;
        }

        Array.Resize(ref reader._tokens, reader._tokenCount * BencodeDocument.TokenSize);

        document = new BencodeDocument(
            data,
            reader._tokens,
            rootIndex,
            reader._infoOffset,
            reader._infoLength);

        error = null;
        offset = 0;
        return true;
    }

    private bool ParseDocument(out int rootIndex)
    {
        rootIndex = -1;

        if (_data.IsEmpty)
        {
            return Fail("Input is empty", 0);
        }

        if (!ParseValue(0, out rootIndex))
        {
            return false;
        }

        if (_position != _data.Length)
        {
            return Fail("Trailing data after the root value", _position);
        }

        return true;
    }

    private bool ParseValue(int depth, out int tokenIndex)
    {
        tokenIndex = -1;

        if (_position >= _data.Length)
        {
            return Fail("Unexpected end of input", _position);
        }

        byte token = _data.Span[_position];

        if (token == (byte)'i')
        {
            return ParseInteger(out tokenIndex);
        }

        if (token == (byte)'l')
        {
            return ParseList(depth, out tokenIndex);
        }

        if (token == (byte)'d')
        {
            return ParseDictionary(depth, out tokenIndex);
        }

        if (IsDigit(token))
        {
            return ParseString(out tokenIndex);
        }

        return Fail("Unexpected token", _position);
    }

    private bool ParseInteger(out int tokenIndex)
    {
        tokenIndex = AddToken();
        int start = _position++;

        int valueStart = _position;
        ReadOnlySpan<byte> data = _data.Span;
        int relativeEnd = data[valueStart..].IndexOf((byte)'e');

        if (relativeEnd < 0)
        {
            return Fail("Unterminated integer", valueStart);
        }

        ReadOnlySpan<byte> digits = data.Slice(valueStart, relativeEnd);

        if (!IsCanonicalInteger(digits))
        {
            return Fail("Invalid or non-canonical integer", valueStart);
        }

        if (!TryParseInt64(digits, out _))
        {
            return Fail("Integer is outside Int64 range", valueStart);
        }

        _position = valueStart + relativeEnd + 1;

        SetToken(
            tokenIndex,
            start,
            _position - start,
            _tokenCount,
            BencodeDocument.IntegerType);

        return true;
    }

    private bool ParseString(out int tokenIndex)
    {
        tokenIndex = AddToken();
        int start = _position;
        ReadOnlySpan<byte> data = _data.Span;

        int window = Math.Min(11, data.Length - start);
        int colon = data.Slice(start, window).IndexOf((byte)':');

        if (colon <= 0)
        {
            return Fail("Invalid string length", start);
        }

        ReadOnlySpan<byte> digits = data.Slice(start, colon);
        if (!IsCanonicalNumber(digits))
        {
            return Fail("Invalid or non-canonical string length", start);
        }

        if (!TryParseLength(digits, out int length))
        {
            return Fail("String length is too large", start);
        }

        int bodyStart = start + colon + 1;

        if (length > data.Length - bodyStart)
        {
            return Fail("String extends beyond end of input", bodyStart);
        }

        _position = bodyStart + length;

        SetToken(
            tokenIndex,
            start,
            length,
            _tokenCount,
            BencodeDocument.StringType);

        return true;
    }

    private bool ParseList(int depth, out int tokenIndex)
    {
        tokenIndex = AddToken();
        int start = _position;

        if (depth >= _maxDepth)
        {
            return Fail("Maximum nesting depth exceeded", start);
        }

        _position++;

        while (true)
        {
            if (_position >= _data.Length)
            {
                return Fail("Unterminated list", _position);
            }

            if (_data.Span[_position] == (byte)'e')
            {
                int endOffset = _position++;
                int endIndex = AddToken();

                SetToken(
                    endIndex,
                    endOffset,
                    1,
                    _tokenCount,
                    BencodeDocument.EndType);

                SetToken(
                    tokenIndex,
                    start,
                    endIndex,
                    _tokenCount,
                    BencodeDocument.ListType);

                return true;
            }

            if (!ParseValue(depth + 1, out _))
            {
                return false;
            }
        }
    }

    private bool ParseDictionary(int depth, out int tokenIndex)
    {
        tokenIndex = AddToken();
        int start = _position;

        if (depth >= _maxDepth)
        {
            return Fail("Maximum nesting depth exceeded", start);
        }

        _position++;

        while (true)
        {
            if (_position >= _data.Length)
            {
                return Fail("Unterminated dictionary", _position);
            }

            if (_data.Span[_position] == (byte)'e')
            {
                int endOffset = _position++;
                int endIndex = AddToken();

                SetToken(
                    endIndex,
                    endOffset,
                    1,
                    _tokenCount,
                    BencodeDocument.EndType);

                SetToken(
                    tokenIndex,
                    start,
                    endIndex,
                    _tokenCount,
                    BencodeDocument.DictionaryType);

                return true;
            }

            if (!IsDigit(_data.Span[_position]))
            {
                return Fail("Dictionary key must be a byte string", _position);
            }

            if (!ParseString(out int keyIndex))
            {
                return false;
            }

            int valueStart = _position;

            if (!ParseValue(depth + 1, out int valueIndex))
            {
                return false;
            }

            if (depth == 0 &&
                _infoOffset < 0 &&
                GetTokenType(valueIndex) == BencodeDocument.DictionaryType &&
                IsInfoKey(keyIndex))
            {
                _infoOffset = valueStart;
                _infoLength = _position - valueStart;
            }
        }
    }

    private int AddToken()
    {
        if (_tokenCount * BencodeDocument.TokenSize >= _tokens.Length)
        {
            Array.Resize(ref _tokens, _tokens.Length * 2);
        }

        return _tokenCount++;
    }

    private void SetToken(int index, int offset, int length, int next, int type)
    {
        int slot = index * BencodeDocument.TokenSize;

        _tokens[slot + BencodeDocument.OffsetSlot] = offset;
        _tokens[slot + BencodeDocument.LengthSlot] = length;
        _tokens[slot + BencodeDocument.NextSlot] = next;
        _tokens[slot + BencodeDocument.TypeSlot] = type;
    }

    private int GetTokenType(int index)
    {
        return _tokens[(index * BencodeDocument.TokenSize) + BencodeDocument.TypeSlot];
    }

    private bool IsInfoKey(int keyIndex)
    {
        int offset = _tokens[(keyIndex * BencodeDocument.TokenSize) + BencodeDocument.OffsetSlot];
        int length = _tokens[(keyIndex * BencodeDocument.TokenSize) + BencodeDocument.LengthSlot];
        ReadOnlySpan<byte> data = _data.Span;

        int colon = data.Slice(offset, Math.Min(11, data.Length - offset)).IndexOf((byte)':');
        return colon == 1 && length == 4 && data.Slice(offset + 2, 4).SequenceEqual("info"u8);
    }

    private bool Fail(string message, int offset)
    {
        _error = message;
        _errorOffset = offset;
        return false;
    }

    private static bool IsDigit(byte value)
    {
        return value is >= (byte)'0' and <= (byte)'9';
    }

    private static bool IsCanonicalNumber(ReadOnlySpan<byte> digits)
    {
        return !digits.IsEmpty &&
               digits.IndexOfAnyExceptInRange((byte)'0', (byte)'9') < 0 &&
               (digits[0] != (byte)'0' || digits.Length == 1);
    }

    private static bool IsCanonicalInteger(ReadOnlySpan<byte> digits)
    {
        if (digits.IsEmpty)
        {
            return false;
        }

        bool negative = digits[0] == (byte)'-';
        ReadOnlySpan<byte> number = negative ? digits[1..] : digits;

        return IsCanonicalNumber(number) &&
               (!negative || number[0] != (byte)'0');
    }

    private static bool TryParseLength(ReadOnlySpan<byte> digits, out int value)
    {
        value = 0;

        foreach (byte digit in digits)
        {
            int number = digit - (byte)'0';
            if (value > (int.MaxValue - number) / 10)
            {
                return false;
            }

            value = (value * 10) + number;
        }

        return true;
    }

    private static bool TryParseInt64(ReadOnlySpan<byte> digits, out long value)
    {
        value = 0;

        bool negative = digits[0] == (byte)'-';
        if (negative)
        {
            digits = digits[1..];
        }

        ulong limit = negative ? 9223372036854775808UL : 9223372036854775807UL;
        ulong result = 0;

        foreach (byte digit in digits)
        {
            uint number = (uint)(digit - (byte)'0');

            if (result > (limit - number) / 10)
            {
                return false;
            }

            result = (result * 10) + number;
        }

        value = negative
            ? result == 9223372036854775808UL ? long.MinValue : -(long)result
            : (long)result;

        return true;
    }
}
