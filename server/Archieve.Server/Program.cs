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

// For the only admin who lost the phone. Works next to the running server.
if (args is ["--reset-two-factor", ..])
{
    if (args.Length != 2)
    {
        Console.WriteLine("Usage: dotnet Archieve.Server.dll --reset-two-factor <name>");
        return 1;
    }
    return await TwoFactorReset.RunAsync(args[1], Environment.GetEnvironmentVariable("ARCHIEVE_DATA") ?? "data", Console.Out);
}

var builder = WebApplication.CreateBuilder(args);
var services = builder.Services;

var dataDir = Path.GetFullPath(builder.Configuration["ARCHIEVE_DATA"] ?? "data");
Directory.CreateDirectory(dataDir);
var database = Path.Combine(dataDir, "archieve.db");
var backupDir = Path.GetFullPath(builder.Configuration["ARCHIEVE_BACKUPS"] is { Length: > 0 } chosen ? chosen : Path.Combine(dataDir, "backups"));
var connection = new SqliteConnectionStringBuilder
{
    DataSource = database,
    ForeignKeys = true,
}.ToString();

services.AddDbContext<ArchieveDb>(o => o.UseSqlite(connection));
services.AddSingleton(TimeProvider.System);
services.AddSingleton(s => new Backups(database, backupDir, s.GetRequiredService<TimeProvider>(), s.GetRequiredService<ILogger<Backups>>()));
services.AddHostedService(s => s.GetRequiredService<Backups>());
services.AddSingleton(new GamesFolder(
    Path.GetFullPath(builder.Configuration["ARCHIEVE_GAMES"] ?? "games"),
    builder.Configuration["ARCHIEVE_MORE_GAMES"] is { Length: > 0 } more ? Path.GetFullPath(more) : null));
services.AddSingleton(new ClientFolder(Path.GetFullPath(
    builder.Configuration["ARCHIEVE_CLIENT"] is { Length: > 0 } installers ? installers : Path.Combine(AppContext.BaseDirectory, "client"))));
services.AddSingleton<GameMedia>();
services.AddSingleton<LibraryScanner>();
services.AddSingleton<GameFiles>();
services.AddSingleton<GamePackages>();
services.AddSingleton<StartCandidates>();
services.AddSingleton<StartGuessSignal>();
services.AddHostedService<StartGuesser>();
services.AddSingleton(s => new StorageSettings(Path.Combine(dataDir, "storage.json"), s.GetRequiredService<ILogger<StorageSettings>>()));
services.AddSingleton(s => new StorageJobs(
    Path.Join(dataDir, "storage-jobs.json"), s.GetRequiredService<ILogger<StorageJobs>>()));
services.AddSingleton(new SevenZip(builder.Configuration["ARCHIEVE_7ZIP"]));
services.AddSingleton<DownloadTracker>();
services.AddSingleton<StorageOriginals>();
services.AddSingleton<StorageCheck>();
services.AddHostedService(s => s.GetRequiredService<StorageCheck>());
services.AddSingleton<StorageRenamer>();
services.AddSingleton<StorageConverter>();
services.AddHostedService(s => s.GetRequiredService<StorageConverter>());
services.AddSingleton<GameExtras>();
services.AddSingleton<SongTags>();
services.AddSingleton(s => new ExtraPreviews(Path.Combine(dataDir, "previews"), s.GetRequiredService<ILogger<ExtraPreviews>>()));
services.AddSingleton(new PictureStore(Path.Combine(dataDir, "covers")));
services.AddSingleton<CoverFetcher>();
services.AddHostedService(s => s.GetRequiredService<CoverFetcher>());
services.AddSingleton<SteamLimit>();
services.AddSingleton<WikimediaLimit>();
services.AddSingleton<SourcePauses>();
services.AddSingleton(s => new IgdbSettings(Path.Combine(dataDir, "igdb.json"), s.GetRequiredService<ILogger<IgdbSettings>>()));
services.AddSingleton<IgdbTokens>();
services.AddSingleton<IgdbLimit>();
services.AddSingleton<GameMatcher>();
services.AddSingleton<PictureOffers>();
services.AddSingleton<WishList>();
services.AddSingleton<DeviceHub>();
// The order counts: the first source that has a cover wins.
AddCoverSource<SteamGridDb>();
AddCoverSource<GogCatalog>();
AddCoverSource<SteamStore>();
// Redirects would carry the secret or the token elsewhere.
WithoutRedirects(AddCoverSource<Igdb>());
// Steam comes first here, because its texts are in German.
services.AddTransient<IDetailsSource>(s => s.GetRequiredService<SteamStore>());
services.AddTransient<IDetailsSource>(s => s.GetRequiredService<GogCatalog>());
services.AddTransient<IDetailsSource>(s => s.GetRequiredService<Igdb>());
// Wikimedia asks programs to say what they are and where to reach their makers.
services.AddHttpClient<Wikidata>(c =>
{
    c.Timeout = TimeSpan.FromSeconds(30);
    c.DefaultRequestHeaders.UserAgent.ParseAdd("Archieve/1.0 (self-hosted game library; +https://github.com/Jeansy91/archieve)");
}).RemoveAllLoggers();
// Order counts: SteamGridDB first, as with covers.
services.AddTransient<IArtSource>(s => s.GetRequiredService<SteamGridDb>());
services.AddTransient<IArtSource>(s => s.GetRequiredService<SteamStore>());
services.AddTransient<IArtSource>(s => s.GetRequiredService<Igdb>());
services.AddSingleton(s => new AiSettings(Path.Combine(dataDir, "ai.json"), s.GetRequiredService<ILogger<AiSettings>>()));
services.AddSingleton<AiClient>();
services.AddSingleton<IDescriptionWriter, AiWriter>();
services.AddSingleton<WriterSchedule>();
// Redirects would carry the key elsewhere, and logged requests could show it.
AddAiClient(AiClient.HttpName, TimeSpan.FromMinutes(5));
AddAiClient(AiClient.LocalHttpName, TimeSpan.FromMinutes(45));
services.AddSingleton<DetailsFetcher>();
services.AddHostedService<DetailsBackground>();
services.AddHostedService<WriterBackground>();
services.AddSingleton<IPasswordHasher<User>, PasswordHasher<User>>();
services.AddSingleton<SetupToken>();
services.AddSingleton<TwoFactorGuard>();
services.AddScoped<TwoFactor>();
services.AddSingleton<PasskeyChallenges>();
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

