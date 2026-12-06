using System;
using System.Runtime.InteropServices;
using Arivi.Bencode.Flat;
using Xunit;

namespace Arivi.Tests.Bencode;

public class FlatBencodeReaderTests
{
    [Fact]
    public void ParsesIntegerWithoutMaterialisingAValueObject()
    {
        byte[] data = "i-9223372036854775808e"u8.ToArray();

        BencodeDocument document = BencodeReader.Parse(data);

        Assert.True(document.Root.IsInteger);
        Assert.Equal(long.MinValue, document.Root.IntegerValue);
        Assert.Equal(data, document.Root.EncodedValue.ToArray());
    }

    [Fact]
    public void StringMemoryReferencesTheOriginalInputBuffer()
    {
        byte[] data = "4:spam"u8.ToArray();

        BencodeDocument document = BencodeReader.Parse(data);
        ReadOnlyMemory<byte> value = document.Root.StringMemory;

        Assert.Equal("spam"u8.ToArray(), value.ToArray());
        Assert.True(MemoryMarshal.TryGetArray(value, out ArraySegment<byte> segment));
        Assert.Same(data, segment.Array);
        Assert.Equal(2, segment.Offset);
    }

    [Fact]
    public void TraversesNestedListsAndDictionaries()
    {
        byte[] data = "d4:infod4:name4:test6:lengthi42ee4:listli1e3:twoee"u8.ToArray();
        BencodeDocument document = BencodeReader.Parse(data);

        Assert.True(document.Root.TryGetValue("info"u8, out BencodeNode info));
        Assert.True(info.TryGetValue("name"u8, out BencodeNode name));
        Assert.Equal("test"u8.ToArray(), name.StringValue.ToArray());
        Assert.True(info.TryGetValue("length"u8, out BencodeNode length));
        Assert.Equal(42, length.IntegerValue);

        Assert.True(document.Root.TryGetValue("list"u8, out BencodeNode list));
        Assert.Equal(2, list.Count);
        Assert.Equal(1, list.ListAt(0).IntegerValue);
        Assert.Equal("two"u8.ToArray(), list.ListAt(1).StringValue.ToArray());
    }

    [Fact]
    public void CountsAndIndexesDictionaryEntries()
    {
        byte[] data = "d1:ai1e1:bli1ei2eee"u8.ToArray();
        BencodeNode dictionary = BencodeReader.Parse(data).Root;

        Assert.Equal(2, dictionary.Count);
        Assert.Equal("a"u8.ToArray(), dictionary.DictionaryKeyAt(0).StringValue.ToArray());
        Assert.Equal(1, dictionary.DictionaryValueAt(0).IntegerValue);
        Assert.Equal("b"u8.ToArray(), dictionary.DictionaryKeyAt(1).StringValue.ToArray());
        Assert.Equal(2, dictionary.DictionaryValueAt(1).ListAt(1).IntegerValue);
    }

    [Fact]
    public void PreservesExactInfoDictionaryBytesAndHash()
    {
        byte[] data = "d4:infod4:name4:test6:lengthi42ee4:other3:fooe"u8.ToArray();
        BencodeDocument document = BencodeReader.Parse(data);

        Assert.True(document.HasInfoDictionary);
        Assert.Equal("d4:name4:test6:lengthi42ee"u8.ToArray(), document.GetEncodedInfoDictionary().ToArray());
        Assert.Equal(document.GetEncodedInfoDictionary().Length, document.InfoLength);

        Span<byte> hash = stackalloc byte[BencodeDocument.InfoHashLength];
        Assert.Equal(BencodeDocument.InfoHashLength, document.ComputeInfoHash(hash));
        Assert.Equal(document.ComputeInfoHash(), hash.ToArray());
    }

    [Theory]
    [InlineData("")]
    [InlineData("x")]
    [InlineData("i-e")]
    [InlineData("i01e")]
    [InlineData("i-0e")]
    [InlineData("i9223372036854775808e")]
    [InlineData("03:abc")]
    [InlineData("4:abc")]
    [InlineData("l")]
    [InlineData("d")]
    [InlineData("d1:ae")]
    [InlineData("i1ee")]
    public void RejectsMalformedInput(string encoded)
    {
        byte[] data = System.Text.Encoding.ASCII.GetBytes(encoded);

        Assert.False(BencodeReader.TryParse(data, out BencodeDocument document, out string error, out int offset));
        Assert.Null(document);
        Assert.False(string.IsNullOrEmpty(error));
        Assert.InRange(offset, 0, data.Length);
    }

    [Fact]
    public void RejectsContainersBeyondMaximumDepth()
    {
        byte[] data = "llli1eeee"u8.ToArray();

        Assert.False(BencodeReader.TryParse(data, out _, out string error, out _, maxDepth: 2));
        Assert.Equal("Maximum nesting depth exceeded", error);
    }

    [Fact]
    public void ReportsTrailingData()
    {
        byte[] data = "i1ei2e"u8.ToArray();

        Assert.False(BencodeReader.TryParse(data, out _, out string error, out int offset));
        Assert.Equal("Trailing data after the root value", error);
        Assert.Equal(3, offset);
    }

    [Fact]
    public void ProducesTheSameValuesAsTheExistingObjectTreeParser()
    {
        byte[] data = "d4:infod4:name4:test6:lengthi42ee4:listli1e3:twoee"u8.ToArray();

        Arivi.Bencode.ParseResult legacy = Arivi.Bencode.BencodeReader.Parse(data);
        BencodeDocument flat = BencodeReader.Parse(data);

        Assert.True(legacy.Success);
        Assert.True(((Arivi.Bencode.BDictionary)legacy.Document.Root).TryGetValue("info"u8, out Arivi.Bencode.BDictionary legacyInfo));
        Assert.True(flat.Root.TryGetValue("info"u8, out BencodeNode flatInfo));

        Assert.True(legacyInfo.TryGetValue("name"u8, out Arivi.Bencode.BString legacyName));
        Assert.True(flatInfo.TryGetValue("name"u8, out BencodeNode flatName));
        Assert.Equal(legacyName.Span.ToArray(), flatName.StringValue.ToArray());

        Assert.True(legacyInfo.TryGetValue("length"u8, out Arivi.Bencode.BInteger legacyLength));
        Assert.True(flatInfo.TryGetValue("length"u8, out BencodeNode flatLength));
        Assert.Equal(legacyLength.Value, flatLength.IntegerValue);
    }
}
