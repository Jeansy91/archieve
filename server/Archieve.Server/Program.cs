using System.Threading.RateLimiting;
using Archieve.Server.Api;
using Archieve.Server.Auth;
using Archieve.Server.Data;
using Archieve.Server.Library;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Identity;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

// Used by the container's health check, because the image ships no curl.
if (args is ["--healthcheck"])
{
    using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(3) };
    var port = Environment.GetEnvironmentVariable("ASPNETCORE_HTTP_PORTS") ?? "8080";
    try
    {
        return (await client.GetAsync($"http://127.0.0.1:{port}/api/health")).IsSuccessStatusCode ? 0 : 1;
    }
    catch (Exception e) when (e is HttpRequestException or TaskCanceledException)
    {
        return 1;
    }
}

var builder = WebApplication.CreateBuilder(args);
var services = builder.Services;

var dataDir = Path.GetFullPath(builder.Configuration["ARCHIEVE_DATA"] ?? "data");
Directory.CreateDirectory(dataDir);
var connection = new SqliteConnectionStringBuilder
{
    DataSource = Path.Combine(dataDir, "archieve.db"),
    ForeignKeys = true,
}.ToString();

services.AddDbContext<ArchieveDb>(o => o.UseSqlite(connection));
services.AddSingleton(TimeProvider.System);
services.AddSingleton(new GamesFolder(
    Path.GetFullPath(builder.Configuration["ARCHIEVE_GAMES"] ?? "games"),
    builder.Configuration["ARCHIEVE_MORE_GAMES"] is { Length: > 0 } more ? Path.GetFullPath(more) : null));
services.AddSingleton<LibraryScanner>();
services.AddSingleton<GameFiles>();
services.AddSingleton<GamePackages>();
services.AddSingleton<GameExtras>();
services.AddSingleton<SongTags>();
services.AddSingleton(s => new ExtraPreviews(Path.Combine(dataDir, "previews"), s.GetRequiredService<ILogger<ExtraPreviews>>()));
services.AddSingleton(new PictureStore(Path.Combine(dataDir, "covers")));
services.AddSingleton<CoverFetcher>();
services.AddHostedService(s => s.GetRequiredService<CoverFetcher>());
// The order counts: the first source that has a cover wins.
AddCoverSource<SteamGridDb>();
AddCoverSource<GogCatalog>();
AddCoverSource<SteamStore>();
// Steam comes first here, because its texts are in German.
services.AddTransient<IDetailsSource>(s => s.GetRequiredService<SteamStore>());
services.AddTransient<IDetailsSource>(s => s.GetRequiredService<GogCatalog>());
services.AddSingleton<DetailsFetcher>();
services.AddHostedService<DetailsBackground>();
services.AddSingleton<IPasswordHasher<User>, PasswordHasher<User>>();
services.Configure<PasswordHasherOptions>(o => o.IterationCount = 210_000);
services.AddProblemDetails();

services.AddAuthentication(SessionAuth.SchemeName)
    .AddScheme<AuthenticationSchemeOptions, SessionAuth>(SessionAuth.SchemeName, null);
services.AddAuthorizationBuilder()
    .AddPolicy(SessionAuth.AdminPolicy, p => p.RequireRole(SessionAuth.AdminPolicy));

var attempts = builder.Configuration.GetValue("ARCHIEVE_LOGIN_ATTEMPTS_PER_MINUTE", 10);
services.AddRateLimiter(o =>
{
    o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    o.OnRejected = async (context, _) =>
        await Results.Problem(detail: "Zu viele Versuche. Bitte warte eine Minute.", statusCode: 429)
            .ExecuteAsync(context.HttpContext);
    o.AddPolicy(AccountEndpoints.RateLimit, http => RateLimitPartition.GetFixedWindowLimiter(
        http.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = attempts, Window = TimeSpan.FromMinutes(1) }));
});

// Forwarded headers are only believed from proxies the admin names. Otherwise anyone could fake
// their address and get around the login limit.
var proxies = (builder.Configuration["ARCHIEVE_TRUSTED_PROXIES"] ?? "")
    .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
services.Configure<ForwardedHeadersOptions>(o =>
{
    o.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
    foreach (var proxy in proxies)
        o.KnownIPNetworks.Add(System.Net.IPNetwork.Parse(proxy.Contains('/') ? proxy : proxy + (proxy.Contains(':') ? "/128" : "/32")));
});

var app = builder.Build();

using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<ArchieveDb>();
    await db.Database.MigrateAsync();
    // Lets people browse while a large import is writing.
    await db.Database.ExecuteSqlRawAsync("PRAGMA journal_mode=WAL;");
}

app.UseForwardedHeaders();
app.UseExceptionHandler();
app.Use((http, next) =>
{
    var headers = http.Response.Headers;
    headers.XContentTypeOptions = "nosniff";
    headers["Referrer-Policy"] = "no-referrer";
    headers.ContentSecurityPolicy =
        "default-src 'self'; script-src 'self' 'wasm-unsafe-eval'; img-src 'self' data:; style-src 'self' 'unsafe-inline'; " +
        "object-src 'none'; base-uri 'self'; form-action 'self'; frame-ancestors 'none'";
    return next(http);
});
app.UseDefaultFiles();
// The PDF viewer brings fonts and tables whose types ASP.NET does not know.
app.UseStaticFiles(new StaticFileOptions { ServeUnknownFileTypes = true });
app.UseRouting();
app.UseRateLimiter();
app.UseAuthentication();
app.UseAuthorization();

var api = app.MapGroup("/api");
api.MapGet("/health", () => Results.Ok());
AccountEndpoints.Map(api);
AdminEndpoints.Map(api);
LibraryEndpoints.Map(api);
DownloadEndpoints.Map(api);
ExtraEndpoints.Map(api);
api.MapFallback(() => Results.NotFound());

// Every other address belongs to the web UI, which has its own router.
app.MapFallbackToFile("index.html");

await app.RunAsync();
return 0;

void AddCoverSource<T>() where T : class, ICoverSource
{
    services.AddHttpClient<T>(c =>
    {
        c.Timeout = TimeSpan.FromSeconds(30);
        c.MaxResponseContentBufferSize = PictureStore.MaxBytes;
    }).RemoveAllLoggers();
    services.AddTransient<ICoverSource>(s => s.GetRequiredService<T>());
}

public partial class Program;
