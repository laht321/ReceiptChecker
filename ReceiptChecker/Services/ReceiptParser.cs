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
    private static readonly Regex Deposit = new(@"^(?<name>Pant.*?)\s+(?<price>\d+[,.]\d{2})\s+(?<quantity>\d+(?:[,.]\d+)?)\s+(?<amount>-?\d+[,.]\d{2})$", RegexOptions.IgnoreCase, RegexTimeout);
    private static readonly Regex Adjustment = new(@"^(?<name>.+?)\s+(?<amount>-\d+[,.]\d{2})$", RegexOptions.None, RegexTimeout);
    private static readonly Regex Paid = new(@"^(?:Betalat|Att betala|Summa att betala|Totalt(?: SEK)?)\s+(?<amount>-?\d+[,.]\d{2})(?:\s*kr)?$", RegexOptions.IgnoreCase, RegexTimeout);
    private static readonly Regex Date = new(@"\b\d{4}-\d{2}-\d{2}\b", RegexOptions.None, RegexTimeout);

    public Receipt ParsePdf(byte[] bytes, string fileName)
    {
        if (bytes.Length > MaxFileBytes || bytes.Length < 5 || !bytes.AsSpan(0, 5).SequenceEqual("%PDF-"u8))
            throw new InvalidDataException("Choose a valid PDF no larger than 10 MB.");

        using var document = PdfDocument.Open(bytes);
        if (document.NumberOfPages > 20)
            throw new InvalidDataException("A receipt may contain at most 20 pages.");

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
            throw new InvalidDataException("No ICA store heading was found. Only ICA receipts are supported.");

        var store = lines.FirstOrDefault(line => line.Contains("ICA", StringComparison.OrdinalIgnoreCase))!;
        DateOnly? date = null;
        foreach (var line in lines)
        {
            if (DateOnly.TryParseExact(Date.Match(line).Value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var value))
            {
                date = value;
                break;
            }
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
                items.Add(new ReceiptItem(deposit.Groups["name"].Value, null, quantity,
                    "st", Money(deposit.Groups["amount"].Value), "Deposits"));
                continue;
            }
            var adjustment = Adjustment.Match(line);
            if (adjustment.Success)
            {
                items.Add(new ReceiptItem(adjustment.Groups["name"].Value, null, 1, "st",
                    Money(adjustment.Groups["amount"].Value), "Discounts"));
                continue;
            }
            warnings.Add($"Could not interpret item row: {line}");
        }

        if (!sawTable || items.Count == 0)
            throw new InvalidDataException("No item table could be read. This layout is not supported yet; scanned receipts require OCR.");
        if (!date.HasValue) warnings.Add("The purchase date could not be read.");
        if (!paid.HasValue) warnings.Add("The payment total could not be read; extracted spending is unverified.");
        else if (Math.Abs(paid.Value - items.Sum(item => item.Amount)) > 0.01m)
            warnings.Add("Extracted items do not match the payment total. Treat this breakdown as incomplete and check the original receipt.");

        return new Receipt(fileName, store, date, paid, items, warnings);
    }

    private static decimal Money(string text) => decimal.Parse(text.Replace('.', ','), NumberStyles.Number, Swedish);

    private static string Categorize(string name)
    {
        var text = name.Trim();
        (string Category, string[] Keywords)[] rules =
        [
            ("Baby & child", ["BabySemp", "Tvättser", "Fruktmums", "Fruktstång Jordgub", "Tvättser lock opar", "up&go", "blöj", "blöja", "barnmat", "välling", "ersättning", "barnservett", "nappar"]),
            ("Personal care", ["Karies", "Babl Tandb", "Jordan Tandb B 1p", "Refill eltandborst", "Snail Peptide Mask", "Tissue Mask Dry", "Nourishin Body Lot", "schampo", "shampoo", "tvål", "tandkräm", "tandborste", "deodorant", "hudkräm", "rakning", "hygien", "bindor", "tampong"]),
            ("Household & cleaning", ["Bad & Toalett 24p", "Mat & Kök hushåll", "Diskmed", "diskmedel", "tvättmedel", "sköljmedel", "diskmedel", "disksvamp", "rengöring", "toalettpapper", "hushållspapper", "soppåse", "avfallspåse", "städspray", "batteri"]),
            ("Snacks & sweets", ["pistage", "Pistagelängd", "Västkust Räfflade", "Helnöt", "Fizzypop", "Saffransmazarin", "Cookie tripp.chokl", "TUC Sour Cream&Oni", "Digestive", "TUC thin", "Dipmix Holiday", "Dippmix Ranch", "Schweizernöt", "Dippmix Sweet Chil", "chips", "fudge", "g&b", "mintkrokant", "choklad", "godis", "japp", "glass", "lösgodis", "kex", "kaka", "kakor", "snacks", "popcorn", "lakrits", "vingummi", "nötter"]),
            ("Fruit & vegetables", ["Mango", "Mango med mörk cho", "Avocado", "Plommon", "Kruksallat", "Spenat", "Babyspenat", "pumpa", "småcitrus", "lime", "banan", "paprika", "äpple", "päron", "tomat", "gurka", "potatis", "morot", "sallad", "lök", "avokado", "citron", "apelsin", "druv", "bär", "broccoli", "blomkål", "zucchini", "champinjon", "svamp"]),
            ("Meat, fish & protein", ["Tryffelsalami", "Prosciutto", "Pepparsalami", "Tångcaviar röd", "fläsk", "kyckling", "nötfärs", "köttfärs", "lax", "fisk", "korv", "bacon", "skinka", "kött", "tofu", "färs", "kalkon", "ryggbiff", "lövbiff"]),
            ("Dairy & eggs", ["Chee", "Grek", "Herrgård", "Chedd", "Gräddfil", "LF Matlagn grä 13%", "Oval Brie", "Mozzarella Mini", "Eko Standardmjö 3%", "Protein Light Chee", "goudaost", "ost vitlök", "ost light", "mjölk", "yoghurt", "fil naturell", "grädde", "smör", "ost", "ägg", "kvarg", "crème fraiche", "creme fraiche", "keso", "margarin"]),
            ("Bread & bakery", ["Småfranska slät", "Barkis", "levain", "crostini", "bröd", "husets vita", "tortilla", "baguette", "fralla", "knäckebröd", "pitabröd", "toast", "bulle", "croissant", "bakelse"]),
            ("Breakfast & cereal", ["granola", "müsli", "musli", "flingor", "cornflakes", "havregryn", "gröt", "frukost"]),
            ("Drinks", ["max", "Ultra White", "Max 4-p", "juice", "saft", "läsk", "mineralvatten", "kolsyrat vatten", "energidryck", "kaffe", "te", "öl", "cider", "vin", "dryck", "must"]),
            ("Pantry & cooking", ["Pommes chateau", "Manitoba Cream", "Lasagneplattor", "passerade tomater", "marm fikon/äpple", "jasminris", "majs extra crispy", "pasta", "ris", "mjöl", "matolja", "olivolja", "krossade tomater", "bönor", "linser", "sås", "sauce", "krydda", "buljong", "senap", "ketchup", "majonnäs", "tortillachips", "sylt", "honung", "konserv"]),
            ("Bags", ["Sopsäck", "Papperskasse", "Plastkasse", "Plastkasse Maxi", "ICA Pappkasse 30L", "Presentpåse Botan"]),
            ("Sauces", ["Chunky Salsa Mediu", "Bearnaise"]),
            ("Spices", ["Taco kryddmix", "Vaniljsocker", "Strösocker"]),
            ("Flowers & plants", ["ljung", "bukett"]),
            ("Clothing & accessories", ["keps"]),
            ("Misc", ["Bestick", "lykta", "Skål", "gaspåfyllning", "Butangas 300ml", "EXCELLENCE FUSION", "Sifferljus 2", "Sifferljus 3", "Servett 20cm Botan", "Bakplåtspapper rul"])
        ];
        string? category = null;
        var longestMatch = 0;
        foreach (var rule in rules)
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
        var needsWordStart = keyword is "ost" or "ris" or "max" or "vin" or "öl" or "te";
        var needsWordEnd = keyword is "max" or "vin" or "öl" or "te";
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
