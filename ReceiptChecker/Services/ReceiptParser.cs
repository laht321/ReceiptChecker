using System.Globalization;
using System.Text.RegularExpressions;
using ReceiptChecker.Models;
using UglyToad.PdfPig;
using UglyToad.PdfPig.DocumentLayoutAnalysis.WordExtractor;

namespace ReceiptChecker.Services;

public sealed class ReceiptParser
{
    public const int MaxFileBytes = 10 * 1024 * 1024;
    private static readonly CultureInfo Swedish = CultureInfo.GetCultureInfo("sv-SE");
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromSeconds(1);
    private static readonly Regex Product = new(@"^(?<name>.+?)\s+(?<article>\d{5,14})\s+(?<price>-?\d+[,.]\d{2})\s+(?<quantity>-?\d+[,.]\d+)\s+(?<unit>st|kg|g|l|liter)\s+(?<amount>-?\d+[,.]\d{2})$", RegexOptions.IgnoreCase, RegexTimeout);
    private static readonly Regex Deposit = new(@"^\*?\s*(?<name>Pant.*?)\s+(?<price>\d+[,.]\d{2})\s+(?<quantity>\d+(?:[,.]\d+)?)\s+(?<amount>-?\d+[,.]\d{2})$", RegexOptions.IgnoreCase, RegexTimeout);
    private static readonly Regex Adjustment = new(@"^(?<name>.+?)\s+(?<amount>-\d+[,.]\d{2})$", RegexOptions.None, RegexTimeout);
    private static readonly Regex Paid = new(@"^(?:Betalat|Att betala|Summa att betala|Totalt(?: SEK)?)\s+(?<amount>-?\d+[,.]\d{2})(?:\s*kr)?$", RegexOptions.IgnoreCase, RegexTimeout);
    private static readonly Regex Date = new(@"\b\d{4}-\d{2}-\d{2}\b", RegexOptions.None, RegexTimeout);
    private static readonly Regex DateWithTime = new(@"\b\d{4}-\d{2}-\d{2},?\s+(?:kl\.?\s*)?(?<hour>[01]\d|2[0-3]):(?<minute>[0-5]\d)(?::[0-5]\d)?\b", RegexOptions.IgnoreCase, RegexTimeout);

    public Receipt ParsePdf(byte[] bytes, string fileName)
    {
        if (bytes.Length > MaxFileBytes || bytes.Length < 5 || !bytes.AsSpan(0, 5).SequenceEqual("%PDF-"u8))
            throw new InvalidDataException("Välj en giltig PDF-fil som är högst 10 MB.");

        using var document = PdfDocument.Open(bytes);
        if (document.NumberOfPages > 20)
            throw new InvalidDataException("Ett kvitto får innehålla högst 20 sidor.");

        var lines = new List<string>();
        foreach (var page in document.GetPages())
        {
            var words = page.GetWords(NearestNeighbourWordExtractor.Instance)
                .Where(word => !string.IsNullOrWhiteSpace(word.Text))
                .OrderByDescending(word => word.BoundingBox.Bottom).ToList();
            while (words.Count > 0)
            {
                var baseline = words[0].BoundingBox.Bottom;
                var row = words.Where(word => Math.Abs(word.BoundingBox.Bottom - baseline) < 3)
                    .OrderBy(word => word.BoundingBox.Left).ToList();
                lines.Add(string.Join(" ", row.Select(word => word.Text)));
                foreach (var word in row) words.Remove(word);
            }
        }
        return ParseLines(lines, fileName);
    }

