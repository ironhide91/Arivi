using System.Text;
using Arivi.Bencode;
using Xunit;

namespace Arivi.Test.Bencode.Core;

public class BencodeReaderHardeningTests
{
    private static byte[] Ascii(string s) => Encoding.ASCII.GetBytes(s);

    [Fact]
    public void RejectsExcessiveNestingWithoutStackOverflow()
    {
        byte[] input = Ascii(new string('l', 100_000));
        Assert.False(BencodeReader.TryParse(input, out _, out var error));
        Assert.Contains("depth", error.Message);
    }

    [Fact]
    public void AcceptsNestingUpToTheLimit()
    {
        string input = new string('l', 63) + "i1e" + new string('e', 63);
        Assert.True(BencodeReader.TryParse(Ascii(input), out _, out _));
    }

    [Fact]
    public void OnlyTheRootInfoKeyIsHashed()
    {
        var doc = BencodeReader.Parse(Ascii("d4:metad4:infod1:ai1eee4:infod1:bi2eee"));
        Assert.Equal("d1:bi2ee", Encoding.ASCII.GetString(doc.GetEncodedInfoDictionary().Span));
    }

    [Fact]
    public void LongBinaryStringsRoundTripByteForByte()
    {
        byte[] payload = new byte[64];
        for (int i = 0; i < payload.Length; i++) payload[i] = (byte)(255 - i);
        byte[] input = [.. Ascii("64:"), .. payload];
        Assert.Equal(payload, ((BString)BencodeReader.Parse(input).Root).Bytes.ToArray());
    }

    [Theory]
    [InlineData("2147483648:a")]       // length overflows int
    [InlineData("99999999999:a")]      // too many digits
    [InlineData("5:abc")]              // declared length exceeds input
    [InlineData("i9223372036854775808e")]
    [InlineData("i--1e")]
    [InlineData("ie")]
    [InlineData("di1e1:ae")]           // non-string key
    public void RejectsHostileInput(string text) =>
        Assert.False(BencodeReader.TryParse(Ascii(text), out _, out _));

    [Fact]
    public void TypedAndSpanLookupsWork()
    {
        var root = (BDictionary)BencodeReader.Parse(Ascii("d6:lengthi42e4:name3:abce")).Root;
        Assert.True(root.TryGetValue<BInteger>("length", out var length));
        Assert.Equal(42, length.Value);
        Assert.False(root.TryGetValue<BInteger>("name", out _)); // wrong type
        Assert.True(root.TryGetValue("name"u8, out _));
    }
}
