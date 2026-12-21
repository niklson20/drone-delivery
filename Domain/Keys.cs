using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Domain;

/// <summary>
/// Svi ključevi iz db.md 3. Servisi ih nikad ne sastavljaju sami. zoneId i droneId sastavlja
/// <see cref="Zones"/>, a ovdje se samo pozivaju, da ih servisi uzimaju sa istog mjesta.
/// </summary>
public static class Keys
{
    /// <summary>Najveća dužina Idempotency-Key, u znakovima.</summary>
    public const int IdempotencyKeyMaxLength = 64;

    /// <summary>Dužina orderId: 16 bajtova kao 32 heksadecimalna znaka.</summary>
    public const int OrderIdLength = 32;

    /// <summary>sectorId: <c>{x}-{y}</c>, npr. <c>4-3</c>.</summary>
    public static string SectorId(Sector sector) => sector.Id;

    /// <summary>zoneId: <c>zone-{n}</c>, ujedno ime particije DroneService-a.</summary>
    public static string ZoneId(int zone) => Zones.PartitionName(zone);

    /// <summary>droneId: <c>z{n}-d{1..3}</c>; <paramref name="number"/> je od 1 do 3.</summary>
    public static string DroneId(int zone, int number)
    {
        var droneIds = Zones.DroneIdsOf(zone);
        if (number < 1 || number > droneIds.Length)
            throw new ArgumentOutOfRangeException(nameof(number), number, "Nepostojeći dron zone.");

        return droneIds[number - 1];
    }

    /// <summary>Idempotency-Key ima 1–64 znaka iz <c>[A-Za-z0-9_-]</c>.</summary>
    public static bool IsValidIdempotencyKey([NotNullWhen(true)] string? key) =>
        !string.IsNullOrEmpty(key)
        && key.Length <= IdempotencyKeyMaxLength
        && key.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-');

    /// <summary>
    /// orderId: prvih 16 bajtova SHA-256 od UTF-8 niza <c>userId + "\n" + Idempotency-Key</c>,
    /// malim heksadecimalnim slovima. Izvodi se, ne generiše: isti ulaz uvijek daje isti orderId.
    /// Neispravan Idempotency-Key baca izuzetak; Client ga odbija ranije, sa 400.
    /// </summary>
    public static string OrderId(string userId, string idempotencyKey)
    {
        ArgumentException.ThrowIfNullOrEmpty(userId);
        if (!IsValidIdempotencyKey(idempotencyKey))
            throw new ArgumentException("Neispravan Idempotency-Key.", nameof(idempotencyKey));

        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(userId + "\n" + idempotencyKey));
        return Convert.ToHexString(hash, 0, OrderIdLength / 2).ToLowerInvariant();
    }

    /// <summary>orderId ima tačno 32 mala heksadecimalna znaka.</summary>
    public static bool IsValidOrderId([NotNullWhen(true)] string? orderId) =>
        orderId is { Length: OrderIdLength } && orderId.All(c => char.IsAsciiDigit(c) || c is >= 'a' and <= 'f');

    /// <summary>slotKey: <c>{sectorId}|{slot}</c>, slot dopunjen nulama na 12 cifara, npr. <c>4-3|000029957043</c>.</summary>
    public static string SlotKey(string sectorId, long slot)
    {
        ArgumentException.ThrowIfNullOrEmpty(sectorId);
        ArgumentOutOfRangeException.ThrowIfNegative(slot);
        return string.Create(CultureInfo.InvariantCulture, $"{sectorId}|{slot:D12}");
    }

    // txId: {orderId}:{operacija}, a za seed seed:{userId} (db.md 3 i 4).

    public static string SeedTxId(string userId) => "seed:" + userId;

    public static string HoldTxId(string orderId) => orderId + ":hold";

    public static string ReleaseTxId(string orderId) => orderId + ":release";

    public static string ChargeTxId(string orderId) => orderId + ":charge";

    public static string RefundTxId(string orderId) => orderId + ":refund";

    public static string StormRefundTxId(string orderId) => orderId + ":storm-refund";

    /// <summary>closureId: GUID koji zadaje skripta, malim slovima.</summary>
    public static string ClosureId(Guid closure) => closure.ToString("D", CultureInfo.InvariantCulture);

    /// <summary>Ključ u <c>releases</c>: <c>{orderId}|{attempt}|{sectorId}</c>.</summary>
    public static string ReleaseKey(string orderId, int attempt, string sectorId) =>
        string.Create(CultureInfo.InvariantCulture, $"{orderId}|{attempt}|{sectorId}");

    /// <summary>Ključ u <c>stormOutbox</c>: <c>{closureId}|{orderId}</c>.</summary>
    public static string StormNoticeKey(string closureId, string orderId) => $"{closureId}|{orderId}";

    // Ključ u droneOutbox: {orderId}|{Delivered ili Aborted}.

    public static string DeliveredEventKey(string orderId) => orderId + "|Delivered";

    public static string AbortedEventKey(string orderId) => orderId + "|Aborted";

    // Ključevi u signals: {orderId}|cancel, {orderId}|storm|{closureId}, {orderId}|flight|{Delivered ili Aborted}.

    public static string CancelSignalKey(string orderId) => orderId + "|cancel";

    public static string StormSignalKey(string orderId, string closureId) => $"{orderId}|storm|{closureId}";

    public static string DeliveredSignalKey(string orderId) => orderId + "|flight|Delivered";

    public static string AbortedSignalKey(string orderId) => orderId + "|flight|Aborted";

    /// <summary>Da li ključ iz <c>signals</c> pripada narudžbi: svi ključevi signala počinju sa <c>{orderId}|</c>.</summary>
    public static bool IsSignalKeyOf(string signalKey, string orderId)
    {
        ArgumentNullException.ThrowIfNull(signalKey);
        ArgumentException.ThrowIfNullOrEmpty(orderId);
        return signalKey.Length > orderId.Length
               && signalKey[orderId.Length] == '|'
               && signalKey.StartsWith(orderId, StringComparison.Ordinal);
    }
}
