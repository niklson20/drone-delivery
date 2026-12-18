namespace Domain;

/// <summary>
/// Zone mreže, brojevi 0 do 3: zona sektora je ⌊x / 5⌋ + 2 · ⌊y / 5⌋ (db.md 3).
/// Svaka zona ima svoju bazu, svoja 3 drona i imenovanu particiju DroneService-a (db.md 2).
/// </summary>
public static class Zones
{
    /// <summary>Broj zone sektora. Sektor van mreže baca izuzetak.</summary>
    public static int Of(Sector sector)
    {
        if (!sector.IsInGrid)
            throw new ArgumentOutOfRangeException(nameof(sector), sector, "Sektor nije u mreži.");

        return sector.X / World.ZoneSize + World.ZonesPerAxis * (sector.Y / World.ZoneSize);
    }

    /// <summary>Baza zone.</summary>
    public static Sector BaseOf(int zone) => World.Bases[Check(zone)];

    /// <summary>Svih 25 sektora zone.</summary>
    public static Sector[] SectorsOf(int zone)
    {
        Check(zone);
        return World.AllSectors.Where(sector => Of(sector) == zone).ToArray();
    }

    /// <summary>droneId-jevi zone: <c>z{n}-d1</c> do <c>z{n}-d3</c> (db.md 3).</summary>
    public static string[] DroneIdsOf(int zone)
    {
        Check(zone);
        return Enumerable.Range(1, World.DronesPerBase).Select(i => $"z{zone}-d{i}").ToArray();
    }

    /// <summary>Ime particije DroneService-a, ujedno zoneId: <c>zone-{n}</c> (db.md 2 i 3).</summary>
    public static string PartitionName(int zone) => $"zone-{Check(zone)}";

    /// <summary>
    /// Broj zone iz imena particije DroneService-a, obrnuto od <see cref="PartitionName"/>.
    /// Ime koje nije <c>zone-0</c> do <c>zone-3</c> baca izuzetak.
    /// </summary>
    public static int OfPartitionName(string partitionName)
    {
        ArgumentException.ThrowIfNullOrEmpty(partitionName);
        for (var zone = 0; zone < World.ZoneCount; zone++)
        {
            if (string.Equals(PartitionName(zone), partitionName, StringComparison.Ordinal))
                return zone;
        }

        throw new ArgumentOutOfRangeException(nameof(partitionName), partitionName, "Nepostojeća particija zone.");
    }

    private static int Check(int zone) =>
        zone is >= 0 and < World.ZoneCount
            ? zone
            : throw new ArgumentOutOfRangeException(nameof(zone), zone, "Nepostojeća zona.");
}
