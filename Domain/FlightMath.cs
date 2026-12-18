namespace Domain;

/// <summary>
/// Slotovi leta za polazni slot s0 i rutu dužine d (prd.md 4, db.md 5 i 10).
/// Dron je u k-tom sektoru rute u slotu s0 + k − 1, a povratak traje onoliko slotova koliko je trajao let.
/// </summary>
public static class FlightMath
{
    /// <summary>Slot u kojem je dron u k-tom sektoru rute (k od 1): s0 + k − 1.</summary>
    public static long SectorSlot(long departureSlot, int k) => departureSlot + CheckPositive(k, nameof(k)) - 1;

    /// <summary>Posljednji slot leta: s0 + d − 1. Paket je isporučen na kraju tog slota.</summary>
    public static long LastFlightSlot(long departureSlot, int distance) =>
        departureSlot + CheckPositive(distance, nameof(distance)) - 1;

    /// <summary>Prvi slot poslije leta: s0 + d. Od njegovog početka let se može upisati kao isporučen (tech.md 6.3).</summary>
    public static long DeliverySlot(long departureSlot, int distance) =>
        departureSlot + CheckPositive(distance, nameof(distance));

    /// <summary>FreeAtSlot poslije isporuke: s0 + 2d.</summary>
    public static long FreeAtSlotAfterDelivery(long departureSlot, int distance) =>
        departureSlot + 2L * CheckPositive(distance, nameof(distance));

    /// <summary>FreeAtSlot poslije prekida u k-tom sektoru (k = broj sektora u <c>Visited</c>): s0 + 2k.</summary>
    public static long FreeAtSlotAfterAbort(long departureSlot, int k) =>
        departureSlot + 2L * CheckPositive(k, nameof(k));

    /// <summary>Očekivano vrijeme isporuke: početak slota s0 + d, u UTC-u.</summary>
    public static DateTime ExpectedDeliveryAt(ISlotClock clock, long departureSlot, int distance)
    {
        ArgumentNullException.ThrowIfNull(clock);
        return clock.SlotStart(DeliverySlot(departureSlot, distance));
    }

    private static int CheckPositive(int value, string name) =>
        value >= 1 ? value : throw new ArgumentOutOfRangeException(name, value, "Mora biti najmanje 1.");
}
