using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

namespace ReceiptChecker.Services;

public sealed record KivraReceiptPreview(string Store, string? PurchaseDate, string? Amount);
public sealed record KivraPreviewResult(IReadOnlyList<KivraReceiptPreview> Receipts, bool Truncated, int? NextOffset);

/// <summary>Ett ICA-kvitto i Kivras lista (kopior och kvitton i papperskorgen är redan bortfiltrerade).</summary>
public sealed record KivraReceiptEntry(string? Key, string Store, string? PurchaseDateText, DateTimeOffset? PurchasedAt, string? Amount);

/// <summary>En sida ur Kivras kvittolista. <see cref="Oldest"/> gäller alla kvitton på sidan, även andra butiker.</summary>
public sealed record KivraReceiptPage(IReadOnlyList<KivraReceiptEntry> Receipts, int Total, int NextOffset, DateTimeOffset? Oldest)
{
    public bool HasMore => NextOffset < Total;
}

public sealed class KivraRateLimitedException(TimeSpan? retryAfter)
    : Exception("Kivra begränsar tillfälligt antalet hämtningar.")
{
    public TimeSpan? RetryAfter { get; } = retryAfter;
}

internal static class KivraReceiptPreviewClient
{
    public const int Limit = 500;
    public const int MaxOffset = 100000;
    private const int MaxResponseBytes = 2 * 1024 * 1024;
    private const string Query = """
        query Receipts($search: String, $limit: Int, $offset: Int) {
          receiptsV2(search: $search, limit: $limit, offset: $offset) {
            total
            offset
            list {
              key
              purchaseDate
              totalAmount { formatted }
              attributes { isCopy isTrashed }
              store { name }
            }
          }
        }
        """;

