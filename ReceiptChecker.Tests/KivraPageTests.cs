using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using ReceiptChecker.Pages;
using ReceiptChecker.Services;

namespace ReceiptChecker.Tests;

public sealed class KivraPageTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Login_IsAntiforgeryProtectedAndBoundToBrowser(bool ingress)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            ApplicationName = typeof(IndexModel).Assembly.FullName,
            EnvironmentName = "Development"
        });
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddRazorPages();
        builder.Services.AddSingleton(new KivraLoginService(() => new FakeHandler()));
        if (ingress) builder.Services.Configure<Microsoft.AspNetCore.Routing.RouteOptions>(options => options.AppendTrailingSlash = true);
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
        using var first = new HttpClient(new HttpClientHandler { CookieContainer = new CookieContainer() }) { BaseAddress = new Uri(address) };
        using var second = new HttpClient(new HttpClientHandler { CookieContainer = new CookieContainer() }) { BaseAddress = new Uri(address) };
        if (ingress)
        {
            first.DefaultRequestHeaders.Add("X-Ingress-Path", prefix);
            second.DefaultRequestHeaders.Add("X-Ingress-Path", prefix);
        }
        var pagePath = (ingress ? prefix : "") + "/Kivra";
        using var page = await first.GetAsync(pagePath);
        page.EnsureSuccessStatusCode();
        Assert.True(page.Headers.CacheControl!.NoStore);
        var html = await page.Content.ReadAsStringAsync();
        var start = Attribute(html, "data-start");
        var poll = Attribute(html, "data-poll");
        var cancel = Attribute(html, "data-cancel");
        var preview = Attribute(html, "data-preview");
        if (ingress)
        {
            Assert.StartsWith(prefix + "/", start);
            Assert.StartsWith(prefix + "/", preview);
        }
        var token = Token(html);
        using var missingToken = await first.PostAsync(start, new FormUrlEncodedContent([]));
        Assert.Equal(HttpStatusCode.BadRequest, missingToken.StatusCode);
        using var started = await first.PostAsync(start, Form(token));
        started.EnsureSuccessStatusCode();
        Assert.True(started.Headers.CacheControl!.NoStore);
        using var startedJson = JsonDocument.Parse(await started.Content.ReadAsStringAsync());
        Assert.Equal("pending", startedJson.RootElement.GetProperty("state").GetString());
        Assert.StartsWith("data:image/png;base64,", startedJson.RootElement.GetProperty("qrImage").GetString());
        Assert.StartsWith("https://app.bankid.com/", startedJson.RootElement.GetProperty("bankIdUrl").GetString());
        var cookie = Assert.Single(started.Headers.GetValues("Set-Cookie"), value => value.StartsWith("kvittokollen.kivra=") && !value.StartsWith("kvittokollen.kivra=;"));
        Assert.Contains("httponly", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("samesite=lax", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("path=" + (ingress ? prefix + "/" : "/"), cookie, StringComparison.OrdinalIgnoreCase);

        var secondHtml = await second.GetStringAsync(pagePath);
        using var otherPoll = await second.PostAsync(poll, Form(Token(secondHtml)));
        using var otherJson = JsonDocument.Parse(await otherPoll.Content.ReadAsStringAsync());
        Assert.Equal("expired", otherJson.RootElement.GetProperty("state").GetString());
        using var ownPoll = await first.PostAsync(poll, Form(token));
        using var ownJson = JsonDocument.Parse(await ownPoll.Content.ReadAsStringAsync());
        Assert.Equal("pending", ownJson.RootElement.GetProperty("state").GetString());
        using var premature = await first.PostAsync(preview, Form(token));
        Assert.Equal(HttpStatusCode.BadGateway, premature.StatusCode);
        using var completed = await first.PostAsync(poll, Form(token));
        using var completedJson = JsonDocument.Parse(await completed.Content.ReadAsStringAsync());
        Assert.Equal("complete", completedJson.RootElement.GetProperty("state").GetString());
        using var noTokenPreview = await first.PostAsync(preview, new FormUrlEncodedContent([]));
        Assert.Equal(HttpStatusCode.BadRequest, noTokenPreview.StatusCode);
        using var otherPreview = await second.PostAsync(preview, Form(Token(secondHtml)));
        Assert.Equal(HttpStatusCode.BadRequest, otherPreview.StatusCode);
        using var ownPreview = await first.PostAsync(preview, Form(token));
        ownPreview.EnsureSuccessStatusCode();
        Assert.True(ownPreview.Headers.CacheControl!.NoStore);
        using var previewJson = JsonDocument.Parse(await ownPreview.Content.ReadAsStringAsync());
        Assert.Equal("ICA Test", previewJson.RootElement.GetProperty("receipts")[0].GetProperty("store").GetString());
        using var cancelled = await first.PostAsync(cancel, Form(token));
        cancelled.EnsureSuccessStatusCode();
        using var afterCancel = await first.PostAsync(poll, Form(token));
        using var afterJson = JsonDocument.Parse(await afterCancel.Content.ReadAsStringAsync());
        Assert.Equal("expired", afterJson.RootElement.GetProperty("state").GetString());
        await app.StopAsync();
    }

    private static string Attribute(string html, string name) => WebUtility.HtmlDecode(Regex.Match(html, name + "=\"([^\"]+)\"").Groups[1].Value);
    private static string Token(string html) => WebUtility.HtmlDecode(Regex.Match(html, "name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"").Groups[1].Value);
    private static FormUrlEncodedContent Form(string token) => new(new Dictionary<string, string> { ["__RequestVerificationToken"] = token });

    private sealed class FakeHandler : HttpMessageHandler
    {
        private int polls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var payload = Convert.ToBase64String(Encoding.UTF8.GetBytes("{\"kivra_user_id\":\"actor-1\"}")).TrimEnd('=').Replace('+', '-').Replace('/', '_');
            var json = request.RequestUri!.AbsolutePath switch
            {
                "/v2/oauth2/authorize" => "{\"code\":\"code\",\"next_poll_url\":\"/v2/bankid/test\",\"qr_code\":\"test-qr\",\"auto_start_token\":\"test-token\"}",
                "/v2/bankid/test" => ++polls == 1 ? "{\"status\":\"pending\",\"qr_code\":\"test-qr-2\"}" : "{\"status\":\"complete\"}",
                "/v2/oauth2/token" => JsonSerializer.Serialize(new { access_token = "secret", id_token = "header." + payload + ".signature" }),
                "/graphql" => "{\"data\":{\"receiptsV2\":{\"total\":1,\"offset\":0,\"list\":[{\"store\":{\"name\":\"ICA Test\"},\"attributes\":{\"isCopy\":false,\"isTrashed\":false}}]}}}",
                _ => "{}"
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") });
        }
    }
}
