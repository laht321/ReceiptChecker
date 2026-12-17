using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace ReceiptChecker.Services;

public sealed record KivraLoginStatus(string State, string? QrCode = null, string? AutoStartToken = null);

/// <summary>En inloggad Kivra-session. Används bara medan sessionens lås hålls.</summary>
public sealed class KivraSession(HttpClient client, string accessToken, string actorKey)
{
    public HttpClient Client { get; } = client;
    public string AccessToken { get; } = accessToken;
    public string ActorKey { get; } = actorKey;
    /// <summary>Kvitton som inte gick att importera under sessionen; hoppas över i följande omgångar.</summary>
    public HashSet<string> FailedKeys { get; } = new(StringComparer.Ordinal);
}

public sealed class KivraLoginService : IDisposable
{
    private const string ClientId = "14085255171411300228f14dceae786da5a00285fe";
    private const string RedirectUri = "https://inbox.kivra.com/auth/kivra/return";
    private static readonly Uri ApiBase = new("https://app.api.kivra.com");
    // BankID ska godkännas inom tre minuter. En inloggad session lever sedan 15 minuter efter senaste
    // användning, men högst två timmar, så att en större import hinner bli klar.
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(3);
    private static readonly TimeSpan SessionIdle = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan SessionMax = TimeSpan.FromHours(2);
    private readonly Dictionary<string, Order> orders = new(StringComparer.Ordinal);
    private readonly LockHandle sync = new();
    private readonly Timer timer;
    private readonly Func<HttpMessageHandler> createHandler;

    public KivraLoginService() : this(() => new HttpClientHandler
    {
        AllowAutoRedirect = false,
        CookieContainer = new CookieContainer()
    }) { }

    public KivraLoginService(Func<HttpMessageHandler> createHandler)
    {
        this.createHandler = createHandler;
        timer = new Timer(_ => Cleanup(), null, TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(15));
    }

