namespace Arivi.Bencode;

public sealed class BInteger : BValue
{
    public long Value { get; }

    public BInteger(long value)
    {
        Value = value;
    }

    public override string ToString() => Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
}
