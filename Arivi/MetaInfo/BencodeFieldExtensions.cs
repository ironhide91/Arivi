using Arivi.Bencode;

namespace Arivi.MetaInfo;

internal static class BencodeFieldExtensions
{
    /// <summary>The UTF-8 string at <paramref name="key"/>, or empty if missing or not a string.</summary>
    internal static string GetString(this BDictionary dictionary, string key) =>
        dictionary.TryGetValue(key, out BString text) ? text.Utf8String : string.Empty;
}
