namespace Domain;

/// <summary>
/// Log petlje sage. <c>Domain</c> nema pakete (tech.md 2.1), pa SagaRunner ne prima <c>ILogger</c>:
/// orkestrator implementira ovaj interfejs strukturiranim <c>ILogger</c> pozivima sa orderId, stanjem
/// sage i pokušajem (tech.md 10).
/// </summary>
public interface ISagaLog
{
    /// <summary>Novo stanje sage je upisano (Information).</summary>
    void StateSaved(Saga saga);

    /// <summary>
    /// Nepoznat ishod koraka: izuzetak iz poziva učesnika ili iz upisa (tech.md 5.5). <paramref name="saga"/>
    /// je posljednje pročitano stanje, ili null ako čitanje nije uspjelo, a <paramref name="call"/> poziv
    /// koji nije uspio, ako je to bio poziv. <paramref name="failures"/> je broj uzastopnih neuspjeha istog
    /// koraka; kada je <paramref name="isError"/> true (od 20. neuspjeha), upis je greška, a inače upozorenje.
    /// </summary>
    void StepFailed(string orderId, Saga? saga, SagaCall? call, int failures, bool isError, Exception exception);

    /// <summary>
    /// Ishod koji u ispravnom toku nije moguć, ili prelaz koji <see cref="SagaTransitions"/> ne dozvoljava.
    /// Saga se ne mijenja, a upis je greška (tech.md 5.5).
    /// </summary>
    void Unexpected(string orderId, Saga? saga, string problem);

    /// <summary>Čitanje aktivnih saga nije uspjelo; petlja pokušava ponovo u sljedećem otkucaju (upozorenje).</summary>
    void LoopFailed(Exception exception);
}
