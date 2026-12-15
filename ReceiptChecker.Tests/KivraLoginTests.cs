using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ReceiptChecker.Services;

namespace ReceiptChecker.Tests;

public sealed class KivraLoginTests
{
    [Fact]
    public async Task Login_UsesPkceRefreshesQrAndRetainsOnlyAuthenticatedSession()
    {
        var handler = new FakeKivra();
        using var service = new KivraLoginService(() => handler);
        var (id, started) = await service.StartAsync(CancellationToken.None);
        Assert.Equal("pending", started.State);
        Assert.Equal("first-qr", started.QrCode);
        Assert.Equal("mobile-token", started.AutoStartToken);
        Assert.Equal("expired", (await service.PollAsync("different-browser", CancellationToken.None)).State);

        var pending = await service.PollAsync(id, CancellationToken.None);
        Assert.Equal("pending", pending.State);
        Assert.Equal("rotated-qr", pending.QrCode);
        var completed = await service.PollAsync(id, CancellationToken.None);
        Assert.Equal("complete", completed.State);
        Assert.Null(completed.QrCode);
        Assert.Null(completed.AutoStartToken);
        Assert.Equal("complete", (await service.PollAsync(id, CancellationToken.None)).State);
        Assert.Equal(handler.Challenge, Challenge(handler.Verifier!));
        Assert.Equal("authorization-code", handler.Code);
        var preview = await service.PreviewAsync(id, CancellationToken.None);
        Assert.True(preview.Truncated);
        Assert.Equal(4, preview.NextOffset);
        Assert.Equal(2, preview.Receipts.Count);
        var receipt = preview.Receipts[0];
        Assert.Equal("ICA Test", receipt.Store);
        Assert.Equal("2024-01-02", receipt.PurchaseDate);
        Assert.Equal("45,00 kr", receipt.Amount);
        Assert.Equal("Apotek Hjärtat ICA Maxi", preview.Receipts[1].Store);
        var nextPage = await service.PreviewAsync(id, CancellationToken.None, preview.NextOffset!.Value);
        Assert.False(nextPage.Truncated);
        Assert.Equal("ICA Äldre", Assert.Single(nextPage.Receipts).Store);
        Assert.Equal(4, handler.Offset);
        Assert.Equal("Bearer secret", handler.Authorization);
        Assert.Equal("actor-1", handler.Actor);
        await service.CancelAsync(id);
        Assert.Equal("expired", (await service.PollAsync(id, CancellationToken.None)).State);
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.PreviewAsync(id, CancellationToken.None));
    }

    [Fact]
    public async Task Cancel_DiscardsOnlyThatOrder()
    {
        using var service = new KivraLoginService(() => new FakeKivra());
        var (first, _) = await service.StartAsync(CancellationToken.None);
        var (second, _) = await service.StartAsync(CancellationToken.None);
        await service.CancelAsync(first);
        Assert.Equal("expired", (await service.PollAsync(first, CancellationToken.None)).State);
        Assert.Equal("pending", (await service.PollAsync(second, CancellationToken.None)).State);
    }

    [Theory]
    [InlineData("https://other.example/steal")]
    [InlineData("/v2/bankid/../../oauth2/token")]
    [InlineData("/v2/bankid/\\evil.example/test")]
    public async Task Login_RejectsUnsafePollUrls(string url)
    {
        using var service = new KivraLoginService(() => new FakeKivra { PollUrl = url });
        await Assert.ThrowsAsync<InvalidDataException>(() => service.StartAsync(CancellationToken.None));
    }

    [Theory]
    [InlineData("https://inbox.kivra.com/", true)]
    [InlineData("https://other.example/", false)]
    [InlineData("http://inbox.kivra.com/", false)]
    public async Task Warmup_FollowsOnlyTrustedHttpsRedirects(string target, bool trusted)
    {
        using var service = new KivraLoginService(() => new FakeKivra { WarmupRedirect = target });
        if (trusted)
            Assert.Equal("pending", (await service.StartAsync(CancellationToken.None)).Status.State);
        else
            await Assert.ThrowsAsync<InvalidDataException>(() => service.StartAsync(CancellationToken.None));
    }

    [Theory]
    [InlineData("{\"errors\":[{\"message\":\"denied\"}]}")]
    [InlineData("{\"data\":{\"receiptsV2\":{\"total\":\"unknown\",\"list\":[]}}}")]
    [InlineData("{\"data\":{\"receiptsV2\":{\"total\":1,\"offset\":0,\"list\":[{\"store\":{\"name\":\"ICA\"}}]}}}")]
    [InlineData("{\"data\":{\"receiptsV2\":{\"total\":1,\"offset\":1,\"list\":[]}}}")]
    [InlineData("{\"data\":{\"receiptsV2\":{\"total\":1,\"offset\":0,\"list\":[]}}}")]
    public async Task Preview_RejectsUpstreamErrorsAndIncompleteStatus(string body)
    {
        using var service = new KivraLoginService(() => new FakeKivra { PreviewBody = body });
        var (id, _) = await service.StartAsync(CancellationToken.None);
        await service.PollAsync(id, CancellationToken.None);
        await service.PollAsync(id, CancellationToken.None);
        await Assert.ThrowsAsync<InvalidDataException>(() => service.PreviewAsync(id, CancellationToken.None));
    }

    [Fact]
    public async Task FailedTokenExchange_DoesNotLeaveAnActiveSession()
    {
        using var service = new KivraLoginService(() => new FakeKivra { FailToken = true });
        var (id, _) = await service.StartAsync(CancellationToken.None);
        await service.PollAsync(id, CancellationToken.None);
        await Assert.ThrowsAsync<HttpRequestException>(() => service.PollAsync(id, CancellationToken.None));
        Assert.Equal("expired", (await service.PollAsync(id, CancellationToken.None)).State);
    }

    private static string Challenge(string verifier) => Convert.ToBase64String(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)))
        .TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private sealed class FakeKivra : HttpMessageHandler
    {
        private int polls;
        public string PollUrl { get; init; } = "/v2/bankid/test";
        public string? WarmupRedirect { get; init; }
        public string? PreviewBody { get; init; }
        public bool FailToken { get; init; }
        public string? Challenge { get; private set; }
        public string? Verifier { get; private set; }
        public string? Code { get; private set; }
        public string? Authorization { get; private set; }
        public string? Actor { get; private set; }
        public int Offset { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri!.Host == "bff.kivra.com")
            {
                Authorization = request.Headers.Authorization?.ToString();
                Actor = request.Headers.GetValues("X-Actor-Key").Single();
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
                Offset = body.RootElement.GetProperty("variables").GetProperty("offset").GetInt32();
                if (PreviewBody is not null) return Json(HttpStatusCode.OK, PreviewBody);
                if (Offset == 4) return Json(HttpStatusCode.OK, """
                    {"data":{"receiptsV2":{"total":5,"offset":4,"list":[{"store":{"name":"ICA Äldre"},"attributes":{"isCopy":false,"isTrashed":false}}]}}}
                    """);
                return Json(HttpStatusCode.OK, """
                    {"data":{"receiptsV2":{"total":5,"offset":0,"list":[
                    {"store":{"name":"ICA Test"},"purchaseDate":"2024-01-02","totalAmount":{"formatted":"45,00 kr"},"attributes":{"isCopy":false,"isTrashed":false}},
                    {"store":{"name":"Apotek Hjärtat ICA Maxi"},"attributes":{"isCopy":false,"isTrashed":false}},
                    {"store":{"name":"ICA Copy"},"attributes":{"isCopy":true,"isTrashed":false}},
                    {"store":{"name":"Other"}}
                    ]}}}
                    """);
            }
            if (request.RequestUri.Host == "app.kivra.com")
            {
                if (WarmupRedirect is null) return Json(HttpStatusCode.OK, "{}");
                var redirect = new HttpResponseMessage(HttpStatusCode.Redirect);
                redirect.Headers.Location = new Uri(WarmupRedirect);
                return redirect;
            }
            if (request.RequestUri.Host == "inbox.kivra.com") return Json(HttpStatusCode.OK, "{}");
            Assert.Equal("app.api.kivra.com", request.RequestUri.Host);
            if (request.RequestUri.AbsolutePath == "/v2/oauth2/authorize")
            {
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
                Challenge = body.RootElement.GetProperty("code_challenge").GetString();
                Assert.Equal("S256", body.RootElement.GetProperty("code_challenge_method").GetString());
                return Json(HttpStatusCode.Accepted, JsonSerializer.Serialize(new
                {
                    code = "authorization-code", next_poll_url = PollUrl,
                    qr_code = "first-qr", auto_start_token = "mobile-token"
                }));
            }
            if (request.RequestUri.AbsolutePath == "/v2/oauth2/token")
            {
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
                Verifier = body.RootElement.GetProperty("code_verifier").GetString();
                Code = body.RootElement.GetProperty("code").GetString();
                var payload = Convert.ToBase64String(Encoding.UTF8.GetBytes("{\"kivra_user_id\":\"actor-1\"}"))
                    .TrimEnd('=').Replace('+', '-').Replace('/', '_');
                return Json(FailToken ? HttpStatusCode.BadRequest : HttpStatusCode.OK,
                    JsonSerializer.Serialize(new { access_token = "secret", id_token = "header." + payload + ".signature" }));
            }
            if (request.RequestUri.AbsolutePath == "/v2/bankid/test")
                return ++polls == 1
                    ? Json(HttpStatusCode.OK, "{\"status\":\"pending\",\"qr_code\":\"rotated-qr\",\"next_poll_url\":\"/v2/bankid/test\"}")
                    : Json(HttpStatusCode.OK, "{\"status\":\"complete\"}");
            throw new InvalidOperationException("Unexpected request");
        }

        private static HttpResponseMessage Json(HttpStatusCode status, string json) => new(status)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
    }
}
