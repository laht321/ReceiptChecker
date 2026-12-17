using Microsoft.AspNetCore.DataProtection;
using ReceiptChecker.Services;

var builder = WebApplication.CreateBuilder(args);

var keyPath = builder.Configuration["DataProtectionPath"];
if (!string.IsNullOrWhiteSpace(keyPath))
{
    builder.Services.AddDataProtection()
        .SetApplicationName("ReceiptChecker")
        .PersistKeysToFileSystem(new DirectoryInfo(keyPath));
}

builder.Services.AddRazorPages();
if (builder.Configuration.GetValue<bool>("HomeAssistantIngress"))
{
    builder.Services.Configure<Microsoft.AspNetCore.Routing.RouteOptions>(options => options.AppendTrailingSlash = true);
}
builder.Services.AddSingleton<ReceiptParser>();
builder.Services.AddSingleton<ReceiptStore>();
builder.Services.AddSingleton<KivraLoginService>();
builder.Services.AddSingleton<KivraImporter>();
builder.Services.Configure<Microsoft.AspNetCore.Http.Features.FormOptions>(options =>
    options.MultipartBodyLengthLimit = 51 * 1024 * 1024);
builder.WebHost.ConfigureKestrel(options => options.Limits.MaxRequestBodySize = 51 * 1024 * 1024);

var app = builder.Build();

await app.Services.GetRequiredService<ReceiptStore>().InitializeAsync();

if (builder.Configuration.GetValue<bool>("HomeAssistantIngress"))
{
    app.UseMiddleware<HomeAssistantIngressMiddleware>();
}

// Konfigurera HTTP-förfrågningarnas pipeline.
if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error");
    // Standardvärdet för HSTS är 30 dagar. Ändra vid behov för produktionsmiljön: https://aka.ms/aspnetcore-hsts.
    app.UseHsts();
}

if (builder.Configuration.GetValue("HttpsRedirectionEnabled", true))
{
    app.UseHttpsRedirection();
}
app.UseStaticFiles();

app.UseRouting();

app.UseAuthorization();

app.MapRazorPages();

app.Run();
