using System.Text;

namespace Domain;

/// <summary>
/// Ključ Int64 particije: 64-bitni FNV-1a sa završnim miješanjem bitova (fmix64), preko cijelog
/// Int64 opsega, kao na Vježbi 1. Ulaz ima prefiks vrste ključa: <c>sector:4-3</c>,
/// <c>account:user1</c>, <c>order:9f2c…</c> (db.md 2). <c>string.GetHashCode()</c> nije upotrebljiv,
/// jer u .NET-u daje drugu vrijednost u svakom procesu.
/// </summary>
public static class PartitionKeyHelper
{
    private const ulong FnvOffset = 14695981039346656037UL;
    private const ulong FnvPrime = 1099511628211UL;

    /// <summary>Ključ particije AirspaceService-a za sektor.</summary>
    public static long ForSector(string sectorId) => Hash("sector:" + sectorId);

    /// <summary>Ključ particije OrderService-a za korisnika.</summary>
    public static long ForAccount(string userId) => Hash("account:" + userId);

    /// <summary>Ključ particije DeliveryOrchestrator-a za narudžbu.</summary>
    public static long ForOrder(string orderId) => Hash("order:" + orderId);

    /// <summary>
    /// Broj particije, od 0, u koju ključ pada kada <c>UniformInt64Partition</c> dijeli cijeli Int64
    /// opseg na <paramref name="partitionCount"/> jednakih dijelova (tech.md 2.2). Ostatak, ako
    /// postoji, pripada posljednjoj particiji. Služi za provjeru raspodjele bez klastera.
    /// </summary>
    public static int PartitionIndex(long key, int partitionCount)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(partitionCount);

        var offset = (UInt128)unchecked((ulong)(key - long.MinValue));   // 0 za long.MinValue
        var rangeSize = (UInt128.One << 64) / (uint)partitionCount;
        return (int)UInt128.Min(offset / rangeSize, (UInt128)(partitionCount - 1));
    }

    private static long Hash(string value)
    {
        ulong hash = FnvOffset;
        foreach (byte b in Encoding.UTF8.GetBytes(value))
        {
            hash ^= b;
            hash = unchecked(hash * FnvPrime);
        }
        return unchecked((long)Mix(hash));              // cijeli Int64 opseg
    }

    private static ulong Mix(ulong h)                   // završno miješanje, fmix64
    {
        unchecked
        {
            h ^= h >> 33; h *= 0xff51afd7ed558ccdUL;
            h ^= h >> 33; h *= 0xc4ceb9fe1a85ec53UL;
            return h ^ (h >> 33);
        }
    }
}
