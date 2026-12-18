using Contracts;
using Domain;
using Infrastructure;
using Xunit;

namespace Tests.Integration;

/// <summary>
/// Računi, seed i čitanje u OrderService-u (zadatak 3.2). Svaki test koristi svoje <c>test-{guid}</c>
/// korisnike, a ne korisnike iz seed-a. Prije pokretanja: <c>.\skripte\deploy.ps1 -SlotSeconds 5 -TestMode</c>.
/// </summary>
[Trait("Zadatak", "3.2")]
public sealed class OrderAccountTests
{
    private const long SeedCents = 10_000;

    // Dovoljno korisnika da gotovo sigurno pokriju sve 4 particije.
    private const int PartitionTestUsers = 16;

    private readonly Proxies _proxies = new(Cluster.CallTimeout);

    [Fact]
    public async Task RepeatedSeedDoesNotChangeAccount()
    {
        var userId = Cluster.NewTestUserId();

        await SeedAsync(userId, SeedCents);
        var first = await AccountStateAsync(userId);

        // Drugi seed, pa i seed sa drugim iznosom: txId seed:{userId} već postoji, pa se ništa ne mijenja.
        await SeedAsync(userId, SeedCents);
        var second = await AccountStateAsync(userId);
        await SeedAsync(userId, SeedCents / 2);
        var third = await AccountStateAsync(userId);

        var expectedAccount = new Account { UserId = userId, BalanceCents = SeedCents, HeldCents = 0 };
        Assert.Equal(expectedAccount, first.Account);
        Assert.Equal(first, second);
        Assert.Equal(first, third);

        var entry = Assert.Single(first.Ledger);
        Assert.Equal(Keys.SeedTxId(userId), entry.TxId);
        Assert.Equal(LedgerType.Seed, entry.Type);
        Assert.Null(entry.OrderId);
        Assert.Equal(SeedCents, entry.AmountCents);
    }

    [Fact]
    public async Task EveryAccountIsInPartitionOfForAccount()
    {
        var userIds = Enumerable.Range(0, PartitionTestUsers).Select(_ => Cluster.NewTestUserId()).ToArray();
        foreach (var userId in userIds)
            await SeedAsync(userId, SeedCents);

        using var fabric = Cluster.Connect();
        var partitions = await Cluster.GetInt64PartitionsAsync(fabric, Proxies.OrderServiceUri);
        Assert.Equal(4, partitions.Length);

        var found = new List<string>();
        foreach (var partition in partitions)
        {
            var snapshot = await Cluster.RetryAsync(() =>
                _proxies.OrderService<IOrderService>(partition.LowKey).GetSnapshotAsync(CancellationToken.None));

            // Provjerava se svaki račun particije, i iz drugih testova, ne samo korisnici ovog testa.
            foreach (var account in snapshot.Accounts)
            {
                var key = PartitionKeyHelper.ForAccount(account.UserId);
                Assert.True(partition.LowKey <= key && key <= partition.HighKey,
                    $"Račun {account.UserId} je u particiji [{partition.LowKey}, {partition.HighKey}], a ForAccount daje {key}.");
                found.Add(account.UserId);
            }
        }

        // Svaki račun ovog testa postoji tačno jednom, u svojoj particiji.
        foreach (var userId in userIds)
            Assert.Single(found, id => id == userId);
    }

    [Fact]
    public async Task OrderQueriesWorkOnSameListener()
    {
        var userId = Cluster.NewTestUserId();
        var partitionKey = PartitionKeyHelper.ForAccount(userId);
        await SeedAsync(userId, SeedCents);

        // Servis ima jedan listener, pa poziv preko IOrderQueries koji uspije ide kroz njega (tech.md 4).
        var queries = _proxies.OrderService<IOrderQueries>(partitionKey);
        var orderId = Keys.OrderId(userId, Guid.NewGuid().ToString("N"));

        var order = await Cluster.RetryAsync(() => queries.GetOrderAsync(userId, orderId, CancellationToken.None));
        var list = await Cluster.RetryAsync(() => queries.ListOrdersAsync(userId, CancellationToken.None));

        Assert.Null(order);
        Assert.Empty(list);
    }

    // Seed je idempotentan, pa se poslije neuspjelog poziva smije ponoviti.
    private async Task SeedAsync(string userId, long cents)
    {
        var result = await Cluster.RetryAsync(() =>
            _proxies.OrderService<IOrderService>(PartitionKeyHelper.ForAccount(userId))
                .SeedAccountAsync(userId, cents, CancellationToken.None));
        Assert.Equal(SeedOutcome.Ok, result.Outcome);
    }

    /// <summary>Račun korisnika i njegove stavke u ledger-u, iz snimka njegove particije.</summary>
    private async Task<AccountState> AccountStateAsync(string userId)
    {
        var snapshot = await Cluster.RetryAsync(() =>
            _proxies.OrderService<IOrderService>(PartitionKeyHelper.ForAccount(userId))
                .GetSnapshotAsync(CancellationToken.None));

        return new AccountState(
            Assert.Single(snapshot.Accounts, account => account.UserId == userId),
            snapshot.Ledger.Where(entry => entry.UserId == userId).OrderBy(entry => entry.TxId, StringComparer.Ordinal)
                .ToArray());
    }

    private sealed record AccountState(Account Account, LedgerEntry[] Ledger)
    {
        // Nizovi se porede po sadržaju, ne po referenci.
        public bool Equals(AccountState? other) =>
            other is not null && Account == other.Account && Ledger.SequenceEqual(other.Ledger);

        public override int GetHashCode() => Account.GetHashCode();
    }
}
