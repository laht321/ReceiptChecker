using System.Net;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using ReceiptChecker.Models;
using ReceiptChecker.Pages;
using ReceiptChecker.Services;

namespace ReceiptChecker.Tests;

/// <summary>Dubblettflaggor, borttagning av enskilda kvitton, kategorival per artikelnummer och klockslag från PDF.</summary>
public sealed class ReceiptCleanupTests : IAsyncLifetime
{
    private readonly string databaseDirectory = Path.Combine(Path.GetTempPath(), "ReceiptChecker.Tests", Guid.NewGuid().ToString("N"));
    private string DatabasePath => Path.Combine(databaseDirectory, "receipts.db");
    private ReceiptStore store = null!;

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(databaseDirectory);
        store = new ReceiptStore(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["ReceiptDatabasePath"] = DatabasePath }).Build());
        await store.InitializeAsync();
    }

    public Task DisposeAsync()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(databaseDirectory, recursive: true);
        return Task.CompletedTask;
    }

    [Fact]
    public void DuplicateFinder_MatchesStoreDateAndAmountUnlessTimesDiffer()
    {
        var receipts = new[]
        {
            Receipt("a", "ICA Maxi", 2026, 5, 1, 100m, new TimeOnly(10, 0)),
            Receipt("b", " ica maxi ", 2026, 5, 1, 100m, new TimeOnly(10, 1, 30)),   // samma köp, Kivra med sekunder
            Receipt("c", "ICA Maxi", 2026, 5, 1, 100m, null),                       // uppladdad utan klockslag
            Receipt("d", "ICA Maxi", 2026, 5, 1, 100m, new TimeOnly(18, 0)),         // annat köp samma dag
            Receipt("e", "ICA Maxi", 2026, 5, 1, 99m, new TimeOnly(10, 0)),          // annat belopp
            Receipt("f", "ICA Nära", 2026, 5, 1, 100m, new TimeOnly(10, 0)),         // annan butik
            Receipt("g", "ICA Maxi", 2026, 5, 2, 50m, new TimeOnly(9, 0)),
            Receipt("h", "ICA Maxi", 2026, 5, 2, 50m, new TimeOnly(15, 0)),          // två köp, olika tider
        };

        var duplicates = DuplicateFinder.Find(receipts);

        // c saknar tid och matchar därför både a/b och d.
        Assert.Equal(["a", "b", "c", "d"], duplicates.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void DuplicateFinder_IgnoresReceiptsWithoutDate()
    {
        var receipts = new[] { Receipt("a", "ICA", 0, 0, 0, 10m, null), Receipt("b", "ICA", 0, 0, 0, 10m, null) };
        Assert.Empty(DuplicateFinder.Find(receipts));
    }

    [Theory]
    [InlineData("2026-11-27 22:40", 22, 40)]
    [InlineData("Datum 2026-11-27 kl. 08:05:59", 8, 5)]

    public void ParseLines_ReadsTimeNextToTheDate(string dateLine, int hour, int minute)
    {
        var receipt = new ReceiptParser().ParseLines(
            ["ICA Maxi", dateLine, "Beskrivning Artikelnummer Pris Mängd Summa", "Mjölk 123456 10,00 1,000 st 10,00", "Betalat 10,00"], "r.pdf");
        Assert.Equal(new TimeOnly(hour, minute), receipt.PurchaseTime);
    }

    [Theory]
    [InlineData("2026-11-27", "Kassa 3 12:30")]           // klockslaget står inte vid datumet
    [InlineData("2026-11-27 10:00", "2026-11-27 11:00")]  // två olika klockslag
    [InlineData("2026-11-27 10:00", "2026-11-28 10:00")]  // två datum
    public void ParseLines_LeavesTimeEmptyWhenUnsure(string first, string second)
    {
        var receipt = new ReceiptParser().ParseLines(
            ["ICA Maxi", first, second, "Beskrivning Artikelnummer Pris Mängd Summa", "Mjölk 123456 10,00 1,000 st 10,00", "Betalat 10,00"], "r.pdf");
        Assert.Null(receipt.PurchaseTime);
    }

    [Theory]
    [InlineData("KIVRA-2611a813d4d2cd4edd477145ebde6282731f61b37927", true)]
    [InlineData("KIVRA-", false)]
    [InlineData("KIVRA-abc/def", false)]
    [InlineData("kivra-abc", false)]
    [InlineData("zz", false)]
    [InlineData(null, false)]
    public void IsReceiptId_AcceptsHashesAndKivraIds(string? id, bool valid)
    {
        Assert.Equal(valid, ReceiptStore.IsReceiptId(id));
        Assert.True(ReceiptStore.IsReceiptId(new string('A', 64)));
        Assert.False(ReceiptStore.IsReceiptId(new string('g', 64)));
    }

    [Fact]
    public async Task DeleteReceipt_RemovesOnlyThatReceipt()
    {
        await store.AddAsync(new string('a', 64), Stored("a.pdf", "Mjölk", "111"), CancellationToken.None);
        await store.AddAsync("KIVRA-key1", Stored("k.pdf", "Mjölk", "111"), CancellationToken.None, "key1", DateTimeOffset.UtcNow);

        Assert.True(await store.DeleteReceiptAsync("KIVRA-key1", CancellationToken.None));
        Assert.False(await store.DeleteReceiptAsync("KIVRA-key1", CancellationToken.None));

        var remaining = Assert.Single(await store.GetAllAsync(CancellationToken.None));
        Assert.Equal(new string('a', 64), remaining.ReceiptHash);
        Assert.Empty(await store.GetKivraKeysAsync(CancellationToken.None));
    }

    [Fact]
    public async Task ArticleOverride_FollowsRenamedProductsAndWinsOverName()
    {
        await store.AddAsync(new string('a', 64), Stored("old.pdf", "Zyxprodukt", "7310"), CancellationToken.None);
        await store.AddAsync(new string('b', 64), Stored("new.pdf", "Zyxprodukt Ny", "7310"), CancellationToken.None);
        await store.AddAsync(new string('c', 64), Stored("none.pdf", "Zyxprodukt", null), CancellationToken.None);
        await store.SetCategoryOverrideAsync("Zyxprodukt Ny", [], "Snacks", CancellationToken.None);

        await store.SetCategoryOverrideAsync("Zyxprodukt", ["7310"], "Dairy", CancellationToken.None);

        var items = (await store.GetAllAsync(CancellationToken.None)).ToDictionary(receipt => receipt.FileName, receipt => receipt.Items[0].Category);
        Assert.Equal("Dairy", items["old.pdf"]);
        Assert.Equal("Dairy", items["new.pdf"]);    // nytt namn, samma artikelnummer: artikelvalet går före namnvalet
        Assert.Equal("Dairy", items["none.pdf"]);   // utan artikelnummer: namnvalet
        Assert.Equal(3, (await store.GetCountsAsync(CancellationToken.None)).CategoryOverrides);

        await store.SetCategoryOverrideAsync("Zyxprodukt", ["7310"], null, CancellationToken.None);
        items = (await store.GetAllAsync(CancellationToken.None)).ToDictionary(receipt => receipt.FileName, receipt => receipt.Items[0].Category);
        Assert.Equal("Snacks", items["new.pdf"]);
        Assert.NotEqual("Dairy", items["old.pdf"]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Page_FlagsDuplicatesAndDeletesASingleReceipt(bool ingress)
    {
        var first = new string('a', 64);
        await store.AddAsync(first, Stored("upload.pdf", "Mjölk", "111"), CancellationToken.None);
        await store.AddAsync("KIVRA-key1", Stored("kivra.pdf", "Mjölk", "111") with { PurchaseTime = new TimeOnly(10, 0) },
            CancellationToken.None, "key1", DateTimeOffset.UtcNow);
        await store.AddAsync(new string('c', 64), Stored("other.pdf", "Bröd", "222") with { Date = new DateOnly(2026, 1, 3) }, CancellationToken.None);

        var (app, client, root) = await StartAsync(ingress);
        await using var _ = app;
        using var __ = client;
        await PageFlowAsync(client, root, first);
        await app.StopAsync();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Upload_ExplainsSkippedFilesWithoutAskingForReview(bool ingress)
    {
        var (app, client, root) = await StartAsync(ingress);
        await using var _ = app;
        using var __ = client;
        var html = await client.GetStringAsync(root);
        var token = WebUtility.HtmlDecode(Regex.Match(html, "name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"").Groups[1].Value);
        var pdf = KivraImportTests.Pdf();

        async Task<string> UploadAsync(params string[] names)
        {
            using var form = new MultipartFormDataContent { { new StringContent(token), "__RequestVerificationToken" } };
            foreach (var name in names)
            {
                var file = new ByteArrayContent(pdf);
                file.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/pdf");
                form.Add(file, "Uploads", name);
            }
            using var response = await client.PostAsync(root, form);
            response.EnsureSuccessStatusCode();
            return WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync());
        }

        var first = await UploadAsync("a.pdf", "kopia.pdf");
        Assert.Contains("1 kvitto har sparats.", first);
        Assert.Contains("1 fil fanns redan sparad och hoppades över, så inget räknas två gånger: kopia.pdf.", first);
        Assert.DoesNotContain("Granska datumförslagen", first);
        Assert.DoesNotContain("bekräftat datumet", first);   // kvittot har ett entydigt datum
        Assert.DoesNotContain("role=\"alert\"", first);

        var second = await UploadAsync("igen.pdf");
        Assert.Contains("Inga nya kvitton sparades.", second);
        Assert.Contains("hoppades över, så inget räknas två gånger: igen.pdf.", second);
        Assert.DoesNotContain("role=\"alert\"", second);
        await app.StopAsync();
    }

    private async Task<(WebApplication App, HttpClient Client, string Root)> StartAsync(bool ingress)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            ApplicationName = typeof(IndexModel).Assembly.FullName,
            EnvironmentName = "Development"
        });
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["ReceiptDatabasePath"] = DatabasePath });
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddRazorPages();
        if (ingress) builder.Services.Configure<Microsoft.AspNetCore.Routing.RouteOptions>(options => options.AppendTrailingSlash = true);
        builder.Services.AddSingleton<ReceiptStore>();
        builder.Services.AddSingleton<ReceiptParser>();
        var app = builder.Build();
        const string prefix = "/api/hassio_ingress/test-token";
        if (ingress)
        {
            app.Use((context, next) =>
            {
                context.Connection.RemoteIpAddress = IPAddress.Parse("172.30.32.2");
                if (context.Request.Path.StartsWithSegments(prefix, out var remaining)) context.Request.Path = remaining;
                return next(context);
            });
            app.UseMiddleware<HomeAssistantIngressMiddleware>();
        }
        app.UseRouting();
        app.MapRazorPages();
        await app.StartAsync();
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, CookieContainer = new CookieContainer() }) { BaseAddress = new Uri(address) };
        if (ingress) client.DefaultRequestHeaders.Add("X-Ingress-Path", prefix);
        return (app, client, (ingress ? prefix : "") + "/");
    }

    private async Task PageFlowAsync(HttpClient client, string root, string first)
    {
        var overview = WebUtility.HtmlDecode(await client.GetStringAsync(root));
        Assert.Contains("2 kvitton ser ut att vara dubbletter", overview);
        Assert.Contains($"href=\"{root}?period=duplicates\"", overview);

        var html = await client.GetStringAsync(root + "?period=duplicates");
        var decoded = WebUtility.HtmlDecode(html);
        Assert.Equal(2, Regex.Matches(decoded, "Möjlig dubblett<").Count);
        Assert.Contains("kl. 10:00", decoded);
        Assert.DoesNotContain("other.pdf", decoded);
        var action = WebUtility.HtmlDecode(Regex.Match(html, "action=\"([^\"]+handler=DeleteReceipt)\"").Groups[1].Value);
        Assert.Equal(root + "?handler=DeleteReceipt", action);
        var token = WebUtility.HtmlDecode(Regex.Match(html, "name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"").Groups[1].Value);

        using var unconfirmed = await client.PostAsync(action, Form(token, first, confirm: false));
        Assert.Contains("Kryssa i rutan", WebUtility.HtmlDecode(await unconfirmed.Content.ReadAsStringAsync()));
        using var badId = await client.PostAsync(action, Form(token, "../etc", confirm: true));
        Assert.Contains("Kvittoidentifieraren är ogiltig", WebUtility.HtmlDecode(await badId.Content.ReadAsStringAsync()));
        Assert.Equal(3, (await store.GetAllAsync(CancellationToken.None)).Count);

        using var deleted = await client.PostAsync(action, Form(token, first, confirm: true));
        Assert.Equal(HttpStatusCode.Redirect, deleted.StatusCode);
        var location = deleted.Headers.Location!.OriginalString;
        Assert.Equal(root + "?deleted=true&period=duplicates", location);
        var after = WebUtility.HtmlDecode(await client.GetStringAsync(location));
        Assert.Contains("Kvittot har tagits bort.", after);
        Assert.DoesNotContain("ser ut att vara dubbletter", after);
        Assert.Contains("Alla sparade kvitton", after);   // inga dubbletter kvar: alla kvitton visas
        Assert.Contains("other.pdf", after);
        Assert.Equal(2, (await store.GetAllAsync(CancellationToken.None)).Count);
    }

    private static Receipt Receipt(string id, string store, int year, int month, int day, decimal paid, TimeOnly? time) =>
        new($"{id}.pdf", store, year == 0 ? null : new DateOnly(year, month, day), paid, [new ReceiptItem("Vara", "1", 1, "st", paid, "Dairy")], [])
        { ReceiptHash = id, PurchaseTime = time };


    private static Receipt Stored(string fileName, string product, string? article) => new(fileName, "ICA Maxi", new DateOnly(2026, 1, 2), 10m,
        [new ReceiptItem(product, article, 1, "st", 10m, "Other / review")], []);

    private static FormUrlEncodedContent Form(string token, string receiptHash, bool confirm)
    {
        var values = new Dictionary<string, string> { ["__RequestVerificationToken"] = token, ["receiptHash"] = receiptHash, ["period"] = "duplicates" };
        if (confirm) values["confirm"] = "true";
        return new(values);
    }
}
