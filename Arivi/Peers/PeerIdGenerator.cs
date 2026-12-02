using System;

namespace Arivi.Peers;

public static class PeerIdGenerator
{
    /// <summary>A 20-byte peer id in the common Azureus style: "-AR0001-" plus 12 random digits.</summary>
    public static byte[] Create(Random random)
    {
        byte[] id = new byte[20];
        "-AR0001-"u8.CopyTo(id);

        for (int i = 8; i < id.Length; i++)
            id[i] = (byte)('0' + random.Next(10));

        return id;
    }
}
