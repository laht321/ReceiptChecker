using System.Globalization;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Http.Extensions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using ReceiptChecker.Models;
using ReceiptChecker.Services;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Exceptions;

namespace ReceiptChecker.Pages;

[RequestSizeLimit(51 * 1024 * 1024)]
[RequestFormLimits(MultipartBodyLengthLimit = 51 * 1024 * 1024)]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public class IndexModel(ReceiptParser parser, ReceiptStore store, ILogger<IndexModel> logger) : PageModel
{
    [BindProperty]
    public List<IFormFile> Uploads { get; set; } = [];

    [BindProperty(SupportsGet = true)]
    public string? Period { get; set; }

    public List<Receipt> Receipts { get; } = [];
    public List<string> Errors { get; } = [];
    /// <summary>Filer som hoppades över för att de redan var sparade; inget fel och inget att åtgärda.</summary>
    public List<string> Skipped { get; } = [];
    /// <summary>Antal nyss sparade kvitton med osäkert eller saknat datum.</summary>
    public int SavedNeedingReviewCount { get; private set; }
    public List<(string Month, int Count, decimal Amount)> Months { get; } = [];
    public List<(string Month, int Count, decimal Amount)> SuggestedMonths { get; } = [];
    public int UnknownDateCount { get; private set; }
    public int DateReviewCount { get; private set; }
    public IReadOnlySet<string> DuplicateIds { get; private set; } = new HashSet<string>();
    public int DuplicateCount => DuplicateIds.Count;
    public int SavedCount { get; private set; }
    [BindProperty(SupportsGet = true)]
    public bool Deleted { get; set; }
    public bool ImportAttempted { get; private set; }
    public int StoredCount { get; private set; }
    public IReadOnlyDictionary<string, string> CategoryOverrides { get; private set; } = new Dictionary<string, string>();
    public IReadOnlyDictionary<string, string> ArticleCategoryOverrides { get; private set; } = new Dictionary<string, string>();
    public bool IsCategoryOverridden(string productName, IEnumerable<string> articleNumbers) =>
        CategoryOverrides.ContainsKey(productName) || articleNumbers.Any(ArticleCategoryOverrides.ContainsKey);
    public IReadOnlyList<string> SelectableCategories { get; } = ReceiptParser.SelectableCategories;
    public decimal ExtractedTotal => Receipts.Sum(receipt => receipt.ItemTotal);
    public decimal PaidTotal => Receipts.Sum(receipt => receipt.Paid ?? 0);
    public decimal Discounts => Receipts.Sum(receipt => receipt.Discounts);
    public bool AllVerified => Receipts.Count > 0 && Receipts.All(receipt => receipt.IsReconciled);
    public IEnumerable<(string Name, decimal Amount)> Categories => Receipts.SelectMany(receipt => receipt.Items)
        .GroupBy(item => item.Category).Select(group => (Name: group.Key, Amount: group.Sum(item => item.Amount)))
        .OrderByDescending(group => group.Amount);
    public IEnumerable<(string Name, string Category, int Receipts, decimal Amount, IReadOnlyList<string> ArticleNumbers, bool ArticleNumberMissing)> Products => Receipts
        .SelectMany((receipt, index) => receipt.Items.Select(item => (Item: item, Receipt: index)))
        .Where(entry => entry.Item.Category != "Discounts")
        .GroupBy(entry => (entry.Item.Name, entry.Item.Category))
        .Select(group => (group.Key.Name, group.Key.Category, group.Select(entry => entry.Receipt).Distinct().Count(), group.Sum(entry => entry.Item.Amount),
            (IReadOnlyList<string>)group.Select(entry => entry.Item.ArticleNumber).Where(number => !string.IsNullOrWhiteSpace(number))
                .Select(number => number!).Distinct(StringComparer.Ordinal).OrderBy(number => number, StringComparer.Ordinal).ToList(),
            group.Any(entry => string.IsNullOrWhiteSpace(entry.Item.ArticleNumber))))
        .OrderByDescending(group => group.Item4);

    public string ExportJson()
    {
        var items = Receipts.SelectMany((receipt, index) => receipt.Items.Select(item => (Item: item, Receipt: index)))
            .GroupBy(entry => (entry.Item.Name, entry.Item.ArticleNumber, entry.Item.Category))
            .Select(group => new
            {
                name = group.Key.Name,
                articleNumber = group.Key.ArticleNumber,
                category = SwedishText.Category(group.Key.Category),
                receiptCount = group.Select(entry => entry.Receipt).Distinct().Count(),
                amountSek = group.Sum(entry => entry.Item.Amount),
                quantities = group.GroupBy(entry => entry.Item.Unit)
                    .Select(unit => new { unit = unit.Key, quantity = unit.Sum(entry => entry.Item.Quantity) })
                    .OrderBy(unit => unit.unit)
            })
            .OrderBy(item => item.category == SwedishText.Category("Other / review") ? 0 : 1)
            .ThenByDescending(item => item.amountSek)
            .ThenBy(item => item.name, StringComparer.Ordinal);

        return System.Text.Json.JsonSerializer.Serialize(new
        {
            formatVersion = 1,
            currency = "SEK",
            receiptCount = Receipts.Count,
            failedOrSkippedFileCount = Errors.Count + Skipped.Count,
            receiptsWithWarnings = Receipts.Count(receipt => receipt.Warnings.Count > 0),
            unreconciledReceiptCount = Receipts.Count(receipt => !receipt.IsReconciled),
            extractedTotalSek = ExtractedTotal,
            discountsSek = Discounts,
            categories = Categories.Select(category => new { name = SwedishText.Category(category.Name), amountSek = category.Amount }),
            items
        }, new System.Text.Json.JsonSerializerOptions { WriteIndented = true });
    }

    public async Task OnGetAsync(CancellationToken cancellationToken) => await LoadAsync(cancellationToken);

    private async Task LoadAsync(CancellationToken cancellationToken)
    {
        var all = await store.GetAllAsync(cancellationToken);
        CategoryOverrides = await store.GetCategoryOverridesAsync(cancellationToken);
        ArticleCategoryOverrides = await store.GetArticleCategoryOverridesAsync(cancellationToken);
        StoredCount = all.Count;
        DateReviewCount = all.Count(receipt => receipt.DateNeedsReview && !receipt.DateReviewed);
        UnknownDateCount = all.Count(receipt => receipt.DateReviewed && receipt.DateConfirmedUnknown);
        Months.AddRange(all.Where(receipt => receipt.EffectiveDate.HasValue)
            .GroupBy(receipt => receipt.EffectiveDate!.Value.ToString("yyyy-MM", CultureInfo.InvariantCulture))
            .Select(group => (Month: group.Key, Count: group.Count(), Amount: group.Sum(receipt => receipt.ItemTotal)))
            .OrderByDescending(group => group.Month));
        SuggestedMonths.AddRange(all.Where(receipt => receipt.DateNeedsReview && !receipt.DateReviewed && receipt.Date.HasValue)
            .GroupBy(receipt => receipt.Date!.Value.ToString("yyyy-MM", CultureInfo.InvariantCulture))
            .Select(group => (Month: group.Key, Count: group.Count(), Amount: group.Sum(receipt => receipt.ItemTotal)))
            .OrderByDescending(group => group.Month));
        DuplicateIds = DuplicateFinder.Find(all);
        // När sista dubbletten tagits bort visas alla kvitton i stället för ett tomt urval.
        if (Period == "duplicates" && DuplicateIds.Count == 0)
        {
            Period = null;
            ModelState.Remove(nameof(Period));
        }

        if (!string.IsNullOrEmpty(Period) && Period is not ("unknown" or "needs-review" or "duplicates") &&
            !DateOnly.TryParseExact(Period + "-01", "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
        {
            Errors.Add("Ogiltig månad har valts. Visar alla kvitton.");
            Period = null;
            ModelState.Remove(nameof(Period));
        }

        Receipts.AddRange(all.Where(receipt => string.IsNullOrEmpty(Period) ||
            (Period == "needs-review" ? receipt.DateNeedsReview && !receipt.DateReviewed :
                Period == "unknown" ? receipt.DateReviewed && receipt.DateConfirmedUnknown :
                Period == "duplicates" ? DuplicateIds.Contains(receipt.ReceiptHash ?? "") :
                receipt.EffectiveDate?.ToString("yyyy-MM", CultureInfo.InvariantCulture) == Period))
            .OrderByDescending(receipt => receipt.EffectiveDate ?? receipt.Date)
            .ThenByDescending(receipt => receipt.PurchaseTime));
    }

    /// <summary>Tar bort ett enskilt kvitto efter att användaren kryssat i bekräftelsen.</summary>
    public async Task<IActionResult> OnPostDeleteReceiptAsync(string? receiptHash, bool confirm, CancellationToken cancellationToken)
    {
        if (!ReceiptStore.IsReceiptId(receiptHash) || !confirm)
        {
            Errors.Add(confirm ? "Kvittoidentifieraren är ogiltig. Ladda om sidan och försök igen."
                : "Kryssa i rutan för att bekräfta att kvittot ska tas bort.");
            await LoadAsync(cancellationToken);
            return Page();
        }
        if (!await store.DeleteReceiptAsync(receiptHash!, cancellationToken))
        {
            Errors.Add("Kvittot kunde inte hittas. Det kan redan vara borttaget.");
            await LoadAsync(cancellationToken);
            return Page();
        }
        var query = new QueryBuilder { { "deleted", "true" } };
        if (!string.IsNullOrEmpty(Period)) query.Add("period", Period);
        return LocalRedirect(Url.Content("~/") + query.ToQueryString().ToUriComponent());
    }

    public async Task<IActionResult> OnPostReviewDateAsync(string? receiptHash, string? date, bool dateUnknown, CancellationToken cancellationToken)
    {
        if (!ReceiptStore.IsReceiptId(receiptHash))
        {
            Errors.Add("Kvittoidentifieraren är ogiltig. Ladda om sidan och försök igen.");
            await LoadAsync(cancellationToken);
            return Page();
        }

        DateOnly? correctedDate = null;
        if (!dateUnknown)
        {
            if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsedDate))
            {
                Errors.Add("Välj ett datum på kvittot eller markera att datum saknas.");
                await LoadAsync(cancellationToken);
                return Page();
            }
            correctedDate = parsedDate;
        }

        if (!await store.SetReceiptDateReviewAsync(receiptHash!, correctedDate, dateUnknown, cancellationToken))
        {
            Errors.Add("Kvitto kunde inte hittas. Ladda om sidan och försök igen.");
            await LoadAsync(cancellationToken);
            return Page();
        }

        return RedirectToOverview();
    }

    /// <summary>
    /// Sparar användarens kategori för ett produktnamn. En tom kategori tar bort åsidosättningen
    /// så att de automatiska nyckelordsreglerna används igen.
    /// </summary>
    public async Task<IActionResult> OnPostCategoryAsync(string? product, string? category, CancellationToken cancellationToken)
    {
        product = product?.Trim();
        category = string.IsNullOrWhiteSpace(category) ? null : category.Trim();
        if (string.IsNullOrEmpty(product) || product.Length > 200 ||
            (category is not null && !SelectableCategories.Contains(category, StringComparer.Ordinal)))
        {
            const string error = "Kategorin kunde inte sparas. Välj en kategori i listan och försök igen.";
            if (Request.Headers["X-Requested-With"] == "XMLHttpRequest") return BadRequest(error);
            Errors.Add(error);
            await LoadAsync(cancellationToken);
            return Page();
        }

        var articleNumbers = (await store.GetAllAsync(cancellationToken))
            .SelectMany(receipt => receipt.Items)
            .Where(item => item.Name == product && !string.IsNullOrWhiteSpace(item.ArticleNumber))
            .Select(item => item.ArticleNumber!);
        await store.SetCategoryOverrideAsync(product, articleNumbers, category, cancellationToken);
        if (Request.Headers["X-Requested-With"] == "XMLHttpRequest")
        {
            await LoadAsync(cancellationToken);
            Response.Headers["X-Category-Saved"] = "true";
            return Page();
        }
        return RedirectToOverview("#products-title");
    }

    private IActionResult RedirectToOverview(string fragment = "")
    {
        var query = string.IsNullOrEmpty(Period) ? "" : QueryString.Create("period", Period).ToUriComponent();
        return LocalRedirect(Url.Content("~/") + query + fragment);
    }

    public async Task<IActionResult> OnPostAsync(CancellationToken cancellationToken)
    {
        ImportAttempted = true;
        if (!ModelState.IsValid)
        {
            Errors.Add("Uppladdningen kunde inte läsas. Välj PDF-filer och försök igen.");
            await LoadAsync(cancellationToken);
            return Page();
        }
        if (Uploads.Count is < 1 or > 100 || Uploads.Sum(file => file.Length) > 50L * 1024 * 1024)
        {
            Errors.Add("Välj 1–100 PDF-kvitton, högst 10 MB per fil och 50 MB totalt.");
            await LoadAsync(cancellationToken);
            return Page();
        }

        var hashes = new HashSet<string>(StringComparer.Ordinal);
        foreach (var upload in Uploads)
        {
            var name = Path.GetFileName(upload.FileName.Replace('\\', '/'));
            if (!string.Equals(Path.GetExtension(name), ".pdf", StringComparison.OrdinalIgnoreCase) || upload.Length is <= 0 or > ReceiptParser.MaxFileBytes)
            {
                Errors.Add($"{name}: Välj en PDF-fil som inte är tom och inte är större än 10 MB.");
                continue;
            }
            Receipt receipt;
            string hash;
            try
            {
                using var buffer = new MemoryStream();
                await upload.CopyToAsync(buffer, cancellationToken);
                var bytes = buffer.ToArray();
                hash = Convert.ToHexString(SHA256.HashData(bytes));
                if (!hashes.Add(hash))
                {
                    Skipped.Add(name);
                    continue;
                }
                receipt = parser.ParsePdf(bytes, name);
            }
            catch (Exception exception) when (exception is InvalidDataException or PdfDocumentFormatException
                or PdfDocumentEncryptedException or IOException or System.Text.RegularExpressions.RegexMatchTimeoutException
                or NotSupportedException or ArgumentException or InvalidOperationException or FormatException or OverflowException)
            {
                logger.LogWarning("Kvittoimporten misslyckades ({FailureType}).", exception.GetType().Name);
                Errors.Add($"{name}: {(exception is InvalidDataException ? exception.Message : "PDF-filen kunde inte läsas. Den kan vara skadad, krypterad eller ha ett format som inte stöds.")}");
                continue;
            }
            if (await store.AddAsync(hash, receipt, cancellationToken))
            {
                SavedCount++;
                if (receipt.DateNeedsReview) SavedNeedingReviewCount++;
            }
            else Skipped.Add(name);
        }
        await LoadAsync(cancellationToken);
        return Page();
    }
}