    public async Task<(string Id, KivraLoginStatus Status)> StartAsync(CancellationToken cancellationToken)
    {
        Cleanup();
        var id = Base64Url(RandomNumberGenerator.GetBytes(32));
        var verifier = Base64Url(RandomNumberGenerator.GetBytes(32));
        var order = new Order(new HttpClient(createHandler()) { Timeout = TimeSpan.FromSeconds(15) }, verifier);
        await order.Gate.WaitAsync(cancellationToken);
        lock (sync)
        {
            if (orders.Count >= 20)
            {
                order.Gate.Release();
                order.Client.Dispose();
                throw new InvalidOperationException("För många pågående inloggningar. Försök igen senare.");
            }
            orders.Add(id, order);
        }
        try
        {
            await WarmupAsync(order.Client, cancellationToken);
            var challenge = Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
            using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(ApiBase, "/v2/oauth2/authorize"))
            {
                Content = JsonContent.Create(new
                {
                    response_type = "bankid_all", code_challenge = challenge, code_challenge_method = "S256",
                    scope = "openid profile", client_id = ClientId, redirect_uri = RedirectUri
                })
            };
            using var response = await order.Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            response.EnsureSuccessStatusCode();
            var json = await ReadJsonAsync(response, cancellationToken);
            order.Code = RequiredString(json, "code", 2048);
            order.PollUri = PollUri(RequiredString(json, "next_poll_url", 2048));
            order.QrCode = RequiredString(json, "qr_code", 1024);
            order.AutoStartToken = OptionalString(json, "auto_start_token", 1024);
            return (id, new KivraLoginStatus("pending", order.QrCode, order.AutoStartToken));
        }
        catch
        {
            Remove(id, order);
            throw;
        }
        finally
        {
            order.Gate.Release();
        }
    }

    public async Task<KivraLoginStatus> PollAsync(string id, CancellationToken cancellationToken)
    {
        Order? order;
        lock (sync) orders.TryGetValue(id, out order);
        if (order is null) return new KivraLoginStatus("expired");
        await order.Gate.WaitAsync(cancellationToken);
        try
        {
            lock (sync)
                if (!orders.TryGetValue(id, out var current) || current != order) return new KivraLoginStatus("expired");
            if (DateTimeOffset.UtcNow >= order.ExpiresAt)
            {
                Remove(id, order);
                return new KivraLoginStatus("expired");
            }
            if (order.Session is not null) return new KivraLoginStatus("complete");
            using var response = await order.Client.GetAsync(order.PollUri!, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            response.EnsureSuccessStatusCode();
            var json = await ReadJsonAsync(response, cancellationToken);
            var state = RequiredString(json, "status", 100);
            if (state == "pending")
            {
                var next = OptionalString(json, "next_poll_url", 2048);
                if (next is not null) order.PollUri = PollUri(next);
                order.QrCode = OptionalString(json, "qr_code", 1024) ?? order.QrCode;
                return new KivraLoginStatus("pending", order.QrCode, order.AutoStartToken);
            }
            if (state != "complete")
            {
                Remove(id, order);
                return new KivraLoginStatus("failed");
            }
            using var tokenRequest = new HttpRequestMessage(HttpMethod.Post, new Uri(ApiBase, "/v2/oauth2/token"))
            {
                Content = JsonContent.Create(new
                {
                    grant_type = "authorization_code", code = order.Code, client_id = ClientId,
                    redirect_uri = RedirectUri, code_verifier = order.Verifier
                })
            };
            using var tokenResponse = await order.Client.SendAsync(tokenRequest, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            tokenResponse.EnsureSuccessStatusCode();
            var token = await ReadJsonAsync(tokenResponse, cancellationToken);
            var accessToken = RequiredString(token, "access_token", 16384);
            order.Session = new KivraSession(order.Client, accessToken, ActorKey(RequiredString(token, "id_token", 16384)));
            order.ExpiresAt = DateTimeOffset.UtcNow.Add(SessionIdle);
            order.Code = null;
            order.QrCode = null;
            order.AutoStartToken = null;
            order.PollUri = null;
            return new KivraLoginStatus("complete");
        }
        catch
        {
            Remove(id, order);
            throw;
        }
        finally
        {
            order.Gate.Release();
        }
    }

    public Task<KivraPreviewResult> PreviewAsync(string id, CancellationToken cancellationToken, int offset = 0) =>
        UseSessionAsync(id, (session, token) =>
            KivraReceiptPreviewClient.FetchAsync(session.Client, session.AccessToken, session.ActorKey, offset, token), cancellationToken);

    /// <summary>Kör <paramref name="action"/> med webbläsarens inloggade session och förlänger sessionen efteråt.</summary>
    public async Task<T> UseSessionAsync<T>(string id, Func<KivraSession, CancellationToken, Task<T>> action, CancellationToken cancellationToken)
    {
        Order? order;
        lock (sync) orders.TryGetValue(id, out order);
        if (order is null) throw new InvalidOperationException("Inloggningen har gått ut. Starta ett nytt försök.");
        await order.Gate.WaitAsync(cancellationToken);
        try
        {
            lock (sync)
                if (!orders.TryGetValue(id, out var current) || current != order)
                    throw new InvalidOperationException("Inloggningen har gått ut. Starta ett nytt försök.");
            if (DateTimeOffset.UtcNow >= order.ExpiresAt || order.Session is null)
                throw new InvalidOperationException("Inloggningen har gått ut eller är inte klar. Starta ett nytt försök.");
            try { return await action(order.Session, cancellationToken); }
            finally
            {
                var extended = DateTimeOffset.UtcNow.Add(SessionIdle);
                var cap = order.StartedAt.Add(SessionMax);
                order.ExpiresAt = extended < cap ? extended : cap;
            }
        }
        finally { order.Gate.Release(); }
    }

    public async Task CancelAsync(string id)
    {
        Order? order;
        lock (sync) orders.TryGetValue(id, out order);
        if (order is null) return;
        await order.Gate.WaitAsync();
        try { Remove(id, order); }
        finally { order.Gate.Release(); }
    }

    private void Cleanup()
    {
        lock (sync)
        {
            foreach (var (id, order) in orders.ToArray())
            {
                if (DateTimeOffset.UtcNow < order.ExpiresAt || !order.Gate.Wait(0)) continue;
                try { Remove(id, order); }
                finally { order.Gate.Release(); }
            }
        }
    }

    private void Remove(string id, Order order)
    {
        lock (sync)
        {
            if (orders.TryGetValue(id, out var current) && current == order)
            {
                orders.Remove(id);
                order.Client.Dispose();
            }
        }
    }

    public void Dispose()
    {
        timer.Dispose();
        lock (sync)
        {
            foreach (var order in orders.Values) order.Client.Dispose();
            orders.Clear();
        }
    }

    private static async Task WarmupAsync(HttpClient client, CancellationToken cancellationToken)
    {
        var uri = new Uri("https://app.kivra.com/");
        for (var redirects = 0; redirects < 4; redirects++)
        {
            using var response = await client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            if ((int)response.StatusCode is < 300 or >= 400)
            {
                response.EnsureSuccessStatusCode();
                return;
            }
            var location = response.Headers.Location;
            if (location is null || !Uri.TryCreate(uri, location, out var next) ||
                next.Scheme != Uri.UriSchemeHttps || !next.IsDefaultPort || !string.IsNullOrEmpty(next.UserInfo) ||
                next.Host is not ("app.kivra.com" or "inbox.kivra.com"))
                throw new InvalidDataException("Kivra skickade en ogiltig omdirigering.");
            uri = next;
        }
        throw new InvalidDataException("Kivra skickade för många omdirigeringar.");
    }

    private static Uri PollUri(string path)
    {
        if (!path.StartsWith("/v2/bankid/", StringComparison.Ordinal) || path.Contains('\\') ||
            !Uri.TryCreate(ApiBase, path, out var uri) || uri.Scheme != Uri.UriSchemeHttps ||
            uri.Host != ApiBase.Host || !uri.AbsolutePath.StartsWith("/v2/bankid/", StringComparison.Ordinal))
            throw new InvalidDataException("Kivra skickade en ogiltig adress för inloggningen.");
        return uri;
    }

    private static async Task<JsonElement> ReadJsonAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
        var buffer = new byte[65537];
        var count = 0;
        int read;
        while ((read = await stream.ReadAsync(buffer.AsMemory(count), timeout.Token)) > 0)
        {
            count += read;
            if (count > 65536) throw new InvalidDataException("Kivras svar är för stort.");
        }
        using var document = JsonDocument.Parse(buffer.AsMemory(0, count));
        return document.RootElement.Clone();
    }

    private static string RequiredString(JsonElement json, string key, int maxLength) =>
        OptionalString(json, key, maxLength) ?? throw new InvalidDataException("Kivras svar saknar en obligatorisk uppgift.");

    private static string? OptionalString(JsonElement json, string key, int maxLength)
    {
        if (json.ValueKind != JsonValueKind.Object || !json.TryGetProperty(key, out var value) || value.ValueKind == JsonValueKind.Null) return null;
        if (value.ValueKind != JsonValueKind.String) throw new InvalidDataException("Kivras svar har ett oväntat format.");
        var text = value.GetString();
        if (string.IsNullOrWhiteSpace(text)) return null;
        if (text.Length > maxLength) throw new InvalidDataException("Kivras svar är för stort.");
        return text;
    }

    private static string ActorKey(string token)
    {
        var parts = token.Split('.');
        if (parts.Length != 3) throw new InvalidDataException("Kivras identitetssvar har ett oväntat format.");
        try
        {
            var payload = parts[1].Replace('-', '+').Replace('_', '/');
            payload = payload.PadRight(payload.Length + (4 - payload.Length % 4) % 4, '=');
            using var document = JsonDocument.Parse(Convert.FromBase64String(payload));
            var actor = RequiredString(document.RootElement, "kivra_user_id", 256);
            if (!actor.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_'))
                throw new InvalidDataException("Kivras identitetssvar har ett oväntat format.");
            return actor;
        }
        catch (FormatException exception)
        {
            throw new InvalidDataException("Kivras identitetssvar har ett oväntat format.", exception);
        }
    }

    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private sealed class LockHandle { }
    private sealed class Order(HttpClient client, string verifier)
    {
        public HttpClient Client { get; } = client;
        public string Verifier { get; } = verifier;
        public DateTimeOffset StartedAt { get; } = DateTimeOffset.UtcNow;
        public DateTimeOffset ExpiresAt { get; set; } = DateTimeOffset.UtcNow.Add(Lifetime);
        public SemaphoreSlim Gate { get; } = new(1, 1);
        public string? Code { get; set; }
        public Uri? PollUri { get; set; }
        public string? QrCode { get; set; }
        public string? AutoStartToken { get; set; }
        public KivraSession? Session { get; set; }
    }
}
