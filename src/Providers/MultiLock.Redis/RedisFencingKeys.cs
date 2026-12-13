using System.Globalization;
using System.Text;

namespace MultiLock.Redis;

internal static class RedisFencingKeys
{
    private const int SlotCount = 16384;
    private static readonly string[] tags = BuildTags();

    internal static string Counter(string prefix, string name)
    {
        int slot = Slot($"{prefix}:{name}");
        return $"{{{tags[slot]}}}:{prefix}:fencing";
    }

    // Redis Cluster hashes the UTF-8 bytes inside the braces with CRC16/XMODEM.
    internal static int Slot(string tag)
    {
        int crc = 0;
        foreach (byte value in Encoding.UTF8.GetBytes(tag))
        {
            crc ^= value << 8;
            for (int bit = 0; bit < 8; bit++)
                crc = (crc & 0x8000) == 0 ? crc << 1 : (crc << 1) ^ 0x1021;
        }

        return crc & (SlotCount - 1);
    }

    // Part of the stored key format. Always use the smallest non-negative decimal
    // integer that hashes to the slot, with no leading zeros.
    private static string[] BuildTags()
    {
        var result = new string[SlotCount];
        int remaining = SlotCount;
        for (int candidate = 0; remaining > 0; candidate++)
        {
            string tag = candidate.ToString(CultureInfo.InvariantCulture);
            int slot = Slot(tag);
            if (result[slot] != null) continue;

            result[slot] = tag;
            remaining--;
        }

        return result;
    }
}
