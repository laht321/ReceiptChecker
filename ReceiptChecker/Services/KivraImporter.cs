using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Exceptions;

namespace ReceiptChecker.Services;

public sealed record KivraImportFailure(string Store, string? PurchaseDate, string Reason);

/// <param name="Imported">Nya kvitton som sparades i den här omgången.</param>
/// <param name="AlreadySaved">Kvitton i datumintervallet som redan var importerade (hoppades över utan hämtning).</param>
/// <param name="Remaining">Kvitton som återstår att hämta; anropa igen tills värdet är 0.</param>
/// <param name="Unsupported">Kvitton som saknar nyckel eller inköpsdatum i Kivra och därför inte kan importeras.</param>
/// <param name="RateLimited">Kivra begränsade hämtningarna; vänta en stund och anropa igen.</param>
public sealed record KivraImportResult(int Imported, int AlreadySaved, int Remaining, int Unsupported,
    IReadOnlyList<KivraImportFailure> Failures, bool RateLimited = false);

/// <summary>
/// Importerar ICA-kvitton från Kivra. Kvitton identifieras med Kivras nyckel, eftersom Kivra skapar en ny PDF
/// (med ny kontrollsumma) vid varje hämtning. Listan är sorterad med nyast först, så sidhämtningen avbryts
/// när den passerat datumgränsen.
/// </summary>
public sealed class KivraImporter(ReceiptParser parser, ReceiptStore store, ILogger<KivraImporter> logger)
{
    /// <summary>Antal PDF-filer som hämtas per anrop, så att varje begäran blir kort.</summary>
    public const int BatchSize = 15;
    /// <summary>
    /// Paus mellan PDF-hämtningar. Kivra svarar 429 efter ungefär nio snabba hämtningar i följd
    /// (uppmätt 2026-12-17) men släpper efter några sekunder.
    /// </summary>
    public static readonly TimeSpan DownloadPause = TimeSpan.FromMilliseconds(700);
    private static readonly TimeSpan[] RateLimitBackoff = [TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(8), TimeSpan.FromSeconds(15)];

    /// <summary>Väntefunktion; kan ersättas i tester.</summary>
    public Func<TimeSpan, CancellationToken, Task> Delay { get; init; } = Task.Delay;
    /// <summary>Marginal bakåt från senaste importerade kvitto; kvitton kan dyka upp i Kivra efter köpet.</summary>
    public const int OverlapDays = 30;
    public static readonly DateOnly EarliestSince = new(2000, 1, 1);

    /// <summary>Föreslaget startdatum: 30 dagar före senaste Kivra-kvittot, annars ett år bakåt.</summary>
    public static DateOnly SuggestSince(DateTimeOffset? latestImported, DateOnly today) =>
        latestImported is { } latest ? KivraTime.SwedishDate(latest).AddDays(-OverlapDays) : today.AddYears(-1);

