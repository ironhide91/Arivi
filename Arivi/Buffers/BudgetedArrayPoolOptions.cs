using System;

namespace Arivi.Buffers;

public sealed record class BudgetedArrayPoolOptions
{
    public int MaxSlots { get; init; } = 256;
    public int SlotByteSize { get; init; } = 64 * 1024;
    public bool ClearOnReturn { get; init; }

    public void Validate()
    {
        if (MaxSlots <= 0)
            throw new ArgumentOutOfRangeException(nameof(MaxSlots));
        if (SlotByteSize <= 0)
            throw new ArgumentOutOfRangeException(nameof(SlotByteSize));
    }
}
