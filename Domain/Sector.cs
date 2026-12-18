using System.Diagnostics.CodeAnalysis;
using System.Globalization;

namespace Domain;

/// <summary>
/// Sektor mreže, (x, y). Može da sadrži i koordinate van mreže, da bi ih <c>RoutePlanner</c>
/// odbio sa OutOfGrid; parsiranje prihvata samo sektore mreže (prd.md 4, db.md 3).
/// </summary>
public readonly record struct Sector(int X, int Y)
{
    /// <summary>sectorId u obliku <c>{x}-{y}</c>, npr. <c>4-3</c> (db.md 3).</summary>
    public string Id => string.Create(CultureInfo.InvariantCulture, $"{X}-{Y}");

    /// <summary>Sektor je u mreži 10 × 10, od (0, 0) do (9, 9).</summary>
    public bool IsInGrid => X >= 0 && X < World.GridSize && Y >= 0 && Y < World.GridSize;

    /// <summary>
    /// Parsira sectorId. Prihvata samo oblik koji daje <see cref="Id"/>, za sektor u mreži:
    /// <c>"10-0"</c>, <c>"a-1"</c>, <c>"4_3"</c>, <c>"04-3"</c> i prazan niz se ne parsiraju.
    /// </summary>
    public static bool TryParse([NotNullWhen(true)] string? id, out Sector sector)
    {
        sector = default;
        if (string.IsNullOrEmpty(id))
            return false;

        var dash = id.IndexOf('-');
        if (dash <= 0 || dash != id.LastIndexOf('-'))
            return false;

        if (!int.TryParse(id.AsSpan(0, dash), NumberStyles.None, CultureInfo.InvariantCulture, out var x)
            || !int.TryParse(id.AsSpan(dash + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var y))
            return false;

        var candidate = new Sector(x, y);
        if (!candidate.IsInGrid || candidate.Id != id)
            return false;

        sector = candidate;
        return true;
    }

    /// <summary>Kao <see cref="TryParse"/>, ali neispravan sectorId baca <see cref="FormatException"/>.</summary>
    public static Sector Parse(string id) =>
        TryParse(id, out var sector) ? sector : throw new FormatException($"Neispravan sectorId: \"{id}\".");
}
