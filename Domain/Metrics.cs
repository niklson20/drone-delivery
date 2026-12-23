namespace Domain;

/// <summary>Rezultat <see cref="Metrics.Compute"/> (tech.md 10). T dodaje ruta, jer ga sage ne sadrže.</summary>
public sealed record MetricsResult
{
    /// <summary>Početak intervala, uključen; null znači bez donje granice.</summary>
    public DateTime? From { get; init; }

    /// <summary>Kraj intervala, isključen; null znači bez gornje granice.</summary>
    public DateTime? To { get; init; }

    /// <summary>Broj saga u intervalu; jednak je zbiru isporučenih, otkazanih, vraćenih, odbijenih i aktivnih.</summary>
    public int Total { get; init; }

    /// <summary>Sage sa DecidedAt: odbijene ili uspješno naplaćene (prd.md 11, P8).</summary>
    public int Decided { get; init; }

    public int Delivered { get; init; }

    public int Cancelled { get; init; }

    public int Refunded { get; init; }

    /// <summary>Broj odbijenih po razlogu; razlog bez ijedne odbijene nije u rječniku.</summary>
    public required IReadOnlyDictionary<StopReason, int> RejectedByReason { get; init; }

    /// <summary>Sage koje još nisu Done.</summary>
    public int Active { get; init; }

    /// <summary>
    /// <see cref="Decided"/> podijeljeno trajanjem od najranijeg CreatedAt do najkasnijeg DecidedAt, u minutama;
    /// null kada nema odlučenih saga ili je trajanje 0.
    /// </summary>
    public double? ThroughputPerMinute { get; init; }

    /// <summary>95. percentil od DecidedAt − CreatedAt, u milisekundama; null kada nema odlučenih saga.</summary>
    public double? P95Ms { get; init; }
}

/// <summary>Metrike iz saga (tech.md 10): čista funkcija, bez Service Fabric-a.</summary>
public static class Metrics
{
    private const int Percentile = 95;

    /// <summary>
    /// Metrike saga čiji je CreatedAt u intervalu [<paramref name="from"/>, <paramref name="to"/>), u UTC-u.
    /// Granica koja je null je otvorena.
    /// </summary>
    public static MetricsResult Compute(IEnumerable<Saga> sagas, DateTime? from, DateTime? to)
    {
        ArgumentNullException.ThrowIfNull(sagas);

        var inRange = sagas
            .Where(s => (from is null || s.CreatedAt >= from) && (to is null || s.CreatedAt < to))
            .ToArray();
        var decided = inRange.Where(s => s.DecidedAt is not null).ToArray();
        // StopStatus se upisuje već na početku kompenzacije, a konačan je tek u stanju Done (db.md 7).
        var done = inRange.Where(s => s.State == SagaState.Done).ToArray();

        return new MetricsResult
        {
            From = from,
            To = to,
            Total = inRange.Length,
            Decided = decided.Length,
            Delivered = done.Count(s => s.StopStatus == OrderStatus.Delivered),
            Cancelled = done.Count(s => s.StopStatus == OrderStatus.Cancelled),
            Refunded = done.Count(s => s.StopStatus == OrderStatus.Refunded),
            RejectedByReason = done
                .Where(s => s.StopStatus == OrderStatus.Rejected)
                .GroupBy(s => s.StopReason!.Value)
                .OrderBy(group => group.Key)
                .ToDictionary(group => group.Key, group => group.Count()),
            Active = inRange.Length - done.Length,
            ThroughputPerMinute = Throughput(inRange, decided),
            P95Ms = P95(decided),
        };
    }

    private static double? Throughput(Saga[] inRange, Saga[] decided)
    {
        if (decided.Length == 0)
            return null;

        var duration = decided.Max(s => s.DecidedAt!.Value) - inRange.Min(s => s.CreatedAt);
        return duration > TimeSpan.Zero ? decided.Length / duration.TotalMinutes : null;
    }

    /// <summary>Metoda najbližeg ranga: element na mjestu ⌈0,95 · n⌉, brojano od 1, u cijelim brojevima.</summary>
    private static double? P95(Saga[] decided)
    {
        if (decided.Length == 0)
            return null;

        var durations = decided.Select(s => s.DecidedAt!.Value - s.CreatedAt).Order().ToArray();
        var rank = (Percentile * durations.Length + 99) / 100;
        return durations[rank - 1].TotalMilliseconds;
    }
}
