using System.Text;
using Arivi.Bencode;
using Xunit;

namespace Arivi.Tests.Bencode;

public class BencodeReaderHardeningTests
{
    private static byte[] Ascii(string s) => Encoding.ASCII.GetBytes(s);

    [Fact]
    public void RejectsExcessiveNestingWithoutStackOverflow()
    {
        ParseResult result = BencodeReader.Parse(Ascii(new string('l', 100_000)));

        Assert.False(result.Success);
        Assert.Contains("depth", result.Message);
    }

    [Fact]
    public void AcceptsNestingUpToTheLimitAndRejectsOneMore()
    {
        string atLimit = new string('l', BencodeReader.DefaultMaxDepth) + "i1e" + new string('e', BencodeReader.DefaultMaxDepth);
        string overLimit = new string('l', BencodeReader.DefaultMaxDepth + 1) + "i1e" + new string('e', BencodeReader.DefaultMaxDepth + 1);

        Assert.True(BencodeReader.Parse(Ascii(atLimit)).Success);
        Assert.False(BencodeReader.Parse(Ascii(overLimit)).Success);
    }

    [Fact]
    public void OnlyTheRootInfoKeyIsHashed()
    {
        ParseResult result = BencodeReader.Parse(Ascii("d4:metad4:infod1:ai1eee4:infod1:bi2eee"));

        Assert.True(result.Success);
        Assert.Equal("d1:bi2ee", Encoding.ASCII.GetString(result.Document.GetEncodedInfoDictionary().Span));
    }

    [Fact]
    public void LongBinaryStringsRoundTripByteForByte()
    {
        byte[] payload = new byte[64];
        for (int i = 0; i < payload.Length; i++)
            payload[i] = (byte)(255 - i);

        byte[] input = [.. Ascii("64:"), .. payload];
        ParseResult result = BencodeReader.Parse(input);

        Assert.True(result.Success);
        Assert.Equal(payload, ((BString)result.Document.Root).Bytes.ToArray());
    }

    [Theory]
    [InlineData("2147483648:a")]       // length overflows int
    [InlineData("99999999999:a")]      // too many digits
    [InlineData("5:abc")]              // declared length exceeds input
    [InlineData("i9223372036854775808e")]
    [InlineData("i--1e")]
    [InlineData("i-0e")]               // negative zero is non-canonical
    [InlineData("i01e")]               // leading zero
    [InlineData("ie")]
    [InlineData("di1e1:ae")]           // non-string key
    [InlineData("i1ei2e")]             // trailing data after the root value
    [InlineData("")]                   // empty input
    public void RejectsHostileInputWithAMessage(string text)
    {
        ParseResult result = BencodeReader.Parse(Ascii(text));

        Assert.False(result.Success);
        Assert.False(string.IsNullOrEmpty(result.Message));
    }

    [Fact]
    public void TypedAndSpanLookupsWork()
    {
        var root = (BDictionary)BencodeReader.Parse(Ascii("d6:lengthi42e4:name3:abce")).Document.Root;

        Assert.True(root.TryGetValue<BInteger>("length", out var length));
        Assert.Equal(42, length.Value);
        Assert.False(root.TryGetValue<BInteger>("name", out _)); // wrong type
        Assert.True(root.TryGetValue("name"u8, out _));
        Assert.False(root.TryGetValue((string)null, out _));             // null key is "not found", not a throw
    }
}
