namespace Domain;

/// <summary>
/// Dozvoljeni prelazi stanja narudžbe (prd.md 5.2). Prelaz koji nije u tabeli se odbija, pa ni
/// prelaz u isto stanje nije dozvoljen.
/// </summary>
public static class OrderTransitions
{
    private static readonly Dictionary<OrderStatus, OrderStatus[]> Allowed = new()
    {
        [OrderStatus.Created] = [OrderStatus.Processing, OrderStatus.Cancelled],
        [OrderStatus.Processing] = [OrderStatus.InFlight, OrderStatus.Rejected, OrderStatus.Cancelled],
        [OrderStatus.InFlight] = [OrderStatus.Delivered, OrderStatus.Refunded],
    };

    /// <summary>Stanja u kojima narudžba može nastati: kreirana ili, bez dovoljno sredstava, odbijena.</summary>
    private static readonly OrderStatus[] Initial = [OrderStatus.Created, OrderStatus.Rejected];

    /// <summary>
    /// Da li je dozvoljen prelaz iz <paramref name="from"/> u <paramref name="to"/>.
    /// <paramref name="from"/> je null za narudžbu koja još ne postoji (red „—" u prd.md 5.2).
    /// </summary>
    public static bool IsAllowed(OrderStatus? from, OrderStatus to) =>
        from is { } status
            ? Allowed.TryGetValue(status, out var targets) && targets.Contains(to)
            : Initial.Contains(to);
}
