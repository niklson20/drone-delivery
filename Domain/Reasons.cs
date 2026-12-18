namespace Domain;

/// <summary>
/// Tekst razloga za korisnika i konačna stanja koja svaki <see cref="StopReason"/> dozvoljava
/// (prd.md 5.5).
/// </summary>
public static class Reasons
{
    /// <summary>Najmanji i najveći korak koji se može namjerno oboriti u testnom režimu (db.md 7).</summary>
    public const int MinFailStep = 1;
    public const int MaxFailStep = 4;

    private static readonly Dictionary<StopReason, OrderStatus[]> Statuses = new()
    {
        [StopReason.InsufficientFunds] = [OrderStatus.Rejected],
        [StopReason.NoDrone] = [OrderStatus.Rejected],
        [StopReason.NoSlot] = [OrderStatus.Rejected],
        [StopReason.TestFailure] = [OrderStatus.Rejected],
        [StopReason.UserCancelled] = [OrderStatus.Cancelled],
        [StopReason.Storm] = [OrderStatus.Cancelled, OrderStatus.Refunded],
        [StopReason.MissedDeparture] = [OrderStatus.Cancelled],
    };

    /// <summary>Konačna stanja koja razlog dozvoljava.</summary>
    public static IReadOnlyList<OrderStatus> AllowedStatuses(StopReason reason) =>
        Statuses.TryGetValue(reason, out var statuses)
            ? statuses
            : throw new ArgumentOutOfRangeException(nameof(reason), reason, "Nepoznat razlog.");

    /// <summary>Da li narudžba u stanju <paramref name="status"/> smije imati razlog <paramref name="reason"/>.</summary>
    public static bool IsAllowed(StopReason reason, OrderStatus status) =>
        AllowedStatuses(reason).Contains(status);

    /// <summary>
    /// Tekst za korisnika. Uz TestFailure <paramref name="failedStep"/> je obavezan, od 1 do 4,
    /// a uz ostale razloge ga nema.
    /// </summary>
    public static string Text(StopReason reason, int? failedStep = null)
    {
        if (reason == StopReason.TestFailure)
        {
            if (failedStep is not (>= MinFailStep and <= MaxFailStep))
                throw new ArgumentOutOfRangeException(nameof(failedStep), failedStep, "TestFailure traži korak od 1 do 4.");

            return $"testni otkaz koraka {failedStep}";
        }

        if (failedStep is not null)
            throw new ArgumentException("Korak se zadaje samo uz TestFailure.", nameof(failedStep));

        return reason switch
        {
            StopReason.InsufficientFunds => "nedovoljno sredstava na računu",
            StopReason.NoDrone => "nema slobodnog drona u bazi",
            StopReason.NoSlot => "nema slobodnog termina za let",
            StopReason.UserCancelled => "otkazao korisnik",
            StopReason.Storm => "oluja",
            StopReason.MissedDeparture => "propušten polazak",
            _ => throw new ArgumentOutOfRangeException(nameof(reason), reason, "Nepoznat razlog."),
        };
    }
}