    public static async Task<KivraPreviewResult> FetchAsync(HttpClient client, string accessToken, string actorKey, int offset, CancellationToken cancellationToken)
    {
        var page = await FetchPageAsync(client, accessToken, actorKey, offset, cancellationToken);
        var receipts = page.Receipts.Select(receipt => new KivraReceiptPreview(receipt.Store,
            receipt.PurchasedAt is { } at && receipt.PurchaseDateText?.Contains('T') == true
                ? KivraTime.ToSwedish(at).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)
                : receipt.PurchaseDateText,
            receipt.Amount)).ToList();
        return new KivraPreviewResult(receipts, page.HasMore, page.HasMore && page.NextOffset <= MaxOffset ? page.NextOffset : null);
    }

    public static async Task<KivraReceiptPage> FetchPageAsync(HttpClient client, string accessToken, string actorKey, int offset, CancellationToken cancellationToken)
    {
        if (offset is < 0 or > MaxOffset) throw new ArgumentOutOfRangeException(nameof(offset));
        using var request = new HttpRequestMessage(HttpMethod.Post, "https://bff.kivra.com/graphql");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        request.Headers.Add("X-Actor-Key", actorKey);
        request.Headers.Add("X-Actor-Type", "user");
        request.Headers.Add("X-Session-Actor", "user_" + actorKey);
        request.Headers.Add("X-Kivra-Environment", "production");
        request.Headers.TryAddWithoutValidation("Origin", "https://inbox.kivra.com");
        request.Headers.Referrer = new Uri("https://inbox.kivra.com/");
        request.Content = JsonContent.Create(new { operationName = "Receipts", query = Query, variables = new { search = (string?)null, limit = Limit, offset } });
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        response.EnsureSuccessStatusCode();
        using var buffer = await ReadLimitedAsync(response, MaxResponseBytes, cancellationToken);
        using var document = await JsonDocument.ParseAsync(buffer, cancellationToken: cancellationToken);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object || root.TryGetProperty("errors", out var errors) && errors.ValueKind != JsonValueKind.Null)
            throw new InvalidDataException("Kivra kunde inte visa kvittolistan.");
        if (!root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object ||
            !data.TryGetProperty("receiptsV2", out var receipts) || receipts.ValueKind != JsonValueKind.Object ||
            !receipts.TryGetProperty("total", out var total) || total.ValueKind != JsonValueKind.Number || !total.TryGetInt32(out var totalCount) || totalCount < 0 ||
            !receipts.TryGetProperty("offset", out var returnedOffset) || returnedOffset.ValueKind != JsonValueKind.Number || !returnedOffset.TryGetInt32(out var actualOffset) || actualOffset != offset ||
            !receipts.TryGetProperty("list", out var list) || list.ValueKind != JsonValueKind.Array || list.GetArrayLength() > Limit ||
            (list.GetArrayLength() == 0 && offset < totalCount))
            throw new InvalidDataException("Kivras kvittolista har ett oväntat format.");
        var result = new List<KivraReceiptEntry>();
        DateTimeOffset? oldest = null;
        foreach (var item in list.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("store", out var store) || store.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("En butik saknas i Kivras kvittolista.");
            var dateText = Text(item, "purchaseDate");
            var purchasedAt = ParseDate(dateText);
            if (purchasedAt is { } at && (oldest is null || at < oldest)) oldest = at;
            var name = Text(store, "name") ?? throw new InvalidDataException("Ett butiksnamn saknas i Kivras kvittolista.");
            if (!name.Contains("ICA", StringComparison.OrdinalIgnoreCase)) continue;
            if (!item.TryGetProperty("attributes", out var attributes) || attributes.ValueKind != JsonValueKind.Object ||
                !attributes.TryGetProperty("isCopy", out var copy) || copy.ValueKind is not (JsonValueKind.True or JsonValueKind.False) ||
                !attributes.TryGetProperty("isTrashed", out var trashed) || trashed.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                throw new InvalidDataException("Ett kvittos status saknas i Kivras kvittolista.");
            if (copy.GetBoolean() || trashed.GetBoolean()) continue;
            var amount = item.TryGetProperty("totalAmount", out var totalAmount) && totalAmount.ValueKind == JsonValueKind.Object
                ? Text(totalAmount, "formatted") : null;
            var key = Text(item, "key");
            if (key is not null && !IsValidKey(key)) throw new InvalidDataException("Kivras kvittolista innehåller en ogiltig nyckel.");
            result.Add(new KivraReceiptEntry(key, name, dateText, purchasedAt, amount));
        }
        return new KivraReceiptPage(result, totalCount, offset + list.GetArrayLength(), oldest);
    }

    /// <summary>Hämtar kvittots PDF. Kivra skapar filen vid varje hämtning, så innehållet skiljer sig mellan hämtningar.</summary>
    public static async Task<byte[]> DownloadPdfAsync(HttpClient client, string accessToken, string key, CancellationToken cancellationToken)
    {
        if (!IsValidKey(key)) throw new InvalidDataException("Ogiltig kvittonyckel från Kivra.");
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://app.api.kivra.com/v1/receipts/" + key);
        request.Headers.Authorization = new AuthenticationHeaderValue("token", accessToken);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/pdf"));
        request.Headers.TryAddWithoutValidation("Origin", "https://inbox.kivra.com");
        request.Headers.Referrer = new Uri("https://inbox.kivra.com/");
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        // Kivra tillåter bara ett tiotal snabba hämtningar i följd och svarar sedan 429 en kort stund.
        if (response.StatusCode == HttpStatusCode.TooManyRequests)
            throw new KivraRateLimitedException(response.Headers.RetryAfter?.Delta
                ?? (response.Headers.RetryAfter?.Date is { } date ? date - DateTimeOffset.UtcNow : null));
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentType?.MediaType != "application/pdf")
            throw new InvalidDataException("Kivra skickade inte kvittot som PDF.");
        using var buffer = await ReadLimitedAsync(response, ReceiptParser.MaxFileBytes, cancellationToken);
        return buffer.ToArray();
    }

    public static bool IsValidKey(string key) => key.Length is > 0 and <= 128 && key.All(char.IsAsciiLetterOrDigit);

    private static DateTimeOffset? ParseDate(string? text) =>
        text is not null && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var value) ? value : null;

    private static async Task<MemoryStream> ReadLimitedAsync(HttpResponseMessage response, int maxBytes, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
        var buffer = new MemoryStream();
        var chunk = new byte[8192];
        int count;
        while ((count = await stream.ReadAsync(chunk, timeout.Token)) > 0)
        {
            if (buffer.Length + count > maxBytes) throw new InvalidDataException("Kivras svar är för stort.");
            await buffer.WriteAsync(chunk.AsMemory(0, count), timeout.Token);
        }
        buffer.Position = 0;
        return buffer;
    }

    private static string? Text(JsonElement element, string property)
    {
        if (!element.TryGetProperty(property, out var value) || value.ValueKind == JsonValueKind.Null) return null;
        if (value.ValueKind != JsonValueKind.String) throw new InvalidDataException("Kivras kvittolista har ett oväntat format.");
        var text = value.GetString();
        if (text?.Length > 500) throw new InvalidDataException("Kivras kvittolista innehåller för långa uppgifter.");
        return text;
    }
}
