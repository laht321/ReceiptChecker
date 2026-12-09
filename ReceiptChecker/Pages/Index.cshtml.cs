using System.Globalization;
using System.Security.Cryptography;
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
    public List<(string Month, int Count, decimal Amount)> Months { get; } = [];
    public int UnknownDateCount { get; private set; }
    public int SavedCount { get; private set; }
    public bool ImportAttempted { get; private set; }
    public int StoredCount { get; private set; }
    public IReadOnlyDictionary<string, string> CategoryOverrides { get; private set; } = new Dictionary<string, string>();
    public IReadOnlyList<string> SelectableCategories { get; } = ReceiptParser.SelectableCategories;
    public decimal ExtractedTotal => Receipts.Sum(receipt => receipt.ItemTotal);
    public decimal PaidTotal => Receipts.Sum(receipt => receipt.Paid ?? 0);
    public decimal Discounts => Receipts.Sum(receipt => receipt.Discounts);
    public bool AllVerified => Receipts.Count > 0 && Receipts.All(receipt => receipt.IsReconciled);
    public IEnumerable<(string Name, decimal Amount)> Categories => Receipts.SelectMany(receipt => receipt.Items)
        .GroupBy(item => item.Category).Select(group => (Name: group.Key, Amount: group.Sum(item => item.Amount)))
        .OrderByDescending(group => group.Amount);
    public IEnumerable<(string Name, string Category, int Receipts, decimal Amount)> Products => Receipts
        .SelectMany((receipt, index) => receipt.Items.Select(item => (Item: item, Receipt: index)))
        .Where(entry => entry.Item.Category != "Discounts")
        .GroupBy(entry => (entry.Item.Name, entry.Item.Category))
        .Select(group => (group.Key.Name, group.Key.Category, group.Select(entry => entry.Receipt).Distinct().Count(), group.Sum(entry => entry.Item.Amount)))
        .OrderByDescending(group => group.Item4);

    public string ExportJson()
    {
        var items = Receipts.SelectMany((receipt, index) => receipt.Items.Select(item => (Item: item, Receipt: index)))
            .GroupBy(entry => (entry.Item.Name, entry.Item.ArticleNumber, entry.Item.Category))
            .Select(group => new
            {
                name = group.Key.Name,
                articleNumber = group.Key.ArticleNumber,
                category = group.Key.Category,
                receiptCount = group.Select(entry => entry.Receipt).Distinct().Count(),
                amountSek = group.Sum(entry => entry.Item.Amount),
                quantities = group.GroupBy(entry => entry.Item.Unit)
                    .Select(unit => new { unit = unit.Key, quantity = unit.Sum(entry => entry.Item.Quantity) })
                    .OrderBy(unit => unit.unit)
            })
            .OrderBy(item => item.category == "Other / review" ? 0 : 1)
            .ThenByDescending(item => item.amountSek)
            .ThenBy(item => item.name, StringComparer.Ordinal);

        return System.Text.Json.JsonSerializer.Serialize(new
        {
            formatVersion = 1,
            currency = "SEK",
            receiptCount = Receipts.Count,
            failedOrSkippedFileCount = Errors.Count,
            receiptsWithWarnings = Receipts.Count(receipt => receipt.Warnings.Count > 0),
            unreconciledReceiptCount = Receipts.Count(receipt => !receipt.IsReconciled),
            extractedTotalSek = ExtractedTotal,
            discountsSek = Discounts,
            categories = Categories.Select(category => new { name = category.Name, amountSek = category.Amount }),
            items
        }, new System.Text.Json.JsonSerializerOptions { WriteIndented = true });
    }

    public async Task OnGetAsync(CancellationToken cancellationToken) => await LoadAsync(cancellationToken);

    private async Task LoadAsync(CancellationToken cancellationToken)
    {
        var all = await store.GetAllAsync(cancellationToken);
        CategoryOverrides = await store.GetCategoryOverridesAsync(cancellationToken);
        StoredCount = all.Count;
        UnknownDateCount = all.Count(receipt => !receipt.Date.HasValue);
        Months.AddRange(all.Where(receipt => receipt.Date.HasValue)
            .GroupBy(receipt => receipt.Date!.Value.ToString("yyyy-MM", CultureInfo.InvariantCulture))
            .Select(group => (Month: group.Key, Count: group.Count(), Amount: group.Sum(receipt => receipt.ItemTotal)))
            .OrderByDescending(group => group.Month));

        if (!string.IsNullOrEmpty(Period) && Period != "unknown" &&
            !DateOnly.TryParseExact(Period + "-01", "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
        {
            Errors.Add("Invalid month selection. Showing all receipts.");
            Period = null;
            ModelState.Remove(nameof(Period));
        }

        Receipts.AddRange(all.Where(receipt => string.IsNullOrEmpty(Period) ||
            (Period == "unknown" ? !receipt.Date.HasValue : receipt.Date?.ToString("yyyy-MM", CultureInfo.InvariantCulture) == Period))
            .OrderByDescending(receipt => receipt.Date));
    }

    /// <summary>
    /// Saves the user's category for one product name. An empty category removes the override
    /// so the automatic keyword rules apply again.
    /// </summary>
    public async Task<IActionResult> OnPostCategoryAsync(string? product, string? category, CancellationToken cancellationToken)
    {
        product = product?.Trim();
        category = string.IsNullOrWhiteSpace(category) ? null : category.Trim();
        if (string.IsNullOrEmpty(product) || product.Length > 200 ||
            (category is not null && !SelectableCategories.Contains(category, StringComparer.Ordinal)))
        {
            Errors.Add("That category could not be saved. Choose a category from the list and try again.");
            await LoadAsync(cancellationToken);
            return Page();
        }

        await store.SetCategoryOverrideAsync(product, category, cancellationToken);
        return RedirectToPage(null, null, string.IsNullOrEmpty(Period) ? null : new { period = Period }, "products-title");
    }

    public async Task<IActionResult> OnPostAsync(CancellationToken cancellationToken)
    {
        ImportAttempted = true;
        if (!ModelState.IsValid)
        {
            Errors.Add("The upload could not be read. Choose PDF files and try again.");
            await LoadAsync(cancellationToken);
            return Page();
        }
        if (Uploads.Count is < 1 or > 100 || Uploads.Sum(file => file.Length) > 50L * 1024 * 1024)
        {
            Errors.Add("Choose 1 to 100 PDF receipts, up to 10 MB each and 50 MB in total.");
            await LoadAsync(cancellationToken);
            return Page();
        }

        var hashes = new HashSet<string>(StringComparer.Ordinal);
        foreach (var upload in Uploads)
        {
            var name = Path.GetFileName(upload.FileName.Replace('\\', '/'));
            if (!string.Equals(Path.GetExtension(name), ".pdf", StringComparison.OrdinalIgnoreCase) || upload.Length is <= 0 or > ReceiptParser.MaxFileBytes)
            {
                Errors.Add($"{name}: Choose a non-empty PDF no larger than 10 MB.");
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
                    Errors.Add($"{name}: Duplicate PDF skipped so spending is not counted twice.");
                    continue;
                }
                receipt = parser.ParsePdf(bytes, name);
            }
            catch (Exception exception) when (exception is InvalidDataException or PdfDocumentFormatException
                or PdfDocumentEncryptedException or IOException or System.Text.RegularExpressions.RegexMatchTimeoutException
                or NotSupportedException or ArgumentException or InvalidOperationException or FormatException or OverflowException)
            {
                logger.LogWarning("Receipt import failed ({FailureType}).", exception.GetType().Name);
                Errors.Add($"{name}: {(exception is InvalidDataException ? exception.Message : "This PDF could not be read. It may be damaged, encrypted, or use an unsupported layout.")}");
                continue;
            }
            if (await store.AddAsync(hash, receipt, cancellationToken)) SavedCount++;
            else Errors.Add($"{name}: This PDF was already saved and was skipped.");
        }
        await LoadAsync(cancellationToken);
        return Page();
    }
}
