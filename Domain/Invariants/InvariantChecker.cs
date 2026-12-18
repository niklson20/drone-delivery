namespace Domain;

/// <summary>Rezultat checker-a: kršenja i oznaka da li je rezultat konačan (db.md 11, tech.md 10).</summary>
public sealed record InvariantCheckResult
{
    /// <summary>true samo ako u snimku nema aktivnih saga; inače se kršenja ispisuju uz oznaku „nije konačan".</summary>
    public bool IsFinal { get; init; }

    /// <summary>Kršenja svih pravila, redom pravila iz <see cref="ViolationRule"/>.</summary>
    public required Violation[] Violations { get; init; }
}

/// <summary>
/// Checker invarijanti (db.md 11): čista funkcija koja prima snimak i vraća kršenja. Sama ne
/// provjerava ništa, nego redom poziva pravila iz <see cref="Rules"/>.
/// </summary>
public static class InvariantChecker
{
    /// <summary>
    /// Sva pravila iz <c>Domain</c>, redom iz <see cref="ViolationRule"/>. Pronalaze se po interfejsu
    /// <see cref="IInvariantRule"/>, pa novo pravilo ne mijenja ovu datoteku (zadaci 2.8b i 2.8c).
    /// </summary>
    public static IReadOnlyList<IInvariantRule> Rules { get; } = FindRules();

    public static InvariantCheckResult Check(SystemSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        return new InvariantCheckResult
        {
            IsFinal = snapshot.ActiveSagaCount == 0,
            Violations = Rules.SelectMany(rule => rule.Check(snapshot)).ToArray(),
        };
    }

    private static IReadOnlyList<IInvariantRule> FindRules()
    {
        var rules = typeof(IInvariantRule).Assembly.GetTypes()
            .Where(type => type.IsClass && !type.IsAbstract && typeof(IInvariantRule).IsAssignableFrom(type))
            .Select(type => (IInvariantRule)Activator.CreateInstance(type)!)
            .OrderBy(rule => rule.Rule)
            .ToArray();

        var duplicate = rules.GroupBy(rule => rule.Rule).FirstOrDefault(group => group.Count() > 1);
        if (duplicate is not null)
            throw new InvalidOperationException($"Pravilo {duplicate.Key} ima više klasa.");

        return Array.AsReadOnly(rules);
    }
}