    public Receipt ParseLines(IEnumerable<string> source, string fileName)
    {
        var lines = source.Select(line => Regex.Replace(line, @"\s+", " ", RegexOptions.None, RegexTimeout).Trim()).ToList();
        if (!lines.Any(line => line.Contains("ICA", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("Hittade ingen ICA-butiksrubrik. Endast ICA-kvitton stöds.");

        var store = lines.FirstOrDefault(line => line.Contains("ICA", StringComparison.OrdinalIgnoreCase))!;
        var dates = new List<DateOnly>();
        foreach (var line in lines)
        {
            foreach (Match match in Date.Matches(line))
            {
                if (DateOnly.TryParseExact(match.Value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var value) && !dates.Contains(value))
                    dates.Add(value);
            }
        }
        DateOnly? date = dates.Count > 0 ? dates[0] : null;

        // Klockslaget läses bara när det står direkt efter kvittots enda datum, till exempel
        // "2026-11-27 22:40", och bara om exakt ett sådant klockslag finns.
        TimeOnly? time = null;
        if (dates.Count == 1)
        {
            var times = lines.SelectMany(line => DateWithTime.Matches(line))
                .Select(match => new TimeOnly(int.Parse(match.Groups["hour"].Value, CultureInfo.InvariantCulture),
                    int.Parse(match.Groups["minute"].Value, CultureInfo.InvariantCulture)))
                .Distinct().ToList();
            if (times.Count == 1) time = times[0];
        }

        var items = new List<ReceiptItem>();
        var warnings = new List<string>();
        decimal? paid = null;
        var inItems = false;
        var sawTable = false;
        foreach (var line in lines)
        {
            var total = Paid.Match(line);
            if (total.Success)
            {
                var amount = Money(total.Groups["amount"].Value);
                if (paid.HasValue && paid != amount)
                    warnings.Add("Conflicting payment totals were found. Check the original receipt.");
                paid ??= amount;
                inItems = false;
                continue;
            }
            if (line.StartsWith("Beskrivning", StringComparison.OrdinalIgnoreCase) && line.Contains("Summa", StringComparison.OrdinalIgnoreCase))
            {
                sawTable = true;
                inItems = true;
                continue;
            }
            if (!inItems || line.Length == 0 || line.All(c => c == '-')) continue;
            if (line.StartsWith("Moms", StringComparison.OrdinalIgnoreCase))
            {
                inItems = false;
                continue;
            }

            var product = Product.Match(line);
            if (product.Success)
            {
                var name = product.Groups["name"].Value.TrimStart('*').Trim();
                items.Add(new ReceiptItem(name, product.Groups["article"].Value,
                    Money(product.Groups["quantity"].Value), product.Groups["unit"].Value,
                    Money(product.Groups["amount"].Value), Categorize(name)));
                continue;
            }
            var deposit = Deposit.Match(line);
            if (deposit.Success)
            {
                var quantity = Money(deposit.Groups["quantity"].Value);
                if (items.Count > 0 && items[^1].Category == "Other / review" && items[^1].Quantity == quantity)
                    items[^1] = items[^1] with { Category = "Drinks" };
                items.Add(DepositItem(deposit));
                continue;
            }
            var adjustment = Adjustment.Match(line);
            if (adjustment.Success)
            {
                items.Add(new ReceiptItem(adjustment.Groups["name"].Value, null, 1, "st",
                    Money(adjustment.Groups["amount"].Value), "Discounts"));
                continue;
            }
            warnings.Add(UnreadRowWarning + line);
        }

        if (!sawTable || items.Count == 0)
            throw new InvalidDataException("Kunde inte läsa varutabellen. Formatet stöds inte ännu; skannade kvitton kräver OCR.");
        if (!date.HasValue) warnings.Add("The purchase date could not be read.");
        if (!paid.HasValue) warnings.Add("The payment total could not be read; extracted spending is unverified.");
        else if (Math.Abs(paid.Value - items.Sum(item => item.Amount)) > 0.01m)
            warnings.Add(MismatchWarning);

        return new Receipt(fileName, store, date, paid, items, warnings)
        {
            DateNeedsReview = dates.Count != 1,
            PurchaseTime = time
        };
    }

    private const string UnreadRowWarning = "Could not interpret item row: ";
    private const string MismatchWarning = "Extracted items do not match the payment total. Treat this breakdown as incomplete and check the original receipt.";

    private static ReceiptItem DepositItem(Match deposit) => new(deposit.Groups["name"].Value, null,
        Money(deposit.Groups["quantity"].Value), "st", Money(deposit.Groups["amount"].Value), "Deposits");

    /// <summary>
    /// Uppdaterar kvitton från äldre versioner utan original-PDF:
    /// återställer pantrader som bara sparats som varningar om olästa rader
    /// (till exempel "*Pant 2,00 4 8,00"), kontrollerar betalsumman igen och tillämpar
    /// aktuella kategoriregler. Återställd pant läggs efter övriga varor eftersom
    /// den ursprungliga placeringen inte är känd.
    /// </summary>
    public static Receipt RefreshSaved(Receipt receipt, IReadOnlyDictionary<string, string>? overrides = null,
        IReadOnlyDictionary<string, string>? articleOverrides = null)
    {
        var items = receipt.Items.ToList();
        var warnings = new List<string>();
        foreach (var warning in receipt.Warnings)
        {
            var deposit = warning.StartsWith(UnreadRowWarning, StringComparison.Ordinal)
                ? Deposit.Match(warning[UnreadRowWarning.Length..])
                : Match.Empty;
            if (deposit.Success) items.Add(DepositItem(deposit));
            else if (warning != MismatchWarning) warnings.Add(warning);
        }
        if (receipt.Paid.HasValue && Math.Abs(receipt.Paid.Value - items.Sum(item => item.Amount)) > 0.01m)
            warnings.Add(MismatchWarning);

        var categorized = ApplyCurrentCategories(items);
        // Användarens val: artikelnummer går före produktnamn, som går före nyckelordsreglerna.
        if (overrides is { Count: > 0 } || articleOverrides is { Count: > 0 })
        {
            categorized = categorized.Select(item =>
                item.Category is ("Deposits" or "Discounts") ? item
                : item.ArticleNumber is { } article && articleOverrides?.TryGetValue(article, out var byArticle) == true ? item with { Category = byArticle }
                : overrides?.TryGetValue(item.Name, out var byName) == true ? item with { Category = byName }
                : item).ToList();
        }
        return receipt with { Items = categorized, Warnings = warnings };
    }

    /// <summary>Kategorier som användaren kan välja för en produkt, i regelordning.</summary>
    public static IReadOnlyList<string> SelectableCategories =>
        Rules.Select(rule => rule.Category).Append("Other / review").Distinct().ToList();

    private static decimal Money(string text) => decimal.Parse(text.Replace('.', ','), NumberStyles.Number, Swedish);

    /// <summary>
    /// Tillämpar aktuella kategoriregler på nytt på varor som sparats med äldre regler.
    /// Pant och rabatter behålls, och en okänd vara som följs direkt av en pant med
    /// samma mängd tolkas som en dryck, precis som vid import.
    /// </summary>
    public static IReadOnlyList<ReceiptItem> ApplyCurrentCategories(IReadOnlyList<ReceiptItem> items)
    {
        var result = new List<ReceiptItem>(items.Count);
        foreach (var item in items)
        {
            if (item.Category is "Deposits" or "Discounts")
            {
                if (item.Category == "Deposits" && result.Count > 0 && result[^1].Category == "Other / review" && result[^1].Quantity == item.Quantity)
                    result[^1] = result[^1] with { Category = "Drinks" };
                result.Add(item);
            }
            else
            {
                result.Add(item with { Category = Categorize(item.Name) });
            }
        }
        return result;
    }

    private static readonly (string Category, string[] Keywords)[] Rules =
        [
            ("Baby & child", ["BabySemp", "Tvättser", "Fruktmums", "Fruktstång Jordgub", "fruktstång", "Tvättser lock opar", "up&go", "comfort s", "nan pro", "min frukt", "blöj", "blöja", "barnmat", "välling", "ersättning", "barnservett", "nappar"]),
            ("Personal care", ["Karies", "Babl Tandb", "Jordan Tandb B 1p", "Refill eltandborst", "Snail Peptide Mask", "Tissue Mask Dry", "Nourishin Body Lot", "schampo", "shampoo", "balsam", "tvål", "tandkräm", "tandkr", "tandborste", "plackers", "proemalj", "deodorant", "deo", "hudkräm", "rakning", "hygien", "bindor", "tampong", "trosskydd", "inkontinens", "discreet", "desinficer", "menthol"]),
            ("Household & cleaning", ["Bad & Toalett 24p", "Mat & Kök hushåll", "Diskmed", "diskmedel", "tvättmedel", "color", "sköljmedel", "disksvamp", "diskborste", "svinto", "rengöring", "toalett", "toalettpapper", "hushållspapper", "soppåse", "avfallspåse", "städspray", "batteri", "knappcell", "dammsugpåse", "engångshandske", "fryspåsar", "ziplock", "oblekta", "lampolja", "spolarvätska", "briketter", "ugn g4"]),
            ("Snacks & sweets", ["pistage", "Pistagelängd", "pistasch", "cashew", "Västkust Räfflade", "räfflade", "Helnöt", "Fizzypop", "Saffransmazarin", "Cookie tripp.chokl", "cookies", "biscoff", "TUC Sour Cream&Oni", "sour cream", "sourcream", "lättsaltade", "vinäger & salt", "potatischi", "tortilla chips", "super crunch", "Digestive", "TUC thin", "Dipmix Holiday", "Dippmix Ranch", "dippmix", "Schweizernöt", "Dippmix Sweet Chil", "chips", "fudge", "g&b", "mintkrokant", "choklad", "chocolate", "proteinbar", "frukt bar", "godis", "japp", "glass", "piggelin", "strawberry twist", "skruven", "bon bons", "palle kuling", "tablettask", "hallonkräm", "jordgubbstopp", "lösgodis", "kex", "kaka", "kakor", "snacks", "popcorn", "micropop", "lakrits", "vingummi", "nötter"]),
            ("Fruit & vegetables", ["Mango", "Mango med mörk cho", "Avocado", "Plommon", "Kruksallat", "Spenat", "Babyspenat", "rucola", "pumpa", "småcitrus", "satsumas", "lime", "banan", "paprika", "äpple", "discovery", "royal gala", "päron", "paraguayo", "watermelon", "vattenmelon", "melon honung", "tomat", "romantica", "gurka", "potatis", "morot", "morötter", "vitkål", "sallad", "lök", "avokado", "citron", "apelsin", "druv", "bär", "hallon", "broccoli", "blomkål", "zucchini", "champinjon", "svamp", "majskorn", "förkokt majs", "ingefära", "basilika", "persilja", "mynta"]),
            ("Meat, fish & protein", ["Tryffelsalami", "Prosciutto", "Pepparsalami", "salami", "Tångcaviar röd", "fläsk", "pluma", "kotlett", "karré", "Karré Grillkryddad", "kyckling", "nötfärs", "köttfärs", "lax", "fisk", "korv", "bacon", "skinka", "kött", "tofu", "färs", "kalkon", "ryggbiff", "lövbiff", "falafel"]),
            ("Dairy & eggs", ["Chee", "Grek", "Herrgård", "Chedd", "Gräddfil", "LF Matlagn grä 13%", "Oval Brie", "Mozzarella Mini", "mozzarella", "Eko Standardmjö 3%", "Protein Light Chee", "goudaost", "ost vitlök", "ost light", "feta", "halloumi", "grillost", "norrloumi", "manchego", "parmigiano", "chévre", "chevre", "emmentaler", "snackost", "tacoost", "färskost", "minifraiche", "mjölk", "yoghurt", "fil naturell", "grädde", "smör", "ost", "ägg", "kvarg", "crème fraiche", "creme fraiche", "keso", "margarin"]),
            ("Bread & bakery", ["Småfranska slät", "Barkis", "levain", "crostini", "bröd", "husets vita", "tortilla", "baguette", "fralla", "knäckebröd", "pitabröd", "toast", "bulle", "burger bun", "croissant", "bakelse"]),
            ("Breakfast & cereal", ["granola", "müsli", "musli", "flingor", "cornflakes", "havregryn", "gröt", "frukost"]),
            ("Drinks", ["max", "Ultra White", "Max 4-p", "juice", "apelsinjuice", "saft", "läsk", "cola", "cola & hallon","fanta", "fanta hallon", "trocadero", "red bull", "mineralvatten", "kolsyrat vatten", "vatten", "energidryck", "kaffe", "intenzo", "barista", "te", "öl", "cider", "vin", "dryck", "pärondryck", "hallondryck", "fläder", "mangopassion", "MER Äpple", "MER Päron", "mer smak", "mer s.fri", "ice tea", "ultra", "reload", "cool blue", "creamy vanilla", "guanabana", "drakfrukt", "rhubarb", "must"]),
            ("Ready meals", ["ostpa", "tacopaj", "skinkpaj", "köttfärspaj", "pizza", "sandwich"]),
            ("Pantry & cooking", ["Pommes chateau", "Manitoba Cream", "Lasagneplattor", "passerade tomater", "marm fikon/äpple", "jasminris", "basmatiris", "majs extra crispy", "pasta", "spaghetti", "sedani", "vongoloni", "mezzi rigato", "ris", "mjöl", "bakpulver", "tårtbotten", "matolja", "olivolja", "grillolja", "krossade tomater", "bönor", "bönmix", "kikärtor", "linser", "sås", "sauce", "krydda", "buljong", "oxfond", "kycklingfond", "senap", "ketchup", "majonnäs", "dressing", "sambal", "tortillachips", "sylt", "honung", "konserv"]),
            ("Bags", ["Sopsäck", "Papperskasse", "Plastkasse", "Plastkasse Maxi", "ICA Pappkasse 30L", "Presentpåse Botan", "miljökasse"]),
            ("Sauces", ["Chunky Salsa Mediu", "Bearnaise", "vitlökssås", "hamburgerdress"]),
            ("Spices", ["Taco kryddmix", "Vaniljsocker", "Strösocker", "citronpeppar"]),
            ("Pets", ["kattströ", "hundbajspåsar", "gour gold"]),
            ("Flowers & plants", ["ljung", "bukett", "blomjord"]),
            ("Clothing & accessories", ["keps"]),
            ("Misc", ["Bestick", "lykta", "Skål", "gaspåfyllning", "Butangas 300ml", "EXCELLENCE FUSION", "Sifferljus 2", "Sifferljus 3", "Servett 20cm Botan", "Bakplåtspapper rul", "leksaker", "sugrör"])
        ];

    private static string Categorize(string name)
    {
        var text = name.Trim();
        string? category = null;
        var longestMatch = 0;
        foreach (var rule in Rules)
        {
            foreach (var keyword in rule.Keywords)
            {
                if (keyword.Length > longestMatch && MatchesKeyword(text, keyword))
                {
                    category = rule.Category;
                    longestMatch = keyword.Length;
                }
            }
        }
        return category ?? "Other / review";
    }

    private static bool MatchesKeyword(string text, string keyword)
    {
        var needsWordStart = keyword is "ost" or "ris" or "max" or "vin" or "öl" or "te" or "deo" or "color" or "cola" or "hallon";
        var needsWordEnd = keyword is "max" or "vin" or "öl" or "te" or "deo" or "color" or "hallon";
        var start = 0;
        while (start < text.Length)
        {
            var index = text.IndexOf(keyword, start, StringComparison.OrdinalIgnoreCase);
            if (index < 0) return false;
            var end = index + keyword.Length;
            if ((!needsWordStart || index == 0 || !char.IsLetterOrDigit(text[index - 1])) &&
                (!needsWordEnd || end == text.Length || !char.IsLetterOrDigit(text[end])))
                return true;
            start = index + 1;
        }
        return false;
    }
}
