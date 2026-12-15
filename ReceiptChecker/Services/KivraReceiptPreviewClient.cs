using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

namespace ReceiptChecker.Services;

public sealed record KivraReceiptPreview(string Store, string? PurchaseDate, string? Amount);
public sealed record KivraPreviewResult(IReadOnlyList<KivraReceiptPreview> Receipts, bool Truncated, int? NextOffset);

internal static class KivraReceiptPreviewClient
{
    private const int Limit = 500;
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
        if (offset is < 0 or > 100000) throw new ArgumentOutOfRangeException(nameof(offset));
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
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
        using var buffer = new MemoryStream();
        var chunk = new byte[8192];
        int count;
        while ((count = await stream.ReadAsync(chunk, timeout.Token)) > 0)
        {
            if (buffer.Length + count > MaxResponseBytes) throw new InvalidDataException("Kivras svar är för stort.");
            await buffer.WriteAsync(chunk.AsMemory(0, count), timeout.Token);
        }
        buffer.Position = 0;
        using var document = await JsonDocument.ParseAsync(buffer, cancellationToken: timeout.Token);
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
        var result = new List<KivraReceiptPreview>();
        foreach (var item in list.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("store", out var store) || store.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("En butik saknas i Kivras kvittolista.");
            var name = Text(store, "name") ?? throw new InvalidDataException("Ett butiksnamn saknas i Kivras kvittolista.");
            if (!name.Contains("ICA", StringComparison.OrdinalIgnoreCase)) continue;
            if (!item.TryGetProperty("attributes", out var attributes) || attributes.ValueKind != JsonValueKind.Object ||
                !attributes.TryGetProperty("isCopy", out var copy) || copy.ValueKind is not (JsonValueKind.True or JsonValueKind.False) ||
                !attributes.TryGetProperty("isTrashed", out var trashed) || trashed.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                throw new InvalidDataException("Ett kvittos status saknas i Kivras kvittolista.");
            if (copy.GetBoolean() || trashed.GetBoolean()) continue;
            var amount = item.TryGetProperty("totalAmount", out var totalAmount) && totalAmount.ValueKind == JsonValueKind.Object
                ? Text(totalAmount, "formatted") : null;
            result.Add(new KivraReceiptPreview(name, Text(item, "purchaseDate"), amount));
        }
        var next = offset + list.GetArrayLength();
        var hasMore = next < totalCount;
        return new KivraPreviewResult(result, hasMore, hasMore && next <= 100000 ? next : null);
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
