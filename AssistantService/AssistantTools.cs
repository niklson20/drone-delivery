using System.Text.Json.Nodes;

namespace AssistantService;

/// <summary>Nazivi i šeme alata, u OpenAI formatu (tech.md 8.2). Nijedan alat nema argument userId.</summary>
public static class AssistantTools
{
    public const string GetOrderStatus = "get_order_status";
    public const string ExplainDelay = "explain_delay";
    public const string CancelOrder = "cancel_order";

    /// <summary>Jedini argument svih alata.</summary>
    public const string OrderIdArgument = "orderId";

    private const string OrderIdRule =
        " Ako korisnik ne navede broj narudžbe, izostavi orderId ili pošalji null; ne pitaj za broj."
        + " Tada se uzima posljednja narudžba korisnika.";

    /// <summary>Šeme za zahtjev LLM-u; svaki poziv vraća novi niz.</summary>
    public static JsonArray All => new(
        CreateTool(GetOrderStatus,
            "Vraća stanje narudžbe, razlog ako je odbijena, otkazana ili vraćena, očekivano vrijeme isporuke,"
            + " odredište i cijenu. Koristi se za pitanja gdje je paket i kada stiže."),
        CreateTool(ExplainDelay,
            "Vraća uzrok kašnjenja ili neuspjeha narudžbe: neuspjele pokušaje rezervacije leta i zatvorene"
            + " sektore na ruti. Koristi se za pitanja zašto paket kasni ili zašto nije stigao."
            + " Stanje „vraćena“ znači da je let prekinut zbog oluje i da je cijeli iznos vraćen korisniku."),
        CreateTool(CancelOrder,
            "Priprema prijedlog otkazivanja narudžbe ili vraća razlog zašto otkazivanje nije moguće."
            + " Ne otkazuje narudžbu: korisnik mora sam potvrditi prijedlog dugmetom „Potvrdi“."));

    public static bool IsKnown(string name) => name is GetOrderStatus or ExplainDelay or CancelOrder;

    /// <summary>Naziv za log. Nepoznat naziv bira model i može sadržati tekst korisnika, pa se ne upisuje.</summary>
    public static string LogName(string name) => IsKnown(name) ? name : "nepoznat";

    private static JsonNode CreateTool(string name, string description) => new JsonObject
    {
        ["type"] = "function",
        ["function"] = new JsonObject
        {
            ["name"] = name,
            ["description"] = description + OrderIdRule,
            ["parameters"] = new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    [OrderIdArgument] = new JsonObject
                    {
                        ["type"] = new JsonArray("string", "null"),
                        ["description"] = "Broj narudžbe koji je naveo korisnik, ili null za posljednju narudžbu.",
                    },
                },
            },
        },
    };
}
