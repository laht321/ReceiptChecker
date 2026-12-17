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

public sealed class DataPageTests : IAsyncLifetime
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

    [Theory]
    [InlineData(ReceiptDeleteScope.Uploaded, false, 0, 1, 1)]
    [InlineData(ReceiptDeleteScope.Kivra, false, 2, 0, 1)]
    [InlineData(ReceiptDeleteScope.All, true, 0, 0, 0)]
    public async Task Delete_RemovesOnlyTheChosenReceipts(ReceiptDeleteScope scope, bool categories, int uploaded, int kivra, int choices)
    {
        await SeedAsync();
        Assert.Equal(new StoredDataCounts(2, 1, 1), await store.GetCountsAsync(CancellationToken.None));

        var removed = await store.DeleteReceiptsAsync(scope, categories, CancellationToken.None);

        Assert.Equal(3 - uploaded - kivra, removed);
        Assert.Equal(new StoredDataCounts(uploaded, kivra, choices), await store.GetCountsAsync(CancellationToken.None));
        Assert.Equal(uploaded + kivra, (await store.GetAllAsync(CancellationToken.None)).Count);
    }

    [Fact]
    public async Task Delete_AllowsReimportingTheSameKivraKey()
    {
        await SeedAsync();
        await store.DeleteReceiptsAsync(ReceiptDeleteScope.Kivra, false, CancellationToken.None);
        Assert.Empty(await store.GetKivraKeysAsync(CancellationToken.None));
        Assert.True(await store.AddAsync("KIVRA-key1", Receipt("again.pdf"), CancellationToken.None, "key1", DateTimeOffset.UtcNow));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Page_RequiresConfirmationAndAntiforgeryBeforeDeleting(bool ingress)
    {
        await SeedAsync();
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
        await using var app = builder.Build();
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
        using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, CookieContainer = new CookieContainer() }) { BaseAddress = new Uri(address) };
        if (ingress) client.DefaultRequestHeaders.Add("X-Ingress-Path", prefix);

        var pagePath = (ingress ? prefix : "") + "/Data";
        var html = await client.GetStringAsync(pagePath);
        var summary = WebUtility.HtmlDecode(Regex.Match(html, "Databasen innehåller.*?</p>").Value);
        Assert.Equal("Databasen innehåller <strong>3 kvitton</strong>: 2 kvitton uppladdade som PDF och 1 kvitto importerade från Kivra. Du har också gjort 1 kategorival.</p>", summary);
        var action = WebUtility.HtmlDecode(Regex.Match(html, "<form method=\"post\" action=\"([^\"]+)\"").Groups[1].Value);
        // Home Assistant-ingress lägger till avslutande snedstreck i adresser.
        Assert.Equal(pagePath + (ingress ? "/" : ""), action);
        var token = WebUtility.HtmlDecode(Regex.Match(html, "name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"").Groups[1].Value);

        using var noToken = await client.PostAsync(action, Form(null, "All", "RADERA"));
        Assert.Equal(HttpStatusCode.BadRequest, noToken.StatusCode);
        using var unconfirmed = await client.PostAsync(action, Form(token, "All", "radera inte"));
        unconfirmed.EnsureSuccessStatusCode();
        Assert.Contains("Skriv RADERA i rutan", WebUtility.HtmlDecode(await unconfirmed.Content.ReadAsStringAsync()));
        using var badScope = await client.PostAsync(action, Form(token, "Everything", "RADERA"));
        Assert.Contains("Välj vilka kvitton", WebUtility.HtmlDecode(await badScope.Content.ReadAsStringAsync()));
        Assert.Equal(3, (await store.GetCountsAsync(CancellationToken.None)).Receipts);

        using var deleted = await client.PostAsync(action, Form(token, "Uploaded", " radera "));
        Assert.Equal(HttpStatusCode.Redirect, deleted.StatusCode);
        var location = deleted.Headers.Location!.OriginalString;
        Assert.StartsWith(action + "?removed=2", location);
        Assert.Equal(new StoredDataCounts(0, 1, 1), await store.GetCountsAsync(CancellationToken.None));
        var after = WebUtility.HtmlDecode(await client.GetStringAsync(location));
        Assert.Contains("2 kvitton togs bort.", after);
        await app.StopAsync();
    }

    private async Task SeedAsync()
    {
        await store.AddAsync(new string('a', 64), Receipt("a.pdf"), CancellationToken.None);
        await store.AddAsync(new string('b', 64), Receipt("b.pdf"), CancellationToken.None);
        await store.AddAsync("KIVRA-key1", Receipt("kivra.pdf"), CancellationToken.None, "key1", DateTimeOffset.UtcNow);
        await store.SetCategoryOverrideAsync("Mjölk", [], "Dairy", CancellationToken.None);
    }

    private static Receipt Receipt(string fileName) => new(fileName, "ICA", new DateOnly(2026, 1, 2), 10m,
        [new ReceiptItem("Mjölk", "1", 1, "st", 10m, "Dairy")], []);

    private static FormUrlEncodedContent Form(string? token, string scope, string confirmation)
    {
        var values = new Dictionary<string, string> { ["scope"] = scope, ["confirmation"] = confirmation };
        if (token is not null) values["__RequestVerificationToken"] = token;
        return new(values);
    }
}
