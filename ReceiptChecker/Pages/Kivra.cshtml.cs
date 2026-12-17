using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using QRCoder;
using ReceiptChecker.Services;

namespace ReceiptChecker.Pages;

[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public class KivraModel(KivraLoginService login, KivraImporter importer, ReceiptStore store, ILogger<KivraModel> logger) : PageModel
{
    private const string CookieName = "kvittokollen.kivra";

    public DateOnly SuggestedSince { get; private set; }
    public DateOnly Today { get; private set; }
    public bool HasImported { get; private set; }

    public async Task OnGetAsync(CancellationToken cancellationToken)
    {
        var latest = await store.GetLatestKivraPurchaseAsync(cancellationToken);
        Today = KivraTime.Today();
        HasImported = latest is not null;
        SuggestedSince = KivraImporter.SuggestSince(latest, Today);
    }

    public async Task<IActionResult> OnPostImportAsync(string? since, CancellationToken cancellationToken)
    {
        var id = Request.Cookies[CookieName];
        if (id is null) return BadRequest(new { error = "Inloggningen har gått ut. Starta ett nytt försök." });
        if (!DateOnly.TryParseExact(since, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.None, out var sinceDate) ||
            sinceDate < KivraImporter.EarliestSince || sinceDate > KivraTime.Today())
            return BadRequest(new { error = "Välj ett giltigt startdatum som inte ligger i framtiden." });
        try
        {
            return new JsonResult(await login.UseSessionAsync(id, (session, token) => importer.ImportAsync(session, sinceDate, token), cancellationToken));
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or InvalidDataException or JsonException or InvalidOperationException)
        {
            logger.LogWarning("Kivra-importen avbröts ({FailureType}).", exception.GetType().Name);
            return StatusCode(502, new { error = exception is InvalidOperationException
                ? exception.Message
                : "Kvittona kunde inte hämtas från Kivra. Kontrollera inloggningen och försök igen." });
        }
    }

    public async Task<IActionResult> OnPostStartAsync(CancellationToken cancellationToken)
    {
        try
        {
            var previous = Request.Cookies[CookieName];
            if (previous is not null) await login.CancelAsync(previous);
            ClearCookie();
            var (id, status) = await login.StartAsync(cancellationToken);
            Response.Cookies.Append(CookieName, id, CookieOptions());
            return StatusResult(status);
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or InvalidDataException or JsonException or InvalidOperationException)
        {
            logger.LogWarning("Kivra-inloggning kunde inte startas ({FailureType}).", exception.GetType().Name);
            return StatusCode(502, new { error = "Inloggningen kunde inte startas. Försök igen senare." });
        }
    }

    public async Task<IActionResult> OnPostPollAsync(CancellationToken cancellationToken)
    {
        var id = Request.Cookies[CookieName];
        if (id is null) return new JsonResult(new { state = "expired" });
        try
        {
            var status = await login.PollAsync(id, cancellationToken);
            if (status.State is not ("pending" or "complete")) ClearCookie();
            return StatusResult(status);
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or InvalidDataException or JsonException or InvalidOperationException)
        {
            ClearCookie();
            logger.LogWarning("Kivra-inloggning misslyckades ({FailureType}).", exception.GetType().Name);
            return StatusCode(502, new { error = "Inloggningen kunde inte slutföras. Starta ett nytt försök." });
        }
    }

    public async Task<IActionResult> OnPostPreviewAsync(int offset, CancellationToken cancellationToken)
    {
        var id = Request.Cookies[CookieName];
        if (id is null) return BadRequest(new { error = "Inloggningen har gått ut. Starta ett nytt försök." });
        if (!ModelState.IsValid || offset is < 0 or > 100000) return BadRequest(new { error = "Ogiltig sida. Hämta förhandsvisningen på nytt." });
        try
        {
            return new JsonResult(await login.PreviewAsync(id, cancellationToken, offset));
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or InvalidDataException or JsonException or InvalidOperationException)
        {
            logger.LogWarning("Kivras kvittolista kunde inte hämtas ({FailureType}).", exception.GetType().Name);
            return StatusCode(502, new { error = "Kvittona kunde inte hämtas. Kontrollera inloggningen och försök igen." });
        }
    }

    public async Task<IActionResult> OnPostCancelAsync()
    {
        var id = Request.Cookies[CookieName];
        if (id is not null) await login.CancelAsync(id);
        ClearCookie();
        return new JsonResult(new { state = "cancelled" });
    }

    private IActionResult StatusResult(KivraLoginStatus status)
    {
        string? qrImage = null;
        if (status.QrCode is not null)
        {
            using var generator = new QRCodeGenerator();
            using var data = generator.CreateQrCode(status.QrCode, QRCodeGenerator.ECCLevel.M);
            using var qr = new PngByteQRCode(data);
            qrImage = "data:image/png;base64," + Convert.ToBase64String(qr.GetGraphic(5));
        }
        var bankIdUrl = status.AutoStartToken is null ? null :
            "https://app.bankid.com/?autostarttoken=" + Uri.EscapeDataString(status.AutoStartToken) + "&redirect=null";
        return new JsonResult(new { state = status.State, qrImage, bankIdUrl });
    }

    private CookieOptions CookieOptions() => new()
    {
        HttpOnly = true,
        Secure = Request.IsHttps,
        SameSite = SameSiteMode.Lax,
        IsEssential = true,
        // Sessionskaka utan fast livslängd: servern avgör när inloggningen gått ut.
        Path = Request.PathBase.HasValue ? Request.PathBase.Value + "/" : "/"
    };

    private void ClearCookie() => Response.Cookies.Delete(CookieName, CookieOptions());
}
