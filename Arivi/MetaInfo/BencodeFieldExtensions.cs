using Arivi.Bencode;

namespace FlyingRaijin.Engine.MetaInfo;

/// <summary>Typed, non-throwing field access: a missing key and a wrong-typed value both mean "not there".</summary>
internal static class BencodeFieldExtensions
{
    internal static bool TryGet<T>(this BDictionary dictionary, string key, out T value) where T : BValue
    {
        if (dictionary.TryGetValue(key, out BValue raw) && raw is T typed)
        {
            value = typed;
            return true;
        }

        value = null;
        return false;
    }

    /// <summary>The UTF-8 string at <paramref name="key"/>, or empty if missing or not a string.</summary>
    internal static string GetString(this BDictionary dictionary, string key) =>
        dictionary.TryGet(key, out BString text) ? text.Utf8String : string.Empty;
}