    public async Task<KivraImportResult> ImportAsync(KivraSession session, DateOnly since, CancellationToken cancellationToken)
    {
        var candidates = new List<KivraReceiptEntry>();
        var unsupported = 0;
        var offset = 0;
        while (true)
        {
            var page = await KivraReceiptPreviewClient.FetchPageAsync(session.Client, session.AccessToken, session.ActorKey, offset, cancellationToken);
            foreach (var receipt in page.Receipts)
            {
                if (receipt.PurchasedAt is not { } purchasedAt || receipt.Key is null) unsupported++;
                else if (KivraTime.SwedishDate(purchasedAt) >= since) candidates.Add(receipt);
            }
            if (!page.HasMore || page.NextOffset > KivraReceiptPreviewClient.MaxOffset) break;
            if (page.Oldest is { } oldest && KivraTime.SwedishDate(oldest) < since) break;
            offset = page.NextOffset;
        }

        var saved = await store.GetKivraKeysAsync(cancellationToken);
        var alreadySaved = candidates.Count(receipt => saved.Contains(receipt.Key!));
        var pending = candidates
            .Where(receipt => !saved.Contains(receipt.Key!) && !session.FailedKeys.Contains(receipt.Key!))
            .DistinctBy(receipt => receipt.Key)
            .ToList();
        var imported = 0;
        var processed = 0;
        var rateLimited = false;
        var failures = new List<KivraImportFailure>();
        foreach (var receipt in pending.Take(BatchSize))
        {
            var local = KivraTime.ToSwedish(receipt.PurchasedAt!.Value);
            var dateText = local.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
            if (processed > 0) await Delay(DownloadPause, cancellationToken);
            byte[]? bytes;
            try { bytes = await DownloadWithRetryAsync(session, receipt.Key!, cancellationToken); }
            catch (HttpRequestException exception) when (exception.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                throw new InvalidOperationException("Kivra godkände inte längre inloggningen. Logga in igen.", exception);
            }
            catch (Exception exception) when (IsReceiptFailure(exception, cancellationToken))
            {
                processed++;
                Fail(receipt, dateText, exception);
                continue;
            }
            if (bytes is null)
            {
                // Kivra släpper inte igenom fler hämtningar just nu; resten tas i nästa omgång.
                rateLimited = true;
                break;
            }
            processed++;
            try
            {
                var fileName = $"Kivra {receipt.Store} {local:yyyy-MM-dd HHmm}.pdf";
                // Kivras datum och tid är exakta och ersätter datumet som tolken läser ur PDF-filen.
                var parsed = parser.ParsePdf(bytes, fileName) with { Date = DateOnly.FromDateTime(local.DateTime) };
                parsed = parsed with { PurchaseTime = TimeOnly.FromDateTime(local.DateTime), DateNeedsReview = false };
                // PDF-kontrollsumman ändras vid varje hämtning, så Kivra-nyckeln används som kvittots id.
                if (await store.AddAsync(KivraReceiptId(receipt.Key!), parsed, cancellationToken, receipt.Key, receipt.PurchasedAt)) imported++;
                else alreadySaved++;
            }
            catch (Exception exception) when (IsReceiptFailure(exception, cancellationToken))
            {
                Fail(receipt, dateText, exception);
            }
        }
        return new KivraImportResult(imported, alreadySaved, pending.Count - processed, unsupported, failures, rateLimited);

        void Fail(KivraReceiptEntry receipt, string dateText, Exception exception)
        {
            session.FailedKeys.Add(receipt.Key!);
            logger.LogWarning("Ett Kivra-kvitto kunde inte importeras ({FailureType}, HTTP {StatusCode}).",
                exception.GetType().Name, (exception as HttpRequestException)?.StatusCode is { } status ? (int)status : null);
            failures.Add(new KivraImportFailure(receipt.Store, dateText, exception is InvalidDataException
                ? exception.Message
                : "Kvittot kunde inte hämtas eller läsas."));
        }
    }

    /// <summary>Hämtar en PDF och väntar vid 429. Returnerar null om Kivra fortfarande begränsar efter flera försök.</summary>
    private async Task<byte[]?> DownloadWithRetryAsync(KivraSession session, string key, CancellationToken cancellationToken)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return await KivraReceiptPreviewClient.DownloadPdfAsync(session.Client, session.AccessToken, key, cancellationToken);
            }
            catch (KivraRateLimitedException exception)
            {
                if (attempt >= RateLimitBackoff.Length) return null;
                var wait = exception.RetryAfter is { } retryAfter && retryAfter > TimeSpan.Zero && retryAfter <= TimeSpan.FromSeconds(30)
                    ? retryAfter : RateLimitBackoff[attempt];
                logger.LogInformation("Kivra begränsar hämtningarna; väntar {Seconds} sekunder.", (int)Math.Ceiling(wait.TotalSeconds));
                await Delay(wait, cancellationToken);
            }
        }
    }

    public static string KivraReceiptId(string key) => "KIVRA-" + key;

    private static bool IsReceiptFailure(Exception exception, CancellationToken cancellationToken) => exception switch
    {
        OperationCanceledException => !cancellationToken.IsCancellationRequested,
        InvalidDataException or PdfDocumentFormatException or PdfDocumentEncryptedException or IOException
            or RegexMatchTimeoutException or NotSupportedException or ArgumentException or FormatException
            or OverflowException or HttpRequestException => true,
        _ => false
    };
}
