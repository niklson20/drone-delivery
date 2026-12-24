namespace Domain;

/// <summary>
/// Pravilo 3, Money (db.md 11): iznosi narudžbe odgovaraju zbiru iz <c>ledger</c>-a i tabeli iz
/// prd.md 7, narudžba ima najviše jednu stavku istog tipa i nema i Refund i StormRefund, razlog
/// postoji tačno za stanja koja ga imaju, a stanje računa odgovara dnevniku i narudžbama korisnika.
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
        var byType = entries.ToLookup(entry => entry.Type);
        long Sum(LedgerType type) => byType[type].Sum(entry => entry.AmountCents);

        var held = Sum(LedgerType.Hold) - Sum(LedgerType.Release) - Sum(LedgerType.Charge);
        var charged = Sum(LedgerType.Charge);
        var refunded = Sum(LedgerType.Refund) + Sum(LedgerType.StormRefund);

        if (order.HeldCents != held || order.ChargedCents != charged || order.RefundedCents != refunded)
            yield return $"iznosi {Amounts(order)} ne odgovaraju ledger-u, po kojem su {held} / {charged} / {refunded}";

        // Zbir ne otkriva dvije naplate po pola cijene, pa se broj stavki provjerava posebno.
        foreach (var group in byType.Where(group => group.Count() > 1))
            yield return $"stavki tipa {group.Key} je {group.Count()}, a dozvoljena je najviše jedna";

        if (!MatchesStatus(order))
            yield return $"iznosi {Amounts(order)} ne odgovaraju stanju {order.Status} uz cijenu {order.PriceCents}";

        if (byType.Contains(LedgerType.Refund) && byType.Contains(LedgerType.StormRefund))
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
