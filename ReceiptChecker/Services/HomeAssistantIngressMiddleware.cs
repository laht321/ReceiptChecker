using System.Net;
using System.Text.RegularExpressions;

namespace ReceiptChecker.Services;

public sealed class HomeAssistantIngressMiddleware(RequestDelegate next, ILogger<HomeAssistantIngressMiddleware> logger)
{
    private static readonly IPAddress SupervisorAddress = IPAddress.Parse("172.30.32.2");
    private static readonly Regex IngressPath = new(@"^/api/hassio_ingress/[A-Za-z0-9_-]+/?$",
        RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    public async Task InvokeAsync(HttpContext context)
    {
        var address = context.Connection.RemoteIpAddress;
        if (address?.IsIPv4MappedToIPv6 == true) address = address.MapToIPv4();
        if (!SupervisorAddress.Equals(address))
        {
            logger.LogWarning("Rejected a request from outside Home Assistant ingress.");
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            await context.Response.WriteAsync("Use Home Assistant to access ReceiptChecker.");
            return;
        }

        var path = context.Request.Headers["X-Ingress-Path"].ToString();
        if (path.Length > 512 || !IngressPath.IsMatch(path))
        {
            logger.LogWarning("Home Assistant ingress supplied a missing or invalid base path.");
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await context.Response.WriteAsync("Missing or invalid Home Assistant ingress path.");
            return;
        }

        context.Request.PathBase = new PathString(path.TrimEnd('/'));
        await next(context);
    }
}
