using System;

namespace Arivi.Bencode.Flat;

/// <summary>
/// A lightweight handle to a value in a flat bencode token array.
/// The node does not own or copy the encoded data.
/// </summary>
public readonly struct BencodeNode
{
    private readonly BencodeDocument _document;
    private readonly int _index;

    internal BencodeNode(BencodeDocument document, int index)
    {
        _document = document;
        _index = index;
    }

    public bool IsInteger => GetTypeCode() == BencodeDocument.IntegerType;

    public bool IsString => GetTypeCode() == BencodeDocument.StringType;

    public bool IsList => GetTypeCode() == BencodeDocument.ListType;

    public bool IsDictionary => GetTypeCode() == BencodeDocument.DictionaryType;

    public long IntegerValue
    {
        get
        {
            EnsureType(BencodeDocument.IntegerType, "integer");

            ReadOnlySpan<byte> encoded = EncodedValue.Span;
            ReadOnlySpan<byte> digits = encoded[1..^1];

            if (!TryParseInteger(digits, out long value))
            {
                throw new InvalidOperationException("The integer token is invalid.");
            }

            return value;
        }
    }

    /// <summary>The string body, excluding its length prefix and colon.</summary>
    public ReadOnlySpan<byte> StringValue
    {
        get
        {
            EnsureType(BencodeDocument.StringType, "string");

            int offset = _document.GetToken(_index, BencodeDocument.OffsetSlot);
            int length = _document.GetToken(_index, BencodeDocument.LengthSlot);
            int headerLength = GetStringHeaderLength(offset);

            return _document.GetSpan(offset + headerLength, length);
        }
    }

    /// <summary>The string body as memory over the original input buffer.</summary>
    public ReadOnlyMemory<byte> StringMemory
    {
        get
        {
            EnsureType(BencodeDocument.StringType, "string");

            int offset = _document.GetToken(_index, BencodeDocument.OffsetSlot);
            int length = _document.GetToken(_index, BencodeDocument.LengthSlot);
            int headerLength = GetStringHeaderLength(offset);

            return _document.GetMemory(offset + headerLength, length);
        }
    }

    /// <summary>The exact encoded representation of this value.</summary>
    public ReadOnlyMemory<byte> EncodedValue
    {
        get
        {
            int offset = _document.GetToken(_index, BencodeDocument.OffsetSlot);
            int type = GetTypeCode();
            int length;

            if (type == BencodeDocument.StringType)
            {
                length = GetStringHeaderLength(offset) +
                         _document.GetToken(_index, BencodeDocument.LengthSlot);
            }
            else if (type == BencodeDocument.ListType || type == BencodeDocument.DictionaryType)
            {
                int endIndex = _document.GetToken(_index, BencodeDocument.LengthSlot);
                int endOffset = _document.GetToken(endIndex, BencodeDocument.OffsetSlot);
                length = endOffset - offset + 1;
            }
            else
            {
                length = _document.GetToken(_index, BencodeDocument.LengthSlot);
            }

            return _document.GetMemory(offset, length);
        }
    }

    public int Count
    {
        get
        {
            if (!IsList && !IsDictionary)
            {
                throw new InvalidOperationException("Node is not a list or dictionary.");
            }

            int count = 0;
            int current = _index + 1;
            int end = GetEndTokenIndex();

            while (current < end)
            {
                count++;
                current = _document.GetToken(current, BencodeDocument.NextSlot);

                if (IsDictionary)
                {
                    current = _document.GetToken(current, BencodeDocument.NextSlot);
                }
            }

            return count;
        }
    }

    public BencodeNode ListAt(int index)
    {
        EnsureType(BencodeDocument.ListType, "list");

        if (index < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(index));
        }

        int current = _index + 1;
        int end = GetEndTokenIndex();

        for (int i = 0; i < index && current < end; i++)
        {
            current = _document.GetToken(current, BencodeDocument.NextSlot);
        }

        if (current >= end)
        {
            throw new ArgumentOutOfRangeException(nameof(index));
        }

        return new BencodeNode(_document, current);
    }

    public BencodeNode DictionaryKeyAt(int index)
    {
        return GetDictionaryEntry(index, out _);
    }

    public BencodeNode DictionaryValueAt(int index)
    {
        GetDictionaryEntry(index, out BencodeNode value);
        return value;
    }

    public bool TryGetValue(ReadOnlySpan<byte> key, out BencodeNode value)
    {
        EnsureType(BencodeDocument.DictionaryType, "dictionary");

        int current = _index + 1;
        int end = GetEndTokenIndex();

        while (current < end)
        {
            BencodeNode keyNode = new(_document, current);

            if (keyNode.StringValue.SequenceEqual(key))
            {
                int valueIndex = _document.GetToken(current, BencodeDocument.NextSlot);
                value = new BencodeNode(_document, valueIndex);
                return true;
            }

            current = _document.GetToken(current, BencodeDocument.NextSlot);
            current = _document.GetToken(current, BencodeDocument.NextSlot);
        }

        value = default;
        return false;
    }

    private BencodeNode GetDictionaryEntry(int index, out BencodeNode value)
    {
        EnsureType(BencodeDocument.DictionaryType, "dictionary");

        if (index < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(index));
        }

        int current = _index + 1;
        int end = GetEndTokenIndex();

        for (int i = 0; i < index && current < end; i++)
        {
            current = _document.GetToken(current, BencodeDocument.NextSlot);
            current = _document.GetToken(current, BencodeDocument.NextSlot);
        }

        if (current >= end)
        {
            throw new ArgumentOutOfRangeException(nameof(index));
        }

        int valueIndex = _document.GetToken(current, BencodeDocument.NextSlot);
        value = new BencodeNode(_document, valueIndex);

        return new BencodeNode(_document, current);
    }

    private int GetEndTokenIndex()
    {
        return _document.GetToken(_index, BencodeDocument.LengthSlot);
    }

    private int GetTypeCode()
    {
        return _document is null
            ? -1
            : _document.GetToken(_index, BencodeDocument.TypeSlot);
    }

    private int GetStringHeaderLength(int offset)
    {
        ReadOnlySpan<byte> data = _document.GetSpan(offset, _document.GetToken(_index, BencodeDocument.LengthSlot) + 11);
        int colon = data.IndexOf((byte)':');

        if (colon < 0)
        {
            // The parser guarantees a colon. This is defensive against a mutated backing buffer.
            throw new InvalidOperationException("The string token is invalid.");
        }

        return colon + 1;
    }

    private void EnsureType(int expected, string name)
    {
        if (GetTypeCode() != expected)
        {
            throw new InvalidOperationException("Node is not a " + name + ".");
        }
    }

    private static bool TryParseInteger(ReadOnlySpan<byte> digits, out long value)
    {
        value = 0;

        if (digits.IsEmpty)
        {
            return false;
        }

        bool negative = digits[0] == (byte)'-';
        if (negative)
        {
            digits = digits[1..];
        }

        if (digits.IsEmpty || (digits.Length > 1 && digits[0] == (byte)'0') ||
            (negative && digits.Length == 1 && digits[0] == (byte)'0'))
        {
            return false;
        }

        ulong limit = negative ? 9223372036854775808UL : 9223372036854775807UL;
        ulong result = 0;

        foreach (byte digit in digits)
        {
            if (digit < (byte)'0' || digit > (byte)'9')
            {
                return false;
            }

            uint number = (uint)(digit - (byte)'0');
            if (result > (limit - number) / 10)
            {
                return false;
            }

            result = (result * 10) + number;
        }

        if (negative)
        {
            value = result == 9223372036854775808UL
                ? long.MinValue
                : -(long)result;
        }
        else
        {
            value = (long)result;
        }

        return true;
    }
}
