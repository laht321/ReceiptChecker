using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using ReceiptChecker.Models;
using ReceiptChecker.Pages;
using ReceiptChecker.Services;

namespace ReceiptChecker.Tests;

public sealed class ReceiptDateReviewTests : IAsyncLifetime
{
    private readonly string databaseDirectory = Path.Combine(Path.GetTempPath(), "ReceiptChecker.Tests", Guid.NewGuid().ToString("N"));
    private ReceiptStore store = null!;

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(databaseDirectory);
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ReceiptDatabasePath"] = Path.Combine(databaseDirectory, "receipts.db")
            })
            .Build();
        store = new ReceiptStore(configuration);
        await store.InitializeAsync();
    }

    public Task DisposeAsync()
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(databaseDirectory, "receipts.db")
        }.ToString());
        SqliteConnection.ClearPool(connection);
        Directory.Delete(databaseDirectory, recursive: true);
        return Task.CompletedTask;
    }

    [Fact]
    public void ParseLines_SingleDistinctDateDoesNotRequireReview()
    {
        var receipt = new ReceiptParser().ParseLines(
            ["ICA Maxi", "2024-01-10", "Beskrivning Artikelnummer Pris Mängd Summa", "Mjölk 123456 10,00 1,000 st 10,00", "Betalat 10,00"],
            "receipt.pdf");

        Assert.False(receipt.DateNeedsReview);
        Assert.False(receipt.DateReviewed);
        Assert.Equal(new DateOnly(2024, 1, 10), receipt.EffectiveDate);
    }

    [Fact]
    public void ParseLines_MissingDateRequiresReview()
    {
        var receipt = new ReceiptParser().ParseLines(
            ["ICA Maxi", "Beskrivning Artikelnummer Pris Mängd Summa", "Mjölk 123456 10,00 1,000 st 10,00", "Betalat 10,00"],
            "receipt.pdf");

        Assert.True(receipt.DateNeedsReview);
        Assert.Null(receipt.Date);
        Assert.Null(receipt.EffectiveDate);
    }

    [Fact]
    public void ParseLines_MultipleDistinctDatesRequireReviewAndPreserveFirstCandidate()
    {
        var receipt = new ReceiptParser().ParseLines(
            ["ICA Maxi", "2024-01-10", "2024-01-11", "Beskrivning Artikelnummer Pris Mängd Summa", "Mjölk 123456 10,00 1,000 st 10,00", "Betalat 10,00"],
            "receipt.pdf");

        Assert.True(receipt.DateNeedsReview);
        Assert.Equal(new DateOnly(2024, 1, 10), receipt.Date);
        Assert.Null(receipt.EffectiveDate);
    }

    [Fact]
    public async Task SetReceiptDateReviewAsync_CorrectedDatePreservesExtractedDate()
    {
        var receiptHash = new string('a', 64);
        var extractedDate = new DateOnly(2024, 1, 10);
        var correctedDate = new DateOnly(2024, 1, 12);
        await store.AddAsync(receiptHash, CreateReceipt("Milk", extractedDate, 10m), CancellationToken.None);

        var updated = await store.SetReceiptDateReviewAsync(receiptHash, correctedDate, confirmedUnknown: false, CancellationToken.None);
        var savedReceipt = Assert.Single(await store.GetAllAsync(CancellationToken.None));

        Assert.True(updated);
        Assert.Equal(extractedDate, savedReceipt.Date);
        Assert.Equal(correctedDate, savedReceipt.CorrectedDate);
        Assert.True(savedReceipt.DateReviewed);
        Assert.False(savedReceipt.DateConfirmedUnknown);
        Assert.Equal(correctedDate, savedReceipt.EffectiveDate);
    }

    [Fact]
    public async Task SetReceiptDateReviewAsync_MarkingUnknownExcludesDateAndClearsCorrection()
    {
        var receiptHash = new string('b', 64);
        var extractedDate = new DateOnly(2024, 1, 10);
        await store.AddAsync(receiptHash, CreateReceipt("Milk", extractedDate, 10m), CancellationToken.None);
        await store.SetReceiptDateReviewAsync(receiptHash, new DateOnly(2024, 1, 12), confirmedUnknown: false, CancellationToken.None);

        var updated = await store.SetReceiptDateReviewAsync(receiptHash, correctedDate: null, confirmedUnknown: true, CancellationToken.None);
        var savedReceipt = Assert.Single(await store.GetAllAsync(CancellationToken.None));

        Assert.True(updated);
        Assert.Equal(extractedDate, savedReceipt.Date);
        Assert.Null(savedReceipt.CorrectedDate);
        Assert.True(savedReceipt.DateReviewed);
        Assert.True(savedReceipt.DateConfirmedUnknown);
        Assert.Null(savedReceipt.EffectiveDate);
    }

    [Fact]
    public async Task UnreviewedSuggestedDate_IsAvailableForProvisionalGraphButExcludedFromMonthlyTotals()
    {
        var uncertain = CreateReceipt("Uncertain", new DateOnly(2024, 1, 3), 10m) with { DateNeedsReview = true };
        await store.AddAsync(new string('h', 64), uncertain, CancellationToken.None);

        var model = CreateIndexModel();
        await model.OnGetAsync(CancellationToken.None);

        Assert.Empty(model.Months);
        Assert.Equal(("2024-01", 1, 10m), Assert.Single(model.SuggestedMonths));
    }

    [Fact]
    public async Task MonthlySummary_UsesOnlyReviewedKnownDatesAndFiltersReviewStates()
    {
        var unreviewed = CreateReceipt("Unreviewed", new DateOnly(2024, 1, 3), 10m) with { DateNeedsReview = true };
        var trusted = CreateReceipt("Trusted", new DateOnly(2024, 1, 4), 5m);
        var confirmed = CreateReceipt("Confirmed", new DateOnly(2024, 1, 5), 20m) with
        {
            DateNeedsReview = true,
            DateReviewed = true
        };
        var corrected = CreateReceipt("Corrected", new DateOnly(2024, 1, 31), 30m) with
        {
            DateNeedsReview = true,
            CorrectedDate = new DateOnly(2024, 2, 1),
            DateReviewed = true
        };
        var unknown = CreateReceipt("Unknown", new DateOnly(2024, 1, 20), 40m) with
        {
            DateNeedsReview = true,
            DateReviewed = true,
            DateConfirmedUnknown = true
        };
        await store.AddAsync(new string('c', 64), unreviewed, CancellationToken.None);
        await store.AddAsync(new string('d', 64), trusted, CancellationToken.None);
        await store.AddAsync(new string('e', 64), confirmed, CancellationToken.None);
        await store.AddAsync(new string('f', 64), corrected, CancellationToken.None);
        await store.AddAsync(new string('g', 64), unknown, CancellationToken.None);

        var model = CreateIndexModel();
        await model.OnGetAsync(CancellationToken.None);

        var january = Assert.Single(model.Months.Where(month => month.Month == "2024-01"));
        var february = Assert.Single(model.Months.Where(month => month.Month == "2024-02"));
        Assert.Equal(25m, january.Amount);
        Assert.Equal(30m, february.Amount);
        Assert.Equal(1, model.DateReviewCount);
        Assert.Equal(1, model.UnknownDateCount);

        var reviewModel = CreateIndexModel();
        reviewModel.Period = "needs-review";
        await reviewModel.OnGetAsync(CancellationToken.None);
        Assert.Equal("Unreviewed", Assert.Single(reviewModel.Receipts).Store);

        var unknownModel = CreateIndexModel();
        unknownModel.Period = "unknown";
        await unknownModel.OnGetAsync(CancellationToken.None);
        Assert.Equal("Unknown", Assert.Single(unknownModel.Receipts).Store);
    }

    [Fact]
    public async Task Products_PreservesDistinctAndMissingArticleNumbersFromSavedReceipts()
    {
        var parser = new ReceiptParser();
        var first = parser.ParseLines(
            ["ICA Maxi", "2024-01-10", "Beskrivning Artikelnummer Pris Mängd Summa", "Mjölk 000123 10,00 1,000 st 10,00", "Betalat 10,00"],
            "first.pdf");
        var second = parser.ParseLines(
            ["ICA Maxi", "2024-01-11", "Beskrivning Artikelnummer Pris Mängd Summa", "Mjölk 000123 10,00 1,000 st 10,00", "Mjölk 000456 15,00 1,000 st 15,00", "Betalat 25,00"],
            "second.pdf");
        var missing = new Receipt("third.pdf", "ICA Maxi", new DateOnly(2024, 1, 12), 5m,
            [new ReceiptItem("Mjölk", null, 1, "st", 5m, "Dairy & eggs")], []);
        await store.AddAsync(new string('i', 64), first, CancellationToken.None);
        await store.AddAsync(new string('j', 64), second, CancellationToken.None);
        await store.AddAsync(new string('k', 64), missing, CancellationToken.None);

        var model = CreateIndexModel();
        await model.OnGetAsync(CancellationToken.None);

        var product = Assert.Single(model.Products);
        Assert.Equal(new[] { "000123", "000456" }, product.ArticleNumbers);
        Assert.True(product.ArticleNumberMissing);
        Assert.Equal(3, product.Receipts);
        Assert.Equal(40m, product.Amount);
    }

    private IndexModel CreateIndexModel() => new(new ReceiptParser(), store, NullLogger<IndexModel>.Instance);

    private static Receipt CreateReceipt(string storeName, DateOnly? date, decimal amount) =>
        new("receipt.pdf", storeName, date, amount,
            [new ReceiptItem("Item", null, 1, "st", amount, "Other / review")], []);
}