var restored = Backups.RestoreIfNeeded(database, backupDir, app.Services.GetRequiredService<ILogger<Backups>>());
using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<ArchieveDb>();
    await db.Database.MigrateAsync();
    // Lets people browse while a large import is writing.
    await db.Database.ExecuteSqlRawAsync("PRAGMA journal_mode=WAL;");

    // Without this, whoever opens a fresh server first would become its admin.
    if (!await db.Users.AnyAsync())
    {
        var token = app.Services.GetRequiredService<SetupToken>().Create();
        // Once started, so that it stands below the lines about the addresses.
        app.Lifetime.ApplicationStarted.Register(() => app.Logger.LogWarning(
            """
            There is no account yet. This setup token is needed to create the admin account:

                {Token}

            Enter it at http://<your-server>:8080/einrichten (or the address and port you use).
            """, token));
    }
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
// Before the rate limiter, so that other pages cannot use up the login attempts.
app.Use(OwnRequests.CheckAsync);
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
TwoFactorEndpoints.Map(api);
PasskeyEndpoints.Map(api);
LibraryEndpoints.Map(api);
ManageEndpoints.Map(api);
StorageEndpoints.Map(api);
DownloadEndpoints.Map(api);
ClientEndpoints.Map(api);
ExtraEndpoints.Map(api);
AiEndpoints.Map(api);
IgdbEndpoints.Map(api);
MatchEndpoints.Map(api);
PictureEndpoints.Map(api);
WishEndpoints.Map(api);
DeviceEndpoints.Map(api);
api.MapFallback(() => Results.NotFound());

// Every other address belongs to the web UI, which has its own router.
app.MapFallbackToFile("index.html");

// The copy may be a day old. The folders know what happened to the games since.
if (restored)
    app.Lifetime.ApplicationStarted.Register(() => _ = ScanAfterRestoreAsync());

await app.RunAsync();
return 0;

async Task ScanAfterRestoreAsync()
{
    try
    {
        await app.Services.GetRequiredService<LibraryScanner>().ScanAsync();
    }
    catch (Exception e) when (e is IOException or UnauthorizedAccessException)
    {
        app.Logger.LogWarning(e, "A games folder cannot be read.");
    }
}

void AddAiClient(string name, TimeSpan timeout) =>
    WithoutRedirects(services.AddHttpClient(name, c =>
        {
            c.Timeout = timeout;
            c.MaxResponseContentBufferSize = AiClient.MaxResponseBytes;
        }))
        .RemoveAllLoggers();

static IHttpClientBuilder WithoutRedirects(IHttpClientBuilder client) =>
    client.ConfigurePrimaryHttpMessageHandler((handler, _) =>
        {
            if (handler is HttpClientHandler client)
                client.AllowAutoRedirect = false;
            else if (handler is SocketsHttpHandler sockets)
                sockets.AllowAutoRedirect = false;
        });

IHttpClientBuilder AddCoverSource<T>() where T : class, ICoverSource
{
    var client = services.AddHttpClient<T>(c =>
    {
        c.Timeout = TimeSpan.FromSeconds(30);
        c.MaxResponseContentBufferSize = PictureStore.MaxBytes;
    }).RemoveAllLoggers();
    services.AddTransient<ICoverSource>(s => s.GetRequiredService<T>());
    return client;
}

public partial class Program;
