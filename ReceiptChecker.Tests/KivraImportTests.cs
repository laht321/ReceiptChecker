using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using ReceiptChecker.Services;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Fonts.Standard14Fonts;
using UglyToad.PdfPig.Writer;

namespace ReceiptChecker.Tests;

public sealed class KivraImportTests : IAsyncLifetime
{
    private readonly string databaseDirectory = Path.Combine(Path.GetTempPath(), "ReceiptChecker.Tests", Guid.NewGuid().ToString("N"));
    private string DatabasePath => Path.Combine(databaseDirectory, "receipts.db");
    private ReceiptStore store = null!;

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(databaseDirectory);
        store = CreateStore();
        await store.InitializeAsync();
    }

    public Task DisposeAsync()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(databaseDirectory, recursive: true);
        return Task.CompletedTask;
    }

    [Fact]
    public async Task Import_SavesKivraTimeInSwedishTimeAndSkipsKnownKeysWithoutDownloading()
    {
        var kivra = new FakeKivra(
            // 23:30 UTC dagen före sommartid är 00:30 svensk tid nästa dag.
            Receipt("key1", "ICA Maxi", "2026-03-28T23:30:00Z"),
            Receipt("key2", "ICA Nära", "2026-03-20T10:00:00Z"),
            Receipt("key3", "Stadium", "2026-03-19T10:00:00Z"));
        var importer = Importer();
        var session = new KivraSession(new HttpClient(kivra), "secret", "actor-1");

        var first = await importer.ImportAsync(session, new DateOnly(2026, 1, 1), CancellationToken.None);
        Assert.Equal(2, first.Imported);
        Assert.Equal(0, first.AlreadySaved);
        Assert.Equal(0, first.Remaining);
        Assert.Empty(first.Failures);
        Assert.Equal(["key1", "key2"], kivra.Downloads);
        Assert.Equal("token secret", kivra.DownloadAuthorization);

        var saved = (await store.GetAllAsync(CancellationToken.None)).Single(receipt => receipt.FileName.Contains("Maxi"));
        Assert.Equal(new DateOnly(2026, 3, 29), saved.Date);
        Assert.Equal(new TimeOnly(0, 30), saved.PurchaseTime);
        Assert.False(saved.DateNeedsReview);
        Assert.Equal(10.00m, saved.Paid);
        Assert.Equal(new DateTimeOffset(2026, 3, 28, 23, 30, 0, TimeSpan.Zero), await store.GetLatestKivraPurchaseAsync(CancellationToken.None));

        var second = await importer.ImportAsync(new KivraSession(new HttpClient(kivra), "secret", "actor-1"), new DateOnly(2026, 1, 1), CancellationToken.None);
        Assert.Equal(0, second.Imported);
        Assert.Equal(2, second.AlreadySaved);
        Assert.Equal(2, kivra.Downloads.Count);
    }

    [Fact]
    public async Task Import_StopsPagingAtTheDateGateAndIgnoresOlderReceipts()
    {
        var kivra = new FakeKivra(
            Receipt("new1", "ICA Maxi", "2026-05-02T10:00:00Z"),
            Receipt("old1", "ICA Maxi", "2026-04-29T10:00:00Z")) { Total = 1000 };
        var result = await Importer().ImportAsync(new KivraSession(new HttpClient(kivra), "secret", "actor-1"),
            new DateOnly(2026, 5, 1), CancellationToken.None);

        Assert.Equal(1, result.Imported);
        Assert.Equal(["new1"], kivra.Downloads);
        Assert.Equal([0], kivra.ListOffsets);
    }

    [Fact]
    public async Task Import_PagesUntilTheDateGateWhenNewerReceiptsContinue()
    {
        var kivra = new FakeKivra(
            Receipt("a", "ICA Maxi", "2026-05-04T10:00:00Z"),
            Receipt("b", "ICA Maxi", "2026-05-03T10:00:00Z"),
            Receipt("c", "ICA Maxi", "2026-04-20T10:00:00Z")) { PageSize = 2 };
        var result = await Importer().ImportAsync(new KivraSession(new HttpClient(kivra), "secret", "actor-1"),
            new DateOnly(2026, 5, 1), CancellationToken.None);

        Assert.Equal(2, result.Imported);
        Assert.Equal([0, 2], kivra.ListOffsets);
    }

    [Fact]
    public async Task Import_WorksInBatchesAndDoesNotRetryFailedReceiptsInTheSameSession()
    {
        var receipts = Enumerable.Range(0, KivraImporter.BatchSize + 2)
            .Select(index => Receipt($"key{index}", "ICA Maxi", new DateTimeOffset(2026, 6, 30, 12, 0, 0, TimeSpan.Zero).AddHours(-index).ToString("yyyy-MM-ddTHH:mm:ssZ")))
            .ToArray();
        var kivra = new FakeKivra(receipts) { BrokenKeys = ["key3"] };
        var importer = Importer();
        var session = new KivraSession(new HttpClient(kivra), "secret", "actor-1");

        var first = await importer.ImportAsync(session, new DateOnly(2026, 1, 1), CancellationToken.None);
        Assert.Equal(KivraImporter.BatchSize - 1, first.Imported);
        Assert.Equal(2, first.Remaining);
        var failure = Assert.Single(first.Failures);
        Assert.Equal("ICA Maxi", failure.Store);

        var second = await importer.ImportAsync(session, new DateOnly(2026, 1, 1), CancellationToken.None);
        Assert.Equal(2, second.Imported);
        Assert.Equal(0, second.Remaining);
        Assert.Empty(second.Failures);
        Assert.Single(kivra.Downloads, key => key == "key3");
    }

    [Fact]
    public async Task Import_StopsWhenKivraRejectsTheLogin()
    {
        var kivra = new FakeKivra(Receipt("key1", "ICA Maxi", "2026-05-02T10:00:00Z")) { DownloadStatus = HttpStatusCode.Unauthorized };
        await Assert.ThrowsAsync<InvalidOperationException>(() => Importer().ImportAsync(
            new KivraSession(new HttpClient(kivra), "secret", "actor-1"), new DateOnly(2026, 1, 1), CancellationToken.None));
        Assert.Empty(await store.GetAllAsync(CancellationToken.None));
    }

    [Fact]
    public async Task Import_CountsReceiptsWithoutKeyOrDateAsUnsupported()
    {
        var kivra = new FakeKivra(
            Receipt(null, "ICA Maxi", "2026-05-02T10:00:00Z"),
            Receipt("key2", "ICA Maxi", null));
        var result = await Importer().ImportAsync(new KivraSession(new HttpClient(kivra), "secret", "actor-1"),
            new DateOnly(2026, 1, 1), CancellationToken.None);
        Assert.Equal(0, result.Imported);
        Assert.Equal(2, result.Unsupported);
        Assert.Empty(kivra.Downloads);
    }

    [Fact]
    public void SuggestSince_UsesOverlapAfterAnImportAndOneYearOtherwise()
    {
        var today = new DateOnly(2026, 12, 17);
        Assert.Equal(new DateOnly(2025, 12, 17), KivraImporter.SuggestSince(null, today));
        // 23:30 UTC den 30 november är 1 december i Sverige; 30 dagar före är 1 november.
        Assert.Equal(new DateOnly(2026, 11, 1), KivraImporter.SuggestSince(new DateTimeOffset(2026, 11, 30, 23, 30, 0, TimeSpan.Zero), today));
    }

    [Fact]
    public async Task Initialize_AddsKivraColumnsToAnExistingDatabaseAndKeepsReceipts()
    {
        var path = Path.Combine(databaseDirectory, "old.db");
        await using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path }.ToString()))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = """
                CREATE TABLE Receipts (PdfHash TEXT PRIMARY KEY NOT NULL, ReceiptJson TEXT NOT NULL);
                INSERT INTO Receipts VALUES ('ABC', '{"FileName":"old.pdf","Store":"ICA","Date":"2024-01-02","Paid":5,"Items":[{"Name":"Mjolk","ArticleNumber":"1","Quantity":1,"Unit":"st","Amount":5,"Category":"Dairy"}],"Warnings":[]}');
                """;
            await command.ExecuteNonQueryAsync();
        }
        var oldStore = CreateStore(path);
        await oldStore.InitializeAsync();
        await oldStore.InitializeAsync();

        Assert.Equal("old.pdf", Assert.Single(await oldStore.GetAllAsync(CancellationToken.None)).FileName);
        Assert.Empty(await oldStore.GetKivraKeysAsync(CancellationToken.None));
        Assert.Null(await oldStore.GetLatestKivraPurchaseAsync(CancellationToken.None));
    }

    [Fact]
    public async Task Add_RejectsADuplicateKivraKeyEvenWithADifferentPdf()
    {
        var receipt = new ReceiptParser().ParsePdf(Pdf(), "a.pdf");
        Assert.True(await store.AddAsync("HASH1", receipt, CancellationToken.None, "key1", DateTimeOffset.UtcNow));
        Assert.False(await store.AddAsync("HASH2", receipt, CancellationToken.None, "key1", DateTimeOffset.UtcNow));
        Assert.True(await store.AddAsync("HASH3", receipt, CancellationToken.None));
        Assert.Equal(2, (await store.GetAllAsync(CancellationToken.None)).Count);
    }

    [Fact]
    public async Task Import_WaitsAndRetriesWhenKivraRateLimitsInsteadOfFailing()
    {
        var kivra = new FakeKivra(
            Receipt("key1", "ICA Maxi", "2026-05-03T10:00:00Z"),
            Receipt("key2", "ICA Maxi", "2026-05-02T10:00:00Z")) { RateLimitedResponses = new Queue<string>(["key2", "key2"]) };
        var waits = new List<TimeSpan>();
        var importer = new KivraImporter(new ReceiptParser(), store, NullLogger<KivraImporter>.Instance)
        {
            Delay = (wait, _) => { waits.Add(wait); return Task.CompletedTask; }
        };
        var result = await importer.ImportAsync(new KivraSession(new HttpClient(kivra), "secret", "actor-1"), new DateOnly(2026, 1, 1), CancellationToken.None);

        Assert.Equal(2, result.Imported);
        Assert.Empty(result.Failures);
        Assert.False(result.RateLimited);
        Assert.Equal([KivraImporter.DownloadPause, TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(8)], waits);
    }

    [Fact]
    public async Task Import_EndsTheBatchWithoutFailuresWhenTheRateLimitPersists()
    {
        var kivra = new FakeKivra(
            Receipt("key1", "ICA Maxi", "2026-05-03T10:00:00Z"),
            Receipt("key2", "ICA Maxi", "2026-05-02T10:00:00Z"),
            Receipt("key3", "ICA Maxi", "2026-05-01T10:00:00Z")) { RateLimitedResponses = new Queue<string>(Enumerable.Repeat("key2", 10)) };
        var importer = new KivraImporter(new ReceiptParser(), store, NullLogger<KivraImporter>.Instance) { Delay = (_, _) => Task.CompletedTask };
        var session = new KivraSession(new HttpClient(kivra), "secret", "actor-1");

        var first = await importer.ImportAsync(session, new DateOnly(2026, 1, 1), CancellationToken.None);
        Assert.Equal(1, first.Imported);
        Assert.True(first.RateLimited);
        Assert.Equal(2, first.Remaining);
        Assert.Empty(first.Failures);
        Assert.Empty(session.FailedKeys);

        kivra.RateLimitedResponses.Clear();
        var second = await importer.ImportAsync(session, new DateOnly(2026, 1, 1), CancellationToken.None);
        Assert.Equal(2, second.Imported);
        Assert.Equal(0, second.Remaining);
    }

    private KivraImporter Importer() => new(new ReceiptParser(), store, NullLogger<KivraImporter>.Instance) { Delay = (_, _) => Task.CompletedTask };

    private ReceiptStore CreateStore(string? path = null) => new(new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string, string?> { ["ReceiptDatabasePath"] = path ?? DatabasePath })
        .Build());

    private static object Receipt(string? key, string store, string? purchaseDate) => new
    {
        key, purchaseDate, totalAmount = new { formatted = "10,00 kr" },
        attributes = new { isCopy = false, isTrashed = false }, store = new { name = store }
    };

    /// <summary>Ett minimalt ICA-kvitto i samma tabellformat som Kivras PDF-filer.</summary>
    internal static byte[] Pdf()
    {
        var builder = new PdfDocumentBuilder();
        var page = builder.AddPage(PageSize.A4);
        var font = builder.AddStandard14Font(Standard14Font.Helvetica);
        var y = 800.0;
        foreach (var line in new[] { "ICA Maxi Test", "Kvitto 2026-01-01", "Beskrivning Artikelnummer Pris Mangd Summa(SEK)", "Mjolk 1234567 10,00 1,000 st 10,00", "Betalat 10,00" })
        {
            page.AddText(line, 10, new PdfPoint(50, y), font);
            y -= 20;
        }
        return builder.Build();
    }

    private sealed class FakeKivra(params object[] receipts) : HttpMessageHandler
    {
        private readonly byte[] pdf = Pdf();
        public int? Total { get; init; }
        public int PageSize { get; init; } = 500;
        public string[] BrokenKeys { get; init; } = [];
        public HttpStatusCode DownloadStatus { get; init; } = HttpStatusCode.OK;
        /// <summary>Nycklar som får svaret 429; varje post förbrukas av en hämtning.</summary>
        public Queue<string> RateLimitedResponses { get; init; } = new();
        public List<string> Downloads { get; } = [];
        public List<int> ListOffsets { get; } = [];
        public string? DownloadAuthorization { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri!.Host == "bff.kivra.com")
            {
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
                var offset = body.RootElement.GetProperty("variables").GetProperty("offset").GetInt32();
                ListOffsets.Add(offset);
                var json = JsonSerializer.Serialize(new
                {
                    data = new { receiptsV2 = new { total = Total ?? receipts.Length, offset, list = receipts.Skip(offset).Take(PageSize) } }
                });
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
            }
            Assert.Equal("app.api.kivra.com", request.RequestUri.Host);
            Assert.StartsWith("/v1/receipts/", request.RequestUri.AbsolutePath);
            var key = request.RequestUri.AbsolutePath["/v1/receipts/".Length..];
            Downloads.Add(key);
            DownloadAuthorization = request.Headers.Authorization?.ToString();
            if (DownloadStatus != HttpStatusCode.OK) return new HttpResponseMessage(DownloadStatus);
            if (RateLimitedResponses.TryPeek(out var limited) && limited == key)
            {
                RateLimitedResponses.Dequeue();
                Downloads.RemoveAt(Downloads.Count - 1);
                return new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            }
            var content = new ByteArrayContent(BrokenKeys.Contains(key) ? Encoding.ASCII.GetBytes("%PDF-broken") : pdf);
            content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/pdf");
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
        }
    }
}
