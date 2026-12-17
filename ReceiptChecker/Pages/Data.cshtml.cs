using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using ReceiptChecker.Services;

namespace ReceiptChecker.Pages;

/// <summary>Visar vad som är sparat och låter användaren ta bort kvitton och kategorival.</summary>
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public class DataModel(ReceiptStore store, ILogger<DataModel> logger) : PageModel
{
    public const string ConfirmationWord = "RADERA";

    public StoredDataCounts Counts { get; private set; } = new(0, 0, 0);
    public int? Removed { get; private set; }
    public bool CategoriesRemoved { get; private set; }
    public string? Error { get; private set; }

    public async Task OnGetAsync(int? removed, bool categories, CancellationToken cancellationToken)
    {
        Removed = removed is >= 0 ? removed : null;
        CategoriesRemoved = Removed is not null && categories;
        Counts = await store.GetCountsAsync(cancellationToken);
    }

    public async Task<IActionResult> OnPostAsync(string? scope, bool includeCategories, string? confirmation, CancellationToken cancellationToken)
    {
        if (!Enum.TryParse<ReceiptDeleteScope>(scope, ignoreCase: false, out var deleteScope) || !Enum.IsDefined(deleteScope))
            Error = "Välj vilka kvitton som ska tas bort.";
        else if (!string.Equals(confirmation?.Trim(), ConfirmationWord, StringComparison.OrdinalIgnoreCase))
            Error = $"Skriv {ConfirmationWord} i rutan för att bekräfta borttagningen.";
        if (Error is not null)
        {
            Counts = await store.GetCountsAsync(cancellationToken);
            return Page();
        }

        var removed = await store.DeleteReceiptsAsync(deleteScope, includeCategories, cancellationToken);
        logger.LogInformation("{Count} kvitton togs bort ({Scope}, kategorival: {Categories}).", removed, deleteScope, includeCategories);
        return LocalRedirect(Url.Page("/Data", new { removed, categories = includeCategories })!);
    }
}
