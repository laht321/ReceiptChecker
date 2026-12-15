using System.Net;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using ReceiptChecker.Models;
using ReceiptChecker.Pages;
using ReceiptChecker.Services;

namespace ReceiptChecker.Tests;

public sealed class CategoryIngressTests
{
    [Theory]
    [InlineData(false, null)]
    [InlineData(false, "2024-01")]
    [InlineData(true, null)]
    [InlineData(true, "2024-01")]
    public async Task ChangingCategory_RedirectsToProductsAndPersists(bool ingress, string? period)
    {
        var databaseDirectory = Path.Combine(Path.GetTempPath(), "ReceiptChecker.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(databaseDirectory);
        var databasePath = Path.Combine(databaseDirectory, "receipts.db");
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            ApplicationName = typeof(IndexModel).Assembly.FullName,
            EnvironmentName = "Development"
        });
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["ReceiptDatabasePath"] = databasePath });
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddRazorPages();
        if (ingress)
            builder.Services.Configure<Microsoft.AspNetCore.Routing.RouteOptions>(options => options.AppendTrailingSlash = true);
        builder.Services.AddSingleton<ReceiptParser>();
        builder.Services.AddSingleton<ReceiptStore>();
        await using var app = builder.Build();
        if (ingress)
        {
            app.Use((context, next) =>
            {
                context.Connection.RemoteIpAddress = IPAddress.Parse("172.30.32.2");
                return next(context);
            });
            app.UseMiddleware<HomeAssistantIngressMiddleware>();
        }
        app.UseRouting();
        app.MapRazorPages();
        var store = app.Services.GetRequiredService<ReceiptStore>();
        await store.InitializeAsync();
        await store.AddAsync(new string('a', 64), new Receipt("receipt.pdf", "Store", new DateOnly(2024, 1, 10), 30m,
            [new ReceiptItem("Milk", "000123", 1, "st", 10m, "Other / review"),
             new ReceiptItem("Milk", "000456", 1, "st", 10m, "Other / review"),
             new ReceiptItem("Milk", null, 1, "st", 10m, "Other / review")], []), CancellationToken.None);
        var uncertainHash = new string('b', 64);
        await store.AddAsync(uncertainHash, new Receipt("uncertain.pdf", "Store", new DateOnly(2024, 1, 11), 10m,
            [new ReceiptItem("Bread", null, 1, "st", 10m, "Other / review")], []) { DateNeedsReview = true }, CancellationToken.None);

        try
        {
            await app.StartAsync();
            var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            using var handler = new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false };
            using var client = new HttpClient(handler) { BaseAddress = new Uri(address) };
            const string ingressPath = "/api/hassio_ingress/test-token";
            if (ingress) client.DefaultRequestHeaders.Add("X-Ingress-Path", ingressPath);
            var query = period is null ? "" : $"?period={period}";
            using var page = await client.GetAsync("/" + query);
            page.EnsureSuccessStatusCode();
            client.DefaultRequestHeaders.Add("Cookie", string.Join("; ", page.Headers.GetValues("Set-Cookie").Select(cookie => cookie.Split(';')[0])));
            var html = await page.Content.ReadAsStringAsync();
            var root = ingress ? ingressPath + "/" : "/";
            var productsPanel = Regex.Match(html, "<details[^>]*class=\"panel products-panel\"[^>]*>").Value;
            Assert.NotEmpty(productsPanel);
            Assert.DoesNotContain(" open", productsPanel);
            Assert.Contains("<summary id=\"products-title\"><h3>Dina inköp</h3></summary>", html);
            Assert.Contains("Artikelnummer: 000123, 000456 (saknas på vissa kvittorader)", WebUtility.HtmlDecode(html));
            if (period is null) Assert.Contains("Artikelnummer: saknas", html);
            var uploadForm = Regex.Match(html, "<form[^>]*id=\"receipt-form\"[^>]*>[\\s\\S]*?</form>").Value;
            Assert.Contains($"action=\"{root}\"", uploadForm);
            Assert.Contains("name=\"__RequestVerificationToken\"", uploadForm);
            var periodForm = Regex.Match(html, "<form[^>]*class=\"period-form\"[^>]*>").Value;
            Assert.Contains($"action=\"{root}\"", periodForm);
            var form = Regex.Match(html, "<form[^>]*class=\"category-form\"[^>]*>[\\s\\S]*?</form>").Value;
            Assert.NotEmpty(form);
            var action = WebUtility.HtmlDecode(Regex.Match(form, "action=\"([^\"]+)\"").Groups[1].Value);
            var token = WebUtility.HtmlDecode(Regex.Match(form, "name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"").Groups[1].Value);
            Assert.NotEmpty(token);
            Assert.StartsWith(ingress ? ingressPath + "/" : "/", action);
            var upstreamAction = ingress ? action[ingressPath.Length..] : action;
            using var response = await client.PostAsync(upstreamAction, new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["__RequestVerificationToken"] = token,
                ["product"] = "Milk",
                ["category"] = "Drinks",
                ["period"] = period ?? ""
            }));
            Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
            Assert.Equal((ingress ? ingressPath + "/" : "/") + query + "#products-title", response.Headers.Location?.OriginalString);
            Assert.Equal("Drinks", (await store.GetCategoryOverridesAsync(CancellationToken.None))["Milk"]);
            var redirectPath = response.Headers.Location!.OriginalString.Split('#')[0];
            using var redirected = await client.GetAsync(ingress ? redirectPath[ingressPath.Length..] : redirectPath);
            redirected.EnsureSuccessStatusCode();
            Assert.Contains("Ditt val", await redirected.Content.ReadAsStringAsync());

            client.DefaultRequestHeaders.Add("X-Requested-With", "XMLHttpRequest");
            using var asyncResponse = await client.PostAsync(upstreamAction, new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["__RequestVerificationToken"] = token,
                ["product"] = "Milk",
                ["category"] = "Bread & bakery",
                ["period"] = period ?? ""
            }));
            Assert.Equal(HttpStatusCode.OK, asyncResponse.StatusCode);
            Assert.Equal("true", Assert.Single(asyncResponse.Headers.GetValues("X-Category-Saved")));
            var updatedHtml = await asyncResponse.Content.ReadAsStringAsync();
            Assert.Contains("data-period-results", updatedHtml);
            Assert.Contains("data-receipt-items", updatedHtml);
            Assert.Contains("data-category=\"Bread &amp; bakery\"", updatedHtml);
            Assert.Contains("Artikelnummer: 000123, 000456 (saknas på vissa kvittorader)", WebUtility.HtmlDecode(updatedHtml));
            Assert.Equal("Bread & bakery", (await store.GetCategoryOverridesAsync(CancellationToken.None))["Milk"]);

            using var invalidResponse = await client.PostAsync(upstreamAction, new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["__RequestVerificationToken"] = token,
                ["product"] = "Milk",
                ["category"] = "invalid",
                ["period"] = period ?? ""
            }));
            Assert.Equal(HttpStatusCode.BadRequest, invalidResponse.StatusCode);
            Assert.False(invalidResponse.Headers.Contains("X-Category-Saved"));
            Assert.Equal("Bread & bakery", (await store.GetCategoryOverridesAsync(CancellationToken.None))["Milk"]);

            using var resetResponse = await client.PostAsync(upstreamAction, new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["__RequestVerificationToken"] = token,
                ["product"] = "Milk",
                ["category"] = "",
                ["period"] = period ?? ""
            }));
            Assert.Equal(HttpStatusCode.OK, resetResponse.StatusCode);
            Assert.Equal("true", Assert.Single(resetResponse.Headers.GetValues("X-Category-Saved")));
            Assert.False((await store.GetCategoryOverridesAsync(CancellationToken.None)).ContainsKey("Milk"));
            Assert.Contains("(automatisk)", await resetResponse.Content.ReadAsStringAsync());
            client.DefaultRequestHeaders.Remove("X-Requested-With");

            var reviewHtml = await client.GetStringAsync("/?period=needs-review");
            var reviewForm = Regex.Match(reviewHtml, "<form[^>]*class=\"date-review-form\"[^>]*>[\\s\\S]*?</form>").Value;
            Assert.NotEmpty(reviewForm);
            var reviewAction = WebUtility.HtmlDecode(Regex.Match(reviewForm, "action=\"([^\"]+)\"").Groups[1].Value);
            var reviewToken = WebUtility.HtmlDecode(Regex.Match(reviewForm, "name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"").Groups[1].Value);
            Assert.NotEmpty(reviewToken);
            Assert.StartsWith(ingress ? ingressPath + "/" : "/", reviewAction);
            using var reviewResponse = await client.PostAsync(ingress ? reviewAction[ingressPath.Length..] : reviewAction,
                new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["__RequestVerificationToken"] = reviewToken,
                    ["receiptHash"] = uncertainHash,
                    ["date"] = "2024-01-12",
                    ["period"] = "needs-review"
                }));
            Assert.Equal(HttpStatusCode.Redirect, reviewResponse.StatusCode);
            Assert.Equal((ingress ? ingressPath + "/" : "/") + "?period=needs-review", reviewResponse.Headers.Location?.OriginalString);
            var reviewedReceipt = (await store.GetAllAsync(CancellationToken.None)).Single(receipt => receipt.ReceiptHash == uncertainHash);
            Assert.Equal(new DateOnly(2024, 1, 12), reviewedReceipt.EffectiveDate);
        }
        finally
        {
            await app.StopAsync();
            using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = databasePath }.ToString());
            SqliteConnection.ClearPool(connection);
            Directory.Delete(databaseDirectory, recursive: true);
        }
    }
}
