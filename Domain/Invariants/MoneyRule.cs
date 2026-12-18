namespace Domain;

/// <summary>
/// Pravilo 3, Money (db.md 11): iznosi narudžbe odgovaraju <c>ledger</c>-u i tabeli iz prd.md 7, nema
/// i Refund i StormRefund za istu narudžbu, razlog postoji tačno za stanja koja ga imaju, a stanje
/// računa odgovara dnevniku i narudžbama korisnika.
/// </summary>
/// <remarks>
/// Kršenja narudžbe imaju orderId u Subject, a kršenja računa userId, jer račun ne pripada jednoj narudžbi.
/// </remarks>
public sealed class MoneyRule : IInvariantRule
{
    public ViolationRule Rule => ViolationRule.Money;

    public IEnumerable<Violation> Check(SystemSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        var entriesByOrder = snapshot.Ledger
            .Where(entry => entry.OrderId is not null)
            .ToLookup(entry => entry.OrderId!, StringComparer.Ordinal);

        foreach (var order in snapshot.Orders)
        {
            foreach (var problem in OrderProblems(order, entriesByOrder[order.OrderId]))
                yield return new Violation { Rule = Rule, Subject = order.OrderId, Details = problem };
        }

        var entriesByUser = snapshot.Ledger.ToLookup(entry => entry.UserId, StringComparer.Ordinal);
        var ordersByUser = snapshot.Orders.ToLookup(order => order.UserId, StringComparer.Ordinal);

        foreach (var account in snapshot.Accounts)
        {
            foreach (var problem in AccountProblems(account, entriesByUser[account.UserId], ordersByUser[account.UserId]))
                yield return new Violation { Rule = Rule, Subject = account.UserId, Details = problem };
        }
    }

    private static IEnumerable<string> OrderProblems(Order order, IEnumerable<LedgerEntry> entries)
    {
        var types = entries.Select(entry => entry.Type).ToHashSet();
        long Has(LedgerType type) => types.Contains(type) ? 1 : 0;

        var c = order.PriceCents;
        var held = c * Has(LedgerType.Hold) - c * Has(LedgerType.Release) - c * Has(LedgerType.Charge);
        var charged = c * Has(LedgerType.Charge);
        var refunded = c * (Has(LedgerType.Refund) + Has(LedgerType.StormRefund));

        if (order.HeldCents != held || order.ChargedCents != charged || order.RefundedCents != refunded)
            yield return $"iznosi {Amounts(order)} ne odgovaraju ledger-u, po kojem su {held} / {charged} / {refunded}";

        if (!MatchesStatus(order))
            yield return $"iznosi {Amounts(order)} ne odgovaraju stanju {order.Status} uz cijenu {c}";

        if (types.Contains(LedgerType.Refund) && types.Contains(LedgerType.StormRefund))
            yield return "postoje i Refund i StormRefund";

        if (order.Reason is { } reason && !Reasons.IsAllowed(reason, order.Status))
            yield return $"razlog {reason} za stanje {order.Status}";

        if (order.Reason is null && HasReason(order.Status))
            yield return $"stanje {order.Status} bez razloga";
    }

    /// <summary>Tabela iz prd.md 7: blokirano / naplaćeno / vraćeno za stanje narudžbe.</summary>
    private static bool MatchesStatus(Order order)
    {
        var c = order.PriceCents;
        bool Is(long held, long charged, long refunded) =>
            order.HeldCents == held && order.ChargedCents == charged && order.RefundedCents == refunded;

        return order.Status switch
        {
            OrderStatus.Created => Is(c, 0, 0),
            OrderStatus.Processing => Is(c, 0, 0) || Is(0, c, 0),
            OrderStatus.InFlight or OrderStatus.Delivered => Is(0, c, 0),
            OrderStatus.Rejected or OrderStatus.Cancelled => Is(0, 0, 0) || Is(0, c, c),
            OrderStatus.Refunded => Is(0, c, c),
            _ => false,
        };
    }

    /// <summary>Odbijena, otkazana i vraćena narudžba uvijek ima razlog (prd.md 5.5).</summary>
    private static bool HasReason(OrderStatus status) =>
        status is OrderStatus.Rejected or OrderStatus.Cancelled or OrderStatus.Refunded;

    private static IEnumerable<string> AccountProblems(Account account, IEnumerable<LedgerEntry> entries, IEnumerable<Order> orders)
    {
        var list = entries.ToArray();
        long Sum(params LedgerType[] types) => list.Where(entry => types.Contains(entry.Type)).Sum(entry => entry.AmountCents);

        var balance = Sum(LedgerType.Seed) + Sum(LedgerType.Refund, LedgerType.StormRefund) - Sum(LedgerType.Charge);
        if (account.BalanceCents != balance)
            yield return $"BalanceCents {account.BalanceCents}, a po ledger-u {balance}";

        var held = orders.Sum(order => order.HeldCents);
        if (account.HeldCents != held)
            yield return $"HeldCents {account.HeldCents}, a zbir HeldCents narudžbi {held}";

        if (account.HeldCents > account.BalanceCents)
            yield return $"HeldCents {account.HeldCents} je veći od BalanceCents {account.BalanceCents}";
    }

    private static string Amounts(Order order) => $"{order.HeldCents} / {order.ChargedCents} / {order.RefundedCents}";
}
