namespace Domain;

/// <summary>Konstante svijeta: mreža, zone, baze, dronovi, cijena i korisnici (prd.md 4, tech.md 2.1).</summary>
public static class World
{
    /// <summary>Mreža ima GridSize × GridSize sektora.</summary>
    public const int GridSize = 10;

    /// <summary>Zona ima ZoneSize × ZoneSize sektora.</summary>
    public const int ZoneSize = 5;

    /// <summary>Broj zona po jednoj osi.</summary>
    public const int ZonesPerAxis = GridSize / ZoneSize;

    public const int ZoneCount = ZonesPerAxis * ZonesPerAxis;

    public const int DronesPerBase = 3;

    /// <summary>Osnovna cijena dostave, u centima.</summary>
    public const long BasePriceCents = 300;

    /// <summary>Cijena po sektoru rute, u centima: ukupno BasePriceCents + d · PricePerSectorCents.</summary>
    public const long PricePerSectorCents = 30;

    public const int UserCount = 11;

    /// <summary>Početno stanje računa korisnika <c>user0</c>, u centima.</summary>
    public const long User0InitialBalanceCents = 100;

    /// <summary>Početno stanje računa ostalih korisnika, u centima.</summary>
    public const long InitialBalanceCents = 10_000;

    /// <summary>Baze, po broju zone: (2, 2), (7, 2), (2, 7) i (7, 7).</summary>
    public static IReadOnlyList<Sector> Bases { get; } =
        Array.AsReadOnly(new[] { new Sector(2, 2), new Sector(7, 2), new Sector(2, 7), new Sector(7, 7) });

    /// <summary>Svih 100 sektora mreže, red po red.</summary>
    public static IReadOnlyList<Sector> AllSectors { get; } =
        Array.AsReadOnly(Enumerable.Range(0, GridSize)
            .SelectMany(y => Enumerable.Range(0, GridSize).Select(x => new Sector(x, y)))
            .ToArray());

    /// <summary>Korisnici <c>user0</c> do <c>user10</c>.</summary>
    public static IReadOnlyList<string> UserIds { get; } =
        Array.AsReadOnly(Enumerable.Range(0, UserCount).Select(i => $"user{i}").ToArray());

    /// <summary>Početno stanje računa korisnika, u centima.</summary>
    public static long InitialBalanceOf(string userId)
    {
        if (!UserIds.Contains(userId))
            throw new ArgumentOutOfRangeException(nameof(userId), userId, "Nepoznat korisnik.");

        return userId == UserIds[0] ? User0InitialBalanceCents : InitialBalanceCents;
    }
}
