namespace ReceiptChecker.Services;

public static class SwedishText
{
    public static string Category(string category) => category switch
    {
        "Baby & child" => "Barn & barnprodukter",
        "Personal care" => "Personlig vård",
        "Household & cleaning" => "Hushåll & rengöring",
        "Snacks & sweets" => "Snacks & godis",
        "Fruit & vegetables" => "Frukt & grönsaker",
        "Meat, fish & protein" => "Kött, fisk & protein",
        "Dairy & eggs" => "Mejeri & ägg",
        "Bread & bakery" => "Bröd & bageri",
        "Breakfast & cereal" => "Frukost & flingor",
        "Drinks" => "Drycker",
        "Ready meals" => "Färdigmat",
        "Pantry & cooking" => "Skafferi & matlagning",
        "Bags" => "Påsar",
        "Sauces" => "Såser",
        "Spices" => "Kryddor",
        "Pets" => "Husdjur",
        "Flowers & plants" => "Blommor & växter",
        "Clothing & accessories" => "Kläder & accessoarer",
        "Misc" => "Övrigt",
        "Deposits" => "Pant",
        "Discounts" => "Rabatter",
        "Other / review" => "Övrigt / granska",
        _ => category
    };

    public static string Warning(string warning)
    {
        const string unreadRowPrefix = "Could not interpret item row: ";
        if (warning.StartsWith(unreadRowPrefix, StringComparison.Ordinal))
            return "Kunde inte tolka kvittoraden: " + warning[unreadRowPrefix.Length..];

        return warning switch
        {
            "Conflicting payment totals were found. Check the original receipt." => "Flera olika betalsummor hittades. Kontrollera originalkvittot.",
            "Extracted items do not match the payment total. Treat this breakdown as incomplete and check the original receipt." => "De tolkade varuraderna stämmer inte med betalsumman. Sammanställningen kan vara ofullständig – kontrollera originalkvittot.",
            "The purchase date could not be read." => "Kunde inte läsa inköpsdatumet.",
            "The payment total could not be read; extracted spending is unverified." => "Kunde inte läsa betalsumman; den tolkade summan är inte verifierad.",
            _ => warning
        };
    }
}
