namespace Domain;

/// <summary>
/// Jedno pravilo checker-a, u svojoj klasi u <c>Domain/Invariants/</c>. Klasa mora imati konstruktor
/// bez parametara, jer je <see cref="InvariantChecker"/> pronalazi i pravi sam.
/// </summary>
public interface IInvariantRule
{
    /// <summary>Pravilo koje klasa provjerava; svako pravilo ima tačno jednu klasu.</summary>
    ViolationRule Rule { get; }

    /// <summary>Sva kršenja ovog pravila u snimku; prazno ako ih nema. Snimak se ne mijenja.</summary>
    IEnumerable<Violation> Check(SystemSnapshot snapshot);
}
